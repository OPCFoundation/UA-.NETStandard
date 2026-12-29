// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Contracts;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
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
        internal ExtensionObject(ExpandedNodeId typeId, DeferredExtensionObjectBody body)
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

        private bool TryDecodeValue(
            IServiceMessageContext messageContext,
            [NotNullWhen(true)] out IEncodeable? encodeable,
            bool appendUris = false)
        {
            try
            {
                encodeable = ResolvedBody switch
                {
                    ByteString binary when !binary.IsNull =>
                        DecodeBinary(binary, messageContext),
                    XmlElement xml =>
                        DecodeXml(xml, messageContext),
                    string json =>
                        DecodeJson(json, messageContext, appendUris),
                    _ => default
                };
                return encodeable != null &&
                    IsMatchingStructureIdentifier(
                        TypeId,
                        encodeable,
                        messageContext.NamespaceUris);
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

        private IEncodeable? DecodeBinary(ByteString binary, IServiceMessageContext messageContext)
        {
            if (!messageContext.Factory.TryGetEncodeableType(TypeId, out IEncodeableType? activator))
            {
                return default;
            }

            IEncodeable encodeable = activator.CreateInstance();
            ReadOnlyMemory<byte> memory = binary;
            using BinaryDecoder decoder = MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment)
                ? new BinaryDecoder(segment, messageContext)
                : new BinaryDecoder(memory.ToArray(), messageContext);
            // The end of the body is passed on, because a Decimal has no length of its own.
            var mapped = m_rawBody as MappedExtensionObjectBody;
            decoder.InheritDecodingState(
                mapped?.NamespaceMappings,
                mapped?.ServerMappings,
                nestingLevel: 0,
                bodyEnd: binary.Length,
                undefinedIndexesAreUnknown: mapped != null,
                keepsMappingsWithBodies: mapped != null);
            encodeable.Decode(decoder);

            // The body is the whole encodeable (OPC 10000-6 5.2.2.15), as the
            // eager decoder enforces with its Length check; trailing bytes mean
            // the body is not a value of this type.
            if (decoder.Position != binary.Length)
            {
                return default;
            }
            return encodeable;
        }

        private IEncodeable? DecodeXml(XmlElement xml, IServiceMessageContext messageContext)
        {
            if (!messageContext.Factory.TryGetEncodeableType(TypeId, out _))
            {
                return default;
            }

            System.Xml.XmlElement? xmlElement = xml.AsXmlElement();
            if (xmlElement == null)
            {
                return default;
            }

            // read the nodes, not the OuterXml, which is quadratic in the
            // nesting depth.
            using var reader = new System.Xml.XmlNodeReader(xmlElement);
            using var decoder = new XmlDecoder(reader, messageContext);
            if (m_rawBody is MappedExtensionObjectBody mapped)
            {
                decoder.InheritDecodingState(
                    mapped.NamespaceMappings,
                    mapped.ServerMappings,
                    nestingLevel: 0,
                    // the binary bodies in this one stay encoded, so nothing counts there
                    recoveries: new DecoderRecoveries(),
                    undefinedIndexesAreUnknown: true,
                    keepsMappingsWithBodies: true);
            }
            decoder.PushNamespace(xmlElement.NamespaceURI);
            try
            {
                return decoder.ReadEncodeable<IEncodeable>(
                    xmlElement.LocalName,
                    TypeId);
            }
            finally
            {
                decoder.PopNamespace();
            }
        }

        private IEncodeable? DecodeJson(string json, IServiceMessageContext messageContext, bool appendUris)
        {
            if (!messageContext.Factory.TryGetEncodeableType(TypeId, out _))
            {
                return default;
            }

            var mapped = m_rawBody as MappedExtensionObjectBody;
            using var decoder = new JsonDecoder(
                "{\"" + JsonProperties.UaBody + "\":" + json + "}",
                messageContext,
                new JsonDecoderOptions { UpdateNamespaceTable = appendUris || mapped?.AppendUris == true });
            if (mapped != null)
            {
                decoder.SetIndexMappings(mapped.NamespaceMappings, mapped.ServerMappings, keepWithBodies: true);
            }
            return decoder.ReadEncodeable<IEncodeable>(JsonProperties.UaBody, TypeId);
        }

        private static bool IsMatchingStructureIdentifier(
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

        private static bool AreEquivalentStructureIdentifiers(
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
        /// Tests if the extension object is null.
        /// </summary>
        public bool IsNull => TypeId.IsNull && ResolvedBody == null;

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

            if (messageContext == null)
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
        /// context the extension object was received with.
        /// </summary>
        /// <param name="messageContext">The context the extension object belongs to.</param>
        internal bool HasOtherIndexesThan(IServiceMessageContext messageContext)
        {
            return m_rawBody is MappedExtensionObjectBody mapped && !mapped.HasIndexesOf(messageContext);
        }

        /// <summary>
        /// Keeps with a body that is not decoded how to translate its namespace and server
        /// indexes to those of the context it was received with. Returns the extension object
        /// itself if it has no such body.
        /// </summary>
        /// <param name="namespaceMappings">The index in the context for each namespace index in
        /// the body.</param>
        /// <param name="serverMappings">The index in the context for each server index in the
        /// body.</param>
        /// <param name="appendUris">Whether a namespace or server URI in a JSON body that the
        /// context does not know is appended to its tables when the body is decoded.</param>
        [Pure]
        internal ExtensionObject WithIndexMappings(
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            bool appendUris = false)
        {
            switch (m_rawBody)
            {
                case ByteString { IsNull: false }:
                case XmlElement { IsEmpty: false }:
                    break;
                case string json when MayHaveIndexes(json):
                    break;
                case string when appendUris:
                    // there are no indexes to translate, so only the URIs matter
                    namespaceMappings = null;
                    serverMappings = null;
                    break;
                default:
                    return this;
            }
            return new ExtensionObject(
                TypeId,
                new MappedExtensionObjectBody(m_rawBody, namespaceMappings, serverMappings, appendUris));
        }

        /// <summary>
        /// Returns the extension object with its body decoded, so that an encoder can translate
        /// the namespace and server indexes in the body. A JSON body without indexes is not
        /// decoded: nothing in it is to translate.
        /// </summary>
        /// <param name="messageContext">The context the extension object belongs to.</param>
        /// <param name="appendUris">Whether a namespace or server URI in a JSON body that the
        /// context does not know is appended to its tables. Otherwise the decoded body does not
        /// have the URI: a NodeId becomes a string in namespace 0 (OPC 10000-6 §5.4.2.10).</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadEncodingError"/>
        /// if the body cannot be decoded.</exception>
        [Pure]
        internal ExtensionObject WithDecodedBody(IServiceMessageContext messageContext, bool appendUris = false)
        {
            object? body = ResolvedBody;
            if (body is null or IEncodeable or ByteString { IsNull: true } or XmlElement { IsEmpty: true } ||
                (body is string json && !MayHaveIndexes(json)))
            {
                return this;
            }
            if (TryDecodeValue(messageContext, out IEncodeable? encodeable, appendUris))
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
        /// Whether a JSON body can have namespace or server indexes. The text of a received body
        /// has the UaTypeId as well. It does not count, because an encoder writes the TypeId, which
        /// is mapped, instead. A TypeId with a server index cannot be written, so the text stays.
        /// </summary>
        private bool MayHaveIndexes(string json)
        {
            return IndexMapping.MayHaveIndexes(json, skipTypeId: !TypeId.IsNull && TypeId.ServerIndex == 0);
        }

        /// <summary>
        /// Drops a body decoded on first use after it was dispatched; the extension
        /// object has no value afterwards. Other bodies are not affected.
        /// </summary>
        internal void ReleaseDeferredBody()
        {
            (m_rawBody as DeferredExtensionObjectBody)?.Release();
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
            (m_rawBody as DeferredExtensionObjectBody)?.Release(recycle);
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
            (m_rawBody as DeferredExtensionObjectBody)?.Rewind(onDecodedAgain, state);
        }

        /// <summary>
        /// Whether the body was kept as bytes to be decoded on first use.
        /// </summary>
        internal bool IsDeferred => m_rawBody is DeferredExtensionObjectBody;

        /// <summary>
        /// The encoded length of a body kept as bytes to be decoded on first use,
        /// or -1 when the body is not deferred.
        /// </summary>
        internal int DeferredBodyLength =>
            m_rawBody is DeferredExtensionObjectBody deferred ? deferred.Length : -1;

        /// <summary>
        /// The body, decoding a deferred one on first use.
        /// </summary>
        private object? ResolvedBody => m_rawBody switch
        {
            DeferredExtensionObjectBody deferred => deferred.Value,
            MappedExtensionObjectBody mapped => mapped.Body,
            _ => m_rawBody
        };

        private readonly object? m_rawBody;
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
