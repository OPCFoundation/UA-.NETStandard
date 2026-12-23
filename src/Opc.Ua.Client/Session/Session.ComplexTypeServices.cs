// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Applies the delivery policy once per logical request, outside the service batching layer.
    /// </summary>
    public partial class Session
    {
        /// <inheritdoc/>
        public override ValueTask<ReadResponse> ReadAsync(
            RequestHeader? requestHeader, double maxAge, TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.ReadAsync(requestHeader, maxAge, timestampsToReturn, nodesToRead, ct);
            }
            return ExecuteDeliveryAsync(new ReadRequest
            {
                RequestHeader = requestHeader == null ? new RequestHeader() : (RequestHeader)requestHeader.Clone(),
                MaxAge = maxAge,
                TimestampsToReturn = timestampsToReturn,
                NodesToRead = nodesToRead
            }, (r, token) => base.ReadAsync(r.RequestHeader, r.MaxAge, r.TimestampsToReturn, r.NodesToRead, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<WriteResponse> WriteAsync(
            RequestHeader? requestHeader, ArrayOf<WriteValue> nodesToWrite, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.WriteAsync(requestHeader, nodesToWrite, ct);
            }
            return ExecuteDeliveryAsync(new WriteRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                NodesToWrite = nodesToWrite
            }, (r, token) => base.WriteAsync(r.RequestHeader, r.NodesToWrite, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<CallResponse> CallAsync(
            RequestHeader? requestHeader, ArrayOf<CallMethodRequest> methodsToCall, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.CallAsync(requestHeader, methodsToCall, ct);
            }
            return ExecuteDeliveryAsync(new CallRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                MethodsToCall = methodsToCall
            }, (r, token) => base.CallAsync(r.RequestHeader, r.MethodsToCall, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<HistoryReadResponse> HistoryReadAsync(
            RequestHeader? requestHeader, ExtensionObject historyReadDetails, TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints, ArrayOf<HistoryReadValueId> nodesToRead, CancellationToken ct)
        {
            if (m_lazyOptions == null || releaseContinuationPoints)
            {
                return base.HistoryReadAsync(
                    requestHeader, historyReadDetails, timestampsToReturn, releaseContinuationPoints, nodesToRead, ct);
            }
            return ExecuteDeliveryAsync(new HistoryReadRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                HistoryReadDetails = historyReadDetails,
                TimestampsToReturn = timestampsToReturn,
                NodesToRead = nodesToRead
            }, (r, token) => base.HistoryReadAsync(
                r.RequestHeader, r.HistoryReadDetails, r.TimestampsToReturn, false, r.NodesToRead, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<HistoryUpdateResponse> HistoryUpdateAsync(
            RequestHeader? requestHeader, ArrayOf<ExtensionObject> historyUpdateDetails, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.HistoryUpdateAsync(requestHeader, historyUpdateDetails, ct);
            }
            return ExecuteDeliveryAsync(new HistoryUpdateRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                HistoryUpdateDetails = historyUpdateDetails
            }, (r, token) => base.HistoryUpdateAsync(r.RequestHeader, r.HistoryUpdateDetails, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<AddNodesResponse> AddNodesAsync(
            RequestHeader? requestHeader, ArrayOf<AddNodesItem> nodesToAdd, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.AddNodesAsync(requestHeader, nodesToAdd, ct);
            }
            return ExecuteDeliveryAsync(new AddNodesRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                NodesToAdd = nodesToAdd
            }, (r, token) => base.AddNodesAsync(r.RequestHeader, r.NodesToAdd, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            RequestHeader? requestHeader, uint subscriptionId, TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.CreateMonitoredItemsAsync(requestHeader, subscriptionId, timestampsToReturn,
                    itemsToCreate, ct);
            }
            return ExecuteDeliveryAsync(new CreateMonitoredItemsRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                SubscriptionId = subscriptionId,
                TimestampsToReturn = timestampsToReturn,
                ItemsToCreate = itemsToCreate
            }, (r, token) => base.CreateMonitoredItemsAsync(
                r.RequestHeader, r.SubscriptionId, r.TimestampsToReturn, r.ItemsToCreate, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(
            RequestHeader? requestHeader, uint subscriptionId, TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.ModifyMonitoredItemsAsync(requestHeader, subscriptionId, timestampsToReturn,
                    itemsToModify, ct);
            }
            return ExecuteDeliveryAsync(new ModifyMonitoredItemsRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                SubscriptionId = subscriptionId,
                TimestampsToReturn = timestampsToReturn,
                ItemsToModify = itemsToModify
            }, (r, token) => base.ModifyMonitoredItemsAsync(
                r.RequestHeader, r.SubscriptionId, r.TimestampsToReturn, r.ItemsToModify, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<PublishResponse> PublishAsync(
            RequestHeader? requestHeader, ArrayOf<SubscriptionAcknowledgement> subscriptionAcknowledgements,
            CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.PublishAsync(requestHeader, subscriptionAcknowledgements, ct);
            }
            return ExecuteDeliveryAsync(new PublishRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                SubscriptionAcknowledgements = subscriptionAcknowledgements
            }, (r, token) => base.PublishAsync(r.RequestHeader, r.SubscriptionAcknowledgements, token), ct);
        }

        /// <inheritdoc/>
        public override ValueTask<RepublishResponse> RepublishAsync(
            RequestHeader? requestHeader, uint subscriptionId, uint retransmitSequenceNumber, CancellationToken ct)
        {
            if (m_lazyOptions == null)
            {
                return base.RepublishAsync(requestHeader, subscriptionId, retransmitSequenceNumber, ct);
            }
            return ExecuteDeliveryAsync(new RepublishRequest
            {
                RequestHeader = requestHeader ?? new RequestHeader(),
                SubscriptionId = subscriptionId,
                RetransmitSequenceNumber = retransmitSequenceNumber
            }, (r, token) => base.RepublishAsync(
                r.RequestHeader, r.SubscriptionId, r.RetransmitSequenceNumber, token), ct);
        }

        private async ValueTask<TResponse> ExecuteDeliveryAsync<TRequest, TResponse>(
            TRequest request, Func<TRequest, CancellationToken, ValueTask<TResponse>> send, CancellationToken ct)
            where TRequest : class, IServiceRequest
            where TResponse : class, IServiceResponse
        {
            ComplexTypeCoordinator coordinator = GetComplexTypes();
            TRequest prepared = await coordinator.PrepareAsync(request, ct).ConfigureAwait(false);
            if (prepared is CreateMonitoredItemsRequest create)
            {
                coordinator.Prefetch(create.ItemsToCreate);
            }
            TResponse response = await send(prepared, ct).ConfigureAwait(false);
            return await CompleteDeliveryAsync(coordinator, prepared, response, ct).ConfigureAwait(false);
        }

        private async ValueTask<T> CompleteDeliveryAsync<T>(
            ComplexTypeCoordinator coordinator, IServiceRequest request, T response, CancellationToken ct)
            where T : class, IServiceResponse
        {
            try
            {
                return await coordinator.DeliverAsync(response, ct).ConfigureAwait(false);
            }
            catch (ComplexTypeDeliveryException ex) when (response is HistoryReadResponse or
                QueryFirstResponse or QueryNextResponse or BrowseResponse or BrowseNextResponse)
            {
                ex.CleanupResult = await ReleaseUndeliveredAsync(coordinator, request, response).ConfigureAwait(false);
                throw;
            }
        }

        private async ValueTask<ServiceResult?> ReleaseUndeliveredAsync(
            ComplexTypeCoordinator coordinator, IServiceRequest request, IServiceResponse response)
        {
            if (!coordinator.IsCurrent)
            {
                return new ServiceResult(StatusCodes.BadInvalidState);
            }
            try
            {
                using CancellationTokenSource cleanup = m_timeProvider
                    .CreateCancellationTokenSource(coordinator.Options.ResolutionTimeout);
                if (request is HistoryReadRequest history && !history.ReleaseContinuationPoints &&
                    response is HistoryReadResponse read)
                {
                    var points = new List<HistoryReadValueId>();
                    for (int i = 0; i < Math.Min(history.NodesToRead.Count, read.Results.Count); i++)
                    {
                        if (!read.Results[i].ContinuationPoint.IsEmpty)
                        {
                            var item = (HistoryReadValueId)history.NodesToRead[i].Clone();
                            item.ContinuationPoint = read.Results[i].ContinuationPoint;
                            points.Add(item);
                        }
                    }
                    if (points.Count != 0)
                    {
                        HistoryReadResponse released = await base.HistoryReadAsync(null, history.HistoryReadDetails,
                            history.TimestampsToReturn, true, [.. points], cleanup.Token).ConfigureAwait(false);
                        foreach (HistoryReadResult result in released.Results)
                        {
                            if (StatusCode.IsBad(result.StatusCode))
                            {
                                return new ServiceResult(result.StatusCode);
                            }
                        }
                        return ServiceResult.Good;
                    }
                }
                ByteString queryPoint = response switch
                {
                    QueryFirstResponse first => first.ContinuationPoint,
                    QueryNextResponse next => next.RevisedContinuationPoint,
                    _ => default
                };
                if (!queryPoint.IsEmpty && request is not QueryNextRequest { ReleaseContinuationPoint: true })
                {
                    await base.QueryNextAsync(null, true, queryPoint, cleanup.Token).ConfigureAwait(false);
                    return ServiceResult.Good;
                }
                ArrayOf<BrowseResult> results = response switch
                {
                    BrowseResponse browse => browse.Results,
                    BrowseNextResponse next => next.Results,
                    _ => default
                };
                if (results.Count != 0 && request is not BrowseNextRequest { ReleaseContinuationPoints: true })
                {
                    ArrayOf<ByteString> points = results.ConvertAll(r => r.ContinuationPoint).Filter(p => !p.IsEmpty);
                    if (points.Count != 0)
                    {
                        await base.BrowseNextAsync(null, true, points, cleanup.Token).ConfigureAwait(false);
                        return ServiceResult.Good;
                    }
                }
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new ServiceResult(ex);
            }
        }
    }
}
