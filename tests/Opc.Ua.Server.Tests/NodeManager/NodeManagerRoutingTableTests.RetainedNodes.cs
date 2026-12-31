// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Language;
using NUnit.Framework;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerRoutingTableTests
    {
        /// <summary>
        /// The first matching handle wins, but a preceding manager with a different node can share the route.
        /// </summary>
        [Test]
        public async Task EarlierManagerCannotShadowRetainedNodeAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                TestableAsyncCustomNodeManager earlier = CreateIndexedOwner(server.Object);
                TestableAsyncCustomNodeManager owner = CreateIndexedOwner(server.Object);
                await using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [earlier, owner]);
                var node = new BaseObjectState(null) { NodeId = new NodeId(1u, owner.NamespaceIndex) };
                var shadow = new BaseObjectState(null) { NodeId = node.NodeId };
                var other = new BaseObjectState(null) { NodeId = new NodeId(2u, owner.NamespaceIndex) };
                NamespaceTable namespaces = server.Object.NamespaceUris;
                master.IndexManagedNode(owner, namespaces, owner.PredefinedNodes, node);
                master.IndexManagedNode(earlier, namespaces, earlier.PredefinedNodes, other);
                master.IndexManagedNode(earlier, namespaces, earlier.PredefinedNodes, shadow);
                Assert.That((await master.ResolveManagerHandleAsync(null, node.NodeId).ConfigureAwait(false))
                    .handle?.Node, Is.SameAs(shadow));
                Assert.That(master.TryAcquireRetainedNodeDependency(owner, node), Is.Null);

                Assert.That(master.TryRemoveManagedNode(earlier, earlier.PredefinedNodes, shadow), Is.True);
                using IDisposable? hold = master.TryAcquireRetainedNodeDependency(owner, node);
                Assert.That(hold, Is.Not.Null);
                Assert.That(() => master.IndexManagedNode(earlier, namespaces, earlier.PredefinedNodes, shadow),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                Assert.That(() => master.ReplaceManagedNode(earlier, earlier.PredefinedNodes, node.NodeId, shadow),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
                Assert.That((await master.ResolveManagerHandleAsync(null, node.NodeId).ConfigureAwait(false))
                    .handle?.Node, Is.SameAs(node));

                hold!.Dispose();
                master.IndexManagedNode(earlier, namespaces, earlier.PredefinedNodes, shadow);
                Assert.That((await master.ResolveManagerHandleAsync(null, node.NodeId).ConfigureAwait(false))
                    .handle?.Node, Is.SameAs(shadow));
            }
        }

        /// <summary>
        /// A reserved reorder must exclude competing writes even before it replaces the serving view.
        /// </summary>
        [Test]
        public async Task ReservedReorderProtectsAgainstEarlierIndexingAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                await using TestableAsyncCustomNodeManager competitor = CreateIndexedOwner(server.Object);
                var table = new NodeManagerRoutingTable();
                IAsyncNodeManager owner = CreateManager();
                ushort ns = competitor.NamespaceIndex;
                table.Add(owner, [ns]);
                table.Add(competitor, [ns]);
                var node = new BaseObjectState(null) { NodeId = new NodeId(1u, ns) };
                var shadow = new BaseObjectState(null) { NodeId = node.NodeId };
                NodeManagerRoutingTable.RoutingSnapshot current = table.Revision;
                var routes = new Dictionary<int, NodeManagerRoutingTable.RoutingOwner[]>
                {
                    [ns] = [current.Owners[1], current.Owners[0]]
                };
                using IDisposable? hold = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
                Assert.That(hold, Is.Not.Null);
                using (var prepared = new NodeManagerRoutingTable.PreparedRoutes(
                    table, current, current.With(routes: routes)))
                {
                    prepared.Reserve();
                    Assert.That(() => table.NodeIds.Index(
                        competitor, server.Object.NamespaceUris, competitor.PredefinedNodes, shadow, default),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                            .EqualTo(StatusCodes.BadInvalidState));
                }

                table.NodeIds.Index(
                    competitor, server.Object.NamespaceUris, competitor.PredefinedNodes, shadow, default);
                Assert.That(competitor.FindPredefinedNode<NodeState>(node.NodeId), Is.SameAs(shadow));
                Assert.That(() => table.Initialize(new Dictionary<int, List<IAsyncNodeManager>>
                {
                    [ns] = [competitor, owner]
                }), Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(table.Revision, Is.SameAs(current));
            }
        }

        /// <summary>
        /// An opaque earlier manager cannot establish a miss without an application callback.
        /// </summary>
        [Test]
        public void OpaqueEarlierRouteFailsClosedWithoutCallingTheManager()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager earlier = CreateManager();
            IAsyncNodeManager owner = CreateManager();
            table.Add(earlier, BatchNamespaceIndexes, visible: false);
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? hold = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(hold, Is.Not.Null);
            Assert.That(() => table.SetVisible(earlier, true), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            hold!.Dispose();
            table.SetVisible(earlier, true);
            Assert.That(table.TryAcquireRetainedNodeDependency(owner, node, () => node), Is.Null);
            Mock.Get(earlier).Verify(manager => manager.GetManagerHandleAsync(
                It.IsAny<NodeId>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// An empty predefined index is not a miss when the manager supplies its own handle lookup.
        /// </summary>
        [Test]
        public async Task CustomHandleLookupCannotBeExcludedByAnEmptyIndexAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                await using var earlier = new LookupCountingNodeManager(
                    server.Object, new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                var table = new NodeManagerRoutingTable();
                IAsyncNodeManager owner = CreateManager();
                table.Add(earlier, [earlier.NamespaceIndex]);
                table.Add(owner, [earlier.NamespaceIndex]);
                var node = new BaseObjectState(null) { NodeId = new NodeId(1u, earlier.NamespaceIndex) };
                Assert.That(table.TryAcquireRetainedNodeDependency(owner, node, () => node), Is.Null);
                Assert.That(earlier.HandleLookups(node.NodeId), Is.Zero);
            }
        }

        /// <summary>
        /// An exact override outside the namespace route takes precedence even when it is registered last.
        /// </summary>
        [Test]
        public void OnlyAnExactOverrideCanDisplaceTheRetainedOwner()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            IAsyncNodeManager overriding = CreateOverrideManager(node.NodeId);
            table.Add(owner, BatchNamespaceIndexes);
            table.Add(overriding, [], visible: false);
            using IDisposable? hold = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(hold, Is.Not.Null);
            table.Add(CreateOverrideManager(new NodeId(2u, 2)), []);
            Assert.That(() => table.SetVisible(overriding, true), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(table.IsVisible(overriding), Is.False);
            hold!.Dispose();
            table.SetVisible(overriding, true);
            Assert.That(table.TryAcquireRetainedNodeDependency(owner, node, () => node), Is.Null);
            using IDisposable? selected = table.TryAcquireRetainedNodeDependency(overriding, node, () => node);
            Assert.That(selected, Is.Not.Null);
        }

        /// <summary>
        /// An override and a hold conflict in either reservation order.
        /// </summary>
        [Test]
        public void ReservedOverrideAndRetainedNodeAreMutuallyExclusive()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using (NodeManagerRoutingTable.PreparedRoutes pending = PrepareRoutingCandidate(
                table, CreateOverrideManager(node.NodeId)))
            {
                pending.Reserve();
                Assert.That(table.TryAcquireRetainedNodeDependency(owner, node, () => node), Is.Null);
            }
            using IDisposable? hold = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(hold, Is.Not.Null);
            using NodeManagerRoutingTable.PreparedRoutes conflicting = PrepareRoutingCandidate(
                table, CreateOverrideManager(node.NodeId));
            Assert.That(conflicting.Reserve, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
        }

        /// <summary>
        /// Shutdown cuts off new leases without discarding the leases that direct disposal must reject.
        /// </summary>
        [Test]
        public void ShutdownClosesAdmissionWhileExistingHoldsDrain()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            Assert.That(table.CloseRetainedNodeDependencyAdmission(owner, allowExistingHolds: true), Is.False);
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? hold = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(hold, Is.Not.Null);
            Assert.That(() => table.CloseRetainedNodeDependencyAdmission(owner),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
            Assert.That(table.CloseRetainedNodeDependencyAdmission(owner, allowExistingHolds: true), Is.True);
            Assert.That(table.TryAcquireRetainedNodeDependency(owner, node, () => node), Is.Null);
            Assert.That(() => table.Remove(owner), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            hold!.Dispose();
            Assert.That(table.CloseRetainedNodeDependencyAdmission(owner), Is.True);
            table.Remove(owner);
            Assert.That(table, Is.Empty);
        }

        /// <summary>
        /// A failed historian withdrawal leaves the serving node protected. Releasing its original
        /// lease must not consume another lease acquired on the same generation after the failure.
        /// </summary>
        [TestCase(false, 2)]
        [TestCase(true, 1)]
        public async Task FailedClearPreservesRetainedNodesUntilRetryAsync(bool releaseOriginal, int outstanding)
        {
            var failure = new InvalidOperationException("Historian retirement failed.");
            var historian = new Mock<IHistorianProviderRegistry>();
            historian.As<IHistorianOwnedProviderRegistry>()
                .SetupSequence(value => value.RemoveOwnedRegistrations(It.IsAny<object>()))
                .Throws(failure)
                .Pass();
            IAsyncNodeManager owner = await CreateHistorianOwnerAsync(historian.Object).ConfigureAwait(false);
            await using ChangePreparer.StagingServer staging = ChangePreparer.GetServer(owner)!;
            PublishHistorian(owner, staging);

            var table = new NodeManagerRoutingTable();
            table.Add(owner, BatchNamespaceIndexes);
            NodeManagerRoutingTable.RoutingSnapshot serving = table.Revision;
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? original = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(original, Is.Not.Null);

            Assert.That(Assert.Throws<InvalidOperationException>(() => table.Clear()), Is.SameAs(failure));
            Assert.That(table.Revision, Is.SameAs(serving));
            Assert.That(() => table.BeginOwnedNodeMutation(owner, [node.NodeId]),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));

            using IDisposable? current = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(current, Is.Not.Null);
            if (releaseOriginal)
            {
                original!.Dispose();
            }
            Assert.That(() => table.Remove(owner), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(table.Clear(), Is.EqualTo(outstanding));
            Assert.That(table, Is.Empty);
        }

        /// <summary>
        /// Final disposal must release leases, withdraw even hidden registrations and dispose all
        /// visible managers whether or not the detach retry succeeds.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DisposalDrainsManagersAndHoldsAfterHistorianWithdrawalFailsAsync(bool failDetach)
        {
            var withdrawalFailure = new InvalidOperationException("Historian withdrawal failed.");
            List<Exception> expected = [withdrawalFailure];
            var historian = new Mock<IHistorianProviderRegistry>();
            ISetupSequentialAction withdrawals = historian.As<IHistorianOwnedProviderRegistry>()
                .SetupSequence(value => value.RemoveOwnedRegistrations(It.IsAny<object>()))
                .Throws(withdrawalFailure);
            if (failDetach)
            {
                var detachFailure = new InvalidOperationException("Historian withdrawal failed again on detach.");
                withdrawals.Throws(detachFailure);
                expected.Add(detachFailure);
            }
            withdrawals.Pass();
            var owner = new Mock<IAsyncNodeManager>();
            owner.As<IDisposable>();
            IAsyncNodeManager manager = await CreateHistorianOwnerAsync(historian.Object, owner).ConfigureAwait(false);
            await using ChangePreparer.StagingServer staging = ChangePreparer.GetServer(manager)!;
            PublishHistorian(manager, staging);

            var otherHistorian = new Mock<IHistorianProviderRegistry>();
            Mock<IHistorianOwnedProviderRegistry> remaining = otherHistorian.As<IHistorianOwnedProviderRegistry>();
            IAsyncNodeManager hidden = await CreateHistorianOwnerAsync(otherHistorian.Object).ConfigureAwait(false);
            await using ChangePreparer.StagingServer hiddenStaging = ChangePreparer.GetServer(hidden)!;
            PublishHistorian(hidden, hiddenStaging);

            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var factory = new Mock<IMainNodeManagerFactory>();
                factory.Setup(value => value.CreateServerNodeManager()).Returns(server.Object.ServerNodeManager!);
                server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                var table = new NodeManagerRoutingTable();
                using var master = new MasterNodeManager(
                    server.Object, new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    table);
                var unrelated = new Mock<IAsyncNodeManager>();
                unrelated.As<IAsyncDisposable>();
                table.Add(manager, BatchNamespaceIndexes);
                table.Add(hidden, [], visible: false);
                table.Add(unrelated.Object, []);
                NodeManagerGeneration generation = table.GetGeneration(manager);
                var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
                using IDisposable? hold = table.TryAcquireRetainedNodeDependency(manager, node, () => node);
                Assert.That(hold, Is.Not.Null);

                AggregateException failure = await Assert.ThrowsAsync<AggregateException>(
                    async () => await master.DisposeAsync().ConfigureAwait(false));
                Assert.That(failure.InnerExceptions, Is.EquivalentTo(expected));
                Assert.That(table.Revision.Generations, Is.Empty);
                Assert.That(() => table.NodeIds.CheckRetainedNodes(generation), Throws.Nothing);
                Assert.That(() => hold!.Dispose(), Throws.Nothing);

                AggregateException repeated = await Assert.ThrowsAsync<AggregateException>(
                    async () => await master.DisposeAsync().ConfigureAwait(false));
                Assert.That(repeated, Is.SameAs(failure));
                remaining.Verify(value => value.RemoveOwnedRegistrations(It.IsAny<object>()), Times.Once);
                owner.As<IDisposable>().Verify(value => value.Dispose(), Times.Once);
                unrelated.As<IAsyncDisposable>().Verify(value => value.DisposeAsync(), Times.Once);
            }
        }

        /// <summary>
        /// The shutdown warning counts leases, not distinct nodes, and late release cannot affect a new owner.
        /// </summary>
        [Test]
        public void ClearDropsEveryLeaseAndLateReleaseIsHarmless()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? first = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            using IDisposable? second = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(table.Clear(), Is.EqualTo(2));
            Assert.That(table, Is.Empty);
            IAsyncNodeManager next = CreateManager();
            table.Add(next, BatchNamespaceIndexes);
            using IDisposable? current = table.TryAcquireRetainedNodeDependency(next, node, () => node);
            first!.Dispose();
            second!.Dispose();
            Assert.That(() => table.Remove(next), Throws.TypeOf<ServiceResultException>());
            current!.Dispose();
            Assert.That(table.Clear(), Is.Zero);
        }

        /// <summary>
        /// Ordinary withdrawal must fail until the last independent hold is released.
        /// </summary>
        [Test]
        public void RetainedNodeProtectsItsRouteUntilTheLastRelease()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? first = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            using IDisposable? second = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Not.Null);
            first!.Dispose();
            first.Dispose();
            Assert.That(() => table.Remove(owner), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(() => table.BeginOwnedNodeMutation(owner, [node.NodeId]),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
            Assert.That(table, Has.Count.EqualTo(1));
            second!.Dispose();
            table.Remove(owner);
            Assert.That(table, Is.Empty);
        }

        /// <summary>
        /// A subtree reservation blocks first admission for every descendant and no unrelated node.
        /// </summary>
        [Test]
        public void FirstHoldCannotCrossAnActiveSubtreeMutation()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var child = new BaseObjectState(null) { NodeId = new NodeId(2u, 2) };
            var other = new BaseObjectState(null) { NodeId = new NodeId(3u, 2) };
            using (IDisposable? mutation = table.BeginOwnedNodeMutation(owner, [new NodeId(1u, 2), child.NodeId]))
            {
                Assert.That(mutation, Is.Not.Null);
                Assert.That(table.TryAcquireRetainedNodeDependency(owner, child, () => child), Is.Null);
                using IDisposable? allowed = table.TryAcquireRetainedNodeDependency(owner, other, () => other);
                Assert.That(allowed, Is.Not.Null);
            }
            Assert.That(table.TryAcquireRetainedNodeDependency(owner, child, () => other), Is.Null);
            using IDisposable? admitted = table.TryAcquireRetainedNodeDependency(owner, child, () => child);
            Assert.That(admitted, Is.Not.Null);
        }

        private static void PublishHistorian(IAsyncNodeManager owner, ChangePreparer.StagingServer staging)
        {
            ((IHistorianRegistryProvider)staging).HistorianRegistry.RegisterDefault(
                new Mock<IHistorianProvider>().Object);
            ChangePreparer.Bind(owner);
            Assert.That(ChangePreparer.PublishHistorianRegistrations(owner), Is.True);
        }

        private static ValueTask<IAsyncNodeManager> CreateHistorianOwnerAsync(
            IHistorianProviderRegistry historian,
            Mock<IAsyncNodeManager>? manager = null)
        {
            var server = new Mock<IServerInternal>();
            server.As<IHistorianRegistryProvider>()
                .SetupGet(value => value.HistorianRegistry)
                .Returns(historian);
            var namespaces = new NamespaceTable();
            var serverUris = new StringTable();
            ITelemetryContext telemetry = new Mock<ITelemetryContext>().Object;
            var factory = (EncodeableFactory)EncodeableFactory.Create();
            server.SetupGet(value => value.NamespaceUris).Returns(namespaces);
            server.SetupGet(value => value.ServerUris).Returns(serverUris);
            server.SetupGet(value => value.TypeTree).Returns(new TypeTable(namespaces));
            server.SetupGet(value => value.Factory).Returns(factory);
            server.SetupGet(value => value.Telemetry).Returns(telemetry);
            server.SetupGet(value => value.MessageContext).Returns(new ServiceMessageContext(telemetry, factory)
            {
                NamespaceUris = namespaces,
                ServerUris = serverUris
            });
            server.SetupGet(value => value.DefaultSystemContext).Returns(() => new ServerSystemContext(server.Object));

            manager ??= new Mock<IAsyncNodeManager>();
            _ = manager.As<INodeManagerReadinessNotification>();
            manager.SetupGet(value => value.NamespaceUris).Returns(Array.Empty<string>());
            return new ChangePreparer(server.Object).CreateNodeManagerAsync(
                NodeManagerLifecycleChangeSetCleanupTests.CreateFactory(manager),
                new ApplicationConfiguration(), false, _ => false, CancellationToken.None);
        }

        private static TestableAsyncCustomNodeManager CreateIndexedOwner(IServerInternal server)
        {
            return new TestableAsyncCustomNodeManager(
                server, new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
        }
    }
}
