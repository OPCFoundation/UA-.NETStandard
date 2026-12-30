// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Fdo.Enrollment;
using Fdo.Initialization;
using Fdo.Transport.Http;
using Opc.Ua;
using Opc.Ua.Gds.Fdo;
using Opc.Ua.Security.Certificates;

namespace OnboardingClientSample
{
    /// <summary>
    /// Loads an operator-authorized sample record from a private local provisioning directory.
    /// </summary>
    internal sealed class Fdo11SampleProvisioning(string root, ITelemetryContext telemetry) :
        IFdo11InitialProvisioningProvider
    {
        /// <inheritdoc/>
        public async ValueTask<IFdo11InitialProvisioningLease> OpenAsync(Guid recordId, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(root);
            if (!Path.IsPathFullyQualified(root) || recordId == Guid.Empty)
            {
                throw new ArgumentException("Supply an absolute private provisioning directory and a record ID.");
            }

            FileStream? input = null;
            ECDsa? key = null;
            byte[]? secret = null;
            try
            {
                input = new FileStream(Path.Combine(root, $"{recordId:N}.json"), FileMode.Open,
                    FileAccess.Read, FileShare.None, 4096, FileOptions.Asynchronous);
                if (input.Length is <= 0 or > 262144)
                {
                    throw new InvalidDataException("The initial provisioning record has an invalid size.");
                }
                Fdo11SampleRecord record = await JsonSerializer.DeserializeAsync(
                    input, Fdo11SampleRecordJsonContext.Default.Fdo11SampleRecord, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The initial provisioning record is missing.");
                if (record.RecordId != recordId ||
                    record.State != "initial-installed" ||
                    string.IsNullOrWhiteSpace(record.Provenance) ||
                    !record.AuthorizeReuse ||
                    record.SecretId == Guid.Empty ||
                    !Path.IsPathFullyQualified(record.AttestationStore) ||
                    string.IsNullOrWhiteSpace(record.AttestationThumbprint))
                {
                    throw new InvalidDataException(
                        "The host did not authorize this installed initial record and key binding.");
                }
                FdoDeviceHmacAlgorithm algorithm = record.HmacAlgorithm switch
                {
                    "HMAC-SHA-256" => FdoDeviceHmacAlgorithm.HmacSha256,
                    "HMAC-SHA-384" => FdoDeviceHmacAlgorithm.HmacSha384,
                    _ => throw new InvalidDataException("The provisioned HMAC algorithm is not supported.")
                };
                NodeId certificateType = record.AttestationCurve switch
                {
                    "P-256" => ObjectTypeIds.EccNistP256ApplicationCertificateType,
                    "P-384" => ObjectTypeIds.EccNistP384ApplicationCertificateType,
                    _ => throw new InvalidDataException("The provisioned attestation curve is not supported.")
                };
                Fdo11OnboardingEndpoint rendezvous = OpenEndpoint(record.Rendezvous);
                Fdo11OnboardingEndpoint owner = OpenEndpoint(record.Owner);
                using ICertificateStore store = new CertificateStoreIdentifier(
                    record.AttestationStore, CertificateStoreType.Directory, noPrivateKeys: false)
                    .OpenStore(telemetry) ??
                    throw new InvalidOperationException("The attestation store is unavailable.");
                using Certificate attestation = await store.LoadPrivateKeyAsync(
                    record.AttestationThumbprint, null, null, certificateType, null, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The provisioned attestation key was not found.");
                key = attestation.GetECDsaPrivateKey()
                    ?? throw new InvalidOperationException("The provisioned attestation certificate has no ECDSA key.");

                int length = algorithm == FdoDeviceHmacAlgorithm.HmacSha256 ? 32 : 64;
                var handle = new FileStream(Path.Combine(root, $"{record.SecretId:N}.hmac"), FileMode.Open,
                    FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
                await using (handle.ConfigureAwait(false))
                {
                    if (handle.Length != length)
                    {
                        throw new InvalidDataException("The authorized HMAC handle has the wrong size.");
                    }
                    secret = new byte[length];
                    await handle.ReadExactlyAsync(secret, ct).ConfigureAwait(false);
                }
                var lease = new Lease(input, key, secret, algorithm, record, rendezvous, owner);
                input = null;
                key = null;
                secret = null;
                return lease;
            }
            finally
            {
                if (secret != null)
                {
                    CryptographicOperations.ZeroMemory(secret);
                }
                key?.Dispose();
                if (input != null)
                {
                    await input.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private static Fdo11OnboardingEndpoint OpenEndpoint(Fdo11SampleEndpoint record)
        {
            return new(
            new Uri(record.Uri, UriKind.Absolute), IPAddress.Parse(record.IpAddress),
            record.PrivateCa == null ? null : new FdoHttpPrivateTrust(record.PrivateCa));
        }

        private sealed class Lease : IFdo11InitialProvisioningLease, IFdoDeviceInitializeHmacSecret
        {
            public Lease(
                FileStream fence, ECDsa key, byte[] secret, FdoDeviceHmacAlgorithm algorithm,
                Fdo11SampleRecord record, Fdo11OnboardingEndpoint rendezvous, Fdo11OnboardingEndpoint owner)
            {
                m_fence = fence;
                m_secret = secret;
                Algorithm = algorithm;
                Credential = new Fdo11InitialDeviceCredentialOptions
                {
                    ProvisioningRecordId = record.RecordId,
                    EncodedVoucherHeaderTag = record.VoucherHeaderTag,
                    ExpectedDeviceGuid = record.ExpectedDeviceGuid,
                    EncodedExpectedManufacturerKeyHash = record.ExpectedManufacturerKeyHash,
                    EncodedDeviceCertificateChain = record.DeviceCertificateChain,
                    AttestationKey = key,
                    HmacSecret = this
                };
                Rendezvous = rendezvous;
                Owner = owner;
            }

            public Fdo11InitialDeviceCredentialOptions Credential { get; }
            public Fdo11OnboardingEndpoint Rendezvous { get; }
            public Fdo11OnboardingEndpoint Owner { get; }
            public FdoDeviceHmacAlgorithm Algorithm { get; }
            public int KeySizeInBytes => m_secret.Length;

            public ValueTask<ReadOnlyMemory<byte>> ComputeAsync(ReadOnlyMemory<byte> header, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(Algorithm == FdoDeviceHmacAlgorithm.HmacSha256
                    ? HMACSHA256.HashData(m_secret, header.Span)
                    : HMACSHA384.HashData(m_secret, header.Span));
            }

            public ValueTask DisposeAsync()
            {
                CryptographicOperations.ZeroMemory(m_secret);
                Credential.AttestationKey.Dispose();
                return m_fence.DisposeAsync();
            }

            private readonly FileStream m_fence;
            private readonly byte[] m_secret;
        }
    }

    /// <summary>
    /// The private sample manifest pairs the exact DI artifacts with separately recorded identity anchors.
    /// </summary>
    internal sealed record Fdo11SampleRecord(
        Guid RecordId, string State, string Provenance, bool AuthorizeReuse, byte[] VoucherHeaderTag,
        byte[] ExpectedDeviceGuid, byte[] ExpectedManufacturerKeyHash, byte[] DeviceCertificateChain,
        string AttestationStore, string AttestationThumbprint, string AttestationCurve,
        Guid SecretId, string HmacAlgorithm, Fdo11SampleEndpoint Rendezvous, Fdo11SampleEndpoint Owner);

    /// <summary>
    /// The sample's host-approved authority, address and optional DER-encoded private CA.
    /// </summary>
    internal sealed record Fdo11SampleEndpoint(string Uri, string IpAddress, byte[]? PrivateCa = null);

    /// <summary>
    /// AOT-compatible reader for the sample's local provisioning manifest.
    /// </summary>
    [JsonSourceGenerationOptions(
        GenerationMode = JsonSourceGenerationMode.Metadata,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
    [JsonSerializable(typeof(Fdo11SampleRecord))]
    internal sealed partial class Fdo11SampleRecordJsonContext : JsonSerializerContext;
}
