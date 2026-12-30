// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;

namespace Opc.Ua
{
    /// <summary>
    /// The SessionlessInvoke response: an envelope around the response of the Service that was
    /// invoked without a Session (OPC 10000-4 §6.3.2). A ServiceFault is sent without it.
    /// </summary>
    /// <remarks>
    /// The indexes in the body are those of the URIs in the envelope, or of the version of the
    /// Server's tables the request had. The channel that receives the envelope knows neither
    /// the version nor the tables of the caller, so it leaves the body encoded for
    /// <see cref="DecodeBody"/>.
    /// </remarks>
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
            m_response = response;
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
        /// The numeric identifier of the DataType of the response in the body of a decoded
        /// envelope.
        /// </summary>
        public uint ServiceId { get; private set; }

        /// <summary>
        /// The response of the Service. That of a decoded envelope has the indexes of the
        /// message, see <see cref="DecodeBody"/>.
        /// </summary>
        public IServiceResponse Response
        {
            get
            {
                if (m_response == null && m_context != null)
                {
                    m_response = DecodeBody(m_context);
                }
                return m_response!;
            }
        }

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
            ServiceId = decoder.ReadUInt32("ServiceId");
            m_response = null;
            m_context = decoder.Context;
            switch (decoder)
            {
                case BinaryDecoder binary:
                    m_binaryBody = binary.ReadRemainingBytes();
                    break;
                case JsonDecoder json:
                    JsonElement body = json.GetPropertyElement("Body");
                    if (body.ValueKind != JsonValueKind.Object)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "The SessionlessInvoke response {0} has no body.",
                            ServiceId);
                    }
                    m_jsonBody = "{\"Body\":" + body.GetRawText() + "}";
                    break;
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "A SessionlessInvoke response cannot be decoded from {0}.",
                        decoder.EncodingType);
            }
        }

        /// <summary>
        /// Decodes the response of the Service in the body of a decoded envelope.
        /// </summary>
        /// <param name="context">The context to decode the body with.</param>
        /// <param name="namespaceMappings">The index in the tables of <paramref name="context"/>
        /// for each namespace index in the body; <c>null</c> to keep the indexes.</param>
        /// <param name="serverMappings">The index in the tables of <paramref name="context"/>
        /// for each server index in the body; <c>null</c> to keep the indexes.</param>
        /// <param name="appendUris">Whether a URI in a JSON body that <paramref name="context"/>
        /// does not know is appended to its tables.</param>
        /// <exception cref="ServiceResultException">The body is not a response.</exception>
        public IServiceResponse DecodeBody(
            IServiceMessageContext context,
            ushort[]? namespaceMappings = null,
            ushort[]? serverMappings = null,
            bool appendUris = false)
        {
            var typeId = new ExpandedNodeId(ServiceId);
            if (m_binaryBody != null)
            {
                using var binary = new BinaryDecoder(m_binaryBody, context);
                if (namespaceMappings != null && serverMappings != null)
                {
                    binary.SetIndexMappings(namespaceMappings, serverMappings, keepWithBodies: true);
                }
                IServiceResponse response = binary.ReadEncodeable<IServiceResponse>("Body", typeId);
                if (binary.RemainingLength > 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "The body of the SessionlessInvoke response is longer than the response {0}.",
                        ServiceId);
                }
                return response;
            }

            if (m_jsonBody == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "The SessionlessInvoke response has no encoded body.");
            }
            using var json = new JsonDecoder(
                m_jsonBody,
                context,
                new JsonDecoderOptions { UpdateNamespaceTable = appendUris });
            if (namespaceMappings != null && serverMappings != null)
            {
                json.SetIndexMappings(namespaceMappings, serverMappings, keepWithBodies: true);
            }
            return json.ReadEncodeable<IServiceResponse>("Body", typeId);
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
            clone.m_response = CoreUtils.Clone(m_response);
            return clone;
        }

        /// <inheritdoc/>
        public void Reuse()
        {
            (m_response as IPooledEncodeable)?.Reuse();
        }

        private static ArrayOf<string> WithoutIndexZero(StringTable table)
        {
            string[] uris = table.ToArray();
            return uris.Length > 1 ? uris.AsSpan(1).ToArray() : [];
        }

        private readonly bool m_includeUris;
        private IServiceResponse? m_response;
        private IServiceMessageContext? m_context;
        private byte[]? m_binaryBody;
        private string? m_jsonBody;
    }
}
