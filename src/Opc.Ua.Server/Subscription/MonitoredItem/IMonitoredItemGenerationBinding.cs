// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The internal plumbing of the server's own monitored items: keeps subscription
    /// membership on the exact generation currently bound to an item, restores transfer
    /// and queue state, and re-checks notification authorization.
    /// </summary>
    /// <remarks>
    /// The members take internal types, which a public interface cannot carry, so a
    /// caller that holds an <see cref="IMonitoredItem"/> reaches them through
    /// <see cref="MonitoredItemBinding.TryGet"/>. Items of other implementations (custom
    /// node managers, test doubles) do not implement it and take the compatibility paths.
    /// The lifecycle flags (<see cref="IMonitoredItem.IsSourceUnavailable"/>,
    /// <see cref="IMonitoredItem.IsDeleted"/>, ...) are on <see cref="IMonitoredItem"/>.
    /// </remarks>
    internal interface IMonitoredItemGenerationBinding : IMonitoredItem
    {
        /// <summary>
        /// Gets the non-owning identity of the generation currently bound to the item.
        /// </summary>
        NodeManagerGenerationReference? Generation { get; }

        /// <summary>
        /// Whether the item is bound to the given generation.
        /// </summary>
        bool IsBoundToGeneration(NodeManagerGeneration generation);

        /// <summary>
        /// Signals the subscription once the generation finished its readiness phase and the
        /// item has something pending.
        /// </summary>
        void CompleteReadiness(NodeManagerGeneration generation);

        /// <summary>
        /// Clears the queued notifications when the identity or permissions of the session
        /// changed since they were queued.
        /// </summary>
        void EnsureNotificationAuthorization();

        /// <summary>
        /// Restores the resend-data trigger to the value captured before transfer preparation.
        /// </summary>
        /// <param name="resendData">The original resend-data trigger state.</param>
        void RestoreResendDataTrigger(bool resendData);

        /// <summary>
        /// Keeps the restored queue contents once every stored subscription was restored.
        /// </summary>
        void CommitQueueRestore();

        /// <summary>
        /// Drops the staged restore of the queues, keeping the stored contents.
        /// </summary>
        void AbortQueueRestore();

        /// <summary>
        /// Modifies an unresolved or terminal item from the source metadata captured when it
        /// was last bound.
        /// </summary>
        (ServiceResult? Error, MonitoringFilterResult? FilterResult) ModifyUnresolvedAttributes(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemModifyRequest request,
            ServerConfiguration configuration);

        /// <summary>
        /// Marks the source deleted when the owning monitored node still binds the item.
        /// </summary>
        bool TryMarkDeletedSource(
            NodeManagerGenerationReference generation,
            MonitoredNode2 owner,
            MonitoredNode2.NodeBinding binding,
            uint itemId,
            bool isEvent,
            out long sourceRevision,
            out NodeManagerGenerationReference? sourceGeneration);

        /// <summary>
        /// Queues the lost node status prepared by <see cref="TryMarkDeletedSource"/>.
        /// </summary>
        void QueueDeletedSourceStatus(
            long sourceRevision,
            NodeManagerGenerationReference? sourceGeneration,
            MonitoredNode2 owner,
            MonitoredNode2.NodeBinding binding);

        /// <summary>
        /// Binds a source resolved before native registration.
        /// </summary>
        bool TryBindSource(
            long sourceRevision,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            NodeManagerGeneration sourceGeneration,
            out long boundRevision);

        /// <summary>
        /// Delays disposal until every retained generation binding has been released.
        /// </summary>
        void DeferDisposal();

        /// <summary>
        /// Completes one deferred disposal lease after its generation binding is released.
        /// </summary>
        void CompleteDeferredDisposal();

        /// <summary>
        /// Gets the revision of the item's native source binding.
        /// </summary>
        long SourceRevision { get; }

        /// <summary>
        /// Gets the revision of the settings a client modifies. A source that is prepared for the settings
        /// of the item compares it, see <see cref="MonitoredItemAdoption.SettingsRevision"/>.
        /// </summary>
        long SettingsRevision { get; }

        /// <summary>
        /// Captures the current native source identity under the item's existing lock.
        /// </summary>
        /// <returns>The source generation, handle and incarnation observed together.</returns>
        MonitoredItemSourceSnapshot CaptureSource();

        /// <summary>
        /// Commits a native source only if no other binding was installed during preparation.
        /// </summary>
        /// <param name="sourceRevision">The revision captured before source preparation.</param>
        /// <param name="nodeManager">The new native owner.</param>
        /// <param name="managerHandle">The prepared source handle.</param>
        /// <param name="boundRevision">The revision of the committed binding.</param>
        /// <param name="adoption">The adoption that temporarily owns the committed generation, if any.</param>
        /// <returns>Whether the prepared source was still current and committed.</returns>
        bool TryBindSource(
            long sourceRevision,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            out long boundRevision,
            MonitoredItemAdoption? adoption = null);

        /// <summary>
        /// Clears a failed registration without clearing a newer source binding.
        /// </summary>
        /// <param name="sourceRevision">The revision owned by the failed registration.</param>
        /// <returns>Whether the source revision was still current.</returns>
        bool TryClearSource(long sourceRevision);

        /// <summary>
        /// Reports a failed handoff only after native release and while its source incarnation is still current.
        /// </summary>
        /// <param name="sourceRevision">The revision captured before the handoff attempted adoption.</param>
        /// <param name="terminal">Whether the item requires client-side recreation.</param>
        /// <returns>Whether the failed handoff still owned the item's source state.</returns>
        bool TryInvalidateSource(long sourceRevision, bool terminal);

        /// <summary>
        /// Invalidates a released source like <see cref="TryInvalidateSource"/> for an item that no other
        /// source could take over, unless the client has modified the item since, or the item belongs to
        /// another subscriber, or the grants of its subscriber have changed: it may fit by now. None of that
        /// can happen between the check and the invalidation.
        /// </summary>
        /// <param name="sourceRevision">The incarnation that was released.</param>
        /// <param name="settingsRevision">The <see cref="SettingsRevision"/> that did not fit.</param>
        /// <param name="subscriber">The context of the subscriber for whom the item did not fit.</param>
        /// <returns>Whether the item was invalidated.</returns>
        bool TryInvalidateRejectedSource(long sourceRevision, long settingsRevision, OperationContext subscriber);

        /// <summary>
        /// Clears a failed native release from the exact retired generation and invalidates the item terminally.
        /// </summary>
        /// <param name="sourceRevision">The source revision whose release failed.</param>
        /// <param name="generation">The exact drained generation being retired.</param>
        /// <returns>Whether this still owned source binding was invalidated.</returns>
        bool TryInvalidateRetiredSource(long sourceRevision, NodeManagerGenerationReference generation);

        /// <summary>
        /// Reports the lost node once and optionally forbids future adoption.
        /// </summary>
        /// <param name="terminal">Whether the item requires client-side recreation.</param>
        void Invalidate(bool terminal);

        /// <summary>
        /// Reschedules an already-lost node's status after a client monitoring-mode or transfer request.
        /// </summary>
        void EnsureLostNodeNotification();

        /// <summary>
        /// Claims the item after its subscription has added it.
        /// </summary>
        /// <param name="subscription">The subscription claiming the item.</param>
        void BindSubscription(ISubscription subscription);

        /// <summary>
        /// Releases the item when its owning subscription removes it.
        /// </summary>
        /// <param name="subscription">The subscription releasing the item.</param>
        void UnbindSubscription(ISubscription subscription);
    }

    /// <summary>
    /// Identifies one native source without retaining mutable half-released item state.
    /// </summary>
    /// <param name="Generation">The source generation, when the item is bound.</param>
    /// <param name="Handle">The native source handle, when supported by the base managers.</param>
    /// <param name="Revision">The item's binding incarnation.</param>
    /// <param name="ReleasedGeneration">The weak identity of the last released source, if available.</param>
    internal readonly record struct MonitoredItemSourceSnapshot(
        NodeManagerGenerationReference? Generation,
        NodeHandle? Handle,
        long Revision,
        NodeManagerGenerationReference? ReleasedGeneration);
}

namespace Opc.Ua.Server
{
    /// <summary>
    /// The single entry point from a public <see cref="IMonitoredItem"/> to the internal
    /// plumbing of the server's own monitored items.
    /// </summary>
    internal static class MonitoredItemBinding
    {
        /// <summary>
        /// Gets the internal plumbing of a server monitored item.
        /// </summary>
        /// <remarks>
        /// The one type test that stays: the plumbing takes internal types, which the public
        /// <see cref="IMonitoredItem"/> cannot carry. Items of other implementations return
        /// false and take the compatibility paths.
        /// </remarks>
        public static bool TryGet(
            IMonitoredItem? monitoredItem,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IMonitoredItemGenerationBinding? binding)
        {
            binding = monitoredItem as IMonitoredItemGenerationBinding;
            return binding != null;
        }

        /// <summary>
        /// Gets the internal plumbing of a server monitored item, or null for an item of
        /// another implementation.
        /// </summary>
        public static IMonitoredItemGenerationBinding? Find(IMonitoredItem? monitoredItem)
        {
            TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding);
            return binding;
        }

        /// <summary>
        /// Whether the item is a server monitored item whose source was released. Only such
        /// an item takes the detached shortcuts of the service dispatcher. An item of
        /// another implementation reaches its owning node manager whatever its
        /// <see cref="IMonitoredItem.IsSourceUnavailable"/> says, so that owner still sees
        /// the modify, mode change, transfer and delete callbacks.
        /// </summary>
        public static bool IsDetached(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] IMonitoredItem? monitoredItem)
        {
            return IsDetached(monitoredItem, out _);
        }

        /// <summary>
        /// Whether the item is a server monitored item whose source was released, and if so
        /// its internal plumbing.
        /// </summary>
        public static bool IsDetached(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] IMonitoredItem? monitoredItem,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IMonitoredItemGenerationBinding? binding)
        {
            if (TryGet(monitoredItem, out binding) && binding.IsSourceUnavailable)
            {
                return true;
            }
            binding = null;
            return false;
        }

        /// <summary>
        /// Gets the internal plumbing of an item the caller knows to be a server monitored
        /// item, because it was created or bound by the server itself.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">The item is of another implementation.</exception>
        public static IMonitoredItemGenerationBinding Get(IMonitoredItem monitoredItem)
        {
            return TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding)
                ? binding
                : throw new System.InvalidOperationException(
                    "The monitored item is not a server monitored item.");
        }
    }
}
