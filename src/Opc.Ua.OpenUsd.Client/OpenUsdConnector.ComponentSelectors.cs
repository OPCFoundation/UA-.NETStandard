// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.OpenUsd.Client
{
    public sealed partial class OpenUsdConnector
    {
        /// <summary>
        /// Reads local selector declarations without substituting defaults for invalid values.
        /// </summary>
        private async Task ReadLocalComponentSelectorsAsync(ComponentInfo component, CancellationToken ct)
        {
            try
            {
                ArrayOf<ReferenceDescription> properties = await BrowseComponentObjectsAsync(
                    component.NodeId, ReferenceTypeIds.HasProperty, BrowseDirection.Forward, NodeClass.Variable, ct)
                    .ConfigureAwait(false);
                (_, Variant cardinality) = await ReadComponentSelectorPropertyAsync(properties, "Cardinality", ct)
                    .ConfigureAwait(false);
                if (!cardinality.TryGetValue(out int declaredCardinality))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError);
                }

                component.Cardinality = (OpenUsdCardinality)declaredCardinality;
                (_, Variant path) = await ReadComponentSelectorPropertyAsync(properties, "ComponentBrowsePath", ct)
                    .ConfigureAwait(false);
                if (!path.IsNull)
                {
                    if (!path.TryGetStructure<RelativePath>(m_session.MessageContext, out RelativePath? relativePath))
                    {
                        throw new ServiceResultException(StatusCodes.BadConfigurationError);
                    }
                    component.ComponentBrowsePath = relativePath;
                }

                (_, component.ComponentReferenceType) = await ReadNodeSelectorAsync("ComponentReferenceType")
                    .ConfigureAwait(false);
                (_, component.ComponentTypeDefinition) = await ReadNodeSelectorAsync("ComponentTypeDefinition")
                    .ConfigureAwait(false);
                (component.HasComponentRepresentation, component.ComponentRepresentation) =
                    await ReadNodeSelectorAsync("ComponentRepresentation").ConfigureAwait(false);

                async Task<(bool Found, NodeId Id)> ReadNodeSelectorAsync(string name)
                {
                    (bool found, Variant value) = await ReadComponentSelectorPropertyAsync(properties, name, ct)
                        .ConfigureAwait(false);
                    if (value.IsNull)
                    {
                        return (found, NodeId.Null);
                    }
                    return value.TryGetValue(out NodeId id)
                        ? (found, id)
                        : throw new ServiceResultException(StatusCodes.BadConfigurationError);
                }
            }
            catch (ServiceResultException ex)
            {
                component.LocalSelectorStatus = ex.StatusCode;
            }
        }

        /// <summary>
        /// Reads a unique local Property in the OpenUSD namespace and preserves absence separately from null.
        /// </summary>
        private async Task<(bool Found, Variant Value)> ReadComponentSelectorPropertyAsync(
            ArrayOf<ReferenceDescription> properties, string name, CancellationToken ct)
        {
            NodeId property = FindLocalComponentProperty(properties, name);
            if (property.IsNull)
            {
                return (false, default);
            }
            return (true, await ReadGoodComponentPropertyValueAsync(property, ct).ConfigureAwait(false));
        }

        /// <summary>
        /// Reads an already qualified Property and refuses non-Good values.
        /// </summary>
        private async Task<Variant> ReadGoodComponentPropertyValueAsync(NodeId property, CancellationToken ct)
        {
            ReadResponse response = await m_session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = property, AttributeId = Attributes.Value }], ct).ConfigureAwait(false);
            if (response.Results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            DataValue valueResult = response.Results[0];
            if (StatusCode.IsNotGood(valueResult.StatusCode))
            {
                throw new ServiceResultException(valueResult.StatusCode);
            }
            return valueResult.WrappedValue;
        }

        /// <summary>
        /// Finds the one qualified local declaration, distinguishing an absent Property from an invalid one.
        /// </summary>
        private NodeId FindLocalComponentProperty(ArrayOf<ReferenceDescription> properties, string name)
        {
            var qualifiedName = new QualifiedName(name, m_ns);
            NodeId property = NodeId.Null;
            foreach (ReferenceDescription reference in properties)
            {
                if (reference.BrowseName != qualifiedName)
                {
                    continue;
                }
                NodeId candidate = ToLocalComponentId(reference.NodeId);
                if (reference.NodeClass != NodeClass.Variable || candidate.IsNull ||
                    (!property.IsNull && candidate != property))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError);
                }
                property = candidate;
            }
            return property;
        }

        /// <summary>
        /// Browses the specified reference family completely, reporting service failures to the caller.
        /// </summary>
        private async Task<ArrayOf<ReferenceDescription>> BrowseComponentObjectsAsync(
            NodeId node, NodeId referenceType, BrowseDirection direction, NodeClass nodeClass, CancellationToken ct)
        {
            (ArrayOf<ArrayOf<ReferenceDescription>> results, ArrayOf<ServiceResult> errors) =
                await m_session.ManagedBrowseAsync(null, null, [node], 0, direction,
                    referenceType, includeSubtypes: true, (uint)nodeClass, ct).ConfigureAwait(false);
            if (errors.Count == 1 && ServiceResult.IsNotGood(errors[0]))
            {
                throw new ServiceResultException(errors[0]);
            }
            if (results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            return results[0];
        }

        /// <summary>
        /// Resolves only NodeIds belonging to the current Session's Server.
        /// </summary>
        private NodeId ToLocalComponentId(ExpandedNodeId id) =>
            id.ServerIndex == 0 ? ExpandedNodeId.ToNodeId(id, m_session.NamespaceUris) : NodeId.Null;

        /// <summary>
        /// Rejects invalid local declarations without allowing unresolved selectors to reach the sink.
        /// </summary>
        private bool ValidateLocalComponentSelectors(ComponentInfo component)
        {
            if (StatusCode.IsNotGood(component.LocalSelectorStatus))
            {
                m_logger.ComponentSelectorRejected(component.NodeId, component.LocalSelectorStatus,
                    "Local selectors must be unique, readable OpenUSD Properties of the declared types.");
                return false;
            }

            bool hasPath = component.ComponentBrowsePath is { Elements.Count: > 0 };
            string? error = component.Cardinality switch
            {
                OpenUsdCardinality.One when !hasPath && component.ComponentRepresentation.IsNull =>
                    "One requires a populated ComponentBrowsePath or ComponentRepresentation.",
                OpenUsdCardinality.Many when component.ComponentTypeDefinition.IsNull =>
                    "Many requires a populated ComponentTypeDefinition.",
                OpenUsdCardinality.Many when component.HasComponentRepresentation =>
                    "Many requires the ComponentRepresentation Property to be absent.",
                OpenUsdCardinality.One or OpenUsdCardinality.Many => null,
                _ => "Cardinality must be One or Many."
            };
            if (error is not null)
            {
                m_logger.ComponentSelectorRejected(component.NodeId, StatusCodes.BadConfigurationError, error);
                return false;
            }
            if (hasPath && (component.Cardinality == OpenUsdCardinality.One || component.Dynamic))
            {
                m_logger.ComponentSelectorRejected(component.NodeId, StatusCodes.BadNotSupported,
                    "ComponentBrowsePath is supported only for static local Many.");
                return false;
            }
            return true;
        }
    }
}
