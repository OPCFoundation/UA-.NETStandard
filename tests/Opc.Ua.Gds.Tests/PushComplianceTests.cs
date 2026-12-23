// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using OpcUa = Opc.Ua;
using X509ContentType = System.Security.Cryptography.X509Certificates.X509ContentType;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// End-to-end OPC 10000-12 Push Model checks that drive the
    /// ServerConfiguration and TrustList Methods of a running server over a
    /// secure channel with raw Method calls, so the exact operation status
    /// codes are verified. The cases come from the manual Push Model
    /// compliance test plan (CTT-style TrustList transactions, masked reads,
    /// cross-Session signing requests and certificate validation).
    /// </summary>
    [TestFixture]
    [Category("GDSPush")]
    [Category("GDS")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public partial class PushComplianceTests
    {
        private GlobalDiscoveryTestServer m_server;
        private ServerConfigurationPushTestClient m_pushClient;
        private ITelemetryContext m_telemetry;
        private TrustListDataType m_originalTrustList;
        private readonly List<ISession> m_sessions = [];

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_server = await TestUtils.StartGDSAsync(true, CertificateStoreType.Directory).ConfigureAwait(false);
            m_pushClient = new ServerConfigurationPushTestClient(true, m_telemetry);
            await m_pushClient.LoadClientConfigurationAsync(m_server.BasePort).ConfigureAwait(false);
            await m_pushClient.ConnectAsync(SecurityPolicies.Basic256Sha256).ConfigureAwait(false);

            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            m_originalTrustList = await ReadTrustListAsync(session, (uint)TrustListMasks.All).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            try
            {
                if (m_originalTrustList != null && m_pushClient != null)
                {
                    ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
                    await CancelChangesAsync(session).ConfigureAwait(false);
                    m_originalTrustList.SpecifiedLists = (uint)TrustListMasks.All;
                    await PushTrustListAsync(session, m_originalTrustList).ConfigureAwait(false);
                    await ApplyChangesAsync(session).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                await CloseSessionsAsync().ConfigureAwait(false);
                if (m_pushClient != null)
                {
                    await m_pushClient.DisconnectClientAsync().ConfigureAwait(false);
                    m_pushClient.Dispose();
                }
                if (m_server != null)
                {
                    await m_server.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            // Never leave a transaction pending for the next case.
            foreach (ISession session in m_sessions.Where(s => s.Connected))
            {
                await CancelChangesAsync(session).ConfigureAwait(false);
            }
            await CloseSessionsAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// TrustList transaction rules (OPC 10000-12 §7.8.2.5, §7.10.9):
        /// ApplyChanges is refused while the TrustList is open for writing,
        /// CloseAndUpdate reports ApplyChangesRequired, another Session cannot
        /// open the TrustList while the transaction is pending, and a second
        /// ApplyChanges has nothing to do.
        /// </summary>
        [Test]
        public async Task TrustListTransactionLifecycleAsync()
        {
            ISession owner = await OpenAdminSessionAsync().ConfigureAwait(false);
            TrustListTypeClient trustList = AppTrustList(owner);
            byte[] payload = Encode(owner, m_originalTrustList);

            uint handle = await trustList.OpenAsync(WriteEraseExisting).ConfigureAwait(false);
            await trustList.WriteAsync(handle, payload.ToByteString()).ConfigureAwait(false);
            await AssertStatusAsync(() => ApplyChangesAsync(owner), StatusCodes.BadInvalidState).ConfigureAwait(false);

            bool applyChangesRequired = await trustList.CloseAndUpdateAsync(handle).ConfigureAwait(false);
            Assert.That(applyChangesRequired, Is.True);

            ISession other = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate certificate = CreateSelfSigned();
            await AssertStatusAsync(
                () => AppTrustList(other).OpenAsync(WriteEraseExisting).AsTask(),
                StatusCodes.BadTransactionPending).ConfigureAwait(false);
            await AssertStatusAsync(
                () => AppTrustList(other).AddCertificateAsync(certificate.RawData.ToByteString(), true).AsTask(),
                StatusCodes.BadTransactionPending).ConfigureAwait(false);

            await ApplyChangesAsync(owner).ConfigureAwait(false);

            ISession afterApply = await OpenAdminSessionAsync().ConfigureAwait(false);
            await AssertStatusAsync(() => ApplyChangesAsync(afterApply), StatusCodes.BadNothingToDo).ConfigureAwait(false);
        }

        /// <summary>
        /// OPC 10000-20 §4.2.2: opening a file for writing that is already
        /// open returns Bad_NotWritable. OPC 10000-12 §7.8.2.6: AddCertificate
        /// returns Bad_NotWritable while the TrustList is open for reading and
        /// Bad_InvalidState while it is open for writing.
        /// </summary>
        [Test]
        public async Task OpenTrustListBlocksWritersAsync()
        {
            ISession reader = await OpenAdminSessionAsync().ConfigureAwait(false);
            ISession writer = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate cert = CreateSelfSigned();

            uint readHandle = await AppTrustList(reader).OpenWithMasksAsync((uint)TrustListMasks.All).ConfigureAwait(false);
            try
            {
                await AssertStatusAsync(
                    () => AppTrustList(writer).OpenAsync(WriteEraseExisting).AsTask(),
                    StatusCodes.BadNotWritable).ConfigureAwait(false);
                await AssertStatusAsync(
                    () => AppTrustList(writer).AddCertificateAsync(cert.RawData.ToByteString(), true).AsTask(),
                    StatusCodes.BadNotWritable).ConfigureAwait(false);
            }
            finally
            {
                await AppTrustList(reader).CloseAsync(readHandle).ConfigureAwait(false);
            }

            uint writeHandle = await AppTrustList(writer).OpenAsync(WriteEraseExisting).ConfigureAwait(false);
            try
            {
                await AssertStatusAsync(
                    () => AppTrustList(writer).AddCertificateAsync(cert.RawData.ToByteString(), true).AsTask(),
                    StatusCodes.BadInvalidState).ConfigureAwait(false);
            }
            finally
            {
                await AppTrustList(writer).CloseAsync(writeHandle).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// OPC 10000-12 §7.8.2.3: OpenWithMasks returns only the requested
        /// parts of the TrustList.
        /// </summary>
        [Test]
        public async Task OpenWithMasksReturnsOnlyTheRequestedListsAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate ca = CreateCa("CN=Push Masks CA");
            X509CRL crl = DefaultCertificateIssuer.Instance.RevokeCertificates(ca, null!, null!);
            using Certificate trusted = CreateSelfSigned();
            await PushTrustListAsync(session, new TrustListDataType
            {
                SpecifiedLists = (uint)TrustListMasks.All,
                TrustedCertificates = new[] { trusted.RawData.ToByteString() },
                TrustedCrls = default,
                IssuerCertificates = new[] { ca.RawData.ToByteString() },
                IssuerCrls = new[] { crl.RawData.ToByteString() }
            }).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);
            session = await OpenAdminSessionAsync().ConfigureAwait(false);

            foreach (TrustListMasks mask in new[]
            {
                TrustListMasks.TrustedCertificates,
                TrustListMasks.IssuerCertificates,
                TrustListMasks.IssuerCrls,
                TrustListMasks.TrustedCertificates | TrustListMasks.IssuerCertificates,
                TrustListMasks.None
            })
            {
                TrustListDataType read = await ReadTrustListAsync(session, (uint)mask).ConfigureAwait(false);
                Assert.That(read.SpecifiedLists, Is.EqualTo((uint)mask), mask.ToString());
                Assert.That(read.TrustedCertificates.Count > 0, Is.EqualTo(mask.HasFlag(TrustListMasks.TrustedCertificates)), mask.ToString());
                Assert.That(read.IssuerCertificates.Count > 0, Is.EqualTo(mask.HasFlag(TrustListMasks.IssuerCertificates)), mask.ToString());
                Assert.That(read.IssuerCrls.Count > 0, Is.EqualTo(mask.HasFlag(TrustListMasks.IssuerCrls)), mask.ToString());
                Assert.That(read.TrustedCrls.Count, Is.Zero, mask.ToString());
            }
        }

        /// <summary>
        /// Re-adding a trusted certificate succeeds and the following
        /// ApplyChanges commits (it used to fail with a bare Bad status because
        /// the store refused the second copy). A PEM encoded certificate is
        /// accepted and stored as DER.
        /// </summary>
        [Test]
        public async Task AddCertificateDuplicateAndPemCommitAsync()
        {
            using Certificate cert = CreateSelfSigned();
            using Certificate pemCert = CreateSelfSigned();

            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            await AppTrustList(session).AddCertificateAsync(cert.RawData.ToByteString(), true).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            await AppTrustList(session).AddCertificateAsync(cert.RawData.ToByteString(), true).ConfigureAwait(false);
            byte[] pem = Encoding.ASCII.GetBytes(
                "-----BEGIN CERTIFICATE-----\n" +
                Convert.ToBase64String(pemCert.RawData, Base64FormattingOptions.InsertLineBreaks) +
                "\n-----END CERTIFICATE-----\n");
            await AppTrustList(session).AddCertificateAsync(pem.ToByteString(), true).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            TrustListDataType read = await ReadTrustListAsync(session, (uint)TrustListMasks.TrustedCertificates)
                .ConfigureAwait(false);
            Assert.That(read.TrustedCertificates.ToArray()!.Count(c => c.ToArray().AsSpan().SequenceEqual(cert.RawData)), Is.EqualTo(1));
            Assert.That(read.TrustedCertificates.ToArray()!.Any(c => c.ToArray().AsSpan().SequenceEqual(pemCert.RawData)), Is.True);
        }

        /// <summary>
        /// OPC 10000-12 §7.8.2.5: a CRL that is not issued by a CA of the new
        /// TrustList is rejected by CloseAndUpdate.
        /// </summary>
        [Test]
        public async Task CloseAndUpdateRejectsCrlOfUnknownIssuerAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate ca = CreateCa("CN=Push Known CA");
            using Certificate unknownCa = CreateCa("CN=Push Unknown CRL CA");
            X509CRL unknownCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(unknownCa, null!, null!);

            await AssertStatusAsync(
                () => PushTrustListAsync(session, new TrustListDataType
                {
                    SpecifiedLists = (uint)(TrustListMasks.TrustedCertificates | TrustListMasks.TrustedCrls),
                    TrustedCertificates = new[] { ca.RawData.ToByteString() },
                    TrustedCrls = new[] { unknownCrl.RawData.ToByteString() }
                }),
                StatusCodes.BadCertificateInvalid).ConfigureAwait(false);
        }

        /// <summary>
        /// OPC 10000-12 §7.10.5: the issuers of a new certificate must already
        /// be in the TrustList; a certificate of an unknown CA is rejected even
        /// when the CA is passed as IssuerCertificates.
        /// </summary>
        [Test]
        public async Task UpdateCertificateRejectsCertificateOfUnknownIssuerAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate unknownCa = CreateCa("CN=Push Update Unknown CA");
            using Certificate certificate = await CreateServerCertificateAsync(session, unknownCa).ConfigureAwait(false);

            await AssertStatusAsync(
                () => ServerConfiguration(session).UpdateCertificateAsync(
                    AppGroup(session),
                    RsaType(session),
                    certificate.RawData.ToByteString(),
                    new[] { unknownCa.RawData.ToByteString() },
                    "PFX",
                    certificate.Export(X509ContentType.Pfx).ToByteString()).AsTask(),
                StatusCodes.BadCertificateChainIncomplete).ConfigureAwait(false);
        }

        /// <summary>
        /// OPC 10000-12 §7.10.10: the key pair generated by CreateSigningRequest
        /// is available to UpdateCertificate from another Session of the same
        /// administrator.
        /// </summary>
        [Test]
        public async Task SigningRequestKeyIsUsableFromAnotherSessionAsync()
        {
            ISession first = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate ca = CreateCa("CN=Push Cross Session CA");
            X509CRL crl = DefaultCertificateIssuer.Instance.RevokeCertificates(ca, null!, null!);
            TrustListDataType withCa = await ReadTrustListAsync(first, (uint)TrustListMasks.All).ConfigureAwait(false);
            withCa.SpecifiedLists = (uint)TrustListMasks.All;
            withCa.TrustedCertificates = withCa.TrustedCertificates.AddItem(ca.RawData.ToByteString());
            withCa.TrustedCrls = withCa.TrustedCrls.AddItem(crl.RawData.ToByteString());
            await PushTrustListAsync(first, withCa).ConfigureAwait(false);
            await ApplyChangesAsync(first).ConfigureAwait(false);

            first = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate current = Certificate.FromRawData(
                first.ConfiguredEndpoint.Description.ServerCertificate);
            ByteString csr = await ServerConfiguration(first).CreateSigningRequestAsync(
                AppGroup(first),
                RsaType(first),
                current.Subject,
                true,
                CreateNonce(32).ToByteString()).ConfigureAwait(false);
            var request = new Pkcs10CertificationRequest(csr.ToArray());
            Assert.That(request.Verify(), Is.True);
            using Certificate signed = CertificateBuilder.Create(request.Subject)
                .AddExtension(new X509SubjectAltNameExtension(
                    m_server.Config.ApplicationUri!,
                    X509Utils.GetDomainsFromCertificate(current).ToArray()!))
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(12)
                .SetIssuer(ca)
                .SetRSAPublicKey(request.SubjectPublicKeyInfo)
                .CreateForRSA();

            ISession second = await OpenAdminSessionAsync().ConfigureAwait(false);
            bool applyChangesRequired = await ServerConfiguration(second).UpdateCertificateAsync(
                AppGroup(second),
                RsaType(second),
                signed.RawData.ToByteString(),
                default,
                null!,
                default).ConfigureAwait(false);
            Assert.That(applyChangesRequired, Is.True);
            await CancelChangesAsync(second).ConfigureAwait(false);
        }

        /// <summary>
        /// OPC 10000-12 §7.10.10: a regenerated key pair requires a Nonce of at
        /// least 32 bytes.
        /// </summary>
        [TestCase(0)]
        [TestCase(16)]
        [TestCase(31)]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-004")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-005")]
        [Property("Compliance", "GDS Certificate Manager Push Model | 012")]
        [Property("Compliance", "GDS Certificate Manager Push Model | 013")]
        public async Task SigningRequestWithRegeneratedKeyRequiresLongNonceAsync(int nonceLength)
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate current = Certificate.FromRawData(
                session.ConfiguredEndpoint.Description.ServerCertificate);
            ByteString nonce = nonceLength == 0 ? default : CreateNonce(nonceLength).ToByteString();

            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    AppGroup(session), RsaType(session), current.Subject, true, nonce).AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
        }

        /// <summary>
        /// OPC 10000-12 §7.8.2.7: a CA that is still needed to validate an
        /// issuer of the TrustList cannot be removed; removing a CA removes its
        /// CRLs as well.
        /// </summary>
        [Test]
        public async Task RemoveCertificateProtectsChainsAndRemovesCrlsAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate root = CreateCa("CN=Push Remove Root");
            X509CRL rootCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(root, null!, null!);
            using Certificate intermediate = CertificateBuilder
                .Create("CN=Push Remove Intermediate " + Guid.NewGuid().ToString("N")[..8])
                .SetCAConstraint(0)
                .SetIssuer(root)
                .SetRSAKeySize(2048)
                .CreateForRSA();
            X509CRL intermediateCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(intermediate, null!, null!);
            await PushTrustListAsync(session, new TrustListDataType
            {
                SpecifiedLists = (uint)TrustListMasks.All,
                TrustedCertificates = new[] { root.RawData.ToByteString() },
                TrustedCrls = new[] { rootCrl.RawData.ToByteString() },
                IssuerCertificates = new[] { intermediate.RawData.ToByteString() },
                IssuerCrls = new[] { intermediateCrl.RawData.ToByteString() }
            }).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            await AssertStatusAsync(
                () => AppTrustList(session).RemoveCertificateAsync(root.Thumbprint, true).AsTask(),
                StatusCodes.BadCertificateChainIncomplete).ConfigureAwait(false);

            await AppTrustList(session).RemoveCertificateAsync(intermediate.Thumbprint, false).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            TrustListDataType read = await ReadTrustListAsync(session, (uint)TrustListMasks.All).ConfigureAwait(false);
            Assert.That(read.IssuerCertificates.Count, Is.Zero);
            Assert.That(read.IssuerCrls.Count, Is.Zero, "the CRLs of the removed CA must be removed as well");
            Assert.That(read.TrustedCertificates.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// OPC 10000-12 §7.10.3: one ServerConfiguration instance is a
        /// HasComponent of the Server Object, is a ServerConfigurationType,
        /// and has the mandatory Properties and Methods; its CertificateGroups
        /// contain the DefaultApplicationGroup with a TrustList and
        /// CertificateTypes.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 001")]
        public async Task ServerConfigurationInformationModelAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);

            ArrayOf<ReferenceDescription> serverChildren = await BrowseAsync(
                session, OpcUa.ObjectIds.Server, OpcUa.ReferenceTypeIds.HasComponent).ConfigureAwait(false);
            ReferenceDescription[] configurations = serverChildren.ToArray()!
                .Where(r => r.BrowseName.Name == OpcUa.BrowseNames.ServerConfiguration)
                .ToArray();
            Assert.That(configurations, Has.Length.EqualTo(1));
            Assert.That(
                ExpandedNodeId.ToNodeId(configurations[0].TypeDefinition, session.NamespaceUris),
                Is.EqualTo(OpcUa.ObjectTypeIds.ServerConfigurationType));

            ArrayOf<ReferenceDescription> children = await BrowseAsync(
                session, OpcUa.ObjectIds.ServerConfiguration, OpcUa.ReferenceTypeIds.HierarchicalReferences)
                .ConfigureAwait(false);
            string[] names = children.ToArray()!.Select(r => r.BrowseName.Name!).ToArray();
            Assert.That(names, Is.SupersetOf(new[]
            {
                OpcUa.BrowseNames.CertificateGroups,
                OpcUa.BrowseNames.ServerCapabilities,
                OpcUa.BrowseNames.SupportedPrivateKeyFormats,
                OpcUa.BrowseNames.MaxTrustListSize,
                OpcUa.BrowseNames.MulticastDnsEnabled,
                OpcUa.BrowseNames.UpdateCertificate,
                OpcUa.BrowseNames.ApplyChanges,
                OpcUa.BrowseNames.CreateSigningRequest,
                OpcUa.BrowseNames.GetRejectedList
            }));

            ArrayOf<ReferenceDescription> groups = await BrowseAsync(
                session, OpcUa.ObjectIds.ServerConfiguration_CertificateGroups,
                OpcUa.ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false);
            Assert.That(
                groups.ToArray()!.Select(r => r.BrowseName.Name),
                Does.Contain(OpcUa.BrowseNames.DefaultApplicationGroup));

            ArrayOf<ReferenceDescription> appGroup = await BrowseAsync(
                session, OpcUa.ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup,
                OpcUa.ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false);
            Assert.That(
                appGroup.ToArray()!.Select(r => r.BrowseName.Name),
                Is.SupersetOf(new[] { OpcUa.BrowseNames.TrustList, OpcUa.BrowseNames.CertificateTypes }));
        }

        /// <summary>
        /// A Session without administrative rights can browse to the
        /// ServerConfiguration Object and its immediate children.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 002")]
        public async Task NonAdministratorCanBrowseServerConfigurationAsync()
        {
            ISession session = await OpenSessionAsync(m_pushClient.AppUser).ConfigureAwait(false);
            Assert.That(session.Identity.TokenType, Is.Not.EqualTo(UserTokenType.UserName));

            ArrayOf<ReferenceDescription> serverChildren = await BrowseAsync(
                session, OpcUa.ObjectIds.Server, OpcUa.ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false);
            Assert.That(
                serverChildren.ToArray()!.Select(r => r.BrowseName.Name),
                Does.Contain(OpcUa.BrowseNames.ServerConfiguration));

            ArrayOf<ReferenceDescription> children = await BrowseAsync(
                session, OpcUa.ObjectIds.ServerConfiguration, OpcUa.ReferenceTypeIds.HierarchicalReferences)
                .ConfigureAwait(false);
            Assert.That(
                children.ToArray()!.Select(r => r.BrowseName.Name),
                Is.SupersetOf(new[]
                {
                    OpcUa.BrowseNames.CertificateGroups,
                    OpcUa.BrowseNames.ServerCapabilities,
                    OpcUa.BrowseNames.SupportedPrivateKeyFormats
                }));
        }

        /// <summary>
        /// OPC 10000-12 §7.10.3: ServerCapabilities, SupportedPrivateKeyFormats,
        /// MaxTrustListSize and MulticastDnsEnabled are readable and match
        /// the server configuration; MulticastDnsEnabled is read-only here and
        /// reflects that the GDS test server does not announce over mDNS.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 003")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 010")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 012")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 013")]
        public async Task ServerConfigurationPropertiesAreReadableAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);

            DataValue capabilities = await session.ReadValueAsync(
                OpcUa.VariableIds.ServerConfiguration_ServerCapabilities).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(capabilities.StatusCode), Is.True);
            Assert.That(capabilities.WrappedValue.TryGetValue(out ArrayOf<string> _), Is.True);

            DataValue formats = await session.ReadValueAsync(
                OpcUa.VariableIds.ServerConfiguration_SupportedPrivateKeyFormats).ConfigureAwait(false);
            Assert.That(formats.WrappedValue.TryGetValue(out ArrayOf<string> keyFormats), Is.True);
            Assert.That(keyFormats.ToArray(), Is.SubsetOf(s_privateKeyFormats));
            Assert.That(keyFormats.Count, Is.GreaterThan(0));

            DataValue maxTrustListSize = await session.ReadValueAsync(
                OpcUa.VariableIds.ServerConfiguration_MaxTrustListSize).ConfigureAwait(false);
            Assert.That(maxTrustListSize.WrappedValue.TryGetValue(out uint maxSize), Is.True);
            // MaxTrustListSize 0 is configured, the server advertises its
            // enforced safety ceiling instead of "unlimited".
            Assert.That(maxSize, Is.GreaterThan(0u));

            DataValue multicast = await session.ReadValueAsync(
                OpcUa.VariableIds.ServerConfiguration_MulticastDnsEnabled).ConfigureAwait(false);
            Assert.That(multicast.WrappedValue.TryGetValue(out bool multicastEnabled), Is.True);
            Assert.That(multicastEnabled, Is.False, "the GDS test server has no mDNS announcer");
        }

        /// <summary>
        /// OPC 10000-12 §7.10.10: CreateSigningRequest returns a verifiable
        /// PKCS #10 request for every CertificateType of every
        /// CertificateGroup, keeping the current subject when none is given.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 006")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 022")]
        public async Task SigningRequestForEveryCertificateGroupAndTypeAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            ArrayOf<ReferenceDescription> groups = await BrowseAsync(
                session, OpcUa.ObjectIds.ServerConfiguration_CertificateGroups,
                OpcUa.ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false);
            int requests = 0;
            foreach (ReferenceDescription group in groups.ToArray()!)
            {
                var groupId = ExpandedNodeId.ToNodeId(group.NodeId, session.NamespaceUris);
                ArrayOf<ReferenceDescription> members = await BrowseAsync(
                    session, groupId, OpcUa.ReferenceTypeIds.HasProperty).ConfigureAwait(false);
                ReferenceDescription? types = members.ToArray()!
                    .FirstOrDefault(r => r.BrowseName.Name == OpcUa.BrowseNames.CertificateTypes);
                if (types == null)
                {
                    continue;
                }
                DataValue typesValue = await session.ReadValueAsync(
                    ExpandedNodeId.ToNodeId(types.NodeId, session.NamespaceUris)).ConfigureAwait(false);
                if (!typesValue.WrappedValue.TryGetValue(out ArrayOf<NodeId> certificateTypes))
                {
                    continue;
                }
                foreach (NodeId certificateType in certificateTypes.ToArray()!)
                {
                    if (CryptoUtils.GetCurveFromCertificateTypeId(certificateType) != null)
                    {
                        // ECC requests are covered by PushTest per curve.
                        continue;
                    }
                    ByteString csr = await ServerConfiguration(session).CreateSigningRequestAsync(
                        groupId, certificateType, null!, false, default).ConfigureAwait(false);
                    var request = new Pkcs10CertificationRequest(csr.ToArray());
                    Assert.That(request.Verify(), Is.True, $"{group.BrowseName} {certificateType}");
                    requests++;
                }
            }
            Assert.That(requests, Is.GreaterThan(0));
        }

        /// <summary>
        /// OPC 10000-12 §7.10.10: CreateSigningRequest rejects a CertificateTypeId
        /// that is not a certificate type, an unknown CertificateGroupId and a
        /// SubjectName that is not a distinguished name with Bad_InvalidArgument.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-001")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-002")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-003")]
        public async Task SigningRequestRejectsInvalidArgumentsAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    default, OpcUa.ObjectIds.Server, null!, false, default).AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    OpcUa.ObjectIds.Server, RsaType(session), null!, false, default).AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    default, RsaType(session), "Lorem Ipsum\u00e4", false, default).AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
        }

        /// <summary>
        /// CreateSigningRequest with a regenerated key, called 100 times, keeps
        /// returning valid requests and does not change the certificate the
        /// server uses until UpdateCertificate/ApplyChanges.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-006")]
        public async Task RepeatedSigningRequestsKeepTheCurrentCertificateAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            ByteString before = session.ConfiguredEndpoint.Description.ServerCertificate;
            for (int ii = 0; ii < 100; ii++)
            {
                // CertificateTypeId has no default (OPC 10000-12 §7.10.10) and the
                // DefaultApplicationGroup has several types, so it is passed.
                ByteString csr = await ServerConfiguration(session).CreateSigningRequestAsync(
                    default, RsaType(session), null!, true, CreateNonce(32).ToByteString()).ConfigureAwait(false);
                Assert.That(new Pkcs10CertificationRequest(csr.ToArray()).Verify(), Is.True, $"request {ii}");
            }
            await CancelChangesAsync(session).ConfigureAwait(false);

            ISession reconnected = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate current = Certificate.FromRawData(reconnected.ConfiguredEndpoint.Description.ServerCertificate);
            using Certificate original = Certificate.FromRawData(before);
            Assert.That(current.Thumbprint, Is.EqualTo(original.Thumbprint));
        }

        /// <summary>
        /// OPC 10000-12 §7.10.5: UpdateCertificate rejects a certificate with a
        /// broken signature, and a new certificate with a key pair the server
        /// does not hold when no private key is passed. The current certificate
        /// stays in use.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 018")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-008")]
        public async Task UpdateCertificateIntegrityChecksAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate current = Certificate.FromRawData(session.ConfiguredEndpoint.Description.ServerCertificate);

            // Self-signed with a new key, but no private key passed: the server
            // cannot use it (Err-008).
            using Certificate newKey = CreateServerSelfSigned(current, DateTime.UtcNow.AddDays(-1), 12, null);
            ServiceResultException? noKey = await CatchAsync(
                () => ServerConfiguration(session).UpdateCertificateAsync(
                    AppGroup(session), RsaType(session), newKey.RawData.ToByteString(), default, null!, default)
                .AsTask()).ConfigureAwait(false);
            Assert.That(noKey, Is.Not.Null);
            TestContext.Out.WriteLine("no private key: " + noKey!.StatusCode);

            // Same certificate with one byte of the signature flipped (018 step 3).
            byte[] tampered = newKey.RawData.ToArray();
            tampered[^5] ^= 0xFF;
            ServiceResultException? badSignature = await CatchAsync(
                () => ServerConfiguration(session).UpdateCertificateAsync(
                    AppGroup(session), RsaType(session), tampered.ToByteString(), default,
                    "PFX", newKey.Export(X509ContentType.Pfx).ToByteString()).AsTask()).ConfigureAwait(false);
            Assert.That(badSignature, Is.Not.Null);
            TestContext.Out.WriteLine("bad signature: " + badSignature!.StatusCode);

            await CancelChangesAsync(session).ConfigureAwait(false);
            ISession reconnected = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate after = Certificate.FromRawData(reconnected.ConfiguredEndpoint.Description.ServerCertificate);
            Assert.That(after.Thumbprint, Is.EqualTo(current.Thumbprint));
        }

        /// <summary>
        /// OPC 10000-12 §7.10.5: a certificate issued by an intermediate CA is
        /// accepted with its issuer chain when the TrustList holds the chain,
        /// and rejected when the issuers are missing or wrong and the
        /// intermediate is not in the TrustList.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 021")]
        public async Task UpdateCertificateWithMultiLevelChainAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate root = CreateCa("CN=Push Chain Root");
            using Certificate intermediate = CreateIntermediate(root, "CN=Push Chain Intermediate");
            await TrustChainAsync(session, root, intermediate).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate leaf = await CreateServerCertificateAsync(session, intermediate).ConfigureAwait(false);
            bool applyChangesRequired = await ServerConfiguration(session).UpdateCertificateAsync(
                AppGroup(session),
                RsaType(session),
                leaf.RawData.ToByteString(),
                new[] { intermediate.RawData.ToByteString(), root.RawData.ToByteString() },
                "PFX",
                leaf.Export(X509ContentType.Pfx).ToByteString()).ConfigureAwait(false);
            Assert.That(applyChangesRequired, Is.True);
            await CancelChangesAsync(session).ConfigureAwait(false);
        }

        /// <summary>
        /// The multi-level negative cases: without IssuerCertificates, or with
        /// an unrelated CA as IssuerCertificates, the chain of a certificate
        /// issued by an intermediate that is not in the TrustList is incomplete
        /// and UpdateCertificate fails; the certificate stays unchanged.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-009")]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-010")]
        public async Task UpdateCertificateWithMissingOrWrongIssuersFailsAsync(bool wrongIssuers)
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate root = CreateCa("CN=Push Missing Root");
            using Certificate intermediate = CreateIntermediate(root, "CN=Push Missing Intermediate");
            using Certificate unrelated = CreateCa("CN=Push Unrelated CA");
            await TrustChainAsync(session, root, null).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate current = Certificate.FromRawData(session.ConfiguredEndpoint.Description.ServerCertificate);
            using Certificate leaf = await CreateServerCertificateAsync(session, intermediate).ConfigureAwait(false);
            ArrayOf<ByteString> issuers = wrongIssuers
                ? new ArrayOf<ByteString>(new[] { unrelated.RawData.ToByteString() })
                : default;
            ServiceResultException? error = await CatchAsync(
                () => ServerConfiguration(session).UpdateCertificateAsync(
                    AppGroup(session),
                    RsaType(session),
                    leaf.RawData.ToByteString(),
                    issuers,
                    "PFX",
                    leaf.Export(X509ContentType.Pfx).ToByteString()).AsTask()).ConfigureAwait(false);
            Assert.That(error, Is.Not.Null);
            Assert.That(
                error!.StatusCode,
                Is.AnyOf(StatusCodes.BadCertificateChainIncomplete, StatusCodes.BadSecurityChecksFailed),
                error.Message);

            await CancelChangesAsync(session).ConfigureAwait(false);
            ISession reconnected = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate after = Certificate.FromRawData(reconnected.ConfiguredEndpoint.Description.ServerCertificate);
            Assert.That(after.Thumbprint, Is.EqualTo(current.Thumbprint));
        }

        /// <summary>
        /// OPC 10000-12 §7.8.2: writing more than MaxTrustListSize bytes into
        /// the TrustList fails with Bad_RequestTooLarge and leaves the
        /// TrustList unchanged. Exactly MaxTrustListSize bytes are accepted.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | Err-007")]
        public async Task WritingMoreThanMaxTrustListSizeFailsAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            DataValue maxValue = await session.ReadValueAsync(
                OpcUa.VariableIds.ServerConfiguration_MaxTrustListSize).ConfigureAwait(false);
            Assert.That(maxValue.WrappedValue.TryGetValue(out uint maxSize), Is.True);
            Assert.That(maxSize, Is.GreaterThan(0u));

            TrustListDataType before = await ReadTrustListAsync(session, (uint)TrustListMasks.All).ConfigureAwait(false);
            TrustListTypeClient trustList = AppTrustList(session);
            uint handle = await trustList.OpenAsync(WriteEraseExisting).ConfigureAwait(false);
            ServiceResultException? error = null;
            try
            {
                long remaining = maxSize;
                while (remaining > 0)
                {
                    byte[] chunk = new byte[Math.Min(remaining, 256 * 1024)];
                    await trustList.WriteAsync(handle, chunk.ToByteString()).ConfigureAwait(false);
                    remaining -= chunk.Length;
                }
                error = await CatchAsync(
                    () => trustList.WriteAsync(handle, new byte[1].ToByteString()).AsTask()).ConfigureAwait(false);
            }
            finally
            {
                await trustList.CloseAsync(handle).ConfigureAwait(false);
            }
            Assert.That(error, Is.Not.Null, "writing past MaxTrustListSize must fail");
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadRequestTooLarge), error.Message);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            TrustListDataType read = await ReadTrustListAsync(session, (uint)TrustListMasks.All).ConfigureAwait(false);
            Assert.That(read.TrustedCertificates.Count, Is.EqualTo(before.TrustedCertificates.Count));
            Assert.That(read.IssuerCertificates.Count, Is.EqualTo(before.IssuerCertificates.Count));
        }

        /// <summary>
        /// OPC 10000-12 §7.10.12: a client certificate the server rejected is
        /// returned by GetRejectedList.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 023")]
        public async Task GetRejectedListReturnsARejectedClientCertificateAsync()
        {
            // The GDS test server auto-accepts untrusted client certificates, so
            // place a rejected certificate in its rejected store the way the
            // certificate validator does (RejectedCertificateRetentionTests
            // covers the validator side).
            using Certificate rejectedCertificate = CreateSelfSigned();
            CertificateStoreIdentifier rejectedStore =
                m_server.Config.SecurityConfiguration.RejectedCertificateStore!;
            using (ICertificateStore store = rejectedStore.OpenStore(m_telemetry))
            {
                await store.AddAsync(rejectedCertificate).ConfigureAwait(false);
            }

            ISession admin = await OpenAdminSessionAsync().ConfigureAwait(false);
            ArrayOf<ByteString> rejected = await ServerConfiguration(admin).GetRejectedListAsync().ConfigureAwait(false);
            Assert.That(
                rejected.ToArray()!.Any(c => c.ToArray().AsSpan().SequenceEqual(rejectedCertificate.RawData)),
                Is.True,
                "the rejected certificate must be in the rejected list");
        }

        private async Task TrustChainAsync(ISession session, Certificate root, Certificate? intermediate)
        {
            X509CRL rootCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(root, null!, null!);
            TrustListDataType trustList = await ReadTrustListAsync(session, (uint)TrustListMasks.All).ConfigureAwait(false);
            trustList.SpecifiedLists = (uint)TrustListMasks.All;
            trustList.TrustedCertificates = trustList.TrustedCertificates.AddItem(root.RawData.ToByteString());
            trustList.TrustedCrls = trustList.TrustedCrls.AddItem(rootCrl.RawData.ToByteString());
            if (intermediate != null)
            {
                X509CRL intermediateCrl = DefaultCertificateIssuer.Instance.RevokeCertificates(intermediate, null!, null!);
                trustList.IssuerCertificates = trustList.IssuerCertificates.AddItem(intermediate.RawData.ToByteString());
                trustList.IssuerCrls = trustList.IssuerCrls.AddItem(intermediateCrl.RawData.ToByteString());
            }
            await PushTrustListAsync(session, trustList).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);
        }

        private Certificate CreateServerSelfSigned(Certificate current, DateTime notBefore, int months, string? host)
        {
            string[] domains = host != null
                ? new[] { host }
                : X509Utils.GetDomainsFromCertificate(current).ToArray()!;
            return CertificateBuilder.Create(current.SubjectName)
                .AddExtension(new X509SubjectAltNameExtension(m_server.Config.ApplicationUri!, domains))
                .SetNotBefore(notBefore)
                .SetLifeTime((ushort)months)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static Certificate CreateIntermediate(Certificate root, string subject)
        {
            return CertificateBuilder
                .Create(subject + " " + Guid.NewGuid().ToString("N")[..8])
                .SetCAConstraint(0)
                .SetIssuer(root)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private async Task<ISession> OpenSessionAsync(IUserIdentity identity)
        {
            var factory = new DefaultSessionFactory(m_telemetry);
            ISession session = await factory.CreateAsync(
                m_pushClient.Config,
                m_pushClient.PushClient.Endpoint!,
                false,
                false,
                "PushComplianceTests",
                60000,
                identity,
                default,
                CancellationToken.None).ConfigureAwait(false);
            m_sessions.Add(session);
            return session;
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseAsync(
            ISession session, NodeId nodeId, NodeId referenceTypeId)
        {
            BrowseResponse response = await session.BrowseAsync(
                null,
                null,
                0,
                new[]
                {
                    new BrowseDescription
                    {
                        NodeId = nodeId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = referenceTypeId,
                        IncludeSubtypes = true,
                        NodeClassMask = 0,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True, nodeId.ToString());
            return response.Results[0].References;
        }

        private static async Task<ServiceResultException?> CatchAsync(Func<Task> call)
        {
            try
            {
                await call().ConfigureAwait(false);
                return null;
            }
            catch (ServiceResultException ex)
            {
                return ex;
            }
        }

        private static readonly string[] s_privateKeyFormats = ["PFX", "PEM"];

        private const byte WriteEraseExisting = (byte)((int)OpenFileMode.Write | (int)OpenFileMode.EraseExisting);

        private async Task<ISession> OpenAdminSessionAsync()
        {
            ConfiguredEndpoint endpoint = m_pushClient.PushClient.Endpoint!;
            var factory = new DefaultSessionFactory(m_telemetry);
            ISession session = await factory.CreateAsync(
                m_pushClient.Config,
                endpoint!,
                false,
                false,
                "PushComplianceTests",
                60000,
                m_pushClient.SysAdminUser,
                default,
                CancellationToken.None).ConfigureAwait(false);
            if (!session.Factory.ContainsEncodeableType(OpcUa.DataTypeIds.TrustListDataType))
            {
                session.Factory.Builder.AddOpcUaGds().Commit();
            }
            m_sessions.Add(session);
            return session;
        }

        private async Task CloseSessionsAsync()
        {
            foreach (ISession session in m_sessions)
            {
                try
                {
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // a session dropped by ApplyChanges cannot be closed cleanly
                }
                session.Dispose();
            }
            m_sessions.Clear();
        }

        private TrustListTypeClient AppTrustList(ISession session)
        {
            return new TrustListTypeClient(
                session,
                ExpandedNodeId.ToNodeId(
                    OpcUa.ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList,
                    session.NamespaceUris),
                m_telemetry);
        }

        private ServerConfigurationTypeClient ServerConfiguration(ISession session)
        {
            return new ServerConfigurationTypeClient(
                session,
                ExpandedNodeId.ToNodeId(OpcUa.ObjectIds.ServerConfiguration, session.NamespaceUris),
                m_telemetry);
        }

        private static NodeId AppGroup(ISession session)
        {
            return ExpandedNodeId.ToNodeId(
                OpcUa.ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup,
                session.NamespaceUris);
        }

        private static NodeId RsaType(ISession session)
        {
            return ExpandedNodeId.ToNodeId(
                OpcUa.ObjectTypeIds.RsaSha256ApplicationCertificateType,
                session.NamespaceUris);
        }

        private Task ApplyChangesAsync(ISession session)
        {
            return ServerConfiguration(session).ApplyChangesAsync().AsTask();
        }

        private async Task CancelChangesAsync(ISession session)
        {
            try
            {
                await ServerConfiguration(session).CancelChangesAsync().ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // nothing to cancel
            }
        }

        private async Task PushTrustListAsync(ISession session, TrustListDataType trustList)
        {
            TrustListTypeClient client = AppTrustList(session);
            uint handle = await client.OpenAsync(WriteEraseExisting).ConfigureAwait(false);
            try
            {
                await client.WriteAsync(handle, Encode(session, trustList).ToByteString()).ConfigureAwait(false);
            }
            catch
            {
                await client.CloseAsync(handle).ConfigureAwait(false);
                throw;
            }
            await client.CloseAndUpdateAsync(handle).ConfigureAwait(false);
        }

        private async Task<TrustListDataType> ReadTrustListAsync(ISession session, uint masks)
        {
            TrustListTypeClient client = AppTrustList(session);
            uint handle = await client.OpenWithMasksAsync(masks).ConfigureAwait(false);
            using var stream = new MemoryStream();
            try
            {
                while (true)
                {
                    ByteString chunk = await client.ReadAsync(handle, 4096).ConfigureAwait(false);
                    if (chunk.IsEmpty)
                    {
                        break;
                    }
                    stream.Write(chunk.ToArray(), 0, chunk.Length);
                }
            }
            finally
            {
                await client.CloseAsync(handle).ConfigureAwait(false);
            }
            stream.Position = 0;
            var trustList = new TrustListDataType();
            using var decoder = new BinaryDecoder(stream, session.MessageContext);
            trustList.Decode(decoder);
            return trustList;
        }

        private static byte[] Encode(ISession session, TrustListDataType trustList)
        {
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, session.MessageContext, true))
            {
                encoder.WriteEncodeable(null, trustList);
            }
            return stream.ToArray();
        }

        private async Task<Certificate> CreateServerCertificateAsync(ISession session, Certificate issuer)
        {
            using Certificate current = Certificate.FromRawData(
                session.ConfiguredEndpoint.Description.ServerCertificate);
            await Task.CompletedTask.ConfigureAwait(false);
            return CertificateBuilder.Create(current.SubjectName)
                .AddExtension(new X509SubjectAltNameExtension(
                    m_server.Config.ApplicationUri!,
                    X509Utils.GetDomainsFromCertificate(current).ToArray()!))
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(12)
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static byte[] CreateNonce(int length)
        {
            byte[] nonce = new byte[length];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(nonce);
            return nonce;
        }

        private static Certificate CreateSelfSigned()
        {
            return CertificateBuilder
                .Create("CN=Push Compliance " + Guid.NewGuid().ToString("N")[..8])
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static Certificate CreateCa(string subject)
        {
            return CertificateBuilder
                .Create(subject + " " + Guid.NewGuid().ToString("N")[..8])
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static async Task AssertStatusAsync(Func<Task> call, StatusCode expected)
        {
            ServiceResultException? error = null;
            try
            {
                await call().ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                error = ex;
            }
            Assert.That(error, Is.Not.Null, $"expected {expected}");
            Assert.That(error.StatusCode, Is.EqualTo(expected), error.Message);
        }
    }
}
