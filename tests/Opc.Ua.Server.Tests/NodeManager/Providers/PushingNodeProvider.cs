// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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

        /// <summary>The EURange property of the variable; it has none while this is not set.</summary>
        public Range? EURange { get; set; }

        /// <summary>A change to the metadata of the variable.</summary>
        public Action<NodeMetadata>? Overlay { get; set; }

        /// <summary>Holds back the metadata while it is set.</summary>
        public Task? MetadataGate { get; set; }

        /// <summary>The value the provider reports while it creates an item.</summary>
        public double FirstValue { get; set; }

        /// <summary>Runs after the provider reported the first value of an item.</summary>
        public Action? AfterFirstValue { get; set; }

        /// <summary>The sampling interval of the items it creates.</summary>
        public double SamplingInterval { get; set; }

        /// <summary>Reports a value to every item.</summary>
        public void Push(double value)
        {
            Push(Variant.From(value));
        }

        /// <summary>Reports a value to every item.</summary>
        public void Push(Variant value)
        {
            foreach (ISampledDataChangeMonitoredItem item in m_items.Values)
            {
                item.QueueValue(new DataValue(value), null);
            }
        }

        public ValueTask StartAsync(
            INodeProviderContext context, ExternalReferences references, CancellationToken cancellationToken)
        {
            Sensor = new NodeId("Sensor", (ushort)context.NamespaceUris.GetIndexOrAppend(NamespaceUri));
            m_range = new NodeId("Sensor.EURange", Sensor.NamespaceIndex);
            return default;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            return default;
        }

        public ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            return new ValueTask<NodeHandle?>(
                nodeId == Sensor || nodeId == m_range ? new NodeHandle { NodeId = nodeId, Validated = true } : null);
        }

        public async ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            if (handle.NodeId == m_range)
            {
                return new NodeMetadata(handle, handle.NodeId)
                {
                    NodeClass = NodeClass.Variable,
                    BrowseName = QualifiedName.From(BrowseNames.EURange),
                    DisplayName = new LocalizedText(BrowseNames.EURange),
                    TypeDefinition = VariableTypeIds.PropertyType,
                    DataType = DataTypeIds.Range,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead
                };
            }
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
            return new ValueTask<IReadOnlyList<ProviderReference>>(
                EURange != null && handle.NodeId == Sensor
                    ? [new ProviderReference(ReferenceTypeIds.HasProperty, false, m_range)]
                    : []);
        }

        public ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (ReadOperation operation in operations.Span)
            {
                if (operation.Request.NodeId == m_range && operation.Request.AttributeId == Attributes.Value)
                {
                    operation.SetResult(new DataValue(Variant.FromStructure(EURange!)));
                    continue;
                }
                operation.SetError(StatusCodes.BadAttributeIdInvalid);
            }
            return default;
        }

        public ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            IProviderMonitoredItemFactory items,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            CancellationToken cancellationToken)
        {
            foreach (MonitoredItemCreateOperation operation in operations.Span)
            {
                ISampledDataChangeMonitoredItem item = items.Create(
                    operation, SamplingInterval, operation.Request.RequestedParameters.QueueSize);
                item.QueueValue(new DataValue(Variant.From(FirstValue)), null);
                AfterFirstValue?.Invoke();
                m_items[item.Id] = item;
            }
            return default;
        }

        public ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            foreach (MonitoredItemModifyOperation operation in operations.Span)
            {
                MonitoringParameters parameters = operation.Request.RequestedParameters;
                _ = parameters.Filter.TryGetValue(out MonitoringFilter? filter);
                operation.SetError(m_items[operation.MonitoredItem.Id].ModifyAttributes(
                    context.DiagnosticsMask,
                    timestampsToReturn,
                    parameters.ClientHandle,
                    filter!,
                    filter!,
                    null!,
                    SamplingInterval,
                    parameters.QueueSize,
                    parameters.DiscardOldest));
            }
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
            foreach (MonitoredItemOperation operation in operations.Span)
            {
                ((ISampledDataChangeMonitoredItem)operation.MonitoredItem).SetMonitoringMode(monitoringMode);
                operation.SetError(ServiceResult.Good);
            }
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

        private NodeId m_range;
        private readonly ConcurrentDictionary<uint, ISampledDataChangeMonitoredItem> m_items = new();
    }
}
