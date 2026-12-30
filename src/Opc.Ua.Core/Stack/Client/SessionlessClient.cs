// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Invokes Services without a Session, with the SessionlessInvoke envelope of
    /// OPC 10000-4 §6.3.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The client has the methods of the Services, like a Session. Those that need a Session,
    /// for example CreateSubscription, fail with Bad_ServiceUnsupported and are not sent.
    /// Browse, BrowseNext, TranslateBrowsePathsToNodeIds, Read, HistoryRead, Write,
    /// HistoryUpdate, Call, the NodeManagement and the Query Services do not need one.
    /// </para>
    /// <para>
    /// The namespace and server indexes in requests and responses are those of
    /// <see cref="NamespaceUris"/> and <see cref="ServerUris"/>, not those of the Server. The
    /// client appends the URIs the Server uses, so an index never changes its meaning, whatever
    /// happens to the tables of the Server. Get the index for a URI with
    /// <see cref="StringTable.GetIndexOrAppend(string)"/>, and do not replace the content of the
    /// tables.
    /// </para>
    /// </remarks>
    public sealed class SessionlessClient : SessionClient
    {
        /// <summary>
        /// Creates a client that invokes Services over an open channel.
        /// </summary>
        /// <param name="channel">The channel. The client owns it.</param>
        /// <param name="telemetry">The telemetry context.</param>
        /// <param name="options">How to invoke the Services; <c>null</c> for the defaults.</param>
        /// <exception cref="ServiceResultException">The channel uses an OpenAPI transport, which
        /// has no envelope.</exception>
        public SessionlessClient(
            ITransportChannel channel,
            ITelemetryContext telemetry,
            SessionlessInvokeOptions? options = null)
#pragma warning disable CA2000 // the base class owns the channel
            : base(new SessionlessInvokeChannel(channel, options), telemetry)
#pragma warning restore CA2000
        {
        }

        /// <summary>
        /// The access token that identifies the user, for example a JSON Web Token;
        /// <c>null</c> if the certificate of the client application is sufficient.
        /// </summary>
        /// <remarks>
        /// The token is sent with every request that has no authentication token in its header.
        /// It is not stored in a header the caller passes. The client refuses to send one over a
        /// channel that is not encrypted. Set the property again before the token expires.
        /// </remarks>
        public string? AccessToken
        {
            get => AuthenticationToken.TryGetValue(out string token) ? token : null;
            set => AuthenticationToken = string.IsNullOrEmpty(value) ? NodeId.Null : new NodeId(value!, 0);
        }

        /// <summary>
        /// The namespaces the indexes in requests and responses refer to.
        /// </summary>
        public NamespaceTable NamespaceUris => MessageContext.NamespaceUris;

        /// <summary>
        /// The servers the indexes in requests and responses refer to. Index 0 is the Server the
        /// client is connected to. Its entry is empty, so that no other Server gets index 0.
        /// </summary>
        public StringTable ServerUris => MessageContext.ServerUris;

        /// <inheritdoc/>
        protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults)
        {
            // The caller can use its header again, at the same time or for another Server. The
            // access token must not stay in it: a replaced one would still be sent.
            if (!useDefaults)
            {
                request.RequestHeader = (RequestHeader)request.RequestHeader.Clone();
            }
            base.UpdateRequestHeader(request, useDefaults);
        }

        /// <summary>
        /// Releases the channel without waiting for the Server. Use
        /// <see cref="ClientBase.CloseAsync(System.Threading.CancellationToken)"/> to wait until
        /// the channel is closed.
        /// </summary>
        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing && !Disposed)
            {
                DisposeChannel();
                AccessToken = null;
                DisposeClientResources();
            }
        }
    }
}
