// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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

            EndpointDescription endpoint = channel.EndpointDescription;
            if (Profiles.IsHttpsOpenApi(endpoint.TransportProfileUri) ||
                Profiles.IsWssOpenApi(endpoint.TransportProfileUri))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The OpenAPI transports invoke Services without a Session and without an envelope.");
            }

            IServiceMessageContext context = channel.MessageContext;
            string[] serverUris = context.ServerUris.ToArray();
            if (serverUris.Length == 0)
            {
                // index 0 is always the Server itself, whether its URI is known or not
                serverUris = [endpoint.Server?.ApplicationUri ?? string.Empty];
            }
            MessageContext = TransportChannelBinding.CopyContext(
                context,
                servers: new StringTable(serverUris));

            if (channel is IManagedTransportChannel managed)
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
        public ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection = null,
            CancellationToken ct = default)
        {
            // the Server may have been restarted
            m_serverTables = null;
            return m_channel.ReconnectAsync(connection, ct);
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

            return m_options.UseUrisVersion
                ? InvokeWithVersionAsync(request, serviceId, ct)
                : InvokeAsync(request, serviceId, null, ct);
        }

        /// <inheritdoc/>
        public ValueTask CloseAsync(CancellationToken ct = default)
        {
            return m_channel.CloseAsync(ct);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_channel is IManagedTransportChannel managed)
            {
                managed.StateChanged -= OnStateChanged;
            }
            m_channel.Dispose();
            m_readLock.Dispose();
        }

        /// <summary>
        /// Drops the tables when the connection is lost: a Server that starts again could use
        /// their version for others.
        /// </summary>
        private void OnStateChanged(IManagedTransportChannel channel, ChannelStateChange change)
        {
            if (change.NewState != ChannelState.Ready)
            {
                m_serverTables = null;
            }
        }

        /// <summary>
        /// Whether nobody but the Server can read what is sent over a channel to the endpoint.
        /// </summary>
        private static bool IsEncrypted(EndpointDescription endpoint)
        {
            if (endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                !string.IsNullOrEmpty(endpoint.SecurityPolicyUri) &&
                endpoint.SecurityPolicyUri != SecurityPolicies.None)
            {
                return true;
            }
            string url = endpoint.EndpointUrl ?? string.Empty;
            return Utils.IsUriHttpsScheme(url) || Utils.IsUriWssScheme(url);
        }

        /// <summary>
        /// Invokes the Service with the indexes of the version of the Server's tables that was
        /// read last. When the Server refuses the version, reads them again and repeats the call
        /// once: the Server has not executed it.
        /// </summary>
        private async ValueTask<IServiceResponse> InvokeWithVersionAsync(
            IServiceRequest request,
            uint serviceId,
            CancellationToken ct)
        {
            ServerTables? tables = m_serverTables;
            if (tables == null)
            {
                (tables, ServiceFault? fault) = await ReadServerTablesAsync(null, request, ct)
                    .ConfigureAwait(false);
                if (tables == null)
                {
                    return fault!;
                }
            }

            IServiceResponse response = await InvokeAsync(request, serviceId, tables, ct).ConfigureAwait(false);
            if (tables.Version == 0 || !IsVersionRefused(response))
            {
                return response;
            }

            // The same status is used for requests that are invalid for another reason.
            (ServerTables? current, _) = await ReadServerTablesAsync(tables, request, ct).ConfigureAwait(false);
            return current == null || current.Version == tables.Version
                ? response
                : await InvokeAsync(request, serviceId, current, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the Server refused a request because its urisVersion is not the current one.
        /// OPC 10000-4 §6.3.2 has Bad_VersionTimeInvalid for it, which has no value, so a Server
        /// can only answer with Bad_InvalidArgument.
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
        /// <param name="tables">The tables of the Server the message refers to by their version;
        /// <c>null</c>, or tables without a version, to list the URIs in the message.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <exception cref="ServiceResultException">The response has no envelope.</exception>
        private async ValueTask<IServiceResponse> InvokeAsync(
            IServiceRequest request,
            uint serviceId,
            ServerTables? tables,
            CancellationToken ct)
        {
            if (tables?.Version == 0)
            {
                tables = null;
            }

            // The tables only grow, so all indexes in the request are among these.
            ArrayOf<string?> namespaceUris = WithoutIndexZero(MessageContext.NamespaceUris);
            ArrayOf<string?> serverUris = WithoutIndexZero(MessageContext.ServerUris);
            var envelope = new SessionlessInvokeRequest
            {
                UrisVersion = tables?.Version ?? 0,
                NamespaceUris = tables == null ? namespaceUris : [],
                ServerUris = tables == null ? serverUris : [],
                LocaleIds = m_options.LocaleIds!,
                ServiceId = serviceId,
                Request = new SessionlessInvokeBody(
                    request,
                    MessageContext,
                    tables?.Namespaces.CreateIndexMapping(namespaceUris),
                    tables?.Servers.CreateIndexMapping(serverUris))
            };

            IServiceResponse message = await m_channel.SendRequestAsync(envelope, ct).ConfigureAwait(false);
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

            return response.DecodeBody(
                MessageContext,
                MapIndexes(
                    MessageContext.NamespaceUris,
                    tables == null ? response.NamespaceUris : WithoutIndexZero(tables.Namespaces)),
                MapIndexes(
                    MessageContext.ServerUris,
                    tables == null ? response.ServerUris : WithoutIndexZero(tables.Servers)),
                appendUris: true);
        }

        /// <summary>
        /// Reads the NamespaceArray and the ServerArray of the Server with their version, or
        /// returns those another call read meanwhile.
        /// </summary>
        /// <param name="outdated">The tables the caller has.</param>
        /// <param name="request">The request that needs the tables.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The tables, or the fault the Server answered with.</returns>
        private async ValueTask<(ServerTables?, ServiceFault?)> ReadServerTablesAsync(
            ServerTables? outdated,
            IServiceRequest request,
            CancellationToken ct)
        {
            await m_readLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ServerTables? tables = m_serverTables;
                if (tables != null && !ReferenceEquals(tables, outdated))
                {
                    return (tables, null);
                }

                IServiceResponse response = await InvokeAsync(
                    CreateReadRequest(request.RequestHeader),
                    DataTypes.ReadRequest,
                    null,
                    ct).ConfigureAwait(false);
                if (response is not ReadResponse read || StatusCode.IsBad(read.ResponseHeader.ServiceResult))
                {
                    return (null, new ServiceFault { ResponseHeader = response.ResponseHeader });
                }

                tables = ServerTables.Create(read.Results);
                m_serverTables = tables;
                return (tables, null);
            }
            finally
            {
                m_readLock.Release();
            }
        }

        /// <summary>
        /// Creates the request that reads the tables of the Server and their version. They are
        /// read in one call, so that they belong together.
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

        /// <summary>
        /// Returns the index in <paramref name="table"/> for each index of a list of URIs, and
        /// appends the URIs it does not have.
        /// </summary>
        /// <param name="table">The table of this channel.</param>
        /// <param name="uris">The URIs of the indexes 1, 2, ….</param>
        private static ushort[] MapIndexes(StringTable table, ArrayOf<string?> uris)
        {
            ushort[] mapping = table.CreateIndexMapping(uris);
            for (int ii = 0; ii < uris.Count; ii++)
            {
                if (mapping[ii + 1] == IndexMapping.Unknown && uris[ii] is { Length: > 0 } uri)
                {
                    mapping[ii + 1] = table.GetIndexOrAppend(uri);
                }
            }
            return mapping;
        }

        private static ArrayOf<string?> WithoutIndexZero(StringTable table)
        {
            string?[] uris = table.ToArray();
            return uris.Length > 1 ? uris.AsSpan(1).ToArray() : [];
        }

        /// <summary>
        /// The tables of the Server at one version.
        /// </summary>
        private sealed class ServerTables
        {
            private ServerTables(uint version, StringTable namespaces, StringTable servers)
            {
                Version = version;
                Namespaces = namespaces;
                Servers = servers;
            }

            /// <summary>
            /// The version of the tables; 0 if the Server has none.
            /// </summary>
            public uint Version { get; }

            /// <summary>
            /// The NamespaceArray.
            /// </summary>
            public StringTable Namespaces { get; }

            /// <summary>
            /// The ServerArray.
            /// </summary>
            public StringTable Servers { get; }

            /// <summary>
            /// Creates the tables from the values of UrisVersion, NamespaceArray and ServerArray.
            /// </summary>
            public static ServerTables Create(ArrayOf<DataValue> values)
            {
                return values.Count == 3 &&
                    StatusCode.IsGood(values[0].StatusCode) &&
                    StatusCode.IsGood(values[1].StatusCode) &&
                    StatusCode.IsGood(values[2].StatusCode) &&
                    values[0].WrappedValue.TryGetValue(out uint version) &&
                    values[1].WrappedValue.TryGetValue(out ArrayOf<string> namespaceUris) &&
                    values[2].WrappedValue.TryGetValue(out ArrayOf<string> serverUris)
                    ? new ServerTables(
                        version,
                        new StringTable(namespaceUris.ToArray() ?? []),
                        new StringTable(serverUris.ToArray() ?? []))
                    : new ServerTables(0, new StringTable(), new StringTable());
            }
        }

        private readonly ITransportChannel m_channel;
        private readonly SessionlessInvokeOptions m_options;
        private readonly SemaphoreSlim m_readLock = new(1, 1);
        private volatile ServerTables? m_serverTables;
    }
}
