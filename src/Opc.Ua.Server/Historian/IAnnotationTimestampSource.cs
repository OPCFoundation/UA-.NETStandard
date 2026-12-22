// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A node manager that supplies the annotations of its nodes to monitored items with an
    /// AnnotationCount aggregate filter.
    /// </summary>
    internal interface IAnnotationTimestampSource
    {
        /// <summary>
        /// Reads the timestamps of the annotations of a node on behalf of a monitored item.
        /// </summary>
        /// <param name="monitoredItem">The monitored item whose user reads the annotations.</param>
        /// <param name="handle">The handle of the monitored node.</param>
        /// <param name="startTime">The start of the time range.</param>
        /// <param name="endTime">The end of the time range.</param>
        /// <param name="readBefore">Whether the extent includes the annotations before the range.</param>
        /// <param name="readAfter">Whether the extent includes the annotations after the range.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The timestamps; empty if the node has no annotation history.</returns>
        /// <exception cref="ServiceResultException">
        /// The user may not read the history of the node, or the read failed.
        /// </exception>
        ValueTask<AnnotationTimestamps> ReadAnnotationTimestampsAsync(
            IMonitoredItem monitoredItem,
            NodeHandle handle,
            DateTimeUtc startTime,
            DateTimeUtc endTime,
            bool readBefore,
            bool readAfter,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// The timestamps of the annotations of a node in a time range.
    /// </summary>
    /// <param name="InRange">The timestamps in the range.</param>
    /// <param name="StartOfData">The first annotation that was read; the maximum time if there is none.</param>
    /// <param name="EndOfData">The last annotation that was read; the minimum time if there is none.</param>
    internal readonly record struct AnnotationTimestamps(
        List<DateTimeUtc> InRange,
        DateTimeUtc StartOfData,
        DateTimeUtc EndOfData)
    {
        /// <summary>
        /// The result for a node without annotations.
        /// </summary>
        public static AnnotationTimestamps None => new([], DateTimeUtc.MaxValue, DateTimeUtc.MinValue);
    }
}
