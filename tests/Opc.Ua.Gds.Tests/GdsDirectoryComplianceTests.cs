// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Server;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Test cases of the website CUs "GDS Application Directory", "GDS Query
    /// Applications" and "Global Discovery Server Profile" (test suite 3335)
    /// that the weekly CTT run does not pass, has no script for, or that are
    /// lab tests, plus the insecure-channel and role cases of the Push Model and
    /// AliasName Aggregation CUs. The GDS runs in the reference server, as in
    /// the CTT run.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class GdsDirectoryComplianceTests : GdsTestFixture
    {
        private const string Directory = "GDS Application Directory | ";
        private const string Query = "GDS Query Applications | ";
        private const string SecurityAdminUser = "user2";
        private const string PlainUser = "user1";
        private static readonly string[] s_abcServers = ["abcServer1", "abcServer2"];
        private static readonly string[] s_allServers = ["abcServer1", "abcServer2", "xyzServer3"];

        /// <summary>
        /// made only of characters in [j-l], so no [^j-l] pattern matches it
        /// </summary>
        private const string NoMatchServer = "jkl";
        private static readonly string[] s_rcp = ["RCP"];

        private readonly List<ISession> m_sessions = [];
        private readonly List<NodeId> m_registered = [];
        private string m_prefix = null!;

        protected override void ConfigureUsers(Quickstarts.ReferenceServer.ReferenceServer server)
        {
            // The reference server only activates the user names it knows when
            // it is constructed, so two of its demo users get the roles here.
            server.UserDatabase.CreateUser(
                SecurityAdminUser, "demo"u8, [Role.SecurityAdmin, Role.AuthenticatedUser]);
            server.UserDatabase.CreateUser(
                PlainUser, "demo"u8, [Role.AuthenticatedUser]);
        }

        [OneTimeSetUp]
        public async Task DirectoryComplianceSetUpAsync()
        {
            m_prefix = "urn:localhost:opcfoundation.org:DirCompliance" + Guid.NewGuid().ToString("N")[..6] + ":";
            m_registered.Add(await RegisterAsync(Record("abcServer1", ["DA", "HD"])).ConfigureAwait(false));
            m_registered.Add(await RegisterAsync(Record("abcServer2", ["DA"])).ConfigureAwait(false));
            m_registered.Add(await RegisterAsync(Record("xyzServer3", ["NA"])).ConfigureAwait(false));
            m_registered.Add(await RegisterAsync(Record(NoMatchServer, ["DA"])).ConfigureAwait(false));
        }

        [OneTimeTearDown]
        public async Task DirectoryComplianceTearDownAsync()
        {
            foreach (ISession session in m_sessions)
            {
                try
                {
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // already gone
                }
                session.Dispose();
            }
            foreach (NodeId id in m_registered)
            {
                await CallAsync(Session, MethodIds.Directory_UnregisterApplication, new Variant(id)).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", Directory + "000")]
        [Property("Compliance", "Global Discovery Server Profile | 000")]
        public async Task DirectoryAndApplicationsFolderReferencesAreReadableAsync()
        {
            NodeId directory = ToNodeId(ObjectIds.Directory);
            NodeId applications = ToNodeId(ObjectIds.Directory_Applications);
            foreach (NodeId node in new[] { directory, applications })
            {
                BrowseResponse response = await Session.BrowseAsync(
                    null, null, 0,
                    new BrowseDescription[]
                    {
                        new()
                        {
                            NodeId = node,
                            BrowseDirection = BrowseDirection.Both,
                            ReferenceTypeId = ReferenceTypeIds.References,
                            IncludeSubtypes = true,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
                Assert.That(response.Results[0].References.Count, Is.GreaterThan(0));
                foreach (ReferenceDescription reference in response.Results[0].References.ToArray()!)
                {
                    if (reference.NodeId.ServerIndex != 0)
                    {
                        continue;
                    }
                    Node target = await Session.ReadNodeAsync(ToNodeId(reference.NodeId)).ConfigureAwait(false);
                    Assert.That(target.BrowseName, Is.EqualTo(reference.BrowseName), reference.NodeId.ToString());
                    Assert.That(target.NodeClass, Is.EqualTo(reference.NodeClass));
                }
            }
        }

        [Test]
        [Property("Compliance", Directory + "019")]
        public async Task UnregisterEveryApplicationIndividuallyAsync()
        {
            NodeId[] ids =
            [
                await RegisterAsync(Record("unregA", ["DA"])).ConfigureAwait(false),
                await RegisterAsync(Record("unregB", ["DA"])).ConfigureAwait(false),
                await RegisterAsync(Record("unregC", ["DA"])).ConfigureAwait(false)
            ];
            foreach (NodeId id in ids)
            {
                CallMethodResult result = await CallAsync(Session, MethodIds.Directory_UnregisterApplication, new Variant(id))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                CallMethodResult get = await CallAsync(Session, MethodIds.Directory_GetApplication, new Variant(id))
                    .ConfigureAwait(false);
                Assert.That(get.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
            }
        }

        [Test]
        [Property("Compliance", Directory + "019_old")]
        public async Task UnregisterSeveralApplicationsInOneCallAsync()
        {
            NodeId[] ids =
            [
                await RegisterAsync(Record("batchA", ["DA"])).ConfigureAwait(false),
                await RegisterAsync(Record("batchB", ["DA"])).ConfigureAwait(false),
                await RegisterAsync(Record("batchC", ["DA"])).ConfigureAwait(false)
            ];
            CallResponse response = await Session.CallAsync(
                null,
                ids.Select(id => new CallMethodRequest
                {
                    ObjectId = ToNodeId(ObjectIds.Directory),
                    MethodId = ToNodeId(MethodIds.Directory_UnregisterApplication),
                    InputArguments = new Variant[] { new(id) }.ToArrayOf()
                }).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(ids.Length));
            Assert.That(response.Results.ToArray()!.All(r => StatusCode.IsGood(r.StatusCode)), Is.True);
            foreach (NodeId id in ids)
            {
                CallMethodResult get = await CallAsync(Session, MethodIds.Directory_GetApplication, new Variant(id))
                    .ConfigureAwait(false);
                Assert.That(get.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
            }
        }

        [Test]
        [Property("Compliance", Directory + "074")]
        [Property("Compliance", Directory + "090")]
        public async Task SecurityAdminWithoutDiscoveryAdminCannotRegisterOrUpdateAsync()
        {
            ISession securityAdmin = await ConnectAsync(SecurityPolicies.Basic256Sha256, SecurityAdminUser).ConfigureAwait(false);
            CallMethodResult register = await CallAsync(
                securityAdmin, MethodIds.Directory_RegisterApplication,
                new Variant(new ExtensionObject(Record("bySecurityAdmin", ["DA"])))).ConfigureAwait(false);
            Assert.That(register.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

            ApplicationRecordDataType existing = await GetApplicationAsync(m_registered[0]).ConfigureAwait(false);
            existing.ProductUri = "urn:changed-by-security-admin";
            CallMethodResult update = await CallAsync(
                securityAdmin, MethodIds.Directory_UpdateApplication, new Variant(new ExtensionObject(existing)))
                .ConfigureAwait(false);
            Assert.That(update.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That((await GetApplicationAsync(m_registered[0]).ConfigureAwait(false)).ProductUri,
                Is.Not.EqualTo("urn:changed-by-security-admin"));
        }

        [Test]
        [Property("Compliance", Directory + "077")]
        public async Task AdministratorReadsEveryRegisteredApplicationAsync()
        {
            foreach (NodeId id in m_registered)
            {
                ApplicationRecordDataType record = await GetApplicationAsync(id).ConfigureAwait(false);
                Assert.That(record.ApplicationId, Is.EqualTo(id));
                Assert.That(record.ApplicationUri, Does.StartWith(m_prefix));
                CallMethodResult find = await CallAsync(
                    Session, MethodIds.Directory_FindApplications, new Variant(record.ApplicationUri)).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(find.StatusCode), Is.True);
                Assert.That(find.OutputArguments[0].GetStructureArray<ApplicationRecordDataType>().Count, Is.EqualTo(1));
            }
        }

        [Test]
        [Property("Compliance", Directory + "080")]
        public async Task QueryServersWithApplicationUriPrefixAsync()
        {
            ServerOnNetwork[] servers = await QueryServersAsync(0, 0, applicationUri: m_prefix + "abc%").ConfigureAwait(false);
            Assert.That(servers.Select(s => s.ServerName), Is.EquivalentTo(s_abcServers));
        }

        [Test]
        [Property("Compliance", Directory + "081")]
        public async Task QueryServersReturnsOneRecordAtATimeAsync()
        {
            // QueryServers returns records with a RecordId greater than
            // startingRecordId, so passing the last RecordId of a page must
            // continue with the very next record of the unpaged result.
            ServerOnNetwork[] all = await QueryServersAsync(0, 0).ConfigureAwait(false);
            Assert.That(all, Has.Length.GreaterThanOrEqualTo(2));
            ServerOnNetwork[] first = await QueryServersAsync(0, 1).ConfigureAwait(false);
            Assert.That(first, Has.Length.EqualTo(1));
            Assert.That(first[0].RecordId, Is.EqualTo(all[0].RecordId));
            Assert.That(first[0].DiscoveryUrl, Is.EqualTo(all[0].DiscoveryUrl));
            ServerOnNetwork[] next = await QueryServersAsync(first[0].RecordId, 1).ConfigureAwait(false);
            Assert.That(next, Has.Length.EqualTo(1));
            Assert.That(next[0].RecordId, Is.EqualTo(all[1].RecordId));
            Assert.That(next[0].DiscoveryUrl, Is.EqualTo(all[1].DiscoveryUrl));
        }

        [Test]
        [Property("Compliance", Directory + "082")]
        public async Task QueryServersBeyondTheLastRecordIsEmptyAsync()
        {
            ServerOnNetwork[] all = await QueryServersAsync(0, 0).ConfigureAwait(false);
            uint last = all.Max(s => s.RecordId);
            Assert.That(await QueryServersAsync(last + 1000, 0).ConfigureAwait(false), Is.Empty);
        }

        [Test]
        [Property("Compliance", Directory + "083")]
        [Property("Compliance", Query + "037")]
        public async Task LastCounterResetTimeIsStableAndNotInTheFutureAsync()
        {
            CallMethodResult first = await CallAsync(
                Session, MethodIds.Directory_QueryServers,
                new Variant(0u), new Variant(0u), Variant.From((string)null!), Variant.From((string)null!),
                Variant.From((string)null!), new Variant(default(ArrayOf<string>))).ConfigureAwait(false);
            CallMethodResult apps = await CallAsync(
                Session, MethodIds.Directory_QueryApplications,
                new Variant(0u), new Variant(0u), Variant.From((string)null!), Variant.From((string)null!),
                new Variant(0u), Variant.From((string)null!), new Variant(default(ArrayOf<string>))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(first.StatusCode) && StatusCode.IsGood(apps.StatusCode), Is.True);
            DateTime serversReset = ToDateTime(first.OutputArguments[0]);
            DateTime appsReset = ToDateTime(apps.OutputArguments[0]);
            Assert.That(serversReset, Is.LessThanOrEqualTo(DateTime.UtcNow.AddSeconds(5)));
            Assert.That(serversReset, Is.GreaterThan(DateTime.MinValue));
            Assert.That(appsReset, Is.EqualTo(serversReset), "one counter for both Methods");

            // Without a change of the directory the counter stays; this GDS
            // resets it on every write of the directory (a new record may get
            // the identifier of a removed one), never back in time.
            CallMethodResult again = await CallAsync(
                Session, MethodIds.Directory_QueryServers,
                new Variant(0u), new Variant(0u), Variant.From((string)null!), Variant.From((string)null!),
                Variant.From((string)null!), new Variant(default(ArrayOf<string>))).ConfigureAwait(false);
            Assert.That(ToDateTime(again.OutputArguments[0]), Is.EqualTo(serversReset));
            m_registered.Add(await RegisterAsync(Record("resetCheck", ["DA"])).ConfigureAwait(false));
            CallMethodResult afterWrite = await CallAsync(
                Session, MethodIds.Directory_QueryServers,
                new Variant(0u), new Variant(0u), Variant.From((string)null!), Variant.From((string)null!),
                Variant.From((string)null!), new Variant(default(ArrayOf<string>))).ConfigureAwait(false);
            Assert.That(ToDateTime(afterWrite.OutputArguments[0]), Is.GreaterThanOrEqualTo(serversReset));
        }

        [TestCase(new[] { "NA" }, new[] { "xyzServer3" })]
        [TestCase(new[] { "DA", "HD" }, new[] { "abcServer1" })]
        [TestCase(new[] { "AC" }, new string[0])]
        [TestCase(new[] { "DA", "AC" }, new string[0])]
        [Property("Compliance", Directory + "084")]
        [Property("Compliance", Directory + "086")]
        [Property("Compliance", Directory + "087")]
        [Property("Compliance", Directory + "088")]
        public async Task QueryServersByServerCapabilitiesAsync(string[] capabilities, string[] expected)
        {
            ServerOnNetwork[] servers = await QueryServersAsync(0, 0, capabilities: capabilities).ConfigureAwait(false);
            Assert.That(
                servers.Select(s => s.ServerName!).Where(n => n.StartsWith("abc", StringComparison.Ordinal) ||
                    n.StartsWith("xyz", StringComparison.Ordinal)),
                Is.EquivalentTo(expected));
        }

        [Test]
        [Property("Compliance", Directory + "085")]
        public async Task GetApplicationWithInvalidIdIsNotFoundAsync()
        {
            foreach (NodeId id in new[] { new NodeId(Guid.NewGuid(), 2), new NodeId("no-such-application", 0), NodeId.Null })
            {
                CallMethodResult result = await CallAsync(Session, MethodIds.Directory_GetApplication, new Variant(id))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotFound).Or.EqualTo(StatusCodes.BadInvalidArgument),
                    id.ToString());
            }
        }

        [Test]
        [Property("Compliance", Directory + "089")]
        public async Task QueryApplicationsFindsReverseConnectClientsAsync()
        {
            var client = new ApplicationRecordDataType
            {
                ApplicationUri = m_prefix + "rcpClient",
                ApplicationType = ApplicationType.Client,
                ApplicationNames = [new LocalizedText("en-US", "rcpClient")],
                ProductUri = "urn:opcfoundation.org:tests:dir-compliance",
                ServerCapabilities = ["RCP"]
            };
            CallMethodResult registered = await CallAsync(
                Session, MethodIds.Directory_RegisterApplication, new Variant(new ExtensionObject(client))).ConfigureAwait(false);
            TestContext.Out.WriteLine("Register client with RCP: " + registered.StatusCode);
            Assert.That(StatusCode.IsGood(registered.StatusCode), Is.True, registered.StatusCode.ToString());
            m_registered.Add((NodeId)registered.OutputArguments[0]);

            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_QueryApplications,
                new Variant(0u), new Variant(0u), Variant.From((string)null!), Variant.From((string)null!),
                new Variant(0u), Variant.From((string)null!), new Variant(s_rcp.ToArrayOf())).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            ApplicationDescription[] found = [.. result.OutputArguments[2].GetStructureArray<ApplicationDescription>()];
            Assert.That(found.Select(a => a.ApplicationUri), Does.Contain(client.ApplicationUri));
        }

        [Test]
        [Property("Compliance", Directory + "091")]
        [Property("Compliance", "GDS Certificate Manager Push Model | 003")]
        public async Task AdministratorCallsOverAnInsecureChannelAreRejectedAsync()
        {
            ISession insecure = await ConnectAsync(SecurityPolicies.None, "sysadmin").ConfigureAwait(false);
            Assert.That(insecure.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));

            CallMethodResult unregister = await CallAsync(
                insecure, MethodIds.Directory_UnregisterApplication, new Variant(m_registered[0])).ConfigureAwait(false);
            Assert.That(unregister.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));

            // Push Model 003: every ServerConfiguration Method of the server.
            var serverConfiguration = ExpandedNodeId.ToNodeId(Ua.ObjectIds.ServerConfiguration, insecure.NamespaceUris);
            (ExpandedNodeId Method, Variant[] Arguments)[] calls =
            [
                (Ua.MethodIds.ServerConfiguration_UpdateCertificate,
                    [new(NodeId.Null), new(NodeId.Null), new(ByteString.From([1, 2, 3])), new(default(ArrayOf<ByteString>)),
                        Variant.From((string)null!), new(ByteString.Empty)]),
                (Ua.MethodIds.ServerConfiguration_ApplyChanges, []),
                (Ua.MethodIds.ServerConfiguration_CreateSigningRequest,
                    [new(NodeId.Null), new(NodeId.Null), Variant.From((string)null!), new(false), new(ByteString.Empty)]),
                (Ua.MethodIds.ServerConfiguration_GetRejectedList, [])
            ];
            foreach ((ExpandedNodeId method, Variant[] arguments) in calls)
            {
                CallResponse response = await insecure.CallAsync(
                    null,
                    new CallMethodRequest[]
                    {
                        new()
                        {
                            ObjectId = serverConfiguration,
                            MethodId = ExpandedNodeId.ToNodeId(method, insecure.NamespaceUris),
                            InputArguments = arguments.ToArrayOf()
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient), method.ToString());
            }
        }

        [Test]
        [Property("Compliance", Directory + "092")]
        public async Task UpdateApplicationWithUnchangedRecordAsync()
        {
            ApplicationRecordDataType record = await GetApplicationAsync(m_registered[1]).ConfigureAwait(false);
            CallMethodResult update = await CallAsync(
                Session, MethodIds.Directory_UpdateApplication, new Variant(new ExtensionObject(record))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(update.StatusCode), Is.True, update.StatusCode.ToString());
            ApplicationRecordDataType after = await GetApplicationAsync(m_registered[1]).ConfigureAwait(false);
            Assert.That(after.ApplicationUri, Is.EqualTo(record.ApplicationUri));
            Assert.That(after.ProductUri, Is.EqualTo(record.ProductUri));
            Assert.That(after.ServerCapabilities.ToArray(), Is.EqualTo(record.ServerCapabilities.ToArray()));
            Assert.That(after.DiscoveryUrls.ToArray(), Is.EqualTo(record.DiscoveryUrls.ToArray()));
        }

        [TestCase("%[^j-l]%")]
        [TestCase("[^j-l]%")]
        [TestCase("%[^j-l]")]
        [Property("Compliance", Query + "025")]
        public async Task QueryApplicationsWithNegatedCharacterListAsync(string pattern)
        {
            // OPC 10000-4 Table 120: [^list] matches one character that is not
            // in the list; '%[^j-l]%' therefore matches every name with at
            // least one character other than j, k and l.
            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_QueryApplications,
                new Variant(0u), new Variant(0u), new Variant(pattern), Variant.From((string)null!),
                new Variant(0u), Variant.From((string)null!), new Variant(default(ArrayOf<string>))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            string[] names = result.OutputArguments[2].GetStructureArray<ApplicationDescription>().ToArray()!
                .Select(a => a.ApplicationName.Text!).ToArray();
            Assert.That(names, Is.SupersetOf(s_allServers), pattern);
            Assert.That(names, Does.Not.Contain(NoMatchServer), pattern);
        }

        [Test]
        [Property("Compliance", "AliasName Aggregation | 019")]
        [Property("Compliance", "AliasName Aggregation | 020")]
        public async Task FindAliasAccessAsync()
        {
            ISession anonymous = await ConnectAsync(SecurityPolicies.Basic256Sha256, null).ConfigureAwait(false);
            ISession insecure = await ConnectAsync(SecurityPolicies.None, PlainUser).ConfigureAwait(false);
            foreach (ISession session in new[] { anonymous, insecure })
            {
                CallResponse response = await session.CallAsync(
                    null,
                    new CallMethodRequest[]
                    {
                        new()
                        {
                            ObjectId = ExpandedNodeId.ToNodeId(Ua.ObjectIds.Aliases, session.NamespaceUris),
                            MethodId = ExpandedNodeId.ToNodeId(Ua.MethodIds.Aliases_FindAlias, session.NamespaceUris),
                            InputArguments = new Variant[] { new("%"), new(ReferenceTypeIds.AliasFor) }.ToArrayOf()
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                TestContext.Out.WriteLine($"FindAlias as {session.Identity.DisplayName} over {session.Endpoint.SecurityMode}: {response.Results[0].StatusCode}");
                Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                    "FindAlias is open to every user on every channel (OPC 10000-17 §8.2)");
            }
        }

        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 000")]
        [Property("Compliance", "GDS LDS-ME Connectivity | 012")]
        public async Task LocalDiscoveryServersAreRegisteredAndUnregisteredWithTheLdsCapabilityAsync()
        {
            var lds = new ApplicationRecordDataType
            {
                ApplicationUri = m_prefix + "LdsMe",
                ApplicationType = ApplicationType.DiscoveryServer,
                ApplicationNames = [new LocalizedText("en-US", "LdsMe")],
                ProductUri = "http://opcfoundation.org/UA/LocalDiscoveryServer",
                DiscoveryUrls = ["opc.tcp://localhost:4840"],
                ServerCapabilities = ["LDS"]
            };
            NodeId ldsId = await RegisterAsync(lds).ConfigureAwait(false);
            ApplicationDescription[] found = await QueryApplicationsAsync(capabilities: ["LDS"]).ConfigureAwait(false);
            ApplicationDescription record = found.Single(a => a.ApplicationUri == lds.ApplicationUri);
            Assert.That(record.ApplicationType, Is.EqualTo(ApplicationType.DiscoveryServer));
            Assert.That(record.DiscoveryUrls.ToArray(), Is.EqualTo(lds.DiscoveryUrls.ToArray()));

            CallMethodResult unregister = await CallAsync(
                Session, MethodIds.Directory_UnregisterApplication, new Variant(ldsId)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(unregister.StatusCode), Is.True, unregister.StatusCode.ToString());
            Assert.That(
                (await QueryApplicationsAsync(capabilities: ["LDS"]).ConfigureAwait(false)).Select(a => a.ApplicationUri),
                Does.Not.Contain(lds.ApplicationUri));
        }

        [Test]
        [Property("Compliance", "GDS LDS-ME Connectivity | 007")]
        [Property("Compliance", "GDS LDS-ME Connectivity | 011")]
        public async Task QueryApplicationsForUnknownUrisIsEmptyAsync()
        {
            Assert.That(await QueryApplicationsAsync(applicationUri: m_prefix + "not-registered").ConfigureAwait(false), Is.Empty);
            Assert.That(await QueryApplicationsAsync(productUri: "urn:opcfoundation.org:tests:unknown-product").ConfigureAwait(false),
                Is.Empty);
        }

        [TestCase(1u, ApplicationType.Server)]
        [TestCase(2u, ApplicationType.Client)]
        [Property("Compliance", "GDS LDS-ME Connectivity | 008")]
        [Property("Compliance", "GDS LDS-ME Connectivity | 009")]
        public async Task QueryApplicationsByApplicationTypeAsync(uint applicationType, ApplicationType expected)
        {
            var client = new ApplicationRecordDataType
            {
                ApplicationUri = m_prefix + "typeClient" + applicationType,
                ApplicationType = ApplicationType.Client,
                ApplicationNames = [new LocalizedText("en-US", "typeClient")],
                ProductUri = "urn:opcfoundation.org:tests:dir-compliance"
            };
            m_registered.Add(await RegisterAsync(client).ConfigureAwait(false));
            ApplicationDescription[] found = await QueryApplicationsAsync(applicationType: applicationType).ConfigureAwait(false);
            Assert.That(found, Is.Not.Empty);
            Assert.That(
                found.All(a => a.ApplicationType == expected || a.ApplicationType == ApplicationType.ClientAndServer),
                Is.True, string.Join(",", found.Select(a => a.ApplicationType)));
            Assert.That(found.Any(a => a.ApplicationUri == client.ApplicationUri), Is.EqualTo(expected == ApplicationType.Client));
            Assert.That(found.Any(a => a.ApplicationUri == m_prefix + "abcServer1"), Is.EqualTo(expected == ApplicationType.Server));
        }

        private async Task<ApplicationDescription[]> QueryApplicationsAsync(
            string? applicationUri = null, uint applicationType = 0, string? productUri = null, string[]? capabilities = null)
        {
            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_QueryApplications,
                new Variant(0u), new Variant(0u), Variant.From((string)null!), Variant.From(applicationUri!),
                new Variant(applicationType), Variant.From(productUri!),
                new Variant(capabilities == null ? default : capabilities.ToArrayOf())).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return [.. result.OutputArguments[2].GetStructureArray<ApplicationDescription>()];
        }

        private ApplicationRecordDataType Record(string name, string[] capabilities)
        {
            return new ApplicationRecordDataType
            {
                ApplicationUri = m_prefix + name,
                ApplicationType = ApplicationType.Server,
                ApplicationNames = [new LocalizedText("en-US", name)],
                ProductUri = "urn:opcfoundation.org:tests:dir-compliance",
                DiscoveryUrls = ["opc.tcp://localhost:48998/" + name],
                ServerCapabilities = capabilities.ToArrayOf()
            };
        }

        private async Task<ISession> ConnectAsync(string securityPolicy, string? user)
        {
            IUserIdentity identity = user == null ? new UserIdentity() : new UserIdentity(user, "demo"u8);
            ISession session = await ClientFixture.ConnectAsync(ServerUrl, securityPolicy, default, identity)
                .ConfigureAwait(false);
            if (!session.Factory.ContainsEncodeableType(DataTypeIds.ApplicationRecordDataType))
            {
                session.Factory.Builder.AddOpcUaGds().Commit();
            }
            m_sessions.Add(session);
            return session;
        }

        private async Task<NodeId> RegisterAsync(ApplicationRecordDataType record)
        {
            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_RegisterApplication, new Variant(new ExtensionObject(record))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return (NodeId)result.OutputArguments[0];
        }

        private async Task<ApplicationRecordDataType> GetApplicationAsync(NodeId id)
        {
            CallMethodResult result = await CallAsync(Session, MethodIds.Directory_GetApplication, new Variant(id))
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            ApplicationRecordDataType record = null!;
            Assert.That(result.OutputArguments[0].TryGetStructure(out record!), Is.True);
            return record;
        }

        private async Task<ServerOnNetwork[]> QueryServersAsync(
            uint startingRecordId, uint maxRecords, string? applicationUri = null, string[]? capabilities = null)
        {
            CallMethodResult result = await CallAsync(
                Session, MethodIds.Directory_QueryServers,
                new Variant(startingRecordId), new Variant(maxRecords), Variant.From((string)null!),
                Variant.From(applicationUri!), Variant.From((string)null!),
                new Variant(capabilities == null ? default : capabilities.ToArrayOf())).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            return [.. result.OutputArguments[1].GetStructureArray<ServerOnNetwork>()];
        }

        private static DateTime ToDateTime(Variant value)
        {
            Assert.That(value.TryGetValue(out DateTimeUtc time), Is.True, value.ToString());
            return time.ToDateTime();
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
            return response.Results[0];
        }
    }
}
