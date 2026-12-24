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
        internal static async ValueTask<(DeleteMonitoredItemsResponse Response, ComplexTypeDeliveryException? Error)>
            DeleteAsync(
                IMonitoredItemServiceSetClientMethods services,
                uint id,
                ArrayOf<uint> monitoredItemIds,
                CancellationToken ct)
        {
            try
            {
                return (await services.DeleteMonitoredItemsAsync(null, id, monitoredItemIds, ct)
                    .ConfigureAwait(false), null);
            }
            catch (ComplexTypeDeliveryException ex) when (ex.Response is DeleteMonitoredItemsResponse received)
            {
                return (received, ex);
            }
        }

        /// <summary>
        /// Retains issued identifiers and revised settings even when a filter failed to decode.
        /// </summary>
        internal static async ValueTask<(CreateMonitoredItemsResponse Response, ComplexTypeDeliveryException? Error)>
            CreateAsync(IMonitoredItemServiceSetClientMethods services, uint id, TimestampsToReturn timestamps,
                ArrayOf<MonitoredItemCreateRequest> requests, CancellationToken ct)
        {
            try
            {
                return (await services.CreateMonitoredItemsAsync(null, id, timestamps, requests, ct)
                    .ConfigureAwait(false), null);
            }
            catch (ComplexTypeDeliveryException ex) when (ex.Response is CreateMonitoredItemsResponse received)
            {
                var results = new MonitoredItemCreateResult[received.Results.Count];
                for (int i = 0; i < results.Length; i++)
                {
                    MonitoredItemCreateResult result = received.Results[i];
                    results[i] = new MonitoredItemCreateResult
                    {
                        StatusCode = result.StatusCode,
                        MonitoredItemId = result.MonitoredItemId,
                        RevisedSamplingInterval = result.RevisedSamplingInterval,
                        RevisedQueueSize = result.RevisedQueueSize
                    };
                }
                return (new CreateMonitoredItemsResponse
                {
                    ResponseHeader = received.ResponseHeader,
                    DiagnosticInfos = received.DiagnosticInfos,
                    Results = results
                }, ex);
            }
        }

        /// <summary>
        /// Retains revised settings without replaying a completed modification.
        /// </summary>
        internal static async ValueTask<(ModifyMonitoredItemsResponse Response, ComplexTypeDeliveryException? Error)>
            ModifyAsync(IMonitoredItemServiceSetClientMethods services, uint id, TimestampsToReturn timestamps,
                ArrayOf<MonitoredItemModifyRequest> requests, CancellationToken ct)
        {
            try
            {
                return (await services.ModifyMonitoredItemsAsync(null, id, timestamps, requests, ct)
                    .ConfigureAwait(false), null);
            }
            catch (ComplexTypeDeliveryException ex) when (ex.Response is ModifyMonitoredItemsResponse received)
            {
                var results = new MonitoredItemModifyResult[received.Results.Count];
                for (int i = 0; i < results.Length; i++)
                {
                    MonitoredItemModifyResult result = received.Results[i];
                    results[i] = new MonitoredItemModifyResult
                    {
                        StatusCode = result.StatusCode,
                        RevisedSamplingInterval = result.RevisedSamplingInterval,
                        RevisedQueueSize = result.RevisedQueueSize
                    };
                }
                return (new ModifyMonitoredItemsResponse
                {
                    ResponseHeader = received.ResponseHeader,
                    DiagnosticInfos = received.DiagnosticInfos,
                    Results = results
                }, ex);
            }
        }
    }
}
