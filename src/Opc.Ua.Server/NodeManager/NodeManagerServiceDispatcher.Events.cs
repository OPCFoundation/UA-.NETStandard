// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NotificationDispatchLease = Opc.Ua.Server.NodeManagerEventSources.NotificationDispatchLease;

namespace Opc.Ua.Server
{
    internal sealed partial class NodeManagerServiceDispatcher
    {
        /// <summary>
        /// Refreshes the conditions of event monitored items. Each node manager gets only the items
        /// it reports events to; a node manager without such items is not called.
        /// </summary>
        internal async ValueTask ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            IAsyncNodeManager[] activeNodeManagers = [.. GetRouting(context).VisibleNodeManagers];
            IList<IEventMonitoredItem> remaining = monitoredItems;
            var refreshed = new Dictionary<IEventMonitoredItem, EventItemSource>(
                MonitoredItemReferenceComparer.Instance);
            for (int attempt = 1; ; attempt++)
            {
                await RefreshConditionsOnceAsync(
                    context, activeNodeManagers, remaining, refreshed, cancellationToken).ConfigureAwait(false);

                // an item that moved to another source meanwhile is refreshed there. The callback
                // of a later owner can also move an item that was refreshed before it.
                var moved = new List<IEventMonitoredItem>();
                foreach (IEventMonitoredItem item in monitoredItems)
                {
                    if (item is { MonitoringAllEvents: false, NodeManager: not null } &&
                        !(refreshed.TryGetValue(item, out EventItemSource source) && source.IsCurrent(item)))
                    {
                        moved.Add(item);
                    }
                }
                if (moved.Count == 0 || attempt == MaxSourceAttempts || cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                remaining = moved;
                activeNodeManagers = [.. m_nodeManagers.Revision.VisibleNodeManagers];
            }
        }

        /// <summary>
        /// Refreshes the conditions of the items at the sources they have now.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="activeNodeManagers">The node managers that can be called.</param>
        /// <param name="monitoredItems">The items to refresh.</param>
        /// <param name="refreshed">
        /// Receives the sources of the items of single notifiers that kept them until their owner was done.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask RefreshConditionsOnceAsync(
            OperationContext context,
            IAsyncNodeManager[] activeNodeManagers,
            IList<IEventMonitoredItem> monitoredItems,
            Dictionary<IEventMonitoredItem, EventItemSource> refreshed,
            CancellationToken cancellationToken)
        {
            NotificationDispatchLease[] dispatches =
                m_eventSources.GetConditionRefreshDispatches(
                    activeNodeManagers,
                    monitoredItems);
            try
            {
                foreach (NotificationDispatchLease dispatch in dispatches)
                {
                    try
                    {
                        ConditionRefreshOperation[] operations = dispatch.CreateRefreshOperations(context);
                        if (operations.Length > 0)
                        {
                            await dispatch.NodeManager
                                .ConditionRefreshAsync(context, operations, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (Exception e)
                    {
                        m_logger.ErrorCallingConditionRefreshAsyncOnAsyncNodeManager(e);
                    }
                    finally
                    {
                        dispatch.Dispose();
                    }
                    for (int ii = 0; ii < dispatch.MonitoredItems.Length; ii++)
                    {
                        if (dispatch.HasRoutedSource(ii))
                        {
                            refreshed[dispatch.MonitoredItems[ii]] = dispatch.GetRoutedSource(ii);
                        }
                    }
                }
            }
            finally
            {
                NodeManagerEventSources.DisposeNotificationDispatches(dispatches);
            }
        }

        /// <summary>
        /// Holds the owners of changes until the request is done with them, so that none is
        /// disposed while its callback runs or before a moved item is released from it.
        /// </summary>
        /// <param name="context">The context of the request, whose view keeps its owners alive.</param>
        /// <param name="changes">The changes to pass to their owners.</param>
        /// <param name="admissions">Receives the owners to hold; the caller disposes it.</param>
        /// <param name="isRetry">
        /// Whether the items moved to their owners during the request. Such an owner is only called
        /// while it is held. The first owner of an item can also be a retired one that serves its
        /// remaining items, which admits nothing any more.
        /// </param>
        /// <returns>The changes to dispatch.</returns>
        private List<EventSubscriptionChange> AdmitOwners(
            OperationContext context,
            List<EventSubscriptionChange> changes,
            OwnerAdmissions admissions,
            bool isRetry)
        {
            NodeManagerRoutingTable.RoutingSnapshot? pinned = context.Execution.RoutingSnapshot;
            var admitted = new List<EventSubscriptionChange>(changes.Count);
            foreach (EventSubscriptionChange change in changes)
            {
                if (pinned?.TryGetSourceGeneration(change.Owner, out _) == true ||
                    admissions.TryHold(m_nodeManagers, change.Owner) ||
                    !isRetry)
                {
                    admitted.Add(change);
                }
            }
            return admitted;
        }

        /// <summary>
        /// Passes the changes to their owners: each owner gets its changes in one call, several
        /// owners run concurrently. The outcome is recorded in the changes; an owner that fails
        /// fails the changes it reported no result for.
        /// </summary>
        private static async ValueTask ChangeEventSubscriptionsAsync(
            OperationContext context,
            List<EventSubscriptionChange> changes,
            CancellationToken cancellationToken)
        {
            if (changes.Count == 0)
            {
                return;
            }

            var owners = OwnerPartition.Create(changes.Count);
            EventSubscriptionOperation[]? operations = null;
            try
            {
                for (int ii = 0; ii < changes.Count; ii++)
                {
                    owners.Assign(ii, changes[ii].Owner);
                }
                operations = owners.RentOperations<EventSubscriptionOperation>();
                owners.BeginPlacement();
                for (int ii = 0; ii < changes.Count; ii++)
                {
                    operations[owners.Place(ii)] = new EventSubscriptionOperation(changes[ii]);
                }

                await owners.InvokeAsync(
                    operations,
                    (Context: context, Changes: changes, CancellationToken: cancellationToken),
                    static (owner, slice, state) => ChangeOwnerSubscriptionsAsync(
                        owner, slice, state.Context, state.Changes, state.CancellationToken))
                    .ConfigureAwait(false);
            }
            finally
            {
                OwnerPartition.ReturnOperations(operations);
                owners.Return();
            }
        }

        private static async ValueTask ChangeOwnerSubscriptionsAsync(
            IAsyncNodeManager owner,
            ReadOnlyMemory<EventSubscriptionOperation> operations,
            OperationContext context,
            List<EventSubscriptionChange> changes,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                operations = SelectCurrentOperations(operations);
                if (operations.IsEmpty)
                {
                    return;
                }
                await owner.SubscribeToEventsAsync(context, operations, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                foreach (EventSubscriptionChange change in changes)
                {
                    if (ReferenceEquals(change.Owner, owner) && !change.HasOutcome)
                    {
                        change.SetException(exception);
                    }
                }
            }
        }

        /// <summary>
        /// Gets the operations whose items still have the source they were routed to; the callback
        /// of another owner can have replaced it.
        /// </summary>
        private static ReadOnlyMemory<EventSubscriptionOperation> SelectCurrentOperations(
            ReadOnlyMemory<EventSubscriptionOperation> operations)
        {
            int count = 0;
            foreach (EventSubscriptionOperation operation in operations.Span)
            {
                operation.Change.IsDispatched = operation.Change.IsSourceCurrent;
                count += operation.Change.IsDispatched ? 1 : 0;
            }
            if (count == operations.Length)
            {
                return operations;
            }

            var current = new EventSubscriptionOperation[count];
            int next = 0;
            foreach (EventSubscriptionOperation operation in operations.Span)
            {
                if (operation.Change.IsDispatched)
                {
                    current[next++] = operation;
                }
            }
            return current;
        }

        /// <summary>
        /// Subscribes new or existing items of single notifiers. A node manager can be replaced
        /// meanwhile, also by the callback of another owner. An item that moved to another source is
        /// released from the owner it left and passed to its new one, which replaces its entry in
        /// <paramref name="changes"/>. Changes that are done already are passed on only when their
        /// item moved since.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="changes">
        /// The changes, created by <see cref="EventSubscriptionChange.AtRoutedSource"/> or
        /// <see cref="EventSubscriptionChange.AtCurrentSource"/>.
        /// </param>
        /// <param name="admissions">Receives the owners to hold; the caller disposes it.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask SubscribeNotifierItemsAsync(
            OperationContext context,
            List<EventSubscriptionChange> changes,
            OwnerAdmissions admissions,
            CancellationToken cancellationToken)
        {
            List<EventSubscriptionChange> dispatched = SelectNewChanges(changes);
            for (int attempt = 1; ; attempt++)
            {
                await ChangeEventSubscriptionsAsync(
                    context,
                    AdmitOwners(context, dispatched, admissions, isRetry: attempt > 1),
                    cancellationToken).ConfigureAwait(false);

                // the callback of a retry can also move an item that was subscribed before it.
                List<int>? moved = null;
                for (int ii = 0; ii < changes.Count; ii++)
                {
                    if (!changes[ii].IsDispatched || !changes[ii].IsSourceCurrent)
                    {
                        (moved ??= []).Add(ii);
                    }
                }
                if (moved == null)
                {
                    return;
                }

                bool released = await ReleaseMovedItemsAsync(context, changes, moved).ConfigureAwait(false);

                var retries = new List<EventSubscriptionChange>();
                foreach (int position in moved)
                {
                    EventSubscriptionChange change = changes[position];
                    var retry = EventSubscriptionChange.AtCurrentSource(
                        change.Index, change.SubscriptionId, change.MonitoredItem, unsubscribe: false);
                    if (retry == null)
                    {
                        // an item that lost its source needs no owner.
                        retry = new EventSubscriptionChange(
                            change.Index,
                            change.Owner,
                            change.Handle,
                            change.SubscriptionId,
                            change.MonitoredItem,
                            unsubscribe: false);
                        retry.SetResult(
                            MonitoredItemBinding.IsDetached(change.MonitoredItem)
                                ? ServiceResult.Good
                                : StatusCodes.BadNodeIdUnknown);
                    }
                    else if (cancellationToken.IsCancellationRequested)
                    {
                        retry.SetException(new OperationCanceledException(cancellationToken));
                    }
                    else if (attempt >= MaxSourceAttempts)
                    {
                        retry.SetResult(StatusCodes.BadInvalidState);
                    }
                    else
                    {
                        retries.Add(retry);
                    }
                    retry.ReleaseFailure = change.ReleaseFailure;
                    changes[position] = retry;
                }

                // the callback of a release can move further items. This ends after the last
                // attempt too, because a released item is not passed to an owner again then.
                if (retries.Count == 0 && !released)
                {
                    return;
                }
                dispatched = retries;
            }
        }

        /// <summary>
        /// Gets the changes that were not passed to their owners yet.
        /// </summary>
        private static List<EventSubscriptionChange> SelectNewChanges(List<EventSubscriptionChange> changes)
        {
            return changes.FindAll(static change => !change.IsDispatched && !change.HasOutcome);
        }

        /// <summary>
        /// Releases items from the owners that subscribed them before they moved to another one.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="changes">The changes of the request.</param>
        /// <param name="moved">The positions of the moved items in <paramref name="changes"/>.</param>
        /// <returns>Whether an owner was called.</returns>
        private ValueTask<bool> ReleaseMovedItemsAsync(
            OperationContext context,
            List<EventSubscriptionChange> changes,
            List<int> moved)
        {
            var left = new List<EventSubscriptionChange>();
            foreach (int position in moved)
            {
                if (changes[position].IsDispatched)
                {
                    left.Add(changes[position]);
                }
            }
            return ReleaseLeftOwnersAsync(context, left, MaxSourceAttempts);
        }

        /// <summary>
        /// Releases items from the owners they left. A release that fails is repeated; when it does
        /// not succeed either, <see cref="EventSubscriptionChange.ReleaseFailure"/> has the reason.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="left">The changes that were passed to the owners the items left.</param>
        /// <param name="attempts">How often an owner is asked.</param>
        /// <returns>Whether an owner was called.</returns>
        private async ValueTask<bool> ReleaseLeftOwnersAsync(
            OperationContext context,
            List<EventSubscriptionChange> left,
            int attempts)
        {
            bool called = false;
            for (int attempt = 0; attempt < attempts && left.Count > 0; attempt++)
            {
                var changes = new List<EventSubscriptionChange>(left.Count);
                var releases = new List<EventSubscriptionChange>(left.Count);
                foreach (EventSubscriptionChange change in left)
                {
                    change.ReleaseFailure = null;

                    // the registration at the same owner belongs to the new source.
                    if (!ReferenceEquals(change.MonitoredItem.NodeManager, change.Owner))
                    {
                        changes.Add(change);
                        releases.Add(new EventSubscriptionChange(
                            change.Index,
                            change.Owner,
                            change.Handle,
                            change.SubscriptionId,
                            change.MonitoredItem,
                            unsubscribe: true));
                    }
                }

                await ChangeEventSubscriptionsAsync(context, releases, CancellationToken.None)
                    .ConfigureAwait(false);
                called |= releases.Count > 0;

                left = [];
                for (int ii = 0; ii < releases.Count; ii++)
                {
                    if (LogReleaseFailure(releases[ii]) is { } failure)
                    {
                        changes[ii].ReleaseFailure = ServiceResult.Create(
                            failure,
                            StatusCodes.BadUnexpectedError,
                            "The event source that the monitored item left did not release it.");
                        left.Add(changes[ii]);
                    }
                }
            }
            return called;
        }

        /// <summary>
        /// Releases withdrawn items of single notifiers from their owners. An item that lost its
        /// source meanwhile is released already; one that moved to another source is released there,
        /// and that change replaces its entry in <paramref name="changes"/>.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="changes">
        /// The changes, created by <see cref="EventSubscriptionChange.AtCurrentSource"/>. Those that
        /// are done already are passed on only when their item moved since.
        /// </param>
        /// <param name="admissions">Receives the owners to hold; the caller disposes it.</param>
        private async ValueTask ReleaseNotifierItemsAsync(
            OperationContext context,
            List<EventSubscriptionChange> changes,
            OwnerAdmissions admissions)
        {
            List<EventSubscriptionChange> dispatched = SelectNewChanges(changes);
            for (int attempt = 1; ; attempt++)
            {
                await ChangeEventSubscriptionsAsync(
                    context,
                    AdmitOwners(context, dispatched, admissions, isRetry: attempt > 1),
                    CancellationToken.None).ConfigureAwait(false);

                if (attempt > 1)
                {
                    foreach (EventSubscriptionChange change in dispatched)
                    {
                        if (change.IsDispatched &&
                            change.IsSourceCurrent &&
                            change.Exception == null &&
                            !IsEventReleaseFailure(change.Result))
                        {
                            // released at this source before the item was bound to it again.
                            change.SetResult(ServiceResult.Good);
                        }
                    }
                }

                // an item that moved while its release failed is still registered at the owner it left;
                // one that lost its source has no registration left to release.
                var left = new List<EventSubscriptionChange>();
                foreach (EventSubscriptionChange change in changes)
                {
                    if (change.IsDispatched &&
                        !change.IsSourceCurrent &&
                        LogReleaseFailure(change) != null &&
                        change.MonitoredItem.NodeManager != null)
                    {
                        left.Add(change);
                    }
                }
                await ReleaseLeftOwnersAsync(context, left, MaxSourceAttempts - 1).ConfigureAwait(false);

                // the callback of a retry can also move an item that was released before it.
                var retries = new List<EventSubscriptionChange>();
                for (int ii = 0; ii < changes.Count; ii++)
                {
                    EventSubscriptionChange change = changes[ii];
                    if (change.IsDispatched && change.IsSourceCurrent)
                    {
                        continue;
                    }
                    var retry = EventSubscriptionChange.AtCurrentSource(
                        change.Index, change.SubscriptionId, change.MonitoredItem, unsubscribe: true);
                    if (retry == null)
                    {
                        retry = new EventSubscriptionChange(
                            change.Index,
                            change.Owner,
                            change.Handle,
                            change.SubscriptionId,
                            change.MonitoredItem,
                            unsubscribe: true);
                        retry.SetResult(ServiceResult.Good);
                    }
                    else if (attempt == MaxSourceAttempts)
                    {
                        // an owner that was not called although the item is still there is retired,
                        // and drops the withdrawn item with its other registrations.
                        retry.SetResult(
                            !change.IsDispatched && change.IsSourceCurrent && !change.HasOutcome
                                ? ServiceResult.Good
                                : StatusCodes.BadInvalidState);
                    }
                    else
                    {
                        retries.Add(retry);
                    }
                    retry.ReleaseFailure = change.ReleaseFailure;
                    changes[ii] = retry;
                }
                if (retries.Count == 0)
                {
                    return;
                }
                dispatched = retries;
            }
        }

        /// <summary>
        /// Logs the failed release of an item from a source it no longer has.
        /// </summary>
        /// <returns>The failure, or <c>null</c> when the item was released.</returns>
        private Exception? LogReleaseFailure(EventSubscriptionChange release)
        {
            Exception? failure = release.Exception ??
                (IsEventReleaseFailure(release.Result)
                    ? new ServiceResultException(release.Result)
                    : null);
            if (failure != null)
            {
                m_logger.MonitoredItemOwnerDispatchFailed(failure, release.Owner.GetType().Name);
            }
            return failure;
        }

        /// <summary>
        /// Gets the result of a change of an existing item, reporting failures while preserving
        /// request cancellation.
        /// </summary>
        private ServiceResult GetEventSubscriptionResult(
            EventSubscriptionChange change,
            CancellationToken cancellationToken)
        {
            if (change.Exception is { } exception)
            {
                if (exception is OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return GetMonitoredItemDispatchFailure(change.Owner, exception);
            }
            ServiceResult result = change.ItemResult;
            if (ServiceResult.IsBad(result))
            {
                m_logger.MonitoredItemOwnerDispatchFailed(
                    result.GetServiceResultException(), change.Owner.GetType().Name);
            }
            return result;
        }

        /// <summary>
        /// Subscribes new monitored items to the notifiers of their owners. The items an owner
        /// refuses are released again, including what the owner subscribed before it failed; the
        /// other items are handed over to the subscription and stay in <paramref name="created"/>. The
        /// callback of such a release, or one that ran since an earlier call for the same items, can
        /// move one of them, which then follows its source and can be refused as well.
        /// </summary>
        private async ValueTask SubscribeCreatedNotifierItemsAsync(
            OperationContext context,
            List<EventSubscriptionChange> created,
            IList<ServiceResult> errors,
            IList<IMonitoredItem> monitoredItems,
            OwnerAdmissions admissions,
            CancellationToken cancellationToken)
        {
            bool cancelled = false;
            while (true)
            {
                await SubscribeNotifierItemsAsync(context, created, admissions, cancellationToken)
                    .ConfigureAwait(false);

                // every round but the last one refuses an item, so this ends.
                List<EventSubscriptionChange> refused = RemoveRefusedItems(created, errors, monitoredItems);
                if (refused.Count == 0)
                {
                    break;
                }
                cancelled |= await ReleaseRefusedItemsAsync(context, refused, errors, admissions)
                    .ConfigureAwait(false);
            }

            foreach (EventSubscriptionChange change in created)
            {
                monitoredItems[change.Index] = change.MonitoredItem;
                errors[change.Index] = StatusCodes.Good;
            }
            if (cancelled)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        /// <summary>
        /// Withdraws the new items their owners refused, and records the errors.
        /// </summary>
        /// <param name="created">The changes of the new items; the refused ones are removed.</param>
        /// <param name="errors">Receives the errors.</param>
        /// <param name="monitoredItems">The items handed over so far; the refused ones are removed.</param>
        /// <returns>The changes that release the refused items.</returns>
        private List<EventSubscriptionChange> RemoveRefusedItems(
            List<EventSubscriptionChange> created,
            IList<ServiceResult> errors,
            IList<IMonitoredItem> monitoredItems)
        {
            var releases = new List<EventSubscriptionChange>();
            created.RemoveAll(change =>
            {
                ServiceResult error = change.ItemResult;
                if (change.Exception is { } exception)
                {
                    m_logger.NodeManagerThrewAnExceptionSubscribingToAll(exception, change.Owner.GetType().Name);
                    error = CreateEventStartupFailure(exception);
                }
                if (!ServiceResult.IsBad(error))
                {
                    return false;
                }
                errors[change.Index] = error;
                monitoredItems[change.Index] = null!;
                Server.EventManager.DeleteMonitoredItem(change.MonitoredItem.Id);
                releases.Add(new EventSubscriptionChange(
                    change.Index,
                    change.Owner,
                    change.Handle,
                    change.SubscriptionId,
                    change.MonitoredItem,
                    unsubscribe: true));
                return true;
            });
            return releases;
        }

        /// <summary>
        /// Releases refused new items from their owners and disposes them.
        /// </summary>
        /// <returns>Whether an item was refused because the request was cancelled.</returns>
        private async ValueTask<bool> ReleaseRefusedItemsAsync(
            OperationContext context,
            List<EventSubscriptionChange> releases,
            IList<ServiceResult> errors,
            OwnerAdmissions admissions)
        {
            bool cancelled = false;

            // an owner that is retired and not held never got the item.
            await ChangeEventSubscriptionsAsync(
                context,
                AdmitOwners(context, releases, admissions, isRetry: true),
                CancellationToken.None).ConfigureAwait(false);
            foreach (EventSubscriptionChange release in releases)
            {
                ServiceResult error = errors[release.Index];
                Exception? failure = release.Exception;
                if (failure == null && IsEventReleaseFailure(release.Result))
                {
                    failure = new ServiceResultException(release.Result);
                }
                if (failure != null)
                {
                    errors[release.Index] = CreateEventCompensationFailure(error, [failure]);
                }
                else
                {
                    cancelled |= error.StatusCode == StatusCodes.BadRequestCancelledByClient;
                }
                release.MonitoredItem.Dispose();
            }
            return cancelled;
        }

        private static ServiceResult CreateEventStartupFailure(Exception exception)
        {
            return exception is ServiceResultException serviceFailure
                ? new ServiceResult(serviceFailure)
                : ServiceResult.Create(
                    exception,
                    exception is OperationCanceledException
                        ? StatusCodes.BadRequestCancelledByClient
                        : StatusCodes.BadUnexpectedError,
                    "Event source startup failed.");
        }

        private static ServiceResult CreateEventCompensationFailure(
            ServiceResult error,
            List<Exception> compensationFailures)
        {
            compensationFailures.Insert(0, new ServiceResultException(error));
            return ServiceResult.Create(
                new AggregateException(compensationFailures),
                StatusCodes.BadUnexpectedError,
                "Event subscription creation and compensation both failed.");
        }

        /// <summary>
        /// Whether the release of an item failed; an owner that does not know the notifier or the
        /// item holds nothing for it.
        /// </summary>
        private static bool IsEventReleaseFailure(ServiceResult result)
        {
            return ServiceResult.IsBad(result) &&
                result.StatusCode != StatusCodes.BadNodeIdUnknown &&
                result.StatusCode != StatusCodes.BadMonitoredItemIdInvalid;
        }

        /// <summary>
        /// How often an item is passed to an owner while its source is replaced again and again.
        /// </summary>
        private const int MaxSourceAttempts = 3;

        /// <summary>
        /// Holds owners that the view of a request does not keep alive.
        /// </summary>
        private sealed class OwnerAdmissions : IDisposable
        {
            /// <summary>
            /// Holds an owner until this object is disposed.
            /// </summary>
            /// <param name="nodeManagers">The current node managers.</param>
            /// <param name="owner">The owner to hold.</param>
            /// <returns>Whether the owner is held; a retired one admits nothing any more.</returns>
            public bool TryHold(NodeManagerRoutingTable nodeManagers, IAsyncNodeManager owner)
            {
                foreach ((IAsyncNodeManager held, _, _) in m_held)
                {
                    if (ReferenceEquals(held, owner))
                    {
                        return true;
                    }
                }
                if (!nodeManagers.Revision.TryGetSourceGeneration(owner, out NodeManagerGeneration? generation) ||
                    !generation!.Gate.TryEnter(out int slot))
                {
                    return false;
                }
                m_held.Add((owner, generation.Gate, slot));
                return true;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                foreach ((_, GenerationGate gate, int slot) in m_held)
                {
                    gate.Exit(slot);
                }
                m_held.Clear();
            }

            private readonly List<(IAsyncNodeManager Owner, GenerationGate Gate, int Slot)> m_held = [];
        }
    }
}
