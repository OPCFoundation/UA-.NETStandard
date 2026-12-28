// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// A raw provider with one variable that reports its values to the monitored items itself.
    /// </summary>
    public sealed class PushingNodeProvider : IMonitoringNodeProvider
    {
        public const string NamespaceUri = "urn:opcfoundation.org:tests:providers:pushing";

        public IReadOnlyList<string> NamespaceUris => [NamespaceUri];

        /// <summary>The variable.</summary>
        public NodeId Sensor { get; private set; }

        /// <summary>A change to the metadata of the variable.</summary>
        public Action<NodeMetadata>? Overlay { get; set; }

        /// <summary>Holds back the metadata while it is set.</summary>
        public Task? MetadataGate { get; set; }

        /// <summary>The value the provider reports while it creates an item.</summary>
        public double FirstValue { get; set; }

        /// <summary>Reports a value to every item.</summary>
        public void Push(double value)
        {
            foreach (MonitoredItem item in m_items.Values)
            {
                item.DataChangeItem!.QueueValue(new DataValue(Variant.From(value)), null);
            }
        }

        public ValueTask StartAsync(
            INodeProviderContext context, ExternalReferences references, CancellationToken cancellationToken)
        {
            m_context = context;
            Sensor = new NodeId("Sensor", (ushort)context.NamespaceUris.GetIndexOrAppend(NamespaceUri));
            return default;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            return default;
        }

        public ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            return new ValueTask<NodeHandle?>(
                nodeId == Sensor ? new NodeHandle { NodeId = nodeId, Validated = true } : null);
        }

        public async ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            if (MetadataGate is { } gate)
            {
                await gate.ConfigureAwait(false);
            }
            var metadata = new NodeMetadata(handle, handle.NodeId)
            {
                NodeClass = NodeClass.Variable,
                BrowseName = new QualifiedName("Sensor", Sensor.NamespaceIndex),
                DisplayName = new LocalizedText("Sensor"),
                TypeDefinition = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead
            };
            Overlay?.Invoke(metadata);
            return metadata;
        }

        public ValueTask<IReadOnlyList<ProviderReference>> GetReferencesAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            return new ValueTask<IReadOnlyList<ProviderReference>>([]);
        }

        public ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (ReadOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadAttributeIdInvalid);
            }
            return default;
        }

        public ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            IAsyncNodeManager host = m_context.AddressSpace.Providers
                .First(manager => manager.NamespaceUris.Contains(NamespaceUri));
            foreach (MonitoredItemCreateOperation operation in operations.Span)
            {
                MonitoringParameters parameters = operation.Request.RequestedParameters;
                var item = MonitoredItem.Create(
                    m_context.DefaultSystemContext.Server,
                    host,
                    operation.Handle!,
                    subscriptionId,
                    monitoredItemIdFactory.GetNextId(),
                    operation.Request.ItemToMonitor,
                    context.DiagnosticsMask,
                    timestampsToReturn,
                    operation.Request.MonitoringMode,
                    parameters.ClientHandle,
                    originalFilter: null,
                    filterToUse: null,
                    range: null,
                    samplingInterval: 0,
                    parameters.QueueSize,
                    parameters.DiscardOldest,
                    sourceSamplingInterval: 0);
                item.DataChangeItem!.QueueValue(new DataValue(Variant.From(FirstValue)), null);
                m_items[item.Id] = item;
                operation.SetResult(item);
            }
            return default;
        }

        public ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            foreach (MonitoredItemOperation operation in operations.Span)
            {
                m_items.TryRemove(operation.MonitoredItem.Id, out _);
                operation.SetError(ServiceResult.Good);
            }
            return default;
        }

        public ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions options,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        private readonly ConcurrentDictionary<uint, MonitoredItem> m_items = new();
        private INodeProviderContext m_context = null!;
    }
}
