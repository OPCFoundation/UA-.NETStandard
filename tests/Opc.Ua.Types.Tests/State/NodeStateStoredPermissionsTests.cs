// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.State
{
    /// <summary>
    /// Tests the shortcuts a Browse takes on a node: the stored permissions are only offered when an
    /// attribute read returns the same, and browsing keeps no state of an earlier browse.
    /// </summary>
    [TestFixture]
    [Category("NodeState")]
    [Parallelizable]
    public sealed class NodeStateStoredPermissionsTests
    {
        [Test]
        public void StoredPermissionsAreTheLiveValuesOfTheNode()
        {
            var node = new BaseObjectState(null);
            Assert.That(node.TryGetStoredPermissions(out AccessRestrictionType? restrictions, out _, out _), Is.True);
            Assert.That(restrictions, Is.Null);

            node.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
            node.RolePermissions = Roles(1);
            node.UserRolePermissions = Roles(2);

            Assert.That(node.TryGetStoredPermissions(
                out restrictions,
                out ArrayOf<RolePermissionType> roles,
                out ArrayOf<RolePermissionType> userRoles), Is.True);
            Assert.That(restrictions, Is.EqualTo(AccessRestrictionType.EncryptionRequired));
            Assert.That(roles[0], Is.SameAs(node.RolePermissions[0]));
            Assert.That(userRoles[0], Is.SameAs(node.UserRolePermissions[0]));
        }

        [Test]
        public void StoredPermissionsAreNotOfferedWhenACallbackSuppliesThem()
        {
            Assert.That(IsOffered(new BaseObjectState(null)), Is.True);
            Assert.That(IsOffered(new BaseObjectState(null)
            {
                OnReadRolePermissions = static (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> _) =>
                    ServiceResult.Good
            }), Is.False);
            Assert.That(IsOffered(new BaseObjectState(null)
            {
                OnReadUserRolePermissions = static (ISystemContext _, NodeState _, ref ArrayOf<RolePermissionType> _) =>
                    ServiceResult.Good
            }), Is.False);
            Assert.That(IsOffered(new BaseObjectState(null)
            {
                OnReadAccessRestrictions = static (ISystemContext _, NodeState _, ref AccessRestrictionType? _) =>
                    ServiceResult.Good
            }), Is.False);
        }

        [Test]
        public void StoredPermissionsAreNotOfferedWhenTheTypeOverridesTheRead()
        {
            var node = new OverridingObjectState();
            Assert.That(node.HasDefaultAttributeReads, Is.False);
            Assert.That(IsOffered(node), Is.False);
            Assert.That(new BaseDataVariableState(null).HasDefaultAttributeReads, Is.True);
            Assert.That(new MethodState(null).HasDefaultAttributeReads, Is.True);
        }

        [Test]
        public void StoredPermissionsWithoutARoleEntryAreNotOffered()
        {
            Assert.That(IsOffered(new BaseObjectState(null) { RolePermissions = [null!] }), Is.False);
            Assert.That(IsOffered(new BaseObjectState(null) { UserRolePermissions = [null!] }), Is.False);
        }

        [Test]
        public void ABrowseReturnsOnlyItsOwnChildren()
        {
            var context = new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = new NamespaceTable(),
                TypeTable = new TypeTable(new NamespaceTable())
            };
            BaseObjectState large = CreateParent(1000, 300);
            BaseObjectState small = CreateParent(2000, 3);
            BaseObjectState empty = CreateParent(3000, 0);

            for (int ii = 0; ii < 2; ii++)
            {
                Assert.That(Browse(large), Is.EqualTo(Ids(1001, 300)));
                Assert.That(Browse(small), Is.EqualTo(Ids(2001, 3)));
                Assert.That(Browse(empty), Is.Empty);
            }

            // each thread has its own list.
            Parallel.For(0, 200, ii => Assert.That(
                Browse(ii % 2 == 0 ? small : large), Has.Count.EqualTo(ii % 2 == 0 ? 3 : 300)));

            List<NodeId> Browse(NodeState node)
            {
                var ids = new List<NodeId>();
                using INodeBrowser browser = node.CreateBrowser(
                    context, null, default, true, BrowseDirection.Forward, default, null, false);
                for (IReference? reference = browser.Next(); reference != null; reference = browser.Next())
                {
                    if (reference.ReferenceTypeId == ReferenceTypeIds.HasComponent)
                    {
                        ids.Add((NodeId)reference.TargetId);
                    }
                }
                return ids;
            }

            static IEnumerable<NodeId> Ids(int first, int count)
            {
                return Enumerable.Range(first, count).Select(id => new NodeId((uint)id));
            }

            static BaseObjectState CreateParent(uint id, uint count)
            {
                var parent = new BaseObjectState(null)
                {
                    NodeId = new NodeId(id),
                    BrowseName = new QualifiedName("Parent")
                };
                for (uint ii = 1; ii <= count; ii++)
                {
                    parent.AddChild(new BaseObjectState(parent)
                    {
                        NodeId = new NodeId(id + ii),
                        BrowseName = new QualifiedName("Child" + ii),
                        ReferenceTypeId = ReferenceTypeIds.HasComponent
                    });
                }
                return parent;
            }
        }

        private static bool IsOffered(NodeState node)
        {
            return node.TryGetStoredPermissions(out _, out _, out _);
        }

        private static ArrayOf<RolePermissionType> Roles(uint id)
        {
            return [new RolePermissionType { RoleId = new NodeId(id), Permissions = 1 }];
        }

        private sealed class OverridingObjectState : BaseObjectState
        {
            public OverridingObjectState()
                : base(null)
            {
            }

            protected override ServiceResult ReadNonValueAttribute(
                ISystemContext context, uint attributeId, ref Variant value)
            {
                return attributeId == Attributes.RolePermissions
                    ? new ServiceResult(StatusCodes.BadUserAccessDenied)
                    : base.ReadNonValueAttribute(context, attributeId, ref value);
            }
        }
    }
}
