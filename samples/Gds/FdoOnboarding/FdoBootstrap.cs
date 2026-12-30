// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Cbor;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fdo.Enrollment;
using Fdo.Initialization;
using Fdo.Ownership;
using Fdo.Rendezvous;
using Fdo.Serialization;
using Fdo.Transport.Http;
using OnboardingClientSample;
using Opc.Ua;
using Opc.Ua.Security.Certificates;

namespace FdoOnboarding
{
    /// <summary>
    /// Single-device manufacturing and Rendezvous state for the loopback demonstration.
    /// </summary>
    internal sealed class FdoBootstrap :
        IFdoDeviceInitializeHandler, IFdoManufacturerInitializeHandler, IFdoDeviceInitializeHmacSecret,
        IFdoRendezvousRegistrationStore, IDisposable
    {
        /// <summary>
        /// Creates per-run manufacturing, Owner and attestation keys. None are shared with the UA issuer.
        /// </summary>
        public FdoBootstrap(
            Uri address, ushort protocolVersion, Uri? ownerAddress = null, Uri? deviceRendezvousAddress = null,
            IPAddress? redirectAddress = null)
        {
            m_address = address;
            m_ownerAddress = ownerAddress ?? address;
            m_deviceRendezvousAddress = deviceRendezvousAddress ?? address;
            m_redirectAddress = redirectAddress ?? IPAddress.Loopback;
            m_protocolVersion = protocolVersion;
            using ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var ca = new CertificateRequest("CN=Demo Attestation CA", rootKey, HashAlgorithmName.SHA256);
            ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            ca.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            using X509Certificate2 signingRoot = ca.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
            m_rootDer = signingRoot.RawData;

            var device = new CertificateRequest("CN=Demo FDO Device", DeviceKey, HashAlgorithmName.SHA256);
            device.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            device.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            using X509Certificate2 leaf = device.Create(
                signingRoot, now.AddMinutes(-4), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
            Attestation = leaf.RawData;
            ManufacturerTrust = new FdoPublicKeyCodec().Encode(m_manufacturerKey);
        }

        /// <summary>Gets the Device attestation private key.</summary>
        public ECDsa DeviceKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        /// <summary>Gets the approved Owner's signing key.</summary>
        public ECDsa OwnerKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        /// <summary>Gets the locally trusted manufacturer key encoding.</summary>
        public ReadOnlyMemory<byte> ManufacturerTrust { get; }

        /// <summary>Gets the approved Device's attestation leaf.</summary>
        public ReadOnlyMemory<byte> Attestation { get; }

        /// <summary>Gets the local attestation root.</summary>
        public ReadOnlyMemory<byte> AttestationRoot => m_rootDer;

        /// <inheritdoc/>
        public FdoDeviceHmacAlgorithm Algorithm => FdoDeviceHmacAlgorithm.HmacSha256;

        /// <inheritdoc/>
        public int KeySizeInBytes => m_voucherSecret.Length;

        /// <summary>
        /// Initializes the Device, transfers the voucher to the approved Owner, and retrieves the Owner redirect.
        /// </summary>
        public async Task<BootstrappedDevice> RunAsync(LoopbackFdoHost http, CancellationToken ct)
        {
            var (credential, voucher) = await ProvisionAsync(http, ct).ConfigureAwait(false);
            Uri deviceTarget = ReadTargets(credential, FdoRendezvousProtocol.DeviceLookup)
                .Single(candidate => candidate.BaseAddress == m_deviceRendezvousAddress).BaseAddress;
            var lookingUpDevice = new FdoDeviceRendezvousSession(new FdoDeviceRendezvousOptions
            {
                ProtocolVersion = m_protocolVersion,
                DeviceGuid = credential.DeviceGuid,
                AttestationKey = DeviceKey,
                MaxMessageSize = MaxMessageSize,
                UseProvisionalPairedProfile = m_protocolVersion == 200
            });
            using FdoRendezvousServerSession lookupRole = CreateLookup();
            using var lookup = FdoHttpServerSession.ForRendezvous(lookupRole, MaxMessageSize);
            FdoDeviceRendezvousResult redirect = await http.RunAsync(lookup,
                token => FdoHttp.RunDeviceRendezvousAsync(lookingUpDevice, deviceTarget, MaxMessageSize, token), ct)
                .ConfigureAwait(false);
            FdoRendezvousAddress candidate = redirect.CandidateAddress;
            Require(candidate.Protocol == FdoRendezvousTransportProtocol.Http &&
                candidate.Port == m_ownerAddress.Port &&
                candidate.IpAddress is { } ip &&
                new IPAddress(ip.Span).Equals(IPAddress.Loopback) &&
                redirect.SignedRedirect.Span.SequenceEqual(m_registration!.SignedRedirect.Span),
                "TO1 did not return the registered loopback Owner.");
            return new BootstrappedDevice(credential, voucher, redirect);
        }

        /// <summary>
        /// Performs synthetic manufacturing and Owner TO0 registration, without running Device TO1.
        /// </summary>
        internal async Task<(FdoDeviceInitializeCredential Credential, FdoTransferredOwnershipVoucher Voucher)>
            ProvisionAsync(LoopbackFdoHost http, CancellationToken ct)
        {
            using var di = new FdoManufacturerInitializeSession(new FdoManufacturerInitializeOptions
            {
                ProtocolVersion = m_protocolVersion,
                Handler = this,
                MaxMessageSize = MaxMessageSize,
                UseVoucherHeaderHmac = true
            });
            var device = new FdoDeviceInitializeSession(new FdoDeviceInitializeOptions
            {
                ProtocolVersion = m_protocolVersion,
                AttestationKey = DeviceKey,
                Handler = this,
                MaxMessageSize = MaxMessageSize,
                UseVoucherHeaderHmac = true
            });
            using var diBinding = FdoHttpServerSession.ForManufacturer(di, MaxMessageSize);
            FdoDeviceInitializeCredential credential = await http.RunAsync(diBinding,
                token => FdoHttp.RunDeviceInitializeAsync(device, m_address, MaxMessageSize, token), ct)
                .ConfigureAwait(false);
            Require(di.DoneHandoffConfirmed && ReferenceEquals(m_installed, credential),
                "The Device did not complete initialization.");

            using ECDsa ownerPublic = ECDsa.Create(OwnerKey.ExportParameters(false));
            ReadOnlyMemory<byte> manufactured = (m_voucher ??
                throw new InvalidOperationException("The manufacturer did not retain the voucher.")).EncodedVoucher;
            FdoTransferredOwnershipVoucher voucher = m_protocolVersion == 101
                ? FdoOwnershipVoucherTransfer.ExtendFdo11(manufactured, m_manufacturerKey, ownerPublic)
                : FdoOwnershipVoucherTransfer.Extend(manufactured, m_manufacturerKey, ownerPublic);
            FdoRendezvousServerCandidate[] ownerTargets =
                ReadTargets(credential, FdoRendezvousProtocol.OwnerRegistration).ToArray();
            Require(ownerTargets.Length == 1 && ownerTargets[0].BaseAddress.AbsoluteUri == "https://rvserver.local/",
                "Unexpected Owner Rendezvous configuration.");
            var registeringOwner = new FdoOwnerRendezvousSession(new FdoOwnerRendezvousOptions
            {
                ProtocolVersion = m_protocolVersion,
                EncodedVoucherHeaderTag = voucher.EncodedVoucherHeaderTag,
                EncodedVoucherHeaderHmac = voucher.EncodedVoucherHeaderHmac,
                EncodedVoucherEntries = voucher.EncodedVoucherEntries,
                EncodedDeviceCertificateChain = voucher.EncodedDeviceCertificateChain,
                TrustedManufacturerKey = ManufacturerTrust,
                DeviceTrustAnchor = m_rootDer,
                DeviceRevocationMode = X509RevocationMode.NoCheck,
                OwnerSigningKey = OwnerKey,
                OwnerAddress = new FdoRendezvousAddress(
                    m_redirectAddress.GetAddressBytes(),
                    m_ownerAddress.HostNameType == UriHostNameType.Dns ? m_ownerAddress.IdnHost : null,
                    (ushort)m_ownerAddress.Port, m_ownerAddress.Scheme == Uri.UriSchemeHttps
                        ? FdoRendezvousTransportProtocol.Https : FdoRendezvousTransportProtocol.Http),
                WaitSeconds = 120,
                MaxMessageSize = MaxMessageSize,
                UseProvisionalPairedProfile = m_protocolVersion == 200
            });
            using var registrationRole = CreateRendezvous(FdoRendezvousProtocol.OwnerRegistration);
            using var registration = FdoHttpServerSession.ForRendezvous(registrationRole, MaxMessageSize);
            // This local demo maps its configured rvserver.local to the ephemeral loopback listener.
            uint accepted = await http.RunAsync(registration,
                token => FdoHttp.RunOwnerRendezvousAsync(registeringOwner, m_address, MaxMessageSize, token), ct)
                .ConfigureAwait(false);
            Require(accepted > 0 && m_registration != null, "TO0 did not store an Owner registration.");
            return (credential, voucher);
        }

        /// <summary>
        /// Opens a fresh TO1 role over the retained TO0 registration.
        /// </summary>
        internal FdoRendezvousServerSession CreateLookup(ushort? version = null) =>
            CreateRendezvous(FdoRendezvousProtocol.DeviceLookup, version);

        /// <summary>
        /// Writes synthetic initial DI output and the manufacturer's independent anchors into the sample stores.
        /// </summary>
        internal async Task<Fdo11SampleRecord> WriteInstalledRecordAsync(
            FdoDeviceInitializeCredential credential, string root, ITelemetryContext telemetry, CancellationToken ct)
        {
            FdoManufacturerInitializeVoucher manufactured = m_voucher ??
                throw new InvalidOperationException("The manufacturer did not retain the voucher.");
            Require(credential.ProtocolVersion == 101 && ReferenceEquals(m_installed, credential),
                "Only installed initial version-101 Device credentials can be exported.");
            Directory.CreateDirectory(root);
            string attestationStore = Path.Combine(root, "attestation");
            using ICertificateStore store = new CertificateStoreIdentifier(
                attestationStore, CertificateStoreType.Directory, noPrivateKeys: false)
                .OpenStore(telemetry) ??
                throw new InvalidOperationException("The demo attestation store is unavailable.");
            using var publicLeaf = new Certificate(Attestation.Span);
            using Certificate leaf = publicLeaf.CopyWithPrivateKey(DeviceKey);
            await store.AddAsync(leaf, ct: ct).ConfigureAwait(false);
            var digest = new CborWriter(CborConformanceMode.Canonical);
            digest.WriteStartArray(2);
            digest.WriteInt32(-16); // FDO Hash identifier for SHA-256.
            digest.WriteByteString(SHA256.HashData(ManufacturerTrust.Span));
            digest.WriteEndArray();
            var record = new Fdo11SampleRecord(
                Guid.NewGuid(), "initial-installed", "synthetic loopback DI", true,
                credential.EncodedVoucherHeaderTag.ToArray(), manufactured.DeviceGuid.ToArray(),
                digest.Encode(),
                manufactured.EncodedDeviceCertificateChain.ToArray(), attestationStore, leaf.Thumbprint, "P-256",
                Guid.NewGuid(), "HMAC-SHA-256", Endpoint(m_deviceRendezvousAddress), Endpoint(m_ownerAddress));
            await File.WriteAllBytesAsync(Path.Combine(root, $"{record.SecretId:N}.hmac"), m_voucherSecret, ct)
                .ConfigureAwait(false);
            var manifest = new FileStream(Path.Combine(root, $"{record.RecordId:N}.json"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await using var manifestLifetime = manifest.ConfigureAwait(false);
            await JsonSerializer.SerializeAsync(
                manifest, record, Fdo11SampleRecordJsonContext.Default.Fdo11SampleRecord, ct).ConfigureAwait(false);
            return record;

            static Fdo11SampleEndpoint Endpoint(Uri address)
            {
                return new Fdo11SampleEndpoint(address.AbsoluteUri, IPAddress.Loopback.ToString(), null);
            }
        }

        private IEnumerable<FdoRendezvousServerCandidate> ReadTargets(
            FdoDeviceInitializeCredential credential, FdoRendezvousProtocol protocol)
        {
            return m_protocolVersion == 101
                ? FdoRendezvousInfo.ParseFdo11Directives(credential.EncodedRendezvousInfo, protocol).Directives
                    .SelectMany(directive => directive.Candidates)
                : FdoRendezvousInfo.Parse(credential.EncodedRendezvousInfo, protocol);
        }

        /// <inheritdoc/>
        public ValueTask<IFdoDeviceInitializeHmacSecret> AuthorizeAndReserveAsync(
            Guid runId, IFdoDeviceInitializeTransport transport, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(!m_reserved && transport is IFdoHttpPeer peer && peer.BaseAddress == m_address,
                "The manufacturing endpoint is not approved or the Device is already reserved.");
            m_reserved = true;
            return ValueTask.FromResult<IFdoDeviceInitializeHmacSecret>(this);
        }

        /// <inheritdoc/>
        public ValueTask StageAsync(FdoDeviceInitializeCredential credential, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(m_reserved && m_staged == null && credential.DeviceInfo == DeviceInfo,
                "Unexpected manufacturing credential.");
            m_staged = credential;
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc/>
        public ValueTask InstallAsync(FdoDeviceInitializeCredential credential, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(ReferenceEquals(m_staged, credential) && m_installed == null,
                "The Device did not stage this manufacturing credential.");
            m_installed = credential;
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc/>
        public ValueTask<FdoManufacturerInitializeProposal> AuthorizeAndPrepareAsync(
            FdoManufacturerInitializeRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(!m_proposed, "The manufacturer has already authorized its single Device.");
            m_proposed = true;
            byte[] rendezvous = EncodeRendezvousConfiguration();
            return ValueTask.FromResult(m_protocolVersion == 101
                ? FdoManufacturerInitializeProposal.CreateFdo11(
                    DeviceInfo, m_manufacturerKey, [Attestation, m_rootDer], rendezvous)
                : FdoManufacturerInitializeProposal.Create(
                    DeviceInfo, m_manufacturerKey, [Attestation, m_rootDer], rendezvous));
        }

        /// <inheritdoc/>
        public ValueTask PersistVoucherAsync(
            FdoManufacturerInitializeVoucher voucher, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(m_proposed && m_voucher == null, "Unexpected manufacturing voucher.");
            m_voucher = voucher;
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc/>
        public ValueTask<ReadOnlyMemory<byte>> ComputeAsync(
            ReadOnlyMemory<byte> encodedHeaderContents, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(
                HMACSHA256.HashData(m_voucherSecret, encodedHeaderContents.Span));
        }

        /// <inheritdoc/>
        public ValueTask StoreAsync(FdoRendezvousRegistration registration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(m_registration == null &&
                m_installed != null &&
                registration.DeviceGuid.Span.SequenceEqual(m_installed.DeviceGuid.Span),
                "The Rendezvous registration is not for the approved Device.");
            m_registration = registration;
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc/>
        public ValueTask<FdoRendezvousRegistration?> FindAsync(
            ReadOnlyMemory<byte> deviceGuid, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(m_registration is { } registration &&
                registration.DeviceGuid.Span.SequenceEqual(deviceGuid.Span) ? registration : null);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(m_voucherSecret);
            m_manufacturerKey.Dispose();
            DeviceKey.Dispose();
            OwnerKey.Dispose();
        }

        /// <summary>
        /// Constructs the paired Rendezvous role with only the locally provisioned manufacturing trust.
        /// </summary>
        private FdoRendezvousServerSession CreateRendezvous(FdoRendezvousProtocol protocol, ushort? version = null)
        {
            ushort wireVersion = version ?? m_protocolVersion;
            return new FdoRendezvousServerSession(new FdoRendezvousServerOptions
            {
                ProtocolVersion = wireVersion,
                TrustedManufacturerKey = ManufacturerTrust,
                DeviceTrustAnchor = m_rootDer,
                DeviceRevocationMode = X509RevocationMode.NoCheck,
                RegistrationStore = this,
                MaxWaitSeconds = 120,
                MaxMessageSize = MaxMessageSize,
                UseProvisionalPairedProfile = wireVersion == 200
            }, protocol);
        }

        /// <summary>
        /// Supplies this demo's voucher configuration; voucher framing and protocol validation belong to FDO.
        /// </summary>
        private byte[] EncodeRendezvousConfiguration()
        {
            var writer = new CborWriter(CborConformanceMode.Canonical);
            bool useDns = m_deviceRendezvousAddress.HostNameType == UriHostNameType.Dns;
            writer.WriteStartArray(2);
            writer.WriteStartArray(useDns ? 2 : 1);
            if (useDns)
            {
                WriteDirective(1, value => value.WriteNull());
            }
            WriteDirective(5, value => value.WriteTextString("rvserver.local"));
            writer.WriteEndArray();
            writer.WriteStartArray(4);
            WriteDirective(0, value => value.WriteNull());
            if (useDns)
            {
                WriteDirective(5, value => value.WriteTextString(m_deviceRendezvousAddress.IdnHost));
            }
            else
            {
                WriteDirective(2, value => value.WriteByteString(IPAddress.Loopback.GetAddressBytes()));
            }
            WriteDirective(3, value => value.WriteUInt32((uint)m_deviceRendezvousAddress.Port));
            WriteDirective(12, value => value.WriteUInt32(m_deviceRendezvousAddress.Scheme == Uri.UriSchemeHttps
                ? RendezvousDirectiveHttps : RendezvousDirectiveHttp));
            writer.WriteEndArray();
            writer.WriteEndArray();
            return writer.Encode();

            void WriteDirective(int code, Action<CborWriter> valueWriter)
            {
                var value = new CborWriter(CborConformanceMode.Canonical);
                valueWriter(value);
                writer.WriteStartArray(2);
                writer.WriteInt32(code);
                writer.WriteByteString(value.Encode());
                writer.WriteEndArray();
            }
        }

        /// <summary>
        /// Rejects inconsistent bootstrap state instead of proceeding with a different endpoint or credential.
        /// </summary>
        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        /// <summary>The local maximum for FDO messages, in bytes.</summary>
        public const ushort MaxMessageSize = 8192;

        /// <summary>The Device information expected by the local manufacturing policy.</summary>
        private const string DeviceInfo = "opc-ua-onboarding-demo";

        /// <summary>HTTP in the RendezvousInfo protocol directive, not in an Owner address.</summary>
        private const uint RendezvousDirectiveHttp = 1;

        /// <summary>HTTPS in the Device RendezvousInfo protocol directive.</summary>
        private const uint RendezvousDirectiveHttps = 2;

        /// <summary>The sole permitted loopback endpoint for this run.</summary>
        private readonly Uri m_address;
        private readonly Uri m_deviceRendezvousAddress;
        private readonly Uri m_ownerAddress;
        private readonly IPAddress m_redirectAddress;
        private readonly ushort m_protocolVersion;

        /// <summary>The retained public attestation root certificate.</summary>
        private readonly byte[] m_rootDer;

        /// <summary>The manufacturing voucher signing key.</summary>
        private readonly ECDsa m_manufacturerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        /// <summary>The Device-only voucher MAC secret.</summary>
        private readonly byte[] m_voucherSecret = RandomNumberGenerator.GetBytes(32);

        /// <summary>The Device initialization reservation.</summary>
        private bool m_reserved;

        /// <summary>The manufacturer initialization reservation.</summary>
        private bool m_proposed;

        /// <summary>The staged Device initialization credential.</summary>
        private FdoDeviceInitializeCredential? m_staged;

        /// <summary>The installed Device initialization credential.</summary>
        private FdoDeviceInitializeCredential? m_installed;

        /// <summary>The voucher retained by the manufacturer.</summary>
        private FdoManufacturerInitializeVoucher? m_voucher;

        /// <summary>The single TO0 registration served to the Device.</summary>
        private FdoRendezvousRegistration? m_registration;
    }

    /// <summary>
    /// Carries independently verified Device, Owner and Rendezvous inputs into TO2.
    /// The Device verifies the signed redirect against the voucher Owner during TO2.
    /// </summary>
    internal sealed record BootstrappedDevice(
        FdoDeviceInitializeCredential Credential,
        FdoTransferredOwnershipVoucher Voucher,
        FdoDeviceRendezvousResult Redirect);
}
