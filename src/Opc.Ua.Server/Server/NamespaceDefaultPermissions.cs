// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The default permissions of a namespace, read from its NamespaceMetadata by
    /// <see cref="NamespaceDefaultPermissionReader"/>.
    /// </summary>
    internal readonly struct NamespaceDefaultPermissions
    {
        /// <summary>
        /// Creates a good result of the current generation; a non-default value counts as present.
        /// </summary>
        public NamespaceDefaultPermissions(
            ushort namespaceIndex,
            AccessRestrictionType defaultAccessRestrictions,
            ArrayOf<RolePermissionType> defaultRolePermissions,
            ArrayOf<RolePermissionType> defaultUserRolePermissions)
            : this(
                namespaceIndex,
                defaultAccessRestrictions,
                defaultRolePermissions,
                defaultUserRolePermissions,
                NamespaceDefaultPermissionReader.Generation)
        {
        }

        /// <summary>
        /// Creates a good result of the given generation; a non-default value counts as present.
        /// </summary>
        public NamespaceDefaultPermissions(
            ushort namespaceIndex,
            AccessRestrictionType defaultAccessRestrictions,
            ArrayOf<RolePermissionType> defaultRolePermissions,
            ArrayOf<RolePermissionType> defaultUserRolePermissions,
            long generation)
            : this(
                namespaceIndex,
                defaultAccessRestrictions,
                defaultRolePermissions,
                defaultUserRolePermissions,
                generation,
                StatusCodes.Good,
                defaultAccessRestrictions != AccessRestrictionType.None,
                !defaultRolePermissions.IsNull,
                !defaultUserRolePermissions.IsNull)
        {
        }

        /// <summary>
        /// Creates a result with explicit status and presence.
        /// </summary>
        public NamespaceDefaultPermissions(
            ushort namespaceIndex,
            AccessRestrictionType defaultAccessRestrictions,
            ArrayOf<RolePermissionType> defaultRolePermissions,
            ArrayOf<RolePermissionType> defaultUserRolePermissions,
            long generation,
            StatusCode status,
            bool hasDefaultAccessRestrictions,
            bool hasDefaultRolePermissions,
            bool hasDefaultUserRolePermissions)
        {
            NamespaceIndex = namespaceIndex;
            DefaultAccessRestrictions = defaultAccessRestrictions;
            DefaultRolePermissions = defaultRolePermissions;
            DefaultUserRolePermissions = defaultUserRolePermissions;
            Generation = generation;
            Status = status;
            HasDefaultAccessRestrictions = hasDefaultAccessRestrictions;
            HasDefaultRolePermissions = hasDefaultRolePermissions;
            HasDefaultUserRolePermissions = hasDefaultUserRolePermissions;
        }

        /// <summary>
        /// Returns the same defaults for the generation they were found unchanged in.
        /// </summary>
        public NamespaceDefaultPermissions WithGeneration(long generation)
        {
            return new NamespaceDefaultPermissions(
                NamespaceIndex,
                DefaultAccessRestrictions,
                DefaultRolePermissions,
                DefaultUserRolePermissions,
                generation,
                Status,
                HasDefaultAccessRestrictions,
                HasDefaultRolePermissions,
                HasDefaultUserRolePermissions);
        }

        /// <summary>
        /// The namespace index.
        /// </summary>
        public ushort NamespaceIndex { get; }

        /// <summary>
        /// The decoded DefaultAccessRestrictions, None when absent or failed.
        /// </summary>
        public AccessRestrictionType DefaultAccessRestrictions { get; }

        /// <summary>
        /// The DefaultRolePermissions, default when absent or failed.
        /// </summary>
        public ArrayOf<RolePermissionType> DefaultRolePermissions { get; }

        /// <summary>
        /// The DefaultUserRolePermissions, default when absent or failed.
        /// </summary>
        public ArrayOf<RolePermissionType> DefaultUserRolePermissions { get; }

        /// <summary>
        /// The namespace default generation the values were read in.
        /// </summary>
        public long Generation { get; }

        /// <summary>
        /// Good, or the Bad code of a failed read/decode. A Bad status must deny the operation.
        /// </summary>
        public StatusCode Status { get; }

        /// <summary>
        /// Whether DefaultAccessRestrictions is configured (an explicit zero counts as configured).
        /// </summary>
        public bool HasDefaultAccessRestrictions { get; }

        /// <summary>
        /// Whether DefaultRolePermissions is configured (an explicit empty array counts as configured).
        /// </summary>
        public bool HasDefaultRolePermissions { get; }

        /// <summary>
        /// Whether DefaultUserRolePermissions is configured (an explicit empty array counts as configured).
        /// </summary>
        public bool HasDefaultUserRolePermissions { get; }
    }
}
