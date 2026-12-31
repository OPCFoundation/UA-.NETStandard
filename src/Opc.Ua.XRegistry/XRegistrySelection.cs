// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.XRegistry
{
    /// <summary>
    /// Resolves the model-selected collection for a base creation or get-or-create Method.
    /// </summary>
    public static class XRegistryCollectionSelection
    {
        /// <summary>
        /// Selects the single collection eligible for this operation, or returns Bad_InvalidArgument
        /// without a collection. For a Registry, every declared Group collection counts; for a Group,
        /// only Resource collections supporting the specific operation count. Use the effective Model,
        /// not the visible or populated subset. A zero-collection Registry omits its base Methods.
        /// </summary>
        public static StatusCode SelectImplicit(
            XRegistryEntityKey owner,
            ArrayOf<XRegistryCollectionKey> eligibleCollections,
            out XRegistryCollectionKey? collection)
        {
            if (owner is null)
            {
                throw new ArgumentNullException(nameof(owner));
            }
            collection = null;
            if (eligibleCollections.Count != 1 ||
                eligibleCollections[0] is not { } single ||
                single.Owner != owner)
            {
                return StatusCodes.BadInvalidArgument;
            }
            collection = single;
            return StatusCodes.Good;
        }
    }

    /// <summary>
    /// A request for the usable default of a logical Resource or for one exact Version.
    /// This is selection intent, not a committed entity or a creation request.
    /// </summary>
    public sealed class XRegistryVersionSelection
    {
        private XRegistryVersionSelection(XRegistryEntityKey target, bool selectsDefault)
        {
            Target = target;
            SelectsDefault = selectsDefault;
        }

        /// <summary>
        /// Gets the logical Resource for a default request or the exact key for an exact request.
        /// </summary>
        public XRegistryEntityKey Target { get; }

        /// <summary>
        /// Gets whether the request selects the Resource's usable default rather than a specific Version.
        /// </summary>
        public bool SelectsDefault { get; }

        /// <summary>
        /// Requests the usable default of a logical Resource, including the empty VersionId case
        /// of GetOrCreateResource on an existing Resource.
        /// </summary>
        public static XRegistryVersionSelection ForDefault(XRegistryEntityKey resource)
        {
            _ = XRegistryEntityKey.GetVersionRole(resource);
            return new(resource, selectsDefault: true);
        }

        /// <summary>
        /// Requests one exact Version. An empty VersionId is not an exact selector.
        /// </summary>
        public static XRegistryVersionSelection ForExact(XRegistryEntityKey resource, string versionId)
        {
            return new(XRegistryEntityKey.CreateVersion(resource, versionId), selectsDefault: false);
        }

        /// <summary>
        /// Checks a candidate from the same committed revision: the retained exact match or the
        /// designated, retained and domain-usable default. Returns Bad_NotFound with no Version
        /// if unavailable or mismatched, without fallback. Authorization and any decision to
        /// allocate a Version for a creation operation belong to the caller.
        /// </summary>
        public StatusCode ResolveExisting(XRegistryEntityKey? candidate, out XRegistryEntityKey? version)
        {
            version = null;
            if (candidate is null ||
                (SelectsDefault
                    ? candidate.Parent != Target || candidate.Role != XRegistryEntityKey.GetVersionRole(Target)
                    : candidate != Target))
            {
                return StatusCodes.BadNotFound;
            }
            version = candidate;
            return StatusCodes.Good;
        }
    }

    /// <summary>
    /// The effective Model's Resource placement for one collection. TypeDefinitions are supplied
    /// by the domain and are not part of entity equality. This does not prove live type ancestry.
    /// </summary>
    public sealed class XRegistryResourcePlacement
    {
        private XRegistryResourcePlacement(
            XRegistryCollectionKey collection,
            XRegistryEntityRole logicalRole,
            ExpandedNodeId logicalType,
            ExpandedNodeId versionsType,
            ExpandedNodeId exactVersionType)
        {
            if (collection is null || collection.Owner.Role != XRegistryEntityRole.Group)
            {
                throw new ArgumentException("Resource placement requires a Resource collection.", nameof(collection));
            }
            Collection = collection;
            LogicalRole = logicalRole;
            LogicalType = logicalType;
            VersionsType = versionsType;
            ExactVersionType = exactVersionType;
        }

        /// <summary>
        /// Gets the owning Resource collection.
        /// </summary>
        public XRegistryCollectionKey Collection { get; }

        /// <summary>
        /// Gets the logical role admitted by the collection's effective Model.
        /// </summary>
        public XRegistryEntityRole LogicalRole { get; }

        /// <summary>
        /// Gets the TypeDefinition to use for the logical Resource.
        /// </summary>
        public ExpandedNodeId LogicalType { get; }

        /// <summary>
        /// Gets the TypeDefinition for a Versions folder, or a null NodeId if the shape has none.
        /// Actual folder presence is a projection decision (for example for aliases).
        /// </summary>
        public ExpandedNodeId VersionsType { get; }

        /// <summary>
        /// Gets the TypeDefinition for a materialized exact Version, or a null NodeId if the shape
        /// has no separate exact Version Object.
        /// </summary>
        public ExpandedNodeId ExactVersionType { get; }

        /// <summary>
        /// Declares payload placement. The logical Resource and exact Versions use the same
        /// concrete ResourceType subtype, with a separately declared concrete Versions folder subtype.
        /// </summary>
        public static XRegistryResourcePlacement ForPayload(
            XRegistryCollectionKey collection,
            ExpandedNodeId resourceType,
            ExpandedNodeId versionsType)
        {
            ExpandedNodeId type = RequirePortableType(resourceType, nameof(resourceType));
            return new(
                collection,
                XRegistryEntityRole.LogicalResource,
                type,
                RequirePortableType(versionsType, nameof(versionsType)),
                type);
        }

        /// <summary>
        /// Declares a metadata-only placement without a Versions folder or separate Version Objects.
        /// This does not prohibit selecting a retained metadata Version by its Xid.
        /// </summary>
        public static XRegistryResourcePlacement ForMetadata(
            XRegistryCollectionKey collection,
            ExpandedNodeId resourceType)
        {
            return new(
                collection,
                XRegistryEntityRole.MetadataResource,
                RequirePortableType(resourceType, nameof(resourceType)),
                ExpandedNodeId.Null,
                ExpandedNodeId.Null);
        }

        /// <summary>
        /// Declares a VersionedMetadataResourceType placement with a MetadataVersionsType folder
        /// and a MetadataVersionType or subtype for retained exact Versions.
        /// </summary>
        public static XRegistryResourcePlacement ForVersionedMetadata(
            XRegistryCollectionKey collection,
            ExpandedNodeId resourceType,
            ExpandedNodeId versionsType,
            ExpandedNodeId versionType)
        {
            return new(
                collection,
                XRegistryEntityRole.MetadataResource,
                RequirePortableType(resourceType, nameof(resourceType)),
                RequirePortableType(versionsType, nameof(versionsType)),
                RequirePortableType(versionType, nameof(versionType)));
        }

        /// <summary>
        /// Creates the logical key for this placement's collection and model role.
        /// </summary>
        public XRegistryEntityKey CreateResource(string resourceId)
        {
            return LogicalRole == XRegistryEntityRole.LogicalResource
                ? XRegistryEntityKey.CreateResource(Collection, resourceId)
                : XRegistryEntityKey.CreateMetadataResource(Collection, resourceId);
        }

        /// <summary>
        /// Gets the model-selected TypeDefinition for a logical or exact key in this placement;
        /// returns a null NodeId for a metadata Version with no separate Object. Rejects keys
        /// from another collection or with the wrong role.
        /// </summary>
        public ExpandedNodeId GetTypeDefinition(XRegistryEntityKey entity)
        {
            if (entity?.Role == LogicalRole && entity.OwningCollection == Collection)
            {
                return LogicalType;
            }
            if (entity?.Parent is { } parent &&
                parent.Role == LogicalRole &&
                parent.OwningCollection == Collection &&
                entity.Role == XRegistryEntityKey.GetVersionRole(parent))
            {
                return ExactVersionType;
            }
            throw new ArgumentException("The entity does not belong to this Resource placement.", nameof(entity));
        }

        private static ExpandedNodeId RequirePortableType(ExpandedNodeId type, string parameterName)
        {
            if (type.IsNull ||
                type.ServerIndex != 0 ||
                type.NamespaceIndex != 0 ||
                string.IsNullOrEmpty(type.NamespaceUri))
            {
                throw new ArgumentException("A namespace URI-qualified TypeDefinition is required.", parameterName);
            }
            return XRegistryNodeIdCopy.Own(type);
        }
    }
}
