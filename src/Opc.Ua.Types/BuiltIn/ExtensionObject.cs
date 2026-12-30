// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Contracts;
using System.Threading;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// An object used to wrap data types that the receiver may not
    /// understand.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This class is a wrapper/helper class for storing data types that
    /// a receiver might not understand, or be prepared to handle.
    /// </para>
    /// <para>
    /// An instance of the <see cref="ExtensionObject"/> is a container for
    /// any complex data types which cannot be encoded as one of the other
    /// built-in data types. The ExtensionObject contains a complex value
    /// serialized as a sequence of bytes or as an XML element. It also
    /// contains an identifier which indicates what data it contains and
    /// how it is encoded.
    /// </para>
    /// </remarks>
    public readonly struct ExtensionObject :
        IFormattable,
        INullable,
        IEquatable<ExtensionObject>
    {
        /// <summary>
        /// Returns an instance of a null ExtensionObject.
        /// </summary>
        public static readonly ExtensionObject Null;

        /// <summary>
        /// Copies the decoded body without normalizing the original envelope identifier.
        /// </summary>
        internal ExtensionObject(ExtensionObject source)
        {
            TypeId = source.TypeId;
            m_rawBody = source.TryGetValue(out IEncodeable? body) ? body!.Clone() : source.m_rawBody;
        }

        /// <summary>
        /// Create an extension object whose binary body is decoded on first use.
        /// </summary>
        internal ExtensionObject(ExpandedNodeId typeId, BinaryDecoder.DeferredExtensionObjectBody body)
        {
            TypeId = typeId;
            m_rawBody = body;
        }

        /// <summary>
        /// Create an extension object whose body has the indexes of other tables.
        /// </summary>
        private ExtensionObject(ExpandedNodeId typeId, MappedExtensionObjectBody body)
        {
            TypeId = typeId;
            m_rawBody = body;
        }

        /// <summary>
        /// Initializes the object with a <paramref name="typeId"/>.
        /// </summary>
        /// <param name="typeId">The type to copy and create an
        /// instance from</param>
        public ExtensionObject(ExpandedNodeId typeId)
        {
            TypeId = typeId;
            m_rawBody = null;
        }

        /// <summary>
        /// Create extension object from encodeable object
        /// </summary>
        /// <param name="body">Encodeable body</param>
        /// <param name="copy">Clone the encodeable</param>
        public ExtensionObject(IEncodeable body, bool copy = false)
        {
            if (body != null)
            {
                TypeId = body.TypeId;
                m_rawBody = copy ? body.Clone() : body;
            }
        }

        /// <summary>
        /// Create extension object from encodeable object
        /// </summary>
        /// <param name="typeId">Alternative type id</param>
        /// <param name="body">Encodeable body</param>
        /// <param name="copy">Clone the encodeable</param>
        public ExtensionObject(ExpandedNodeId typeId, IEncodeable body, bool copy = false)
        {
            if (body != null)
            {
                TypeId = typeId.IsNull ? body.TypeId : typeId;
                m_rawBody = copy ? body.Clone() : body;
            }
        }

        /// <summary>
        /// Create extension object from byte buffer
        /// </summary>
        /// <param name="typeId"></param>
        /// <param name="body"></param>
        public ExtensionObject(ExpandedNodeId typeId, ByteString body)
        {
            TypeId = typeId;
            m_rawBody = body;
        }

        /// <summary>
        /// Create extension object from xml element
        /// </summary>
        /// <param name="typeId"></param>
        /// <param name="body"></param>
        public ExtensionObject(ExpandedNodeId typeId, XmlElement body)
        {
            TypeId = typeId;
            m_rawBody = body;
        }

        /// <summary>
        /// Create extension object from json string
        /// </summary>
        /// <param name="typeId"></param>
        /// <param name="body"></param>
        public ExtensionObject(ExpandedNodeId typeId, string body)
        {
            TypeId = typeId;
            m_rawBody = body;
        }

        private ExtensionObject(ExpandedNodeId typeId, IExtensionObjectCapture body)
        {
            TypeId = typeId;
            m_rawBody = body;
        }

        /// <summary>
        /// The encoding to use when the deserializing/serializing
        /// the body.
        /// </summary>
        /// <value>The encoding for the embedded object.</value>
        public ExtensionObjectEncoding Encoding => ResolvedBody switch
        {
            string => ExtensionObjectEncoding.Json,
            XmlElement => ExtensionObjectEncoding.Xml,
            ByteString => ExtensionObjectEncoding.Binary,
            IEncodeable => ExtensionObjectEncoding.EncodeableObject,
            _ => ExtensionObjectEncoding.None
        };

        /// <summary>
        /// The data type node id for the extension object.
        /// </summary>
        public ExpandedNodeId TypeId { get; }

        /// <summary>
        /// Tests if the extension object is null.
        /// </summary>
        public bool IsNull => TypeId.IsNull && ResolvedBody == null;

        /// <summary>
        /// The origin policy, if this body must stay raw until explicitly resolved.
        /// </summary>
        internal IExtensionObjectCapturePolicy? CapturePolicy => (m_rawBody as IExtensionObjectCapture)?.Policy;

        /// <summary>
        /// The wire envelope, distinct from the encoding of an opaque JSON UaBody.
        /// </summary>
        internal EncodingType? RetainedEnvelopeEncoding => (m_rawBody as IExtensionObjectCapture)?.EnvelopeEncoding;

        /// <summary>
        /// Whether the body was kept as bytes to be decoded on first use.
        /// </summary>
        internal bool IsDeferred => m_rawBody is BinaryDecoder.DeferredExtensionObjectBody;

        /// <summary>
        /// The encoded length of a body kept as bytes to be decoded on first use,
        /// or -1 when the body is not deferred.
        /// </summary>
        internal int DeferredBodyLength =>
            m_rawBody is BinaryDecoder.DeferredExtensionObjectBody deferred ? deferred.Length : -1;

        /// <summary>
        /// The body, decoding a deferred one on first use.
        /// </summary>
        private object? ResolvedBody => m_rawBody switch
        {
            BinaryDecoder.DeferredExtensionObjectBody deferred => deferred.Value,
            IExtensionObjectCapture capture => capture.Raw.m_rawBody,
            MappedExtensionObjectBody mapped => mapped.Body,
            _ => m_rawBody
        };

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            if (IsNull)
            {
                return 0;
            }
            // When the body is an IEncodeable, use the encodeable's canonical
            // TypeId (rather than the wrapper's TypeId) so that two ExtensionObjects
            // wrapping the same encodeable but tagged with different encoding ids
            // (TypeId, BinaryEncodingId, XmlEncodingId) produce the same hash —
            // consistent with the relaxed equality semantics in Equals.
            int typeIdHash = ResolvedBody is IEncodeable encodeable
                ? encodeable.TypeId.GetHashCode()
                : TypeId.GetHashCode();
            return HashCode.Combine(typeIdHash, ResolvedBody switch
            {
                ByteString b => b.GetHashCode(),
                string s => StringComparer.Ordinal.GetHashCode(s),
                XmlElement x => x.GetHashCode(),
                IEncodeable e => e.GetHashCode(),
                _ => 0
            });
        }

        /// <inheritdoc/>
        public override bool Equals(object? obj)
        {
            return obj switch
            {
                null => IsNull,
                ExtensionObject v => Equals(v),
                _ => base.Equals(obj)
            };
        }

        /// <inheritdoc/>
        public bool Equals(ExtensionObject value)
        {
            bool isNull1 = IsNull;
            bool isNull2 = value.IsNull;
            if (isNull1 || isNull2)
            {
                return isNull1 == isNull2;
            }
            if (!TypeIdsAreEquivalent(this, value) ||
                !MappedExtensionObjectBody.HaveSameIndexes(
                    m_rawBody as MappedExtensionObjectBody,
                    value.m_rawBody as MappedExtensionObjectBody))
            {
                return false;
            }
            if (Encoding == value.Encoding)
            {
                return ResolvedBody switch
                {
                    ByteString b =>
                        b == (value.TryGetAsBinary(out ByteString b2) ? b2 : default),
                    string s => StringComparer.Ordinal.Equals(
                        s,
                        value.TryGetAsJson(out string? s2) ? s2 : default),
                    XmlElement x =>
                        x == (value.TryGetAsXml(out XmlElement x2) ? x2 : default),
                    IEncodeable e => e.IsEqual(
                        value.TryGetValue(out IEncodeable? e2) ? e2 : default),
                    // No body (Encoding == None): equal when the other side also
                    // has no body. The matching Encoding guard above guarantees
                    // this, but the explicit null check keeps Equals reflexive for
                    // ExtensionObjects that carry a TypeId without a body (e.g. an
                    // AdditionalHeader decoded from a binary "no body" encoding).
                    _ => value.ResolvedBody is null
                };
            }
            return CoreUtils.IsEqual(ResolvedBody!, value.ResolvedBody!);
        }

        /// <inheritdoc/>
        public static bool operator ==(ExtensionObject left, ExtensionObject right)
        {
            return left.Equals(right);
        }

        /// <inheritdoc/>
        public static bool operator !=(ExtensionObject left, ExtensionObject right)
        {
            return !left.Equals(right);
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            return ToString(null, null);
        }

        /// <inheritdoc/>
        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            if (format == null)
            {
                switch (ResolvedBody)
                {
                    case ByteString byteString:
                        return string.Format(
                            formatProvider,
                            "Byte[{0}]",
                            byteString.Length);
                    case XmlElement element:
                        return string.Format(
                            formatProvider,
                            "<{0}>",
                            element.OuterXml);
                    case string json:
                        return string.Format(
                            formatProvider,
                            "{0}",
                            json);
                    case IFormattable formattable:
                        return string.Format(
                            formatProvider,
                            "{0}",
                            formattable.ToString(null, formatProvider));
                    case IEncodeable encodeable:
                        return string.Format(
                            formatProvider,
                            "{0}",
                            encodeable);
                    default:
                        if (TypeId.IsNull)
                        {
                            return "(null)";
                        }
                        return string.Format(
                            formatProvider,
                            "{{{0}}}",
                            TypeId);
                }
            }

            throw new FormatException(
                CoreUtils.Format("Invalid format string: '{0}'.",
                format));
        }

        /// <summary>
        /// Try get encodeable from the extension object
        /// </summary>
        public bool TryGetValue(
            [NotNullWhen(true)] out IEncodeable? encodeable,
            IServiceMessageContext? messageContext = null)
        {
            if (ResolvedBody is IEncodeable e)
            {
                encodeable = e;
                return true;
            }

            if (messageContext == null || m_rawBody is IExtensionObjectCapture)
            {
                encodeable = default;
                return false;
            }

            if (TryDecodeValue(messageContext, out encodeable))
            {
                return true;
            }

            encodeable = default;
            return false;
        }

        /// <summary>
        /// Get encoded value
        /// </summary>
        /// <typeparam name="T"></typeparam>
        public bool TryGetValue<T>(
            [NotNullWhen(true)] out T? encodeable,
            IServiceMessageContext? messageContext = null)
            where T : IEncodeable
        {
            if (TryGetValue(out IEncodeable? e, messageContext) &&
                e is T typedEncodeable)
            {
                encodeable = typedEncodeable;
                return true;
            }
            encodeable = default;
            return false;
        }

        /// <summary>
        /// Try get as json
        /// </summary>
        public bool TryGetAsJson(
            [MaybeNullWhen(false)] out string json,
            IServiceMessageContext? messageContext = null)
        {
            if (ResolvedBody is string s)
            {
                json = s;
                return true;
            }

            if (messageContext == null)
            {
                json = default;
                return false;
            }

            // TODO: Reencode if possible
            json = default;
            return false;
        }

        /// <summary>
        /// Try get as xml
        /// </summary>
        public bool TryGetAsXml(
            out XmlElement xml,
            IServiceMessageContext? messageContext = null)
        {
            if (ResolvedBody is XmlElement x)
            {
                xml = x;
                return true;
            }

            if (messageContext == null)
            {
                xml = default;
                return false;
            }

            // TODO: Reencode if possible
            xml = default;
            return false;
        }

        /// <summary>
        /// Try get as binary
        /// </summary>
        public bool TryGetAsBinary(
            out ByteString binary,
            IServiceMessageContext? messageContext = null)
        {
            if (ResolvedBody is ByteString b)
            {
                binary = b;
                return true;
            }

            if (messageContext == null)
            {
                binary = default;
                return false;
            }

            // TODO: Reencode if possible
            binary = default;
            return false;
        }

        /// <summary>
        /// Converts an extension object to an encodeable object.
        /// </summary>
        /// <param name="extension">The extension object to convert to an encodeable object</param>
        /// <returns>Instance of <see cref="IEncodeable"/> for the embedded object.</returns>
        public static IEncodeable? ToEncodeable(ExtensionObject extension)
        {
            return extension.ResolvedBody as IEncodeable;
        }

        /// <summary>
        /// Converts an array of extension objects to an array of
        /// the specified type.
        /// </summary>
        /// <param name="extensions">The array to convert.</param>
        /// <typeparam name="T">The type of each element.</typeparam>
        /// <returns>The new array</returns>
        /// <remarks>
        /// Will leave entry in returned array as default if
        /// individual elements cannot be obtained from the
        /// extension object.
        /// </remarks>
        public static ArrayOf<T> ToArray<T>(ArrayOf<ExtensionObject> extensions)
            where T : IEncodeable
        {
            var output = new T[extensions.Count];
            for (int ii = 0; ii < output.Length; ii++)
            {
                if (extensions[ii].TryGetValue(out IEncodeable? element) &&
                    element is T typedElement)
                {
                    output[ii] = typedElement;
                }
            }
            return output;
        }

        /// <summary>
        /// Update the type id
        /// </summary>
        [Pure]
        public ExtensionObject WithTypeId(ExpandedNodeId typeId)
        {
            if (m_rawBody is IExtensionObjectCapture retained)
            {
                return new ExtensionObject(typeId, retained);
            }
            if (m_rawBody is MappedExtensionObjectBody mapped)
            {
                return new ExtensionObject(typeId, mapped);
            }
            return ResolvedBody switch
            {
                ByteString v => new ExtensionObject(typeId, v),
                string v => new ExtensionObject(typeId, v),
                XmlElement v => new ExtensionObject(typeId, v),
                IEncodeable v => new ExtensionObject(typeId, v),
                _ => new ExtensionObject(typeId)
            };
        }

        /// <summary>
        /// Whether the body is not decoded and an index in it can mean something else than in the
        /// message it is written to.
        /// </summary>
        /// <param name="messageContext">The context of the encoder.</param>
        /// <param name="writtenNamespaces">The index in the message for each namespace index in
        /// the context, or <c>null</c> to keep them.</param>
        /// <param name="writtenServers">The index in the message for each server index in the
        /// context, or <c>null</c> to keep them.</param>
        /// <param name="namespaceUris">The namespaces of the message, or <c>null</c> if they are
        /// those of the context or not known.</param>
        /// <param name="serverUris">The servers of the message, like
        /// <paramref name="namespaceUris"/>.</param>
        internal bool HasOtherIndexesThan(
            IServiceMessageContext messageContext,
            ushort[]? writtenNamespaces = null,
            ushort[]? writtenServers = null,
            StringTable? namespaceUris = null,
            StringTable? serverUris = null)
        {
            return m_rawBody is MappedExtensionObjectBody mapped &&
                !mapped.HasIndexesOf(
                    messageContext, writtenNamespaces, writtenServers, namespaceUris, serverUris);
        }

        /// <summary>
        /// Keeps with a body that is not decoded how to translate its namespace and server
        /// indexes to those of the context it was received with. Returns the extension object
        /// itself if it has no such body, or a body that a policy retains: that one keeps its own
        /// mappings.
        /// </summary>
        /// <param name="messageContext">The context the extension object was received with.</param>
        /// <param name="namespaceMappings">The index in the context for each namespace index in
        /// the body.</param>
        /// <param name="serverMappings">The index in the context for each server index in the
        /// body.</param>
        /// <param name="appendUris">Whether a namespace or server URI in a JSON body that the
        /// context does not know is appended to its tables when the body is decoded.</param>
        [Pure]
        internal ExtensionObject WithIndexMappings(
            IServiceMessageContext messageContext,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            bool appendUris = false)
        {
            if (!IsUnmappedBody(out bool mayHaveIndexes))
            {
                return this;
            }
            // without indexes only the URIs matter
            return mayHaveIndexes
                ? WithMappedBody(messageContext, namespaceMappings, serverMappings, appendUris)
                : WithMappedBody(messageContext, null, null, appendUris);
        }

        /// <summary>
        /// Keeps with a body that the caller created which indexes it can use, like
        /// <see cref="WithIndexMappings"/> does with a received one. The others stay unknown, also if
        /// the context gets them before the body is decoded.
        /// </summary>
        /// <param name="messageContext">The context the extension object belongs to.</param>
        /// <param name="defined">The indexes that the body can use.</param>
        /// <param name="appendUris">Whether a namespace or server URI in a JSON body that the
        /// context does not know is appended to its tables when the body is decoded.</param>
        [Pure]
        internal ExtensionObject WithDefinedIndexes(
            IServiceMessageContext messageContext,
            DefinedIndexMappings defined,
            bool appendUris)
        {
            if (!IsUnmappedBody(out bool mayHaveIndexes))
            {
                return this;
            }
            // the mappings are as long as the tables, so they are only created if they are needed
            return mayHaveIndexes
                ? WithMappedBody(
                    messageContext,
                    defined.GetNamespaces(messageContext),
                    defined.GetServers(messageContext),
                    appendUris)
                : WithMappedBody(messageContext, null, null, appendUris);
        }

        /// <summary>
        /// Returns the extension object with its body decoded, so that an encoder can translate
        /// the namespace and server indexes in the body. A JSON body without indexes is not
        /// decoded: nothing in it is to translate.
        /// </summary>
        /// <param name="messageContext">The context the extension object belongs to.</param>
        /// <remarks>
        /// The decoded body does not have a URI in a JSON body that the context does not know,
        /// unless <see cref="WithIndexMappings"/> kept that it is appended to the tables: a NodeId
        /// becomes a string in namespace 0 (OPC 10000-6 §5.4.2.10).
        /// A body that a policy retains is returned as it is: only the application resolves it, and
        /// <see cref="ValidateForwarding"/> and <see cref="ValidateTables"/> have refused it if an
        /// index in it changes.
        /// </remarks>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadEncodingError"/>
        /// if the body cannot be decoded.</exception>
        [Pure]
        internal ExtensionObject WithDecodedBody(IServiceMessageContext messageContext)
        {
            object? body = ResolvedBody;
            if (CapturePolicy != null ||
                body is null or IEncodeable or ByteString { IsNull: true } or XmlElement { IsEmpty: true } ||
                (body is string json && !MayHaveIndexes(json)))
            {
                return this;
            }
            if (TryDecodeValue(messageContext, out IEncodeable? encodeable))
            {
                return new ExtensionObject(TypeId, encodeable);
            }
            throw ServiceResultException.Create(
                StatusCodes.BadEncodingError,
                "The body of the ExtensionObject {0} cannot be decoded, so the namespace and server indexes " +
                "in it cannot be translated.",
                TypeId);
        }

        /// <summary>
        /// Checks identifiers of bodies without a known wire envelope.
        /// </summary>
        internal static bool IsMatchingStructureIdentifier(
            ExpandedNodeId actual,
            IEncodeable expected,
            NamespaceTable namespaceUris)
        {
            return AreEquivalentStructureIdentifiers(
                    actual,
                    expected.TypeId,
                    namespaceUris) ||
                AreEquivalentStructureIdentifiers(
                    actual,
                    expected.BinaryEncodingId,
                    namespaceUris) ||
                AreEquivalentStructureIdentifiers(
                    actual,
                    expected.XmlEncodingId,
                    namespaceUris);
        }

        /// <summary>
        /// Compares local and absolute identifiers against the same namespace table.
        /// </summary>
        internal static bool AreEquivalentStructureIdentifiers(
            ExpandedNodeId first,
            ExpandedNodeId second,
            NamespaceTable namespaceUris)
        {
            if (first.IsNull || second.IsNull)
            {
                return false;
            }
            if (first == second)
            {
                return true;
            }

            var firstLocal = ExpandedNodeId.ToNodeId(first, namespaceUris);
            var secondLocal = ExpandedNodeId.ToNodeId(second, namespaceUris);
            return !firstLocal.IsNull &&
                !secondLocal.IsNull &&
                firstLocal == secondLocal;
        }

        /// <summary>
        /// Drops a body decoded on first use after it was dispatched; the extension
        /// object has no value afterwards. Other bodies are not affected.
        /// </summary>
        internal void ReleaseDeferredBody()
        {
            (m_rawBody as BinaryDecoder.DeferredExtensionObjectBody)?.Release();
        }

        /// <summary>
        /// Like <see cref="ReleaseDeferredBody()"/>; with <paramref name="recycle"/> the
        /// decoded value goes back to its activator and the arrays of structures its
        /// decode rented, such as the monitored item notifications, to their pool. For
        /// a consumer that guarantees that nothing reads the value or those arrays any
        /// more. Arrays nested in Variant values are never recycled.
        /// </summary>
        internal void ReleaseDeferredBody(bool recycle)
        {
            (m_rawBody as BinaryDecoder.DeferredExtensionObjectBody)?.Release(recycle);
        }

        /// <summary>
        /// Drops the decoded value of a body decoded on first use after it was
        /// dispatched, but keeps its bytes: the next read decodes it again, as a new
        /// instance, and <paramref name="onDecodedAgain"/> restores on it what the
        /// dispatch set on the first one. Other bodies are not affected.
        /// </summary>
        internal void RewindDeferredBody(
            Action<IEncodeable, object?>? onDecodedAgain = null,
            object? state = null)
        {
            (m_rawBody as BinaryDecoder.DeferredExtensionObjectBody)?.Rewind(onDecodedAgain, state);
        }

        /// <summary>
        /// Validates the retained identity and quotas before starting a batched request.
        /// </summary>
        internal void ValidateDestination(IServiceMessageContext context)
        {
            (m_rawBody as IExtensionObjectCapture)?.ValidateDestination(TypeId, context);
        }

        /// <summary>
        /// Decodes a new instance without replacing the original body. Unlike the public
        /// probes, a conversion requested by the owner must preserve decoder failures.
        /// </summary>
        internal bool TryDecodeRetained(
            IServiceMessageContext context,
            [NotNullWhen(true)] out IEncodeable? value,
            CapturedBodyBudget? budget = null)
        {
            value = null;
            if (m_rawBody is IExtensionObjectCapture capture)
            {
                if (TypeId != capture.Raw.TypeId)
                {
                    return false;
                }
                value = capture.Decode(context, budget);
                return value != null;
            }

            // User-constructed bodies and legacy probes accept any of the
            // encodeable's identifiers. Captures validate the actual wire role.
            object? raw = ResolvedBody;
            if (raw is not (ByteString or XmlElement or string) ||
                !context.Factory.TryGetEncodeableType(TypeId, out IEncodeableType? activator))
            {
                return false;
            }
            MappedExtensionObjectBody? mapped = null;
            if (m_rawBody is MappedExtensionObjectBody received)
            {
                // the context can be another one than the body was received with
                mapped = received.MapTo(context);
                if (mapped == null)
                {
                    return false;
                }
            }
            IEncodeable? decoded = raw switch
            {
                ByteString binary when !binary.IsNull =>
                    BinaryDecoder.ExtensionObjectCapture.DecodeBinary(binary, context, activator, mapped: mapped),
                XmlElement xml => XmlDecoder.ExtensionObjectCapture.DecodeXml(TypeId, xml, context, mapped: mapped),
                string json => JsonDecoder.ExtensionObjectCapture.DecodeJson(TypeId, json, context, mapped),
                _ => null
            };
            if (decoded == null || !IsMatchingStructureIdentifier(TypeId, decoded, context.NamespaceUris))
            {
                return false;
            }
            value = decoded;
            return true;
        }

        /// <summary>
        /// Keeps the original wire identity without introducing a constructor overload
        /// that would capture calls to <c>new ExtensionObject(null)</c>.
        /// </summary>
        internal static ExtensionObject FromCapture(IExtensionObjectCapture body)
        {
            return new ExtensionObject(body.Raw.TypeId, body);
        }

        /// <summary>
        /// Binds a previously unbound opaque body. A caller-supplied byte slice may
        /// outlive its backing store; decoder-owned buffers are bound at the read site.
        /// </summary>
        internal ExtensionObject WithCapturePolicy(IExtensionObjectCapturePolicy policy)
        {
            return m_rawBody switch
            {
                ByteString bytes => FromCapture(
                    new BinaryDecoder.ExtensionObjectCapture(TypeId, bytes.Copy(), policy)),
                XmlElement xml => FromCapture(new XmlDecoder.ExtensionObjectCapture(TypeId, xml, policy)),
                string json => FromCapture(new JsonDecoder.ExtensionObjectCapture(TypeId, json, policy)),
                _ => this
            };
        }

        /// <summary>
        /// Checks the origin and codec mappings before a writer emits an opaque envelope.
        /// </summary>
        internal void ValidateForwarding(IEncoder encoder, ushort[]? namespaceMappings, ushort[]? serverMappings)
        {
            (m_rawBody as IExtensionObjectCapture)?.ValidateForwarding(
                TypeId, encoder, namespaceMappings, serverMappings);
        }

        /// <summary>
        /// Refuses a body that a policy retains in a message with its own namespace and server
        /// tables, if an index that has no meaning in the body can have one there.
        /// </summary>
        /// <param name="isMapped">Whether the message refers to tables it does not have. They can
        /// have more indexes than anyone here knows.</param>
        /// <param name="namespaceCount">The number of namespaces the message has.</param>
        /// <param name="serverCount">The number of servers the message has.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadEncodingError"/>
        /// if the application has to resolve the body first.</exception>
        internal void ValidateTables(bool isMapped, int namespaceCount, int serverCount)
        {
            if (CapturePolicy is { } policy && (isMapped || !policy.HasTableSizes(namespaceCount, serverCount)))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "The ExtensionObject {0} was received with other namespace or server tables than those of " +
                    "the message. Resolve the value before it is sent.",
                    TypeId);
            }
        }

        /// <summary>
        /// Typed-only fields cannot report a retained or unknown subtype as a successful null.
        /// </summary>
        /// <typeparam name="T">The required field type.</typeparam>
        /// <param name="context">The context of the decoder.</param>
        /// <param name="keepsBodies">Whether the decoder keeps the bodies it cannot decode for
        /// later. The field has no place for one, so it would be lost.</param>
        internal T GetTypedBody<T>(IServiceMessageContext context, bool keepsBodies = false) where T : IEncodeable
        {
            if (TryGetValue(out T? value))
            {
                return value;
            }
            if ((keepsBodies && Encoding != ExtensionObjectEncoding.None) ||
                (!IsNull && context is ServiceMessageContext { ExtensionObjectCapturePolicy: not null } or
                    ServiceMessageContext { IsRetainedDecode: true }))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Cannot represent ExtensionObject '{0}' as '{1}'.",
                    TypeId, typeof(T).Name);
            }
            return default!;
        }

        /// <summary>
        /// Tests whether the two ExtensionObjects refer to the same data type.
        /// </summary>
        /// <remarks>
        /// An <see cref="IEncodeable"/> body exposes three node ids that all identify
        /// the same logical type: <see cref="IEncodeable.TypeId"/>,
        /// <see cref="IEncodeable.BinaryEncodingId"/>, and
        /// <see cref="IEncodeable.XmlEncodingId"/>. Depending on how an
        /// <see cref="ExtensionObject"/> is constructed (binary decode, XML decode,
        /// JSON decode, or directly from an <see cref="IEncodeable"/>), its
        /// <see cref="TypeId"/> may carry any one of those ids. Two ExtensionObjects
        /// wrapping the same encodeable should therefore compare equal regardless of
        /// which of the three ids each side carries. When neither side has an
        /// <see cref="IEncodeable"/> body, strict <see cref="TypeId"/> equality is
        /// required.
        /// </remarks>
        private static bool TypeIdsAreEquivalent(ExtensionObject left, ExtensionObject right)
        {
            if (left.TypeId == right.TypeId)
            {
                return true;
            }
            if (right.ResolvedBody is IEncodeable rightEncodeable &&
                TypeIdMatches(left.TypeId, rightEncodeable))
            {
                return true;
            }
            if (left.ResolvedBody is IEncodeable leftEncodeable &&
                TypeIdMatches(right.TypeId, leftEncodeable))
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Tests whether the given <paramref name="typeId"/> equals the
        /// <see cref="IEncodeable.TypeId"/>, <see cref="IEncodeable.BinaryEncodingId"/>,
        /// or <see cref="IEncodeable.XmlEncodingId"/> of the given encodeable.
        /// </summary>
        private static bool TypeIdMatches(ExpandedNodeId typeId, IEncodeable encodeable)
        {
            return typeId == encodeable.TypeId ||
                typeId == encodeable.BinaryEncodingId ||
                typeId == encodeable.XmlEncodingId;
        }

        /// <summary>
        /// Whether a JSON body can have namespace or server indexes. The text of a received body
        /// has the UaTypeId as well. It does not count, because an encoder writes the TypeId, which
        /// is mapped, instead. A TypeId with a server index cannot be written, so the text stays.
        /// </summary>
        private bool MayHaveIndexes(string json)
        {
            return IndexMapping.MayHaveIndexes(json, skipTypeId: !TypeId.IsNull && TypeId.ServerIndex == 0);
        }

        private ExtensionObject WithMappedBody(
            IServiceMessageContext messageContext,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            bool appendUris)
        {
            if (namespaceMappings == null && serverMappings == null && !appendUris)
            {
                return this;
            }
            return new ExtensionObject(
                TypeId,
                new MappedExtensionObjectBody(
                    m_rawBody!, messageContext, namespaceMappings, serverMappings, appendUris));
        }

        /// <summary>
        /// Whether the body is encoded and has the indexes of the context, and not those of a
        /// message or of a policy that retains it.
        /// </summary>
        /// <param name="mayHaveIndexes">Whether there can be an index in the body.</param>
        private bool IsUnmappedBody(out bool mayHaveIndexes)
        {
            mayHaveIndexes = m_rawBody switch
            {
                ByteString binary => !binary.IsNull,
                XmlElement xml => !xml.IsEmpty,
                string json => MayHaveIndexes(json),
                _ => false
            };
            return mayHaveIndexes || m_rawBody is string;
        }

        private bool TryDecodeValue(
            IServiceMessageContext messageContext,
            [NotNullWhen(true)] out IEncodeable? encodeable)
        {
            try
            {
                return TryDecodeRetained(messageContext, out encodeable);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A retained body is one the eager decoder did not decode (an
                // unknown type then, or a recovered failure), so it can make an
                // encodeable's Decode throw anything; a Try API answers false.
                encodeable = default;
                return false;
            }
        }

        private readonly object? m_rawBody;
    }

    /// <summary>
    /// Owns an encoded body and the codec state needed to resolve it after the
    /// original decoder and message buffer have been released.
    /// </summary>
    internal interface IExtensionObjectCapture
    {
        /// <summary>
        /// Gets the original identifier and owned, uncaptured payload.
        /// </summary>
        /// <value>The encoded value without the capture wrapper.</value>
        ExtensionObject Raw { get; }

        /// <summary>
        /// Gets the origin selected for this value.
        /// </summary>
        /// <value>The policy that validates forwarding and selects nested bodies during resolution.</value>
        IExtensionObjectCapturePolicy Policy { get; }

        /// <summary>
        /// Gets the wire envelope format, which may differ from the payload format.
        /// </summary>
        /// <value>The wire encoding, or <see langword="null"/> for a body bound without a decoder.</value>
        EncodingType? EnvelopeEncoding { get; }

        /// <summary>
        /// Decodes a fresh instance using the supplied type registrations.
        /// </summary>
        /// <param name="context">The type factory, mapping tables and limits to use for this attempt.</param>
        /// <param name="budget">The shared count of bodies in this logical delivery.</param>
        /// <returns>
        /// A new instance, or <see langword="null"/> if no codec is registered, the codec cannot create
        /// an instance, or the decoded type does not match the retained identifier.
        /// </returns>
        /// <exception cref="ServiceResultException">The body is malformed or exceeds the decoding limits.</exception>
        IEncodeable? Decode(IServiceMessageContext context, CapturedBodyBudget? budget);

        /// <summary>
        /// Checks the retained identity, mappings and size before dispatching a batch.
        /// </summary>
        /// <param name="typeId">The identifier on the outgoing ExtensionObject.</param>
        /// <param name="context">The destination message context supplying the encoding limits.</param>
        /// <exception cref="ServiceResultException">
        /// The body was relabeled, needs index remapping or exceeds the destination limits.
        /// </exception>
        void ValidateDestination(ExpandedNodeId typeId, IServiceMessageContext context);

        /// <summary>
        /// Checks that the writer can forward the original bytes without rebasing embedded indexes.
        /// </summary>
        /// <param name="typeId">The identifier on the outgoing ExtensionObject.</param>
        /// <param name="encoder">The writer that will emit the retained value.</param>
        /// <param name="namespaceMappings">Namespace index translations, or <see langword="null"/> for none.</param>
        /// <param name="serverMappings">Server index translations, or <see langword="null"/> for none.</param>
        /// <exception cref="ServiceResultException">
        /// The destination requires transcoding, relabeling or remapping, or its encoding limits would be exceeded.
        /// </exception>
        void ValidateForwarding(
            ExpandedNodeId typeId,
            IEncoder encoder,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings);
    }

    /// <summary>
    /// Stack-only inputs for a retained body. A capture can copy the limits and mappings
    /// but cannot store this view of the active reader.
    /// </summary>
    internal readonly ref struct ExtensionObjectCaptureState
    {
        /// <summary>
        /// Records the position and mappings at the start of the encoded body.
        /// </summary>
        internal ExtensionObjectCaptureState(
            IDecoder? decoder, uint nestingLevel, ushort[]? namespaceMappings, ushort[]? serverMappings)
        {
            Decoder = decoder;
            NestingLevel = nestingLevel;
            NamespaceMappings = namespaceMappings;
            ServerMappings = serverMappings;
        }

        /// <summary>
        /// Gets the reader supplying the envelope encoding and quota settings.
        /// </summary>
        internal IDecoder? Decoder { get; }

        /// <summary>
        /// Gets the nesting depth outside the body.
        /// </summary>
        internal uint NestingLevel { get; }

        /// <summary>
        /// Gets the namespace mapping in effect at the body.
        /// </summary>
        internal ushort[]? NamespaceMappings { get; }

        /// <summary>
        /// Gets the server mapping in effect at the body.
        /// </summary>
        internal ushort[]? ServerMappings { get; }
    }

    /// <summary>
    /// Shares the wire identity, mapping and quota checks across body codecs. Never
    /// retain the decoder, its mutable message context or its factory.
    /// </summary>
    internal abstract class ExtensionObjectCaptureBase : IExtensionObjectCapture
    {
        /// <summary>
        /// Snapshots limits at the body's position. SetMappingTables replaces its arrays
        /// rather than editing them, so the capture can keep the original mappings.
        /// </summary>
        protected ExtensionObjectCaptureBase(
            ExtensionObject raw, int length, IExtensionObjectCapturePolicy policy, ExtensionObjectCaptureState state)
        {
            Raw = raw;
            m_length = length;
            Policy = policy;
            EnvelopeEncoding = state.Decoder?.EncodingType;
            NestingLevel = state.NestingLevel;
            NamespaceMappings = state.NamespaceMappings;
            ServerMappings = state.ServerMappings;
            if (state.Decoder != null)
            {
                IServiceMessageContext context = state.Decoder.Context;
                m_maxStringLength = context.MaxStringLength;
                m_maxArrayLength = context.MaxArrayLength;
                m_maxByteStringLength = context.MaxByteStringLength;
                m_maxMessageSize = context.MaxMessageSize;
                m_maxNesting = GetNestingLimit(context);
                m_maxRecoveries = context.MaxDecoderRecoveries;
                CheckSize(context);
            }
        }

        /// <inheritdoc/>
        public ExtensionObject Raw { get; }

        /// <inheritdoc/>
        public IExtensionObjectCapturePolicy Policy { get; }

        /// <inheritdoc/>
        public EncodingType? EnvelopeEncoding { get; }

        /// <summary>
        /// Gets the nesting depth outside the captured payload.
        /// </summary>
        protected uint NestingLevel { get; }

        /// <summary>
        /// Gets the namespace indexes used by the original decoder.
        /// </summary>
        protected ushort[]? NamespaceMappings { get; }

        /// <summary>
        /// Gets the server indexes used by the original decoder.
        /// </summary>
        protected ushort[]? ServerMappings { get; }

        /// <summary>
        /// Only the first successful decode counts against the wire message's aggregate work limit.
        /// </summary>
        protected bool IsReplay => Volatile.Read(ref m_decoded);

        /// <inheritdoc/>
        public IEncodeable? Decode(IServiceMessageContext context, CapturedBodyBudget? budget)
        {
            if (IsReplay)
            {
                return DecodeCore(context, budget);
            }
            // Concurrent callers receive separate instances, but only one first decode may
            // consume the response budget. Failed attempts still count against that budget.
            lock (LazyInitializer.EnsureInitialized(ref m_firstDecode, static () => new Lock()))
            {
                return DecodeCore(context, budget);
            }
        }

        /// <inheritdoc/>
        public void ValidateDestination(ExpandedNodeId typeId, IServiceMessageContext context)
        {
            if (Raw.TypeId != typeId || HasRemapping(NamespaceMappings) || HasRemapping(ServerMappings))
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "An opaque ExtensionObject cannot be relabeled or rebased.");
            }
            // XML captures store the UTF-8 length of OuterXml, including when embedded in Binary.
            if (Raw.Encoding == ExtensionObjectEncoding.Xml &&
                context.MaxStringLength > 0 && m_length > context.MaxStringLength)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded, "Retained XML body exceeds MaxStringLength.");
            }
            CheckSize(context);
        }

        /// <inheritdoc/>
        public void ValidateForwarding(
            ExpandedNodeId typeId, IEncoder encoder, ushort[]? namespaceMappings, ushort[]? serverMappings)
        {
            Policy.ValidateForwarding(typeId, Raw.Encoding, encoder);
            ValidateDestination(typeId, encoder.Context);
            if ((EnvelopeEncoding == EncodingType.Xml && encoder.EncodingType == EncodingType.Binary) ||
                (EnvelopeEncoding == EncodingType.Json || Raw.Encoding == ExtensionObjectEncoding.Json) !=
                    (encoder.EncodingType == EncodingType.Json) ||
                HasRemapping(namespaceMappings) || HasRemapping(serverMappings))
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "An opaque ExtensionObject cannot be relabeled or rebased.");
            }
        }

        /// <summary>
        /// Resumes the body codec under the original and current limits.
        /// </summary>
        protected abstract IEncodeable? DecodeBody(IServiceMessageContext context, IEncodeableType activator);

        /// <summary>
        /// Selects a retention policy before the decoder activates the body type.
        /// </summary>
        /// <param name="decoder">The decoder positioned at the body.</param>
        /// <param name="typeId">The identifier read from the envelope.</param>
        /// <param name="fieldName">The containing wire field, or <see langword="null"/> if unnamed.</param>
        /// <param name="inVariant">Whether the envelope is a Variant value or element.</param>
        /// <param name="typed">Whether the destination only accepts a decoded instance.</param>
        /// <param name="selected">The policy for this body, or <see langword="null"/> for normal decoding.</param>
        /// <returns><see langword="true"/> when the body must be retained instead of decoded.</returns>
        /// <exception cref="ServiceResultException">The selected body has no identifier or no raw slot.</exception>
        internal static bool TrySelectPolicy(
            IDecoder decoder,
            ExpandedNodeId typeId,
            string? fieldName,
            bool inVariant,
            bool typed,
            [NotNullWhen(true)] out IExtensionObjectCapturePolicy? selected)
        {
            if (decoder.Context is not ServiceMessageContext { ExtensionObjectCapturePolicy: { } policy } context ||
                (typed && context.IsRetainedDecode) ||
                !policy.TrySelect(context, typeId, fieldName, inVariant, out selected))
            {
                selected = null;
                return false;
            }
            if (typed || typeId.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError,
                    "Cannot retain an ExtensionObject without its identifier and an opaque body slot.");
            }
            if (context.IsRetainedDecode)
            {
                context.CapturedNestedBodies++;
                context.CaptureBudget?.RecordNestedBody();
            }
            return true;
        }

        /// <summary>
        /// Checks each inline codec independently. A visitable parent cannot expose hidden fields of a child.
        /// </summary>
        /// <typeparam name="T">The concrete value or reference being decoded.</typeparam>
        internal static void DecodeFields<T>(IDecoder decoder, ref T value) where T : IEncodeable
        {
            if (decoder.Context is not ServiceMessageContext { IsRetainedDecode: true } context)
            {
                value.Decode(decoder);
                return;
            }
            int before = context.CapturedNestedBodies;
            value.Decode(decoder);
            ValidateNestedCaptures(context, before, value);
        }

        private int GetNestingLimit(IServiceMessageContext context)
        {
            // A binary or XML UaBody continues the enclosing JSON message's nesting budget.
            return EnvelopeEncoding == EncodingType.Json
                ? EncodingLimits.GetJsonNestingLimit(context.MaxEncodingNestingLevels)
                : context.MaxEncodingNestingLevels;
        }

        private ServiceMessageContext CreateReplayContext(IServiceMessageContext context, CapturedBodyBudget? budget)
        {
            int strings = SmallerLimit(m_maxStringLength, context.MaxStringLength);
            int arrays = SmallerLimit(m_maxArrayLength, context.MaxArrayLength);
            int bytes = SmallerLimit(m_maxByteStringLength, context.MaxByteStringLength);
            int message = SmallerLimit(m_maxMessageSize, context.MaxMessageSize);
            int nesting = Math.Min(m_maxNesting, GetNestingLimit(context));
            int recoveries = Math.Min(m_maxRecoveries, context.MaxDecoderRecoveries);
            if (EnvelopeEncoding == EncodingType.Binary && budget?.ReplayTemplate is { } template &&
                ReferenceEquals(template.Factory, context.Factory) &&
                ReferenceEquals(template.NamespaceUris, context.NamespaceUris) &&
                ReferenceEquals(template.ServerUris, context.ServerUris) &&
                ReferenceEquals(template.Telemetry, context.Telemetry) &&
                ReferenceEquals(template.ExtensionObjectCapturePolicy, Policy) &&
                template.MaxStringLength == strings && template.MaxArrayLength == arrays &&
                template.MaxByteStringLength == bytes && template.MaxMessageSize == message &&
                template.MaxEncodingNestingLevels == nesting && template.MaxDecoderRecoveries == recoveries)
            {
                return template.CopyForReplay();
            }
            var bounded = new ServiceMessageContext(
                context.Telemetry, context.Factory, context.NamespaceUris, context.ServerUris)
            {
                MaxStringLength = strings,
                MaxArrayLength = arrays,
                MaxByteStringLength = bytes,
                MaxMessageSize = message,
                MaxEncodingNestingLevels = nesting,
                MaxDecoderRecoveries = recoveries,
                ExtensionObjectCapturePolicy = Policy,
                CaptureBudget = budget,
                IsRetainedDecode = true
            };
            if (EnvelopeEncoding == EncodingType.Binary && budget is { IsBatch: true, ReplayTemplate: null })
            {
                budget.ReplayTemplate = bounded;
                return bounded.CopyForReplay();
            }
            return bounded;
        }

        private IEncodeable? DecodeCore(IServiceMessageContext context, CapturedBodyBudget? budget)
        {
            ServiceMessageContext bounded = CreateReplayContext(context, budget);
            CheckSize(bounded);
            if (!bounded.Factory.TryGetEncodeableType(Raw.TypeId, out IEncodeableType? activator))
            {
                return null;
            }
            IEncodeable? value = DecodeBody(bounded, activator);
            if (value == null)
            {
                return null;
            }
            ValidateNestedCaptures(bounded, 0, value);
            // JSON identifies the DataType even for binary or XML UaBody payloads.
            bool matches = EnvelopeEncoding switch
            {
                EncodingType.Json => ExtensionObject.AreEquivalentStructureIdentifiers(
                    Raw.TypeId, value.TypeId, bounded.NamespaceUris),
                EncodingType.Xml when ExtensionObject.AreEquivalentStructureIdentifiers(
                    Raw.TypeId, value.TypeId, bounded.NamespaceUris) => true,
                EncodingType.Binary or EncodingType.Xml => ExtensionObject.AreEquivalentStructureIdentifiers(
                    Raw.TypeId,
                    Raw.Encoding == ExtensionObjectEncoding.Binary ? value.BinaryEncodingId : value.XmlEncodingId,
                    bounded.NamespaceUris),
                _ => ExtensionObject.IsMatchingStructureIdentifier(Raw.TypeId, value, bounded.NamespaceUris)
            };
            if (!matches)
            {
                return null;
            }
            Volatile.Write(ref m_decoded, true);
            return value;
        }

        private static void ValidateNestedCaptures<T>(ServiceMessageContext context, int before, T value)
            where T : IEncodeable
        {
            if (context.CapturedNestedBodies != before && value is not IVisitableEncodeable and not IStructure)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "A codec with nested captured values must implement IVisitableEncodeable or IStructure.");
            }
        }

        private void CheckSize(IServiceMessageContext context)
        {
            if (Raw.Encoding == ExtensionObjectEncoding.Binary &&
                context.MaxByteStringLength > 0 && m_length > context.MaxByteStringLength)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded, "Retained body exceeds MaxByteStringLength.");
            }
            if (context.MaxMessageSize > 0 && m_length > context.MaxMessageSize)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded, "Retained body exceeds MaxMessageSize.");
            }
        }

        private static bool HasRemapping(ushort[]? mappings)
        {
            if (mappings != null)
            {
                for (int i = 0; i < mappings.Length; i++)
                {
                    if (mappings[i] != i)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static int SmallerLimit(int original, int current)
        {
            return original <= 0 ? current : current <= 0 ? original : Math.Min(original, current);
        }

        private readonly int m_length;
        private readonly int m_maxStringLength;
        private readonly int m_maxArrayLength;
        private readonly int m_maxByteStringLength;
        private readonly int m_maxMessageSize;
        private readonly int m_maxNesting = int.MaxValue;
        private readonly int m_maxRecoveries = int.MaxValue;
        private Lock? m_firstDecode;
        private bool m_decoded;
    }

    /// <summary>
    /// Extension object extension methods
    /// </summary>
    public static class ExtensionObjectExtensions
    {
        /// <summary>
        /// Convert encodeables to extension array
        /// </summary>
        /// <param name="encodeables"></param>
        /// <returns></returns>
        public static ArrayOf<ExtensionObject> ToExtensionObjects(
            this IEnumerable<IEncodeable> encodeables)
        {
            // return null if the input list is null.
            if (encodeables == null)
            {
                return default;
            }

            // convert each encodeable to an extension object.
            var extensibles = new List<ExtensionObject>();
            foreach (IEncodeable encodeable in encodeables)
            {
                extensibles.Add(new ExtensionObject(encodeable));
            }

            return extensibles;
        }

        /// <summary>
        /// Get structures of type T
        /// </summary>
        /// <typeparam name="T"></typeparam>
        public static ArrayOf<T> GetStructuresOf<T>(
            this ArrayOf<ExtensionObject> extensions)
            where T : IEncodeable
        {
            return ExtensionObject.ToArray<T>(extensions);
        }
    }

    /// <summary>
    /// The types of encodings that may used with an object.
    /// </summary>
    public enum ExtensionObjectEncoding : byte
    {
        /// <summary>
        /// The extension object has no body.
        /// </summary>
        None = 0,

        /// <summary>
        /// The extension object has a binary encoded body.
        /// </summary>
        Binary = 1,

        /// <summary>
        /// The extension object has an XML encoded body.
        /// </summary>
        Xml = 2,

        /// <summary>
        /// The extension object has an encodeable object body.
        /// </summary>
        EncodeableObject = 3,

        /// <summary>
        /// The extension object has a JSON encoded body.
        /// </summary>
        Json = 4
    }
}
