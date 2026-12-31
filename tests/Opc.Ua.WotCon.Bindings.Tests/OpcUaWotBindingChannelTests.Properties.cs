// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Covers previously-uncovered paths in <c>OpcUaWotBindingChannel</c> against a
    /// live in-process OPC UA reference server: invalid / malformed NodeId resolution
    /// returning <c>BadNodeIdInvalid</c>, null-callback argument guards, null-inputs
    /// mapping, non-Good DataValue preservation, extra event fields in
    /// <c>BuildEventFilter</c>, and <c>ServiceResultException</c> propagation from
    /// failed subscription creation.
    /// </summary>
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Verifies that explicit security checks the established live session.
        /// </summary>
        /// <param name="requiredToken">The required token used by this test case.</param>
        /// <param name="accepted">The accepted flag for this test case.</param>
        [TestCase("Anonymous", true)]
        [TestCase("UserName", false)]
        public async Task ExplicitSecurityChecksTheEstablishedLiveSession(string requiredToken, bool accepted)
        {
            var registry = new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    ConstrainedSessionFactory = (_, _) => new ValueTask<ISession>(m_session),
                    DisposeSession = false
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
            string href = new UriBuilder("opc.tcp", "localhost", m_serverFixture.Port).Uri.AbsoluteUri;
            string document = $$"""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "title": "Explicit live session contract",
                  "securityDefinitions": {
                    "channel": { "scheme": "uav:channelsec", "uav:securityMode": "None", "uav:securityPolicy": "None" },
                    "identity": { "scheme": "uav:authentication", "uav:userIdentityToken": "{{requiredToken}}" },
                    "combined": { "scheme": "combo", "allOf": ["channel", "identity"] }
                  },
                  "security": "combined",
                  "properties": { "time": {
                    "type": "string",
                    "forms": [{ "href": "{{href}}?id=i%3D2258", "op": "readproperty" }]
                  }
                  }
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "live-security", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            WotCompiledForm form = plan.CompiledForms.Single();

            if (accepted)
            {
                await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);
                WotReadResult value = await channel.ReadAsync().ConfigureAwait(false);
                Assert.That(value.Status, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.Value.WrappedValue.TryGetValue(out DateTimeUtc time), Is.True);
                Assert.That(time, Is.GreaterThan(DateTimeUtc.MinValue));
            }
            else
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await registry.OpenChannelAsync(form).ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
            }
            Assert.That(m_session.Connected, Is.True);
        }

        /// <summary>
        /// Verifies that indexed property operations change only requested upstream slice.
        /// </summary>
        [Test]
        public async Task IndexedPropertyOperationsChangeOnlyRequestedUpstreamSlice()
        {
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Arrays_Int32",
                """{ "type": "array", "items": { "type": "integer" } }""");
            WotCompiledForm write = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.WriteProperty);
            WotCompiledForm read = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.ReadProperty);
            await using IWotBindingChannel writeChannel = await m_registry.OpenChannelAsync(write)
                .ConfigureAwait(false);
            await using IWotBindingChannel readChannel = await m_registry.OpenChannelAsync(read)
                .ConfigureAwait(false);
            ArrayOf<int> initial = [1, 2, 3];
            WotWriteResult initialized = await writeChannel.WriteAsync(new DataValue(new Variant(initial)))
                .ConfigureAwait(false);
            Assert.That(initialized.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(writeChannel, Is.InstanceOf<IWotPropertyBindingChannel>());
            Assert.That(readChannel, Is.InstanceOf<IWotPropertyBindingChannel>());

            var writer = (IWotPropertyBindingChannel)writeChannel;
            var reader = (IWotPropertyBindingChannel)readChannel;
            ServiceMessageContext context = CreatePropertyContext();
            ArrayOf<int> replacement = [9];

            WotWriteResult written = await writer.WriteAsync(new WotWriteRequest(
                new DataValue(new Variant(replacement)), context, NumericRange.Parse("1"))).ConfigureAwait(false);

            Assert.That(written.Status, Is.EqualTo(StatusCodes.Good));
            WotReadResult whole = await readChannel.ReadAsync().ConfigureAwait(false);
            Assert.That(whole.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(whole.Value.WrappedValue.TryGetValue(out ArrayOf<int> actual), Is.True);
            Assert.That(actual.Count, Is.EqualTo(3));
            Assert.That(actual[0], Is.EqualTo(1));
            Assert.That(actual[1], Is.EqualTo(9));
            Assert.That(actual[2], Is.EqualTo(3));

            WotReadResult slice = await reader.ReadAsync(
                new WotReadRequest(context, NumericRange.Parse("1"))).ConfigureAwait(false);
            Assert.That(slice.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(slice.Value.WrappedValue.TryGetValue(out ArrayOf<int> sliced), Is.True);
            Assert.That(sliced.Count, Is.EqualTo(1));
            Assert.That(sliced[0], Is.EqualTo(9));
        }

        /// <summary>
        /// Verifies that property read retains source namespace context.
        /// </summary>
        /// <param name="qualifiedName">The qualified-name flag for this test case.</param>
        [TestCase(false, WotBindingProcessingMode.Current)]
        [TestCase(true, WotBindingProcessingMode.Current)]
        [TestCase(false, WotBindingProcessingMode.PublishedOneZero)]
        [TestCase(true, WotBindingProcessingMode.PublishedOneZero)]
        public async Task PropertyReadRetainsSourceNamespaceContext(
            bool qualifiedName, WotBindingProcessingMode processingMode)
        {
            string nodeName = qualifiedName ? "Scalar_Static_QualifiedName" : "Scalar_Static_NodeId";
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=" + nodeName,
                """{ "type": "string" }""", processingMode);
            WotCompiledForm write = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.WriteProperty);
            WotCompiledForm read = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.ReadProperty);
            await using IWotBindingChannel writer = await m_registry.OpenChannelAsync(write).ConfigureAwait(false);
            await using IWotBindingChannel reader = await m_registry.OpenChannelAsync(read).ConfigureAwait(false);
            ushort sourceIndex = checked((ushort)m_session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            Variant sourceValue = qualifiedName
                ? new Variant(new QualifiedName("Sensor", sourceIndex))
                : new Variant(new NodeId("Sensor", sourceIndex));
            WotWriteResult initialized = await writer.WriteAsync(new DataValue(sourceValue)).ConfigureAwait(false);
            Assert.That(initialized.Status, Is.EqualTo(StatusCodes.Good));

            WotReadResult result = await reader.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.Context, Is.Not.Null);
            Assert.That(result.Context!.NamespaceUris.GetString(sourceIndex), Is.EqualTo(ReferenceServerNamespace));
            Assert.That(result.Value.WrappedValue, Is.EqualTo(sourceValue));
            Assert.That(result.Context.NamespaceUris, Is.Not.SameAs(m_session.NamespaceUris));
        }

        /// <summary>
        /// Verifies that property observation retains source namespace context.
        /// </summary>
        /// <param name="qualifiedName">The qualified-name flag for this test case.</param>
        [TestCase(false, WotBindingProcessingMode.Current)]
        [TestCase(true, WotBindingProcessingMode.Current)]
        [TestCase(false, WotBindingProcessingMode.PublishedOneZero)]
        [TestCase(true, WotBindingProcessingMode.PublishedOneZero)]
        public async Task PropertyObservationRetainsSourceNamespaceContext(
            bool qualifiedName, WotBindingProcessingMode processingMode)
        {
            string nodeName = qualifiedName ? "Scalar_Static_QualifiedName" : "Scalar_Static_NodeId";
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=" + nodeName,
                """{ "type": "string" }""", processingMode);
            WotCompiledForm write = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.WriteProperty);
            WotCompiledForm observe = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            await using IWotBindingChannel writer = await m_registry.OpenChannelAsync(write).ConfigureAwait(false);
            await using IWotBindingChannel observer = await m_registry.OpenChannelAsync(observe).ConfigureAwait(false);
            ushort sourceIndex = checked((ushort)m_session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            Variant sourceValue = qualifiedName
                ? new Variant(new QualifiedName("ObservedSensor", sourceIndex))
                : new Variant(new NodeId("ObservedSensor", sourceIndex));
            WotWriteResult initialized = await writer.WriteAsync(new DataValue(sourceValue)).ConfigureAwait(false);
            Assert.That(initialized.Status, Is.EqualTo(StatusCodes.Good));
            var received = new TaskCompletionSource<WotNotification>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            await using IWotSubscription subscription = await observer.ObserveAsync(
                notification => received.TrySetResult(notification)).ConfigureAwait(false);
            WotNotification result = await received.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            Assert.That(result.Value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.Value.WrappedValue, Is.EqualTo(sourceValue));
            Assert.That(result.Context, Is.Not.Null);
            Assert.That(result.Context!.NamespaceUris.GetString(sourceIndex), Is.EqualTo(ReferenceServerNamespace));
            Assert.That(result.Context.NamespaceUris, Is.Not.SameAs(m_session.NamespaceUris));
            Assert.That(result.NamespaceUris[sourceIndex], Is.EqualTo(ReferenceServerNamespace));
        }

        /// <summary>
        /// Verifies notification fidelity and recovery on the same server-created monitored item.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-017")]
        public Task ObservePreservesDataValuesAndRecoversOnTheSameMonitoredItemAsync()
        {
            return WithAuthenticatedPercentPeerAsync(ExerciseLiveBadObserveAsync);
        }

        private async Task ExerciseLiveBadObserveAsync(ISession secure)
        {
            const string nodeName = "Scalar_Static_Int32";
            ushort sourceIndex = checked((ushort)secure.NamespaceUris.GetIndex(ReferenceServerNamespace));
            var nodeId = new NodeId(nodeName, sourceIndex);
            WotCompiledForm form = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=" + nodeName, """{ "type": "number" }""")
                .CompiledForms.Single(candidate => candidate.Operation == WoTBindingCapabilityEnum.ObserveProperty);
            DataValue original = await secure.ReadValueAsync(nodeId).ConfigureAwait(false);
            var sourceTime = new DateTimeUtc(2026, 6, 1, 12, 0, 0);
            var serverTime = new DateTimeUtc(2026, 6, 1, 12, 0, 1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var delivered = Channel.CreateUnbounded<DataValue>();

            try
            {
                await WriteSourceAsync(new DataValue(Variant.From(731), StatusCodes.Good, sourceTime), timeout.Token)
                    .ConfigureAwait(false);
                await using IWotBindingChannel channel = await OpenMonitoringChannelAsync(
                    form, defaultSamplingInterval: 100, sourceSession: secure).ConfigureAwait(false);
                await using IWotSubscription observation = await channel.ObserveAsync(
                    notification => delivered.Writer.TryWrite(notification.Value), timeout.Token).ConfigureAwait(false);
                DataValue first = await delivered.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(first.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(first.WrappedValue, Is.EqualTo(Variant.From(731)));
                Assert.That(first.SourceTimestamp, Is.EqualTo(sourceTime));

                Subscription subscription = secure.Subscriptions.Single(s => s.DisplayName == "wot-value");
                MonitoredItem item = subscription.MonitoredItems.Single();
                uint itemId = item.Status.Id;
                uint subscriptionId = subscription.Id;
                Assert.That(itemId, Is.Not.Zero);
                Assert.That(subscriptionId, Is.Not.Zero);

                // The server can add timestamps. Supply exact decoded frames to check presence and precision.
                DeliverDecoded(new DataValue(Variant.From(732), StatusCodes.UncertainLastUsableValue));
                DataValue uncertain = await delivered.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(uncertain.StatusCode.Code, Is.EqualTo(StatusCodes.UncertainLastUsableValue.Code));
                Assert.That(uncertain.WrappedValue, Is.EqualTo(Variant.From(732)));
                Assert.That(uncertain.SourceTimestamp, Is.EqualTo(DateTimeUtc.MinValue));
                Assert.That(uncertain.ServerTimestamp, Is.EqualTo(DateTimeUtc.MinValue));
                Assert.That(uncertain.SourcePicoseconds, Is.Zero);
                Assert.That(uncertain.ServerPicoseconds, Is.Zero);

                DeliverDecoded(new DataValue(Variant.From(733), StatusCodes.BadOutOfRange, sourceTime, serverTime)
                    .WithSourcePicoseconds(1234)
                    .WithServerPicoseconds(5678));
                DataValue bad = await delivered.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(bad.StatusCode.Code, Is.EqualTo(StatusCodes.BadOutOfRange.Code));
                Assert.That(bad.WrappedValue.IsNull, Is.True);
                Assert.That(bad.SourceTimestamp, Is.EqualTo(sourceTime));
                Assert.That(bad.ServerTimestamp, Is.EqualTo(serverTime));
                Assert.That(bad.SourcePicoseconds, Is.EqualTo((ushort)1234));
                Assert.That(bad.ServerPicoseconds, Is.EqualTo((ushort)5678));

                await WriteSourceAsync(
                    new DataValue(Variant.From(734), StatusCodes.BadSensorFailure, sourceTime), timeout.Token)
                    .ConfigureAwait(false);
                DataValue nativeBad = await delivered.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(nativeBad.StatusCode.Code, Is.EqualTo(StatusCodes.BadSensorFailure.Code));
                Assert.That(nativeBad.WrappedValue.IsNull, Is.True);
                AssertOriginalItem();

                await WriteSourceAsync(new DataValue(Variant.From(735)), timeout.Token).ConfigureAwait(false);
                DataValue recovered = await delivered.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(recovered.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(recovered.WrappedValue, Is.EqualTo(Variant.From(735)));
                AssertOriginalItem();

                void DeliverDecoded(DataValue value)
                {
                    item.SaveValueInCache(new MonitoredItemNotification
                    {
                        ClientHandle = item.ClientHandle,
                        Value = value
                    });
                }

                void AssertOriginalItem()
                {
                    Assert.That(secure.Subscriptions.Single(s => s.DisplayName == "wot-value"),
                        Is.SameAs(subscription));
                    Assert.That(subscription.Id, Is.EqualTo(subscriptionId));
                    Assert.That(subscription.MonitoredItems.Single(), Is.SameAs(item));
                    Assert.That(item.Status.Id, Is.EqualTo(itemId));
                    Assert.That(item.Status.MonitoringMode, Is.EqualTo(MonitoringMode.Reporting));
                }
            }
            finally
            {
                await WriteSourceAsync(original.WithServerTimestamp(DateTimeUtc.MinValue).WithServerPicoseconds(0))
                    .ConfigureAwait(false);
            }

            async Task WriteSourceAsync(DataValue value, CancellationToken cancellationToken = default)
            {
                WriteResponse response = await secure.WriteAsync(
                    null, [new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = value }],
                    cancellationToken).ConfigureAwait(false);
                Assert.That(response.Results, Has.Count.EqualTo(1));
                Assert.That(response.Results[0].Code, Is.EqualTo(StatusCodes.Good.Code));
            }
        }

        /// <summary>
        /// Verifies that property write translates caller namespace before writing.
        /// </summary>
        /// <param name="qualifiedName">The qualified-name flag for this test case.</param>
        [TestCase(false, WotBindingProcessingMode.Current)]
        [TestCase(true, WotBindingProcessingMode.Current)]
        [TestCase(false, WotBindingProcessingMode.PublishedOneZero)]
        [TestCase(true, WotBindingProcessingMode.PublishedOneZero)]
        public async Task PropertyWriteTranslatesCallerNamespaceBeforeWriting(
            bool qualifiedName, WotBindingProcessingMode processingMode)
        {
            string nodeName = qualifiedName ? "Scalar_Static_QualifiedName" : "Scalar_Static_NodeId";
            WotBindingPlan plan = CreatePropertyPlan(
                "nsu=" + ReferenceServerNamespace + ";s=" + nodeName,
                """{ "type": "string" }""", processingMode);
            WotCompiledForm write = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.WriteProperty);
            WotCompiledForm read = plan.CompiledForms.Single(
                form => form.Operation == WoTBindingCapabilityEnum.ReadProperty);
            await using IWotBindingChannel writeChannel = await m_registry.OpenChannelAsync(write)
                .ConfigureAwait(false);
            await using IWotBindingChannel reader = await m_registry.OpenChannelAsync(read).ConfigureAwait(false);
            Assert.That(writeChannel, Is.InstanceOf<IWotPropertyBindingChannel>());
            var writer = (IWotPropertyBindingChannel)writeChannel;
            ushort sourceIndex = checked((ushort)m_session.NamespaceUris.GetIndex(ReferenceServerNamespace));
            int namespaceCount = m_session.NamespaceUris.Count;
            ServiceMessageContext caller = CreatePropertyContext();
            caller.NamespaceUris = new NamespaceTable();
            for (int i = 0; i <= sourceIndex; i++)
            {
                caller.NamespaceUris.Append("urn:aggregate-only:" + i.ToString(CultureInfo.InvariantCulture));
            }
            ushort callerIndex = caller.NamespaceUris.GetIndexOrAppend(ReferenceServerNamespace);
            Variant callerValue = qualifiedName
                ? new Variant(new QualifiedName("Sensor", callerIndex))
                : new Variant(new NodeId("Sensor", callerIndex));

            WotWriteResult written = await writer.WriteAsync(
                new WotWriteRequest(new DataValue(callerValue), caller)).ConfigureAwait(false);

            Assert.That(written.Status, Is.EqualTo(StatusCodes.Good));
            WotReadResult result = await reader.ReadAsync().ConfigureAwait(false);
            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good));
            if (qualifiedName)
            {
                Assert.That(result.Value.WrappedValue.TryGetValue(out QualifiedName name), Is.True);
                Assert.That(name, Is.EqualTo(new QualifiedName("Sensor", sourceIndex)));
            }
            else
            {
                Assert.That(result.Value.WrappedValue.TryGetValue(out NodeId node), Is.True);
                Assert.That(node, Is.EqualTo(new NodeId("Sensor", sourceIndex)));
            }
            Assert.That(m_session.NamespaceUris.Count, Is.EqualTo(namespaceCount));
        }

        private ServiceMessageContext CreatePropertyContext()
        {
            return new ServiceMessageContext(NUnitTelemetryContext.Create(), m_session.Factory)
            {
                NamespaceUris = new NamespaceTable(m_session.NamespaceUris),
                ServerUris = new StringTable(m_session.ServerUris)
            };
        }

        private WotBindingPlan CreatePropertyPlan(
            string nodeId,
            [StringSyntax(StringSyntaxAttribute.Json)] string schema,
            WotBindingProcessingMode processingMode = WotBindingProcessingMode.Current,
            bool expectErrors = false,
            string? bindingRevision = null,
            bool readOnly = false)
        {
            string href = new UriBuilder("opc.tcp", "localhost", m_serverFixture.Port).Uri.AbsoluteUri;
            string revision = bindingRevision is null
                ? string.Empty
                : "\"uav:bindingVersion\": " +
                    System.Text.Json.Nodes.JsonValue.Create(bindingRevision)!.ToJsonString() +
                    ",";
            string operations = readOnly
                ? "\"readproperty\""
                : """[ "readproperty", "writeproperty", "observeproperty" ]""";
            string document = $$"""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "title": "Native property operations",
                  "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
                  "security": [ "nosec_sc" ],
                  {{revision}}
                  "properties": {
                    "value": {
                      {{schema.Trim()[1..^1]}},
                      "forms": [
                        { "href": "{{href}}?id={{Uri.EscapeDataString(nodeId)}}",
                          "op": {{operations}} }
                      ]
                    }
                  }
                }
                """;
            WotBindingPlan plan = m_registry.Prepare(WotBindingPlanRequest.FromDocument(
                "native-property",
                WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document),
                selection: new WotBindingSelectionContext([], [], processingMode)));
            if (!expectErrors)
            {
                Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            }
            return plan;
        }
    }
}
