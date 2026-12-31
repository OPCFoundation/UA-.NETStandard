// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// An explicit Observe form creates one native item regardless of the observable hint.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [TestCase(null)]
        [Category("CTT-WOTB-OBSERVE-FORM-001")]
        public async Task ExplicitObserveFormMonitorsTheSameVariableRegardlessOfHintAsync(bool? observable)
        {
            WotCompiledForm form = PrepareObserveHintForm(observable, explicitObserve: true);
            Assert.That(form.Operation, Is.EqualTo(WoTBindingCapabilityEnum.ObserveProperty));
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int requests = server.RequestsStarted;
            int items = server.Items.Count;
            int subscriptions = m_session.Subscriptions.Count();

            await using IWotBindingChannel channel = await m_registry.OpenChannelAsync(form).ConfigureAwait(false);
            await using (await channel.ObserveAsync(_ => { }).ConfigureAwait(false))
            {
                Assert.That(server.RequestsStarted, Is.EqualTo(requests + 1));
                Assert.That(server.Items, Has.Count.EqualTo(items + 1));
                var (request, result) = server.Items.ToArray()[items];
                Assert.That(request.ItemToMonitor.NodeId, Is.EqualTo(ObserveHintNodeId()));
                Assert.That(request.ItemToMonitor.AttributeId, Is.EqualTo(Attributes.Value));
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(result.MonitoredItemId, Is.Not.Zero);
            }
            Assert.That(m_session.Subscriptions.Count(), Is.EqualTo(subscriptions));
        }

        /// <summary>
        /// An omitted operation uses the Read default and does not authorize observation.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-OBSERVE-FORM-001")]
        public async Task OmittedObserveOperationReadsTheVariableWithoutCreatingAnItemAsync()
        {
            WotCompiledForm form = PrepareObserveHintForm(observable: true, explicitObserve: false);
            Assert.That(form.Operation, Is.EqualTo(WoTBindingCapabilityEnum.ReadProperty));
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int items = server.Items.Count;
            int requests = server.RequestsStarted;
            int subscriptions = server.SubscriptionRequestsStarted;
            NodeId target = ObserveHintNodeId();
            var reads = new ConcurrentQueue<ReadValueId>();
            server.RecordRead = item =>
            {
                if (item.NodeId == target)
                {
                    reads.Enqueue(item);
                }
            };
            try
            {
                await using IWotBindingChannel channel = await m_registry.OpenChannelAsync(form).ConfigureAwait(false);
                ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    await using IWotSubscription unexpected = await channel.ObserveAsync(_ => { })
                        .ConfigureAwait(false);
                });
                Assert.That(refusal!.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotSupported.Code));
                Assert.That(reads, Is.Empty);

                WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

                Assert.That(result.Status.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(result.Value.WrappedValue.TryGetValue(out int _), Is.True);
                Assert.That(reads, Has.Count.EqualTo(1));
                Assert.That(reads.Single().AttributeId, Is.EqualTo(Attributes.Value));
                Assert.That(server.RequestsStarted, Is.EqualTo(requests));
                Assert.That(server.Items, Has.Count.EqualTo(items));
                Assert.That(server.SubscriptionRequestsStarted, Is.EqualTo(subscriptions));
            }
            finally
            {
                server.RecordRead = null;
            }
        }

        private WotCompiledForm PrepareObserveHintForm(bool? observable, bool explicitObserve)
        {
            string href = new UriBuilder("opc.tcp", "localhost", m_serverFixture.Port).Uri.AbsoluteUri;
            string target = Uri.EscapeDataString($"nsu={ReferenceServerNamespace};s=Scalar_Static_Int32");
            string hint = observable switch
            {
                true => "\"observable\": true,",
                false => "\"observable\": false,",
                _ => string.Empty
            };
            string operation = explicitObserve ? """, "op": "observeproperty" """ : string.Empty;
            string document = $$"""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "title": "Observe form hint",
                  "base": "{{href}}",
                  "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
                  "security": ["nosec_sc"],
                  "properties": {
                    "value": {
                      "type": "integer",
                      "readOnly": true,
                      {{hint}}
                      "forms": [{ "href": "?id={{target}}" {{operation}} }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = m_registry.Prepare(WotBindingPlanRequest.FromDocument(
                "observe-form-hint", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            Assert.That(plan.UnsupportedForms, Is.Empty);
            return plan.CompiledForms.Single();
        }

        private NodeId ObserveHintNodeId()
        {
            ushort index = checked((ushort)m_session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            return new NodeId("Scalar_Static_Int32", index);
        }

        /// <summary>
        /// Verifies the packet values and native revisions on two uses of the same compiled declaration.
        /// </summary>
        [TestCase(100d, 10, true, true, 100d, 10, true)]
        [TestCase(-1d, 0, false, false, -1d, 0, false)]
        [TestCase(0d, null, null, false, 0d, 3, false)]
        [TestCase(0.5, 10, true, true, 0.5, 10, true)]
        [TestCase(2147483648d, 10, false, false, 2147483648d, 10, false)]
        [TestCase(null, null, null, false, 500d, 3, false)]
        [TestCase(null, null, null, false, 0.5, 3, false)]
        [Category("CTT-WOTB-PROTOCOL-020")]
        public async Task ObserveSendsAuthoredOrPolicyParametersAndUsesNativeRevisionsAsync(
            double? interval, int? queue, bool? discardOldest, bool absolute,
            double requestedInterval, int requestedQueue, bool requestedDiscardOldest)
        {
            var schema = new JsonObject { ["type"] = "number" };
            if (interval is double intervalValue)
            {
                schema["uav:monitoringSamplingInterval"] = intervalValue;
            }
            if (queue is int queueValue)
            {
                schema["uav:monitoringQueueSize"] = queueValue;
            }
            if (discardOldest is bool discardValue)
            {
                schema["uav:monitoringDiscardOldest"] = discardValue;
            }
            if (absolute)
            {
                schema["uav:absoluteDeadband"] = 0.5;
            }
            WotCompiledForm form = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32", schema.ToJsonString())
                .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            Assert.That(form.OperationInfo.OpcUaMonitoring?.SamplingInterval, Is.EqualTo(interval));
            Assert.That(form.OperationInfo.OpcUaMonitoring?.QueueSize, Is.EqualTo((uint?)queue));
            Assert.That(form.OperationInfo.OpcUaMonitoring?.DiscardOldest, Is.EqualTo(discardOldest));

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int baseline = server.Items.Count;
                int requestsStarted = server.RequestsStarted;
                await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(
                    form,
                    defaultDiscardOldest: discardOldest == false,
                    defaultSamplingInterval: interval.HasValue ? 500 : requestedInterval).ConfigureAwait(false);
                await using (await channel.ObserveAsync(_ => { }).ConfigureAwait(false))
                {
                    Assert.That(server.Items, Has.Count.EqualTo(baseline + 1));
                    Assert.That(server.RequestsStarted, Is.EqualTo(requestsStarted + 1));
                    (MonitoredItemCreateRequest request, MonitoredItemCreateResult result) =
                        server.Items.ToArray()[baseline];
                    Assert.That(request.ItemToMonitor.AttributeId, Is.EqualTo(Attributes.Value));
                    Assert.That(request.MonitoringMode, Is.EqualTo(MonitoringMode.Reporting));
                    MonitoringParameters parameters = request.RequestedParameters;
                    Assert.That(parameters.SamplingInterval, Is.EqualTo(requestedInterval));
                    Assert.That(parameters.QueueSize, Is.EqualTo((uint)requestedQueue));
                    Assert.That(parameters.DiscardOldest, Is.EqualTo(requestedDiscardOldest));
                    Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                    Assert.That(result.FilterResult.IsNull, Is.True);

                    Subscription subscription = m_session.Subscriptions.Single(s => s.DisplayName == "wot-value");
                    MonitoredItem item = subscription.MonitoredItems.Single();
                    Assert.That(item.SamplingIntervalMilliseconds, Is.EqualTo(requestedInterval));
                    MonitoredItemStatus status = item.Status;
                    Assert.That(status.Id, Is.EqualTo(result.MonitoredItemId));
                    Assert.That(status.SamplingInterval, Is.EqualTo(result.RevisedSamplingInterval));
                    Assert.That(status.QueueSize, Is.EqualTo(result.RevisedQueueSize));
                    Assert.That(status.DiscardOldest, Is.EqualTo(requestedDiscardOldest));
                    Assert.That(status.FilterResult, Is.Null);
                    if (requestedInterval == -1)
                    {
                        Assert.That(status.SamplingInterval, Is.GreaterThanOrEqualTo(0));
                        Assert.That(status.QueueSize, Is.GreaterThan(0));
                    }
                    if (absolute)
                    {
                        Assert.That(parameters.Filter.TryGetValue(out DataChangeFilter? filter), Is.True);
                        Assert.That(filter!.Trigger, Is.EqualTo(DataChangeTrigger.StatusValue));
                        Assert.That(filter.DeadbandType, Is.EqualTo((uint)DeadbandType.Absolute));
                        Assert.That(filter.DeadbandValue, Is.EqualTo(0.5));
                        Assert.That(status.Filter, Is.TypeOf<DataChangeFilter>());
                        var appliedFilter = (DataChangeFilter)status.Filter!;
                        Assert.That(appliedFilter.Trigger, Is.EqualTo(filter.Trigger));
                        Assert.That(appliedFilter.DeadbandType, Is.EqualTo(filter.DeadbandType));
                        Assert.That(appliedFilter.DeadbandValue, Is.EqualTo(filter.DeadbandValue));
                    }
                    else
                    {
                        Assert.That(parameters.Filter.IsNull, Is.True);
                        Assert.That(status.Filter, Is.Null);
                    }
                }
                Assert.That(m_session.Subscriptions.Any(s => s.DisplayName == "wot-value"), Is.False);
            }
        }

        /// <summary>
        /// Verifies selected unsupported Observe terms fail without sending any item request.
        /// </summary>
        [TestCase("""{ "type":"number", "minimum":0, "maximum":200, "uav:percentDeadband":5 }""", false)]
        [TestCase("""
            { "type":"number", "uav:mapToType":"i=22", "uav:mapByFieldPath":"/x", "uav:absoluteDeadband":0.5 }
            """, false)]
        [TestCase("""
            { "type":"number", "minimum":0, "maximum":200, "uav:percentDeadband":5,
              "uav:mapToType":"i=22", "uav:mapByFieldPath":"/x" }
            """, true, TestName = nameof(UnsupportedObserveDoesNotSendCreateMonitoredItemsAsync) + "(MappedPercent)")]
        [Category("CTT-WOTB-PROTOCOL-020")]
        public async Task UnsupportedObserveDoesNotSendCreateMonitoredItemsAsync(string schema, bool enablePercent)
        {
            WotCompiledForm form = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32", schema)
                .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int baseline = server.RequestsStarted;
            await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(
                form, enablePercentDeadband: enablePercent).ConfigureAwait(false);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await channel.ObserveAsync(_ => { }).ConfigureAwait(false));

            Assert.That(error!.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotSupported.Code));
            Assert.That(server.RequestsStarted, Is.EqualTo(baseline));
            Assert.That(m_session.Subscriptions.Any(s => s.DisplayName == "wot-value"), Is.False);
        }

        /// <summary>
        /// Verifies a native item rejection is propagated and does not trigger an unfiltered retry.
        /// </summary>
        [Test]
        public async Task RejectedAbsoluteObserveCleansUpWithoutRetryAsync()
        {
            WotCompiledForm form = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Boolean",
                """{ "type":"number", "uav:absoluteDeadband":0.5 }""")
                .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int baseline = server.Items.Count;
            int requestsStarted = server.RequestsStarted;
            await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(form).ConfigureAwait(false);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await channel.ObserveAsync(_ => { }).ConfigureAwait(false));

            Assert.That(server.Items, Has.Count.EqualTo(baseline + 1));
            Assert.That(server.RequestsStarted, Is.EqualTo(requestsStarted + 1));
            (MonitoredItemCreateRequest request, MonitoredItemCreateResult result) = server.Items.ToArray()[baseline];
            Assert.That(request.RequestedParameters.Filter.TryGetValue(out DataChangeFilter? _), Is.True);
            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadFilterNotAllowed.Code));
            Assert.That(error!.StatusCode.Code, Is.EqualTo(result.StatusCode.Code));
            Assert.That(m_session.Subscriptions.Any(s => s.DisplayName == "wot-value"), Is.False);
        }

        /// <summary>
        /// Verifies invalid deadband declarations do not compile.
        /// </summary>
        [TestCase("""{ "type":"number", "uav:absoluteDeadband":0.5, "uav:percentDeadband":5 }""",
            WotBindingDiagnosticCode.ConflictingFields)]
        [TestCase("""{ "type":"boolean", "uav:absoluteDeadband":0.5 }""",
            WotBindingDiagnosticCode.InvalidFieldValue)]
        [TestCase("""{ "type":"number", "uav:absoluteDeadband":-1e-400 }""",
            WotBindingDiagnosticCode.InvalidFieldValue)]
        [Category("CTT-WOTB-PROTOCOL-020")]
        public void InvalidDeadbandDeclarationsDoNotCompile(string schema, WotBindingDiagnosticCode code)
        {
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32", schema, expectErrors: true);

            Assert.That(plan.CompiledForms.Any(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty),
                Is.False);
            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError && diagnostic.Code == code), Is.True);
        }

        /// <summary>
        /// Verifies authoring constraints apply even when the property exposes only Read.
        /// </summary>
        [TestCase("""{ "type":"number", "uav:absoluteDeadband":0.5, "uav:percentDeadband":5 }""",
            WotBindingDiagnosticCode.ConflictingFields)]
        [TestCase("""{ "type":"string", "uav:euRange":{"minimum":0,"maximum":100}, "uav:percentDeadband":5 }""",
            WotBindingDiagnosticCode.InvalidFieldValue)]
        [Category("CTT-WOTB-PROTOCOL-020")]
        public void InvalidDeadbandAuthoringIsRejectedWithoutObserve(string schema, WotBindingDiagnosticCode code)
        {
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32", schema,
                expectErrors: true, readOnly: true);

            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError && diagnostic.Code == code), Is.True);
            Assert.That(plan.CompiledForms, Is.Empty);
        }

        /// <summary>
        /// Verifies a valid Read-only property does not acquire a native monitoring request.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-020")]
        public void ValidDeadbandAuthoringPreservesReadWithoutMonitoring()
        {
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32",
                """{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":5 }""",
                readOnly: true);

            WotCompiledForm form = plan.CompiledForms.Single();
            Assert.That(form.Operation, Is.EqualTo(WoTBindingCapabilityEnum.ReadProperty));
            Assert.That(form.OperationInfo.OpcUaMonitoring, Is.Null);
        }

        /// <summary>
        /// Verifies invalid durations cannot round into a native -1 or 0 sentinel.
        /// </summary>
        [TestCase("-1.000000000000000000000001")]
        [TestCase("-0.5")]
        [TestCase("1e-400")]
        [TestCase("1e309")]
        public void InvalidSamplingIntervalsDoNotCompile(string interval)
        {
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32",
                $$"""{ "type":"number", "uav:monitoringSamplingInterval":{{interval}} }""",
                expectErrors: true);

            Assert.That(plan.CompiledForms.Any(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty),
                Is.False);
            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError &&
                diagnostic.Code == WotBindingDiagnosticCode.InvalidFieldValue), Is.True);
        }

        private ValueTask<IWotBindingChannel> OpenMonitoringChannelAsync(
            WotCompiledForm form, bool defaultDiscardOldest = false, double defaultSamplingInterval = 500,
            bool enablePercentDeadband = false, ITelemetryContext? telemetry = null, ISession? sourceSession = null,
            bool requirePercentRangeWitness = false)
        {
            var registry = new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    SessionFactory = (_, _) => new ValueTask<ISession>(sourceSession ?? m_session),
                    DisposeSession = false,
                    ObserveSamplingInterval = defaultSamplingInterval,
                    ObserveQueueSize = 3,
                    ObserveDiscardOldest = defaultDiscardOldest,
                    EnablePercentDeadband = enablePercentDeadband,
                    RequirePercentDeadbandRangeWitness = requirePercentRangeWitness
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true },
                telemetry: telemetry);
            return registry.OpenChannelAsync(form);
        }

        private async Task WithAuthenticatedPercentPeerAsync(Func<ISession, Task> exercise)
        {
            ArrayOf<EndpointDescription> endpoints = m_serverFixture.Server.GetEndpoints();
            Uri url = new UriBuilder("opc.tcp", "localhost", m_serverFixture.Port).Uri;
            EndpointDescription expected = endpoints.Find(IsPercentPeer);
            Assert.That(expected.ServerCertificate.IsEmpty, Is.False);
            using ISession session = await m_clientFixture.ConnectAsync(
                url, SecurityPolicies.Basic256Sha256, endpoints).ConfigureAwait(false);
            try
            {
                AssertEndpoint(expected, session.ConfiguredEndpoint.Description);
                await exercise(session).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        private WotCompiledForm CreatePercentRetargetForm(WotProtocolBinderRegistry registry, bool qualifyPath = false)
        {
            Uri url = new UriBuilder("opc.tcp", "localhost", m_serverFixture.Port).Uri;
            string path = qualifyPath ? "/route:PercentRetarget" : "/PercentRetarget";
            string document = $$"""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "route": "{{ReferenceServerNamespace}}" }],
                  "title": "Authenticated Percent path replacement",
                  "uav:browsePathAnchor": "i=85",
                  "securityDefinitions": {
                    "channel": { "scheme": "uav:channelsec", "uav:securityMode": "SignAndEncrypt",
                      "uav:securityPolicy": "Basic256Sha256" }
                  },
                  "security": ["channel"],
                  "properties": {
                    "path": { "type": "number", "minimum": 0, "maximum": 100, "uav:percentDeadband": 5,
                      "uav:monitoringSamplingInterval": 0.5, "uav:monitoringQueueSize": 7,
                      "uav:monitoringDiscardOldest": false,
                      "forms": [{ "href": "{{url}}", "op": "observeproperty", "uav:browsePath": "{{path}}" }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "percent-retarget", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            return plan.CompiledForms.Single();
        }

        private static WotProtocolBinderRegistry CreatePercentRetargetRegistry(ISession session, PathClock clock)
        {
            EndpointDescription approved = session.ConfiguredEndpoint.Description;
            return new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    EndpointDiscovery = (_, _) => new ValueTask<ArrayOf<EndpointDescription>>([approved]),
                    SelectedEndpointSessionFactory = (selected, _, _) =>
                    {
                        AssertEndpoint(approved, selected);
                        return new ValueTask<ISession>(session);
                    },
                    DisposeSession = false,
                    EnablePercentDeadband = true,
                    RequirePercentDeadbandRangeWitness = true,
                    TimeProvider = clock
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
        }

        private sealed class MonitoringRequestServer(ITelemetryContext telemetry) : ReferenceServer(telemetry)
        {
            public bool RegisterTestDataNamespaceFirst { get; init; }

            public bool TrackNativeAnalogPath { get; set; }

            public int RequestsStarted => Volatile.Read(ref m_requestsStarted);

            public int SubscriptionRequestsStarted => Volatile.Read(ref m_subscriptionRequestsStarted);

            public int DeniedRangeReads => Volatile.Read(ref m_deniedRangeReads);

            public bool DenyAnalogRangeReads { get; set; }

            public NodeId DeniedRangeNode { get; set; }

            public Action<uint>? AfterSubscriptionCreated { get; set; }

            public Action<ReadValueId>? RecordRead { get; set; }

            public Func<uint, CreateMonitoredItemsResponse, ValueTask>? BeforeMonitoredItemsResponse { get; set; }

            public Func<ExpandedNodeId>? ResolvePercentRetarget { get; set; }

            public ConcurrentQueue<(
                string? Policy, bool ClientCertificatePresent, string ChannelId, ushort PathNamespace)>
                PercentRetargetChannels
            { get; } = new();

            public ConcurrentQueue<(NodeId Range, string ChannelId)> PercentRangeReads { get; } = new();

            public ConcurrentQueue<(BrowsePath Path, BrowsePathResult Result, bool Authenticated)> NativeAnalogPaths
            { get; } = new();

            public ConcurrentQueue<(MonitoredItemCreateRequest Request, MonitoredItemCreateResult Result)> Items
            { get; } = new();

            protected override ValueTask<Ua.Server.IMasterNodeManager> CreateMasterNodeManagerAsync(
                Ua.Server.IServerInternal server, ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                if (RegisterTestDataNamespaceFirst)
                {
                    server.NamespaceUris.GetIndexOrAppend(TestData.Namespaces.TestData);
                }
                return base.CreateMasterNodeManagerAsync(server, configuration, cancellationToken);
            }

            public override async ValueTask<TranslateBrowsePathsToNodeIdsResponse> TranslateBrowsePathsToNodeIdsAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                ArrayOf<BrowsePath> browsePaths,
                RequestLifetime requestLifetime)
            {
                TranslateBrowsePathsToNodeIdsResponse response = await base.TranslateBrowsePathsToNodeIdsAsync(
                    secureChannelContext, requestHeader, browsePaths, requestLifetime).ConfigureAwait(false);
                if (ResolvePercentRetarget is { } route &&
                    browsePaths.Count == 1 &&
                    browsePaths[0].StartingNode == Ua.ObjectIds.RootFolder &&
                    browsePaths[0].RelativePath.Elements.Count == 1 &&
                    browsePaths[0].RelativePath.Elements[0].TargetName.Name == "PercentRetarget")
                {
                    PercentRetargetChannels.Enqueue((secureChannelContext.EndpointDescription?.SecurityPolicyUri,
                        !secureChannelContext.ClientChannelCertificate.IsEmpty,
                        secureChannelContext.SecureChannelId,
                        browsePaths[0].RelativePath.Elements[0].TargetName.NamespaceIndex));
                    response.Results =
                    [
                        new BrowsePathResult
                        {
                            StatusCode = StatusCodes.Good,
                            Targets = [new BrowsePathTarget { TargetId = route(), RemainingPathIndex = uint.MaxValue }]
                        }
                    ];
                    response.DiagnosticInfos = [];
                }
                if (TrackNativeAnalogPath &&
                    browsePaths.Count == 1 &&
                    response.Results.Count == 1 &&
                    browsePaths[0].RelativePath.Elements.Count == 1 &&
                    browsePaths[0].RelativePath.Elements[0].TargetName.Name == PercentAnalogNodeIdentifier)
                {
                    NativeAnalogPaths.Enqueue((browsePaths[0], response.Results[0],
                        !secureChannelContext.ClientChannelCertificate.IsEmpty));
                }
                return response;
            }

            public override async ValueTask<CreateSubscriptionResponse> CreateSubscriptionAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                double requestedPublishingInterval,
                uint requestedLifetimeCount,
                uint requestedMaxKeepAliveCount,
                uint maxNotificationsPerPublish,
                bool publishingEnabled,
                byte priority,
                RequestLifetime requestLifetime)
            {
                Interlocked.Increment(ref m_subscriptionRequestsStarted);
                CreateSubscriptionResponse response = await base.CreateSubscriptionAsync(
                    secureChannelContext, requestHeader, requestedPublishingInterval, requestedLifetimeCount,
                    requestedMaxKeepAliveCount, maxNotificationsPerPublish, publishingEnabled, priority,
                    requestLifetime).ConfigureAwait(false);
                AfterSubscriptionCreated?.Invoke(response.SubscriptionId);
                return response;
            }

            public override async ValueTask<ReadResponse> ReadAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                double maxAge,
                TimestampsToReturn timestampsToReturn,
                ArrayOf<ReadValueId> nodesToRead,
                RequestLifetime requestLifetime)
            {
                if (RecordRead is { } record)
                {
                    foreach (ReadValueId item in nodesToRead)
                    {
                        record(item);
                    }
                }
                ReadResponse response = await base.ReadAsync(
                    secureChannelContext, requestHeader, maxAge, timestampsToReturn, nodesToRead,
                    requestLifetime).ConfigureAwait(false);
                if ((ResolvePercentRetarget is not null || TrackNativeAnalogPath) &&
                    nodesToRead.Count == 3 &&
                    nodesToRead[1].AttributeId == Attributes.DataType &&
                    nodesToRead[2].AttributeId == Attributes.Value &&
                    nodesToRead[1].NodeId == nodesToRead[2].NodeId)
                {
                    PercentRangeReads.Enqueue((nodesToRead[2].NodeId, secureChannelContext.SecureChannelId));
                }
                if (!DenyAnalogRangeReads && DeniedRangeNode.IsNull)
                {
                    return response;
                }
                DataValue[] results = response.Results.Span.ToArray();
                for (int i = 0; i < results.Length; i++)
                {
                    ReadValueId node = nodesToRead[i];
                    if (node.NodeId == DeniedRangeNode ||
                        (DenyAnalogRangeReads &&
                            node.NodeId == new NodeId(PercentRangeNodeIdentifier, node.NodeId.NamespaceIndex)))
                    {
                        Interlocked.Increment(ref m_deniedRangeReads);
                        if (node.AttributeId == Attributes.Value)
                        {
                            results[i] = DataValue.FromStatusCode(StatusCodes.BadUserAccessDenied);
                        }
                    }
                }
                response.Results = results.ToArrayOf();
                return response;
            }

            public override async ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                uint subscriptionId,
                TimestampsToReturn timestampsToReturn,
                ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
                RequestLifetime requestLifetime)
            {
                Interlocked.Increment(ref m_requestsStarted);
                var requests = new MonitoredItemCreateRequest[itemsToCreate.Count];
                for (int i = 0; i < requests.Length; i++)
                {
                    requests[i] = CoreUtils.Clone(itemsToCreate[i])!;
                }
                CreateMonitoredItemsResponse response = await base.CreateMonitoredItemsAsync(
                    secureChannelContext, requestHeader, subscriptionId, timestampsToReturn, itemsToCreate,
                    requestLifetime).ConfigureAwait(false);
                for (int i = 0; i < requests.Length; i++)
                {
                    Items.Enqueue((requests[i], response.Results[i]));
                }
                if (BeforeMonitoredItemsResponse is { } barrier)
                {
                    await barrier(subscriptionId, response).ConfigureAwait(false);
                }
                return response;
            }

            private int m_requestsStarted;
            private int m_subscriptionRequestsStarted;
            private int m_deniedRangeReads;
        }
    }
}
