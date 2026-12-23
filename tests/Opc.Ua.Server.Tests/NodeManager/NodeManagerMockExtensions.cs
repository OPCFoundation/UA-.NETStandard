// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The handler of a mocked HistoryRead: the requests of the operations routed to the node
    /// manager, and their results and errors, in the order of the routed operations.
    /// </summary>
    internal delegate ValueTask HistoryReadHandler(
        OperationContext context,
        HistoryReadDetails details,
        TimestampsToReturn timestampsToReturn,
        bool releaseContinuationPoints,
        ArrayOf<HistoryReadValueId> nodesToRead,
        IList<HistoryReadResult> results,
        IList<ServiceResult> errors,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets up the services of a mocked node manager with handlers that see the routed
    /// operations as lists.
    /// </summary>
    /// <remarks>
    /// The lists are views of the operations the dispatcher routed to the node manager, by
    /// the position of the operation in the routed slice (not by request index). Setting an
    /// error answers the operation; setting a result answers it with
    /// <see cref="StatusCodes.Good"/> unless an error was set.
    /// </remarks>
    internal static class NodeManagerMockExtensions
    {
        /// <summary>
        /// Sets up HistoryRead with a handler.
        /// </summary>
        public static void SetupHistoryRead(this Mock<IAsyncNodeManager> mock, HistoryReadHandler handler)
        {
            mock.Setup(value => value.HistoryReadAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<HistoryReadDetails>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.IsAny<bool>(),
                    It.IsAny<ReadOnlyMemory<HistoryReadOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    HistoryReadDetails details,
                    TimestampsToReturn timestampsToReturn,
                    bool releaseContinuationPoints,
                    ReadOnlyMemory<HistoryReadOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    var requests = new HistoryReadValueId[operations.Length];
                    var initialErrors = new ServiceResult?[operations.Length];
                    for (int ii = 0; ii < requests.Length; ii++)
                    {
                        requests[ii] = operations.Span[ii].Request;
                        initialErrors[ii] = operations.Span[ii].Error;
                    }
                    var results = new OperationList<HistoryReadResult>(
                        operations.Length,
                        ii => operations.Span[ii].Result!,
                        (ii, result) =>
                        {
                            HistoryReadOperation operation = operations.Span[ii];
                            operation.SetResult(
                                result,
                                ReferenceEquals(operation.Error, initialErrors[ii]) ? null : operation.Error);
                        });
                    var errors = new OperationList<ServiceResult>(
                        operations.Length,
                        ii => operations.Span[ii].Error!,
                        (ii, error) => operations.Span[ii].SetError(error));
                    return handler(
                        context,
                        details,
                        timestampsToReturn,
                        releaseContinuationPoints,
                        requests.ToArrayOf(),
                        results,
                        errors,
                        cancellationToken);
                });
        }

        /// <summary>
        /// Sets up Read with a handler.
        /// </summary>
        public static void SetupRead(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, double, ArrayOf<ReadValueId>, IList<DataValue>, IList<ServiceResult>,
                CancellationToken, ValueTask> handler)
        {
            mock.Setup(value => value.ReadAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<double>(),
                    It.IsAny<ReadOnlyMemory<ReadOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    double maxAge,
                    ReadOnlyMemory<ReadOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    var requests = new ReadValueId[operations.Length];
                    var initialErrors = new ServiceResult?[operations.Length];
                    for (int ii = 0; ii < requests.Length; ii++)
                    {
                        requests[ii] = operations.Span[ii].Request;
                        initialErrors[ii] = operations.Span[ii].Error;
                    }
                    var values = new OperationList<DataValue>(
                        operations.Length,
                        ii => operations.Span[ii].Result,
                        (ii, value) =>
                        {
                            ReadOperation operation = operations.Span[ii];
                            operation.SetResult(
                                value,
                                ReferenceEquals(operation.Error, initialErrors[ii]) ? null : operation.Error);
                        });
                    return handler(
                        context,
                        maxAge,
                        requests.ToArrayOf(),
                        values,
                        Errors(operations.Length, ii => operations.Span[ii].Error, (ii, e) => operations.Span[ii].SetError(e)),
                        cancellationToken);
                });
        }

        /// <summary>
        /// Sets up Browse with a handler that is called for each routed node. It adds references
        /// to the list, which has those already on the page, and returns the continuation point
        /// when the node has more references or <c>null</c> when it has none.
        /// </summary>
        public static void SetupBrowse(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, ContinuationPoint, IList<ReferenceDescription>,
                CancellationToken, ValueTask<ContinuationPoint?>> handler)
        {
            mock.Setup(value => value.BrowseAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<BrowseOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (OperationContext context,
                    ReadOnlyMemory<BrowseOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    for (int ii = 0; ii < operations.Length; ii++)
                    {
                        BrowseOperation operation = operations.Span[ii];
                        int initial = operation.ReferenceCount;
                        var references = new List<ReferenceDescription>();
                        for (int jj = 0; jj < initial; jj++)
                        {
                            references.Add(null!);
                        }
                        ContinuationPoint? next = await handler(
                            context, operation.ContinuationPoint, references, cancellationToken)
                            .ConfigureAwait(false);
                        for (int jj = initial; jj < references.Count; jj++)
                        {
                            operation.AddReference(references[jj]);
                        }
                        if (next == null)
                        {
                            operation.Complete();
                        }
                        else
                        {
                            operation.Suspend();
                        }
                    }
                });
        }

        /// <summary>
        /// Sets up Browse to fail with an exception.
        /// </summary>
        public static void SetupBrowseFailure(this Mock<IAsyncNodeManager> mock, Exception exception)
        {
            mock.SetupBrowse((_, _, _, _) => throw exception);
        }

        /// <summary>
        /// Sets up CreateMonitoredItems with a handler.
        /// </summary>
        public static void SetupCreateMonitoredItems(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, uint, double, TimestampsToReturn, ArrayOf<MonitoredItemCreateRequest>,
                IList<ServiceResult>, IList<MonitoringFilterResult>, IList<IMonitoredItem>, bool,
                MonitoredItemIdFactory, CancellationToken, ValueTask> handler)
        {
            mock.Setup(value => value.CreateMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<uint>(),
                    It.IsAny<double>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ReadOnlyMemory<MonitoredItemCreateOperation>>(),
                    It.IsAny<bool>(),
                    It.IsAny<MonitoredItemIdFactory>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    uint subscriptionId,
                    double publishingInterval,
                    TimestampsToReturn timestampsToReturn,
                    ReadOnlyMemory<MonitoredItemCreateOperation> operations,
                    bool createDurable,
                    MonitoredItemIdFactory monitoredItemIdFactory,
                    CancellationToken cancellationToken) =>
                {
                    var requests = new MonitoredItemCreateRequest[operations.Length];
                    var initialErrors = new ServiceResult?[operations.Length];
                    for (int ii = 0; ii < requests.Length; ii++)
                    {
                        requests[ii] = operations.Span[ii].Request;
                        initialErrors[ii] = operations.Span[ii].Error;
                    }
                    var items = new OperationList<IMonitoredItem>(
                        operations.Length,
                        ii => operations.Span[ii].MonitoredItem!,
                        (ii, item) =>
                        {
                            MonitoredItemCreateOperation operation = operations.Span[ii];
                            operation.SetResult(
                                item,
                                ReferenceEquals(operation.Error, initialErrors[ii]) ? null : operation.Error);
                        });
                    var filterResults = new OperationList<MonitoringFilterResult>(
                        operations.Length,
                        ii => operations.Span[ii].FilterResult!,
                        (ii, result) => operations.Span[ii].SetFilterResult(result));
                    return handler(
                        context,
                        subscriptionId,
                        publishingInterval,
                        timestampsToReturn,
                        requests.ToArrayOf(),
                        Errors(operations.Length, ii => operations.Span[ii].Error, (ii, e) => operations.Span[ii].SetError(e)),
                        filterResults,
                        items,
                        createDurable,
                        monitoredItemIdFactory,
                        cancellationToken);
                });
        }

        /// <summary>
        /// Sets up ModifyMonitoredItems with a handler.
        /// </summary>
        public static void SetupModifyMonitoredItems(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, TimestampsToReturn, IList<IMonitoredItem>, ArrayOf<MonitoredItemModifyRequest>,
                IList<ServiceResult>, IList<MonitoringFilterResult>, CancellationToken, ValueTask> handler)
        {
            mock.Setup(value => value.ModifyMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ReadOnlyMemory<MonitoredItemModifyOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    TimestampsToReturn timestampsToReturn,
                    ReadOnlyMemory<MonitoredItemModifyOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    var requests = new MonitoredItemModifyRequest[operations.Length];
                    for (int ii = 0; ii < requests.Length; ii++)
                    {
                        requests[ii] = operations.Span[ii].Request;
                    }
                    var items = new OperationList<IMonitoredItem>(
                        operations.Length,
                        ii => operations.Span[ii].MonitoredItem,
                        (ii, item) => throw new NotSupportedException());
                    var filterResults = new OperationList<MonitoringFilterResult>(
                        operations.Length,
                        ii => operations.Span[ii].FilterResult!,
                        (ii, result) => operations.Span[ii].SetFilterResult(result));
                    return handler(
                        context,
                        timestampsToReturn,
                        items,
                        requests.ToArrayOf(),
                        Errors(operations.Length, ii => operations.Span[ii].Error, (ii, e) => operations.Span[ii].SetError(e)),
                        filterResults,
                        cancellationToken);
                });
        }

        /// <summary>
        /// Sets up DeleteMonitoredItems with a handler; the processed list tells whether an
        /// operation was answered.
        /// </summary>
        public static void SetupDeleteMonitoredItems(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>, CancellationToken,
                ValueTask> handler)
        {
            mock.Setup(value => value.DeleteMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<MonitoredItemOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    ReadOnlyMemory<MonitoredItemOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    (IList<IMonitoredItem> items, IList<bool> processed, IList<ServiceResult> errors) =
                        MonitoredItemLists(operations);
                    return handler(context, items, processed, errors, cancellationToken);
                });
        }

        /// <summary>
        /// Sets up SetMonitoringMode with a handler; the processed list tells whether an
        /// operation was answered.
        /// </summary>
        public static void SetupSetMonitoringMode(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, MonitoringMode, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>,
                CancellationToken, ValueTask> handler)
        {
            mock.Setup(value => value.SetMonitoringModeAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<MonitoringMode>(),
                    It.IsAny<ReadOnlyMemory<MonitoredItemOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    MonitoringMode monitoringMode,
                    ReadOnlyMemory<MonitoredItemOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    (IList<IMonitoredItem> items, IList<bool> processed, IList<ServiceResult> errors) =
                        MonitoredItemLists(operations);
                    return handler(context, monitoringMode, items, processed, errors, cancellationToken);
                });
        }

        /// <summary>
        /// Sets up TransferMonitoredItems with a handler; the processed list tells whether an
        /// operation was answered.
        /// </summary>
        public static void SetupTransferMonitoredItems(
            this Mock<IAsyncNodeManager> mock,
            Func<OperationContext, bool, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>,
                MonitoredItemTransferOptions, CancellationToken, ValueTask> handler)
        {
            mock.Setup(value => value.TransferMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<bool>(),
                    It.IsAny<ReadOnlyMemory<MonitoredItemOperation>>(),
                    It.IsAny<MonitoredItemTransferOptions>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context,
                    bool sendInitialValues,
                    ReadOnlyMemory<MonitoredItemOperation> operations,
                    MonitoredItemTransferOptions transferOptions,
                    CancellationToken cancellationToken) =>
                {
                    (IList<IMonitoredItem> items, IList<bool> processed, IList<ServiceResult> errors) =
                        MonitoredItemLists(operations);
                    return handler(
                        context, sendInitialValues, items, processed, errors, transferOptions, cancellationToken);
                });
        }

        private static (IList<IMonitoredItem> Items, IList<bool> Processed, IList<ServiceResult> Errors)
            MonitoredItemLists(ReadOnlyMemory<MonitoredItemOperation> operations)
        {
            var initialErrors = new ServiceResult?[operations.Length];
            for (int ii = 0; ii < initialErrors.Length; ii++)
            {
                initialErrors[ii] = operations.Span[ii].Error;
            }
            var items = new OperationList<IMonitoredItem>(
                operations.Length,
                ii => operations.Span[ii].MonitoredItem,
                (ii, item) => throw new NotSupportedException());
            var processed = new OperationList<bool>(
                operations.Length,
                ii => !ReferenceEquals(operations.Span[ii].Error, initialErrors[ii]),
                (ii, value) => { });
            return (items, processed, Errors(
                operations.Length,
                ii => operations.Span[ii].Error,
                (ii, e) => operations.Span[ii].SetError(e)));
        }

        private static OperationList<ServiceResult> Errors(
            int count,
            Func<int, ServiceResult?> get,
            Action<int, ServiceResult> set)
        {
            return new OperationList<ServiceResult>(count, ii => get(ii)!, set);
        }

        /// <summary>
        /// Verifies how often HistoryRead was called.
        /// </summary>
        public static void VerifyHistoryRead(this Mock<IAsyncNodeManager> mock, Times times)
        {
            mock.Verify(value => value.HistoryReadAsync(
                It.IsAny<OperationContext>(),
                It.IsAny<HistoryReadDetails>(),
                It.IsAny<TimestampsToReturn>(),
                It.IsAny<bool>(),
                It.IsAny<ReadOnlyMemory<HistoryReadOperation>>(),
                It.IsAny<CancellationToken>()), times);
        }

        /// <summary>
        /// A list view of the routed operations.
        /// </summary>
        private sealed class OperationList<T> : IList<T>
        {
            public OperationList(int count, Func<int, T> get, Action<int, T> set)
            {
                m_count = count;
                m_get = get;
                m_set = set;
            }

            public T this[int index]
            {
                get => m_get(Check(index));
                set => m_set(Check(index), value);
            }

            public int Count => m_count;

            public bool IsReadOnly => false;

            public void Add(T item)
            {
                throw new NotSupportedException();
            }

            public void Clear()
            {
                throw new NotSupportedException();
            }

            public bool Contains(T item)
            {
                return IndexOf(item) >= 0;
            }

            public void CopyTo(T[] array, int arrayIndex)
            {
                for (int ii = 0; ii < m_count; ii++)
                {
                    array[arrayIndex + ii] = m_get(ii);
                }
            }

            public IEnumerator<T> GetEnumerator()
            {
                for (int ii = 0; ii < m_count; ii++)
                {
                    yield return m_get(ii);
                }
            }

            public int IndexOf(T item)
            {
                for (int ii = 0; ii < m_count; ii++)
                {
                    if (EqualityComparer<T>.Default.Equals(m_get(ii), item))
                    {
                        return ii;
                    }
                }
                return -1;
            }

            public void Insert(int index, T item)
            {
                throw new NotSupportedException();
            }

            public bool Remove(T item)
            {
                throw new NotSupportedException();
            }

            public void RemoveAt(int index)
            {
                throw new NotSupportedException();
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }

            private int Check(int index)
            {
                if ((uint)index >= (uint)m_count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }
                return index;
            }

            private readonly int m_count;
            private readonly Func<int, T> m_get;
            private readonly Action<int, T> m_set;
        }
    }
}
