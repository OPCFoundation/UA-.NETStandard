// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.WotCon.Bindings.Observability;

namespace Opc.Ua.WotCon.Server.Observability
{
    /// <summary>
    /// Reason for a delivery diagnostic. Limit names indicate the unit of the reported values.
    /// </summary>
    public enum WotOtlpReason
    {
        /// <summary>
        /// The waiting and in-flight record count would exceed capacity.
        /// </summary>
        QueueRecords,

        /// <summary>
        /// The sum of individual request sizes would exceed capacity.
        /// </summary>
        QueueBytes,

        /// <summary>
        /// A single uncompressed request cannot fit.
        /// </summary>
        RequestBytes,

        /// <summary>
        /// The record expired since admission.
        /// </summary>
        QueueAgeMs,

        /// <summary>
        /// The record expired since first dispatch.
        /// </summary>
        TimeoutMs,

        /// <summary>
        /// The number of allowed sends was exhausted.
        /// </summary>
        Attempts,

        /// <summary>
        /// Approval or credentials are absent or no longer current.
        /// </summary>
        Authorization,

        /// <summary>
        /// The receiver returned a non-retryable HTTP status.
        /// </summary>
        PermanentFailure,

        /// <summary>
        /// The receiver acknowledged the batch with a warning.
        /// </summary>
        Warning,

        /// <summary>
        /// The receiver rejected a count, not specific records.
        /// </summary>
        Rejected,

        /// <summary>
        /// The route has stopped.
        /// </summary>
        Retired
    }

    /// <summary>
    /// A local loss identified by admission sequence, or a batch-level receiver report
    /// with a null sequence. Unknown delivery is a subset of local loss.
    /// </summary>
    public sealed record WotOtlpDiagnostic(
        WotOtlpReason Reason,
        WotOtlpSignal Signal,
        long? Sequence,
        int Count,
        bool Unknown,
        long Value,
        long Limit,
        int HttpStatus,
        string? Message);

    /// <summary>
    /// Per-reason totals since the current counting period began.
    /// </summary>
    public sealed record WotOtlpCount(WotOtlpReason Reason, long Count);

    /// <summary>
    /// A point-in-time delivery snapshot. Counters restart with a new period on activation.
    /// Attempts count requests; accepted, rejected and discarded count records.
    /// </summary>
    public sealed record WotOtlpDiagnostics(
        WotOtlpPublication Publication,
        WotOtlpBinding Binding,
        Guid Period,
        DateTimeOffset StartedAt,
        int WaitingRecords,
        int WaitingBytes,
        int InFlightRecords,
        int InFlightBytes,
        long Attempts,
        long Accepted,
        long ReceiverRejected,
        long LocalDiscards,
        long Unknown,
        ArrayOf<WotOtlpCount> Counts,
        ArrayOf<WotOtlpDiagnostic> Recent);
}
