// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;

namespace Opc.Ua
{
    /// <summary>
    /// The SessionlessInvoke request: an envelope around the request of the Service to
    /// invoke without a Session (OPC 10000-4 §6.3.2).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The envelope is decoded before the caller is known, so nothing in it is trusted:
    /// only the bodies of the Services §6.3.1 allows are decoded, which also keeps an
    /// envelope from being nested in another one; the number of URIs is limited; and an
    /// index the envelope does not define, or whose URI the Server does not know, becomes an
    /// index no Server uses, never the index of another namespace or server.
    /// </para>
    /// <para>
    /// The type is not registered with the <see cref="IEncodeableFactory"/>. It is accepted
    /// as a message (see <see cref="Create"/>), not inside of one.
    /// </para>
    /// </remarks>
    internal sealed class SessionlessInvokeRequest : IServiceRequest, IPooledEncodeable
    {
        /// <summary>
        /// The most entries accepted in the namespaceUris and in the serverUris when they define
        /// the indexes. Each is looked up in the table of the Server.
        /// </summary>
        public const int MaxUris = 1024;

        /// <summary>
        /// The version of the URI tables the indexes refer to; 0 if the envelope lists the URIs.
        /// </summary>
        public uint UrisVersion { get; set; }

        /// <summary>
        /// The namespace URIs, starting with the one of NamespaceIndex 1.
        /// </summary>
        public ArrayOf<string?> NamespaceUris { get; set; }

        /// <summary>
        /// The server URIs, starting with the one of ServerIndex 1.
        /// </summary>
        public ArrayOf<string?> ServerUris { get; set; }

        /// <summary>
        /// The locales for the response.
        /// </summary>
        public ArrayOf<string?> LocaleIds { get; set; }

        /// <summary>
        /// The numeric identifier of the DataType of the Service request in the body.
        /// </summary>
        public uint ServiceId { get; set; }

        /// <summary>
        /// The Service request. After decoding it is <c>null</c> if the Service cannot be
        /// invoked without a Session.
        /// </summary>
        public IServiceRequest? Request { get; set; }

        /// <inheritdoc/>
        public RequestHeader RequestHeader
        {
            get => Request?.RequestHeader ?? m_requestHeader;
            set
            {
                m_requestHeader = value;
                if (Request != null)
                {
                    Request.RequestHeader = value;
                }
            }
        }

        /// <inheritdoc/>
        public ExpandedNodeId TypeId => DataTypeIds.SessionlessInvokeRequestType;

        /// <inheritdoc/>
        public ExpandedNodeId BinaryEncodingId =>
            ObjectIds.SessionlessInvokeRequestType_Encoding_DefaultBinary;

        /// <inheritdoc/>
        public ExpandedNodeId XmlEncodingId =>
            ObjectIds.SessionlessInvokeRequestType_Encoding_DefaultXml;

        /// <summary>
        /// Creates the request to decode a message into if <paramref name="typeId"/> is that
        /// of the envelope.
        /// </summary>
        /// <param name="typeId">The type id at the start of the message.</param>
        /// <returns>The request, or <c>null</c> for every other message.</returns>
        public static IEncodeable? Create(NodeId typeId)
        {
            return IsEnvelope(typeId) ? new SessionlessInvokeRequest() : null;
        }

        /// <summary>
        /// Whether a message that starts with <paramref name="typeId"/> is the envelope.
        /// </summary>
        public static bool IsEnvelope(NodeId typeId)
        {
            return typeId.NamespaceIndex == 0 &&
                typeId.TryGetValue(out uint identifier) &&
                IsEnvelope(identifier);
        }

        /// <summary>
        /// Whether <paramref name="identifier"/> in namespace 0 identifies the envelope: its
        /// DataType, as in JSON messages, or its binary encoding.
        /// </summary>
        public static bool IsEnvelope(uint identifier)
        {
            return identifier is
                DataTypes.SessionlessInvokeRequestType or
                Objects.SessionlessInvokeRequestType_Encoding_DefaultBinary;
        }

        /// <summary>
        /// Whether the Service whose request has the DataType <paramref name="serviceId"/> may be
        /// invoked without a Session (OPC 10000-4 §6.3.1).
        /// </summary>
        public static bool IsSessionlessService(uint serviceId)
        {
            return serviceId is
                DataTypes.BrowseRequest or
                DataTypes.BrowseNextRequest or
                DataTypes.TranslateBrowsePathsToNodeIdsRequest or
                DataTypes.ReadRequest or
                DataTypes.HistoryReadRequest or
                DataTypes.WriteRequest or
                DataTypes.HistoryUpdateRequest or
                DataTypes.CallRequest or
                DataTypes.AddNodesRequest or
                DataTypes.AddReferencesRequest or
                DataTypes.DeleteNodesRequest or
                DataTypes.DeleteReferencesRequest or
                DataTypes.QueryFirstRequest or
                DataTypes.QueryNextRequest;
        }

        /// <inheritdoc/>
        public void Encode(IEncoder encoder)
        {
            encoder.WriteUInt32("UrisVersion", UrisVersion);
            encoder.WriteStringArray("NamespaceUris", NamespaceUris!);
            encoder.WriteStringArray("ServerUris", ServerUris!);
            encoder.WriteStringArray("LocaleIds", LocaleIds!);
            encoder.WriteUInt32("ServiceId", ServiceId);
            if (Request != null)
            {
                encoder.WriteEncodeable("Body", Request, Request.TypeId);
            }
        }

        /// <inheritdoc/>
        public void Decode(IDecoder decoder)
        {
            UrisVersion = decoder.ReadUInt32("UrisVersion");
            NamespaceUris = decoder.ReadStringArray("NamespaceUris");
            ServerUris = decoder.ReadStringArray("ServerUris");
            LocaleIds = decoder.ReadStringArray("LocaleIds");
            ServiceId = decoder.ReadUInt32("ServiceId");
            Request = null;

            if (!IsSessionlessService(ServiceId))
            {
                // answered with Bad_ServiceUnsupported whatever the body contains
                m_requestHeader = ReadRequestHeader(decoder);
                return;
            }

            // The indexes are those of the Server when the version is given: the lists shall be
            // ignored then, however long they are, and the version is checked when the request
            // is dispatched.
            if (UrisVersion == 0)
            {
                CheckUriCount(NamespaceUris, "namespaceUris");
                CheckUriCount(ServerUris, "serverUris");
                SetIndexMappings(
                    decoder,
                    decoder.Context.NamespaceUris.CreateIndexMapping(NamespaceUris),
                    decoder.Context.ServerUris.CreateIndexMapping(ServerUris));
            }

            if (decoder is JsonDecoder json)
            {
                CheckJsonBody(json);
            }
            Request = ReadBody(decoder);
        }

        /// <summary>
        /// Checks that a JSON body can be the request of the Service. The decoder reads missing
        /// fields as their defaults and skips the fields it does not know, so it would read
        /// every body as the request of any Service.
        /// </summary>
        /// <exception cref="ServiceResultException">The body is not that request.</exception>
        private void CheckJsonBody(JsonDecoder decoder)
        {
            JsonElement body = decoder.GetPropertyElement("Body");
            if (body.ValueKind != JsonValueKind.Object)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    "The SessionlessInvoke request for Service {0} has no body.",
                    ServiceId);
            }
            foreach (JsonProperty field in body.EnumerateObject())
            {
                if (IsFieldOfOtherServices(ServiceId, field.Name))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadInvalidArgument,
                        "The request of Service {0} has no field {1}.",
                        ServiceId,
                        field.Name);
                }
            }
        }

        /// <summary>
        /// Whether a request that can be sent without a Session has the field
        /// <paramref name="name"/>, but the one of <paramref name="serviceId"/> does not.
        /// </summary>
        private static bool IsFieldOfOtherServices(uint serviceId, string name)
        {
            return name switch
            {
                "View" => serviceId is not (DataTypes.BrowseRequest or DataTypes.QueryFirstRequest),
                "RequestedMaxReferencesPerNode" or "NodesToBrowse" => serviceId != DataTypes.BrowseRequest,
                "ReleaseContinuationPoints" =>
                    serviceId is not (DataTypes.BrowseNextRequest or DataTypes.HistoryReadRequest),
                "ContinuationPoints" => serviceId != DataTypes.BrowseNextRequest,
                "BrowsePaths" => serviceId != DataTypes.TranslateBrowsePathsToNodeIdsRequest,
                "MaxAge" => serviceId != DataTypes.ReadRequest,
                "TimestampsToReturn" or "NodesToRead" =>
                    serviceId is not (DataTypes.ReadRequest or DataTypes.HistoryReadRequest),
                "HistoryReadDetails" => serviceId != DataTypes.HistoryReadRequest,
                "NodesToWrite" => serviceId != DataTypes.WriteRequest,
                "HistoryUpdateDetails" => serviceId != DataTypes.HistoryUpdateRequest,
                "MethodsToCall" => serviceId != DataTypes.CallRequest,
                "NodesToAdd" => serviceId != DataTypes.AddNodesRequest,
                "ReferencesToAdd" => serviceId != DataTypes.AddReferencesRequest,
                "NodesToDelete" => serviceId != DataTypes.DeleteNodesRequest,
                "ReferencesToDelete" => serviceId != DataTypes.DeleteReferencesRequest,
                "NodeTypes" or "Filter" or "MaxDataSetsToReturn" or "MaxReferencesToReturn" =>
                    serviceId != DataTypes.QueryFirstRequest,
                "ReleaseContinuationPoint" or "ContinuationPoint" =>
                    serviceId != DataTypes.QueryNextRequest,
                _ => false
            };
        }

        /// <summary>
        /// Reads the request of the Service in the body.
        /// </summary>
        /// <exception cref="ServiceResultException">The body is not that request.</exception>
        private IServiceRequest ReadBody(IDecoder decoder)
        {
            IServiceRequest request;
            try
            {
                request = decoder.ReadEncodeable<IServiceRequest>("Body", new ExpandedNodeId(ServiceId));
            }
            catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadDecodingError)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    e,
                    "The body of the SessionlessInvoke request is not the request of Service {0}.",
                    ServiceId);
            }

            if (decoder is BinaryDecoder { RemainingLength: > 0 })
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    "The body of the SessionlessInvoke request is longer than the request of Service {0}.",
                    ServiceId);
            }

            request.RequestHeader ??= new RequestHeader();
            return request;
        }

        /// <inheritdoc/>
        public bool IsEqual(IEncodeable? encodeable)
        {
            return ReferenceEquals(this, encodeable) ||
                (encodeable is SessionlessInvokeRequest other &&
                    UrisVersion == other.UrisVersion &&
                    NamespaceUris == other.NamespaceUris &&
                    ServerUris == other.ServerUris &&
                    LocaleIds == other.LocaleIds &&
                    ServiceId == other.ServiceId &&
                    (Request?.IsEqual(other.Request) ?? other.Request == null));
        }

        /// <inheritdoc/>
        public object Clone()
        {
            var clone = (SessionlessInvokeRequest)MemberwiseClone();
            clone.Request = CoreUtils.Clone(Request);
            clone.m_requestHeader = CoreUtils.Clone(m_requestHeader)!;
            return clone;
        }

        /// <inheritdoc/>
        public void Reuse()
        {
            (Request as IPooledEncodeable)?.Reuse();
        }

        /// <summary>
        /// Sets the mappings the decoder applies to the indexes it reads.
        /// </summary>
        /// <exception cref="ServiceResultException">The decoder does not map indexes.</exception>
        private static void SetIndexMappings(IDecoder decoder, ushort[] namespaces, ushort[] servers)
        {
            switch (decoder)
            {
                case BinaryDecoder binary:
                    binary.SetIndexMappings(namespaces, servers);
                    break;
                case JsonDecoder json:
                    json.SetIndexMappings(namespaces, servers);
                    break;
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "A SessionlessInvoke request cannot be decoded from {0}.",
                        decoder.EncodingType);
            }
        }

        /// <summary>
        /// Limits the number of URIs in the envelope.
        /// </summary>
        /// <exception cref="ServiceResultException">There are too many URIs.</exception>
        private static void CheckUriCount(ArrayOf<string?> uris, string name)
        {
            if (uris.Count > MaxUris)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "The SessionlessInvoke request has {0} {1}, more than {2}.",
                    uris.Count,
                    name,
                    MaxUris);
            }
        }

        /// <summary>
        /// Reads the header at the start of a body that is not decoded, so that the fault can
        /// return its RequestHandle.
        /// </summary>
        private static RequestHeader ReadRequestHeader(IDecoder decoder)
        {
            try
            {
                return decoder.ReadEncodeable<HeaderOnlyBody>("Body")?.RequestHeader ?? new RequestHeader();
            }
            catch (ServiceResultException)
            {
                // the body is not a Service request
                return new RequestHeader();
            }
        }

        /// <summary>
        /// The RequestHeader every Service request starts with.
        /// </summary>
        private sealed class HeaderOnlyBody : IEncodeable
        {
            public RequestHeader? RequestHeader { get; private set; }

            public ExpandedNodeId TypeId => ExpandedNodeId.Null;

            public ExpandedNodeId BinaryEncodingId => ExpandedNodeId.Null;

            public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

            public void Encode(IEncoder encoder)
            {
                throw new NotSupportedException();
            }

            public void Decode(IDecoder decoder)
            {
                RequestHeader = decoder.ReadEncodeable<RequestHeader>("RequestHeader");
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return ReferenceEquals(this, encodeable);
            }

            public object Clone()
            {
                return MemberwiseClone();
            }
        }

        private RequestHeader m_requestHeader = new();
    }
}
