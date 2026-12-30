// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Groups the operations of one service call by the node manager that owns them: a
    /// counting sort over pooled arrays that keeps the request order within each owner.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Usage: <see cref="Create"/>, <see cref="Assign"/> every routed operation, then
    /// <see cref="BeginPlacement"/> and <see cref="Place"/> every routed operation in request
    /// order into one operation array, and dispatch the slices
    /// (<see cref="GetOwner"/>, <see cref="GetStart"/>, <see cref="GetLength"/>).
    /// <see cref="Return"/> returns the pooled arrays.
    /// </para>
    /// <para>
    /// A request routes to one node manager in the common case, so the distinct owners are
    /// found by a linear reference compare.
    /// </para>
    /// </remarks>
    internal struct OwnerPartition
    {
        /// <summary>
        /// Creates the partition of a request.
        /// </summary>
        /// <param name="count">The number of operations of the request.</param>
        public static OwnerPartition Create(int count)
        {
            var partition = new OwnerPartition
            {
                m_groups = count == 0 ? [] : ArrayPool<int>.Shared.Rent(count)
            };
            partition.m_groups.AsSpan(0, count).Fill(-1);
            return partition;
        }

        /// <summary>
        /// The number of distinct owners.
        /// </summary>
        public readonly int OwnerCount => m_ownerCount;

        /// <summary>
        /// The number of routed operations.
        /// </summary>
        public readonly int RoutedCount => m_routedCount;

        /// <summary>
        /// Whether the operation at the request index is routed.
        /// </summary>
        public readonly bool IsRouted(int index)
        {
            return m_groups![index] >= 0;
        }

        /// <summary>
        /// Routes the operation at the request index to its owner.
        /// </summary>
        public void Assign(int index, IAsyncNodeManager owner)
        {
            int group = -1;
            for (int ii = 0; ii < m_ownerCount; ii++)
            {
                if (ReferenceEquals(m_owners![ii], owner))
                {
                    group = ii;
                    break;
                }
            }

            if (group < 0)
            {
                if (m_owners == null || m_ownerCount == m_owners.Length)
                {
                    Grow();
                }
                group = m_ownerCount++;
                m_owners![group] = owner;
                m_counts![group] = 0;
            }

            m_groups![index] = group;
            m_counts![group]++;
            m_routedCount++;
        }

        /// <summary>
        /// Computes the slice of every owner; call once after the last <see cref="Assign"/>.
        /// </summary>
        public void BeginPlacement()
        {
            int start = 0;
            for (int ii = 0; ii < m_ownerCount; ii++)
            {
                m_starts![ii] = start;
                m_next![ii] = start;
                start += m_counts![ii];
            }
        }

        /// <summary>
        /// Returns the position of a routed operation in the operation array. Call in
        /// request order to keep the request order within each owner.
        /// </summary>
        public int Place(int index)
        {
            return m_next![m_groups![index]]++;
        }

        /// <summary>
        /// The owner of a slice.
        /// </summary>
        public readonly IAsyncNodeManager GetOwner(int group)
        {
            return m_owners![group];
        }

        /// <summary>
        /// The owner of a routed operation.
        /// </summary>
        public readonly IAsyncNodeManager GetOwnerOf(int index)
        {
            return m_owners![m_groups![index]];
        }

        /// <summary>
        /// The start of the slice of an owner in the operation array.
        /// </summary>
        public readonly int GetStart(int group)
        {
            return m_starts![group];
        }

        /// <summary>
        /// The length of the slice of an owner.
        /// </summary>
        public readonly int GetLength(int group)
        {
            return m_counts![group];
        }

        /// <summary>
        /// Returns the pooled arrays.
        /// </summary>
        public void Return()
        {
            if (m_groups != null && m_groups.Length != 0)
            {
                ArrayPool<int>.Shared.Return(m_groups);
            }
            if (m_owners != null)
            {
                Array.Clear(m_owners, 0, m_ownerCount);
                ArrayPool<IAsyncNodeManager>.Shared.Return(m_owners);
                ArrayPool<int>.Shared.Return(m_counts!);
                ArrayPool<int>.Shared.Return(m_starts!);
                ArrayPool<int>.Shared.Return(m_next!);
            }
            this = default;
        }

        /// <summary>
        /// Rents an operation array of the routed operations.
        /// </summary>
        /// <typeparam name="TOperation">The operation type.</typeparam>
        public readonly TOperation[] RentOperations<TOperation>()
        {
            return ArrayPool<TOperation>.Shared.Rent(m_routedCount);
        }

        /// <summary>
        /// Returns an operation array of <see cref="RentOperations{TOperation}"/>.
        /// </summary>
        /// <typeparam name="TOperation">The operation type.</typeparam>
        public static void ReturnOperations<TOperation>(TOperation[]? operations)
        {
            if (operations != null)
            {
                // the operations reference the request: release them.
                ArrayPool<TOperation>.Shared.Return(operations, clearArray: true);
            }
        }

        /// <summary>
        /// Calls every owner with its slice. A single owner is awaited directly; several
        /// owners run concurrently, and when one fails the others complete before the first
        /// failure is rethrown.
        /// </summary>
        /// <typeparam name="TOperation">The operation type.</typeparam>
        /// <typeparam name="TState">The state type.</typeparam>
        /// <param name="operations">The operations, grouped by owner.</param>
        /// <param name="state">The state passed to <paramref name="invoke"/>.</param>
        /// <param name="invoke">Calls one owner with its slice.</param>
        public readonly ValueTask InvokeAsync<TOperation, TState>(
            TOperation[] operations,
            TState state,
            Func<IAsyncNodeManager, ReadOnlyMemory<TOperation>, TState, ValueTask> invoke)
        {
            if (m_ownerCount == 0)
            {
                return default;
            }

            if (m_ownerCount == 1)
            {
                return invoke(m_owners![0], new ReadOnlyMemory<TOperation>(operations, 0, m_counts![0]), state);
            }

            var tasks = new Task[m_ownerCount];
            for (int ii = 0; ii < tasks.Length; ii++)
            {
                try
                {
                    tasks[ii] = invoke(
                        m_owners![ii],
                        new ReadOnlyMemory<TOperation>(operations, m_starts![ii], m_counts![ii]),
                        state).AsTask();
                }
                catch (Exception e)
                {
                    tasks[ii] = Task.FromException(e);
                }
            }
            return new ValueTask(Task.WhenAll(tasks));
        }

        private void Grow()
        {
            int size = m_owners == null ? 4 : m_owners.Length * 2;
            IAsyncNodeManager[] owners = ArrayPool<IAsyncNodeManager>.Shared.Rent(size);
            int[] counts = ArrayPool<int>.Shared.Rent(size);
            int[] starts = ArrayPool<int>.Shared.Rent(size);
            int[] next = ArrayPool<int>.Shared.Rent(size);
            if (m_owners != null)
            {
                Array.Copy(m_owners, owners, m_ownerCount);
                Array.Copy(m_counts!, counts, m_ownerCount);
                Array.Clear(m_owners, 0, m_ownerCount);
                ArrayPool<IAsyncNodeManager>.Shared.Return(m_owners);
                ArrayPool<int>.Shared.Return(m_counts!);
                ArrayPool<int>.Shared.Return(m_starts!);
                ArrayPool<int>.Shared.Return(m_next!);
            }
            m_owners = owners;
            m_counts = counts;
            m_starts = starts;
            m_next = next;
        }

        private int[]? m_groups;
        private IAsyncNodeManager[]? m_owners;
        private int[]? m_counts;
        private int[]? m_starts;
        private int[]? m_next;
        private int m_ownerCount;
        private int m_routedCount;
    }
}
