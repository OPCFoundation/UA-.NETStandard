// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// A UA-TCP peer that writes the transport messages by hand, so a test can
    /// send them out of order, malformed, or with chosen parameters, and see
    /// exactly what the server answers. Only SecurityPolicy None is supported.
    /// </summary>
    internal sealed class RawUaTcpPeer : IDisposable
    {
        public RawUaTcpPeer(Uri endpointUrl)
        {
            m_endpointUrl = endpointUrl;
            m_context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            m_socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
        }

        public uint SecureChannelId { get; private set; }

        public uint TokenId { get; private set; }

        public uint RevisedLifetime { get; private set; }

        public Task ConnectAsync()
        {
            return m_socket.ConnectAsync(IPAddress.Loopback, m_endpointUrl.Port);
        }

        /// <summary>
        /// Sends Hello and returns the message type of the answer.
        /// </summary>
        public async Task<uint> HelloAsync(CancellationToken ct)
        {
            await SendAsync(BuildChunk(TcpMessageType.Hello | TcpMessageType.Final, encoder =>
            {
                encoder.WriteUInt32(null, 0);
                encoder.WriteUInt32(null, 65535);
                encoder.WriteUInt32(null, 65535);
                encoder.WriteUInt32(null, 16 * 1024 * 1024);
                encoder.WriteUInt32(null, 0);
                encoder.WriteString(null, m_endpointUrl.ToString());
            }), ct).ConfigureAwait(false);
            byte[] answer = await ReadFrameAsync(ct).ConfigureAwait(false);
            return BinaryPrimitives.ReadUInt32LittleEndian(answer);
        }

        /// <summary>
        /// Sends OpenSecureChannel (SecurityPolicy None) with the requested
        /// token lifetime and returns the message type of the answer.
        /// </summary>
        public async Task<uint> OpenAsync(uint requestedLifetime, CancellationToken ct)
        {
            var request = new OpenSecureChannelRequest
            {
                RequestHeader = new RequestHeader { Timestamp = DateTime.UtcNow, TimeoutHint = 60000 },
                ClientProtocolVersion = 0,
                RequestType = SecurityTokenRequestType.Issue,
                SecurityMode = MessageSecurityMode.None,
                RequestedLifetime = requestedLifetime
            };
            byte[] body = BinaryEncoder.EncodeMessage(request, m_context);
            await SendAsync(BuildChunk(TcpMessageType.Open | TcpMessageType.Final, encoder =>
            {
                encoder.WriteUInt32(null, 0);
                encoder.WriteString(null, SecurityPolicies.None);
                encoder.WriteByteString(null, default(ByteString));
                encoder.WriteByteString(null, default(ByteString));
                encoder.WriteUInt32(null, ++m_sequenceNumber);
                encoder.WriteUInt32(null, ++m_requestId);
                encoder.WriteRawBytes(body, 0, body.Length);
            }), ct).ConfigureAwait(false);
            byte[] answer = await ReadFrameAsync(ct).ConfigureAwait(false);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(answer);
            if ((type & TcpMessageType.MessageTypeMask) == TcpMessageType.Open)
            {
                using var decoder = new BinaryDecoder(new ArraySegment<byte>(answer, 8, answer.Length - 8), m_context);
                _ = decoder.ReadUInt32(null);
                _ = decoder.ReadString(null);
                _ = decoder.ReadByteString(null);
                _ = decoder.ReadByteString(null);
                _ = decoder.ReadUInt32(null);
                _ = decoder.ReadUInt32(null);
                OpenSecureChannelResponse response = decoder.DecodeMessage<OpenSecureChannelResponse>();
                SecureChannelId = response.SecurityToken.ChannelId;
                TokenId = response.SecurityToken.TokenId;
                RevisedLifetime = response.SecurityToken.RevisedLifetime;
            }
            return type;
        }

        /// <summary>
        /// Sends a final MSG chunk carrying a GetEndpoints request on the
        /// given channel and token.
        /// </summary>
        public Task SendMessageAsync(uint channelId, uint tokenId, CancellationToken ct)
        {
            byte[] body = BinaryEncoder.EncodeMessage(
                new GetEndpointsRequest
                {
                    RequestHeader = new RequestHeader { Timestamp = DateTime.UtcNow, TimeoutHint = 60000 },
                    EndpointUrl = m_endpointUrl.ToString()
                },
                m_context);
            return SendAsync(BuildChunk(TcpMessageType.Message | TcpMessageType.Final, encoder =>
            {
                encoder.WriteUInt32(null, channelId);
                encoder.WriteUInt32(null, tokenId);
                encoder.WriteUInt32(null, ++m_sequenceNumber);
                encoder.WriteUInt32(null, ++m_requestId);
                encoder.WriteRawBytes(body, 0, body.Length);
            }), ct);
        }

        /// <summary>
        /// Sends arbitrary bytes.
        /// </summary>
        public async Task SendAsync(byte[] frame, CancellationToken ct)
        {
            using CancellationTokenRegistration registration = AbortOnCancel(ct);
            int offset = 0;
            while (offset < frame.Length)
            {
                int sent = await m_socket.SendAsync(
                    new ArraySegment<byte>(frame, offset, frame.Length - offset),
                    SocketFlags.None).ConfigureAwait(false);
                if (sent <= 0)
                {
                    throw new IOException("The socket closed while sending.");
                }
                offset += sent;
            }
        }

        /// <summary>
        /// Reads the server's answer: an Error message or a closed
        /// socket. Returns the error code, or null when the socket closed
        /// without one. Any other message means that the server processed
        /// what it should have rejected.
        /// </summary>
        /// <exception cref="InvalidDataException">The server sent a message
        /// other than Error.</exception>
        public async Task<uint?> ReadUntilErrorOrCloseAsync(CancellationToken ct)
        {
            try
            {
                byte[] frame = await ReadFrameAsync(ct).ConfigureAwait(false);
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(frame);
                if (type != TcpMessageType.Error)
                {
                    throw new InvalidDataException($"The server answered with message type 0x{type:X8}, not with an Error.");
                }
                return BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8));
            }
            catch (IOException)
            {
                return null;
            }
            catch (SocketException)
            {
                return null;
            }
        }

        /// <summary>
        /// True when the server closed the socket (a read returns 0 bytes or
        /// fails) within the timeout.
        /// </summary>
        public async Task<bool> IsClosedByServerAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[1024];
            try
            {
                using CancellationTokenRegistration registration = AbortOnCancel(ct);
                while (true)
                {
                    int read = await m_socket.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None)
                        .ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return true;
                    }
                }
            }
            catch (SocketException)
            {
                return !ct.IsCancellationRequested;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            m_socket.Dispose();
        }

        private byte[] BuildChunk(uint messageType, Action<BinaryEncoder> writeBody)
        {
            using var stream = new MemoryStream();
            int size;
            using (var encoder = new BinaryEncoder(stream, m_context, true))
            {
                encoder.WriteUInt32(null, messageType);
                encoder.WriteUInt32(null, 0);
                writeBody(encoder);
                size = encoder.Close();
            }
            byte[] chunk = stream.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)size);
            return chunk;
        }

        private CancellationTokenRegistration AbortOnCancel(CancellationToken ct)
        {
            return ct.Register(static state => ((Socket)state!).Dispose(), m_socket);
        }

        private async Task<byte[]> ReadFrameAsync(CancellationToken ct)
        {
            byte[] header = await ReadExactlyAsync(8, ct).ConfigureAwait(false);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            byte[] body = await ReadExactlyAsync((int)size - 8, ct).ConfigureAwait(false);
            byte[] frame = new byte[size];
            Array.Copy(header, frame, 8);
            Array.Copy(body, 0, frame, 8, body.Length);
            return frame;
        }

        private async Task<byte[]> ReadExactlyAsync(int count, CancellationToken ct)
        {
            using CancellationTokenRegistration registration = AbortOnCancel(ct);
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read;
                try
                {
                    read = await m_socket.ReceiveAsync(
                        new ArraySegment<byte>(buffer, offset, count - offset),
                        SocketFlags.None).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                if (read <= 0)
                {
                    throw new IOException("The socket closed while reading.");
                }
                offset += read;
            }
            return buffer;
        }

        private readonly Uri m_endpointUrl;
        private readonly Socket m_socket;
        private readonly ServiceMessageContext m_context;
        private uint m_sequenceNumber;
        private uint m_requestId;
    }
}
