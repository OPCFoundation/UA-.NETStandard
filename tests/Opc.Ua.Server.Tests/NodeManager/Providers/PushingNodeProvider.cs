// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// A raw provider with one variable that reports its values to the monitored items itself.
    /// </summary>
    public sealed class PushingNodeProvider(string namespaceUri = PushingNodeProvider.NamespaceUri)
        : IMonitoringNodeProvider
    {
        public const string NamespaceUri = "urn:opcfoundation.org:tests:providers:pushing";

        public ArrayOf<string> NamespaceUris => [namespaceUri];

        /// <summary>Completes when the provider is stopped.</summary>
        public Task Stopped => m_stopped.Task;

        /// <summary>The variable.</summary>
        public NodeId Sensor { get; private set; }

        /// <summary>The EURange property of the variable; it has none while this is not set.</summary>
        public Range? EURange { get; set; }

        /// <summary>The property itself.</summary>
        public NodeId RangeId { get; private set; }

        /// <summary>A change to the metadata of the property.</summary>
        public Action<NodeMetadata>? RangeOverlay { get; set; }

        /// <summary>The error of every modification while it is set.</summary>
        public ServiceResult? ModifyError { get; set; }

        /// <summary>Runs instead of the modification of an item while it is set.</summary>
        public Action<ISampledDataChangeMonitoredItem, MonitoredItemModifyOperation>? ModifyOverride { get; set; }

        /// <summary>Runs before the provider modifies the items of a request.</summary>
        public Func<Task>? BeforeModify { get; set; }

        /// <summary>Runs before the provider prepares the transfer of items to another session.</summary>
        public Func<Task>? BeforeTransfer { get; set; }

        /// <summary>Whether values of an item wait for the access check.</summary>
        public bool IsCheckingDelivery =>
            m_items.Values.Any(item => ((DataChangeMonitoredItem)item).IsCheckingDelivery);

        /// <summary>A change to the metadata of the variable.</summary>
        public Action<NodeMetadata>? Overlay { get; set; }

        /// <summary>
        /// What the variable returns for an attribute whose value depends on the user. Reports of such
        /// an attribute only tell that it changed.
        /// </summary>
        public Func<OperationContext, Variant>? UserValue { get; set; }

        /// <summary>The result that goes with <see cref="UserValue"/>, or nothing when it is good.</summary>
        public ServiceResult? UserResult { get; set; }

        /// <summary>Holds back the metadata while it is set.</summary>
        public Task? MetadataGate { get; set; }

        /// <summary>Runs before the provider answers for the metadata of the variable.</summary>
        public Action? BeforeMetadata { get; set; }

        /// <summary>Runs with each answer for the metadata of the variable, before the host gets it.</summary>
        public Func<OperationContext?, NodeMetadata, ValueTask>? BeforeAnswer { get; set; }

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
            Sensor = new NodeId("Sensor", (ushort)context.NamespaceUris.GetIndexOrAppend(namespaceUri));
            RangeId = new NodeId("Sensor.EURange", Sensor.NamespaceIndex);
            return default;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            m_stopped.TrySetResult(true);
            return default;
        }

        public ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            return new ValueTask<NodeHandle?>(
                nodeId == Sensor || nodeId == RangeId ? new NodeHandle { NodeId = nodeId, Validated = true } : null);
        }

        public async ValueTask<NodeMetadata?> GetMetadataAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            if (handle.NodeId == RangeId)
            {
                var range = new NodeMetadata(handle, handle.NodeId)
                {
                    NodeClass = NodeClass.Variable,
                    BrowseName = QualifiedName.From(BrowseNames.EURange),
                    DisplayName = new LocalizedText(BrowseNames.EURange),
                    TypeDefinition = VariableTypeIds.PropertyType,
                    DataType = DataTypeIds.Range,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead
                };
                RangeOverlay?.Invoke(range);
                return range;
            }
            if (MetadataGate is { } gate)
            {
                await gate.ConfigureAwait(false);
            }
            BeforeMetadata?.Invoke();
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
            if (BeforeAnswer is { } answer)
            {
                await answer(context, metadata).ConfigureAwait(false);
            }
            return metadata;
        }

        public ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context, NodeHandle handle, CancellationToken cancellationToken)
        {
            return new ValueTask<ArrayOf<ProviderReference>>(
                EURange != null && handle.NodeId == Sensor
                    ? [new ProviderReference(ReferenceTypeIds.HasProperty, false, RangeId)]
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
                if (operation.Request.NodeId == RangeId && operation.Request.AttributeId == Attributes.Value)
                {
                    operation.SetResult(new DataValue(Variant.FromStructure(EURange!)));
                    continue;
                }
                if (operation.Request.NodeId == Sensor &&
                    UserValue is { } userValue &&
                    MonitoredReadAuthorization.DependsOnUser(operation.Request.AttributeId))
                {
                    operation.SetResult(new DataValue(userValue(context)), UserResult);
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

        public async ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            IProviderMonitoredItemModifier items,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken)
        {
            if (BeforeModify is { } before)
            {
                await before().ConfigureAwait(false);
            }
            foreach (MonitoredItemModifyOperation operation in operations.Span)
            {
                if (ModifyError != null)
                {
                    operation.SetError(ModifyError);
                    continue;
                }
                if (ModifyOverride is { } modify)
                {
                    modify(m_items[operation.MonitoredItem.Id], operation);
                    continue;
                }
                items.Modify(operation, SamplingInterval, operation.Request.RequestedParameters.QueueSize);
            }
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

        public async ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions options,
            CancellationToken cancellationToken = default)
        {
            if (BeforeTransfer is { } before)
            {
                await before().ConfigureAwait(false);
            }
        }

        private readonly ConcurrentDictionary<uint, ISampledDataChangeMonitoredItem> m_items = new();
        private readonly TaskCompletionSource<bool> m_stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
