// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        private const string PercentAnalogNodeIdentifier = "DataAccess_AnalogType_Float";
        private const string PercentRangeNodeIdentifier = "DataAccess_AnalogType_DataAccess_AnalogType_Float_EURange";

        private const string PercentAnalogTarget =
            "nsu=" + ReferenceServerNamespace + ";s=" + PercentAnalogNodeIdentifier;

        /// <summary>
        /// Verifies the server uses its live range and reports a sub-deadband status change.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Category("CTT-WOTB-PROTOCOL-021")]
        public Task PercentObserveUsesTheLiveRangeWithoutRescalingAndReportsStatusAsync(bool legacy)
        {
            return ExercisePercentThresholdAsync(m_session, legacy, requireWitness: true);
        }

        /// <summary>
        /// Verifies an authenticated Client can use the native Percent filter without permission to read EURange.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-021")]
        public Task PercentObserveWithoutRangeReadUsesServerThresholdAsync()
        {
            return WithAuthenticatedPercentPeerAsync(secure =>
                ExercisePercentThresholdAsync(secure, legacy: false, requireWitness: false));
        }

        private async Task ExercisePercentThresholdAsync(ISession session, bool legacy, bool requireWitness)
        {
            string schema = legacy
                ? """{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":5 }"""
                : """
                    { "type":"number", "minimum":20, "maximum":80,
                      "@context":{"alt":"http://opcfoundation.org/UA/WoT-Binding/"},
                      "@type":"alt:separateEngineeringRange",
                      "uav:euRange":{"minimum":0,"maximum":100}, "uav:percentDeadband":5 }
                    """;
            WotCompiledForm filteredForm = CreatePropertyPlan(
                PercentAnalogTarget, schema, bindingRevision: legacy ? "1.0" : "1.1")
                .CompiledForms.Single(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            WotCompiledForm controlForm = CreatePropertyPlan(PercentAnalogTarget, """{ "type":"number" }""")
                .CompiledForms.Single(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int baseline = server.Items.Count;
            int deniedReadBaseline = server.DeniedRangeReads;
            ushort ns = checked((ushort)session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            var analog = new NodeId(PercentAnalogNodeIdentifier, ns);
            var euRange = new NodeId(PercentRangeNodeIdentifier, ns);
            DataValue originalValue = await session.ReadValueAsync(analog).ConfigureAwait(false);
            DataValue originalRange = await session.ReadValueAsync(euRange).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var filtered = Channel.CreateUnbounded<DataValue>();
            var control = Channel.CreateUnbounded<DataValue>();
            var logger = new Mock<ILogger>();
            logger.Setup(log => log.IsEnabled(LogLevel.Warning)).Returns(true);
            var loggerFactory = new Mock<ILoggerFactory>();
            loggerFactory.Setup(factory => factory.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
            try
            {
                await WritePercentFixtureAsync(
                    euRange, Variant.FromStructure(new Range { Low = 0, High = 200 }), session: session,
                    ct: timeout.Token)
                    .ConfigureAwait(false);
                await WritePercentFixtureAsync(analog, Variant.From(50f), session: session, ct: timeout.Token)
                    .ConfigureAwait(false);
                if (!requireWitness)
                {
                    server.DeniedRangeNode = euRange;
                    ReadResponse deniedRead = await session.ReadAsync(
                        null, 0, TimestampsToReturn.Neither,
                        [new ReadValueId { NodeId = euRange, AttributeId = Attributes.Value }], timeout.Token)
                        .ConfigureAwait(false);
                    Assert.That(deniedRead.Results[0].StatusCode.Code,
                        Is.EqualTo(StatusCodes.BadUserAccessDenied.Code));
                    Assert.That(server.DeniedRangeReads, Is.EqualTo(deniedReadBaseline + 1));
                    deniedReadBaseline++;
                }
                await using IWotBindingChannel filteredChannel = await OpenMonitoringChannelAsync(
                    filteredForm, defaultSamplingInterval: 0, enablePercentDeadband: true,
                    telemetry: new PercentTestTelemetry(loggerFactory.Object), sourceSession: session,
                    requirePercentRangeWitness: requireWitness).ConfigureAwait(false);
                await using IWotSubscription filteredSubscription = await filteredChannel.ObserveAsync(
                    item => filtered.Writer.TryWrite(item.Value), timeout.Token).ConfigureAwait(false);
                await using IWotBindingChannel controlChannel = await OpenMonitoringChannelAsync(
                    controlForm, defaultSamplingInterval: 0, sourceSession: session).ConfigureAwait(false);
                await using IWotSubscription controlSubscription = await controlChannel.ObserveAsync(
                    item => control.Writer.TryWrite(item.Value), timeout.Token).ConfigureAwait(false);
                Assert.That(server.Items, Has.Count.EqualTo(baseline + 2));
                var packets = server.Items.ToArray();
                AssertPercentFilter(packets[baseline].Request);
                Assert.That(packets[baseline].Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(packets[baseline + 1].Request.RequestedParameters.Filter.IsNull, Is.True);
                logger.Verify(log => log.Log(
                    LogLevel.Warning,
                    It.Is<EventId>(id => id.Name == "PercentDeadbandRangeMismatch"),
                    It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                    requireWitness ? Times.Once() : Times.Never());

                await AssertNextAsync(filtered, 50, StatusCodes.Good).ConfigureAwait(false);
                await AssertNextAsync(control, 50, StatusCodes.Good).ConfigureAwait(false);
                await WritePercentFixtureAsync(analog, Variant.From(57f), session: session, ct: timeout.Token)
                    .ConfigureAwait(false);
                await AssertNextAsync(control, 57, StatusCodes.Good).ConfigureAwait(false);
                await WritePercentFixtureAsync(analog, Variant.From(62f), session: session, ct: timeout.Token)
                    .ConfigureAwait(false);
                await AssertNextAsync(filtered, 62, StatusCodes.Good).ConfigureAwait(false);
                await WritePercentFixtureAsync(analog, Variant.From(63f), StatusCodes.UncertainLastUsableValue,
                    session: session, ct: timeout.Token).ConfigureAwait(false);
                await AssertNextAsync(filtered, 63, StatusCodes.UncertainLastUsableValue).ConfigureAwait(false);
                Assert.That(server.DeniedRangeReads, Is.EqualTo(deniedReadBaseline));
            }
            finally
            {
                server.DeniedRangeNode = NodeId.Null;
                await WritePercentFixtureAsync(analog, originalValue.WrappedValue, originalValue.StatusCode, session)
                    .ConfigureAwait(false);
                await WritePercentFixtureAsync(euRange, originalRange.WrappedValue, originalRange.StatusCode, session)
                    .ConfigureAwait(false);
            }
            Assert.That(session.Subscriptions.Any(s => s.DisplayName == "wot-value"), Is.False);

            async Task AssertNextAsync(Channel<DataValue> notifications, float expected, StatusCode status)
            {
                DataValue value = await notifications.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(value.StatusCode.Code, Is.EqualTo(status.Code));
                Assert.That(value.WrappedValue, Is.EqualTo(Variant.From(expected)));
            }
        }

        /// <summary>
        /// Verifies that ordinary payload bounds cannot satisfy a separate or independent range declaration.
        /// </summary>
        [TestCase(null, "\"@type\":\"uav:separateEngineeringRange\"")]
        [TestCase("1.0", """
            "@context":{"alt":"http://opcfoundation.org/UA/WoT-Binding/"},
            "@type":"alt:separateEngineeringRange"
            """)]
        [TestCase("1.1", "\"@type\":\"http://opcfoundation.org/UA/WoT-Binding/separateEngineeringRange\"")]
        [TestCase("1.1", "\"@type\":\"uav:separateEngineeringRange\",\"uav:euRange\":{\"minimum\":0}")]
        [TestCase("1.1", """
            "@type":"uav:separateEngineeringRange","uav:euRange":{"maximum":100}
            """)]
        [TestCase("1.1", """
            "@type":"uav:separateEngineeringRange","uav:euRange":{"minimum":0,"maximum":"100"}
            """)]
        [TestCase("1.1", "\"uav:typeName\":\"NumericStorage\"")]
        [Category("CTT-WOTB-PROTOCOL-021")]
        [Category("CTT-WOTB-VALIDATION-036")]
        public void PercentDeadbandRejectsPayloadBoundsWithoutBothEngineeringEndpoints(
            string? revision, string scope)
        {
            WotBindingPlan plan = CreatePropertyPlan(
                PercentAnalogTarget,
                $$"""{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":5, {{scope}} }""",
                expectErrors: true,
                bindingRevision: revision);

            Assert.That(plan.CompiledForms.Any(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty),
                Is.False);
            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError &&
                diagnostic.Code == WotBindingDiagnosticCode.InvalidFieldValue), Is.True);
        }

        /// <summary>
        /// Verifies Percent authoring rejects values outside the inclusive native percentage range.
        /// </summary>
        [TestCase("-1")]
        [TestCase("100.000000000000000000001")]
        public void PercentDeadbandRejectsOutOfRangePercentages(string percentage)
        {
            WotBindingPlan plan = CreatePropertyPlan(
                PercentAnalogTarget,
                $$"""{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":{{percentage}} }""",
                expectErrors: true);

            Assert.That(plan.CompiledForms.Any(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty),
                Is.False);
            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError &&
                diagnostic.Code == WotBindingDiagnosticCode.InvalidFieldValue), Is.True);
        }

        /// <summary>
        /// Verifies a denied or malformed live range never results in a subscription.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        [Category("CTT-WOTB-PROTOCOL-021")]
        public async Task InvalidLivePercentEvidencePreventsCreateMonitoredItemsAsync(bool denied, bool nonAnalog)
        {
            WotCompiledForm form = CreatePropertyPlan(
                nonAnalog ? "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32" : PercentAnalogTarget,
                """{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":5 }""")
                .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int baseline = server.RequestsStarted;
            ushort ns = checked((ushort)m_session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            var euRange = new NodeId(PercentRangeNodeIdentifier, ns);
            DataValue originalRange = await m_session.ReadValueAsync(euRange).ConfigureAwait(false);
            try
            {
                server.DenyAnalogRangeReads = denied;
                if (!denied && !nonAnalog)
                {
                    await WritePercentFixtureAsync(euRange, Variant.FromStructure(new Range { Low = 200, High = 0 }))
                        .ConfigureAwait(false);
                }
                await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(
                    form, enablePercentDeadband: true, requirePercentRangeWitness: true).ConfigureAwait(false);

                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await channel.ObserveAsync(_ => { }).ConfigureAwait(false));

                StatusCode status = denied ? StatusCodes.BadUserAccessDenied : nonAnalog
                    ? StatusCodes.BadMonitoredItemFilterUnsupported : StatusCodes.BadDeadbandFilterInvalid;
                Assert.That(error!.StatusCode.Code, Is.EqualTo(status.Code));
                Assert.That(server.RequestsStarted, Is.EqualTo(baseline));
                Assert.That(m_session.Subscriptions.Any(s => s.DisplayName == "wot-value"), Is.False);
            }
            finally
            {
                server.DenyAnalogRangeReads = false;
                if (!denied && !nonAnalog)
                {
                    await WritePercentFixtureAsync(euRange, originalRange.WrappedValue, originalRange.StatusCode)
                        .ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Verifies a direct Percent route cannot create an item after its admitted Session configuration changes.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task PercentWitnessCannotOutliveSameSessionConfigurationChangeAsync(bool requireWitness)
        {
            WotCompiledForm form = CreatePropertyPlan(
                PercentAnalogTarget,
                """{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":5 }""")
                .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            Assert.That(form.Addressing.BrowsePathTarget, Is.Null);
            Assert.That(form.TargetMapping.IsEmpty, Is.True);
            Mock<ISession> proxy = PathSessionProxy((requests, token) =>
                m_session.TranslateBrowsePathsToNodeIdsAsync(null, requests, token));
            proxy.SetupGet(session => session.NodeCache).Returns(m_session.NodeCache);
            proxy.SetupGet(session => session.MessageContext).Returns(m_session.MessageContext);
            proxy.Setup(session => session.BrowseAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ViewDescription>(), It.IsAny<uint>(),
                    It.IsAny<ArrayOf<BrowseDescription>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader header, ViewDescription view, uint count, ArrayOf<BrowseDescription> nodes,
                    CancellationToken ct) => m_session.BrowseAsync(header, view, count, nodes, ct));
            NodeId sessionId = m_session.SessionId;
            string[] namespaces = m_session.NamespaceUris.ToArray();
            ushort ns = checked((ushort)m_session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            var euRange = new NodeId(PercentRangeNodeIdentifier, ns);
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            int baselineRequests = server.RequestsStarted;
            int baselineSubscriptions = m_session.Subscriptions.Count();
            int changes = 0;
            uint createdSubscription = 0;
            server.AfterSubscriptionCreated = subscriptionId =>
            {
                createdSubscription = subscriptionId;
                Interlocked.Increment(ref changes);
                proxy.Raise(session => session.SessionConfigurationChanged += null, EventArgs.Empty);
            };
            try
            {
                await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(
                    form, enablePercentDeadband: true, sourceSession: proxy.Object,
                    requirePercentRangeWitness: requireWitness).ConfigureAwait(false);

                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await channel.ObserveAsync(_ => { }).ConfigureAwait(false));

                Assert.That(error!.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState.Code));
                Assert.That(changes, Is.EqualTo(1));
                Assert.That(createdSubscription, Is.Not.Zero);
                Assert.That(m_session.SessionId, Is.EqualTo(sessionId));
                Assert.That(m_session.NamespaceUris.ToArray(), Is.EqualTo(namespaces));
                proxy.Verify(session => session.ReadAsync(
                    It.IsAny<RequestHeader>(), 0, TimestampsToReturn.Neither,
                    It.Is<ArrayOf<ReadValueId>>(nodes => nodes.Count == 3 &&
                        nodes[2].NodeId == euRange &&
                        nodes[2].AttributeId == Attributes.Value),
                    It.IsAny<CancellationToken>()), requireWitness ? Times.Once() : Times.Never());
                Assert.That(server.RequestsStarted, Is.EqualTo(baselineRequests));
                Assert.That(m_session.Subscriptions.Count(), Is.EqualTo(baselineSubscriptions));
                Assert.That(server.CurrentInstance.SubscriptionManager.GetSubscriptions()
                    .Any(subscription => subscription.Id == createdSubscription), Is.False);
            }
            finally
            {
                server.AfterSubscriptionCreated = null;
            }
        }

        /// <summary>
        /// Verifies the no-witness policy preserves the native rejection and releases the subscription without retry.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-021")]
        public Task RejectedPercentObserveWithoutRangeReadCleansUpWithoutRetryAsync()
        {
            return WithAuthenticatedPercentPeerAsync(async secure =>
            {
                WotCompiledForm form = CreatePropertyPlan(
                    "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Boolean",
                    """{ "type":"number", "minimum":0, "maximum":100, "uav:percentDeadband":5 }""")
                    .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
                var server = (MonitoringRequestServer)m_serverFixture.Server;
                int baseline = server.Items.Count;
                int requestsStarted = server.RequestsStarted;
                int baselineSubscriptions = server.CurrentInstance.SubscriptionManager.GetSubscriptions().Count;
                await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(
                    form, enablePercentDeadband: true, sourceSession: secure).ConfigureAwait(false);

                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await channel.ObserveAsync(_ => { }).ConfigureAwait(false));

                Assert.That(server.Items, Has.Count.EqualTo(baseline + 1));
                Assert.That(server.RequestsStarted, Is.EqualTo(requestsStarted + 1));
                var rejected = server.Items.ToArray()[baseline];
                AssertPercentFilter(rejected.Request);
                Assert.That(rejected.Result.StatusCode.Code, Is.EqualTo(StatusCodes.BadFilterNotAllowed.Code));
                Assert.That(error!.StatusCode.Code, Is.EqualTo(rejected.Result.StatusCode.Code));
                Assert.That(secure.Subscriptions, Is.Empty);
                Assert.That(server.CurrentInstance.SubscriptionManager.GetSubscriptions(),
                    Has.Count.EqualTo(baselineSubscriptions));
            });
        }

        private static void AssertPercentFilter(MonitoredItemCreateRequest request)
        {
            Assert.That(request.RequestedParameters.Filter.TryGetValue(out DataChangeFilter? filter), Is.True);
            Assert.That(filter!.Trigger, Is.EqualTo(DataChangeTrigger.StatusValue));
            Assert.That(filter.DeadbandType, Is.EqualTo((uint)DeadbandType.Percent));
            Assert.That(filter.DeadbandValue, Is.EqualTo(5d));
        }

        private async Task WritePercentFixtureAsync(
            NodeId node, Variant value, StatusCode status = default, ISession? session = null,
            CancellationToken ct = default)
        {
            WriteResponse response = await (session ?? m_session).WriteAsync(
                null, [new WriteValue
                {
                    NodeId = node,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(value, status)
                }],
                ct).ConfigureAwait(false);
            Assert.That(response.Results, Has.Count.EqualTo(1));
            Assert.That(response.Results[0].Code, Is.EqualTo(StatusCodes.Good.Code));
        }

        private sealed class PercentTestTelemetry(ILoggerFactory factory) : TelemetryContextBase(factory);

        /// <summary>
        /// Exercises the native subscription and item response handling without the live server setup.
        /// </summary>
        [TestFixture]
        public sealed class PercentPeerTests
        {
            /// <summary>
            /// A successful service response can still refuse the individual filter. Only a separate
            /// caller-requested observation may create an unfiltered item on the same target.
            /// </summary>
            [TestCase(true)]
            [TestCase(false)]
            public async Task PeerRejectsPercentFilterWithoutUnfilteredRetryAsync(bool unsupported)
            {
                using var session = Client.TestFramework.SessionMock.Create();
                ushort ns = session.NamespaceUris.GetIndexOrAppend(ReferenceServerNamespace);
                var target = new NodeId(PercentAnalogNodeIdentifier, ns);
                StatusCode refusal = unsupported
                    ? StatusCodes.BadMonitoredItemFilterUnsupported
                    : StatusCodes.BadFilterNotAllowed;
                var attempts = new System.Collections.Generic.List<MonitoredItemCreateRequest>();
                var deleted = new System.Collections.Generic.List<(
                    uint SubscriptionId, uint ItemId, StatusCode? Error)>();
                uint nextSubscription = 70;
                session.Channel.Setup(transport => transport.SendRequestAsync(
                        It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((IServiceRequest request, CancellationToken _) =>
                        new ValueTask<IServiceResponse>(Respond(request)));

                var registry = new WotProtocolBinderRegistry(
                    [new Planners.OpcUaBindingPlanner()],
                    [new OpcUa.OpcUaWotBindingExecutor(new OpcUa.OpcUaWotBindingOptions
                    {
                        SessionFactory = (_, _) => new ValueTask<ISession>(session),
                        DisposeSession = false,
                        EnablePercentDeadband = true,
                        RequirePercentDeadbandRangeWitness = false
                    })],
                    endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
                string document = $$"""
                    {
                      "@context":{"uav":"http://opcfoundation.org/UA/WoT-Binding/"},
                      "uav:bindingVersion":"1.1",
                      "properties":{
                        "filtered":{
                          "type":"number","@type":"uav:separateEngineeringRange",
                          "uav:euRange":{"minimum":0,"maximum":100},"uav:percentDeadband":5,
                          "forms":[{"href":"opc.tcp://localhost:4840","op":"observeproperty",
                                    "uav:id":"{{PercentAnalogTarget}}"}]
                        },
                        "control":{
                          "type":"number",
                          "forms":[{"href":"opc.tcp://localhost:4840","op":"observeproperty",
                                    "uav:id":"{{PercentAnalogTarget}}"}]
                        }
                      }
                    }
                    """;
                WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                    "percent-peer", WoTDocumentKindEnum.ThingDescription,
                    System.Text.Encoding.UTF8.GetBytes(document)));
                Assert.That(plan.Diagnostics.Where(d => d.IsError), Is.Empty);
                Assert.That(plan.CompiledForms, Has.Length.EqualTo(2));
                Assert.That(session.Subscriptions, Is.Empty);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                int notifications = 0;
                await using IWotBindingChannel filtered = await registry.OpenChannelAsync(
                    plan.CompiledForms.Single(form => form.AffordanceName == "filtered")).ConfigureAwait(false);

                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await filtered.ObserveAsync(_ => Interlocked.Increment(ref notifications), timeout.Token)
                        .ConfigureAwait(false));

                Assert.That(attempts, Has.Count.EqualTo(1));
                AssertPercentFilter(attempts[0]);
                Assert.That(deleted, Has.Count.EqualTo(1));
                Assert.That(deleted[0].SubscriptionId, Is.EqualTo(71u));
                Assert.That(deleted[0].ItemId, Is.Zero);
                Assert.That(deleted[0].Error, Is.EqualTo(refusal));
                Assert.That(error!.StatusCode, Is.EqualTo(refusal));
                Assert.That(notifications, Is.Zero);
                Assert.That(session.Subscriptions, Is.Empty);

                await using IWotBindingChannel control = await registry.OpenChannelAsync(
                    plan.CompiledForms.Single(form => form.AffordanceName == "control")).ConfigureAwait(false);
                await using (IWotSubscription subscription = await control.ObserveAsync(
                    _ => { }, timeout.Token).ConfigureAwait(false))
                {
                    Assert.That(attempts, Has.Count.EqualTo(2));
                    Assert.That(attempts[1].RequestedParameters.Filter.IsNull, Is.True);
                    Assert.That(session.Subscriptions.Single().MonitoredItems.Single().Status.Id, Is.EqualTo(803u));
                }
                Assert.That(deleted, Has.Count.EqualTo(2));
                Assert.That(deleted[1].SubscriptionId, Is.EqualTo(72u));
                Assert.That(deleted[1].ItemId, Is.EqualTo(803u));
                Assert.That(deleted[1].Error, Is.Null);
                Assert.That(session.Subscriptions, Is.Empty);
                Assert.That(notifications, Is.Zero);

                IServiceResponse Respond(IServiceRequest request)
                {
                    switch (request)
                    {
                        case CreateSubscriptionRequest create:
                            return new CreateSubscriptionResponse
                            {
                                SubscriptionId = ++nextSubscription,
                                RevisedPublishingInterval = create.RequestedPublishingInterval,
                                RevisedLifetimeCount = create.RequestedLifetimeCount,
                                RevisedMaxKeepAliveCount = create.RequestedMaxKeepAliveCount
                            };
                        case SetPublishingModeRequest mode:
                            Assert.That(mode.SubscriptionIds, Has.Count.EqualTo(1));
                            Assert.That(mode.SubscriptionIds[0], Is.EqualTo(nextSubscription));
                            return new SetPublishingModeResponse { Results = [StatusCodes.Good] };
                        case CreateMonitoredItemsRequest items:
                            Assert.That(items.SubscriptionId, Is.EqualTo(nextSubscription));
                            Assert.That(items.ItemsToCreate, Has.Count.EqualTo(1));
                            MonitoredItemCreateRequest item = items.ItemsToCreate[0];
                            Assert.That(item.ItemToMonitor.NodeId, Is.EqualTo(target));
                            Assert.That(item.ItemToMonitor.AttributeId, Is.EqualTo(Attributes.Value));
                            Assert.That(item.MonitoringMode, Is.EqualTo(MonitoringMode.Reporting));
                            MonitoredItemCreateResult result = item.RequestedParameters.Filter.IsNull
                                ? new MonitoredItemCreateResult { StatusCode = StatusCodes.Good, MonitoredItemId = 803 }
                                : new MonitoredItemCreateResult { StatusCode = refusal };
                            attempts.Add(item);
                            return new CreateMonitoredItemsResponse
                            {
                                ResponseHeader = new ResponseHeader { ServiceResult = StatusCodes.Good },
                                Results = [result]
                            };
                        case DeleteSubscriptionsRequest delete:
                            Assert.That(delete.SubscriptionIds, Has.Count.EqualTo(1));
                            // Deletion resets the item's status. Capture what the client applied first.
                            MonitoredItemStatus status = session.Subscriptions.Single().MonitoredItems.Single().Status;
                            deleted.Add((delete.SubscriptionIds[0], status.Id, status.Error?.StatusCode));
                            return new DeleteSubscriptionsResponse { Results = [StatusCodes.Good] };
                        default:
                            throw new AssertionException($"Unexpected service: {request.GetType().Name}");
                    }
                }
            }
        }
    }
}
