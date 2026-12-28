// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.Database;
using Opc.Ua.Lds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Compliance tests of the conformance unit GDS LDS-ME Connectivity (GDS
    /// test suite). Real LDS and LDS-ME instances run in the test process and
    /// are registered with the GDS, which polls them. Pseudo servers register
    /// with them using RegisterServer2 and their own certificates.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    [Category("Conformance")]
    [Category("LdsImport")]
    [NonParallelizable]
    public sealed class GdsLdsConnectivityComplianceTests : GdsTestFixture
    {
        private const string OperatorUser = "user1";
        private const int PseudoServerCount = 4;

        protected override void ConfigureGds(GlobalDiscoveryServerConfiguration configuration)
        {
            configuration.LdsImport = new LdsImportConfiguration
            {
                IncludeRegisteredDiscoveryServers = true,
                PollingInterval = 1
            };
        }

        protected override void ConfigureUsers(ReferenceServer server)
        {
            server.UserDatabase.CreateUser(OperatorUser, "demo"u8, [Role.AuthenticatedUser]);
        }

        [OneTimeSetUp]
        public async Task StartDiscoveryServersAsync()
        {
            m_ldsPkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            foreach (bool multicast in new[] { true, true, false, false })
            {
                m_discoveryServers.Add(await StartDiscoveryServerAsync(multicast).ConfigureAwait(false));
            }
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                m_certificates.Add(CertificateBuilder
                    .Create($"CN=LdsImportServer{ii}")
                    .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                    .SetNotAfter(DateTime.UtcNow.AddDays(30))
                    .AddExtension(new X509SubjectAltNameExtension([ServerUri(ii)], ["localhost"]))
                    .SetRSAKeySize(2048)
                    .CreateForRSA());
            }

            ApplicationsNodeManager gds = ReferenceServer.CurrentInstance.NodeManager.AsyncNodeManagers
                .OfType<ApplicationsNodeManager>().Single();
            m_importer = gds.LdsRegistrationImporter!;
            Assert.That(m_importer, Is.Not.Null, "The configured import is running.");
        }

        [OneTimeTearDown]
        public async Task StopDiscoveryServersAsync()
        {
            foreach (DiscoveryServer lds in m_discoveryServers)
            {
                await lds.Fixture.StopAsync().ConfigureAwait(false);
            }
            foreach (Certificate certificate in m_certificates)
            {
                certificate.Dispose();
            }
            if (Directory.Exists(m_ldsPkiRoot))
            {
                try
                {
                    Directory.Delete(m_ldsPkiRoot, true);
                }
                catch (IOException)
                {
                    // best-effort cleanup
                }
            }
        }

        [TearDown]
        public async Task RemoveServersAsync()
        {
            foreach (DiscoveryServer lds in m_discoveryServers)
            {
                string[] uris = await FindServersAsync(lds).ConfigureAwait(false);
                for (int ii = 0; ii < PseudoServerCount; ii++)
                {
                    if (uris.Contains(ServerUri(ii)))
                    {
                        await RegisterWithDiscoveryServerAsync(lds, ii, isOnline: false).ConfigureAwait(false);
                    }
                }
            }
            await m_importer.RefreshAsync().ConfigureAwait(false);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                foreach (ApplicationRecordDataType record in await FindApplicationsAsync(ServerUri(ii))
                    .ConfigureAwait(false))
                {
                    await UnregisterApplicationAsync(record.ApplicationId).ConfigureAwait(false);
                }
            }
            Assert.That(m_importer.PendingRegistrations.Count, Is.Zero);
        }

        [Description("Servers registered with an LDS-ME (001) or an LDS (002) are found by the GDS and returned by FindApplications after an administrator approved them; repeated for more servers and discovery servers.")]
        [Test]
        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "GDS LDS-ME Connectivity | 001")]
        [Property("Compliance", "GDS LDS-ME Connectivity | 002")]
        public async Task ServersOfDiscoveryServersAreImportedAfterApprovalAsync(bool multicast)
        {
            int index = 0;
            foreach (DiscoveryServer lds in m_discoveryServers.Where(l => l.Multicast == multicast))
            {
                for (int count = 0; count < 2; count++, index++)
                {
                    await RegisterWithDiscoveryServerAsync(lds, index).ConfigureAwait(false);
                    Assert.That(await FindServersAsync(lds).ConfigureAwait(false), Does.Contain(ServerUri(index)));

                    PendingLdsRegistration pending = await WaitForPendingAsync(ServerUri(index)).ConfigureAwait(false);
                    Assert.That(pending.HasConflict, Is.False);
                    Assert.That(pending.DiscoveryServerUrls.ToArray(), Is.EqualTo(new[] { lds.Url }));
                    Assert.That(await FindApplicationsAsync(ServerUri(index)).ConfigureAwait(false), Is.Empty,
                        "The GDS does not return the Server before the approval.");

                    await m_importer.ApproveAsync(pending).ConfigureAwait(false);

                    ApplicationRecordDataType[] found =
                        await FindApplicationsAsync(ServerUri(index)).ConfigureAwait(false);
                    Assert.That(found, Has.Length.EqualTo(1));
                    Assert.That(found[0].ApplicationUri, Is.EqualTo(ServerUri(index)));
                    Assert.That(found[0].ProductUri, Is.EqualTo(ProductUri(index)));
                    Assert.That(found[0].DiscoveryUrls.ToArray(), Is.EqualTo(new[] { ServerUrlOf(index) }));
                    Assert.That(string.Join(",", found[0].ServerCapabilities.ToArray()!), Is.EqualTo("DA"));
                }
            }
        }

        [Description("A server unregistered from its LDS-ME (003) or LDS (004) stays in the GDS until an administrator unregisters it there; registered again, it is found and approved again.")]
        [Test]
        [TestCase(true)]
        [TestCase(false)]
        [Property("Compliance", "GDS LDS-ME Connectivity | 003")]
        [Property("Compliance", "GDS LDS-ME Connectivity | 004")]
        public async Task ServerUnregisteredFromDiscoveryServerIsUnregisteredFromGdsByAdministratorAsync(
            bool multicast)
        {
            DiscoveryServer lds = m_discoveryServers.First(l => l.Multicast == multicast);
            await RegisterWithDiscoveryServerAsync(lds, 0).ConfigureAwait(false);
            NodeId id = await ApproveAsync(0).ConfigureAwait(false);

            // Unregister from the discovery server; the GDS still returns the Server.
            await RegisterWithDiscoveryServerAsync(lds, 0, isOnline: false).ConfigureAwait(false);
            Assert.That(await FindServersAsync(lds).ConfigureAwait(false), Does.Not.Contain(ServerUri(0)));
            await m_importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Has.Length.EqualTo(1));

            // The administrator unregisters it from the GDS.
            await UnregisterApplicationAsync(id).ConfigureAwait(false);
            await m_importer.RefreshAsync().ConfigureAwait(false);
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Is.Empty);
            Assert.That(m_importer.PendingRegistrations.Count, Is.Zero);

            // Register again, approve again.
            await RegisterWithDiscoveryServerAsync(lds, 0).ConfigureAwait(false);
            await ApproveAsync(0).ConfigureAwait(false);
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Has.Length.EqualTo(1));
        }

        [Description("Two discovery servers report the same ApplicationUri: the GDS reports the conflict and FindApplications returns not more than one record.")]
        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 005")]
        public async Task SameApplicationUriOnTwoDiscoveryServersIsReportedAsConflictAsync()
        {
            await RegisterWithDiscoveryServerAsync(m_discoveryServers[0], 0).ConfigureAwait(false);
            await RegisterWithDiscoveryServerAsync(m_discoveryServers[1], 0, url: "opc.tcp://localhost:48999")
                .ConfigureAwait(false);
            await m_importer.RefreshAsync().ConfigureAwait(false);

            PendingLdsRegistration[] pending = [.. m_importer.PendingRegistrations];
            Assert.That(pending.Select(p => p.ApplicationUri), Is.EqualTo(new[] { ServerUri(0), ServerUri(0) }));
            Assert.That(pending.All(p => p.HasConflict), Is.True, "The administrator sees the conflict.");
            Assert.That(
                pending.SelectMany(p => p.DiscoveryServerUrls.ToArray()!),
                Is.EquivalentTo(new[] { m_discoveryServers[0].Url, m_discoveryServers[1].Url }));

            await m_importer.ApproveAsync(pending[0]).ConfigureAwait(false);
            await m_importer.RefreshAsync().ConfigureAwait(false);

            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Has.Length.EqualTo(1));
        }

        [Description("QueryApplications with the applicationUri of each imported server returns the matching record.")]
        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 006")]
        public async Task QueryApplicationsByApplicationUriReturnsImportedServerAsync()
        {
            await ImportOneServerPerDiscoveryServerAsync().ConfigureAwait(false);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                AssertMatches(
                    await QueryApplicationsAsync(applicationUri: ServerUri(ii)).ConfigureAwait(false), ii);
            }
        }

        [Description("QueryApplications with the productUri of each imported server returns the matching record.")]
        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 010")]
        public async Task QueryApplicationsByProductUriReturnsImportedServerAsync()
        {
            await ImportOneServerPerDiscoveryServerAsync().ConfigureAwait(false);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                AssertMatches(await QueryApplicationsAsync(productUri: ProductUri(ii)).ConfigureAwait(false), ii);
            }
        }

        [Description("A server unregistered from the GDS that is still registered with its LDS is discovered again and returned after a new approval.")]
        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 013")]
        public async Task ServerUnregisteredFromGdsIsDiscoveredAgainAsync()
        {
            await RegisterWithDiscoveryServerAsync(m_discoveryServers[0], 0).ConfigureAwait(false);
            NodeId id = await ApproveAsync(0).ConfigureAwait(false);

            await UnregisterApplicationAsync(id).ConfigureAwait(false);
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Is.Empty);

            NodeId secondId = await ApproveAsync(0).ConfigureAwait(false);
            Assert.That(secondId, Is.Not.EqualTo(id));
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Has.Length.EqualTo(1));
        }

        [Description("A remote administrator approves a pending server with RegisterApplication; a user without the DiscoveryAdmin role cannot.")]
        [Test]
        public async Task OnlyDiscoveryAdminCanRegisterPendingServerRemotelyAsync()
        {
            await RegisterWithDiscoveryServerAsync(m_discoveryServers[0], 0).ConfigureAwait(false);
            PendingLdsRegistration pending = await WaitForPendingAsync(ServerUri(0)).ConfigureAwait(false);
            var record = new Variant(new ExtensionObject(pending.Application));

            ISession session = await ClientFixture.ConnectAsync(
                ServerUrl, SecurityPolicies.Basic256Sha256, default, new UserIdentity(OperatorUser, "demo"u8))
                .ConfigureAwait(false);
            try
            {
                session.Factory.Builder.AddOpcUaGds().Commit();
                CallMethodResult denied = await CallAsync(
                    session, MethodIds.Directory_RegisterApplication, record).ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
            finally
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
                session.Dispose();
            }
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Is.Empty);

            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_RegisterApplication, record).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            Assert.That(await FindApplicationsAsync(ServerUri(0)).ConfigureAwait(false), Has.Length.EqualTo(1));
            Assert.That(m_importer.PendingRegistrations.Count, Is.Zero);
        }

        private async Task ImportOneServerPerDiscoveryServerAsync()
        {
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await RegisterWithDiscoveryServerAsync(m_discoveryServers[ii], ii).ConfigureAwait(false);
            }
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await ApproveAsync(ii).ConfigureAwait(false);
            }
        }

        private static void AssertMatches(ApplicationDescription[] applications, int index)
        {
            Assert.That(applications, Has.Length.EqualTo(1));
            Assert.That(applications[0].ApplicationUri, Is.EqualTo(ServerUri(index)));
            Assert.That(applications[0].ProductUri, Is.EqualTo(ProductUri(index)));
            Assert.That(applications[0].ApplicationType, Is.EqualTo(ApplicationType.Server));
            Assert.That(applications[0].ApplicationName.Text, Is.EqualTo($"Import Server {index}"));
            Assert.That(applications[0].DiscoveryUrls.ToArray(), Is.EqualTo(new[] { ServerUrlOf(index) }));
        }

        private async Task<NodeId> ApproveAsync(int index)
        {
            PendingLdsRegistration pending = await WaitForPendingAsync(ServerUri(index)).ConfigureAwait(false);
            return await m_importer.ApproveAsync(pending).ConfigureAwait(false);
        }

        /// <summary>
        /// Waits until the polling of the GDS found a Server.
        /// </summary>
        private async Task<PendingLdsRegistration> WaitForPendingAsync(string applicationUri)
        {
            for (int ii = 0; ii < 600; ii++)
            {
                foreach (PendingLdsRegistration pending in m_importer.PendingRegistrations)
                {
                    if (pending.ApplicationUri == applicationUri)
                    {
                        return pending;
                    }
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            Assert.Fail($"The GDS did not find {applicationUri}.");
            return null!;
        }

        private async Task<DiscoveryServer> StartDiscoveryServerAsync(bool multicast)
        {
            int index = m_discoveryServers.Count;
            var fixture = new ServerFixture<LdsServer>(t =>
            {
                var server = new LdsServer(t);
                if (multicast)
                {
                    server.MulticastFactory = lds => new MulticastDiscovery(
                        lds.Store,
                        loopbackOnly: true,
                        logger: t.CreateLogger<MulticastDiscovery>());
                }
                return server;
            })
            {
                AutoAccept = true,
                SecurityNone = true,
                AllNodeManagers = false,
                OperationLimits = false
            };
            await fixture.LoadConfigurationAsync(Path.Combine(m_ldsPkiRoot, $"lds{index}")).ConfigureAwait(false);
            // As LdsServerHostedService does; the LDS lists itself with this type.
            fixture.Config.ApplicationType = ApplicationType.DiscoveryServer;
            await fixture.StartAsync().ConfigureAwait(false);
            string url = "opc.tcp://localhost:" + fixture.Port.ToString(CultureInfo.InvariantCulture);

            // The precondition of the conformance unit: the GDS knows the discovery server.
            CallMethodResult result = await CallAsync(
                Session,
                MethodIds.Directory_RegisterApplication,
                new Variant(new ExtensionObject(new ApplicationRecordDataType
                {
                    ApplicationUri = $"urn:localhost:opcfoundation.org:Lds{index}",
                    ApplicationType = ApplicationType.DiscoveryServer,
                    ApplicationNames = [new LocalizedText("en-US", $"LDS {index}")],
                    ProductUri = "urn:opcfoundation.org:tests:lds",
                    DiscoveryUrls = [url],
                    ServerCapabilities = ["LDS"]
                }))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return new DiscoveryServer(fixture, url, multicast);
        }

        /// <summary>
        /// Calls RegisterServer2 on a SecureChannel with the certificate of the pseudo server.
        /// </summary>
        private async Task RegisterWithDiscoveryServerAsync(
            DiscoveryServer lds,
            int index,
            bool isOnline = true,
            string? url = null)
        {
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync(lds).ConfigureAwait(false);
            ArrayOf<EndpointDescription> endpoints = await discovery
                .GetEndpointsAsync(default, CancellationToken.None).ConfigureAwait(false);
            EndpointDescription endpoint = endpoints.ToArray()!.First(e =>
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                e.SecurityMode == MessageSecurityMode.Sign);

            using RegistrationClient registration = await RegistrationClient.CreateAsync(
                ClientFixture.Config,
                endpoint,
                EndpointConfiguration.Create(ClientFixture.Config),
                m_certificates[index].AddRef(),
                ct: CancellationToken.None).ConfigureAwait(false);
            RegisterServer2Response response = await registration.RegisterServer2Async(
                null,
                new RegisteredServer
                {
                    ServerUri = ServerUri(index),
                    ProductUri = ProductUri(index),
                    ServerNames = [new LocalizedText("en-US", $"Import Server {index}")],
                    ServerType = ApplicationType.Server,
                    DiscoveryUrls = [url ?? ServerUrlOf(index)],
                    IsOnline = isOnline
                },
                [
                    new ExtensionObject(new MdnsDiscoveryConfiguration
                    {
                        MdnsServerName = $"ImportServer{index}",
                        ServerCapabilities = ["DA"]
                    })
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
        }

        private async Task<string[]> FindServersAsync(DiscoveryServer lds)
        {
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync(lds).ConfigureAwait(false);
            ArrayOf<ApplicationDescription> servers = await discovery
                .FindServersAsync(default, CancellationToken.None).ConfigureAwait(false);
            return [.. servers.ToArray()!.Select(s => s.ApplicationUri!)];
        }

        private Task<DiscoveryClient> CreateDiscoveryClientAsync(DiscoveryServer lds)
        {
            return DiscoveryClient.CreateAsync(
                new Uri(lds.Url), EndpointConfiguration.Create(ClientFixture.Config), Telemetry);
        }

        private async Task<ApplicationRecordDataType[]> FindApplicationsAsync(string applicationUri)
        {
            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_FindApplications, new Variant(applicationUri)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return [.. result.OutputArguments[0].GetStructureArray<ApplicationRecordDataType>()];
        }

        private async Task<ApplicationDescription[]> QueryApplicationsAsync(
            string? applicationUri = null,
            string? productUri = null)
        {
            CallMethodResult result = await CallAsync(
                Session,
                MethodIds.Directory_QueryApplications,
                new Variant(0u),
                new Variant(0u),
                Variant.From((string)null!),
                Variant.From(applicationUri!),
                new Variant(0u),
                Variant.From(productUri!),
                new Variant(default(ArrayOf<string>))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return [.. result.OutputArguments[2].GetStructureArray<ApplicationDescription>()];
        }

        private async Task UnregisterApplicationAsync(NodeId applicationId)
        {
            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_UnregisterApplication, new Variant(applicationId)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
        }

        private static async Task<CallMethodResult> CallAsync(
            ISession session,
            ExpandedNodeId methodId,
            params Variant[] inputArguments)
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
            return response.Results[0];
        }

        private static string ServerUri(int index)
        {
            return $"urn:localhost:opcfoundation.org:LdsImportServer{index}";
        }

        private static string ProductUri(int index)
        {
            return $"urn:opcfoundation.org:LdsImportProduct{index}";
        }

        private static string ServerUrlOf(int index)
        {
            return $"opc.tcp://localhost:{48900 + index}";
        }

        private sealed record DiscoveryServer(
            ServerFixture<LdsServer> Fixture,
            string Url,
            bool Multicast);

        private readonly List<DiscoveryServer> m_discoveryServers = [];
        private readonly List<Certificate> m_certificates = [];
        private string m_ldsPkiRoot = null!;
        private LdsRegistrationImporter m_importer = null!;
    }
}
