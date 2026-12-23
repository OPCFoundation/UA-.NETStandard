// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;
using Opc.Ua.Encoders;

namespace Opc.Ua.WotCon.Bindings
{
    /// <summary>
    /// Translates namespace-bearing values using the stack's URI-based JSON
    /// codec. The codec preserves arrays, matrices, optional fields and union
    /// switches; no reflection or boxed value access is required.
    /// </summary>
    public static class WotBindingValueMapper
    {
        /// <summary>
        /// Resolves a selected field's portable BrowseName without modifying the namespace table.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <param name="element">The selected field element.</param>
        /// <param name="namespaceUris">The namespace URIs.</param>
        public static QualifiedName ResolveBrowseName(string element, NamespaceTable namespaceUris)
        {
            if (element is null)
            {
                throw new ArgumentNullException(nameof(element));
            }
            if (namespaceUris is null)
            {
                throw new ArgumentNullException(nameof(namespaceUris));
            }
            string? namespaceUri = null;
            string name = element;
            if (element.StartsWith("nsu=", StringComparison.Ordinal))
            {
                int separator = element.IndexOf(';', 4, StringComparison.Ordinal);
                if (separator <= 4 || separator + 1 >= element.Length)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadBrowseNameInvalid,
                        $"The event select-clause path element '{element}' is not a valid " +
                        "NamespaceUri-qualified browse name.");
                }
                namespaceUri = CoreUtils.UnescapeUri(element.AsSpan(4, separator - 4));
                name = element[(separator + 1)..];
            }
            else if (element.Length > 0 && element[0] == '{')
            {
                int separator = element.IndexOf('}', 1, StringComparison.Ordinal);
                if (separator <= 1 || separator + 1 >= element.Length)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadBrowseNameInvalid,
                        $"The event select-clause path element '{element}' is not a valid " +
                        "NamespaceUri-qualified browse name.");
                }
                namespaceUri = element[1..separator];
                name = element[(separator + 1)..];
            }
            if (namespaceUri is null)
            {
                return QualifiedName.From(name);
            }
            int index = namespaceUris.GetIndex(namespaceUri);
            if (index < 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadBrowseNameInvalid,
                    $"The event select clause names the namespace '{namespaceUri}', which the " +
                    "Server's namespace table does not hold.");
            }
            return new QualifiedName(name, checked((ushort)index));
        }

        /// <summary>
        /// Gets whether a value can contain namespace or server indexes.
        /// </summary>
        public static bool RequiresContext(in Variant value)
        {
            return !value.IsNull &&
                value.TypeInfo.BuiltInType is
                    BuiltInType.NodeId or BuiltInType.ExpandedNodeId or BuiltInType.QualifiedName or
                    BuiltInType.ExtensionObject or BuiltInType.DataValue or BuiltInType.Variant;
        }

        /// <summary>
        /// Translates a value into the target context. The namespace and server tables
        /// of the target are never extended: an unknown namespace requiring a target-local
        /// index fails explicitly; absolute ExpandedNodeIds can remain portable.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <param name="value">The value to translate.</param>
        /// <param name="source">The service message context.</param>
        /// <param name="target">The service message context.</param>
        public static Variant Translate(
            in Variant value,
            IServiceMessageContext source,
            IServiceMessageContext target)
        {
            return TryTranslate(value, source, target, out Variant translated) ? translated : throw UnknownUri();
        }

        /// <summary>
        /// Translates a value into the target context.
        /// </summary>
        /// <param name="value">The value to translate.</param>
        /// <param name="source">The context the value was received in.</param>
        /// <param name="target">The context to translate the value to.</param>
        /// <param name="allowNamespaceGrowth">Ignored: the target is never extended.</param>
        [Obsolete("The target is never extended with received URIs. Use the overload without allowNamespaceGrowth.")]
        public static Variant Translate(
            in Variant value,
            IServiceMessageContext source,
            IServiceMessageContext target,
            bool allowNamespaceGrowth)
        {
            return Translate(value, source, target);
        }

        /// <summary>
        /// Translates a value into the target context, unless it names a namespace or server
        /// that the target does not know.
        /// </summary>
        /// <remarks>
        /// Devices choose the URIs in their values, and the tables of a server cannot shrink, so a
        /// device must not be able to add to them. An unknown URI is therefore an expected result
        /// and not an exception, because a device may send one with every notification.
        /// </remarks>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ServiceResultException">The value is invalid in its source context.</exception>
        /// <param name="value">The value to translate.</param>
        /// <param name="source">The context the value was received in.</param>
        /// <param name="target">The context to translate the value to.</param>
        /// <param name="translated">The translated value.</param>
        /// <returns><c>false</c> if the target does not know a URI the value needs.</returns>
        internal static bool TryTranslate(
            in Variant value,
            IServiceMessageContext source,
            IServiceMessageContext target,
            out Variant translated)
        {
            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            if (target is null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            if (!RequiresContext(value))
            {
                translated = value;
                return true;
            }
            if (!ValidateReferences(value, source, target, 0))
            {
                translated = Variant.Null;
                return false;
            }
            using var decoder = new JsonDecoder(GetPortableText(value, source), target, new JsonDecoderOptions
            {
                ParseStrict = true,
                UpdateNamespaceTable = false
            });
            translated = decoder.ReadVariant("Value");
            return true;
        }

        /// <summary>
        /// Gets a text that names the namespaces and servers of a value by their URIs. It does not
        /// depend on the tables of the source, so equal texts mean equal values. Equal values can
        /// have different texts, compare them with <see cref="IsSamePortableValue"/>.
        /// </summary>
        /// <exception cref="ServiceResultException">The text exceeds the limits of the source.</exception>
        /// <param name="value">The value, which is valid in its source context.</param>
        /// <param name="source">The context the value was received in.</param>
        internal static string GetPortableText(in Variant value, IServiceMessageContext source)
        {
            using var encoder = new JsonEncoder(source, s_encoding);
            encoder.WriteVariant("Value", value);
            string encoded = encoder.CloseAndReturnText();
            if (source.MaxMessageSize > 0 && Encoding.UTF8.GetByteCount(encoded) > source.MaxMessageSize)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            return encoded;
        }

        /// <summary>
        /// Compares two texts of <see cref="GetPortableText"/>. An ExpandedNodeId can name the
        /// OPC UA namespace by its URI or by index 0, so texts that differ are compared again in
        /// the form that decoding gives them.
        /// </summary>
        /// <param name="left">The text of a value.</param>
        /// <param name="right">The text of a value that was received in the context.</param>
        /// <param name="context">The context to decode the values in, which does not change.</param>
        internal static bool IsSamePortableValue(string left, string right, IServiceMessageContext context)
        {
            if (left == right)
            {
                return true;
            }
            try
            {
                return Normalize(left, context) == Normalize(right, context);
            }
            catch (ServiceResultException)
            {
                // a value that names a URI the context does not have is a different one.
                return false;
            }
        }

        private static string Normalize(string text, IServiceMessageContext context)
        {
            using var decoder = new JsonDecoder(text, context, new JsonDecoderOptions
            {
                ParseStrict = true,
                UpdateNamespaceTable = false
            });
            return GetPortableText(decoder.ReadVariant("Value"), context);
        }

        /// <summary>
        /// Validates that every reference in the value resolves within the context.
        /// </summary>
        /// <param name="value">The value to validate.</param>
        /// <param name="context">The service message context.</param>
        internal static void ValidateContext(in Variant value, IServiceMessageContext context)
        {
            if (!ValidateReferences(value, context, context, 0))
            {
                throw UnknownUri();
            }
        }

        private static ServiceResultException UnknownUri()
        {
            return new ServiceResultException(
                StatusCodes.BadNodeIdInvalid, "An invocation value names a namespace absent from its target.");
        }

        /// <summary>
        /// Checks the references of a value, and returns <c>false</c> if the target does not know
        /// a URI that one of them needs.
        /// </summary>
        private static bool ValidateReferences(
            in Variant value,
            IServiceMessageContext context,
            IServiceMessageContext target,
            int depth)
        {
            if (!RequiresContext(value))
            {
                return true;
            }
            if (depth >= context.MaxEncodingNestingLevels)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            if (value.TypeInfo.ValueRank != ValueRanks.Scalar)
            {
                foreach (Variant item in Elements(value))
                {
                    if (!ValidateReferences(item, context, target, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            }
            if (value.TryGetValue(out NodeId node))
            {
                ValidateIndex(node.NamespaceIndex, context.NamespaceUris);
                return IsKnownNamespace(node.NamespaceIndex, context.NamespaceUris, target.NamespaceUris);
            }
            if (value.TryGetValue(out QualifiedName name))
            {
                ValidateIndex(name.NamespaceIndex, context.NamespaceUris);
                return IsKnownNamespace(name.NamespaceIndex, context.NamespaceUris, target.NamespaceUris);
            }
            if (value.TryGetValue(out ExpandedNodeId expanded))
            {
                return ValidateExpanded(expanded, context, target, encodingId: false);
            }
            if (value.TryGetValue(out DataValue data))
            {
                return ValidateReferences(data.WrappedValue, context, target, depth + 1);
            }
            if (value.TryGetValue(out ExtensionObject extension))
            {
                if (!ValidateExpanded(extension.TypeId, context, target, encodingId: true))
                {
                    return false;
                }
                if (extension.Encoding == ExtensionObjectEncoding.None)
                {
                    return true;
                }
                if (extension.Encoding != ExtensionObjectEncoding.EncodeableObject ||
                    !extension.TryGetValue(out IEncodeable? body, context))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNotSupported,
                        "Namespace translation requires decoded structured values, not opaque ExtensionObjects.");
                }
                IStructure structure = body as IStructure ?? InspectStructure(body, context);
                foreach (IStructureField field in structure.GetFields())
                {
                    string? fieldName = field.Name;
                    if (string.IsNullOrEmpty(fieldName))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadDecodingError, "A structured invocation value contains an unnamed field.");
                    }
                    if (!ValidateReferences(structure[fieldName], context, target, depth + 1))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static Structure InspectStructure(IEncodeable body, IServiceMessageContext context)
        {
            var namespaces = new NamespaceTable(context.NamespaceUris);
            if (!context.Factory.TryGetEncodeableType(body.TypeId, out IEncodeableType? type) ||
                type is not IDataTypeDefinitionSource metadata ||
                metadata.GetDataTypeDefinition(namespaces) is not StructureDefinition definition)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "Namespace translation requires registered Structure metadata for decoded encodeables.");
            }
            var fieldTypes = new Dictionary<string, BuiltInType>(StringComparer.Ordinal);
            foreach (StructureField field in definition.Fields)
            {
                if (string.IsNullOrEmpty(field.Name))
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError,
                        "The registered Structure metadata contains an unnamed field.");
                }
                var fieldId = NodeId.ToExpandedNodeId(field.DataType, namespaces);
                BuiltInType fieldType = context.Factory.TryGetEnumeratedType(fieldId, out _)
                    ? BuiltInType.Enumeration : TypeInfo.GetBuiltInType(field.DataType);
                if (!fieldTypes.TryAdd(field.Name, fieldType))
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError,
                        "The registered Structure metadata contains duplicate fields.");
                }
            }
            Structure structure = definition.StructureType switch
            {
                StructureType.Structure => new Structure(
                    type.XmlName, body.TypeId, body.BinaryEncodingId, body.XmlEncodingId, definition, fieldTypes),
                StructureType.StructureWithOptionalFields => new StructureWithOptionalFields(
                    type.XmlName, body.TypeId, body.BinaryEncodingId, body.XmlEncodingId, definition, fieldTypes),
                StructureType.Union => new Encoders.Union(
                    type.XmlName, body.TypeId, body.BinaryEncodingId, body.XmlEncodingId, definition, fieldTypes),
                _ => throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The decoded encodeable requires an inspectable Structure for its native layout.")
            };
            // A binary inspection copy retains even invalid source indexes, so validation cannot
            // accidentally repair an unknown index while converting it to a URI.
            var inspectionContext = new ServiceMessageContext(context, context.Telemetry)
            {
                NamespaceUris = namespaces,
                ServerUris = new StringTable(context.ServerUris)
            };
            using var encoder = new BinaryEncoder(inspectionContext);
            body.Encode(encoder);
            byte[] encoded = encoder.CloseAndReturnBuffer() ??
                throw new ServiceResultException(StatusCodes.BadEncodingError,
                    "The decoded encodeable did not produce an inspection buffer.");
            if (context.MaxMessageSize > 0 && encoded.Length > context.MaxMessageSize)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            using var decoder = new BinaryDecoder(encoded, inspectionContext);
            structure.Decode(decoder);
            if (decoder.Position != encoded.Length)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError,
                    "The decoded encodeable does not match its registered Structure metadata.");
            }
            return structure;
        }

        private static bool ValidateExpanded(
            ExpandedNodeId value,
            IServiceMessageContext context,
            IServiceMessageContext target,
            bool encodingId)
        {
            if (string.IsNullOrEmpty(value.NamespaceUri))
            {
                ValidateIndex(value.NamespaceIndex, context.NamespaceUris);
                if (encodingId &&
                    !IsKnownNamespace(value.NamespaceIndex, context.NamespaceUris, target.NamespaceUris))
                {
                    return false;
                }
            }
            else if (encodingId && target.NamespaceUris.GetIndex(value.NamespaceUri!) < 0)
            {
                return false;
            }
            ValidateIndex(value.ServerIndex, context.ServerUris);
            return value.ServerIndex == 0 ||
                target.ServerUris.GetIndex(context.ServerUris.GetString(value.ServerIndex)!) >= 0;
        }

        private static bool IsKnownNamespace(ushort index, NamespaceTable source, NamespaceTable target)
        {
            return index == 0 || target.GetIndex(source.GetString(index)!) >= 0;
        }

        private static void ValidateIndex(uint index, StringTable table)
        {
            if (index != 0 && (index >= table.Count || string.IsNullOrEmpty(table.GetString(index))))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdInvalid, "An invocation value has no source namespace or server mapping.");
            }
        }

        /// <summary>
        /// Converts supported array variants into their individual variant elements.
        /// </summary>
        /// <param name="value">The array variant whose individual elements are requested.</param>
        internal static ArrayOf<Variant> Elements(in Variant value)
        {
            if (value.TryGetValue(out ArrayOf<NodeId> nodes))
            {
                return nodes.ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out ArrayOf<ExpandedNodeId> expanded))
            {
                return expanded.ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out ArrayOf<QualifiedName> names))
            {
                return names.ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out ArrayOf<DataValue> data))
            {
                return data.ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out ArrayOf<ExtensionObject> extensions))
            {
                return extensions.ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out ArrayOf<Variant> variants))
            {
                return variants;
            }
            if (value.TryGetValue(out MatrixOf<NodeId> nodeMatrix))
            {
                return nodeMatrix.ToArrayOf(out _).ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out MatrixOf<ExpandedNodeId> expandedMatrix))
            {
                return expandedMatrix.ToArrayOf(out _).ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out MatrixOf<QualifiedName> nameMatrix))
            {
                return nameMatrix.ToArrayOf(out _).ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out MatrixOf<DataValue> dataMatrix))
            {
                return dataMatrix.ToArrayOf(out _).ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out MatrixOf<ExtensionObject> extensionMatrix))
            {
                return extensionMatrix.ToArrayOf(out _).ConvertAll(static item => new Variant(item));
            }
            if (value.TryGetValue(out MatrixOf<Variant> variantMatrix))
            {
                return variantMatrix.ToArrayOf(out _);
            }
            throw new ServiceResultException(StatusCodes.BadTypeMismatch);
        }

        private static readonly JsonEncoderOptions s_encoding = JsonEncoderOptions.Verbose with
        {
            IgnoreUnionSwitchField = false,
            IgnoreOptionalFieldEncodingMask = false,
            EnumerationAsNumber = true
        };
    }
}
