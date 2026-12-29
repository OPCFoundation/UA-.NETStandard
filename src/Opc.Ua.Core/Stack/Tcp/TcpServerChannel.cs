// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Manages the server side of a UA TCP channel.
    /// </summary>
    public class TcpServerChannel : TcpListenerChannel
    {
        /// <inheritdoc/>
        protected override bool AppliesReceiveBackpressure => true;

        /// <summary>
        /// The client sends every handshake message, so a handshake that waits is
        /// waiting for the peer.
        /// </summary>
        private protected override bool ReclaimsStalledHandshake => true;

        /// <summary>
        /// Attaches the object to an existing socket.
        /// </summary>
        public TcpServerChannel(
            string contextId,
            ITcpChannelListener listener,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry serverCertificates,
            List<EndpointDescription> endpoints,
            ITelemetryContext telemetry)
            : this(
                contextId,
                listener,
                bufferManager,
                quotas,
                serverCertificates,
                endpoints,
                telemetry,
                null)
        {
        }

        /// <summary>
        /// Attaches the object to an existing socket using the supplied
        /// <see cref="TimeProvider"/> for activity tracking.
        /// </summary>
        public TcpServerChannel(
            string contextId,
            ITcpChannelListener listener,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry serverCertificates,
            List<EndpointDescription> endpoints,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider)
            : base(
                contextId,
                listener,
                bufferManager,
                quotas,
                serverCertificates,
                endpoints,
                telemetry,
                timeProvider)
        {
            m_logger = telemetry.CreateLogger<TcpServerChannel>();
            m_eventLogger = telemetry.CreateLogger(CoreEventIds.CoreCompatibilityCategory);
            m_queuedResponses = [];
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        /// <remarks>
        /// Deliberately does not take the gate. Disposal is terminal and is not
        /// thread-safe by contract, and the listener disposes the channel from
        /// inside <c>ChannelClosed</c>, which is itself reached with the gate
        /// held — taking it here would deadlock.
        /// <para>
        /// Because it does not take the gate it can run while a request holds
        /// it, so it records that it ran. A request that adopts the client
        /// certificate checks that afterwards and disposes it itself, otherwise
        /// a certificate adopted after this point would never be released.
        /// </para>
        /// </remarks>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref m_disposed, 1);

                ClientCertificate?.Dispose();
                ClientCertificate = null;
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// The channel name used in trace output.
        /// </summary>
        public override string ChannelName => "TCPSERVERCHANNEL";

        /// <summary>
        /// The URL used to establish a connection to the client.
        /// </summary>
        public Uri? ReverseConnectionUrl { get; internal set; }

        /// <summary>
        /// Raised when the connection status changes.
        /// </summary>
        public event TcpChannelStatusEventHandler? StatusChanged;

#pragma warning disable CS0618 // Type or member is obsolete
        private class ReverseConnectAsyncResult : AsyncResultBase
#pragma warning restore CS0618 // Type or member is obsolete
        {
            public ReverseConnectAsyncResult(
                AsyncCallback callback,
                object callbackData,
                int timeout,
                ILogger logger)
                // the timeout cancels the token so a pending connect is abandoned.
                : base(callback, callbackData, timeout, new CancellationTokenSource(), logger)
            {
            }

            public IUaSCByteTransport? Transport;
        }

        /// <summary>
        /// Begin a reverse connect using the default TCP byte transport
        /// (<see cref="TcpByteTransport"/>).
        /// </summary>
        public IAsyncResult BeginReverseConnect(
            uint channelId,
            Uri endpointUrl,
            AsyncCallback callback,
            object callbackData,
            int timeout)
        {
#pragma warning disable CA2000 // transport ownership is transferred to BeginReverseConnect below
            IUaSCByteTransport transport = new TcpByteTransport(BufferManager, ReceiveBufferSize, Telemetry);
            transport = TransportDecorator?.Invoke(transport) ?? transport;
            return BeginReverseConnect(channelId, endpointUrl, transport, callback, callbackData, timeout);
#pragma warning restore CA2000
        }

        /// <summary>
        /// Begin a reverse connect using the supplied byte transport.
        /// Used by non-TCP listeners (e.g. WSS) to plug in their own
        /// outbound transport while reusing the rest of the reverse-hello
        /// machinery.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="transport"/> is <c>null</c>.</exception>
        public IAsyncResult BeginReverseConnect(
            uint channelId,
            Uri endpointUrl,
            IUaSCByteTransport transport,
            AsyncCallback callback,
            object callbackData,
            int timeout)
        {
            if (transport == null)
            {
                throw new ArgumentNullException(nameof(transport));
            }

            ChannelId = channelId;
            ReverseConnectionUrl = endpointUrl;
            SetEndpointUrl(Listener.EndpointUrl.ToString());

            var ar = new ReverseConnectAsyncResult(callback, callbackData, timeout, m_logger)
            {
                Transport = transport
            };
            Transport = transport;

            _ = ReverseConnectAsync(transport, endpointUrl, ar);

            return ar;
        }

        private async Task ReverseConnectAsync(
            IUaSCByteTransport transport,
            Uri endpointUrl,
            ReverseConnectAsyncResult ar)
        {
            try
            {
                await transport.ConnectAsync(endpointUrl, ar.CancellationToken).ConfigureAwait(false);
                OnReverseConnectComplete(ar);
            }
            catch (Exception ex)
            {
                ar.TryComplete(new ServiceResultException(
                    StatusCodes.BadNotConnected,
                    ex.Message,
                    ex));
            }
        }

        /// <summary>
        /// End the reverse connect.
        /// </summary>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="TimeoutException"></exception>
        public void EndReverseConnect(IAsyncResult result)
        {
            if (result is not ReverseConnectAsyncResult ar)
            {
                throw new ArgumentException(
                    "EndReverseConnect is called with invalid IAsyncResult.",
                    nameof(result));
            }

            if (!ar.WaitForComplete())
            {
                throw new TimeoutException();
            }
        }

        /// <summary>
        /// Reverse client is connected, send reverse hello message.
        /// </summary>
        private void OnReverseConnectComplete(ReverseConnectAsyncResult ar)
        {
            if (ar == null || m_pendingReverseHello != null)
            {
                return;
            }

            // the reverse connect timed out while connecting: the listener already
            // disposed this channel, so do not start using the connection.
            if (ar.IsCompleted)
            {
                ar.Transport?.Close();
                return;
            }

            byte[]? buffer = BufferManager.TakeBuffer(
                SendBufferSize,
                "OnReverseConnectConnectComplete");

            try
            {
                // start reading messages.
                StartReceiveLoop();

                // send reverse hello message.
                using var encoder = new BinaryEncoder(
                    buffer,
                    0,
                    SendBufferSize,
                    Quotas.MessageContext);
                encoder.WriteUInt32(null, TcpMessageType.ReverseHello);
                encoder.WriteUInt32(null, 0);
                encoder.WriteString(null, EndpointDescription!.Server.ApplicationUri);
                encoder.WriteString(null, EndpointDescription.EndpointUrl);
                int size = encoder.Close();
                UpdateMessageSize(buffer, 0, size);

                // set state to waiting for hello.
                State = TcpChannelState.Connecting;
                m_pendingReverseHello = ar;

                BeginWriteMessage(new ArraySegment<byte>(buffer, 0, size), null);
                buffer = null;
            }
            catch (Exception e)
            {
                ar.TryComplete(e);
            }
            finally
            {
                if (buffer != null)
                {
                    BufferManager.ReturnBuffer(buffer, "OnReverseConnectComplete");
                }
            }
        }

        /// <summary>
        /// Handles a reconnect request.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="transport"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public override void Reconnect(
            IUaSCByteTransport transport,
            uint requestId,
            uint sequenceNumber,
            Certificate clientCertificate,
            ChannelToken token,
            OpenSecureChannelRequest request)
        {
            if (transport == null)
            {
                throw new ArgumentNullException(nameof(transport));
            }

            using (Gate.Enter())
            {
                if (Volatile.Read(ref m_disposed) != 0 ||
                    State is TcpChannelState.Closed or TcpChannelState.Closing)
                {
                    throw new ServiceResultException(StatusCodes.BadTcpSecureChannelUnknown);
                }
                // make sure the same client certificate is being used.
                CompareCertificates(ClientCertificate, clientCertificate, false);

                // check for replay attacks. The chunks the client sent on the dropped
                // socket are lost, so the number may skip ahead but not go back.
                if (!VerifySequenceNumberCore(sequenceNumber, "Reconnect", true))
                {
                    throw new ServiceResultException(StatusCodes.BadSequenceNumberInvalid);
                }

                IUaSCByteTransport? dropped = null;
                try
                {
                    m_logger.TcpServerLog0(
                        ChannelName,
                        transport.RemoteEndpoint,
                        ChannelId);

                    // need to assign a new token id.
                    token.ChannelId = ChannelId;
                    token.TokenId = GetNewTokenId();
                    // chain from the current token, not from a pending renewal: the socket
                    // may have dropped before the client received that renewal's response,
                    // and a client chains from the token it has activated.
                    token.PreviousSecret = CurrentToken?.Secret;
                    ReplaceNonces(token);
                    if (Volatile.Read(ref m_disposed) != 0)
                    {
                        throw new ObjectDisposedException(nameof(TcpServerChannel));
                    }

                    // Retire the old loop BEFORE closing the socket it reads
                    // from. Closing first makes that loop fail out of
                    // ReceiveChunkAsync with a socket error rather than a
                    // cancellation, and its error path faults the channel - on
                    // the new transport, after this method has already reported
                    // the reconnect as successful. Detached before the new token
                    // is activated, nothing still queued for the old transport is
                    // secured with that token: the writer drops it unnumbered, and
                    // responses produced meanwhile wait for the gate.
                    dropped = DetachTransport();

                    // An Error message still held back for the dropped transport is not sent.
                    CancelErrorDelay();

                    ActivateToken(token);

                    if (transport is IUaSCByteTransportLimits transportLimits)
                    {
                        transportLimits.SetReceiveBufferSize(Math.Max(ReceiveBufferSize, ConnectionChunkSize));
                    }

                    if (Volatile.Read(ref m_disposed) != 0)
                    {
                        throw new ObjectDisposedException(nameof(TcpServerChannel));
                    }

                    // The transport and the response change together under the
                    // send order lock, so the writer numbers nothing in between:
                    // the response is the first message on the new transport.
                    using (SendOrder.Enter())
                    {
                        Transport = transport;
                        StartReceiveLoop();
                        SendOpenSecureChannelResponse(requestId, token, request, true);
                    }

                    // put channel back in open state.
                    State = TcpChannelState.Open;
                    OnRequestTransportReconnected();

                    // send any queued responses.
                    ResetQueuedResponses(OnChannelReconnected);
                }
                catch
                {
                    try
                    {
                        ChannelClosed();
                    }
                    finally
                    {
                        Dispose();
                    }
                    throw;
                }
                finally
                {
                    if (dropped != null && !ReferenceEquals(dropped, transport))
                    {
                        dropped.Close();
                    }
                }
            }
        }

        /// <summary>
        /// Processes an incoming message.
        /// </summary>
        /// <returns>True if the implementor takes ownership of the buffer.</returns>
        protected override async ValueTask<bool> HandleIncomingMessageAsync(
            uint messageType,
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            using PendingRequestScope usage = TrackPendingRequest();
            PendingRequestDispatch? pending = null;
            bool ownsBuffer;

            using (await Gate.EnterAsync(ct).ConfigureAwait(false))
            {
                if (State is TcpChannelState.Closed or TcpChannelState.Closing)
                {
                    return false;
                }
                SetResponseRequired(true);

                try
                {
                    // process a response.
                    if (TcpMessageType.IsType(messageType, TcpMessageType.Message))
                    {
                        // trace logger:
                        //     Utils.TraceMasks.ServiceDetail,
                        //     "ChannelId {Id}: ProcessRequestMessage",
                        //     ChannelId);
                        ownsBuffer = ProcessRequestMessage(messageType, messageChunk, out pending);
                    }
                    // check for hello.
                    else if (messageType == TcpMessageType.Hello)
                    {
                        m_logger.TcpServerLog1(ChannelId);
                        ownsBuffer = ProcessHelloMessage(messageChunk);
                    }
                    // check for hello2.
                    else if (messageType == TcpMessageType.Hello2)
                    {
                        m_logger.TcpServerLog1(ChannelId);
                        ownsBuffer = ProcessHello2Message(messageChunk);
                    }
                    // OPC 10000-6 §6.7.2.2: OpenSecureChannel and CloseSecureChannel
                    // messages are always a single final chunk. Rejected before any
                    // security processing so no chunk of them is ever reassembled.
                    else if ((TcpMessageType.IsType(messageType, TcpMessageType.Open) ||
                            TcpMessageType.IsType(messageType, TcpMessageType.Close)) &&
                        !TcpMessageType.IsFinal(messageType))
                    {
                        ForceChannelFaultCore(
                            StatusCodes.BadTcpMessageTypeInvalid,
                            "The message type {0:X8} is not a final chunk.",
                            messageType);

                        ownsBuffer = false;
                    }
                    // process open secure channel repsonse.
                    else if (TcpMessageType.IsType(messageType, TcpMessageType.Open))
                    {
                        m_logger.TcpServerLog2(ChannelId);
                        ownsBuffer = await ProcessOpenSecureChannelRequestAsync(
                            messageType, messageChunk, ct).ConfigureAwait(false);
                    }
                    // process close secure channel response.
                    else if (TcpMessageType.IsType(messageType, TcpMessageType.Close))
                    {
                        m_logger.TcpServerLog3(ChannelId);
                        ownsBuffer = ProcessCloseSecureChannelRequest(messageType, messageChunk);
                    }
                    else
                    {
                        // invalid message type - must close socket and reconnect.
                        ForceChannelFaultCore(
                            StatusCodes.BadTcpMessageTypeInvalid,
                            "The server does not recognize the message type: {0:X8}.",
                            messageType);

                        ownsBuffer = false;
                    }
                }
                finally
                {
                    SetResponseRequired(false);
                }
            }

            // Outside the gate on purpose: the handler is application code, and
            // its continuation may call SendResponse straight back on this
            // stack. See ProcessRequestMessage.
            if (pending is PendingRequestDispatch dispatch)
            {
                try
                {
                    RequestReceived?.Invoke(this, dispatch.RequestId, dispatch.Request);
                }
                catch (Exception e)
                {
                    // The handler is application code and may throw. Letting it
                    // escape would unwind into the receive loop, which returns
                    // the chunk buffer that this call already reported taking
                    // ownership of — a double release.
                    m_logger.TcpServerLog16(e);
                }
                finally
                {
                    if (dispatch.Chunks != null)
                    {
                        dispatch.Chunks.Release(BufferManager, "ProcessRequestMessage");
                        // decoding copied the request: nothing references the collection
                        ReuseMessageChunks(dispatch.Chunks);
                    }
                }
            }

            return ownsBuffer;
        }

        /// <summary>
        /// Called to send queued responses after a reconnect.
        /// </summary>
        private void OnChannelReconnected(object? state)
        {
            if (state is not SortedDictionary<uint, IServiceResponse> responses)
            {
                return;
            }

            foreach (KeyValuePair<uint, IServiceResponse> response in responses)
            {
                try
                {
                    if (!SendResponse(response.Key, response.Value))
                    {
                        (response.Value as IPooledEncodeable)?.Reuse();
                    }
                }
                catch (Exception e)
                {
                    if (m_logger.IsEnabled(LogLevel.Error))
                    {
                        m_logger.TcpServerLog4(e, response.Key);
                    }
                }
            }
        }

        /// <summary>
        /// Processes a Hello message from the client.
        /// </summary>
        private bool ProcessHelloMessage(ArraySegment<byte> messageChunk)
        {
            const uint kProtocolVersion = 0;
            const int kResponseBufferSize = 127;

            // Communication is active on the channel
            UpdateLastActiveTime();

            // validate the channel state.
            if (State != TcpChannelState.Connecting)
            {
                ForceChannelFaultCore(
                    StatusCodes.BadTcpMessageTypeInvalid,
                    "Client sent an unexpected Hello message.");
                return false;
            }

            try
            {
                // read requested buffer sizes.
                uint protocolVersion;
                uint receiveBufferSize;
                uint sendBufferSize;
                uint maxMessageSize;
                uint maxChunkCount;

                using (var decoder = new BinaryDecoder(messageChunk, Quotas.MessageContext))
                {
                    ReadAndVerifyMessageTypeAndSize(
                        decoder,
                        TcpMessageType.Hello,
                        messageChunk.Count);

                    // read requested buffer sizes.
                    protocolVersion = decoder.ReadUInt32(null);
                    // note: swapped the send and receive buffer size read to reflect the server view
                    sendBufferSize = decoder.ReadUInt32(null);
                    receiveBufferSize = decoder.ReadUInt32(null);
                    maxMessageSize = decoder.ReadUInt32(null);
                    maxChunkCount = decoder.ReadUInt32(null);

                    // read the endpoint url.
                    int length = decoder.ReadInt32(null);

                    if (length > 0)
                    {
                        if (length > TcpMessageLimits.MaxEndpointUrlLength)
                        {
                            ForceChannelFaultCore(StatusCodes.BadTcpEndpointUrlInvalid);
                            return false;
                        }

                        byte[] endpointUrl = new byte[length];

                        for (int ii = 0; ii < endpointUrl.Length; ii++)
                        {
                            endpointUrl[ii] = decoder.ReadByte(null);
                        }

                        if (!SetEndpointUrl(
                            Encoding.UTF8.GetString(endpointUrl, 0, endpointUrl.Length)))
                        {
                            ForceChannelFaultCore(StatusCodes.BadTcpEndpointUrlInvalid);
                            return false;
                        }
                    }
                }

                // OPC 10000-6 §7.1.2.3: the buffer sizes a client requests are at
                // least 1024 bytes when it intends to use an ECC SecurityPolicy and
                // 8192 bytes otherwise. Smaller values are rejected, not raised: a
                // raised SendBufferSize would send chunks the client cannot take.
                // §7.1.5: this protocol error is reported in an Error message before
                // the close. Bad_TcpInternalError (Table 79, unexpected configuration
                // error) is used, not Bad_TcpNotEnoughResources, which tells the
                // client to retry later and closes without an Error message here.
                if (receiveBufferSize < TcpMessageLimits.ECCMinBufferSize ||
                    sendBufferSize < TcpMessageLimits.ECCMinBufferSize)
                {
                    ForceChannelFaultCore(
                        StatusCodes.BadTcpInternalError,
                        "Client buffer sizes are below the minimum (receive {0}, send {1} bytes).",
                        sendBufferSize,
                        receiveBufferSize);
                    return false;
                }

                // update receive buffer size. §7.1.2.4: not larger than the
                // client's SendBufferSize, and at least 8192 bytes unless the
                // client requested less.
                ReceiveBufferSize = (int)Math.Min(
                    Math.Min((uint)ReceiveBufferSize, receiveBufferSize),
                    TcpMessageLimits.MaxBufferSize);
                ReceiveBufferSize = Math.Max(
                    GetMinBufferSize(receiveBufferSize),
                    BufferManager.GetSuggestedBufferSize(ReceiveBufferSize));

                if (Transport is IUaSCByteTransportLimits transportLimits)
                {
                    transportLimits.SetReceiveBufferSize(ReceiveBufferSize);
                }

                // update send buffer size. §7.1.2.4: never larger than the
                // client's ReceiveBufferSize.
                SendBufferSize = (int)Math.Min(
                    Math.Min((uint)SendBufferSize, sendBufferSize),
                    TcpMessageLimits.MaxBufferSize);
                SendBufferSize = Math.Max(
                    GetMinBufferSize(sendBufferSize),
                    BufferManager.GetSuggestedBufferSize(SendBufferSize));

                // update the max message size.
                if (maxMessageSize > 0 && maxMessageSize < MaxResponseMessageSize)
                {
                    MaxResponseMessageSize = (int)maxMessageSize;
                }

                if (MaxResponseMessageSize < SendBufferSize)
                {
                    MaxResponseMessageSize = SendBufferSize;
                }

                // update the max chunk count.
                MaxResponseChunkCount = CalculateChunkCount(MaxResponseMessageSize, SendBufferSize);

                if (maxChunkCount > 0 && maxChunkCount < MaxResponseChunkCount)
                {
                    MaxResponseChunkCount = (int)maxChunkCount;
                }

                MaxRequestChunkCount = CalculateChunkCount(
                    MaxRequestMessageSize,
                    ReceiveBufferSize);

                // send acknowledge.
                byte[]? buffer = BufferManager.TakeBuffer(
                    kResponseBufferSize,
                    nameof(ProcessHelloMessage));

                try
                {
                    using (var ostrm = new MemoryStream(buffer, 0, kResponseBufferSize))
                    using (var encoder = new BinaryEncoder(ostrm, Quotas.MessageContext, false))
                    {
                        encoder.WriteUInt32(null, TcpMessageType.Acknowledge);
                        encoder.WriteUInt32(null, 0);
                        encoder.WriteUInt32(null, kProtocolVersion);
                        encoder.WriteUInt32(null, (uint)ReceiveBufferSize);
                        encoder.WriteUInt32(null, (uint)SendBufferSize);
                        encoder.WriteUInt32(null, (uint)MaxRequestMessageSize);
                        encoder.WriteUInt32(null, (uint)MaxRequestChunkCount);

                        int size = encoder.Close();
                        UpdateMessageSize(buffer, 0, size);

                        // now ready for the open or bind request.
                        State = TcpChannelState.Opening;

                        BeginWriteMessage(new ArraySegment<byte>(buffer, 0, size), null);
                    }
                    buffer = null;
                }
                finally
                {
                    if (buffer != null)
                    {
                        BufferManager.ReturnBuffer(buffer, nameof(ProcessHelloMessage));
                    }
                }
            }
            catch (Exception e)
            {
                ForceChannelFaultCore(
                    e,
                    StatusCodes.BadTcpInternalError,
                    "Unexpected error while processing a Hello message.");
            }

            return false;
        }

        /// <summary>
        /// Processes a Hello2 message from the client and answers it with an
        /// Acknowledge2 message (OPC 10000-6, Hello2 Message and Acknowledge2
        /// Message). The connection gets one chunk size for the
        /// OpenSecureChannel messages and one for all other messages, each
        /// used in both directions.
        /// </summary>
        private bool ProcessHello2Message(ArraySegment<byte> messageChunk)
        {
            const int kResponseBufferSize = 127;

            // Communication is active on the channel
            UpdateLastActiveTime();

            // validate the channel state.
            if (State != TcpChannelState.Connecting)
            {
                ForceChannelFaultCore(
                    StatusCodes.BadTcpMessageTypeInvalid,
                    "Client sent an unexpected Hello2 message.");
                return false;
            }

            try
            {
                uint minConnectionChunkSize;
                uint maxConnectionChunkSize;
                uint minDataChunkSize;
                uint maxDataChunkSize;
                uint maxMessageSize;
                uint maxChunkCount;
                bool actingAsServer;

                using (var decoder = new BinaryDecoder(messageChunk, Quotas.MessageContext))
                {
                    ReadAndVerifyMessageTypeAndSize(
                        decoder,
                        TcpMessageType.Hello2,
                        messageChunk.Count);

                    minConnectionChunkSize = decoder.ReadUInt32(null);
                    maxConnectionChunkSize = decoder.ReadUInt32(null);
                    minDataChunkSize = decoder.ReadUInt32(null);
                    maxDataChunkSize = decoder.ReadUInt32(null);
                    maxMessageSize = decoder.ReadUInt32(null);
                    maxChunkCount = decoder.ReadUInt32(null);

                    // read the endpoint url.
                    int length = decoder.ReadInt32(null);

                    if (length > 0)
                    {
                        if (length > TcpMessageLimits.MaxEndpointUrlLength)
                        {
                            ForceChannelFaultCore(StatusCodes.BadTcpEndpointUrlInvalid);
                            return false;
                        }

                        byte[] endpointUrl = new byte[length];

                        for (int ii = 0; ii < endpointUrl.Length; ii++)
                        {
                            endpointUrl[ii] = decoder.ReadByte(null);
                        }

                        if (!SetEndpointUrl(
                            Encoding.UTF8.GetString(endpointUrl, 0, endpointUrl.Length)))
                        {
                            ForceChannelFaultCore(StatusCodes.BadTcpEndpointUrlInvalid);
                            return false;
                        }
                    }

                    actingAsServer = decoder.ReadBoolean(null);

                    // the capabilities of the client: this server sends no
                    // PubSub messages, so there is nothing to check.
                    _ = decoder.ReadUInt32(null);
                }

                // the sender wants this side to open the SecureChannel, which a
                // server does not do.
                if (actingAsServer)
                {
                    ForceChannelFaultCore(
                        StatusCodes.BadServiceUnsupported,
                        "A server does not send OpenSecureChannel requests.");
                    return false;
                }

                // the ranges the client requested have to be valid ranges.
                if (maxConnectionChunkSize < minConnectionChunkSize ||
                    maxDataChunkSize < minDataChunkSize ||
                    minDataChunkSize < TcpMessageLimits.MinDataChunkSize ||
                    minConnectionChunkSize < TcpMessageLimits.MinDataChunkSize)
                {
                    ForceChannelFaultCore(
                        StatusCodes.BadTcpInternalError,
                        "The chunk sizes of the Hello2 message are not valid (connection {0} to {1}, " +
                        "data {2} to {3} bytes).",
                        minConnectionChunkSize,
                        maxConnectionChunkSize,
                        minDataChunkSize,
                        maxDataChunkSize);
                    return false;
                }

                // the chunk size for the OpenSecureChannel messages: as large as
                // both sides allow. This server takes the larger of its buffer
                // size and the MinimumChunkSize of the SecurityPolicies of its
                // endpoints, so that a small buffer for the other messages does
                // not exclude a SecurityPolicy with large certificates.
                int ownMaxConnectionChunkSize = Math.Max(ReceiveBufferSize, GetEndpointMinimumChunkSize());
                uint revisedConnectionChunkSize = Math.Min(maxConnectionChunkSize, (uint)ownMaxConnectionChunkSize);

                // the chunk size for all other messages.
                uint revisedDataChunkSize = Math.Min(
                    maxDataChunkSize,
                    (uint)Math.Min(ReceiveBufferSize, SendBufferSize));

                if (revisedConnectionChunkSize < minConnectionChunkSize ||
                    revisedDataChunkSize < minDataChunkSize)
                {
                    ForceChannelFaultCore(
                        StatusCodes.BadRequestTooLarge,
                        "The server does not support the chunk sizes of the Hello2 message (connection {0} " +
                        "to {1}, data {2} to {3} bytes).",
                        minConnectionChunkSize,
                        maxConnectionChunkSize,
                        minDataChunkSize,
                        maxDataChunkSize);
                    return false;
                }

                ConnectionChunkSize = (int)revisedConnectionChunkSize;
                ReceiveBufferSize = (int)revisedDataChunkSize;
                SendBufferSize = (int)revisedDataChunkSize;

                if (Transport is IUaSCByteTransportLimits transportLimits)
                {
                    transportLimits.SetReceiveBufferSize(Math.Max(ReceiveBufferSize, ConnectionChunkSize));
                }

                // one maximum message size for both directions: not more than
                // either side allows and not less than a chunk.
                int revisedMaxMessageSize = Math.Min(MaxRequestMessageSize, MaxResponseMessageSize);
                if (maxMessageSize > 0 && maxMessageSize < revisedMaxMessageSize)
                {
                    revisedMaxMessageSize = (int)maxMessageSize;
                }
                revisedMaxMessageSize = Math.Max(
                    revisedMaxMessageSize,
                    Math.Max(ConnectionChunkSize, SendBufferSize));
                MaxRequestMessageSize = revisedMaxMessageSize;
                MaxResponseMessageSize = revisedMaxMessageSize;

                // one maximum chunk count for both directions: greater than 0
                // and not more than RevisedMaxMessageSize / RevisedDataChunkSize.
                int revisedMaxChunkCount = Math.Max(1, revisedMaxMessageSize / SendBufferSize);
                if (maxChunkCount > 0 && maxChunkCount < revisedMaxChunkCount)
                {
                    revisedMaxChunkCount = (int)maxChunkCount;
                }
                MaxRequestChunkCount = revisedMaxChunkCount;
                MaxResponseChunkCount = revisedMaxChunkCount;

                // send acknowledge2.
                byte[]? buffer = BufferManager.TakeBuffer(
                    kResponseBufferSize,
                    nameof(ProcessHello2Message));

                try
                {
                    using (var ostrm = new MemoryStream(buffer, 0, kResponseBufferSize))
                    using (var encoder = new BinaryEncoder(ostrm, Quotas.MessageContext, false))
                    {
                        encoder.WriteUInt32(null, TcpMessageType.Acknowledge2);
                        encoder.WriteUInt32(null, 0);
                        encoder.WriteUInt32(null, (uint)ConnectionChunkSize);
                        encoder.WriteUInt32(null, (uint)SendBufferSize);
                        encoder.WriteUInt32(null, (uint)revisedMaxMessageSize);
                        encoder.WriteUInt32(null, (uint)revisedMaxChunkCount);
                        encoder.WriteUInt32(null, TcpSenderCapabilities.SupportsSession);

                        int size = encoder.Close();
                        UpdateMessageSize(buffer, 0, size);

                        // now ready for the open or bind request.
                        State = TcpChannelState.Opening;

                        BeginWriteMessage(new ArraySegment<byte>(buffer, 0, size), null);
                    }
                    buffer = null;
                }
                finally
                {
                    if (buffer != null)
                    {
                        BufferManager.ReturnBuffer(buffer, nameof(ProcessHello2Message));
                    }
                }
            }
            catch (Exception e)
            {
                ForceChannelFaultCore(
                    e,
                    StatusCodes.BadTcpInternalError,
                    "Unexpected error while processing a Hello2 message.");
            }

            return false;
        }

        /// <summary>
        /// Returns the smallest buffer size the Acknowledge may return for a
        /// size the client requested (OPC 10000-6 §7.1.2.4): 8192 bytes when the
        /// client requested at least that much, 1024 bytes otherwise.
        /// </summary>
        private static int GetMinBufferSize(uint requestedBufferSize)
        {
            return requestedBufferSize >= TcpMessageLimits.MinBufferSize
                ? TcpMessageLimits.MinBufferSize
                : TcpMessageLimits.ECCMinBufferSize;
        }

        /// <summary>
        /// Processes an OpenSecureChannel request message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask<bool> ProcessOpenSecureChannelRequestAsync(
            uint messageType,
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            // Communication is active on the channel
            UpdateLastActiveTime();

            IDisposable? renewalLease = null;
            bool renewalAdmitted = true;
            if (State == TcpChannelState.Open && Quotas.ResourceIsolationProvider is { } isolation)
            {
                ResourceIsolationOwner owner = isolation.Classify(new SecureChannelContext(
                    GlobalChannelId, EndpointDescription, RequestEncoding.Binary,
                    ClientCertificate?.RawData, ServerCertificate?.RawData, ChannelThumbprint,
                    (Transport?.RemoteEndpoint as System.Net.IPEndPoint)?.Address));
                renewalAdmitted = isolation.TryAcquire(
                    ResourceIsolationStage.Handshake, owner, 1, out renewalLease, out _);
            }
            using IDisposable? retainedRenewal = renewalLease;
            if (!renewalAdmitted)
            {
                ForceChannelFaultCore(
                    StatusCodes.BadTcpNotEnoughResources, "Secure channel renewal capacity is exhausted.");
                return false;
            }

            // validate the channel state.
            if (State is not TcpChannelState.Opening and not TcpChannelState.Open)
            {
                ForceChannelFaultCore(
                    StatusCodes.BadTcpMessageTypeInvalid,
                    "Client sent an unexpected OpenSecureChannel message.");
                return false;
            }

            // parse the security header.
            uint channelId = 0;
            Certificate? clientCertificate = null;
            uint requestId = 0;
            uint sequenceNumber = 0;
            ByteString clientChainBlob = default;

            ArraySegment<byte> messageBody = default;

            try
            {
                m_oscRequestSignature = null;

                AsymmetricMessage message = await ReadAsymmetricMessageAsync(
                    messageChunk,
                    ServerCertificate,
                    null,
                    // Taken before validation can reject the message, so the
                    // certificate of a rejected sender is still reported to the
                    // audit and disposed by the catch below.
                    parsed => clientCertificate = parsed,
                    ct).ConfigureAwait(false);

                messageBody = message.Body;
                channelId = message.ChannelId;
                clientCertificate = message.SenderCertificate;
                clientChainBlob = message.SenderCertificateChain;
                requestId = message.RequestId;
                sequenceNumber = message.SequenceNumber;

                // don't keep signature if secure channel enhancements are not used.
                m_oscRequestSignature = SecurityPolicy!.SecureChannelEnhancements
                    ? message.Signature
                    : null;

                // check for replay attacks.
                bool reconnecting = State == TcpChannelState.Opening && channelId != 0 && channelId != ChannelId;
                if (!VerifySequenceNumberCore(sequenceNumber, "ProcessOpenSecureChannelRequest", reconnecting))
                {
                    throw new ServiceResultException(StatusCodes.BadSequenceNumberInvalid);
                }
            }
            catch (Exception e)
            {
                ReturnDecryptedBuffer(messageBody);

                const string errorSecurityChecksFailed
                    = "Could not verify security on OpenSecureChannel request.";

                m_logger.TcpServerLog17(e);

                // report the audit event for open secure channel
                ReportAuditOpenSecureChannelEvent?.Invoke(this, null!, clientCertificate, e);

                // report the audit event for open certificate error
                ReportAuditCertificateEvent?.Invoke(clientCertificate!, e);

                // dispose the client certificate since it will not be stored
                clientCertificate?.Dispose();

                if (e is ServiceResultException resourceError &&
                    resourceError.StatusCode == StatusCodes.BadTcpNotEnoughResources)
                {
                    ForceChannelFaultCore(resourceError.Result);
                    return false;
                }

                if (TryGetReportableCertificateError(e, out ServiceResultException? reportable))
                {
                    ForceChannelFaultCore(reportable, reportable.StatusCode, e.Message);
                    return false;
                }

                ForceChannelFaultCore(StatusCodes.BadSecurityChecksFailed, errorSecurityChecksFailed);
                return false;
            }

            BufferCollection? chunksToProcess = null;
            OpenSecureChannelRequest? request = null;
            ChannelToken? token = null;
            bool bodyOwned = true;
            try
            {
                bool firstCall = ClientCertificate == null;

                // must ensure the same certificate was used.
                if (ClientCertificate != null)
                {
                    CompareCertificates(ClientCertificate, clientCertificate, false);
                    clientCertificate?.Dispose();
                }
                else
                {
                    ClientCertificate = clientCertificate;

                    // Dispose does not take the gate, so it may have run between
                    // the null check above and this assignment. It would then
                    // already have released the certificate it saw — which was
                    // not this one — and nothing else ever will.
                    if (Volatile.Read(ref m_disposed) == 1)
                    {
                        ClientCertificate = null;
                        clientCertificate?.Dispose();
                    }
                }
                clientCertificate = null;
                RetainPeerCertificateChain(clientChainBlob);

                // get the chunks to process (the message is a single final chunk).
                bodyOwned = false;
                chunksToProcess = GetSavedChunks(requestId, messageBody, true, gateHeld: true);
                if (State == TcpChannelState.Closed)
                {
                    return false;
                }

                using var openRequestStream = new ArraySegmentStream(chunksToProcess);
                request =
                    BinaryDecoder.DecodeMessage<OpenSecureChannelRequest>(
                        openRequestStream,
                        Quotas.MessageContext) ??
                    throw ServiceResultException.Create(
                        StatusCodes.BadStructureMissing,
                        "Could not parse OpenSecureChannel request body.");

                // check the security mode.
                if (request.SecurityMode != SecurityMode)
                {
                    ReviseSecurityMode(firstCall, request.SecurityMode);
                }

                // the client requested buffers that are too small for the
                // SecurityPolicy it uses.
                ValidateMinimumChunkSize();

                // create a new token.
                token = CreateToken();
                token.TokenId = GetNewTokenId();
                // chain from the most recently issued keys: the client uses a renewed
                // token as soon as it has the response, before the server sees it.
                token.PreviousSecret = (RenewedToken ?? CurrentToken)?.Secret;

                // check the client nonce.
                token.ClientNonce = request.ClientNonce.ToArray();
                if (!ValidateNonce(ClientCertificate, token.ClientNonce))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadNonceInvalid,
                        "Client nonce is not the correct length or not random enough.");
                }

                // the server nonce is created after the client nonce is accepted
                // because a key encapsulation policy encapsulates to the client's
                // EphemeralKey to produce it.
                token.ServerNonce = CreateNonce(ServerCertificate, responder: true);

                // choose the lifetime.
                int lifetime = (int)request.RequestedLifetime;

                if (lifetime < TcpMessageLimits.MinSecurityTokenLifeTime)
                {
                    lifetime = TcpMessageLimits.MinSecurityTokenLifeTime;
                }

                if (lifetime > 0 && lifetime < token.Lifetime)
                {
                    token.Lifetime = lifetime;
                }

                // check the request type.
                SecurityTokenRequestType requestType = request.RequestType;

                if (requestType == SecurityTokenRequestType.Issue && channelId != 0)
                {
                    throw new ServiceResultException(StatusCodes.BadTcpSecureChannelUnknown);
                }

                if (requestType == SecurityTokenRequestType.Issue &&
                    State != TcpChannelState.Opening)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadRequestTypeInvalid,
                        "Cannot request a new token for an open channel.");
                }

                if (requestType == SecurityTokenRequestType.Renew && State != TcpChannelState.Open)
                {
                    // may be reconnecting to a dropped channel.
                    if (State == TcpChannelState.Opening)
                    {
                        if (channelId == 0 || channelId == ChannelId)
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadTcpSecureChannelUnknown,
                                "Do not recognize the secure channel id provided.");
                        }

                        // The transport moves to the existing channel, which
                        // reads from it and answers on it from here on. Detach it
                        // first, which also stops this channel's receive loop:
                        // ChannelClosed() below closes whatever Transport still
                        // points at, and closing the socket the other channel
                        // just adopted fails its OpenSecureChannel response with
                        // BadConnectionClosed - reconnecting to a dropped channel
                        // could never succeed.
                        // Dispose and the listener's idle reclaim can take the
                        // transport away without holding the gate, so it may
                        // already be gone.
                        IUaSCByteTransport? handedOver = DetachTransport()
                            ?? throw ServiceResultException.Create(
                                StatusCodes.BadConnectionClosed,
                                "The transport was closed while reconnecting to an existing channel.");

                        System.Net.EndPoint? remoteEndpoint;

                        try
                        {
                            clientCertificate = ClientCertificate?.AddRef();
                            remoteEndpoint = handedOver.RemoteEndpoint;
                            TransferNonces(token);
                            // tell the listener to find the channel that can process the request.
                            if (!Listener.ReconnectToExistingChannel(
                                this,
                                handedOver,
                                requestId,
                                sequenceNumber,
                                channelId,
                                clientCertificate!,
                                token,
                                request))
                            {
                                throw new ServiceResultException(StatusCodes.BadTcpSecureChannelUnknown);
                            }
                        }
                        catch (Exception e)
                        {
                            m_logger.TcpServerReconnectFailed(e, channelId);
                            try
                            {
                                handedOver.Close();
                            }
                            finally
                            {
                                ChannelClosed();
                            }
                            throw;
                        }

                        token = null;

                        m_logger
                            .TcpServerLog5(
                                ChannelName,
                                remoteEndpoint,
                                CurrentToken != null ? CurrentToken.ChannelId : 0,
                                CurrentToken != null ? CurrentToken.TokenId : 0);

                        // close the channel.
                        ChannelClosed();

                        // nothing more to do.
                        return false;
                    }

                    throw ServiceResultException.Create(
                        StatusCodes.BadRequestTypeInvalid,
                        "Cannot request to renew a token for a channel that has not been opened.");
                }

                // check the channel id.
                if (requestType == SecurityTokenRequestType.Renew && channelId != ChannelId)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTcpSecureChannelUnknown,
                        "Do not recognize the secure channel id provided.");
                }

                // log security information.
                if (requestType == SecurityTokenRequestType.Issue)
                {
                    m_logger.SecureChannelCreated(
                        s_implementationString,
                        Listener.EndpointUrl.ToString(),
                        Utils.Format("{0}", ChannelId),
                        EndpointDescription,
                        ClientCertificate,
                        ServerCertificate,
                        BinaryEncodingSupport.Required);
                }
                else
                {
                    m_logger.SecureChannelRenewed(s_implementationString, Utils.Format("{0}", ChannelId));
                }

                if (requestType == SecurityTokenRequestType.Renew)
                {
                    SetRenewedToken(token);
                }
                else
                {
                    ActivateToken(token);
                }

                // ensure the token is not disposed
                token = null;

                State = TcpChannelState.Open;

                // send the response.
                if (requestType == SecurityTokenRequestType.Renew)
                {
                    await SendOpenSecureChannelResponseAsync(
                        requestId, RenewedToken!, request, true, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendOpenSecureChannelResponseAsync(
                        requestId, CurrentToken!, request, false, ct).ConfigureAwait(false);
                }

                // notify reverse
                CompleteReverseHello(null!);

                // notify any monitors.
                NotifyMonitors(ServiceResult.Good, false);

                if (requestType == SecurityTokenRequestType.Issue)
                {
                    // always report the audit event for open secure channel with RequestType = Issue
                    ReportAuditOpenSecureChannelEvent?.Invoke(
                        this,
                        request,
                        ClientCertificate,
                        null);
                }

                return false;
            }
            catch (Exception e)
            {
                // report the audit event for open secure channel
                ReportAuditOpenSecureChannelEvent?.Invoke(this, request!, clientCertificate ?? ClientCertificate, e);

                if (State is not TcpChannelState.Closed and not TcpChannelState.Closing)
                {
                    SendServiceFault(
                        requestId,
                        State == TcpChannelState.Open,
                        ServiceResult.Create(
                            e,
                            StatusCodes.BadTcpInternalError,
                            "Unexpected error processing OpenSecureChannel request."),
                        request?.RequestHeader?.RequestHandle ?? ReadRequestHandle(chunksToProcess));
                }

                CompleteReverseHello(e);
                return false;
            }
            finally
            {
                clientCertificate?.Dispose();
                token?.Dispose();
                if (bodyOwned)
                {
                    ReturnDecryptedBuffer(messageBody);
                }
                chunksToProcess?.Release(BufferManager, "ProcessOpenSecureChannelRequest");
            }
        }

        /// <summary>
        /// Returns the certificate validation error that may be reported to the client of a
        /// failed OpenSecureChannel request (see <see cref="CertificateErrorReporting"/>).
        /// Every other failure is reported as Bad_SecurityChecksFailed.
        /// </summary>
        /// <param name="e">The exception that failed the request.</param>
        /// <param name="reportable">The exception carrying the code to report.</param>
        /// <returns><c>false</c> when Bad_SecurityChecksFailed must be reported.</returns>
        internal static bool TryGetReportableCertificateError(
            Exception e,
            [NotNullWhen(true)] out ServiceResultException? reportable)
        {
            // the certificate validation failure is thrown directly or as the inner exception.
            if ((e as ServiceResultException ?? e.InnerException as ServiceResultException)
                    is ServiceResultException error &&
                CertificateErrorReporting.IsReportedToClient(
                    CertificateErrorReporting.GetClientStatusCode(error.Result)))
            {
                reportable = error;
                return true;
            }

            reportable = null;
            return false;
        }

        /// <inheritdoc/>
        protected override void NotifyMonitors(ServiceResult status, bool closed)
        {
            try
            {
                StatusChanged?.Invoke(this, status, closed);
            }
            catch (Exception e)
            {
                m_logger.TcpServerLog6(e);
            }
        }

        /// <inheritdoc/>
        protected override void CompleteReverseHello(Exception e)
        {
            ReverseConnectAsyncResult? ar = m_pendingReverseHello;
            if (ar != null &&
                ar == Interlocked.CompareExchange(ref m_pendingReverseHello, null, ar))
            {
                // a reverse hello that already timed out keeps its timeout outcome.
                ar.TryComplete(e);
            }
        }

        /// <summary>
        /// Sends a fault response secured with the asymmetric keys.
        /// </summary>
        protected void SendServiceFault(uint requestId, bool renew, ServiceResult fault)
        {
            SendServiceFault(requestId, renew, fault, requestHandle: 0);
        }

        /// <summary>
        /// Sends a fault response secured with the asymmetric keys.
        /// </summary>
        /// <param name="requestId">The request id of the failed request.</param>
        /// <param name="renew">Whether the fault answers a renew request.</param>
        /// <param name="fault">The fault to report.</param>
        /// <param name="requestHandle">The RequestHandle of the failed request, echoed in
        /// the ResponseHeader as OPC 10000-4 §7.33 recommends; 0 if it is unknown.</param>
        protected void SendServiceFault(
            uint requestId,
            bool renew,
            ServiceResult fault,
            uint requestHandle)
        {
            m_logger.TcpServerLog7(ChannelId, requestId, fault.StatusCode);

            BufferCollection? chunksToSend = null;

            try
            {
                // construct fault.
                var response = new ServiceFault();

                response.ResponseHeader.ServiceResult = fault.Code;
                response.ResponseHeader.RequestHandle = requestHandle;
                response.ResponseHeader.Timestamp = DateTime.UtcNow;

                var stringTable = new StringTable();

                response.ResponseHeader.ServiceDiagnostics = new DiagnosticInfo(
                    fault,
                    DiagnosticsMasks.NoInnerStatus,
                    true,
                    stringTable,
                    m_logger);

                response.ResponseHeader.StringTable = stringTable.ToArray();

                // serialize fault.
                byte[] buffer = BinaryEncoder.EncodeMessage(response, Quotas.MessageContext);

                // secure message.
                // The fault path is exceptional and is reached from synchronous call
                // sites, including the public Reconnect override. Signing here with a
                // key served over a network still occupies a thread; that is recorded
                // as a residual limitation rather than cascading async through eight
                // fault call sites.
                // Numbered and queued under SendOrder, ahead of the responses the
                // writer has not numbered yet.
                using (SendOrder.Enter())
                {
                    TraceOpenSecureChannelRenew(renew);
                    chunksToSend = WriteAsymmetricMessage(
                        TcpMessageType.Open,
                        requestId,
                        ServerCertificate,
                        senderCertificateChain: null,
                        ClientCertificate,
                        new ArraySegment<byte>(buffer, 0, buffer.Length),
                        !renew ? m_oscRequestSignature : null,
                        out _);

                    // write the message to the server.
                    BeginWriteMessage(chunksToSend, null);
                    chunksToSend = null;
                }
            }
            catch (Exception e)
            {
                chunksToSend?.Release(BufferManager, "SendServiceFault");

                m_logger.TcpServerLog8(e, ChannelId, requestId, fault.StatusCode);

                ForceChannelFaultCore(
                    ServiceResult.Create(
                        e,
                        StatusCodes.BadTcpInternalError,
                        "Unexpected error sending a service fault."));
            }
        }

        /// <summary>
        /// Sends an OpenSecureChannel response.
        /// </summary>
        /// <param name="requestId">The request identifier.</param>
        /// <param name="token">The security token to return in the response.</param>
        /// <param name="request">The OpenSecureChannel request being answered.</param>
        /// <param name="renew">
        /// <c>true</c> when answering a token renewal request. Renewal keeps the same channel, but issues a new
        /// security token (new token id and server nonce), <c>false</c> for the initial open.
        /// </param>
        /// <remarks>
        /// Used by the synchronous reconnect handoff, which is reached through a
        /// public override that cannot become asynchronous without breaking the
        /// contract, and which holds <see cref="UaSCUaBinaryChannel.SendOrder"/>
        /// while it calls this. Signing here with a key served over a network still
        /// occupies a thread; the open path proper uses
        /// <see cref="SendOpenSecureChannelResponseAsync"/> and does not.
        /// </remarks>
        private void SendOpenSecureChannelResponse(
            uint requestId,
            ChannelToken token,
            OpenSecureChannelRequest request,
            bool renew)
        {
            m_logger.TcpServerLog9(ChannelId);

            var response = new OpenSecureChannelResponse();

            response.ResponseHeader.RequestHandle = request.RequestHeader.RequestHandle;
            response.ResponseHeader.Timestamp = DateTime.UtcNow;

            response.SecurityToken.ChannelId = token.ChannelId;
            response.SecurityToken.TokenId = token.TokenId;
            response.SecurityToken.CreatedAt = token.CreatedAt;
            response.SecurityToken.RevisedLifetime = (uint)token.Lifetime;
            response.ServerNonce = token.ServerNonce.ToByteString();

            byte[] buffer = BinaryEncoder.EncodeMessage(response, Quotas.MessageContext);

            // numbered and queued under SendOrder, which the caller holds; see
            // SendOpenSecureChannelResponseAsync.
            TraceOpenSecureChannelRenew(renew);
            BufferCollection chunksToSend = WriteAsymmetricMessage(
                TcpMessageType.Open,
                requestId,
                ServerCertificate,
                ServerCertificateChain,
                ClientCertificate,
                new ArraySegment<byte>(buffer, 0, buffer.Length),
                !renew ? m_oscRequestSignature : null,
                out byte[] signature);

            if (!renew)
            {
                ChannelThumbprint = signature;
            }

            SendOpenSecureChannelChunks(chunksToSend);
        }

        /// <summary>
        /// Sends an OpenSecureChannel response, without occupying the calling
        /// thread while the response is signed.
        /// </summary>
        /// <param name="requestId">The request being answered.</param>
        /// <param name="token">The issued or renewed token.</param>
        /// <param name="request">The request being answered.</param>
        /// <param name="renew">Whether the token was renewed.</param>
        /// <param name="ct">Cancels the operation.</param>
        private async ValueTask SendOpenSecureChannelResponseAsync(
            uint requestId,
            ChannelToken token,
            OpenSecureChannelRequest request,
            bool renew,
            CancellationToken ct)
        {
            m_logger.TcpServerLog9(ChannelId);

            var response = new OpenSecureChannelResponse();

            response.ResponseHeader.RequestHandle = request.RequestHeader.RequestHandle;
            response.ResponseHeader.Timestamp = DateTime.UtcNow;

            response.SecurityToken.ChannelId = token.ChannelId;
            response.SecurityToken.TokenId = token.TokenId;
            response.SecurityToken.CreatedAt = token.CreatedAt;
            response.SecurityToken.RevisedLifetime = (uint)token.Lifetime;
            response.ServerNonce = token.ServerNonce.ToByteString();

            byte[] buffer = BinaryEncoder.EncodeMessage(response, Quotas.MessageContext);

            // A renewal is answered while responses are in flight. The response takes
            // its sequence number here, so it is numbered and queued under SendOrder:
            // the writer sends it ahead of the responses it has not numbered yet. The
            // writer waits while the response is signed, as responses waited for the
            // gate before.
            using (await SendOrder.EnterAsync(ct).ConfigureAwait(false))
            {
                TraceOpenSecureChannelRenew(renew);
                AsymmetricWriteResult written = await WriteAsymmetricMessageAsync(
                    TcpMessageType.Open,
                    requestId,
                    ServerCertificate,
                    ServerCertificateChain,
                    ClientCertificate,
                    new ArraySegment<byte>(buffer, 0, buffer.Length),
                    !renew ? m_oscRequestSignature : null,
                    ct).ConfigureAwait(false);

                if (!renew)
                {
                    ChannelThumbprint = written.Signature;
                }

                SendOpenSecureChannelChunks(written.Chunks);
            }
        }

        /// <summary>
        /// Writes the chunks of an OpenSecureChannel response to the client.
        /// </summary>
        private void SendOpenSecureChannelChunks(BufferCollection chunksToSend)
        {
            // write the response to the client.
            BufferCollection? chunksToRelease = chunksToSend;
            try
            {
                BeginWriteMessage(chunksToSend, null);
                chunksToRelease = null;
            }
            finally
            {
                chunksToRelease?.Release(BufferManager, "SendOpenSecureChannelResponse");
            }
        }

        /// <summary>
        /// Processes an CloseSecureChannel request message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool ProcessCloseSecureChannelRequest(
            uint messageType,
            ArraySegment<byte> messageChunk)
        {
            // Communication is active on the channel
            UpdateLastActiveTime();

            // validate security on the message.
            ChannelToken? token = null;
            uint requestId = 0;
            uint sequenceNumber = 0;

            ArraySegment<byte> messageBody;

            try
            {
                messageBody = ReadSymmetricMessage(
                    messageChunk,
                    true,
                    out token,
                    out requestId,
                    out sequenceNumber);

                // check for replay attacks.
                if (!VerifySequenceNumber(sequenceNumber, "ProcessCloseSecureChannelRequest"))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSequenceNumberInvalid,
                        "Could not verify security on CloseSecureChannel request.");
                }
            }
            catch (Exception e)
            {
                // report the audit event for close secure channel
                ReportAuditCloseSecureChannelEvent?.Invoke(this, e);

                ForceChannelFaultCore(
                    e,
                    StatusCodes.BadSecurityChecksFailed,
                    "Could not verify security on CloseSecureChannel request.");
                return false;
            }

            BufferCollection? chunksToProcess = null;

            try
            {
                // get the chunks to process (the message is a single final chunk).
                chunksToProcess = GetSavedChunks(requestId, messageBody, true, gateHeld: true);

                using var closeRequestStream = new ArraySegmentStream(chunksToProcess);
                CloseSecureChannelRequest request =
                    BinaryDecoder.DecodeMessage<CloseSecureChannelRequest>(
                        closeRequestStream,
                        Quotas.MessageContext) ??
                    throw ServiceResultException.Create(
                        StatusCodes.BadStructureMissing,
                        "Could not parse CloseSecureChannel request body.");

                // send the response.
                // SendCloseSecureChannelResponse(requestId, token, request);

                // report the audit event for close secure channel
                ReportAuditCloseSecureChannelEvent?.Invoke(this, null!);
            }
            catch (Exception e)
            {
                // report the audit event for close secure channel
                ReportAuditCloseSecureChannelEvent?.Invoke(this, e);

                m_logger.TcpServerLog10(e);
            }
            finally
            {
                chunksToProcess?.Release(BufferManager, "ProcessCloseSecureChannelRequest");

                m_logger.TcpServerLog11(
                    ChannelName,
                    CurrentToken?.ChannelId,
                    CurrentToken?.TokenId,
                    Transport?.RemoteEndpoint);

                // close the channel.
                ChannelClosed();
            }

            // return false would double free the buffer
            return true;
        }

        /// <summary>
        /// A decoded request waiting to be handed to the server once the channel
        /// gate has been released.
        /// </summary>
        /// <param name="RequestId">The request identifier.</param>
        /// <param name="Request">The decoded request.</param>
        /// <param name="Chunks">
        /// The buffers used during decoding, retained until the request callback returns.
        /// Stream decoding copies the request's strings and byte strings; an asynchronous
        /// callback may continue after these buffers are released.
        /// </param>
        private readonly record struct PendingRequestDispatch(
            uint RequestId,
            IServiceRequest Request,
            BufferCollection? Chunks);

        /// <summary>
        /// Processes a request message.
        /// </summary>
        /// <param name="messageType">The UA TCP message type.</param>
        /// <param name="messageChunk">The chunk to process.</param>
        /// <param name="pending">
        /// Set to the request to hand to the server once the caller has left the
        /// gate, or <see langword="null"/> when there is nothing to dispatch.
        /// </param>
        /// <returns>True if the implementor takes ownership of the buffer.</returns>
        /// <exception cref="ServiceResultException"></exception>
        private bool ProcessRequestMessage(
            uint messageType,
            ArraySegment<byte> messageChunk,
            out PendingRequestDispatch? pending)
        {
            pending = null;

            // Communication is active on the channel
            UpdateLastActiveTime();

            // validate the channel state.
            if (State != TcpChannelState.Open)
            {
                ForceChannelFaultCore(
                    StatusCodes.BadTcpMessageTypeInvalid,
                    "Client sent an unexpected request message.");
                return false;
            }

            ArraySegment<byte> messageBody;

            // validate security on the message.
            ChannelToken token;

            uint requestId;
            try
            {
                messageBody = ReadSymmetricMessage(
                    messageChunk,
                    true,
                    out token,
                    out requestId,
                    out uint sequenceNumber);

                // check for replay attacks.
                if (!VerifySequenceNumber(sequenceNumber, "ProcessRequestMessage"))
                {
                    throw new ServiceResultException(StatusCodes.BadSequenceNumberInvalid);
                }

                if (token == CurrentToken && PreviousToken != null && !PreviousToken.IsExpired(TimeProvider))
                {
                    m_logger.TcpServerLog12(
                        PreviousToken.ChannelId,
                        CurrentToken.TokenId,
                        PreviousToken.TokenId);
                    PreviousToken.Lifetime = 0;
                }
            }
            catch (Exception e)
            {
                ForceChannelFaultCore(
                    e,
                    StatusCodes.BadSecurityChecksFailed,
                    "Could not verify security on incoming request.");
                return false;
            }

            // A full write queue no longer faults the channel: the receive loop stops
            // reading until responses drain (see AppliesReceiveBackpressure). Requests
            // already read when the queue filled are bounded by the request queue limits.

            BufferCollection? chunksToProcess = null;

            try
            {
                // check for an abort.
                if (TcpMessageType.IsAbort(messageType))
                {
                    m_logger.TcpServerLog15(ChannelId, requestId);
                    chunksToProcess = TakeSavedChunks();
                    chunksToProcess.Add(messageBody);
                    return true;
                }

                // check if it is necessary to wait for more chunks.
                if (!TcpMessageType.IsFinal(messageType))
                {
                    // Validate the type is allowed with a discovery channel, and
                    // do it before the chunk is handed over. SaveIntermediateChunk
                    // takes ownership and can return the buffer to the pool at
                    // once - a request id of zero is never queued - so reading the
                    // body afterwards could read an array another caller has
                    // already rented.
                    //
                    // Not gated on the saved size: a first chunk with an empty body
                    // would then skip the check entirely and let a non discovery
                    // request buffer until the size limit. Gated on the request id
                    // rather than on any saved message: a chunk with a new request
                    // id abandons the saved message and starts another one, whose
                    // first chunk must be validated as well.
                    if (DiscoveryOnly &&
                        !HasPartialMessageFor(requestId) &&
                        !ValidateDiscoveryServiceCall(
                            token,
                            requestId,
                            messageBody,
                            out chunksToProcess))
                    {
                        ChannelClosed();
                        return true;
                    }

                    SaveIntermediateChunk(requestId, messageBody, true, gateHeld: true);

                    if (DiscoveryOnly &&
                        GetSavedChunksTotalSize() > TcpMessageLimits.DefaultDiscoveryMaxMessageSize)
                    {
                        // messageBody was saved by the call above; take the
                        // collection rather than offering the chunk again.
                        chunksToProcess = TakeSavedChunks();
                        SendServiceFault(
                            token,
                            requestId,
                            ServiceResult.Create(
                                StatusCodes.BadSecurityPolicyRejected,
                                "Discovery Channel message size exceeded."),
                            ReadRequestHandle(chunksToProcess));
                        ChannelClosed();
                    }

                    return true;
                }

                // trace logger:
                //      "ChannelId {Id}: ProcessRequestMessage RequestId {RequestId}",
                //      ChannelId,
                //      requestId);

                if (DiscoveryOnly &&
                    GetSavedChunksTotalSize() == 0 &&
                    !ValidateDiscoveryServiceCall(
                        token,
                        requestId,
                        messageBody,
                        out chunksToProcess))
                {
                    return true;
                }

                // get the chunks to process.
                chunksToProcess = GetSavedChunks(requestId, messageBody, true, gateHeld: true);
                if (State == TcpChannelState.Closed)
                {
                    return true;
                }

                // decode the request.
                IServiceRequest request = DecodeRequest(chunksToProcess);
                if (request == null)
                {
                    SendServiceFault(
                        token,
                        requestId,
                        ServiceResult.Create(
                            StatusCodes.BadStructureMissing,
                            "Could not parse request body."),
                        ReadRequestHandle(chunksToProcess));
                    return true;
                }

                // ensure that only discovery requests come through unsecured.
                if (DiscoveryOnly &&
                    request is not (GetEndpointsRequest or GetEndpoints2Request or
                        FindServersRequest or FindServersOnNetworkRequest))
                {
                    SendServiceFault(
                        token,
                        requestId,
                        ServiceResult.Create(
                            StatusCodes.BadSecurityPolicyRejected,
                            "Channel can only be used for discovery."),
                        request.RequestHeader?.RequestHandle ?? 0);
                    return true;
                }

                // Hand the request to the server, but not while the gate is
                // held. The handler is application code and its continuation may
                // call SendResponse straight back on this stack, which takes the
                // gate; more importantly, holding the channel's lock across
                // arbitrary request processing serialises the whole channel on
                // it. The caller dispatches this once it has left the gate.
                //
                // Transfer chunk cleanup to dispatch. Stream decoding has copied
                // the request values, so they do not borrow these pooled arrays.
                pending = new PendingRequestDispatch(requestId, request, chunksToProcess);
                chunksToProcess = null;

                return true;
            }
            catch (Exception e)
            {
                m_logger.TcpServerLog16(e);

                // A request the decoder rejected (for example a string above
                // MaxStringLength) still starts with a readable RequestHeader.
                SendServiceFault(
                    token,
                    requestId,
                    ServiceResult.Create(
                        e,
                        StatusCodes.BadTcpInternalError,
                        "Unexpected error processing request."),
                    ReadRequestHandle(chunksToProcess));
                return true;
            }
            finally
            {
                chunksToProcess?.Release(BufferManager, "ProcessRequestMessage");
            }
        }

        /// <summary>
        /// Decodes the request in the chunks of a message.
        /// </summary>
        /// <remarks>
        /// The request is decoded from the chunks with the decoder of the thread,
        /// across the chunk boundaries, without gathering the chunks or a stream
        /// over them. The decoder copies the values it reads, so the request does
        /// not borrow the pooled buffers.
        /// </remarks>
        private IServiceRequest DecodeRequest(BufferCollection chunks)
        {
            return DecodeMessage<IServiceRequest>(chunks, Quotas.MessageContext);
        }

        /// <summary>
        /// Reads the RequestHandle of a request message that could not be
        /// processed, for the ServiceFault that reports it.
        /// </summary>
        /// <param name="chunks">The chunks of the request message, if assembled.</param>
        /// <returns>The RequestHandle, or 0 if it cannot be read.</returns>
        private uint ReadRequestHandle(BufferCollection? chunks)
        {
            if (chunks == null)
            {
                return 0;
            }

            using var stream = new ArraySegmentStream(chunks);
            return RequestHandleReader.FromBinary(stream);
        }

        /// <summary>
        /// Sends the response for the specified request.
        /// </summary>
        /// <returns><c>true</c> if the response was retained for delivery after reconnect.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="response"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public bool SendResponse(uint requestId, IServiceResponse response)
        {
            if (response == null)
            {
                throw new ArgumentNullException(nameof(response));
            }

            if (TrySendResponseWithoutGate(requestId, response, out ServiceResultException? encodeError))
            {
                return false;
            }

            using (Gate.Enter())
            {
                return SendResponseCore(requestId, response, encodeError);
            }
        }

        /// <summary>
        /// Sends the response for the specified request, waiting for the channel gate
        /// without blocking the calling thread.
        /// </summary>
        /// <remarks>
        /// Used by the request dispatch path, which runs on thread-pool workers. An open
        /// channel takes no lock for a response: it is encoded on the caller's thread and
        /// queued for the writer, which numbers and secures it (see
        /// <see cref="UaSCUaBinaryChannel.SendOrder"/>). Only a channel that is not open, or
        /// whose renewed token is due for activation, waits for the gate.
        /// </remarks>
        /// <returns><c>true</c> if the response was retained for delivery after reconnect.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="response"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask<bool> SendResponseAsync(uint requestId, IServiceResponse response)
        {
            if (response == null)
            {
                throw new ArgumentNullException(nameof(response));
            }

            if (TrySendResponseWithoutGate(requestId, response, out ServiceResultException? encodeError))
            {
                return false;
            }

            using (await Gate.EnterAsync().ConfigureAwait(false))
            {
                return SendResponseCore(requestId, response, encodeError);
            }
        }

        /// <summary>
        /// Encodes and queues a response without the channel gate, when the channel
        /// is open and no token change is due.
        /// </summary>
        /// <param name="requestId">The request being answered.</param>
        /// <param name="response">The response.</param>
        /// <param name="encodeError">The failure of an encode that cannot succeed under
        /// the gate either, such as a response past its size limit: the gate path sends
        /// the fault without encoding the response again.</param>
        /// <returns><see langword="false"/> when the caller must send the response
        /// under the gate instead: the channel is not open, a renewed token is due
        /// for activation, the transport is gone, or the response cannot be encoded
        /// (the gate path sends the fault). Nothing was sent then.</returns>
        /// <remarks>
        /// The state is read without the gate, so the channel can fault or close
        /// right after the check. The response then goes to the transport the
        /// channel had, and is lost with it, like a response whose write was queued
        /// just before the channel faulted always was.
        /// </remarks>
        private bool TrySendResponseWithoutGate(
            uint requestId,
            IServiceResponse response,
            out ServiceResultException? encodeError)
        {
            encodeError = null;
            if (State != TcpChannelState.Open ||
                IsRenewedTokenActivationDue ||
                Transport == null)
            {
                return false;
            }

            EncodedSymmetricMessage encoded;
            try
            {
                // note that the server does nothing if the message limits are exceeded.
                encoded = EncodeSymmetricMessage(
                    TcpMessageType.Message,
                    requestId,
                    response,
                    false,
                    out _);
            }
            catch (ServiceResultException e)
            {
                // the gate path reports the failure.
                encodeError = e;
                return false;
            }
            catch (Exception)
            {
                // the gate path encodes again and reports the failure.
                return false;
            }

            if (!BeginWriteSymmetricMessage(encoded, null))
            {
                encoded.Chunks.Release(BufferManager, "SendResponse");
                return false;
            }

            m_eventLogger.CoreSendResponse((int)ChannelId, (int)requestId);
            TrackSessions(response);
            return true;
        }

        /// <summary>
        /// Counts the sessions activated and closed on the channel, when no session
        /// binding provider does.
        /// </summary>
        private void TrackSessions(IServiceResponse response)
        {
            if (Quotas.SessionBindingProvider == null &&
                response is ActivateSessionResponse activateSessionResponse &&
                StatusCode.IsGood(activateSessionResponse.ResponseHeader.ServiceResult))
            {
                AddSession();
            }
            else if (Quotas.SessionBindingProvider == null &&
                response is CloseSessionResponse closeSessionResponse &&
                StatusCode.IsGood(closeSessionResponse.ResponseHeader.ServiceResult))
            {
                RemoveSession();
            }
        }

        /// <summary>
        /// Encodes and queues a response while the caller holds the channel gate.
        /// </summary>
        private bool SendResponseCore(
            uint requestId,
            IServiceResponse response,
            ServiceResultException? encodeError = null)
        {
            {
                // must queue the response if the channel is in the faulted state.
                if (State == TcpChannelState.Faulted)
                {
                    m_queuedResponses[requestId] = response;
                    return true;
                }

                // if the channel is closed no response can be sent, throw exception to end processing in this specific channel.
                if (State == TcpChannelState.Closed)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecureChannelClosed,
                        "Cannot send response over a closed channel.");
                }

                m_eventLogger.CoreSendResponse((int)ChannelId, (int)requestId);

                // a response sent long after its request (Publish) must not be secured
                // with a token that has expired while the client sent nothing.
                ActivateRenewedTokenIfDue();

                EncodedSymmetricMessage encoded;
                try
                {
                    if (encodeError != null)
                    {
                        throw encodeError;
                    }

                    // note that the server does nothing if the message limits are exceeded.
                    encoded = EncodeSymmetricMessage(
                        TcpMessageType.Message,
                        requestId,
                        response,
                        false,
                        out _);
                }
                catch (Exception e)
                {
                    SendServiceFault(
                        CurrentToken!,
                        requestId,
                        ServiceResult.Create(
                            e,
                            StatusCodes.BadEncodingError,
                            "Could not encode outgoing message."),
                        response.ResponseHeader?.RequestHandle ?? 0);

                    return false;
                }

                // queued for the writer, which secures it with the token current then.
                if (!BeginWriteSymmetricMessage(encoded, null))
                {
                    encoded.Chunks.Release(BufferManager, "SendResponse");

                    m_queuedResponses[requestId] = response;
                    return true;
                }

                TrackSessions(response);
                return false;
            }
        }

        /// <summary>
        /// Reset the sorted dictionary of queued responses after reconnect.
        /// </summary>
        private void ResetQueuedResponses(Action<object?> action)
        {
            SortedDictionary<uint, IServiceResponse> queued = m_queuedResponses;
            BackgroundWork.Run(
                nameof(ResetQueuedResponses),
                _ =>
                {
                    action(queued);
                    return default;
                });
            m_queuedResponses = [];
        }

        /// <summary>
        /// Closes the channel in case the message limits have been exceeded
        /// </summary>
        /// <remarks>
        /// <c>ChannelClosed</c> takes no lock, so it is correct from either
        /// context.
        /// </remarks>
        protected override void DoMessageLimitsExceeded(bool gateHeld)
        {
            base.DoMessageLimitsExceeded(gateHeld);
            ChannelClosed();
        }

        /// <inheritdoc/>
        private protected override void ReportChunkReassemblyBudgetExceeded()
        {
            try
            {
                if (Transport != null)
                {
                    SendErrorMessage(ServiceResult.Create(
                        StatusCodes.BadTcpNotEnoughResources,
                        "The server cannot retain more chunks of incomplete messages."));
                }
            }
            catch (Exception e)
            {
                // Reporting is best effort; the caller must still close the channel
                // and must not return a chunk whose ownership has already transferred.
                m_logger.TcpServerReassemblyErrorNotSent(e, ChannelId);
            }
        }

        /// <summary>
        /// Validate the type of message before it is decoded.
        /// </summary>
        /// <param name="token">The token the fault is sent under.</param>
        /// <param name="requestId">The request the body belongs to.</param>
        /// <param name="messageBody">
        /// The decrypted body of the chunk. It must not have been handed to the
        /// partial message yet: it is read here, and on rejection this takes it
        /// over so its buffer goes back to the pool with the rest.
        /// </param>
        /// <param name="chunksToProcess">
        /// The chunks the caller must release when the call is rejected.
        /// </param>
        private bool ValidateDiscoveryServiceCall(
            ChannelToken token,
            uint requestId,
            ArraySegment<byte> messageBody,
            out BufferCollection chunksToProcess)
        {
            chunksToProcess = null!;

            // read the type of the message before more chunks are processed, and
            // finish reading before the body can change hands below.
            NodeId typeId;
            try
            {
                using var decoder = new BinaryDecoder(messageBody, Quotas.MessageContext);
                typeId = decoder.ReadNodeId(null);
            }
            catch
            {
                // ProcessRequestMessage reports ownership even when decoding fails.
                ReturnBuffer(messageBody, nameof(ValidateDiscoveryServiceCall));
                throw;
            }

            if (typeId != ObjectIds.GetEndpointsRequest_Encoding_DefaultBinary &&
                typeId != ObjectIds.GetEndpoints2Request_Encoding_DefaultBinary &&
                typeId != ObjectIds.FindServersRequest_Encoding_DefaultBinary &&
                typeId != ObjectIds.FindServersOnNetworkRequest_Encoding_DefaultBinary)
            {
                // The body is only the first chunk, but a RequestHeader starts
                // every request; read it before the body changes hands.
                uint requestHandle = RequestHandleReader.FromBinary(messageBody);
                chunksToProcess = GetSavedChunks(requestId, messageBody, true, gateHeld: true);
                if (State == TcpChannelState.Closed)
                {
                    return false;
                }
                SendServiceFault(
                    token,
                    requestId,
                    ServiceResult.Create(
                        StatusCodes.BadSecurityPolicyRejected,
                        "Channel can only be used for discovery."),
                    requestHandle);
                return false;
            }
            return true;
        }

        private readonly ILogger m_logger;
        private readonly ILogger m_eventLogger;
        private SortedDictionary<uint, IServiceResponse> m_queuedResponses;
        private ReverseConnectAsyncResult? m_pendingReverseHello;
        private byte[]? m_oscRequestSignature;
        private int m_disposed;

        private static readonly string s_implementationString =
            ".NET Standard ServerChannel UA-TCP " + Utils.GetAssemblyBuildNumber();
    }

    /// <summary>
    /// Source-generated log messages for TcpServerChannel.
    /// </summary>
    internal static partial class TcpServerChannelLog
    {
#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 0, Level = LogLevel.Information,
            Message = "{Channel} TRANSPORT RECONNECTED: {RemoteEndpoint}, ChannelId={ChannelId}")]
        public static partial void TcpServerLog0(
            this ILogger logger,
            string channel,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint,
            uint channelId);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 1, Level = LogLevel.Debug,
            Message = "ChannelId {Id}: ProcessHelloMessage")]
        public static partial void TcpServerLog1(this ILogger logger, uint id);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 2, Level = LogLevel.Debug,
            Message = "ChannelId {Id}: ProcessOpenSecureChannelRequest")]
        public static partial void TcpServerLog2(this ILogger logger, uint id);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 3, Level = LogLevel.Debug,
            Message = "ChannelId {Id}: ProcessCloseSecureChannelRequest")]
        public static partial void TcpServerLog3(this ILogger logger, uint id);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 4, Level = LogLevel.Error,
            Message = "Unexpected error re-sending request (ID={Id}).")]
        public static partial void TcpServerLog4(
            this ILogger logger,
            Exception? exception,
            uint id);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 5, Level = LogLevel.Information,
            Message = "{Channel} ReconnectToExistingChannel Transport={RemoteEndpoint}, " +
                "ChannelId={ChannelId}, TokenId={TokenId}")]
        public static partial void TcpServerLog5(
            this ILogger logger,
            string channel,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint,
            uint channelId,
            uint tokenId);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 6, Level = LogLevel.Error,
            Message = "Error raising StatusChanged event.")]
        public static partial void TcpServerLog6(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 7, Level = LogLevel.Debug,
            Message = "ChannelId {Id}: Request {RequestId}: SendServiceFault={ServiceFault}")]
        public static partial void TcpServerLog7(
            this ILogger logger,
            uint id,
            uint requestId,
            StatusCode serviceFault);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 8, Level = LogLevel.Error,
            Message = "ChannelId {Id}: Request {RequestId}: SendServiceFault={ServiceFault}: Unexpected error.")]
        public static partial void TcpServerLog8(
            this ILogger logger,
            Exception? exception,
            uint id,
            uint requestId,
            StatusCode serviceFault);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 9, Level = LogLevel.Debug,
            Message = "ChannelId {Id}: SendOpenSecureChannelResponse()")]
        public static partial void TcpServerLog9(this ILogger logger, uint id);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 10, Level = LogLevel.Error,
            Message = "Unexpected error processing CloseSecureChannel request.")]
        public static partial void TcpServerLog10(
            this ILogger logger,
            Exception? exception);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 11, Level = LogLevel.Information,
            Message = "{Channel} ProcessCloseSecureChannelRequest success, ChannelId={ChannelId}, " +
                "TokenId={TokenId}, Transport={RemoteEndpoint}")]
        public static partial void TcpServerLog11(
            this ILogger logger,
            string channel,
            uint? channelId,
            uint? tokenId,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 12, Level = LogLevel.Information,
            Message = "ChannelId {Id}: Server Current Token #{CurrentToken}, Revoked Token #{PreviousToken}.")]
        public static partial void TcpServerLog12(
            this ILogger logger,
            uint id,
            uint currentToken,
            uint previousToken);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 15, Level = LogLevel.Warning,
            Message = "ChannelId {Id}: ProcessRequestMessage RequestId {RequestId} was aborted.")]
        public static partial void TcpServerLog15(
            this ILogger logger,
            uint id,
            uint requestId);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 16, Level = LogLevel.Error,
            Message = "Unexpected error processing request.")]
        public static partial void TcpServerLog16(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 17, Level = LogLevel.Error,
            Message = "Could not verify security on OpenSecureChannel request.")]
        public static partial void TcpServerLog17(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 18, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: reconnect handoff failed; closing the unadopted connection.")]
        public static partial void TcpServerReconnectFailed(
            this ILogger logger,
            Exception exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.TcpServerChannel + 19, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: Could not report exhausted reassembly capacity; closing the channel.")]
        public static partial void TcpServerReassemblyErrorNotSent(
            this ILogger logger,
            Exception exception,
            uint channelId);

        [LoggerMessage(
            EventId = CoreEventIds.CoreSendResponse,
            EventName = "SendResponse",
            Level = LogLevel.Trace,
            Message = "ChannelId {ChannelId}: SendResponse {RequestId}")]
        public static partial void CoreSendResponse(
            this ILogger logger,
            int channelId,
            int requestId);
    }
}
