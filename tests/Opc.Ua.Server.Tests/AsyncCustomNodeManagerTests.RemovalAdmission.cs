// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// A resource released by its parent's callback can deregister a captured file without
        /// competing with the traversal that already removed the parent from the index.
        /// </summary>
        [Test]
        public async Task OwnedResourceCanDeregisterChildDuringParentRemovalAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseObjectState root = CreateRemovalNode(manager, "Machine");
            BaseObjectState child = CreateRemovalNode(manager, "File");
            root.AddChild(child);
            await manager.AddressSpace.AddNodeAsync(root).ConfigureAwait(false);
            int removals = 0;
            manager.NodeRemovedCallback = async (node, ct) =>
            {
                if (ReferenceEquals(node, root))
                {
                    Assert.That(manager.Find(child.NodeId), Is.SameAs(child));
                    Assert.That(await manager.AddressSpace.RemoveNodeAsync(child.NodeId, ct)
                        .ConfigureAwait(false), Is.False);
                }
                if (ReferenceEquals(node, child))
                {
                    removals++;
                }
            };
            Assert.That(await manager.AddressSpace.RemoveNodeAsync(root.NodeId).ConfigureAwait(false), Is.True);
            Assert.That(removals, Is.EqualTo(1));
            Assert.That(manager.Find(child.NodeId), Is.Null);
        }

        /// <summary>
        /// The first removal callback can deregister a file that teardown has not yet unindexed.
        /// </summary>
        [Test]
        public async Task OwnedResourceCanDeregisterChildDuringRoutedTeardownAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseObjectState root = CreateRemovalNode(manager, "Machine");
            BaseObjectState first = CreateRemovalNode(manager, "FirstFile");
            BaseObjectState second = CreateRemovalNode(manager, "SecondFile");
            root.AddChild(first);
            root.AddChild(second);
            await manager.AddressSpace.AddNodeAsync(root).ConfigureAwait(false);
            var removals = new List<NodeId>();
            manager.NodeRemovedCallback = async (node, ct) =>
            {
                removals.Add(node.NodeId);
                if (removals.Count == 1)
                {
                    // Index enumeration need not visit the parent before its children.
                    BaseObjectState child = ReferenceEquals(node, first) ? second : first;
                    await Task.Yield();
                    Assert.That(manager.Find(child.NodeId), Is.SameAs(child));
                    Assert.That(await manager.AddressSpace.RemoveNodeAsync(child.NodeId, ct)
                        .ConfigureAwait(false), Is.False);
                    Assert.That(manager.Find(child.NodeId), Is.SameAs(child));
                }
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await manager.DeleteAddressSpaceAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(removals, Is.EquivalentTo(new[] { root.NodeId, first.NodeId, second.NodeId }));
            Assert.That(manager.PredefinedNodes, Is.Empty);
        }

        /// <summary>
        /// A concurrent subtree removal can reject teardown without changing the generation's
        /// dependency admission, including when shutdown already closed it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TeardownDuringRemovalPreservesDependencyAdmissionAsync(bool shuttingDown)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseObjectState root = CreateRemovalNode(manager, "Root");
            BaseObjectState child = CreateRemovalNode(manager, "Child");
            BaseObjectState survivor = CreateRemovalNode(manager, "Survivor");
            root.AddChild(child);
            await manager.AddressSpace.AddNodeAsync(root).ConfigureAwait(false);
            await manager.AddressSpace.AddNodeAsync(survivor).ConfigureAwait(false);
            if (shuttingDown)
            {
                IManagedNodeHost host = dispatcher;
                Assert.That(host.CloseRetainedNodeDependencyAdmission(manager, allowExistingHolds: true), Is.True);
            }

            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.NodeRemovedCallback = async (node, ct) =>
            {
                if (ReferenceEquals(node, root))
                {
                    entered.TrySetResult(true);
                    await resume.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<bool> removal = manager.AddressSpace.RemoveNodeAsync(root.NodeId, timeout.Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(manager.Find(root.NodeId), Is.Null);
                Assert.That(manager.Find(child.NodeId), Is.SameAs(child));
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await manager.DeleteAddressSpaceAsync(timeout.Token).ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(() => child.AddChild(survivor), Throws.InvalidOperationException);
            }
            finally
            {
                resume.TrySetResult(true);
                await removal.ConfigureAwait(false);
            }
            Assert.That(manager.Find(child.NodeId), Is.Null);
            Assert.That(manager.Find(survivor.NodeId), Is.SameAs(survivor));
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, survivor);
            Assert.That(hold != null, Is.EqualTo(!shuttingDown));
        }

        /// <summary>
        /// An awaited removal callback cannot reparent an indexed node under a captured descendant.
        /// The independent node remains available for editing and retention.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RemovalCallbackCannotAttachIndexedChildAsync(bool service)
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseObjectState root = CreateRemovalNode(manager, "Root");
            BaseObjectState child = CreateRemovalNode(manager, "Child");
            BaseObjectState late = CreateRemovalNode(manager, "Late");
            BaseObjectState independent = CreateRemovalNode(manager, "Independent");
            root.AddChild(child);
            await manager.AddressSpace.AddNodeAsync(root).ConfigureAwait(false);
            await manager.AddressSpace.AddNodeAsync(late).ConfigureAwait(false);
            IDisposable? hold = null;
            manager.NodeRemovedCallback = async (node, ct) =>
            {
                if (ReferenceEquals(node, root))
                {
                    await Task.Yield();
                    Assert.That(() => child.AddChild(late), Throws.InvalidOperationException);
                    Assert.That(() => late.AddChild(child), Throws.InvalidOperationException);
                    Assert.That(() => late.ReplaceChild(manager.SystemContext, child),
                        Throws.InvalidOperationException);
                    Assert.That(child.Parent, Is.SameAs(root));
                    Assert.That(late.FindChild(manager.SystemContext, child.BrowseName), Is.Null);
                    hold = dispatcher.TryAcquireRetainedNodeDependency(manager, late);
                    Assert.That(() => child.ReplaceChild(manager.SystemContext, late),
                        Throws.InvalidOperationException);
                    using IDisposable? captured = dispatcher.TryAcquireRetainedNodeDependency(manager, child);
                    Assert.That(captured, Is.Null);
                    await manager.AddressSpace.AddNodeAsync(
                        independent, new AddNodeOptions { ParentId = late.NodeId }, ct).ConfigureAwait(false);
                }
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await DeleteTestNodeAsync(manager, root.NodeId, service, timeout.Token).ConfigureAwait(false);
                Assert.That(hold, Is.Not.Null);
                Assert.That(manager.Find(root.NodeId), Is.Null);
                Assert.That(manager.Find(child.NodeId), Is.Null);
                Assert.That(manager.Find(late.NodeId), Is.SameAs(late));
                Assert.That(late.Parent, Is.Null);
                Assert.That(child.FindChild(manager.SystemContext, late.BrowseName), Is.Null);
                Assert.That(manager.Find(independent.NodeId), Is.SameAs(independent));
                Assert.That(independent.Parent, Is.SameAs(late));
            }
            finally
            {
                hold?.Dispose();
            }
        }

        /// <summary>
        /// A still-routed manager must not admit a new model under a captured parent or as a new
        /// root while asynchronous teardown is cleaning up a different node.
        /// </summary>
        [Test]
        public async Task RoutedTeardownExcludesAdditionsAndRetainedDependenciesAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseDataVariableState first = await AddVariableAsync(manager, "First", 1).ConfigureAwait(false);
            BaseDataVariableState second = await AddVariableAsync(manager, "Second", 2).ConfigureAwait(false);
            var entered = new TaskCompletionSource<NodeState>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.NodeRemovedCallback = async (removed, ct) =>
            {
                entered.TrySetResult(ReferenceEquals(removed, first) ? second : first);
                await resume.Task.WaitAsync(ct).ConfigureAwait(false);
            };
            BaseObjectState late = CreateRemovalNode(manager, "Late");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task deletion = manager.DeleteAddressSpaceAsync(timeout.Token).AsTask();
            try
            {
                NodeState parent = await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(manager.Find(parent.NodeId), Is.SameAs(parent));
                using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, parent);
                Assert.That(hold, Is.Null);
                Assert.That(() => parent.AddChild(late), Throws.InvalidOperationException);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await manager.AddressSpace.AddNodeAsync(
                        late, new AddNodeOptions { ParentId = parent.NodeId }, timeout.Token).ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(() => manager.AddressSpace.AddNode(late), Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                Assert.That(() => manager.PredefinedNodes.TryAdd(late.NodeId, late),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                using var context = new OperationContext(
                    new RequestHeader(), null!, RequestType.AddNodes, RequestLifetime.None, m_mockSession.Object);
                (ServiceResult result, _) = await manager.AddNodeAsync(
                    context,
                    new AddNodesItem
                    {
                        ParentNodeId = parent.NodeId,
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        RequestedNewNodeId = late.NodeId,
                        BrowseName = late.BrowseName,
                        NodeClass = NodeClass.Object,
                        TypeDefinition = ObjectTypeIds.BaseObjectType
                    },
                    timeout.Token).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(parent.FindChild(manager.SystemContext, late.BrowseName), Is.Null);
                Assert.That(late.Parent, Is.Null);
                Assert.That(manager.Find(late.NodeId), Is.Null);
            }
            finally
            {
                resume.TrySetResult(true);
                await deletion.ConfigureAwait(false);
            }
            Assert.That(manager.PredefinedNodes, Is.Empty);
            await manager.AddressSpace.AddNodeAsync(late).ConfigureAwait(false);
            using IDisposable? after = dispatcher.TryAcquireRetainedNodeDependency(manager, late);
            Assert.That(after, Is.Null, "The routed generation has closed admission, not just the original IDs.");
        }

        /// <summary>
        /// An addition may have linked a child before its asynchronous instance hook finishes.
        /// Teardown cannot recursively delete that child or wait on the hook that requested it.
        /// </summary>
        [Test]
        public async Task TeardownRejectsInFlightChildRegistrationAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseObjectState child = CreateRemovalNode(manager, "Child");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ServiceResultException? failure = null;
            manager.DefinitionCallback = definition => definition.OnInstanceOf<BaseObjectState>(
                ObjectTypeIds.BaseObjectType,
                async (_, node) =>
                {
                    if (ReferenceEquals(node, child))
                    {
                        failure = await Assert.ThrowsAsync<ServiceResultException>(
                            async () => await manager.DeleteAddressSpaceAsync(timeout.Token).ConfigureAwait(false));
                    }
                },
                includeSubtypes: false);
            BaseDataVariableState parent = await AddVariableAsync(manager, "Parent", 1).ConfigureAwait(false);

            await manager.AddressSpace.AddNodeAsync(
                child, new AddNodeOptions { ParentId = parent.NodeId }, timeout.Token).ConfigureAwait(false);
            Assert.That(failure?.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(manager.Find(parent.NodeId), Is.SameAs(parent));
            Assert.That(parent.FindChild(manager.SystemContext, child.BrowseName), Is.SameAs(child));
            using IDisposable? hold = dispatcher.TryAcquireRetainedNodeDependency(manager, child);
            Assert.That(hold, Is.Not.Null);
        }

        /// <summary>
        /// A rejected teardown leaves the live manager able to accept additions and holds.
        /// </summary>
        [Test]
        public async Task RetainedNodeRejectsTeardownWithoutClosingAdditionsAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            await using MasterNodeManager dispatcher = CreateDispatcher(manager);
            BaseDataVariableState first = await AddVariableAsync(manager, "First", 1).ConfigureAwait(false);
            using IDisposable? firstHold = dispatcher.TryAcquireRetainedNodeDependency(manager, first);
            Assert.That(firstHold, Is.Not.Null);

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.DeleteAddressSpaceAsync().ConfigureAwait(false));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(manager.Find(first.NodeId), Is.SameAs(first));
            BaseObjectState second = CreateRemovalNode(manager, "Second");
            await manager.AddressSpace.AddNodeAsync(second, new AddNodeOptions { ParentId = first.NodeId })
                .ConfigureAwait(false);
            Assert.That(second.Parent, Is.SameAs(first));
            using IDisposable? secondHold = dispatcher.TryAcquireRetainedNodeDependency(manager, second);
            Assert.That(secondHold, Is.Not.Null);
        }

        private static BaseObjectState CreateRemovalNode(TestableAsyncCustomNodeManager manager, string name)
        {
            return new BaseObjectState(null)
            {
                NodeId = new NodeId(name, manager.NamespaceIndex),
                BrowseName = new QualifiedName(name, manager.NamespaceIndex),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType
            };
        }
    }
}
