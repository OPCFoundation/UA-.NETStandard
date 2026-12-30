// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// Fluent node managers built from delegates and raw providers hosted side by side, the external-reference protocol between them, and Browse /
    /// TranslateBrowsePath parity between the in-memory and the raw tier serving the
    /// same tree.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed partial class ProviderTierTests
    {
        private static readonly string[] s_paths =
            ["Plant", "Plant.Line", "Plant.Line.Station", "Plant.Line.Station.Speed"];

        private static readonly string[] s_allowedReads = ["Read Plant.Line.Station", "Read Plant.Line.Station.Speed"];
        private static readonly string[] s_allowedWrites = ["Write Plant.Line.Station.Speed"];
        private static readonly string[] s_calledEcho = ["Call Tools.Echo"];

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
        public async Task ObjectsFolderOrganizesTheRootOfEveryProviderAsync()
        {
            ArrayOf<ReferenceDescription> references = await BrowseAsync(
                ObjectIds.ObjectsFolder, BrowseDirection.Forward).ConfigureAwait(false);
            string[] names = [.. references.ToList().Select(r => Ns(r.NodeId) + ":" + r.BrowseName.Name)];

            Assert.That(names, Does.Contain(ProviderTierTestServer.CallbackNamespaceUri + ":Machine"));
            Assert.That(names, Does.Contain(ProviderTierTestServer.InMemoryNamespaceUri + ":Authored"));
            Assert.That(names, Does.Contain(ProviderTierTestServer.InMemoryNamespaceUri + ":Plant"));
            Assert.That(names, Does.Contain(ProviderTierTestServer.RawNamespaceUri + ":Plant"));
        }

        [Test]
        public async Task FluentCallbackReadsWritesAndCallsAsync()
        {
            NodeId temperature = CallbackId("Temperature");
            NodeId setpoint = CallbackId("Setpoint");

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
                [new CallMethodRequest { ObjectId = CallbackId("Machine"), MethodId = CallbackId("Reset") }],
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

        /// <summary>
        /// A provider that is no <see cref="IExternalReferenceTarget"/> cannot keep a reference, so
        /// adding one fails, and the other end does not keep its half. An alias goes without it.
        /// </summary>
        /// <summary>
        /// The server passes the references of all node managers to every host, a provider gets
        /// those on its own nodes only.
        /// </summary>
        [Test]
        public void ProviderGetsTheReferencesOnItsOwnNodesOnly()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            Assert.That(raw.ReferenceSources.Any(id => id.NamespaceIndex != raw.NamespaceIndex), Is.False);
        }

        [Test]
        public async Task ReferencesToAProviderThatKeepsNoneAreRefusedAsync()
        {
            NodeId sensor = m_server.ReadOnlyProvider.Id("Plant.Line.Station.Speed");
            NodeId speed = InMemoryId("Plant.Line.Station.Speed");
            NodeState node = (await m_server.InMemory.Context.AddressSpace.FindNodeAsync(speed).ConfigureAwait(false))!;
            node.AddReference(ReferenceTypeIds.HasEffect, true, sensor);
            try
            {
                foreach (bool isInverse in new[] { false, true })
                {
                    Assert.That(
                        async () => await m_server.InMemory.AddressSpace.AddReferenceAsync(
                            sensor, ReferenceTypeIds.HasEffect, isInverse, speed).ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                            .EqualTo((StatusCode)StatusCodes.BadNotSupported));
                }
                // only the reference that was there before remains.
                Assert.That(node.ReferenceExists(ReferenceTypeIds.HasEffect, true, sensor), Is.True);
                Assert.That(node.ReferenceExists(ReferenceTypeIds.HasEffect, false, sensor), Is.False);
            }
            finally
            {
                node.RemoveReference(ReferenceTypeIds.HasEffect, true, sensor);
            }

            await AliasNameNodeMaterializer.UpdateInverseAliasReferenceAsync(
                m_server.CurrentInstance,
                m_server.CurrentInstance.DefaultSystemContext,
                target: null,
                sensor,
                speed,
                remove: false,
                CancellationToken.None).ConfigureAwait(false);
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
            ArrayOf<ProviderReference> references = await raw
                .GetReferencesAsync(null, new NodeHandle { NodeId = raw.Id("Plant.Line") }, default)
                .ConfigureAwait(false);
            Assert.That(
                references.ToList().Select(r => r.TargetId), Does.Contain((ExpandedNodeId)raw.Id("Plant.Line.Secret")));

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
        public async Task FluentCallbackReadsSourcesAndPassesArgumentsAsync()
        {
            DataValue first = await ReadValueAsync(CallbackId("Counter")).ConfigureAwait(false);
            DataValue second = await ReadValueAsync(CallbackId("Counter")).ConfigureAwait(false);
            Assert.That(first.WrappedValue.TryGetValue(out int before), Is.True);
            Assert.That(second.WrappedValue.TryGetValue(out int after), Is.True);
            Assert.That(after, Is.GreaterThan(before));

            CallMethodResult result = await CallAsync(
                CallbackId("Machine"), CallbackId("Add"), Variant.From(2), Variant.From(3)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.OutputArguments[0].TryGetValue(out int sum), Is.True);
            Assert.That(sum, Is.EqualTo(5));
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

        /// <summary>
        /// Every observer can release what it holds for a session, also when one before it fails.
        /// </summary>
        [Test]
        public async Task ObserverThatFailsDoesNotHideAClosingSessionFromTheOthersAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var failing = new FailingObserver();
            var observer = new CountingObserver();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .ConfigureFluent(nodes => nodes.AddFolder("Observed"))
                            .Observe(failing)
                            .Observe(observer),
                        "urn:opcfoundation.org:tests:providers:observed"))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                (RequestHeader header, SecureChannelContext channel) = await m_server
                    .CreateAndActivateSessionAsync(nameof(ObserverThatFailsDoesNotHideAClosingSessionFromTheOthersAsync))
                    .ConfigureAwait(false);
                NodeId sessionId = m_server.CurrentInstance.SessionManager.GetSession(header.AuthenticationToken)!.Id;
                AsyncCustomNodeManager manager = m_server.CurrentInstance.NodeManager.AsyncNodeManagers
                    .OfType<AsyncCustomNodeManager>()
                    .Single(candidate => candidate.Definition.Observers.Contains(observer));
                using OperationContext context = CreateContext(RequestType.CloseSession);

                AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(
                    async () => await manager.SessionClosingAsync(context, sessionId, true).ConfigureAwait(false))
                    .ConfigureAwait(false);
                Assert.That(failure!.InnerExceptions, Has.Count.EqualTo(1));
                Assert.That(failure.InnerException, Is.TypeOf<InvalidOperationException>());
                Assert.That(observer.SessionsClosing, Is.EqualTo(1));

                await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
                Assert.That(observer.SessionsClosing, Is.EqualTo(2));
            }
            finally
            {
                // the open sessions close for the manager when it is removed.
                failing.Fails = false;
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The manager reports what has happened already, so an observer that fails neither stops the
        /// request nor hides the item from the others. All items of a request are processed.
        /// </summary>
        [Test]
        public async Task ObserverThatFailsDoesNotStopAMonitoringRequestAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var failing = new FailingObserver();
            var observer = new CountingObserver();
            NodeId level = default;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .ConfigureFluent(nodes => level = nodes.AddVariable<double>("Level").Node.NodeId)
                            .Observe(failing)
                            .Observe(observer),
                        "urn:opcfoundation.org:tests:providers:observed"))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                (RequestHeader header, SecureChannelContext channel) = await m_server
                    .CreateAndActivateSessionAsync(nameof(ObserverThatFailsDoesNotStopAMonitoringRequestAsync))
                    .ConfigureAwait(false);
                uint subscriptionId = await CreateSubscriptionAsync(channel, header).ConfigureAwait(false);

                CreateMonitoredItemsResponse items = await m_server.CreateMonitoredItemsAsync(
                    channel, header, subscriptionId, TimestampsToReturn.Both,
                    [Monitor(level), Monitor(level)],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(items.Results.ToList().ConvertAll(result => result.StatusCode), Is.EqualTo(s_twoGood));
                Assert.That(observer.Created, Is.EqualTo(2));
                ArrayOf<uint> itemIds = items.Results.ToList().ConvertAll(result => result.MonitoredItemId);

                ModifyMonitoredItemsResponse modified = await m_server.ModifyMonitoredItemsAsync(
                    channel, header, subscriptionId, TimestampsToReturn.Both,
                    itemIds.ToList().ConvertAll(id => new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = id,
                        RequestedParameters = new MonitoringParameters { SamplingInterval = 500, QueueSize = 2 }
                    }),
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(modified.Results.ToList().ConvertAll(result => result.StatusCode), Is.EqualTo(s_twoGood));
                Assert.That(observer.Modified, Is.EqualTo(2));

                SetMonitoringModeResponse disabled = await m_server.SetMonitoringModeAsync(
                    channel, header, subscriptionId, MonitoringMode.Disabled, itemIds, RequestLifetime.None)
                    .ConfigureAwait(false);
                Assert.That(disabled.Results.ToList(), Is.EqualTo(s_twoGood));
                Assert.That(observer.LastModeChange, Is.EqualTo((MonitoringMode.Reporting, MonitoringMode.Disabled)));

                DeleteMonitoredItemsResponse deleted = await m_server.DeleteMonitoredItemsAsync(
                    channel, header, subscriptionId, itemIds, RequestLifetime.None).ConfigureAwait(false);
                Assert.That(deleted.Results.ToList(), Is.EqualTo(s_twoGood));
                Assert.That(observer.Deleted, Is.EqualTo(2));
                Assert.That(failing.Failures, Is.EqualTo(8));

                failing.Fails = false;
                await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
            }
            finally
            {
                failing.Fails = false;
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        private static readonly StatusCode[] s_twoGood = [StatusCodes.Good, StatusCodes.Good];

        private sealed class FailingObserver : NodeManagerObserver
        {
            public bool Fails { get; set; } = true;

            /// <summary>How often it failed for a monitored item.</summary>
            public int Failures => Volatile.Read(ref m_failures);

            public override void OnMonitoredItemCreated(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem)
            {
                Fail();
            }

            public override async ValueTask OnMonitoredItemModifiedAsync(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem,
                CancellationToken cancellationToken)
            {
                await Task.Yield();
                Fail();
            }

            public override ValueTask OnMonitoredItemDeletedAsync(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem,
                CancellationToken cancellationToken)
            {
                Fail();
                return default;
            }

            public override ValueTask OnMonitoringModeChangedAsync(
                ServerSystemContext context,
                NodeHandle handle,
                ISampledDataChangeMonitoredItem monitoredItem,
                MonitoringMode previousMode,
                MonitoringMode monitoringMode,
                CancellationToken cancellationToken)
            {
                Fail();
                return default;
            }

            private void Fail()
            {
                if (Fails)
                {
                    Interlocked.Increment(ref m_failures);
                    throw new InvalidOperationException("The observer cannot process the item.");
                }
            }

            private int m_failures;

            public override ValueTask OnSessionClosingAsync(
                OperationContext context,
                NodeId sessionId,
                bool deleteSubscriptions,
                CancellationToken cancellationToken)
            {
                return Fails
                    ? throw new InvalidOperationException("The observer cannot release the session.")
                    : default(ValueTask);
            }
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

        /// <summary>
        /// The dispatcher checks the permissions of the user only, so the host has to enforce the
        /// AccessLevel and the WriteMask of the metadata.
        /// </summary>
        [Test]
        public async Task HostEnforcesTheAccessLevelAndTheWriteMaskAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            NodeId station = raw.Id("Plant.Line.Station");
            try
            {
                raw.Overlays["Plant.Line.Station.Speed"] = metadata => metadata.AccessLevel = AccessLevels.CurrentWrite;
                raw.ForgetReceived();
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                ReadResponse read = await m_server.ReadAsync(
                    m_secureChannelContext,
                    m_requestHeader,
                    0,
                    TimestampsToReturn.Both,
                    [
                        new ReadValueId { NodeId = station, AttributeId = Attributes.BrowseName },
                        new ReadValueId { NodeId = speed, AttributeId = Attributes.Value },
                        new ReadValueId { NodeId = speed, AttributeId = Attributes.DisplayName }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(read.Results[0].WrappedValue.TryGetValue(out QualifiedName name), Is.True);
                Assert.That(name.Name, Is.EqualTo("Station"));
                Assert.That(read.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
                Assert.That(read.Results[2].WrappedValue.TryGetValue(out LocalizedText text), Is.True);
                Assert.That(text.Text, Is.EqualTo("Speed"));
                Assert.That(raw.Received, Is.EqualTo(s_allowedReads));

                raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                {
                    metadata.AccessLevel = AccessLevels.CurrentRead;
                    metadata.WriteMask = AttributeWriteMask.DisplayName;
                };
                raw.ForgetReceived();
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(1.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNotWritable));
                Assert.That(
                    await WriteAsync(speed, Attributes.Description, Variant.From(LocalizedText.From("x")))
                        .ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNotWritable));
                Assert.That(raw.Received, Is.Empty);
                await WriteAsync(speed, Attributes.DisplayName, Variant.From(LocalizedText.From("x")))
                    .ConfigureAwait(false);
                Assert.That(raw.Received, Is.EqualTo(s_allowedWrites));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        [Test]
        public async Task HostRefusesCallsOnNodesThatCannotBeCalledAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId echo = raw.Id("Tools.Echo");
            raw.ForgetReceived();
            try
            {
                CallMethodResult variable = await CallAsync(raw.Id("Plant.Line.Station.Speed"), echo).ConfigureAwait(false);
                Assert.That(variable.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                CallMethodResult unknownObject = await CallAsync(raw.Id("Remote.Gone"), echo).ConfigureAwait(false);
                Assert.That(unknownObject.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                CallMethodResult unknownMethod = await CallAsync(raw.Id("Tools"), raw.Id("Remote.Gone"))
                    .ConfigureAwait(false);
                Assert.That(unknownMethod.StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));

                raw.Overlays["Tools.Echo"] = metadata => metadata.Executable = false;
                CallMethodResult disabled = await CallAsync(raw.Id("Tools"), echo).ConfigureAwait(false);
                Assert.That(disabled.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));

                // an instance declaration cannot be called on the type that declares it.
                raw.Overlays["Tools"] = metadata => metadata.NodeClass = NodeClass.ObjectType;
                raw.Overlays["Tools.Echo"] = metadata => metadata.ModellingRule = ObjectIds.ModellingRule_Mandatory;
                CallMethodResult declaration = await CallAsync(raw.Id("Tools"), echo).ConfigureAwait(false);
                Assert.That(declaration.StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// A client may name the declaration of a method on the type or a supertype, which can be
        /// nodes of another provider. The access of the method of the object counts, not the one of
        /// the declaration.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CallOfADeclarationOfAnotherProviderUsesTheMethodOfTheObjectAsync(bool inherited)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId declaration = MethodIds.FileType_Open;
            var name = new QualifiedName(BrowseNames.Open);
            raw.ForgetReceived();
            try
            {
                // the name alone does not make a method of another type one of the object.
                raw.Overlays["Tools.Echo"] = metadata => metadata.BrowseName = name;
                CallMethodResult unrelated = await CallAsync(tools, declaration, Variant.From(7)).ConfigureAwait(false);
                Assert.That(unrelated.StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
                Assert.That(raw.Received, Is.Empty);

                raw.Overlays["Tools"] = metadata => metadata.TypeDefinition =
                    inherited ? ObjectTypeIds.TrustListType : ObjectTypeIds.FileType;
                CallMethodResult called = await CallAsync(tools, declaration, Variant.From(7)).ConfigureAwait(false);
                Assert.That(called.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(raw.Received.Last(), Is.EqualTo("Call Tools.Echo"));

                raw.ForgetReceived();
                raw.Overlays["Tools.Echo"] = metadata =>
                {
                    metadata.BrowseName = name;
                    metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                };
                CallMethodResult denied = await CallAsync(tools, declaration, Variant.From(7)).ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        [Test]
        public async Task BrowseHidesTargetsWhoseRestrictionsApplyToBrowseAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            try
            {
                raw.Overlays["Plant.Line.Station"] = metadata =>
                    metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                ArrayOf<ReferenceDescription> visible = await BrowseAsync(raw.Id("Plant.Line"), BrowseDirection.Forward)
                    .ConfigureAwait(false);
                Assert.That(visible.ToList().Any(r => r.BrowseName.Name == "Station"), Is.True);

                raw.Overlays["Plant.Line.Station"] = metadata => metadata.AccessRestrictions =
                    AccessRestrictionType.EncryptionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse;
                ArrayOf<ReferenceDescription> hidden = await BrowseAsync(raw.Id("Plant.Line"), BrowseDirection.Forward)
                    .ConfigureAwait(false);
                Assert.That(
                    hidden.ToList().Any(r => r.NodeId == raw.Id("Plant.Line.Station")), Is.False);
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        [Test]
        public async Task DefaultsOfTheNamespaceApplyToTheNodesOfARawProviderAsync()
        {
            NodeId speed = m_server.RawProvider.Id("Plant.Line.Station.Speed");
            IServerInternal server = m_server.CurrentInstance;
            NamespaceMetadataState? defaults = await server.NamespaceMetadata!
                .CreateNamespaceMetadataStateAsync(ProviderTierTestServer.RawNamespaceUri).ConfigureAwait(false);
            Assert.That(defaults, Is.Not.Null);
            defaults!.AddDefaultAccessRestrictions(server.DefaultSystemContext);
            try
            {
                SetRestrictions(AccessRestrictionType.EncryptionRequired);
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));

                // the restrictions of the node replace the default.
                m_server.RawProvider.Overlays["Plant.Line.Station.Speed"] = metadata =>
                    metadata.AccessRestrictions = AccessRestrictionType.SessionRequired;
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                // that also holds for a node which says that it has none.
                m_server.RawProvider.Overlays["Plant.Line.Station.Speed"] = metadata =>
                    metadata.AccessRestrictions = AccessRestrictionType.None;
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                // and when the provider returns a default of its own with it, which applies otherwise.
                foreach (bool isExplicit in new[] { true, false })
                {
                    m_server.RawProvider.Overlays["Plant.Line.Station.Speed"] = metadata =>
                    {
                        metadata.DefaultAccessRestrictions = AccessRestrictionType.EncryptionRequired;
                        if (isExplicit)
                        {
                            metadata.AccessRestrictions = AccessRestrictionType.None;
                        }
                    };
                    Assert.That(
                        await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                        Is.EqualTo(isExplicit ? StatusCodes.Good : StatusCodes.BadSecurityModeInsufficient));
                }

                // the defaults that apply count, also when they change while the provider is asked.
                SetRestrictions(AccessRestrictionType.None);
                bool isChanged = false;
                m_server.RawProvider.Overlays["Plant.Line.Station.Speed"] = _ =>
                {
                    if (!isChanged)
                    {
                        isChanged = true;
                        SetRestrictions(AccessRestrictionType.EncryptionRequired);
                    }
                };
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
            }
            finally
            {
                m_server.RawProvider.Overlays.Clear();
                SetRestrictions(AccessRestrictionType.None);
            }
            Assert.That(
                await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));

            void SetRestrictions(AccessRestrictionType restrictions)
            {
                defaults.DefaultAccessRestrictions!.Value = (ushort)restrictions;
                defaults.ClearChangeMasks(server.DefaultSystemContext, true);
            }
        }

        /// <summary>
        /// A target of this server that a provider names with its namespace URI is a local node.
        /// </summary>
        [Test]
        public async Task TargetsNamedWithANamespaceUriAreLocalNodesAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var target = new ExpandedNodeId(
                "Plant.Line.Station.Speed", 0, ProviderTierTestServer.RawNamespaceUri, 0);
            raw.Refer("Tools", ReferenceTypeIds.Organizes, target);
            try
            {
                ReferenceDescription? found = (await BrowseAsync(tools, BrowseDirection.Forward).ConfigureAwait(false))
                    .ToList().FirstOrDefault(r => r.ReferenceTypeId == ReferenceTypeIds.Organizes);
                Assert.That(found, Is.Not.Null);
                Assert.That(found!.NodeId, Is.EqualTo((ExpandedNodeId)speed));
                Assert.That(found.BrowseName.Name, Is.EqualTo("Speed"));

                BrowsePathResult translated = await TranslateAsync(
                    tools, Element(ReferenceTypeIds.Organizes, "Speed", raw.NamespaceIndex)).ConfigureAwait(false);
                Assert.That(translated.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(translated.Targets[0].TargetId, Is.EqualTo((ExpandedNodeId)speed));
            }
            finally
            {
                await raw.RemoveReferenceAsync(tools, ReferenceTypeIds.Organizes, false, target, default)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A node manager that replaces a node of a raw provider can only be published when the
        /// host supports it; Browse and TranslateBrowsePath then show the replacement.
        /// </summary>
        [Test]
        public async Task BrowseAndTranslateShowTheReplacementOfARawNodeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId station = raw.Id("Plant.Line.Station");
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var factory = new ReplacingFactory(speed);
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(factory)], timeout.Token).ConfigureAwait(false);
            try
            {
                Assert.That(await NamesAsync().ConfigureAwait(false), Does.Contain("Replaced").And.Not.Contain("Speed"));
                BrowsePathResult replacement = await TranslateAsync(
                    station, Element(ReferenceTypeIds.HasComponent, "Replaced", raw.NamespaceIndex))
                    .ConfigureAwait(false);
                Assert.That(replacement.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(replacement.Targets[0].TargetId, Is.EqualTo((ExpandedNodeId)speed));
                BrowsePathResult replaced = await TranslateAsync(
                    station, Element(ReferenceTypeIds.HasComponent, "Speed", raw.NamespaceIndex))
                    .ConfigureAwait(false);
                Assert.That(replaced.StatusCode, Is.EqualTo(StatusCodes.BadNoMatch));
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
            Assert.That(await NamesAsync().ConfigureAwait(false), Does.Contain("Speed").And.Not.Contain("Replaced"));

            async Task<string[]> NamesAsync()
            {
                ArrayOf<ReferenceDescription> references = await BrowseAsync(station, BrowseDirection.Forward)
                    .ConfigureAwait(false);
                return [.. references.ToList().Select(r => r.BrowseName.Name!)];
            }
        }

        /// <summary>
        /// A node manager tells whether a user may access one of its nodes.
        /// </summary>
        [Test]
        public async Task HostValidatesThePermissionsOfItsNodesAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = RawHost();
            using OperationContext context = CreateContext(RequestType.Read);
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            try
            {
                Assert.That(await ValidateAsync(speed).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    await ValidateAsync(raw.Id("Plant.Line.Secret")).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                // nothing allows the access to a node that is gone.
                foreach (string gone in new[] { "Remote.Gone", "Gone" })
                {
                    Assert.That(
                        await ValidateAsync(raw.Id(gone)).ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                }
                raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                    metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                Assert.That(
                    await ValidateAsync(speed).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
                raw.Overlays["Plant.Line.Station.Speed"] = _ =>
                    throw new ServiceResultException(StatusCodes.BadNoCommunication);
                Assert.That(
                    await ValidateAsync(speed).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNoCommunication));
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task<StatusCode> ValidateAsync(NodeId nodeId)
            {
                ServiceResult result = await host
                    .ValidateRolePermissionsAsync(context, nodeId, PermissionType.Read).ConfigureAwait(false);
                return result.StatusCode;
            }
        }

        private sealed class ReplacingFactory(
            NodeId replaced,
            Func<NodeId, NodeState>? replacement = null,
            string namespaceUri = ProviderTierTestServer.RawNamespaceUri)
            : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [namespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(
                    new ReplacingNodeManager(server, configuration, replaced, replacement, namespaceUri));
            }
        }

        private async Task<BrowsePathResult> TranslateAsync(NodeId start, RelativePathElement element)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            TranslateBrowsePathsToNodeIdsResponse response = await m_server.TranslateBrowsePathsToNodeIdsAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new BrowsePath { StartingNode = start, RelativePath = new RelativePath { Elements = [element] } }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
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

        private Task<StatusCode> WriteValueAsync(NodeId nodeId, Variant value)
        {
            return WriteAsync(nodeId, Attributes.Value, value);
        }

        private async Task<StatusCode> WriteAsync(NodeId nodeId, uint attributeId, Variant value)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            WriteResponse response = await m_server.WriteAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new WriteValue { NodeId = nodeId, AttributeId = attributeId, Value = new DataValue(value) }],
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

        private NodeId CallbackId(string name)
        {
            return m_server.CallbackIds[name];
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
