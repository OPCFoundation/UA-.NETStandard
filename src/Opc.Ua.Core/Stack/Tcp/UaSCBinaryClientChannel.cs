// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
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
    /// Manages the client side of a UA TCP channel.
    /// </summary>
    public class UaSCUaBinaryClientChannel : UaSCUaBinaryChannel
    {
        /// <summary>
        /// Creates a channel for a client.
        /// </summary>
        public UaSCUaBinaryClientChannel(
            string contextId,
            BufferManager bufferManager,
            IUaSCByteTransportFactory transportFactory,
            ChannelQuotas quotas,
            Certificate? clientCertificate,
            CertificateCollection? clientCertificateChain,
            Certificate? serverCertificate,
            EndpointDescription? endpoint,
            ITelemetryContext telemetry)
            : this(
                contextId,
                bufferManager,
                transportFactory,
                quotas,
                clientCertificate,
                clientCertificateChain,
                serverCertificate,
                endpoint,
                telemetry,
                null)
        {
        }

        /// <summary>
        /// Creates a channel for a client using the supplied
        /// <see cref="TimeProvider"/> for handshake / token timing.
        /// </summary>
        public UaSCUaBinaryClientChannel(
            string contextId,
            BufferManager bufferManager,
            IUaSCByteTransportFactory transportFactory,
            ChannelQuotas quotas,
            Certificate? clientCertificate,
            CertificateCollection? clientCertificateChain,
            Certificate? serverCertificate,
            EndpointDescription? endpoint,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider)
            : base(
                contextId,
                bufferManager,
                quotas,
                serverCertificate,
                endpoint is not null ? [.. new EndpointDescription[] { endpoint }] : null,
                endpoint is not null ? endpoint.SecurityMode : MessageSecurityMode.None,
                endpoint is not null ? endpoint.SecurityPolicyUri : SecurityPolicies.None,
                telemetry,
                timeProvider)
        {
            m_telemetry = telemetry;
            m_logger = m_telemetry.CreateLogger<UaSCUaBinaryClientChannel>();

            if (endpoint?.EndpointUrl == null)
            {
                throw new ArgumentException("Endpoint not specified.", nameof(endpoint));
            }

            if (endpoint.SecurityMode != MessageSecurityMode.None)
            {
                if (clientCertificate == null)
                {
                    throw new ArgumentNullException(nameof(clientCertificate));
                }

                int maxCertificateSize = TcpMessageLimits.GetMaxCertificateSize(clientCertificate);
                if (clientCertificate.RawData.Length > maxCertificateSize)
                {
                    throw new ArgumentException(
                        Utils.Format(
                            "The DER encoded certificate may not be more than {0} bytes.",
                            maxCertificateSize
                        ),
                        nameof(clientCertificate));
                }

                ClientCertificate = clientCertificate;
                ClientCertificateChain = clientCertificateChain;

                // the server must answer with the policy the client asked for;
                // never fall back to an unsecured channel.
                RequireConfiguredSecurityPolicy();
            }
            else
            {
                // An unsecured channel does not use a client certificate. The
                // caller (see UaSCUaBinaryTransportChannel.CreateChannel) hands
                // us owning references, so release them here instead of leaking
                // them - Dispose only frees ClientCertificate/Chain when they
                // were stored above.
                clientCertificate?.Dispose();
                clientCertificateChain?.Dispose();
            }

            m_requests = new ConcurrentDictionary<uint, WriteOperation>();
            m_startHandshake = new TimerCallback(OnScheduledHandshakeAsync);
            m_handshakeComplete = new AsyncCallback(OnHandshakeComplete);
            m_transportFactory = transportFactory;
            m_transportReceiveBufferSize = ReceiveBufferSize;

            // a post-quantum SecurityPolicy needs a connection negotiated with
            // Hello2, which has its own chunk size for the OpenSecureChannel
            // messages: at least the MinimumChunkSize of the policy, whatever
            // the buffer size for the other messages is.
            m_useHello2 = SecurityPolicy?.IsPqc == true;
            m_maxDataChunkSize = ReceiveBufferSize;
            if (m_useHello2)
            {
                m_minConnectionChunkSize = Math.Min(
                    SecurityPolicy!.MinimumChunkSize,
                    TcpMessageLimits.MaxBufferSize);
                m_maxConnectionChunkSize = Math.Max(m_maxDataChunkSize, m_minConnectionChunkSize);
                m_transportReceiveBufferSize = Math.Max(m_transportReceiveBufferSize, m_maxConnectionChunkSize);
            }
            m_implementationString = Utils.Format(
                "UA.NETStandard ClientChannel {0} {1}",
                m_transportFactory.Implementation,
                Utils.GetAssemblyBuildNumber());

            // save the endpoint.
            EndpointDescription = endpoint;
            m_requestedSecurityMode = endpoint.SecurityMode;
            m_requestedSecurityPolicyUri = endpoint.SecurityPolicyUri;
            m_url = new Uri(endpoint.EndpointUrl);
        }

        /// <summary>
        /// Gets the bucket-safe receive limit advertised for future transports.
        /// </summary>
        internal int TransportReceiveBufferSize => m_transportReceiveBufferSize;

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            m_waitBetweenReconnects = Timeout.Infinite;

            if (disposing)
            {
                TokenActivatedCallback = null;

                m_handshakeTimer?.Dispose();
                m_handshakeTimer = null;
                m_requestedToken?.Dispose();
                m_requestedToken = null;
                DisposeTimeoutTimer();

                // the operations have no timers of their own: without the
                // channel's timer a pending operation would wait forever.
                foreach (KeyValuePair<uint, WriteOperation> operation in m_requests.ToArray())
                {
                    operation.Value.TryFault(
                        operation.Key, true, new ServiceResult(StatusCodes.BadSecureChannelClosed));
                }
                m_requests.Clear();
                m_handshakeOperation?.Dispose();
                m_handshakeOperation = null;
                ServerCertificate?.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Connect the channel
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="url"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask ConnectAsync(Uri url, int timeout, CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            if (url == null)
            {
                throw new ArgumentNullException(nameof(url));
            }

            if (timeout <= 0)
            {
                throw new ArgumentException("Timeout must be greater than zero.", nameof(timeout));
            }

            WriteOperation operation;
            IUaSCByteTransport? transport;
            using (Gate.Enter())
            {
                if (State != TcpChannelState.Closed)
                {
                    throw ServiceResultException.Unexpected("Channel is already connected.");
                }

                m_url = url;
                m_via = url;

                // check if configured to use a proxy.
                if (EndpointDescription != null && EndpointDescription.ProxyUrl != null)
                {
                    if (m_logger.IsEnabled(LogLevel.Information))
                    {
                        m_logger.UaSCClientLog0(
                            url,
                            EndpointDescription.ProxyUrl.ToString(),
                            ChannelId);
                    }
                    m_via = url = EndpointDescription.ProxyUrl;
                }
                else
                {
                    m_logger.UaSCClientLog1(url, ChannelId);
                }

                // do not attempt reconnect on failure.
                m_waitBetweenReconnects = Timeout.Infinite;

                operation = BeginOperation(timeout, null, null);
                m_handshakeOperation = operation;

                State = TcpChannelState.Connecting;

                // set the state.
                ChannelStateChanged(TcpChannelState.Connecting, ServiceResult.Good);

                if (!ReverseSocket)
                {
                    Transport = m_transportFactory.Create(
                        BufferManager,
                        m_transportReceiveBufferSize,
                        m_telemetry);
                }
                transport = Transport;
            }
            try
            {
                if (transport == null)
                {
                    throw ServiceResultException.Create(StatusCodes.BadNotConnected,
                        "Could not create or get connected transport.");
                }
                else if (ReverseSocket)
                {
                    // send the hello message as response to the reverse hello message.
                    SendHelloMessage(operation);
                }
                else
                {
                    await ConnectTransportAsync(transport, url, operation, ct).ConfigureAwait(false);

                    m_logger
                        .UaSCClientLog2(
                            url,
                            transport.RemoteEndpoint,
                            ChannelId);

                    CompleteConnect(operation);
                }
                await operation.EndAsync(int.MaxValue, ct: ct).ConfigureAwait(false);

                SendQueuedOperations();
            }
            catch (Exception exception)
            {
                m_logger.UaSCClientLog3(
                    exception,
                    url,
                    transport?.RemoteEndpoint,
                    ChannelId);

                operation.Fault(StatusCodes.BadNotConnected);

                Shutdown(ServiceResult.Create(
                    exception,
                    StatusCodes.BadTcpInternalError,
                    "Fatal error during connect."));
                if (exception is SocketException or IOException)
                {
                    if (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Connection attempt was cancelled.", exception, ct);
                    }
                    throw new ServiceResultException(
                        StatusCodes.BadNotConnected,
                        "Could not connect to the remote endpoint.",
                        exception);
                }
                throw;
            }
            finally
            {
                OperationCompleted(operation);
            }
        }

        /// <summary>
        /// Connects the transport within the deadline of the handshake
        /// <paramref name="operation"/>. A connect the network silently drops
        /// would otherwise stay pending until the operating system gives up,
        /// long after the operation timed out.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// BadRequestTimeout when the deadline passes before the transport is
        /// connected; caller cancellation surfaces as before.
        /// </exception>
        private async ValueTask ConnectTransportAsync(
            IUaSCByteTransport transport,
            Uri url,
            WriteOperation operation,
            CancellationToken ct)
        {
            // no deadline (int.MaxValue): only the caller cancels.
            if (operation.TimeoutDeadline == long.MaxValue)
            {
                await transport.ConnectAsync(url, ct).ConfigureAwait(false);
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            TimeSpan dueTime = TimeProvider.GetElapsedTime(
                TimeProvider.GetTimestamp(),
                operation.TimeoutDeadline);
            // rounded up like the timeout scan: a timer that fires early would
            // report a timeout before the deadline.
            dueTime = dueTime > TimeSpan.Zero
                ? TimeSpan.FromMilliseconds(Math.Ceiling(dueTime.TotalMilliseconds))
                : TimeSpan.Zero;
            using ITimer timer = TimeProvider.CreateTimer(
                static state =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // the connect completed while the timer fired.
                    }
                },
                deadline,
                dueTime,
                Timeout.InfiniteTimeSpan);
            try
            {
                await transport.ConnectAsync(url, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (ct.IsCancellationRequested)
            {
                // report the caller's token, not the linked one.
                throw new OperationCanceledException(e.Message, e, ct);
            }
            catch (Exception e) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new ServiceResultException(
                    StatusCodes.BadRequestTimeout,
                    "The connection to the remote endpoint was not established within the operation timeout.",
                    e);
            }
        }

        /// <summary>
        /// Closes a connection with the server.
        /// </summary>
        public async Task CloseAsync(int timeout, CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            WriteOperation? operation = InternalClose(timeout);

            // wait for the close to succeed.
            if (operation != null)
            {
                try
                {
                    _ = await operation.EndAsync(timeout, false, ct).ConfigureAwait(false);
                    ValidateChannelCloseError(operation.Error);
                }
                catch (Exception e)
                {
                    m_logger.UaSCClientLog4(e, ChannelId);
                }
            }

            // shutdown.
            Shutdown(StatusCodes.BadConnectionClosed);
        }

        /// <summary>
        /// Sends a request to the server.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <remarks>
        /// The state machine of a request is pooled, so the returned task must be awaited
        /// once, like any value task.
        /// </remarks>
#if NET6_0_OR_GREATER
        [System.Runtime.CompilerServices.AsyncMethodBuilder(
            typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
#endif
        public async ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            int timeout,
            CancellationToken ct)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (timeout <= 0)
            {
                throw new ArgumentException("Timeout must be greater than zero.", nameof(timeout));
            }

            using Activity? activity = CachedActivitySource.StartRequestActivity(request);
            WriteOperation? operation = null;
            bool startWriter = false;

            // a request that waits for the gate (another request or a response is being
            // processed) must not block its thread: a blocking wait spins first, and with
            // many concurrent requests on one channel the spinning took a fifth of the CPU.
            try
            {
                using (await Gate.EnterAsync(ct).ConfigureAwait(false))
                {
                    // Queue the operation while connecting and it will be played once connected.
                    if (State == TcpChannelState.Connecting)
                    {
                        operation = BeginOperation(timeout, null, null);
                        QueueConnectOperation(operation, timeout, request);
                    }
                    else
                    {
                        if (State != TcpChannelState.Open)
                        {
                            throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                        }

                        m_logger.UaSCClientLog5(ChannelId);

                        if (m_reconnecting)
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadRequestInterrupted,
                                "Attempting to reconnect to the server.");
                        }

                        // send request: the operation is reused once the response was
                        // read here and the write reported its completion.
                        operation = BeginPooledOperation(timeout);
                        startWriter = SendRequest(operation, request);
                    }
                }
            }
            finally
            {
                // the writer sends on this thread once the gate is released: a queued
                // writer would wake a pool worker that finds no work (see StartWriterInline)
                if (startWriter)
                {
                    StartWriterInline();
                }
            }
            IEncodeable? body;
            try
            {
                try
                {
                    await operation.WaitForCompletionAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    OperationCompleted(operation);
                }
                body = operation.MessageBody;

                // the operation is often promoted while it waits (a Publish waits for the
                // publishing interval); a dead old operation that still referenced the
                // response would keep it alive through every collection until a full one.
                operation.MessageBody = null;
            }
            finally
            {
                ReleaseOperation(operation, WriteOperation.kWaitHold);
            }
            if (body is not IServiceResponse response)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadUnknownResponse,
                    "Server did not return a valid Service Response.");
            }
            return response;
        }

        /// <summary>
        /// Sends a Hello message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void SendHelloMessage(WriteOperation operation)
        {
            if (m_url == null)
            {
                throw ServiceResultException.Unexpected("Endpoint not defined.");
            }

            m_logger.UaSCClientLog6(ChannelId);

            if (m_useHello2)
            {
                SendHello2Message(operation);
                return;
            }

            byte[]? buffer = BufferManager.TakeBuffer(SendBufferSize, "SendHelloMessage");

            try
            {
                var ostrm = new MemoryStream(buffer, 0, SendBufferSize);
                using var encoder = new BinaryEncoder(ostrm, Quotas.MessageContext, false);
                encoder.WriteUInt32(null, TcpMessageType.Hello);
                encoder.WriteUInt32(null, 0);
                encoder.WriteUInt32(null, 0); // ProtocolVersion
                encoder.WriteUInt32(null, (uint)m_transportReceiveBufferSize);
                encoder.WriteUInt32(null, (uint)SendBufferSize);
                encoder.WriteUInt32(null, (uint)MaxResponseMessageSize);
                encoder.WriteUInt32(null, (uint)MaxResponseChunkCount);

                byte[] endpointUrl = Encoding.UTF8.GetBytes(m_url.ToString());

                if (endpointUrl.Length > TcpMessageLimits.MaxEndpointUrlLength)
                {
                    byte[] truncatedUrl = new byte[TcpMessageLimits.MaxEndpointUrlLength];
                    Array.Copy(endpointUrl, truncatedUrl, TcpMessageLimits.MaxEndpointUrlLength);
                    endpointUrl = truncatedUrl;
                }

                encoder.WriteByteString(null, endpointUrl);

                int size = encoder.Close();
                UpdateMessageSize(buffer, 0, size);

                BeginWriteMessage(new ArraySegment<byte>(buffer, 0, size), operation);
                buffer = null;
            }
            finally
            {
                if (buffer != null)
                {
                    BufferManager.ReturnBuffer(buffer, "SendHelloMessage");
                }
            }
        }

        /// <summary>
        /// Sends a Hello2 message (OPC 10000-6, Hello2 Message): the client
        /// requests a range for the chunk size of the OpenSecureChannel
        /// messages and a range for the chunk size of all other messages.
        /// </summary>
        private void SendHello2Message(WriteOperation operation)
        {
            const int kHello2FixedSize = TcpMessageLimits.MessageTypeAndSize + (6 * 4) + 4 + 1 + 4;

            byte[] endpointUrl = Encoding.UTF8.GetBytes(m_url!.ToString());

            if (endpointUrl.Length > TcpMessageLimits.MaxEndpointUrlLength)
            {
                byte[] truncatedUrl = new byte[TcpMessageLimits.MaxEndpointUrlLength];
                Array.Copy(endpointUrl, truncatedUrl, TcpMessageLimits.MaxEndpointUrlLength);
                endpointUrl = truncatedUrl;
            }

            int bufferSize = kHello2FixedSize + endpointUrl.Length;
            byte[]? buffer = BufferManager.TakeBuffer(bufferSize, "SendHello2Message");

            try
            {
                var ostrm = new MemoryStream(buffer, 0, bufferSize);
                using var encoder = new BinaryEncoder(ostrm, Quotas.MessageContext, false);
                encoder.WriteUInt32(null, TcpMessageType.Hello2);
                encoder.WriteUInt32(null, 0);
                encoder.WriteUInt32(null, (uint)m_minConnectionChunkSize);
                encoder.WriteUInt32(null, (uint)m_maxConnectionChunkSize);
                encoder.WriteUInt32(null, (uint)Math.Min(TcpMessageLimits.MinDataChunkSize, m_maxDataChunkSize));
                encoder.WriteUInt32(null, (uint)m_maxDataChunkSize);
                encoder.WriteUInt32(null, (uint)MaxResponseMessageSize);
                encoder.WriteUInt32(null, (uint)MaxResponseChunkCount);
                encoder.WriteByteString(null, endpointUrl);
                // the client sends the OpenSecureChannel request.
                encoder.WriteBoolean(null, false);
                encoder.WriteUInt32(null, TcpSenderCapabilities.None);

                int size = encoder.Close();
                UpdateMessageSize(buffer, 0, size);

                BeginWriteMessage(new ArraySegment<byte>(buffer, 0, size), operation);
                buffer = null;
            }
            finally
            {
                if (buffer != null)
                {
                    BufferManager.ReturnBuffer(buffer, "SendHello2Message");
                }
            }
        }

        /// <summary>
        /// Processes an Acknowledge2 message (OPC 10000-6, Acknowledge2 Message).
        /// </summary>
        private async ValueTask<bool> ProcessAcknowledge2MessageAsync(
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            m_logger.UaSCClientLog7(ChannelId);

            // check state: only the answer to a Hello2 message is accepted.
            if (State != TcpChannelState.Connecting || !m_useHello2)
            {
                ForceReconnectCore(
                    ServiceResult.Create(
                        StatusCodes.BadTcpMessageTypeInvalid,
                        "Server sent an unexpected acknowledge2 message."));
                return false;
            }

            // check if operation was abandoned.
            if (m_handshakeOperation == null)
            {
                return false;
            }

            using (var decoder = new BinaryDecoder(messageChunk, Quotas.MessageContext))
            {
                ReadAndVerifyMessageTypeAndSize(
                    decoder,
                    TcpMessageType.Acknowledge2,
                    messageChunk.Count);

                uint connectionChunkSize = decoder.ReadUInt32(null);
                uint dataChunkSize = decoder.ReadUInt32(null);
                uint maxMessageSize = decoder.ReadUInt32(null);
                uint maxChunkCount = decoder.ReadUInt32(null);

                // the capabilities of the server: this client sends no PubSub
                // messages and learns from the endpoints whether the server
                // has sessions.
                _ = decoder.ReadUInt32(null);

                // the revised sizes are within the ranges of the Hello2 message.
                if (connectionChunkSize < (uint)m_minConnectionChunkSize ||
                    connectionChunkSize > (uint)m_maxConnectionChunkSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "The chunk size for OpenSecureChannel messages the server returned ({0} bytes) is " +
                        "not within the requested range ({1} to {2} bytes).",
                        connectionChunkSize,
                        m_minConnectionChunkSize,
                        m_maxConnectionChunkSize);
                    return false;
                }

                if (dataChunkSize < (uint)Math.Min(TcpMessageLimits.MinDataChunkSize, m_maxDataChunkSize) ||
                    dataChunkSize > (uint)m_maxDataChunkSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "The chunk size for messages the server returned ({0} bytes) is not within the " +
                        "requested range ({1} to {2} bytes).",
                        dataChunkSize,
                        Math.Min(TcpMessageLimits.MinDataChunkSize, m_maxDataChunkSize),
                        m_maxDataChunkSize);
                    return false;
                }

                if (maxChunkCount == 0)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "The server returned a maximum chunk count of 0.");
                    return false;
                }

                // one size per kind of message for both directions.
                ConnectionChunkSize = (int)connectionChunkSize;
                SendBufferSize = (int)dataChunkSize;
                ReceiveBufferSize = (int)dataChunkSize;

                // the revised limits apply to both directions.
                if (maxMessageSize > 0 && maxMessageSize < MaxRequestMessageSize)
                {
                    MaxRequestMessageSize = (int)maxMessageSize;
                }
                if (maxMessageSize > 0 && maxMessageSize < MaxResponseMessageSize)
                {
                    MaxResponseMessageSize = (int)maxMessageSize;
                }

                if (MaxRequestMessageSize < SendBufferSize)
                {
                    MaxRequestMessageSize = SendBufferSize;
                }

                MaxRequestChunkCount = CalculateChunkCount(MaxRequestMessageSize, SendBufferSize);
                if (maxChunkCount < MaxRequestChunkCount)
                {
                    MaxRequestChunkCount = (int)maxChunkCount;
                }
                if (maxChunkCount < MaxResponseChunkCount)
                {
                    MaxResponseChunkCount = (int)maxChunkCount;
                }
            }

            return await OpenSecureChannelAfterAcknowledgeAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Processes an Acknowledge message.
        /// </summary>
        private async ValueTask<bool> ProcessAcknowledgeMessageAsync(
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            m_logger.UaSCClientLog7(ChannelId);

            // check state: a Hello2 message is answered with Acknowledge2. A channel
            // that needs Hello2 is not opened on a connection negotiated without it.
            if (State != TcpChannelState.Connecting || m_useHello2)
            {
                ForceReconnectCore(
                    ServiceResult.Create(
                        StatusCodes.BadTcpMessageTypeInvalid,
                        "Server sent an unexpected acknowledge message."));
                return false;
            }

            // check if operation was abandoned.
            if (m_handshakeOperation == null)
            {
                return false;
            }

            // read buffer sizes.
            using (var decoder = new BinaryDecoder(messageChunk, Quotas.MessageContext))
            {
                ReadAndVerifyMessageTypeAndSize(
                    decoder,
                    TcpMessageType.Acknowledge,
                    messageChunk.Count);

                uint protocolVersion = decoder.ReadUInt32(null);
                // note: decode of send and receive buffer size are swapped here to reflect the view of the client
                uint sendBufferSize = decoder.ReadUInt32(null);
                uint receiveBufferSize = decoder.ReadUInt32(null);
                uint maxMessageSize = decoder.ReadUInt32(null);
                uint maxChunkCount = decoder.ReadUInt32(null);

                // returned buffer sizes shall not be larger than requested sizes
                if (sendBufferSize > SendBufferSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "Returned client send buffer size is larger than requested size ({0}>{1} bytes).",
                        sendBufferSize,
                        SendBufferSize);
                    return false;
                }

                if (receiveBufferSize > m_transportReceiveBufferSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "Returned client receive buffer size is larger than requested size ({0}>{1} bytes).",
                        receiveBufferSize,
                        m_transportReceiveBufferSize);
                    return false;
                }

                // validate buffer sizes.
                if (receiveBufferSize is < TcpMessageLimits.MinBufferSize or > TcpMessageLimits
                    .MaxBufferSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "Client receive buffer size is out of valid range ({0} bytes).",
                        receiveBufferSize);
                    return false;
                }

                if (sendBufferSize is < TcpMessageLimits.MinBufferSize or > TcpMessageLimits
                    .MaxBufferSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "Client send buffer size is out of valid range ({0} bytes).",
                        sendBufferSize);
                    return false;
                }

                // the server revised the buffers below the MinimumChunkSize of
                // the SecurityPolicy the client intends to use
                // (OPC 10000-6, SecurityPolicy): its OpenSecureChannel messages
                // are not guaranteed to fit into one chunk.
                if (SecurityMode != MessageSecurityMode.None &&
                    SecurityPolicy is { } intendedPolicy &&
                    Math.Min(sendBufferSize, receiveBufferSize) < (uint)intendedPolicy.MinimumChunkSize)
                {
                    m_handshakeOperation.Fault(
                        StatusCodes.BadTcpNotEnoughResources,
                        "The buffer sizes the server returned (send {0}, receive {1} bytes) are below " +
                        "the minimum chunk size of the security policy {2} ({3} bytes).",
                        sendBufferSize,
                        receiveBufferSize,
                        intendedPolicy.Name,
                        intendedPolicy.MinimumChunkSize);
                    return false;
                }

                // assign new values once ensured that sizes are within bounds
                SendBufferSize = Math.Max(
                    TcpMessageLimits.MinBufferSize,
                    BufferManager.GetSuggestedBufferSize((int)sendBufferSize));
                ReceiveBufferSize = (int)receiveBufferSize;
                m_transportReceiveBufferSize = Math.Max(
                    TcpMessageLimits.MinBufferSize,
                    BufferManager.GetSuggestedBufferSize((int)receiveBufferSize));

                // update the max message size.
                if (maxMessageSize > 0 && maxMessageSize < MaxRequestMessageSize)
                {
                    MaxRequestMessageSize = (int)maxMessageSize;
                }

                if (MaxRequestMessageSize < SendBufferSize)
                {
                    MaxRequestMessageSize = SendBufferSize;
                }

                // update the max chunk count.
                MaxRequestChunkCount = CalculateChunkCount(MaxRequestMessageSize, SendBufferSize);
                if (maxChunkCount > 0 && maxChunkCount < MaxRequestChunkCount)
                {
                    MaxRequestChunkCount = (int)maxChunkCount;
                }
            }

            return await OpenSecureChannelAfterAcknowledgeAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends the OpenSecureChannel request once the connection is negotiated.
        /// </summary>
        private async ValueTask<bool> OpenSecureChannelAfterAcknowledgeAsync(CancellationToken ct)
        {
            // ready to open the channel.
            State = TcpChannelState.Opening;

            // set the state.
            ChannelStateChanged(TcpChannelState.Opening, ServiceResult.Good);

            try
            {
                // check if reconnecting after a socket failure.
                if (CurrentToken != null)
                {
                    await SendOpenSecureChannelRequestAsync(true, ct).ConfigureAwait(false);
                    return false;
                }

                // open a new connection.
                await SendOpenSecureChannelRequestAsync(false, ct).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_handshakeOperation?.Fault(
                    e,
                    StatusCodes.BadTcpInternalError,
                    "Could not send an Open Secure Channel request.");
            }

            return false;
        }

        /// <summary>
        /// Sends an OpenSecureChannel request.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask SendOpenSecureChannelRequestAsync(bool renew, CancellationToken ct)
        {
            if (m_handshakeOperation == null)
            {
                throw ServiceResultException.Unexpected(
                    "handshakeOperation not specified.");
            }

            // create a new token.
            ChannelToken token = CreateToken();
            token.ClientNonce = CreateNonce(ClientCertificate);

            if (renew)
            {
                token.PreviousSecret = CurrentToken?.Secret;
            }

            // construct the request.
            var request = new OpenSecureChannelRequest();
            request.RequestHeader.Timestamp = DateTime.UtcNow;

            request.RequestType = renew
                ? SecurityTokenRequestType.Renew
                : SecurityTokenRequestType.Issue;
            request.SecurityMode = SecurityMode;
            request.ClientNonce = token.ClientNonce.ToByteString();
            request.RequestedLifetime = (uint)Quotas.SecurityTokenLifetime;

            // encode the request.
            byte[] buffer = BinaryEncoder.EncodeMessage(request, Quotas.MessageContext);

            ClientChannelCertificate = ClientCertificate?.RawData;
            if (m_requestedSecurityMode == MessageSecurityMode.None)
            {
                ServerChannelCertificate = ServerCertificate?.RawData;
            }

            m_oscRequestSignature = null;

            // write the asymmetric message.
            TraceOpenSecureChannelRenew(renew);
            AsymmetricWriteResult written = await WriteAsymmetricMessageAsync(
                TcpMessageType.Open,
                m_handshakeOperation.RequestId,
                ClientCertificate,
                ClientCertificateChain,
                ServerCertificate,
                new ArraySegment<byte>(buffer, 0, buffer.Length),
                m_oscRequestSignature,
                ct).ConfigureAwait(false);

            BufferCollection? chunksToSend = written.Chunks;

            // don't keep signature if secure channel enhancements are not used.
            m_oscRequestSignature = SecurityPolicy!.SecureChannelEnhancements
                ? written.Signature
                : null;

            // save token.
            m_requestedToken = token;

            // write the message to the server.
            try
            {
                BeginWriteMessage(chunksToSend, m_handshakeOperation);
                chunksToSend = null;
            }
            finally
            {
                chunksToSend?.Release(BufferManager, "SendOpenSecureChannelRequest");
            }
        }

        /// <summary>
        /// Processes an OpenSecureChannel response message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask<bool> ProcessOpenSecureChannelResponseAsync(
            uint messageType,
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            m_logger.UaSCClientLog8(ChannelId);

            // validate the channel state.
            if (State is not TcpChannelState.Opening and not TcpChannelState.Open)
            {
                ForceReconnectCore(
                    ServiceResult.Create(
                        StatusCodes.BadTcpMessageTypeInvalid,
                        "Server sent an unexpected OpenSecureChannel response."));
                return false;
            }

            // check if operation was abandoned.
            if (m_handshakeOperation == null || m_url == null)
            {
                return false;
            }

            ArraySegment<byte> messageBody;

            // parse the security header.
            uint channelId;

            Certificate? serverCertificate = null;
            uint requestId;
            uint sequenceNumber;
            try
            {
                TraceOpenSecureChannelRenew(State != TcpChannelState.Opening);
                AsymmetricMessage message = await ReadAsymmetricMessageAsync(
                    messageChunk,
                    ClientCertificate,
                    State == TcpChannelState.Opening ? m_oscRequestSignature : null,
                    // Taken before validation can reject the message, so a
                    // rejected server certificate is still disposed by the catch
                    // below rather than leaked.
                    parsed => serverCertificate = parsed,
                    ct).ConfigureAwait(false);

                messageBody = message.Body;
                channelId = message.ChannelId;
                serverCertificate = message.SenderCertificate;
                requestId = message.RequestId;
                sequenceNumber = message.SequenceNumber;

                if (State == TcpChannelState.Opening)
                {
                    ChannelThumbprint = message.Signature;
                }
            }
            catch (Exception e)
            {
                // CA1508: serverCertificate is assigned before this catch — the analyzer's
                // null-flow does not track that path. Defensive null check kept on purpose.
#pragma warning disable CA1508
                serverCertificate?.Dispose();
#pragma warning restore CA1508

                m_logger.UaSCClientLog9(e, ChannelId);

                ForceReconnectCore(
                    ServiceResult.Create(
                        e,
                        StatusCodes.BadSecurityChecksFailed,
                        "Could not verify security on OpenSecureChannel response."));
                return false;
            }

            BufferCollection? chunksToProcess = null;

            // The decrypted body lives in a buffer of its own, separate from the
            // chunk it came from, and only the chunk collection returns it. Until
            // it joins that collection it is this method's to return - the
            // certificate and sequence-number checks below both reject messages a
            // peer can send at will.
            bool bodyOwned = true;

            try
            {
                // a secured channel must stay on the policy and mode the client
                // requested (OPC 10000-4 §5.6.2.1); the response cannot revise them.
                if (m_requestedSecurityMode != MessageSecurityMode.None &&
                    (SecurityMode != m_requestedSecurityMode ||
                        SecurityPolicyUri != m_requestedSecurityPolicyUri))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityPolicyRejected,
                        "The OpenSecureChannel response uses security policy {0} instead of {1}.",
                        SecurityPolicyUri,
                        m_requestedSecurityPolicyUri ?? SecurityPolicies.None);
                }

                // verify server certificate. A secured response is signed with
                // the server's key, so it always carries the server certificate.
                CompareCertificates(
                    ServerCertificate,
                    serverCertificate,
                    m_requestedSecurityMode == MessageSecurityMode.None);

                // check for replay attacks. After a reconnect the responses the server
                // sent on the dropped socket are lost, so the number may skip ahead.
                if (!VerifySequenceNumberCore(sequenceNumber, "ProcessOpenSecureChannelResponse", m_reconnecting))
                {
                    throw new ServiceResultException(StatusCodes.BadSequenceNumberInvalid);
                }

                // get the chunks to process (the message is a single final chunk).
                bodyOwned = false;
                chunksToProcess = GetSavedChunks(requestId, messageBody, false, gateHeld: true);

                // read message body.

                IServiceResponse parsed = ParseResponse(chunksToProcess);
                if (parsed is ServiceFault fault)
                {
                    // the server rejected the request (e.g. BadSecurityModeRejected):
                    // report its status instead of hiding it behind a type mismatch.
                    throw new ServiceResultException(CreateFaultResult(fault));
                }

                if (parsed is not OpenSecureChannelResponse response)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTypeMismatch,
                        "Server did not return a valid OpenSecureChannelResponse.");
                }

                // the client needs to use the creation time assigned when it sent
                // the request and ignores the creation time in the response because
                // the server and client clocks may not be synchronized.

                // update token.
                if (m_requestedToken == null)
                {
                    throw ServiceResultException.Unexpected("requested token invalid.");
                }

                m_requestedToken.TokenId = response.SecurityToken.TokenId;
                m_requestedToken.Lifetime = (int)response.SecurityToken.RevisedLifetime;
                m_requestedToken.ServerNonce = response.ServerNonce.ToArray();

                if (!ValidateNonce(ServerCertificate, response.ServerNonce.ToArray(), responder: true))
                {
                    throw new ServiceResultException(StatusCodes.BadNonceInvalid);
                }

                if (m_requestedSecurityMode != MessageSecurityMode.None)
                {
                    ServerChannelCertificate = serverCertificate?.RawData;
                }

                // log security information.
                if (State == TcpChannelState.Opening)
                {
                    m_logger.SecureChannelCreated(
                        m_implementationString,
                        m_url.ToString(),
                        Utils.Format("{0}", channelId),
                        EndpointDescription,
                        ClientCertificate,
                        serverCertificate,
                        BinaryEncodingSupport.Required);
                }
                else
                {
                    m_logger.SecureChannelRenewed(m_implementationString, Utils.Format("{0}", channelId));
                }

                ChannelId = m_requestedToken.ChannelId = channelId;
                ActivateToken(m_requestedToken);
                m_requestedToken = null;

                // ready to send requests.
                State = TcpChannelState.Open;
                m_reconnecting = false;

                // enable reconnects. DO NOT USE!
                // m_waitBetweenReconnects = TcpMessageLimits.MinTimeBetweenReconnects;
                m_waitBetweenReconnects = Timeout.Infinite;

                // schedule reconnect before token expires.
                if (CurrentToken != null)
                {
                    ScheduleTokenRenewal(CurrentToken);
                }

                // connect finally complete.
                m_handshakeOperation.Complete(0);

                // set the state.
                ChannelStateChanged(TcpChannelState.Open, ServiceResult.Good);
            }
            catch (Exception e)
            {
                m_logger.UaSCClientLog10(e, ChannelId);

                m_handshakeOperation.Fault(
                    e,
                    StatusCodes.BadTcpInternalError,
                    "Could not process OpenSecureChannelResponse.");
            }
            finally
            {
                // CA1508: serverCertificate is assigned via out param earlier — the analyzer's
                // null-flow does not track that path. Defensive null check kept on purpose.
#pragma warning disable CA1508
                serverCertificate?.Dispose();
#pragma warning restore CA1508

                if (bodyOwned)
                {
                    ReturnDecryptedBuffer(messageBody);
                }

                chunksToProcess?.Release(BufferManager, "ProcessOpenSecureChannelResponse");
            }

            return false;
        }

        /// <summary>
        /// Closes the channel in case the message limits have been exceeded
        /// </summary>
        protected override void DoMessageLimitsExceeded(bool gateHeld)
        {
            base.DoMessageLimitsExceeded(gateHeld);

            if (gateHeld)
            {
                ShutdownCore(new ServiceResult(StatusCodes.BadResponseTooLarge));
                return;
            }

            Shutdown(new ServiceResult(StatusCodes.BadResponseTooLarge));
        }

        /// <summary>
        /// Handles a socket error.
        /// </summary>
        /// <remarks>
        /// Called without the gate held, so it takes it through the locking
        /// entry point.
        /// </remarks>
        protected override void HandleSocketError(ServiceResult result)
        {
            ForceReconnect(result);
        }

        /// <summary>
        /// Starts reconnect only for failures from the currently attached, uncancelled transport.
        /// </summary>
        private protected override void OnTransportError(
            IUaSCByteTransport transport,
            ServiceResult result,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(Transport, transport))
            {
                return;
            }
            using (Gate.Enter())
            {
                if (!ct.IsCancellationRequested && ReferenceEquals(Transport, transport))
                {
                    ForceReconnectCore(result);
                }
            }
        }

        /// <summary>
        /// Called when a write operation completes.
        /// </summary>
        protected override void HandleWriteComplete(
            BufferCollection? buffers,
            object? state,
            int bytesWritten,
            ServiceResult result)
        {
            if (state is WriteOperation operation)
            {
                // Only a failed write needs the gate. Successful writes are reported
                // inline by the writer and must not wait for it.
                if (ServiceResult.IsBad(result))
                {
                    using (Gate.Enter())
                    {
                        // the write's hold keeps a pooled operation on this request
                        operation.Fault(result);
                        ForceReconnectCore(result);
                    }
                }
                ReleaseOperation(operation, WriteOperation.kWriteHold);
            }

            base.HandleWriteComplete(buffers, state, bytesWritten, result);
        }

        /// <summary>
        /// Processes an incoming message.
        /// </summary>
        /// <returns>True if the function takes ownership of the buffer.</returns>
        protected override async ValueTask<bool> HandleIncomingMessageAsync(
            uint messageType,
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            // OPC 10000-6 §6.7.2.2: OpenSecureChannel and CloseSecureChannel
            // messages are always a single final chunk.
            if ((TcpMessageType.IsType(messageType, TcpMessageType.Open) ||
                    TcpMessageType.IsType(messageType, TcpMessageType.Close)) &&
                !TcpMessageType.IsFinal(messageType))
            {
                using (await Gate.EnterAsync(ct).ConfigureAwait(false))
                {
                    ForceReconnectCore(
                        ServiceResult.Create(
                            StatusCodes.BadTcpMessageTypeInvalid,
                            "The message type {0:X8} is not a final chunk.",
                            messageType));
                }
                return false;
            }

            // Processed outside the gate. ProcessResponseMessage takes the gate
            // itself where it needs it, and handling both response paths the
            // same way keeps it from being a caller that sometimes holds the
            // gate and sometimes does not.
            if (TcpMessageType.IsType(messageType, TcpMessageType.Message) ||
                TcpMessageType.IsType(messageType, TcpMessageType.Close))
            {
                m_logger.UaSCClientLog11(ChannelId);
                return ProcessResponseMessage(messageType, messageChunk);
            }

            using (await Gate.EnterAsync(ct).ConfigureAwait(false))
            {
                // check for acknowledge.
                if (messageType == TcpMessageType.Acknowledge)
                {
                    m_logger.UaSCClientLog12(ChannelId);
                    return await ProcessAcknowledgeMessageAsync(messageChunk, ct)
                        .ConfigureAwait(false);
                }
                // check for acknowledge2.
                else if (messageType == TcpMessageType.Acknowledge2)
                {
                    m_logger.UaSCClientLog12(ChannelId);
                    return await ProcessAcknowledge2MessageAsync(messageChunk, ct)
                        .ConfigureAwait(false);
                }
                // check for error.
                else if (messageType == TcpMessageType.Error)
                {
                    m_logger.UaSCClientLog13(ChannelId);
                    return ProcessErrorMessage(messageChunk);
                }
                // process open secure channel repsonse.
                else if (TcpMessageType.IsType(messageType, TcpMessageType.Open))
                {
                    m_logger.UaSCClientLog14(ChannelId);
                    return await ProcessOpenSecureChannelResponseAsync(
                        messageType, messageChunk, ct).ConfigureAwait(false);
                }

                // invalid message type - must close socket and reconnect.
                ForceReconnectCore(
                    ServiceResult.Create(
                        StatusCodes.BadTcpMessageTypeInvalid,
                        "The client does not recognize the message type: {0:X8}.",
                        messageType));
                return false;
            }
        }

        /// <summary>
        /// Validates the result of a channel close operation.
        /// </summary>
        private void ValidateChannelCloseError(ServiceResult error)
        {
            if (ServiceResult.IsBad(error))
            {
                if (error.StatusCode == StatusCodes.BadRequestInterrupted ||
                    error.StatusCode == StatusCodes.BadSecureChannelClosed)
                {
                    return;
                }
                m_logger.UaSCClientLog16(ChannelId, error);
            }
        }

        /// <summary>
        /// Queues an operation for sending after the channel is connected.
        /// Inserts operations that create or activate a session or don't require a session first.
        /// </summary>
        /// <returns>true if a valid service call for BeginConnect is queued.</returns>
        /// <exception cref="ServiceResultException"></exception>
        private bool QueueConnectOperation(
            WriteOperation operation,
            int timeout,
            IServiceRequest request)
        {
            m_queuedOperations ??= [];
            var queuedOperation = new QueuedOperation(operation, timeout, request);

            // operations that must be sent first and which allow for a connect.
            if (request.TypeId == DataTypeIds.ActivateSessionRequest ||
                request.TypeId == DataTypeIds.CreateSessionRequest ||
                request.TypeId == DataTypeIds.GetEndpointsRequest ||
                request.TypeId == DataTypeIds.GetEndpoints2Request ||
                request.TypeId == DataTypeIds.FindServersOnNetworkRequest ||
                request.TypeId == DataTypeIds.FindServersRequest ||
                request.TypeId == DataTypeIds.RegisterServerRequest ||
                request.TypeId == DataTypeIds.RegisterServer2Request)
            {
                m_queuedOperations.Add(queuedOperation);
                return true;
            }

            // fail until a valid service call for BeginConnect is queued.
            if (m_queuedOperations.Count == 0)
            {
                operation.Fault(StatusCodes.BadSecureChannelClosed);
                throw new ServiceResultException(StatusCodes.BadNotConnected);
            }

            m_queuedOperations.Add(queuedOperation);

            return false;
        }

        private void CompleteConnect(WriteOperation operation)
        {
            using (Gate.Enter())
            {
                CompleteConnectCore(operation);
            }
        }

        /// <summary>
        /// Completes the connect handshake without taking the gate.
        /// </summary>
        /// <param name="operation">The pending handshake operation.</param>
        /// <remarks>
        /// The gate is not re-entrant, so a caller that already holds it must
        /// call this rather than <see cref="CompleteConnect"/>.
        /// </remarks>
        private void CompleteConnectCore(WriteOperation operation)
        {
            try
            {
                // check for closed transport.
                if (Transport == null)
                {
                    operation.Fault(StatusCodes.BadSecureChannelClosed);
                    return;
                }

                // start reading messages.
                StartReceiveLoop();

                // send the hello message.
                SendHelloMessage(operation);
            }
            catch (Exception ex)
            {
                var fault = ServiceResult.Create(
                    ex,
                    StatusCodes.BadTcpInternalError,
                    "An unexpected error occurred while connecting to the server.");

                operation.Fault(fault);
            }
        }

        /// <summary>
        /// Called when it is time to do a handshake.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async void OnScheduledHandshakeAsync(object? state)
        {
            // An async void handler must never throw, because the exception
            // would escape on the thread pool. A channel without an endpoint
            // (a reverse channel before ConnectAsync) has nothing to reconnect to.
            if (m_via == null)
            {
                m_logger.UaSCClientLog23(null, ChannelId);
                try
                {
                    Shutdown(ServiceResult.Create(
                        StatusCodes.BadNotConnected,
                        "Endpoint not defined."));
                }
                catch (Exception e)
                {
                    m_logger.UaSCClientLog23(e, ChannelId);
                }
                return;
            }
            try
            {
                m_logger.UaSCClientLog17(ChannelId, CurrentToken?.TokenId);

                IUaSCByteTransport? transport = null;
                WriteOperation? operation = null;
                using (await Gate.EnterAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    // check if renewing a token.
                    var token = state as ChannelToken;

                    if (token == CurrentToken)
                    {
                        m_logger.UaSCClientLog18(ChannelId, token?.TokenId);

                        // do nothing if not connected.
                        if (State != TcpChannelState.Open)
                        {
                            return;
                        }

                        // begin the operation.
                        m_handshakeOperation = BeginOperation(
                            int.MaxValue,
                            m_handshakeComplete,
                            token);

                        // send the request.
                        await SendOpenSecureChannelRequestAsync(true, CancellationToken.None)
                            .ConfigureAwait(false);
                        return;
                    }

                    // must be reconnecting - check if successfully reconnected.
                    if (!m_reconnecting)
                    {
                        return;
                    }

                    m_logger.UaSCClientLog19(ChannelId);

                    // cancel any previous attempt.
                    m_handshakeOperation?.Fault(StatusCodes.BadTimeout);
                    m_handshakeOperation = null;

                    // close the socket and reconnect.
                    State = TcpChannelState.Closed;

                    // Discard the current handshake timer
                    m_handshakeTimer?.Dispose();
                    m_handshakeTimer = null;

                    // dispose of the tokens.
                    uint channelId = ChannelId;
                    ChannelId = 0;
                    DiscardTokens();

                    IUaSCByteTransport? existing = Transport;
                    if (existing != null)
                    {
                        Transport = null;
                        m_logger
                            .UaSCClientLog20(
                                channelId,
                                existing.RemoteEndpoint);
                        existing.Close();
                    }

                    // set the state.
                    ChannelStateChanged(TcpChannelState.Closed, ServiceResult.Good);

                    if (!ReverseSocket)
                    {
                        // create an operation.
                        m_handshakeOperation = BeginOperation(
                            int.MaxValue,
                            m_handshakeComplete,
                            null);

                        State = TcpChannelState.Connecting;
                        transport = m_transportFactory.Create(
                            BufferManager,
                            m_transportReceiveBufferSize,
                            m_telemetry);

                        operation = m_handshakeOperation;
                        Transport = transport;

                        // set the state.
                        ChannelStateChanged(TcpChannelState.Connecting, ServiceResult.Good);
                    }
                }

                // Reconnect
                if (transport != null && operation != null)
                {
                    try
                    {
                        await transport.ConnectAsync(m_via, default).ConfigureAwait(false);
                        m_logger
                            .UaSCClientLog21(
                                transport.RemoteEndpoint,
                                ChannelId);

                        // Complete connect
                        CompleteConnect(operation);

                        // Complete handshake
                        await operation.EndAsync(int.MaxValue).ConfigureAwait(false);

                        SendQueuedOperations();
                    }
                    catch (Exception e)
                    {
                        m_logger
                            .UaSCClientLog22(
                                e,
                                transport.RemoteEndpoint,
                                ChannelId);

                        operation.Fault(StatusCodes.BadNotConnected);

                        Shutdown(ServiceResult.Create(
                            e,
                            StatusCodes.BadTcpInternalError,
                            "Fatal error during connect."));
                        throw;
                    }
                    finally
                    {
                        OperationCompleted(operation);

                        m_reconnecting = false;
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.UaSCClientLog23(e, ChannelId);
                try
                {
                    ForceReconnect(
                        ServiceResult.Create(
                            e,
                            StatusCodes.BadUnexpectedError,
                            "Unexpected error reconnecting or renewing a token."));
                }
                catch (Exception inner)
                {
                    m_logger.UaSCClientLog23(inner, ChannelId);
                }
            }
        }

        /// <summary>
        /// Called when a token is renewed.
        /// </summary>
        private void OnHandshakeComplete(IAsyncResult? result)
        {
            if (result is not WriteOperation operation)
            {
                return;
            }

            using (Gate.Enter())
            {
                // The callback is queued, so a renewal scheduled by the response
                // that completed this operation can already have replaced it.
                // That newer handshake is still in flight and only completes
                // once its response gets the gate - never wait for it here.
                if (!ReferenceEquals(m_handshakeOperation, operation))
                {
                    m_requests.TryRemove(operation.RequestId, out _);
                    return;
                }

                ServiceResult? error = null;
                try
                {
                    m_logger.UaSCClientLog24(ChannelId);

                    // the callback only runs once the operation completed.
                    operation.End(0);

                    return;
                }
                catch (Exception e)
                {
                    m_logger.UaSCClientLog25(e, ChannelId);

                    error = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error reconnecting or renewing a token.");

                    // check for expired channel or token.
                    if (error.StatusCode == StatusCodes.BadTcpSecureChannelUnknown ||
                        error.StatusCode == StatusCodes.BadSecurityChecksFailed)
                    {
                        m_logger.UaSCClientLog26(ChannelId);
                        ShutdownCore(error);
                        return;
                    }
                }
                finally
                {
                    OperationCompleted(operation);
                    m_reconnecting = false;
                }

                ForceReconnectCore(error);
            }
        }

        /// <summary>
        /// Sends a request to the server.
        /// </summary>
        /// <returns>True if the writer must be started (see
        /// <see cref="UaSCUaBinaryChannel.BeginWriteMessageDeferred"/>).</returns>
        /// <exception cref="ServiceResultException"></exception>
        private bool SendRequest(WriteOperation operation, IServiceRequest request)
        {
            bool success = false;
            bool startWriter = false;
            BufferCollection? buffers = null;

            try
            {
                // check for valid token.
                ChannelToken token =
                    CurrentToken ??
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecureChannelClosed,
                        "Channel{0}: Token missing to send request on client channel.", Id);

                // must return an error to the client if limits are exceeded.

                buffers = WriteSymmetricMessage(
                    TcpMessageType.Message,
                    operation.RequestId,
                    token,
                    request,
                    true,
                    out bool limitsExceeded);

                startWriter = BeginWriteMessageDeferred(buffers, operation);
                buffers = null;
                success = true;

                if (limitsExceeded)
                {
                    throw new ServiceResultException(StatusCodes.BadRequestTooLarge);
                }
            }
            catch (Exception e)
            {
                operation.Fault(
                    e,
                    StatusCodes.BadRequestInterrupted,
                    "Could not send request to server.");
            }
            finally
            {
                buffers?.Release(BufferManager, "SendRequest");

                if (!success)
                {
                    OperationCompleted(operation);

                    // no write was queued, so none reports its completion
                    ReleaseOperation(operation, WriteOperation.kWriteHold);
                }
            }
            return startWriter;
        }

        /// <summary>
        /// Parses the response return from the server.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private IServiceResponse ParseResponse(BufferCollection chunksToProcess)
        {
            // the response is decoded from the chunks with the decoder of the thread, across
            // the chunk boundaries, as the server decodes requests.
            IServiceResponse? response = DecodeMessage<IServiceResponse>(
                chunksToProcess,
                Quotas.MessageContext);
            return response ??
                throw ServiceResultException.Create(
                    StatusCodes.BadStructureMissing,
                    "Could not parse response body.");
        }

        /// <summary>
        /// Builds the result a ServiceFault reports, with the diagnostics the
        /// server attached to it. A fault without a Bad status is reported as
        /// BadUnknownResponse.
        /// </summary>
        private static ServiceResult CreateFaultResult(ServiceFault fault)
        {
            ResponseHeader? header = fault.ResponseHeader;
            if (header == null || !StatusCode.IsBad(header.ServiceResult))
            {
                return ServiceResult.Create(
                    StatusCodes.BadUnknownResponse,
                    "Server returned a ServiceFault without a Bad status.");
            }

            return new ServiceResult(
                header.ServiceResult,
                header.ServiceDiagnostics,
                header.StringTable);
        }

        /// <summary>
        /// Cancels all pending requests and closes the channel.
        /// </summary>
        private void Shutdown(ServiceResult reason)
        {
            if (State == TcpChannelState.Closed && Transport == null)
            {
                return;
            }

            using (Gate.Enter())
            {
                ShutdownCore(reason);
            }
        }

        /// <summary>
        /// Cancels all pending requests and closes the channel, without taking
        /// the gate.
        /// </summary>
        /// <param name="reason">Why the channel is shutting down.</param>
        /// <remarks>
        /// The gate is not re-entrant, so a caller that already holds it must
        /// call this rather than <see cref="Shutdown"/>.
        /// </remarks>
        private void ShutdownCore(ServiceResult reason)
        {
            // channel may already be closed
            if (State == TcpChannelState.Closed)
            {
                // A reverse channel receives on its transport before it is
                // connected. Release that transport, so a later ConnectAsync
                // fails at once instead of waiting on a transport that no
                // longer receives.
                IUaSCByteTransport? attached = Transport;
                if (attached != null)
                {
                    Transport = null;
                    m_logger.UaSCClientLog27(ChannelId, attached.RemoteEndpoint);
                    attached.Close();
                }
                return;
            }

            // clear an unprocessed chunks.
            SaveIntermediateChunk(0, new ArraySegment<byte>(), false, gateHeld: true);

            // halt any scheduled tasks.
            m_handshakeTimer?.Dispose();
            m_handshakeTimer = null;

            // halt any existing handshake.
            if (m_handshakeOperation?.IsCompleted == false)
            {
                m_handshakeOperation.Fault(reason);
            }

            // cancel all requests.
            foreach (KeyValuePair<uint, WriteOperation> operation in m_requests.ToArray())
            {
                operation.Value.TryFault(
                    operation.Key, true, new ServiceResult(StatusCodes.BadSecureChannelClosed, reason));
            }
            m_requests.Clear();

            uint channelId = ChannelId;

            // close the socket.
            State = TcpChannelState.Closed;

            // dispose of the tokens.
            ChannelId = 0;
            DiscardTokens();

            // clear the handshake state.
            m_handshakeOperation = null;
            m_requestedToken?.Dispose();
            m_requestedToken = null;
            m_reconnecting = false;

            IUaSCByteTransport? transport = Transport;
            if (transport != null)
            {
                Transport = null;
                m_logger
                    .UaSCClientLog27(
                        channelId,
                        transport.RemoteEndpoint);
                transport.Close();
            }

            // set the state.
            ChannelStateChanged(TcpChannelState.Closed, reason);
        }

        /// <summary>
        /// Closes the channel and attempts to reconnect.
        /// </summary>
        private void ForceReconnect(ServiceResult reason)
        {
            using (Gate.Enter())
            {
                ForceReconnectCore(reason);
            }
        }

        /// <summary>
        /// Closes the channel and attempts to reconnect, without taking the
        /// gate.
        /// </summary>
        /// <param name="reason">Why the channel is reconnecting.</param>
        /// <remarks>
        /// The gate is not re-entrant, so a caller that already holds it — every
        /// message dispatch path does — must call this rather than
        /// <see cref="ForceReconnect"/>.
        /// </remarks>
        private void ForceReconnectCore(ServiceResult reason)
        {
            // check if reconnect already started.
            if (m_reconnecting)
            {
                return;
            }

            // check if reconnects are disabled.
            if (State == TcpChannelState.Closing || m_waitBetweenReconnects == Timeout.Infinite)
            {
                ShutdownCore(reason);
                return;
            }

            m_logger.UaSCClientLog28(Id, reason);

            // cancel all requests.
            foreach (KeyValuePair<uint, WriteOperation> operation in m_requests.ToArray())
            {
                operation.Value.TryFault(
                    operation.Key, true, new ServiceResult(StatusCodes.BadSecureChannelClosed, reason));
            }
            m_requests.Clear();

            // halt any existing handshake.
            if (m_handshakeOperation?.IsCompleted == false)
            {
                m_handshakeOperation.Fault(reason);
                return;
            }

            // clear an unprocessed chunks.
            SaveIntermediateChunk(0, new ArraySegment<byte>(), false, gateHeld: true);

            // halt any scheduled tasks.
            m_handshakeTimer?.Dispose();
            m_handshakeTimer = null;

            // clear the handshake state.
            m_handshakeOperation = null;
            m_requestedToken?.Dispose();
            m_requestedToken = null;
            m_reconnecting = true;

            // close the socket.
            State = TcpChannelState.Faulted;

            // schedule a reconnect.
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.UaSCClientLog29(
                    ChannelId,
                    m_waitBetweenReconnects,
                    reason.ToLongString());
            }
            m_handshakeTimer = TimeProvider.CreateTimer(
                m_startHandshake,
                null,
                TimeSpan.FromMilliseconds(m_waitBetweenReconnects),
                Timeout.InfiniteTimeSpan);

            // set next reconnect period.
            m_waitBetweenReconnects *= 2;

            if (m_waitBetweenReconnects <= TcpMessageLimits.MinTimeBetweenReconnects)
            {
                m_waitBetweenReconnects = TcpMessageLimits.MinTimeBetweenReconnects + 1000;
            }

            if (m_waitBetweenReconnects > TcpMessageLimits.MaxTimeBetweenReconnects)
            {
                m_waitBetweenReconnects = TcpMessageLimits.MaxTimeBetweenReconnects;
            }

            ChannelStateChanged(TcpChannelState.Faulted, reason);
        }

        /// <summary>
        /// Schedules the renewal of a token.
        /// </summary>
        private void ScheduleTokenRenewal(ChannelToken token)
        {
            // can't renew if not connected.
            if (State != TcpChannelState.Open)
            {
                return;
            }

            // cancel any outstanding renew operations.
            m_handshakeTimer?.Dispose();
            m_handshakeTimer = null;

            // calculate renewal timing based on token lifetime + jitter. Do not rely on the server time!
            int jitterResolution = (int)Math.Round(
                token.Lifetime * TcpMessageLimits.TokenRenewalJitterPeriod);
            int jitter = UnsecureRandom.Shared.Next(-jitterResolution, jitterResolution);
            int timeToRenewal =
                (int)Math.Round(token.Lifetime * TcpMessageLimits.TokenRenewalPeriod) +
                jitter -
                (int)TimeProvider.GetElapsedTime(token.CreatedAtTimestamp).TotalMilliseconds;
            if (timeToRenewal < 0)
            {
                timeToRenewal = 0;
            }

            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.UaSCClientLog30(
                    ChannelId,
                    token.CreatedAt.AddMilliseconds(token.Lifetime),
                    TimeProvider.GetUtcNow().AddMilliseconds(timeToRenewal).UtcDateTime,
                    timeToRenewal);
            }

            m_handshakeTimer = TimeProvider.CreateTimer(
                m_startHandshake,
                token,
                TimeSpan.FromMilliseconds(timeToRenewal),
                Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Creates an object to manage the state of an asynchronous operation.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private WriteOperation BeginOperation(int timeout, AsyncCallback? callback, object? state)
        {
            return BeginOperationCore(timeout, callback, state, pooled: false);
        }

        /// <summary>
        /// Creates an operation like <see cref="BeginOperation"/>, reusing one released by an
        /// earlier request. The caller releases the hold of its waiter with
        /// <see cref="ReleaseOperation"/> once it has read the result, and the write
        /// releases its own in <see cref="HandleWriteComplete"/>.
        /// </summary>
        /// <remarks>
        /// Only an operation without callback whose write is queued right away qualifies:
        /// an operation queued until the channel connects, or a handshake, is referenced
        /// from elsewhere.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private WriteOperation BeginPooledOperation(int timeout)
        {
            return BeginOperationCore(timeout, null, null, pooled: true);
        }

        /// <summary>
        /// Creates or rents an operation and adds it to the pending operations.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private WriteOperation BeginOperationCore(
            int timeout,
            AsyncCallback? callback,
            object? state,
            bool pooled)
        {
            uint requestId = Utils.IncrementIdentifier(ref m_lastRequestId);
            if (requestId == 0)
            {
                requestId = Utils.IncrementIdentifier(ref m_lastRequestId);
            }
            long deadline = long.MaxValue;
            if (timeout is > 0 and not int.MaxValue)
            {
                deadline = TimeProvider.GetTimestamp() +
                    (timeout * TimeProvider.TimestampFrequency / 1000);
            }
            WriteOperation operation = pooled
                ? RentOperation(requestId, deadline)
                : new WriteOperation(callback, state, m_logger, TimeProvider, deadline)
                {
                    RequestId = requestId
                };
            lock (m_timeoutLock)
            {
                // Dispose fails the operations it finds after it stopped the timer;
                // an operation added later would neither be failed nor time out.
                if (m_nextTimeoutScan == long.MinValue)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecureChannelClosed,
                        "The channel is disposed.");
                }
                if (!m_requests.TryAdd(operation.RequestId, operation))
                {
                    throw ServiceResultException.Unexpected(
                        "Could not add request {0} to list of pending operations.",
                        operation.RequestId);
                }
                // added first, so that a scan that starts after the deadline is
                // scheduled finds the operation.
                if (deadline != long.MaxValue)
                {
                    ScheduleTimeoutScanLocked(deadline);
                }
            }
            return operation;
        }

        /// <summary>
        /// Takes a released operation from the pool for a request, or creates a pooled one.
        /// </summary>
        private WriteOperation RentOperation(uint requestId, long deadline)
        {
            WriteOperation?[] pool = m_operationPool;
            for (int ii = 0; ii < pool.Length; ii++)
            {
                if (Volatile.Read(ref pool[ii]) != null &&
                    Interlocked.Exchange(ref pool[ii], null) is { } pooled &&
                    pooled.TryRenew(requestId, deadline))
                {
                    return pooled;
                }
            }
            var operation = new WriteOperation(m_logger, TimeProvider);
            operation.TryRenew(requestId, deadline);
            return operation;
        }

        /// <summary>
        /// Releases the hold of the waiter or of the write on a pooled operation, and
        /// returns the operation to the pool once both holds are released.
        /// </summary>
        private void ReleaseOperation(WriteOperation operation, int hold)
        {
            if (!operation.TryRelease(hold))
            {
                return;
            }
            WriteOperation?[] pool = m_operationPool;
            for (int ii = 0; ii < pool.Length; ii++)
            {
                if (Interlocked.CompareExchange(ref pool[ii], operation, null) == null)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Arms the timeout timer for <paramref name="deadline"/> unless it is
        /// already armed for an earlier or the same time. One timer per channel
        /// times out all pending operations instead of a timer per operation;
        /// with equal timeouts a new deadline is never the earliest, so a
        /// request usually only reads the scheduled time.
        /// </summary>
        private void ScheduleTimeoutScan(long deadline)
        {
            lock (m_timeoutLock)
            {
                ScheduleTimeoutScanLocked(deadline);
            }
        }

        /// <summary>
        /// <see cref="ScheduleTimeoutScan"/> with <see cref="m_timeoutLock"/> held.
        /// </summary>
        private void ScheduleTimeoutScanLocked(long deadline)
        {
            if (deadline >= m_nextTimeoutScan)
            {
                return;
            }
            m_nextTimeoutScan = deadline;

            // rounded up: a timer that fires early finds nothing expired.
            TimeSpan dueTime = TimeProvider.GetElapsedTime(TimeProvider.GetTimestamp(), deadline);
            dueTime = dueTime > TimeSpan.Zero
                ? TimeSpan.FromMilliseconds(Math.Ceiling(dueTime.TotalMilliseconds))
                : TimeSpan.Zero;

            if (m_timeoutTimer == null)
            {
                m_timeoutTimer = TimeProvider.CreateTimer(
                    static state => ((UaSCUaBinaryClientChannel)state!).OnTimeoutScan(),
                    this,
                    dueTime,
                    Timeout.InfiniteTimeSpan);
            }
            else
            {
                m_timeoutTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Times out the pending operations whose deadline has passed and arms
        /// the timer for the earliest remaining deadline.
        /// </summary>
        private void OnTimeoutScan()
        {
            lock (m_timeoutLock)
            {
                // disposed.
                if (m_nextTimeoutScan == long.MinValue)
                {
                    return;
                }
                // an operation added from here on schedules its own deadline.
                m_nextTimeoutScan = long.MaxValue;
            }

            long now = TimeProvider.GetTimestamp();
            long next = long.MaxValue;
            foreach (KeyValuePair<uint, WriteOperation> entry in m_requests)
            {
                WriteOperation operation = entry.Value;
                // read before the id check: a pooled operation renewed later for another
                // request fails the check, so the deadline used is always this request's.
                long deadline = operation.TimeoutDeadline;
                if (!operation.TimeOutIfExpired(entry.Key, now) && deadline < next)
                {
                    next = deadline;
                }
            }

            if (next != long.MaxValue)
            {
                ScheduleTimeoutScan(next);
            }
        }

        /// <summary>
        /// Stops the timeout timer for good. Operations are no longer added from
        /// here on, so the ones pending afterwards are all the channel holds.
        /// </summary>
        private void DisposeTimeoutTimer()
        {
            lock (m_timeoutLock)
            {
                m_nextTimeoutScan = long.MinValue;
                m_timeoutTimer?.Dispose();
                m_timeoutTimer = null;
            }
        }

        /// <summary>
        /// Cleans up after an asychronous operation completes.
        /// </summary>
        private void OperationCompleted(WriteOperation? operation)
        {
            if (operation == null)
            {
                return;
            }

            if (ReferenceEquals(m_handshakeOperation, operation))
            {
                m_handshakeOperation = null;
            }

            if (!m_requests.TryRemove(operation.RequestId, out _))
            {
                m_logger.UaSCClientLog31(operation.RequestId);
            }
        }

        /// <summary>
        /// Stores the state of a operation that was queued while waiting for the channel to connect.
        /// </summary>
        private struct QueuedOperation
        {
            public QueuedOperation(WriteOperation operation, int timeout, IServiceRequest request)
            {
                Operation = operation;
                Timeout = timeout;
                Request = request;
            }

            public WriteOperation Operation;
            public int Timeout;
            public IServiceRequest Request;
        }

        /// <summary>
        /// Called when the connect operation completes.
        /// </summary>
        private void SendQueuedOperations()
        {
            using (Gate.Enter())
            {
                if (m_queuedOperations == null)
                {
                    // Already completed
                    return;
                }

                for (int ii = 0; ii < m_queuedOperations.Count; ii++)
                {
                    QueuedOperation request = m_queuedOperations[ii];

                    if (CurrentToken == null)
                    {
                        request.Operation.Fault(
                            StatusCodes.BadConnectionClosed,
                            "Could not send request because connection is closed.");
                        continue;
                    }

                    try
                    {
                        if (SendRequest(request.Operation, request.Request))
                        {
                            ScheduleWriter();
                        }
                    }
                    catch (Exception e)
                    {
                        request.Operation
                            .Fault(e, StatusCodes.BadCommunicationError, "Could not send request.");
                    }
                }

                m_queuedOperations = null;
            }
        }

        private WriteOperation? InternalClose(int timeout)
        {
            WriteOperation? operation = null;
            using (Gate.Enter())
            {
                // nothing to do if the connection is already closed.
                if (State == TcpChannelState.Closed)
                {
                    return null;
                }

                // check if a handshake is in progress.
                if (m_handshakeOperation?.IsCompleted == false)
                {
                    m_handshakeOperation.Fault(
                        ServiceResult.Create(
                            StatusCodes.BadConnectionClosed,
                            "Channel was closed by the user."));
                    OperationCompleted(m_handshakeOperation);
                }

                m_logger.UaSCClientLog32(ChannelId);

                // attempt a graceful shutdown.
                if (State == TcpChannelState.Open)
                {
                    State = TcpChannelState.Closing;
                    operation = BeginOperation(timeout, null, null);
                    SendCloseSecureChannelRequest(operation);

                    // set the state.
                    ChannelStateChanged(TcpChannelState.Closing, ServiceResult.Good);
                }
            }

            return operation;
        }

        /// <summary>
        /// Processes an Error message received over the socket.
        /// </summary>
        protected bool ProcessErrorMessage(ArraySegment<byte> messageChunk)
        {
            ServiceResult error;

            // read request buffer sizes.
            using (var decoder = new BinaryDecoder(messageChunk, Quotas.MessageContext))
            {
                ReadAndVerifyMessageTypeAndSize(decoder, TcpMessageType.Error, messageChunk.Count);

                error = ReadErrorMessageBody(decoder);
            }

            m_logger.UaSCClientLog33(ChannelId, error);

            // check if a handshake is in progress
            if (m_handshakeOperation != null)
            {
                m_handshakeOperation.Fault(error);
                OperationCompleted(m_handshakeOperation);
                return false;
            }

            // handle the fatal error.
            ForceReconnectCore(error);
            return false;
        }

        /// <summary>
        /// Sends an CloseSecureChannel request message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void SendCloseSecureChannelRequest(WriteOperation operation)
        {
            m_logger.UaSCClientLog34(ChannelId);

            // suppress reconnects if an error occurs.
            m_waitBetweenReconnects = Timeout.Infinite;

            // check for valid token.
            ChannelToken currentToken =
                CurrentToken ??
                throw ServiceResultException.Create(
                    StatusCodes.BadSecureChannelClosed,
                    "Channel{0}:Token missing to send close secure channel request on client channel.", Id);

            var request = new CloseSecureChannelRequest();
            request.RequestHeader.Timestamp = DateTime.UtcNow;

            // limits should never be exceeded sending a close message.

            // construct the message.
            BufferCollection? buffers = WriteSymmetricMessage(
                TcpMessageType.Close,
                operation.RequestId,
                currentToken,
                request,
                true,
                out _);

            // send the message.
            try
            {
                BeginWriteMessage(buffers, operation);
                buffers = null;
            }
            finally
            {
                buffers?.Release(BufferManager, "SendCloseSecureChannelRequest");
            }
        }

        /// <summary>
        /// Processes a response message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool ProcessResponseMessage(uint messageType, ArraySegment<byte> messageChunk)
        {
            m_logger.UaSCClientLog35(ChannelId);

            ArraySegment<byte> messageBody;

            uint requestId;

            uint sequenceNumber;
            try
            {
                // validate security on the message.
                messageBody = ReadSymmetricMessage(
                    messageChunk,
                    false,
                    out ChannelToken token,
                    out requestId,
                    out sequenceNumber);
            }
            catch (Exception e)
            {
                ForceReconnect(
                    ServiceResult.Create(
                        e,
                        StatusCodes.BadSecurityChecksFailed,
                        "Could not verify security on response."));
                return false;
            }

            // check if operation is still available.
            m_requests.TryGetValue(requestId, out WriteOperation? operation);

            // check for replay attacks.
            if (!VerifySequenceNumber(sequenceNumber, "ProcessResponseMessage"))
            {
                m_logger.InvalidResponseSequence(ChannelId, sequenceNumber);
                var error = new ServiceResult(StatusCodes.BadSequenceNumberInvalid);
                operation?.TryFault(requestId, true, error);
                ForceReconnect(error);
                return false;
            }
            if (operation == null)
            {
                return false;
            }

            BufferCollection? chunksToProcess = null;
            ArraySegment<byte> singleChunk = default;
            try
            {
                // check for an abort.
                if (TcpMessageType.IsAbort(messageType))
                {
                    // The abort is not message payload and remains owned until its error body has been decoded.
                    chunksToProcess = TakeSavedChunks();
                    chunksToProcess.Add(messageBody);

                    ServiceResult error;

                    // decode error reason.
                    using (var decoder = new BinaryDecoder(messageBody, Quotas.MessageContext))
                    {
                        error = ReadErrorMessageBody(decoder);
                    }

                    // report a fault.
                    operation.TryFault(requestId, true, error);
                    return true;
                }

                // check if it is necessary to wait for more chunks.
                if (!TcpMessageType.IsFinal(messageType))
                {
                    SaveIntermediateChunk(requestId, messageBody, false, gateHeld: false);
                    return true;
                }

                // get response: a response in one chunk, which most are, is decoded
                // from that chunk without a collection of the chunks.
                IServiceResponse? response;
                if (IsSingleChunkMessage(messageBody, isServerContext: false))
                {
                    singleChunk = messageBody;
                    response = DecodeMessage<IServiceResponse>(singleChunk, Quotas.MessageContext);
                }
                else
                {
                    chunksToProcess = GetSavedChunks(requestId, messageBody, false, gateHeld: false);
                    response = ParseResponse(chunksToProcess);
                }

                if (response == null)
                {
                    operation.TryFault(
                        requestId,
                        true,
                        ServiceResult.Create(StatusCodes.BadStructureMissing, "Could not parse response body."));
                    return true;
                }

                // is complete, unless the request ended meanwhile.
                operation.TryCompleteResponse(requestId, response);
                return true;
            }
            catch (Exception e)
            {
                // log a callstack to get a hint on where the decoder failed.
                m_logger.UaSCClientLog36(e);
                operation.TryFault(
                    requestId,
                    true,
                    ServiceResult.Create(
                        e,
                        StatusCodes.BadUnknownResponse,
                        "Unexpected error processing response."));
                return true;
            }
            finally
            {
                chunksToProcess?.Release(BufferManager, "ProcessResponseMessage");
                ReturnBuffer(singleChunk, "ProcessResponseMessage");
            }
        }

        private Uri? m_url;
        private Uri? m_via;
        private uint m_lastRequestId;
        private readonly ConcurrentDictionary<uint, WriteOperation> m_requests;

        /// <summary>
        /// Operations of finished requests, reused by later requests (see
        /// <see cref="RentOperation"/>); a slot is null when it holds none.
        /// </summary>
        private readonly WriteOperation?[] m_operationPool = new WriteOperation?[kOperationPoolSize];

        /// <summary>
        /// The most operations the pool keeps: enough for the requests a channel usually
        /// has outstanding at once; an operation released while the pool is full is left
        /// to the garbage collector.
        /// </summary>
        private const int kOperationPoolSize = 16;
        private WriteOperation? m_handshakeOperation;
        private ChannelToken? m_requestedToken;
        private ITimer? m_handshakeTimer;
        private readonly Lock m_timeoutLock = new();
        private ITimer? m_timeoutTimer;
        private long m_nextTimeoutScan = long.MaxValue;
        private bool m_reconnecting;
        // reconnects stay disabled before ConnectAsync, e.g. while a reverse
        // channel already receives.
        private int m_waitBetweenReconnects = Timeout.Infinite;
        private readonly IUaSCByteTransportFactory m_transportFactory;
        private int m_transportReceiveBufferSize;
        private readonly bool m_useHello2;
        private readonly int m_maxDataChunkSize;
        private readonly int m_minConnectionChunkSize;
        private readonly int m_maxConnectionChunkSize;
        private readonly string m_implementationString;
        private readonly TimerCallback m_startHandshake;
        private readonly AsyncCallback m_handshakeComplete;
        private List<QueuedOperation>? m_queuedOperations;
        private readonly ILogger m_logger;

        /// <summary>
        /// The activity source for service calls, resolved once: the
        /// GetActivitySource extension walks the stack to find the calling
        /// assembly, which is too expensive to repeat for every call.
        /// </summary>
        private ActivitySource CachedActivitySource => m_activitySource ??= m_telemetry.GetActivitySource();

        private ActivitySource? m_activitySource;
        private readonly ITelemetryContext m_telemetry;
        private byte[]? m_oscRequestSignature;
        private readonly MessageSecurityMode m_requestedSecurityMode;
        private readonly string? m_requestedSecurityPolicyUri;
    }

    /// <summary>
    /// Source-generated log messages for UaSCBinaryClientChannel.
    /// </summary>
    internal static partial class UaSCBinaryClientChannelLog
    {
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 0, Level = LogLevel.Information,
            Message = "CLIENTCHANNEL SOCKET CONNECTING to {Url} via {Proxy}: ChannelId={ChannelId}")]
        public static partial void UaSCClientLog0(
            this ILogger logger,
            [NetworkAddress] Uri url,
            [NetworkAddress] string? proxy,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 1, Level = LogLevel.Information,
            Message = "CLIENTCHANNEL SOCKET CONNECTING to {Url}: ChannelId={ChannelId}")]
        public static partial void UaSCClientLog1(
            this ILogger logger,
            [NetworkAddress] Uri url,
            uint channelId);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 2, Level = LogLevel.Information,
            Message = "CLIENTCHANNEL CONNECTED via {Url}: {RemoteEndpoint}, ChannelId={ChannelId}")]
        public static partial void UaSCClientLog2(
            this ILogger logger,
            [NetworkAddress] Uri url,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint,
            uint channelId);
#pragma warning restore LOGGEN036

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 3, Level = LogLevel.Error,
            Message = "CLIENTCHANNEL CONNECT FAILED via {Url}: {RemoteEndpoint}, ChannelId={ChannelId}")]
        public static partial void UaSCClientLog3(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] Uri url,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint,
            uint channelId);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 4, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Could not gracefully close the channel.")]
        public static partial void UaSCClientLog4(
            this ILogger logger,
            Exception? exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 5, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: BeginSendRequest()")]
        public static partial void UaSCClientLog5(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 6, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: SendHelloMessage()")]
        public static partial void UaSCClientLog6(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 7, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessAcknowledgeMessage()")]
        public static partial void UaSCClientLog7(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 8, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessOpenSecureChannelResponse()")]
        public static partial void UaSCClientLog8(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 9, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: Could not verify security on OpenSecureChannel response")]
        public static partial void UaSCClientLog9(
            this ILogger logger,
            Exception? exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 10, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Could not process OpenSecureChannelResponse")]
        public static partial void UaSCClientLog10(
            this ILogger logger,
            Exception? exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 11, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessResponseMessage")]
        public static partial void UaSCClientLog11(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 12, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessAcknowledgeMessage")]
        public static partial void UaSCClientLog12(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 13, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessErrorMessage")]
        public static partial void UaSCClientLog13(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 14, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessOpenSecureChannelResponse")]
        public static partial void UaSCClientLog14(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 15, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessResponseMessage (close)")]
        public static partial void UaSCClientLog15(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 16, Level = LogLevel.Warning,
            Message = "ChannelId {ChannelId}: Could not gracefully close the channel. Reason={ServiceResult}")]
        public static partial void UaSCClientLog16(
            this ILogger logger,
            uint channelId,
            ServiceResult serviceResult);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 17, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: Scheduled Handshake Starting: TokenId={TokenId}")]
        public static partial void UaSCClientLog17(
            this ILogger logger,
            uint channelId,
            uint? tokenId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 18, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: Attempting Renew Token Now: TokenId={TokenId}")]
        public static partial void UaSCClientLog18(
            this ILogger logger,
            uint channelId,
            uint? tokenId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 19, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: Attempting Reconnect Now.")]
        public static partial void UaSCClientLog19(this ILogger logger, uint channelId);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 20, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: CLIENTCHANNEL TRANSPORT CLOSED ON SCHEDULED HANDSHAKE: {RemoteEndpoint}")]
        public static partial void UaSCClientLog20(
            this ILogger logger,
            uint channelId,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint);
#pragma warning restore LOGGEN036

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 21, Level = LogLevel.Information,
            Message = "CLIENTCHANNEL TRANSPORT RECONNECTED: {RemoteEndpoint}, ChannelId={ChannelId}")]
        public static partial void UaSCClientLog21(
            this ILogger logger,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint,
            uint channelId);
#pragma warning restore LOGGEN036

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 22, Level = LogLevel.Error,
            Message = "CLIENTCHANNEL TRANSPORT RECONNECT FAILED: {RemoteEndpoint}, ChannelId={ChannelId}")]
        public static partial void UaSCClientLog22(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint,
            uint channelId);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 23, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Reconnect Failed.")]
        public static partial void UaSCClientLog23(
            this ILogger logger,
            Exception? exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 24, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: OnHandshakeComplete")]
        public static partial void UaSCClientLog24(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 25, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Handshake Failed")]
        public static partial void UaSCClientLog25(
            this ILogger logger,
            Exception? exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 26, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Cannot Recover Channel")]
        public static partial void UaSCClientLog26(this ILogger logger, uint channelId);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 27, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: CLIENTCHANNEL TRANSPORT CLOSED SHUTDOWN: {RemoteEndpoint}")]
        public static partial void UaSCClientLog27(
            this ILogger logger,
            uint channelId,
            [NetworkAddress] System.Net.EndPoint? remoteEndpoint);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 28, Level = LogLevel.Warning,
            Message = "ChannelId {ChannelId}: Force reconnect reason={ServiceResult}")]
        public static partial void UaSCClientLog28(
            this ILogger logger,
            uint channelId,
            ServiceResult serviceResult);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 29, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: Attempting Reconnect in {Delay} ms. Reason: {ServiceResult}")]
        public static partial void UaSCClientLog29(
            this ILogger logger,
            uint channelId,
            int delay,
            [SensitiveText] string serviceResult);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 30, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: Token Expiry {Expiration:HH:mm:ss.fff}, renewal scheduled " +
                "at {Renewal:HH:mm:ss.fff} in {Duration} ms.")]
        public static partial void UaSCClientLog30(
            this ILogger logger,
            uint channelId,
            DateTime expiration,
            DateTime renewal,
            int duration);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 31, Level = LogLevel.Debug,
            Message = "Could not remove requestId {RequestId} from list of pending operations.")]
        public static partial void UaSCClientLog31(this ILogger logger, uint requestId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 32, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: Close")]
        public static partial void UaSCClientLog32(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 33, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessErrorMessage({ServiceResult})")]
        public static partial void UaSCClientLog33(
            this ILogger logger,
            uint channelId,
            ServiceResult serviceResult);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 34, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: SendCloseSecureChannelRequest()")]
        public static partial void UaSCClientLog34(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 35, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: ProcessResponseMessage()")]
        public static partial void UaSCClientLog35(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 36, Level = LogLevel.Error,
            Message = "Unexpected error processing response.")]
        public static partial void UaSCClientLog36(
            this ILogger logger,
            Exception? exception);

        /// <summary>
        /// Reports a response sequence number rejected by the secure-channel sequence checks.
        /// </summary>
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryClientChannel + 37, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: BadSequenceNumberInvalid in response (sequence {SequenceNumber}).")]
        public static partial void InvalidResponseSequence(this ILogger logger, uint channelId, uint sequenceNumber);
    }
}
