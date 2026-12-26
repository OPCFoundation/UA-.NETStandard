// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client.Historian
{
    /// <summary>
    /// Page-level history reads of several nodes.
    /// </summary>
    public sealed partial class HistoryClient
    {
        /// <summary>
        /// Reads raw history of several variables page by page. The nodes are
        /// read in batches, each in one HistoryRead request per round, and the
        /// next request is only sent when the caller asks for the next page.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A batch holds at most as many nodes as the server allows per
        /// HistoryRead (<c>MaxNodesPerHistoryReadData</c>) and, when the server
        /// reports it, as many as it keeps continuation points per session
        /// (<c>MaxHistoryContinuationPoints</c>). Each follow-up request of a
        /// batch carries the continuation points of the nodes that still have
        /// more data; the next batch starts when all nodes of the batch are done.
        /// </para>
        /// <para>
        /// A bad status of a node is returned as a page of that node and ends
        /// only that node. A bad service result throws a
        /// <see cref="ServiceResultException"/>. When the enumeration ends early,
        /// the continuation points the server still holds are released in one
        /// request, as configured by the continuation-point release options of
        /// <see cref="HistoryClientOptions"/>. <see cref="HistoryClientOptions.MaxPagesPerRead"/>
        /// counts HistoryRead requests of the enumeration.
        /// </para>
        /// </remarks>
        /// <param name="nodeIds">The historizing variables.</param>
        /// <param name="startTime">Start of the time range (inclusive).</param>
        /// <param name="endTime">End of the time range (exclusive).</param>
        /// <param name="maxValuesPerNode">
        /// Maximum number of values per node and request. Zero (the default)
        /// uses <see cref="HistoryClientOptions.DefaultMaxValuesPerNode"/>.
        /// </param>
        /// <param name="returnBounds">Whether to return bounding values.</param>
        /// <param name="timestampsToReturn">Timestamps to include with the values.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The pages, in the order the server returned them.</returns>
        /// <exception cref="ArgumentException">A node id is null.</exception>
        public IAsyncEnumerable<HistoryReadPage<DataValue>> ReadRawPagesAsync(
            ArrayOf<NodeId> nodeIds,
            DateTime startTime,
            DateTime endTime,
            uint maxValuesPerNode = 0,
            bool returnBounds = false,
            TimestampsToReturn? timestampsToReturn = null,
            CancellationToken cancellationToken = default)
        {
            ValidateNodeIds(nodeIds);
            var details = new ReadRawModifiedDetails
            {
                IsReadModified = false,
                StartTime = startTime,
                EndTime = endTime,
                NumValuesPerNode = maxValuesPerNode == 0
                    ? Options.DefaultMaxValuesPerNode
                    : maxValuesPerNode,
                ReturnBounds = returnBounds
            };
            return ReadPagesAsync(
                nodeIds,
                new ExtensionObject(details),
                ResolveTimestamps(timestampsToReturn, nameof(timestampsToReturn)),
                DecodeHistoryData,
                isEventRead: false,
                cancellationToken);
        }

        /// <summary>
        /// Reads historical events of several notifiers page by page, with the
        /// batching, paging and failure semantics of
        /// <see cref="ReadRawPagesAsync"/>. A batch holds at most
        /// <c>MaxNodesPerHistoryReadEvents</c> nodes. Event fields are returned
        /// in the order of <paramref name="filter"/>'s select clauses.
        /// </summary>
        /// <param name="nodeIds">The event notifiers.</param>
        /// <param name="startTime">Start of the time range.</param>
        /// <param name="endTime">End of the time range.</param>
        /// <param name="filter">The fields to return and the events to select.</param>
        /// <param name="maxValuesPerNode">
        /// Maximum number of events per node and request. Zero (the default)
        /// uses <see cref="HistoryClientOptions.DefaultMaxValuesPerNode"/>.
        /// </param>
        /// <param name="timestampsToReturn">Timestamps to return.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The pages, in the order the server returned them.</returns>
        /// <exception cref="ArgumentException">A node id is null.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="filter"/> is <c>null</c>.</exception>
        public IAsyncEnumerable<HistoryReadPage<HistoryEventFieldList>> ReadEventPagesAsync(
            ArrayOf<NodeId> nodeIds,
            DateTime startTime,
            DateTime endTime,
            EventFilter filter,
            uint maxValuesPerNode = 0,
            TimestampsToReturn? timestampsToReturn = null,
            CancellationToken cancellationToken = default)
        {
            ValidateNodeIds(nodeIds);
            if (filter == null)
            {
                throw new ArgumentNullException(nameof(filter));
            }
            var details = new ReadEventDetails
            {
                StartTime = startTime,
                EndTime = endTime,
                NumValuesPerNode = maxValuesPerNode == 0
                    ? Options.DefaultMaxValuesPerNode
                    : maxValuesPerNode,
                Filter = filter
            };
            int expectedFieldCount = filter.SelectClauses.Count;
            return ReadPagesAsync(
                nodeIds,
                new ExtensionObject(details),
                ResolveEventTimestamps(timestampsToReturn, nameof(timestampsToReturn)),
                result => DecodeHistoryEventPage(result, expectedFieldCount),
                isEventRead: true,
                cancellationToken);
        }

        private async IAsyncEnumerable<HistoryReadPage<T>> ReadPagesAsync<T>(
            ArrayOf<NodeId> nodeIds,
            ExtensionObject historyReadDetails,
            TimestampsToReturn timestampsToReturn,
            Func<HistoryReadResult, ArrayOf<T>> decodePage,
            bool isEventRead,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (nodeIds.Count == 0)
            {
                yield break;
            }
            SessionRequestContext? requestContext =
                Options.BindSessionGeneration && Session is not Session { IsGenerationBound: true }
                    ? await SessionRequestContext.CaptureAsync(Session, cancellationToken).ConfigureAwait(false)
                    : null;
            ISession session = requestContext?.Session ?? Session;
            ILogger? logger = null;
            ComplexTypeDeliveryException? deliveryFailure = null;

            // The nodes of the current batch that the next request reads. Each holds the
            // continuation point the server returned for it, which the server keeps until
            // it is read or released, so these are the points to release on an early end.
            var open = new List<PagedNode>();
            var abandoned = new List<PagedNode>();
            uint pagesRead = 0;
            var elapsed = Stopwatch.StartNew();
            try
            {
                logger = session.MessageContext?.Telemetry?.CreateLogger<HistoryClient>();
                int batchSize = GetHistoryReadBatchSize(session, isEventRead, nodeIds.Count);
                for (int batchStart = 0; batchStart < nodeIds.Count; batchStart += batchSize)
                {
                    int batchEnd = Math.Min(nodeIds.Count, batchStart + batchSize);
                    for (int i = batchStart; i < batchEnd; i++)
                    {
                        open.Add(new PagedNode(i, nodeIds[i]));
                    }
                    while (open.Count > 0)
                    {
                        if (Options.MaxPagesPerRead > 0 &&
                            pagesRead >= Options.MaxPagesPerRead)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadTimeout,
                                "HistoryRead exceeded the configured page limit.");
                        }
                        if (Options.MaxReadDuration > TimeSpan.Zero &&
                            elapsed.Elapsed > Options.MaxReadDuration)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadTimeout,
                                "HistoryRead exceeded the configured duration limit.");
                        }

                        var nodesToRead = new HistoryReadValueId[open.Count];
                        for (int i = 0; i < open.Count; i++)
                        {
                            nodesToRead[i] = new HistoryReadValueId
                            {
                                Handle = s_cursorOwner,
                                NodeId = open[i].NodeId,
                                ContinuationPoint = open[i].ContinuationPoint
                            };
                        }

                        HistoryReadResponse response;
                        try
                        {
                            response = await session.HistoryReadAsync(
                                null,
                                historyReadDetails,
                                timestampsToReturn,
                                releaseContinuationPoints: false,
                                nodesToRead.ToArrayOf(),
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (ComplexTypeDeliveryException ex) when (ex.Response is HistoryReadResponse received)
                        {
                            deliveryFailure = ex;
                            for (int i = 0; i < open.Count; i++)
                            {
                                open[i].ContinuationPoint = GetUndeliveredPoint(
                                    ex, received, i, open[i].ContinuationPoint);
                            }
                            throw;
                        }

                        if (response.ResponseHeader != null &&
                            StatusCode.IsBad(response.ResponseHeader.ServiceResult))
                        {
                            throw new ServiceResultException(response.ResponseHeader.ServiceResult);
                        }
                        // Track the points the server now holds before anything can end the
                        // enumeration, so that every one of them is released. Results map to
                        // the request by index; a node without a result keeps its last known
                        // point, which is released on a best-effort basis.
                        int returned = Math.Min(open.Count, response.Results.Count);
                        for (int i = 0; i < returned; i++)
                        {
                            open[i].ContinuationPoint = response.Results[i].ContinuationPoint;
                        }
                        if (response.Results.Count != open.Count)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadUnexpectedError,
                                "HistoryRead returned a result count that does not match the request.");
                        }
                        pagesRead++;
                        if (Options.MaxReadDuration > TimeSpan.Zero &&
                            elapsed.Elapsed > Options.MaxReadDuration)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadTimeout,
                                "HistoryRead exceeded the configured duration limit.");
                        }

                        var next = new List<PagedNode>(open.Count);
                        for (int i = 0; i < open.Count; i++)
                        {
                            PagedNode node = open[i];
                            HistoryReadResult result = response.Results[i];
                            HistoryReadPage<T> page;
                            if (StatusCode.IsBad(result.StatusCode))
                            {
                                // A bad node must not carry a point; release one if it does.
                                if (!node.ContinuationPoint.IsEmpty)
                                {
                                    abandoned.Add(new PagedNode(node.Index, node.NodeId)
                                    {
                                        ContinuationPoint = node.ContinuationPoint
                                    });
                                    node.ContinuationPoint = ByteString.Empty;
                                }
                                page = new HistoryReadPage<T>(
                                    node.Index, node.NodeId, result.StatusCode, [], HasMore: false);
                            }
                            else
                            {
                                page = new HistoryReadPage<T>(
                                    node.Index,
                                    node.NodeId,
                                    result.StatusCode,
                                    decodePage(result),
                                    HasMore: !node.ContinuationPoint.IsEmpty);
                                if (page.HasMore)
                                {
                                    next.Add(node);
                                }
                            }
                            yield return page;
                        }
                        open = next;
                    }
                }
            }
            finally
            {
                try
                {
                    await ReleasePagedNodesAsync(
                        session, historyReadDetails, timestampsToReturn, open, abandoned, logger, deliveryFailure)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (requestContext != null)
                    {
                        await requestContext.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Releases, in one request, the continuation points the server still holds for
        /// the nodes of an enumeration that ended early.
        /// </summary>
        private ValueTask ReleasePagedNodesAsync(
            ISession session,
            ExtensionObject historyReadDetails,
            TimestampsToReturn timestampsToReturn,
            List<PagedNode> open,
            List<PagedNode> abandoned,
            ILogger? logger,
            ComplexTypeDeliveryException? deliveryFailure)
        {
            var nodesToRelease = new List<HistoryReadValueId>(open.Count + abandoned.Count);
            foreach (PagedNode node in open)
            {
                if (!node.ContinuationPoint.IsEmpty)
                {
                    nodesToRelease.Add(new HistoryReadValueId
                    {
                        NodeId = node.NodeId,
                        ContinuationPoint = node.ContinuationPoint
                    });
                }
            }
            foreach (PagedNode node in abandoned)
            {
                nodesToRelease.Add(new HistoryReadValueId
                {
                    NodeId = node.NodeId,
                    ContinuationPoint = node.ContinuationPoint
                });
            }
            if (nodesToRelease.Count == 0)
            {
                return default;
            }
            return ReleaseContinuationPointsAsync(
                session,
                historyReadDetails,
                timestampsToReturn,
                nodesToRelease.ToArrayOf(),
                logger,
                deliveryFailure);
        }

        /// <summary>
        /// Gets the number of nodes read in one HistoryRead request: all of them, unless the
        /// server limits the nodes per request or the continuation points per session.
        /// </summary>
        private static int GetHistoryReadBatchSize(ISession session, bool isEventRead, int nodeCount)
        {
            OperationLimits? operationLimits = session.OperationLimits;
            uint limit = operationLimits == null
                ? 0
                : isEventRead
                    ? operationLimits.MaxNodesPerHistoryReadEvents
                    : operationLimits.MaxNodesPerHistoryReadData;
            uint continuationPoints = session.ServerCapabilities?.MaxHistoryContinuationPoints ?? 0;
            if (continuationPoints > 0 && (limit == 0 || continuationPoints < limit))
            {
                limit = continuationPoints;
            }
            return limit == 0 || limit >= (uint)nodeCount ? nodeCount : (int)limit;
        }

        private ArrayOf<HistoryEventFieldList> DecodeHistoryEventPage(
            HistoryReadResult result,
            int expectedFieldCount)
        {
            ArrayOf<HistoryEventFieldList> events = DecodeHistoryEvents(result);
            for (int i = 0; i < events.Count; i++)
            {
                HistoryEventFieldList fields = events[i];
                if (fields == null || fields.EventFields.Count != expectedFieldCount)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "HistoryEvent returned a field count that does not match the EventFilter.");
                }
            }
            return events;
        }

        /// <summary>
        /// Rejects a null node id before the enumeration starts.
        /// </summary>
        /// <exception cref="ArgumentException"></exception>
        private static void ValidateNodeIds(ArrayOf<NodeId> nodeIds)
        {
            for (int i = 0; i < nodeIds.Count; i++)
            {
                if (nodeIds[i].IsNull)
                {
                    throw new ArgumentException(
                        $"The node id at index {i} is null.",
                        nameof(nodeIds));
                }
            }
        }

        /// <summary>
        /// A node of a page read and the continuation point the server holds for it.
        /// </summary>
        private sealed class PagedNode
        {
            public PagedNode(int index, NodeId nodeId)
            {
                Index = index;
                NodeId = nodeId;
            }

            public int Index { get; }

            public NodeId NodeId { get; }

            public ByteString ContinuationPoint { get; set; }
        }
    }
}
