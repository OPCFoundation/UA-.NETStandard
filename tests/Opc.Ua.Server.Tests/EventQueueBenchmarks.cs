// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Moq;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Cost of queueing and publishing events, for an item of a subscription and for its queue
    /// alone. The mocked server adds a constant cost to the item benchmarks.
    /// </summary>
    [MemoryDiagnoser]
    // CA1001: benchmark class; ownership/disposal is handled by BenchmarkDotNet's
    // [GlobalSetup]/[GlobalCleanup] lifecycle.
#pragma warning disable CA1001
    public class EventQueueBenchmarks
#pragma warning restore CA1001
    {
        /// <summary>
        /// Events queued between two publishes.
        /// </summary>
        [Params(1, 100)]
        public int EventsPerPublish { get; set; } = 1;

        [GlobalSetup]
        public async Task SetupAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_queueFactory = new MonitoredItemQueueFactory(telemetry);
            var server = new Mock<IServerInternal>();
            var diagnostics = new Mock<IServerDiagnostics>();
            var namespaceUris = new NamespaceTable();
            server.Setup(s => s.Telemetry).Returns(telemetry);
            server.Setup(s => s.Diagnostics).Returns(diagnostics.Object);
            server.Setup(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);
            server.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);
            server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            server.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            m_eventManager = new EventManager(server.Object, 1000, 1000, new EventIdentityAdmissionOptions());
            server.Setup(s => s.EventManager).Returns(m_eventManager);

            m_session = TestSessions.Create(
                server.Object,
                new UserIdentity(new AnonymousIdentityToken()),
                sessionId: new NodeId(Guid.NewGuid()),
                clientApplicationUri: "urn:localhost:opcfoundation.org:EventQueueBenchmarks");
            m_manager = new SubscriptionManager(
                server.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() });
            CreateSubscriptionResponse created = await m_manager.CreateSubscriptionAsync(
                new OperationContext(m_session, DiagnosticsMasks.None), 1000, 30, 10, 0, true, 0)
                .ConfigureAwait(false);
            m_manager.TryGetSubscription(created.SubscriptionId, out ISubscription? subscription);

            var filter = new EventFilter
            {
                SelectClauses = Enumerable.Range(0, 10)
                    .Select(_ => new SimpleAttributeOperand
                    {
                        TypeDefinitionId = ObjectTypeIds.BaseEventType,
                        BrowsePath = [new QualifiedName(BrowseNames.EventId)],
                        AttributeId = Attributes.Value
                    })
                    .ToArray()
            };
            m_item = TestMonitoredItems.CreateEvent(
                server.Object, new Mock<IAsyncNodeManager>().Object, null!, created.SubscriptionId, 1,
                new ReadValueId { NodeId = ObjectIds.Server }, DiagnosticsMasks.None, TimestampsToReturn.Both,
                MonitoringMode.Reporting, 1, filter, filter, null, 0, 1000, true, 0);
            m_item.SubscriptionCallback = subscription!;
            m_context = new OperationContext(m_session, DiagnosticsMasks.None);

            m_events = [.. Enumerable.Range(0, EventsPerPublish).Select(_ => new AuditUrlMismatchEventState(null))];
            foreach (AuditUrlMismatchEventState e in m_events)
            {
                e.Initialize(server.Object.DefaultSystemContext, null, EventSeverity.Low, new LocalizedText("event"));
            }
            m_fields = [.. m_events.Select(e => NewFields(e))];

            m_systemContext = server.Object.DefaultSystemContext;
            AlarmConditionState alarm = m_alarm = new AlarmConditionState(null);
            alarm.Create(server.Object.DefaultSystemContext, new NodeId(1), new QualifiedName("Alarm"), default, true);
            alarm.SetEnableState(server.Object.DefaultSystemContext, true);
            m_snapshots = [.. Enumerable.Range(0, EventsPerPublish).Select(_ => NewSnapshot(server.Object, alarm))];

            // queues and publishes once, so the queue of the item is in its steady state.
            QueueAndPublishItem();
            m_handler = (EventQueueHandler)typeof(EventMonitoredItem)
                .GetField("m_eventQueueHandler", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(m_item)!;
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            m_item.Dispose();
            m_context.Dispose();
            m_manager.Dispose();
            m_eventManager.Dispose();
            m_session.Dispose();
            m_queueFactory.Dispose();
        }

        /// <summary>
        /// Selects the fields of the events, queues and publishes them.
        /// </summary>
        [Benchmark]
        public int QueueAndPublishItem()
        {
            foreach (AuditUrlMismatchEventState e in m_events)
            {
                m_item.QueueEvent(e);
            }
            m_item.Publish(m_context, m_published, 1000);
            return Drain();
        }

        /// <summary>
        /// Selects the fields of the snapshots of an alarm, queues and publishes them.
        /// </summary>
        [Benchmark]
        public int QueueAndPublishSnapshot()
        {
            foreach (InstanceStateSnapshot e in m_snapshots)
            {
                m_item.QueueEvent(e);
            }
            m_item.Publish(m_context, m_published, 1000);
            return Drain();
        }

        /// <summary>
        /// Takes the snapshots, then queues and publishes them like
        /// <see cref="QueueAndPublishSnapshot"/>.
        /// </summary>
        [Benchmark]
        public int QueueAndPublishNewSnapshot()
        {
            foreach (InstanceStateSnapshot e in m_snapshots)
            {
                e.Initialize(m_systemContext, m_alarm);
                m_item.QueueEvent(e);
            }
            m_item.Publish(m_context, m_published, 1000);
            return Drain();
        }

        /// <summary>
        /// Queues and publishes events whose fields were selected already.
        /// </summary>
        [Benchmark]
        public int QueueAndPublishHandler()
        {
            foreach (QueuedEvent fields in m_fields)
            {
                m_handler.QueueEvent(fields);
            }
            m_handler.Publish(m_context, m_published, 1000);
            return Drain();
        }

        private static InstanceStateSnapshot NewSnapshot(IServerInternal server, AlarmConditionState alarm)
        {
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(server.DefaultSystemContext, alarm);
            return snapshot;
        }

        private QueuedEvent NewFields(AuditUrlMismatchEventState e)
        {
            ArrayOf<Variant> fields = new Variant[10];
            return new QueuedEvent(
                new EventFieldList { ClientHandle = 1, EventFields = fields },
                e,
                m_eventManager.RegisterEventFields(fields, e));
        }

        private int Drain()
        {
            int count = m_published.Count;
            m_published.Clear();
            return count;
        }

        private readonly Queue<QueuedEvent> m_published = new();
        private MonitoredItemQueueFactory m_queueFactory = null!;
        private Session m_session = null!;
        private SubscriptionManager m_manager = null!;
        private EventManager m_eventManager = null!;
        private EventMonitoredItem m_item = null!;
        private EventQueueHandler m_handler = null!;
        private OperationContext m_context = null!;
        private AuditUrlMismatchEventState[] m_events = null!;
        private QueuedEvent[] m_fields = null!;
        private InstanceStateSnapshot[] m_snapshots = null!;
        private AlarmConditionState m_alarm = null!;
        private ServerSystemContext m_systemContext = null!;
    }
}
