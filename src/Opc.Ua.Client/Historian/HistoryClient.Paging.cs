// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client.Historian
{
    /// <summary>
    /// Provides historical read paging and continuation-point handling.
    /// </summary>
    public sealed partial class HistoryClient
    {
        /// <summary>
        /// The local, non-serialized handle distinguishes enumerated reads from direct service calls.
        /// </summary>
        internal static bool OwnsContinuationPoints(HistoryReadRequest request)
        {
            return request.NodesToRead.Count > 0 && ReferenceEquals(request.NodesToRead[0]?.Handle, s_cursorOwner);
        }

        private async IAsyncEnumerable<T> ReadDetailsAsync<T>(
            NodeId nodeId,
            ExtensionObject historyReadDetails,
            TimestampsToReturn timestampsToReturn,
            Func<HistoryReadResult, ArrayOf<T>> decodePage,
            HistoryReadNodeOptions? nodeOptions,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            SessionRequestContext? requestContext =
                Options.BindSessionGeneration && Session is not Session { IsGenerationBound: true }
                    ? await SessionRequestContext.CaptureAsync(Session, cancellationToken).ConfigureAwait(false)
                    : null;
            ISession session = requestContext?.Session ?? Session;
            ILogger? logger = null;
            ComplexTypeDeliveryException? deliveryFailure = null;
            ByteString continuationPoint = ByteString.Empty;
            ByteString liveContinuationPoint = ByteString.Empty;
            uint pagesRead = 0;
            var elapsed = Stopwatch.StartNew();
            string indexRange = FormatIndexRange(
                nodeOptions?.IndexRange ?? default);
            try
            {
                logger = session.MessageContext?.Telemetry?.CreateLogger<HistoryClient>();
                while (true)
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
                    var nodesToRead = new HistoryReadValueId[]
                    {
                        new()
                        {
                            Handle = s_cursorOwner,
                            NodeId = nodeId,
                            ContinuationPoint = continuationPoint,
                            IndexRange = indexRange,
                            DataEncoding = nodeOptions?.DataEncoding ?? QualifiedName.Null
                        }
                    };

                    HistoryReadResponse response;
                    try
                    {
                        response = await session.HistoryReadAsync(
                            null,
                            historyReadDetails,
                            timestampsToReturn,
                            releaseContinuationPoints: false,
                            nodesToRead,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (ComplexTypeDeliveryException ex) when (ex.Response is HistoryReadResponse received)
                    {
                        deliveryFailure = ex;
                        liveContinuationPoint = GetUndeliveredPoint(ex, received, 0, liveContinuationPoint);
                        throw;
                    }

                    if (response.ResponseHeader != null &&
                        StatusCode.IsBad(response.ResponseHeader.ServiceResult))
                    {
                        throw new ServiceResultException(response.ResponseHeader.ServiceResult);
                    }
                    if (response.Results.Count != 1)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadUnexpectedError,
                            "HistoryRead returned a result count that does not match the request.");
                    }

                    HistoryReadResult result = response.Results[0];
                    liveContinuationPoint = result.ContinuationPoint;
                    pagesRead++;
                    if (Options.MaxReadDuration > TimeSpan.Zero &&
                        elapsed.Elapsed > Options.MaxReadDuration)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadTimeout,
                            "HistoryRead exceeded the configured duration limit.");
                    }

                    if (StatusCode.IsBad(result.StatusCode))
                    {
                        throw new ServiceResultException(
                            result.StatusCode,
                            "HistoryRead returned a bad status.");
                    }

                    ArrayOf<T> values = decodePage(result);
                    for (int i = 0; i < values.Count; i++)
                    {
                        yield return values[i];
                    }

                    if (result.ContinuationPoint.IsEmpty)
                    {
                        liveContinuationPoint = ByteString.Empty;
                        yield break;
                    }

                    continuationPoint = result.ContinuationPoint;
                }
            }
            finally
            {
                try
                {
                    if (!liveContinuationPoint.IsEmpty)
                    {
                        await ReleaseContinuationPointsAsync(
                            session,
                            historyReadDetails,
                            timestampsToReturn,
                            [
                                new HistoryReadValueId
                                {
                                    NodeId = nodeId,
                                    ContinuationPoint = liveContinuationPoint,
                                    IndexRange = indexRange,
                                    DataEncoding = nodeOptions?.DataEncoding ?? QualifiedName.Null
                                }
                            ],
                            logger,
                            deliveryFailure).ConfigureAwait(false);
                    }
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
        /// A missing result leaves the previous point live. An already cleaned response, even
        /// one that reused the same point bytes, must not trigger a second release.
        /// </summary>
        private static ByteString GetUndeliveredPoint(
            ComplexTypeDeliveryException failure, HistoryReadResponse response, int index, ByteString previous)
        {
            if (index >= response.Results.Count || response.Results[index] == null)
            {
                return previous;
            }
            return failure.CleanupResult == null ? response.Results[index].ContinuationPoint : ByteString.Empty;
        }

        /// <summary>
        /// Releases live continuation points without replacing an enumeration's primary failure.
        /// The release is bounded by <see cref="HistoryClientOptions.ContinuationPointReleaseTimeout"/>
        /// and <see cref="HistoryClientOptions.ContinuationPointReleaseToken"/>, never by the token of
        /// the enumeration, and the outcome of each node is reported to
        /// <see cref="HistoryClientOptions.ContinuationPointReleased"/>.
        /// </summary>
        private async ValueTask ReleaseContinuationPointsAsync(
            ISession session,
            ExtensionObject details,
            TimestampsToReturn timestamps,
            ArrayOf<HistoryReadValueId> nodesToRelease,
            ILogger? logger,
            ComplexTypeDeliveryException? deliveryFailure)
        {
            TimeSpan timeout = Options.ContinuationPointReleaseTimeout;
            CancellationToken releaseToken = Options.ContinuationPointReleaseToken;
            using CancellationTokenSource? timeoutSource = timeout > TimeSpan.Zero
                ? new CancellationTokenSource(timeout)
                : null;
            using CancellationTokenSource? linkedSource = timeoutSource != null && releaseToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(timeoutSource.Token, releaseToken)
                : null;
            CancellationToken ct = linkedSource?.Token ?? timeoutSource?.Token ?? releaseToken;
            ServiceResult? failure = null;
            try
            {
                ISessionClient client = deliveryFailure?.CleanupClient ?? session;
                HistoryReadResponse response = await client.HistoryReadAsync(
                    null,
                    details,
                    timestamps,
                    releaseContinuationPoints: true,
                    nodesToRelease,
                    ct).ConfigureAwait(false);
                if (response.ResponseHeader != null && StatusCode.IsBad(response.ResponseHeader.ServiceResult))
                {
                    throw new ServiceResultException(response.ResponseHeader.ServiceResult);
                }
                if (response.Results.Count != nodesToRelease.Count)
                {
                    throw new ServiceResultException(StatusCodes.BadUnexpectedError);
                }
                for (int i = 0; i < nodesToRelease.Count; i++)
                {
                    NodeId nodeId = nodesToRelease[i].NodeId;
                    StatusCode status = response.Results[i].StatusCode;
                    if (StatusCode.IsNotGood(status))
                    {
                        logger?.HistoryContinuationCleanupFailed(new ServiceResultException(status), nodeId);
                        var result = new ServiceResult(status);
                        failure ??= result;
                        ReportContinuationPointReleased(nodeId, result, logger);
                    }
                    else
                    {
                        ReportContinuationPointReleased(nodeId, ServiceResult.Good, logger);
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ServiceResult outcome;
                if (releaseToken.IsCancellationRequested)
                {
                    outcome = new ServiceResult(StatusCodes.BadRequestCancelledByClient, exception);
                }
                else if (timeoutSource?.IsCancellationRequested == true)
                {
                    outcome = new ServiceResult(StatusCodes.BadTimeout, exception);
                }
                else if (exception is ServiceResultException serviceResultException)
                {
                    outcome = serviceResultException.Result;
                }
                else
                {
                    outcome = new ServiceResult(exception);
                }
                failure = outcome;
                for (int i = 0; i < nodesToRelease.Count; i++)
                {
                    NodeId nodeId = nodesToRelease[i].NodeId;
                    logger?.HistoryContinuationCleanupFailed(exception, nodeId);
                    ReportContinuationPointReleased(nodeId, outcome, logger);
                }
            }
            if (deliveryFailure != null)
            {
                deliveryFailure.CleanupResult ??= failure ?? ServiceResult.Good;
            }
        }

        /// <summary>
        /// Reports the outcome of a release to the caller. An exception of the callback is
        /// logged and ignored so that it cannot replace the primary failure of the enumeration.
        /// </summary>
        private void ReportContinuationPointReleased(NodeId nodeId, ServiceResult outcome, ILogger? logger)
        {
            Action<NodeId, ServiceResult>? callback = Options.ContinuationPointReleased;
            if (callback == null)
            {
                return;
            }
            try
            {
                callback(nodeId, outcome);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger?.HistoryContinuationReleaseCallbackFailed(exception, nodeId);
            }
        }

        private static string FormatIndexRange(NumericRange range)
        {
            if (range.IsNull)
            {
                return string.Empty;
            }
            NumericRange[]? subRanges = range.SubRanges;
            if (subRanges == null)
            {
                return range.ToString();
            }

            var builder = new StringBuilder();
            for (int i = 0; i < subRanges.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }
                builder.Append(subRanges[i].ToString());
            }
            return builder.ToString();
        }

        private ArrayOf<DataValue> DecodeHistoryData(HistoryReadResult result)
        {
            if (result.HistoryData.IsNull)
            {
                return [];
            }
            if (result.HistoryData.TryGetValue(out HistoryData? data) && data != null)
            {
                ValidateDecodedPageCount(data.DataValues.Count);
                return data.DataValues;
            }
            throw CreateUnexpectedHistoryPayloadException(nameof(HistoryData));
        }

        private ArrayOf<ModifiedHistoryValue> DecodeHistoryModifiedData(
            HistoryReadResult result)
        {
            if (result.HistoryData.IsNull)
            {
                return [];
            }
            if (!result.HistoryData.TryGetValue(out HistoryModifiedData? data) || data == null)
            {
                throw CreateUnexpectedHistoryPayloadException(nameof(HistoryModifiedData));
            }
            ValidateDecodedPageCount(data.DataValues.Count);
            ValidateDecodedPageCount(data.ModificationInfos.Count);
            if (data.DataValues.Count != data.ModificationInfos.Count)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "HistoryModifiedData returned different numbers of values and modification infos.");
            }

            var values = new ModifiedHistoryValue[data.DataValues.Count];
            for (int i = 0; i < values.Length; i++)
            {
                ModificationInfo info = data.ModificationInfos[i] ??
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "HistoryModifiedData returned a null ModificationInfo.");
                values[i] = new ModifiedHistoryValue(data.DataValues[i], info);
            }
            return values.ToArrayOf();
        }

        private ArrayOf<HistoryEventFieldList> DecodeHistoryEvents(
            HistoryReadResult result)
        {
            if (result.HistoryData.IsNull)
            {
                return [];
            }
            if (result.HistoryData.TryGetValue(out HistoryEvent? data) && data != null)
            {
                ValidateDecodedPageCount(data.Events.Count);
                return data.Events;
            }
            throw CreateUnexpectedHistoryPayloadException(nameof(HistoryEvent));
        }

        /// <summary>
        /// Rejects an oversized decoded page before copying modified values or exposing any item.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ValidateDecodedPageCount(int count)
        {
            if (Options.MaxDecodedPageItems > 0 && count > Options.MaxDecodedPageItems)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "HistoryRead exceeded the configured decoded page item limit.");
            }
        }

        private static ServiceResultException CreateUnexpectedHistoryPayloadException(
            string expectedType)
        {
            return new ServiceResultException(
                StatusCodes.BadDecodingError,
                $"HistoryRead returned a payload other than {expectedType}.");
        }

        private static readonly object s_cursorOwner = new();
    }

    /// <summary>
    /// Source-generated diagnostics for continuation-point cleanup.
    /// </summary>
    internal static partial class HistoryClientLog
    {
        /// <summary>
        /// Reports a cleanup failure without replacing the read failure or exposing the continuation point.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.HistoryClient, Level = LogLevel.Warning,
            Message = "Failed to release a history continuation point for {NodeId}.")]
        internal static partial void HistoryContinuationCleanupFailed(
            this ILogger logger, Exception exception, NodeId nodeId);

        /// <summary>
        /// Reports that the caller's release callback threw; the exception is not propagated.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.HistoryClient + 1, Level = LogLevel.Warning,
            Message = "The continuation point release callback failed for {NodeId}.")]
        internal static partial void HistoryContinuationReleaseCallbackFailed(
            this ILogger logger, Exception exception, NodeId nodeId);
    }
}
