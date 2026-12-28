// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua
{
    /// <summary>
    /// Reads the permission attributes for permission checks.
    /// </summary>
    public abstract partial class NodeState
    {
        /// <summary>
        /// Returns the stored AccessRestrictions, RolePermissions and UserRolePermissions when a read of
        /// these attributes would return exactly the stored values, without creating the
        /// <see cref="Variant"/> of an attribute read, which copies every role permission.
        /// </summary>
        /// <remarks>
        /// Returns <c>false</c> when anything could change or observe the values: a read callback of one of
        /// the attributes, attribute middleware or a derived class that overrides the attribute read. The
        /// caller then has to read the attributes. The values are the live ones of the node: they are only
        /// valid for an immediate check and must not be changed or kept.
        /// </remarks>
        /// <param name="accessRestrictions">The access restrictions, if the node has any.</param>
        /// <param name="rolePermissions">The role permissions.</param>
        /// <param name="userRolePermissions">The user role permissions.</param>
        internal bool TryGetStoredPermissions(
            out AccessRestrictionType? accessRestrictions,
            out ArrayOf<RolePermissionType> rolePermissions,
            out ArrayOf<RolePermissionType> userRolePermissions)
        {
            if (OnReadRolePermissions == null)
            {
                return TryGetStoredPermissionsIgnoringRoleCallback(
                    out accessRestrictions, out rolePermissions, out userRolePermissions);
            }

            accessRestrictions = null;
            rolePermissions = default;
            userRolePermissions = default;
            return false;
        }

        /// <summary>
        /// Same as <see cref="TryGetStoredPermissions"/> for a caller that applies the effect of the
        /// <see cref="OnReadRolePermissions"/> callback itself.
        /// </summary>
        internal bool TryGetStoredPermissionsIgnoringRoleCallback(
            out AccessRestrictionType? accessRestrictions,
            out ArrayOf<RolePermissionType> rolePermissions,
            out ArrayOf<RolePermissionType> userRolePermissions)
        {
            if (HasStoredPermissionReads(ignoreRoleCallback: true))
            {
                accessRestrictions = AccessRestrictions;
                rolePermissions = RolePermissions;
                userRolePermissions = UserRolePermissions;

                // a list with a null entry is not readable as an attribute value; leave the
                // outcome to the attribute read.
                if (!ContainsNull(rolePermissions) && !ContainsNull(userRolePermissions))
                {
                    return true;
                }
            }

            accessRestrictions = null;
            rolePermissions = default;
            userRolePermissions = default;
            return false;
        }

        /// <summary>
        /// Whether reads of the permission attributes currently return the stored values: no callback,
        /// middleware or derived class is involved. Runs no code of the application.
        /// </summary>
        /// <param name="ignoreRoleCallback">Whether the caller applies the effect of the
        /// <see cref="OnReadRolePermissions"/> callback itself.</param>
        internal bool HasStoredPermissionReads(bool ignoreRoleCallback)
        {
            return (ignoreRoleCallback || OnReadRolePermissions == null) &&
                OnReadUserRolePermissions == null &&
                OnReadAccessRestrictions == null &&
                HasDefaultAttributeReads;
        }

        /// <summary>
        /// Whether attribute reads of this node run no middleware and no override of a class outside of
        /// this assembly. The overrides in this assembly only add the attributes of their node class.
        /// </summary>
        internal bool HasDefaultAttributeReads =>
            Volatile.Read(ref m_middleware) == null &&
            (s_defaultAttributeReads.TryGetValue(GetType(), out StrongBox<bool>? cached)
                ? cached
                : CheckAttributeReads()).Value;

        private StrongBox<bool> CheckAttributeReads()
        {
            // the delegates bind to the overrides of the type.
            var result = new StrongBox<bool>(
                IsDeclaredHere(new ReadAttributesMethod(ReadAttributes).Method) &&
                IsDeclaredHere(new ReadVariantMethod(ReadAttribute).Method) &&
                IsDeclaredHere(new ReadNonValueMethod(ReadNonValueAttribute).Method));
            return s_defaultAttributeReads.GetValue(GetType(), _ => result);

            static bool IsDeclaredHere(MethodInfo method)
            {
                return method.DeclaringType?.Assembly == typeof(NodeState).Assembly;
            }
        }

        private static bool ContainsNull(ArrayOf<RolePermissionType> permissions)
        {
            foreach (RolePermissionType permission in permissions.Span)
            {
                if (permission is null)
                {
                    return true;
                }
            }
            return false;
        }

        private delegate void ReadAttributesMethod(
            ISystemContext context, ref Variant[] values, uint[] attributeIds);

        private delegate ServiceResult ReadVariantMethod(
            ISystemContext context,
            uint attributeId,
            ref Variant value,
            ref DateTimeUtc sourceTimestamp,
            NumericRange indexRange,
            QualifiedName dataEncoding);

        private delegate ServiceResult ReadNonValueMethod(
            ISystemContext context, uint attributeId, ref Variant value);

        /// <summary>
        /// The result of <see cref="CheckAttributeReads"/> by node type; does not keep the type alive.
        /// </summary>
        private static readonly ConditionalWeakTable<Type, StrongBox<bool>> s_defaultAttributeReads = new();
    }
}
