// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// Compliance tests for the certificate audit test cases (AOSCET, ACU, ACR, ACM,
    /// ACI, ACDM) of the CU "Auditing Base" that need a server which really rejects a
    /// bad certificate. The server of this fixture does not accept untrusted
    /// certificates; its private PKI stores hold the CAs and CRLs of
    /// <see cref="CertificateAuditPki"/> and the certificate of the fixture's client.
    /// The CreateSession cases send the bad certificate as the clientCertificate
    /// parameter over a channel opened with a trusted one, because the server would
    /// already refuse the channel of the bad certificate.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Auditing")]
    [Category("AuditingBase")]
    [NonParallelizable]
    public class CertificateRejectionAuditComplianceTests : TestFixture
    {
        private static readonly (NodeId Type, string Name)[] s_fields =
        [
            (ObjectTypeIds.BaseEventType, BrowseNames.Message),
            (ObjectTypeIds.AuditCertificateEventType, BrowseNames.Certificate),
            (ObjectTypeIds.AuditCertificateDataMismatchEventType, BrowseNames.InvalidUri),
            (ObjectTypeIds.AuditCertificateDataMismatchEventType, BrowseNames.InvalidHostname),
            (ObjectTypeIds.AuditOpenSecureChannelEventType, BrowseNames.ClientCertificateThumbprint),
            (ObjectTypeIds.AuditCreateSessionEventType, BrowseNames.ClientCertificate)
        ];

        private CertificateAuditPki m_pki = null!;

        protected override void ConfigureServer(ApplicationConfiguration configuration)
        {
            configuration.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
        }

        [OneTimeSetUp]
        public async Task InstallCertificatesAsync()
        {
            m_pki = new CertificateAuditPki();
            SecurityConfiguration security = ServerFixture.Config.SecurityConfiguration;
            await m_pki.InstallAsync(security, Telemetry).ConfigureAwait(false);

            // trust the client of the fixture, which records the audit events.
            using ICertificateStore own = CertificateStoreIdentifier.CreateStore(
                CertificateStoreType.Directory, Telemetry);
            own.Open(ClientFixture.Config.SecurityConfiguration.ApplicationCertificates[0].StorePath!, true);
            using CertificateCollection certificates = await own.EnumerateAsync().ConfigureAwait(false);
            using ICertificateStore trusted = security.TrustedPeerCertificates!.OpenStore(Telemetry);
            foreach (Certificate certificate in certificates)
            {
                await CertificateAuditPki.AddAsync(trusted, certificate).ConfigureAwait(false);
            }
        }

        [OneTimeTearDown]
        public void DisposeCertificates()
        {
            m_pki?.Dispose();
        }

        [Test]
        [Property("Compliance", "Auditing Base | AOSCET-004")]
        [Property("Compliance", "Auditing Base | ACU-001")]
        public Task OpenSecureChannelWithUntrustedCertificateIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.Untrusted,
                ObjectTypeIds.AuditCertificateUntrustedEventType,
                StatusCodes.BadCertificateUntrusted);
        }

        /// <summary>
        /// The CA is in the issuer list, so the chain is complete, but issuer
        /// certificates grant no trust (Part 4 §6.1.3).
        /// </summary>
        [Test]
        [Property("Compliance", "Auditing Base | ACU-002")]
        public Task OpenSecureChannelWithUntrustedIssuerIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.UntrustedIssuer,
                ObjectTypeIds.AuditCertificateUntrustedEventType,
                StatusCodes.BadCertificateUntrusted);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACU-003")]
        public Task CreateSessionWithUntrustedCertificateIsAuditedAsync()
        {
            return AssertCreateSessionRejectedAsync(
                m_pki.Untrusted,
                CertificateAuditPki.Uri("Untrusted"),
                ObjectTypeIds.AuditCertificateUntrustedEventType,
                StatusCodes.BadCertificateUntrusted);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACU-004")]
        public Task CreateSessionWithUntrustedIssuerIsAuditedAsync()
        {
            return AssertCreateSessionRejectedAsync(
                m_pki.UntrustedIssuer,
                CertificateAuditPki.Uri("UntrustedIssuer"),
                ObjectTypeIds.AuditCertificateUntrustedEventType,
                StatusCodes.BadCertificateUntrusted);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACR-001")]
        public Task OpenSecureChannelWithRevokedCertificateIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.Revoked,
                ObjectTypeIds.AuditCertificateRevokedEventType,
                StatusCodes.BadCertificateRevoked);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACR-002")]
        public Task OpenSecureChannelWithRevokedIssuerIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.RevokedIssuer,
                ObjectTypeIds.AuditCertificateRevokedEventType,
                StatusCodes.BadCertificateIssuerRevoked);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACR-003")]
        public Task CreateSessionWithRevokedCertificateIsAuditedAsync()
        {
            return AssertCreateSessionRejectedAsync(
                m_pki.Revoked,
                CertificateAuditPki.Uri("Revoked"),
                ObjectTypeIds.AuditCertificateRevokedEventType,
                StatusCodes.BadCertificateRevoked);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACR-004")]
        public Task CreateSessionWithRevokedIssuerIsAuditedAsync()
        {
            return AssertCreateSessionRejectedAsync(
                m_pki.RevokedIssuer,
                CertificateAuditPki.Uri("RevokedIssuer"),
                ObjectTypeIds.AuditCertificateRevokedEventType,
                StatusCodes.BadCertificateIssuerRevoked);
        }

        /// <summary>
        /// The certificate is trusted, but its keyUsage is cRLSign and its
        /// extendedKeyUsage code signing.
        /// </summary>
        [Test]
        [Property("Compliance", "Auditing Base | ACM-001")]
        public Task OpenSecureChannelWithWrongKeyUsageIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.WrongKeyUsage,
                ObjectTypeIds.AuditCertificateMismatchEventType,
                StatusCodes.BadCertificateUseNotAllowed,
                StatusCodes.BadCertificateUseNotAllowed);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACM-002")]
        public Task OpenSecureChannelWithIssuerWithoutKeyCertSignIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.IssuerWithoutKeyCertSign,
                ObjectTypeIds.AuditCertificateMismatchEventType,
                StatusCodes.BadCertificateIssuerUseNotAllowed,
                StatusCodes.BadCertificateIssuerUseNotAllowed);
        }

        /// <summary>
        /// Same as ACM-002 for the certificate of an X509IdentityToken: the client
        /// gets Bad_IdentityTokenRejected, the reason is only in the audit event.
        /// </summary>
        [Test]
        [Property("Compliance", "Auditing Base | ACM-003")]
        public async Task ActivateSessionWithUserIssuerWithoutKeyCertSignIsAuditedAsync()
        {
            Certificate user = m_pki.UserIssuerWithoutKeyCertSign;
            await using AuditEventRecorder recorder = await StartRecorderAsync().ConfigureAwait(false);
            UserIdentity identity = await X509UserIdentityHelper.CreateAsync(user, Telemetry)
                .ConfigureAwait(false);

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                using ISession session = await OpenAuxSessionAsync(SecurityPolicies.Basic256Sha256, identity)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false))!;
            Assert.That(error.StatusCode.Code, Is.EqualTo(StatusCodes.BadIdentityTokenRejected.Code));

            await AssertCertificateEventAsync(
                recorder,
                user,
                ObjectTypeIds.AuditCertificateMismatchEventType,
                StatusCodes.BadCertificateIssuerUseNotAllowed).ConfigureAwait(false);
            List<AuditEventRecord> activations = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditActivateSessionEventType && e.Status == false)
                .ConfigureAwait(false);
            Assert.That(activations, Has.Count.EqualTo(1));
            Assert.That(activations[0].SourceName, Is.EqualTo("Session/ActivateSession"));
            Assert.That(activations[0].ClientUserId, Is.EqualTo(user.Subject));
        }

        /// <summary>
        /// The server validates the certificate offline although it names issuer and
        /// CRL URLs.
        /// </summary>
        [Test]
        public async Task OpenSecureChannelWithUnknownIssuerIsRejectedOfflineAsync()
        {
            await using var urls = new LoopbackConnectionCounter();
            using Certificate ca = CertificateBuilder.Create($"CN=Unknown CA, O={Guid.NewGuid():N}")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate certificate = CertificateBuilder.Create($"CN=Unknown Issuer, O={Guid.NewGuid():N}")
                .AddExtension(new X509SubjectAltNameExtension(
                    CertificateAuditPki.Uri("UnknownIssuer"), ["localhost"]))
                .AddExtension(new[] { $"http://{urls.Authority}/{Guid.NewGuid():N}" }
                    .BuildX509AuthorityInformationAccess($"http://{urls.Authority}/ocsp-{Guid.NewGuid():N}"))
                .AddExtension($"http://{urls.Authority}/{Guid.NewGuid():N}.crl"
                    .BuildX509CRLDistributionPoints())
                .SetIssuer(ca)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                await using RawClient raw = await RawClient.OpenAsync(this, certificate).ConfigureAwait(false);
            }).ConfigureAwait(false))!;
            Assert.That(error.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadSecurityChecksFailed));
            Assert.That(
                await urls.WaitForConnectionAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                Is.False,
                "The server opened a connection.");
        }

        /// <summary>
        /// The certificate is in the trust list, so its empty names are the only defect.
        /// </summary>
        [Test]
        [Property("Compliance", "Auditing Base | ACI-004")]
        public Task CreateSessionWithEmptySubjectAndSubjectAltNameIsAuditedAsync()
        {
            return AssertCreateSessionRejectedAsync(
                GetEmptyNamesOrIgnore(),
                CertificateAuditPki.Uri("EmptyNames"),
                ObjectTypeIds.AuditCertificateInvalidEventType,
                StatusCodes.BadCertificateInvalid);
        }

        [Test]
        [Property("Compliance", "Auditing Base | ACI-005")]
        [Property("Compliance", "Auditing Base | ACI-008")]
        public Task OpenSecureChannelWithEmptySubjectAndSubjectAltNameIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                GetEmptyNamesOrIgnore(),
                ObjectTypeIds.AuditCertificateInvalidEventType,
                StatusCodes.BadCertificateInvalid);
        }

        /// <summary>
        /// The CA of the certificate is trusted, but the signature is broken. The chain
        /// engine of macOS does not report the signature: it finds no issuer for the
        /// certificate, so the server refuses it with Bad_CertificateChainIncomplete.
        /// </summary>
        [Test]
        [Property("Compliance", "Auditing Base | AOSCET-003")]
        public Task OpenSecureChannelWithInvalidSignatureIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.BrokenSignature,
                ObjectTypeIds.AuditCertificateInvalidEventType,
                RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                    ? StatusCodes.BadCertificateChainIncomplete
                    : StatusCodes.BadCertificateInvalid);
        }

        /// <summary>
        /// "Security Certificate Validation" 040: the certificate is issued by the
        /// third CA of a chain; the server has the second and the third CA, but not
        /// the root.
        /// </summary>
        [Test]
        [Property("Compliance", "Auditing Base | ACI-009")]
        [Property("Compliance", "Security Certificate Validation | 040")]
        public Task OpenSecureChannelWithInaccessibleRootCaIsAuditedAsync()
        {
            return AssertOpenSecureChannelRejectedAsync(
                m_pki.RootMissing,
                ObjectTypeIds.AuditCertificateInvalidEventType,
                StatusCodes.BadCertificateChainIncomplete);
        }

        /// <summary>
        /// The URI in the certificate is malformed, so it cannot match the
        /// ApplicationUri of the client (Part 4 §6.1.3, "URI").
        /// </summary>
        /// <remarks>
        /// The test case expects both InvalidUri and InvalidHostname to be null.
        /// Part 5 §6.4.13 forbids that: "Either the InvalidHostname or InvalidUri
        /// shall be provided". InvalidUri is the URI that was passed in and does not
        /// match the certificate, here the one of the ApplicationDescription; the
        /// host name was not checked, so InvalidHostname is null.
        /// </remarks>
        [Test]
        [Property("Compliance", "Auditing Base | ACDM-003")]
        public async Task CreateSessionWithMalformedCertificateUriRaisesDataMismatchEventAsync()
        {
            Assert.That(
                X509Utils.GetApplicationUrisFromCertificate(m_pki.MalformedUri),
                Is.EqualTo(new[] { CertificateAuditPki.MalformedUriText }));
            Assert.That(
                Uri.TryCreate(CertificateAuditPki.MalformedUriText, UriKind.Absolute, out _), Is.False);

            string applicationUri = CertificateAuditPki.Uri("MalformedUri");
            AuditEventRecord ev = await AssertCreateSessionRejectedAsync(
                m_pki.MalformedUri,
                applicationUri,
                ObjectTypeIds.AuditCertificateDataMismatchEventType,
                StatusCodes.BadCertificateUriInvalid,
                StatusCodes.BadCertificateUriInvalid).ConfigureAwait(false);

            Assert.That(ev.Field(BrowseNames.InvalidUri).TryGetValue(out string? invalidUri), Is.True);
            Assert.That(invalidUri, Is.EqualTo(applicationUri));
            Assert.That(
                ev.Field(BrowseNames.InvalidHostname).TryGetValue(out string? host) ? host : null,
                Is.Null);
        }

        private Certificate GetEmptyNamesOrIgnore()
        {
            if (m_pki.EmptyNames == null)
            {
                Assert.Ignore("macOS cannot load a certificate with an empty Subject and SubjectAltName.");
            }
            return m_pki.EmptyNames!;
        }

        /// <summary>
        /// Opens a SecureChannel with <paramref name="certificate"/> and checks that it
        /// is refused and audited by the certificate event and a failed
        /// AuditOpenSecureChannelEventType. The client gets Bad_SecurityChecksFailed
        /// except for the checks whose reason Part 4 §6.1.3 lets the server report.
        /// </summary>
        private async Task AssertOpenSecureChannelRejectedAsync(
            Certificate certificate,
            NodeId eventType,
            StatusCode reason,
            StatusCode? clientStatus = null)
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync().ConfigureAwait(false);

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                await using RawClient raw = await RawClient.OpenAsync(this, certificate).ConfigureAwait(false);
            }).ConfigureAwait(false))!;
            Assert.That(
                error.StatusCode,
                Is.EqualTo(clientStatus ?? (StatusCode)StatusCodes.BadSecurityChecksFailed));

            await AssertCertificateEventAsync(recorder, certificate, eventType, reason).ConfigureAwait(false);
            AuditEventRecord channel = await AssertChannelEventAsync(recorder, certificate, false)
                .ConfigureAwait(false);
            Assert.That(Code(channel), Is.EqualTo(reason));
        }

        /// <summary>
        /// Passes <paramref name="certificate"/> to CreateSession and checks the
        /// status, the certificate event, the failed AuditCreateSessionEventType and
        /// the AuditOpenSecureChannelEventType of the channel.
        /// </summary>
        private async Task<AuditEventRecord> AssertCreateSessionRejectedAsync(
            Certificate certificate,
            string applicationUri,
            NodeId eventType,
            StatusCode reason,
            StatusCode? clientStatus = null)
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync().ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, m_pki.Trusted).ConfigureAwait(false);

            string entryId = "certificate-audit-" + Guid.NewGuid().ToString("N");
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(entryId, certificate, applicationUri)
                    .ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(
                error.StatusCode,
                Is.EqualTo(clientStatus ?? (StatusCode)StatusCodes.BadSecurityChecksFailed));

            AuditEventRecord ev = await AssertCertificateEventAsync(recorder, certificate, eventType, reason)
                .ConfigureAwait(false);

            List<AuditEventRecord> sessions = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditCreateSessionEventType &&
                    e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(sessions, Has.Count.EqualTo(1), "The rejected CreateSession is audited once.");
            Assert.That(sessions[0].Status, Is.False);
            Assert.That(sessions[0].SourceName, Is.EqualTo("Session/CreateSession"));
            Assert.That(
                sessions[0].Field(BrowseNames.ClientCertificate).TryGetValue(out ByteString sent), Is.True);
            Assert.That(sent.ToArray(), Is.EqualTo(certificate.RawData));

            await AssertChannelEventAsync(recorder, m_pki.Trusted, true).ConfigureAwait(false);
            return ev;
        }

        /// <summary>
        /// Checks that <paramref name="certificate"/> is reported exactly once for
        /// <paramref name="reason"/>. A platform chain engine may find further errors,
        /// which are reported in events with another status code.
        /// </summary>
        private static async Task<AuditEventRecord> AssertCertificateEventAsync(
            AuditEventRecorder recorder,
            Certificate certificate,
            NodeId eventType,
            StatusCode reason)
        {
            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == eventType && Code(e) == reason).ConfigureAwait(false);
            Assert.That(
                events,
                Has.Count.EqualTo(1),
                $"Expected {eventType} with {reason}; received: " +
                string.Join("; ", recorder.Received.Select(e => $"{e} {Code(e)}")));

            AuditEventRecord ev = events[0];
            Assert.That(ev.Status, Is.False);
            Assert.That(ev.SourceName, Is.EqualTo("Security/Certificate"));
            Assert.That(ev.Field(BrowseNames.Certificate).TryGetValue(out ByteString der), Is.True);
            Assert.That(der.ToArray(), Is.EqualTo(certificate.RawData));
            if (reason != StatusCodes.BadCertificateUriInvalid)
            {
                Assert.That(ev.Field(BrowseNames.Message).TryGetValue(out LocalizedText message), Is.True);
                Assert.That(message.Text, Is.Not.Null.And.Not.Empty, "The Message describes the failure.");
            }
            return ev;
        }

        private static async Task<AuditEventRecord> AssertChannelEventAsync(
            AuditEventRecorder recorder,
            Certificate certificate,
            bool succeeded)
        {
            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditOpenSecureChannelEventType &&
                    e.Field(BrowseNames.ClientCertificateThumbprint).TryGetValue(out string? thumbprint) &&
                    string.Equals(thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1), "One AuditOpenSecureChannelEvent per channel.");
            Assert.That(events[0].Status, Is.EqualTo(succeeded));
            Assert.That(events[0].SourceName, Is.EqualTo("SecureChannel/OpenSecureChannel"));
            Assert.That(events[0].ClientUserId, Is.EqualTo("System/OpenSecureChannel"));
            Assert.That(StatusCode.IsGood(Code(events[0])), Is.EqualTo(succeeded));
            return events[0];
        }

        private static StatusCode Code(AuditEventRecord ev)
        {
            return ev.StatusCodeId.TryGetValue(out StatusCode code) ? code : StatusCodes.Good;
        }

        private async Task<AuditEventRecorder> StartRecorderAsync()
        {
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            return await AuditEventRecorder.StartAsync(admin, true, s_fields).ConfigureAwait(false);
        }

        /// <summary>
        /// A SignAndEncrypt SecureChannel without a Session. The transport channel gets
        /// the certificate directly: the certificate stores of a client refuse to load a
        /// private key for some of the bad certificates.
        /// </summary>
        private sealed class RawClient : IAsyncDisposable
        {
            private readonly SessionClient m_client;
            private readonly string m_endpointUrl;

            private RawClient(SessionClient client, string endpointUrl)
            {
                m_client = client;
                m_endpointUrl = endpointUrl;
            }

            public static async Task<RawClient> OpenAsync(
                CertificateRejectionAuditComplianceTests fixture,
                Certificate certificate)
            {
                ArrayOf<EndpointDescription> endpoints = await fixture.ClientFixture
                    .GetEndpointsAsync(fixture.ServerUrl).ConfigureAwait(false);
                EndpointDescription endpoint = endpoints.ToArray()!.First(e =>
                    e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal) &&
                    e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
                var configuration = EndpointConfiguration.Create(fixture.ClientFixture.Config);
                configuration.OperationTimeout = 30000;
                var context = ServiceMessageContext.Create(fixture.Telemetry);

                var channel = new TcpTransportChannel(fixture.Telemetry);
                try
                {
                    // the channel disposes the certificates of its settings.
                    var settings = new TransportChannelSettings
                    {
                        Description = endpoint,
                        Configuration = configuration,
                        ClientCertificate = certificate.AddRef(),
                        ServerCertificate = Utils.ParseCertificateBlob(
                            endpoint.ServerCertificate, fixture.Telemetry),
                        CertificateValidator = fixture.ClientFixture.Config.CertificateManager,
                        NamespaceUris = context.NamespaceUris,
                        ServerUris = context.ServerUris,
                        Factory = context.Factory
                    };
                    await channel.OpenAsync(new Uri(endpoint.EndpointUrl!), settings, CancellationToken.None)
                        .ConfigureAwait(false);
                    return new RawClient(new SessionClient(channel, fixture.Telemetry), endpoint.EndpointUrl!);
                }
                catch
                {
                    channel.Dispose();
                    throw;
                }
            }

            public async Task<CreateSessionResponse> CreateSessionAsync(
                string auditEntryId,
                Certificate certificate,
                string applicationUri)
            {
                byte[] nonce = new byte[32];
                using (var random = RandomNumberGenerator.Create())
                {
                    random.GetBytes(nonce);
                }
                return await m_client.CreateSessionAsync(
                    new RequestHeader { AuditEntryId = auditEntryId },
                    new ApplicationDescription
                    {
                        ApplicationUri = applicationUri,
                        ApplicationName = new LocalizedText("CertificateAudit"),
                        ApplicationType = ApplicationType.Client
                    },
                    null,
                    m_endpointUrl,
                    "CertificateAudit",
                    ByteString.From(nonce),
                    ByteString.From(certificate.RawData),
                    10000,
                    0,
                    CancellationToken.None).ConfigureAwait(false);
            }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await m_client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    // best effort
                }
                m_client.Dispose();
            }
        }
    }
}
