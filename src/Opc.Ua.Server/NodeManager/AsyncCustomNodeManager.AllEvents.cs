// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    public partial class AsyncCustomNodeManager
    {
        private async ValueTask<(AllEventsSubscription Subscription, AllEventsOwner Owner, NodeState[] Sources)>
            PrepareAllEventsChangeAsync(
                IEventMonitoredItem item,
                bool unsubscribe,
                AllEventsBinding? binding,
                CancellationToken cancellationToken)
        {
            AllEventsSubscription subscription = m_allEventsSubscriptions.GetValue(
                item, static _ => new AllEventsSubscription());
            AllEventsOwner owner = subscription.Owners.GetValue(
                (object?)binding ?? s_directAllEventsOwner,
                static _ => new AllEventsOwner());
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                if (!unsubscribe && !owner.Active)
                {
                    owner.Active = true;
                    owner.ReleaseMode = AllEventsReleaseMode.None;
                    subscription.ActiveOwnerCount++;
                }
                else if (unsubscribe && owner.Active)
                {
                    owner.Active = false;
                    subscription.ActiveOwnerCount--;
                    owner.ReleaseMode = subscription.ActiveOwnerCount == 0
                        ? AllEventsReleaseMode.Last
                        : AllEventsReleaseMode.Shared;
                }
                else if (unsubscribe && owner.ReleaseMode == AllEventsReleaseMode.None &&
                    subscription.ActiveOwnerCount == 0)
                {
                    // A dynamically registered root can have attached an existing Server item.
                    owner.ReleaseMode = AllEventsReleaseMode.Last;
                }
                var roots = new List<NodeState>(RootNotifiers.Values);
                if (unsubscribe)
                {
                    foreach (PendingEventProviderRelease pending in owner.PendingReleases)
                    {
                        if (!roots.Exists(root => ReferenceEquals(root, pending.Source)))
                        {
                            roots.Add(pending.Source);
                        }
                    }
                }
                return (subscription, owner, [.. roots]);
            }
        }

        private ValueTask<ServiceResult> ChangeAllEventsRootAsync(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem item,
            AllEventsSubscription? subscription,
            AllEventsOwner? owner,
            bool unsubscribe,
            CancellationToken cancellationToken)
        {
            var change = new AllEventsRootChange(source, item, unsubscribe, subscription, owner);
            return SubscribeToEventsAsync(context, source, item, unsubscribe, change, cancellationToken);
        }

        /// <summary>
        /// Determines once which event subscription overloads the runtime type overrides. A delegate to a
        /// virtual method binds the most derived override. The base implementation of the new overload forwards
        /// to an override of only the obsolete overload, and the base implementation of the obsolete overload
        /// forwards to an override of the new overload, so each override is reached from either entry point
        /// and no forwarding returns to where it started. When the methods cannot be inspected, the obsolete
        /// overloads are treated as the only overrides so that no override is skipped.
        /// </summary>
        private int GetLegacyEventOverrides()
        {
            int overrides = Volatile.Read(ref m_legacyEventOverrides);
            if (overrides != 0)
            {
                return overrides;
            }
            overrides = kLegacyEventOverridesKnown;
            try
            {
#pragma warning disable CS0618 // Inspects whether the obsolete overloads are overridden.
                Func<OperationContext, uint, IEventMonitoredItem, bool, CancellationToken,
                    ValueTask<ServiceResult>> legacyAllEvents = SubscribeToAllEventsAsync;
                Func<ServerSystemContext, NodeState, IEventMonitoredItem, bool, CancellationToken,
                    ValueTask<ServiceResult>> legacyRootHook = SubscribeToEventsAsync;
#pragma warning restore CS0618
                Func<OperationContext, uint, IEventMonitoredItem, bool, AllEventsBinding?, CancellationToken,
                    ValueTask<ServiceResult>> allEvents = SubscribeToAllEventsAsync;
                Func<ServerSystemContext, NodeState, IEventMonitoredItem, bool, AllEventsRootChange?,
                    CancellationToken, ValueTask<ServiceResult>> rootHook = SubscribeToEventsAsync;
                if (allEvents.Method.DeclaringType != typeof(AsyncCustomNodeManager))
                {
                    overrides |= kAllEventsOverride;
                }
                else if (legacyAllEvents.Method.DeclaringType != typeof(AsyncCustomNodeManager))
                {
                    overrides |= kLegacyAllEventsOverride;
                }
                if (rootHook.Method.DeclaringType != typeof(AsyncCustomNodeManager))
                {
                    overrides |= kRootHookOverride;
                }
                else if (legacyRootHook.Method.DeclaringType != typeof(AsyncCustomNodeManager))
                {
                    overrides |= kLegacyRootHookOverride;
                }
            }
            catch (Exception)
            {
                overrides |= kLegacyAllEventsOverride | kLegacyRootHookOverride;
            }
            Volatile.Write(ref m_legacyEventOverrides, overrides);
            return overrides;
        }

        private async ValueTask<ServiceResult> ReleaseAllEventsRootAsync(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem item,
            AllEventsRootChange change,
            CancellationToken cancellationToken)
        {
            AllEventsOwner owner = change.Owner!;
            PendingEventProviderRelease? pending;
            MonitoredNode2? monitored;
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                pending = owner.PendingReleases.Find(release => ReferenceEquals(release.Source, source));
                if (pending is not null)
                {
                    if (pending.Executing)
                    {
                        return ServiceResult.Good;
                    }
                    monitored = pending.MonitoredNode;
                }
                else
                {
                    if (owner.ReleaseMode == AllEventsReleaseMode.None ||
                        !IsCurrentRootNotifier(source) ||
                        !m_monitoredItemManager.MonitoredNodes.TryGetValue(source.NodeId, out monitored) ||
                        !ReferenceEquals(monitored.Node, source) ||
                        !monitored.TryGetEventItem(item.Id, out IEventMonitoredItem? registered))
                    {
                        return ServiceResult.Good;
                    }
                    if (!ReferenceEquals(registered, item))
                    {
                        return StatusCodes.BadMonitoredItemIdInvalid;
                    }

                    bool anotherOwner = change.Subscription!.ActiveOwnerCount != 0;
                    if (owner.ReleaseMode == AllEventsReleaseMode.Last && !anotherOwner)
                    {
                        (_, ServiceResult result) = m_monitoredItemManager.SubscribeToEvents(
                            context, source, item, unsubscribe: true);
                        if (ServiceResult.IsBad(result))
                        {
                            return result;
                        }
                        source.SetAreEventsMonitored(context, false, true);
                        // Keep the exact source even after removing the native link or replacing the root.
                        pending = new PendingEventProviderRelease(source, monitored);
                        owner.PendingReleases.Add(pending);
                    }
                    else if (owner.ReleaseMode != AllEventsReleaseMode.Shared || !anotherOwner)
                    {
                        return ServiceResult.Good;
                    }
                }
                if (pending is not null)
                {
                    pending.Executing = true;
                }
            }

            bool released = false;
            try
            {
                await OnSubscribeToEventsAsync(context, monitored, unsubscribe: true, cancellationToken)
                    .ConfigureAwait(false);
                released = true;
                return ServiceResult.Good;
            }
            finally
            {
                if (pending is not null)
                {
                    await m_monitoredItemSemaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        pending.Executing = false;
                        if (released)
                        {
                            owner.PendingReleases.Remove(pending);
                        }
                    }
                    finally
                    {
                        m_monitoredItemSemaphore.Release();
                    }
                }
            }
        }

        /// <summary>
        /// Identifies one all-events change of one root notifier, which the framework passes to the per-root
        /// <see cref="SubscribeToEventsAsync(ServerSystemContext, NodeState, IEventMonitoredItem, bool,
        /// AllEventsRootChange?, CancellationToken)"/> hook.
        /// </summary>
        /// <remarks>
        /// The instance is opaque. An override passes it unchanged to the base implementation; the base
        /// implementation ignores it when the call does not match the source, item and direction it describes.
        /// </remarks>
        protected sealed class AllEventsRootChange
        {
            /// <summary>
            /// Captures one forwarded root change.
            /// </summary>
            internal AllEventsRootChange(
                NodeState source,
                IEventMonitoredItem item,
                bool unsubscribe,
                AllEventsSubscription? subscription,
                AllEventsOwner? owner)
            {
                Source = source;
                Item = item;
                Unsubscribe = unsubscribe;
                Subscription = subscription;
                Owner = owner;
            }

            /// <summary>The exact root notifier being changed.</summary>
            internal NodeState Source { get; }

            /// <summary>The exact monitored item being changed.</summary>
            internal IEventMonitoredItem Item { get; }

            /// <summary>Whether the change releases the root.</summary>
            internal bool Unsubscribe { get; }

            /// <summary>The item's logical owners, or <c>null</c> when a new root attaches existing items.</summary>
            internal AllEventsSubscription? Subscription { get; }

            /// <summary>The logical owner of the change, or <c>null</c> when a new root attaches existing items.</summary>
            internal AllEventsOwner? Owner { get; }

            /// <summary>
            /// Whether the change describes this exact call.
            /// </summary>
            internal bool Matches(NodeState source, IEventMonitoredItem item, bool unsubscribe)
            {
                return Unsubscribe == unsubscribe &&
                    ReferenceEquals(Source, source) &&
                    ReferenceEquals(Item, item);
            }
        }

        /// <summary>
        /// Tracks the logical owners of one exact item without retaining removed binding records.
        /// Mutable state is protected by the monitored-item semaphore.
        /// </summary>
        internal sealed class AllEventsSubscription
        {
            /// <summary>
            /// Logical owner state keyed by the exact generation binding, or the direct-call token.
            /// </summary>
            public ConditionalWeakTable<object, AllEventsOwner> Owners { get; } = new();

            /// <summary>
            /// The number of owners that still need the physical links.
            /// </summary>
            public int ActiveOwnerCount { get; set; }
        }

        /// <summary>
        /// Tracks one logical owner and the provider releases it still owes.
        /// </summary>
        internal sealed class AllEventsOwner
        {
            /// <summary>
            /// Whether this owner still needs the physical links.
            /// </summary>
            public bool Active { get; set; }

            /// <summary>
            /// How repeated release callbacks are handled for this owner.
            /// </summary>
            public AllEventsReleaseMode ReleaseMode { get; set; }

            /// <summary>
            /// Provider releases still outstanding after native detachment.
            /// </summary>
            public List<PendingEventProviderRelease> PendingReleases { get; } = [];
        }

        /// <summary>
        /// Captures a detached physical link whose provider callback has not yet succeeded.
        /// </summary>
        internal sealed class PendingEventProviderRelease(NodeState source, MonitoredNode2 monitoredNode)
        {
            /// <summary>
            /// The original source, not a later registration with the same NodeId.
            /// </summary>
            public NodeState Source { get; } = source;

            /// <summary>
            /// The detached monitored node to present to the provider.
            /// </summary>
            public MonitoredNode2 MonitoredNode { get; } = monitoredNode;

            /// <summary>
            /// Whether a release attempt is already executing for this checkpoint.
            /// </summary>
            public bool Executing { get; set; }
        }

        /// <summary>
        /// Determines whether an owner release may detach a physical link.
        /// </summary>
        internal enum AllEventsReleaseMode
        {
            None,
            Shared,
            Last
        }

        /// <summary>Identifies unscoped all-events calls.</summary>
        private static readonly object s_directAllEventsOwner = new();

        /// <summary>Tracks physical subscription ownership for each exact Server item.</summary>
        private readonly ConditionalWeakTable<IEventMonitoredItem, AllEventsSubscription> m_allEventsSubscriptions =
            new();

        /// <summary>Set once the obsolete overload overrides were inspected.</summary>
        private const int kLegacyEventOverridesKnown = 1;

        /// <summary>Only the obsolete all-events overload without a binding is overridden.</summary>
        private const int kLegacyAllEventsOverride = 2;

        /// <summary>Only the obsolete per-root hook without a root change is overridden.</summary>
        private const int kLegacyRootHookOverride = 4;

        /// <summary>The all-events overload with a binding is overridden.</summary>
        private const int kAllEventsOverride = 8;

        /// <summary>The per-root hook with a root change is overridden.</summary>
        private const int kRootHookOverride = 16;

        /// <summary>The inspected obsolete overload overrides; zero until inspected.</summary>
        private int m_legacyEventOverrides;
    }
}
