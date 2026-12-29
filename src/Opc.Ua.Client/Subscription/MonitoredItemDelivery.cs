// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Separates the server's completed change from local filter delivery. Only the
    /// exception carries a failed response's application values, never the item cache.
    /// </summary>
    internal static class MonitoredItemDelivery
    {
        /// <summary>
        /// Returns the server's deletion statuses even if a response header could not be delivered.
        /// </summary>
        internal static ValueTask<(DeleteMonitoredItemsResponse Response, ComplexTypeDeliveryException? Error)>
            DeleteAsync(
                IMonitoredItemServiceSetClientMethods services,
                uint id,
                ArrayOf<uint> monitoredItemIds,
                CancellationToken ct)
        {
            return SubscriptionServiceDelivery.ReceiveAsync(
                () => services.DeleteMonitoredItemsAsync(null, id, monitoredItemIds, ct));
        }

        /// <summary>
        /// Retains issued identifiers and revised settings even when a filter failed to decode.
        /// </summary>
        internal static ValueTask<(CreateMonitoredItemsResponse Response, ComplexTypeDeliveryException? Error)>
            CreateAsync(IMonitoredItemServiceSetClientMethods services, uint id, TimestampsToReturn timestamps,
                ArrayOf<MonitoredItemCreateRequest> requests, CancellationToken ct)
        {
            return SubscriptionServiceDelivery.ReceiveAsync(
                () => services.CreateMonitoredItemsAsync(null, id, timestamps, requests, ct),
                static received => new CreateMonitoredItemsResponse
                {
                    ResponseHeader = received.ResponseHeader,
                    DiagnosticInfos = received.DiagnosticInfos,
                    Results = received.Results.ConvertAll(static result => new MonitoredItemCreateResult
                    {
                        StatusCode = result.StatusCode,
                        MonitoredItemId = result.MonitoredItemId,
                        RevisedSamplingInterval = result.RevisedSamplingInterval,
                        RevisedQueueSize = result.RevisedQueueSize
                    })
                });
        }

        /// <summary>
        /// Retains revised settings without replaying a completed modification.
        /// </summary>
        internal static ValueTask<(ModifyMonitoredItemsResponse Response, ComplexTypeDeliveryException? Error)>
            ModifyAsync(IMonitoredItemServiceSetClientMethods services, uint id, TimestampsToReturn timestamps,
                ArrayOf<MonitoredItemModifyRequest> requests, CancellationToken ct)
        {
            return SubscriptionServiceDelivery.ReceiveAsync(
                () => services.ModifyMonitoredItemsAsync(null, id, timestamps, requests, ct),
                static received => new ModifyMonitoredItemsResponse
                {
                    ResponseHeader = received.ResponseHeader,
                    DiagnosticInfos = received.DiagnosticInfos,
                    Results = received.Results.ConvertAll(static result => new MonitoredItemModifyResult
                    {
                        StatusCode = result.StatusCode,
                        RevisedSamplingInterval = result.RevisedSamplingInterval,
                        RevisedQueueSize = result.RevisedQueueSize
                    })
                });
        }
    }
}
