// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client.Historian;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Applies the delivery policy once per logical request, outside the service batching layer.
    /// The generated service methods project the arguments into a request and dispatch the prepared copy.
    /// </summary>
    internal sealed partial class ComplexTypeServiceAdapter : ISessionClientMethods
    {
        /// <summary>
        /// Routes service operations through the selected session's delivery policy and clock.
        /// </summary>
        internal ComplexTypeServiceAdapter(Session session, TimeProvider clock)
        {
            m_session = session;
            m_clock = clock;
        }

        /// <summary>
        /// Applies delivery once to a generation-bound client that sends an already constructed request.
        /// </summary>
        internal async ValueTask<IServiceResponse> SendBoundAsync(
            ITransportChannel channel,
            IServiceRequest request,
            CancellationToken ct)
        {
            if (BypassesDelivery(request))
            {
                return await channel.SendRequestAsync(request, ct).ConfigureAwait(false);
            }
            ComplexTypeCoordinator coordinator = m_session.GetComplexTypes();
            IServiceRequest prepared = await coordinator.PrepareAsync(request, ct).ConfigureAwait(false);
            IServiceResponse response = await m_session.SendForGenerationAsync(
                channel, prepared, coordinator.Origin, ct).ConfigureAwait(false);
            if (response == null || StatusCode.IsBad(response.ResponseHeader.ServiceResult))
            {
                return response!;
            }
            return await CompleteDeliveryAsync(coordinator, request, response, ct).ConfigureAwait(false);
        }

        private async ValueTask<TResponse> ExecuteDeliveryAsync<TRequest, TResponse>(
            TRequest request,
            bool useDefaults,
            Func<ISessionClientMethods, TRequest, bool, CancellationToken, ValueTask<TResponse>> send,
            CancellationToken ct)
            where TRequest : class, IServiceRequest
            where TResponse : class, IServiceResponse
        {
            ComplexTypeCoordinator coordinator = m_session.GetComplexTypes();
            TRequest prepared = await coordinator.PrepareAsync(request, ct, m_session).ConfigureAwait(false);
            TResponse response = await send(m_session.GetBatchClient(coordinator), prepared, useDefaults, ct)
                .ConfigureAwait(false);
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
            if (request is HistoryReadRequest pending && HistoryClient.OwnsContinuationPoints(pending))
            {
                // The enumerator releases revised and unanswered points together under its own policy.
                return null;
            }
            if (!coordinator.IsCurrent)
            {
                return new ServiceResult(StatusCodes.BadInvalidState);
            }
            try
            {
                using CancellationTokenSource cleanup = m_clock
                    .CreateCancellationTokenSource(coordinator.Options.ResolutionTimeout);
                SessionClientBatched client = m_session.GetBatchClient(coordinator);
                if (request is HistoryReadRequest history &&
                    !history.ReleaseContinuationPoints &&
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
                        ArrayOf<HistoryReadValueId> nodes = [.. points];
                        HistoryReadResponse released = await client.HistoryReadAsync(null, history.HistoryReadDetails,
                            history.TimestampsToReturn, true, nodes, cleanup.Token).ConfigureAwait(false);
                        ClientBase.ValidateResponse(released.Results, nodes);
                        foreach (HistoryReadResult result in released.Results)
                        {
                            if (StatusCode.IsNotGood(result.StatusCode))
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
                    await client.QueryNextAsync(null, true, queryPoint, cleanup.Token).ConfigureAwait(false);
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
                        BrowseNextResponse released = await client.BrowseNextAsync(null, true, points, cleanup.Token)
                            .ConfigureAwait(false);
                        if (released.Results.Count != 0 || released.DiagnosticInfos.Count != 0)
                        {
                            ClientBase.ValidateResponse(released.Results, points);
                            ClientBase.ValidateDiagnosticInfos(released.DiagnosticInfos, points);
                        }
                        foreach (BrowseResult result in released.Results)
                        {
                            if (StatusCode.IsNotGood(result.StatusCode))
                            {
                                return new ServiceResult(result.StatusCode);
                            }
                        }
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

        private readonly Session m_session;
        private readonly TimeProvider m_clock;
    }
}
