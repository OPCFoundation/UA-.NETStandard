// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// The body of a SessionlessInvoke request: the request of a Service whose namespace and
    /// server indexes are those of the caller, not those of the channel that sends it.
    /// </summary>
    internal sealed class SessionlessInvokeBody : IServiceRequest
    {
        /// <summary>
        /// Creates the body.
        /// </summary>
        /// <param name="request">The request of the Service.</param>
        /// <param name="context">The context with the tables the indexes in
        /// <paramref name="request"/> refer to.</param>
        /// <param name="namespaceMappings">The namespace index to send for each index of
        /// <paramref name="context"/>; <c>null</c> to send the indexes as they are.</param>
        /// <param name="serverMappings">The server index to send for each index of
        /// <paramref name="context"/>; <c>null</c> to send the indexes as they are.</param>
        /// <param name="connection">The only connection the indexes are valid on; <c>null</c> if
        /// they are valid on every connection.</param>
        /// <param name="definedNamespaces">The number of namespace indexes the caller can use, if
        /// <paramref name="context"/> can get others before the request is encoded. An index from
        /// there on is sent as an unknown one.</param>
        /// <param name="definedServers">The number of server indexes the caller can use, like
        /// <paramref name="definedNamespaces"/>.</param>
        public SessionlessInvokeBody(
            IServiceRequest request,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            SessionlessInvokeConnection? connection = null,
            int? definedNamespaces = null,
            int? definedServers = null)
        {
            Request = request;
            m_context = context;
            m_namespaceMappings = namespaceMappings;
            m_serverMappings = serverMappings;
            m_connection = connection;
            m_definedNamespaces = definedNamespaces;
            m_definedServers = definedServers;
        }

        /// <summary>
        /// The request of the Service.
        /// </summary>
        public IServiceRequest Request { get; private set; }

        /// <summary>
        /// Whether the message was not sent because the connection its indexes are valid on is lost.
        /// </summary>
        public bool IsOutdated { get; private set; }

        /// <summary>
        /// Whether the message was not sent because the request cannot be encoded.
        /// </summary>
        public bool IsNotEncodable { get; private set; }

        /// <summary>
        /// Whether a channel has begun to encode the message. The Server cannot have received it
        /// before that.
        /// </summary>
        public bool IsEncoded { get; private set; }

        /// <inheritdoc/>
        public RequestHeader RequestHeader
        {
            get => Request.RequestHeader;
            set => Request.RequestHeader = value;
        }

        /// <inheritdoc/>
        public ExpandedNodeId TypeId => Request.TypeId;

        /// <inheritdoc/>
        public ExpandedNodeId BinaryEncodingId => Request.BinaryEncodingId;

        /// <inheritdoc/>
        public ExpandedNodeId XmlEncodingId => Request.XmlEncodingId;

        /// <summary>
        /// Returns the request of the Service in a SessionlessInvoke envelope, or
        /// <paramref name="request"/> itself if it is no envelope.
        /// </summary>
        /// <param name="request">The message to send.</param>
        public static IServiceRequest Unwrap(IServiceRequest request)
        {
            return request is SessionlessInvokeRequest { Request: { } body }
                ? (body as SessionlessInvokeBody)?.Request ?? body
                : request;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A channel encodes a message after it has chosen the connection to send it over, and
        /// again when it repeats the message. So this is the place to notice that the connection
        /// is another one than the indexes are valid on, before anything is sent.
        /// </remarks>
        public void Encode(IEncoder encoder)
        {
            if (m_connection?.IsLost == true)
            {
                IsOutdated = true;
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "The urisVersion was read before the connection was lost.");
            }

            IsEncoded = true;
            try
            {
                switch (encoder)
                {
                    case BinaryEncoder binary:
                        binary.WriteFields(
                            Request,
                            m_context,
                            m_namespaceMappings,
                            m_serverMappings,
                            m_definedNamespaces,
                            m_definedServers);
                        break;
                    case JsonEncoder json:
                        json.WriteFields(
                            Request,
                            m_context,
                            m_namespaceMappings,
                            m_serverMappings,
                            m_definedNamespaces,
                            m_definedServers);
                        break;
                    default:
                        throw ServiceResultException.Create(
                            StatusCodes.BadEncodingError,
                            "A SessionlessInvoke request cannot be encoded as {0}.",
                            encoder.EncodingType);
                }
            }
            catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadEncodingError)
            {
                IsNotEncodable = true;
                throw;
            }
        }

        /// <inheritdoc/>
        public void Decode(IDecoder decoder)
        {
            throw ServiceResultException.Create(
                StatusCodes.BadDecodingError,
                "The body of a SessionlessInvoke request is decoded as the request of its Service.");
        }

        /// <inheritdoc/>
        public bool IsEqual(IEncodeable? encodeable)
        {
            return ReferenceEquals(this, encodeable) ||
                (encodeable is SessionlessInvokeBody other && Request.IsEqual(other.Request));
        }

        /// <inheritdoc/>
        public object Clone()
        {
            var clone = (SessionlessInvokeBody)MemberwiseClone();
            clone.Request = CoreUtils.Clone(Request)!;
            return clone;
        }

        private readonly IServiceMessageContext m_context;
        private readonly ushort[]? m_namespaceMappings;
        private readonly ushort[]? m_serverMappings;
        private readonly SessionlessInvokeConnection? m_connection;
        private readonly int? m_definedNamespaces;
        private readonly int? m_definedServers;
    }
}
