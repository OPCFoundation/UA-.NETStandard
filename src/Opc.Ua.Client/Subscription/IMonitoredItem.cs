// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Client.Subscriptions.MonitoredItems
{
    /// <summary>
    /// Optional filter-result information on a monitored item or classic item status.
    /// </summary>
    public interface IMonitoredItemFilterResult
    {
        /// <summary>
        /// Gets the last filter result that the typed property could not represent.
        /// </summary>
        /// <value>
        /// The original envelope, including an opaque result in Explicit mode, or
        /// <see cref="ExtensionObject.Null"/> when there is no separate raw result.
        /// </value>
        ExtensionObject RawFilterResult { get; }

        /// <summary>
        /// Gets the local delivery failure of the last create or modify response. Server-issued
        /// identifiers and revised settings still apply; do not replay the operation.
        /// </summary>
        /// <value>The failure and original response, or <see langword="null"/> if delivery did not fail.</value>
        ComplexTypeDeliveryException? FilterResultError { get; }
    }

    /// <summary>
    /// Exposes whether a monitored item still has desired-state changes
    /// waiting to be applied to the server.
    /// </summary>
    public interface IMonitoredItemApplyState
    {
        /// <summary>
        /// Gets whether one or more changes are waiting for a final apply result.
        /// </summary>
        /// <value><see langword="true"/> while an item change is pending; otherwise, <see langword="false"/>.</value>
        bool HasPendingChanges { get; }
    }

    /// <summary>
    /// The current monitored item inside a subscription
    /// </summary>
    public interface IMonitoredItem
    {
        /// <summary>
        /// Gets the name used to identify the item within its subscription.
        /// </summary>
        /// <value>The item's name, also used to resolve triggering relationships.</value>
        string Name { get; }

        /// <summary>
        /// Gets the configured order of the item in its subscription.
        /// </summary>
        /// <value>The ordering key, or zero when no order is configured.</value>
        uint Order { get; }

        /// <summary>
        /// Gets the identifier assigned by the server.
        /// </summary>
        /// <value>The monitored-item identifier, or zero if the item has not been created.</value>
        uint ServerId { get; }

        /// <summary>
        /// Gets whether the item has been created on the server.
        /// </summary>
        /// <value><see langword="true"/> when the item has a nonzero <see cref="ServerId"/>.</value>
        bool Created { get; }

        /// <summary>
        /// Gets the result of the last operation applied to the item.
        /// </summary>
        /// <value>The status and available diagnostics, or <see cref="ServiceResult.Good"/> on success.</value>
        ServiceResult Error { get; }

        /// <summary>
        /// Gets the typed filter result of the last change applied.
        /// </summary>
        /// <value>
        /// The decoded filter result, or <see langword="null"/> when no typed result is available.
        /// See <see cref="IMonitoredItemFilterResult"/> for raw results and local delivery errors.
        /// </value>
        MonitoringFilterResult? FilterResult { get; }

        /// <summary>
        /// Gets the monitoring mode currently in effect.
        /// </summary>
        /// <value>The mode that controls sampling and reporting for this item.</value>
        MonitoringMode CurrentMonitoringMode { get; }

        /// <summary>
        /// Gets the current sampling interval.
        /// </summary>
        /// <value>The interval between samples, including any revision returned by the server.</value>
        TimeSpan CurrentSamplingInterval { get; }

        /// <summary>
        /// Gets the current queue size for this item.
        /// </summary>
        /// <value>The number of notifications the server can buffer for the item.</value>
        uint CurrentQueueSize { get; }

        /// <summary>
        /// Gets the handle assigned by the client.
        /// </summary>
        /// <value>The handle used to associate incoming notifications with the monitored item.</value>
        uint ClientHandle { get; }

        /// <summary>
        /// Gets the items that trigger this item (OPC UA Part 4 §5.13.1.6).
        /// </summary>
        /// <value>A snapshot of the triggering items, empty when no current sibling triggers this item.</value>
        /// <remarks>
        /// Resolution is on-demand against the owning subscription's
        /// monitored-item collection by stable name; siblings that are
        /// not currently present (e.g. removed) are silently skipped.
        /// This projects the runtime desired-state set
        /// (<c>DesiredTriggeredByNames</c>) — which is updated
        /// immediately by imperative <c>SetTriggeringAsync</c> calls
        /// and by options changes — and therefore reflects intent
        /// even before the server has applied a SetTriggering RPC.
        /// </remarks>
        IEnumerable<IMonitoredItem> TriggeringItems { get; }

        /// <summary>
        /// Gets the items that this item triggers (the reverse view of
        /// <see cref="TriggeringItems"/>). Resolved on demand by
        /// walking the owning subscription's monitored items and
        /// returning those whose runtime desired triggering set
        /// contains <see cref="Name"/>.
        /// </summary>
        /// <value>The matching siblings, or an empty sequence if none are triggered by this item.</value>
        IEnumerable<IMonitoredItem> TriggeredItems { get; }

        /// <summary>
        /// Issue an OPC UA Part 9 §5.5.7 ConditionRefresh2 method call
        /// for this monitored item. The server responds by re-sending
        /// the current state of every condition this item is monitoring
        /// (bracketed by RefreshStartEvent and RefreshEndEvent), so the
        /// client can rebuild a complete view after disconnect or
        /// subscription transfer without missing currently-active
        /// alarms.
        /// </summary>
        /// <param name="ct">Cancels the method call.</param>
        /// <returns>A task that completes when the server responds, not when all refresh events arrive.</returns>
        /// <exception cref="ServiceResultException">Raised with
        /// <c>BadMonitoredItemIdInvalid</c> if this item has not been
        /// created on the server yet, or with the server-returned
        /// status if the method call fails.</exception>
        System.Threading.Tasks.ValueTask ConditionRefreshAsync(
            System.Threading.CancellationToken ct = default);
    }
}
