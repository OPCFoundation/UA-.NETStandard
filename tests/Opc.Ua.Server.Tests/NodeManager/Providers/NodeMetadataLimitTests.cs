// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The metadata a user gets for a node, limited to what the node itself allows.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeMetadataLimitTests
    {
        [Test]
        public void RoleHasOnlyThePermissionsBothGrant()
        {
            NodeMetadata user = Create();
            user.RolePermissions =
            [
                Grant(s_operator, PermissionType.Browse | PermissionType.Read),
                Grant(s_observer, PermissionType.Read)
            ];
            NodeMetadata node = Create();
            node.RolePermissions =
            [
                Grant(s_operator, PermissionType.Read),
                Grant(s_operator, PermissionType.Write),
                Grant(s_engineer, PermissionType.Read)
            ];
            // what the node tells about a user does not count.
            node.UserRolePermissions = [Grant(s_operator, PermissionType.None)];

            NodeMetadata limited = user.LimitedTo(node, default);

            Assert.That(Permissions(limited, s_operator), Is.EqualTo(PermissionType.Read));
            Assert.That(Permissions(limited, s_observer), Is.EqualTo(PermissionType.None));
            Assert.That(Permissions(limited, s_engineer), Is.EqualTo(PermissionType.None));
            Assert.That(limited.UserRolePermissions.IsEmpty, Is.True);
            Assert.That(Permissions(user, s_operator), Is.EqualTo(PermissionType.Browse | PermissionType.Read));
        }

        [Test]
        public void DefaultsOfTheNamespaceCountForTheOneWithoutPermissions([Values] bool isUser)
        {
            ArrayOf<RolePermissionType> defaults = [Grant(s_operator, PermissionType.Browse | PermissionType.Read)];
            ArrayOf<RolePermissionType> own = [Grant(s_operator, PermissionType.Read | PermissionType.Write)];
            NodeMetadata user = Create();
            NodeMetadata node = Create();
            user.DefaultRolePermissions = node.DefaultRolePermissions = defaults;
            (isUser ? user : node).RolePermissions = own;

            NodeMetadata limited = user.LimitedTo(node, default);

            Assert.That(Permissions(limited, s_operator), Is.EqualTo(PermissionType.Read));
        }

        [Test]
        public void DefaultOfTheServerCountsForAUserWithoutPermissions([Values] bool hasDefault)
        {
            NodeMetadata node = Create();
            node.RolePermissions = [Grant(s_operator, PermissionType.Read | PermissionType.Write)];

            NodeMetadata limited = Create().LimitedTo(
                node, hasDefault ? [Grant(s_operator, PermissionType.Browse | PermissionType.Read)] : default);

            Assert.That(Permissions(limited, s_operator), Is.EqualTo(
                hasDefault ? PermissionType.Read : PermissionType.Read | PermissionType.Write));
        }

        [Test]
        public void PermissionsOfAUserStayWithThoseOfTheNode([Values] bool isDefault)
        {
            ArrayOf<RolePermissionType> ofUser = [Grant(s_operator, PermissionType.Read)];
            NodeMetadata user = Create();
            if (isDefault)
            {
                user.DefaultUserRolePermissions = ofUser;
            }
            else
            {
                user.UserRolePermissions = ofUser;
            }
            NodeMetadata node = Create();
            node.RolePermissions = [Grant(s_operator, PermissionType.Write)];

            NodeMetadata limited = user.LimitedTo(node, [Grant(s_operator, PermissionType.Browse)]);

            Assert.That(Permissions(limited, s_operator), Is.EqualTo(PermissionType.Write));
            Assert.That(
                isDefault ? limited.DefaultUserRolePermissions : limited.UserRolePermissions, Is.EqualTo(ofUser));
        }

        [Test]
        public void NodeWithoutPermissionsDoesNotLimitTheRoles()
        {
            NodeMetadata user = Create();
            user.RolePermissions = [Grant(s_operator, PermissionType.Read)];

            NodeMetadata limited = user.LimitedTo(Create(), [Grant(s_operator, PermissionType.Browse)]);

            Assert.That(Permissions(limited, s_operator), Is.EqualTo(PermissionType.Read));
        }

        [Test]
        public void RestrictionsOfBothApply()
        {
            NodeMetadata user = Create();
            user.AccessRestrictions = AccessRestrictionType.SessionRequired;
            user.DefaultAccessRestrictions = AccessRestrictionType.ApplyRestrictionsToBrowse;
            NodeMetadata node = Create();
            node.DefaultAccessRestrictions = AccessRestrictionType.SigningRequired;

            NodeMetadata limited = user.LimitedTo(node, default);

            Assert.That(limited.AccessRestrictions, Is.EqualTo(
                AccessRestrictionType.SessionRequired | AccessRestrictionType.SigningRequired));
            Assert.That(limited.DefaultAccessRestrictions, Is.EqualTo(AccessRestrictionType.None));
            Assert.That(user.AccessRestrictions, Is.EqualTo(AccessRestrictionType.SessionRequired));
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void NodeIsExemptOnlyWhenBothPlaceItInTheTypeHierarchy(bool ofUser, bool ofNode)
        {
            NodeMetadata user = Create();
            user.IsPartOfTypeHierarchy = ofUser;
            NodeMetadata node = Create();
            node.IsPartOfTypeHierarchy = ofNode;

            Assert.That(user.LimitedTo(node, default).IsPartOfTypeHierarchy, Is.EqualTo(ofUser && ofNode));
        }

        private static NodeMetadata Create()
        {
            return new NodeMetadata(null, new NodeId("Node", 2));
        }

        private static RolePermissionType Grant(NodeId roleId, PermissionType permissions)
        {
            return new RolePermissionType { RoleId = roleId, Permissions = (uint)permissions };
        }

        private static PermissionType Permissions(NodeMetadata metadata, NodeId roleId)
        {
            return metadata.RolePermissions
                .ToList()
                .Where(entry => entry.RoleId == roleId)
                .Aggregate(PermissionType.None, (all, entry) => all | (PermissionType)entry.Permissions);
        }

        private static readonly NodeId s_operator = ObjectIds.WellKnownRole_Operator;
        private static readonly NodeId s_observer = ObjectIds.WellKnownRole_Observer;
        private static readonly NodeId s_engineer = ObjectIds.WellKnownRole_Engineer;
    }
}
