// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;
using Opc.Ua.XRegistry;

namespace Opc.Ua.WotCon.Client
{
    /// <summary>
    /// Verifies local, collection-qualified Registry ownership without substituting a default Version.
    /// </summary>
    internal static class WotRegistryCollectionResolver
    {
        /// <summary>
        /// Resolves a Group name or verifies one returned by a provisioning Method.
        /// </summary>
        public static async ValueTask<(NodeId Node, string Id, WoTDocumentKindEnum Kind)> GroupAsync(
            ISession session, NodeId registry, string? identifier, NodeId expected, CancellationToken ct)
        {
            if (identifier is null && expected.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid, "The Method returned no Group.");
            }
            ushort xreg = NamespaceIndex(session, XRegistryWellKnown.XRegistryNamespaceUri);
            (NodeId Node, string Id, WoTDocumentKindEnum Kind)? selected = null;
            foreach (WoTDocumentKindEnum kind in s_kinds)
            {
                bool model = kind == WoTDocumentKindEnum.ThingModel;
                NodeId collection = await CollectionAsync(session, registry,
                    model ? "ThingModelGroups" : "ThingDescriptionGroups",
                    model ? ObjectTypeIds.ThingModelGroupsType : ObjectTypeIds.ThingDescriptionGroupsType, ct)
                    .ConfigureAwait(false);
                ReferenceDescription? entry = await FindAsync(
                    session, collection, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Forward,
                    row => HasName(row, xreg, identifier) &&
                        (identifier is not null || Local(session, row.NodeId) == expected), ct)
                    .ConfigureAwait(false);
                if (entry is null)
                {
                    continue;
                }
                NodeId node = Local(session, entry.NodeId);
                if (!expected.IsNull && node != expected)
                {
                    throw new ServiceResultException(StatusCodes.BadNoMatch, "The returned Group has another owner.");
                }
                if (entry.TypeDefinition.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadUnexpectedError, "Registry Group has no reported TypeDefinition.");
                }
                if (!HasType(session, entry,
                    model ? ObjectTypeIds.ThingModelGroupType : ObjectTypeIds.ThingDescriptionGroupType))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadUnexpectedError, "Registry Group has an unrecognised TypeDefinition.");
                }
                await RequireParentAsync(session, node, collection, Ua.ReferenceTypeIds.Organizes, ct)
                    .ConfigureAwait(false);
                if (selected.HasValue)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadBrowseNameDuplicated, "The Group matches more than one declared collection.");
                }
                selected = (node, entry.BrowseName.Name!, kind);
            }
            return selected ??
                throw new ServiceResultException(
                    StatusCodes.BadNoMatch, "No qualified Group matches the declared collections.");
        }

        /// <summary>
        /// Finds a logical Resource only in its declared Group collection.
        /// </summary>
        public static async ValueTask<NodeId> LogicalResourceAsync(
            ISession session, NodeId group, WoTDocumentKindEnum kind, string resourceId, CancellationToken ct)
        {
            NodeId collection = await ResourceCollectionAsync(session, group, kind, ct).ConfigureAwait(false);
            ushort xreg = NamespaceIndex(session, XRegistryWellKnown.XRegistryNamespaceUri);
            ReferenceDescription row = Required(await FindAsync(
                session, collection, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Forward,
                entry => HasName(entry, xreg, resourceId), ct).ConfigureAwait(false));
            RequireType(session, row, FileType(kind));
            NodeId logical = Local(session, row.NodeId);
            await RequireParentAsync(session, logical, collection, Ua.ReferenceTypeIds.Organizes, ct)
                .ConfigureAwait(false);
            return logical;
        }

        /// <summary>
        /// Verifies a returned exact Version and takes its logical Resource's assigned BrowseName.
        /// </summary>
        public static async ValueTask<(NodeId Logical, string Id)> VersionOwnerAsync(
            ISession session, NodeId group, WoTDocumentKindEnum kind, NodeId exact, string versionId,
            CancellationToken ct)
        {
            if (exact.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid, "The Method returned no exact Version.");
            }
            ushort xreg = NamespaceIndex(session, XRegistryWellKnown.XRegistryNamespaceUri);
            ReferenceDescription versions = Required(await FindAsync(
                session, exact, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Inverse, _ => true, ct)
                .ConfigureAwait(false));
            if (!HasName(versions, xreg, "Versions"))
            {
                if (!string.IsNullOrEmpty(versionId))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNoMatch, "The Version has no qualified Versions owner.");
                }
                return await VerifyUnversionedResourceAsync(session, group, kind, exact, versions, ct)
                    .ConfigureAwait(false);
            }
            if (string.IsNullOrEmpty(versionId))
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid, "The Method returned no Version id.");
            }
            RequireType(session, versions, kind == WoTDocumentKindEnum.ThingModel
                ? ObjectTypeIds.ThingModelVersionsType : ObjectTypeIds.ThingDescriptionVersionsType);
            NodeId folder = Local(session, versions.NodeId);
            ReferenceDescription owner = Required(await FindAsync(
                session, folder, Ua.ReferenceTypeIds.HasComponent, BrowseDirection.Inverse, _ => true, ct)
                .ConfigureAwait(false));
            RequireType(session, owner, FileType(kind));
            NodeId logical = Local(session, owner.NodeId);
            if (!HasName(owner, xreg, null) ||
                logical == exact ||
                logical != await LogicalResourceAsync(
                    session, group, kind, owner.BrowseName.Name!, ct).ConfigureAwait(false))
            {
                throw new ServiceResultException(StatusCodes.BadNoMatch, "The Version belongs to another Resource.");
            }
            ReferenceDescription forwardFolder = Required(await FindAsync(
                session, logical, Ua.ReferenceTypeIds.HasComponent, BrowseDirection.Forward,
                entry => HasName(entry, xreg, "Versions"), ct).ConfigureAwait(false));
            RequireType(session, forwardFolder, versions.TypeDefinition);
            ReferenceDescription forwardVersion = Required(await FindAsync(
                session, folder, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Forward,
                entry => HasName(entry, xreg, versionId), ct).ConfigureAwait(false));
            RequireType(session, forwardVersion, FileType(kind));
            if (Local(session, forwardFolder.NodeId) != folder || Local(session, forwardVersion.NodeId) != exact)
            {
                throw new ServiceResultException(StatusCodes.BadNoMatch, "The returned exact Version is not owned.");
            }
            return (logical, owner.BrowseName.Name!);
        }

        private static async ValueTask<(NodeId Logical, string Id)> VerifyUnversionedResourceAsync(
            ISession session, NodeId group, WoTDocumentKindEnum kind, NodeId node, ReferenceDescription parent,
            CancellationToken ct)
        {
            NodeId collection = await ResourceCollectionAsync(session, group, kind, ct).ConfigureAwait(false);
            ushort xreg = NamespaceIndex(session, XRegistryWellKnown.XRegistryNamespaceUri);
            if (Local(session, parent.NodeId) != collection ||
                await FindAsync(
                    session, node, Ua.ReferenceTypeIds.HasComponent, BrowseDirection.Forward,
                    entry => HasName(entry, xreg, "Versions"), ct).ConfigureAwait(false) is not null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNoMatch, "The returned object is not an unversioned Resource in this collection.");
            }
            ReferenceDescription row = Required(await FindAsync(
                session, collection, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Forward,
                entry => HasName(entry, xreg, null) && Local(session, entry.NodeId) == node, ct).ConfigureAwait(false));
            RequireType(session, row, FileType(kind));
            return (node, row.BrowseName.Name!);
        }

        private static ValueTask<NodeId> ResourceCollectionAsync(
            ISession session, NodeId group, WoTDocumentKindEnum kind, CancellationToken ct)
        {
            return kind == WoTDocumentKindEnum.ThingModel
                ? CollectionAsync(session, group, "ThingModels", ObjectTypeIds.ThingModelsType, ct)
                : CollectionAsync(session, group, "ThingDescriptions", ObjectTypeIds.ThingDescriptionsType, ct);
        }

        private static async ValueTask<NodeId> CollectionAsync(
            ISession session, NodeId owner, string name, ExpandedNodeId type, CancellationToken ct)
        {
            ushort wot = NamespaceIndex(session, Namespaces.WotCon);
            ReferenceDescription row = Required(await FindAsync(
                session, owner, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Forward,
                entry => HasName(entry, wot, name), ct).ConfigureAwait(false));
            RequireType(session, row, type);
            NodeId collection = Local(session, row.NodeId);
            await RequireParentAsync(session, collection, owner, Ua.ReferenceTypeIds.Organizes, ct)
                .ConfigureAwait(false);
            return collection;
        }

        private static async ValueTask RequireParentAsync(
            ISession session, NodeId node, NodeId owner, NodeId referenceType, CancellationToken ct)
        {
            ReferenceDescription row = Required(await FindAsync(
                session, node, referenceType, BrowseDirection.Inverse, _ => true, ct).ConfigureAwait(false));
            if (Local(session, row.NodeId) != owner)
            {
                throw new ServiceResultException(StatusCodes.BadNoMatch, "The registry entry has another owner.");
            }
        }

        private static async ValueTask<ReferenceDescription?> FindAsync(
            ISession session, NodeId node, NodeId referenceType, BrowseDirection direction,
            Predicate<ReferenceDescription> matches, CancellationToken ct)
        {
            ReferenceDescription? result = null;
            await foreach (BrowseResult page in new Browser(session).BrowseStreamAsync(null, null,
                [new BrowseDescription
                {
                    NodeId = node,
                    ReferenceTypeId = referenceType,
                    BrowseDirection = direction,
                    IncludeSubtypes = false,
                    NodeClassMask = (uint)NodeClass.Object,
                    ResultMask = (uint)BrowseResultMask.All
                }], ct).ConfigureAwait(false))
            {
                if (!StatusCode.IsGood(page.StatusCode))
                {
                    throw new ServiceResultException(page.StatusCode);
                }
                for (int i = 0; i < page.References.Count; i++)
                {
                    ReferenceDescription row = page.References[i];
                    if (row.ReferenceTypeId != referenceType ||
                        row.NodeClass != NodeClass.Object ||
                        row.IsForward != (direction == BrowseDirection.Forward) ||
                        !matches(row))
                    {
                        continue;
                    }
                    if (result is not null)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadBrowseNameDuplicated, "The qualified owner edge is ambiguous.");
                    }
                    result = row;
                }
            }
            return result;
        }

        private static ReferenceDescription Required(ReferenceDescription? row)
        {
            return row ??
                throw new ServiceResultException(
                    StatusCodes.BadNoMatch, "The required qualified registry owner edge was not found.");
        }

        private static bool HasName(ReferenceDescription row, ushort ns, string? name)
        {
            return row.BrowseName.NamespaceIndex == ns &&
                !string.IsNullOrEmpty(row.BrowseName.Name) &&
                (name is null || string.Equals(row.BrowseName.Name, name, StringComparison.Ordinal));
        }

        private static ushort NamespaceIndex(ISession session, string uri)
        {
            int index = session.NamespaceUris.GetIndex(uri);
            return index is > 0 and <= ushort.MaxValue ? (ushort)index : throw ServiceResultException.Create(
                StatusCodes.BadNodeIdUnknown, "The server does not expose namespace '{0}'.", uri);
        }

        private static NodeId Local(ISession session, ExpandedNodeId expanded)
        {
            NodeId id = expanded.ServerIndex == 0 ? ExpandedNodeId.ToNodeId(expanded, session.NamespaceUris) : default;
            return !id.IsNull && id.NamespaceIndex < session.NamespaceUris.Count
                ? id
                : throw new ServiceResultException(
                    StatusCodes.BadNodeIdUnknown, "A registry entry does not resolve to a local NodeId.");
        }

        private static void RequireType(ISession session, ReferenceDescription row, ExpandedNodeId expected)
        {
            if (!HasType(session, row, expected))
            {
                throw new ServiceResultException(
                    StatusCodes.BadTypeMismatch, "A qualified registry entry has the wrong TypeDefinition.");
            }
        }

        private static bool HasType(ISession session, ReferenceDescription row, ExpandedNodeId expected)
        {
            NodeId type = Local(session, row.TypeDefinition);
            NodeId expectedType = Local(session, expected);
            return type == expectedType || session.TypeTree.IsTypeOf(type, expectedType);
        }

        private static ExpandedNodeId FileType(WoTDocumentKindEnum kind)
        {
            return kind == WoTDocumentKindEnum.ThingModel
                ? ObjectTypeIds.ThingModelFileType : ObjectTypeIds.ThingDescriptionFileType;
        }

        private static readonly WoTDocumentKindEnum[] s_kinds =
            [WoTDocumentKindEnum.ThingDescription, WoTDocumentKindEnum.ThingModel];
    }
}
