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
        public SessionlessInvokeBody(
            IServiceRequest request,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings)
        {
            Request = request;
            m_context = context;
            m_namespaceMappings = namespaceMappings;
            m_serverMappings = serverMappings;
        }

        /// <summary>
        /// The request of the Service.
        /// </summary>
        public IServiceRequest Request { get; private set; }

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
        public void Encode(IEncoder encoder)
        {
            switch (encoder)
            {
                case BinaryEncoder binary:
                    binary.WriteFields(Request, m_context, m_namespaceMappings, m_serverMappings);
                    break;
                case JsonEncoder json:
                    json.WriteFields(Request, m_context, m_namespaceMappings, m_serverMappings);
                    break;
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "A SessionlessInvoke request cannot be encoded as {0}.",
                        encoder.EncodingType);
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
    }
}
