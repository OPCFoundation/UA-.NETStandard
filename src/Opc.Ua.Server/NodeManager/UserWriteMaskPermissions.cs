// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Applies the role permissions of a user to the UserWriteMask attribute.
    /// </summary>
    internal static class UserWriteMaskPermissions
    {
        /// <summary>
        /// The bits of the UserWriteMask controlled by the WriteHistorizing,
        /// WriteRolePermissions and Write permissions; the WriteAttribute permission
        /// controls all other bits.
        /// </summary>
        private const uint kNonWriteAttributeMaskBits =
            (uint)(AttributeWriteMask.Historizing |
                AttributeWriteMask.RolePermissions |
                AttributeWriteMask.ValueForVariableType);

        /// <summary>
        /// Clears the bits of a UserWriteMask the role permissions of the user do not
        /// allow to write: the write permissions affect the UserWriteMask (Part 3 8.55),
        /// so the advertised mask is consistent with the permission check of the Write.
        /// </summary>
        /// <param name="userWriteMask">The mask of the node.</param>
        /// <param name="validatePermission">Checks one permission of the user on the node.</param>
        public static async ValueTask<uint> RestrictAsync(
            uint userWriteMask,
            Func<PermissionType, ValueTask<ServiceResult>> validatePermission)
        {
            userWriteMask = await RestrictBitsAsync(
                ~kNonWriteAttributeMaskBits, PermissionType.WriteAttribute).ConfigureAwait(false);
            userWriteMask = await RestrictBitsAsync(
                (uint)AttributeWriteMask.Historizing, PermissionType.WriteHistorizing).ConfigureAwait(false);
            userWriteMask = await RestrictBitsAsync(
                (uint)AttributeWriteMask.RolePermissions, PermissionType.WriteRolePermissions).ConfigureAwait(false);
            return await RestrictBitsAsync(
                (uint)AttributeWriteMask.ValueForVariableType, PermissionType.Write).ConfigureAwait(false);

            async ValueTask<uint> RestrictBitsAsync(uint bits, PermissionType permission)
            {
                if ((userWriteMask & bits) == 0 ||
                    ServiceResult.IsGood(await validatePermission(permission).ConfigureAwait(false)))
                {
                    return userWriteMask;
                }
                return userWriteMask & ~bits;
            }
        }
    }
}
