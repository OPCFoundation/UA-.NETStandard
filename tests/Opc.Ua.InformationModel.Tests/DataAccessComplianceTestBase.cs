// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Shared helpers for the Data Access compliance tests (test suite 3335):
    /// Read / Write / Browse / TranslateBrowsePath wrappers, type hierarchy
    /// checks, an address space scan for type instances and raw
    /// subscription helpers.
    /// </summary>
    public abstract class DataAccessComplianceTestBase : TestFixture
    {
        /// <summary>
        /// The scalar AnalogItemType variables of the reference server with
        /// their built-in type. AnalogItemType is a subtype of BaseAnalogType.
        /// </summary>
        protected static readonly (string Id, BuiltInType Type)[] AnalogScalarNodes =
        [
            ("DataAccess_AnalogType_SByte", BuiltInType.SByte),
            ("DataAccess_AnalogType_Byte", BuiltInType.Byte),
            ("DataAccess_AnalogType_Int16", BuiltInType.Int16),
            ("DataAccess_AnalogType_UInt16", BuiltInType.UInt16),
            ("DataAccess_AnalogType_Int32", BuiltInType.Int32),
            ("DataAccess_AnalogType_UInt32", BuiltInType.UInt32),
            ("DataAccess_AnalogType_Int64", BuiltInType.Int64),
            ("DataAccess_AnalogType_UInt64", BuiltInType.UInt64),
            ("DataAccess_AnalogType_Float", BuiltInType.Float),
            ("DataAccess_AnalogType_Double", BuiltInType.Double)
        ];

        /// <summary>
        /// The array AnalogItemType variables of the reference server.
        /// </summary>
        protected static readonly string[] AnalogArrayNodes =
        [
            "DataAccess_AnalogType_Array_Byte",
            "DataAccess_AnalogType_Array_Double",
            "DataAccess_AnalogType_Array_Float",
            "DataAccess_AnalogType_Array_Int16",
            "DataAccess_AnalogType_Array_Int32",
            "DataAccess_AnalogType_Array_SByte",
            "DataAccess_AnalogType_Array_UInt16",
            "DataAccess_AnalogType_Array_UInt32"
        ];

        /// <summary>
        /// Resolves a string identifier of the reference server namespace.
        /// </summary>
        protected NodeId Ref(string identifier)
        {
            return ToNodeId(new ExpandedNodeId(
                identifier, Constants.ReferenceServerNamespaceUri));
        }

        /// <summary>
        /// Reads several attributes in a single Read call.
        /// </summary>
        protected async Task<IList<DataValue>> ReadManyAsync(
            IList<(NodeId NodeId, uint AttributeId)> items)
        {
            var nodesToRead = new ReadValueId[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                nodesToRead[i] = new ReadValueId
                {
                    NodeId = items[i].NodeId,
                    AttributeId = items[i].AttributeId
                };
            }

            ReadResponse response = await Session.ReadAsync(
                null, 0, TimestampsToReturn.Both,
                nodesToRead.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(items.Count));
            var results = new List<DataValue>(items.Count);
            foreach (DataValue dv in response.Results)
            {
                results.Add(dv);
            }
            return results;
        }

        /// <summary>
        /// Reads one attribute of one node.
        /// </summary>
        protected async Task<DataValue> ReadAsync(
            NodeId nodeId, uint attributeId = Attributes.Value)
        {
            IList<DataValue> results = await ReadManyAsync(
                [(nodeId, attributeId)]).ConfigureAwait(false);
            return results[0];
        }

        /// <summary>
        /// Reads the Value of a node and asserts the read succeeded.
        /// </summary>
        protected async Task<Variant> ReadGoodValueAsync(NodeId nodeId)
        {
            DataValue dv = await ReadAsync(nodeId).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(dv.StatusCode), Is.True,
                $"Read of {nodeId} returned {dv.StatusCode}.");
            return dv.WrappedValue;
        }

        /// <summary>
        /// Writes the Value attribute of several nodes in one Write call.
        /// </summary>
        protected async Task<IList<StatusCode>> WriteManyAsync(
            IList<(NodeId NodeId, Variant Value)> items)
        {
            var nodesToWrite = new WriteValue[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                nodesToWrite[i] = new WriteValue
                {
                    NodeId = items[i].NodeId,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(items[i].Value)
                };
            }

            WriteResponse response = await Session.WriteAsync(
                null, nodesToWrite.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(items.Count));
            var results = new List<StatusCode>(items.Count);
            foreach (StatusCode sc in response.Results)
            {
                results.Add(sc);
            }
            return results;
        }

        /// <summary>
        /// Writes the Value attribute of one node.
        /// </summary>
        protected async Task<StatusCode> WriteAsync(NodeId nodeId, Variant value)
        {
            IList<StatusCode> results = await WriteManyAsync(
                [(nodeId, value)]).ConfigureAwait(false);
            return results[0];
        }

        /// <summary>
        /// Browses all references of a node in the given direction,
        /// following continuation points.
        /// </summary>
        protected async Task<List<ReferenceDescription>> BrowseAllAsync(
            NodeId nodeId,
            BrowseDirection direction,
            NodeId referenceTypeId = default,
            bool includeSubtypes = true)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null, null, 0,
                new BrowseDescription[]
                {
                    new() {
                        NodeId = nodeId,
                        BrowseDirection = direction,
                        ReferenceTypeId = referenceTypeId.IsNull
                            ? ReferenceTypeIds.References
                            : referenceTypeId,
                        IncludeSubtypes = includeSubtypes,
                        NodeClassMask = 0,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                $"Browse of {nodeId} returned {response.Results[0].StatusCode}.");

            var references = new List<ReferenceDescription>();
            foreach (ReferenceDescription rd in response.Results[0].References)
            {
                references.Add(rd);
            }

            ByteString cp = response.Results[0].ContinuationPoint;
            for (int i = 0; !cp.IsEmpty && i < 1000; i++)
            {
                BrowseNextResponse next = await Session.BrowseNextAsync(
                    null, false,
                    new ByteString[] { cp }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(next.Results[0].StatusCode), Is.True);
                foreach (ReferenceDescription rd in next.Results[0].References)
                {
                    references.Add(rd);
                }
                cp = next.Results[0].ContinuationPoint;
            }

            return references;
        }

        /// <summary>
        /// Resolves a property (or other child) of a node through
        /// TranslateBrowsePathsToNodeIds. Returns a null NodeId when the
        /// path does not resolve (BadNoMatch).
        /// </summary>
        protected async Task<NodeId> TranslateChildAsync(NodeId nodeId, string browseName)
        {
            IList<NodeId> results = await TranslateChildrenAsync(
                [(nodeId, browseName)]).ConfigureAwait(false);
            return results[0];
        }

        /// <summary>
        /// Resolves several (node, child browse name) paths in one
        /// TranslateBrowsePathsToNodeIds call. Unresolved paths must
        /// report BadNoMatch and yield a null NodeId.
        /// </summary>
        protected async Task<IList<NodeId>> TranslateChildrenAsync(
            IList<(NodeId NodeId, string BrowseName)> paths)
        {
            var browsePaths = new BrowsePath[paths.Count];
            for (int i = 0; i < paths.Count; i++)
            {
                browsePaths[i] = new BrowsePath
                {
                    StartingNode = paths[i].NodeId,
                    RelativePath = new RelativePath
                    {
                        Elements = new RelativePathElement[]
                        {
                            new() {
                                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                                IsInverse = false,
                                IncludeSubtypes = true,
                                TargetName = new QualifiedName(paths[i].BrowseName, 0)
                            }
                        }.ToArrayOf()
                    }
                };
            }

            TranslateBrowsePathsToNodeIdsResponse response =
                await Session.TranslateBrowsePathsToNodeIdsAsync(
                    null, browsePaths.ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(paths.Count));
            var results = new List<NodeId>(paths.Count);
            for (int i = 0; i < paths.Count; i++)
            {
                BrowsePathResult result = response.Results[i];
                if (result.StatusCode == StatusCodes.BadNoMatch)
                {
                    results.Add(NodeId.Null);
                    continue;
                }
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True,
                    $"TranslateBrowsePath {paths[i].NodeId}/{paths[i].BrowseName} " +
                    $"returned {result.StatusCode}.");
                Assert.That(result.Targets.Count, Is.EqualTo(1),
                    $"{paths[i].NodeId}/{paths[i].BrowseName} must resolve to one target.");
                Assert.That(result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                results.Add(ExpandedNodeId.ToNodeId(
                    result.Targets[0].TargetId, Session.NamespaceUris));
            }
            return results;
        }

        /// <summary>
        /// Resolves a property of a node and asserts that it exists.
        /// </summary>
        protected async Task<NodeId> RequireChildAsync(NodeId nodeId, string browseName)
        {
            NodeId childId = await TranslateChildAsync(nodeId, browseName).ConfigureAwait(false);
            Assert.That(childId.IsNull, Is.False,
                $"{nodeId} must have the child {browseName}.");
            return childId;
        }

        /// <summary>
        /// Returns the supertype (inverse HasSubtype target) of a type node.
        /// </summary>
        protected async Task<NodeId> GetSupertypeAsync(NodeId typeId)
        {
            List<ReferenceDescription> refs = await BrowseAllAsync(
                typeId, BrowseDirection.Inverse, ReferenceTypeIds.HasSubtype, false)
                .ConfigureAwait(false);
            Assert.That(refs, Has.Count.EqualTo(1),
                $"Type {typeId} must have exactly one supertype.");
            return ExpandedNodeId.ToNodeId(refs[0].NodeId, Session.NamespaceUris);
        }

        /// <summary>
        /// Asserts the supertype chain of a type, starting with the type itself.
        /// </summary>
        protected async Task AssertTypeHierarchyAsync(params NodeId[] chain)
        {
            DataValue nodeClass = await ReadAsync(chain[0], Attributes.NodeClass)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(nodeClass.StatusCode), Is.True,
                $"Type {chain[0]} must exist in the address space.");
            Assert.That(nodeClass.WrappedValue.GetInt32(),
                Is.EqualTo((int)NodeClass.VariableType));

            for (int i = 0; i < chain.Length - 1; i++)
            {
                NodeId supertype = await GetSupertypeAsync(chain[i]).ConfigureAwait(false);
                Assert.That(supertype, Is.EqualTo(chain[i + 1]),
                    $"Supertype of {chain[i]} must be {chain[i + 1]}.");
            }
        }

        /// <summary>
        /// Returns the direct subtypes of a type.
        /// </summary>
        protected async Task<List<NodeId>> GetSubtypesAsync(NodeId typeId)
        {
            List<ReferenceDescription> refs = await BrowseAllAsync(
                typeId, BrowseDirection.Forward, ReferenceTypeIds.HasSubtype, false)
                .ConfigureAwait(false);
            var result = new List<NodeId>();
            foreach (ReferenceDescription rd in refs)
            {
                result.Add(ExpandedNodeId.ToNodeId(rd.NodeId, Session.NamespaceUris));
            }
            return result;
        }

        /// <summary>
        /// Returns the type and all its subtypes (recursive).
        /// </summary>
        protected async Task<HashSet<NodeId>> GetTypeAndSubtypesAsync(NodeId typeId)
        {
            var result = new HashSet<NodeId> { typeId };
            var queue = new Queue<NodeId>();
            queue.Enqueue(typeId);
            while (queue.Count > 0)
            {
                foreach (NodeId sub in await GetSubtypesAsync(queue.Dequeue()).ConfigureAwait(false))
                {
                    if (result.Add(sub))
                    {
                        queue.Enqueue(sub);
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Asserts that a type declares a Property with the given browse
        /// name, modelling rule, DataType and ValueRank.
        /// </summary>
        protected async Task AssertTypePropertyAsync(
            NodeId typeId,
            string browseName,
            NodeId modellingRule,
            NodeId dataType,
            int valueRank = ValueRanks.Scalar)
        {
            List<ReferenceDescription> refs = await BrowseAllAsync(
                typeId, BrowseDirection.Forward, ReferenceTypeIds.HasProperty, false)
                .ConfigureAwait(false);
            ReferenceDescription? property = refs.Find(r => r.BrowseName.Name == browseName);
            Assert.That(property, Is.Not.Null,
                $"Type {typeId} must declare the Property {browseName}.");
            NodeId propertyId = ExpandedNodeId.ToNodeId(property!.NodeId, Session.NamespaceUris);
            Assert.That(property.NodeClass, Is.EqualTo(NodeClass.Variable));
            Assert.That(
                ExpandedNodeId.ToNodeId(property.TypeDefinition, Session.NamespaceUris),
                Is.EqualTo(VariableTypeIds.PropertyType),
                $"{browseName} must be a PropertyType instance.");

            List<ReferenceDescription> rules = await BrowseAllAsync(
                propertyId, BrowseDirection.Forward, ReferenceTypeIds.HasModellingRule, false)
                .ConfigureAwait(false);
            Assert.That(rules, Has.Count.EqualTo(1),
                $"{browseName} must have one modelling rule.");
            Assert.That(
                ExpandedNodeId.ToNodeId(rules[0].NodeId, Session.NamespaceUris),
                Is.EqualTo(modellingRule),
                $"Modelling rule of {browseName} on {typeId}.");

            IList<DataValue> attrs = await ReadManyAsync(
                [(propertyId, Attributes.DataType), (propertyId, Attributes.ValueRank)])
                .ConfigureAwait(false);
            Assert.That(attrs[0].WrappedValue.GetNodeId(), Is.EqualTo(dataType),
                $"DataType of {browseName}.");
            Assert.That(attrs[1].WrappedValue.GetInt32(), Is.EqualTo(valueRank),
                $"ValueRank of {browseName}.");
        }

        /// <summary>
        /// Walks the hierarchical references below a root node and returns
        /// every Variable / Object found with its TypeDefinition.
        /// </summary>
        protected async Task<Dictionary<NodeId, NodeId>> ScanTypeDefinitionsAsync(NodeId root)
        {
            var result = new Dictionary<NodeId, NodeId>();
            var visited = new HashSet<NodeId> { root };
            var queue = new Queue<NodeId>();
            queue.Enqueue(root);
            while (queue.Count > 0 && visited.Count < 20000)
            {
                NodeId current = queue.Dequeue();
                List<ReferenceDescription> refs = await BrowseAllAsync(
                    current, BrowseDirection.Forward,
                    ReferenceTypeIds.HierarchicalReferences, true).ConfigureAwait(false);
                foreach (ReferenceDescription rd in refs)
                {
                    if (rd.NodeId.IsAbsolute)
                    {
                        continue;
                    }
                    NodeId child = ExpandedNodeId.ToNodeId(rd.NodeId, Session.NamespaceUris);
                    if (!visited.Add(child))
                    {
                        continue;
                    }
                    if (rd.NodeClass is NodeClass.Variable or NodeClass.Object)
                    {
                        result[child] = ExpandedNodeId.ToNodeId(
                            rd.TypeDefinition, Session.NamespaceUris);
                        queue.Enqueue(child);
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Asserts that the DataAccess folder tree of the reference server
        /// holds no instance of the type or of any of its subtypes.
        /// </summary>
        protected async Task AssertNoInstancesInDataAccessTreeAsync(NodeId typeId)
        {
            HashSet<NodeId> types = await GetTypeAndSubtypesAsync(typeId).ConfigureAwait(false);
            Dictionary<NodeId, NodeId> nodes = await ScanTypeDefinitionsAsync(Ref("DataAccess"))
                .ConfigureAwait(false);
            Assert.That(nodes, Is.Not.Empty, "The DataAccess folder must not be empty.");
            var instances = new List<NodeId>();
            foreach (KeyValuePair<NodeId, NodeId> entry in nodes)
            {
                if (types.Contains(entry.Value))
                {
                    instances.Add(entry.Key);
                }
            }
            Assert.That(instances, Is.Empty,
                $"The reference server is expected to expose no instance of {typeId}.");
        }

        /// <summary>
        /// Creates a Variant of the given numeric built-in type.
        /// </summary>
        protected static Variant MakeNumber(BuiltInType type, double value)
        {
            return type switch
            {
                BuiltInType.SByte => new Variant((sbyte)value),
                BuiltInType.Byte => new Variant((byte)value),
                BuiltInType.Int16 => new Variant((short)value),
                BuiltInType.UInt16 => new Variant((ushort)value),
                BuiltInType.Int32 => new Variant((int)value),
                BuiltInType.UInt32 => new Variant((uint)value),
                BuiltInType.Int64 => new Variant((long)value),
                BuiltInType.UInt64 => new Variant((ulong)value),
                BuiltInType.Float => new Variant((float)value),
                BuiltInType.Double => new Variant(value),
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
            };
        }

        /// <summary>
        /// Returns the lowest, highest and a middle value of a numeric
        /// built-in type.
        /// </summary>
        protected static Variant[] MinMaxMid(BuiltInType type)
        {
            return type switch
            {
                BuiltInType.SByte => [new Variant(sbyte.MinValue), new Variant(sbyte.MaxValue), new Variant((sbyte)0)],
                BuiltInType.Byte => [new Variant(byte.MinValue), new Variant(byte.MaxValue), new Variant((byte)127)],
                BuiltInType.Int16 => [new Variant(short.MinValue), new Variant(short.MaxValue), new Variant((short)0)],
                BuiltInType.UInt16 => [new Variant(ushort.MinValue), new Variant(ushort.MaxValue), new Variant((ushort)32767)],
                BuiltInType.Int32 => [new Variant(int.MinValue), new Variant(int.MaxValue), new Variant(0)],
                BuiltInType.UInt32 => [new Variant(uint.MinValue), new Variant(uint.MaxValue), new Variant(2147483647u)],
                BuiltInType.Int64 => [new Variant(long.MinValue), new Variant(long.MaxValue), new Variant(0L)],
                BuiltInType.UInt64 => [new Variant(ulong.MinValue), new Variant(ulong.MaxValue), new Variant(9223372036854775807UL)],
                BuiltInType.Float => [new Variant(float.MinValue), new Variant(float.MaxValue), new Variant(0f)],
                BuiltInType.Double => [new Variant(double.MinValue), new Variant(double.MaxValue), new Variant(0d)],
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
            };
        }

        /// <summary>
        /// Reads a Range valued property.
        /// </summary>
        protected async Task<Range> ReadRangeAsync(NodeId propertyId)
        {
            Variant value = await ReadGoodValueAsync(propertyId).ConfigureAwait(false);
            Assert.That(value.TryGetStructure<Range>(out Range? range), Is.True,
                $"{propertyId} must hold a Range.");
            return range!;
        }

        /// <summary>
        /// Creates a reporting subscription with a 100 ms publishing interval.
        /// </summary>
        protected Task<uint> CreateFastSubscriptionAsync()
        {
            return CreateSetupSubscriptionAsync(
                publishingInterval: 100,
                requestedLifetimeCount: 100,
                requestedMaxKeepAliveCount: 10);
        }

        /// <summary>
        /// Deletes a subscription, ignoring errors.
        /// </summary>
        protected async Task DeleteSubscriptionAsync(uint subscriptionId)
        {
            if (subscriptionId == 0)
            {
                return;
            }
            try
            {
                await Session.DeleteSubscriptionsAsync(
                    null,
                    new uint[] { subscriptionId }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // already gone
            }
        }

        /// <summary>
        /// Creates Value monitored items; client handle = index + 1.
        /// </summary>
        protected async Task<IList<MonitoredItemCreateResult>> CreateValueItemsAsync(
            uint subscriptionId,
            IList<NodeId> nodeIds,
            MonitoringFilter? filter = null)
        {
            var requests = new MonitoredItemCreateRequest[nodeIds.Count];
            for (int i = 0; i < nodeIds.Count; i++)
            {
                requests[i] = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId
                    {
                        NodeId = nodeIds[i],
                        AttributeId = Attributes.Value
                    },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = (uint)(i + 1),
                        SamplingInterval = 0,
                        Filter = filter == null ? default : new ExtensionObject(filter),
                        DiscardOldest = true,
                        QueueSize = 10
                    }
                };
            }

            CreateMonitoredItemsResponse response = await Session.CreateMonitoredItemsAsync(
                null, subscriptionId, TimestampsToReturn.Both,
                requests.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(nodeIds.Count));
            var results = new List<MonitoredItemCreateResult>();
            foreach (MonitoredItemCreateResult r in response.Results)
            {
                results.Add(r);
            }
            return results;
        }

        /// <summary>
        /// Publishes until <paramref name="done"/> returns true for the
        /// collected data change notifications of the subscription, or the
        /// timeout elapses. Returns everything collected.
        /// </summary>
        protected async Task<List<MonitoredItemNotification>> PublishUntilAsync(
            uint subscriptionId,
            Func<List<MonitoredItemNotification>, bool> done,
            int timeoutMs = 10_000)
        {
            var collected = new List<MonitoredItemNotification>();
            var acks = new List<SubscriptionAcknowledgement>();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                PublishResponse response = await Session.PublishWithTimeoutAsync(
                    acks.ToArrayOf()).ConfigureAwait(false);
                acks.Clear();
                if (response.SubscriptionId != subscriptionId)
                {
                    continue;
                }
                NotificationMessage message = response.NotificationMessage;
                if (message?.NotificationData != null)
                {
                    if (message.NotificationData.Count > 0)
                    {
                        acks.Add(new SubscriptionAcknowledgement
                        {
                            SubscriptionId = subscriptionId,
                            SequenceNumber = message.SequenceNumber
                        });
                    }
                    foreach (ExtensionObject eo in message.NotificationData)
                    {
                        if (ExtensionObject.ToEncodeable(eo) is DataChangeNotification dcn)
                        {
                            foreach (MonitoredItemNotification n in dcn.MonitoredItems)
                            {
                                collected.Add(n);
                            }
                        }
                    }
                }
                if (done(collected))
                {
                    break;
                }
            }
            return collected;
        }
    }
}
