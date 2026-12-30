// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Sends Service requests in the SessionlessInvoke envelope of OPC 10000-4 §6.3 over
    /// another channel, and returns the Service responses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The channel has namespace and server tables of its own. They start as a copy of those of
    /// the inner channel and grow by the URIs the Server uses, so an index in a response always
    /// has the same URI. Sessions can share the inner channel, and their indexes are those of
    /// the Server they are connected to, so its tables are left alone.
    /// </para>
    /// <para>
    /// Server index 0 is the Server itself, whatever its URI is, so its entry is empty. The URI in
    /// the tables of the inner channel or in the endpoint could be another one than the Server
    /// has. If the Server uses that URI for another Server, a node there would become a local one.
    /// </para>
    /// <para>
    /// The channel owns the inner channel.
    /// </para>
    /// </remarks>
    internal sealed class SessionlessInvokeChannel : ITransportChannel
    {
        /// <summary>
        /// Creates the channel.
        /// </summary>
        /// <param name="channel">The open channel to send the envelopes over.</param>
        /// <param name="options">How to invoke the Services.</param>
        /// <exception cref="ArgumentNullException"><paramref name="channel"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">The channel does not carry envelopes.</exception>
        public SessionlessInvokeChannel(ITransportChannel channel, SessionlessInvokeOptions? options = null)
        {
            m_channel = channel ?? throw new ArgumentNullException(nameof(channel));
            m_options = options ?? new SessionlessInvokeOptions();
            m_disposedToken = m_disposed.Token;

            EndpointDescription endpoint = channel.EndpointDescription;
            if (Profiles.IsHttpsOpenApi(endpoint.TransportProfileUri) ||
                Profiles.IsWssOpenApi(endpoint.TransportProfileUri))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The OpenAPI transports invoke Services without a Session and without an envelope.");
            }

            IServiceMessageContext context = channel.MessageContext;
            MessageContext = TransportChannelBinding.CopyContext(
                context,
                servers: new StringTable([string.Empty, .. context.ServerUris.ToArray().Skip(1)]));

            if (channel is ManagedTransportChannelLease lease)
            {
                m_lease = lease;
                m_connection = new SessionlessInvokeConnection(lease.TrackConnection());
            }
            else if (channel is IManagedTransportChannel managed)
            {
                managed.StateChanged += OnStateChanged;
            }
        }

        /// <inheritdoc/>
        public TransportChannelFeatures SupportedFeatures => m_channel.SupportedFeatures;

        /// <inheritdoc/>
        public EndpointDescription EndpointDescription => m_channel.EndpointDescription;

        /// <inheritdoc/>
        public EndpointConfiguration EndpointConfiguration => m_channel.EndpointConfiguration;

        /// <inheritdoc/>
        public byte[] ChannelThumbprint => m_channel.ChannelThumbprint;

        /// <inheritdoc/>
        public byte[] ClientChannelCertificate => m_channel.ClientChannelCertificate;

        /// <inheritdoc/>
        public byte[] ServerChannelCertificate => m_channel.ServerChannelCertificate;

        /// <summary>
        /// The context with the tables the indexes in requests and responses refer to.
        /// </summary>
        public IServiceMessageContext MessageContext { get; }

        /// <inheritdoc/>
        public int OperationTimeout
        {
            get => m_channel.OperationTimeout;
            set => m_channel.OperationTimeout = value;
        }

        /// <inheritdoc/>
        public async ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection = null,
            CancellationToken ct = default)
        {
            // The Server may have been restarted. The old connection can still answer until the
            // new one is there, so no tables are kept meanwhile.
            Interlocked.Increment(ref m_reconnects);
            OnConnectionLost();
            try
            {
                if (m_channel is IManagedTransportChannel)
                {
                    await m_channel.ReconnectAsync(connection, ct).ConfigureAwait(false);
                    return;
                }
                Hold();
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, m_disposedToken);
                    await m_channel.ReconnectAsync(connection, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException e)
                    when (m_disposedToken.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecureChannelClosed,
                        e,
                        "The client was disposed while its channel was connected again.");
                }
                finally
                {
                    Release();
                }
            }
            finally
            {
                // The tables that were read meanwhile can be those of the old connection. They are
                // outdated before any tables can be used again.
                OnConnectionLost();
                Interlocked.Decrement(ref m_reconnects);
            }
        }

        /// <inheritdoc/>
        public ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            CancellationToken ct = default)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (!request.TypeId.TryGetValue(out uint serviceId) ||
                !SessionlessInvokeRequest.IsSessionlessService(serviceId))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadServiceUnsupported,
                    "{0} cannot be sent without a Session.",
                    request.GetType().Name);
            }
            request.RequestHeader ??= new RequestHeader();
            if (!request.RequestHeader.AuthenticationToken.IsNull && !IsEncrypted(EndpointDescription))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityModeInsufficient,
                    "The access token is not sent over a channel without encryption.");
            }

            // An index means what it does now. This call and others append URIs to the tables.
            var defined = new DefinedIndexes(
                MessageContext.NamespaceUris.Count,
                MessageContext.ServerUris.Count);
            return m_options.UseUrisVersion
                ? InvokeWithVersionAsync(request, serviceId, defined, ct)
                : InvokeWithUrisAsync(request, serviceId, defined, ct);
        }

        /// <inheritdoc/>
        public async ValueTask CloseAsync(CancellationToken ct = default)
        {
            if (m_channel is IManagedTransportChannel)
            {
                await m_channel.CloseAsync(ct).ConfigureAwait(false);
                return;
            }
            Hold();
            try
            {
                await m_channel.CloseAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                Release();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_isDisposed, 1) != 0)
            {
                return;
            }
            if (m_lease == null && m_channel is IManagedTransportChannel managed)
            {
                managed.StateChanged -= OnStateChanged;
            }
            // Ends a reconnect, the read of the tables and the calls that wait for it. The inner
            // channel does not end a read if others use its connection as well.
            m_disposed.Cancel();
            Release();
            m_disposed.Dispose();
        }

        /// <summary>
        /// Keeps the inner channel until <see cref="Release"/> is called. A channel that is no lease
        /// of a channel manager can hold its lock while it waits for the Server, and its Dispose
        /// waits for the lock.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The channel is disposed.</exception>
        private void Hold()
        {
            int holds = Volatile.Read(ref m_holds);
            while (holds > 0)
            {
                int seen = Interlocked.CompareExchange(ref m_holds, holds + 1, holds);
                if (seen == holds)
                {
                    return;
                }
                holds = seen;
            }
            throw new ObjectDisposedException(nameof(SessionlessInvokeChannel));
        }

        /// <summary>
        /// Disposes the inner channel if this channel is disposed and nothing else holds it.
        /// </summary>
        private void Release()
        {
            if (Interlocked.Decrement(ref m_holds) == 0)
            {
                m_channel.Dispose();
            }
        }

        /// <summary>
        /// Every change of the state means that the channel had, has or gets another connection. Only
        /// for channels of another channel manager: the event can be missed, so the lease of a
        /// <see cref="ClientChannelManager"/> is asked for its connection instead.
        /// </summary>
        private void OnStateChanged(IManagedTransportChannel channel, ChannelStateChange change)
        {
            OnConnectionLost();
        }

        /// <summary>
        /// Makes the tables of the Server outdated, also those that are being read: a Server that
        /// starts again could use their version for others.
        /// </summary>
        private void OnConnectionLost()
        {
            SessionlessInvokeConnection.Replace(ref m_connection, m_lease?.TrackConnection());
        }

        /// <summary>
        /// Returns the token for the connection the channel has now.
        /// </summary>
        private SessionlessInvokeConnection GetConnection()
        {
            SessionlessInvokeConnection connection = Volatile.Read(ref m_connection);
            if (!connection.IsLost)
            {
                return connection;
            }
            // a lease does not tell when it has another connection, so the token is still the old one
            OnConnectionLost();
            return Volatile.Read(ref m_connection);
        }

        /// <summary>
        /// Whether nobody but the Server can read what is sent over a channel to the endpoint.
        /// </summary>
        internal static bool IsEncrypted(EndpointDescription endpoint)
        {
            if (!Uri.TryCreate(endpoint.EndpointUrl, UriKind.Absolute, out Uri? url))
            {
                return false;
            }

            // The profile selects the transport, and the URL selects whether it uses TLS.
            string scheme = TransportProfileIdentity.GetUriScheme(endpoint.TransportProfileUri, url);
            if ((IsTlsScheme(scheme) || scheme == TransportProfileIdentity.UriSchemeOpcWssJson) &&
                IsTlsScheme(url.Scheme))
            {
                return true;
            }

            // Without TLS only a secure conversation encrypts the messages. Only these transports
            // have one, whatever the SecurityMode of the endpoint is. A ws URL needs the profile:
            // it does not tell whether the messages on the WebSocket are UA binary or plain JSON.
            return scheme is Utils.UriSchemeOpcTcp or Utils.UriSchemeOpcWss &&
                endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                !string.IsNullOrEmpty(endpoint.SecurityPolicyUri) &&
                endpoint.SecurityPolicyUri != SecurityPolicies.None;

            // Compares the whole scheme: a custom transport can have one that only starts like these.
            static bool IsTlsScheme(string value)
            {
                return value is
                    Utils.UriSchemeHttps or
                    Utils.UriSchemeOpcHttps or
                    Utils.UriSchemeWss or
                    Utils.UriSchemeOpcWss;
            }
        }

        /// <summary>
        /// Invokes the Service with the URIs of the indexes in the message. That is right for
        /// every Server and every connection.
        /// </summary>
        private ValueTask<IServiceResponse> InvokeWithUrisAsync(
            IServiceRequest request,
            uint serviceId,
            DefinedIndexes defined,
            CancellationToken ct)
        {
            // there is always a response, because no tables are used that can be outdated
            return InvokeAsync(request, serviceId, GetUris(request, defined), ct)!;
        }

        /// <summary>
        /// Invokes the Service with the indexes of the version of the Server's tables that was
        /// read last. Reads the tables again if they are outdated.
        /// </summary>
        private async ValueTask<IServiceResponse> InvokeWithVersionAsync(
            IServiceRequest request,
            uint serviceId,
            DefinedIndexes defined,
            CancellationToken ct)
        {
            IServiceResponse? refusal = null;
            uint refusedVersion = 0;
            for (int attempt = 0; attempt < kMaxAttempts; attempt++)
            {
                (ServerTables? tables, ServiceFault? fault) = await GetServerTablesAsync(request, ct)
                    .ConfigureAwait(false);
                if (tables == null)
                {
                    return refusal ?? fault!;
                }
                if (tables.Version == 0)
                {
                    break;
                }
                if (refusal != null && tables.Version == refusedVersion)
                {
                    // the request is invalid for another reason
                    return refusal;
                }

                IServiceResponse? response = await InvokeAsync(
                    request, serviceId, GetUris(tables, defined), ct).ConfigureAwait(false);
                if (response == null)
                {
                    // the connection was lost before the request was sent over it
                    continue;
                }
                if (!IsVersionRefused(response))
                {
                    return response;
                }

                // The version can be outdated. A Server has not executed the request then, but the
                // status does not say so, and the version can also have changed since it executed
                // the request. So only a request without side effects is repeated, and only once.
                Forget(tables);
                if (refusal != null || !ManagedTransportChannelLease.IsIdempotentRequest(request))
                {
                    return response;
                }
                refusal = response;
                refusedVersion = tables.Version;
            }

            // The Server has no version, or the connection is lost again and again.
            return await InvokeWithUrisAsync(request, serviceId, defined, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the Server can have refused a request because its urisVersion is not the
        /// current one. OPC 10000-4 §6.3.2 has Bad_VersionTimeInvalid for it, which has no value,
        /// so a Server can only answer with Bad_InvalidArgument, which has other reasons as well.
        /// </summary>
        private static bool IsVersionRefused(IServiceResponse response)
        {
            return response is ServiceFault { ResponseHeader: { } header } &&
                header.ServiceResult.CodeBits == StatusCodes.BadInvalidArgument;
        }

        /// <summary>
        /// Invokes the Service.
        /// </summary>
        /// <param name="request">The request of the Service.</param>
        /// <param name="serviceId">The identifier of the DataType of the request.</param>
        /// <param name="uris">What the indexes in the message refer to.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The response; <c>null</c> if the tables <paramref name="uris"/> refers to are
        /// outdated and the request was not sent.</returns>
        /// <exception cref="ServiceResultException">The response has no envelope.</exception>
        private async ValueTask<IServiceResponse?> InvokeAsync(
            IServiceRequest request,
            uint serviceId,
            MessageUris uris,
            CancellationToken ct)
        {
            ServerTables? tables = uris.Tables;
            var body = new SessionlessInvokeBody(
                request,
                MessageContext,
                uris.NamespaceMappings,
                uris.ServerMappings,
                tables?.Connection,
                uris.Defined.Namespaces,
                uris.Defined.Servers);
            var envelope = new SessionlessInvokeRequest
            {
                UrisVersion = tables?.Version ?? 0,
                NamespaceUris = uris.NamespaceUris,
                ServerUris = uris.ServerUris,
                LocaleIds = m_options.LocaleIds!,
                ServiceId = serviceId,
                Request = body
            };

            IServiceResponse message;
            try
            {
                message = await m_channel.SendRequestAsync(envelope, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException) when (body.IsOutdated)
            {
                return null;
            }
            catch (ServiceResultException) when (tables != null && body.IsNotEncodable)
            {
                // Nothing was sent. The request can have a body the client cannot decode, so that
                // the indexes in it cannot be translated to those of the Server. They need no
                // translation if the request lists the URIs of the client.
                return await InvokeWithUrisAsync(request, serviceId, uris.Defined, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException) when (body.IsNotEncodable)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The caller gave up, which says nothing about the connection. A channel that
                // closes it then gets another one only when it reconnects, and reports that.
                throw;
            }
            catch
            {
                // not every channel reports that it lost its connection
                OnConnectionLost();
                throw;
            }

            if (message is ServiceFault)
            {
                // a fault is sent without the envelope
                return message;
            }
            if (message is not SessionlessInvokeResponse response)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadUnknownResponse,
                    "The Server answered a SessionlessInvoke request with {0}.",
                    message?.GetType().Name ?? "nothing");
            }

            IndexMappings mappings;
            if (tables != null && response.NamespaceUris.Count == 0 && response.ServerUris.Count == 0)
            {
                mappings = tables.GetResponseMappings(MessageContext);
            }
            else
            {
                if (tables != null)
                {
                    // The Server accepted the version, but a table changed while the Service ran.
                    // The response can use an index that is not in the tables with that version, so
                    // it lists the URIs of both. An empty list is a table with index 0 only.
                    Forget(tables);
                }
                mappings = new IndexMappings(
                    MessageContext.NamespaceUris.CreateIndexMapping(response.NamespaceUris, append: true),
                    MessageContext.ServerUris.CreateIndexMapping(response.ServerUris, append: true));
            }
            try
            {
                return response.DecodeBody(
                    MessageContext,
                    mappings.Namespaces,
                    mappings.Servers,
                    appendUris: true);
            }
            catch (Exception e) when (e is not ServiceResultException)
            {
                // The JSON decoder reports an invalid string like this. The inner channel handles
                // that for the messages it decodes.
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    e,
                    "The response in the envelope cannot be decoded.");
            }
        }

        /// <summary>
        /// Drops tables whose version can be outdated, so that they are read again for the next
        /// request.
        /// </summary>
        private void Forget(ServerTables tables)
        {
            Interlocked.CompareExchange(ref m_serverTables, null, tables);
        }

        /// <summary>
        /// Lists the URIs of the indexes a request can use, or only those it does use if there
        /// are more than a Server accepts. No others are listed, because an undecoded body can
        /// have an index that is not defined.
        /// </summary>
        private MessageUris GetUris(IServiceRequest request, DefinedIndexes defined)
        {
            // the tables only grow, so the first entries are those of the start of the call
            ArrayOf<string?> namespaceUris = WithoutIndexZero(MessageContext.NamespaceUris, defined.Namespaces);
            ArrayOf<string?> serverUris = WithoutIndexZero(MessageContext.ServerUris, defined.Servers);
            if (namespaceUris.Count <= SessionlessInvokeRequest.MaxUris &&
                serverUris.Count <= SessionlessInvokeRequest.MaxUris)
            {
                return new MessageUris(defined, namespaceUris, serverUris);
            }

            bool[] usedNamespaces = new bool[namespaceUris.Count + 1];
            bool[] usedServers = new bool[serverUris.Count + 1];
            BinaryEncoder.FindIndexes(request, MessageContext, usedNamespaces, usedServers);
            return new MessageUris(
                defined,
                Select(namespaceUris, usedNamespaces, out ushort[] namespaceMappings),
                Select(serverUris, usedServers, out ushort[] serverMappings),
                namespaceMappings,
                serverMappings);
        }

        /// <summary>
        /// Refers to the tables of the Server by their version. There are mappings also if the
        /// Server has the same tables as this channel: an index that neither of them defines has
        /// to be sent as unknown, because the Server could define it later. The mappings have all
        /// indexes, not only the defined ones: a structure in the request can have a type in a
        /// namespace this channel knows only since it has read the tables.
        /// </summary>
        private MessageUris GetUris(ServerTables tables, DefinedIndexes defined)
        {
            IndexMappings mappings = tables.GetRequestMappings(MessageContext);
            return new MessageUris(defined, [], [], mappings.Namespaces, mappings.Servers, tables);
        }

        /// <summary>
        /// Selects the URIs whose index is used.
        /// </summary>
        /// <param name="uris">The URIs of the indexes 1, 2, ….</param>
        /// <param name="used">Whether an index is used.</param>
        /// <param name="mappings">The index in the result for each index.</param>
        private static ArrayOf<string?> Select(ArrayOf<string?> uris, bool[] used, out ushort[] mappings)
        {
            var selected = new List<string?>();
            mappings = new ushort[used.Length];
            for (int ii = 1; ii < used.Length; ii++)
            {
                if (used[ii])
                {
                    selected.Add(uris[ii - 1]);
                }
                mappings[ii] = used[ii] ? (ushort)selected.Count : IndexMapping.Unknown;
            }
            return selected.ToArray();
        }

        /// <summary>
        /// Returns the NamespaceArray and the ServerArray of the Server with their version. Reads
        /// them if none were read on this connection.
        /// </summary>
        /// <param name="request">The request that needs the tables.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The tables, or the fault the Server answered with.</returns>
        private async ValueTask<(ServerTables?, ServiceFault?)> GetServerTablesAsync(
            IServiceRequest request,
            CancellationToken ct)
        {
            if (m_serverTables is { Connection.IsLost: false } current)
            {
                return (current, null);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, m_disposedToken);
            try
            {
                return await ReadServerTablesAsync(request, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
                when (m_disposedToken.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecureChannelClosed,
                    e,
                    "The client was disposed while the tables of the Server were read.");
            }
        }

        /// <summary>
        /// Reads the tables of the Server, unless another call reads them meanwhile.
        /// </summary>
        /// <inheritdoc cref="GetServerTablesAsync"/>
        private async ValueTask<(ServerTables?, ServiceFault?)> ReadServerTablesAsync(
            IServiceRequest request,
            CancellationToken ct)
        {
            await m_readLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                for (int attempt = 0; attempt < kMaxAttempts; attempt++)
                {
                    // another call can have read them meanwhile
                    if (m_serverTables is { Connection.IsLost: false } tables)
                    {
                        return (tables, null);
                    }

                    SessionlessInvokeConnection connection = GetConnection();
                    IServiceResponse response;
                    try
                    {
                        // the request uses no index but 0, so it lists no URIs
                        response = (await InvokeAsync(
                            CreateReadRequest(request.RequestHeader),
                            DataTypes.ReadRequest,
                            new MessageUris(new DefinedIndexes(1, 1), [], []),
                            ct).ConfigureAwait(false))!;
                    }
                    catch (ServiceResultException e) when (
                        IsReadLimitExceeded(e.StatusCode) ||
                        (e.InnerResult is { } reason && IsReadLimitExceeded(reason.StatusCode)))
                    {
                        // There is no fault if the Server aborts a response that is too long, or if
                        // the channel refuses it. The channel can have closed its connection then. A
                        // managed channel gets another one for the next request.
                        return (DoNotReadServerTables(), null);
                    }
                    if (IsReadLimitExceeded(response.ResponseHeader.ServiceResult))
                    {
                        return (DoNotReadServerTables(), null);
                    }
                    if (response is not ReadResponse read ||
                        StatusCode.IsBad(read.ResponseHeader.ServiceResult))
                    {
                        return (null, new ServiceFault { ResponseHeader = response.ResponseHeader });
                    }

                    // Tables that are published after the connection was lost are not used.
                    if (!connection.IsLost && Volatile.Read(ref m_reconnects) == 0)
                    {
                        tables = ServerTables.Create(connection, read.Results);
                        m_serverTables = tables;
                        return (tables, null);
                    }
                }
                return (ServerTables.CreateWithoutVersion(GetConnection()), null);
            }
            finally
            {
                m_readLock.Release();
            }
        }

        /// <summary>
        /// Makes all requests list their URIs, which the Server can still accept. The tables are
        /// not read again, also not on another connection: a channel can close its connection, which
        /// Sessions can use as well, when a response is too long.
        /// </summary>
        private ServerTables DoNotReadServerTables()
        {
            // nobody loses this connection
            var tables = ServerTables.CreateWithoutVersion(new SessionlessInvokeConnection());
            m_serverTables = tables;
            return tables;
        }

        /// <summary>
        /// Whether the tables cannot be read because of a limit: the Server can allow fewer nodes
        /// in one Read, or its tables can be longer than a response. The WebSocket channel with the
        /// JSON encoding and the decoders have a status of their own for that.
        /// </summary>
        private static bool IsReadLimitExceeded(StatusCode serviceResult)
        {
            return serviceResult.CodeBits == StatusCodes.BadTooManyOperations ||
                serviceResult.CodeBits == StatusCodes.BadResponseTooLarge ||
                serviceResult.CodeBits == StatusCodes.BadEncodingLimitsExceeded;
        }

        /// <summary>
        /// Creates the request that reads the tables of the Server and their version. They are
        /// read in one call, so that they belong together: OPC 10000-5 §6.3.1 makes the Server
        /// responsible for consistent values. The version is the first one, so that a Server that
        /// still changes a table in between returns a version that is too old, which it refuses.
        /// </summary>
        private static ReadRequest CreateReadRequest(RequestHeader header)
        {
            return new ReadRequest
            {
                RequestHeader = new RequestHeader
                {
                    AuthenticationToken = header.AuthenticationToken,
                    Timestamp = DateTime.UtcNow,
                    RequestHandle = ClientBase.NewSharedRequestHandle(),
                    AuditEntryId = header.AuditEntryId,
                    TimeoutHint = header.TimeoutHint
                },
                MaxAge = 0,
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead =
                [
                    new ReadValueId
                    {
                        NodeId = VariableIds.Server_UrisVersion,
                        AttributeId = Attributes.Value
                    },
                    new ReadValueId
                    {
                        NodeId = VariableIds.Server_NamespaceArray,
                        AttributeId = Attributes.Value
                    },
                    new ReadValueId
                    {
                        NodeId = VariableIds.Server_ServerArray,
                        AttributeId = Attributes.Value
                    }
                ]
            };
        }

        private static ArrayOf<string?> WithoutIndexZero(StringTable table, int count = int.MaxValue)
        {
            string?[] uris = table.ToArray();
            count = Math.Min(count, uris.Length);
            return count > 1 ? uris.AsSpan(1, count - 1).ToArray() : [];
        }

        /// <summary>
        /// The index in one pair of tables for each index in another one.
        /// </summary>
        /// <param name="Namespaces">The namespace indexes.</param>
        /// <param name="Servers">The server indexes.</param>
        private sealed record IndexMappings(ushort[] Namespaces, ushort[] Servers);

        /// <summary>
        /// The tables of the Server at one version, with the mappings between them and the tables
        /// of the channel. The tables can be long, so the mappings are not created for every call.
        /// </summary>
        private sealed class ServerTables
        {
            private ServerTables(
                SessionlessInvokeConnection connection,
                uint version,
                StringTable namespaces,
                StringTable servers)
            {
                Connection = connection;
                Version = version;
                m_namespaces = namespaces;
                m_servers = servers;
            }

            /// <summary>
            /// The connection the tables were read on.
            /// </summary>
            public SessionlessInvokeConnection Connection { get; }

            /// <summary>
            /// The version of the tables; 0 if the Server has none.
            /// </summary>
            public uint Version { get; }

            /// <summary>
            /// Returns the index of the Server for each index of the channel. A server index can
            /// become 0: the entry 0 of the ServerArray is the URI of the Server itself.
            /// </summary>
            /// <param name="context">The context of the channel.</param>
            public IndexMappings GetRequestMappings(IServiceMessageContext context)
            {
                // A table that gets another URI from here on has another version for the next call.
                (long, long) versions = (context.NamespaceUris.Version, context.ServerUris.Version);
                if (m_requestMappings is { } current && current.Versions == versions)
                {
                    return current.Mappings;
                }
                var mappings = new IndexMappings(
                    m_namespaces.CreateIndexMapping(WithoutIndexZero(context.NamespaceUris)),
                    m_servers.CreateIndexMapping(WithoutIndexZero(context.ServerUris)));
                m_requestMappings = new VersionedMappings(versions, mappings);
                return mappings;
            }

            /// <summary>
            /// Returns the index of the channel for each index of the Server. The channel gets the
            /// URIs it does not have. Its indexes stay the same then, whatever URI it gets later,
            /// unless the caller replaces a table.
            /// </summary>
            /// <param name="context">The context of the channel.</param>
            public IndexMappings GetResponseMappings(IServiceMessageContext context)
            {
                (long, long) epochs = (context.NamespaceUris.MappingEpoch, context.ServerUris.MappingEpoch);
                if (m_responseMappings is { } current && current.Versions == epochs)
                {
                    return current.Mappings;
                }
                var mappings = new IndexMappings(
                    context.NamespaceUris.CreateIndexMapping(WithoutIndexZero(m_namespaces), append: true),
                    context.ServerUris.CreateIndexMapping(WithoutIndexZero(m_servers), append: true));
                m_responseMappings = new VersionedMappings(epochs, mappings);
                return mappings;
            }

            /// <summary>
            /// Creates the tables from the values of UrisVersion, NamespaceArray and ServerArray.
            /// </summary>
            public static ServerTables Create(SessionlessInvokeConnection connection, ArrayOf<DataValue> values)
            {
                return values.Count == 3 &&
                    StatusCode.IsGood(values[0].StatusCode) &&
                    StatusCode.IsGood(values[1].StatusCode) &&
                    StatusCode.IsGood(values[2].StatusCode) &&
                    values[0].WrappedValue.TryGetValue(out uint version) &&
                    values[1].WrappedValue.TryGetValue(out ArrayOf<string> namespaceUris) &&
                    values[2].WrappedValue.TryGetValue(out ArrayOf<string> serverUris)
                    ? new ServerTables(
                        connection,
                        version,
                        new StringTable(namespaceUris.ToArray() ?? []),
                        new StringTable(serverUris.ToArray() ?? []))
                    : CreateWithoutVersion(connection);
            }

            /// <summary>
            /// Creates tables that no request can refer to.
            /// </summary>
            public static ServerTables CreateWithoutVersion(SessionlessInvokeConnection connection)
            {
                return new ServerTables(connection, 0, new StringTable(), new StringTable());
            }

            /// <summary>
            /// Mappings for the tables of the channel with these versions, or mapping epochs.
            /// </summary>
            private sealed record VersionedMappings(
                (long Namespaces, long Servers) Versions,
                IndexMappings Mappings);

            private readonly StringTable m_namespaces;
            private readonly StringTable m_servers;
            private volatile VersionedMappings? m_requestMappings;
            private volatile VersionedMappings? m_responseMappings;
        }

        /// <summary>
        /// The indexes the request of a call can use: those in the tables of this channel when the
        /// call started. Another index is sent as an unknown one, also if a table gets it before the
        /// request is encoded, because the caller cannot have meant the URI it has then.
        /// </summary>
        /// <param name="Namespaces">The number of namespace indexes.</param>
        /// <param name="Servers">The number of server indexes.</param>
        private readonly record struct DefinedIndexes(int Namespaces, int Servers);

        /// <summary>
        /// What the namespace and server indexes in a message refer to.
        /// </summary>
        /// <param name="Defined">The indexes the request can use.</param>
        /// <param name="NamespaceUris">The namespace URIs of the indexes 1, 2, ….</param>
        /// <param name="ServerUris">The server URIs of the indexes 1, 2, ….</param>
        /// <param name="NamespaceMappings">The namespace index in the message for each index of
        /// this channel; <c>null</c> if the lists have all of them, in the same order.</param>
        /// <param name="ServerMappings">The server index in the message for each index of this
        /// channel, like <paramref name="NamespaceMappings"/>.</param>
        /// <param name="Tables">The tables of the Server the message refers to by their version;
        /// <c>null</c> if the message lists the URIs.</param>
        private readonly record struct MessageUris(
            DefinedIndexes Defined,
            ArrayOf<string?> NamespaceUris,
            ArrayOf<string?> ServerUris,
            ushort[]? NamespaceMappings = null,
            ushort[]? ServerMappings = null,
            ServerTables? Tables = null);

        /// <summary>
        /// How often the tables are read, or a request is prepared, for one call while the
        /// connection is lost again and again.
        /// </summary>
        private const int kMaxAttempts = 3;

        private readonly ITransportChannel m_channel;
        // the inner channel if it is one of a ClientChannelManager, which can tell whether its
        // connection is still the same
        private readonly ManagedTransportChannelLease? m_lease;
        private readonly SessionlessInvokeOptions m_options;
        // CA2213: a call can still hold or wait for the lock when the channel is disposed, and
        // would never end or fail to release it. The lock has nothing to free, because its
        // AvailableWaitHandle is not used.
#pragma warning disable CA2213
        private readonly SemaphoreSlim m_readLock = new(1, 1);
#pragma warning restore CA2213
        private readonly CancellationTokenSource m_disposed = new();
        private readonly CancellationToken m_disposedToken;
        private int m_isDisposed;
        // one for this channel until it is disposed, and one for every operation that uses the
        // inner channel's lock
        private int m_holds = 1;
        private volatile ServerTables? m_serverTables;
        private SessionlessInvokeConnection m_connection = new();
        private int m_reconnects;
    }
}
