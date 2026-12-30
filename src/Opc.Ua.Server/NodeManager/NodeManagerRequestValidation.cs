// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Stateless request validation shared by service dispatch and node managers: monitoring
    /// parameters, history permissions, access restrictions and role permissions.
    /// <see cref="MasterNodeManager"/> keeps its internal static members as forwarders.
    /// </summary>
    internal static class NodeManagerRequestValidation
    {
        /// <summary>
        /// Determine the required history access permission depending on the HistoryUpdateDetails
        /// </summary>
        /// <param name="historyUpdateDetails">The HistoryUpdateDetails passed in</param>
        /// <returns>The corresponding history access permission</returns>
        internal static PermissionType DetermineHistoryAccessPermission(
            HistoryUpdateDetails historyUpdateDetails)
        {
            Type detailsType = historyUpdateDetails.GetType();

            if (detailsType == typeof(UpdateDataDetails))
            {
                var updateDataDetails = (UpdateDataDetails)historyUpdateDetails;
                return GetHistoryPermissionType(updateDataDetails.PerformInsertReplace);
            }
            else if (detailsType == typeof(UpdateStructureDataDetails))
            {
                var updateStructureDataDetails = (UpdateStructureDataDetails)historyUpdateDetails;
                return GetHistoryPermissionType(updateStructureDataDetails.PerformInsertReplace);
            }
            else if (detailsType == typeof(UpdateEventDetails))
            {
                var updateEventDetails = (UpdateEventDetails)historyUpdateDetails;
                return GetHistoryPermissionType(updateEventDetails.PerformInsertReplace);
            }
            else if (detailsType == typeof(DeleteRawModifiedDetails) ||
                detailsType == typeof(DeleteAtTimeDetails) ||
                detailsType == typeof(DeleteEventDetails))
            {
                return PermissionType.DeleteHistory;
            }

            return PermissionType.ModifyHistory;
        }

        /// <summary>
        ///  Determine the History PermissionType depending on PerformUpdateType
        /// </summary>
        /// <returns>The corresponding PermissionType</returns>
        internal static PermissionType GetHistoryPermissionType(PerformUpdateType updateType)
        {
            switch (updateType)
            {
                case PerformUpdateType.Insert:
                    return PermissionType.InsertHistory;
                case PerformUpdateType.Update:
                    return PermissionType.InsertHistory | PermissionType.ModifyHistory;
                case PerformUpdateType.Replace:
                    return PermissionType.ModifyHistory;
                case PerformUpdateType.Remove:
                    return PermissionType.DeleteHistory;
                default:
                    // the client sent an undefined value; the history dispatch rejects it with
                    // Bad_InvalidArgument (Part 11 §6.9.2.1).
                    return PermissionType.ModifyHistory;
            }
        }

        /// <summary>
        /// Validates a monitoring attributes parameter.
        /// </summary>
        internal static ServiceResult? ValidateMonitoringAttributes(MonitoringParameters attributes)
        {
            // check for null structure.
            if (attributes == null)
            {
                return new ServiceResult(StatusCodes.BadStructureMissing);
            }

            // If a filter was specified, it needs to be a known filter structure.
            if (!attributes.Filter.IsNull &&
                !attributes.Filter.TryGetValue(out MonitoringFilter? _))
            {
                return new ServiceResult(StatusCodes.BadMonitoredItemFilterInvalid);
            }

            // passed basic validation.
            return null;
        }

        /// <summary>
        /// Validates a monitoring filter.
        /// </summary>
        internal static ServiceResult? ValidateMonitoringFilter(ExtensionObject filter)
        {
            // check that no filter is specified for non-value attributes.
            if (!filter.IsNull)
            {
                // validate data change filter.
                if (filter.TryGetValue(out DataChangeFilter? datachangeFilter))
                {
                    ServiceResult error = datachangeFilter.Validate();

                    if (ServiceResult.IsBad(error))
                    {
                        return error;
                    }
                }
            }

            // passed basic validation.
            return null;
        }

        /// <summary>
        /// Validates a monitored item modify request parameter.
        /// </summary>
        internal static ServiceResult? ValidateMonitoredItemModifyRequest(
            MonitoredItemModifyRequest item)
        {
            // check for null structure.
            if (item == null)
            {
                return new ServiceResult(StatusCodes.BadStructureMissing);
            }

            // check for null structure.
            MonitoringParameters attributes = item.RequestedParameters;

            ServiceResult? error = ValidateMonitoringAttributes(attributes);

            if (ServiceResult.IsBad(error))
            {
                return error;
            }

            // validate monitoring filter.
            error = ValidateMonitoringFilter(attributes.Filter);

            if (ServiceResult.IsBad(error))
            {
                return error;
            }

            // passed basic validation.
            return null;
        }

        /// <summary>
        /// The permissions that are granted on type hierarchy nodes
        /// (<see cref="NodeMetadata.IsPartOfTypeHierarchy"/>) regardless of
        /// their RolePermissions and AccessRestrictions: browsing a type, reading
        /// its attributes (including the Value of InstanceDeclarations) and reading
        /// its RolePermissions. This keeps the type system discoverable by generic
        /// clients even though the InstanceDeclarations carry the permissions of the
        /// instances they describe. Every other permission (Part 3 §8.55), for
        /// example ReceiveEvents on an EventType, Call on a Method declared on a
        /// type, or Write/AddReference/DeleteNode, is enforced on type nodes as on
        /// any other node.
        /// </summary>
        internal const PermissionType TypeHierarchyVisibilityPermissions =
            PermissionType.Browse |
            PermissionType.ReadRolePermissions |
            PermissionType.Read;

        /// <summary>
        /// Returns true if the requested permission is satisfied by the type
        /// hierarchy visibility exemption.
        /// </summary>
        private static bool IsTypeHierarchyVisibilityRequest(
            in PermissionMetadata nodeMetadata,
            PermissionType requestedPermission)
        {
            return nodeMetadata.IsPartOfTypeHierarchy &&
                (requestedPermission & ~TypeHierarchyVisibilityPermissions) == 0;
        }

        /// <summary>
        /// Validate the AccessRestrictions attribute
        /// </summary>
        /// <param name="context">The Operation Context</param>
        /// <param name="nodeMetadata">Metadata</param>
        /// <returns>Good if the AccessRestrictions passes the validation</returns>
        /// <remarks>
        /// The type hierarchy exemption is applied as for a visibility (Browse/Read)
        /// request. Use the overload taking the requested permission to enforce the
        /// restrictions on type nodes for any other operation.
        /// </remarks>
        internal static ServiceResult ValidateAccessRestrictions(
            OperationContext context,
            NodeMetadata nodeMetadata)
        {
            return ValidateAccessRestrictions(context, nodeMetadata, PermissionType.None);
        }

        /// <summary>
        /// Validate the AccessRestrictions attribute for the requested permission.
        /// </summary>
        /// <param name="context">The Operation Context</param>
        /// <param name="nodeMetadata">Metadata</param>
        /// <param name="requestedPermission">The permission the operation requires.</param>
        /// <returns>Good if the AccessRestrictions passes the validation</returns>
        internal static ServiceResult ValidateAccessRestrictions(
            OperationContext context,
            NodeMetadata nodeMetadata,
            PermissionType requestedPermission)
        {
            return ValidateAccessRestrictions(
                context,
                PermissionMetadata.From(nodeMetadata),
                requestedPermission);
        }

        /// <summary>
        /// Validate the AccessRestrictions attribute for the requested permission.
        /// </summary>
        internal static ServiceResult ValidateAccessRestrictions(
            OperationContext context,
            in PermissionMetadata nodeMetadata,
            PermissionType requestedPermission)
        {
            ServiceResult serviceResult = StatusCodes.Good;

            // Type hierarchy nodes (ObjectType/VariableType and their children)
            // stay browsable and readable regardless of AccessRestrictions; any
            // other operation on them is restricted like on any other node.
            if (IsTypeHierarchyVisibilityRequest(nodeMetadata, requestedPermission))
            {
                return serviceResult;
            }

            AccessRestrictionType restrictions = AccessRestrictionType.None;

            if (nodeMetadata.AccessRestrictions != AccessRestrictionType.None)
            {
                restrictions = nodeMetadata.AccessRestrictions;
            }
            else if (nodeMetadata.DefaultAccessRestrictions != AccessRestrictionType.None)
            {
                restrictions = nodeMetadata.DefaultAccessRestrictions;
            }
            if (restrictions != AccessRestrictionType.None)
            {
                bool encryptionRequired =
                    (restrictions & AccessRestrictionType.EncryptionRequired) ==
                    AccessRestrictionType.EncryptionRequired;
                bool signingRequired =
                    (restrictions & AccessRestrictionType.SigningRequired) ==
                    AccessRestrictionType.SigningRequired;
                bool sessionRequired =
                    (restrictions & AccessRestrictionType.SessionRequired) ==
                    AccessRestrictionType.SessionRequired;
                bool applyRestrictionsToBrowse =
                    (restrictions & AccessRestrictionType.ApplyRestrictionsToBrowse) ==
                    AccessRestrictionType.ApplyRestrictionsToBrowse;

                bool browseOperation =
                    context?.RequestType
                        is RequestType.Browse
                            or RequestType.BrowseNext
                            or RequestType.TranslateBrowsePathsToNodeIds;

                // Notifications have no incoming request channel. Only the subscriber's
                // session endpoint can supply their transport security, never the reporter.
                EndpointDescription? endpointDescription =
                    context?.ChannelContext?.EndpointDescription ??
                    MonitoredReadAuthorization.GetEndpoint(context?.Session);

                if ((
                        encryptionRequired &&
                        !MonitoredReadAuthorization.IsConfidential(endpointDescription) &&
                        ((applyRestrictionsToBrowse && browseOperation) || !browseOperation)
                    ) ||
                    (
                        signingRequired &&
                        endpointDescription?.SecurityMode != MessageSecurityMode.Sign &&
                        !MonitoredReadAuthorization.IsConfidential(endpointDescription) &&
                        ((applyRestrictionsToBrowse && browseOperation) || !browseOperation)
                    ) ||
                    (sessionRequired && context?.Session == null))
                {
                    serviceResult = ServiceResult.Create(
                        StatusCodes.BadSecurityModeInsufficient,
                        "Access restricted to nodeId {0} due to insufficient security mode.",
                        nodeMetadata.NodeId);
                }
            }

            return serviceResult;
        }

        /// <summary>
        /// Validates the role permissions without the role permissions the server applies to
        /// namespaces that configure none (<see cref="StandardServer.NamespaceDefaultRolePermissions"/>),
        /// which only the server's own permission checks can supply.
        /// </summary>
        /// <remarks>
        /// <c>null</c> metadata imposes no restriction and returns Good. Callers that
        /// must fail closed check for missing metadata themselves.
        /// </remarks>
        internal static ServiceResult ValidateRolePermissions(
            OperationContext context,
            NodeMetadata? nodeMetadata,
            PermissionType requestedPermission,
            ILogger? logger = null)
        {
            return ValidateRolePermissions(null, context, nodeMetadata, requestedPermission, logger);
        }

        /// <summary>
        /// Validates the role permissions of metadata a node manager supplied, applying the role
        /// permissions of <paramref name="server"/> for namespaces that configure none.
        /// </summary>
        internal static ServiceResult ValidateRolePermissions(
            IServerInternal? server,
            OperationContext context,
            NodeMetadata? nodeMetadata,
            PermissionType requestedPermission,
            ILogger? logger = null)
        {
            if (nodeMetadata == null)
            {
                // no permission is required hence the validation passes
                return StatusCodes.Good;
            }

            return ValidateRolePermissions(
                server,
                context,
                PermissionMetadata.From(nodeMetadata),
                requestedPermission,
                logger);
        }

        /// <summary>
        /// Validates the requested permission against the role permissions the server applies to
        /// nodes that have none, for the roles granted to the caller.
        /// </summary>
        private static ServiceResult ValidateServerDefault(
            OperationContext context,
            NodeId nodeId,
            ArrayOf<RolePermissionType> serverDefault,
            PermissionType requestedPermission,
            ILogger? logger,
            bool describeDenial)
        {
            ArrayOf<NodeId> grantedRoleIds = context?.UserIdentity?.GrantedRoleIds ?? default;
            if (grantedRoleIds.IsEmpty)
            {
                logger?.CurrentUserHasNoGrantedRole();
                return ServiceResult.Create(
                    StatusCodes.BadUserAccessDenied,
                    "Current user has no granted role.");
            }

            PermissionType actualPermissions = PermissionType.None;
            for (int ii = 0; ii < serverDefault.Count; ii++)
            {
                RolePermissionType rolePermission = serverDefault[ii];
                for (int jj = 0; jj < grantedRoleIds.Count; jj++)
                {
                    if (rolePermission.RoleId == grantedRoleIds[jj])
                    {
                        actualPermissions |= (PermissionType)rolePermission.Permissions;
                        if ((actualPermissions & requestedPermission) == requestedPermission)
                        {
                            return StatusCodes.Good;
                        }
                        break;
                    }
                }
            }

            logger?.RolePermissionsValidationFailedForNodeNodeId(
                nodeId,
                requestedPermission,
                actualPermissions);

            if (!describeDenial)
            {
                return s_accessDenied;
            }

            return ServiceResult.Create(
                StatusCodes.BadUserAccessDenied,
                "The requested permission {0} is not granted for node id {1}.",
                requestedPermission,
                nodeId);
        }

        /// <summary>
        /// The role permissions <paramref name="server"/> applies to a node without role
        /// permissions in a namespace without default role permissions; empty when it applies none.
        /// </summary>
        internal static ArrayOf<RolePermissionType> GetNamespaceDefaultRolePermissions(IServerInternal? server)
        {
            return server is IServerNamespaceDefaultPermissionsProvider provider
                ? provider.NamespaceDefaultRolePermissions
                : default;
        }

        /// <summary>
        /// Validates the role permissions
        /// </summary>
        internal static ServiceResult ValidateRolePermissions(
            IServerInternal? server,
            OperationContext context,
            in PermissionMetadata nodeMetadata,
            PermissionType requestedPermission,
            ILogger? logger = null,
            bool describeDenial = true)
        {
            if (requestedPermission == PermissionType.None)
            {
                // no permission is required hence the validation passes
                return StatusCodes.Good;
            }

            // Type hierarchy nodes (ObjectType/VariableType and their children)
            // stay browsable and readable regardless of RolePermissions. All other
            // permissions are enforced (Part 3 §8.55), e.g. ReceiveEvents on the
            // EventType of an event or Call on a Method declared on a type.
            if (IsTypeHierarchyVisibilityRequest(nodeMetadata, requestedPermission))
            {
                return StatusCodes.Good;
            }

            // get the intersection of user role permissions and role permissions
            ArrayOf<RolePermissionType> userRolePermissions = default;
            if (!nodeMetadata.UserRolePermissions.IsEmpty)
            {
                userRolePermissions = nodeMetadata.UserRolePermissions;
            }
            else if (!nodeMetadata.DefaultUserRolePermissions.IsEmpty)
            {
                userRolePermissions = nodeMetadata.DefaultUserRolePermissions;
            }

            ArrayOf<RolePermissionType> rolePermissions;
            if (!nodeMetadata.RolePermissions.IsEmpty)
            {
                rolePermissions = nodeMetadata.RolePermissions;
            }
            else
            {
                rolePermissions = nodeMetadata.DefaultRolePermissions;
            }

            if (userRolePermissions.IsEmpty && rolePermissions.IsEmpty)
            {
                // neither the node nor its namespace restricts the node: the role permissions the
                // server applies to such nodes decide. Namespace 0 carries its permissions on the
                // nodes and never takes them. A node or namespace that grants roles anything,
                // including through user role permissions only, is evaluated as configured.
                ArrayOf<RolePermissionType> serverDefault = nodeMetadata.NodeId.NamespaceIndex != 0
                    ? GetNamespaceDefaultRolePermissions(server)
                    : default;
                if (serverDefault.IsEmpty)
                {
                    // there is no restriction from role permissions
                    return StatusCodes.Good;
                }

                // this is the check of every node a server without configured permissions
                // serves: the few entries are compared directly, without the lookups below.
                return ValidateServerDefault(
                    context, nodeMetadata.NodeId, serverDefault, requestedPermission, logger, describeDenial);
            }

            // the lists can be live entries of a node: an identity of the application may change them
            // when it is asked for its roles, so both are taken before that.
            IUserIdentity? identity = context?.UserIdentity;
            Dictionary<NodeId, PermissionType>? roleLookup = null;
            Dictionary<NodeId, PermissionType>? userRoleLookup = null;
            bool storedRoles = HasStoredRoles(identity);
            if (!storedRoles)
            {
                roleLookup = GroupByRole(rolePermissions);
                userRoleLookup = GroupByRole(userRolePermissions);
            }

            ArrayOf<NodeId> currentRoleIds = identity?.GrantedRoleIds ?? default;
            if (currentRoleIds.IsEmpty)
            {
                logger?.CurrentUserHasNoGrantedRole();
                return ServiceResult.Create(
                    StatusCodes.BadUserAccessDenied,
                    "Current user has no granted role.");
            }

            // the usual few entries or roles are compared directly; otherwise every role would scan
            // long lists again.
            if (storedRoles && currentRoleIds.Count > kMaxScanningRoles)
            {
                roleLookup = rolePermissions.Count > kMaxScannedEntries ? GroupByRole(rolePermissions) : null;
                userRoleLookup = userRolePermissions.Count > kMaxScannedEntries
                    ? GroupByRole(userRolePermissions) : null;
            }

            PermissionType userActualPermissions = PermissionType.None;

            for (int ii = 0; ii < currentRoleIds.Count; ii++)
            {
                userActualPermissions |= GetRolePermissions(
                    currentRoleIds[ii],
                    rolePermissions,
                    roleLookup,
                    userRolePermissions,
                    userRoleLookup,
                    nodeMetadata.GrantsSecurityAdminBrowseAndCall);
                if ((userActualPermissions & requestedPermission) == requestedPermission)
                {
                    return StatusCodes.Good;
                }
            }

            logger?.RolePermissionsValidationFailedForNodeNodeId(
                nodeMetadata.NodeId,
                requestedPermission,
                userActualPermissions);

            if (!describeDenial)
            {
                return s_accessDenied;
            }

            return ServiceResult.Create(
                StatusCodes.BadUserAccessDenied,
                "The requested permission {0} is not granted for node id {1}.",
                requestedPermission,
                nodeMetadata.NodeId);
        }

        /// <summary>
        /// The permissions a role has on a node: all its entries in the role permissions combined,
        /// limited to those of its entries in the user role permissions. A list without entries does
        /// not apply; a role that a list with entries does not name has no permissions.
        /// </summary>
        /// <param name="roleId">The role.</param>
        /// <param name="rolePermissions">The role permissions.</param>
        /// <param name="roleLookup">The role permissions grouped by role, or null to scan them.</param>
        /// <param name="userRolePermissions">The user role permissions.</param>
        /// <param name="userRoleLookup">The user role permissions grouped by role, or null to scan
        /// them.</param>
        /// <param name="grantSecurityAdmin">Whether non-empty role permissions also grant
        /// <see cref="PermissionMetadata.SecurityAdminGrant"/> to SecurityAdmin.</param>
        private static PermissionType GetRolePermissions(
            NodeId roleId,
            ArrayOf<RolePermissionType> rolePermissions,
            Dictionary<NodeId, PermissionType>? roleLookup,
            ArrayOf<RolePermissionType> userRolePermissions,
            Dictionary<NodeId, PermissionType>? userRoleLookup,
            bool grantSecurityAdmin)
        {
            PermissionType permissions = Combine(roleId, rolePermissions, roleLookup);
            if (grantSecurityAdmin &&
                !rolePermissions.IsEmpty &&
                roleId == ObjectIds.WellKnownRole_SecurityAdmin)
            {
                permissions |= PermissionMetadata.SecurityAdminGrant;
            }

            PermissionType userPermissions = Combine(roleId, userRolePermissions, userRoleLookup);
            if (rolePermissions.IsEmpty)
            {
                return userPermissions;
            }
            return userRolePermissions.IsEmpty ? permissions : permissions & userPermissions;

            static PermissionType Combine(
                NodeId roleId,
                ArrayOf<RolePermissionType> entries,
                Dictionary<NodeId, PermissionType>? lookup)
            {
                if (lookup != null)
                {
                    return lookup.TryGetValue(roleId, out PermissionType grouped) ? grouped : PermissionType.None;
                }

                PermissionType combined = PermissionType.None;
                foreach (RolePermissionType entry in entries.Span)
                {
                    if (entry.RoleId == roleId)
                    {
                        combined |= (PermissionType)entry.Permissions;
                    }
                }
                return combined;
            }
        }

        /// <summary>
        /// Whether the roles of an identity are stored values. An identity type of the application can
        /// run any code when it is asked for them.
        /// </summary>
        internal static bool HasStoredRoles(IUserIdentity? identity)
        {
            Type? type = identity?.GetType();
            return type == null ||
                type == typeof(RoleBasedIdentity) ||
                type == typeof(SystemConfigurationIdentity) ||
                type == typeof(UserIdentity);
        }

        /// <summary>
        /// The role permissions that both lists grant. A role that one of them does not name has none.
        /// </summary>
        internal static ArrayOf<RolePermissionType> IntersectRolePermissions(
            ArrayOf<RolePermissionType> first,
            ArrayOf<RolePermissionType> second)
        {
            if (first.Span == second.Span)
            {
                return first;
            }
            Dictionary<NodeId, PermissionType> lookup = GroupByRole(second);
            return first.ConvertAll(entry => new RolePermissionType
            {
                RoleId = entry.RoleId,
                Permissions = lookup.TryGetValue(entry.RoleId, out PermissionType permissions)
                    ? entry.Permissions & (uint)permissions
                    : (uint)PermissionType.None
            });
        }

        /// <summary>
        /// Combines the entries of each role.
        /// </summary>
        private static Dictionary<NodeId, PermissionType> GroupByRole(ArrayOf<RolePermissionType> entries)
        {
            var lookup = new Dictionary<NodeId, PermissionType>(entries.Count);
            foreach (RolePermissionType entry in entries.Span)
            {
                lookup.TryGetValue(entry.RoleId, out PermissionType permissions);
                lookup[entry.RoleId] = permissions | (PermissionType)entry.Permissions;
            }
            return lookup;
        }

        /// <summary>
        /// Limits the permissions a provider reports for a user to the roles the user has, and to what
        /// <c>ValidateRolePermissions</c> grants them.
        /// </summary>
        /// <param name="server">The server, whose defaults apply to a node without any permissions.</param>
        /// <param name="identity">The user, or null when the operation has none and so no roles.</param>
        /// <param name="metadata">The metadata the user gets, with the defaults of the namespace.</param>
        /// <param name="reported">The permissions to limit.</param>
        internal static ArrayOf<RolePermissionType> LimitUserRolePermissions(
            IServerInternal? server,
            IUserIdentity? identity,
            NodeMetadata metadata,
            ArrayOf<RolePermissionType> reported)
        {
            ArrayOf<NodeId> roleIds = identity?.GrantedRoleIds ?? default;
            reported = reported.Filter(entry => roleIds.Contains(entry.RoleId));
            ArrayOf<RolePermissionType> rolePermissions = metadata.RolePermissions.IsEmpty
                ? metadata.DefaultRolePermissions
                : metadata.RolePermissions;
            ArrayOf<RolePermissionType> userRolePermissions = metadata.UserRolePermissions.IsEmpty
                ? metadata.DefaultUserRolePermissions
                : metadata.UserRolePermissions;
            bool grantSecurityAdmin = PermissionMetadata.From(metadata).GrantsSecurityAdminBrowseAndCall;
            if (rolePermissions.IsEmpty && userRolePermissions.IsEmpty)
            {
                rolePermissions = metadata.NodeId.NamespaceIndex != 0
                    ? GetNamespaceDefaultRolePermissions(server)
                    : default;
                grantSecurityAdmin = false;
                if (rolePermissions.IsEmpty)
                {
                    return reported;
                }
            }
            Dictionary<NodeId, PermissionType> roles = GroupByRole(rolePermissions);
            Dictionary<NodeId, PermissionType> userRoles = GroupByRole(userRolePermissions);
            return reported.ConvertAll(entry => new RolePermissionType
            {
                RoleId = entry.RoleId,
                Permissions = entry.Permissions & (uint)GetRolePermissions(
                    entry.RoleId, rolePermissions, roles, userRolePermissions, userRoles, grantSecurityAdmin)
            });
        }

        /// <summary>
        /// The most roles of a user that each scan a permission list of any length.
        /// </summary>
        private const int kMaxScanningRoles = 8;

        /// <summary>
        /// The most entries of a permission list that any number of roles scan.
        /// </summary>
        private const int kMaxScannedEntries = 16;

        /// <summary>
        /// The denial for callers that only use the status code: a Browse leaves the reference out.
        /// </summary>
        private static readonly ServiceResult s_accessDenied = new(StatusCodes.BadUserAccessDenied);
    }
}
