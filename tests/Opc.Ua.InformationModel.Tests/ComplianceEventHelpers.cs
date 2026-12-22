// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// A received event: the monitored item it was reported for and its selected fields.
    /// </summary>
    internal sealed class ReceivedEvent
    {
        /// <summary>
        /// Creates the event.
        /// </summary>
        public ReceivedEvent(uint subscriptionId, uint clientHandle, NodeId eventType,
            NodeId sourceNode, LocalizedText message, ByteString eventId)
        {
            SubscriptionId = subscriptionId;
            ClientHandle = clientHandle;
            EventType = eventType;
            SourceNode = sourceNode;
            Message = message;
            EventId = eventId;
        }

        /// <summary>
        /// The subscription the event was published for.
        /// </summary>
        public uint SubscriptionId { get; }

        /// <summary>
        /// The client handle of the monitored item.
        /// </summary>
        public uint ClientHandle { get; }

        /// <summary>
        /// The EventType field.
        /// </summary>
        public NodeId EventType { get; }

        /// <summary>
        /// The SourceNode field.
        /// </summary>
        public NodeId SourceNode { get; }

        /// <summary>
        /// The Message field.
        /// </summary>
        public LocalizedText Message { get; }

        /// <summary>
        /// The EventId field.
        /// </summary>
        public ByteString EventId { get; }
    }

    /// <summary>
    /// Raw-service helpers for the event compliance tests (suite 3335): event filters,
    /// event monitored items, a bounded Publish loop and the reference server's event
    /// triggers (<c>NodeIds_Events_TriggerNode01/02</c>, which raise a BaseEvent on the
    /// <c>CTT</c> notifier when written).
    /// </summary>
    internal static class ComplianceEventHelpers
    {
        /// <summary>
        /// The reference server namespace.
        /// </summary>
        public const string ReferenceServerNamespace = "http://opcfoundation.org/Quickstarts/ReferenceServer";

        /// <summary>
        /// Resolves a string id of the reference server namespace.
        /// </summary>
        public static NodeId RefNode(ISession session, string id)
        {
            int ns = session.NamespaceUris.GetIndex(ReferenceServerNamespace);
            Assert.That(ns, Is.GreaterThan(0), "ReferenceServer namespace missing.");
            return new NodeId(id, (ushort)ns);
        }

        /// <summary>
        /// Resolves a string id of the given namespace, or a null node id if the namespace is not loaded.
        /// </summary>
        public static NodeId NodeInNamespace(ISession session, string namespaceUri, string id)
        {
            int ns = session.NamespaceUris.GetIndex(namespaceUri);
            return ns > 0 ? new NodeId(id, (ushort)ns) : NodeId.Null;
        }

        /// <summary>
        /// An event filter selecting EventType, SourceNode, Message and EventId; optionally only
        /// events whose SourceNode equals <paramref name="sourceNode"/>.
        /// </summary>
        public static EventFilter CreateEventFilter(NodeId sourceNode = default)
        {
            var filter = new EventFilter
            {
                SelectClauses =
                [
                    Field(BrowseNames.EventType),
                    Field(BrowseNames.SourceNode),
                    Field(BrowseNames.Message),
                    Field(BrowseNames.EventId)
                ],
                WhereClause = new ContentFilter()
            };
            if (!sourceNode.IsNull)
            {
                filter.WhereClause = new ContentFilter
                {
                    Elements =
                    [
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.Equals,
                            FilterOperands = new ExtensionObject[]
                            {
                                new(Field(BrowseNames.SourceNode)),
                                new(new LiteralOperand { Value = Variant.From(sourceNode) })
                            }.ToArrayOf()
                        }
                    ]
                };
            }
            return filter;
        }

        /// <summary>
        /// Creates a subscription with a short publishing interval.
        /// </summary>
        public static async Task<uint> CreateSubscriptionAsync(
            ISession session,
            bool publishingEnabled = true,
            double publishingInterval = 100)
        {
            CreateSubscriptionResponse response = await session.CreateSubscriptionAsync(
                null, publishingInterval, 600, 20, 0, publishingEnabled, 0,
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            return response.SubscriptionId;
        }

        /// <summary>
        /// Deletes a subscription, ignoring errors.
        /// </summary>
        public static async Task DeleteSubscriptionAsync(ISession session, uint subscriptionId)
        {
            if (subscriptionId == 0)
            {
                return;
            }
            try
            {
                await session.DeleteSubscriptionsAsync(
                    null, new uint[] { subscriptionId }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best effort
            }
        }

        /// <summary>
        /// A monitored item request for the EventNotifier attribute of a node.
        /// </summary>
        public static MonitoredItemCreateRequest EventItem(
            NodeId nodeId, uint clientHandle, EventFilter filter, uint queueSize = 1000)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.EventNotifier
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = clientHandle,
                    SamplingInterval = 0,
                    Filter = new ExtensionObject(filter),
                    QueueSize = queueSize,
                    DiscardOldest = true
                }
            };
        }

        /// <summary>
        /// A monitored item request for the Value attribute of a variable.
        /// </summary>
        public static MonitoredItemCreateRequest ValueItem(NodeId nodeId, uint clientHandle)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = clientHandle,
                    SamplingInterval = 0,
                    QueueSize = 100,
                    DiscardOldest = true
                }
            };
        }

        /// <summary>
        /// Creates monitored items and returns the results.
        /// </summary>
        public static async Task<ArrayOf<MonitoredItemCreateResult>> CreateItemsAsync(
            ISession session, uint subscriptionId, params MonitoredItemCreateRequest[] items)
        {
            CreateMonitoredItemsResponse response = await session.CreateMonitoredItemsAsync(
                null, subscriptionId, TimestampsToReturn.Both, items.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True,
                "CreateMonitoredItems service result");
            Assert.That(response.Results.Count, Is.EqualTo(items.Length));
            return response.Results;
        }

        /// <summary>
        /// Creates monitored items and asserts each of them is Good.
        /// </summary>
        public static async Task<ArrayOf<MonitoredItemCreateResult>> CreateGoodItemsAsync(
            ISession session, uint subscriptionId, params MonitoredItemCreateRequest[] items)
        {
            ArrayOf<MonitoredItemCreateResult> results = await CreateItemsAsync(
                session, subscriptionId, items).ConfigureAwait(false);
            for (int i = 0; i < results.Count; i++)
            {
                Assert.That(StatusCode.IsGood(results[i].StatusCode), Is.True,
                    $"Monitored item {i} ({items[i].ItemToMonitor.NodeId}): {results[i].StatusCode}");
            }
            return results;
        }

        /// <summary>
        /// Issues one Publish (acknowledging the previous message) and collects the events and
        /// data changes of the given subscription.
        /// </summary>
        public static async Task<PublishResponse> PublishOnceAsync(
            ISession session,
            List<SubscriptionAcknowledgement> acks,
            List<ReceivedEvent>? events,
            List<(uint Handle, DataValue Value)>? dataChanges,
            int timeoutMs = 5000)
        {
            PublishResponse response = await session.PublishWithTimeoutAsync(
                acks.ToArrayOf(), timeoutMs).ConfigureAwait(false);
            acks.Clear();
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True,
                $"Publish service result {response.ResponseHeader.ServiceResult}");
            foreach (StatusCode result in response.Results)
            {
                Assert.That(StatusCode.IsGood(result), Is.True, $"Publish ack result {result}");
            }
            NotificationMessage message = response.NotificationMessage;
            if (message.NotificationData.Count > 0)
            {
                acks.Add(new SubscriptionAcknowledgement
                {
                    SubscriptionId = response.SubscriptionId,
                    SequenceNumber = message.SequenceNumber
                });
            }
            foreach (ExtensionObject data in message.NotificationData)
            {
                if (events != null && data.TryGetValue(out EventNotificationList? eventList))
                {
                    foreach (EventFieldList fields in eventList.Events)
                    {
                        events.Add(ToEvent(response.SubscriptionId, fields));
                    }
                }
                else if (dataChanges != null && data.TryGetValue(out DataChangeNotification? dataChange))
                {
                    foreach (MonitoredItemNotification item in dataChange.MonitoredItems)
                    {
                        dataChanges.Add((item.ClientHandle, item.Value));
                    }
                }
            }
            return response;
        }

        /// <summary>
        /// Publishes until <paramref name="done"/> returns true for the collected events or
        /// the timeout elapses.
        /// </summary>
        public static async Task<List<ReceivedEvent>> CollectEventsAsync(
            ISession session,
            Func<List<ReceivedEvent>, bool> done,
            int timeoutMs = 10_000)
        {
            var events = new List<ReceivedEvent>();
            var acks = new List<SubscriptionAcknowledgement>();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                await PublishOnceAsync(session, acks, events, null).ConfigureAwait(false);
                if (done(events))
                {
                    break;
                }
            }
            if (acks.Count > 0)
            {
                try
                {
                    // Keep events from this response: it may carry new notifications too.
                    await PublishOnceAsync(session, acks, events, null, 2000).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    // the final acknowledgement is best effort.
                }
            }
            return events;
        }

        /// <summary>
        /// Writes the given trigger variable <paramref name="count"/> times (in Write calls of
        /// at most 100 values); every write raises one event on the CTT notifier.
        /// </summary>
        public static async Task WriteTriggerAsync(ISession session, NodeId trigger, int count = 1)
        {
            for (int start = 0; start < count; start += 100)
            {
                var writes = new WriteValue[Math.Min(100, count - start)];
                for (int i = 0; i < writes.Length; i++)
                {
                    writes[i] = new WriteValue
                    {
                        NodeId = trigger,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From(start + i + 1))
                    };
                }
                WriteResponse response = await session.WriteAsync(
                    null, writes.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
                foreach (StatusCode result in response.Results)
                {
                    Assert.That(StatusCode.IsGood(result), Is.True, $"Trigger write: {result}");
                }
            }
        }

        /// <summary>
        /// Browses forward references of a type (with subtypes) and returns them.
        /// </summary>
        public static async Task<List<ReferenceDescription>> BrowseAsync(
            ISession session, NodeId nodeId, NodeId referenceTypeId, bool includeSubtypes = true)
        {
            BrowseResponse response = await session.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new() {
                        NodeId = nodeId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = referenceTypeId,
                        IncludeSubtypes = includeSubtypes,
                        NodeClassMask = 0,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                $"Browse {nodeId}: {response.Results[0].StatusCode}");
            var references = new List<ReferenceDescription>();
            foreach (ReferenceDescription reference in response.Results[0].References)
            {
                references.Add(reference);
            }
            ByteString continuationPoint = response.Results[0].ContinuationPoint;
            while (!continuationPoint.IsEmpty)
            {
                BrowseNextResponse next = await session.BrowseNextAsync(
                    null, false, new ByteString[] { continuationPoint }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                foreach (ReferenceDescription reference in next.Results[0].References)
                {
                    references.Add(reference);
                }
                continuationPoint = next.Results[0].ContinuationPoint;
            }
            return references;
        }

        /// <summary>
        /// Reads attributes of one node.
        /// </summary>
        public static async Task<ArrayOf<DataValue>> ReadAttributesAsync(
            ISession session, NodeId nodeId, params uint[] attributeIds)
        {
            var reads = new ReadValueId[attributeIds.Length];
            for (int i = 0; i < reads.Length; i++)
            {
                reads[i] = new ReadValueId { NodeId = nodeId, AttributeId = attributeIds[i] };
            }
            ReadResponse response = await session.ReadAsync(
                null, 0, TimestampsToReturn.Both, reads.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(reads.Length));
            return response.Results;
        }

        /// <summary>
        /// Reads one attribute of a node.
        /// </summary>
        public static async Task<DataValue> ReadAttributeAsync(ISession session, NodeId nodeId, uint attributeId)
        {
            ArrayOf<DataValue> results = await ReadAttributesAsync(session, nodeId, attributeId).ConfigureAwait(false);
            return results[0];
        }

        /// <summary>
        /// Writes one attribute and returns the operation result.
        /// </summary>
        public static async Task<StatusCode> WriteAttributeAsync(
            ISession session, NodeId nodeId, uint attributeId, Variant value, string? indexRange = null)
        {
            WriteResponse response = await session.WriteAsync(
                null,
                new WriteValue[]
                {
                    new() {
                        NodeId = nodeId,
                        AttributeId = attributeId,
                        IndexRange = indexRange,
                        Value = new DataValue(value)
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True,
                "Write service result");
            return response.Results[0];
        }

        private static SimpleAttributeOperand Field(string browseName)
        {
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = [new QualifiedName(browseName)],
                AttributeId = Attributes.Value
            };
        }

        private static ReceivedEvent ToEvent(uint subscriptionId, EventFieldList fields)
        {
            NodeId eventType = NodeId.Null;
            NodeId sourceNode = NodeId.Null;
            LocalizedText message = LocalizedText.Null;
            ByteString eventId = ByteString.Empty;
            if (fields.EventFields.Count > 0)
            {
                fields.EventFields[0].TryGetValue(out eventType);
            }
            if (fields.EventFields.Count > 1)
            {
                fields.EventFields[1].TryGetValue(out sourceNode);
            }
            if (fields.EventFields.Count > 2)
            {
                fields.EventFields[2].TryGetValue(out message);
            }
            if (fields.EventFields.Count > 3)
            {
                fields.EventFields[3].TryGetValue(out eventId);
            }
            return new ReceivedEvent(subscriptionId, fields.ClientHandle, eventType, sourceNode, message, eventId);
        }
    }
}
