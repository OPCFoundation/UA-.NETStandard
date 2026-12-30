// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Threading;
using Opc.Ua.Types;

namespace Opc.Ua
{
    public partial class BinaryDecoder
    {
        /// <summary>
        /// The binary body of a Publish notification that stays raw bytes in a pooled
        /// buffer until it is read, normally right before dispatch. A message that waits
        /// for its dispatch is then a flat buffer instead of a graph of objects that
        /// every collection has to walk and promote.
        /// </summary>
        internal sealed class DeferredExtensionObjectBody : RentedArrays
        {
            /// <summary>
            /// Create the body. It owns the rented buffer. The bodies of one response share
            /// <paramref name="recoveries"/> with its eager decoder, so that a response has one
            /// recovery budget and logs its first failure only.
            /// </summary>
            public DeferredExtensionObjectBody(
                ExpandedNodeId typeId,
                byte[] buffer,
                int length,
                IEncodeableType activator,
                IServiceMessageContext context,
                uint nestingLevel,
                DecoderRecoveries recoveries)
            {
                m_typeId = typeId;
                m_buffer = buffer;
                m_length = length;
                m_activator = activator;
                // A rewind can run long after the wire request released its context.
                m_context = context is ServiceMessageContext { ExtensionObjectCapturePolicy: not null }
                    ? new ServiceMessageContext(context, context.Telemetry)
                    : context;
                m_nestingLevel = nestingLevel;
                m_recoveries = recoveries;
            }

            /// <summary>
            /// Whether a body of this type is decoded on first use.
            /// </summary>
            public static bool IsDeferred(IServiceMessageContext context, NodeId typeId)
            {
                return context is ServiceMessageContext { DeferNotificationBodies: true } &&
                    (typeId == s_dataChangeEncodingId || typeId == s_eventsEncodingId);
            }

            /// <summary>
            /// Rents the buffer of a body.
            /// </summary>
            public static byte[] Rent(int length)
            {
                return ArrayPool<byte>.Shared.Rent(length);
            }

            /// <summary>
            /// Returns a buffer that no body took over.
            /// </summary>
            public static void Return(byte[] buffer)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            /// <summary>
            /// The decoded body. A body that cannot be decoded stays available as its
            /// bytes, like a known type the eager decoder recovered from, unless a limit
            /// rejects it. Null then, and after <see cref="Release()"/>. After
            /// <see cref="Rewind"/> the next read decodes the kept bytes again.
            /// </summary>
            public object? Value
            {
                get
                {
                    object? value = Volatile.Read(ref m_value);
                    if (value != null)
                    {
                        return value;
                    }
                    lock (m_lock)
                    {
                        if (!m_resolved)
                        {
                            // Restored before it is published: a reader on the lock-free
                            // path above must not see a value the callback did not finish.
                            object? decoded = Decode(m_buffer!);
                            if (decoded is IEncodeable encodeable)
                            {
                                m_onDecodedAgain?.Invoke(encodeable, m_onDecodedAgainState);
                            }
                            Volatile.Write(ref m_value, decoded);
                            m_resolved = true;
                        }
                        return m_value;
                    }
                }
            }

            /// <summary>
            /// The decoded body if there is one now. Does not decode it.
            /// </summary>
            public object? DecodedValue => Volatile.Read(ref m_value);

            /// <summary>
            /// The encoded length of the body in bytes.
            /// </summary>
            public int Length => m_length;

            /// <summary>
            /// Drops the value once it was dispatched. The body can have been promoted
            /// while it waited, and would keep the value alive until that generation is
            /// collected although nothing else references the message any more.
            /// </summary>
            public void Release()
            {
                Release(recycle: false);
            }

            /// <summary>
            /// Like <see cref="Release()"/>, and with <paramref name="recycle"/> also returns
            /// the arrays of structures its decode rented to their pool. Only for a consumer
            /// that guarantees that nothing reads those arrays any more. The decoded value
            /// itself is not returned to its activator here: the consumer that dispatched
            /// it does that, exactly once, since a second <see cref="IPooledEncodeable.Reuse"/>
            /// could reach an instance that was rented again in between.
            /// </summary>
            public void Release(bool recycle)
            {
                lock (m_lock)
                {
                    if (m_buffer != null)
                    {
                        Return(m_buffer);
                        m_buffer = null;
                    }
                    m_value = null;
                    m_resolved = true;
                    if (recycle)
                    {
                        ReturnRentedArrays();
                    }
                    else
                    {
                        ForgetRentedArrays();
                    }
                }
            }

            /// <summary>
            /// Drops the value once it was dispatched but keeps the bytes, so that a later
            /// read decodes the body again. For messages that stay reachable after their
            /// dispatch, such as the message cache of a classic subscription: like
            /// <see cref="Release()"/>, a promoted body no longer keeps the value alive, and
            /// readers of the message still see its notifications, as new instances. The
            /// pooled buffer stays with the body until <see cref="Release()"/>; a body that is
            /// never released leaves it to the garbage collector.
            /// </summary>
            /// <param name="onDecodedAgain">Called with each later decoded value and
            /// <paramref name="state"/>, under the lock of the body, to restore what the
            /// dispatch set on the first one.</param>
            /// <param name="state">The state passed to <paramref name="onDecodedAgain"/>.</param>
            public void Rewind(Action<IEncodeable, object?>? onDecodedAgain = null, object? state = null)
            {
                lock (m_lock)
                {
                    if (m_buffer != null)
                    {
                        // a reader may keep the dropped value: its arrays stay with it.
                        ForgetRentedArrays();
                        m_onDecodedAgain = onDecodedAgain;
                        m_onDecodedAgainState = state;
                        m_value = null;
                        m_resolved = false;
                    }
                }
            }

            private object? Decode(byte[] buffer)
            {
                string errorMessage;
                Exception? exception = null;
                bool limitExceeded = false;
                try
                {
                    IEncodeable value = m_activator.CreateInstance();
                    // the first decode counts with the response. Once a decode
                    // succeeded, a decode after Rewind counts on its own, against the
                    // limit the response reached, so that reading a body again never
                    // fails where the first read succeeded, and repeated reads do not
                    // add up. A body that failed keeps counting with the response.
                    DecoderRecoveries recoveries = m_recoveries.ForDecode(m_decoded);
                    // the arrays of the notification are rented and go back to their pool
                    // when the consumer releases the body with recycle.
                    BinaryDecoder decoder = BinaryDecoder.RentThreadDecoder(
                        new ArraySegment<byte>(buffer, 0, m_length), m_context);
                    bool decoded = false;
                    try
                    {
                        decoder.InheritDecodingState(null, null, m_nestingLevel, m_length, recoveries);
                        if (m_context is ServiceMessageContext { RecycleNotificationBodies: true })
                        {
                            decoder.RentStructureArrays(this);
                        }
                        value.Decode(decoder);
                        decoded = decoder.Position == m_length;
                    }
                    catch
                    {
                        BinaryDecoder.DropThreadDecoder(decoder);
                        throw;
                    }
                    BinaryDecoder.ReturnThreadDecoder(decoder);
                    if (decoded)
                    {
                        m_decoded = true;
                        return value;
                    }
                    errorMessage = "Length mismatch";
                }
                catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
                {
                    // Like in the eager decoder, a limit breach is not recovered from: a
                    // consumer would decode the kept bytes with a nesting level that starts at 0.
                    errorMessage = ex.Message;
                    exception = ex;
                    limitExceeded = true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    errorMessage = ex.Message;
                    exception = ex;
                }

                // nothing reads the value that failed to decode.
                ReturnRentedArrays();

                // the limit of the raw body of the eager decoder.
                limitExceeded |= m_context.MaxByteStringLength > 0 && m_context.MaxByteStringLength < m_length;
                if (m_recoveries.TryLogFailure())
                {
                    m_context.Telemetry.CreateLogger<DeferredExtensionObjectBody>().DecodeEncodeableRecovered(
                        exception,
                        errorMessage,
                        m_activator.XmlName,
                        m_typeId);
                }
                return limitExceeded ? null : ByteString.From(buffer.AsSpan(0, m_length).ToArray());
            }

            private static readonly NodeId s_dataChangeEncodingId = new(811u);
            private static readonly NodeId s_eventsEncodingId = new(916u);
            private readonly Lock m_lock = new();
            private readonly ExpandedNodeId m_typeId;
            private readonly int m_length;
            private readonly IEncodeableType m_activator;
            private readonly IServiceMessageContext m_context;
            private readonly uint m_nestingLevel;
            private readonly DecoderRecoveries m_recoveries;
            private byte[]? m_buffer;
            private object? m_value;
            private Action<IEncodeable, object?>? m_onDecodedAgain;
            private object? m_onDecodedAgainState;
            private bool m_resolved;
            private bool m_decoded;
        }
    }

    /// <summary>
    /// What the decoders of one response share: the budget of bodies recovered as raw
    /// bytes, whether the first failure was logged, and the count of the encodeables
    /// they decode. Bodies decoded on first use can
    /// run on any thread, after the decoder of the response is gone.
    /// </summary>
    internal sealed class DecoderRecoveries
    {
        /// <summary>
        /// Create the state of one response.
        /// </summary>
        public DecoderRecoveries()
        {
        }

        /// <summary>
        /// Create the state of a decode that shares the recovery budget and the
        /// logged failure of <paramref name="response"/> but counts its own
        /// encodeables, against the limit the response reached.
        /// </summary>
        public DecoderRecoveries(DecoderRecoveries response)
        {
            m_response = response.m_response ?? response;
            m_encodeableLimit = Volatile.Read(ref response.m_encodeableLimit);
        }

        /// <summary>
        /// Takes one recovery from the budget, false when it is used up. Bodies of one
        /// response can be read concurrently, so checking and counting are one step.
        /// </summary>
        public bool TryReserve(int budget)
        {
            if (m_response != null)
            {
                return m_response.TryReserve(budget);
            }
            int count = Volatile.Read(ref m_count);
            while (count < budget)
            {
                int seen = Interlocked.CompareExchange(ref m_count, count + 1, count);
                if (seen == count)
                {
                    return true;
                }
                count = seen;
            }
            return false;
        }

        /// <summary>
        /// Whether this is the first failure of the response, the one to log.
        /// </summary>
        public bool TryLogFailure()
        {
            if (m_response != null)
            {
                return m_response.TryLogFailure();
            }
            return Interlocked.Exchange(ref m_failureLogged, 1) == 0;
        }

        /// <summary>
        /// Raises the encodeable limit of the response to the limit of a decoder
        /// that shares its count, see BinaryDecoder.CountEncodeable.
        /// </summary>
        public void RaiseEncodeableLimit(long limit)
        {
            long current = Volatile.Read(ref m_encodeableLimit);
            while (current < limit)
            {
                long seen = Interlocked.CompareExchange(ref m_encodeableLimit, limit, current);
                if (seen == current)
                {
                    return;
                }
                current = seen;
            }
        }

        /// <summary>
        /// Counts encodeables of the response; false, with nothing counted, when
        /// the count would exceed the larger of <paramref name="limit"/> and the
        /// limit of the response, which keeps the larger one.
        /// </summary>
        public bool TryCountEncodeables(long count, long limit)
        {
            RaiseEncodeableLimit(limit);
            limit = Math.Max(limit, Volatile.Read(ref m_encodeableLimit));
            long current = Volatile.Read(ref m_encodeableCount);
            while (current + count <= limit)
            {
                long seen = Interlocked.CompareExchange(ref m_encodeableCount, current + count, current);
                if (seen == current)
                {
                    return true;
                }
                current = seen;
            }
            return false;
        }

        /// <summary>
        /// Returns encodeables a decoder counted ahead but did not decode.
        /// </summary>
        public void ReleaseEncodeables(long count)
        {
            Interlocked.Add(ref m_encodeableCount, -count);
        }

        /// <summary>
        /// A successful replay shares the response recovery budget but not its consumed encodeable count.
        /// </summary>
        internal DecoderRecoveries ForDecode(bool replay)
        {
            return replay ? new DecoderRecoveries(this) : this;
        }

        private readonly DecoderRecoveries? m_response;
        private int m_count;
        private int m_failureLogged;
        private long m_encodeableCount;
        private long m_encodeableLimit;
    }
}
