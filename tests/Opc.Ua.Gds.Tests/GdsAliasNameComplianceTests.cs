// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Gds.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// Test cases of the website CUs "AliasName Aggregation" and "AliasName
    /// ModelChange" (test suite 3335): the GDS AliasName Server facet
    /// (OPC 10000-17 Annex C) with one, two and three registered AliasName
    /// Servers. Every source is a reference server with aliases of its own
    /// (prefix <c>SrcA</c>, <c>SrcB</c>, <c>SrcC</c>) next to the standard
    /// reference aliases, in the standard TagVariables category and in the
    /// custom Devices category.
    /// </summary>
    /// <remarks>
    /// The website numbers the cases 000-020 for one source, 021-029 for two
    /// and 030-038 for three; AliasName ModelChange 001-004, 005-009 and
    /// 010-014 likewise. Each test carries the case ids of all three
    /// configurations and runs once per configuration.
    /// </remarks>
    [TestFixture(1)]
    [TestFixture(2)]
    [TestFixture(3)]
    [Category("GDS")]
    [Category("AliasNames")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class GdsAliasNameComplianceTests : GdsTestFixture
    {
        private const string Aggregation = "AliasName Aggregation | ";
        private const string ModelChange = "AliasName ModelChange | ";
        private static readonly string[] s_prefixes = ["SrcA", "SrcB", "SrcC"];
        private static readonly string[] s_ownAliases = ["Temperature", "Level", "Pressure"];
        private static readonly string[] s_referenceDeviceAliases = ["Pump1_Status", "Heater_Power"];

        private readonly int m_sourceCount;
        private readonly List<AliasSource> m_sources = [];
        private readonly List<string> m_pkiRoots = [];
        private readonly List<NodeId> m_applicationIds = [];
        private ushort m_aggregateNamespace;

        public GdsAliasNameComplianceTests(int sourceCount)
        {
            m_sourceCount = sourceCount;
        }

        protected override void ConfigureGds(GlobalDiscoveryServerConfiguration configuration)
        {
            configuration.EnableAliasNameAggregation = true;
        }

        [OneTimeSetUp]
        public async Task StartSourcesAsync()
        {
            m_aggregateNamespace = (ushort)Session.NamespaceUris.GetIndex(
                ApplicationsNodeManager.ApplicationsNamespaceUri);
            Func<Task<AliasSource>>[] starters =
            [
                () => StartSourceAsync(t => new SrcAAliasServer(t)),
                () => StartSourceAsync(t => new SrcBAliasServer(t)),
                () => StartSourceAsync(t => new SrcCAliasServer(t))
            ];
            for (int i = 0; i < m_sourceCount; i++)
            {
                m_sources.Add(await starters[i]().ConfigureAwait(false));
            }
            await RegisterAllAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task StopSourcesAsync()
        {
            foreach (NodeId applicationId in m_applicationIds)
            {
                try
                {
                    await CallDirectoryAsync(MethodIds.Directory_UnregisterApplication, new Variant(applicationId))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // the GDS stops anyway
                }
            }
            foreach (AliasSource source in m_sources)
            {
                await source.Stop().ConfigureAwait(false);
            }
            foreach (string pkiRoot in m_pkiRoots)
            {
                try
                {
                    Directory.Delete(pkiRoot, true);
                }
                catch
                {
                    // best-effort cleanup
                }
            }
        }

        [Test]
        [Property("Compliance", Aggregation + "000")]
        [Property("Compliance", Aggregation + "021")]
        [Property("Compliance", Aggregation + "030")]
        public async Task AliasesTreeHoldsTheAggregatedCategoriesAndAliasesAsync()
        {
            List<(ReferenceDescription Node, NodeId Parent)> tree = await WalkAsync(Ua.ObjectIds.Aliases)
                .ConfigureAwait(false);
            ReferenceDescription[] aggregatedAliases = tree
                .Select(t => t.Node)
                .Where(n => n.NodeId.NamespaceIndex == m_aggregateNamespace &&
                    n.TypeDefinition == (ExpandedNodeId)Ua.ObjectTypeIds.AliasNameType)
                .ToArray();
            foreach (string alias in ExpectedOwnAliases())
            {
                Assert.That(aggregatedAliases.Select(a => a.BrowseName.Name), Does.Contain(alias));
            }
            string[] serverArray = await ReadServerArrayAsync().ConfigureAwait(false);
            foreach (ReferenceDescription alias in aggregatedAliases)
            {
                ReferenceDescription[] targets = await BrowseAsync(
                    ToNodeId(alias.NodeId), ReferenceTypeIds.AliasFor).ConfigureAwait(false);
                Assert.That(targets, Is.Not.Empty, alias.BrowseName.Name);
                foreach (ReferenceDescription target in targets)
                {
                    Assert.That(target.NodeId.ServerIndex, Is.GreaterThan(0u), alias.BrowseName.Name);
                    Assert.That(SourceUris(), Does.Contain(serverArray[target.NodeId.ServerIndex]));
                }
            }
        }

        [Test]
        [Property("Compliance", Aggregation + "001")]
        [Property("Compliance", Aggregation + "002")]
        [Property("Compliance", Aggregation + "022")]
        [Property("Compliance", Aggregation + "023")]
        [Property("Compliance", Aggregation + "031")]
        [Property("Compliance", Aggregation + "032")]
        public async Task FindAliasReturnsEveryKnownAliasByNameAsync()
        {
            foreach (string alias in ExpectedOwnAliases().Concat(["TIC101_PV", "Heater_Power"]))
            {
                AliasNameDataType[] found = await FindAliasAsync(Ua.ObjectIds.Aliases, alias).ConfigureAwait(false);
                Assert.That(found, Is.Not.Empty, alias);
                Assert.That(found.Select(a => a.AliasName.Name), Is.All.EqualTo(alias), alias);
                Assert.That(found.SelectMany(a => a.ReferencedNodes.ToArray()!).Any(n => n.ServerIndex > 0), Is.True, alias);
            }

            // The standard reference aliases exist on the GDS and on every
            // source: the aggregated entries reference each source once.
            AliasNameDataType[] shared = await FindAliasAsync(Ua.ObjectIds.Aliases, "TIC101_PV").ConfigureAwait(false);
            Assert.That(
                shared.SelectMany(a => a.ReferencedNodes.ToArray()!).Where(n => n.ServerIndex > 0)
                    .Select(n => n.ServerIndex).Distinct().Count(),
                Is.EqualTo(m_sourceCount));
        }

        [Test]
        [Property("Compliance", Aggregation + "003")]
        [Property("Compliance", Aggregation + "004")]
        [Property("Compliance", Aggregation + "024")]
        [Property("Compliance", Aggregation + "025")]
        [Property("Compliance", Aggregation + "033")]
        [Property("Compliance", Aggregation + "034")]
        public async Task FindAliasWithWildcardOnEveryCategoryAsync()
        {
            AliasNameDataType[] all = await FindAliasAsync(Ua.ObjectIds.Aliases, "%").ConfigureAwait(false);
            Assert.That(all.Select(a => a.AliasName.Name), Is.SupersetOf(ExpectedOwnAliases()));

            foreach (NodeId category in await CategoriesAsync(Ua.ObjectIds.Aliases).ConfigureAwait(false))
            {
                AliasNameDataType[] inCategory = await FindAliasAsync(category, "%").ConfigureAwait(false);
                Assert.That(all.Select(a => a.AliasName.Name), Is.SupersetOf(inCategory.Select(a => a.AliasName.Name)),
                    "a category holds a subset of Aliases: " + category);
            }

            AliasNameDataType[] devices = await FindAliasAsync(
                await AggregatedDevicesAsync().ConfigureAwait(false), "%").ConfigureAwait(false);
            Assert.That(devices.Select(a => a.AliasName.Name), Is.SupersetOf(s_referenceDeviceAliases));
            Assert.That(devices.Select(a => a.AliasName.Name), Is.SupersetOf(ExpectedDeviceAliases()));
        }

        [TestCase("Src%")]
        [TestCase("%Level")]
        [TestCase("%_Pres%")]
        [TestCase("[a-c]%")]
        [TestCase("[^a-c]%")]
        [TestCase("%[a-c]")]
        [TestCase("%[^a-c]")]
        [TestCase("%[^j-l]%")]
        [Property("Compliance", Aggregation + "005")]
        [Property("Compliance", Aggregation + "006")]
        [Property("Compliance", Aggregation + "007")]
        [Property("Compliance", Aggregation + "008")]
        [Property("Compliance", Aggregation + "009")]
        [Property("Compliance", Aggregation + "010")]
        [Property("Compliance", Aggregation + "011")]
        [Property("Compliance", Aggregation + "012")]
        public async Task FindAliasMatchesTheLikePatternAsync(string pattern)
        {
            AliasNameDataType[] all = await FindAliasAsync(Ua.ObjectIds.Aliases, "%").ConfigureAwait(false);
            var like = new Regex(LikeToRegex(pattern), RegexOptions.CultureInvariant);
            string[] expected = all.Select(a => a.AliasName.Name!).Where(n => like.IsMatch(n)).ToArray();

            AliasNameDataType[] found = await FindAliasAsync(Ua.ObjectIds.Aliases, pattern).ConfigureAwait(false);
            Assert.That(found.Select(a => a.AliasName.Name), Is.EquivalentTo(expected), pattern);
            if (pattern == "Src%")
            {
                Assert.That(found, Has.Length.EqualTo(m_sourceCount * (s_ownAliases.Length + 1)));
            }
        }

        [Test]
        [Property("Compliance", Aggregation + "013")]
        [Property("Compliance", Aggregation + "014")]
        public async Task FindAliasWithAnotherReferenceTypeFindsNothingAsync()
        {
            foreach (NodeId category in await AllCategoriesAsync().ConfigureAwait(false))
            {
                // OPC 10000-17 §6.3.2: the filter is AliasFor or one of its
                // subtypes, so another ReferenceType is not a valid argument.
                CallMethodResult result = await CallFindAliasAsync(
                    category, new Variant("%"), new Variant(ReferenceTypeIds.HasSubtype)).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument), category.ToString());
            }
        }

        [Test]
        [Property("Compliance", Aggregation + "015")]
        [Property("Compliance", Aggregation + "016")]
        [Property("Compliance", Aggregation + "026")]
        [Property("Compliance", Aggregation + "027")]
        [Property("Compliance", Aggregation + "035")]
        [Property("Compliance", Aggregation + "036")]
        public async Task FindAliasWithNullPatternAsync()
        {
            foreach (NodeId category in await AllCategoriesAsync().ConfigureAwait(false))
            {
                CallMethodResult result = await CallFindAliasAsync(
                    category, new Variant((string)null!), new Variant(ReferenceTypeIds.AliasFor)).ConfigureAwait(false);
                // A null search pattern is a valid String that no alias name
                // matches (the Like operator of OPC 10000-4 has no wildcard in it).
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                Assert.That(result.OutputArguments[0].GetStructureArray<AliasNameDataType>().Count, Is.Zero,
                    category.ToString());
            }
        }

        [Test]
        [Property("Compliance", Aggregation + "017")]
        [Property("Compliance", Aggregation + "018")]
        [Property("Compliance", Aggregation + "028")]
        [Property("Compliance", Aggregation + "029")]
        [Property("Compliance", Aggregation + "037")]
        [Property("Compliance", Aggregation + "038")]
        public async Task FindAliasWithNonReferenceTypeFilterIsRejectedAsync()
        {
            foreach (NodeId category in await AllCategoriesAsync().ConfigureAwait(false))
            {
                CallMethodResult result = await CallFindAliasAsync(
                    category, new Variant("%"), new Variant(Ua.ObjectIds.Server)).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument), category.ToString());
            }
        }

        [Test]
        [Property("Compliance", ModelChange + "001")]
        [Property("Compliance", ModelChange + "002")]
        [Property("Compliance", ModelChange + "003")]
        [Property("Compliance", ModelChange + "004")]
        [Property("Compliance", ModelChange + "005")]
        [Property("Compliance", ModelChange + "006")]
        [Property("Compliance", ModelChange + "007")]
        [Property("Compliance", ModelChange + "008")]
        [Property("Compliance", ModelChange + "009")]
        [Property("Compliance", ModelChange + "010")]
        [Property("Compliance", ModelChange + "011")]
        [Property("Compliance", ModelChange + "012")]
        [Property("Compliance", ModelChange + "013")]
        [Property("Compliance", ModelChange + "014")]
        public async Task RegisterUnregisterAndReregisterChangeTheModelAsync()
        {
            await UnregisterAllAsync().ConfigureAwait(false);
            try
            {
                Assert.That(await AggregatedAliasNamesAsync().ConfigureAwait(false), Is.Empty,
                    "no aliases while no source is registered");

                await RegisterAllAsync().ConfigureAwait(false);
                Assert.That(await AggregatedAliasNamesAsync().ConfigureAwait(false), Is.SupersetOf(ExpectedOwnAliases()));

                // Unregister the sources one at a time: the aliases of the
                // remaining sources stay.
                for (int i = 0; i < m_sourceCount; i++)
                {
                    await CallDirectoryAsync(MethodIds.Directory_UnregisterApplication, new Variant(m_applicationIds[0]))
                        .ConfigureAwait(false);
                    m_applicationIds.RemoveAt(0);
                    string[] names = await AggregatedAliasNamesAsync().ConfigureAwait(false);
                    foreach (string own in OwnAliases(s_prefixes[i]))
                    {
                        Assert.That(names, Does.Not.Contain(own));
                    }
                    for (int j = i + 1; j < m_sourceCount; j++)
                    {
                        Assert.That(names, Is.SupersetOf(OwnAliases(s_prefixes[j])));
                    }
                    Assert.That(await ReadServerArrayAsync().ConfigureAwait(false),
                        Does.Not.Contain(m_sources[i].ApplicationUri));
                }
                Assert.That(await AggregatedAliasNamesAsync().ConfigureAwait(false), Is.Empty);
            }
            finally
            {
                await RegisterAllAsync().ConfigureAwait(false);
            }
            Assert.That(await AggregatedAliasNamesAsync().ConfigureAwait(false), Is.SupersetOf(ExpectedOwnAliases()));
        }

        private async Task<AliasSource> StartSourceAsync<T>(Func<ITelemetryContext, T> factory)
            where T : ReferenceServer
        {
            string pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            m_pkiRoots.Add(pkiRoot);
            var source = new ServerFixture<T>(factory)
            {
                AutoAccept = true,
                SecurityNone = true
            };
            await source.LoadConfigurationAsync(pkiRoot).ConfigureAwait(false);
            await source.StartAsync().ConfigureAwait(false);
            return new AliasSource(source.Config.ApplicationUri!, source.Port, source.StopAsync);
        }

        private sealed record AliasSource(string ApplicationUri, int Port, Func<Task> Stop);

        private IEnumerable<string> ExpectedOwnAliases()
        {
            return s_prefixes.Take(m_sourceCount).SelectMany(OwnAliases);
        }

        private IEnumerable<string> ExpectedDeviceAliases()
        {
            return s_prefixes.Take(m_sourceCount).Select(p => p + "_Valve");
        }

        private static IEnumerable<string> OwnAliases(string prefix)
        {
            return s_ownAliases.Select(a => prefix + "_" + a).Append(prefix + "_Valve");
        }

        private IEnumerable<string> SourceUris()
        {
            return m_sources.Select(s => s.ApplicationUri);
        }

        private async Task RegisterAllAsync()
        {
            foreach (AliasSource source in m_sources)
            {
                var record = new ApplicationRecordDataType
                {
                    ApplicationUri = source.ApplicationUri,
                    ApplicationType = ApplicationType.Server,
                    ApplicationNames = [new LocalizedText("en-US", "AliasName source " + source.ApplicationUri)],
                    ProductUri = "urn:opcfoundation.org:tests:alias-source",
                    DiscoveryUrls =
                    [
                        Utils.UriSchemeOpcTcp + "://localhost:" + source.Port.ToString(CultureInfo.InvariantCulture)
                    ],
                    ServerCapabilities = ["ALIAS"]
                };
                CallMethodResult result = await CallDirectoryAsync(
                    MethodIds.Directory_RegisterApplication, new Variant(new ExtensionObject(record))).ConfigureAwait(false);
                m_applicationIds.Add((NodeId)result.OutputArguments[0]);
            }

            // RegisterApplication waits only a bounded time for the GDS to
            // read the new sources; wait here until every alias arrived.
            string[] expected = ExpectedOwnAliases().ToArray();
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (true)
            {
                string[] names = await AggregatedAliasNamesAsync().ConfigureAwait(false);
                if (!expected.Except(names).Any())
                {
                    return;
                }
                if (DateTime.UtcNow > deadline)
                {
                    Assert.Fail("Aliases not aggregated: " + string.Join(", ", expected.Except(names)));
                }
                await Task.Delay(250).ConfigureAwait(false);
            }
        }

        private async Task UnregisterAllAsync()
        {
            foreach (NodeId applicationId in m_applicationIds)
            {
                await CallDirectoryAsync(MethodIds.Directory_UnregisterApplication, new Variant(applicationId))
                    .ConfigureAwait(false);
            }
            m_applicationIds.Clear();
        }

        private async Task<string[]> AggregatedAliasNamesAsync()
        {
            AliasNameDataType[] all = await FindAliasAsync(Ua.ObjectIds.Aliases, "%").ConfigureAwait(false);
            return all
                .Where(a => a.ReferencedNodes.ToArray()!.Any(n => n.ServerIndex > 0))
                .Select(a => a.AliasName.Name!)
                .Where(n => s_prefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)))
                .ToArray();
        }

        private async Task<NodeId> AggregatedDevicesAsync()
        {
            ReferenceDescription[] children = await BrowseChildrenAsync(Ua.ObjectIds.TagVariables).ConfigureAwait(false);
            ReferenceDescription? devices = children.FirstOrDefault(r =>
                r.BrowseName.Name == "Devices" && r.NodeId.NamespaceIndex == m_aggregateNamespace);
            Assert.That(devices, Is.Not.Null, "the custom Devices category of the sources is aggregated");
            return ToNodeId(devices!.NodeId);
        }

        private async Task<List<NodeId>> CategoriesAsync(NodeId parent)
        {
            var categories = new List<NodeId>();
            foreach (ReferenceDescription child in await BrowseChildrenAsync(parent).ConfigureAwait(false))
            {
                if (child.TypeDefinition == (ExpandedNodeId)Ua.ObjectTypeIds.AliasNameCategoryType)
                {
                    NodeId id = ToNodeId(child.NodeId);
                    categories.Add(id);
                    categories.AddRange(await CategoriesAsync(id).ConfigureAwait(false));
                }
            }
            return categories;
        }

        private async Task<List<NodeId>> AllCategoriesAsync()
        {
            List<NodeId> categories = await CategoriesAsync(Ua.ObjectIds.Aliases).ConfigureAwait(false);
            categories.Insert(0, Ua.ObjectIds.Aliases);
            return categories;
        }

        private async Task<List<(ReferenceDescription Node, NodeId Parent)>> WalkAsync(NodeId root)
        {
            var result = new List<(ReferenceDescription, NodeId)>();
            var queue = new Queue<NodeId>([root]);
            var seen = new HashSet<NodeId> { root };
            while (queue.Count > 0)
            {
                NodeId parent = queue.Dequeue();
                foreach (ReferenceDescription child in await BrowseChildrenAsync(parent).ConfigureAwait(false))
                {
                    if (child.NodeId.ServerIndex != 0)
                    {
                        continue;
                    }
                    NodeId id = ToNodeId(child.NodeId);
                    result.Add((child, parent));
                    if (child.NodeClass == NodeClass.Object && seen.Add(id))
                    {
                        queue.Enqueue(id);
                    }
                }
            }
            return result;
        }

        private async Task<ReferenceDescription[]> BrowseAsync(NodeId nodeId, NodeId referenceTypeId)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = nodeId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = referenceTypeId,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
            return [.. response.Results[0].References];
        }

        private async Task<string[]> ReadServerArrayAsync()
        {
            DataValue value = await Session.ReadValueAsync(Ua.VariableIds.Server_ServerArray).ConfigureAwait(false);
            return value.WrappedValue.GetStringArray().ToArray()!;
        }

        private async Task<AliasNameDataType[]> FindAliasAsync(NodeId categoryId, string pattern)
        {
            CallMethodResult result = await CallFindAliasAsync(
                categoryId, new Variant(pattern), new Variant(ReferenceTypeIds.AliasFor)).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, $"FindAlias({pattern}) on {categoryId}: {result.StatusCode}");
            return [.. result.OutputArguments[0].GetStructureArray<AliasNameDataType>()];
        }

        private async Task<CallMethodResult> CallFindAliasAsync(NodeId categoryId, params Variant[] arguments)
        {
            ReferenceDescription method = await FindChildAsync(categoryId, Ua.BrowseNames.FindAlias).ConfigureAwait(false);
            Assert.That(method, Is.Not.Null, $"FindAlias on {categoryId}");
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = categoryId,
                        MethodId = ToNodeId(method.NodeId),
                        InputArguments = arguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<CallMethodResult> CallDirectoryAsync(ExpandedNodeId methodId, params Variant[] arguments)
        {
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = ToNodeId(ObjectIds.Directory),
                        MethodId = ToNodeId(methodId),
                        InputArguments = arguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True, response.Results[0].StatusCode.ToString());
            return response.Results[0];
        }

        /// <summary>
        /// OPC 10000-4 §7.7.3.6 Like operator: % any string, _ any character,
        /// [list] one character of the list, [^list] one character not in it.
        /// </summary>
        private static string LikeToRegex(string pattern)
        {
            var regex = new StringBuilder("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                switch (c)
                {
                    case '%':
                        regex.Append(".*");
                        break;
                    case '_':
                        regex.Append('.');
                        break;
                    case '[':
                        int end = i + 1;
                        while (pattern[end] != ']')
                        {
                            end++;
                        }
                        regex.Append(pattern, i, end - i + 1);
                        i = end;
                        break;
                    default:
                        regex.Append(Regex.Escape(c.ToString()));
                        break;
                }
            }
            return regex.Append('$').ToString();
        }
    }

    /// <summary>
    /// A reference server that adds aliases of its own, named after a prefix,
    /// to the standard TagVariables category and to the custom Devices category.
    /// </summary>
    public abstract class PrefixedAliasSourceServer : ReferenceServer
    {
        private readonly string m_prefix;

        protected PrefixedAliasSourceServer(ITelemetryContext telemetry, string prefix)
            : base(telemetry)
        {
            m_prefix = prefix;
        }

        protected override async ValueTask OnNodeManagerStartedAsync(
            IServerInternal server,
            CancellationToken cancellationToken = default)
        {
            if (server is not IAliasNameStoreRegistryProvider provider ||
                provider.AliasNameStoreRegistry.GetStoreForCategory(Ua.ObjectIds.TagVariables) is not InMemoryAliasNameStore store)
            {
                throw new InvalidOperationException("The reference alias store is missing.");
            }
            ushort ns = (ushort)server.NamespaceUris.GetIndex(Quickstarts.ReferenceServer.Namespaces.ReferenceServer);
            ushort diagnostics = (ushort)server.NamespaceUris.GetIndex(Ua.Namespaces.OpcUa + "Diagnostics");
            store.Seed(Ua.ObjectIds.TagVariables, m_prefix + "_Temperature",
                new ExpandedNodeId("Scalar_Static_Double", ns), serverUri: null, referenceTypeId: ReferenceTypeIds.AliasFor);
            store.Seed(Ua.ObjectIds.TagVariables, m_prefix + "_Level",
                new ExpandedNodeId("Scalar_Static_Float", ns), serverUri: null, referenceTypeId: ReferenceTypeIds.AliasFor);
            store.Seed(Ua.ObjectIds.TagVariables, m_prefix + "_Pressure",
                new ExpandedNodeId("Scalar_Static_Int32", ns), serverUri: null, referenceTypeId: ReferenceTypeIds.AliasFor);
            store.Seed(new NodeId("Devices", diagnostics), m_prefix + "_Valve",
                new ExpandedNodeId("Scalar_Static_Boolean", ns), serverUri: null, referenceTypeId: ReferenceTypeIds.AliasFor);
            await base.OnNodeManagerStartedAsync(server, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The first AliasName source (own ApplicationUri via its type name).</summary>
    public sealed class SrcAAliasServer(ITelemetryContext telemetry) : PrefixedAliasSourceServer(telemetry, "SrcA");

    /// <summary>The second AliasName source.</summary>
    public sealed class SrcBAliasServer(ITelemetryContext telemetry) : PrefixedAliasSourceServer(telemetry, "SrcB");

    /// <summary>The third AliasName source.</summary>
    public sealed class SrcCAliasServer(ITelemetryContext telemetry) : PrefixedAliasSourceServer(telemetry, "SrcC");
}
