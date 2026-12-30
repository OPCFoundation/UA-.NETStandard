// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Server.Materialization;
using WotAffordanceKind = Opc.Ua.WotCon.Bindings.WotAffordanceKind;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Contains tests for what the data of a device may take from the tables that all
    /// components of the server share.
    /// </summary>
    [TestFixture]
    public sealed class WotDeviceDataLimitTests
    {
        /// <summary>
        /// Verifies that a value that was read does not register the namespaces it names, and
        /// that it is reported as a bad value.
        /// </summary>
        [Test]
        public async Task ReadValueDoesNotRegisterNamespacesAsync()
        {
            var h = new WotProjectionBindingRuntimeTestHarness();
            int before = h.Builder.Context.NamespaceUris.Count;
            ServiceMessageContext source = CreateSource(out Variant value);
            WotCompiledForm form = WotProjectionBindingRuntimeTestHarness.Form(
                WoTBindingCapabilityEnum.ReadProperty,
                new WotTargetMappingDescriptor(targetNodeId: h.ScalarNodeIdText));
            h.ChannelFactory.SetChannel(form, new FakeWotBindingChannel(form)
            {
                OnRead = _ => new ValueTask<WotReadResult>(
                    new WotReadResult(StatusCodes.Good, new DataValue(value)).WithContext(source))
            });
            await using IAsyncDisposable? runtime = await new WotProjectionBindingRuntimeFactory(h.ChannelFactory)
                .CreateAsync(h.Builder, [WotProjectionBindingRuntimeTestHarness.Plan(form)]).ConfigureAwait(false);

            (ServiceResult result, DataValue read) = await h.ScalarVar.ReadAttributeAsync(
                h.Builder.Context, Attributes.Value, default, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(h.Builder.Context.NamespaceUris.Count, Is.EqualTo(before));
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                Assert.That(read.WrappedValue.IsNull, Is.True);
            }
        }

        /// <summary>
        /// Verifies that a value can use the namespaces that the form of its Thing Description names.
        /// </summary>
        /// <param name="place">The part of the form that names the namespace.</param>
        [TestCase("target")]
        [TestCase("owner")]
        [TestCase("ownerCandidates")]
        [TestCase("pathTargetName")]
        [TestCase("pathReferenceName")]
        public async Task ReadValueUsesNamespaceOfFormAsync(string place)
        {
            const string declared = "nsu=urn:device:0;s=Variable";
            var h = new WotProjectionBindingRuntimeTestHarness();
            int before = h.Builder.Context.NamespaceUris.Count;
            ServiceMessageContext source = CreateSource(out Variant value);
            Assert.That(value.TryGetValue(out ArrayOf<NodeId> nodes), Is.True);
            var form = new WotCompiledForm(
                new WotBindingIdentity("test", "1.0", "urn:test"),
                WotAffordanceKind.Property, "scalar", "/properties/scalar/forms/0",
                WoTBindingCapabilityEnum.ReadProperty, "readproperty",
                new WotEndpointDescriptor("test", null, -1, "test://source"),
                CreateAddressing(place, declared),
                new WotOperationDescriptor(WoTBindingCapabilityEnum.ReadProperty, "readproperty", "Read"),
                new WotPayloadDescriptor("application/json", "json"), [], true,
                new WotTargetMappingDescriptor(targetNodeId: h.ScalarNodeIdText), null, null);
            h.ChannelFactory.SetChannel(form, new FakeWotBindingChannel(form)
            {
                OnRead = _ => new ValueTask<WotReadResult>(
                    new WotReadResult(StatusCodes.Good, new DataValue(new Variant(nodes[0]))).WithContext(source))
            });
            await using IAsyncDisposable? runtime = await new WotProjectionBindingRuntimeFactory(h.ChannelFactory)
                .CreateAsync(h.Builder, [WotProjectionBindingRuntimeTestHarness.Plan(form)]).ConfigureAwait(false);

            (ServiceResult result, DataValue read) = await h.ScalarVar.ReadAttributeAsync(
                h.Builder.Context, Attributes.Value, default, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(read.WrappedValue.TryGetValue(out NodeId node), Is.True);
                Assert.That(NodeId.ToExpandedNodeId(node, h.Builder.Context.NamespaceUris),
                    Is.EqualTo(new ExpandedNodeId("Node", "urn:device:0")));
                Assert.That(h.Builder.Context.NamespaceUris.Count, Is.EqualTo(before + 1));
            }
        }

        /// <summary>
        /// Verifies that a list of owners that cannot be read does not prevent the activation.
        /// </summary>
        /// <param name="candidates">The list of owners.</param>
        [TestCase("[")]
        [TestCase("{}")]
        [TestCase("[1,null]")]
        public async Task InvalidOwnerCandidatesDoNotPreventActivationAsync(string candidates)
        {
            var h = new WotProjectionBindingRuntimeTestHarness();
            int before = h.Builder.Context.NamespaceUris.Count;
            var form = new WotCompiledForm(
                new WotBindingIdentity("test", "1.0", "urn:test"),
                WotAffordanceKind.Property, "scalar", "/properties/scalar/forms/0",
                WoTBindingCapabilityEnum.ReadProperty, "readproperty",
                new WotEndpointDescriptor("test", null, -1, "test://source"),
                new WotAddressingDescriptor(string.Empty,
                    ImmutableDictionary<string, string>.Empty.Add("componentOfCandidates", candidates)),
                new WotOperationDescriptor(WoTBindingCapabilityEnum.ReadProperty, "readproperty", "Read"),
                new WotPayloadDescriptor("application/json", "json"), [], true,
                new WotTargetMappingDescriptor(targetNodeId: h.ScalarNodeIdText), null, null);
            h.ChannelFactory.SetChannel(form, new FakeWotBindingChannel(form));

            await using IAsyncDisposable? runtime = await new WotProjectionBindingRuntimeFactory(h.ChannelFactory)
                .CreateAsync(h.Builder, [WotProjectionBindingRuntimeTestHarness.Plan(form)]).ConfigureAwait(false);

            Assert.That(runtime, Is.Not.Null);
            Assert.That(h.Builder.Context.NamespaceUris.Count, Is.EqualTo(before));
        }

        /// <summary>
        /// Verifies that a client that selects a range of a field still gets the status of the field.
        /// </summary>
        [Test]
        public void IndexRangeKeepsTheStatusOfABadField()
        {
            ISystemContext context = new WotProjectionBindingRuntimeTestHarness().Builder.Context;
            ArrayOf<QualifiedName> path = [new QualifiedName("Nodes", 1)];
            var projected = new WotProjectedEventState();
            projected.AddField(path, new DataValue(Variant.Null, StatusCodes.BadNodeIdInvalid));
            var filter = new FilterContext(context.NamespaceUris, context.TypeTable, context.Telemetry);

            Variant value = projected.GetAttributeValue(
                filter, NodeId.Null, path, Attributes.Value, NumericRange.Parse("0:1"));

            Assert.That(value.TryGetValue(out StatusCode status), Is.True);
            Assert.That(status, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        /// <summary>
        /// Verifies that a field of a structured property does not register the namespaces it names.
        /// </summary>
        [Test]
        public async Task StructuredReadDoesNotRegisterNamespacesAsync()
        {
            var h = new WotProjectionBindingRuntimeTestHarness();
            int before = h.Builder.Context.NamespaceUris.Count;
            ServiceMessageContext source = CreateSource(out _);
            WotCompiledForm form = WotProjectionBindingRuntimeTestHarness.Form(
                WoTBindingCapabilityEnum.ReadProperty,
                new WotTargetMappingDescriptor(targetTypeNodeId: h.StructTypeNodeIdText, fieldPath: "Target"));
            h.ChannelFactory.SetChannel(form, new FakeWotBindingChannel(form)
            {
                OnRead = _ => new ValueTask<WotReadResult>(new WotReadResult(
                    StatusCodes.Good, new DataValue(new Variant(new NodeId("Node", 3)))).WithContext(source))
            });
            await using IAsyncDisposable? runtime = await new WotProjectionBindingRuntimeFactory(h.ChannelFactory)
                .CreateAsync(h.Builder, [WotProjectionBindingRuntimeTestHarness.Plan(form)]).ConfigureAwait(false);

            (ServiceResult result, DataValue read) = await h.StructVar.ReadAttributeAsync(
                h.Builder.Context, Attributes.Value, default, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(h.Builder.Context.NamespaceUris.Count, Is.EqualTo(before));
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                Assert.That(read.WrappedValue.IsNull, Is.True);
            }
        }

        /// <summary>
        /// Verifies that the outputs of an action do not register the namespaces they name.
        /// </summary>
        [Test]
        public async Task ActionOutputDoesNotRegisterNamespacesAsync()
        {
            var h = new WotProjectionBindingRuntimeTestHarness();
            int before = h.Builder.Context.NamespaceUris.Count;
            ServiceMessageContext source = CreateSource(out Variant value);
            MethodState method = h.AddMethod("GetNodes", [],
            [
                new Argument { Name = "Nodes", DataType = Ua.DataTypeIds.NodeId, ValueRank = ValueRanks.OneDimension }
            ]);
            WotCompiledForm form = WotProjectedMethodRuntimeTests.ActionForm("getNodes");
            h.ChannelFactory.SetChannel(form, new FakeWotBindingChannel(form)
            {
                OnInvoke = (_, _) => new ValueTask<WotInvokeResult>(
                    new WotInvokeResult(StatusCodes.Good, [new DataValue(value)]).WithContext(source))
            });
            WotBindingPlan plan = WotProjectionBindingRuntimeTestHarness.Plan(form).WithProjectedAffordances(
            [
                new WotProjectedAffordance(WotAffordanceKind.Action, form.AffordanceName,
                    "/actions/" + form.AffordanceName, method.NodeId.ToString(), h.Root.NodeId.ToString())
            ]);
            await using IAsyncDisposable? runtime = await new WotProjectionBindingRuntimeFactory(h.ChannelFactory)
                .CreateAsync(h.Builder, [plan]).ConfigureAwait(false);
            var outputs = new List<Variant>();

            ServiceResult result = await method.CallAsync(
                h.Builder.Context, h.Root.NodeId, [], [], outputs).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(h.Builder.Context.NamespaceUris.Count, Is.EqualTo(before));
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                Assert.That(outputs, Is.Empty);
            }
        }

        /// <summary>
        /// Verifies that an observed value does not register the namespaces or servers it names.
        /// </summary>
        /// <param name="server">Whether the value names an unknown server instead of a namespace.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void ObservedValueDoesNotRegisterUris(bool server)
        {
            var h = new WotProjectionBindingRuntimeTestHarness();
            ((SystemContext)h.Builder.Context).ServerUris = new StringTable();
            int namespaces = h.Builder.Context.NamespaceUris.Count;
            int servers = h.Builder.Context.ServerUris.Count;
            ServiceMessageContext source = CreateSource(out Variant value);
            if (server)
            {
                source.ServerUris = new StringTable(["urn:device", "urn:device:other"]);
                value = new Variant(new ExpandedNodeId("Node", 0, null, 1));
            }
            WotNotification notification = new WotNotification(new DataValue(value)).WithContext(source);

            DataValue observed = WotObservedPropertySource.TranslateNotification(notification, h.Builder.Context);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(observed.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                Assert.That(h.Builder.Context.NamespaceUris.Count, Is.EqualTo(namespaces));
                Assert.That(h.Builder.Context.ServerUris.Count, Is.EqualTo(servers));
            }
        }

        /// <summary>
        /// Verifies that an event does not register the namespaces its fields name, and that it is
        /// still delivered.
        /// </summary>
        [Test]
        public async Task EventFieldDoesNotRegisterNamespacesAsync()
        {
            await using var h = new EventHarness(new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: 8);
            int before = h.Context.NamespaceUris.Count;

            BaseEventState? projected = await h.Bindings[0].ProjectAsync(
                h.CreateNotification(1, new Variant(new NodeId("Source", 1)), "urn:device:unknown"),
                CancellationToken.None).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(h.Context.NamespaceUris.Count, Is.EqualTo(before));
                Assert.That(h.Bindings[0].IsFaulted, Is.False);
                Assert.That(projected, Is.Not.Null);
                Assert.That(projected!.SourceNode!.Value, Is.EqualTo(h.Bindings[0].Notifier.NodeId));
                Assert.That(projected.Message!.Value.Text, Is.EqualTo("Device event"));
            }
        }

        /// <summary>
        /// Verifies that a replay is recognized after the server learned the namespace that a field
        /// names, and that an event with another value is still rejected.
        /// </summary>
        /// <param name="registered">Whether the server knows the namespace meanwhile.</param>
        /// <param name="moved">Whether the source uses another index for the namespace meanwhile.</param>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task ReplayIsRecognizedAfterTheNamespaceBecameKnownAsync(bool registered, bool moved)
        {
            await using var h = new EventHarness(new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: 8);
            WotProjectedEventBinding binding = h.Bindings[0];
            Assert.That(await binding.ProjectAsync(
                h.CreateNotification(1, new Variant(new NodeId("Source", 1)), "urn:device:unknown"),
                CancellationToken.None).ConfigureAwait(false), Is.Not.Null);
            if (registered)
            {
                h.Context.NamespaceUris.GetIndexOrAppend("urn:device:unknown");
                h.Context.NamespaceUris.GetIndexOrAppend("urn:device:other");
            }

            BaseEventState? replay = await binding.ProjectAsync(
                moved
                    ? h.CreateNotification(1, new Variant(new NodeId("Source", 2)),
                        "urn:device:other", "urn:device:unknown")
                    : h.CreateNotification(1, new Variant(new NodeId("Source", 1)), "urn:device:unknown"),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(replay, Is.Null);
            Assert.That(binding.IsFaulted, Is.False);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await binding.ProjectAsync(
                    h.CreateNotification(1, new Variant(new NodeId("Source", 1)), "urn:device:other"),
                    CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        /// <summary>
        /// Verifies that a replay is recognized when a field names a server the local server does not
        /// know, although the tables of the source changed meanwhile.
        /// </summary>
        /// <param name="absolute">Whether the field names its namespace by its URI.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReplayWithUnknownServerIsRecognizedAsync(bool absolute)
        {
            await using var h = new EventHarness(new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: 8);
            Assert.That(await ProjectAsync(["urn:device:known"], absolute).ConfigureAwait(false), Is.Not.Null);

            BaseEventState? replay = await ProjectAsync(
                ["urn:device:known", "urn:device:unused"], absolute).ConfigureAwait(false);
            BaseEventState? otherForm = await ProjectAsync(["urn:device:known"], !absolute).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(replay, Is.Null);
                Assert.That(otherForm, Is.Null);
                Assert.That(h.Bindings[0].IsFaulted, Is.False);
            }

            ValueTask<BaseEventState?> ProjectAsync(string[] namespaces, bool uri)
            {
                ServiceMessageContext source = CreateContext(namespaces);
                source.ServerUris = new StringTable(["urn:device", "urn:device:remote"]);
                var node = new Variant(uri
                    ? new ExpandedNodeId("Node", 0, "urn:device:known", 1) : new ExpandedNodeId("Node", 1, null, 1));
                return h.Bindings[0].ProjectAsync(
                    h.CreateNotification(1, node).WithContext(source), CancellationToken.None);
            }
        }

        /// <summary>
        /// Verifies that a replay is recognized if it names the OPC UA namespace by its URI instead
        /// of index 0 or the other way round, and that another value is still rejected.
        /// </summary>
        [Test]
        public async Task ReplayWithOtherFormOfNamespaceZeroIsRecognizedAsync(
            [Values] bool absolute, [Values("Scalar", "Array", "Variants", "DataValue")] string shape)
        {
            await using var h = new EventHarness(new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: 8);
            Assert.That(await ProjectAsync(absolute, "Node").ConfigureAwait(false), Is.Not.Null);

            BaseEventState? replay = await ProjectAsync(!absolute, "Node").ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(replay, Is.Null);
                Assert.That(h.Bindings[0].IsFaulted, Is.False);
            }
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ProjectAsync(!absolute, "Other").ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));

            ValueTask<BaseEventState?> ProjectAsync(bool uri, string name)
            {
                ServiceMessageContext source = CreateContext(["urn:device:known"]);
                source.ServerUris = new StringTable(["urn:device", "urn:device:remote"]);
                var id = new ExpandedNodeId(name, 0, uri ? Ua.Namespaces.OpcUa : null, 1);
                ArrayOf<ExpandedNodeId> ids = [id];
                ArrayOf<Variant> variants = [new Variant(id), new Variant("nsu=" + Ua.Namespaces.OpcUa + ";s=Text")];
                Variant value = shape switch
                {
                    "Array" => new Variant(ids),
                    "Variants" => new Variant(variants),
                    "DataValue" => new Variant(new DataValue(new Variant(id))),
                    _ => new Variant(id)
                };
                return h.Bindings[0].ProjectAsync(
                    h.CreateNotification(1, value).WithContext(source), CancellationToken.None);
            }
        }

        /// <summary>
        /// Verifies that a reused EventId is rejected if the new value only contains the text of the
        /// old one, and the source no longer has the namespace of the old one.
        /// </summary>
        [Test]
        public async Task ReplayWithTextOfRemovedNamespaceIsRejectedAsync(
            [Values("NodeId", "ExpandedNodeId", "QualifiedName", "Array")] string type)
        {
            await using var h = new EventHarness(new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: 8);
            Assert.That(await ProjectAsync(["urn:old"], "Node", 1).ConfigureAwait(false), Is.Not.Null);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await ProjectAsync(
                    ["urn:new"], type == "QualifiedName" ? "nsu=urn:old;Node" : "nsu=urn:old;s=Node", 0)
                    .ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));

            ValueTask<BaseEventState?> ProjectAsync(string[] namespaces, string name, ushort index)
            {
                ServiceMessageContext source = CreateContext(namespaces);
                source.ServerUris = new StringTable(["urn:device", "urn:device:remote"]);
                ArrayOf<NodeId> ids = [new NodeId(name, index)];
                Variant value = type switch
                {
                    "ExpandedNodeId" => new Variant(new ExpandedNodeId(name, index, null, 1)),
                    "QualifiedName" => new Variant(new QualifiedName(name, index)),
                    "Array" => new Variant(ids),
                    _ => new Variant(new NodeId(name, index))
                };
                return h.Bindings[0].ProjectAsync(
                    h.CreateNotification(1, value).WithContext(source), CancellationToken.None);
            }
        }

        /// <summary>
        /// Verifies that the events of a source with many namespaces keep only those they use, also
        /// when other namespaces of the source change with every event.
        /// </summary>
        [Test]
        [NonParallelizable]
        public async Task RetainedEventsKeepOnlyTheNamespacesTheyUseAsync()
        {
            const int count = 200;
            const long limit = 8_000_000;
            string[] namespaces = CreateNamespaces();
            // The heap is shared with the rest of the process, which can allocate during a round.
            // With a copy of the tables for each event every round is above 16 MB.
            long retained = long.MaxValue;
            for (int round = 0; round < 3 && retained >= limit; round++)
            {
                retained = await MeasureAsync().ConfigureAwait(false);
                TestContext.Out.WriteLine("Retained {0} bytes.", retained);
            }

            Assert.That(retained, Is.LessThan(limit));

            async Task<long> MeasureAsync()
            {
                await using var h = new EventHarness(
                    new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: count);
                long before = GC.GetTotalMemory(forceFullCollection: true);
                for (int i = 0; i < count; i++)
                {
                    string[] changed = [.. namespaces];
                    changed[^1] = "urn:device:changed:" + i;
                    await h.Bindings[0].ProjectAsync(
                        h.CreateNotification(i, new Variant(new NodeId("Source", 1)), changed),
                        CancellationToken.None).ConfigureAwait(false);
                }
                return GC.GetTotalMemory(forceFullCollection: true) - before;
            }
        }

        /// <summary>
        /// Verifies that an event does not copy the namespaces of its source.
        /// </summary>
        [Test]
        public async Task EventsDoNotCopyTheNamespacesOfTheirSourceAsync()
        {
            const int count = 50;
            await using var h = new EventHarness(new EventIdentityAdmissionOptions(), declarations: 1, maxRoutes: count);
            ServiceMessageContext source = CreateContext(CreateNamespaces());
            var notifications = new List<WotNotification>();
            for (int i = 0; i < count; i++)
            {
                notifications.Add(
                    h.CreateNotification(i, new Variant(new NodeId("Source", 1))).WithContext(source));
            }
            int thread = Environment.CurrentManagedThreadId;
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (WotNotification notification in notifications)
            {
                await h.Bindings[0].ProjectAsync(notification, CancellationToken.None).ConfigureAwait(false);
            }

            long perEvent = (GC.GetAllocatedBytesForCurrentThread() - before) / count;

            TestContext.Out.WriteLine("Allocated {0} bytes for each event.", perEvent);
            Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(thread), "The events complete at once.");
            // one copy of the namespaces has 80 KB.
            Assert.That(perEvent, Is.LessThan(70_000));
        }

        /// <summary>
        /// Verifies that the occurrences retained for projected events cannot use the identity
        /// capacity of the events of other sources.
        /// </summary>
        /// <param name="declarations">The number of event declarations.</param>
        /// <param name="occurrences">The number of events each declaration accepts.</param>
        /// <param name="capacity">The size of the event identity table.</param>
        [TestCase(4, 32, 128)]
        [TestCase(16, 4096, 65536, Explicit = true, Reason = "Uses the default limits and takes seconds.")]
        public async Task RetainedOccurrencesLeaveIdentityCapacityToOtherSourcesAsync(
            int declarations, int occurrences, int capacity)
        {
            await using var h = new EventHarness(
                new EventIdentityAdmissionOptions { MaxEventIdentities = capacity }, declarations, occurrences);
            for (int occurrence = 0; occurrence < occurrences; occurrence++)
            {
                WotNotification notification = h.CreateNotification(
                    occurrence, new Variant(Ua.ObjectIds.Server));
                foreach (WotProjectedEventBinding binding in h.Bindings)
                {
                    Assert.That(await binding.ProjectAsync(notification, CancellationToken.None)
                        .ConfigureAwait(false), Is.Not.Null);
                }
            }

            var native = new BaseEventState(null);
            native.Initialize(h.Context, h.Bindings[0].Notifier, EventSeverity.Medium, new LocalizedText("Native"));

            Assert.That(() => h.EventManager.AdmitEvent(h.Context, native), Throws.Nothing);
        }

        private static string[] CreateNamespaces()
        {
            var namespaces = new string[10_000];
            for (int i = 0; i < namespaces.Length; i++)
            {
                namespaces[i] = "urn:device:" + i;
            }
            return namespaces;
        }

        private static ServiceMessageContext CreateContext(string[] namespaces)
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
            context.NamespaceUris = new NamespaceTable([Ua.Namespaces.OpcUa, .. namespaces]);
            return context;
        }

        private static WotAddressingDescriptor CreateAddressing(string place, string declared)
        {
            ImmutableDictionary<string, string> none = ImmutableDictionary<string, string>.Empty;
            switch (place)
            {
                case "target":
                    return new WotAddressingDescriptor(declared);
                case "owner":
                    return new WotAddressingDescriptor(string.Empty, none.Add("callObjectId", declared));
                case "ownerCandidates":
                    return new WotAddressingDescriptor(string.Empty,
                        none.Add("componentOfCandidates", "[\"i=85\",\"" + declared + "\"]"));
                default:
                    string path = place == "pathTargetName"
                        ? "/{urn:device:0}Value" : "<{urn:device:0}Contains>Server";
                    string document = "{\"properties\":{\"scalar\":{\"forms\":[{\"uav:id\":\"i=85\"," +
                        "\"uav:browsePath\":\"" + path + "\"}]}}}";
                    using (var parsed = WotDocument.Parse(Encoding.UTF8.GetBytes(document)))
                    {
                        return new WotAddressingDescriptor(string.Empty).WithBrowsePathTarget(
                            WotBrowsePathTarget.FromForm(parsed, "/properties/scalar/forms/0")!);
                    }
            }
        }

        private static ServiceMessageContext CreateSource(out Variant value)
        {
            ServiceMessageContext source = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
            var nodes = new NodeId[100];
            for (int i = 0; i < nodes.Length; i++)
            {
                nodes[i] = new NodeId("Node", source.NamespaceUris.GetIndexOrAppend("urn:device:" + i));
            }
            value = new Variant(nodes.ToArrayOf());
            return source;
        }

        /// <summary>
        /// Projects the events of a device through an event manager that requires admission.
        /// </summary>
        private sealed class EventHarness : IAsyncDisposable
        {
            public EventHarness(EventIdentityAdmissionOptions options, int declarations, int maxRoutes)
            {
                ISystemContext context = m_nodes.Builder.Context;
                var server = new Mock<IServerInternal>();
                server.SetupGet(value => value.Telemetry).Returns(context.Telemetry);
                server.SetupGet(value => value.NamespaceUris).Returns(context.NamespaceUris);
                m_subscriptions = new SubscriptionManager(server.Object, new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration()
                });
                server.SetupGet(value => value.SubscriptionManager).Returns(m_subscriptions);
                EventManager = new EventManager(server.Object, 8, 8, options);
                var form = new WotCompiledForm(
                    new WotBindingIdentity("test", "1.0", "urn:test"),
                    WotAffordanceKind.Event, "event", "/events/event/forms/0",
                    WoTBindingCapabilityEnum.SubscribeEvent, "subscribeevent",
                    new WotEndpointDescriptor("test", null, -1, "test://source"),
                    new WotAddressingDescriptor("i=2253"),
                    new WotOperationDescriptor(WoTBindingCapabilityEnum.SubscribeEvent, "subscribeevent", "Monitor"),
                    new WotPayloadDescriptor("application/json", "json"), [], true,
                    null, WotEventSelection.Default, null);
                m_slot = new WotBindingChannelSlot(form, Mock.Of<IWotBindingChannelFactory>());
                m_source = new WotProjectedEventSource(form, m_slot);
                for (int i = 0; i < declarations; i++)
                {
                    Bindings.Add(new WotProjectedEventBinding(
                        context, m_source, m_nodes.Root, new NodeId("EventType" + i, m_nodes.Ns), null,
                        ExpandedNodeId.Null, maxRoutes, TimeProvider.System, "urn:device", "/events/" + i,
                        new WotProjectedEventRouteRegistry(), eventManager: EventManager,
                        requireServerIdentityAdmission: true));
                }
            }

            public EventManager EventManager { get; }

            public ISystemContext Context => m_nodes.Builder.Context;

            public List<WotProjectedEventBinding> Bindings { get; } = [];

            public WotNotification CreateNotification(int id, Variant sourceNode, params string[] sourceNamespaces)
            {
                var time = new DateTimeUtc(2026, 8, 1, 1, 2, 3);
                var fields = new Dictionary<string, WotEventData>(StringComparer.Ordinal);
                foreach (WotResolvedEventSelectClause clause in WotEventSelection.Default.Clauses)
                {
                    Variant value = clause.BrowsePath switch
                    {
                        "EventId" => new Variant(ByteString.From(BitConverter.GetBytes(id))),
                        "EventType" => new Variant(Ua.ObjectTypeIds.BaseEventType),
                        "SourceNode" => sourceNode,
                        "SourceName" => new Variant("device"),
                        "Message" => new Variant(new LocalizedText("Device event")),
                        "Severity" => new Variant((ushort)412),
                        "Time" or "ReceiveTime" => new Variant(time),
                        _ => throw new InvalidOperationException(clause.BrowsePath)
                    };
                    fields.Add(clause.BrowsePath, new WotEventData(new DataValue(value)));
                }
                return new WotNotification(new DataValue(Variant.Null), null, new WotEventData(fields),
                    [Ua.Namespaces.OpcUa, .. sourceNamespaces]);
            }

            public async ValueTask DisposeAsync()
            {
                foreach (WotProjectedEventBinding binding in Bindings)
                {
                    binding.Clear();
                }
                await m_source.DisposeAsync().ConfigureAwait(false);
                await m_slot.DisposeAsync().ConfigureAwait(false);
                EventManager.Dispose();
                m_subscriptions.Dispose();
            }

            private readonly WotProjectionBindingRuntimeTestHarness m_nodes = new();
            private readonly SubscriptionManager m_subscriptions;
            private readonly WotProjectedEventSource m_source;
            private readonly WotBindingChannelSlot m_slot;
        }
    }
}
