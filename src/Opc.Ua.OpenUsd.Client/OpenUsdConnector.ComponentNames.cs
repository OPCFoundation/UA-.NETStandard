// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.OpenUsd.Client
{
    public sealed partial class OpenUsdConnector
    {
        /// <summary>
        /// Resolves every candidate name without editing the stage.
        /// </summary>
        private async Task<List<string>> ResolveStaticManyPrimPathsAsync(
            ComponentInfo component, string scope, List<ReferenceDescription> members, CancellationToken ct)
        {
            int budget = UsdFileSink.MaxPrimPathLength - scope.Length - 1;
            if (budget < 1)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            (RelativePath? path, string? template) = await ReadStaticManyNameSourceAsync(component, ct)
                .ConfigureAwait(false);
            if (template != null)
            {
                ExpandStaticManyTemplate(template, string.Empty, NodeId.Null, budget);
            }
            var primPaths = new List<string>(members.Count);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ReferenceDescription member in members)
            {
                string name = member.BrowseName.Name ?? string.Empty;
                if (template != null)
                {
                    name = ExpandStaticManyTemplate(template, name, RequireLocalStaticManyNameTarget(member.NodeId),
                        budget);
                }
                else if (path != null)
                {
                    name = await ReadStaticManyPropertyNameAsync(RequireLocalStaticManyNameTarget(member.NodeId),
                        path, ct).ConfigureAwait(false);
                }
                string encoded = EncodeComponentPrimName(name, budget);
                if (!names.Add(encoded))
                {
                    throw new ServiceResultException(path == null && template == null
                        ? StatusCodes.BadTooManyMatches
                        : StatusCodes.BadBrowseNameDuplicated);
                }
                primPaths.Add(scope + "/" + encoded);
            }
            return primPaths;
        }

        /// <summary>
        /// Parses an optional qualified name path once for the whole descriptor.
        /// </summary>
        private async Task<(RelativePath? Path, string? Template)> ReadStaticManyNameSourceAsync(
            ComponentInfo component, CancellationToken ct)
        {
            if (component.TargetPrimNameSourceProperty.IsNull)
            {
                return (null, null);
            }
            Variant value = await ReadGoodComponentPropertyValueAsync(component.TargetPrimNameSourceProperty, ct)
                .ConfigureAwait(false);
            if (value.TypeInfo.BuiltInType != BuiltInType.String || !value.TryGetValue(out string source))
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch);
            }
            if (source == "BrowseName")
            {
                return (null, null);
            }
            const string templatePrefix = "template:";
            if (source.StartsWith(templatePrefix, StringComparison.Ordinal))
            {
                if (source.Length - templatePrefix.Length > UsdFileSink.MaxPrimPathLength)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
                }
                return (null, source[templatePrefix.Length..]);
            }
            const string prefix = "path:";
            if (!source.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported);
            }
            if (source.Length == prefix.Length || source[prefix.Length] is not ('/' or '.' or '<'))
            {
                throw new ServiceResultException(StatusCodes.BadSyntaxError);
            }
            if (source.Length - prefix.Length > UsdFileSink.MaxPrimPathLength)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            var formatter = RelativePathFormatter.Parse(source[prefix.Length..]);
            var elements = new List<RelativePathElement>(formatter.Elements.Count);
            foreach (RelativePathFormatter.Element element in formatter.Elements)
            {
                if (string.IsNullOrEmpty(element.TargetName.Name) &&
                    (!element.TargetName.IsNull ||
                        elements.Count != formatter.Elements.Count - 1 ||
                        source[^1] is not ('/' or '.' or '>')))
                {
                    throw new ServiceResultException(StatusCodes.BadSyntaxError);
                }
                if (!element.TargetName.IsNull &&
                    string.IsNullOrEmpty(m_session.NamespaceUris.GetString(element.TargetName.NamespaceIndex)))
                {
                    throw new ServiceResultException(StatusCodes.BadBrowseNameInvalid);
                }
                NodeId referenceType = element.ElementType switch
                {
                    RelativePathFormatter.ElementType.AnyHierarchical => ReferenceTypeIds.HierarchicalReferences,
                    RelativePathFormatter.ElementType.AnyComponent => ReferenceTypeIds.Aggregates,
                    _ => await m_session.NodeCache.FindReferenceTypeAsync(element.ReferenceTypeName, ct)
                        .ConfigureAwait(false)
                };
                if (referenceType.IsNull)
                {
                    throw new ServiceResultException(StatusCodes.BadReferenceTypeIdInvalid);
                }
                elements.Add(new RelativePathElement
                {
                    ReferenceTypeId = referenceType,
                    IsInverse = element.ElementType == RelativePathFormatter.ElementType.InverseReference,
                    IncludeSubtypes = element.IncludeSubtypes,
                    TargetName = element.TargetName
                });
            }
            return (new RelativePath { Elements = elements }, null);
        }

        /// <summary>
        /// Verifies the independently resolved Variable's Property type, rank, data type and Good value.
        /// </summary>
        private async Task<string> ReadStaticManyPropertyNameAsync(
            NodeId member, RelativePath path, CancellationToken ct)
        {
            RelativePathElement last = path.Elements[path.Elements.Count - 1];
            HashSet<NodeId> targets;
            if (last.TargetName.IsNull)
            {
                // TranslateBrowsePathsToNodeIds requires a named final step; Annex A.2 permits a final wildcard.
                HashSet<NodeId> starts = path.Elements.Count == 1
                    ? [member]
                    : await ResolveStaticManyNameTargetsAsync(member,
                        new RelativePath { Elements = path.Elements.Slice(0, path.Elements.Count - 1) }, ct)
                        .ConfigureAwait(false);
                targets = [];
                foreach (NodeId start in starts)
                {
                    ArrayOf<ReferenceDescription> edges = await BrowseStaticManyAsync(
                        start, last.ReferenceTypeId, ct,
                        last.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward, last.IncludeSubtypes)
                        .ConfigureAwait(false);
                    foreach (ReferenceDescription edge in edges)
                    {
                        targets.Add(RequireLocalStaticManyNameTarget(edge.NodeId));
                    }
                }
            }
            else
            {
                targets = await ResolveStaticManyNameTargetsAsync(member, path, ct).ConfigureAwait(false);
            }
            NodeId property = RequireSingleStaticManyTarget(targets);
            DataValue kind = await ReadStaticManyAttributeAsync(property, Attributes.NodeClass, ct)
                .ConfigureAwait(false);
            ArrayOf<ReferenceDescription> types = await BrowseStaticManyAsync(
                property, ReferenceTypeIds.HasTypeDefinition, ct, includeSubtypes: false).ConfigureAwait(false);
            if (!kind.WrappedValue.TryGetValue(out NodeClass nodeClass) ||
                nodeClass != NodeClass.Variable ||
                types.Count != 1 ||
                types[0].NodeClass != NodeClass.VariableType ||
                !await IsComponentTypeOfAsync(ToLocalComponentId(types[0].NodeId), VariableTypeIds.PropertyType, ct)
                    .ConfigureAwait(false))
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch);
            }
            DataValue rank = await ReadStaticManyAttributeAsync(property, Attributes.ValueRank, ct)
                .ConfigureAwait(false);
            DataValue type = await ReadStaticManyAttributeAsync(property, Attributes.DataType, ct)
                .ConfigureAwait(false);
            if (rank.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Int32 ||
                !rank.WrappedValue.TryGetValue(out int declaredRank) ||
                declaredRank != ValueRanks.Scalar ||
                type.WrappedValue.TypeInfo.BuiltInType != BuiltInType.NodeId ||
                !type.WrappedValue.TryGetValue(out NodeId declaredType) ||
                declaredType.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch);
            }
            BuiltInType expected = await m_session.NodeCache.GetBuiltInTypeAsync(declaredType, ct)
                .ConfigureAwait(false);
            Variant observation = await ReadGoodComponentPropertyValueAsync(property, ct).ConfigureAwait(false);
            return FormatStaticManyPropertyName(observation, expected);
        }

        /// <summary>
        /// Formats String or integer values without allowing a numeric conversion to change the value or type.
        /// </summary>
        private static string FormatStaticManyPropertyName(in Variant value, BuiltInType expected)
        {
            BuiltInType actual = value.TypeInfo.BuiltInType;
            bool signed = actual is BuiltInType.SByte or BuiltInType.Int16 or BuiltInType.Int32 or BuiltInType.Int64;
            bool unsigned = actual is
                BuiltInType.Byte or BuiltInType.UInt16 or BuiltInType.UInt32 or BuiltInType.UInt64;
            if (value.TypeInfo.IsScalar &&
                (actual == expected ||
                    (signed && expected == BuiltInType.Integer) ||
                    (unsigned && expected == BuiltInType.UInteger)))
            {
                if (actual == BuiltInType.String && value.TryGetValue(out string text))
                {
                    return text;
                }
                if (actual == BuiltInType.UInt64 && value.TryGetValue(out ulong wide))
                {
                    return wide.ToString(CultureInfo.InvariantCulture);
                }
                if ((signed || unsigned) && VariantConversions.TryGetInt64(value, out long integer))
                {
                    return integer.ToString(CultureInfo.InvariantCulture);
                }
            }
            throw new ServiceResultException(StatusCodes.BadTypeMismatch);
        }

        /// <summary>
        /// Refuses unverified naming candidates instead of filtering them into an apparent unique result.
        /// </summary>
        private async Task<HashSet<NodeId>> ResolveStaticManyNameTargetsAsync(
            NodeId start, RelativePath path, CancellationToken ct)
        {
            ArrayOf<BrowsePathTarget> results = await TranslateStaticManyAsync(start, path, ct).ConfigureAwait(false);
            var local = new HashSet<NodeId>();
            foreach (BrowsePathTarget result in results)
            {
                if (result.RemainingPathIndex != uint.MaxValue)
                {
                    throw new ServiceResultException(StatusCodes.BadNotSupported);
                }
                local.Add(RequireLocalStaticManyNameTarget(result.TargetId));
            }
            return local;
        }

        /// <summary>
        /// Issues the standard Translate request for a named path.
        /// </summary>
        private async Task<ArrayOf<BrowsePathTarget>> TranslateStaticManyAsync(
            NodeId start, RelativePath path, CancellationToken ct)
        {
            TranslateBrowsePathsToNodeIdsResponse response = await m_session.TranslateBrowsePathsToNodeIdsAsync(
                null, [new BrowsePath { StartingNode = start, RelativePath = path }], ct).ConfigureAwait(false);
            if (response.Results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            BrowsePathResult result = response.Results[0];
            if (result.StatusCode == StatusCodes.BadNoMatch)
            {
                return [];
            }
            if (StatusCode.IsNotGood(result.StatusCode))
            {
                throw new ServiceResultException(result.StatusCode);
            }
            return result.Targets;
        }

        /// <summary>
        /// Reads an attribute without converting a missing observation or bad quality into a default.
        /// </summary>
        private async Task<DataValue> ReadStaticManyAttributeAsync(NodeId node, uint attribute, CancellationToken ct)
        {
            ReadResponse response = await m_session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = node, AttributeId = attribute }], ct).ConfigureAwait(false);
            if (response.Results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            DataValue value = response.Results[0];
            if (StatusCode.IsNotGood(value.StatusCode))
            {
                throw new ServiceResultException(value.StatusCode);
            }
            return value;
        }

        /// <summary>
        /// Performs a complete, checked Browse of the requested edge set.
        /// </summary>
        private async Task<ArrayOf<ReferenceDescription>> BrowseStaticManyAsync(
            NodeId node, NodeId reference, CancellationToken ct, BrowseDirection direction = BrowseDirection.Forward,
            bool includeSubtypes = true, NodeClass nodeClass = NodeClass.Unspecified)
        {
            (ArrayOf<ArrayOf<ReferenceDescription>> data, ArrayOf<ServiceResult> errors) =
                await m_session.ManagedBrowseAsync(null, null, [node], 0, direction, reference, includeSubtypes,
                    (uint)nodeClass, ct).ConfigureAwait(false);
            if (data.Count != 1 || errors.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            if (!ServiceResult.IsGood(errors[0]))
            {
                throw new ServiceResultException(errors[0]);
            }
            return data[0];
        }

        /// <summary>
        /// Rejects names whose exact candidate identity cannot be verified locally.
        /// </summary>
        private NodeId RequireLocalStaticManyNameTarget(ExpandedNodeId target)
        {
            NodeId id = ToLocalComponentId(target);
            return id.IsNull || string.IsNullOrEmpty(m_session.NamespaceUris.GetString(id.NamespaceIndex))
                ? throw new ServiceResultException(StatusCodes.BadNotSupported)
                : id;
        }

        /// <summary>
        /// Selects one distinct local target, ignoring repeated representations of the same NodeId.
        /// </summary>
        private static NodeId RequireSingleStaticManyTarget(IEnumerable<NodeId> targets)
        {
            NodeId selected = NodeId.Null;
            foreach (NodeId id in targets)
            {
                if (id.IsNull)
                {
                    continue;
                }
                if (!selected.IsNull && selected != id)
                {
                    throw new ServiceResultException(StatusCodes.BadTooManyMatches);
                }
                selected = id;
            }
            return selected.IsNull ? throw new ServiceResultException(StatusCodes.BadNotFound) : selected;
        }

        /// <summary>
        /// Expands the two defined placeholders while keeping all intermediate output bounded.
        /// </summary>
        private string ExpandStaticManyTemplate(string template, string browseName, NodeId id, int budget)
        {
            var result = new StringBuilder(Math.Min(template.Length, budget));
            string? nodeIdText = null;
            for (int i = 0; i < template.Length; i++)
            {
                char next = template[i];
                bool brace = next is '{' or '}';
                bool escaped = brace && i + 1 < template.Length && template[i + 1] == next;
                if (!brace || escaped)
                {
                    if (result.Length == budget)
                    {
                        throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
                    }
                    result.Append(next);
                    if (escaped)
                    {
                        i++;
                    }
                    continue;
                }
                int closeOffset = next == '{' ? template.AsSpan(i + 1).IndexOf('}') : -1;
                if (closeOffset < 0)
                {
                    throw new ServiceResultException(StatusCodes.BadSyntaxError);
                }
                ReadOnlySpan<char> placeholder = template.AsSpan(i + 1, closeOffset);
                string replacement;
                if (placeholder.SequenceEqual("BrowseName".AsSpan()))
                {
                    replacement = browseName;
                }
                else if (placeholder.SequenceEqual("NodeId".AsSpan()))
                {
                    nodeIdText ??= id.IsNull ? string.Empty : FormatStaticManyTemplateNodeId(id, budget);
                    replacement = nodeIdText;
                }
                else
                {
                    throw new ServiceResultException(StatusCodes.BadSyntaxError);
                }
                if (replacement.Length > budget - result.Length)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
                }
                result.Append(replacement);
                i += closeOffset + 1;
            }
            return result.ToString();
        }

        /// <summary>
        /// Formats a NodeId with portable namespace identity and no server or session index.
        /// </summary>
        private string FormatStaticManyTemplateNodeId(NodeId id, int budget)
        {
            var buffer = new StringBuilder();
            if (id.NamespaceIndex != 0)
            {
                string uri = m_session.NamespaceUris.GetString(id.NamespaceIndex)!;
                if (uri.Length > budget)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
                }
                buffer.Append("nsu=")
                    .Append(uri.Replace("%", "%25", StringComparison.Ordinal)
                        .Replace(";", "%3B", StringComparison.Ordinal))
                    .Append(';');
            }
            if ((id.TryGetValue(out string text) && text.Length > budget) ||
                (id.TryGetValue(out ByteString bytes) && bytes.Length > budget))
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            NodeId.Format(CultureInfo.InvariantCulture, buffer, id.IdentifierAsString, id.IdType, 0);
            if (buffer.Length > budget)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            return buffer.ToString();
        }
    }
}
