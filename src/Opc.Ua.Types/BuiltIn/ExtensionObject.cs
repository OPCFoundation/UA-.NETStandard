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

        private ExtensionObject(ExpandedNodeId typeId, RetainedExtensionObjectBody body)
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

        /// <summary>
        /// The origin policy, if this body must stay raw until explicitly resolved.
        /// </summary>
        internal IRetainedBodyPolicy? RetentionPolicy => (m_rawBody as RetainedExtensionObjectBody)?.Policy;

        /// <summary>
        /// The wire envelope, distinct from the encoding of an opaque JSON UaBody.
        /// </summary>
        internal EncodingType? RetainedEnvelopeEncoding => (m_rawBody as RetainedExtensionObjectBody)?.EnvelopeEncoding;

        /// <summary>
        /// Validates the retained identity and quotas before starting a batched request.
        /// </summary>
        internal void ValidateDestination(IServiceMessageContext context)
        {
            (m_rawBody as RetainedExtensionObjectBody)?.ValidateDestination(TypeId, context);
        }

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
            if (!TypeIdsAreEquivalent(this, value))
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

        /// <summary>
        /// Decodes a new instance without replacing the original body. Unlike the public
        /// probes, a conversion requested by the owner must preserve decoder failures.
        /// </summary>
        internal bool TryDecodeRetained(
            IServiceMessageContext context,
            [NotNullWhen(true)] out IEncodeable? value)
        {
            value = null;
            var retained = m_rawBody as RetainedExtensionObjectBody;
            if (retained != null)
            {
                if (TypeId != retained.Raw.TypeId)
                {
                    return false;
                }
                context = retained.CreateDecodeContext(context);
            }
            IEncodeable? decoded = ResolvedBody switch
            {
                ByteString binary when !binary.IsNull => DecodeBinary(binary, context, retained),
                XmlElement xml => DecodeXml(xml, context, retained),
                string json => DecodeJson(json, context, retained),
                _ => null
            };
            if (decoded == null)
            {
                return false;
            }

            // A wire id has a specific role. User-constructed bodies and legacy
            // probes continue to accept any of the encodeable's identifiers.
            bool matches = retained?.EnvelopeEncoding switch
            {
                EncodingType.Json => AreEquivalentStructureIdentifiers(TypeId, decoded.TypeId, context.NamespaceUris),
                EncodingType.Xml when AreEquivalentStructureIdentifiers(
                    TypeId, decoded.TypeId, context.NamespaceUris) => true,
                EncodingType.Binary or EncodingType.Xml => AreEquivalentStructureIdentifiers(
                    TypeId,
                    Encoding == ExtensionObjectEncoding.Binary ? decoded.BinaryEncodingId : decoded.XmlEncodingId,
                    context.NamespaceUris),
                _ => IsMatchingStructureIdentifier(TypeId, decoded, context.NamespaceUris)
            };
            if (matches)
            {
                value = decoded;
            }
            return matches;
        }

        private IEncodeable? DecodeBinary(
            ByteString binary,
            IServiceMessageContext messageContext,
            RetainedExtensionObjectBody? retained)
        {
            if (!messageContext.Factory.TryGetEncodeableType(TypeId, out IEncodeableType? activator))
            {
                return default;
            }

            ReadOnlyMemory<byte> memory = binary;
            using BinaryDecoder decoder = MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment)
                ? new BinaryDecoder(segment, messageContext)
                : new BinaryDecoder(memory.ToArray(), messageContext);
            IEncodeable encodeable;
            if (retained != null)
            {
                decoder.InheritDecodingState(
                    retained.NamespaceMappings,
                    retained.ServerMappings,
                    retained.NestingLevel,
                    binary.Length,
                    retained.Recoveries);
                encodeable = decoder.ReadEncodeable<IEncodeable>(null, TypeId);
            }
            else
            {
                encodeable = activator.CreateInstance();
                encodeable.Decode(decoder);
            }

            // The body is the whole encodeable (OPC 10000-6 5.2.2.15), as the
            // eager decoder enforces with its Length check; trailing bytes mean
            // the body is not a value of this type.
            if (decoder.Position != binary.Length)
            {
                return default;
            }
            return encodeable;
        }

        private IEncodeable? DecodeXml(
            XmlElement xml,
            IServiceMessageContext messageContext,
            RetainedExtensionObjectBody? retained)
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

            using var decoder = new XmlDecoder(
                xmlElement, messageContext, retained?.XmlOptions ?? XmlDecoderOptions.Default);
            if (retained != null)
            {
                decoder.InheritDecodingState(
                    retained.NamespaceMappings, retained.ServerMappings, retained.NestingLevel);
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

        private IEncodeable? DecodeJson(
            string json,
            IServiceMessageContext messageContext,
            RetainedExtensionObjectBody? retained)
        {
            if (!messageContext.Factory.TryGetEncodeableType(TypeId, out _))
            {
                return default;
            }

            if (retained != null)
            {
                using var bodyDecoder = new JsonDecoder(json, messageContext, retained.JsonOptions);
                return bodyDecoder.ReadRetainedBody(TypeId, retained);
            }
            using var decoder = new JsonDecoder(
                "{\"" + JsonProperties.UaBody + "\":" + json + "}",
                messageContext);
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

            if (messageContext == null || m_rawBody is RetainedExtensionObjectBody)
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
            if (m_rawBody is RetainedExtensionObjectBody retained)
            {
                return new ExtensionObject(typeId, retained);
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
        /// Keeps the original wire identity without introducing a constructor overload
        /// that would capture calls to <c>new ExtensionObject(null)</c>.
        /// </summary>
        internal static ExtensionObject FromRetainedBody(RetainedExtensionObjectBody body)
        {
            return new ExtensionObject(body.Raw.TypeId, body);
        }

        /// <summary>
        /// Binds a previously unbound opaque body. A caller-supplied byte slice may
        /// outlive its backing store; decoder-owned buffers are bound at the read site.
        /// </summary>
        internal ExtensionObject WithRetentionPolicy(IRetainedBodyPolicy policy)
        {
            if (m_rawBody is not (ByteString or string or XmlElement))
            {
                return this;
            }
            ExtensionObject raw = m_rawBody is ByteString bytes ? new ExtensionObject(TypeId, bytes.Copy()) : this;
            return FromRetainedBody(new RetainedExtensionObjectBody(raw, policy));
        }

        /// <summary>
        /// Checks the origin and codec mappings before a writer emits an opaque envelope.
        /// </summary>
        internal void ValidateForwarding(IEncoder encoder, ushort[]? namespaceMappings, ushort[]? serverMappings)
        {
            if (m_rawBody is RetainedExtensionObjectBody retained)
            {
                retained.ValidateForwarding(TypeId, encoder, namespaceMappings, serverMappings);
            }
        }

        /// <summary>
        /// Typed-only fields cannot report a retained or unknown subtype as a successful null.
        /// </summary>
        /// <typeparam name="T">The required field type.</typeparam>
        internal T GetTypedBody<T>(IServiceMessageContext context) where T : IEncodeable
        {
            if (TryGetValue(out T? value))
            {
                return value;
            }
            if (!IsNull && context is ServiceMessageContext { RetainedBodyPolicy: not null } or
                ServiceMessageContext { IsRetainedDecode: true })
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Cannot represent ExtensionObject '{0}' as '{1}'.",
                    TypeId, typeof(T).Name);
            }
            return default!;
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
            RetainedExtensionObjectBody retained => retained.Raw.m_rawBody,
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
