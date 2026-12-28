// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Registration and removal of deeply nested subtrees.
    /// </summary>
    public partial class AsyncCustomNodeManagerNodeManagementTests
    {
        private const int kDeepChainLength = 10_000;

        [Test]
        public async Task DeleteNodeRemovesADeepChainBuiltWithAddNodesAsync()
        {
            using Harness h = CreateHarness(allowNodeManagement: true);
            h.Manager.MaxAddNodesDepth = 0;
            NodeId anchorId = await h.AddObjectAsync("Anchor").ConfigureAwait(false);
            NodeId parentId = anchorId;
            NodeId rootId = NodeId.Null;
            for (int ii = 0; ii < kDeepChainLength; ii++)
            {
                (ServiceResult added, NodeId nodeId) = await h.Manager
                    .AddNodeAsync(h.OperationContext, CreateChainItem(h, parentId, ii))
                    .ConfigureAwait(false);
                Assert.That(added.StatusCode, Is.EqualTo(StatusCodes.Good));
                parentId = nodeId;
                if (ii == 0)
                {
                    rootId = nodeId;
                }
            }

            ServiceResult result = await h.Manager
                .DeleteNodeAsync(h.OperationContext, new DeleteNodesItem { NodeId = rootId })
                .ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(h.Manager.PredefinedNodes.ContainsKey(rootId), Is.False);
                Assert.That(h.Manager.PredefinedNodes.ContainsKey(parentId), Is.False);
                Assert.That(h.Manager.PredefinedNodes.ContainsKey(anchorId), Is.True);
            }
        }

        [Test]
        public async Task AddNodeRejectsANodeBelowTheDepthLimitAsync()
        {
            using Harness h = CreateHarness(allowNodeManagement: true);
            h.Manager.MaxAddNodesDepth = 3;
            NodeId level1 = await h.AddObjectAsync("Anchor").ConfigureAwait(false);
            (ServiceResult result2, NodeId level2) = await h.Manager
                .AddNodeAsync(h.OperationContext, CreateChainItem(h, level1, 1)).ConfigureAwait(false);
            (ServiceResult result3, NodeId level3) = await h.Manager
                .AddNodeAsync(h.OperationContext, CreateChainItem(h, level2, 2)).ConfigureAwait(false);
            (ServiceResult tooDeep, NodeId level4) = await h.Manager
                .AddNodeAsync(h.OperationContext, CreateChainItem(h, level3, 3)).ConfigureAwait(false);
            (ServiceResult sibling, _) = await h.Manager
                .AddNodeAsync(h.OperationContext, CreateChainItem(h, level2, 4)).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result2.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result3.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(tooDeep.StatusCode, Is.EqualTo(StatusCodes.BadReferenceNotAllowed));
                Assert.That(level4.IsNull, Is.True);
                Assert.That(
                    h.Manager.PredefinedNodes.ContainsKey(new NodeId(4u, h.Manager.NamespaceIndexes[0])),
                    Is.False);
                Assert.That(sibling.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
        }

        [Test]
        public async Task AddNodesDepthDoesNotCountNodesOfOtherNodeManagersAsync()
        {
            using Harness h = CreateHarness(allowNodeManagement: true);
            h.Manager.MaxAddNodesDepth = 2;
            ushort ns = h.Manager.NamespaceIndexes[0];
            var foreign = new BaseObjectState(null)
            {
                NodeId = new NodeId("Foreign", 0),
                BrowseName = new QualifiedName("Foreign")
            };
            var root = new BaseObjectState(foreign)
            {
                NodeId = new NodeId("LocalRoot", ns),
                BrowseName = new QualifiedName("LocalRoot", ns),
                ReferenceTypeId = ReferenceTypeIds.HasComponent
            };
            foreign.AddChild(root);
            await h.Manager.AddPredefinedNodeAsyncPublic(h.Context, root).ConfigureAwait(false);

            (ServiceResult result2, NodeId level2) = await h.Manager
                .AddNodeAsync(h.OperationContext, CreateChainItem(h, root.NodeId, 1)).ConfigureAwait(false);
            (ServiceResult result3, _) = await h.Manager
                .AddNodeAsync(h.OperationContext, CreateChainItem(h, level2, 2)).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result2.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result3.StatusCode, Is.EqualTo(StatusCodes.BadReferenceNotAllowed));
            }
        }

        [Test]
        public async Task AddNodesDepthIsCheckedAfterAnEditInProgressAsync()
        {
            using Harness h = CreateHarness(allowNodeManagement: true);
            h.Manager.MaxAddNodesDepth = 2;
            ushort ns = h.Manager.NamespaceIndexes[0];
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("EditedRoot", ns),
                BrowseName = new QualifiedName("EditedRoot", ns),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType
            };
            var parent = new BaseObjectState(root)
            {
                NodeId = new NodeId("EditedParent", ns),
                BrowseName = new QualifiedName("EditedParent", ns),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = ObjectTypeIds.BaseObjectType
            };
            root.AddChild(parent);
            using var editStarted = new ManualResetEventSlim();
            using var continueEdit = new ManualResetEventSlim();
            h.Manager.BeforeRegistration = _ =>
            {
                editStarted.Set();
                continueEdit.Wait(TimeSpan.FromSeconds(30));
            };

            var edit = Task.Run(() => h.Manager.AddPredefinedNodeSynchronouslyPublic(root));
            Task<(ServiceResult result, NodeId addedNodeId)> add;
            try
            {
                Assert.That(editStarted.Wait(TimeSpan.FromSeconds(30)), Is.True);
                // the edit holds the gate and has not registered the parent yet.
                add = h.Manager.AddNodeAsync(h.OperationContext, CreateChainItem(h, parent.NodeId, 1)).AsTask();
                Assert.That(add.IsCompleted, Is.False);
            }
            finally
            {
                continueEdit.Set();
                await edit.ConfigureAwait(false);
            }

            (ServiceResult result, _) = await add.ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadReferenceNotAllowed));
        }

        [Test]
        public void AddNodesDepthIsLimitedByDefault()
        {
            using Harness h = CreateHarness(allowNodeManagement: true);

            Assert.That(h.Manager.MaxAddNodesDepth, Is.EqualTo(256u));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RegistrationIndexesADeepSubtreeAsync(bool synchronously)
        {
            using Harness h = CreateHarness();
            BaseObjectState root = CreateDeepSubtree(h, out BaseObjectState last);

            if (synchronously)
            {
                h.Manager.AddPredefinedNodeSynchronouslyPublic(root);
            }
            else
            {
                await h.Manager.AddPredefinedNodeAsyncPublic(h.Context, root).ConfigureAwait(false);
            }

            Assert.That(h.Manager.PredefinedNodes, Has.Count.EqualTo(kDeepChainLength));
            Assert.That(h.Manager.PredefinedNodes[last.NodeId], Is.SameAs(last));
        }

        private static AddNodesItem CreateChainItem(Harness h, NodeId parentId, int level)
        {
            ushort ns = h.Manager.NamespaceIndexes[0];
            return new AddNodesItem
            {
                ParentNodeId = parentId,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                RequestedNewNodeId = new NodeId((uint)level + 1, ns),
                BrowseName = new QualifiedName($"Level{level}", ns),
                NodeClass = NodeClass.Object,
                TypeDefinition = ObjectTypeIds.BaseObjectType
            };
        }

        private static BaseObjectState CreateDeepSubtree(Harness h, out BaseObjectState last)
        {
            ushort ns = h.Manager.NamespaceIndexes[0];
            BaseObjectState? root = null;
            last = null!;
            for (int ii = 0; ii < kDeepChainLength; ii++)
            {
                var node = new BaseObjectState(last)
                {
                    NodeId = new NodeId((uint)ii + 1, ns),
                    BrowseName = new QualifiedName("Level", ns),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent
                };
                last?.AddChild(node);
                root ??= node;
                last = node;
            }
            return root!;
        }
    }
}
