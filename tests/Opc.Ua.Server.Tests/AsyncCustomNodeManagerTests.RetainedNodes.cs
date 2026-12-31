// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// MethodState exposes its typed property and an explicit child link to the same instance.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DeleteSubtreeVisitsTypedAndExplicitChildOnceAsync(bool service)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            ushort ns = manager.NamespaceIndex;
            var method = new MethodState(null)
            {
                NodeId = new NodeId(1u, ns),
                BrowseName = new QualifiedName("Method", ns)
            };
            var input = new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
            {
                NodeId = new NodeId(2u, ns),
                BrowseName = new QualifiedName(BrowseNames.InputArguments),
                ReferenceTypeId = ReferenceTypeIds.HasProperty
            };
            method.InputArguments = input;
            method.AddChild(input);
            var output = new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
            {
                NodeId = new NodeId(3u, ns),
                BrowseName = new QualifiedName(BrowseNames.OutputArguments),
                ReferenceTypeId = ReferenceTypeIds.HasProperty
            };
            method.OutputArguments = output;
            await manager.AddPredefinedNodePublicAsync(manager.SystemContext, method).ConfigureAwait(false);
            var children = new List<BaseInstanceState>();
            method.GetChildren(manager.SystemContext, children);
            Assert.That(children, Has.Count.EqualTo(3));
            Assert.That(children.FindAll(child => ReferenceEquals(child, input)), Has.Count.EqualTo(2));

            await DeleteTestNodeAsync(manager, method.NodeId, service).ConfigureAwait(false);
            Assert.That(manager.Find(method.NodeId), Is.Null);
            Assert.That(manager.Find(input.NodeId), Is.Null);
            Assert.That(manager.Find(output.NodeId), Is.Null);
            Assert.That(method.InputArguments, Is.Null);
            Assert.That(method.OutputArguments, Is.Null);
            Assert.That(input.Parent, Is.Null);
        }

        /// <summary>
        /// Removing the explicit link must not leave a generated slot that can reindex the deleted range.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DeleteSubtreeDetachesEveryGeneratedRangeLinkAsync(bool service)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            var analog = new AnalogItemState(null)
            {
                NodeId = new NodeId("Analog", manager.NamespaceIndex),
                BrowseName = new QualifiedName("Analog", manager.NamespaceIndex)
            };
            var range = new PropertyState<Range>.Implementation<StructureBuilder<Range>>(analog)
            {
                NodeId = new NodeId("Range", manager.NamespaceIndex),
                BrowseName = QualifiedName.From(BrowseNames.EURange),
                ReferenceTypeId = ReferenceTypeIds.HasProperty
            };
            analog.EURange = range;
            analog.AddChild(range);
            var labels = new PropertyState<ArrayOf<LocalizedText>>.Implementation<VariantBuilder>(analog)
            {
                NodeId = new NodeId("Labels", manager.NamespaceIndex),
                BrowseName = QualifiedName.From(BrowseNames.EnumStrings),
                ReferenceTypeId = ReferenceTypeIds.HasProperty
            };
            analog.EnumStrings = labels;
            await manager.AddPredefinedNodePublicAsync(manager.SystemContext, analog).ConfigureAwait(false);
            int removals = 0;
            manager.NodeRemovedCallback = (node, _) =>
            {
                if (ReferenceEquals(node, range))
                {
                    removals++;
                }
                return default;
            };

            await DeleteTestNodeAsync(manager, analog.NodeId, service).ConfigureAwait(false);
            Assert.That(removals, Is.EqualTo(1));
            Assert.That(analog.EURange, Is.Null);
            Assert.That(analog.EnumStrings, Is.Null);
            Assert.That(range.Parent, Is.Null);
            await manager.AddPredefinedNodePublicAsync(manager.SystemContext, analog).ConfigureAwait(false);
            Assert.That(manager.Find(analog.NodeId), Is.SameAs(analog));
            Assert.That(manager.Find(range.NodeId), Is.Null);
            Assert.That(manager.Find(labels.NodeId), Is.Null);
        }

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
        /// A master lookup takes precedence even over NodeId overrides, so it cannot coexist with a hold.
        /// </summary>
        [Test]
        public async Task MasterLookupAndRetainedNodeExcludeEachOtherAsync()
        {
            var manager = new TestableAsyncCustomNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId(123u, manager.NamespaceIndexes[0]),
                BrowseName = new QualifiedName("Retained", manager.NamespaceIndexes[0])
            };
            await manager.AddPredefinedNodePublicAsync(manager.SystemContext, node).ConfigureAwait(false);
            var lookup = new Mock<INodeManagerHandleLookup>(MockBehavior.Strict);
            dispatcher.SetHandleLookup(lookup.Object);
            Assert.That(dispatcher.TryAcquireRetainedNodeDependency(manager, node), Is.Null);
            dispatcher.SetHandleLookup(null);
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, node);
            Assert.That(hold, Is.Not.Null);
            Assert.That(() => dispatcher.SetHandleLookup(lookup.Object), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            hold!.Dispose();
            dispatcher.SetHandleLookup(lookup.Object);
            lookup.VerifyNoOtherCalls();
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
        /// DeleteNodes must reject a retained descendant without detaching its monitored source.
        /// </summary>
        [Test]
        public async Task DeleteNodesRejectsHeldDescendantBeforeReleasingSourcesAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            (BaseObjectState root, BaseDataVariableState child, IMonitoredItem item) =
                await AddMonitoredSubtreeAsync(manager).ConfigureAwait(false);
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, child);
            Assert.That(hold, Is.Not.Null);

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await DeleteTestNodeAsync(manager, root.NodeId, service: true).ConfigureAwait(false));

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(manager.DetachedNotificationCount, Is.Zero);
            Assert.That(manager.MonitoredItems[item.Id], Is.SameAs(item));
            Assert.That(manager.FindPredefinedNode<NodeState>(root.NodeId), Is.SameAs(root));
            Assert.That(child.Parent, Is.SameAs(root));
            hold!.Dispose();
            await DeleteTestNodeAsync(manager, root.NodeId, service: true).ConfigureAwait(false);
            Assert.That(manager.DetachedNotificationCount, Is.EqualTo(1));
            Assert.That(manager.FindPredefinedNode<NodeState>(child.NodeId), Is.Null);
        }

        /// <summary>
        /// Source cleanup permits unrelated edits, but neither new children nor holds on the reserved subtree.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SubtreeDeletionRejectsAttachmentAndHoldsDuringSourceReleaseAsync(bool service)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            (BaseObjectState root, BaseDataVariableState child, _) =
                await AddMonitoredSubtreeAsync(manager).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.MonitoredItemDetachedCallback = async ct =>
            {
                entered.TrySetResult(true);
                await resume.Task.WaitAsync(ct).ConfigureAwait(false);
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task deletion = DeleteTestNodeAsync(manager, root.NodeId, service, timeout.Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, child);
                Assert.That(hold, Is.Null);
                ushort ns = manager.NamespaceIndexes[0];
                var late = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Late", ns),
                    BrowseName = new QualifiedName("Late", ns)
                };
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await manager.AddressSpace.AddNodeAsync(
                        late, new AddNodeOptions { ParentId = child.NodeId }, timeout.Token).ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(late.Parent, Is.Null);
                Assert.That(manager.FindPredefinedNode<NodeState>(late.NodeId), Is.Null);
                using var context = new OperationContext(
                    new RequestHeader(), null!, RequestType.AddNodes, RequestLifetime.None, m_mockSession.Object);
                (ServiceResult result, _) = await manager.AddNodeAsync(
                    context,
                    new AddNodesItem
                    {
                        ParentNodeId = child.NodeId,
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        RequestedNewNodeId = late.NodeId,
                        BrowseName = late.BrowseName,
                        NodeClass = NodeClass.Object,
                        TypeDefinition = ObjectTypeIds.BaseObjectType
                    },
                    timeout.Token).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(child.FindChild(manager.SystemContext, late.BrowseName), Is.Null);
                await manager.AddressSpace.AddNodeAsync(late, timeout.Token).ConfigureAwait(false);
                using IDisposable? unrelated = dispatcher.TryAcquireRetainedNodeDependency(manager, late);
                Assert.That(unrelated, Is.Not.Null);
            }
            finally
            {
                resume.TrySetResult(true);
                await deletion.ConfigureAwait(false);
            }
            Assert.That(manager.FindPredefinedNode<NodeState>(root.NodeId), Is.Null);
            Assert.That(manager.FindPredefinedNode<NodeState>(child.NodeId), Is.Null);
        }

        /// <summary>
        /// Cleanup on the detach callback flow belongs to the deletion, unlike an independent request.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SourceDetachCanDeregisterCapturedChildOnlyOnOwningFlowAsync(bool service)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            (BaseObjectState root, BaseDataVariableState child, _) =
                await AddMonitoredSubtreeAsync(manager).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool? nested = null;
            manager.MonitoredItemDetachedCallback = async ct =>
            {
                entered.TrySetResult(true);
                await resume.Task.WaitAsync(ct).ConfigureAwait(false);
                nested = await manager.AddressSpace.RemoveNodeAsync(child.NodeId, ct).ConfigureAwait(false);
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task deletion = DeleteTestNodeAsync(manager, root.NodeId, service, timeout.Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(manager.Find(root.NodeId), Is.SameAs(root));
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await manager.AddressSpace.RemoveNodeAsync(child.NodeId, timeout.Token)
                        .ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            }
            finally
            {
                resume.TrySetResult(true);
                await deletion.ConfigureAwait(false);
            }
            Assert.That(nested, Is.False);
            Assert.That(manager.DetachedNotificationCount, Is.EqualTo(1));
            Assert.That(manager.Find(child.NodeId), Is.Null);
            Assert.That(manager.Find(root.NodeId), Is.Null);
        }

        /// <summary>
        /// Even a child linked outside the editor during cleanup cannot cause a partially committed deletion.
        /// </summary>
        [Test]
        public async Task LateHeldChildRejectsDeletionBeforeAnyNodeIsDetachedAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            (BaseObjectState root, BaseDataVariableState child, IMonitoredItem item) =
                await AddMonitoredSubtreeAsync(manager).ConfigureAwait(false);
            BaseDataVariableState late = await AddVariableAsync(manager, "Late", 1).ConfigureAwait(false);
            IDisposable? hold = null;
            manager.MonitoredItemDetachedCallback = _ =>
            {
                child.AddChild(late);
                hold = dispatcher.TryAcquireRetainedNodeDependency(manager, late);
                return default;
            };
            try
            {
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await manager.AddressSpace.RemoveNodeAsync(root.NodeId).ConfigureAwait(false));

                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(hold, Is.Not.Null);
                Assert.That(manager.Find(root.NodeId), Is.SameAs(root));
                Assert.That(manager.Find(child.NodeId), Is.SameAs(child));
                Assert.That(manager.Find(late.NodeId), Is.SameAs(late));
                Assert.That(child.Parent, Is.SameAs(root));
                Assert.That(late.Parent, Is.SameAs(child));
                Assert.That(manager.MonitoredItems[item.Id], Is.SameAs(item));
            }
            finally
            {
                manager.MonitoredItemDetachedCallback = null;
                hold?.Dispose();
            }
        }

        private async Task<(BaseObjectState Root, BaseDataVariableState Child, IMonitoredItem Item)>
            AddMonitoredSubtreeAsync(TestableAsyncCustomNodeManager manager)
        {
            ushort ns = manager.NamespaceIndexes[0];
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Root", ns),
                BrowseName = new QualifiedName("Root", ns)
            };
            var child = new BaseDataVariableState(root)
            {
                NodeId = new NodeId("Child", ns),
                BrowseName = new QualifiedName("Child", ns),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar,
                Value = 1,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
            root.AddChild(child);
            await manager.AddPredefinedNodePublicAsync(manager.SystemContext, root).ConfigureAwait(false);
            IMonitoredItem[] items = await CreateValueItemsAsync(manager, (child.NodeId, 100)).ConfigureAwait(false);
            return (root, child, items[0]);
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
