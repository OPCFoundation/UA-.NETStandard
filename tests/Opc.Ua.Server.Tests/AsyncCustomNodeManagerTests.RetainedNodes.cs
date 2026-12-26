// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// The final routing clear cannot strand unrelated managers when an application leaks a hold.
        /// </summary>
        [Test]
        public async Task DisposalReleasesOutstandingHoldsAndDisposesUnrelatedManagersAsync()
        {
            var manager = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            var other = new Mock<IAsyncNodeManager>();
            Mock<IDisposable> disposable = other.As<IDisposable>();
            other.SetupGet(m => m.NamespaceUris).Returns(Array.Empty<string>());
            await using MasterNodeManager dispatcher = CreateDispatcher(manager, other.Object);
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId(123u, manager.NamespaceIndexes[0]),
                BrowseName = new QualifiedName("Retained", manager.NamespaceIndexes[0])
            };
            await manager.AddPredefinedNodePublicAsync(manager.SystemContext, node).ConfigureAwait(false);
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, node);
            Assert.That(hold, Is.Not.Null);
            await dispatcher.DisposeAsync().ConfigureAwait(false);
            hold!.Dispose();
            await dispatcher.DisposeAsync().ConfigureAwait(false);
            disposable.Verify(m => m.Dispose(), Times.Once);
        }

        /// <summary>
        /// A retained descendant rejects deletion before its parent is removed. An unrelated manager
        /// may still index the same identifier and the original subtree can be deleted after release.
        /// </summary>
        [Test]
        public async Task HeldDescendantProtectsOnlyItsOwnGenerationAsync()
        {
            var owner = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            var other = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            await using MasterNodeManager dispatcher = CreateDispatcher(owner, other);
            ushort ns = owner.NamespaceIndexes[0];
            var parent = new BaseObjectState(null)
            {
                NodeId = new NodeId(1u, ns),
                BrowseName = new QualifiedName("Parent", ns)
            };
            var child = new BaseObjectState(parent)
            {
                NodeId = new NodeId(2u, ns),
                BrowseName = new QualifiedName("Child", ns),
                ReferenceTypeId = ReferenceTypeIds.HasComponent
            };
            parent.AddChild(child);
            await owner.AddPredefinedNodePublicAsync(owner.SystemContext, parent).ConfigureAwait(false);
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(owner, child);
            Assert.That(hold, Is.Not.Null);
            var replacement = new BaseObjectState(null) { NodeId = child.NodeId, BrowseName = child.BrowseName };
            await other.AddPredefinedNodePublicAsync(other.SystemContext, replacement).ConfigureAwait(false);
            Assert.That(other.FindPredefinedNode<NodeState>(child.NodeId), Is.SameAs(replacement));
            Assert.That(() => dispatcher.IndexManagedNode(
                owner, owner.SystemContext.NamespaceUris, owner.PredefinedNodes, replacement),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
            Assert.That(() => dispatcher.TryRemoveManagedNode(owner, owner.PredefinedNodes, child),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
            Assert.That(() => owner.ReplacePredefinedNode(child.NodeId, replacement),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await owner.DeleteNodeAsync(owner.SystemContext, parent.NodeId).ConfigureAwait(false));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(owner.FindPredefinedNode<NodeState>(parent.NodeId), Is.SameAs(parent));
            Assert.That(owner.FindPredefinedNode<NodeState>(child.NodeId), Is.SameAs(child));
            hold!.Dispose();
            Assert.That(await owner.DeleteNodeAsync(owner.SystemContext, parent.NodeId).ConfigureAwait(false), Is.True);
            Assert.That(owner.FindPredefinedNode<NodeState>(child.NodeId), Is.Null);
            Assert.That(other.FindPredefinedNode<NodeState>(child.NodeId), Is.SameAs(replacement));
        }

        /// <summary>
        /// A deep leaf participates in the same number of traversals as a shallow leaf.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SubtreeRemovalVisitsTheLeafIndependentlyOfDepthAsync(bool throughAddressSpace)
        {
            var manager = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            ushort ns = manager.NamespaceIndexes[0];
            int shallow = await CountVisitsAsync(2).ConfigureAwait(false);
            int deep = await CountVisitsAsync(32).ConfigureAwait(false);
            Assert.That(shallow, Is.Positive);
            Assert.That(deep, Is.EqualTo(shallow));

            async Task<int> CountVisitsAsync(int depth)
            {
                var root = new CountingChild(null)
                {
                    NodeId = new NodeId(1u, ns),
                    BrowseName = new QualifiedName("Root", ns)
                };
                CountingChild leaf = root;
                for (uint i = 2; i <= depth; i++)
                {
                    CountingChild parent = leaf;
                    leaf = new CountingChild(parent)
                    {
                        NodeId = new NodeId(i, ns),
                        BrowseName = new QualifiedName("Child", ns),
                        ReferenceTypeId = ReferenceTypeIds.HasComponent
                    };
                    parent.AddChild(leaf);
                }
                await manager.AddPredefinedNodePublicAsync(manager.SystemContext, root).ConfigureAwait(false);
                int before = leaf.Visits;
                if (throughAddressSpace)
                {
                    Assert.That(await manager.DeleteNodeAsync(manager.SystemContext, root.NodeId)
                        .ConfigureAwait(false), Is.True);
                }
                else
                {
                    await manager.RemovePredefinedNodeAsync(manager.SystemContext, root, [])
                        .ConfigureAwait(false);
                }
                Assert.That(manager.FindPredefinedNode<NodeState>(leaf.NodeId), Is.Null);
                return leaf.Visits - before;
            }
        }

        private sealed class CountingChild(NodeState? parent) : BaseObjectState(parent)
        {
            public int Visits { get; private set; }

            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                Visits++;
                base.GetChildren(context, children);
            }
        }
    }
}
