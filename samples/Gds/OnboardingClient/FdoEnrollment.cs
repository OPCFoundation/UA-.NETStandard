// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Fdo.Enrollment;
using Fdo.Rendezvous;
using Fdo.Transport.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using Opc.Ua.Gds.Fdo;
using Opc.Ua.Security.Certificates;
using DeviceRegistrarTypeClient = Opc.Ua.Onboarding.DeviceRegistrarTypeClient;

namespace OnboardingClientSample
{
    /// <summary>
    /// Enrolls a provisioned FDO device before the sample connects to its OPC UA registrar.
    /// </summary>
    internal static class FdoEnrollment
    {
        /// <summary>
        /// Validates protocol-specific arguments before the host can open a connection.
        /// </summary>
        internal static Guid Configure(IConfiguration settings, IServiceCollection services)
        {
            string version = settings["fdoVersion"] ?? "2.0";
            if (version == "2.0")
            {
                Reject(settings, "fdoProvisioningDirectory", "fdoProvisioningRecord", "fdoJournalDirectory");
                _ = GetEndpoint(settings, "fdoRendezvous");
                _ = GetEndpoint(settings, "fdoOwner");
                _ = Require(settings, "fdoDeviceGuid");
                _ = Require(settings, "fdoManufacturerKeyHash");
                _ = Require(settings, "fdoAttestationStore");
                _ = Require(settings, "fdoAttestationThumbprint");
            }
            else if (version == "1.1")
            {
                Reject(settings, "fdoRendezvous", "fdoOwner", "fdoDeviceGuid", "fdoManufacturerKeyHash",
                    "fdoAttestationStore", "fdoAttestationThumbprint");
                string root = RequireAbsolutePath(settings, "fdoProvisioningDirectory");
                _ = RequireAbsolutePath(settings, "fdoJournalDirectory");
                _ = Require(settings, "fdoEnrollmentTrustedPath");
                _ = Require(settings, "fdoEnrollmentIssuerPath");
                if (!Guid.TryParse(Require(settings, "fdoProvisioningRecord"), out Guid recordId) ||
                    recordId == Guid.Empty)
                {
                    throw new ArgumentException("--fdoProvisioningRecord must be a nonempty GUID.");
                }
                services.AddSingleton<IFdo11InitialProvisioningProvider>(provider =>
                    new Fdo11SampleProvisioning(root, provider.GetRequiredService<ITelemetryContext>()));
                services.AddSingleton<Fdo11InstalledDeviceEnrollment>();
                return recordId;
            }
            else
            {
                throw new ArgumentException("--fdoVersion must be 1.1 or 2.0.");
            }
            return Guid.Empty;
        }

        /// <summary>
        /// Runs Device TO1 and TO2 against the configured deployment and installs the issued DCA credential.
        /// </summary>
        internal static async Task<ByteString> RunAsync(
            IConfiguration settings, IServiceProvider services, Guid initialRecordId, CancellationToken ct)
        {
            ApplicationConfiguration application = await services
                .GetRequiredService<IOpcUaApplicationConfigurationProvider>().GetAsync(ct).ConfigureAwait(false);
            ICertificateManager certificates = application.CertificateManager ??
                throw new InvalidOperationException("The DCA certificate manager is unavailable.");
            using CertificateEntry dcaKey = certificates.AcquireApplicationCertificateByType(
                ObjectTypeIds.RsaSha256ApplicationCertificateType) ??
                throw new InvalidOperationException("Provision a retained RSA DCA key pair in the application store.");
            ByteString csr = ByteString.From(
                DefaultCertificateFactory.Instance.CreateSigningRequest(dcaKey.Certificate));
            certificates.RegisterTrustList(s_enrollmentTrust, Require(settings, "fdoEnrollmentTrustedPath"),
                Require(settings, "fdoEnrollmentIssuerPath"));
            using TrustListData authority = await certificates
                .ReadTrustListAsync(s_enrollmentTrust, TrustListMasks.All, ct).ConfigureAwait(false);
            OnboardingDeviceCredentials credentials = services.GetRequiredService<OnboardingDeviceCredentials>();

            ByteString leaf;
            if (initialRecordId == Guid.Empty)
            {
                leaf = await Run20Async(settings, services, credentials, dcaKey.Certificate, authority, csr, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                using var store = new FileFdoEnrollmentReceiptStore(
                    RequireAbsolutePath(settings, "fdoJournalDirectory"));
                var journal = new FdoDeviceEnrollmentJournal(store);
                leaf = await services.GetRequiredService<Fdo11InstalledDeviceEnrollment>().RunAsync(
                    initialRecordId, s_metadata, csr,
                    (guid, token) => FdoDeviceEnrollmentSetup.CreateHandlerAsync(
                        credentials, dcaKey.Certificate, authority, guid, csr, journal: journal, ct: token), ct)
                    .ConfigureAwait(false);
                if (!await journal.MatchesCompletedInstallationAsync(csr, leaf, ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The FDO journal did not record the completed installation.");
                }
            }

            using CertificateEntry? active = certificates.AcquireApplicationCertificateByType(
                ObjectTypeIds.RsaSha256ApplicationCertificateType);
            if (active?.Certificate is not { HasPrivateKey: true } installed ||
                !installed.RawData.AsSpan().SequenceEqual(leaf.Span))
            {
                throw new InvalidOperationException("The FDO enrollment did not activate its exact DCA key pair.");
            }
            return leaf;
        }

        /// <summary>
        /// Calls GetManagers on the captured encrypted channel that actually presents the enrolled DCA leaf.
        /// </summary>
        internal static async Task<int> GetManagersAsync(
            ManagedSession session, ByteString leaf, ITelemetryContext telemetry, CancellationToken ct)
        {
            SessionRequestContext context = await SessionRequestContext.CaptureConfidentialAsync(session, ct)
                .ConfigureAwait(false);
            await using var lifetime = context.ConfigureAwait(false);
            if (leaf.IsEmpty || !leaf.Span.SequenceEqual(context.Session.TransportChannel.ClientChannelCertificate) ||
                context.Invalidated.IsCompleted)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed,
                    "The encrypted registrar session did not present the installed FDO DCA certificate.");
            }
            NodeId registrarId = ExpandedNodeId.ToNodeId(
                Opc.Ua.Onboarding.ObjectIds.DeviceRegistrar, context.Session.NamespaceUris);
            if (registrarId.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown, "The registrar node is not available.");
            }
            var registrar = new DeviceRegistrarTypeClient(context.Session, registrarId, telemetry);
            var managers = await registrar.GetManagersAsync(ct).ConfigureAwait(false);
            if (context.Invalidated.IsCompleted)
            {
                throw new ServiceResultException(StatusCodes.BadSecureChannelClosed,
                    "The enrolled DCA channel changed during GetManagers.");
            }
            return managers.Count;
        }

        private static async Task<ByteString> Run20Async(
            IConfiguration settings, IServiceProvider services, OnboardingDeviceCredentials credentials,
            Certificate dcaKey, TrustListData authority, ByteString csr, CancellationToken ct)
        {
            Uri rendezvous = GetEndpoint(settings, "fdoRendezvous");
            Uri owner = GetEndpoint(settings, "fdoOwner");
            byte[] deviceGuid = Convert.FromHexString(Require(settings, "fdoDeviceGuid"));
            if (deviceGuid.Length != 16)
            {
                throw new ArgumentException("--fdoDeviceGuid must contain the 16 wire-order bytes in hex.");
            }
            byte[] manufacturerHash = Convert.FromHexString(Require(settings, "fdoManufacturerKeyHash"));
            using ICertificateStore attestationStore = new CertificateStoreIdentifier(
                Require(settings, "fdoAttestationStore"), CertificateStoreType.Directory, noPrivateKeys: false)
                .OpenStore(services.GetRequiredService<ITelemetryContext>()) ??
                throw new InvalidOperationException("The FDO attestation store could not be opened.");
            using Certificate attestation = await attestationStore.LoadPrivateKeyAsync(
                Require(settings, "fdoAttestationThumbprint"), null, null,
                ObjectTypeIds.EccNistP256ApplicationCertificateType, null, ct).ConfigureAwait(false) ??
                throw new InvalidOperationException("The provisioned FDO attestation certificate was not found.");
            using ECDsa attestationKey = attestation.GetECDsaPrivateKey() ??
                throw new InvalidOperationException("The FDO attestation certificate has no ECDSA private key.");

            FdoDeviceEnrollmentHandler handler = await FdoDeviceEnrollmentSetup.CreateHandlerAsync(
                credentials, dcaKey, authority, ByteString.From(deviceGuid), csr, ct: ct)
                .ConfigureAwait(false);

            byte[] secret = Convert.FromBase64String(Environment.GetEnvironmentVariable("ONBOARDING_FDO_VOUCHER_SECRET")
                ?? throw new InvalidOperationException(
                    "Set ONBOARDING_FDO_VOUCHER_SECRET in the process environment."));
            try
            {
                if (secret.Length != 32)
                {
                    throw new ArgumentException("The provisioned FDO HMAC-SHA-256 secret must be 32 bytes.");
                }
                var lookup = new FdoDeviceRendezvousSession(new FdoDeviceRendezvousOptions
                {
                    DeviceGuid = deviceGuid,
                    AttestationKey = attestationKey,
                    MaxMessageSize = MaxMessageSize,
                    UseProvisionalPairedProfile = true
                });
                FdoDeviceRendezvousResult redirect = await FdoHttp.RunDeviceRendezvousAsync(
                    lookup, rendezvous, MaxMessageSize, ct).ConfigureAwait(false);
                using var device = new FdoDeviceSession(new FdoDeviceSessionOptions
                {
                    DeviceGuid = deviceGuid,
                    EncodedManufacturerKeyHash = manufacturerHash,
                    VoucherHmacAlgorithm = FdoDeviceHmacAlgorithm.HmacSha256,
                    VoucherHmacSecret = secret,
                    AttestationKey = attestationKey,
                    CertificateSigningRequest = csr.ToArray(),
                    KeyExchangeSuite = FdoPairedKeyExchangeSuite.Ecdh256,
                    CipherSuite = FdoPairedCipherSuite.A128Gcm,
                    RendezvousResult = redirect,
                    AllowRendezvousBypass = false,
                    AllowCredentialReuse = true,
                    UseProvisionalPairedProfile = true,
                    MaxMessageSize = MaxMessageSize,
                    MaxOwnerServiceInfoSize = 4096,
                    Metadata = s_metadata,
                    EnrollmentHandler = handler
                });
                FdoDeviceEnrollment enrolled = await FdoHttp.RunDeviceAsync(device, owner, MaxMessageSize, ct)
                    .ConfigureAwait(false);
                if (!device.DoneAckAuthenticated)
                {
                    throw new InvalidOperationException("The FDO Owner did not authenticate the completion.");
                }
                return ByteString.From(enrolled.Certificate.Span);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }

        private static void Reject(IConfiguration settings, params string[] keys)
        {
            foreach (string key in keys)
            {
                if (settings[key] != null)
                {
                    throw new ArgumentException($"--{key} is not valid for the selected FDO version.");
                }
            }
        }

        private static string RequireAbsolutePath(IConfiguration settings, string key)
        {
            string path = Require(settings, key);
            return Path.IsPathFullyQualified(path)
                ? path
                : throw new ArgumentException($"--{key} requires an absolute path.");
        }

        private static Uri GetEndpoint(IConfiguration settings, string key)
        {
            if (!Uri.TryCreate(Require(settings, key), UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)) ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new ArgumentException($"--{key} requires HTTPS or loopback HTTP without credentials or a query.");
            }
            return uri;
        }

        private static string Require(IConfiguration settings, string key)
        {
            string? value = settings[key];
            ArgumentException.ThrowIfNullOrWhiteSpace(value, "--" + key);
            return value;
        }

        private const ushort MaxMessageSize = 8192;
        private static readonly FdoDeviceMetadata s_metadata = new("sample", "sample", "1", "opcua-dca", ":", "sample");
        private static readonly TrustListIdentifier s_enrollmentTrust = new("FdoEnrollmentAuthorities");
    }
}
