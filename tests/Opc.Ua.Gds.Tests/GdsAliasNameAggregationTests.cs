// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.AliasNames;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// End-to-end tests of the GDS AliasName Server facet (OPC 10000-17
    /// Annex C): a second reference server, an AliasName Server, registers
    /// with the GDS, which reads its AliasNames over a client session.
    /// </summary>
    /// <remarks>
    /// The GDS host is a reference server too, so its TagVariables also hold
    /// its own aliases; the aggregated nodes are told apart by their
    /// namespace, the GDS application-record namespace.
    /// </remarks>
    [TestFixture]
    [Category("GDS")]
    [Category("AliasNames")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class GdsAliasNameAggregationTests : GdsTestFixture
    {
        protected override void ConfigureGds(GlobalDiscoveryServerConfiguration configuration)
        {
            configuration.EnableAliasNameAggregation = true;
            m_importRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            configuration.LdsImport = new LdsImportConfiguration
            {
                // The test replaces the reader; nothing listens here.
                DiscoveryServerUrls = [ImportedFrom],
                AutoApprove = true,
                PollingInterval = 3600,
                QueryTimeout = 1000,
                StateStorePath = Path.Combine(m_importRoot, "ldsimport.json")
            };
        }

        [OneTimeSetUp]
        public async Task StartAliasNameSourceAsync()
        {
            m_sourcePkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            m_source = new ServerFixture<AliasSourceServer>(t => new AliasSourceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true
            };
            await m_source.LoadConfigurationAsync(m_sourcePkiRoot).ConfigureAwait(false);
            await m_source.StartAsync().ConfigureAwait(false);
            m_sourceUri = m_source.Config.ApplicationUri!;
            m_sourceUrl = Utils.UriSchemeOpcTcp +
                "://localhost:" +
                m_source.Port.ToString(CultureInfo.InvariantCulture);
            m_aggregateNamespace = (ushort)Session.NamespaceUris.GetIndex(
                ApplicationsNodeManager.ApplicationsNamespaceUri);
        }

        [OneTimeTearDown]
        public async Task StopAliasNameSourceAsync()
        {
            if (m_source != null)
            {
                await m_source.StopAsync().ConfigureAwait(false);
            }
            try
            {
                if (m_sourcePkiRoot != null && Directory.Exists(m_sourcePkiRoot))
                {
                    Directory.Delete(m_sourcePkiRoot, true);
                }
                if (m_importRoot != null && Directory.Exists(m_importRoot))
                {
                    Directory.Delete(m_importRoot, true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }

        [Test]
        public async Task RegisteredAliasNameServerIsAggregatedAndRemovedAgainAsync()
        {
            ApplicationsNodeManager manager = ReferenceServer.CurrentInstance.NodeManager.AsyncNodeManagers
                .OfType<ApplicationsNodeManager>().Single();
            Assert.That(manager.AliasNameAggregationEnabled, Is.True);
            Assert.That(manager.AliasNameAggregator, Is.Not.Null, "Startup must await GDS registry readiness.");
            NodeId applicationId = await RegisterAsync(AliasSourceRecord(m_sourceUrl)).ConfigureAwait(false);
            try
            {
                Assert.That(manager.AliasNameAggregator!.GetView().Aliases.Count, Is.GreaterThan(0),
                    "RegisterApplication must complete source aggregation before returning.");
                Assert.That(manager.AliasNameAggregator.NamespaceIndex, Is.EqualTo(m_aggregateNamespace),
                    "The Client and the published manager must agree on the application namespace.");
                Assert.That(
                    manager.AliasNameAggregator.GetView().Aliases.ToArray()!.Select(alias => alias.Name),
                    Does.Contain("TIC101_PV"));
                // Annex C.2: the aliases are merged before RegisterApplication returns.
                ReferenceDescription alias = await FindAggregatedChildAsync(
                    Ua.ObjectIds.TagVariables, "TIC101_PV").ConfigureAwait(false);
                Assert.That(alias, Is.Not.Null, "TIC101_PV of the source is aggregated under TagVariables.");
                Assert.That(alias.TypeDefinition, Is.EqualTo((ExpandedNodeId)Ua.ObjectTypeIds.AliasNameType));

                ExpandedNodeId target = await GetAliasForTargetAsync(ToNodeId(alias.NodeId)).ConfigureAwait(false);
                Assert.That(target.ServerIndex, Is.GreaterThan(0u), "The target lives on the source Server.");
                Assert.That(target.NamespaceUri, Is.Not.Null.And.Not.Empty);
                string[] serverArray = await ReadServerArrayAsync().ConfigureAwait(false);
                Assert.That(serverArray[target.ServerIndex], Is.EqualTo(m_sourceUri),
                    "The ServerArray entry names the source.");

                // The source's own nested category is aggregated with its aliases.
                ReferenceDescription devices = await FindAggregatedChildAsync(
                    Ua.ObjectIds.TagVariables, "Devices").ConfigureAwait(false);
                Assert.That(devices, Is.Not.Null);
                Assert.That(devices.TypeDefinition, Is.EqualTo((ExpandedNodeId)Ua.ObjectTypeIds.AliasNameCategoryType));
                Assert.That(await FindAggregatedChildAsync(ToNodeId(devices.NodeId), "Heater_Power").ConfigureAwait(false),
                    Is.Not.Null);

                // FindAlias on the well-known category returns the GDS's own
                // alias and the aggregated one.
                AliasNameDataType[] found = await FindAliasAsync(Ua.ObjectIds.TagVariables, "Heater_Power")
                    .ConfigureAwait(false);
                Assert.That(found.SelectMany(a => a.ReferencedNodes.ToArray()!).Any(n => n.ServerIndex > 0), Is.True);

                // FindAlias on the aggregated category answers from the merged list.
                AliasNameDataType[] inDevices = await FindAliasAsync(ToNodeId(devices.NodeId), "%")
                    .ConfigureAwait(false);
                Assert.That(inDevices.Select(a => a.AliasName.Name), Is.EquivalentTo(s_deviceAliases));
            }
            finally
            {
                await UnregisterAsync(applicationId).ConfigureAwait(false);
            }

            // Annex C.3: the aliases, the categories and the ServerUri are removed.
            Assert.That(await FindAggregatedChildAsync(Ua.ObjectIds.TagVariables, "TIC101_PV").ConfigureAwait(false),
                Is.Null);
            Assert.That(await FindAggregatedChildAsync(Ua.ObjectIds.TagVariables, "Devices").ConfigureAwait(false),
                Is.Null);
            Assert.That(await ReadServerArrayAsync().ConfigureAwait(false), Does.Not.Contain(m_sourceUri));
            AliasNameDataType[] remaining = await FindAliasAsync(Ua.ObjectIds.TagVariables, "Heater_Power")
                .ConfigureAwait(false);
            Assert.That(remaining.SelectMany(a => a.ReferencedNodes.ToArray()!).All(n => n.ServerIndex == 0), Is.True);
        }

        /// <summary>
        /// The GDS must not connect to a DiscoveryUrl that only a
        /// LocalDiscoveryServer vouches for.
        /// </summary>
        [Test]
        public async Task ServerImportedWithoutApprovalIsNotReadUntilAnAdministratorUpdatesItAsync()
        {
            ApplicationsNodeManager manager = ReferenceServer.CurrentInstance.NodeManager.AsyncNodeManagers
                .OfType<ApplicationsNodeManager>().Single();
            LdsRegistrationImporter importer = manager.LdsRegistrationImporter!;
            var reader = new SingleServerReader { Registration = ImportedSource("ALIAS") };
            importer.Reader = reader;
            NodeId applicationId = NodeId.Null;
            try
            {
                await importer.RefreshAsync().ConfigureAwait(false);
                ApplicationRecordDataType record = await FindApplicationAsync().ConfigureAwait(false);
                applicationId = record.ApplicationId;
                Assert.That(await manager.RefreshAliasNameSourceAsync(applicationId).ConfigureAwait(false), Is.True);
                Assert.That(manager.AliasNameAggregator!.Sources.Contains(applicationId), Is.False);

                await CallDirectoryAsync(
                    MethodIds.Directory_UpdateApplication, new Variant(new ExtensionObject(record)))
                    .ConfigureAwait(false);
                Assert.That(
                    () => manager.AliasNameAggregator.Sources.Contains(applicationId),
                    Is.True.After(30_000, 200));
            }
            finally
            {
                reader.Registration = null;
                await importer.RefreshAsync().ConfigureAwait(false);
                if (!applicationId.IsNull)
                {
                    await UnregisterAsync(applicationId).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// The AliasNames of an imported Server go with its ALIAS capability.
        /// </summary>
        [Test]
        public async Task ImportedServerThatLosesTheAliasCapabilityIsRemovedFromTheAggregateAsync()
        {
            ApplicationsNodeManager manager = ReferenceServer.CurrentInstance.NodeManager.AsyncNodeManagers
                .OfType<ApplicationsNodeManager>().Single();
            LdsRegistrationImporter importer = manager.LdsRegistrationImporter!;
            var reader = new SingleServerReader { Registration = ImportedSource("ALIAS") };
            importer.Reader = reader;
            NodeId applicationId = NodeId.Null;
            try
            {
                await importer.RefreshAsync().ConfigureAwait(false);
                applicationId = (await FindApplicationAsync().ConfigureAwait(false)).ApplicationId;

                // Stands for AliasNames read after an approval.
                manager.AliasNameAggregator!.SetSource(
                    applicationId, new AliasNameSourceSnapshot(m_sourceUri, [], []));
                Assert.That(manager.AliasNameAggregator.Sources.Contains(applicationId), Is.True);

                reader.Registration = ImportedSource("DA");
                await importer.RefreshAsync().ConfigureAwait(false);

                ApplicationRecordDataType record = await FindApplicationAsync().ConfigureAwait(false);
                Assert.That(record.ServerCapabilities[0], Is.EqualTo("DA"));
                Assert.That(manager.AliasNameAggregator.Sources.Contains(applicationId), Is.False);
            }
            finally
            {
                reader.Registration = null;
                await importer.RefreshAsync().ConfigureAwait(false);
                if (!applicationId.IsNull)
                {
                    await UnregisterAsync(applicationId).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task UnreachableAliasNameServerIsRegisteredWithoutAliasesAsync()
        {
            int closedPort = ServerFixtureUtils.GetNextFreeIPPort();
            ApplicationRecordDataType record = AliasSourceRecord(
                Utils.UriSchemeOpcTcp + "://127.0.0.1:" + closedPort.ToString(CultureInfo.InvariantCulture));
            record.ApplicationUri = "urn:localhost:tests:unreachable-alias-source";

            NodeId applicationId = await RegisterAsync(record).ConfigureAwait(false);
            try
            {
                Assert.That(applicationId.IsNull, Is.False);
                Assert.That(await ReadServerArrayAsync().ConfigureAwait(false), Does.Not.Contain(record.ApplicationUri));
            }
            finally
            {
                await UnregisterAsync(applicationId).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ServerWithoutAliasCapabilityIsNotAggregatedAsync()
        {
            ApplicationRecordDataType record = AliasSourceRecord(m_sourceUrl);
            record.ServerCapabilities = ["DA"];

            NodeId applicationId = await RegisterAsync(record).ConfigureAwait(false);
            try
            {
                Assert.That(await FindAggregatedChildAsync(Ua.ObjectIds.TagVariables, "TIC101_PV").ConfigureAwait(false),
                    Is.Null);
                Assert.That(await ReadServerArrayAsync().ConfigureAwait(false), Does.Not.Contain(m_sourceUri));
            }
            finally
            {
                await UnregisterAsync(applicationId).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The AliasName source as a LocalDiscoveryServer reports it.
        /// </summary>
        private LdsRegistration ImportedSource(string capability)
        {
            Assert.That(
                LdsRegistration.TryCreate(
                    new ApplicationDescription
                    {
                        ApplicationUri = m_sourceUri,
                        ApplicationName = new LocalizedText("en-US", "AliasName source"),
                        ApplicationType = ApplicationType.Server,
                        ProductUri = "urn:opcfoundation.org:tests:alias-source",
                        DiscoveryUrls = [m_sourceUrl]
                    },
                    [capability],
                    out LdsRegistration? registration),
                Is.True);
            return registration!;
        }

        private ApplicationRecordDataType AliasSourceRecord(string discoveryUrl)
        {
            return new ApplicationRecordDataType
            {
                ApplicationUri = m_sourceUri,
                ApplicationType = ApplicationType.Server,
                ApplicationNames = new LocalizedText[] { new("en-US", "AliasName source") }.ToArrayOf(),
                ProductUri = "urn:opcfoundation.org:tests:alias-source",
                DiscoveryUrls = new[] { discoveryUrl }.ToArrayOf(),
                ServerCapabilities = ["ALIAS"]
            };
        }

        private async Task<ReferenceDescription> FindAggregatedChildAsync(NodeId parentId, string browseName)
        {
            ReferenceDescription[] children = await BrowseChildrenAsync(parentId).ConfigureAwait(false);
            return children.FirstOrDefault(r =>
                r.BrowseName.Name == browseName &&
                r.NodeId.NamespaceIndex == m_aggregateNamespace)!;
        }

        private async Task<ExpandedNodeId> GetAliasForTargetAsync(NodeId aliasId)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null,
                null,
                0,
                new BrowseDescription[] {
                    new() {
                        NodeId = aliasId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.AliasFor,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                default).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
            Assert.That(response.Results[0].References.Count, Is.EqualTo(1));
            return response.Results[0].References[0].NodeId;
        }

        private async Task<string[]> ReadServerArrayAsync()
        {
            DataValue value = await Session.ReadValueAsync(Ua.VariableIds.Server_ServerArray).ConfigureAwait(false);
            return value.WrappedValue.GetStringArray().ToArray()!;
        }

        private async Task<AliasNameDataType[]> FindAliasAsync(NodeId categoryId, string pattern)
        {
            ReferenceDescription method = await FindChildAsync(categoryId, Ua.BrowseNames.FindAlias).ConfigureAwait(false);
            Assert.That(method, Is.Not.Null, $"FindAlias on {categoryId}");
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[] {
                    new() {
                        ObjectId = categoryId,
                        MethodId = ToNodeId(method.NodeId),
                        InputArguments = new Variant[] { pattern, ReferenceTypeIds.AliasFor }.ToArrayOf()
                    }
                }.ToArrayOf(),
                default).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                $"FindAlias failed: {response.Results[0].StatusCode}");
            return [.. response.Results[0].OutputArguments[0].GetStructureArray<AliasNameDataType>()];
        }

        private async Task<NodeId> RegisterAsync(ApplicationRecordDataType record)
        {
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[] {
                    new() {
                        ObjectId = ToNodeId(ObjectIds.Directory),
                        MethodId = ToNodeId(MethodIds.Directory_RegisterApplication),
                        InputArguments = new Variant[] { new(new ExtensionObject(record)) }.ToArrayOf()
                    }
                }.ToArrayOf(),
                default).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                $"RegisterApplication failed: {response.Results[0].StatusCode}");
            return (NodeId)response.Results[0].OutputArguments[0];
        }

        private async Task UnregisterAsync(NodeId applicationId)
        {
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[] {
                    new() {
                        ObjectId = ToNodeId(ObjectIds.Directory),
                        MethodId = ToNodeId(MethodIds.Directory_UnregisterApplication),
                        InputArguments = new Variant[] { new(applicationId) }.ToArrayOf()
                    }
                }.ToArrayOf(),
                default).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                $"UnregisterApplication failed: {response.Results[0].StatusCode}");
        }

        private async Task<ApplicationRecordDataType> FindApplicationAsync()
        {
            CallMethodResult result = await CallDirectoryAsync(
                MethodIds.Directory_FindApplications, new Variant(m_sourceUri)).ConfigureAwait(false);
            return result.OutputArguments[0].GetStructureArray<ApplicationRecordDataType>().ToArray()!.Single();
        }

        private async Task<CallMethodResult> CallDirectoryAsync(ExpandedNodeId methodId, Variant argument)
        {
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[] {
                    new() {
                        ObjectId = ToNodeId(ObjectIds.Directory),
                        MethodId = ToNodeId(methodId),
                        InputArguments = [argument]
                    }
                }.ToArrayOf(),
                default).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                $"{methodId} failed: {response.Results[0].StatusCode}");
            return response.Results[0];
        }

        private sealed class SingleServerReader : ILdsRegistrationReader
        {
            public LdsRegistration? Registration { get; set; }

            public ValueTask<LdsRegistrationSnapshot> ReadAsync(
                string discoveryUrl, int maxRecords, CancellationToken ct)
            {
                return new ValueTask<LdsRegistrationSnapshot>(
                    new LdsRegistrationSnapshot(Registration == null ? [] : [Registration], 0));
            }
        }

        private const string ImportedFrom = "opc.tcp://127.0.0.1:1";
        private string? m_importRoot;
        private static readonly string[] s_deviceAliases = ["Pump1_Status", "Heater_Power"];
        private ServerFixture<AliasSourceServer> m_source;
        private string m_sourcePkiRoot;
        private string m_sourceUri;
        private string m_sourceUrl;
        private ushort m_aggregateNamespace;
    }

    /// <summary>
    /// The reference server under another name, so the test fixture gives it an
    /// ApplicationUri of its own (the GDS host is a reference server too).
    /// </summary>
    public sealed class AliasSourceServer : ReferenceServer
    {
        public AliasSourceServer(ITelemetryContext telemetry)
            : base(telemetry)
        {
        }
    }
}
