// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Gds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Test cases of the website CU "GDS Certificate Manager Pull Model"
    /// (OPC 10000-12 §7.9, test suite 3335). They call the CertificateDirectory
    /// Methods with raw Call requests, so the exact operation status codes are
    /// checked. The GDS approves requests automatically.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    [Category("GDSPull")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class GdsPullModelComplianceTests
    {
        private const string Cu = "GDS Certificate Manager Pull Model | ";
        private const string HttpsGroupId = "DefaultHttpsGroup";
        private static readonly string[] s_exampleSubjectFields = ["CN=CTT", "O=Example"];

        private GlobalDiscoveryTestServer m_server;
        private GlobalDiscoveryTestClient m_admin;
        private GlobalDiscoveryTestClient m_user;
        private ITelemetryContext m_telemetry;
        private NodeId m_serverAppId;
        private NodeId m_clientAppId;
        private string m_serverAppUri;
        private NodeId m_defaultGroupId;
        private NodeId m_httpsGroupId;
        private NodeId m_rsaTypeId;
        private NodeId m_httpsTypeId;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_server = await TestUtils.StartGDSAsync(
                true,
                additionalCertGroups:
                [
                    new CertificateGroupConfiguration
                    {
                        Id = HttpsGroupId,
                        CertificateTypes = [nameof(Ua.ObjectTypeIds.HttpsCertificateType)],
                        SubjectName = "CN=GDS Test Https CA, O=OPC Foundation",
                        BaseStorePath = Path.Combine(Path.GetTempPath(), "OPC", "GDS", "CA", "pull-compliance-https"),
                        DefaultCertificateHashSize = 256,
                        DefaultCertificateKeySize = 2048,
                        DefaultCertificateLifetime = 12,
                        CACertificateHashSize = 256,
                        CACertificateKeySize = 2048,
                        CACertificateLifetime = 60
                    }
                ]).ConfigureAwait(false);

            m_admin = await ConnectAsync(admin: true).ConfigureAwait(false);
            m_user = await ConnectAsync(admin: false).ConfigureAwait(false);

            ISession session = Admin;
            m_defaultGroupId = ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups_DefaultApplicationGroup, session.NamespaceUris);
            m_httpsGroupId = ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups_DefaultHttpsGroup, session.NamespaceUris);
            m_rsaTypeId = ExpandedNodeId.ToNodeId(
                Ua.ObjectTypeIds.RsaSha256ApplicationCertificateType, session.NamespaceUris);
            m_httpsTypeId = ExpandedNodeId.ToNodeId(
                Ua.ObjectTypeIds.HttpsCertificateType, session.NamespaceUris);

            string suffix = Guid.NewGuid().ToString("N")[..8];
            m_serverAppUri = "urn:localhost:opcfoundation.org:PullCompliance:Server:" + suffix;
            m_serverAppId = await RegisterAsync(new ApplicationRecordDataType
            {
                ApplicationUri = m_serverAppUri,
                ApplicationType = ApplicationType.Server,
                ApplicationNames = [new LocalizedText("en-US", "Pull Compliance Server " + suffix)],
                ProductUri = "http://opcfoundation.org/UA/PullCompliance",
                DiscoveryUrls = ["opc.tcp://localhost:48999/PullCompliance" + suffix, "https://localhost:48443/PullCompliance" + suffix],
                ServerCapabilities = ["DA"]
            }).ConfigureAwait(false);
            m_clientAppId = await RegisterAsync(new ApplicationRecordDataType
            {
                ApplicationUri = "urn:localhost:opcfoundation.org:PullCompliance:Client:" + suffix,
                ApplicationType = ApplicationType.Client,
                ApplicationNames = [new LocalizedText("en-US", "Pull Compliance Client " + suffix)],
                ProductUri = "http://opcfoundation.org/UA/PullCompliance"
            }).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            foreach (GlobalDiscoveryTestClient client in new[] { m_user, m_admin })
            {
                if (client != null)
                {
                    await client.DisconnectClientAsync().ConfigureAwait(false);
                    client.Dispose();
                }
            }
            if (m_server != null)
            {
                await m_server.DisposeAsync().ConfigureAwait(false);
            }
        }

        private ISession Admin => m_admin.GDSClient.Session!;

        [Test]
        [Property("Compliance", Cu + "IM-001")]
        [Property("Compliance", "Global Discovery Server Profile | 000")]
        public async Task DirectoryRootExposesTheCertificateDirectoryModelAsync()
        {
            NodeId directory = ExpandedNodeId.ToNodeId(ObjectIds.Directory, Admin.NamespaceUris);
            Node node = await Admin.ReadNodeAsync(directory).ConfigureAwait(false);
            Assert.That(node.NodeClass, Is.EqualTo(NodeClass.Object));
            Assert.That(node.BrowseName.Name, Is.EqualTo("Directory"));

            ReferenceDescription typeDefinition = await BrowseSingleAsync(
                directory, ReferenceTypeIds.HasTypeDefinition).ConfigureAwait(false);
            Assert.That(
                ExpandedNodeId.ToNodeId(typeDefinition.NodeId, Admin.NamespaceUris),
                Is.EqualTo(ExpandedNodeId.ToNodeId(ObjectTypeIds.CertificateDirectoryType, Admin.NamespaceUris)));

            HashSet<string> names = (await BrowseAllAsync(directory).ConfigureAwait(false))
                .Select(r => r.BrowseName.Name!)
                .ToHashSet(StringComparer.Ordinal);
            foreach (string expected in new[]
            {
                "Applications", "FindApplications", "RegisterApplication", "UpdateApplication",
                "UnregisterApplication", "GetApplication", "QueryApplications", "QueryServers",
                "CertificateGroups", "StartSigningRequest", "StartNewKeyPairRequest", "FinishRequest",
                "GetCertificateGroups", "GetTrustList", "GetCertificateStatus", "RevokeCertificate",
                "CheckRevocationStatus", "GetCertificates"
            })
            {
                Assert.That(names, Does.Contain(expected), expected);
            }
        }

        [Test]
        [Property("Compliance", Cu + "IM-002")]
        public async Task CertificateGroupsFolderHoldsTheGroupsWithTrustListAndTypesAsync()
        {
            NodeId folder = ExpandedNodeId.ToNodeId(
                ObjectIds.Directory_CertificateGroups, Admin.NamespaceUris);
            ReferenceDescription[] groups = await BrowseAllAsync(folder, ReferenceTypeIds.HierarchicalReferences)
                .ConfigureAwait(false);
            Assert.That(groups.Select(g => g.BrowseName.Name), Does.Contain("DefaultApplicationGroup"));
            Assert.That(groups.Select(g => g.BrowseName.Name), Does.Contain("DefaultHttpsGroup"));

            foreach (ReferenceDescription group in groups)
            {
                NodeId groupId = ExpandedNodeId.ToNodeId(group.NodeId, Admin.NamespaceUris);
                ReferenceDescription[] children = await BrowseAllAsync(groupId).ConfigureAwait(false);
                ReferenceDescription? types = children.SingleOrDefault(c => c.BrowseName.Name == "CertificateTypes");
                Assert.That(types, Is.Not.Null, group.BrowseName.Name);
                Assert.That(children.Any(c => c.BrowseName.Name == "TrustList"), Is.True, group.BrowseName.Name);
                DataValue value = await Admin.ReadValueAsync(
                    ExpandedNodeId.ToNodeId(types!.NodeId, Admin.NamespaceUris)).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(value.StatusCode), Is.True);
                Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<NodeId> typeIds), Is.True);
                Assert.That(typeIds.Count, Is.GreaterThan(0), group.BrowseName.Name);
            }
        }

        [Test]
        [Property("Compliance", Cu + "SSR-001")]
        public async Task StartSigningRequestWithDefaultGroupAndTypeIssuesCertificateAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            NodeId requestId = await StartSigningRequestAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, CreateCsr(key, ["localhost"])).ConfigureAwait(false);

            (ByteString certificate, ByteString privateKey, ArrayOf<ByteString> issuers) =
                await FinishAsync(m_serverAppId, requestId).ConfigureAwait(false);
            Assert.That(privateKey.IsEmpty, Is.True, "a signing request returns no private key");
            Assert.That(issuers.Count, Is.GreaterThan(0));
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            Assert.That(X509Utils.GetApplicationUrisFromCertificate(issued), Does.Contain(m_serverAppUri));
            Assert.That(issued.GetRSAPublicKey()!.ExportParameters(false).Modulus,
                Is.EqualTo(key.GetRSAPublicKey()!.ExportParameters(false).Modulus),
                "the GDS signs the key of the CSR");
        }

        [Test]
        [Property("Compliance", Cu + "SSR-002")]
        [Property("Compliance", Cu + "SSR-004")]
        public async Task StartSigningRequestSucceedsForEveryCertificateGroupAsync()
        {
            CallMethodResult groups = await CallAsync(
                Admin, MethodIds.Directory_GetCertificateGroups, new Variant(m_serverAppId)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(groups.StatusCode), Is.True, groups.StatusCode.ToString());
            Assert.That(groups.OutputArguments[0].TryGetValue(out ArrayOf<NodeId> groupIds), Is.True);
            Assert.That(groupIds.Count, Is.GreaterThan(1), "the test GDS has several groups");

            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            NodeId requestId = await StartSigningRequestAsync(
                m_serverAppId, m_httpsGroupId, NodeId.Null, CreateCsr(key, ["localhost"])).ConfigureAwait(false);
            (ByteString certificate, _, _) = await FinishAsync(m_serverAppId, requestId).ConfigureAwait(false);
            Assert.That(certificate.IsEmpty, Is.False);
        }

        [Test]
        [Property("Compliance", Cu + "SSR-003")]
        public async Task StartSigningRequestWithUnknownGroupIsRejectedAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, m_serverAppId, new NodeId(Guid.NewGuid(), 2), NodeId.Null, CreateCsr(key, ["localhost"]))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-005")]
        public async Task StartSigningRequestWithRandomCsrIsRejectedAsync()
        {
            byte[] random = new byte[512];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(random);
            }
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, random).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-006")]
        public async Task StartSigningRequestWithEmptyCsrIsRejectedAsync()
        {
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, []).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-007")]
        public async Task StartSigningRequestWithUnknownApplicationIsRejectedAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, new NodeId(Guid.NewGuid(), m_serverAppId.NamespaceIndex), NodeId.Null, NodeId.Null,
                CreateCsr(key, ["localhost"])).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-008")]
        public async Task StartSigningRequestWithoutPermissionIsDeniedAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            CallMethodResult result = await CallSigningRequestAsync(
                m_user.GDSClient.Session!, m_serverAppId, NodeId.Null, NodeId.Null, CreateCsr(key, ["localhost"]))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-009")]
        [Property("Compliance", Cu + "SNKPR-018")]
        public async Task StartSigningRequestForAnotherApplicationUriIsRejectedAsync()
        {
            using Certificate key = CreateApplicationKey("urn:localhost:opcfoundation.org:SomeoneElse", ["localhost"]);
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, CreateCsr(key, ["localhost"])).ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(result.StatusCode), Is.True, result.StatusCode.ToString());
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUriInvalid).Or.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-012")]
        public async Task StartSigningRequestWithBrokenCsrSignatureIsRejectedAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            byte[] csr = CreateCsr(key, ["localhost"]);
            // The signature is the last element of the CSR: corrupting its last
            // byte is the same as signing the request with another private key.
            csr[^1] ^= 0xFF;
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, csr).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-013")]
        [Property("Compliance", Cu + "SNKPR-021")]
        public async Task CertificateTypeOfAnotherGroupIsRejectedAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            CallMethodResult signing = await CallSigningRequestAsync(
                Admin, m_serverAppId, m_defaultGroupId, m_httpsTypeId, CreateCsr(key, ["localhost"]))
                .ConfigureAwait(false);
            Assert.That(signing.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));

            CallMethodResult keyPair = await CallNewKeyPairAsync(
                Admin, m_serverAppId, m_httpsGroupId, m_rsaTypeId, "CN=PullCompliance", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            Assert.That(keyPair.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SSR-014")]
        public async Task FinishRequestWithAnotherApplicationIdIsRejectedAsync()
        {
            using Certificate key = CreateApplicationKey(m_serverAppUri, ["localhost"]);
            NodeId requestId = await StartSigningRequestAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, CreateCsr(key, ["localhost"])).ConfigureAwait(false);

            CallMethodResult wrong = await CallAsync(
                Admin, MethodIds.Directory_FinishRequest, new Variant(m_clientAppId), new Variant(requestId))
                .ConfigureAwait(false);
            Assert.That(wrong.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));

            (ByteString certificate, _, _) = await FinishAsync(m_serverAppId, requestId).ConfigureAwait(false);
            Assert.That(certificate.IsEmpty, Is.False, "the rejected FinishRequest must not consume the request");
        }

        [Test]
        [Property("Compliance", Cu + "SSR-015")]
        public async Task FinishRequestWithUnknownRequestIdIsRejectedAsync()
        {
            CallMethodResult result = await CallAsync(
                Admin, MethodIds.Directory_FinishRequest,
                new Variant(m_serverAppId), new Variant(new NodeId(Guid.NewGuid(), m_serverAppId.NamespaceIndex)))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotFound).Or.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-001")]
        [Property("Compliance", Cu + "SNKPR-004")]
        public async Task StartNewKeyPairRequestWithDefaultParametersIssuesPemKeyAsync()
        {
            (ByteString certificate, ByteString privateKey, ArrayOf<ByteString> issuers) =
                await NewKeyPairAsync(m_serverAppId, NodeId.Null, NodeId.Null, "CN=CTT/OU=CMP/O=CTT", ["localhost"], "PEM", string.Empty)
                .ConfigureAwait(false);
            Assert.That(privateKey.IsEmpty, Is.False);
            Assert.That(Encoding.ASCII.GetString(privateKey.ToArray()), Does.Contain("PRIVATE KEY"));
            Assert.That(issuers.Count, Is.GreaterThan(0));
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            Assert.That(issued.SubjectName.Name, Does.Contain("CN=CTT"));
            Assert.That(X509Utils.GetDomainsFromCertificate(issued).ToArray(), Does.Contain("localhost").IgnoreCase);

            // An empty subjectName lets the GDS build the subject itself.
            (ByteString defaultSubject, _, _) = await NewKeyPairAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, null, ["localhost"], "PEM", null).ConfigureAwait(false);
            using Certificate issuedDefault = Certificate.FromRawData(defaultSubject.ToArray());
            Assert.That(issuedDefault.SubjectName.Name, Does.Contain("CN="));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-002")]
        public async Task StartNewKeyPairRequestForTheHttpsGroupAsync()
        {
            (ByteString certificate, ByteString privateKey, _) = await NewKeyPairAsync(
                m_serverAppId, m_httpsGroupId, NodeId.Null, "CN=localhost/O=CTT", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            Assert.That(certificate.IsEmpty, Is.False);
            Assert.That(privateKey.IsEmpty, Is.False);
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-003")]
        public async Task StartNewKeyPairRequestWithUnknownGroupIsRejectedAsync()
        {
            CallMethodResult result = await CallNewKeyPairAsync(
                Admin, m_serverAppId, new NodeId(Guid.NewGuid(), 2), NodeId.Null, "CN=CTT", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [TestCase("CN")]
        [TestCase("=CTT")]
        [TestCase("XX=CTT")]
        [TestCase("CN=CTT,O=Example,CN")]
        [TestCase("CN=,CTT")]
        [TestCase("CN=;CTT")]
        [TestCase("CN=CTT,,")]
        [TestCase("/CN=CTT/O=Example/CN")]
        [TestCase("CN=\"CTT")]
        [TestCase("CN=\"CTT\"garbage")]
        [TestCase("CN=C\"TT\"")]
        [TestCase("CN=CTT,O=")]
        [TestCase("CN=,O=Example")]
        [TestCase("CN=\"\",O=Example")]
        [TestCase("CN=CT O=Example")]
        [TestCase("CN=CTT!O=Example")]
        [TestCase("CN=CT OU=Unit,O=Example")]
        [TestCase("CN=CTT;OU=Unit,O=Example")]
        [TestCase("CN=CTT,O=Example,")]
        [TestCase("CN=CTT,")]
        [TestCase("CN=CTT/")]
        [TestCase("CN=CTT;")]
        [TestCase("CN=CTT/OU")]
        [TestCase("CN=Acme, Inc./")]
        [TestCase("CN=Acme, Inc./OU")]
        [TestCase("CN=CTT,,O=Example")]
        [TestCase(",CN=CTT,O=Example")]
        [TestCase("CN=\"CTT,O=Example")]
        [TestCase(" ")]
        [Property("Compliance", Cu + "SNKPR-005")]
        public async Task StartNewKeyPairRequestWithInvalidSubjectIsRejectedAsync(string subject)
        {
            CallMethodResult result = await CallNewKeyPairAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, subject, ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument), subject);
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-005")]
        public async Task StartNewKeyPairRequestWithNullCharacterInSubjectIsRejectedAsync()
        {
            string[] subjects =
            [
                "CN=CTT\0Evil",
                "CN=CTT\0Evil,O=Example",
                "CN=CTT,O=Example\0Evil",
                "CN=\"CTT\0Evil\",O=Example"
            ];
            for (int ii = 0; ii < subjects.Length; ii++)
            {
                CallMethodResult result = await CallNewKeyPairAsync(
                    Admin, m_serverAppId, NodeId.Null, NodeId.Null, subjects[ii], ["localhost"], "PEM", null)
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument), "subject " + ii);
            }
        }

        [TestCase("CN=CTT,O=Example")]
        [TestCase("CN=CTT;O=Example")]
        [TestCase("CN=CTT/O=Example")]
        [TestCase("CN=CTT+O=Example")]
        [TestCase("CN = \"CTT\" , O = Example")]
        public async Task StartNewKeyPairRequestAcceptsEveryDelimiterAsync(string subject)
        {
            (ByteString certificate, _, _) = await NewKeyPairAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, subject, ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            Assert.That(
                X509Utils.ParseDistinguishedName(issued.Subject),
                Is.EquivalentTo(s_exampleSubjectFields),
                subject);
        }

        // a name without an organization gets the one from the GDS configuration
        [TestCase("CN=Acme, Inc.", "CN=\"Acme, Inc.\"", "O=OPC Foundation")]
        [TestCase("CN = Acme, Inc.", "CN=\"Acme, Inc.\"", "O=OPC Foundation")]
        [TestCase("CN=CTT,O", "CN=\"CTT,O\"", "O=OPC Foundation")]
        [TestCase("CN=CTT,,O", "CN=\"CTT,,O\"", "O=OPC Foundation")]
        [TestCase("CN=Acme,, Inc.", "CN=\"Acme,, Inc.\"", "O=OPC Foundation")]
        [TestCase("CN=East;; West", "CN=East;; West", "O=OPC Foundation")]
        [TestCase("CN=\"Acme/Inc.\"", "CN=\"Acme/Inc.\"", "O=OPC Foundation")]
        [TestCase("CN=CTT, O=Example A/S", "CN=CTT", "O=\"Example A/S\"")]
        [TestCase("CN=Acme, Inc./O=Example", "CN=\"Acme, Inc.\"", "O=Example")]
        [TestCase("CN=C++ Controller", "CN=C++ Controller", "O=OPC Foundation")]
        [TestCase("CN=\"CTT+\"", "CN=CTT+", "O=OPC Foundation")]
        [TestCase("CN=C++ Controller/O=Example", "CN=C++ Controller", "O=Example")]
        [TestCase("CN=Acme; West", "CN=Acme; West", "O=OPC Foundation")]
        [TestCase("CN=\"Acme; West\",O=Example", "CN=Acme; West", "O=Example")]
        [TestCase("CN=Acme, Inc.; West/O=Example", "CN=\"Acme, Inc.; West\"", "O=Example")]
        public async Task StartNewKeyPairRequestKeepsSeparatorsInTheCommonNameAsync(
            string subject, string commonName, string organization)
        {
            (ByteString certificate, _, _) = await NewKeyPairAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, subject, ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            Assert.That(
                X509Utils.ParseDistinguishedName(issued.Subject),
                Is.EquivalentTo(new[] { commonName, organization }),
                subject);
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-006")]
        public async Task StartNewKeyPairRequestWithEscapedSpecialCharactersAsync()
        {
            (ByteString certificate, _, _) = await NewKeyPairAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, "CN=\"12,34/56=78\",OU=CMP", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            Assert.That(issued.SubjectName.Name, Does.Contain("12,34/56=78"));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-007")]
        public async Task StartNewKeyPairRequestWithNonCertificateTypeIsRejectedAsync()
        {
            CallMethodResult result = await CallNewKeyPairAsync(
                Admin, m_serverAppId, NodeId.Null, Ua.ObjectIds.Server, "CN=CTT", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-008")]
        public async Task StartNewKeyPairRequestWithSeveralDomainNamesAsync()
        {
            string[] domains = ["localhost", "gds.opcfoundation.org", "127.0.0.1"];
            (ByteString certificate, _, _) = await NewKeyPairAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, "CN=CTT", domains, "PEM", null).ConfigureAwait(false);
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            string[] issuedDomains = X509Utils.GetDomainsFromCertificate(issued).ToArray()!;
            Assert.That(issuedDomains, Is.SupersetOf(domains).IgnoreCase);
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-009")]
        [Property("Compliance", Cu + "SNKPR-010")]
        public async Task StartNewKeyPairRequestWithoutDomainNamesAsync()
        {
            CallMethodResult server = await CallNewKeyPairAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, "CN=CTT", [], "PEM", null).ConfigureAwait(false);
            TestContext.Out.WriteLine("server without domains: " + server.StatusCode);
            Assert.That(StatusCode.IsGood(server.StatusCode) || server.StatusCode == StatusCodes.BadInvalidArgument,
                Is.True, server.StatusCode.ToString());

            (ByteString certificate, _, _) = await NewKeyPairAsync(
                m_clientAppId, NodeId.Null, NodeId.Null, "CN=CTT Client", [], "PEM", null).ConfigureAwait(false);
            Assert.That(certificate.IsEmpty, Is.False, "a client needs no domain names");
        }

        [TestCase("PFX", null)]
        [TestCase("PFX", "secret")]
        [TestCase("PEM", "secret")]
        [Property("Compliance", Cu + "SNKPR-011")]
        [Property("Compliance", Cu + "SNKPR-012")]
        public async Task StartNewKeyPairRequestKeyFormatsAndPasswordAsync(string format, string? password)
        {
#if NETFRAMEWORK
            if (format == "PEM" && password != null)
            {
                Assert.Ignore("PEMWriter cannot export an encrypted PEM private key on .NET Framework.");
            }
#endif
            (ByteString certificate, ByteString privateKey, ArrayOf<ByteString> issuers) = await NewKeyPairAsync(
                m_serverAppId, NodeId.Null, NodeId.Null, "CN=CTT", ["localhost"], format, password)
                .ConfigureAwait(false);
            Assert.That(privateKey.IsEmpty, Is.False);
            await X509TestUtils.VerifyApplicationCertIntegrityAsync(
                certificate.ToArray(),
                privateKey.ToArray(),
                password?.ToCharArray()!,
                format,
                issuers.ConvertAll(c => c.ToArray()).ToArray()!,
                m_telemetry).ConfigureAwait(false);
        }

        [TestCase("???")]
        [TestCase(null)]
        [Property("Compliance", Cu + "SNKPR-013")]
        [Property("Compliance", Cu + "SNKPR-014")]
        public async Task StartNewKeyPairRequestWithUnknownKeyFormatIsRejectedAsync(string? format)
        {
            format ??= RandomString(1000);
            CallMethodResult result = await CallNewKeyPairAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, "CN=CTT", ["localhost"], format, null)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-015")]
        public async Task StartNewKeyPairRequestWithoutPermissionIsDeniedAsync()
        {
            CallMethodResult result = await CallNewKeyPairAsync(
                m_user.GDSClient.Session!, m_serverAppId, NodeId.Null, NodeId.Null, "CN=CTT", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-016")]
        [Property("Compliance", Cu + "SNKPR-017")]
        public async Task HttpsCertificateSubjectAsync()
        {
            (ByteString certificate, _, _) = await NewKeyPairAsync(
                m_serverAppId, m_httpsGroupId, m_httpsTypeId, "CN=localhost/O=CTT", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            using Certificate issued = Certificate.FromRawData(certificate.ToArray());
            Assert.That(issued.SubjectName.Name, Does.Contain("CN=localhost"));

            CallMethodResult noCn = await CallNewKeyPairAsync(
                Admin, m_serverAppId, m_httpsGroupId, m_httpsTypeId, "O=CTT", ["localhost"], "PEM", null)
                .ConfigureAwait(false);
            TestContext.Out.WriteLine("https subject without CN: " + noCn.StatusCode);
            Assert.That(StatusCode.IsGood(noCn.StatusCode) || noCn.StatusCode == StatusCodes.BadInvalidArgument,
                Is.True, noCn.StatusCode.ToString());
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-019")]
        public async Task StartNewKeyPairRequestWithUnknownApplicationIsRejectedAsync()
        {
            CallMethodResult result = await CallNewKeyPairAsync(
                Admin, new NodeId(Guid.NewGuid(), m_serverAppId.NamespaceIndex), NodeId.Null, NodeId.Null,
                "CN=CTT", ["localhost"], "PEM", null).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
        }

        [Test]
        [Property("Compliance", Cu + "SNKPR-020")]
        public async Task StartSigningRequestWithTooSmallKeyIsRejectedAsync()
        {
            // A 128-bit RSA key cannot be generated; 1024 bits is the smallest
            // key every platform creates (macOS has no smaller one) and is below
            // the 2048 bits the default RsaSha256 certificate type requires.
            using var rsa = RSA.Create(1024);
            var request = new CertificateRequest(
                "CN=Pull Compliance Weak Key", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddUri(new Uri(m_serverAppUri));
            san.AddDnsName("localhost");
            request.CertificateExtensions.Add(san.Build());
            CallMethodResult result = await CallSigningRequestAsync(
                Admin, m_serverAppId, NodeId.Null, NodeId.Null, request.CreateSigningRequest()).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument).Or.EqualTo(StatusCodes.BadNotSupported));
        }

        private async Task<GlobalDiscoveryTestClient> ConnectAsync(bool admin)
        {
            var client = new GlobalDiscoveryTestClient(true, m_telemetry);
            await client.LoadClientConfigurationAsync(m_server.BasePort).ConfigureAwait(false);
            client.GDSClient.AdminCredentials = admin ? client.AdminUser : client.AppUser;
            await client.GDSClient.ConnectAsync().ConfigureAwait(false);
            return client;
        }

        private async Task<NodeId> RegisterAsync(ApplicationRecordDataType record)
        {
            CallMethodResult result = await CallAsync(
                Admin, MethodIds.Directory_RegisterApplication, new Variant(new ExtensionObject(record)))
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return (NodeId)result.OutputArguments[0];
        }

        private async Task<NodeId> StartSigningRequestAsync(
            NodeId applicationId, NodeId groupId, NodeId typeId, byte[] csr)
        {
            CallMethodResult result = await CallSigningRequestAsync(Admin, applicationId, groupId, typeId, csr)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return (NodeId)result.OutputArguments[0];
        }

        private async Task<(ByteString, ByteString, ArrayOf<ByteString>)> NewKeyPairAsync(
            NodeId applicationId, NodeId groupId, NodeId typeId, string? subject, string[] domains,
            string format, string? password)
        {
            CallMethodResult result = await CallNewKeyPairAsync(
                Admin, applicationId, groupId, typeId, subject, domains, format, password).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return await FinishAsync(applicationId, (NodeId)result.OutputArguments[0]).ConfigureAwait(false);
        }

        private async Task<(ByteString, ByteString, ArrayOf<ByteString>)> FinishAsync(NodeId applicationId, NodeId requestId)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                CallMethodResult result = await CallAsync(
                    Admin, MethodIds.Directory_FinishRequest, new Variant(applicationId), new Variant(requestId))
                    .ConfigureAwait(false);
                if (result.StatusCode == StatusCodes.BadNothingToDo && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    continue;
                }
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                result.OutputArguments[0].TryGetValue(out ByteString certificate);
                result.OutputArguments[1].TryGetValue(out ByteString privateKey);
                result.OutputArguments[2].TryGetValue(out ArrayOf<ByteString> issuers);
                Assert.That(certificate.IsEmpty, Is.False);
                return (certificate, privateKey, issuers);
            }
        }

        private Task<CallMethodResult> CallSigningRequestAsync(
            ISession session, NodeId applicationId, NodeId groupId, NodeId typeId, byte[] csr)
        {
            return CallAsync(
                session, MethodIds.Directory_StartSigningRequest,
                new Variant(applicationId), new Variant(groupId), new Variant(typeId),
                new Variant(csr.ToByteString()));
        }

        private static Task<CallMethodResult> CallNewKeyPairAsync(
            ISession session, NodeId applicationId, NodeId groupId, NodeId typeId, string? subject,
            string[] domains, string? format, string? password)
        {
            return CallAsync(
                session, MethodIds.Directory_StartNewKeyPairRequest,
                new Variant(applicationId), new Variant(groupId), new Variant(typeId),
                new Variant(subject!), new Variant(domains.ToArrayOf()), new Variant(format!), new Variant(password!));
        }

        private static async Task<CallMethodResult> CallAsync(
            ISession session, ExpandedNodeId methodId, params Variant[] inputArguments)
        {
            CallResponse response = await session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = ExpandedNodeId.ToNodeId(ObjectIds.Directory, session.NamespaceUris),
                        MethodId = ExpandedNodeId.ToNodeId(methodId, session.NamespaceUris),
                        InputArguments = inputArguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        private async Task<ReferenceDescription[]> BrowseAllAsync(NodeId nodeId, NodeId? referenceTypeId = null)
        {
            BrowseResponse response = await Admin.BrowseAsync(
                null,
                null,
                0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = nodeId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = referenceTypeId ?? ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
            return [.. response.Results[0].References];
        }

        private async Task<ReferenceDescription> BrowseSingleAsync(NodeId nodeId, NodeId referenceTypeId)
        {
            ReferenceDescription[] references = await BrowseAllAsync(nodeId, referenceTypeId).ConfigureAwait(false);
            Assert.That(references, Has.Length.EqualTo(1));
            return references[0];
        }

        private static Certificate CreateApplicationKey(string applicationUri, string[] domains)
        {
            return CertificateBuilder.Create("CN=Pull Compliance, O=OPC Foundation")
                .AddExtension(new X509SubjectAltNameExtension(applicationUri, domains))
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static byte[] CreateCsr(Certificate key, string[] domains)
        {
            return DefaultCertificateFactory.Instance.CreateSigningRequest(key, domains.ToList());
        }

        private static string RandomString(int length)
        {
            var builder = new StringBuilder(length);
            var random = new Random(4711);
            for (int i = 0; i < length; i++)
            {
                builder.Append((char)random.Next('a', 'z' + 1));
            }
            return builder.ToString();
        }
    }
}
