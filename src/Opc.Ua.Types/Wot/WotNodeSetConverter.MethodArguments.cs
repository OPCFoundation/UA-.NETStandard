// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Export;
using Opc.Ua.Types;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// Supplies captured native argument properties without transferring dependency node ownership.
    /// </summary>
    internal interface IWotArgumentPropertyResolver
    {
        /// <summary>
        /// Resolves an argument property's portable identity in its original namespace context.
        /// </summary>
        ValueTask<WotNodeSetConverter.WotArgumentProperty?> ResolveArgumentPropertyAsync(
            string nodeId,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// The Method argument mapping of WoT Binding Sections 9.1 and 6.11.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A UA Method becomes a WoT action, and its input and output arguments
    /// become that action's <c>input</c> and <c>output</c> DataSchemas. In the
    /// address space those arguments are not attributes of the Method: they are
    /// the <c>Argument</c> structures held by its <c>InputArguments</c> and
    /// <c>OutputArguments</c> Properties. Mapping the affordance therefore
    /// means decoding and rebuilding those values, which is what this file
    /// does in both directions.
    /// </para>
    /// <para>
    /// OPC UA Method arguments are positional, and RFC 8259 gives JSON object
    /// members no order, so the order is carried explicitly in
    /// <c>uav:fieldOrder</c> (Section 6.11.4) rather than taken from JSON
    /// member order. Where a document states no order and none follows from the
    /// Condition Method the action invokes, the arguments are reported and left
    /// to preservation instead of being invented.
    /// </para>
    /// </remarks>
    public static partial class WotNodeSetConverter
    {
        /// <summary>
        /// The BrowseName of the Property holding a Method's input arguments,
        /// in the base OPC UA namespace (OPC 10000-5).
        /// </summary>
        internal const string InputArgumentsBrowseName = "InputArguments";

        /// <inheritdoc cref="InputArgumentsBrowseName"/>
        internal const string OutputArgumentsBrowseName = "OutputArguments";

        /// <summary>
        /// The WoT member carrying an action's input DataSchema.
        /// </summary>
        internal const string InputMember = "input";

        /// <inheritdoc cref="InputMember"/>
        internal const string OutputMember = "output";

        /// <summary>
        /// The <c>Argument</c> DataType and its default XML encoding
        /// (OPC 10000-5).
        /// </summary>
        private const string ArgumentDataType = "i=296";

        /// <inheritdoc cref="ArgumentDataType"/>
        private const string ArgumentXmlEncoding = "i=297";

        /// <summary>
        /// The default name given to the one argument a bare DataSchema
        /// denotes, where the document supplies no name for it.
        /// </summary>
        /// <remarks>
        /// An <c>Argument</c> is identified by position in an OPC 10000-4
        /// <c>Call</c>; its <c>Name</c> is descriptive. A schema that is one
        /// value rather than a member map - the shape a Union-typed input takes
        /// - therefore still yields a complete Argument, and only its
        /// descriptive name has to be supplied.
        /// </remarks>
        private const string DefaultInputArgumentName = "Input";

        /// <inheritdoc cref="DefaultInputArgumentName"/>
        private const string DefaultOutputArgumentName = "Output";

        /// <summary>
        /// One decoded or authored <c>Argument</c>.
        /// </summary>
        internal readonly record struct WotMethodArgument(
            string Name,
            string? DataType,
            int ValueRank,
            string? ArrayDimensions,
            Export.LocalizedText[]? Description,
            string? ReadableDataType = null);

        /// <summary>
        /// Captures an argument property's decoded value using portable datatype identities.
        /// </summary>
        internal sealed record WotArgumentProperty(string Name, ArrayOf<WotMethodArgument> Arguments);

        /// <summary>
        /// Gets whether preserved method signatures require readable argument validation.
        /// </summary>
        private static bool HasMethodArgumentSchemas(WotDocument document)
        {
            foreach (JsonElement action in document.Actions.Values)
            {
                if (action.ValueKind == JsonValueKind.Object &&
                    (action.TryGetProperty(InputMember, out _) || action.TryGetProperty(OutputMember, out _)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Captures argument metadata before the source namespace table leaves scope.
        /// </summary>
        internal static WotArgumentProperty? DescribeArgumentProperty(UANode node, UANodeSet nodeSet)
        {
            if (node is not UAVariable variable)
            {
                return null;
            }
            string? name = IsBaseNamespaceBrowseName(variable.BrowseName, InputArgumentsBrowseName)
                ? InputArgumentsBrowseName
                : IsBaseNamespaceBrowseName(variable.BrowseName, OutputArgumentsBrowseName)
                    ? OutputArgumentsBrowseName : null;
            if (name is null)
            {
                return null;
            }
            if (!TryDecodeArguments(variable.Value, out List<WotMethodArgument> arguments))
            {
                return new WotArgumentProperty(name, default);
            }
            for (int index = 0; index < arguments.Count; index++)
            {
                arguments[index] = arguments[index] with
                {
                    DataType = ToPortableDataTypeId(arguments[index].DataType, nodeSet)
                };
            }
            return new WotArgumentProperty(name, arguments.ToArrayOf());
        }

        /// <summary>
        /// Resolves externally held argument properties without adding their nodes to source partitions.
        /// </summary>
        private static async ValueTask<Dictionary<string, WotArgumentProperty>> ResolveExportArgumentPropertiesAsync(
            UANodeSet nodeSet,
            IWotNodeResolver? nodeResolver,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken,
            bool requireComplete = true)
        {
            var properties = new Dictionary<string, WotArgumentProperty>(StringComparer.Ordinal);
            Dictionary<string, UANode> index = BuildIndex(nodeSet);
            var references = WotReferenceTypeNames.Build(nodeSet);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (UANode node in nodeSet.Items ?? [])
            {
                if (node is not UAMethod method)
                {
                    continue;
                }
                ArrayOf<Reference> methodReferences = references.GetReferences(method);
                for (int referenceIndex = 0; referenceIndex < methodReferences.Count; referenceIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Reference reference = methodReferences[referenceIndex];
                    if (!reference.IsForward ||
                        reference.ReferenceType != WotVocabulary.HasProperty ||
                        reference.Value is not { } target ||
                        index.ContainsKey(target) ||
                        !visited.Add(target))
                    {
                        continue;
                    }
                    string? identity = ToPortableNodeId(target, nodeSet.NamespaceUris);
                    WotArgumentProperty? property =
                        identity is not null && nodeResolver is IWotArgumentPropertyResolver argumentResolver
                            ? await argumentResolver.ResolveArgumentPropertyAsync(identity, cancellationToken)
                                .ConfigureAwait(false)
                            : null;
                    if (property is null || property.Arguments.IsNull)
                    {
                        if (requireComplete)
                        {
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Error, WotDiagnosticCode.MethodArgumentSchemaInvalid,
                                $"The external Method property '{identity ?? target}' " +
                                "could not supply argument metadata. " +
                                "Include its required NodeSet in the local conversion context.",
                                new WotLocation(nodeId: method.NodeId, reference: identity ?? target)));
                        }
                        continue;
                    }
                    if (property.Name.Length == 0)
                    {
                        continue;
                    }
                    var arguments = property.Arguments.ToList();
                    for (int position = 0; position < arguments.Count; position++)
                    {
                        WotMethodArgument argument = arguments[position];
                        string? current = argument.DataType;
                        var ancestors = new HashSet<string>(StringComparer.Ordinal);
                        for (int depth = 0;
                            current is not null && depth <= WotTypeDeclarations.MaxSupertypeDepth;
                            depth++)
                        {
                            if (!ancestors.Add(current))
                            {
                                break;
                            }
                            if (MapReadableScalarType(current) is not null)
                            {
                                argument = argument with { ReadableDataType = current };
                                break;
                            }
                            WotResolvedNode? resolved = await nodeResolver!.ResolveByNodeIdAsync(
                                current, cancellationToken).ConfigureAwait(false);
                            current = resolved is { NodeClass: WotExpectedNodeClass.DataType } type &&
                                AreSameExpandedNodeId(type.NodeId, current) &&
                                type.DirectSupertypeNodeIds.Count == 1
                                    ? type.DirectSupertypeNodeIds[0] : null;
                        }
                        arguments[position] = argument;
                    }
                    properties.Add(target, property with { Arguments = arguments.ToArrayOf() });
                }
            }
            return properties;
        }

        /// <summary>
        /// The arguments a Method holds, in declaration order.
        /// </summary>
        private readonly record struct WotMethodArguments(
            List<WotMethodArgument>? Input,
            List<WotMethodArgument>? Output);

        /// <summary>
        /// How an authored <c>input</c> or <c>output</c> DataSchema maps onto an
        /// <c>Argument</c> list.
        /// </summary>
        private enum WotArgumentShapeKind
        {
            /// <summary>
            /// The member is absent or declares no argument.
            /// </summary>
            None,

            /// <summary>
            /// The schema is one value, so it is one argument.
            /// </summary>
            Single,

            /// <summary>
            /// The schema's members are the arguments, in order.
            /// </summary>
            Members,

            /// <summary>
            /// The schema is not one this Binding can map.
            /// </summary>
            Invalid,

            /// <summary>
            /// The member order is neither stated nor derivable.
            /// </summary>
            AmbiguousOrder
        }

        /// <summary>
        /// The result of reading an <c>input</c> or <c>output</c> DataSchema.
        /// </summary>
        private readonly record struct WotArgumentShape(
            WotArgumentShapeKind Kind,
            IReadOnlyList<string> Members);

        /// <summary>
        /// Resolves an action's input or output DataSchema into native argument
        /// positions without performing transport I/O or materializing Nodes.
        /// </summary>
        /// <param name="action">The resolved action affordance.</param>
        /// <param name="member">Either <c>input</c> or <c>output</c>.</param>
        /// <returns>The immutable layout and any argument-mapping diagnostic.</returns>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static WotConversionResult<WotMethodArgumentLayout> GetMethodArgumentLayout(
            JsonElement action,
            string member)
        {
            return GetMethodArgumentLayout(action, member, allowUnresolvedNamedOrder: false);
        }

        /// <summary>
        /// Resolves an action schema into native argument positions, optionally deferring
        /// a named-property order until the live Method metadata is available.
        /// </summary>
        /// <param name="action">The resolved action affordance.</param>
        /// <param name="member">Either <c>input</c> or <c>output</c>.</param>
        /// <param name="allowUnresolvedNamedOrder">
        /// Whether multiple named properties without an authored order may be resolved by a consumer later.
        /// </param>
        /// <returns>The immutable layout and any argument-mapping diagnostic.</returns>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static WotConversionResult<WotMethodArgumentLayout> GetMethodArgumentLayout(
            JsonElement action,
            string member,
            bool allowUnresolvedNamedOrder)
        {
            if (member is not (InputMember or OutputMember))
            {
                throw new ArgumentOutOfRangeException(nameof(member));
            }
            WotArgumentShape shape = action.ValueKind == JsonValueKind.Object
                ? AnalyzeArgumentSchema(action, member)
                : new WotArgumentShape(WotArgumentShapeKind.Invalid, []);
            if (shape.Kind == WotArgumentShapeKind.AmbiguousOrder && allowUnresolvedNamedOrder)
            {
                action.TryGetProperty(member, out JsonElement unorderedSchema);
                return new WotConversionResult<WotMethodArgumentLayout>(
                    new WotMethodArgumentLayout(
                        WotMethodArgumentLayoutKind.NamedUnresolved, unorderedSchema, [],
                        member == InputMember ? DefaultInputArgumentName : DefaultOutputArgumentName,
                        [.. shape.Members]),
                    []);
            }
            if (shape.Kind is WotArgumentShapeKind.Invalid or WotArgumentShapeKind.AmbiguousOrder)
            {
                return new WotConversionResult<WotMethodArgumentLayout>(
                    null,
                    [
                        new WotDiagnostic(
                            WotDiagnosticSeverity.Error,
                            shape.Kind == WotArgumentShapeKind.AmbiguousOrder
                                ? WotDiagnosticCode.MethodArgumentOrderAmbiguous
                                : WotDiagnosticCode.MethodArgumentSchemaInvalid,
                            $"The action's {member} schema does not declare an unambiguous native argument layout.",
                            WotLocation.FromPointer("/" + member))
                    ]);
            }
            action.TryGetProperty(member, out JsonElement schema);
            WotMethodArgumentLayoutKind kind = shape.Kind switch
            {
                WotArgumentShapeKind.Single => WotMethodArgumentLayoutKind.Single,
                WotArgumentShapeKind.Members => WotMethodArgumentLayoutKind.Named,
                _ => WotMethodArgumentLayoutKind.None
            };
            return new WotConversionResult<WotMethodArgumentLayout>(
                new WotMethodArgumentLayout(kind, schema, [.. shape.Members],
                    member == InputMember ? DefaultInputArgumentName : DefaultOutputArgumentName), []);
        }

        /// <summary>
        /// Names the one argument a bare DataSchema denotes.
        /// </summary>
        /// <param name="schema">The JSON element.</param>
        /// <param name="defaultName">The default name.</param>
        internal static string ReadArgumentName(JsonElement schema, string defaultName)
        {
            return LocalName(GetElementString(schema, "uav:browseName")) ??
                SanitizeName(GetElementString(schema, "title")) ??
                defaultName;
        }

        /// <summary>
        /// Gets whether the converter maps an action member onto Argument
        /// values, which is what decides whether preservation must also carry
        /// it.
        /// </summary>
        /// <remarks>
        /// A member the converter materializes must not also be captured as
        /// residue, or the same fact would be stated twice - once as the
        /// argument Variable the NodeSet gained and once as an Extension
        /// re-applied over the document generated from it. A member the
        /// converter cannot map is the opposite case: it is reported and kept
        /// verbatim, so nothing is silently dropped.
        /// </remarks>
        internal static bool MapsArgumentSchema(JsonElement action, string member)
        {
            WotArgumentShapeKind kind = AnalyzeArgumentSchema(action, member).Kind;
            return kind is WotArgumentShapeKind.Single or WotArgumentShapeKind.Members;
        }

        /// <summary>
        /// Collects the arguments of every Method the Thing holds and records
        /// the argument Variables that the action schemas fully represent.
        /// </summary>
        /// <remarks>
        /// An argument Variable whose value decodes is represented by the
        /// action's own <c>input</c> or <c>output</c> schema, so emitting it a
        /// second time as an unrelated sibling property would state the same
        /// Node twice. One whose value does not decode is not represented, and
        /// stays a property naming the Method it belongs to, exactly as before.
        /// </remarks>
        private static Dictionary<string, WotMethodArguments> CollectMethodArguments(
            List<UAMethod> actions,
            Dictionary<string, UANode> index,
            HashSet<string> represented,
            WotReferenceTypeNames? referenceTypeNames = null,
            IReadOnlyDictionary<string, WotArgumentProperty>? resolvedArgumentProperties = null)
        {
            var collected = new Dictionary<string, WotMethodArguments>(StringComparer.Ordinal);
            foreach (UAMethod method in actions)
            {
                if (method.NodeId is null)
                {
                    continue;
                }
                List<WotMethodArgument>? input = ReadArgumentVariable(
                    method, index, InputArgumentsBrowseName, represented, referenceTypeNames,
                    resolvedArgumentProperties);
                List<WotMethodArgument>? output = ReadArgumentVariable(
                    method, index, OutputArgumentsBrowseName, represented, referenceTypeNames,
                    resolvedArgumentProperties);
                if (input is null && output is null)
                {
                    continue;
                }
                collected[method.NodeId] = new WotMethodArguments(input, output);
            }
            return collected;
        }

        /// <summary>
        /// Reads one argument Property of a Method, when it holds a decodable
        /// <c>Argument</c> list.
        /// </summary>
        private static List<WotMethodArgument>? ReadArgumentVariable(
            UAMethod method,
            Dictionary<string, UANode> index,
            string browseName,
            HashSet<string> represented,
            WotReferenceTypeNames? referenceTypeNames,
            IReadOnlyDictionary<string, WotArgumentProperty>? resolvedArgumentProperties)
        {
            ArrayOf<Reference> references = referenceTypeNames?.GetReferences(method) ??
                new ArrayOf<Reference>(method.References ?? []);
            foreach (Reference reference in references)
            {
                if (!reference.IsForward ||
                    reference.Value is null ||
                    !IsComponentReference(reference.ReferenceType))
                {
                    continue;
                }
                if (!index.TryGetValue(reference.Value, out UANode? target))
                {
                    if (resolvedArgumentProperties is not null &&
                        resolvedArgumentProperties.TryGetValue(reference.Value, out WotArgumentProperty? resolved) &&
                        resolved.Name == browseName)
                    {
                        return resolved.Arguments.ToList();
                    }
                    continue;
                }
                if (target is not UAVariable variable ||
                    variable.NodeId is null ||
                    !IsBaseNamespaceBrowseName(variable.BrowseName, browseName))
                {
                    continue;
                }
                if (!TryDecodeArguments(variable.Value, out List<WotMethodArgument> arguments))
                {
                    return null;
                }
                represented.Add(variable.NodeId);
                return arguments;
            }
            return null;
        }

        /// <summary>
        /// Decodes the <c>ListOfExtensionObject</c> value an argument Property
        /// holds.
        /// </summary>
        /// <remarks>
        /// Only the standard shape is accepted: a list of ExtensionObjects each
        /// carrying the <c>Argument</c> default XML encoding. Anything else -
        /// another encoding, a foreign body, a missing name - decodes to
        /// nothing, and the Variable then stays a property in its own right so
        /// that a value this direction could not read is never re-stated as an
        /// argument list it is not.
        /// </remarks>
        private static bool TryDecodeArguments(
            System.Xml.XmlElement? value,
            out List<WotMethodArgument> arguments)
        {
            arguments = [];
            if (value is null ||
                !string.Equals(
                    value.LocalName, "ListOfExtensionObject", StringComparison.Ordinal) ||
                !string.Equals(value.NamespaceURI, UaXmlNamespace, StringComparison.Ordinal))
            {
                return false;
            }
            foreach (System.Xml.XmlNode node in value.ChildNodes)
            {
                if (node.NodeType is System.Xml.XmlNodeType.Whitespace or
                    System.Xml.XmlNodeType.SignificantWhitespace or
                    System.Xml.XmlNodeType.Comment or System.Xml.XmlNodeType.ProcessingInstruction)
                {
                    continue;
                }
                if (node is not System.Xml.XmlElement extension ||
                    !string.Equals(
                        extension.LocalName, "ExtensionObject", StringComparison.Ordinal))
                {
                    return false;
                }
                System.Xml.XmlElement? typeId = FindChild(extension, "TypeId");
                System.Xml.XmlElement? identifier = typeId is null ? null : FindChild(typeId, "Identifier");
                if (identifier is null ||
                    !string.Equals(
                        identifier.InnerText.Trim(),
                        ArgumentXmlEncoding,
                        StringComparison.Ordinal))
                {
                    return false;
                }
                System.Xml.XmlElement? body = FindChild(extension, "Body");
                System.Xml.XmlElement? argument = body is null ? null : FindChild(body, "Argument");
                if (argument is null ||
                    !TryDecodeArgument(argument, out WotMethodArgument decoded))
                {
                    return false;
                }
                arguments.Add(decoded);
            }
            return true;
        }

        /// <summary>
        /// Decodes one <c>Argument</c> body element.
        /// </summary>
        private static bool TryDecodeArgument(
            System.Xml.XmlElement argument,
            out WotMethodArgument decoded)
        {
            decoded = default;
            System.Xml.XmlElement? name = FindChild(argument, "Name");
            if (name is null || name.InnerText.Length == 0)
            {
                return false;
            }
            System.Xml.XmlElement? dataType = FindChild(argument, "DataType");
            System.Xml.XmlElement? dataTypeId = dataType is null ? null : FindChild(dataType, "Identifier");
            System.Xml.XmlElement? valueRank = FindChild(argument, "ValueRank");
            int rank = -1;
            if (valueRank is not null &&
                valueRank.InnerText.Length > 0 &&
                !int.TryParse(
                    valueRank.InnerText.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out rank))
            {
                return false;
            }
            decoded = new WotMethodArgument(
                name.InnerText,
                dataTypeId?.InnerText.Trim(),
                rank,
                ReadArgumentDimensions(FindChild(argument, "ArrayDimensions")),
                ReadArgumentDescription(FindChild(argument, "Description")));
            return true;
        }

        /// <summary>
        /// Reads an <c>Argument</c>'s ArrayDimensions as the comma-separated
        /// NodeSet attribute form.
        /// </summary>
        private static string? ReadArgumentDimensions(System.Xml.XmlElement? dimensions)
        {
            if (dimensions is null)
            {
                return null;
            }
            var parts = new List<string>();
            foreach (System.Xml.XmlNode node in dimensions.ChildNodes)
            {
                if (node is System.Xml.XmlElement dimension &&
                    uint.TryParse(
                        dimension.InnerText.Trim(),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out uint parsed))
                {
                    parts.Add(parsed.ToString(CultureInfo.InvariantCulture));
                }
            }
            return parts.Count == 0 ? null : string.Join(",", parts);
        }

        /// <summary>
        /// Reads an <c>Argument</c>'s Description text, keeping the locale it
        /// states (WoT Binding Section 9.1.1).
        /// </summary>
        private static Export.LocalizedText[]? ReadArgumentDescription(
            System.Xml.XmlElement? description)
        {
            if (description is null)
            {
                return null;
            }
            System.Xml.XmlElement? text = FindChild(description, "Text");
            if (text is null || text.InnerText.Length == 0)
            {
                return null;
            }
            System.Xml.XmlElement? locale = FindChild(description, "Locale");
            return
            [
                new Export.LocalizedText
                {
                    Locale = locale?.InnerText ?? string.Empty,
                    Value = text.InnerText
                }
            ];
        }

        private static System.Xml.XmlElement? FindChild(System.Xml.XmlElement parent, string localName)
        {
            foreach (System.Xml.XmlNode node in parent.ChildNodes)
            {
                if (node is System.Xml.XmlElement element &&
                    string.Equals(element.LocalName, localName, StringComparison.Ordinal) &&
                    string.Equals(element.NamespaceURI, UaXmlNamespace, StringComparison.Ordinal))
                {
                    return element;
                }
            }
            return null;
        }

        /// <summary>
        /// Writes an action's <c>input</c> or <c>output</c> DataSchema from the
        /// arguments the Method declares.
        /// </summary>
        /// <remarks>
        /// The schema is an object whose members are the arguments and whose
        /// <c>uav:fieldOrder</c> states their declaration order, because that
        /// order is what an OPC 10000-4 <c>Call</c> is positional over. Every
        /// argument is required: a Call supplies all of them.
        /// </remarks>
        private static void WriteArgumentSchema(
            Utf8JsonWriter writer,
            string member,
            List<WotMethodArgument>? arguments,
            UANodeSet nodeSet,
            string defaultLocale,
            ReadableScalarContext scalarContext)
        {
            if (arguments is not { Count: > 0 })
            {
                return;
            }
            writer.WritePropertyName(member);
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WriteString("uav:argumentLayout", "named");

            writer.WritePropertyName("uav:fieldOrder");
            writer.WriteStartArray();
            foreach (WotMethodArgument argument in arguments)
            {
                writer.WriteStringValue(argument.Name);
            }
            writer.WriteEndArray();

            writer.WritePropertyName("properties");
            writer.WriteStartObject();
            foreach (WotMethodArgument argument in arguments)
            {
                writer.WritePropertyName(argument.Name);
                WriteArgument(writer, argument, nodeSet, defaultLocale, scalarContext);
            }
            writer.WriteEndObject();

            writer.WritePropertyName("required");
            writer.WriteStartArray();
            foreach (WotMethodArgument argument in arguments)
            {
                writer.WriteStringValue(argument.Name);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        /// <summary>
        /// Writes one argument as a DataSchema.
        /// </summary>
        /// <remarks>
        /// The json type is the readable claim and <c>uav:mapToType</c> is the
        /// definitive one, exactly as for a property affordance: the json type
        /// carries six OPC UA types, so a LocalizedText and a String read back
        /// the same without it. <c>uav:valueRank</c> is always written, because
        /// a scalar and a one-dimensional array of the same DataType differ
        /// only in it.
        /// </remarks>
        private static void WriteArgument(
            Utf8JsonWriter writer,
            WotMethodArgument argument,
            UANodeSet nodeSet,
            string defaultLocale,
            ReadableScalarContext scalarContext)
        {
            writer.WriteStartObject();
            WriteArgumentValueType(
                writer, argument.ReadableDataType ?? argument.DataType, argument.ValueRank,
                nodeSet, defaultLocale, scalarContext, new HashSet<string>(StringComparer.Ordinal));
            WriteLocalizedTextContext(writer, null, argument.Description, defaultLocale);
            WriteLocalizedDescription(writer, argument.Description, defaultLocale);
            WriteOptional(
                writer,
                "uav:mapToType",
                ToPortableDataTypeId(argument.DataType, nodeSet));
            writer.WriteNumber("uav:valueRank", argument.ValueRank);
            WriteFieldArrayDimensions(writer, argument.ArrayDimensions);
            writer.WriteEndObject();
        }

        /// <summary>
        /// Writes argument value shapes without replacing the argument's own description with its DataType's text.
        /// </summary>
        private static void WriteArgumentValueType(
            Utf8JsonWriter writer,
            string? dataType,
            int valueRank,
            UANodeSet nodeSet,
            string defaultLocale,
            ReadableScalarContext scalarContext,
            HashSet<string> ancestors,
            bool writeElementMetadata = true)
        {
            scalarContext.CheckOutputSize(writer);
            WriteRankedJsonType(
                writer, dataType, valueRank, scalarContext,
                elementWriter => WriteArgumentElement(
                    elementWriter, dataType, writeElementMetadata && valueRank != ScalarValueRank,
                    nodeSet, defaultLocale, scalarContext, ancestors));
            scalarContext.CheckOutputSize(writer);
        }

        /// <summary>
        /// Projects loaded element metadata and structure fields at the scalar leaf of a ranked argument.
        /// </summary>
        private static void WriteArgumentElement(
            Utf8JsonWriter writer,
            string? dataType,
            bool writeMetadata,
            UANodeSet nodeSet,
            string defaultLocale,
            ReadableScalarContext scalarContext,
            HashSet<string> ancestors)
        {
            if (!scalarContext.TryGetDataType(dataType, out UADataType? nativeType))
            {
                return;
            }
            if (writeMetadata)
            {
                WriteLocalizedTextContext(
                    writer, nativeType.DisplayName, nativeType.Description, defaultLocale,
                    inheritedLanguageMayDiffer: true);
                WriteLocalizedTitle(writer, nativeType.DisplayName, defaultLocale);
                WriteLocalizedDescription(writer, nativeType.Description, defaultLocale);
            }
            if (!ancestors.Add(nativeType.NodeId!))
            {
                return;
            }
            try
            {
                Export.DataTypeDefinition? definition = scalarContext.GetStructureDefinition(nativeType);
                if (definition is null || definition.IsUnion || HasEnumFields(definition))
                {
                    return;
                }
                writer.WritePropertyName("properties");
                writer.WriteStartObject();
                foreach (DataTypeField field in definition.Field ?? [])
                {
                    writer.WritePropertyName(field.Name!);
                    writer.WriteStartObject();
                    WriteArgumentValueType(
                        writer, field.DataType, field.ValueRank, nodeSet, defaultLocale, scalarContext, ancestors);
                    WriteLocalizedTextContext(
                        writer, field.DisplayName, field.Description, defaultLocale, inheritedLanguageMayDiffer: true);
                    WriteLocalizedTitle(writer, field.DisplayName, defaultLocale);
                    WriteLocalizedDescription(writer, field.Description, defaultLocale);
                    WriteOptional(writer, "uav:mapToType", ToPortableDataTypeId(field.DataType, nodeSet));
                    writer.WriteNumber(ValueRankTerm, field.ValueRank);
                    WriteFieldArrayDimensions(writer, field.ArrayDimensions);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                writer.WritePropertyName("required");
                writer.WriteStartArray();
                foreach (DataTypeField field in definition.Field ?? [])
                {
                    if (!field.IsOptional)
                    {
                        writer.WriteStringValue(field.Name);
                    }
                }
                writer.WriteEndArray();
            }
            finally
            {
                ancestors.Remove(nativeType.NodeId!);
            }
        }

        /// <summary>
        /// Writes the WoT type members that stand for a built-in DataType.
        /// </summary>
        /// <remarks>
        /// The refinements <c>contentEncoding</c> and <c>format</c> are what
        /// separate a ByteString, DateTime, Guid or UriString from a plain
        /// string in Section 6.11.4's table, so writing them keeps the readable
        /// schema idiomatic WoT rather than leaving every one of them a bare
        /// string that only <c>uav:mapToType</c> distinguishes.
        /// </remarks>
        private static void WriteArgumentJsonType(Utf8JsonWriter writer, string? dataType)
        {
            WriteOptional(writer, "type", MapReadableScalarType(dataType));
            if (dataType == WotVocabulary.UriString)
            {
                writer.WriteString("format", "uri");
                return;
            }
            switch (GetValidationBuiltInType(dataType ?? string.Empty))
            {
                case BuiltInType.ByteString:
                    writer.WriteString("contentEncoding", WotVocabulary.Base64Encoding);
                    return;
                case BuiltInType.DateTime:
                    writer.WriteString("format", "date-time");
                    return;
                case BuiltInType.Guid:
                    writer.WriteString("format", "uuid");
                    return;
            }
        }

        /// <summary>
        /// Resolves standard scalar subtypes to their readable JSON representation.
        /// </summary>
        private static string? MapReadableScalarType(string? dataType)
        {
            switch (dataType)
            {
                case WotVocabulary.Number:
                    return "number";
                case WotVocabulary.Integer:
                case "i=28":
                    return "integer";
                case WotVocabulary.Structure:
                case WotVocabulary.Union:
                    return "object";
            }
            if (MapDataTypeToJson(dataType) is { } mappedType)
            {
                return mappedType;
            }
            return GetValidationBuiltInType(dataType ?? string.Empty) switch
            {
                BuiltInType.String or BuiltInType.DateTime or BuiltInType.Guid or BuiltInType.ByteString or
                BuiltInType.XmlElement or BuiltInType.NodeId or BuiltInType.ExpandedNodeId or
                BuiltInType.QualifiedName or BuiltInType.LocalizedText => "string",
                >= BuiltInType.SByte and <= BuiltInType.UInt64 => "integer",
                BuiltInType.Float or BuiltInType.Double or BuiltInType.Number => "number",
                BuiltInType.Integer or BuiltInType.UInteger or BuiltInType.Enumeration => "integer",
                _ => null
            };
        }

        /// <summary>
        /// Resolves readable value shapes through local datatype ancestry without changing the definitive identity.
        /// </summary>
        internal sealed class ReadableScalarContext
        {
            /// <summary>
            /// Builds the lookup state once for a conversion or residue capture.
            /// </summary>
            internal ReadableScalarContext(
                UANodeSet nodeSet,
                Dictionary<string, UANode>? index = null,
                int maxDepth = 128,
                int maxJsonDocumentSize = 16 * 1024 * 1024)
            {
                m_nodeSet = nodeSet;
                m_maxDepth = maxDepth;
                m_maxJsonDocumentSize = maxJsonDocumentSize;
                m_aliases = NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
                m_index = index ?? BuildIndex(nodeSet);
                foreach (UANode node in m_index.Values)
                {
                    if (node is not UADataType dataType)
                    {
                        continue;
                    }
                    if (TryResolveQualifiedName(
                        nodeSet, dataType.BrowseName, out string namespaceUri, out string localName))
                    {
                        string name = "nsu=" + namespaceUri + ";" + localName;
                        if (!m_dataTypeNames.TryAdd(name, dataType))
                        {
                            m_dataTypeNames[name] = null;
                        }
                    }
                    string identity = Normalize(node.NodeId);
                    foreach (Reference reference in node.References ?? [])
                    {
                        if (ResolveArchivedAlias(reference.ReferenceType, m_aliases) != "i=45")
                        {
                            continue;
                        }
                        string target = Normalize(reference.Value);
                        string child = reference.IsForward ? target : identity;
                        string parent = reference.IsForward ? identity : target;
                        if (m_supertypes.TryGetValue(child, out string? existing))
                        {
                            if (existing != parent)
                            {
                                m_supertypes[child] = null;
                            }
                        }
                        else
                        {
                            m_supertypes.Add(child, parent);
                        }
                    }
                }
            }

            /// <summary>
            /// Completes a loaded structure's inherited field prefix without modifying its native definition.
            /// </summary>
            internal Export.DataTypeDefinition? GetStructureDefinition(UADataType dataType)
            {
                return CompleteStructureFieldPrefix(dataType, m_nodeSet, m_index);
            }

            /// <summary>
            /// Finds the declared DataType without replacing its identity with a readable terminal.
            /// </summary>
            internal bool TryGetDataType(
                string? dataType,
                [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out UADataType? nativeType)
            {
                nativeType = m_index.TryGetValue(Normalize(dataType), out UANode? node) ? node as UADataType : null;
                return nativeType is not null;
            }

            /// <summary>
            /// Regenerates native argument value members so their annotations are not also stored as residue.
            /// </summary>
            internal JsonDocument? CreateArgumentValueType(
                WotDocument document,
                JsonElement schema,
                bool writeElementMetadata = true,
                string? dataType = null)
            {
                dataType ??= GetElementString(schema, "uav:mapToType") ??
                    GetElementString(schema, "uav:dataTypeId");
                if (dataType is null &&
                    GetElementString(schema, "uav:dataTypeName") is { } name &&
                    WotPortableIdentity.TryResolveQualifiedName(
                        name, document, schema, out WotBrowsePathElement qualifiedName))
                {
                    string portableName = "nsu=" + qualifiedName.NamespaceUri + ";" + qualifiedName.Name;
                    if (m_dataTypeNames.TryGetValue(portableName, out UADataType? nativeType))
                    {
                        dataType = nativeType?.NodeId;
                    }
                }
                if (dataType is null)
                {
                    return null;
                }
                using var output = new MemoryStream();
                using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = m_maxDepth }))
                {
                    try
                    {
                        writer.WriteStartObject();
                        WriteArgumentValueType(
                            writer, dataType, ReadValueRank(schema), m_nodeSet, GetDocumentLocale(document, schema),
                            this, new HashSet<string>(StringComparer.Ordinal), writeElementMetadata);
                        writer.WriteEndObject();
                        CheckOutputSize(writer);
                    }
                    catch (InvalidOperationException) when (writer.CurrentDepth >= m_maxDepth)
                    {
                        return null;
                    }
                }
                return JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = m_maxDepth });
            }

            /// <summary>
            /// Bounds the entire writer output, including pending bytes, before schema expansion continues.
            /// </summary>
            internal void CheckOutputSize(Utf8JsonWriter writer)
            {
                if (writer.BytesCommitted + writer.BytesPending > m_maxJsonDocumentSize)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadEncodingLimitsExceeded,
                        $"Generated WoT schema exceeds the configured {m_maxJsonDocumentSize} byte limit.");
                }
            }

            /// <summary>
            /// Resolves a readable terminal while retaining unresolved, contradictory or ambiguous datatype identities.
            /// </summary>
            internal string? Resolve(string? dataType)
            {
                if (dataType is null)
                {
                    return null;
                }
                dataType = Normalize(dataType);
                string current = dataType;
                if (MapReadableScalarType(current) is not null)
                {
                    return current;
                }
                if (m_terminals.TryGetValue(current, out string? cached))
                {
                    return cached ?? dataType;
                }
                string? terminal = null;
                string? definitionType = null;
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (visited.Add(current))
                {
                    m_index.TryGetValue(current, out UANode? node);
                    if (node is UADataType { Definition: { } definition })
                    {
                        string jsonType = HasEnumFields(definition) ? "integer" : "object";
                        if (definitionType is not null && definitionType != jsonType)
                        {
                            m_terminals[dataType] = null;
                            return dataType;
                        }
                        definitionType = jsonType;
                    }
                    if (m_terminals.TryGetValue(current, out terminal))
                    {
                        break;
                    }
                    if (MapReadableScalarType(current) is not null)
                    {
                        terminal = current;
                        break;
                    }
                    if (node is not UADataType)
                    {
                        break;
                    }
                    if (!m_supertypes.TryGetValue(current, out string? parent) || parent is null)
                    {
                        break;
                    }
                    current = parent;
                }
                if (definitionType is not null && MapReadableScalarType(terminal) != definitionType)
                {
                    m_terminals[dataType] = null;
                    return dataType;
                }
                foreach (string identity in visited)
                {
                    m_terminals[identity] = terminal;
                }
                return terminal ?? dataType;
            }

            /// <summary>
            /// Resolves aliases and known portable namespaces without extending the source namespace table.
            /// </summary>
            private string Normalize(string? identity)
            {
                string resolved = ResolveArchivedAlias(identity, m_aliases);
                return resolved.StartsWith("nsu=", StringComparison.Ordinal) &&
                    ExpandedNodeId.TryParse(resolved, out ExpandedNodeId portable) &&
                    Array.IndexOf(m_nodeSet.NamespaceUris ?? [], portable.NamespaceUri) >= 0
                    ? ToNodeSetNodeId(resolved, m_nodeSet, [])
                    : resolved;
            }

            /// <summary>Holds the conversion's native namespace table.</summary>
            private readonly UANodeSet m_nodeSet;

            /// <summary>Bounds regenerated argument schemas during residue capture.</summary>
            private readonly int m_maxDepth;

            /// <summary>Bounds expanded schemas during both export and residue regeneration.</summary>
            private readonly int m_maxJsonDocumentSize;

            /// <summary>Resolves declared and standard aliases.</summary>
            private readonly INodeSetAliasResolver m_aliases;

            /// <summary>Indexes the conversion's nodes once.</summary>
            private readonly Dictionary<string, UANode> m_index;

            /// <summary>Resolves unambiguous declared DataType BrowseNames without repeated index scans.</summary>
            private readonly Dictionary<string, UADataType?> m_dataTypeNames = new(StringComparer.Ordinal);

            /// <summary>Indexes both directions of subtype edges; null marks conflicting parents.</summary>
            private readonly Dictionary<string, string?> m_supertypes = new(StringComparer.Ordinal);

            /// <summary>Caches terminals, including unresolved chains.</summary>
            private readonly Dictionary<string, string?> m_terminals = new(StringComparer.Ordinal);
        }

        /// <summary>
        /// Materializes an action's authored <c>input</c> and <c>output</c>
        /// schemas as the Method's argument Properties.
        /// </summary>
        private static void SynthesizeMethodArguments(
            WotDocument document,
            UANodeSet nodeSet,
            JsonElement action,
            string affordanceKey,
            string methodNodeId,
            string methodLocal,
            string rootLocal,
            List<UANode> items,
            List<Reference> methodReferences,
            List<WotDiagnostic> diagnostics,
            DataTypeDefinitionContext dataTypes)
        {
            SynthesizeArgumentVariable(
                document, nodeSet, action, InputMember, InputArgumentsBrowseName,
                DefaultInputArgumentName, affordanceKey, methodNodeId, methodLocal,
                rootLocal, items, methodReferences, diagnostics, dataTypes);
            SynthesizeArgumentVariable(
                document, nodeSet, action, OutputMember, OutputArgumentsBrowseName,
                DefaultOutputArgumentName, affordanceKey, methodNodeId, methodLocal,
                rootLocal, items, methodReferences, diagnostics, dataTypes);
        }

        /// <summary>
        /// Materializes one argument Property from the DataSchema an action
        /// authors for it.
        /// </summary>
        private static void SynthesizeArgumentVariable(
            WotDocument document,
            UANodeSet nodeSet,
            JsonElement action,
            string member,
            string browseName,
            string defaultName,
            string affordanceKey,
            string methodNodeId,
            string methodLocal,
            string rootLocal,
            List<UANode> items,
            List<Reference> methodReferences,
            List<WotDiagnostic> diagnostics,
            DataTypeDefinitionContext dataTypes)
        {
            WotArgumentShape shape = AnalyzeArgumentSchema(action, member);
            string pointer = "/actions/" + EscapeJsonPointerToken(affordanceKey) + "/" + member;
            switch (shape.Kind)
            {
                case WotArgumentShapeKind.None:
                    return;
                case WotArgumentShapeKind.Invalid:
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.MethodArgumentSchemaInvalid,
                        $"The '{member}' DataSchema of an action does not map onto an " +
                        "OPC UA Argument list. It is carried unchanged by preservation " +
                        "rather than dropped.",
                        WotLocation.FromPointer(pointer)));
                    return;
                case WotArgumentShapeKind.AmbiguousOrder:
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.MethodArgumentOrderAmbiguous,
                        $"The '{member}' DataSchema of an action declares " +
                        $"{shape.Members.Count} members but states no uav:fieldOrder. " +
                        "OPC UA Method arguments are positional and JSON member order " +
                        "carries no meaning, so the order shall be stated " +
                        "(WoT Binding Section 6.11.4).",
                        WotLocation.FromPointer(pointer)));
                    return;
            }

            JsonElement schema = action.GetProperty(member);
            var arguments = new List<WotMethodArgument>();
            if (shape.Kind == WotArgumentShapeKind.Single)
            {
                arguments.Add(ReadArgument(
                    document, schema, ReadArgumentName(schema, defaultName),
                    nodeSet, diagnostics, dataTypes));
            }
            else
            {
                JsonElement properties = schema.GetProperty("properties");
                foreach (string name in shape.Members)
                {
                    arguments.Add(ReadArgument(
                        document, properties.GetProperty(name), name, nodeSet, diagnostics, dataTypes));
                }
            }

            string nodeId = GenerateBaseChildNodeId(
                document, nodeSet, rootLocal, methodLocal, action, browseName);
            items.Add(new UAVariable
            {
                NodeId = nodeId,
                BrowseName = browseName,
                DisplayName = MakeText(browseName),
                ParentNodeId = methodNodeId,
                DataType = ArgumentDataType,
                ValueRank = 1,
                ArrayDimensions = arguments.Count.ToString(CultureInfo.InvariantCulture),
                AccessLevel = AccessLevelCurrentRead,
                Value = BuildArgumentValue(arguments),
                References =
                [
                    new Reference
                    {
                        ReferenceType = "HasTypeDefinition",
                        IsForward = true,
                        Value = WotVocabulary.PropertyType
                    },
                    new Reference
                    {
                        ReferenceType = "HasModellingRule",
                        IsForward = true,
                        Value = WotVocabulary.ModellingRuleMandatory
                    },
                    new Reference
                    {
                        ReferenceType = "HasProperty",
                        IsForward = false,
                        Value = methodNodeId
                    }
                ]
            });

            methodReferences.Add(new Reference
            {
                ReferenceType = "HasProperty",
                IsForward = true,
                Value = nodeId
            });
        }

        /// <summary>
        /// Determines how an authored <c>input</c> or <c>output</c> member maps
        /// onto an Argument list, and in which order.
        /// </summary>
        /// <remarks>
        /// A schema that names a DataType - through <c>uav:mapToType</c>, a
        /// DataType identity or an inline definition - is one value and
        /// therefore one argument, whatever members it also states: those
        /// members are the fields of that DataType, which is exactly the shape
        /// a Union-typed input takes in Section 6.11.4.
        /// </remarks>
        private static WotArgumentShape AnalyzeArgumentSchema(
            JsonElement action,
            string member)
        {
            if (action.ValueKind != JsonValueKind.Object ||
                !action.TryGetProperty(member, out JsonElement schema))
            {
                return new WotArgumentShape(WotArgumentShapeKind.None, []);
            }
            if (schema.ValueKind != JsonValueKind.Object)
            {
                return new WotArgumentShape(WotArgumentShapeKind.Invalid, []);
            }
            if (schema.TryGetProperty("uav:argumentLayout", out JsonElement layout))
            {
                if (layout.ValueKind != JsonValueKind.String ||
                    layout.GetString() is not ("single" or "named"))
                {
                    return new WotArgumentShape(WotArgumentShapeKind.Invalid, []);
                }
                if (layout.GetString() == "single")
                {
                    return new WotArgumentShape(WotArgumentShapeKind.Single, []);
                }
                if (NamesDataType(schema) ||
                    GetElementString(schema, "type") != "object" ||
                    !schema.TryGetProperty("properties", out JsonElement namedProperties) ||
                    namedProperties.ValueKind != JsonValueKind.Object ||
                    !schema.TryGetProperty("uav:fieldOrder", out JsonElement namedOrder))
                {
                    return new WotArgumentShape(WotArgumentShapeKind.Invalid, []);
                }
                if (!TryReadArgumentNames(schema, namedProperties, out List<string> names))
                {
                    return new WotArgumentShape(WotArgumentShapeKind.Invalid, []);
                }
                WotArgumentShape named = AnalyzeFieldOrder(namedOrder, namedProperties, names);
                return named.Kind == WotArgumentShapeKind.Members && named.Members.Count == 0
                    ? new WotArgumentShape(WotArgumentShapeKind.None, [])
                    : named;
            }
            if (NamesDataType(schema))
            {
                return new WotArgumentShape(WotArgumentShapeKind.Single, []);
            }
            if (!schema.TryGetProperty("properties", out JsonElement properties) ||
                properties.ValueKind != JsonValueKind.Object)
            {
                // A bare DataSchema is one argument; an object that states
                // neither members nor a type declares no argument at all and is
                // left to preservation rather than turned into one.
                string? type = GetElementString(schema, "type");
                return new WotArgumentShape(
                    type is null ||
                    string.Equals(type, "object", StringComparison.Ordinal)
                        ? WotArgumentShapeKind.None
                        : WotArgumentShapeKind.Single,
                    []);
            }

            if (!TryReadArgumentNames(schema, properties, out List<string> declared))
            {
                return new WotArgumentShape(WotArgumentShapeKind.Invalid, []);
            }
            if (declared.Count == 0)
            {
                return new WotArgumentShape(WotArgumentShapeKind.None, []);
            }
            if (schema.TryGetProperty("uav:fieldOrder", out JsonElement order))
            {
                return AnalyzeFieldOrder(order, properties, declared);
            }
            if (declared.Count == 1)
            {
                return new WotArgumentShape(WotArgumentShapeKind.Members, declared);
            }
            if (TryGetConditionArgumentOrder(action, declared, out List<string> conditionOrder))
            {
                return new WotArgumentShape(WotArgumentShapeKind.Members, conditionOrder);
            }
            return new WotArgumentShape(WotArgumentShapeKind.AmbiguousOrder, declared);
        }

        private static bool TryReadArgumentNames(
            JsonElement schema, JsonElement properties, out List<string> names)
        {
            names = [];
            var declared = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                if (property.Name.Length == 0 ||
                    property.Value.ValueKind != JsonValueKind.Object ||
                    !declared.Add(property.Name))
                {
                    return false;
                }
                names.Add(property.Name);
            }
            if (schema.TryGetProperty("required", out JsonElement required))
            {
                if (required.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonElement entry in required.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String ||
                        entry.GetString() is not { } name ||
                        !declared.Contains(name) ||
                        !seen.Add(name))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Reads an authored <c>uav:fieldOrder</c> and checks it against the
        /// members it orders.
        /// </summary>
        /// <remarks>
        /// Section 6.11.4 requires the order to list every member exactly once.
        /// An order that names something the schema does not define, or that
        /// leaves a member out, states an argument list that disagrees with the
        /// schema it orders, so it is rejected rather than partially applied.
        /// </remarks>
        private static WotArgumentShape AnalyzeFieldOrder(
            JsonElement order,
            JsonElement properties,
            List<string> declared)
        {
            if (order.ValueKind != JsonValueKind.Array)
            {
                return new WotArgumentShape(WotArgumentShapeKind.Invalid, declared);
            }
            var ordered = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement entry in order.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String ||
                    entry.GetString() is not { Length: > 0 } name ||
                    !properties.TryGetProperty(name, out _) ||
                    !seen.Add(name))
                {
                    return new WotArgumentShape(WotArgumentShapeKind.Invalid, declared);
                }
                ordered.Add(name);
            }
            return ordered.Count == declared.Count
                ? new WotArgumentShape(WotArgumentShapeKind.Members, ordered)
                : new WotArgumentShape(WotArgumentShapeKind.Invalid, declared);
        }

        /// <summary>
        /// Gets whether a DataSchema names the DataType of one value.
        /// </summary>
        private static bool NamesDataType(JsonElement schema)
        {
            return schema.TryGetProperty("uav:mapToType", out _) ||
                schema.TryGetProperty("uav:dataTypeId", out _) ||
                schema.TryGetProperty("uav:dataTypeName", out _) ||
                schema.TryGetProperty("uav:dataTypeDefinition", out _);
        }

        /// <summary>
        /// Reads one argument from the DataSchema that declares it.
        /// </summary>
        /// <remarks>
        /// The DataType is resolved by the same rules a property affordance
        /// uses, so a definitive <c>uav:mapToType</c>, an inline DataType
        /// definition and a plain json type all resolve exactly as they do
        /// elsewhere rather than through a second, parallel reading.
        /// </remarks>
        private static WotMethodArgument ReadArgument(
            WotDocument document,
            JsonElement schema,
            string name,
            UANodeSet nodeSet,
            List<WotDiagnostic> diagnostics,
            DataTypeDefinitionContext? dataTypes)
        {
            return new WotMethodArgument(
                name,
                MapJsonSchemaToDataType(document, schema, nodeSet, diagnostics, dataTypes),
                GetElementInt32(schema, "uav:valueRank") ?? -1,
                ReadArrayDimensions(schema, name, diagnostics),
                ReadDescription(document, schema));
        }

        /// <summary>
        /// Builds the <c>ListOfExtensionObject</c> value an argument Property
        /// holds.
        /// </summary>
        private static System.Xml.XmlElement BuildArgumentValue(List<WotMethodArgument> arguments)
        {
            var document = new System.Xml.XmlDocument { XmlResolver = null };
            System.Xml.XmlElement list = document.CreateElement(
                "uax", "ListOfExtensionObject", UaXmlNamespace);
            foreach (WotMethodArgument argument in arguments)
            {
                System.Xml.XmlElement extension = document.CreateElement(
                    "uax", "ExtensionObject", UaXmlNamespace);
                System.Xml.XmlElement typeId = document.CreateElement("uax", "TypeId", UaXmlNamespace);
                System.Xml.XmlElement identifier = document.CreateElement(
                    "uax", "Identifier", UaXmlNamespace);
                identifier.InnerText = ArgumentXmlEncoding;
                typeId.AppendChild(identifier);
                extension.AppendChild(typeId);

                System.Xml.XmlElement body = document.CreateElement("uax", "Body", UaXmlNamespace);
                body.AppendChild(BuildArgument(document, argument));
                extension.AppendChild(body);
                list.AppendChild(extension);
            }
            return list;
        }

        /// <summary>
        /// Builds one <c>Argument</c> body element.
        /// </summary>
        private static System.Xml.XmlElement BuildArgument(
            System.Xml.XmlDocument document,
            WotMethodArgument argument)
        {
            System.Xml.XmlElement element = document.CreateElement("uax", "Argument", UaXmlNamespace);
            System.Xml.XmlElement name = document.CreateElement("uax", "Name", UaXmlNamespace);
            name.InnerText = argument.Name;
            element.AppendChild(name);

            System.Xml.XmlElement dataType = document.CreateElement("uax", "DataType", UaXmlNamespace);
            System.Xml.XmlElement identifier = document.CreateElement("uax", "Identifier", UaXmlNamespace);
            identifier.InnerText = argument.DataType ?? WotVocabulary.BaseDataType;
            dataType.AppendChild(identifier);
            element.AppendChild(dataType);

            System.Xml.XmlElement valueRank = document.CreateElement("uax", "ValueRank", UaXmlNamespace);
            valueRank.InnerText = argument.ValueRank.ToString(CultureInfo.InvariantCulture);
            element.AppendChild(valueRank);

            System.Xml.XmlElement dimensions = document.CreateElement(
                "uax", "ArrayDimensions", UaXmlNamespace);
            foreach (string part in (argument.ArrayDimensions ?? string.Empty).Split(','))
            {
                if (uint.TryParse(
                    part.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out uint value))
                {
                    System.Xml.XmlElement dimension = document.CreateElement(
                        "uax", "UInt32", UaXmlNamespace);
                    dimension.InnerText = value.ToString(CultureInfo.InvariantCulture);
                    dimensions.AppendChild(dimension);
                }
            }
            element.AppendChild(dimensions);

            System.Xml.XmlElement description = document.CreateElement(
                "uax", "Description", UaXmlNamespace);
            if (FirstText(argument.Description) is { Length: > 0 } text)
            {
                if (FirstLocale(argument.Description) is { Length: > 0 } locale)
                {
                    System.Xml.XmlElement localeElement = document.CreateElement(
                        "uax", "Locale", UaXmlNamespace);
                    localeElement.InnerText = locale;
                    description.AppendChild(localeElement);
                }
                System.Xml.XmlElement value = document.CreateElement("uax", "Text", UaXmlNamespace);
                value.InnerText = text;
                description.AppendChild(value);
            }
            element.AppendChild(description);
            return element;
        }
    }
}
