// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Security.Certificates;
using OpcUa = Opc.Ua;
using X509ContentType = System.Security.Cryptography.X509Certificates.X509ContentType;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Test cases of the website CU "GDS Certificate Manager Push Model"
    /// (test suite 3335) that the ordered <see cref="PushTest"/> sequence does
    /// not already cover.
    /// </summary>
    public partial class PushComplianceTests
    {
        private const string PushCu = "GDS Certificate Manager Push Model | ";

        private static readonly string[] s_serverConfigurationMembers =
        [
            "CertificateGroups", "ServerCapabilities", "SupportedPrivateKeyFormats", "MaxTrustListSize",
            "MulticastDnsEnabled", "UpdateCertificate", "ApplyChanges", "CreateSigningRequest", "GetRejectedList"
        ];

        [Test]
        [Property("Compliance", PushCu + "001")]
        public async Task AdministratorSessionOverSecureChannelSeesServerConfigurationAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            Assert.That(session.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            NodeId serverConfiguration = ExpandedNodeId.ToNodeId(OpcUa.ObjectIds.ServerConfiguration, session.NamespaceUris);
            BrowseResponse response = await session.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = serverConfiguration,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            string[] names = response.Results[0].References.ToArray()!.Select(r => r.BrowseName.Name).ToArray()!;
            Assert.That(names, Is.SupersetOf(s_serverConfigurationMembers));

            // The administrator may call the Methods.
            await ServerConfiguration(session).GetRejectedListAsync().ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", PushCu + "005")]
        public async Task UpdatedCertificateIsNotUsedBeforeApplyChangesAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate ca = CreateCa("CN=Push No Apply CA");
            X509CRL crl = DefaultCertificateIssuer.Instance.RevokeCertificates(ca, null!, null!);
            TrustListDataType withCa = await ReadTrustListAsync(session, (uint)TrustListMasks.All).ConfigureAwait(false);
            withCa.SpecifiedLists = (uint)TrustListMasks.All;
            withCa.TrustedCertificates = withCa.TrustedCertificates.AddItem(ca.RawData.ToByteString());
            withCa.TrustedCrls = withCa.TrustedCrls.AddItem(crl.RawData.ToByteString());
            await PushTrustListAsync(session, withCa).ConfigureAwait(false);
            await ApplyChangesAsync(session).ConfigureAwait(false);

            session = await OpenAdminSessionAsync().ConfigureAwait(false);
            ByteString before = session.ConfiguredEndpoint.Description.ServerCertificate;
            using Certificate signed = await CreateServerCertificateAsync(session, ca).ConfigureAwait(false);
            bool applyChangesRequired = await ServerConfiguration(session).UpdateCertificateAsync(
                AppGroup(session),
                RsaType(session),
                signed.RawData.ToByteString(),
                default,
                "PFX",
                signed.Export(X509ContentType.Pfx).ToByteString()).ConfigureAwait(false);
            Assert.That(applyChangesRequired, Is.True);

            ISession other = await OpenAdminSessionAsync().ConfigureAwait(false);
            Assert.That(
                other.ConfiguredEndpoint.Description.ServerCertificate.ToArray(),
                Is.EqualTo(before.ToArray()),
                "the new certificate must not be used until ApplyChanges is called");
            await CancelChangesAsync(session).ConfigureAwait(false);
        }

        /// <summary>
        /// OPC 10000-12 §7.10.2, §7.10.5, §7.10.9: the certificate issued for a signing request
        /// with default arguments is used for new connections once the Session that updated it
        /// calls ApplyChanges, and not before. Another Session cannot apply it.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 005")]
        public async Task UpdatedCertificateIsUsedAfterApplyChangesOfItsSessionAsync()
        {
            ISession owner = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate ca = CreateCa("CN=Push Apply CA");
            await TrustChainAsync(owner, ca, null).ConfigureAwait(false);
            X509CRL crl = DefaultCertificateIssuer.Instance.RevokeCertificates(ca, null!, null!);
            CertificateStoreIdentifier clientStore = m_pushClient.Config.SecurityConfiguration.TrustedPeerCertificates;
            using (ICertificateStore store = clientStore.OpenStore(m_telemetry))
            {
                await store.AddAsync(ca).ConfigureAwait(false);
                await store.AddCRLAsync(crl).ConfigureAwait(false);
            }

            using Certificate original = await ReadServerCertificateAsync().ConfigureAwait(false);
            try
            {
                owner = await OpenAdminSessionAsync().ConfigureAwait(false);
                ByteString csr = await ServerConfiguration(owner).CreateSigningRequestAsync(
                    default, RsaType(owner), null!, false, default).ConfigureAwait(false);
                var request = new Pkcs10CertificationRequest(csr.ToArray());
                Assert.That(request.Verify(), Is.True);
                using Certificate issued = CertificateBuilder.Create(request.Subject)
                    .AddExtension(new X509SubjectAltNameExtension(
                        m_server.Config.ApplicationUri!,
                        X509Utils.GetDomainsFromCertificate(original).ToArray()!))
                    .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                    .SetLifeTime(12)
                    .SetIssuer(ca)
                    .SetRSAPublicKey(request.SubjectPublicKeyInfo)
                    .CreateForRSA();
                Assert.That(issued.Thumbprint, Is.Not.EqualTo(original.Thumbprint));

                bool applyChangesRequired = await ServerConfiguration(owner).UpdateCertificateAsync(
                    default,
                    RsaType(owner),
                    issued.RawData.ToByteString(),
                    new[] { ca.RawData.ToByteString() },
                    null!,
                    default).ConfigureAwait(false);
                Assert.That(applyChangesRequired, Is.True);

                using (Certificate pending = await ReadServerCertificateAsync().ConfigureAwait(false))
                {
                    Assert.That(pending.Thumbprint, Is.EqualTo(original.Thumbprint), "used before ApplyChanges");
                }
                ISession other = await OpenAdminSessionAsync().ConfigureAwait(false);
                await AssertStatusAsync(() => ApplyChangesAsync(other), StatusCodes.BadSessionIdInvalid)
                    .ConfigureAwait(false);
                using (Certificate pending = await ReadServerCertificateAsync().ConfigureAwait(false))
                {
                    Assert.That(pending.Thumbprint, Is.EqualTo(original.Thumbprint), "applied by another Session");
                }

                await ApplyChangesAsync(owner).ConfigureAwait(false);
                await WaitForServerCertificateAsync(issued).ConfigureAwait(false);
            }
            finally
            {
                // the other cases of the fixture use the original certificate, which has the same key
                using (Certificate current = await ReadServerCertificateAsync().ConfigureAwait(false))
                {
                    if (current.Thumbprint != original.Thumbprint)
                    {
                        ISession restore = await OpenAdminSessionAsync().ConfigureAwait(false);
                        await ServerConfiguration(restore).UpdateCertificateAsync(
                            default,
                            RsaType(restore),
                            original.RawData.ToByteString(),
                            default,
                            null!,
                            default).ConfigureAwait(false);
                        await ApplyChangesAsync(restore).ConfigureAwait(false);
                        await WaitForServerCertificateAsync(original).ConfigureAwait(false);
                    }
                }
                using ICertificateStore store = clientStore.OpenStore(m_telemetry);
                await store.DeleteCRLAsync(crl).ConfigureAwait(false);
                await store.DeleteAsync(ca.Thumbprint).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", PushCu + "007")]
        public async Task CreateSigningRequestForEveryGroupAndCertificateTypeAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            NodeId groups = ExpandedNodeId.ToNodeId(
                OpcUa.ObjectIds.ServerConfiguration_CertificateGroups, session.NamespaceUris);
            BrowseResponse response = await session.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = groups,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            int requests = 0;
            foreach (ReferenceDescription group in response.Results[0].References.ToArray()!)
            {
                NodeId groupId = ExpandedNodeId.ToNodeId(group.NodeId, session.NamespaceUris);
                BrowsePathResult path = (await session.TranslateBrowsePathsToNodeIdsAsync(
                    null,
                    new BrowsePath[]
                    {
                        new()
                        {
                            StartingNode = groupId,
                            RelativePath = new RelativePath(new QualifiedName("CertificateTypes"))
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false)).Results[0];
                DataValue types = await session.ReadValueAsync(
                    ExpandedNodeId.ToNodeId(path.Targets[0].TargetId, session.NamespaceUris)).ConfigureAwait(false);
                types.WrappedValue.TryGetValue(out ArrayOf<NodeId> typeIds);
                foreach (NodeId typeId in typeIds.ToArray()!)
                {
                    ByteString csr = await ServerConfiguration(session).CreateSigningRequestAsync(
                        groupId, typeId, null!, false, default).ConfigureAwait(false);
                    Assert.That(csr.IsEmpty, Is.False, group.BrowseName.Name + " " + typeId);
#if NETFRAMEWORK
                    // ECDSA CSR verification needs .NET 8 or later.
                    var request = new Pkcs10CertificationRequest(csr.ToArray());
                    Assert.That(request.Subject, Is.Not.Null);
#else
                    Assert.That(new Pkcs10CertificationRequest(csr.ToArray()).Verify(), Is.True);
#endif
                    requests++;
                }
            }
            Assert.That(requests, Is.GreaterThan(1), "the server has more than one certificate type");
        }

        [Test]
        [Property("Compliance", PushCu + "009")]
        [Property("Compliance", PushCu + "010")]
        public async Task CreateSigningRequestWithNodeOfWrongTypeIsRejectedAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            NodeId server = ExpandedNodeId.ToNodeId(OpcUa.ObjectIds.Server, session.NamespaceUris);
            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    AppGroup(session), server, null!, false, default).AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    server, RsaType(session), null!, false, default).AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", PushCu + "011")]
        public async Task CreateSigningRequestWithInvalidSubjectNameIsRejectedAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            await AssertStatusAsync(
                () => ServerConfiguration(session).CreateSigningRequestAsync(
                    AppGroup(session), RsaType(session), "Lorem Ipsum dolor sit amet, blah blah", false, default)
                    .AsTask(),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", PushCu + "014")]
        public async Task RepeatedSigningRequestsWithNewKeysAsync()
        {
            ISession session = await OpenAdminSessionAsync().ConfigureAwait(false);
            using Certificate current = Certificate.FromRawData(
                session.ConfiguredEndpoint.Description.ServerCertificate);
            for (int i = 0; i < 100; i++)
            {
                ByteString csr = await ServerConfiguration(session).CreateSigningRequestAsync(
                    AppGroup(session), RsaType(session), current.Subject, true, CreateNonce(32).ToByteString())
                    .ConfigureAwait(false);
                Assert.That(csr.IsEmpty, Is.False, "iteration " + i);
            }

            // Nothing was applied: the server still uses its certificate.
            ISession other = await OpenAdminSessionAsync().ConfigureAwait(false);
            Assert.That(
                other.ConfiguredEndpoint.Description.ServerCertificate.ToArray(),
                Is.EqualTo(session.ConfiguredEndpoint.Description.ServerCertificate.ToArray()));
        }

        /// <summary>
        /// Gets the certificate the server advertises now and uses it for the next connections.
        /// </summary>
        private async Task<Certificate> ReadServerCertificateAsync()
        {
            ConfiguredEndpoint endpoint = m_pushClient.PushClient.Endpoint!;
            await endpoint.UpdateFromServerAsync(m_telemetry).ConfigureAwait(false);
            return Utils.ParseCertificateBlob(endpoint.Description.ServerCertificate, m_telemetry);
        }

        /// <summary>
        /// Waits until a new secure channel and Session use the certificate. The server applies
        /// it after the response of ApplyChanges and may interrupt connections meanwhile.
        /// </summary>
        private async Task WaitForServerCertificateAsync(Certificate expected)
        {
            // The endpoint can advertise the new certificate before the server closes old channels.
            // Finish that work before restoring the original certificate or starting another test.
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await m_server.Server.CurrentInstance.ServerConfiguration!
                .DrainPendingApplyChangesAsync(drain.Token).ConfigureAwait(false);
            var timeout = Stopwatch.StartNew();
            string? last = null;
            while (timeout.Elapsed < TimeSpan.FromSeconds(60))
            {
                try
                {
                    using Certificate current = await ReadServerCertificateAsync().ConfigureAwait(false);
                    last = current.Thumbprint;
                    if (last == expected.Thumbprint)
                    {
                        // CreateSession fails unless the server presents the same certificate
                        await OpenAdminSessionAsync().ConfigureAwait(false);
                        return;
                    }
                }
                catch (ServiceResultException ex)
                {
                    last = ex.Message;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            Assert.Fail($"The server does not use the certificate {expected.Thumbprint}: {last}");
        }
    }
}
