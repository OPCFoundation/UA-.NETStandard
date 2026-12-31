// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.Client.Subscriptions.MonitoredItems;

namespace Opc.Ua.Client
{
    /// <summary>
    /// The current status of monitored item.
    /// </summary>
    public sealed record class MonitoredItemStatus : IMonitoredItemFilterResult
    {
        /// <summary>
        /// The identifier assigned by the server.
        /// </summary>
        public uint Id { get; set; }

        /// <summary>
        /// Whether the item has been created on the server.
        /// </summary>
        public bool Created => Id != 0;

        /// <inheritdoc/>
        public ExtensionObject RawFilterResult { get; private set; }

        /// <inheritdoc/>
        public ComplexTypeDeliveryException? FilterResultError { get; internal set; }

        /// <summary>
        /// Whether a create request has been sent to the server but not yet completed.
        /// This flag is used to prevent duplicate creation requests in multi-threaded scenarios.
        /// </summary>
        internal bool Creating { get; set; }

        /// <summary>
        /// Any error condition associated with the monitored item.
        /// </summary>
        public ServiceResult? Error { get; private set; }

        /// <summary>
        /// The node id being monitored.
        /// </summary>
        public NodeId NodeId { get; private set; } = NodeId.Null;

        /// <summary>
        /// The attribute being monitored.
        /// </summary>
        public uint AttributeId { get; private set; } = Attributes.Value;

        /// <summary>
        /// The range of array indexes to being monitored.
        /// </summary>
        public string? IndexRange { get; private set; }

        /// <summary>
        /// The encoding to use when returning notifications.
        /// </summary>
        public QualifiedName DataEncoding { get; private set; } = QualifiedName.Null;

        /// <summary>
        /// The monitoring mode.
        /// </summary>
        public MonitoringMode MonitoringMode { get; private set; } = MonitoringMode.Disabled;

        /// <summary>
        /// The identifier assigned by the client.
        /// </summary>
        public uint ClientHandle { get; private set; }

        /// <summary>
        /// The sampling interval.
        /// </summary>
        public double SamplingInterval { get; private set; }

        /// <summary>
        /// The filter to use to select values to return.
        /// </summary>
        public MonitoringFilter? Filter { get; private set; }

        /// <summary>
        /// The current filter result or the last accepted result after an empty rejection.
        /// A local delivery error is reported separately instead of exposing a stale value.
        /// </summary>
        public MonitoringFilterResult? FilterResult
        {
            get => FilterResultError == null ? field : null;
            private set;
        }

        /// <summary>
        /// The length of the queue used to buffer values.
        /// </summary>
        public uint QueueSize { get; private set; }

        /// <summary>
        /// Whether to discard the oldest entries in the queue when it is full.
        /// </summary>
        public bool DiscardOldest { get; private set; } = true;

        /// <summary>
        /// Updates the monitoring mode.
        /// </summary>
        public void SetMonitoringMode(MonitoringMode monitoringMode)
        {
            MonitoringMode = monitoringMode;
        }

        /// <summary>
        /// Updates the object with the results of a translate browse paths request.
        /// </summary>
        internal void SetResolvePathResult(ServiceResult? error)
        {
            Error = error;
        }

        /// <summary>
        /// Restores known target metadata without fabricating a service result.
        /// </summary>
        internal void RestoreTarget(NodeId nodeId)
        {
            NodeId = nodeId;
        }

        /// <summary>
        /// Updates the object with the results of a create monitored item request.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is <c>null</c>.</exception>
        internal void SetCreateResult(
            MonitoredItemCreateRequest request,
            MonitoredItemCreateResult result,
            ServiceResult? error)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (result == null)
            {
                throw new ArgumentNullException(nameof(result));
            }

            NodeId = request.ItemToMonitor.NodeId;
            AttributeId = request.ItemToMonitor.AttributeId;
            IndexRange = request.ItemToMonitor.IndexRange;
            DataEncoding = request.ItemToMonitor.DataEncoding;
            MonitoringMode = request.MonitoringMode;
            ClientHandle = request.RequestedParameters.ClientHandle;
            SamplingInterval = request.RequestedParameters.SamplingInterval;
            QueueSize = request.RequestedParameters.QueueSize;
            DiscardOldest = request.RequestedParameters.DiscardOldest;
            Filter = null;
            SetFilterResult(result.FilterResult);
            m_acceptedFilterResult = ServiceResult.IsGood(error) ? FilterResult : null;
            Error = error;

            if (request.RequestedParameters.Filter.TryGetValue(out MonitoringFilter? filter))
            {
                Filter = CoreUtils.Clone(filter);
            }

            if (ServiceResult.IsGood(error))
            {
                Id = result.MonitoredItemId;
                SamplingInterval = result.RevisedSamplingInterval;
                QueueSize = result.RevisedQueueSize;
            }

            // Clear the Creating flag now that the create operation is complete
            Creating = false;
        }

        /// <summary>
        /// Updates the object with the results of a transfer monitored item request.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItem"/> is <c>null</c>.</exception>
        internal void SetTransferResult(MonitoredItem monitoredItem)
        {
            if (monitoredItem == null)
            {
                throw new ArgumentNullException(nameof(monitoredItem));
            }

            NodeId = monitoredItem.ResolvedNodeId;
            AttributeId = monitoredItem.AttributeId;
            IndexRange = monitoredItem.IndexRange;
            DataEncoding = monitoredItem.Encoding;
            MonitoringMode = monitoredItem.MonitoringMode;
            ClientHandle = monitoredItem.ClientHandle;
            SamplingInterval = monitoredItem.SamplingIntervalMilliseconds;
            QueueSize = monitoredItem.QueueSize;
            DiscardOldest = monitoredItem.DiscardOldest;
            Filter = null;
            FilterResult = null;
            m_acceptedFilterResult = null;
            RawFilterResult = default;
            FilterResultError = null;

            if (monitoredItem.Filter != null)
            {
                Filter = CoreUtils.Clone(monitoredItem.Filter);
            }
        }

        /// <summary>
        /// Updates the object with the results of a modify monitored item request.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is <c>null</c>.</exception>
        internal void SetModifyResult(
            MonitoredItemModifyRequest request,
            MonitoredItemModifyResult result,
            ServiceResult? error)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (result == null)
            {
                throw new ArgumentNullException(nameof(result));
            }

            Error = error;

            if (ServiceResult.IsGood(error) || !result.FilterResult.IsNull)
            {
                SetFilterResult(result.FilterResult);
            }
            else
            {
                // No new result: retain the accepted filter but discard prior response diagnostics.
                FilterResult = m_acceptedFilterResult;
                RawFilterResult = default;
                FilterResultError = null;
            }
            if (ServiceResult.IsGood(error))
            {
                m_acceptedFilterResult = FilterResult;
                ClientHandle = request.RequestedParameters.ClientHandle;
                SamplingInterval = request.RequestedParameters.SamplingInterval;
                QueueSize = request.RequestedParameters.QueueSize;
                DiscardOldest = request.RequestedParameters.DiscardOldest;
                Filter = null;
                if (request.RequestedParameters.Filter.TryGetValue(out MonitoringFilter? filter))
                {
                    Filter = CoreUtils.Clone(filter);
                }

                SamplingInterval = result.RevisedSamplingInterval;
                QueueSize = result.RevisedQueueSize;
            }
        }

        /// <summary>
        /// Updates the object with the results of a delete item request.
        /// </summary>
        internal void SetDeleteResult(ServiceResult? error)
        {
            if (ServiceResult.IsGood(error) || error?.StatusCode == StatusCodes.BadMonitoredItemIdInvalid)
            {
                Id = 0;
                NodeId = NodeId.Null;
                m_acceptedFilterResult = null;
                FilterResult = null;
                RawFilterResult = default;
                FilterResultError = null;
            }
            Error = error;
        }

        /// <summary>
        /// Sets the error state for the monitored item status.
        /// </summary>
        internal void SetError(ServiceResult error)
        {
            Error = error;
        }

        private void SetFilterResult(ExtensionObject result)
        {
            FilterResultError = null;
            FilterResult = result.TryGetValue(out MonitoringFilterResult? filterResult)
                ? CoreUtils.Clone(filterResult) : null;
            RawFilterResult = FilterResult == null ? result : default;
        }

        private MonitoringFilterResult? m_acceptedFilterResult;
    }
}
