// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; the harness owns and disposes the managers it creates.
#pragma warning disable CA2000
// CS0618, UA0032: these tests exercise the obsolete address space helpers on purpose.
#pragma warning disable CS0618, UA0032

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// The obsolete 2.0 address space helpers of <see cref="AsyncCustomNodeManager"/>
    /// behave like the <see cref="IAddressSpaceEditor"/> call they forward to, and keep
    /// the model change behaviour of the 2.0 member.
    /// </summary>
    public sealed partial class AddressSpaceDefinitionTests
    {
        private static readonly string[] s_rootOnly = ["Root"];

        [Test]
        public async Task ObsoleteAddPredefinedNodeAsyncKeepsNodeIdsAndEmitsNoModelChangeAsync()
        {
            using Harness h = await CreateActivatedParentHarnessAsync().ConfigureAwait(false);
            BaseObjectState node = CreateObject(h.Context, "Shim", h.Namespace, ObjectTypeIds.BaseObjectType);

            await h.Manager.AddPredefinedNodeAsync(node).ConfigureAwait(false);

            Assert.That(h.Manager.AddressSpace.Find(new NodeId("Shim", h.Namespace)), Is.SameAs(node));
            Assert.That(ModelChanges(h), Is.Zero);
        }

        [Test]
        public async Task ObsoleteSynchronousAddsEmitNoModelChangeAsync()
        {
            using Harness h = await CreateActivatedParentHarnessAsync().ConfigureAwait(false);
            BaseObjectState first = CreateObject(h.Context, "Sync1", h.Namespace, ObjectTypeIds.BaseObjectType);
            BaseObjectState second = CreateObject(h.Context, "Sync2", h.Namespace, ObjectTypeIds.BaseObjectType);

            h.Manager.AddNode(first);
            h.Manager.CallAddPredefinedNodeSynchronously(second);

            Assert.That(h.Manager.AddressSpace.Find(first.NodeId), Is.SameAs(first));
            Assert.That(h.Manager.AddressSpace.Find(second.NodeId), Is.SameAs(second));
            Assert.That(ModelChanges(h), Is.Zero);
        }

        [Test]
        public async Task ObsoleteAddNodeAsyncAssignsNodeIdsUnderTheParentAndEmitsAModelChangeAsync()
        {
            using Harness h = await CreateActivatedParentHarnessAsync().ConfigureAwait(false);
            NodeState parent = h.Manager.AddressSpace.Find(new NodeId("Parent", h.Namespace))!;
            var child = new BaseObjectState(null)
            {
                BrowseName = new QualifiedName("Child", h.Namespace),
                DisplayName = new LocalizedText("Child"),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType
            };

            NodeId id = await h.Manager.AddNodeAsync(h.Context, parent.NodeId, child).ConfigureAwait(false);

            Assert.That(id.IsNull, Is.False);
            Assert.That(id, Is.EqualTo(child.NodeId));
            Assert.That(child.Parent, Is.SameAs(parent));
            Assert.That(h.Manager.AddressSpace.Find(id), Is.SameAs(child));
            Assert.That(ModelChanges(h), Is.EqualTo(1));
        }

        [Test]
        public async Task ObsoleteAddNodeAsyncRejectsAParentOfAnotherManagerAsync()
        {
            using Harness h = await CreateActivatedParentHarnessAsync().ConfigureAwait(false);
            BaseObjectState child = CreateObject(h.Context, "Orphan", h.Namespace, ObjectTypeIds.BaseObjectType);

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(async () => await h.Manager
                .AddNodeAsync(h.Context, ObjectIds.ObjectsFolder, child)
                .ConfigureAwait(false));

            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(h.Manager.AddressSpace.Find(child.NodeId), Is.Null);
        }

        [Test]
        public async Task ObsoleteCreateNodeAsyncCreatesUnderTheParentAndEmitsAModelChangeAsync()
        {
            using Harness h = await CreateActivatedParentHarnessAsync().ConfigureAwait(false);
            NodeState parent = h.Manager.AddressSpace.Find(new NodeId("Parent", h.Namespace))!;
            var instance = new FolderState(null);

            NodeId id = await h.Manager
                .CreateNodeAsync(
                    h.Context,
                    parent.NodeId,
                    ReferenceTypeIds.Organizes,
                    new QualifiedName("Created", h.Namespace),
                    instance)
                .ConfigureAwait(false);

            Assert.That(h.Manager.AddressSpace.Find(id), Is.SameAs(instance));
            Assert.That(instance.Parent, Is.SameAs(parent));
            Assert.That(instance.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(ModelChanges(h), Is.EqualTo(1));
        }

        [Test]
        public async Task ObsoleteDeleteNodeAsyncRemovesAndChoosesTheModelChangeAsync()
        {
            using Harness h = CreateHarness(
                definition => definition.AddNodes(context => [CreateTree(context, 0)]));
            await h.ActivateAsync().ConfigureAwait(false);

            bool removed = await h.Manager
                .DeleteNodeAsync(h.Context, new NodeId("Root.A", h.Namespace))
                .ConfigureAwait(false);
            Assert.That(removed, Is.True);
            Assert.That(Ids(h.Manager), Is.EquivalentTo(s_remainingIds));
            Assert.That(ModelChanges(h), Is.EqualTo(1));

            bool silent = await h.Manager
                .DeleteNodeAsync(h.Context, new NodeId("Root.B", h.Namespace), false, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(silent, Is.True);
            Assert.That(Ids(h.Manager), Is.EqualTo(s_rootOnly));
            Assert.That(ModelChanges(h), Is.EqualTo(1), "emitModelChange: false suppresses the event");

            Assert.That(
                await h.Manager.DeleteNodeAsync(h.Context, new NodeId("Root.B", h.Namespace)).ConfigureAwait(false),
                Is.False);
        }

        [Test]
        public async Task ObsoleteReplaceKeepsIdentityThroughTheClassAndTheInterfaceAsync()
        {
            using Harness h = CreateHarness(
                definition => definition.AddNodes(context => [CreateTree(context, 0)]));
            await h.ActivateAsync().ConfigureAwait(false);
            var id = new NodeId("Root.B", h.Namespace);
            var existing = (BaseInstanceState)h.Manager.AddressSpace.Find(id)!;
            NodeState root = existing.Parent!;

            BaseInstanceState replaced = null!;
            var folder = new FolderState(null);
            BaseInstanceState result = await h.Manager
                .ReplacePredefinedInstanceSubtypeAsync(h.Context, existing, folder, onReplaced: n => replaced = n)
                .ConfigureAwait(false);

            Assert.That(result, Is.SameAs(folder));
            Assert.That(replaced, Is.SameAs(folder));
            Assert.That(folder.NodeId, Is.EqualTo(id));
            Assert.That(folder.Parent, Is.SameAs(root));
            Assert.That(h.Manager.AddressSpace.Find(id), Is.SameAs(folder));

            IPredefinedNodeSubtypeReplacer replacer = h.Manager;
            var second = new FolderState(null);
            await replacer.ReplacePredefinedInstanceSubtypeAsync(h.Context, folder, second).ConfigureAwait(false);
            Assert.That(h.Manager.AddressSpace.Find(id), Is.SameAs(second));
        }

        [Test]
        public async Task ObsoleteAddReferenceFromNodeAsyncLinksBothEndsWithoutAModelChangeAsync()
        {
            using Harness h = CreateHarness(definition => definition.AddNodes(context =>
            [
                CreateObject(context, "Source", 0, ObjectTypeIds.BaseObjectType),
                CreateObject(context, "Target", 0, ObjectTypeIds.BaseObjectType)
            ]));
            await h.ActivateAsync().ConfigureAwait(false);
            NodeState source = h.Manager.AddressSpace.Find(new NodeId("Source", h.Namespace))!;
            NodeState target = h.Manager.AddressSpace.Find(new NodeId("Target", h.Namespace))!;
            // the 2.0 helper, like the shim, resolves the source through the master node manager.
            Mock.Get(h.Manager.Server.NodeManager)
                .Setup(m => m.GetManagerHandleAsync(source.NodeId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(
                    (new NodeHandle(source.NodeId, source), h.Manager)));

            await h.Manager
                .AddReferenceFromNodeAsync(target, source.NodeId, ReferenceTypeIds.Organizes, false)
                .ConfigureAwait(false);

            Assert.That(source.ReferenceExists(ReferenceTypeIds.Organizes, false, target.NodeId), Is.True);
            Assert.That(target.ReferenceExists(ReferenceTypeIds.Organizes, true, source.NodeId), Is.True);
            Assert.That(ModelChanges(h), Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ObsoleteAddExternalReferenceAsyncStagesTheExternalEndDuringActivationAsync(bool fail)
        {
            DefinitionTestNodeManager? manager = null;
            using Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateObject(context, "Staged", 0, ObjectTypeIds.BaseObjectType)])
                .Configure(async (activation, ct) =>
                {
                    NodeState target = activation.Editor.Find(new NodeId("Staged", activation.NamespaceIndexes[0]))!;
                    await manager!
                        .AddExternalReferenceAsync(target, ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, ct)
                        .ConfigureAwait(false);
                    if (fail)
                    {
                        throw new InvalidOperationException("The configure step failed.");
                    }
                }));
            manager = h.Manager;
            var host = new Dictionary<NodeId, IList<IReference>>();

            if (fail)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false));
                Assert.That(host, Is.Empty, "a failed activation publishes no reference to the rolled-back node");
                return;
            }

            await h.Manager.CreateAddressSpaceAsync(host).ConfigureAwait(false);
            NodeState staged = h.Manager.AddressSpace.Find(new NodeId("Staged", h.Namespace))!;
            Assert.That(staged.ReferenceExists(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder), Is.True);
            Assert.That(
                host[ObjectIds.ObjectsFolder].Any(r => !r.IsInverse && r.TargetId == staged.NodeId),
                Is.True,
                "the sealed activation hands the staged reference to the host");
            Assert.That(h.Events, Is.Empty);
        }

        [Test]
        public async Task ObsoleteAddExternalReferenceAsyncRejectsALocalSourceAsync()
        {
            using Harness h = CreateHarness(definition => definition.AddNodes(context =>
            [
                CreateObject(context, "Source", 0, ObjectTypeIds.BaseObjectType),
                CreateObject(context, "Target", 0, ObjectTypeIds.BaseObjectType)
            ]));
            await h.ActivateAsync().ConfigureAwait(false);
            NodeState target = h.Manager.AddressSpace.Find(new NodeId("Target", h.Namespace))!;

            await Assert.ThrowsAsync<ArgumentException>(async () => await h.Manager
                .AddExternalReferenceAsync(
                    target,
                    new NodeId("Source", h.Namespace),
                    ReferenceTypeIds.Organizes,
                    false)
                .ConfigureAwait(false));
        }

        [Test]
        public void ObsoleteNamespaceSettersRebindTheNamespaces()
        {
            using Harness h = CreateHarness();
            const string other = "http://test.org/UA/AddressSpaceDefinition/Other/";

            h.Manager.CallSetNamespaces(TestNamespaceUri, other);
            ushort otherIndex = (ushort)h.Context.NamespaceUris!.GetIndex(other);
            Assert.That(h.Manager.NamespaceUris, Is.EqualTo(new[] { TestNamespaceUri, other }));
            Assert.That(h.Manager.NamespaceIndexes, Does.Contain(otherIndex));

            h.Manager.CallSetNamespaceIndexes(otherIndex);
            Assert.That(h.Manager.NamespaceUris, Is.EqualTo(new[] { other }));
            Assert.That(h.Manager.NamespaceIndex, Is.EqualTo(otherIndex));

            h.Manager.SetNamespaceUris([TestNamespaceUri]);
            Assert.That(h.Manager.NamespaceUris, Is.EqualTo(new[] { TestNamespaceUri }));
            Assert.That(() => h.Manager.SetNamespaceUris(null!), Throws.ArgumentNullException);
        }

        [Test]
        public async Task ObsoleteHelpersAreRejectedInsideHooksLikeTheEditorAsync()
        {
            using Harness h = CreateHarness(definition => definition
                .OnInstanceOf<BaseObjectState>(
                    ObjectTypeIds.FolderType,
                    (context, _) => ((DefinitionTestNodeManager)context.NodeManager).AddNode(
                        CreateObject(context.SystemContext, "Nested", 1, ObjectTypeIds.BaseObjectType)),
                    includeSubtypes: false));
            await h.ActivateAsync().ConfigureAwait(false);

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await h.Manager
                .AddPredefinedNodeAsync(CreateObject(h.Context, "Folder", h.Namespace, ObjectTypeIds.FolderType))
                .ConfigureAwait(false));
        }

        private static async Task<Harness> CreateActivatedParentHarnessAsync()
        {
            Harness h = CreateHarness(definition => definition
                .AddNodes(context => [CreateObject(context, "Parent", 0, ObjectTypeIds.FolderType)]));
            await h.ActivateAsync().ConfigureAwait(false);
            Assert.That(ModelChanges(h), Is.Zero, "Activation emits no model change");
            return h;
        }

        private static int ModelChanges(Harness h)
        {
            lock (h.Events)
            {
                return h.Events.OfType<GeneralModelChangeEventState>().Count();
            }
        }

        private sealed partial class DefinitionTestNodeManager
        {
            public void CallAddPredefinedNodeSynchronously(NodeState node)
            {
                AddPredefinedNodeSynchronously(node);
            }

            public void CallSetNamespaces(params string[] namespaceUris)
            {
                SetNamespaces(namespaceUris);
            }

            public void CallSetNamespaceIndexes(params ushort[] namespaceIndexes)
            {
                SetNamespaceIndexes(namespaceIndexes);
            }

            public void SetNamespaceUris(IEnumerable<string> namespaceUris)
            {
                NamespaceUris = namespaceUris;
            }
        }
    }
}
