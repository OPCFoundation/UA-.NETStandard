// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The SessionlessInvoke response: an envelope around the response of the Service that was
    /// invoked without a Session (OPC 10000-4 §6.3.2). A ServiceFault is sent without it.
    /// </summary>
    internal sealed class SessionlessInvokeResponse : IServiceResponse, IPooledEncodeable
    {
        /// <summary>
        /// Creates an empty response to decode into.
        /// </summary>
        public SessionlessInvokeResponse()
        {
        }

        /// <summary>
        /// Creates the response to send.
        /// </summary>
        /// <param name="response">The response of the Service.</param>
        /// <param name="includeUris">Whether to list the URIs of the namespaces and servers,
        /// which is required unless the request had the current urisVersion.</param>
        public SessionlessInvokeResponse(IServiceResponse response, bool includeUris)
        {
            Response = response;
            m_includeUris = includeUris;
        }

        /// <summary>
        /// The namespace URIs of a decoded response, starting with the one of NamespaceIndex 1.
        /// </summary>
        public ArrayOf<string?> NamespaceUris { get; private set; }

        /// <summary>
        /// The server URIs of a decoded response, starting with the one of ServerIndex 1.
        /// </summary>
        public ArrayOf<string?> ServerUris { get; private set; }

        /// <summary>
        /// The response of the Service.
        /// </summary>
        public IServiceResponse Response { get; private set; } = null!;

        /// <inheritdoc/>
        public ResponseHeader ResponseHeader => Response.ResponseHeader;

        /// <inheritdoc/>
        public ExpandedNodeId TypeId => DataTypeIds.SessionlessInvokeResponseType;

        /// <inheritdoc/>
        public ExpandedNodeId BinaryEncodingId =>
            ObjectIds.SessionlessInvokeResponseType_Encoding_DefaultBinary;

        /// <inheritdoc/>
        public ExpandedNodeId XmlEncodingId =>
            ObjectIds.SessionlessInvokeResponseType_Encoding_DefaultXml;

        /// <summary>
        /// Creates the response to decode a message into if <paramref name="typeId"/> is that
        /// of the envelope.
        /// </summary>
        /// <param name="typeId">The type id at the start of the message.</param>
        /// <returns>The response, or <c>null</c> for every other message.</returns>
        public static IEncodeable? Create(NodeId typeId)
        {
            return IsEnvelope(typeId) ? new SessionlessInvokeResponse() : null;
        }

        /// <summary>
        /// Whether a message that starts with <paramref name="typeId"/> is the envelope.
        /// </summary>
        public static bool IsEnvelope(NodeId typeId)
        {
            return typeId.NamespaceIndex == 0 &&
                typeId.TryGetValue(out uint identifier) &&
                identifier is
                    DataTypes.SessionlessInvokeResponseType or
                    Objects.SessionlessInvokeResponseType_Encoding_DefaultBinary;
        }

        /// <inheritdoc/>
        public void Encode(IEncoder encoder)
        {
            // The indexes in the body are those of the tables the message is encoded with.
            encoder.WriteStringArray(
                "NamespaceUris",
                m_includeUris ? WithoutIndexZero(encoder.Context.NamespaceUris) : []);
            encoder.WriteStringArray(
                "ServerUris",
                m_includeUris ? WithoutIndexZero(encoder.Context.ServerUris) : []);

            if (!Response.TypeId.TryGetValue(out uint serviceId))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "The response {0} has no numeric type id.",
                    Response.TypeId);
            }
            encoder.WriteUInt32("ServiceId", serviceId);
            encoder.WriteEncodeable("Body", Response, Response.TypeId);
        }

        /// <inheritdoc/>
        public void Decode(IDecoder decoder)
        {
            NamespaceUris = decoder.ReadStringArray("NamespaceUris");
            ServerUris = decoder.ReadStringArray("ServerUris");
            uint serviceId = decoder.ReadUInt32("ServiceId");
            Response = decoder.ReadEncodeable<IServiceResponse>("Body", new ExpandedNodeId(serviceId));
        }

        /// <inheritdoc/>
        public bool IsEqual(IEncodeable? encodeable)
        {
            return ReferenceEquals(this, encodeable) ||
                (encodeable is SessionlessInvokeResponse other &&
                    m_includeUris == other.m_includeUris &&
                    NamespaceUris == other.NamespaceUris &&
                    ServerUris == other.ServerUris &&
                    (Response?.IsEqual(other.Response) ?? other.Response == null));
        }

        /// <inheritdoc/>
        public object Clone()
        {
            var clone = (SessionlessInvokeResponse)MemberwiseClone();
            clone.Response = CoreUtils.Clone(Response)!;
            return clone;
        }

        /// <inheritdoc/>
        public void Reuse()
        {
            (Response as IPooledEncodeable)?.Reuse();
        }

        private static ArrayOf<string> WithoutIndexZero(StringTable table)
        {
            string[] uris = table.ToArray();
            return uris.Length > 1 ? uris.AsSpan(1).ToArray() : [];
        }

        private readonly bool m_includeUris;
    }
}
