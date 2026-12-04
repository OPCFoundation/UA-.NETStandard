// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET5_0_OR_GREATER
#define STREAM_WITH_SPAN_SUPPORT
#endif

using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Provides stream access to a sequence of buffers.
    /// </summary>
    public class ArraySegmentStream : MemoryStream
    {
        /// <summary>
        /// Attaches the stream to a set of buffers
        /// </summary>
        /// <param name="buffers">The buffers.</param>
        public ArraySegmentStream(BufferCollection buffers)
        {
            m_buffers = buffers;
            m_endOfLastBuffer = 0;

            if (m_buffers.Count > 0)
            {
                m_endOfLastBuffer = m_buffers[^1].Count;
            }

            SetCurrentBuffer(0);
        }

        /// <summary>
        /// Creates a writeable stream that creates buffers as necessary.
        /// </summary>
        /// <param name="bufferManager">The buffer manager.</param>
        /// <param name="bufferSize">Size of the buffer.</param>
        /// <param name="start">The start.</param>
        /// <param name="count">The count.</param>
        public ArraySegmentStream(BufferManager bufferManager, int bufferSize, int start, int count)
        {
            // most messages fit one buffer
            m_buffers = new BufferCollection(1);

            m_bufferManager = bufferManager;
            m_bufferSize = bufferSize;
            m_start = start;
            m_count = count;

            m_endOfLastBuffer = 0;

            SetCurrentBuffer(0);
        }

        /// <summary>
        /// Creates a writeable stream that creates buffers as necessary.
        /// </summary>
        /// <param name="bufferManager">The buffer manager.</param>
        public ArraySegmentStream(BufferManager bufferManager)
            : this(
                bufferManager,
                bufferManager.MaxSuggestedBufferSize,
                0,
                bufferManager.MaxSuggestedBufferSize)
        {
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (m_buffers != null && m_bufferManager != null)
                {
                    for (int ii = 0; ii < m_buffers.Count; ii++)
                    {
                        m_bufferManager.ReturnBuffer(
                            m_buffers[ii].Array,
                            "ArraySegmentStream.Dispose");
                    }
                    m_buffers.Clear();
                    m_buffers = null!;
                }
                m_bufferManager = null;
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Lets a writable stream that holds no buffers write the next message with other
        /// buffer sizes, in the state of a stream newly created with them. The channels encode
        /// one message at a time on a thread and reuse one stream for it.
        /// </summary>
        /// <exception cref="InvalidOperationException">The stream still holds buffers, or
        /// does not take its buffers from a buffer manager.</exception>
        internal void Reset(BufferManager bufferManager, int bufferSize, int start, int count)
        {
            if (m_bufferManager == null || m_buffers == null || m_buffers.Count != 0)
            {
                throw new InvalidOperationException("Only an empty writable stream can be reset.");
            }
            m_bufferManager = bufferManager;
            m_bufferSize = bufferSize;
            m_start = start;
            m_count = count;
            m_maxBufferCount = 0;
            BufferLimitExceeded = false;
            ClearBuffers();
        }

        /// <summary>
        /// The most buffers a writable stream takes from its buffer manager; zero means
        /// no limit. A write that needs one more buffer fails with
        /// <see cref="StatusCodes.BadEncodingLimitsExceeded"/> and sets
        /// <see cref="BufferLimitExceeded"/>, so a message that exceeds its size limit
        /// stops being written as soon as it passes the limit.
        /// </summary>
        internal int MaxBufferCount
        {
            get => m_maxBufferCount;
            set => m_maxBufferCount = value;
        }

        /// <summary>
        /// Whether a write failed because the stream holds <see cref="MaxBufferCount"/>
        /// buffers.
        /// </summary>
        internal bool BufferLimitExceeded { get; private set; }

        /// <summary>
        /// Returns the buffers the stream still holds to the buffer manager, as disposing the
        /// stream does, and leaves it empty and writable.
        /// </summary>
        internal void ReleaseBuffers()
        {
            if (m_buffers == null || m_bufferManager == null)
            {
                return;
            }
            for (int ii = 0; ii < m_buffers.Count; ii++)
            {
                m_bufferManager.ReturnBuffer(m_buffers[ii].Array, "ArraySegmentStream.ReleaseBuffers");
            }
            ClearBuffers();
        }

        /// <summary>
        /// Returns ownership of the buffers stored in the stream.
        /// </summary>
        /// <param name="owner">The owner.</param>
        public BufferCollection GetBuffers(string owner)
        {
            if (m_bufferManager == null)
            {
                // a stream over a caller's collection returns a copy.
                var copy = new BufferCollection(m_buffers.Count);
                for (int ii = 0; ii < m_buffers.Count; ii++)
                {
                    copy.Add(new ArraySegment<byte>(
                        m_buffers[ii].GetArray(),
                        m_buffers[ii].Offset,
                        GetBufferCount(ii)));
                }

                ClearBuffers();
                return copy;
            }

            // A stream that took its buffers from the buffer manager owns its collection: it
            // hands it over with the counts written and continues with an empty one.
            BufferCollection buffers = m_buffers;
            for (int ii = 0; ii < buffers.Count; ii++)
            {
                m_bufferManager.TransferBuffer(buffers[ii].Array, owner);
                buffers[ii] = new ArraySegment<byte>(
                    buffers[ii].GetArray(),
                    buffers[ii].Offset,
                    GetBufferCount(ii));
            }

            m_buffers = BufferCollection.RentForMessage();
            ClearBuffers();

            return buffers;
        }

        /// <summary>
        /// Returns sequence of the buffers stored in the stream.
        /// </summary>
        /// <remarks>
        /// The buffers ownership is transferred to the sequence,
        /// the stream can be disposed.
        /// The new owner is responsible to dispose the sequence after use.
        /// </remarks>
        public BufferSequence GetSequence(string owner)
        {
            if (m_buffers.Count == 0)
            {
                return new BufferSequence(
                    m_bufferManager!,
                    owner,
                    null!,
                    ReadOnlySequence<byte>.Empty);
            }

            int endIndex = GetBufferCount(0);
            var firstSegment = new BufferSegment(m_buffers[0].GetArray(), m_buffers[0].Offset, endIndex);
            m_bufferManager?.TransferBuffer(m_buffers[0].Array, owner);
            BufferSegment nextSegment = firstSegment;
            for (int ii = 1; ii < m_buffers.Count; ii++)
            {
                m_bufferManager?.TransferBuffer(m_buffers[ii].Array, owner);
                endIndex = GetBufferCount(ii);
                nextSegment = nextSegment.Append(
                    m_buffers[ii].GetArray(),
                    m_buffers[ii].Offset,
                    endIndex);
            }

            var sequence = new ReadOnlySequence<byte>(firstSegment, 0, nextSegment, endIndex);

            ClearBuffers();

            return new BufferSequence(m_bufferManager!, owner, firstSegment, sequence);
        }

        /// <inheritdoc/>
        public override bool CanRead => m_buffers != null;

        /// <inheritdoc/>
        public override bool CanSeek => m_buffers != null;

        /// <inheritdoc/>
        public override bool CanWrite => m_buffers != null && m_bufferManager != null;

        /// <inheritdoc/>
        public override void Flush()
        {
            // nothing to do.
        }

        /// <inheritdoc/>
        public override long Length => GetAbsoluteLength();

        /// <inheritdoc/>
        public override long Position
        {
            get => GetAbsolutePosition();
            set => Seek(value, SeekOrigin.Begin);
        }

        /// <inheritdoc/>
        public override int ReadByte()
        {
            while (true)
            {
                // check for end of stream.
                if (m_currentBuffer.Array == null)
                {
                    return -1;
                }

                int bytesLeft = GetBufferCount(m_bufferIndex) - m_currentPosition;

                // copy the bytes requested.
                if (bytesLeft > 0)
                {
#if STREAM_WITH_SPAN_SUPPORT
                    return m_currentBuffer[m_currentPosition++];
#else
                    return m_currentBuffer.GetArray()[m_currentBuffer.Offset + m_currentPosition++];
#endif
                }

                // move to next buffer.
                SetCurrentBuffer(m_bufferIndex + 1);
            }
        }

#if STREAM_WITH_SPAN_SUPPORT
        /// <summary>
        /// Helper to benchmark the performance of the stream.
        /// </summary>
        internal int ReadMemoryStream(Span<byte> buffer)
        {
            return base.Read(buffer);
        }

        /// <inheritdoc/>
#pragma warning disable CA1725 // .net framework changed the name
        public override int Read(Span<byte> buffer)
#pragma warning restore CA1725
        {
            int count = buffer.Length;
            int offset = 0;
            int bytesRead = 0;

            while (count > 0)
            {
                // check for end of stream.
                if (m_currentBuffer.Array == null)
                {
                    return bytesRead;
                }

                int bytesLeft = GetBufferCount(m_bufferIndex) - m_currentPosition;

                // copy the bytes requested.
                if (bytesLeft > count)
                {
                    m_currentBuffer.AsSpan(m_currentPosition, count).CopyTo(buffer[offset..]);
                    bytesRead += count;
                    m_currentPosition += count;
                    return bytesRead;
                }

                // copy the bytes available and move to next buffer.
                m_currentBuffer.AsSpan(m_currentPosition, bytesLeft).CopyTo(buffer[offset..]);
                bytesRead += bytesLeft;

                offset += bytesLeft;
                count -= bytesLeft;

                // move to next buffer.
                SetCurrentBuffer(m_bufferIndex + 1);
            }

            return bytesRead;
        }
#endif

        /// <inheritdoc/>
        public override int Read(byte[] buffer, int offset, int count)
        {
            int bytesRead = 0;

            while (count > 0)
            {
                // check for end of stream.
                if (m_currentBuffer.Array == null)
                {
                    return bytesRead;
                }

                int bytesLeft = GetBufferCount(m_bufferIndex) - m_currentPosition;

                // copy the bytes requested.
                if (bytesLeft > count)
                {
                    Array.Copy(
                        m_currentBuffer.GetArray(),
                        m_currentPosition + m_currentBuffer.Offset,
                        buffer,
                        offset,
                        count);
                    bytesRead += count;
                    m_currentPosition += count;
                    return bytesRead;
                }

                // copy the bytes available and move to next buffer.
                Array.Copy(
                    m_currentBuffer.GetArray(),
                    m_currentPosition + m_currentBuffer.Offset,
                    buffer,
                    offset,
                    bytesLeft);
                bytesRead += bytesLeft;

                offset += bytesLeft;
                count -= bytesLeft;

                // move to next buffer.
                SetCurrentBuffer(m_bufferIndex + 1);
            }

            return bytesRead;
        }

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin loc)
        {
            switch (loc)
            {
                case SeekOrigin.Begin:
                    break;
                case SeekOrigin.Current:
                    offset += GetAbsolutePosition();
                    break;
                case SeekOrigin.End:
                    offset += GetAbsoluteLength();
                    break;
                default:
                    throw new IOException("Invalid seek origin value.");
            }

            if (offset < 0)
            {
                throw new IOException("Cannot seek beyond the beginning of the stream.");
            }

            // special case
            if (offset == 0)
            {
                SetCurrentBuffer(0);
                return 0;
            }

            int position = (int)offset;

            if (position > GetAbsolutePosition())
            {
                CheckEndOfStream();
            }

            for (int ii = 0; ii < m_buffers.Count; ii++)
            {
                int length = GetBufferCount(ii);

                if (offset <= length)
                {
                    SetCurrentBuffer(ii);
                    m_currentPosition = (int)offset;
                    return position;
                }

                offset -= length;
            }

            throw new IOException("Cannot seek beyond the end of the stream.");
        }

        /// <inheritdoc/>
        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void WriteByte(byte value)
        {
            while (true)
            {
                // allocate new buffer if necessary
                CheckEndOfStream();

                int bytesLeft = m_currentBuffer.Count - m_currentPosition;

                // copy the byte requested.
                if (bytesLeft >= 1)
                {
#if STREAM_WITH_SPAN_SUPPORT
                    m_currentBuffer[m_currentPosition] = value;
#else
                    m_currentBuffer.GetArray()[m_currentBuffer.Offset + m_currentPosition] = value;
#endif
                    UpdateCurrentPosition(1);

                    return;
                }

                // move to next buffer.
                SetCurrentBuffer(m_bufferIndex + 1);
            }
        }

#if STREAM_WITH_SPAN_SUPPORT
        /// <summary>
        /// Helper to benchmark the performance of the stream.
        /// </summary>
        internal void WriteMemoryStream(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
        }

        /// <inheritdoc/>
#pragma warning disable CA1725 // .net framework changed the name
        public override void Write(ReadOnlySpan<byte> buffer)
#pragma warning restore CA1725 // .net framework changed the name
        {
            int count = buffer.Length;
            int offset = 0;
            while (count > 0)
            {
                // check for end of stream.
                CheckEndOfStream();

                int bytesLeft = m_currentBuffer.Count - m_currentPosition;

                // copy the bytes requested.
                if (bytesLeft >= count)
                {
                    buffer.Slice(offset, count).CopyTo(m_currentBuffer.AsSpan(m_currentPosition));

                    UpdateCurrentPosition(count);

                    return;
                }

                // copy the bytes available and move to next buffer.
                buffer.Slice(offset, bytesLeft).CopyTo(m_currentBuffer.AsSpan(m_currentPosition));

                offset += bytesLeft;
                count -= bytesLeft;

                // move to next buffer.
                SetCurrentBuffer(m_bufferIndex + 1);
            }
        }
#endif

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                // check for end of stream.
                CheckEndOfStream();

                int bytesLeft = m_currentBuffer.Count - m_currentPosition;

                // copy the bytes requested.
                if (bytesLeft >= count)
                {
                    Array.Copy(
                        buffer,
                        offset,
                        m_currentBuffer.GetArray(),
                        m_currentPosition + m_currentBuffer.Offset,
                        count);

                    UpdateCurrentPosition(count);

                    return;
                }

                // copy the bytes available and move to next buffer.
                Array.Copy(
                    buffer,
                    offset,
                    m_currentBuffer.GetArray(),
                    m_currentPosition + m_currentBuffer.Offset,
                    bytesLeft);

                offset += bytesLeft;
                count -= bytesLeft;

                // move to next buffer.
                SetCurrentBuffer(m_bufferIndex + 1);
            }
        }

        /// <summary>
        /// A buffer writer over the buffers of a writable stream: an encoder writes
        /// into the buffers without going through the stream for every value.
        /// </summary>
        internal IBufferWriter<byte> BufferWriter => m_bufferWriter ??= new SegmentBufferWriter(this);

        /// <summary>
        /// Gets a span to write to through the buffer writer.
        /// </summary>
        /// <remarks>
        /// Returns the rest of the current buffer, after taking a new buffer when the
        /// current one is full. A size larger than the rest of a buffer that is not
        /// full gets a scratch buffer, which <see cref="Advance(int)"/> writes across
        /// the buffers.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Span<byte> GetSpan(int sizeHint)
        {
            // the common case: the value fits the rest of the current buffer.
            int bytesLeft = m_currentBuffer.Count - m_currentPosition;
            if (!m_scratchPending && bytesLeft > 0 && (uint)sizeHint <= (uint)bytesLeft)
            {
                return m_currentBuffer.AsSpan(m_currentPosition, bytesLeft);
            }

            bytesLeft = PrepareBufferWrite(sizeHint);
            if (bytesLeft > 0)
            {
                return m_currentBuffer.AsSpan(m_currentPosition, bytesLeft);
            }
            return m_scratchBuffer.AsSpan(0, sizeHint);
        }

        private Memory<byte> GetMemory(int sizeHint)
        {
            int bytesLeft = PrepareBufferWrite(sizeHint);
            if (bytesLeft > 0)
            {
                return m_currentBuffer.AsMemory(m_currentPosition, bytesLeft);
            }
            return m_scratchBuffer.AsMemory(0, sizeHint);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Advance(int count)
        {
            if (!m_scratchPending && (uint)count <= (uint)(m_currentBuffer.Count - m_currentPosition))
            {
                UpdateCurrentPosition(count);
                return;
            }

            AdvanceSlow(count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void AdvanceSlow(int count)
        {
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            if (m_scratchPending)
            {
                m_scratchPending = false;
                if (count > m_scratchBuffer!.Length)
                {
                    throw new InvalidOperationException("Cannot advance past the end of the buffer.");
                }
                Write(m_scratchBuffer, 0, count);
                return;
            }

            if (count > m_currentBuffer.Count - m_currentPosition)
            {
                throw new InvalidOperationException("Cannot advance past the end of the buffer.");
            }
            UpdateCurrentPosition(count);
        }

        private void Patch(int distance, ReadOnlySpan<byte> bytes)
        {
            if (distance < bytes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(distance));
            }

            // find the buffer the bytes start in, walking back from the current one.
            int index = m_currentBuffer.Array == null ? m_buffers.Count : m_bufferIndex;
            int offset = index < m_buffers.Count ? m_currentPosition : 0;
            int remaining = distance;
            while (remaining > offset)
            {
                remaining -= offset;
                index--;
                if (index < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(distance));
                }
                offset = GetBufferCount(index);
            }
            offset -= remaining;

            // the bytes may continue in the following buffers.
            while (!bytes.IsEmpty)
            {
                ArraySegment<byte> buffer = m_buffers[index];
                int count = Math.Min(bytes.Length, GetBufferCount(index) - offset);
                bytes[..count].CopyTo(buffer.AsSpan(offset, count));
                bytes = bytes[count..];
                index++;
                offset = 0;
            }
        }

        /// <summary>
        /// Makes room for a write of <paramref name="sizeHint"/> bytes through the
        /// buffer writer.
        /// </summary>
        /// <returns>The bytes left in the current buffer, or zero when the write
        /// goes to the scratch buffer.</returns>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int PrepareBufferWrite(int sizeHint)
        {
            if (sizeHint < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sizeHint));
            }

            m_scratchPending = false;

            // take a new buffer at the end of the stream, or move on to the next
            // buffer at the end of a full one, as a write does.
            CheckEndOfStream();
            int bytesLeft = m_currentBuffer.Count - m_currentPosition;
            if (bytesLeft == 0)
            {
                SetCurrentBuffer(m_bufferIndex + 1);
                CheckEndOfStream();
                bytesLeft = m_currentBuffer.Count - m_currentPosition;
            }

            if (bytesLeft >= sizeHint && bytesLeft > 0)
            {
                return bytesLeft;
            }

            // the write does not fit the rest of the buffer.
            if (m_scratchBuffer == null || m_scratchBuffer.Length < sizeHint)
            {
                m_scratchBuffer = new byte[Math.Max(sizeHint, kMinScratchBufferSize)];
            }
            m_scratchPending = true;
            return 0;
        }

        /// <inheritdoc/>
        public override byte[] ToArray()
        {
            if (m_buffers == null)
            {
                throw new ObjectDisposedException(nameof(ArraySegmentStream));
            }

            int absoluteLength = GetAbsoluteLength();
            if (absoluteLength == 0)
            {
                return [];
            }

#if NET6_0_OR_GREATER
            byte[] buffer = GC.AllocateUninitializedArray<byte>(absoluteLength);
#else
            byte[] buffer = new byte[absoluteLength];
#endif

            int offset = 0;
            for (int ii = 0; ii < m_buffers.Count; ii++)
            {
                int length = GetBufferCount(ii);
                Array.Copy(m_buffers[ii].GetArray(), m_buffers[ii].Offset, buffer, offset, length);
                offset += length;
            }

            return buffer;
        }

        /// <summary>
        /// Update the current buffer count.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateCurrentPosition(int count)
        {
            m_currentPosition += count;

            if (m_bufferIndex == m_buffers.Count - 1 && m_endOfLastBuffer < m_currentPosition)
            {
                m_endOfLastBuffer = m_currentPosition;
            }
        }

        /// <summary>
        /// Sets the current buffer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetCurrentBuffer(int index)
        {
            if (index < 0 || index >= m_buffers.Count)
            {
                m_currentBuffer = new ArraySegment<byte>();
                m_currentPosition = 0;
                return;
            }

            m_bufferIndex = index;
            m_currentBuffer = m_buffers[index];
            m_currentPosition = 0;
        }

        /// <summary>
        /// Returns the total length in all buffers.
        /// </summary>
        private int GetAbsoluteLength()
        {
            int length = 0;

            for (int ii = 0; ii < m_buffers.Count; ii++)
            {
                length += GetBufferCount(ii);
            }

            return length;
        }

        /// <summary>
        /// Returns the current position.
        /// </summary>
        private int GetAbsolutePosition()
        {
            // check if at end of stream.
            if (m_currentBuffer.Array == null)
            {
                return GetAbsoluteLength();
            }

            // calculate position.
            int position = 0;

            for (int ii = 0; ii < m_bufferIndex; ii++)
            {
                position += GetBufferCount(ii);
            }

            position += m_currentPosition;

            return position;
        }

        /// <summary>
        /// Returns the number of bytes used in the buffer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetBufferCount(int index)
        {
            if (index == m_buffers.Count - 1)
            {
                return m_endOfLastBuffer;
            }

            return m_buffers[index].Count;
        }

        /// <summary>
        /// Check if end of stream is reached and take new buffer if necessary.
        /// </summary>
        /// <exception cref="IOException">Throws if end of stream is reached.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CheckEndOfStream()
        {
            // check for end of stream.
            if (m_currentBuffer.Array == null)
            {
                if (m_bufferManager == null)
                {
                    throw new IOException("Attempt to write past end of stream.");
                }

                if (m_maxBufferCount != 0 && m_buffers.Count >= m_maxBufferCount)
                {
                    ThrowBufferLimitExceeded();
                }

                byte[] newBuffer = m_bufferManager.TakeBuffer(
                    m_bufferSize,
                    "ArraySegmentStream.Write");
                m_buffers.Add(new ArraySegment<byte>(newBuffer, m_start, m_count));
                m_endOfLastBuffer = 0;

                SetCurrentBuffer(m_buffers.Count - 1);
            }
        }

        /// <summary>
        /// Fails a write that needs more than <see cref="MaxBufferCount"/> buffers.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowBufferLimitExceeded()
        {
            // the write moved past the last buffer, so all of it is written.
            if (m_buffers.Count > 0)
            {
                m_endOfLastBuffer = m_buffers[m_buffers.Count - 1].Count;
            }
            BufferLimitExceeded = true;
            throw ServiceResultException.Create(
                StatusCodes.BadEncodingLimitsExceeded,
                "The message exceeds its size limit of {0} buffers.",
                m_maxBufferCount);
        }

        /// <summary>
        /// Clears the buffers and resets the state variables.
        /// </summary>
        private void ClearBuffers()
        {
            m_scratchPending = false;
            m_buffers.Clear();
            m_bufferIndex = 0;
            m_endOfLastBuffer = 0;
            SetCurrentBuffer(0);
        }

        private int m_bufferIndex;
        private ArraySegment<byte> m_currentBuffer;
        private int m_currentPosition;
        private BufferCollection m_buffers;
        private BufferManager? m_bufferManager;
        private int m_maxBufferCount;
        private int m_start;
        private int m_count;
        private int m_bufferSize;
        private int m_endOfLastBuffer;
        private byte[]? m_scratchBuffer;
        private bool m_scratchPending;
        private SegmentBufferWriter? m_bufferWriter;
        private const int kMinScratchBufferSize = 64;

        /// <summary>
        /// The buffer writer over the buffers of a stream. The stream is not a buffer
        /// writer itself, so a call that takes either a stream or a buffer writer is not
        /// ambiguous for it.
        /// </summary>
        private sealed class SegmentBufferWriter : IPatchableBufferWriter
        {
            public SegmentBufferWriter(ArraySegmentStream stream)
            {
                m_stream = stream;
            }

            public void Advance(int count)
            {
                m_stream.Advance(count);
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                return m_stream.GetMemory(sizeHint);
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                return m_stream.GetSpan(sizeHint);
            }

            public void Patch(int distance, ReadOnlySpan<byte> bytes)
            {
                m_stream.Patch(distance, bytes);
            }

            private readonly ArraySegmentStream m_stream;
        }
    }
}
