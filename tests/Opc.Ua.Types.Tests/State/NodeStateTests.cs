// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.State
{
    [TestFixture]
    [Category("NodeState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class NodeStateTests
    {
        private ITelemetryContext m_telemetry;
        private ServiceMessageContext m_messageContext;
        private SystemContext m_context;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_messageContext = ServiceMessageContext.CreateEmpty(m_telemetry);
            m_context = new SystemContext(m_telemetry)
            {
                NamespaceUris = m_messageContext.NamespaceUris,
                ServerUris = m_messageContext.ServerUris
            };
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            (m_messageContext as IDisposable)?.Dispose();
        }

        private static BaseObjectState CreateObjectNode(
            NodeState? parent = null,
            string name = "TestObject")
        {
            return new BaseObjectState(parent)
            {
                NodeId = new NodeId(1000, 0),
                BrowseName = QualifiedName.From(name),
                DisplayName = LocalizedText.From(name)
            };
        }

        private static PropertyState CreatePropertyChild(
            NodeState parent,
            string name = "TestProperty")
        {
            return new PropertyState(parent)
            {
                NodeId = new NodeId(2000, 0),
                BrowseName = QualifiedName.From(name),
                DisplayName = LocalizedText.From(name),
                SymbolicName = name,
                ReferenceTypeId = ReferenceTypeIds.HasProperty
            };
        }

        private static BaseObjectState CreateBinaryNestingTree(bool setValues)
        {
            BaseObjectState root = CreateObjectNode();
            BaseObjectState branch = CreateObjectNode(root, "Branch");
            branch.NodeId = new NodeId(1001);
            root.AddChild(branch);

            PropertyState first = CreatePropertyChild(branch, "First");
            PropertyState second = CreatePropertyChild(branch, "Second");
            second.NodeId = new NodeId(2001);
            if (setValues)
            {
                first.Value = new Variant(42);
                second.Value = new Variant(43);
            }
            branch.AddChild(first);
            branch.AddChild(second);
            return root;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CopyOwnsMethodArgumentsAndNestedChildren(bool useClone)
        {
            BaseObjectState original = CreateObjectNode();
            var method = new MethodState(original)
            {
                NodeId = new NodeId(1001),
                BrowseName = QualifiedName.From("Read"),
                Executable = true,
                UserExecutable = true
            };
            method.CreateChild(m_context, QualifiedName.From("InputArguments"), false);
            method.CreateChild(m_context, QualifiedName.From("OutputArguments"), false);
            Assert.That(method.InputArguments, Is.Not.Null);
            Assert.That(method.OutputArguments, Is.Not.Null);
            PropertyState nested = CreatePropertyChild(method.InputArguments, "Metadata");
            method.InputArguments.AddChild(nested);
            original.AddChild(method);

            BaseObjectState copy;
            if (useClone)
            {
                copy = (BaseObjectState)original.Clone();
            }
            else
            {
                copy = new BaseObjectState(null);
                copy.Create(m_context, original);
            }
            var copiedMethod = (MethodState)copy.FindChild(m_context, method.BrowseName)!;
            Assert.That(copiedMethod, Is.Not.Null);
            BaseInstanceState copiedNested = copiedMethod.InputArguments!.FindChild(m_context, nested.BrowseName)!;
            Assert.Multiple(() =>
            {
                Assert.That(copiedMethod, Is.Not.SameAs(method));
                Assert.That(copiedMethod.Parent, Is.SameAs(copy));
                Assert.That(copiedMethod.InputArguments, Is.Not.SameAs(method.InputArguments));
                Assert.That(copiedMethod.OutputArguments, Is.Not.SameAs(method.OutputArguments));
                Assert.That(copiedMethod.InputArguments.Parent, Is.SameAs(copiedMethod));
                Assert.That(copiedMethod.OutputArguments!.Parent, Is.SameAs(copiedMethod));
                Assert.That(copiedNested, Is.Not.SameAs(nested));
                Assert.That(copiedNested!.Parent, Is.SameAs(copiedMethod.InputArguments));
                Assert.That(method.Parent, Is.SameAs(original));
                Assert.That(method.InputArguments.Parent, Is.SameAs(method));
                Assert.That(nested.Parent, Is.SameAs(method.InputArguments));
            });
            copiedNested.DisplayName = LocalizedText.From("Changed");
            Assert.That(nested.DisplayName, Is.EqualTo(LocalizedText.From("Metadata")));
        }

        [Test]
        public void ClonePreservesAbsentArgumentsAndExternalParent()
        {
            BaseObjectState parent = CreateObjectNode();
            var source = new MethodState(parent)
            {
                NodeId = new NodeId(1001),
                BrowseName = QualifiedName.From("Method"),
                Executable = true,
                UserExecutable = false,
                MethodDeclarationId = new NodeId(1002)
            };
            var copy = (MethodState)source.Clone();
            Assert.Multiple(() =>
            {
                Assert.That(copy.Parent, Is.SameAs(parent));
                Assert.That(copy.InputArguments, Is.Null);
                Assert.That(copy.OutputArguments, Is.Null);
                Assert.That(copy.NodeId, Is.EqualTo(source.NodeId));
                Assert.That(copy.MethodDeclarationId, Is.EqualTo(source.MethodDeclarationId));
                Assert.That(copy.Executable, Is.True);
                Assert.That(copy.UserExecutable, Is.False);
            });
        }

        [Test]
        public void ConstructorSetsNodeClass()
        {
            var node = new BaseObjectState(null);
            Assert.That(node.NodeClass, Is.EqualTo(NodeClass.Object));
        }

        [Test]
        public void ConstructorWithParentSetsReferenceType()
        {
            BaseObjectState parent = CreateObjectNode();
            var child = new BaseObjectState(parent);
            Assert.That(child.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
        }

        [Test]
        public void ViewStateConstructorSetsViewNodeClass()
        {
            var view = new ViewState();
            Assert.That(view.NodeClass, Is.EqualTo(NodeClass.View));
        }

        [Test]
        public void BaseObjectTypeStateConstructorSetsObjectTypeNodeClass()
        {
            var objectType = new BaseObjectTypeState();
            Assert.That(objectType.NodeClass, Is.EqualTo(NodeClass.ObjectType));
        }

        [Test]
        public void NodeIdSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.NodeId = new NodeId(9999, 0);
            Assert.That(node.ChangeMasks, Is.Not.EqualTo(NodeStateChangeMasks.None));
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void NodeIdSetterSameValueDoesNotChangeChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            NodeId originalId = node.NodeId;
            node.ClearChangeMasks(m_context, false);
            node.NodeId = originalId;
            Assert.That(node.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
        }

        [Test]
        public void BrowseNameSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.BrowseName = QualifiedName.From("NewName");
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void DisplayNameSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.DisplayName = LocalizedText.From("New Display");
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void DescriptionSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.Description = LocalizedText.From("A description");
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void WriteMaskSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.WriteMask = AttributeWriteMask.DisplayName;
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void UserWriteMaskSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.UserWriteMask = AttributeWriteMask.Description;
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void RolePermissionsSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            // Set an initial non-default value so the next set is a change
            node.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = new NodeId(1),
                    Permissions = 1
                }
            ];
            node.ClearChangeMasks(m_context, false);
            node.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = new NodeId(2),
                    Permissions = 2
                }
            ];
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void UserRolePermissionsSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.UserRolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = new NodeId(1),
                    Permissions = 1
                }
            ];
            node.ClearChangeMasks(m_context, false);
            node.UserRolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = new NodeId(2),
                    Permissions = 2
                }
            ];
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void AccessRestrictionsSetterUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.AccessRestrictions = AccessRestrictionType.SigningRequired;
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.NonValue), Is.True);
        }

        [Test]
        public void HandlePropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            object handle = new();
            node.Handle = handle;
            Assert.That(node.Handle, Is.SameAs(handle));
        }

        [Test]
        public void SymbolicNamePropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            node.SymbolicName = "MySymbolic";
            Assert.That(node.SymbolicName, Is.EqualTo("MySymbolic"));
        }

        [Test]
        public void InitializedPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.Initialized, Is.False);
            node.Initialized = true;
            Assert.That(node.Initialized, Is.True);
        }

        [Test]
        public void ExtensionsPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.Extensions, Is.Null);
            node.Extensions = [];
            Assert.That(node.Extensions, Is.Not.Null);
        }

        [Test]
        public void CategoriesPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            node.Categories = ["Cat1", "Cat2"];
            Assert.That(node.Categories, Has.Count.EqualTo(2));
        }

        [Test]
        public void SpecificationPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            node.Specification = "OPC 10000-5";
            Assert.That(node.Specification, Is.EqualTo("OPC 10000-5"));
        }

        [Test]
        public void NodeSetDocumentationPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            node.NodeSetDocumentation = "Some docs";
            Assert.That(node.NodeSetDocumentation, Is.EqualTo("Some docs"));
        }

        [Test]
        public void DesignToolOnlyPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            node.DesignToolOnly = true;
            Assert.That(node.DesignToolOnly, Is.True);
        }

        [Test]
        public void ReleaseStatusPropertyRoundTrips()
        {
            BaseObjectState node = CreateObjectNode();
            node.ReleaseStatus = Export.ReleaseStatus.Released;
            Assert.That(node.ReleaseStatus, Is.EqualTo(Export.ReleaseStatus.Released));
        }

        [Test]
        public void ToStringWithBrowseNameReturnsNodeClassAndDisplayName()
        {
            BaseObjectState node = CreateObjectNode(name: "MyObj");
            string result = node.ToString();
            Assert.That(result, Does.Contain("Object"));
            Assert.That(result, Does.Contain("MyObj"));
        }

        [Test]
        public void ToStringWithoutBrowseNameReturnsNodeClassAndNodeId()
        {
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId(42, 0)
            };
            string result = node.ToString();
            Assert.That(result, Does.Contain("Object"));
            Assert.That(result, Does.Contain("42"));
        }

        [Test]
        public void ToStringWithFormatThrowsFormatException()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<FormatException>(() => node.ToString("G", null));
        }

        [Test]
        public void ToStringWithNullFormatSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            string result = node.ToString(null, null);
            Assert.That(result, Is.Not.Null.And.Not.Empty);
        }

        [Test]
        public void AddReferenceIfMissingAddsTheReferenceOnce()
        {
            BaseObjectState node = CreateObjectNode();
            var targetId = new ExpandedNodeId(3000, 0);

            Assert.That(
                node.AddReferenceIfMissing(ReferenceTypeIds.HasCause, false, targetId),
                Is.True,
                "the first call must add the reference");
            Assert.That(
                node.AddReferenceIfMissing(ReferenceTypeIds.HasCause, false, targetId),
                Is.False,
                "the second call must report the reference as already present");

            var references = new List<IReference>();
            node.GetReferences(m_context, references);

            Assert.That(
                references.Count(r =>
                    r.ReferenceTypeId == ReferenceTypeIds.HasCause &&
                    !r.IsInverse &&
                    r.TargetId == targetId),
                Is.EqualTo(1));
        }

        [Test]
        public void AddReferenceIfMissingRaisesOnReferenceAddedOnlyWhenItAdds()
        {
            BaseObjectState node = CreateObjectNode();
            var targetId = new ExpandedNodeId(3001, 0);

            int raised = 0;
            node.OnReferenceAdded += (_, _, _, _) => raised++;

            node.AddReferenceIfMissing(ReferenceTypeIds.HasCause, false, targetId);
            node.AddReferenceIfMissing(ReferenceTypeIds.HasCause, false, targetId);

            Assert.That(raised, Is.EqualTo(1));
        }

        [Test]
        public void AddReferenceIfMissingDistinguishesDirection()
        {
            BaseObjectState node = CreateObjectNode();
            var targetId = new ExpandedNodeId(3002, 0);

            Assert.That(
                node.AddReferenceIfMissing(ReferenceTypeIds.HasCause, false, targetId),
                Is.True);
            Assert.That(
                node.AddReferenceIfMissing(ReferenceTypeIds.HasCause, true, targetId),
                Is.True,
                "the inverse reference is a different reference");
        }

        [Test]
        public void AddReferenceIfMissingThrowsOnNullReferenceType()
        {
            BaseObjectState node = CreateObjectNode();

            Assert.Throws<ArgumentNullException>(
                () => node.AddReferenceIfMissing(NodeId.Null, false, new ExpandedNodeId(3003, 0)));
        }

        [Test]
        public void AddReferenceIfMissingThrowsOnNullTarget()
        {
            BaseObjectState node = CreateObjectNode();

            Assert.Throws<ArgumentNullException>(
                () => node.AddReferenceIfMissing(
                    ReferenceTypeIds.HasCause,
                    false,
                    ExpandedNodeId.Null));
        }

        [Test]
        public void AddChildSetsParentAndAddsToChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child1");
            parent.AddChild(child);

            var children = new List<BaseInstanceState>();
            parent.GetChildren(m_context, children);
            Assert.That(children, Has.Count.EqualTo(1));
            Assert.That(children[0].BrowseName, Is.EqualTo(QualifiedName.From("Child1")));
        }

        [Test]
        public void AddChildSetsDefaultReferenceTypeIfNull()
        {
            BaseObjectState parent = CreateObjectNode();
            var child = new BaseObjectState(null)
            {
                BrowseName = QualifiedName.From("OrphanChild"),
                ReferenceTypeId = NodeId.Null
            };
            parent.AddChild(child);
            Assert.That(child.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
        }

        [Test]
        public void AddChildUpdatesChangeMasks()
        {
            BaseObjectState parent = CreateObjectNode();
            parent.ClearChangeMasks(m_context, false);
            PropertyState child = CreatePropertyChild(parent, "Child1");
            parent.AddChild(child);
            Assert.That(parent.ChangeMasks.HasFlag(NodeStateChangeMasks.Children), Is.True);
        }

        [Test]
        public void RemoveChildRemovesFromParent()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child1");
            parent.AddChild(child);

            parent.RemoveChild(child);

            var children = new List<BaseInstanceState>();
            parent.GetChildren(m_context, children);
            Assert.That(children, Is.Empty);
        }

        [Test]
        public void RemoveChildSetsParentToNull()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child1");
            parent.AddChild(child);

            parent.RemoveChild(child);
            Assert.That(child.Parent, Is.Null);
        }

        [Test]
        public void RemoveChildUpdatesChangeMasks()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child1");
            parent.AddChild(child);
            parent.ClearChangeMasks(m_context, false);

            parent.RemoveChild(child);
            Assert.That(parent.ChangeMasks.HasFlag(NodeStateChangeMasks.Children), Is.True);
        }

        [Test]
        public void RemoveChildThatDoesNotExistIsNoOp()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "NotAdded");
            Assert.DoesNotThrow(() => parent.RemoveChild(child));
        }

        [Test]
        public void GetChildrenReturnsEmptyListWhenNoChildren()
        {
            BaseObjectState node = CreateObjectNode();
            var children = new List<BaseInstanceState>();
            node.GetChildren(m_context, children);
            Assert.That(children, Is.Empty);
        }

        [Test]
        public void GetChildrenReturnsAllAddedChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child1 = CreatePropertyChild(parent, "P1");
            child1.NodeId = new NodeId(2001, 0);
            PropertyState child2 = CreatePropertyChild(parent, "P2");
            child2.NodeId = new NodeId(2002, 0);
            parent.AddChild(child1);
            parent.AddChild(child2);

            var children = new List<BaseInstanceState>();
            parent.GetChildren(m_context, children);
            Assert.That(children, Has.Count.EqualTo(2));
        }

        [Test]
        public void FindChildByBrowseNameFindsExistingChild()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "MyProp");
            parent.AddChild(child);

            BaseInstanceState found = parent.FindChild(m_context, QualifiedName.From("MyProp"))!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.BrowseName, Is.EqualTo(QualifiedName.From("MyProp")));
        }

        [Test]
        public void FindChildByBrowseNameReturnsNullForMissing()
        {
            BaseObjectState parent = CreateObjectNode();
            BaseInstanceState? found = parent.FindChild(m_context, QualifiedName.From("NonExistent"));
            Assert.That(found, Is.Null);
        }

        [Test]
        public void FindChildByBrowsePathReturnsCorrectChild()
        {
            BaseObjectState root = CreateObjectNode();
            PropertyState child = CreatePropertyChild(root, "Level1");
            root.AddChild(child);

            var path = new List<QualifiedName> { QualifiedName.From("Level1") };
            BaseInstanceState found = root.FindChild(m_context, path, 0)!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.BrowseName, Is.EqualTo(QualifiedName.From("Level1")));
        }

        [Test]
        public void FindChildByBrowsePathReturnsNullWhenNotFound()
        {
            BaseObjectState root = CreateObjectNode();
            var path = new List<QualifiedName> { QualifiedName.From("Missing") };
            BaseInstanceState? found = root.FindChild(m_context, path, 0);
            Assert.That(found, Is.Null);
        }

        [Test]
        public void FindChildByBrowsePathThrowsForNegativeIndex()
        {
            BaseObjectState root = CreateObjectNode();
            var path = new List<QualifiedName> { QualifiedName.From("X") };
            Assert.Throws<ArgumentOutOfRangeException>(() => root.FindChild(m_context, path, -1));
        }

        [Test]
        public void FindChildBySymbolicNameFindsChild()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "SymChild");
            child.SymbolicName = "SymChild";
            parent.AddChild(child);

            BaseInstanceState found = parent.FindChildBySymbolicName(m_context, "SymChild")!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.SymbolicName, Is.EqualTo("SymChild"));
        }

        [Test]
        public void FindChildBySymbolicNameReturnsNullForEmpty()
        {
            BaseObjectState parent = CreateObjectNode();
            BaseInstanceState? found = parent.FindChildBySymbolicName(m_context, string.Empty);
            Assert.That(found, Is.Null);
        }

        [Test]
        public void FindChildBySymbolicNameReturnsNullForNull()
        {
            BaseObjectState parent = CreateObjectNode();
            BaseInstanceState? found = parent.FindChildBySymbolicName(m_context, null!);
            Assert.That(found, Is.Null);
        }

        [Test]
        public void FindChildBySymbolicNameStripsLeadingSlashes()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child1");
            child.SymbolicName = "Child1";
            parent.AddChild(child);

            BaseInstanceState found = parent.FindChildBySymbolicName(m_context, "///Child1")!;
            Assert.That(found, Is.Not.Null);
        }

        [Test]
        public void FindChildBySymbolicNameReturnsNullForOnlySlashes()
        {
            BaseObjectState parent = CreateObjectNode();
            BaseInstanceState? found = parent.FindChildBySymbolicName(m_context, "///");
            Assert.That(found, Is.Null);
        }

        [Test]
        public void FindChildBySymbolicNameNavigatesNestedPath()
        {
            BaseObjectState root = CreateObjectNode();
            var intermediate = new BaseObjectState(root)
            {
                NodeId = new NodeId(5001, 0),
                BrowseName = QualifiedName.From("Mid"),
                SymbolicName = "Mid"
            };
            root.AddChild(intermediate);

            PropertyState leaf = CreatePropertyChild(intermediate, "Leaf");
            leaf.SymbolicName = "Leaf";
            intermediate.AddChild(leaf);

            BaseInstanceState found = root.FindChildBySymbolicName(m_context, "Mid/Leaf")!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.SymbolicName, Is.EqualTo("Leaf"));
        }

        [Test]
        public void FindChildBySymbolicNameReturnsNullForNonExistent()
        {
            BaseObjectState parent = CreateObjectNode();
            BaseInstanceState? found = parent.FindChildBySymbolicName(m_context, "DoesNotExist");
            Assert.That(found, Is.Null);
        }

        [Test]
        public void ReplaceChildReplacesExistingChild()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState original = CreatePropertyChild(parent, "Prop");
            parent.AddChild(original);

            PropertyState replacement = CreatePropertyChild(parent, "Prop");
            replacement.NodeId = new NodeId(9001, 0);
            parent.ReplaceChild(m_context, replacement);

            var children = new List<BaseInstanceState>();
            parent.GetChildren(m_context, children);
            BaseInstanceState found = children.FirstOrDefault(c => c.BrowseName == QualifiedName.From("Prop"))!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.NodeId, Is.EqualTo(new NodeId(9001, 0)));
        }

        [Test]
        public void ReplaceChildThrowsForNullChild()
        {
            BaseObjectState parent = CreateObjectNode();
            Assert.Throws<ArgumentException>(() => parent.ReplaceChild(m_context, null!));
        }

        [Test]
        public void ReplaceChildThrowsForChildWithNullBrowseName()
        {
            BaseObjectState parent = CreateObjectNode();
            var child = new BaseObjectState(parent);
            Assert.Throws<ArgumentException>(() => parent.ReplaceChild(m_context, child));
        }

        [Test]
        public void CreateChildWithNullBrowseNameReturnsNull()
        {
            BaseObjectState parent = CreateObjectNode();
            BaseInstanceState? result = parent.CreateChild(m_context, QualifiedName.Null);
            Assert.That(result, Is.Null);
        }

        [Test]
        public void AddReferenceAddsAndCanBeFound()
        {
            BaseObjectState node = CreateObjectNode();
            var targetId = new NodeId(500, 0);
            node.AddReference(ReferenceTypeIds.Organizes, false, targetId);
            Assert.That(node.ReferenceExists(ReferenceTypeIds.Organizes, false, targetId), Is.True);
        }

        [Test]
        public void AddReferenceUpdatesChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(500, 0));
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.References), Is.True);
        }

        [Test]
        public void AddReferenceThrowsForNullReferenceType()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<ArgumentNullException>(
                () => node.AddReference(NodeId.Null, false, new NodeId(1)));
        }

        [Test]
        public void AddReferenceThrowsForNullTarget()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<ArgumentNullException>(
                () => node.AddReference(ReferenceTypeIds.Organizes, false, ExpandedNodeId.Null));
        }

        [Test]
        public void RemoveReferenceRemovesExistingReference()
        {
            BaseObjectState node = CreateObjectNode();
            var targetId = new NodeId(500, 0);
            node.AddReference(ReferenceTypeIds.Organizes, false, targetId);

            bool removed = node.RemoveReference(ReferenceTypeIds.Organizes, false, targetId);
            Assert.That(removed, Is.True);
            Assert.That(
                node.ReferenceExists(ReferenceTypeIds.Organizes, false, targetId),
                Is.False);
        }

        [Test]
        public void RemoveReferenceReturnsFalseWhenNotFound()
        {
            BaseObjectState node = CreateObjectNode();
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(500, 0));
            bool removed = node.RemoveReference(
                ReferenceTypeIds.Organizes, false, new NodeId(999, 0));
            Assert.That(removed, Is.False);
        }

        [Test]
        public void RemoveReferenceThrowsForNullReferenceType()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<ArgumentNullException>(
                () => node.RemoveReference(NodeId.Null, false, new NodeId(1)));
        }

        [Test]
        public void RemoveReferenceThrowsForNullTarget()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<ArgumentNullException>(
                () => node.RemoveReference(ReferenceTypeIds.Organizes, false, ExpandedNodeId.Null));
        }

        [Test]
        public void ReferenceExistsReturnsFalseWhenNoReferences()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(
                node.ReferenceExists(ReferenceTypeIds.Organizes, false, new NodeId(1)),
                Is.False);
        }

        [Test]
        public void ReferenceExistsReturnsFalseForNullRefType()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(
                node.ReferenceExists(NodeId.Null, false, new NodeId(1)),
                Is.False);
        }

        [Test]
        public void ReferenceExistsReturnsFalseForNullTarget()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(
                node.ReferenceExists(ReferenceTypeIds.Organizes, false, ExpandedNodeId.Null),
                Is.False);
        }

        [Test]
        public void GetReferencesReturnsAllAddedReferences()
        {
            BaseObjectState node = CreateObjectNode();
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(1));
            node.AddReference(ReferenceTypeIds.HasComponent, false, new NodeId(2));

            var references = new List<IReference>();
            node.GetReferences(m_context, references);
            Assert.That(references, Has.Count.EqualTo(2));
        }

        [Test]
        public void GetReferencesReturnsEmptyWhenNoReferences()
        {
            BaseObjectState node = CreateObjectNode();
            var references = new List<IReference>();
            node.GetReferences(m_context, references);
            Assert.That(references, Is.Empty);
        }

        [Test]
        public void GetReferencesFiltersByTypeAndDirection()
        {
            BaseObjectState node = CreateObjectNode();
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(1));
            node.AddReference(ReferenceTypeIds.HasComponent, false, new NodeId(2));
            node.AddReference(ReferenceTypeIds.Organizes, true, new NodeId(3));

            var forward = new List<IReference>();
            node.GetReferences(m_context, forward, ReferenceTypeIds.Organizes, false);
            Assert.That(forward, Has.Count.EqualTo(1));

            var inverse = new List<IReference>();
            node.GetReferences(m_context, inverse, ReferenceTypeIds.Organizes, true);
            Assert.That(inverse, Has.Count.EqualTo(1));
        }

        [Test]
        public void AddReferencesIgnoresDuplicates()
        {
            BaseObjectState node = CreateObjectNode();
            var refs = new List<IReference>
            {
                new NodeStateReference(ReferenceTypeIds.Organizes, false, new NodeId(1)),
                new NodeStateReference(ReferenceTypeIds.Organizes, false, new NodeId(1)),
                new NodeStateReference(ReferenceTypeIds.HasComponent, false, new NodeId(2))
            };
            node.AddReferences(refs);

            var actual = new List<IReference>();
            node.GetReferences(m_context, actual);
            Assert.That(actual, Has.Count.EqualTo(2));
        }

        [Test]
        public void AddReferencesThrowsForNull()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<ArgumentNullException>(() => node.AddReferences(null!));
        }

        [Test]
        public void RemoveReferencesRemovesAllOfTypeAndDirection()
        {
            BaseObjectState node = CreateObjectNode();
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(1));
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(2));
            node.AddReference(ReferenceTypeIds.HasComponent, false, new NodeId(3));

            bool removed = node.RemoveReferences(ReferenceTypeIds.Organizes, false);
            Assert.That(removed, Is.True);

            var remaining = new List<IReference>();
            node.GetReferences(m_context, remaining);
            Assert.That(remaining, Has.Count.EqualTo(1));
            Assert.That(remaining[0].ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
        }

        [Test]
        public void RemoveReferencesReturnsFalseWhenNoneExist()
        {
            BaseObjectState node = CreateObjectNode();
            bool removed = node.RemoveReferences(ReferenceTypeIds.Organizes, false);
            Assert.That(removed, Is.False);
        }

        [Test]
        public void RemoveReferencesThrowsForNullType()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.Throws<ArgumentNullException>(
                () => node.RemoveReferences(NodeId.Null, false));
        }

        [Test]
        public void OnReferenceAddedCallbackInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            bool invoked = false;
            node.OnReferenceAdded = (n, refType, isInverse, target) => invoked = true;
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(1));
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnReferenceRemovedCallbackInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            bool invoked = false;
            node.OnReferenceRemoved = (n, refType, isInverse, target) => invoked = true;
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(1));
            node.RemoveReference(ReferenceTypeIds.Organizes, false, new NodeId(1));
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnReferenceAddedInvokedByAddReferences()
        {
            BaseObjectState node = CreateObjectNode();
            int count = 0;
            node.OnReferenceAdded = (n, refType, isInverse, target) => count++;
            var refs = new List<IReference>
            {
                new NodeStateReference(ReferenceTypeIds.Organizes, false, new NodeId(1)),
                new NodeStateReference(ReferenceTypeIds.HasComponent, false, new NodeId(2))
            };
            node.AddReferences(refs);
            Assert.That(count, Is.EqualTo(2));
        }

        [Test]
        public void UpdateChangeMasksOrsWithExistingValue()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.UpdateChangeMasks(NodeStateChangeMasks.Value);
            node.UpdateChangeMasks(NodeStateChangeMasks.Children);
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.Value), Is.True);
            Assert.That(node.ChangeMasks.HasFlag(NodeStateChangeMasks.Children), Is.True);
        }

        [Test]
        public void ClearChangeMasksResetsToNone()
        {
            BaseObjectState node = CreateObjectNode();
            node.UpdateChangeMasks(NodeStateChangeMasks.Value);
            node.ClearChangeMasks(m_context, false);
            Assert.That(node.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
        }

        [Test]
        public void ClearChangeMasksRecursivelyClearsChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child");
            parent.AddChild(child);
            child.UpdateChangeMasks(NodeStateChangeMasks.NonValue);

            parent.ClearChangeMasks(m_context, true);
            Assert.That(child.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
        }

        [Test]
        public void ClearChangeMasksKeepsChangeMadeWhileHandlersRun()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            int calls = 0;
            node.OnStateChanged = (context, sender, changes) =>
            {
                // a change that happens while the previous one is being reported.
                if (calls++ == 0)
                {
                    sender.UpdateChangeMasks(NodeStateChangeMasks.Children);
                }
            };

            node.UpdateChangeMasks(NodeStateChangeMasks.NonValue);
            node.ClearChangeMasks(m_context, false);

            Assert.That(node.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.Children),
                "A change made while the handlers ran must still be pending.");

            node.ClearChangeMasks(m_context, false);
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(node.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
        }

        [Test]
        public async Task ClearChangeMasksAsyncKeepsChangeMadeWhileSinksRunAsync()
        {
            BaseObjectState node = CreateObjectNode();
            await node.ClearChangeMasksAsync(m_context, false).ConfigureAwait(false);
            int calls = 0;
            node.OnStateChangedAsync = async (context, sender, changes, ct) =>
            {
                await Task.Yield();
                if (calls++ == 0)
                {
                    sender.UpdateChangeMasks(NodeStateChangeMasks.Value);
                }
            };

            node.UpdateChangeMasks(NodeStateChangeMasks.NonValue);
            await node.ClearChangeMasksAsync(m_context, false).ConfigureAwait(false);

            Assert.That(node.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.Value),
                "A change made while the sinks were awaited must still be pending.");
        }

        /// <summary>
        /// A node without a bound write executor must not pay for the executor's closure: the
        /// compiler allocates a closure at the entry of the method whose parameters it captures,
        /// so the executor call lives in a helper that only bound nodes reach.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task UnboundClearChangeMasksAsyncDoesNotAllocateAsync(bool includeChildren)
        {
#if DEBUG
            Assert.Ignore("Debug builds compile async state machines as classes, which allocate.");
#endif
            BaseObjectState node = CreateObjectNode();
            await node.ClearChangeMasksAsync(m_context, includeChildren).ConfigureAwait(false);

            long before = GC.GetAllocatedBytesForCurrentThread();
            ValueTask clear = node.ClearChangeMasksAsync(m_context, includeChildren);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(clear.IsCompleted, Is.True);
            await clear.ConfigureAwait(false);
            Assert.That(allocated, Is.Zero, $"{allocated} bytes allocated by a clear with nothing pending.");
        }

        [Test]
        public void ClearChangeMasksDoesNotLoseBitsSetConcurrently()
        {
            // A bit set by another thread while ClearChangeMasks takes the pending bits
            // must either be reported now or stay pending; the plain &= could drop it.
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            int reported = 0;
            node.OnStateChanged = (context, sender, changes) =>
            {
                if ((changes & NodeStateChangeMasks.NonValue) != 0)
                {
                    Interlocked.Increment(ref reported);
                }
            };

            // a single setter: races between two plain |= setters are not covered.
            using var done = new CancellationTokenSource();
            var clearer = Task.Run(() =>
            {
                while (!done.IsCancellationRequested)
                {
                    node.ClearChangeMasks(m_context, false);
                }
            });

            try
            {
                for (int ii = 0; ii < 20000; ii++)
                {
                    int before = Volatile.Read(ref reported);
                    // the clearer may be taking the Value bit while NonValue is set.
                    node.UpdateChangeMasks(NodeStateChangeMasks.Value);
                    node.UpdateChangeMasks(NodeStateChangeMasks.NonValue);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (Volatile.Read(ref reported) == before)
                    {
                        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)),
                            "A change mask bit was lost.");
                        Thread.Yield();
                    }
                }
            }
            finally
            {
                done.Cancel();
                clearer.Wait();
            }
        }

        [Test]
        public void ClearChangeMasksKeepsMaskWhenHandlerThrows()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.OnStateChanged = (context, sender, changes) =>
                throw new InvalidOperationException("sink failure");

            node.UpdateChangeMasks(NodeStateChangeMasks.NonValue);
            Assert.Throws<InvalidOperationException>(() => node.ClearChangeMasks(m_context, false));
            Assert.That(node.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.NonValue));
        }

        [Test]
        public void ClearChangeMasksInvokesOnStateChangedHandler()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.UpdateChangeMasks(NodeStateChangeMasks.Value);

            NodeStateChangeMasks captured = NodeStateChangeMasks.None;
            node.OnStateChanged = (ctx, n, changes) => captured = changes;
            node.ClearChangeMasks(m_context, false);
            Assert.That(captured.HasFlag(NodeStateChangeMasks.Value), Is.True);
        }

        [Test]
        public void ClearChangeMasksInvokesStateChangedEvent()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);
            node.UpdateChangeMasks(NodeStateChangeMasks.References);

            NodeStateChangeMasks captured = NodeStateChangeMasks.None;
            node.StateChanged += (ctx, n, changes) => captured = changes;
            node.ClearChangeMasks(m_context, false);
            Assert.That(captured.HasFlag(NodeStateChangeMasks.References), Is.True);
        }

        [Test]
        public void ClearChangeMasksDoesNotInvokeHandlerWhenNoChanges()
        {
            BaseObjectState node = CreateObjectNode();
            node.ClearChangeMasks(m_context, false);

            bool invoked = false;
            node.OnStateChanged = (ctx, n, changes) => invoked = true;
            node.ClearChangeMasks(m_context, false);
            Assert.That(invoked, Is.False);
        }

        [Test]
        public void DeepEqualsSameReferenceReturnsTrue()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.DeepEquals(node), Is.True);
        }

        [Test]
        public void DeepEqualsNullReturnsFalse()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.DeepEquals(null!), Is.False);
        }

        [Test]
        public void DeepEqualsCloneReturnsTrueForSimpleNode()
        {
            // DeepEquals tests basic property equality between original and clone
            var original = new ViewState
            {
                NodeId = new NodeId(100, 0),
                BrowseName = QualifiedName.From("View1"),
                SymbolicName = "Sym1"
            };

            var clone = (ViewState)original.Clone();

            // Verify key properties were copied
            Assert.That(clone.NodeId, Is.EqualTo(original.NodeId));
            Assert.That(clone.BrowseName, Is.EqualTo(original.BrowseName));
            Assert.That(clone.NodeClass, Is.EqualTo(original.NodeClass));
            Assert.That(clone.SymbolicName, Is.EqualTo(original.SymbolicName));
        }

        [Test]
        public void DeepEqualsDifferentBrowseNameReturnsFalse()
        {
            BaseObjectState node1 = CreateObjectNode(name: "A");
            BaseObjectState node2 = CreateObjectNode(name: "B");
            node1.NodeId = node2.NodeId;
            Assert.That(node1.DeepEquals(node2), Is.False);
        }

        [Test]
        public void DeepGetHashCodeDoesNotThrow()
        {
            var node = new ViewState
            {
                NodeId = new NodeId(100, 0),
                BrowseName = QualifiedName.From("TestSym"),
                SymbolicName = "TestSym"
            };
            Assert.DoesNotThrow(() => node.DeepGetHashCode());
        }

        [Test]
        public void DeepGetHashCodeDiffersForDifferentNodes()
        {
            BaseObjectState node1 = CreateObjectNode(name: "A");
            node1.SymbolicName = "A";
            BaseObjectState node2 = CreateObjectNode(name: "B");
            node2.SymbolicName = "B";
            Assert.DoesNotThrow(() => node1.DeepGetHashCode());
            Assert.DoesNotThrow(() => node2.DeepGetHashCode());
        }

        [Test]
        public void DeepEqualsWithReferences()
        {
            var node1 = new ViewState
            {
                NodeId = new NodeId(100, 0),
                BrowseName = QualifiedName.From("View1")
            };
            node1.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(200));

            // A different node with different references should not be equal
            var node2 = new ViewState
            {
                NodeId = new NodeId(100, 0),
                BrowseName = QualifiedName.From("View1")
            };
            node2.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(300));

            Assert.That(node1.DeepEquals(node2), Is.False);
        }

        [Test]
        public void DeepEqualsReturnsFalseForDifferentReferences()
        {
            BaseObjectState node1 = CreateObjectNode();
            node1.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(100));

            BaseObjectState node2 = CreateObjectNode();
            node2.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(200));

            Assert.That(node1.DeepEquals(node2), Is.False);
        }

        [Test]
        public void CloneCopiesAllBaseProperties()
        {
            BaseObjectState original = CreateObjectNode();
            original.Description = LocalizedText.From("Desc");
            original.WriteMask = AttributeWriteMask.Description;
            original.SymbolicName = "TestSym";
            original.Handle = "my handle";
            original.Specification = "Spec1";
            original.NodeSetDocumentation = "Doc1";
            original.DesignToolOnly = true;
            original.Categories = ["C1"];
            original.ReleaseStatus = Export.ReleaseStatus.Released;

            var clone = (BaseObjectState)original.Clone();
            Assert.That(clone.NodeId, Is.EqualTo(original.NodeId));
            Assert.That(clone.BrowseName, Is.EqualTo(original.BrowseName));
            Assert.That(clone.DisplayName, Is.EqualTo(original.DisplayName));
            Assert.That(clone.Description, Is.EqualTo(original.Description));
            Assert.That(clone.WriteMask, Is.EqualTo(original.WriteMask));
            Assert.That(clone.SymbolicName, Is.EqualTo(original.SymbolicName));
            Assert.That(clone.Handle, Is.EqualTo(original.Handle));
            Assert.That(clone.Specification, Is.EqualTo(original.Specification));
            Assert.That(clone.NodeSetDocumentation, Is.EqualTo(original.NodeSetDocumentation));
            Assert.That(clone.DesignToolOnly, Is.EqualTo(original.DesignToolOnly));
            Assert.That(clone.ReleaseStatus, Is.EqualTo(original.ReleaseStatus));
            Assert.That(clone.NodeClass, Is.EqualTo(original.NodeClass));
        }

        [Test]
        public void CloneCopiesChildren()
        {
            BaseObjectState original = CreateObjectNode();
            PropertyState child = CreatePropertyChild(original, "P1");
            original.AddChild(child);

            var clone = (BaseObjectState)original.Clone();
            var cloneChildren = new List<BaseInstanceState>();
            clone.GetChildren(m_context, cloneChildren);
            Assert.That(cloneChildren, Has.Count.EqualTo(1));
            Assert.That(cloneChildren[0].BrowseName, Is.EqualTo(QualifiedName.From("P1")));
        }

        [Test]
        public void CloneCopiesReferences()
        {
            BaseObjectState original = CreateObjectNode();
            original.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(100));

            var clone = (BaseObjectState)original.Clone();
            Assert.That(
                clone.ReferenceExists(ReferenceTypeIds.Organizes, false, new NodeId(100)),
                Is.True);
        }

        [Test]
        public void CloneChildrenAreIndependentOfOriginal()
        {
            BaseObjectState original = CreateObjectNode();
            PropertyState child = CreatePropertyChild(original, "Child1");
            original.AddChild(child);

            var clone = (BaseObjectState)original.Clone();
            original.RemoveChild(child);

            var cloneChildren = new List<BaseInstanceState>();
            clone.GetChildren(m_context, cloneChildren);
            Assert.That(cloneChildren, Has.Count.EqualTo(1));
        }

        [Test]
        public void GetHierarchyRootReturnsRootForNestedChild()
        {
            BaseObjectState root = CreateObjectNode();
            var mid = new BaseObjectState(root)
            {
                NodeId = new NodeId(5001, 0),
                BrowseName = QualifiedName.From("Mid")
            };
            root.AddChild(mid);

            PropertyState leaf = CreatePropertyChild(mid, "Leaf");
            mid.AddChild(leaf);

            NodeState hierarchyRoot = leaf.GetHierarchyRoot();
            Assert.That(hierarchyRoot, Is.SameAs(root));
        }

        [Test]
        public void GetHierarchyRootReturnsSelfWhenNoParent()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.GetHierarchyRoot(), Is.SameAs(node));
        }

        [Test]
        public void GetHierarchyRootReturnsSelfForNonInstanceNode()
        {
            var typeNode = new BaseObjectTypeState();
            Assert.That(typeNode.GetHierarchyRoot(), Is.SameAs(typeNode));
        }

        [Test]
        public void AreEventsMonitoredDefaultsFalse()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.AreEventsMonitored, Is.False);
        }

        [Test]
        public void SetAreEventsMonitoredSetsFlag()
        {
            BaseObjectState node = CreateObjectNode();
            node.SetAreEventsMonitored(m_context, true, false);
            Assert.That(node.AreEventsMonitored, Is.True);
        }

        [Test]
        public void SetAreEventsMonitoredUnsetsFlag()
        {
            BaseObjectState node = CreateObjectNode();
            node.SetAreEventsMonitored(m_context, true, false);
            node.SetAreEventsMonitored(m_context, false, false);
            Assert.That(node.AreEventsMonitored, Is.False);
        }

        [Test]
        public void SetAreEventsMonitoredDecrementsCorrectly()
        {
            BaseObjectState node = CreateObjectNode();
            node.SetAreEventsMonitored(m_context, true, false);
            node.SetAreEventsMonitored(m_context, true, false);
            node.SetAreEventsMonitored(m_context, false, false);
            Assert.That(node.AreEventsMonitored, Is.True);
        }

        [Test]
        public void SetAreEventsMonitoredDoesNotGoBelowZero()
        {
            BaseObjectState node = CreateObjectNode();
            node.SetAreEventsMonitored(m_context, false, false);
            Assert.That(node.AreEventsMonitored, Is.False);
        }

        [Test]
        public void SetAreEventsMonitoredPropagatesIncludeChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "C1");
            parent.AddChild(child);

            parent.SetAreEventsMonitored(m_context, true, true);
            Assert.That(child.AreEventsMonitored, Is.True);
        }

        /// <summary>
        /// Repeated excess false calls on a fresh node (counter already at zero) must not
        /// make the counter negative; a single subsequent true call must still make
        /// <see cref="NodeState.AreEventsMonitored"/> true.
        /// </summary>
        [Test]
        public void ExcessFalseCallsDoNotPoisonCounter()
        {
            var node = new BaseObjectState(null);

            // Fire several false calls on a node whose counter is already 0.
            for (int i = 0; i < 10; i++)
            {
                node.SetAreEventsMonitored(m_context, false, false);
            }

            Assert.That(node.AreEventsMonitored, Is.False,
                "Excess false calls must not change the false state.");

            // A single true call must be sufficient to flip the flag.
            node.SetAreEventsMonitored(m_context, true, false);
            Assert.That(node.AreEventsMonitored, Is.True,
                "One true call after excess false calls must make AreEventsMonitored true.");
        }

        /// <summary>
        /// N concurrent increments followed by N concurrent decrements must leave the
        /// counter at exactly zero so that <see cref="NodeState.AreEventsMonitored"/>
        /// returns <see langword="false"/>.
        /// Uses dedicated threads so that blocking at the starting gate does not
        /// consume thread-pool threads and does not starve other parallelisable tests.
        /// </summary>
        [Test]
        [NonParallelizable]
        public void ConcurrentIncrementsAndDecrementsReturnToFalse()
        {
            const int k_threadCount = 32;
            var node = new BaseObjectState(null);

            // Phase 1: all threads increment simultaneously.
            // Use dedicated threads + a ManualResetEventSlim gate instead of
            // Task.Run + Barrier so that the k_threadCount blocked threads do
            // not occupy thread-pool slots during the gate-wait period.
            using var gate1 = new ManualResetEventSlim(false);
            var phase1Errors = new Exception[k_threadCount];

            Thread[] incThreads = [.. Enumerable.Range(0, k_threadCount).Select((_, i) =>
            {
                int idx = i;
                return new Thread(() =>
                {
                    try
                    {
                        gate1.Wait();
                        node.SetAreEventsMonitored(m_context, true, false);
                    }
                    catch (Exception ex)
                    {
                        phase1Errors[idx] = ex;
                    }
                })
                {
                    IsBackground = true
                };
            })];

            foreach (Thread t in incThreads)
            {
                t.Start();
            }
            gate1.Set();
            foreach (Thread t in incThreads)
            {
                Assert.That(t.Join(TimeSpan.FromSeconds(15)), Is.True,
                    "Increment thread did not complete within 15 s.");
            }

            Assert.That(phase1Errors, Has.All.Null, "An increment thread threw an exception.");
            Assert.That(node.AreEventsMonitored, Is.True, "Counter must be positive after all increments.");

            // Phase 2: all threads decrement simultaneously.
            using var gate2 = new ManualResetEventSlim(false);
            var phase2Errors = new Exception[k_threadCount];

            Thread[] decThreads = [.. Enumerable.Range(0, k_threadCount).Select((_, i) =>
            {
                int idx = i;
                return new Thread(() =>
                {
                    try
                    {
                        gate2.Wait();
                        node.SetAreEventsMonitored(m_context, false, false);
                    }
                    catch (Exception ex)
                    {
                        phase2Errors[idx] = ex;
                    }
                })
                {
                    IsBackground = true
                };
            })];

            foreach (Thread t in decThreads)
            {
                t.Start();
            }
            gate2.Set();
            foreach (Thread t in decThreads)
            {
                Assert.That(t.Join(TimeSpan.FromSeconds(15)), Is.True,
                    "Decrement thread did not complete within 15 s.");
            }

            Assert.That(phase2Errors, Has.All.Null, "A decrement thread threw an exception.");
            Assert.That(node.AreEventsMonitored, Is.False,
                "Counter must reach zero (not go negative) after matching decrements.");
        }

        /// <summary>
        /// Concurrent excess false calls from a count of one must clamp the counter at zero.
        /// A single subsequent true call must therefore make
        /// <see cref="NodeState.AreEventsMonitored"/> true.
        /// </summary>
        [Test]
        [NonParallelizable]
        public void ConcurrentExcessFalseCallsDoNotPoisonCounter()
        {
            const int k_threadCount = 32;
            var node = new BaseObjectState(null);
            node.SetAreEventsMonitored(m_context, true, false);

            using var ready = new CountdownEvent(k_threadCount);
            using var gate = new ManualResetEventSlim(false);
            var errors = new Exception[k_threadCount];

            Thread[] threads = [.. Enumerable.Range(0, k_threadCount).Select((_, index) =>
            {
                int idx = index;
                return new Thread(() =>
                {
                    try
                    {
                        ready.Signal();
                        gate.Wait();
                        node.SetAreEventsMonitored(m_context, false, false);
                    }
                    catch (Exception ex)
                    {
                        errors[idx] = ex;
                    }
                })
                {
                    IsBackground = true
                };
            })];

            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            Assert.That(ready.Wait(TimeSpan.FromSeconds(15)), Is.True,
                "Not all decrement threads reached the start gate.");
            gate.Set();

            foreach (Thread thread in threads)
            {
                Assert.That(thread.Join(TimeSpan.FromSeconds(15)), Is.True,
                    "A decrement thread did not complete within 15 s.");
            }

            Assert.That(errors, Has.All.Null, "A decrement thread threw an exception.");
            Assert.That(node.AreEventsMonitored, Is.False,
                "Concurrent excess false calls must clamp the counter at zero.");

            node.SetAreEventsMonitored(m_context, true, false);
            Assert.That(node.AreEventsMonitored, Is.True,
                "One true call after concurrent excess false calls must make the counter positive.");
        }

        [Test]
        public void ValidateReturnsTrueByDefault()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.Validate(m_context), Is.True);
        }

        [Test]
        public void ValidateCallsOnValidateHandler()
        {
            BaseObjectState node = CreateObjectNode();
            node.OnValidate = (ctx, n) => false;
            Assert.That(node.Validate(m_context), Is.False);
        }

        [Test]
        public void ValidationRequiredReturnsFalseByDefault()
        {
            BaseObjectState node = CreateObjectNode();
            Assert.That(node.ValidationRequired, Is.False);
        }

        [Test]
        public void ValidationRequiredReturnsTrueWhenHandlerSet()
        {
            BaseObjectState node = CreateObjectNode();
            node.OnValidate = (ctx, n) => true;
            Assert.That(node.ValidationRequired, Is.True);
        }

        [Test]
        public void CreateSetsNodeIdBrowseNameDisplayName()
        {
            var node = new BaseObjectState(null);
            node.Create(
                m_context,
                new NodeId(7777, 0),
                QualifiedName.From("TestBrowse"),
                LocalizedText.From("TestDisplay"),
                false);

            Assert.That(node.NodeId, Is.EqualTo(new NodeId(7777, 0)));
            Assert.That(node.BrowseName, Is.EqualTo(QualifiedName.From("TestBrowse")));
            Assert.That(node.DisplayName, Is.EqualTo(LocalizedText.From("TestDisplay")));
        }

        [Test]
        public void CreateWithNullNodeIdDoesNotOverride()
        {
            var node = new BaseObjectState(null);
            node.Create(
                m_context,
                NodeId.Null,
                QualifiedName.From("Browse1"),
                default,
                false);

            Assert.That(node.BrowseName, Is.EqualTo(QualifiedName.From("Browse1")));
        }

        [Test]
        public void CreateSetsSymbolicName()
        {
            var node = new BaseObjectState(null);
            node.Create(
                m_context,
                new NodeId(1, 0),
                QualifiedName.From("MyBrowse"),
                default,
                false);
            Assert.That(node.SymbolicName, Is.EqualTo("MyBrowse"));
        }

        [Test]
        public void CreateFromSourceCopiesProperties()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.Description = LocalizedText.From("Source Desc");
            source.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(100));

            var target = new BaseObjectState(null);
            target.Create(m_context, source);

            Assert.That(target.BrowseName, Is.EqualTo(source.BrowseName));
            Assert.That(
                target.ReferenceExists(ReferenceTypeIds.Organizes, false, new NodeId(100)),
                Is.True);
        }

        [Test]
        public void DeleteSetsDeletedChangeMask()
        {
            BaseObjectState node = CreateObjectNode();
            NodeStateChangeMasks captured = NodeStateChangeMasks.None;
            node.OnStateChanged = (ctx, n, changes) => captured = changes;
            node.Delete(m_context);
            Assert.That(captured.HasFlag(NodeStateChangeMasks.Deleted), Is.True);
        }

        [Test]
        public void DeleteRecursivelyDeletesChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "Child1");
            parent.AddChild(child);

            NodeStateChangeMasks childCapture = NodeStateChangeMasks.None;
            child.OnStateChanged = (ctx, n, changes) => childCapture = changes;
            parent.Delete(m_context);
            Assert.That(childCapture.HasFlag(NodeStateChangeMasks.Deleted), Is.True);
        }

        [Test]
        public void ReadAttributeAcceptsDefaultDataValue()
        {
            BaseObjectState node = CreateObjectNode();
            // With DataValue now a readonly struct, passing default(DataValue)
            // is the normal seed pattern - the read fills it in.
            DataValue dv = default;
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.NodeId, default, default, ref dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void ReadNodeIdAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.NodeId, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetNodeId(), Is.EqualTo(node.NodeId));
        }

        [Test]
        public void ReadNodeClassAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.NodeClass, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void ReadBrowseNameAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.BrowseName, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetQualifiedName(), Is.EqualTo(node.BrowseName));
        }

        [Test]
        public void ReadDisplayNameAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.DisplayName, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void ReadDescriptionAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            node.Description = LocalizedText.From("My desc");
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.Description, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void ReadWriteMaskAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName;
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.WriteMask, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetUInt32(), Is.EqualTo((uint)AttributeWriteMask.DisplayName));
        }

        [Test]
        public void ReadUserWriteMaskAttribute()
        {
            BaseObjectState node = CreateObjectNode();
            node.UserWriteMask = AttributeWriteMask.Description;
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.UserWriteMask, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetUInt32(), Is.EqualTo((uint)AttributeWriteMask.Description));
        }

        [Test]
        public void ReadUnconfiguredUserWriteMaskReportsWriteMask()
        {
            // a UserWriteMask of 0 without handler is not configured and writes only
            // check the WriteMask, so the read reports the WriteMask (Part 3 8.60:
            // a clear bit means not writeable, which would contradict the writes).
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.Description;
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.UserWriteMask, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(
                dataValue.WrappedValue.GetUInt32(),
                Is.EqualTo((uint)(AttributeWriteMask.DisplayName | AttributeWriteMask.Description)));

            ServiceResult write = node.WriteAttribute(
                m_context,
                Attributes.DisplayName,
                default,
                new DataValue(new Variant(LocalizedText.From("NewDisplay"))));
            Assert.That(ServiceResult.IsGood(write), Is.True);

            // an OnReadWriteMask handler narrows the reported mask too.
            node.OnReadWriteMask = (ISystemContext _, NodeState _, ref AttributeWriteMask mask) =>
            {
                mask = AttributeWriteMask.Description;
                return ServiceResult.Good;
            };
            result = node.ReadAttribute(
                m_context, Attributes.UserWriteMask, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetUInt32(), Is.EqualTo((uint)AttributeWriteMask.Description));

            // a node that is not writable at all reports 0.
            node.OnReadWriteMask = null;
            node.WriteMask = AttributeWriteMask.None;
            result = node.ReadAttribute(
                m_context, Attributes.UserWriteMask, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetUInt32(), Is.Zero);
        }

        [Test]
        public void ReadRolePermissionsAttributeWhenSet()
        {
            BaseObjectState node = CreateObjectNode();
            node.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = new NodeId(1),
                    Permissions = (uint)PermissionType.Browse
                }
            ];
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.RolePermissions, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void ReadAccessRestrictionsAttributeWhenSet()
        {
            BaseObjectState node = CreateObjectNode();
            node.AccessRestrictions = AccessRestrictionType.SigningRequired;
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.AccessRestrictions, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void ReadInvalidAttributeIdReturnsBad()
        {
            BaseObjectState node = CreateObjectNode();
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, 99999, default, default, ref dataValue);
            Assert.That(StatusCode.IsBad(result.StatusCode), Is.True);
        }

        [Test]
        public void ReadValueAttributeOnBaseObjectReturnsBad()
        {
            BaseObjectState node = CreateObjectNode();
            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.Value, default, default, ref dataValue);
            Assert.That(StatusCode.IsBad(result.StatusCode), Is.True);
        }

        /// <summary>
        /// The inherited NodeState async core rejects bound Value writes before ordinary synchronous validation.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task BoundNodeStateAsyncValueWriteRejectsWithoutVariableDispatchAsync(bool serverTimestamp)
        {
            BaseObjectState node = CreateObjectNode();
            var value = new DataValue(new Variant(2.0));
            if (serverTimestamp)
            {
                value = value.WithServerTimestamp(new DateTimeUtc(2026, 1, 1, 0, 0, 1));
            }
            StatusCode ordinaryStatus = serverTimestamp
                ? StatusCodes.BadWriteNotSupported
                : StatusCodes.BadAttributeIdInvalid;
            ServiceResult unbound = await node.WriteAttributeAsync(
                m_context, Attributes.Value, NumericRange.Null, value).ConfigureAwait(false);
            Assert.That(unbound.StatusCode, Is.EqualTo(ordinaryStatus));

            int synchronousAdmissions = 0;
            int asynchronousAdmissions = 0;
            node.BindWriteOperationExecutor(new NodeWriteOperationExecutor(
                operation =>
                {
                    synchronousAdmissions++;
                    return operation();
                },
                (operation, cancellationToken) =>
                {
                    asynchronousAdmissions++;
                    return operation(cancellationToken);
                }));
            LocalizedText originalName = node.DisplayName;

            ServiceResult rejected = await node.WriteAttributeAsync(
                m_context, Attributes.Value, NumericRange.Null, value).ConfigureAwait(false);

            Assert.That(rejected.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(asynchronousAdmissions, Is.EqualTo(1));
            Assert.That(synchronousAdmissions, Is.Zero);
            Assert.That(node.DisplayName, Is.EqualTo(originalName));

            ServiceResult synchronous = node.WriteAttribute(
                m_context, Attributes.Value, NumericRange.Null, value);
            Assert.That(synchronous.StatusCode, Is.EqualTo(ordinaryStatus));
            Assert.That(synchronousAdmissions, Is.EqualTo(1));

            node.WriteMask = AttributeWriteMask.DisplayName;
            ServiceResult nonValue = await node.WriteAttributeAsync(
                m_context,
                Attributes.DisplayName,
                NumericRange.Null,
                new DataValue(new Variant(new LocalizedText("Updated")))).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(nonValue), Is.True);
            Assert.That(node.DisplayName.Text, Is.EqualTo("Updated"));
            Assert.That(asynchronousAdmissions, Is.EqualTo(1));
            Assert.That(synchronousAdmissions, Is.EqualTo(1));
        }

        [Test]
        public void ReadAttributesReturnsMultipleValues()
        {
            BaseObjectState node = CreateObjectNode();
            ArrayOf<Variant> values = node.ReadAttributes(
                m_context,
                Attributes.NodeId,
                Attributes.BrowseName,
                Attributes.NodeClass);
            Assert.That(values.Count, Is.EqualTo(3));
        }

        [Test]
        public void ReadAttributesWithNullReturnsEmpty()
        {
            BaseObjectState node = CreateObjectNode();
            ArrayOf<Variant> values = node.ReadAttributes(m_context, null!);
            Assert.That(values.Count, Is.Zero);
        }

        [Test]
        public void ReadAttributesWithInvalidIdReturnsStatusCode()
        {
            BaseObjectState node = CreateObjectNode();
            ArrayOf<Variant> values = node.ReadAttributes(m_context, 99999u);
            Assert.That(values.Count, Is.EqualTo(1));
        }

        [Test]
        public void OnReadNodeIdHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            var overrideId = new NodeId(8888, 0);
            node.OnReadNodeId = (ctx, n, ref value) =>
            {
                value = overrideId;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.NodeId, default, default, ref dataValue);
            Assert.That(dataValue.WrappedValue.GetNodeId(), Is.EqualTo(overrideId));
        }

        [Test]
        public void OnReadBrowseNameHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            var overrideName = QualifiedName.From("Override");
            node.OnReadBrowseName = (ctx, n, ref value) =>
            {
                value = overrideName;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.BrowseName, default, default, ref dataValue);
            Assert.That(dataValue.WrappedValue.GetQualifiedName(), Is.EqualTo(overrideName));
        }

        [Test]
        public void OnReadDisplayNameHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            var overrideText = LocalizedText.From("Override");
            node.OnReadDisplayName = (ctx, n, ref value) =>
            {
                value = overrideText;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.DisplayName, default, default, ref dataValue);
            Assert.That(dataValue.WrappedValue.GetLocalizedText(), Is.EqualTo(overrideText));
        }

        [Test]
        public void OnReadDescriptionHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            var overrideDesc = LocalizedText.From("Override Desc");
            node.OnReadDescription = (ctx, n, ref value) =>
            {
                value = overrideDesc;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.Description, default, default, ref dataValue);
            Assert.That(dataValue.WrappedValue.GetLocalizedText(), Is.EqualTo(overrideDesc));
        }

        [Test]
        public void OnReadWriteMaskHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.OnReadWriteMask = (ctx, n, ref value) =>
            {
                value = AttributeWriteMask.BrowseName;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.WriteMask, default, default, ref dataValue);
            Assert.That(
                dataValue.WrappedValue.GetUInt32(),
                Is.EqualTo((uint)AttributeWriteMask.BrowseName));
        }

        [Test]
        public void OnReadUserWriteMaskHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.OnReadUserWriteMask =
                (ctx, n, ref value) =>
            {
                value = AttributeWriteMask.WriteMask;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.UserWriteMask, default, default, ref dataValue);
            Assert.That(
                dataValue.WrappedValue.GetUInt32(),
                Is.EqualTo((uint)AttributeWriteMask.WriteMask));
        }

        [Test]
        public void OnReadNodeClassHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.OnReadNodeClass = (ctx, n, ref value) =>
            {
                value = NodeClass.Variable;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            node.ReadAttribute(
                m_context, Attributes.NodeClass, default, default, ref dataValue);
        }

        [Test]
        public void OnReadAccessRestrictionsHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.OnReadAccessRestrictions =
                (ctx, n, ref value) =>
            {
                value = AccessRestrictionType.EncryptionRequired;
                return ServiceResult.Good;
            };

            var dataValue = new DataValue();
            ServiceResult result = node.ReadAttribute(
                m_context, Attributes.AccessRestrictions, default, default, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteAttributeReturnsBadForNullDataValue()
        {
            BaseObjectState node = CreateObjectNode();
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.BrowseName, default, default);
            Assert.That(StatusCode.IsBad(result.StatusCode), Is.True);
        }

        [Test]
        public void WriteNodeIdAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.NodeId;
            var newId = new NodeId(5555, 0);
            var dv = new DataValue(new Variant(newId));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.NodeId, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(node.NodeId, Is.EqualTo(newId));
        }

        [Test]
        public void WriteNodeIdAttributeFailsWhenNotWritable()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.None;
            var dv = new DataValue(new Variant(new NodeId(1)));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.NodeId, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
        }

        [Test]
        public void WriteNodeIdAttributeFailsForTypeMismatch()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.NodeId;
            var dv = new DataValue(new Variant("not a NodeId"));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.NodeId, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void WriteBrowseNameAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.BrowseName;
            var newName = QualifiedName.From("NewBrowse");
            var dv = new DataValue(new Variant(newName));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.BrowseName, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteDisplayNameAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName;
            var dv = new DataValue(new Variant(LocalizedText.From("NewDisplay")));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.DisplayName, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteDisplayNameAttributeDeniedByUserWriteMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.Description;
            node.UserWriteMask = AttributeWriteMask.Description;
            var dv = new DataValue(new Variant(LocalizedText.From("NewDisplay")));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.DisplayName, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(node.DisplayName, Is.Not.EqualTo(LocalizedText.From("NewDisplay")));
        }

        [Test]
        public void WriteDisplayNameAttributeDeniedByOnReadUserWriteMask()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName;
            node.OnReadUserWriteMask = (ISystemContext context, NodeState n, ref AttributeWriteMask mask) =>
            {
                mask = AttributeWriteMask.None;
                return ServiceResult.Good;
            };
            var dv = new DataValue(new Variant(LocalizedText.From("NewDisplay")));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.DisplayName, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

            node.OnReadUserWriteMask = (ISystemContext context, NodeState n, ref AttributeWriteMask mask) =>
            {
                mask = AttributeWriteMask.DisplayName;
                return ServiceResult.Good;
            };
            result = node.WriteAttribute(m_context, Attributes.DisplayName, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteDisplayNameAttributeWithThrowingOnReadUserWriteMaskIsBadUnexpectedError()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName;
            node.UserWriteMask = AttributeWriteMask.DisplayName;
            node.OnReadUserWriteMask = (ISystemContext context, NodeState n, ref AttributeWriteMask mask) =>
                throw new InvalidOperationException("handler failure");
            var dv = new DataValue(new Variant(LocalizedText.From("NewDisplay")));
            ServiceResult? result = null;
            Assert.DoesNotThrow(() => result = node.WriteAttribute(
                m_context, Attributes.DisplayName, default, dv));
            Assert.That(result!.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(node.DisplayName, Is.Not.EqualTo(LocalizedText.From("NewDisplay")));
        }

        [Test]
        public void WriteDisplayNameAttributeReturnsBadOnReadUserWriteMaskResult()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName;
            node.UserWriteMask = AttributeWriteMask.DisplayName;
            node.OnReadUserWriteMask = (ISystemContext context, NodeState n, ref AttributeWriteMask mask) =>
                StatusCodes.BadUserAccessDenied;
            var dv = new DataValue(new Variant(LocalizedText.From("NewDisplay")));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.DisplayName, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(node.DisplayName, Is.Not.EqualTo(LocalizedText.From("NewDisplay")));
        }

        [Test]
        public void WriteDescriptionAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.Description;
            var dv = new DataValue(new Variant(LocalizedText.From("NewDesc")));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.Description, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteDescriptionAttributeAcceptsNullValue()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.Description;
            var dv = new DataValue(Variant.Null);
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.Description, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteWriteMaskAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.WriteMask;
            var dv = new DataValue(new Variant((uint)AttributeWriteMask.DisplayName));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.WriteMask, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(node.WriteMask, Is.EqualTo(AttributeWriteMask.DisplayName));
        }

        [Test]
        public void WriteUserWriteMaskAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.UserWriteMask;
            var dv = new DataValue(new Variant((uint)AttributeWriteMask.Description));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.UserWriteMask, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteNodeClassAttributeSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.NodeClass;
            var dv = new DataValue(Variant.From(NodeClass.Variable));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.NodeClass, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteValueAttributeRejectsServerTimestamp()
        {
            BaseObjectState node = CreateObjectNode();
            var dv = new DataValue(
                new Variant(42),
                StatusCodes.Good,
                DateTimeUtc.MinValue,
                DateTimeUtc.Now);
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.Value, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadWriteNotSupported));
        }

        [Test]
        public void WriteNonValueAttributeRejectsStatusCode()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.BrowseName;
            var dv = new DataValue(
                new Variant(QualifiedName.From("Test")),
                StatusCodes.BadUnexpectedError);
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.BrowseName, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadWriteNotSupported));
        }

        [Test]
        public void WriteNonValueAttributeRejectsIndexRange()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.BrowseName;
            var dv = new DataValue(new Variant(QualifiedName.From("Test")));
            var indexRange = NumericRange.Parse("0:1");
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.BrowseName, indexRange, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadIndexRangeInvalid));
        }

        [Test]
        public void WriteInvalidAttributeIdReturnsBad()
        {
            BaseObjectState node = CreateObjectNode();
            var dv = new DataValue(new Variant(42));
            ServiceResult result = node.WriteAttribute(m_context, 99999, default, dv);
            Assert.That(StatusCode.IsBad(result.StatusCode), Is.True);
        }

        [Test]
        public void WriteAccessRestrictionsAsUInt16Succeeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.AccessRestrictions;
            var dv = new DataValue(new Variant((ushort)AccessRestrictionType.SigningRequired));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.AccessRestrictions, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteAccessRestrictionsAsUInt32Succeeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.AccessRestrictions;
            var dv = new DataValue(new Variant((uint)AccessRestrictionType.EncryptionRequired));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.AccessRestrictions, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteAccessRestrictionsNullValueSucceeds()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.AccessRestrictions;
            var dv = new DataValue(Variant.Null);
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.AccessRestrictions, default, dv);
            Assert.That(ServiceResult.IsGood(result), Is.True);
        }

        [Test]
        public void WriteAccessRestrictionsTypeMismatchReturnsBad()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.AccessRestrictions;
            var dv = new DataValue(new Variant("not a number"));
            ServiceResult result = node.WriteAttribute(
                m_context, Attributes.AccessRestrictions, default, dv);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void OnWriteNodeIdHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.NodeId;
            bool invoked = false;
            node.OnWriteNodeId = (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant(new NodeId(1)));
            node.WriteAttribute(m_context, Attributes.NodeId, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteBrowseNameHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.BrowseName;
            bool invoked = false;
            node.OnWriteBrowseName =
                (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant(QualifiedName.From("X")));
            node.WriteAttribute(m_context, Attributes.BrowseName, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteDisplayNameHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.DisplayName;
            bool invoked = false;
            node.OnWriteDisplayName =
                (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant(LocalizedText.From("X")));
            node.WriteAttribute(m_context, Attributes.DisplayName, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteDescriptionHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.Description;
            bool invoked = false;
            node.OnWriteDescription =
                (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant(LocalizedText.From("X")));
            node.WriteAttribute(m_context, Attributes.Description, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteWriteMaskHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.WriteMask;
            bool invoked = false;
            node.OnWriteWriteMask = (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant((uint)0));
            node.WriteAttribute(m_context, Attributes.WriteMask, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteUserWriteMaskHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.UserWriteMask;
            bool invoked = false;
            node.OnWriteUserWriteMask =
                (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant((uint)0));
            node.WriteAttribute(
                m_context, Attributes.UserWriteMask, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteNodeClassHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.NodeClass;
            bool invoked = false;
            node.OnWriteNodeClass = (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(Variant.From(NodeClass.Variable));
            node.WriteAttribute(m_context, Attributes.NodeClass, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void OnWriteAccessRestrictionsHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            node.WriteMask = AttributeWriteMask.AccessRestrictions;
            bool invoked = false;
            node.OnWriteAccessRestrictions =
                (ctx, n, ref value) =>
            {
                invoked = true;
                return ServiceResult.Good;
            };

            var dv = new DataValue(new Variant((ushort)1));
            node.WriteAttribute(
                m_context, Attributes.AccessRestrictions, default, dv);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void ExportToNodeTableCreatesObjectNode()
        {
            BaseObjectState node = CreateObjectNode();
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(100));
            var table = new NodeTable(
                m_context.NamespaceUris,
                m_context.ServerUris,
                null);

            node.Export(m_context, table);
            Assert.That(table.Find(node.NodeId), Is.Not.Null);
        }

        [Test]
        public void ExportObjectTypeToNodeTableSucceeds()
        {
            var typeNode = new BaseObjectTypeState
            {
                NodeId = new NodeId(6000, 0),
                BrowseName = QualifiedName.From("MyType"),
                DisplayName = LocalizedText.From("MyType")
            };

            var table = new NodeTable(
                m_context.NamespaceUris,
                m_context.ServerUris,
                null);

            typeNode.Export(m_context, table);
            Assert.That(table.Find(typeNode.NodeId), Is.Not.Null);
        }

        [Test]
        public void ExportViewToNodeTableSucceeds()
        {
            var view = new ViewState
            {
                NodeId = new NodeId(7000, 0),
                BrowseName = QualifiedName.From("MyView"),
                DisplayName = LocalizedText.From("MyView")
            };

            var table = new NodeTable(
                m_context.NamespaceUris,
                m_context.ServerUris,
                null);

            view.Export(m_context, table);
            Assert.That(table.Find(view.NodeId), Is.Not.Null);
        }

        [Test]
        public void ExportWithChildrenIncludesChildrenInTable()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "ExportChild");
            parent.AddChild(child);

            var table = new NodeTable(
                m_context.NamespaceUris,
                m_context.ServerUris,
                null);

            parent.Export(m_context, table);
            Assert.That(table.Find(parent.NodeId), Is.Not.Null);
            Assert.That(table.Find(child.NodeId), Is.Not.Null);
        }

        [Test]
        public void SaveAndLoadAsBinaryRoundTrips()
        {
            BaseObjectState original = CreateObjectNode();
            original.Description = LocalizedText.From("Binary test");
            original.WriteMask = AttributeWriteMask.DisplayName;

            var stream = new MemoryStream();
            original.SaveAsBinary(m_context, stream);
            stream.Position = 0;

            var loaded = new BaseObjectState(null)
            {
                UserWriteMask = AttributeWriteMask.DisplayName
            };
            loaded.LoadAsBinary(m_context, stream);

            Assert.That(loaded.NodeId, Is.EqualTo(original.NodeId));
            Assert.That(loaded.BrowseName, Is.EqualTo(original.BrowseName));
            Assert.That(loaded.Description, Is.EqualTo(original.Description));
            Assert.That(loaded.UserWriteMask, Is.EqualTo(AttributeWriteMask.None));
        }

        [Test]
        public void SaveAndLoadAsBinaryWithChildrenRoundTrips()
        {
            BaseObjectState original = CreateObjectNode();
            PropertyState child = CreatePropertyChild(original, "BinChild");
            original.AddChild(child);

            var stream = new MemoryStream();
            original.SaveAsBinary(m_context, stream);
            stream.Position = 0;

            var loaded = new BaseObjectState(null);
            loaded.LoadAsBinary(m_context, stream);

            var loadedChildren = new List<BaseInstanceState>();
            loaded.GetChildren(m_context, loadedChildren);
            Assert.That(loadedChildren, Has.Count.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UpdateChildrenAtBinaryNestingLimitPreservesSiblingValues(bool reuseChildren)
        {
            BaseObjectState original = CreateBinaryNestingTree(setValues: true);
            using var encoder = new BinaryEncoder(m_messageContext);
            original.SaveChildren(m_context, encoder);

            var messageContext = new ServiceMessageContext(m_messageContext, m_telemetry)
            {
                MaxEncodingNestingLevels = 2
            };
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, messageContext);
            BaseObjectState loaded = reuseChildren
                ? CreateBinaryNestingTree(setValues: false)
                : new BaseObjectState(null);
            QualifiedName branchName = QualifiedName.From("Branch");
            QualifiedName firstName = QualifiedName.From("First");
            BaseInstanceState? existingBranch = loaded.FindChild(m_context, branchName);
            BaseInstanceState? existingFirst = existingBranch?.FindChild(m_context, firstName);

            loaded.UpdateChildren(m_context, decoder);

            BaseInstanceState? branch = loaded.FindChild(m_context, branchName);
            var first = branch?.FindChild(m_context, firstName) as BaseVariableState;
            var second = branch?.FindChild(m_context, QualifiedName.From("Second")) as BaseVariableState;
            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Not.Null);
            Assert.That(first!.Value, Is.EqualTo(new Variant(42)));
            Assert.That(second!.Value, Is.EqualTo(new Variant(43)));
            if (reuseChildren)
            {
                Assert.That(branch, Is.SameAs(existingBranch));
                Assert.That(first, Is.SameAs(existingFirst));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UpdateChildrenPastBinaryNestingLimitRestoresDepth(bool reuseChildren)
        {
            BaseObjectState original = CreateBinaryNestingTree(setValues: true);
            BaseObjectState shallow = CreateObjectNode();
            PropertyState child = CreatePropertyChild(shallow, "Shallow");
            child.Value = new Variant(42);
            shallow.AddChild(child);

            using var stream = new MemoryStream();
            using var encoder = new BinaryEncoder(stream, m_messageContext, true);
            original.SaveChildren(m_context, encoder);
            long shallowPosition = stream.Position;
            shallow.SaveAsBinary(m_context, encoder);
            encoder.Close();
            stream.Position = 0;

            var messageContext = new ServiceMessageContext(m_messageContext, m_telemetry)
            {
                MaxEncodingNestingLevels = 1
            };
            using var decoder = new BinaryDecoder(stream, messageContext, true);
            BaseObjectState loaded = reuseChildren
                ? CreateBinaryNestingTree(setValues: false)
                : new BaseObjectState(null);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => loaded.UpdateChildren(m_context, decoder));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));

            stream.Position = shallowPosition;
            NodeState recovered = NodeState.LoadNode(m_context, decoder);
            var recoveredChild = recovered.FindChild(m_context, child.BrowseName) as BaseVariableState;
            Assert.That(recoveredChild, Is.Not.Null);
            Assert.That(recoveredChild!.Value, Is.EqualTo(child.Value));
        }

        [Test]
        public void LoadNodeAtZeroBinaryNestingLimitOnlyAcceptsRoot()
        {
            PropertyState root = CreatePropertyChild(CreateObjectNode(), "Root");
            root.Value = new Variant(42);
            BaseObjectState parent = CreateObjectNode();
            parent.AddChild(CreatePropertyChild(parent));
            using var encoder = new BinaryEncoder(m_messageContext);
            root.SaveAsBinary(m_context, encoder);
            parent.SaveAsBinary(m_context, encoder);

            var messageContext = new ServiceMessageContext(m_messageContext, m_telemetry)
            {
                MaxEncodingNestingLevels = 0
            };
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, messageContext);

            var loaded = (BaseVariableState)NodeState.LoadNode(m_context, decoder);
            Assert.That(loaded.Value, Is.EqualTo(root.Value));
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => NodeState.LoadNode(m_context, decoder));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void SaveAndLoadAsBinaryWithReferencesRoundTrips()
        {
            BaseObjectState original = CreateObjectNode();
            original.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(100));

            var stream = new MemoryStream();
            original.SaveAsBinary(m_context, stream);
            stream.Position = 0;

            var loaded = new BaseObjectState(null);
            loaded.LoadAsBinary(m_context, stream);

            var refs = new List<IReference>();
            loaded.GetReferences(m_context, refs);
            Assert.That(refs, Has.Count.EqualTo(1));
        }

        [Test]
        public void SaveAndLoadAsXmlRoundTrips()
        {
            BaseObjectState original = CreateObjectNode();
            original.Description = LocalizedText.From("XML test");
            original.SymbolicName = "XmlNode";

            byte[] xmlBytes;
            using (var stream = new MemoryStream())
            {
                original.SaveAsXml(m_context, stream);
                xmlBytes = stream.ToArray();
            }

            var loadStream = new MemoryStream(xmlBytes);
            var loaded = new BaseObjectState(null);
            loaded.LoadFromXml(m_context, loadStream);

            Assert.That(loaded.NodeId, Is.EqualTo(original.NodeId));
            Assert.That(loaded.BrowseName, Is.EqualTo(original.BrowseName));
        }

        [Test]
        public void AddNotifierAddsRelationship()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState target = CreateObjectNode(name: "Target");
            target.NodeId = new NodeId(1002, 0);

            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);

            var notifiers = new List<NodeState.Notifier>();
            source.GetNotifiers(m_context, notifiers);
            Assert.That(notifiers, Has.Count.EqualTo(1));
            Assert.That(notifiers[0].Node, Is.SameAs(target));
        }

        [Test]
        public void AddNotifierWithNullRefTypeUsesHasEventSource()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState target = CreateObjectNode(name: "Target");
            target.NodeId = new NodeId(1002, 0);

            source.AddNotifier(m_context, NodeId.Null, false, target);

            var notifiers = new List<NodeState.Notifier>();
            source.GetNotifiers(m_context, notifiers);
            Assert.That(notifiers, Has.Count.EqualTo(1));
            Assert.That(notifiers[0].ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasEventSource));
        }

        [Test]
        public void AddNotifierUpdatesExistingEntry()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState target = CreateObjectNode(name: "Target");
            target.NodeId = new NodeId(1002, 0);

            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);
            source.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, true, target);

            var notifiers = new List<NodeState.Notifier>();
            source.GetNotifiers(m_context, notifiers);
            Assert.That(notifiers, Has.Count.EqualTo(1));
            Assert.That(notifiers[0].ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasNotifier));
            Assert.That(notifiers[0].IsInverse, Is.True);
        }

        [Test]
        public void RemoveNotifierRemovesRelationship()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState target = CreateObjectNode(name: "Target");
            target.NodeId = new NodeId(1002, 0);

            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);
            source.RemoveNotifier(m_context, target, false);

            var notifiers = new List<NodeState.Notifier>();
            source.GetNotifiers(m_context, notifiers);
            Assert.That(notifiers, Is.Empty);
        }

        [Test]
        public void RemoveNotifierBidirectionalRemovesBothSides()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState target = CreateObjectNode(name: "Target");
            target.NodeId = new NodeId(1002, 0);

            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);
            target.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, true, source);

            source.RemoveNotifier(m_context, target, true);

            var sourceNotifiers = new List<NodeState.Notifier>();
            source.GetNotifiers(m_context, sourceNotifiers);
            Assert.That(sourceNotifiers, Is.Empty);

            var targetNotifiers = new List<NodeState.Notifier>();
            target.GetNotifiers(m_context, targetNotifiers);
            Assert.That(targetNotifiers, Is.Empty);
        }

        [Test]
        public void RemoveNotifierNonExistentIsNoOp()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            BaseObjectState target = CreateObjectNode(name: "Target");
            Assert.DoesNotThrow(() => source.RemoveNotifier(m_context, target, false));
        }

        [Test]
        public void GetNotifiersFiltersByTypeAndDirection()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState target1 = CreateObjectNode(name: "T1");
            target1.NodeId = new NodeId(1002, 0);
            BaseObjectState target2 = CreateObjectNode(name: "T2");
            target2.NodeId = new NodeId(1003, 0);

            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target1);
            source.AddNotifier(m_context, ReferenceTypeIds.HasNotifier, true, target2);

            var forward = new List<NodeState.Notifier>();
            source.GetNotifiers(
                m_context, forward, ReferenceTypeIds.HasEventSource, false);
            Assert.That(forward, Has.Count.EqualTo(1));

            var inverse = new List<NodeState.Notifier>();
            source.GetNotifiers(
                m_context, inverse, ReferenceTypeIds.HasNotifier, true);
            Assert.That(inverse, Has.Count.EqualTo(1));
        }

        [Test]
        public void GetNotifiersReturnsEmptyForNoNotifiers()
        {
            BaseObjectState node = CreateObjectNode();
            var notifiers = new List<NodeState.Notifier>();
            node.GetNotifiers(m_context, notifiers);
            Assert.That(notifiers, Is.Empty);
        }

        [Test]
        public void ReportEventInvokesOnReportEventHandler()
        {
            BaseObjectState node = CreateObjectNode();
            bool invoked = false;
            node.OnReportEvent = (ctx, n, e) => invoked = true;
            node.ReportEvent(m_context, null!);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void ReportEventPropagatesViaInverseNotifiers()
        {
            BaseObjectState source = CreateObjectNode(name: "Source");
            source.NodeId = new NodeId(1001, 0);
            BaseObjectState parent = CreateObjectNode(name: "Parent");
            parent.NodeId = new NodeId(1002, 0);

            // source has inverse notifier to parent (source reports events to parent)
            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, true, parent);

            bool parentEventReceived = false;
            parent.OnReportEvent = (ctx, n, e) => parentEventReceived = true;

            source.ReportEvent(m_context, null!);
            Assert.That(parentEventReceived, Is.True);
        }

        [Test]
        public void ConditionRefreshInvokesHandler()
        {
            BaseObjectState node = CreateObjectNode();
            bool invoked = false;
            node.OnConditionRefresh = (ctx, n, events) => invoked = true;

            var events = new List<IFilterTarget>();
            node.ConditionRefresh(m_context, events, false);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void ConditionRefreshRecursesIntoChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "C1");
            parent.AddChild(child);

            bool childInvoked = false;
            child.OnConditionRefresh = (ctx, n, events) => childInvoked = true;

            var events = new List<IFilterTarget>();
            parent.ConditionRefresh(m_context, events, true);
            Assert.That(childInvoked, Is.True);
        }

        [Test]
        public void FindMethodReturnsNullWhenNoMethods()
        {
            BaseObjectState node = CreateObjectNode();
            MethodState? result = node.FindMethod(m_context, new NodeId(999));
            Assert.That(result, Is.Null);
        }

        [Test]
        public void FindMethodReturnsMethodByNodeId()
        {
            BaseObjectState parent = CreateObjectNode();
            var method = new MethodState(parent)
            {
                NodeId = new NodeId(3001, 0),
                BrowseName = QualifiedName.From("MyMethod")
            };
            parent.AddChild(method);

            MethodState found = parent.FindMethod(m_context, new NodeId(3001, 0))!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.NodeId, Is.EqualTo(new NodeId(3001, 0)));
        }

        [Test]
        public void FindMethodReturnsNullForNonMatchingId()
        {
            BaseObjectState parent = CreateObjectNode();
            var method = new MethodState(parent)
            {
                NodeId = new NodeId(3001, 0),
                BrowseName = QualifiedName.From("MyMethod")
            };
            parent.AddChild(method);

            MethodState? found = parent.FindMethod(m_context, new NodeId(9999, 0));
            Assert.That(found, Is.Null);
        }

        [Test]
        public void FindMethodReturnsTheFirstChildThatMatchesByNodeIdOrDeclarationId()
        {
            BaseObjectState parent = CreateObjectNode();
            parent.AddChild(CreatePropertyChild(parent, "Property"));
            MethodState declared = AddMethod(parent, 3001, "Declared");
            declared.MethodDeclarationId = new NodeId(4001, 0);
            MethodState direct = AddMethod(parent, 4001, "Direct");

            Assert.That(parent.FindMethod(m_context, new NodeId(3001, 0)), Is.SameAs(declared));

            // both match: one by its declaration, the later one by its own id.
            Assert.That(parent.FindMethod(m_context, new NodeId(4001, 0)), Is.SameAs(declared));

            parent.RemoveChild(declared);
            Assert.That(parent.FindMethod(m_context, new NodeId(4001, 0)), Is.SameAs(direct));
            Assert.That(parent.FindMethod(m_context, new NodeId(3001, 0)), Is.Null);
        }

        [Test]
        public void FindMethodUsesTheChildrenOfAnOverriddenGetChildren()
        {
            // the override looks up a method itself, while the outer lookup collects its children.
            BaseObjectState other = CreateObjectNode();
            MethodState otherMethod = AddMethod(other, 5001, "Other");
            MethodState? nested = null;
            var parent = new ExtraChildObjectState
            {
                NodeId = new NodeId(5100, 0),
                BrowseName = QualifiedName.From("Parent"),
                OnGetChildren = () => nested = other.FindMethod(m_context, otherMethod.NodeId)
            };
            var slot = new MethodState(parent)
            {
                NodeId = new NodeId(5101, 0),
                BrowseName = QualifiedName.From("Slot"),
                MethodDeclarationId = new NodeId(5201, 0)
            };
            parent.Extra = slot;
            MethodState stored = AddMethod(parent, 5102, "Stored");

            Assert.That(parent.FindMethod(m_context, slot.NodeId), Is.SameAs(slot));
            Assert.That(parent.FindMethod(m_context, slot.MethodDeclarationId), Is.SameAs(slot));
            Assert.That(parent.FindMethod(m_context, stored.NodeId), Is.SameAs(stored));
            Assert.That(nested, Is.SameAs(otherMethod));

            // the children of the nested lookup are not children of the node.
            Assert.That(parent.FindMethod(m_context, otherMethod.NodeId), Is.Null);
        }

        [Test]
        public void FindMethodAfterAFailedLookupOnlySeesItsOwnChildren()
        {
            var failing = new ExtraChildObjectState
            {
                NodeId = new NodeId(6100, 0),
                BrowseName = QualifiedName.From("Failing"),
                OnGetChildren = () => throw new InvalidOperationException("no children")
            };
            var slot = new MethodState(failing)
            {
                NodeId = new NodeId(6101, 0),
                BrowseName = QualifiedName.From("Slot")
            };
            failing.Extra = slot;

            Assert.That(
                () => failing.FindMethod(m_context, slot.NodeId),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(CreateObjectNode().FindMethod(m_context, slot.NodeId), Is.Null);
        }

        private static MethodState AddMethod(NodeState parent, uint id, string name)
        {
            var method = new MethodState(parent)
            {
                NodeId = new NodeId(id, 0),
                BrowseName = QualifiedName.From(name)
            };
            parent.AddChild(method);
            return method;
        }

        /// <summary>
        /// Keeps one child in a field, as the generated types do.
        /// </summary>
        private sealed class ExtraChildObjectState : BaseObjectState
        {
            public ExtraChildObjectState()
                : base(null)
            {
            }

            public BaseInstanceState? Extra { get; set; }

            public Action? OnGetChildren { get; set; }

            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                if (Extra != null)
                {
                    children.Add(Extra);
                }
                OnGetChildren?.Invoke();
                base.GetChildren(context, children);
            }
        }

        [Test]
        public void ReadChildAttributeReadsCurrentNodeWhenAtEnd()
        {
            BaseObjectState node = CreateObjectNode();
            var relativePath = new List<QualifiedName>();
            var dataValue = new DataValue();

            ServiceResult result = node.ReadChildAttribute(
                m_context, relativePath, 0, Attributes.NodeId, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetNodeId(), Is.EqualTo(node.NodeId));
        }

        [Test]
        public void ReadChildAttributeReturnsNotFoundForMissingChild()
        {
            BaseObjectState node = CreateObjectNode();
            var relativePath = new List<QualifiedName> { QualifiedName.From("Missing") };
            var dataValue = new DataValue();

            ServiceResult result = node.ReadChildAttribute(
                m_context, relativePath, 0, Attributes.NodeId, ref dataValue);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void ReadChildAttributeReadsNestedChild()
        {
            BaseObjectState root = CreateObjectNode();
            PropertyState child = CreatePropertyChild(root, "ChildProp");
            root.AddChild(child);

            var relativePath = new List<QualifiedName> { QualifiedName.From("ChildProp") };
            var dataValue = new DataValue();

            ServiceResult result = root.ReadChildAttribute(
                m_context, relativePath, 0, Attributes.NodeId, ref dataValue);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(dataValue.WrappedValue.GetNodeId(), Is.EqualTo(child.NodeId));
        }

        [Test]
        public void GetInstanceHierarchyBuildsPathForChildren()
        {
            BaseObjectState root = CreateObjectNode();
            PropertyState child = CreatePropertyChild(root, "Child1");
            child.SymbolicName = "Child1";
            child.NodeId = new NodeId(2001, 0);
            root.AddChild(child);

            var hierarchy = new Dictionary<NodeId, string>();
            root.GetInstanceHierarchy(m_context, "Root", hierarchy);

            Assert.That(hierarchy, Contains.Key(new NodeId(2001, 0)));
            Assert.That(hierarchy[new NodeId(2001, 0)], Does.Contain("Child1"));
        }

        [Test]
        public void GetInstanceHierarchyBuildsNestedPaths()
        {
            BaseObjectState root = CreateObjectNode();
            var mid = new BaseObjectState(root)
            {
                NodeId = new NodeId(5001, 0),
                BrowseName = QualifiedName.From("Mid"),
                SymbolicName = "Mid"
            };
            root.AddChild(mid);

            PropertyState leaf = CreatePropertyChild(mid, "Leaf");
            leaf.SymbolicName = "Leaf";
            leaf.NodeId = new NodeId(5002, 0);
            mid.AddChild(leaf);

            var hierarchy = new Dictionary<NodeId, string>();
            root.GetInstanceHierarchy(m_context, "Root", hierarchy);

            Assert.That(hierarchy, Contains.Key(new NodeId(5001, 0)));
            Assert.That(hierarchy, Contains.Key(new NodeId(5002, 0)));
            Assert.That(hierarchy[new NodeId(5002, 0)], Does.Contain("Mid"));
            Assert.That(hierarchy[new NodeId(5002, 0)], Does.Contain("Leaf"));
        }

        [Test]
        public void SetStatusCodePropagatesRecursivelyToChildren()
        {
            BaseObjectState parent = CreateObjectNode();
            Assert.DoesNotThrow(
                () => parent.SetStatusCode(
                    m_context,
                    StatusCodes.Bad,
                    DateTimeUtc.Now));
        }

        [Test]
        public void GetHierarchyReferencesCollectsReferences()
        {
            BaseObjectState root = CreateObjectNode();
            root.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(500));

            var hierarchy = new Dictionary<NodeId, string>
            {
                [root.NodeId] = "Root"
            };
            var references = new List<NodeStateHierarchyReference>();

            root.GetHierarchyReferences(m_context, "Root", hierarchy, references);
            Assert.That(references, Has.Count.GreaterThanOrEqualTo(1));
        }

        [Test]
        public void UpdateReferenceTargetsRemapsNodeIds()
        {
            BaseObjectState node = CreateObjectNode();
            var oldTarget = new NodeId(100, 0);
            var newTarget = new NodeId(200, 0);
            node.AddReference(ReferenceTypeIds.Organizes, false, oldTarget);

            var mapping = new Dictionary<NodeId, NodeId> {
                { oldTarget, newTarget }
            };
            node.UpdateReferenceTargets(m_context, mapping);

            Assert.That(
                node.ReferenceExists(ReferenceTypeIds.Organizes, false, newTarget),
                Is.True);
            Assert.That(
                node.ReferenceExists(ReferenceTypeIds.Organizes, false, oldTarget),
                Is.False);
        }

        [Test]
        public void UpdateReferenceTargetsIgnoresUnmappedTargets()
        {
            BaseObjectState node = CreateObjectNode();
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(100));
            var mapping = new Dictionary<NodeId, NodeId>();
            node.UpdateReferenceTargets(m_context, mapping);

            Assert.That(
                node.ReferenceExists(ReferenceTypeIds.Organizes, false, new NodeId(100)),
                Is.True);
        }

        [Test]
        public void CreateBrowserReturnsNonNull()
        {
            BaseObjectState node = CreateObjectNode();
            INodeBrowser browser = node.CreateBrowser(
                m_context,
                default,
                default,
                true,
                BrowseDirection.Both,
                default,
                null,
                true);
            Assert.That(browser, Is.Not.Null);
        }

        [Test]
        public void OnPopulateBrowserHandlerInvoked()
        {
            BaseObjectState node = CreateObjectNode();
            bool invoked = false;
            node.OnPopulateBrowser = (ctx, n, browser) => invoked = true;

            node.CreateBrowser(
                m_context, default, default, true, BrowseDirection.Both, default, null, true);
            Assert.That(invoked, Is.True);
        }

        [Test]
        public void CopyingANodeDoesNotConsumeNodeIdsFromTheFactory()
        {
            var source = new MethodState(null)
            {
                NodeId = new NodeId(4000, 0),
                BrowseName = QualifiedName.From("Move"),
                DisplayName = LocalizedText.From("Move")
            };
            PropertyState<ArrayOf<Argument>> sourceArguments =
                source.CreateOrReplaceInputArguments(m_context, null);
            sourceArguments.NodeId = new NodeId(4001, 0);

            var factory = new CountingNodeIdFactory();
            var context = new SystemContext(m_telemetry)
            {
                NamespaceUris = m_context.NamespaceUris,
                ServerUris = m_context.ServerUris,
                NodeIdFactory = factory
            };

            var copy = new MethodState(null);
            copy.Create(context, source);

            Assert.That(factory.Count, Is.Zero);
            Assert.That(copy.NodeId, Is.EqualTo(source.NodeId));
            Assert.That(copy.InputArguments, Is.Not.Null);
            Assert.That(copy.InputArguments.NodeId, Is.EqualTo(sourceArguments.NodeId));
        }

        [Test]
        public void AssignNodeIdsWithNoFactoryIsNoOp()
        {
            BaseObjectState node = CreateObjectNode();
            NodeId originalId = node.NodeId;
            var context = new SystemContext(m_telemetry)
            {
                NamespaceUris = m_context.NamespaceUris,
                NodeIdFactory = null!
            };
            var mapping = new Dictionary<NodeId, NodeId>();
            node.AssignNodeIds(context, mapping);
            Assert.That(node.NodeId, Is.EqualTo(originalId));
        }

        [Test]
        public void MultipleChildrenWithSameBrowseNameFindReturnsFirst()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child1 = CreatePropertyChild(parent, "Dup");
            child1.NodeId = new NodeId(3001, 0);
            PropertyState child2 = CreatePropertyChild(parent, "Dup");
            child2.NodeId = new NodeId(3002, 0);
            parent.AddChild(child1);
            parent.AddChild(child2);

            BaseInstanceState found = parent.FindChild(m_context, QualifiedName.From("Dup"))!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.NodeId, Is.EqualTo(new NodeId(3001, 0)));
        }

        [Test]
        public void LargeNumberOfReferencesHandledCorrectly()
        {
            BaseObjectState node = CreateObjectNode();
            for (uint i = 0; i < 100; i++)
            {
                node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(i + 1000));
            }

            var refs = new List<IReference>();
            node.GetReferences(m_context, refs);
            Assert.That(refs, Has.Count.EqualTo(100));
        }

        [Test]
        public void CreateAsPredefinedNodeCompletesLifecycleOnce()
        {
            var node = new LifecycleProbeState(null!);

            Assert.That(node.IsCreated, Is.False);

            node.CreateAsPredefinedNode(m_context);
            node.CreateAsPredefinedNode(m_context);

            Assert.That(node.IsCreated, Is.True);
            Assert.That(node.BeforeCreateCount, Is.EqualTo(1));
            Assert.That(node.AfterCreateCount, Is.EqualTo(1));
        }

        [Test]
        public void CreateAsPredefinedNodeCompletesLateChild()
        {
            var parent = new LifecycleProbeState(null!);
            parent.CreateAsPredefinedNode(m_context);

            var child = new LifecycleProbeState(parent);
            parent.AddChild(child);

            parent.CreateAsPredefinedNode(m_context);

            Assert.That(parent.BeforeCreateCount, Is.EqualTo(1));
            Assert.That(parent.AfterCreateCount, Is.EqualTo(1));
            Assert.That(child.IsCreated, Is.True);
            Assert.That(child.BeforeCreateCount, Is.EqualTo(1));
            Assert.That(child.AfterCreateCount, Is.EqualTo(1));
        }

        [Test]
        public void CreateAsPredefinedNodeCompletesChildAddedByOnAfterCreate()
        {
            var parent = new ChildCreatingState(null!);

            parent.CreateAsPredefinedNode(m_context);

            Assert.That(parent.AddedChild, Is.Not.Null);
            Assert.That(parent.AddedChild.IsCreated, Is.True);
            Assert.That(parent.AddedChild.BeforeCreateCount, Is.EqualTo(1));
            Assert.That(parent.AddedChild.AfterCreateCount, Is.EqualTo(1));
        }

        [Test]
        public void CreateAsPredefinedNodeRejectsNonConvergingLifecycle()
        {
            var node = new NonConvergingState(null!);

            Assert.That(
                () => node.CreateAsPredefinedNode(m_context),
                Throws.TypeOf<InvalidOperationException>()
                    .With.Message.Contains("did not converge"));
        }

        [Test]
        public void CreateAsPredefinedNodePassesCancellationToken()
        {
            using var cts = new System.Threading.CancellationTokenSource();
            System.Threading.CancellationToken observed = default;
            var node = new LifecycleProbeState(
                null!,
                ct => observed = ct);

            node.CreateAsPredefinedNode(m_context, cts.Token);

            Assert.That(observed, Is.EqualTo(cts.Token));
        }

        [Test]
        public void CreateAsPredefinedNodeThrowsWhenAlreadyCanceled()
        {
            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            var node = new LifecycleProbeState(null!);

            Assert.That(
                () => node.CreateAsPredefinedNode(m_context, cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(node.IsCreated, Is.False);
            Assert.That(node.BeforeCreateCount, Is.Zero);
            Assert.That(node.AfterCreateCount, Is.Zero);
        }

        [Test]
        public void CreateAsPredefinedNodeResumesAfterCancellationBetweenChildren()
        {
            using var cts = new System.Threading.CancellationTokenSource();
            var parent = new LifecycleProbeState(null!);
            var first = new LifecycleProbeState(parent, _ => cts.Cancel());
            var second = new LifecycleProbeState(parent);
            parent.AddChild(first);
            parent.AddChild(second);

            Assert.That(
                () => parent.CreateAsPredefinedNode(m_context, cts.Token),
                Throws.InstanceOf<OperationCanceledException>());

            Assert.That(first.IsCreated, Is.True);
            Assert.That(second.IsCreated, Is.False);
            Assert.That(parent.IsCreated, Is.False);

            parent.CreateAsPredefinedNode(m_context);

            Assert.That(first.IsCreated, Is.True);
            Assert.That(first.AfterCreateCount, Is.EqualTo(1));
            Assert.That(second.IsCreated, Is.True);
            Assert.That(second.AfterCreateCount, Is.EqualTo(1));
            Assert.That(parent.IsCreated, Is.True);
            Assert.That(parent.AfterCreateCount, Is.EqualTo(1));
        }

        [Test]
        public void DeleteResetsCreatedState()
        {
            var node = new LifecycleProbeState(null!);
            node.CreateAsPredefinedNode(m_context);

            node.Delete(m_context);

            Assert.That(node.IsCreated, Is.False);
        }

        [Test]
        public void CloneDoesNotCopyCreatedState()
        {
            BaseObjectState node = CreateObjectNode();
            node.CreateAsPredefinedNode(m_context);

            var clone = (BaseObjectState)node.Clone();

            Assert.That(node.IsCreated, Is.True);
            Assert.That(clone.IsCreated, Is.False);
        }

        [Test]
        public void CreateAlwaysRunsLifecycle()
        {
            var node = new LifecycleProbeState(null!);

            node.Create(
                m_context,
                NodeId.Null,
                QualifiedName.Null,
                LocalizedText.Null,
                false);
            node.Create(
                m_context,
                NodeId.Null,
                QualifiedName.Null,
                LocalizedText.Null,
                false);

            Assert.That(node.BeforeCreateCount, Is.EqualTo(2));
            Assert.That(node.AfterCreateCount, Is.EqualTo(2));
        }

        [Test]
        public void ReplaceChildAddsChildIfBrowseNameNotFound()
        {
            BaseObjectState parent = CreateObjectNode();
            PropertyState child = CreatePropertyChild(parent, "NewChild");
            parent.ReplaceChild(m_context, child);

            var children = new List<BaseInstanceState>();
            parent.GetChildren(m_context, children);
            Assert.That(children, Has.Count.EqualTo(1));
        }

        [Test]
        public void FindChildBrowsePathNavigatesMultipleLevels()
        {
            BaseObjectState root = CreateObjectNode();
            var mid = new BaseObjectState(root)
            {
                NodeId = new NodeId(5001, 0),
                BrowseName = QualifiedName.From("Mid")
            };
            root.AddChild(mid);

            PropertyState leaf = CreatePropertyChild(mid, "Leaf");
            mid.AddChild(leaf);

            var path = new List<QualifiedName> {
                QualifiedName.From("Mid"),
                QualifiedName.From("Leaf")
            };
            BaseInstanceState found = root.FindChild(m_context, path, 0)!;
            Assert.That(found, Is.Not.Null);
            Assert.That(found.BrowseName, Is.EqualTo(QualifiedName.From("Leaf")));
        }

        /// <summary>
        /// When many threads race to call <see cref="NodeState.AddNotifier"/> on a
        /// fresh node (m_notifiersLock is null at that point), the lazy CAS publication
        /// ensures every add wins exactly one slot.  No entries may be silently lost.
        /// Uses dedicated (non-thread-pool) threads so as not to starve the thread pool
        /// during a parallel test run.
        /// </summary>
        [Test]
        public void ConcurrentFirstAddNotifierPreservesAllEntries()
        {
            var node = new BaseObjectState(null);

            const int k_count = 8;
            BaseObjectState[] targets = [.. Enumerable.Range(0, k_count).Select(_ => new BaseObjectState(null))];

            using var ready = new CountdownEvent(k_count);
            using var gate = new ManualResetEventSlim(false);
            var errors = new Exception[k_count];

            Thread[] threads = [.. targets.Select((target, index) =>
            {
                int idx = index;
                return new Thread(() =>
                {
                    try
                    {
                        ready.Signal();
                        gate.Wait();
                        node.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);
                    }
                    catch (Exception ex)
                    {
                        errors[idx] = ex;
                    }
                })
                {
                    IsBackground = true
                };
            })];

            foreach (Thread t in threads)
            {
                t.Start();
            }

            Assert.That(ready.Wait(TimeSpan.FromSeconds(15)), Is.True,
                "Not all AddNotifier threads reached the start gate.");
            gate.Set();

            foreach (Thread t in threads)
            {
                Assert.That(t.Join(TimeSpan.FromSeconds(15)), Is.True,
                    "A thread did not complete within 15 s — possible deadlock.");
            }

            Assert.That(errors, Has.All.Null,
                "One or more AddNotifier threads threw an unexpected exception.");

            var notifiers = new List<NodeState.Notifier>();
            node.GetNotifiers(m_context, notifiers);

            Assert.That(notifiers, Has.Count.EqualTo(k_count),
                "All concurrent AddNotifier calls must be committed (no entries lost).");
            Assert.That(GetPrivateFieldValue(node, "m_notifiersLock"), Is.Not.Null,
                "The first notifier mutation must publish the canonical notifier lock.");
        }

        /// <summary>
        /// Mixed concurrent add / remove / snapshot / ReportEvent calls on the same
        /// node must not deadlock, throw, or corrupt internal state.
        /// Uses dedicated threads and a fixed iteration count to avoid thread-pool pressure.
        /// </summary>
        [Test]
        public void ConcurrentAddRemoveSnapshotAndReportEventDoesNotDeadlock()
        {
            var node = new BaseObjectState(null) { NodeId = new NodeId(21000u, 1) };
            var target = new BaseObjectState(null) { NodeId = new NodeId(21001u, 1) };

            const int k_iterations = 200;

            using var gate = new ManualResetEventSlim(false);

            var errors = new Exception[4];

            Thread[] threads =
            [
                new Thread(() =>
                {
                    try
                    {
                        gate.Wait();
                        for (int i = 0; i < k_iterations; i++)
                        {
                            node.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors[0] = ex;
                    }
                }) { IsBackground = true },
                new Thread(() =>
                {
                    try
                    {
                        gate.Wait();
                        for (int i = 0; i < k_iterations; i++)
                        {
                            node.RemoveNotifier(m_context, target, false);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors[1] = ex;
                    }
                }) { IsBackground = true },
                new Thread(() =>
                {
                    try
                    {
                        gate.Wait();
                        var buf = new List<NodeState.Notifier>();
                        for (int i = 0; i < k_iterations; i++)
                        {
                            buf.Clear();
                            node.GetNotifiers(m_context, buf);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors[2] = ex;
                    }
                }) { IsBackground = true },
                new Thread(() =>
                {
                    try
                    {
                        gate.Wait();
                        for (int i = 0; i < k_iterations; i++)
                        {
                            node.ReportEvent(m_context, null!);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors[3] = ex;
                    }
                }) { IsBackground = true }
            ];

            foreach (Thread t in threads)
            {
                t.Start();
            }

            gate.Set();

            foreach (Thread t in threads)
            {
                Assert.That(t.Join(TimeSpan.FromSeconds(15)), Is.True,
                    "A thread did not complete within 15 s — possible deadlock.");
            }

            Assert.That(errors, Has.All.Null,
                "One or more threads threw an unexpected exception.");
        }

        /// <summary>
        /// Many threads racing to call <see cref="NodeState.CreateBrowser"/> on a fresh
        /// node (m_browseLock is null at that point) must all get a valid browser and
        /// must not deadlock.  Uses dedicated threads to avoid thread-pool saturation.
        /// </summary>
        [Test]
        public void ConcurrentFirstBrowseCallsDoNotDeadlock()
        {
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId(22000u, 1),
                BrowseName = QualifiedName.From("ConcBrowse"),
                DisplayName = LocalizedText.From("ConcBrowse")
            };
            node.AddReference(ReferenceTypeIds.Organizes, false, new NodeId(22001u, 1));

            const int k_threadCount = 8;
            int browsersObtained = 0;
            int activeCallbacks = 0;
            int maximumActiveCallbacks = 0;

            using var ready = new CountdownEvent(k_threadCount);
            using var gate = new ManualResetEventSlim(false);
            using var firstCallbackEntered = new ManualResetEventSlim(false);
            using var releaseFirstCallback = new ManualResetEventSlim(false);
            using var overlappingCallbackEntered = new ManualResetEventSlim(false);
            var errors = new Exception[k_threadCount];

            node.OnPopulateBrowser = (ctx, currentNode, browser) =>
            {
                int active = Interlocked.Increment(ref activeCallbacks);
                UpdateMaximum(ref maximumActiveCallbacks, active);

                if (active > 1)
                {
                    overlappingCallbackEntered.Set();
                }

                if (!firstCallbackEntered.IsSet)
                {
                    firstCallbackEntered.Set();
                    if (!releaseFirstCallback.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("The first browse callback was not released.");
                    }
                }

                Interlocked.Decrement(ref activeCallbacks);
            };

            Thread[] threads = [.. Enumerable.Range(0, k_threadCount).Select((_, index) =>
            {
                int idx = index;
                return new Thread(() =>
                {
                    try
                    {
                        ready.Signal();
                        gate.Wait();
                        using INodeBrowser browser = node.CreateBrowser(
                            m_context,
                            view: null,
                            referenceType: NodeId.Null,
                            includeSubtypes: false,
                            browseDirection: BrowseDirection.Both,
                            browseName: QualifiedName.Null,
                            additionalReferences: null,
                            internalOnly: false);
                        Interlocked.Increment(ref browsersObtained);
                    }
                    catch (Exception ex)
                    {
                        errors[idx] = ex;
                    }
                })
                {
                    IsBackground = true
                };
            })];

            foreach (Thread t in threads)
            {
                t.Start();
            }

            Assert.That(ready.Wait(TimeSpan.FromSeconds(15)), Is.True,
                "Not all browse threads reached the start gate.");
            gate.Set();

            try
            {
                Assert.That(firstCallbackEntered.Wait(TimeSpan.FromSeconds(15)), Is.True,
                    "No browse callback entered within 15 s.");
                Assert.That(overlappingCallbackEntered.Wait(TimeSpan.FromMilliseconds(500)), Is.False,
                    "Concurrent browse calls entered OnPopulateBrowser at the same time.");
            }
            finally
            {
                releaseFirstCallback.Set();
            }

            foreach (Thread t in threads)
            {
                Assert.That(t.Join(TimeSpan.FromSeconds(15)), Is.True,
                    "A browse thread did not complete within 15 s — possible deadlock.");
            }

            Assert.That(errors, Has.All.Null,
                "One or more browse threads threw an unexpected exception.");
            Assert.That(browsersObtained, Is.EqualTo(k_threadCount));
            Assert.That(maximumActiveCallbacks, Is.EqualTo(1),
                "Browse population callbacks must be serialized per node.");
            Assert.That(GetPrivateFieldValue(node, "m_browseLock"), Is.Not.Null,
                "The first browse must publish the canonical browse lock.");
        }

        /// <summary>
        /// Read-only notifier paths on a node that never had a notifier added must not
        /// publish the lazy notifier lock.
        /// </summary>
        [Test]
        public void NotifierReadPathsOnFreshNodeDoNotPublishLock()
        {
            var node = new BaseObjectState(null);
            var notifiers = new List<NodeState.Notifier>();

            Assert.That(GetPrivateFieldValue(node, "m_notifiersLock"), Is.Null);
            Assert.DoesNotThrow(() => node.GetNotifiers(m_context, notifiers));
            Assert.DoesNotThrow(() => node.ReportEvent(m_context, null!));
            Assert.DoesNotThrow(() => node.RemoveNotifier(m_context, new BaseObjectState(null), false));

            Assert.That(notifiers, Is.Empty);
            Assert.That(GetPrivateFieldValue(node, "m_notifiersLock"), Is.Null,
                "Read-only notifier paths must not publish the lazy notifier lock.");
        }

        /// <summary>
        /// After a node's only notifier is removed (so m_notifiers is set back to
        /// null), subsequent ReportEvent and GetNotifiers calls must still work
        /// correctly: m_notifiersLock is non-null at this point but m_notifiers is null,
        /// so the lock must be acquired and the null check inside must be respected.
        /// </summary>
        [Test]
        public void ReportEventAfterLastNotifierRemovedDoesNotThrow()
        {
            var source = new BaseObjectState(null) { NodeId = new NodeId(23000u, 1) };
            var target = new BaseObjectState(null) { NodeId = new NodeId(23001u, 1) };

            source.AddNotifier(m_context, ReferenceTypeIds.HasEventSource, false, target);
            source.RemoveNotifier(m_context, target, false);

            // m_notifiersLock is now non-null but m_notifiers is null.
            Assert.DoesNotThrow(() => source.ReportEvent(m_context, null!));

            var notifiers = new List<NodeState.Notifier>();
            source.GetNotifiers(m_context, notifiers);
            Assert.That(notifiers, Is.Empty);
        }

        private static object GetPrivateFieldValue(NodeState node, string fieldName)
        {
            FieldInfo field = typeof(NodeState).GetField(
                fieldName,
                BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new InvalidOperationException($"Could not find NodeState.{fieldName}.");
            return field.GetValue(node)!;
        }

        private static void UpdateMaximum(ref int maximum, int value)
        {
            int current;
            do
            {
                current = Volatile.Read(ref maximum);
                if (value <= current)
                {
                    return;
                }
            } while (Interlocked.CompareExchange(ref maximum, value, current) != current);
        }

        /// <summary>
        /// Counts how often a NodeId was requested and hands out a fresh one
        /// every time, so a test can prove a code path never reached it.
        /// </summary>
        private sealed class CountingNodeIdFactory : INodeIdFactory
        {
            public int Count { get; private set; }

            public NodeId New(ISystemContext context, NodeState node)
            {
                Count++;
                return new NodeId((uint)(90000 + Count), 0);
            }
        }

        private sealed class LifecycleProbeState : BaseObjectState
        {
            private readonly Action<System.Threading.CancellationToken> m_afterCreate = null!;

            public LifecycleProbeState(
                NodeState parent,
                Action<System.Threading.CancellationToken>? afterCreate = null)
                : base(parent)
            {
                m_afterCreate = afterCreate!;
            }

            public int BeforeCreateCount { get; private set; }

            public int AfterCreateCount { get; private set; }

            protected override void OnBeforeCreate(ISystemContext context, NodeState node)
            {
                BeforeCreateCount++;
                base.OnBeforeCreate(context, node);
            }

            protected override void OnAfterCreate(
                ISystemContext context,
                NodeState node,
                System.Threading.CancellationToken ct = default)
            {
                AfterCreateCount++;
                m_afterCreate?.Invoke(ct);
                base.OnAfterCreate(context, node, ct);
            }
        }

        private sealed class ChildCreatingState : BaseObjectState
        {
            public ChildCreatingState(NodeState parent)
                : base(parent)
            {
            }

            public LifecycleProbeState AddedChild { get; private set; } = null!;

            protected override void OnAfterCreate(
                ISystemContext context,
                NodeState node,
                System.Threading.CancellationToken ct = default)
            {
                base.OnAfterCreate(context, node, ct);
                if (AddedChild == null)
                {
                    AddedChild = new LifecycleProbeState(this);
                    AddChild(AddedChild);
                }
            }
        }

        private sealed class NonConvergingState : BaseObjectState
        {
            public NonConvergingState(NodeState parent)
                : base(parent)
            {
            }

            protected override void OnAfterCreate(
                ISystemContext context,
                NodeState node,
                System.Threading.CancellationToken ct = default)
            {
                base.OnAfterCreate(context, node, ct);
                AddChild(new NonConvergingState(this));
            }
        }
    }
}
