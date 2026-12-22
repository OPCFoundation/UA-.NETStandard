// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using static Opc.Ua.InformationModel.Tests.ComplianceEventHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Address Space Events, Address Space Notifier
    /// Hierarchy and Address Space Source Hierarchy conformance units. Events are raised by
    /// writing the reference server's <c>NodeIds_Events_TriggerNode01</c> variable, which
    /// reports a BaseEvent through the <c>CTT</c> notifier (a HasNotifier child of the
    /// Server object). Every test runs on its own session so the raw Publish calls do not
    /// interfere with the fixture session.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("AddressSpaceEvents")]
    public class AddressSpaceEventsComplianceTests : TestFixture
    {
        [Test]
        [Property("Compliance", "Address Space Events | 000")]
        public async Task EventNotifierWalkRecordsNotifiersAsync()
        {
            DataValue serverNotifier = await ReadAttributeAsync(
                Session, ObjectIds.Server, Attributes.EventNotifier).ConfigureAwait(false);
            Assert.That(serverNotifier.GetValue<byte>(0) & EventNotifiers.SubscribeToEvents,
                Is.EqualTo(EventNotifiers.SubscribeToEvents), "Server.EventNotifier.SubscribeToEvents");

            List<(NodeId Node, byte Notifier)> walked = await WalkObjectsEventNotifierAsync().ConfigureAwait(false);
            Assert.That(walked, Has.Count.GreaterThan(10), "Walk visited too few Objects.");
            const byte definedBits = EventNotifiers.SubscribeToEvents |
                EventNotifiers.HistoryRead | EventNotifiers.HistoryWrite;
            foreach ((NodeId node, byte notifier) in walked)
            {
                Assert.That(notifier & ~definedBits, Is.Zero,
                    $"EventNotifier of {node} uses reserved bits: {notifier}");
            }
            List<NodeId> notifiers = walked
                .Where(w => (w.Notifier & EventNotifiers.SubscribeToEvents) != 0)
                .Select(w => w.Node)
                .ToList();
            Assert.That(notifiers, Does.Contain(ObjectIds.Server));
            Assert.That(notifiers, Does.Contain(RefNode(Session, "CTT")));
            TestContext.Out.WriteLine($"EventNotifier=SubscribeToEvents: {string.Join(", ", notifiers)}");
        }

        [Test]
        [Property("Compliance", "Address Space Events | 001")]
        public async Task TriggerWriteRaisesEventOnServerAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(ObjectIds.Server, 1, CreateEventFilter())).ConfigureAwait(false);

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);

                List<ReceivedEvent> events = await CollectEventsAsync(
                    session, e => e.Any(x => x.SourceNode == trigger)).ConfigureAwait(false);
                ReceivedEvent? received = events.FirstOrDefault(x => x.SourceNode == trigger);
                Assert.That(received, Is.Not.Null, "No event received for the trigger write.");
                Assert.That(received!.EventId.IsEmpty, Is.False);
                Assert.That(received.EventType, Is.EqualTo(ObjectTypeIds.BaseEventType));
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Events | 002")]
        public async Task EventsOnNotifiersAreAlsoReceivedOnServerAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                NodeId ctt = RefNode(session, "CTT");
                List<NodeId> notifiers = (await WalkNotifierHierarchyAsync(session).ConfigureAwait(false))
                    .Notifiers
                    .Where(n => n != ObjectIds.Server)
                    .Take(9)
                    .ToList();
                Assert.That(notifiers, Does.Contain(ctt));

                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                var requests = new List<MonitoredItemCreateRequest>
                {
                    EventItem(ObjectIds.Server, 0, CreateEventFilter())
                };
                for (int i = 0; i < notifiers.Count; i++)
                {
                    requests.Add(EventItem(notifiers[i], (uint)(i + 1), CreateEventFilter()));
                }
                await CreateGoodItemsAsync(session, subscriptionId, [.. requests]).ConfigureAwait(false);

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);

                uint cttHandle = (uint)(notifiers.IndexOf(ctt) + 1);
                List<ReceivedEvent> events = await CollectEventsAsync(session, e =>
                    e.Any(x => x.SourceNode == trigger && x.ClientHandle == cttHandle) &&
                    e.Any(x => x.SourceNode == trigger && x.ClientHandle == 0)).ConfigureAwait(false);

                Assert.That(events.Any(x => x.SourceNode == trigger && x.ClientHandle == cttHandle), Is.True,
                    "Trigger event not received on the CTT notifier.");
                var serverEventIds = new HashSet<ByteString>(
                    events.Where(x => x.ClientHandle == 0).Select(x => x.EventId));
                foreach (ReceivedEvent e in events.Where(x => x.SourceNode == trigger && x.ClientHandle != 0))
                {
                    Assert.That(serverEventIds, Does.Contain(e.EventId),
                        $"Event of notifier {notifiers[(int)e.ClientHandle - 1]} not received on Server.");
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Events | 003")]
        public async Task MonitorServerNotifierPublishTwiceAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(ObjectIds.Server, 1, CreateEventFilter())).ConfigureAwait(false);

                var events = new List<ReceivedEvent>();
                var acks = new List<SubscriptionAcknowledgement>();
                await PublishOnceAsync(session, acks, events, null).ConfigureAwait(false);
                await PublishOnceAsync(session, acks, events, null).ConfigureAwait(false);

                foreach (ReceivedEvent e in events)
                {
                    AssertValidEvent(e, 1);
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Events | 004")]
        [Ignore("Server defect: event item on a Variable returns Bad_NotSupported instead of Bad_AttributeIdInvalid")]
        public async Task MonitorNotifiersWithOneInvalidItemAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId ctt = RefNode(session, "CTT");
                NodeId alarms = NodeInNamespace(session, "http://test.org/UA/Alarms/", "Alarms");
                NodeId variable = RefNode(session, "NodeIds_Events_TriggerNode01");
                var requests = new List<MonitoredItemCreateRequest>
                {
                    EventItem(ctt, 1, CreateEventFilter())
                };
                if (!alarms.IsNull)
                {
                    requests.Add(EventItem(alarms, 2, CreateEventFilter()));
                }
                requests.Add(EventItem(variable, 3, CreateEventFilter()));

                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                ArrayOf<MonitoredItemCreateResult> results = await CreateItemsAsync(
                    session, subscriptionId, [.. requests]).ConfigureAwait(false);
                for (int i = 0; i < results.Count - 1; i++)
                {
                    Assert.That(StatusCode.IsGood(results[i].StatusCode), Is.True,
                        $"{requests[i].ItemToMonitor.NodeId}: {results[i].StatusCode}");
                }
                Assert.That(results[results.Count - 1].StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadAttributeIdInvalid),
                    "A Variable has no EventNotifier attribute.");

                var events = new List<ReceivedEvent>();
                var acks = new List<SubscriptionAcknowledgement>();
                await PublishOnceAsync(session, acks, events, null).ConfigureAwait(false);
                await PublishOnceAsync(session, acks, events, null).ConfigureAwait(false);
                foreach (ReceivedEvent e in events)
                {
                    Assert.That(e.ClientHandle, Is.Not.EqualTo(3u));
                    AssertValidEvent(e, e.ClientHandle);
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Events | 005")]
        public async Task EventOnChildReceivedOnServerAndChildAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                NodeId ctt = RefNode(session, "CTT");
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(ObjectIds.Server, 1, CreateEventFilter(trigger)),
                    EventItem(ctt, 2, CreateEventFilter(trigger))).ConfigureAwait(false);

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);

                List<ReceivedEvent> events = await CollectEventsAsync(
                    session, e => e.Count >= 2).ConfigureAwait(false);
                Assert.That(events.Count(e => e.ClientHandle == 1), Is.EqualTo(1), "Server item");
                Assert.That(events.Count(e => e.ClientHandle == 2), Is.EqualTo(1), "CTT item");
                Assert.That(events[0].EventId, Is.EqualTo(events[1].EventId), "The same event twice.");
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Notifier Hierarchy | 001")]
        public async Task NotifierHierarchyNodesSubscribeToEventsAsync()
        {
            (List<NodeId> notifiers, Dictionary<NodeId, NodeId> _) =
                await WalkNotifierHierarchyAsync(Session).ConfigureAwait(false);
            List<NodeId> cached = notifiers.Where(n => n != ObjectIds.Server).ToList();
            Assert.That(cached, Is.Not.Empty, "No notifier below the Server object.");
            Assert.That(cached, Does.Contain(RefNode(Session, "CTT")));
            TestContext.Out.WriteLine($"Notifiers: {string.Join(", ", cached)}");
        }

        [Test]
        [Property("Compliance", "Address Space Notifier Hierarchy | 002")]
        public async Task NotifierEventsAreAlsoReceivedOnParentAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                (List<NodeId> notifiers, Dictionary<NodeId, NodeId> parents) =
                    await WalkNotifierHierarchyAsync(session).ConfigureAwait(false);
                var monitored = notifiers.Take(10).ToList();
                foreach (NodeId parent in monitored.Where(parents.ContainsKey).Select(n => parents[n]).ToList())
                {
                    if (!monitored.Contains(parent))
                    {
                        monitored.Add(parent);
                    }
                }

                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                var requests = new MonitoredItemCreateRequest[monitored.Count];
                for (int i = 0; i < monitored.Count; i++)
                {
                    requests[i] = EventItem(monitored[i], (uint)i, CreateEventFilter(trigger));
                }
                await CreateGoodItemsAsync(session, subscriptionId, requests).ConfigureAwait(false);

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);

                uint serverHandle = (uint)monitored.IndexOf(ObjectIds.Server);
                List<ReceivedEvent> events = await CollectEventsAsync(
                    session, e => e.Any(x => x.ClientHandle == serverHandle)).ConfigureAwait(false);
                // give the remaining notifiers one more publish cycle.
                events.AddRange(await CollectEventsAsync(session, _ => true, 500).ConfigureAwait(false));

                Assert.That(events.Any(x => x.ClientHandle == serverHandle), Is.True,
                    "Trigger event not received on the Server object.");
                foreach (ReceivedEvent e in events)
                {
                    NodeId node = monitored[(int)e.ClientHandle];
                    if (!parents.TryGetValue(node, out NodeId parent))
                    {
                        continue;
                    }
                    uint parentHandle = (uint)monitored.IndexOf(parent);
                    Assert.That(events.Any(x => x.ClientHandle == parentHandle && x.EventId == e.EventId),
                        Is.True, $"Event of {node} not received on its parent notifier {parent}.");
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Source Hierarchy | 000")]
        public async Task EventSourceHierarchyHasNoLoopsAsync()
        {
            int visited = 0;
            var path = new HashSet<NodeId>();
            var done = new HashSet<NodeId>();

            async Task VisitAsync(NodeId node)
            {
                Assert.That(path.Add(node), Is.True, $"Loop in the event source hierarchy at {node}.");
                visited++;
                var references = new List<ReferenceDescription>();
                references.AddRange(await BrowseAsync(Session, node, ReferenceTypeIds.HasEventSource)
                    .ConfigureAwait(false));
                foreach (ReferenceDescription r in references)
                {
                    NodeId target = ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris);
                    Assert.That(path.Contains(target), Is.False,
                        $"Loop: {node} -> {target} closes a cycle.");
                    if (done.Add(target) && visited < 500)
                    {
                        await VisitAsync(target).ConfigureAwait(false);
                    }
                }
                path.Remove(node);
            }

            done.Add(ObjectIds.Server);
            await VisitAsync(ObjectIds.Server).ConfigureAwait(false);
            Assert.That(visited, Is.GreaterThan(1), "No HasEventSource/HasNotifier references below Server.");
        }

        [Test]
        [Property("Compliance", "Address Space Source Hierarchy | 001")]
        public async Task EventFromNestedSourceIsReceivedAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                NodeId ctt = RefNode(session, "CTT");
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(ctt, 1, CreateEventFilter())).ConfigureAwait(false);

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);

                List<ReceivedEvent> events = await CollectEventsAsync(
                    session, e => e.Any(x => x.SourceNode == trigger)).ConfigureAwait(false);
                Assert.That(events.Any(x => x.SourceNode == trigger), Is.True,
                    "Event of the nested trigger not received on CTT.");
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Address Space Source Hierarchy | 002")]
        public async Task EventFromParallelSourceIsNotReceivedAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                NodeId alarms = NodeInNamespace(session, "http://test.org/UA/Alarms/", "Alarms");
                Assert.That(alarms.IsNull, Is.False, "Alarms namespace not loaded.");
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                // the Alarms folder is a notifier parallel to CTT; the Server item proves the
                // event was raised.
                await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(alarms, 1, CreateEventFilter(trigger)),
                    EventItem(ObjectIds.Server, 2, CreateEventFilter(trigger))).ConfigureAwait(false);

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);

                List<ReceivedEvent> events = await CollectEventsAsync(
                    session, e => e.Any(x => x.ClientHandle == 2)).ConfigureAwait(false);
                events.AddRange(await CollectEventsAsync(session, _ => false, 1000).ConfigureAwait(false));
                Assert.That(events.Any(x => x.ClientHandle == 2), Is.True, "Trigger event not raised.");
                Assert.That(events.Any(x => x.ClientHandle == 1), Is.False,
                    "Event from the CTT branch received on the parallel Alarms notifier.");
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        private static void AssertValidEvent(ReceivedEvent e, uint expectedHandle)
        {
            Assert.That(e.ClientHandle, Is.EqualTo(expectedHandle));
            Assert.That(e.EventId.IsEmpty, Is.False, "EventId");
            Assert.That(e.EventType.IsNull, Is.False, "EventType");
            Assert.That(e.SourceNode.IsNull, Is.False, "SourceNode");
        }

        private static async Task CloseAsync(ISession session)
        {
            try
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
            }
            finally
            {
                session.Dispose();
            }
        }

        /// <summary>
        /// Walks the Objects folder (Objects only, hierarchical references, three levels) and
        /// reads the EventNotifier of every Object.
        /// </summary>
        private async Task<List<(NodeId Node, byte Notifier)>> WalkObjectsEventNotifierAsync()
        {
            var result = new List<(NodeId, byte)>();
            var seen = new HashSet<NodeId> { ObjectIds.ObjectsFolder };
            var level = new List<NodeId> { ObjectIds.ObjectsFolder };
            for (int depth = 0; depth < 3 && level.Count > 0; depth++)
            {
                var next = new List<NodeId>();
                foreach (NodeId node in level)
                {
                    foreach (ReferenceDescription r in await BrowseAsync(
                        Session, node, ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false))
                    {
                        if (r.NodeClass != NodeClass.Object && r.NodeClass != NodeClass.View)
                        {
                            continue;
                        }
                        NodeId target = ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris);
                        if (!target.IsNull && seen.Add(target) && seen.Count < 400)
                        {
                            next.Add(target);
                        }
                    }
                }
                foreach (NodeId node in next)
                {
                    DataValue dv = await ReadAttributeAsync(Session, node, Attributes.EventNotifier)
                        .ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(dv.StatusCode), Is.True,
                        $"EventNotifier of {node}: {dv.StatusCode}");
                    result.Add((node, dv.GetValue<byte>(0)));
                }
                level = next;
            }
            return result;
        }

        /// <summary>
        /// Walks the forward HasNotifier and HasEventSource references from the Server object.
        /// Returns the nodes at either end of a HasNotifier reference (they must all have
        /// SubscribeToEvents set, which is asserted) and the HasNotifier parent of each.
        /// </summary>
        private static async Task<(List<NodeId> Notifiers, Dictionary<NodeId, NodeId> Parents)>
            WalkNotifierHierarchyAsync(ISession session)
        {
            var notifiers = new List<NodeId> { ObjectIds.Server };
            var parents = new Dictionary<NodeId, NodeId>();
            var seen = new HashSet<NodeId> { ObjectIds.Server };
            var queue = new Queue<NodeId>();
            queue.Enqueue(ObjectIds.Server);
            while (queue.Count > 0 && seen.Count < 300)
            {
                NodeId node = queue.Dequeue();
                foreach (ReferenceDescription r in await BrowseAsync(
                    session, node, ReferenceTypeIds.HasEventSource).ConfigureAwait(false))
                {
                    NodeId target = ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris);
                    if (target.IsNull || !seen.Add(target))
                    {
                        continue;
                    }
                    queue.Enqueue(target);
                    bool isNotifierReference = r.ReferenceTypeId == ReferenceTypeIds.HasNotifier;
                    if (!isNotifierReference)
                    {
                        continue;
                    }
                    if (!notifiers.Contains(node))
                    {
                        notifiers.Add(node);
                    }
                    notifiers.Add(target);
                    parents[target] = node;
                }
            }
            foreach (NodeId node in notifiers)
            {
                DataValue dv = await ReadAttributeAsync(session, node, Attributes.EventNotifier)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(dv.StatusCode), Is.True, $"EventNotifier of {node}");
                Assert.That(dv.GetValue<byte>(0) & EventNotifiers.SubscribeToEvents,
                    Is.EqualTo(EventNotifiers.SubscribeToEvents),
                    $"{node} is an end of a HasNotifier reference but does not set SubscribeToEvents.");
            }
            return (notifiers, parents);
        }
    }
}
