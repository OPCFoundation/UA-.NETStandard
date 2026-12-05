// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The pooled per-request storage of a Read: the result values that become the
    /// <see cref="ReadResponse.Results"/>, the operation results, the routed handles and
    /// the permission attribute cache of the validation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The node managers fill the results through the <see cref="ReadOperation"/> views
    /// of one request over the pooled arrays.
    /// </para>
    /// <para>
    /// The values are owned by the response that carries them (see
    /// <see cref="PooledReadResponse"/>) and are returned when the transport has
    /// encoded or dropped the response. The operation results, the handles and the
    /// attribute cache are only used while the request is dispatched; the dispatcher
    /// clears them when it is done with them (see <see cref="ReleaseDispatchState"/>).
    /// </para>
    /// </remarks>
    internal sealed class ReadResultBuffer : PooledNotificationBuffer<ReadResultBuffer>
    {
        private ReadResultBuffer(int capacity, Bucket? bucket)
            : base(bucket)
        {
            Values = new DataValue[capacity];
            Errors = new ServiceResult[capacity];
            Handles = new NodeHandle?[capacity];
            Nodes = new NodeState?[capacity];
            AttributeCache = new Dictionary<NodeId, Variant[]>(1);
        }

        /// <summary>
        /// The result values in <c>[0, Count)</c>.
        /// </summary>
        public DataValue[] Values { get; }

        /// <summary>
        /// The operation results in <c>[0, Count)</c>.
        /// </summary>
        public ServiceResult[] Errors { get; }

        /// <summary>
        /// The handles the routing resolved in <c>[0, Count)</c>.
        /// </summary>
        public NodeHandle?[] Handles { get; }

        /// <summary>
        /// The in-memory nodes the routing resolved without a handle in <c>[0, Count)</c>.
        /// </summary>
        public NodeState?[] Nodes { get; }

        /// <summary>
        /// The permission attribute cache of the validation, empty when rented.
        /// </summary>
        public Dictionary<NodeId, Variant[]> AttributeCache { get; }

        /// <summary>
        /// The result values as the response array.
        /// </summary>
        public ArrayOf<DataValue> Results => new(new ReadOnlyMemory<DataValue>(Values, 0, Count));

        /// <summary>
        /// The number of buffers each bucket retains at most.
        /// </summary>
        internal const int MaxBuffersPerBucket = 1024;

        /// <summary>
        /// The array bytes each bucket retains at most.
        /// </summary>
        internal const long MaxRetainedBytesPerBucket = 16L * 1024 * 1024;

        /// <summary>
        /// The array bytes of one entry.
        /// </summary>
        internal static int EntryBytes => Unsafe.SizeOf<DataValue>() + (3 * IntPtr.Size);

        /// <summary>
        /// Rents a buffer for <paramref name="count"/> operations.
        /// </summary>
        /// <param name="count">The number of operations, at least one.</param>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static ReadResultBuffer Rent(int count)
        {
            return s_pool.Rent(count);
        }

        /// <summary>
        /// Creates a buffer for <paramref name="count"/> operations that is cleared but not
        /// retained when it is returned.
        /// </summary>
        /// <param name="count">The number of operations, at least one.</param>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        internal static ReadResultBuffer CreateUnpooled(int count)
        {
            return s_pool.CreateUnpooled(count);
        }

        /// <summary>
        /// Clears the state only the dispatch uses, the operation results, the handles and
        /// the attribute cache, so it does not stay reachable while the response is sent.
        /// </summary>
        public void ReleaseDispatchState()
        {
            Array.Clear(Errors, 0, Count);
            Array.Clear(Handles, 0, Count);
            Array.Clear(Nodes, 0, Count);
            AttributeCache.Clear();
        }

        /// <inheritdoc/>
        protected override void ClearEntries(int count)
        {
            // releases the values of the response.
            Array.Clear(Values, 0, count);
            Array.Clear(Errors, 0, count);
            Array.Clear(Handles, 0, count);
            Array.Clear(Nodes, 0, count);
            AttributeCache.Clear();
        }

        private static readonly Pool s_pool = new(
            EntryBytes,
            MaxBuffersPerBucket,
            MaxRetainedBytesPerBucket,
            static (capacity, bucket) => new ReadResultBuffer(capacity, bucket));
    }

    /// <summary>
    /// A Read response whose <see cref="ReadResponse.Results"/> are a slice of a pooled
    /// <see cref="ReadResultBuffer"/>, returned when the transport has finished with the
    /// response.
    /// </summary>
    /// <remarks>
    /// The transports call <see cref="IPooledEncodeable.Reuse"/> on a response once it
    /// has been encoded for sending, or when it is dropped because sending failed (see
    /// <see cref="LeasedPublishResponse"/>). A response that is never reused, for example
    /// one a response mutator replaced, leaves its buffer to the collector. The response
    /// itself is not returned to the <see cref="ReadResponse"/> pool, because a pooled
    /// instance would be handed out as a plain <see cref="ReadResponse"/> later.
    /// </remarks>
    internal sealed class PooledReadResponse : ReadResponse
    {
        /// <summary>
        /// Creates a response that owns <paramref name="buffer"/> and carries its values.
        /// </summary>
        public PooledReadResponse(ReadResultBuffer buffer)
        {
            m_buffer = buffer;
            m_owner = this;
            Results = buffer.Results;
        }

        /// <inheritdoc/>
        protected override void ReuseCore()
        {
            ReadResultBuffer? buffer = Interlocked.Exchange(ref m_buffer, null);
            if (buffer == null || !ReferenceEquals(m_owner, this))
            {
                // a copy made by the generated, non-virtual ReadResponse.MemberwiseClone
                // shares the reference to the buffer but not its ownership: only the
                // response the buffer was rented for returns it.
                return;
            }

            // nobody may read the response after it was reused; if someone still does,
            // it sees no results rather than the values of a later request.
            Results = default;
            buffer.Return();
        }

        /// <inheritdoc/>
        public override object Clone()
        {
            var clone = (PooledReadResponse)base.Clone();
            // the clone owns no buffer; the generated MemberwiseClone already copied the
            // results, so it does not share the pooled values.
            clone.m_buffer = null;
            return clone;
        }

        private ReadResultBuffer? m_buffer;
        private readonly PooledReadResponse m_owner;
    }
}
