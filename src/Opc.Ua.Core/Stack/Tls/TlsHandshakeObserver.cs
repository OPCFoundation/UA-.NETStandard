// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Reads what a TLS handshake negotiated out of the ServerHello, which
    /// TLS 1.3 sends in the clear (RFC 8446 §4.1.3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SslStream"/> reports the protocol version and the cipher
    /// suite of a connection but not the key exchange group, and on most
    /// platforms does not let the application choose one. The group is what
    /// decides whether a connection is protected by a post-quantum key
    /// exchange, so the tunnel takes it from the bytes of the handshake
    /// itself: it sees them on their way to or from the
    /// <see cref="SslStream"/>.
    /// </para>
    /// <para>
    /// The ServerHello is part of the handshake transcript both peers
    /// authenticate with their Finished messages, and the bytes parsed here
    /// are the ones the TLS implementation acted on. An attacker on the path
    /// cannot change them without failing the handshake. The observer fails
    /// closed: anything it cannot parse leaves the group undetermined, which
    /// no profile permits.
    /// </para>
    /// </remarks>
    internal sealed class TlsHandshakeObserver
    {
        /// <summary>
        /// Whether the observer still needs bytes of the handshake.
        /// </summary>
        public bool IsPending => Volatile.Read(ref m_state) == kPending;

        /// <summary>
        /// Whether a ServerHello was read.
        /// </summary>
        public bool IsComplete => Volatile.Read(ref m_state) == kComplete;

        /// <summary>
        /// What the ServerHello selected. Only meaningful when
        /// <see cref="IsComplete"/> is <c>true</c>; the default otherwise.
        /// </summary>
        public TlsHandshakeInfo Handshake { get; private set; }

        /// <summary>
        /// Adds bytes the TLS server sent, in the order they were sent.
        /// </summary>
        public void Append(ReadOnlySpan<byte> data)
        {
            if (!IsPending || data.IsEmpty)
            {
                return;
            }
            if (m_count + data.Length > kMaxObservedBytes)
            {
                // A ServerHello with the largest key share in use today is under
                // two kilobytes; a peer that needs more than this is not followed.
                Fail();
                return;
            }
            if (m_buffer.Length < m_count + data.Length)
            {
                Array.Resize(ref m_buffer, Math.Max(m_buffer.Length * 2, m_count + data.Length));
            }
            data.CopyTo(m_buffer.AsSpan(m_count));
            m_count += data.Length;
            Parse();
        }

        /// <summary>
        /// Walks the records received so far. Called again from the start with
        /// every addition: the input is at most a few records.
        /// </summary>
        private void Parse()
        {
            ReadOnlySpan<byte> input = m_buffer.AsSpan(0, m_count);
            Span<byte> handshake = m_count <= 1024 ? stackalloc byte[m_count] : new byte[m_count];
            int handshakeCount = 0;
            while (input.Length >= kRecordHeaderSize)
            {
                byte contentType = input[0];
                int length = (input[3] << 8) | input[4];
                if (length > kMaxRecordSize)
                {
                    Fail();
                    return;
                }
                if (input.Length < kRecordHeaderSize + length)
                {
                    return;
                }
                ReadOnlySpan<byte> fragment = input.Slice(kRecordHeaderSize, length);
                input = input[(kRecordHeaderSize + length)..];
                if (contentType == kContentTypeChangeCipherSpec)
                {
                    // sent for middlebox compatibility; carries nothing.
                    continue;
                }
                if (contentType != kContentTypeHandshake)
                {
                    // an alert, or protected data before any ServerHello.
                    Fail();
                    return;
                }
                fragment.CopyTo(handshake[handshakeCount..]);
                handshakeCount += length;

                // the messages completed by this record.
                ReadOnlySpan<byte> messages = handshake[..handshakeCount];
                while (messages.Length >= kHandshakeHeaderSize)
                {
                    int messageLength = (messages[1] << 16) | (messages[2] << 8) | messages[3];
                    if (messages[0] != kHandshakeTypeServerHello)
                    {
                        Fail();
                        return;
                    }
                    if (messages.Length < kHandshakeHeaderSize + messageLength)
                    {
                        break;
                    }
                    if (!TryParseServerHello(
                        messages.Slice(kHandshakeHeaderSize, messageLength),
                        out TlsHandshakeInfo info,
                        out bool retryRequest))
                    {
                        Fail();
                        return;
                    }
                    if (!retryRequest)
                    {
                        Handshake = info;
                        m_buffer = [];
                        m_count = 0;
                        Volatile.Write(ref m_state, kComplete);
                        return;
                    }
                    // a HelloRetryRequest: the ServerHello proper follows.
                    messages = messages[(kHandshakeHeaderSize + messageLength)..];
                    int consumed = handshakeCount - messages.Length;
                    handshake[consumed..handshakeCount].CopyTo(handshake);
                    handshakeCount -= consumed;
                    messages = handshake[..handshakeCount];
                }
            }
        }

        /// <summary>
        /// Reads the cipher suite, the selected version and the key share
        /// group of a ServerHello or HelloRetryRequest body.
        /// </summary>
        internal static bool TryParseServerHello(
            ReadOnlySpan<byte> body,
            out TlsHandshakeInfo info,
            out bool retryRequest)
        {
            info = default;
            retryRequest = false;

            // legacy_version(2) random(32) legacy_session_id_echo<0..32>
            if (body.Length < 2 + 32 + 1)
            {
                return false;
            }
            int version = (body[0] << 8) | body[1];
            retryRequest = body.Slice(2, 32).SequenceEqual(s_helloRetryRequestRandom);
            int sessionIdLength = body[34];
            body = body[35..];
            if (sessionIdLength > 32 || body.Length < sessionIdLength + 2 + 1)
            {
                return false;
            }
            body = body[sessionIdLength..];

            // cipher_suite(2) legacy_compression_method(1)
            int cipherSuite = (body[0] << 8) | body[1];
            body = body[3..];

            int group = 0;
            bool hasVersion = false;
            bool hasKeyShare = false;
            if (!body.IsEmpty)
            {
                // extensions<0..2^16-1>
                if (body.Length < 2 || ((body[0] << 8) | body[1]) != body.Length - 2)
                {
                    return false;
                }
                body = body[2..];
                while (!body.IsEmpty)
                {
                    if (body.Length < 4)
                    {
                        return false;
                    }
                    int type = (body[0] << 8) | body[1];
                    int length = (body[2] << 8) | body[3];
                    if (body.Length < 4 + length)
                    {
                        return false;
                    }
                    ReadOnlySpan<byte> data = body.Slice(4, length);
                    body = body[(4 + length)..];
                    if (type == kExtensionSupportedVersions)
                    {
                        // an extension may appear once (RFC 8446 §4.2).
                        if (hasVersion || length != 2)
                        {
                            return false;
                        }
                        hasVersion = true;
                        version = (data[0] << 8) | data[1];
                    }
                    else if (type == kExtensionKeyShare)
                    {
                        // KeyShareServerHello is a KeyShareEntry; a retry
                        // request names the group only.
                        if (hasKeyShare || length < 2 || (!retryRequest && length < 4))
                        {
                            return false;
                        }
                        hasKeyShare = true;
                        group = (data[0] << 8) | data[1];
                    }
                }
            }

            info = new TlsHandshakeInfo(version, (TlsCipherSuite)cipherSuite, (TlsNamedGroup)group);
            return true;
        }

        private void Fail()
        {
            m_buffer = [];
            m_count = 0;
            Volatile.Write(ref m_state, kFailed);
        }

        private const int kPending = 0;
        private const int kComplete = 1;
        private const int kFailed = 2;

        private const int kRecordHeaderSize = 5;
        private const int kHandshakeHeaderSize = 4;
        private const int kMaxRecordSize = 16384 + 256;
        private const int kMaxObservedBytes = 65536;

        private const byte kContentTypeChangeCipherSpec = 20;
        private const byte kContentTypeHandshake = 22;
        private const byte kHandshakeTypeServerHello = 2;
        private const int kExtensionSupportedVersions = 43;
        private const int kExtensionKeyShare = 51;

        /// <summary>
        /// The Random of a ServerHello that is a HelloRetryRequest
        /// (RFC 8446 §4.1.3): SHA-256 of "HelloRetryRequest".
        /// </summary>
        private static readonly byte[] s_helloRetryRequestRandom =
        [
            0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
            0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C
        ];

        private byte[] m_buffer = [];
        private int m_count;
        private int m_state;
    }

    /// <summary>
    /// Passes a stream through unchanged and shows the bytes travelling from
    /// the TLS server to the TLS client to a <see cref="TlsHandshakeObserver"/>
    /// until it has read the ServerHello.
    /// </summary>
    internal sealed class TlsObservedStream : Stream
    {
        /// <summary>
        /// Wraps <paramref name="inner"/>, which the stream owns.
        /// </summary>
        /// <param name="inner">The stream to the peer.</param>
        /// <param name="observer">The observer to feed.</param>
        /// <param name="isServer">Whether this side is the TLS server, whose
        /// writes carry the ServerHello; otherwise the reads do.</param>
        public TlsObservedStream(Stream inner, TlsHandshakeObserver observer, bool isServer)
        {
            m_inner = inner ?? throw new ArgumentNullException(nameof(inner));
            m_observer = observer ?? throw new ArgumentNullException(nameof(observer));
            m_isServer = isServer;
        }

        /// <inheritdoc/>
        public override bool CanRead => m_inner.CanRead;

        /// <inheritdoc/>
        public override bool CanSeek => false;

        /// <inheritdoc/>
        public override bool CanWrite => m_inner.CanWrite;

        /// <inheritdoc/>
        public override bool CanTimeout => m_inner.CanTimeout;

        /// <inheritdoc/>
        public override long Length => throw new NotSupportedException();

        /// <inheritdoc/>
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override int ReadTimeout
        {
            get => m_inner.ReadTimeout;
            set => m_inner.ReadTimeout = value;
        }

        /// <inheritdoc/>
        public override int WriteTimeout
        {
            get => m_inner.WriteTimeout;
            set => m_inner.WriteTimeout = value;
        }

        /// <inheritdoc/>
        public override void Flush()
        {
            m_inner.Flush();
        }

        /// <inheritdoc/>
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return m_inner.FlushAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public override int Read(byte[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }

        /// <inheritdoc/>
        public override int Read(Span<byte> buffer)
        {
            int read = m_inner.Read(buffer);
            if (!m_isServer && m_observer.IsPending)
            {
                m_observer.Append(buffer[..read]);
            }
            return read;
        }

        /// <inheritdoc/>
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        /// <inheritdoc/>
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (m_isServer || !m_observer.IsPending)
            {
                return m_inner.ReadAsync(buffer, cancellationToken);
            }
            return ReadObservedAsync(buffer, cancellationToken);
        }

        private async ValueTask<int> ReadObservedAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int read = await m_inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            m_observer.Append(buffer.Span[..read]);
            return read;
        }

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count)
        {
            Write(buffer.AsSpan(offset, count));
        }

        /// <inheritdoc/>
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (m_isServer && m_observer.IsPending)
            {
                m_observer.Append(buffer);
            }
            m_inner.Write(buffer);
        }

        /// <inheritdoc/>
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        /// <inheritdoc/>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (m_isServer && m_observer.IsPending)
            {
                m_observer.Append(buffer.Span);
            }
            return m_inner.WriteAsync(buffer, cancellationToken);
        }

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_inner.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            await m_inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private readonly Stream m_inner;
        private readonly TlsHandshakeObserver m_observer;
        private readonly bool m_isServer;
    }
}
#endif
