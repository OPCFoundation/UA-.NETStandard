// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
    }
}
