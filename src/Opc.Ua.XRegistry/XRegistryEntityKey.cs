// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.XRegistry
{
    /// <summary>
    /// The structural role of an xRegistry entity, not its OPC UA TypeDefinition or federation identity.
    /// </summary>
    public enum XRegistryEntityRole
    {
        /// <summary>
        /// A Registry root.
        /// </summary>
        Registry,

        /// <summary>
        /// A Group within a Group collection.
        /// </summary>
        Group,

        /// <summary>
        /// A logical Resource with a payload.
        /// </summary>
        LogicalResource,

        /// <summary>
        /// An exact Version of a Resource with a payload.
        /// </summary>
        ExactVersion,

        /// <summary>
        /// A logical Resource without a payload, not the ResourceMeta view of a payload Resource.
        /// </summary>
        MetadataResource,

        /// <summary>
        /// An exact Version of a Resource without a payload, whether or not it has its own Object.
        /// </summary>
        MetadataVersion
    }

    /// <summary>
    /// Exact, collection-scoped identity within a configured Registry. The key does not store a
    /// NodeId, domain subtype, SourceIdentity, current default, or access decision.
    /// </summary>
    public sealed record XRegistryEntityKey
    {
        private XRegistryEntityKey(
            XRegistryEntityRole role,
            string identifier,
            XRegistryCollectionKey? collection = null,
            XRegistryEntityKey? resource = null)
        {
            Role = role;
            Identifier = identifier;
            OwningCollection = collection;
            m_resource = resource;
        }

        /// <summary>
        /// Gets the role of this entity.
        /// </summary>
        public XRegistryEntityRole Role { get; }

        /// <summary>
        /// Gets the exact entity identifier; for a root this is the host's stable Registry scope key,
        /// not the xRegistry <c>RegistryId</c> property.
        /// </summary>
        public string Identifier { get; }

        /// <summary>
        /// Gets the collection directly organizing a Group or logical Resource, or null for a
        /// Registry or exact Version. An exact Version belongs to its parent Resource.
        /// </summary>
        public XRegistryCollectionKey? OwningCollection { get; }

        /// <summary>
        /// Gets the direct owning entity, excluding intervening collection and Versions folders.
        /// </summary>
        public XRegistryEntityKey? Parent => m_resource ?? OwningCollection?.Owner;

        /// <summary>
        /// Gets the enclosing Registry identity.
        /// </summary>
        public XRegistryEntityKey Registry => Parent?.Registry ?? this;

        /// <summary>
        /// Gets the exact Registry-relative Xid. A payload Resource's ResourceMeta view appends
        /// <c>/meta</c> to this path; that view is not a separate entity key.
        /// </summary>
        public string Xid => Role switch
        {
            XRegistryEntityRole.Registry => "/",
            XRegistryEntityRole.Group => $"/{OwningCollection!.Name}/{Identifier}",
            XRegistryEntityRole.LogicalResource or XRegistryEntityRole.MetadataResource
                => $"{Parent!.Xid}/{OwningCollection!.Name}/{Identifier}",
            XRegistryEntityRole.ExactVersion or XRegistryEntityRole.MetadataVersion
                => $"{m_resource!.Xid}/versions/{Identifier}",
            _ => throw new InvalidOperationException("Unknown xRegistry entity role.")
        };

        /// <summary>
        /// Creates a root key from a host-supplied, stable discriminator unique in the store's scope.
        /// Do not derive it from session indexes, display names, or a provider locator.
        /// </summary>
        public static XRegistryEntityKey CreateRegistry(string registryScope)
        {
            if (string.IsNullOrWhiteSpace(registryScope))
            {
                throw new ArgumentException("A stable Registry scope key is required.", nameof(registryScope));
            }
            return new(XRegistryEntityRole.Registry, registryScope);
        }

        /// <summary>
        /// Creates a Group key in a Group collection from its assigned identifier.
        /// </summary>
        public static XRegistryEntityKey CreateGroup(XRegistryCollectionKey collection, string groupId)
        {
            if (collection is null || collection.Owner.Role != XRegistryEntityRole.Registry)
            {
                throw new ArgumentException("A Group must belong to a Group collection.", nameof(collection));
            }
            return new(XRegistryEntityRole.Group, RequireIdentifier(groupId, nameof(groupId)), collection);
        }

        /// <summary>
        /// Creates a logical payload Resource key in a Resource collection from its assigned identifier.
        /// </summary>
        public static XRegistryEntityKey CreateResource(XRegistryCollectionKey collection, string resourceId)
        {
            return CreateLogicalResource(XRegistryEntityRole.LogicalResource, collection, resourceId);
        }

        /// <summary>
        /// Creates a logical metadata-only Resource key in a Resource collection from its assigned identifier.
        /// </summary>
        public static XRegistryEntityKey CreateMetadataResource(XRegistryCollectionKey collection, string resourceId)
        {
            return CreateLogicalResource(XRegistryEntityRole.MetadataResource, collection, resourceId);
        }

        /// <summary>
        /// Creates an exact Version key. This never selects a default and does not assert retention or materialization.
        /// </summary>
        public static XRegistryEntityKey CreateVersion(XRegistryEntityKey resource, string versionId)
        {
            return new(
                GetVersionRole(resource),
                RequireIdentifier(versionId, nameof(versionId)),
                resource: resource);
        }

        /// <summary>
        /// Tests an entity BrowseName using the observing Session's namespace table and exact identifier.
        /// A root has no such identifier-based BrowseName contract. This does not prove ownership,
        /// model type, or metadata identifier Property agreement.
        /// </summary>
        public bool MatchesBrowseName(in QualifiedName browseName, NamespaceTable namespaceUris)
        {
            if (namespaceUris is null)
            {
                throw new ArgumentNullException(nameof(namespaceUris));
            }
            return Role != XRegistryEntityRole.Registry &&
                string.Equals(browseName.Name, Identifier, StringComparison.Ordinal) &&
                string.Equals(
                    namespaceUris.GetString(browseName.NamespaceIndex),
                    XRegistryWellKnown.XRegistryNamespaceUri,
                    StringComparison.Ordinal);
        }

        /// <summary>
        /// Formats the role and Registry-relative path for diagnostics.
        /// </summary>
        public override string ToString()
        {
            return $"{Role} {Xid}";
        }

        /// <summary>
        /// Returns the exact Version role corresponding to a logical Resource.
        /// </summary>
        internal static XRegistryEntityRole GetVersionRole(XRegistryEntityKey resource)
        {
            return resource?.Role switch
            {
                XRegistryEntityRole.LogicalResource => XRegistryEntityRole.ExactVersion,
                XRegistryEntityRole.MetadataResource => XRegistryEntityRole.MetadataVersion,
                _ => throw new ArgumentException(
                    "An exact Version requires a logical Resource owner.", nameof(resource))
            };
        }

        private static XRegistryEntityKey CreateLogicalResource(
            XRegistryEntityRole role,
            XRegistryCollectionKey collection,
            string resourceId)
        {
            if (collection is null || collection.Owner.Role != XRegistryEntityRole.Group)
            {
                throw new ArgumentException("A Resource must belong to a Resource collection.", nameof(collection));
            }
            return new(role, RequireIdentifier(resourceId, nameof(resourceId)), collection);
        }

        private static string RequireIdentifier(string identifier, string parameterName)
        {
            if (string.IsNullOrEmpty(identifier) ||
                identifier.Length > XRegistryIdentifier.MaxLength ||
                !IsIdentifierStart(identifier[0]))
            {
                throw new ArgumentException("An exact xRegistry identifier is required.", parameterName);
            }
            foreach (char character in identifier)
            {
                if (!IsIdentifierStart(character) && character is not ('-' or '.' or '~' or ':' or '@'))
                {
                    throw new ArgumentException("An exact xRegistry identifier is required.", parameterName);
                }
            }
            return identifier;
        }

        private static bool IsIdentifierStart(char character)
        {
            return character is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';
        }

        private readonly XRegistryEntityKey? m_resource;
    }

    /// <summary>
    /// Exact effective-Model collection key, scoped to its Registry or Group owner.
    /// The folder's BrowseName is not part of the key.
    /// </summary>
    public sealed record XRegistryCollectionKey
    {
        private XRegistryCollectionKey(XRegistryEntityKey owner, string name)
        {
            Owner = owner;
            Name = name;
        }

        /// <summary>
        /// Gets the Registry owner of a Group collection or the Group owner of a Resource collection.
        /// </summary>
        public XRegistryEntityKey Owner { get; }

        /// <summary>
        /// Gets the exact plural key exposed in the folder's CollectionName.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Creates the key of a Group collection below a Registry.
        /// </summary>
        public static XRegistryCollectionKey ForGroups(XRegistryEntityKey registry, string collectionName)
        {
            if (registry is null || registry.Role != XRegistryEntityRole.Registry)
            {
                throw new ArgumentException("A Group collection requires a Registry owner.", nameof(registry));
            }
            return new(registry, RequireCollectionName(collectionName));
        }

        /// <summary>
        /// Creates the key of a Resource collection below a Group.
        /// </summary>
        public static XRegistryCollectionKey ForResources(XRegistryEntityKey group, string collectionName)
        {
            if (group is null || group.Role != XRegistryEntityRole.Group)
            {
                throw new ArgumentException("A Resource collection requires a Group owner.", nameof(group));
            }
            return new(group, RequireCollectionName(collectionName));
        }

        private static string RequireCollectionName(string collectionName)
        {
            if (string.IsNullOrEmpty(collectionName) ||
                collectionName.Length > 57 ||
                collectionName[0] is >= '0' and <= '9')
            {
                throw new ArgumentException("An exact plural Model name is required.", nameof(collectionName));
            }
            foreach (char character in collectionName)
            {
                if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                {
                    throw new ArgumentException("An exact plural Model name is required.", nameof(collectionName));
                }
            }
            return collectionName;
        }
    }
}
