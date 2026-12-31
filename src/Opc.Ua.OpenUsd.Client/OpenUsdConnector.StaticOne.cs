// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.OpenUsd.Client
{
    /// <summary>
    /// Resolves and composes static local One descriptors.
    /// </summary>
    public sealed partial class OpenUsdConnector
    {
        /// <summary>
        /// Resolves static local One before writing at the descriptor's fixed target.
        /// </summary>
        private async Task ComposeStaticOneAsync(
            RepresentationInfo representation, ComponentInfo component, CancellationToken ct)
        {
            NodeId selected;
            try
            {
                selected = await ResolveStaticOneAsync(representation.NodeId, component, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNoMatch)
            {
                m_logger.ComponentOneUnresolved(component.NodeId);
                return;
            }
            catch (ServiceResultException ex)
            {
                m_logger.ComponentSelectorRejected(component.NodeId, ex.StatusCode,
                    "Local One component selection could not be completed.");
                return;
            }
            if (selected.IsNull)
            {
                return;
            }

            string path = ResolveTarget(representation, component);
            m_sink.ComposePrim(path, component.Arc, component.ComponentAssetReference, active: true);
            lock (m_composeGate)
            {
                m_composedInstancePrims.Add(path);
            }
            m_logger.ComponentOneComposed(component.NodeId, selected, component.ComponentRepresentation);
        }

        /// <summary>
        /// Resolves the typed direct owner independently before an unmatched path can mask a type error.
        /// </summary>
        private async Task<NodeId> ResolveStaticOneAsync(
            NodeId representation, ComponentInfo component, CancellationToken ct)
        {
            NodeId addIn = component.ComponentRepresentation;
            NodeId expectedType = component.ComponentTypeDefinition;
            NodeId direct = NodeId.Null;
            if (!addIn.IsNull)
            {
                try
                {
                    direct = await FindRepresentedObjectAsync(addIn, ct).ConfigureAwait(false);
                }
                catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNoMatch)
                {
                    // A path result cannot replace the missing direct owner.
                }
                if (!direct.IsNull &&
                    !await HasStaticOneObjectTypeAsync(addIn, m_representationTypeId, ct).ConfigureAwait(false))
                {
                    return RejectStaticOne(component, StatusCodes.BadConfigurationError,
                        "ComponentRepresentation must identify an OpenUSD representation AddIn.");
                }
                if (!direct.IsNull &&
                    !expectedType.IsNull &&
                    !await HasStaticOneObjectTypeAsync(direct, expectedType, ct).ConfigureAwait(false))
                {
                    return RejectStaticOne(component, StatusCodes.BadConfigurationError,
                        "The directly selected component does not match ComponentTypeDefinition.");
                }
            }

            if (component.ComponentBrowsePath is not { Elements.Count: > 0 } path)
            {
                return direct.IsNull ? UnresolvedStaticOne(component) : direct;
            }
            NodeId referenceType = component.ComponentReferenceType.IsNull
                ? ReferenceTypeIds.HasComponent
                : component.ComponentReferenceType;
            if (referenceType != ReferenceTypeIds.HasComponent &&
                !await IsComponentTypeOfAsync(referenceType, ReferenceTypeIds.Aggregates, ct).ConfigureAwait(false))
            {
                return RejectStaticOne(component, StatusCodes.BadConfigurationError,
                    "ComponentReferenceType must be an aggregating ReferenceType.");
            }

            NodeId owner = await FindRepresentedObjectAsync(representation, ct).ConfigureAwait(false);
            (NodeId selected, bool ambiguous) = await ResolveStaticOnePathAsync(
                owner, path, referenceType, expectedType, ct).ConfigureAwait(false);
            if (ambiguous)
            {
                return RejectStaticOne(component, StatusCodes.BadTooManyMatches,
                    "ComponentBrowsePath resolves to multiple matching components.");
            }
            if (selected.IsNull || (!addIn.IsNull && direct.IsNull))
            {
                return UnresolvedStaticOne(component);
            }
            if (!direct.IsNull && direct != selected)
            {
                return RejectStaticOne(component, StatusCodes.BadConfigurationError,
                    "ComponentBrowsePath and ComponentRepresentation identify different components.");
            }
            if (direct.IsNull &&
                !await HasUnambiguousComponentRepresentationAsync(selected, ct).ConfigureAwait(false))
            {
                return RejectStaticOne(component, StatusCodes.BadTooManyMatches,
                    "A selected component has more than one eligible representation.");
            }
            return selected;
        }

        /// <summary>
        /// Checks actual ObjectType through HasTypeDefinition.
        /// </summary>
        private async Task<bool> HasStaticOneObjectTypeAsync(NodeId node, NodeId expected, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> types = await BrowseComponentObjectsAsync(
                node, ReferenceTypeIds.HasTypeDefinition, BrowseDirection.Forward, NodeClass.ObjectType, ct)
                .ConfigureAwait(false);
            return types.Count == 1 &&
                await IsComponentTypeOfAsync(ToLocalComponentId(types[0].NodeId), expected, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Translates the exact prefix and intersects both reference criteria only on the final edge.
        /// </summary>
        private async Task<(NodeId Selected, bool Ambiguous)> ResolveStaticOnePathAsync(
            NodeId start, RelativePath path, NodeId referenceType, NodeId expectedType, CancellationToken ct)
        {
            int prefixLength = path.Elements.Count - 1;
            RelativePathElement final = path.Elements[prefixLength];
            if (final == null)
            {
                throw new ServiceResultException(StatusCodes.BadBrowseNameInvalid);
            }
            bool matchBrowseName = !final.TargetName.IsNull;
            HashSet<NodeId> parents = prefixLength == 0
                ? [start]
                : await TranslateStaticOnePrefixAsync(start, path.Elements.Slice(0, prefixLength), ct)
                    .ConfigureAwait(false);

            NodeId selected = NodeId.Null;
            foreach (NodeId parent in parents)
            {
                ArrayOf<ReferenceDescription> edges = await BrowseComponentObjectsAsync(parent, referenceType,
                    final.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward, NodeClass.Object, ct)
                    .ConfigureAwait(false);
                for (int i = 0; i < edges.Count; i++)
                {
                    ReferenceDescription edge = edges[i];
                    NodeId target = ToLocalComponentId(edge.NodeId);
                    if (edge.NodeClass != NodeClass.Object ||
                        target.IsNull ||
                        target == selected ||
                        (matchBrowseName && edge.BrowseName != final.TargetName))
                    {
                        continue;
                    }
                    if (!final.ReferenceTypeId.IsNull &&
                        edge.ReferenceTypeId != final.ReferenceTypeId &&
                        (!final.IncludeSubtypes ||
                            !await IsComponentTypeOfAsync(edge.ReferenceTypeId, final.ReferenceTypeId, ct)
                                .ConfigureAwait(false)))
                    {
                        continue;
                    }
                    if (!expectedType.IsNull &&
                        !await IsComponentTypeOfAsync(ToLocalComponentId(edge.TypeDefinition), expectedType, ct)
                            .ConfigureAwait(false))
                    {
                        continue;
                    }
                    if (!selected.IsNull)
                    {
                        return (NodeId.Null, true);
                    }
                    selected = target;
                }
            }
            return (selected, false);
        }

        /// <summary>
        /// Returns distinct local sources for the final edge; partial translations are not candidates.
        /// </summary>
        private async Task<HashSet<NodeId>> TranslateStaticOnePrefixAsync(
            NodeId start, ArrayOf<RelativePathElement> prefix, CancellationToken ct)
        {
            foreach (RelativePathElement element in prefix)
            {
                if (element is not { TargetName.IsNull: false })
                {
                    // The last element of the translated prefix is still intermediate in the descriptor path.
                    throw new ServiceResultException(StatusCodes.BadBrowseNameInvalid);
                }
            }
            TranslateBrowsePathsToNodeIdsResponse response = await m_session.TranslateBrowsePathsToNodeIdsAsync(
                null, [new BrowsePath { StartingNode = start, RelativePath = new RelativePath { Elements = prefix } }],
                ct).ConfigureAwait(false);
            if (response.Results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            BrowsePathResult result = response.Results[0];
            if (StatusCode.IsNotGood(result.StatusCode))
            {
                throw new ServiceResultException(result.StatusCode);
            }

            var parents = new HashSet<NodeId>();
            foreach (BrowsePathTarget target in result.Targets)
            {
                NodeId id = ToLocalComponentId(target.TargetId);
                if (target.RemainingPathIndex == uint.MaxValue && !id.IsNull)
                {
                    parents.Add(id);
                }
            }
            return parents;
        }

        /// <summary>
        /// Reports the reason that a configuration or ambiguity prevented composition.
        /// </summary>
        private NodeId RejectStaticOne(ComponentInfo component, StatusCode status, string reason)
        {
            m_logger.ComponentSelectorRejected(component.NodeId, status, reason);
            return NodeId.Null;
        }

        /// <summary>
        /// Reports that a valid configuration did not resolve to a component.
        /// </summary>
        private NodeId UnresolvedStaticOne(ComponentInfo component)
        {
            m_logger.ComponentOneUnresolved(component.NodeId);
            return NodeId.Null;
        }
    }
}
