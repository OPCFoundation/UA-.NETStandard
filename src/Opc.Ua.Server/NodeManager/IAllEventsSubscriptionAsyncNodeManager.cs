// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A node manager that receives the logical binding with every all-events subscription change.
    /// </summary>
    /// <remarks>
    /// The server type-checks every <see cref="IAsyncNodeManager"/> for this interface and calls
    /// <see cref="SubscribeToAllEventsAsync"/> instead of the obsolete
    /// <see cref="IAsyncNodeManager.SubscribeToAllEventsAsync"/>. A forwarding node manager (a facade or an
    /// adapter) implements it and passes the binding on unchanged to the manager it forwards to.
    /// <see cref="AsyncCustomNodeManager"/> implements it.
    /// </remarks>
    public interface IAllEventsSubscriptionAsyncNodeManager
    {
        /// <summary>
        /// Tells the NodeManager to report all events from all sources, or to stop reporting them.
        /// </summary>
        /// <remarks>
        /// This method may be called multiple times for the same monitored item if the
        /// context for that MonitoredItem changes (i.e. UserIdentity and/or Locales).
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="subscriptionId">The subscription that owns the monitored item.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="unsubscribe">Whether to stop reporting the events.</param>
        /// <param name="binding">
        /// The logical owner of this change, or <c>null</c> for a direct call. The server passes one binding per
        /// node manager generation and monitored item, so the subscribe and the release of the same binding
        /// carry the same instance. Several bindings of one item can share the physical subscriptions; a
        /// release of one binding keeps what another binding still needs.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Any error.</returns>
        ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Identifies one logical owner of an all-events subscription: the binding of one monitored item to one
    /// node manager generation.
    /// </summary>
    /// <remarks>
    /// The instance is opaque. Compare it by reference, for example as the key of a weak table, and pass it
    /// unchanged to the node manager a call is forwarded to.
    /// </remarks>
    public sealed class AllEventsBinding
    {
        /// <summary>
        /// Creates a binding. Only the server creates bindings.
        /// </summary>
        internal AllEventsBinding()
        {
        }
    }

    /// <summary>
    /// Dispatches all-events subscription changes through the binding-aware member when a node manager has it.
    /// </summary>
    internal static class AllEventsSubscriptionDispatch
    {
        /// <summary>
        /// Calls <see cref="IAllEventsSubscriptionAsyncNodeManager.SubscribeToAllEventsAsync"/> when the node
        /// manager implements it, otherwise the obsolete member without the binding.
        /// </summary>
        public static ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            IAsyncNodeManager nodeManager,
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken)
        {
            if (nodeManager is IAllEventsSubscriptionAsyncNodeManager target)
            {
                return target.SubscribeToAllEventsAsync(
                    context, subscriptionId, monitoredItem, unsubscribe, binding, cancellationToken);
            }
#pragma warning disable CS0618 // A node manager without the binding-aware member still receives the change.
            return nodeManager.SubscribeToAllEventsAsync(
                context, subscriptionId, monitoredItem, unsubscribe, cancellationToken);
#pragma warning restore CS0618
        }
    }

    /// <summary>
    /// Messages of the <c>[Obsolete]</c> attributes on the event subscription members that carry no binding.
    /// </summary>
    internal static class EventSubscriptionDeprecation
    {
        /// <summary>
        /// The all-events member without a binding cannot tell which logical owner a change belongs to.
        /// </summary>
        public const string AllEventsWithoutBinding =
            "Implement IAllEventsSubscriptionAsyncNodeManager.SubscribeToAllEventsAsync, which receives the " +
            "AllEventsBinding of the change; without it all changes of one monitored item share one owner, so " +
            "releasing one node manager generation can remove links another generation still needs.";

        /// <summary>
        /// The per-root hook without the root change cannot tell an all-events root change apart.
        /// </summary>
        public const string RootHookWithoutChange =
            "Override SubscribeToEventsAsync with the AllEventsRootChange parameter and pass the change to the " +
            "base implementation; without it an all-events release of one owner detaches the root even when " +
            "another owner still needs it.";
    }
}
