// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The event subscription changes and condition refreshes of a node manager as one call per
    /// item, for mocked node managers.
    /// </summary>
    public interface IEventItemCalls
    {
        ValueTask<ServiceResult> SubscribeToEventsAsync(
            OperationContext context,
            NodeHandle sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken);

        ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken);

        ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken);
    }

    internal static class EventItemCallsExtensions
    {
        /// <summary>
        /// Gets the mock that receives every event subscription operation of the node manager as a
        /// call of its own. A call without a setup succeeds.
        /// </summary>
        public static Mock<IEventItemCalls> EventCalls<TManager>(this Mock<TManager> mock)
            where TManager : class, IAsyncNodeManager
        {
            if (!ItemCallMocks<IEventItemCalls>.GetOrCreate(mock, out Mock<IEventItemCalls> calls))
            {
                return calls;
            }
            mock.Setup(value => value.SubscribeToEventsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<EventSubscriptionOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    OperationContext context,
                    ReadOnlyMemory<EventSubscriptionOperation> operations,
                    CancellationToken cancellationToken) =>
                    SubscribeAsync(calls.Object, context, operations, cancellationToken));
            mock.Setup(value => value.ConditionRefreshAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<ConditionRefreshOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    OperationContext context,
                    ReadOnlyMemory<ConditionRefreshOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    var items = new List<IEventMonitoredItem>();
                    foreach (ConditionRefreshOperation operation in operations.Span)
                    {
                        items.Add(operation.MonitoredItem);
                    }
                    return RefreshAsync(calls.Object, context, items, cancellationToken);
                });
            return calls;
        }

        private static async ValueTask RefreshAsync(
            IEventItemCalls calls,
            OperationContext context,
            List<IEventMonitoredItem> items,
            CancellationToken cancellationToken)
        {
            await calls.ConditionRefreshAsync(context, items, cancellationToken).ConfigureAwait(false);
        }

        private static async ValueTask SubscribeAsync(
            IEventItemCalls calls,
            OperationContext context,
            ReadOnlyMemory<EventSubscriptionOperation> operations,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < operations.Length; ii++)
            {
                EventSubscriptionOperation operation = operations.Span[ii];
                try
                {
                    operation.SetError((operation.Handle is { } handle
                        ? await calls.SubscribeToEventsAsync(
                            context, handle, operation.SubscriptionId, operation.MonitoredItem,
                            operation.Unsubscribe, cancellationToken).ConfigureAwait(false)
                        : await calls.SubscribeToAllEventsAsync(
                            context, operation.SubscriptionId, operation.MonitoredItem,
                            operation.Unsubscribe, operation.Binding, cancellationToken).ConfigureAwait(false)) ?? ServiceResult.Good);
                }
                catch (Exception exception)
                {
                    operation.SetException(exception);
                }
            }
        }
    }
}
