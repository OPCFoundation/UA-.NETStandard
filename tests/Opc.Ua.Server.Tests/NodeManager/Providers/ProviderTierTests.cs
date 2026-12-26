// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The three provider tiers hosted side by side: the simple tier, the in-memory tier
    /// and the raw tier, the external-reference protocol between them, and Browse /
    /// TranslateBrowsePath parity between the in-memory and the raw tier serving the
    /// same tree.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class ProviderTierTests
    {
        private static readonly string[] s_paths =
            ["Plant", "Plant.Line", "Plant.Line.Station", "Plant.Line.Station.Speed"];

        private string m_pkiRoot = null!;
        private ServerFixture<ProviderTierTestServer> m_fixture = null!;
        private ProviderTierTestServer m_server = null!;
        private RequestHeader m_requestHeader = null!;
        private SecureChannelContext m_secureChannelContext = null!;

        [OneTimeSetUp]
        public async Task SetUpAsync()
        {
            m_pkiRoot = Path.Combine(Path.GetTempPath(), "ua-provider-tiers-" + Guid.NewGuid().ToString("N"));
            m_fixture = new ServerFixture<ProviderTierTestServer>(
                telemetry => new ProviderTierTestServer(telemetry))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            m_server = await m_fixture.StartAsync(m_pkiRoot).ConfigureAwait(false);
            (m_requestHeader, m_secureChannelContext) = await m_server
                .CreateAndActivateSessionAsync(nameof(ProviderTierTests))
                .ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task TearDownAsync()
        {
            if (m_requestHeader is not null)
            {
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                await m_server
                    .CloseSessionAsync(m_secureChannelContext, m_requestHeader, true, RequestLifetime.None)
                    .ConfigureAwait(false);
            }
            m_server?.Dispose();
            if (m_fixture is not null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
            if (!string.IsNullOrEmpty(m_pkiRoot) && Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        [Test]
        public async Task ObjectsFolderOrganizesTheRootOfEveryTierAsync()
        {
            ArrayOf<ReferenceDescription> references = await BrowseAsync(
                ObjectIds.ObjectsFolder, BrowseDirection.Forward).ConfigureAwait(false);
            string[] names = [.. references.ToList().Select(r => Ns(r.NodeId) + ":" + r.BrowseName.Name)];

            Assert.That(names, Does.Contain(ProviderTierTestServer.SimpleNamespaceUri + ":Machine"));
            Assert.That(names, Does.Contain(ProviderTierTestServer.InMemoryNamespaceUri + ":Plant"));
            Assert.That(names, Does.Contain(ProviderTierTestServer.RawNamespaceUri + ":Plant"));
        }

        [Test]
        public async Task SimpleTierReadsWritesAndCallsAsync()
        {
            NodeId temperature = SimpleId("Machine.Temperature");
            NodeId setpoint = SimpleId("Machine.Setpoint");

            DataValue value = await ReadValueAsync(temperature).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out double celsius), Is.True);
            Assert.That(celsius, Is.EqualTo(21.5));

            Assert.That(
                await WriteValueAsync(setpoint, Variant.From(25.0)).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
            DataValue written = await ReadValueAsync(setpoint).ConfigureAwait(false);
            Assert.That(written.WrappedValue.TryGetValue(out double target), Is.True);
            Assert.That(target, Is.EqualTo(25.0));

            StatusCode readOnly = await WriteValueAsync(temperature, Variant.From(30.0)).ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(readOnly), Is.True);

            int calls = m_server.ResetCalls;
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            CallResponse response = await m_server.CallAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new CallMethodRequest { ObjectId = SimpleId("Machine"), MethodId = SimpleId("Machine.Reset") }],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(m_server.ResetCalls, Is.EqualTo(calls + 1));
        }

        [Test]
        public async Task RawTierReadsAndWritesThroughItsSlicesAsync()
        {
            NodeId speed = m_server.RawProvider.Id("Plant.Line.Station.Speed");
            DataValue value = await ReadValueAsync(speed).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out double initial), Is.True);
            Assert.That(initial, Is.EqualTo(42.0));

            Assert.That(
                await WriteValueAsync(speed, Variant.From(43.0)).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
            DataValue written = await ReadValueAsync(speed).ConfigureAwait(false);
            Assert.That(written.WrappedValue.TryGetValue(out double updated), Is.True);
            Assert.That(updated, Is.EqualTo(43.0));
            await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false);
        }

        [Test]
        public async Task RawTierRejectsCallsOfNodesThatAreNoMethodsAsync()
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            CallResponse response = await m_server.CallAsync(
                m_secureChannelContext,
                m_requestHeader,
                [
                    new CallMethodRequest
                    {
                        ObjectId = m_server.RawProvider.Id("Plant.Line.Station"),
                        MethodId = m_server.RawProvider.Id("Plant.Line.Station.Speed")
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
        }

        [Test]
        public async Task BrowseOfRawAndInMemoryTiersAgreeAsync()
        {
            foreach (string path in s_paths)
            {
                foreach (BrowseDirection direction in new[] { BrowseDirection.Forward, BrowseDirection.Inverse, BrowseDirection.Both })
                {
                    string[] inMemory = Normalize(
                        await BrowseAsync(InMemoryId(path), direction).ConfigureAwait(false));
                    string[] raw = Normalize(
                        await BrowseAsync(m_server.RawProvider.Id(path), direction).ConfigureAwait(false));
                    Assert.That(raw, Is.EqualTo(inMemory), $"{path} {direction}");
                }
            }
        }

        [Test]
        public async Task BrowseNextPagesRawTierReferencesAsync()
        {
            NodeId station = m_server.RawProvider.Id("Plant.Line.Station");
            string[] all = Normalize(await BrowseAsync(station, BrowseDirection.Both).ConfigureAwait(false));

            var paged = new List<ReferenceDescription>();
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            BrowseResponse first = await m_server.BrowseAsync(
                m_secureChannelContext,
                m_requestHeader,
                null,
                1,
                [Describe(station, BrowseDirection.Both)],
                RequestLifetime.None).ConfigureAwait(false);
            paged.AddRange(first.Results[0].References.ToList());
            ByteString continuationPoint = first.Results[0].ContinuationPoint;
            while (!continuationPoint.IsEmpty)
            {
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                BrowseNextResponse next = await m_server.BrowseNextAsync(
                    m_secureChannelContext,
                    m_requestHeader,
                    false,
                    [continuationPoint],
                    RequestLifetime.None).ConfigureAwait(false);
                paged.AddRange(next.Results[0].References.ToList());
                continuationPoint = next.Results[0].ContinuationPoint;
            }
            Assert.That(Normalize((IEnumerable<ReferenceDescription>)paged), Is.EqualTo(all));
        }

        [Test]
        public async Task TranslateBrowsePathOfRawAndInMemoryTiersAgreeAsync()
        {
            foreach ((string uri, Func<string, NodeId> id) in new (string, Func<string, NodeId>)[]
            {
                (ProviderTierTestServer.InMemoryNamespaceUri, InMemoryId),
                (ProviderTierTestServer.RawNamespaceUri, m_server.RawProvider.Id)
            })
            {
                ushort ns = (ushort)m_server.CurrentInstance.NamespaceUris.GetIndex(uri);
                var path = new BrowsePath
                {
                    StartingNode = ObjectIds.ObjectsFolder,
                    RelativePath = new RelativePath
                    {
                        Elements =
                        [
                            Element(ReferenceTypeIds.Organizes, "Plant", ns),
                            Element(ReferenceTypeIds.Organizes, "Line", ns),
                            Element(ReferenceTypeIds.Organizes, "Station", ns),
                            Element(ReferenceTypeIds.HasComponent, "Speed", ns)
                        ]
                    }
                };
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                TranslateBrowsePathsToNodeIdsResponse response = await m_server
                    .TranslateBrowsePathsToNodeIdsAsync(
                        m_secureChannelContext, m_requestHeader, [path], RequestLifetime.None)
                    .ConfigureAwait(false);
                BrowsePathResult result = response.Results[0];
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), uri);
                Assert.That(result.Targets.Count, Is.EqualTo(1), uri);
                Assert.That(
                    ExpandedNodeId.ToNodeId(result.Targets[0].TargetId, m_server.CurrentInstance.NamespaceUris),
                    Is.EqualTo(id("Plant.Line.Station.Speed")),
                    uri);
            }
        }

        [Test]
        public void HostRecordsWhoDeclaredEachExternalReference()
        {
            var master = (MasterNodeManager)m_server.CurrentInstance.NodeManager;
            IAsyncNodeManager raw = master.AsyncNodeManagers
                .First(manager => manager.NamespaceUris.Contains(ProviderTierTestServer.RawNamespaceUri));
            ExternalReference[] declared = master.GetDeclaredReferences(raw).ToArray()!;

            Assert.That(declared, Has.Some.Matches<ExternalReference>(reference =>
                reference.SourceId == ObjectIds.ObjectsFolder &&
                reference.ReferenceTypeId == ReferenceTypeIds.Organizes &&
                !reference.IsInverse &&
                reference.TargetId == m_server.RawProvider.Id("Plant")));
            Assert.That(master.GetDeclaredReferences(m_server.InMemory).ToArray(), Has.None.Matches<ExternalReference>(
                reference => reference.TargetId == m_server.RawProvider.Id("Plant")));
        }

        [Test]
        public async Task RuntimeReferencesAcrossProvidersAreAddedAndRemovedAsync()
        {
            NodeId rawStation = m_server.RawProvider.Id("Plant.Line.Station");
            NodeId inMemorySpeed = InMemoryId("Plant.Line.Station.Speed");
            IAddressSpaceDirectory directory = m_server.InMemory.Context.AddressSpace;

            await directory.AddReferencesAsync(
                rawStation,
                [new ReferenceNode { ReferenceTypeId = ReferenceTypeIds.Organizes, IsInverse = false, TargetId = inMemorySpeed }])
                .ConfigureAwait(false);
            ArrayOf<ReferenceDescription> added = await BrowseAsync(rawStation, BrowseDirection.Forward)
                .ConfigureAwait(false);
            Assert.That(added.ToList().Any(r => r.NodeId == inMemorySpeed && r.BrowseName.Name == "Speed"), Is.True);

            await directory.RemoveReferencesAsync(
                [new LocalReference(rawStation, ReferenceTypeIds.Organizes, false, inMemorySpeed)])
                .ConfigureAwait(false);
            ArrayOf<ReferenceDescription> removed = await BrowseAsync(rawStation, BrowseDirection.Forward)
                .ConfigureAwait(false);
            Assert.That(removed.ToList().Any(r => r.NodeId == inMemorySpeed), Is.False);
        }

        [Test]
        public async Task ReferencesToAnUnownedSourceAreIgnoredAsync()
        {
            var unowned = new NodeId("NotYetRegistered", (ushort)m_server.CurrentInstance.NamespaceUris
                .GetIndexOrAppend("urn:opcfoundation.org:tests:providers:later"));
            IAddressSpaceDirectory directory = m_server.InMemory.Context.AddressSpace;

            // neither throws.
            await directory.AddReferencesAsync(
                unowned,
                [new ReferenceNode { ReferenceTypeId = ReferenceTypeIds.Organizes, TargetId = InMemoryId("Plant") }])
                .ConfigureAwait(false);
            await directory.RemoveReferencesAsync(
                [new LocalReference(unowned, ReferenceTypeIds.Organizes, false, InMemoryId("Plant"))])
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The dispatcher checks the browsed node only, so the raw tier has to hide the
        /// targets the user may not browse itself, as the in-memory tier does.
        /// </summary>
        [Test]
        public async Task BrowseHidesTargetsTheUserMayNotBrowseAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IReadOnlyList<NodeReference> references = await raw
                .GetReferencesAsync(null, new NodeHandle { NodeId = raw.Id("Plant.Line") }, default)
                .ConfigureAwait(false);
            Assert.That(
                references.Select(r => r.TargetId), Does.Contain((ExpandedNodeId)raw.Id("Plant.Line.Secret")));

            foreach (NodeId line in new[] { raw.Id("Plant.Line"), InMemoryId("Plant.Line") })
            {
                ArrayOf<ReferenceDescription> result = await BrowseAsync(line, BrowseDirection.Forward)
                    .ConfigureAwait(false);
                string[] names = [.. result.ToList().Select(r => r.BrowseName.Name!)];
                Assert.That(names, Does.Contain("Station"), line.ToString());
                Assert.That(names, Does.Not.Contain("Secret"), line.ToString());
            }
        }

        [Test]
        public async Task SimpleTierReadsSourcesAndPassesArgumentsAsync()
        {
            DataValue first = await ReadValueAsync(SimpleId("Machine.Counter")).ConfigureAwait(false);
            DataValue second = await ReadValueAsync(SimpleId("Machine.Counter")).ConfigureAwait(false);
            Assert.That(first.WrappedValue.TryGetValue(out int before), Is.True);
            Assert.That(second.WrappedValue.TryGetValue(out int after), Is.True);
            Assert.That(after, Is.GreaterThan(before));

            CallMethodResult result = await CallAsync(
                SimpleId("Machine"), SimpleId("Machine.Add"), Variant.From(2), Variant.From(3)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.OutputArguments[0].TryGetValue(out int sum), Is.True);
            Assert.That(sum, Is.EqualTo(5));
        }

        [Test]
        public void SimpleTierRejectsInvalidDescriptions()
        {
            Assert.Multiple(() =>
            {
                Assert.That(() => SimpleNodeProvider.Create(null!, _ => { }), Throws.ArgumentNullException);
                Assert.That(() => SimpleNodeProvider.Create("urn:x", null!), Throws.ArgumentNullException);
                Assert.That(
                    () => SimpleNodeProvider.Create("urn:x", nodes => nodes.Folder(string.Empty)),
                    Throws.ArgumentNullException);
                Assert.That(
                    () => SimpleNodeProvider.Create("urn:x", nodes => nodes.Folder("A").Variable("A", Variant.From(1))),
                    Throws.ArgumentException);
                Assert.That(
                    () => SimpleNodeProvider.Create(
                        "urn:x", nodes => nodes.Method("M", (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good))),
                    Throws.ArgumentException);
                Assert.That(
                    () => SimpleNodeProvider.Create("urn:x", nodes => nodes.Variable("V", DataTypeIds.Int32, null!)),
                    Throws.ArgumentNullException);
            });
        }

        [Test]
        public async Task HistorianOfTheDefinitionAnswersHistoryReadsAsync()
        {
            HistoryReadResult inMemory = await HistoryReadAsync(InMemoryId("History")).ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(inMemory.StatusCode), Is.False, inMemory.StatusCode.ToString());

            HistoryReadResult raw = await HistoryReadAsync(m_server.RawProvider.Id("Plant.Line.Station.Speed"))
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(raw.StatusCode), Is.True);
        }

        [Test]
        public async Task ObserverSeesMonitoredItemsAndSessionsAsync()
        {
            CountingObserver observer = m_server.Observer;
            int created = observer.Created;
            int modified = observer.Modified;
            int deleted = observer.Deleted;
            int closing = observer.SessionsClosing;
            (RequestHeader header, SecureChannelContext channel) = await m_server
                .CreateAndActivateSessionAsync(nameof(ObserverSeesMonitoredItemsAndSessionsAsync))
                .ConfigureAwait(false);
            uint subscriptionId = await CreateSubscriptionAsync(channel, header).ConfigureAwait(false);

            CreateMonitoredItemsResponse items = await m_server.CreateMonitoredItemsAsync(
                channel, header, subscriptionId, TimestampsToReturn.Both,
                [Monitor(InMemoryId("Plant.Line.Station.Speed"))],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(items.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(observer.Created, Is.EqualTo(created + 1));
            uint itemId = items.Results[0].MonitoredItemId;

            await m_server.ModifyMonitoredItemsAsync(
                channel, header, subscriptionId, TimestampsToReturn.Both,
                [
                    new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = itemId,
                        RequestedParameters = new MonitoringParameters { SamplingInterval = 500, QueueSize = 2 }
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(observer.Modified, Is.EqualTo(modified + 1));

            await m_server.SetMonitoringModeAsync(
                channel, header, subscriptionId, MonitoringMode.Disabled, [itemId], RequestLifetime.None)
                .ConfigureAwait(false);
            Assert.That(observer.LastModeChange, Is.EqualTo((MonitoringMode.Reporting, MonitoringMode.Disabled)));

            await m_server.DeleteMonitoredItemsAsync(channel, header, subscriptionId, [itemId], RequestLifetime.None)
                .ConfigureAwait(false);
            Assert.That(observer.Deleted, Is.EqualTo(deleted + 1));

            header.Timestamp = DateTimeUtc.Now;
            await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
            Assert.That(observer.SessionsClosing, Is.EqualTo(closing + 1));
        }

        [Test]
        public async Task RawTierCallsMethodsOfACallableProviderAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            CallMethodResult result = await CallAsync(raw.Id("Tools"), raw.Id("Tools.Echo"), Variant.From(7))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.OutputArguments[0].TryGetValue(out int echoed), Is.True);
            Assert.That(echoed, Is.EqualTo(7));
        }

        [Test]
        public async Task RawTierWithoutCapabilitiesAnswersWithBadStatusAsync()
        {
            ReadOnlyNodeProvider raw = m_server.ReadOnlyProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            DataValue value = await ReadValueAsync(speed).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out double _), Is.True);

            Assert.That(
                await WriteValueAsync(speed, Variant.From(1.0)).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNotWritable));
            CallMethodResult call = await CallAsync(raw.Id("Tools"), raw.Id("Tools.Echo")).ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(call.StatusCode), Is.True);

            uint subscriptionId = await CreateSubscriptionAsync(m_secureChannelContext, m_requestHeader)
                .ConfigureAwait(false);
            CreateMonitoredItemsResponse items = await m_server.CreateMonitoredItemsAsync(
                m_secureChannelContext, m_requestHeader, subscriptionId, TimestampsToReturn.Both,
                [Monitor(speed)], RequestLifetime.None).ConfigureAwait(false);
            Assert.That(items.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            await m_server.DeleteSubscriptionsAsync(
                m_secureChannelContext, m_requestHeader, [subscriptionId], RequestLifetime.None).ConfigureAwait(false);
        }

        private async Task<uint> CreateSubscriptionAsync(SecureChannelContext channel, RequestHeader header)
        {
            header.Timestamp = DateTimeUtc.Now;
            CreateSubscriptionResponse response = await m_server.CreateSubscriptionAsync(
                channel, header, 1000, 60, 2, 0, false, 0, RequestLifetime.None).ConfigureAwait(false);
            return response.SubscriptionId;
        }

        private static MonitoredItemCreateRequest Monitor(NodeId nodeId)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { SamplingInterval = 1000, QueueSize = 1 }
            };
        }

        private async Task<CallMethodResult> CallAsync(NodeId objectId, NodeId methodId, params Variant[] arguments)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            CallResponse response = await m_server.CallAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new CallMethodRequest { ObjectId = objectId, MethodId = methodId, InputArguments = arguments }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<HistoryReadResult> HistoryReadAsync(NodeId nodeId)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            HistoryReadResponse response = await m_server.HistoryReadAsync(
                m_secureChannelContext,
                m_requestHeader,
                new ExtensionObject(new ReadRawModifiedDetails
                {
                    StartTime = DateTime.UtcNow.AddHours(-1),
                    EndTime = DateTime.UtcNow,
                    NumValuesPerNode = 10
                }),
                TimestampsToReturn.Both,
                false,
                [new HistoryReadValueId { NodeId = nodeId }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<ArrayOf<ReferenceDescription>> BrowseAsync(NodeId nodeId, BrowseDirection direction)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            BrowseResponse response = await m_server.BrowseAsync(
                m_secureChannelContext,
                m_requestHeader,
                null,
                0,
                [Describe(nodeId, direction)],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), nodeId.ToString());
            return response.Results[0].References;
        }

        private static BrowseDescription Describe(NodeId nodeId, BrowseDirection direction)
        {
            return new BrowseDescription
            {
                NodeId = nodeId,
                BrowseDirection = direction,
                ReferenceTypeId = ReferenceTypeIds.References,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };
        }

        private async Task<DataValue> ReadValueAsync(NodeId nodeId)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            ReadResponse response = await m_server.ReadAsync(
                m_secureChannelContext,
                m_requestHeader,
                0,
                TimestampsToReturn.Both,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), nodeId.ToString());
            return response.Results[0];
        }

        private async Task<StatusCode> WriteValueAsync(NodeId nodeId, Variant value)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            WriteResponse response = await m_server.WriteAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(value) }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private string[] Normalize(IEnumerable<ReferenceDescription> references)
        {
            return [.. references
                .Select(r => string.Join(
                    "|",
                    r.ReferenceTypeId.ToString(),
                    r.IsForward.ToString(),
                    Local(r.NodeId),
                    r.BrowseName.Name,
                    r.DisplayName.Text,
                    r.NodeClass.ToString(),
                    Local(r.TypeDefinition)))
                .OrderBy(s => s, StringComparer.Ordinal)];
        }

        private string[] Normalize(ArrayOf<ReferenceDescription> references)
        {
            return Normalize((IEnumerable<ReferenceDescription>)references.ToList());
        }

        /// <summary>
        /// A NodeId without the namespace of the two tiers that serve the same tree.
        /// </summary>
        private string Local(ExpandedNodeId nodeId)
        {
            string uri = Ns(nodeId);
            return uri is ProviderTierTestServer.InMemoryNamespaceUri or ProviderTierTestServer.RawNamespaceUri
                ? "tier:" + ExpandedNodeId.ToNodeId(nodeId, m_server.CurrentInstance.NamespaceUris).IdentifierAsString
                : nodeId.ToString();
        }

        private string Ns(ExpandedNodeId nodeId)
        {
            NodeId local = ExpandedNodeId.ToNodeId(nodeId, m_server.CurrentInstance.NamespaceUris);
            return m_server.CurrentInstance.NamespaceUris.GetString(local.NamespaceIndex) ?? string.Empty;
        }

        private NodeId SimpleId(string path)
        {
            return new NodeId(path, (ushort)m_server.CurrentInstance.NamespaceUris
                .GetIndex(ProviderTierTestServer.SimpleNamespaceUri));
        }

        private NodeId InMemoryId(string path)
        {
            return new NodeId(path, (ushort)m_server.CurrentInstance.NamespaceUris
                .GetIndex(ProviderTierTestServer.InMemoryNamespaceUri));
        }

        private static RelativePathElement Element(NodeId referenceTypeId, string name, ushort ns)
        {
            return new RelativePathElement
            {
                ReferenceTypeId = referenceTypeId,
                IsInverse = false,
                IncludeSubtypes = false,
                TargetName = new QualifiedName(name, ns)
            };
        }
    }
}
