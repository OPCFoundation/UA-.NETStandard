// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.OpenUsd.Client
{
    public sealed partial class OpenUsdConnector
    {
        /// <summary>
        /// Resolves and preflights the entire local static component set before writing an opinion.
        /// </summary>
        private async Task ComposeStaticManyAsync(RepresentationInfo representation, ComponentInfo component,
            CancellationToken ct)
        {
            List<string> paths;
            try
            {
                NodeId owner = await FindRepresentedObjectAsync(representation.NodeId, ct)
                    .ConfigureAwait(false);
                NodeId container = await ResolveManyContainerAsync(owner, component.ComponentBrowsePath, ct)
                    .ConfigureAwait(false);
                NodeId referenceType = component.ComponentReferenceType.IsNull
                    ? ReferenceTypeIds.HasComponent
                    : component.ComponentReferenceType;
                if (referenceType != ReferenceTypeIds.HasComponent &&
                    !await IsComponentTypeOfAsync(referenceType, ReferenceTypeIds.Aggregates, ct).ConfigureAwait(false))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "ComponentReferenceType must be an aggregating ReferenceType.");
                }

                ArrayOf<ReferenceDescription> edges = await BrowseComponentObjectsAsync(
                    container, referenceType, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
                var seen = new HashSet<NodeId>();
                var members = new List<ReferenceDescription>();
                for (int i = 0; i < edges.Count; i++)
                {
                    ReferenceDescription edge = edges[i];
                    NodeId member = ToLocalComponentId(edge.NodeId);
                    if (edge.NodeClass != NodeClass.Object || member.IsNull ||
                        !await IsComponentTypeOfAsync(ToLocalComponentId(edge.TypeDefinition),
                            component.ComponentTypeDefinition, ct).ConfigureAwait(false) || !seen.Add(member))
                    {
                        continue;
                    }
                    if (!await HasUnambiguousComponentRepresentationAsync(member, ct).ConfigureAwait(false))
                    {
                        throw new ServiceResultException(StatusCodes.BadTooManyMatches,
                            "A selected component has more than one eligible representation.");
                    }
                    members.Add(edge);
                }
                members.Sort(static (left, right) =>
                {
                    int byName = StringComparer.Ordinal.Compare(left.BrowseName.Name, right.BrowseName.Name);
                    return byName != 0 ? byName : left.NodeId.CompareTo(right.NodeId);
                });
                string scope = component.TargetPrimPath!;
                if (scope[0] != '/')
                {
                    if (representation.PrimPath is not { Length: > 0 } basePath)
                    {
                        throw new ServiceResultException(StatusCodes.BadConfigurationError);
                    }
                    scope = basePath + "/" + scope;
                }
                ValidateStaticManyScope(scope);
                ArrayOf<ReferenceDescription> properties = await BrowseComponentObjectsAsync(
                    component.NodeId, ReferenceTypeIds.HasProperty, BrowseDirection.Forward, NodeClass.Variable, ct)
                    .ConfigureAwait(false);
                component.TargetPrimNameSourceProperty = FindLocalComponentProperty(properties, "TargetPrimNameSource");
                paths = await ResolveStaticManyPrimPathsAsync(component, scope, members, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNoMatch)
            {
                m_logger.ComponentContainerUnresolved(component.NodeId);
                return;
            }
            catch (ServiceResultException ex)
            {
                m_logger.ComponentSelectorRejected(component.NodeId, ex.StatusCode,
                    "The local static Many descriptor could not be resolved and preflighted.");
                return;
            }

            foreach (string path in paths)
            {
                m_sink.ComposePrim(path, component.Arc, component.ComponentAssetReference, active: true);
                lock (m_composeGate)
                {
                    m_composedInstancePrims.Add(path);
                }
            }
            m_logger.ComponentsResolved(paths.Count, component.TargetPrimPath ?? string.Empty);
        }

        /// <summary>
        /// Resolves a representation to its unique local inverse HasAddIn owner.
        /// </summary>
        private async Task<NodeId> FindRepresentedObjectAsync(NodeId representation, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> owners = await BrowseComponentObjectsAsync(
                representation, ReferenceTypeIds.HasAddIn, BrowseDirection.Inverse, NodeClass.Object, ct)
                .ConfigureAwait(false);
            NodeId owner = NodeId.Null;
            foreach (ReferenceDescription edge in owners)
            {
                NodeId candidate = ToLocalComponentId(edge.NodeId);
                if (edge.NodeClass != NodeClass.Object || candidate.IsNull)
                {
                    continue;
                }
                if (!owner.IsNull && owner != candidate)
                {
                    throw new ServiceResultException(StatusCodes.BadTooManyMatches);
                }
                owner = candidate;
            }
            return !owner.IsNull ? owner : throw new ServiceResultException(StatusCodes.BadNoMatch);
        }

        /// <summary>
        /// Uses the represented Object for an unpopulated path, otherwise resolves exactly one local Object.
        /// </summary>
        private async Task<NodeId> ResolveManyContainerAsync(NodeId owner, RelativePath? path, CancellationToken ct)
        {
            if (path is not { Elements.Count: > 0 })
            {
                return owner;
            }
            TranslateBrowsePathsToNodeIdsResponse response = await m_session.TranslateBrowsePathsToNodeIdsAsync(
                null, [new BrowsePath { StartingNode = owner, RelativePath = path }], ct).ConfigureAwait(false);
            if (response.Results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            BrowsePathResult result = response.Results[0];
            if (StatusCode.IsNotGood(result.StatusCode))
            {
                throw new ServiceResultException(result.StatusCode);
            }

            var containers = new HashSet<NodeId>();
            for (int i = 0; i < result.Targets.Count; i++)
            {
                BrowsePathTarget target = result.Targets[i];
                NodeId candidate = ToLocalComponentId(target.TargetId);
                if (target.RemainingPathIndex != uint.MaxValue || candidate.IsNull || containers.Contains(candidate))
                {
                    continue;
                }
                ReadResponse read = await m_session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = candidate, AttributeId = Attributes.NodeClass }], ct)
                    .ConfigureAwait(false);
                if (read.Results.Count != 1)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError);
                }
                if (StatusCode.IsNotGood(read.Results[0].StatusCode))
                {
                    throw new ServiceResultException(read.Results[0].StatusCode);
                }
                if (read.Results[0].WrappedValue.TryGetValue(out int nodeClass) &&
                    nodeClass == (int)NodeClass.Object)
                {
                    containers.Add(candidate);
                    if (containers.Count > 1)
                    {
                        throw new ServiceResultException(StatusCodes.BadTooManyMatches);
                    }
                }
            }
            foreach (NodeId container in containers)
            {
                return container;
            }
            throw new ServiceResultException(StatusCodes.BadNoMatch);
        }

        /// <summary>
        /// Accepts zero or one eligible representation, but never chooses between distinct AddIns.
        /// </summary>
        private async Task<bool> HasUnambiguousComponentRepresentationAsync(NodeId member, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> addIns = await BrowseComponentObjectsAsync(
                member, ReferenceTypeIds.HasAddIn, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            NodeId first = NodeId.Null;
            for (int i = 0; i < addIns.Count; i++)
            {
                ReferenceDescription addIn = addIns[i];
                NodeId id = ToLocalComponentId(addIn.NodeId);
                if (addIn.NodeClass != NodeClass.Object || id.IsNull || id == first ||
                    !await IsComponentTypeOfAsync(ToLocalComponentId(addIn.TypeDefinition),
                        m_representationTypeId, ct).ConfigureAwait(false))
                {
                    continue;
                }
                if (!first.IsNull)
                {
                    return false;
                }
                first = id;
            }
            return true;
        }

        /// <summary>
        /// Matches an exact type or a known subtype in the current session.
        /// </summary>
        private async ValueTask<bool> IsComponentTypeOfAsync(NodeId actual, NodeId expected, CancellationToken ct)
        {
            return !actual.IsNull && (actual == expected ||
                await m_session.NodeCache.IsTypeOfAsync(actual, expected, ct).ConfigureAwait(false));
        }

        /// <summary>
        /// Rejects an invalid scope or a scope that leaves no space for an instance prim.
        /// </summary>
        private static void ValidateStaticManyScope(string scope)
        {
            if (scope.Length < 2 || scope[0] != '/' || scope.Length >= UsdFileSink.MaxPrimPathLength - 1 ||
                !UsdFileSink.IsValidPrimPath(scope))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError);
            }
            int depth = 0;
            for (int i = 0; i < scope.Length; i++)
            {
                if (scope[i] == '/' && (++depth >= UsdFileSink.MaxPrimPathDepth ||
                    i + 1 == scope.Length || scope[i + 1] == '/'))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError);
                }
            }
        }

        /// <summary>
        /// Preflights the complete set of encoded paths using the default BrowseName source.
        /// </summary>
        private async Task<List<string>> ResolveStaticManyPrimPathsAsync(
            ComponentInfo component, string scope, List<ReferenceDescription> members, CancellationToken ct)
        {
            if (!component.TargetPrimNameSourceProperty.IsNull)
            {
                Variant value = await ReadGoodComponentPropertyValueAsync(component.TargetPrimNameSourceProperty, ct)
                    .ConfigureAwait(false);
                if (!value.TryGetValue(out string source) ||
                    !string.Equals(source, "BrowseName", StringComparison.Ordinal))
                {
                    throw new ServiceResultException(StatusCodes.BadNotSupported);
                }
            }
            var paths = new List<string>(members.Count);
            var used = new HashSet<string>(StringComparer.Ordinal);
            int maxLength = UsdFileSink.MaxPrimPathLength - scope.Length - 1;
            foreach (ReferenceDescription member in members)
            {
                string name = EncodeComponentPrimName(member.BrowseName.Name ?? string.Empty, maxLength);
                if (!used.Add(name))
                {
                    throw new ServiceResultException(StatusCodes.BadTooManyMatches);
                }
                paths.Add(scope + "/" + name);
            }
            return paths;
        }

        /// <summary>
        /// Encodes the frozen portable prim name without dropping punctuation or namespace-independent bytes.
        /// </summary>
        private static string EncodeComponentPrimName(string name, int maxLength)
        {
            if (maxLength < 1 || name.Length > maxLength)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
            }
            if (name.Length == 0)
            {
                return "_";
            }

            byte[] bytes;
            try
            {
                bytes = s_componentNameEncoding.GetBytes(name);
            }
            catch (EncoderFallbackException)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError);
            }

            const string hex = "0123456789ABCDEF";
            var encoded = new StringBuilder(bytes.Length);
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' ||
                    (i != 0 && b is >= (byte)'0' and <= (byte)'9'))
                {
                    encoded.Append((char)b);
                }
                else
                {
                    encoded.Append('_').Append(hex[b >> 4]).Append(hex[b & 0xF]);
                }
                if (encoded.Length > maxLength)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
                }
            }
            return encoded.ToString();
        }

        private static readonly UTF8Encoding s_componentNameEncoding = new(false, true);
    }
}
