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
                        await dispatch.NodeManager
                            .ConditionRefreshAsync(
                                context,
                                dispatch.CreateRefreshOperations(context),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        m_logger.ErrorCallingConditionRefreshAsyncOnAsyncNodeManager(e);
                    }
                    finally
                    {
                        dispatch.Dispose();
                    }
                }
            }
            finally
            {
                NodeManagerEventSources.DisposeNotificationDispatches(dispatches);
            }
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
            ServiceResult result = change.Result;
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
        /// other items are handed over to the subscription.
        /// </summary>
        private async ValueTask SubscribeCreatedNotifierItemsAsync(
            OperationContext context,
            List<EventSubscriptionChange> created,
            IList<ServiceResult> errors,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken)
        {
            await ChangeEventSubscriptionsAsync(context, created, cancellationToken).ConfigureAwait(false);

            List<EventSubscriptionChange>? releases = null;
            foreach (EventSubscriptionChange change in created)
            {
                ServiceResult error = change.Result;
                if (change.Exception is { } exception)
                {
                    m_logger.NodeManagerThrewAnExceptionSubscribingToAll(exception, change.Owner.GetType().Name);
                    error = CreateEventStartupFailure(exception);
                }
                if (ServiceResult.IsBad(error))
                {
                    errors[change.Index] = error;
                    Server.EventManager.DeleteMonitoredItem(change.MonitoredItem.Id);
                    (releases ??= []).Add(new EventSubscriptionChange(
                        change.Index,
                        change.Owner,
                        change.Handle,
                        change.SubscriptionId,
                        change.MonitoredItem,
                        unsubscribe: true));
                    continue;
                }
                monitoredItems[change.Index] = change.MonitoredItem;
                errors[change.Index] = StatusCodes.Good;
            }
            if (releases == null)
            {
                return;
            }

            bool cancelled = false;
            await ChangeEventSubscriptionsAsync(context, releases, CancellationToken.None).ConfigureAwait(false);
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
            if (cancelled)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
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
    }
}
