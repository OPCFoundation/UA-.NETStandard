// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Redundancy.Server.Tests.Compliance
{
    /// <summary>
    /// Client-side service helpers for the redundancy compliance tests.
    /// </summary>
    internal static class RedundancyComplianceHelpers
    {
        /// <summary>
        /// The namespace of the reference server's own nodes.
        /// </summary>
        public const string ReferenceServerNamespaceUri = "http://opcfoundation.org/Quickstarts/ReferenceServer";

        /// <summary>
        /// The namespace of the Server-local diagnostics nodes.
        /// </summary>
        public const string DiagnosticsNamespaceUri = Namespaces.OpcUa + "Diagnostics";

        /// <summary>
        /// Reads the Value attribute of one node.
        /// </summary>
        public static async Task<DataValue> ReadValueAsync(ClientSession session, NodeId nodeId, CancellationToken ct)
        {
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }],
                ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        /// <summary>
        /// Reads Server.ServiceLevel.
        /// </summary>
        public static async Task<byte> ReadServiceLevelAsync(ClientSession session, CancellationToken ct)
        {
            DataValue value = await ReadValueAsync(session, VariableIds.Server_ServiceLevel, ct).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, value.StatusCode.ToString());
            return value.GetValue<byte>(0);
        }

        /// <summary>
        /// Browses one node and follows continuation points.
        /// </summary>
        public static async Task<List<ReferenceDescription>> BrowseAsync(
            ClientSession session,
            NodeId nodeId,
            NodeId referenceTypeId,
            BrowseDirection direction,
            CancellationToken ct)
        {
            Dictionary<NodeId, List<ReferenceDescription>> result = await BrowseManyAsync(
                session, [nodeId], referenceTypeId, direction, ct).ConfigureAwait(false);
            return result[nodeId];
        }

        /// <summary>
        /// Browses several nodes in one request and follows continuation points.
        /// </summary>
        public static async Task<Dictionary<NodeId, List<ReferenceDescription>>> BrowseManyAsync(
            ClientSession session,
            IReadOnlyList<NodeId> nodeIds,
            NodeId referenceTypeId,
            BrowseDirection direction,
            CancellationToken ct)
        {
            BrowseDescription[] descriptions = nodeIds.Select(nodeId => new BrowseDescription
            {
                NodeId = nodeId,
                BrowseDirection = direction,
                ReferenceTypeId = referenceTypeId,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            }).ToArray();
            BrowseResponse response = await session.BrowseAsync(null, null, 0, descriptions, ct)
                .ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(nodeIds.Count));
            var references = new Dictionary<NodeId, List<ReferenceDescription>>();
            for (int i = 0; i < nodeIds.Count; i++)
            {
                BrowseResult result = response.Results[i];
                var list = new List<ReferenceDescription>();
                while (true)
                {
                    Assert.That(StatusCode.IsGood(result.StatusCode), Is.True,
                        $"Browse of {nodeIds[i]} failed with {result.StatusCode}.");
                    list.AddRange(result.References);
                    if (result.ContinuationPoint.IsEmpty)
                    {
                        break;
                    }
                    BrowseNextResponse next = await session.BrowseNextAsync(
                        null, false, [result.ContinuationPoint], ct).ConfigureAwait(false);
                    Assert.That(next.Results.Count, Is.EqualTo(1));
                    result = next.Results[0];
                }
                references[nodeIds[i]] = list;
            }
            return references;
        }

        /// <summary>
        /// Walks the hierarchical AddressSpace below the Objects and Views folders and returns one line per
        /// reference (source, reference type, target, BrowseName, NodeClass, TypeDefinition). The Server object
        /// is listed but not entered, because its diagnostics are Server-specific (OPC 10000-4 §6.6.2.1). Numeric
        /// NodeIds in the Server-local diagnostics namespace are counter-assigned per Server instance and are
        /// compared by their BrowseName, NodeClass and TypeDefinition only.
        /// </summary>
        public static async Task<SortedSet<string>> BrowseAddressSpaceAsync(ClientSession session, CancellationToken ct)
        {
            var lines = new SortedSet<string>(StringComparer.Ordinal);
            int diagnostics = session.NamespaceUris.GetIndex(DiagnosticsNamespaceUri);
            string Format(NodeId nodeId)
            {
                return nodeId.NamespaceIndex == diagnostics && nodeId.IdType == IdType.Numeric
                    ? "ns=" + diagnostics.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";i=<local>"
                    : nodeId.ToString();
            }
            var visited = new HashSet<NodeId> { ObjectIds.Server };
            var pending = new Queue<NodeId>();
            foreach (NodeId root in new[] { ObjectIds.ObjectsFolder, ObjectIds.ViewsFolder })
            {
                visited.Add(root);
                pending.Enqueue(root);
            }
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var batch = new List<NodeId>();
                while (batch.Count < 100 && pending.Count > 0)
                {
                    batch.Add(pending.Dequeue());
                }
                Dictionary<NodeId, List<ReferenceDescription>> references = await BrowseManyAsync(
                    session, batch, ReferenceTypeIds.HierarchicalReferences, BrowseDirection.Forward, ct)
                    .ConfigureAwait(false);
                foreach (NodeId source in batch)
                {
                    foreach (ReferenceDescription reference in references[source])
                    {
                        lines.Add(string.Join(
                            "|",
                            Format(source),
                            reference.ReferenceTypeId,
                            reference.NodeId.ServerIndex == 0 && string.IsNullOrEmpty(reference.NodeId.NamespaceUri)
                                ? Format(reference.NodeId.InnerNodeId)
                                : reference.NodeId.ToString(),
                            reference.BrowseName,
                            reference.NodeClass,
                            reference.TypeDefinition));
                        if (reference.NodeId.ServerIndex != 0 || !string.IsNullOrEmpty(reference.NodeId.NamespaceUri))
                        {
                            continue;
                        }
                        NodeId target = reference.NodeId.InnerNodeId;
                        if (visited.Add(target))
                        {
                            pending.Enqueue(target);
                        }
                    }
                }
            }
            return lines;
        }

        /// <summary>
        /// Creates a subscription with one Reporting monitored item on Server.ServerStatus.CurrentTime.
        /// </summary>
        public static async Task<uint> CreateClockSubscriptionAsync(
            ClientSession session,
            bool publishingEnabled,
            CancellationToken ct,
            params NodeId[] additionalItems)
        {
            CreateSubscriptionResponse subscription = await session.CreateSubscriptionAsync(
                null, 100, 100, 5, 0, publishingEnabled, 0, ct).ConfigureAwait(false);
            Assert.That(subscription.SubscriptionId, Is.Not.Zero);
            NodeId[] items = [VariableIds.Server_ServerStatus_CurrentTime, .. additionalItems];
            var requests = new MonitoredItemCreateRequest[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                requests[i] = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = items[i], AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = (uint)(i + 1),
                        SamplingInterval = 100,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                };
            }
            CreateMonitoredItemsResponse created = await session.CreateMonitoredItemsAsync(
                null, subscription.SubscriptionId, TimestampsToReturn.Both, requests, ct).ConfigureAwait(false);
            Assert.That(created.Results.Count, Is.EqualTo(items.Length));
            foreach (MonitoredItemCreateResult result in created.Results)
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            }
            return subscription.SubscriptionId;
        }

        /// <summary>
        /// Publishes for the given time and returns the data changes received for the subscription, keyed by
        /// client handle, plus the number of keep-alive messages. Every received sequence number is acknowledged.
        /// </summary>
        public static async Task<(List<MonitoredItemNotification> Changes, int KeepAlives)> PublishForAsync(
            ClientSession session,
            uint subscriptionId,
            TimeSpan duration,
            CancellationToken ct,
            Func<List<MonitoredItemNotification>, bool>? stopWhen = null)
        {
            var changes = new List<MonitoredItemNotification>();
            int keepAlives = 0;
            ArrayOf<SubscriptionAcknowledgement> acknowledgements = [];
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < duration)
            {
                PublishResponse response;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    response = await session.PublishAsync(null, acknowledgements, timeout.Token).ConfigureAwait(false);
                }
                acknowledgements = [];
                Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
                if (response.SubscriptionId != subscriptionId)
                {
                    continue;
                }
                NotificationMessage message = response.NotificationMessage;
                if (message.NotificationData.Count == 0)
                {
                    keepAlives++;
                    continue;
                }
                acknowledgements =
                [
                    new SubscriptionAcknowledgement
                    {
                        SubscriptionId = subscriptionId,
                        SequenceNumber = message.SequenceNumber
                    }
                ];
                foreach (ExtensionObject notification in message.NotificationData)
                {
                    if (notification.TryGetValue(out DataChangeNotification? dataChange) && dataChange != null)
                    {
                        changes.AddRange(dataChange.MonitoredItems);
                    }
                }
                if (stopWhen != null && stopWhen(changes))
                {
                    break;
                }
            }
            return (changes, keepAlives);
        }

        /// <summary>
        /// Deletes a subscription.
        /// </summary>
        public static async Task DeleteSubscriptionAsync(ClientSession session, uint subscriptionId, CancellationToken ct)
        {
            DeleteSubscriptionsResponse response = await session.DeleteSubscriptionsAsync(null, [subscriptionId], ct)
                .ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True);
        }

        /// <summary>
        /// Decodes the RedundantServerArray value.
        /// </summary>
        public static List<RedundantServerDataType> DecodeRedundantServerArray(Variant value)
        {
            var servers = new List<RedundantServerDataType>();
            if (value.TryGetValue(out ArrayOf<ExtensionObject> extensionObjects))
            {
                foreach (ExtensionObject extensionObject in extensionObjects)
                {
                    if (extensionObject.TryGetValue(out RedundantServerDataType? server) && server != null)
                    {
                        servers.Add(server);
                    }
                }
            }
            return servers;
        }
    }
}
