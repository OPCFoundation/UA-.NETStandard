// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies the explicit custom handle lookup hook: the routing view and readiness it receives, and that dispatch
    /// never consults an obsolete lookup override that was not installed.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerLegacyLookupScopeTests
    {
        /// <summary>
        /// A custom lookup receives the operation's context, and its routing-table fallback
        /// resolves through the image the operation pinned, also after the lookup returned. A lookup
        /// without a context resolves on live routing.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CustomLookupResolvesThroughPinnedViewAsync(bool fail)
        {
            Mock<IServerInternal> server = CreateServer(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var table = new NodeManagerRoutingTable();
                await using var master = new ContextLookupMaster(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    table);
                server.SetupGet(value => value.NodeManager).Returns(master);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Read, RequestLifetime.None);
                var routing = (IRequestRouting)master;
                routing.PinRequest(context);
                NodeManagerRoutingTable.RoutingSnapshot pinned = context.RoutingSnapshot!;
                var nodeId = new NodeId("PinnedLookup", 1);
                NodeHandle handle = new();
                var published = new Mock<IAsyncNodeManager>();
                published.Setup(value => value.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(handle);
                table.Add(published.Object, [1]);
                master.Fail = fail;

                if (fail)
                {
                    await Assert.ThatAsync(
                        async () => await routing.GetManagerHandleAsync(context, nodeId, timeout.Token)
                            .ConfigureAwait(false),
                        Throws.TypeOf<InvalidOperationException>()
                            .With.Message.EqualTo(ContextLookupMaster.Error)).ConfigureAwait(false);
                }
                else
                {
                    (NodeHandle? pinnedHandle, IAsyncNodeManager? pinnedOwner) =
                        await routing.GetManagerHandleAsync(context, nodeId, timeout.Token).ConfigureAwait(false);
                    Assert.That(pinnedHandle, Is.Null);
                    Assert.That(pinnedOwner, Is.Null);
                }
                Assert.That(master.LastContext, Is.SameAs(context));
                Assert.That(context.RoutingSnapshot, Is.SameAs(pinned));
                published.Verify(
                    value => value.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()),
                    Times.Never);

                // The explicit context keeps selecting its pinned image after the lookup returned.
                (NodeHandle? laterHandle, IAsyncNodeManager? laterOwner) =
                    await master.LookupBaseAsync(context, nodeId, timeout.Token).ConfigureAwait(false);
                Assert.That(laterHandle, Is.Null);
                Assert.That(laterOwner, Is.Null);

                master.Fail = false;
                (NodeHandle? liveHandle, IAsyncNodeManager? liveOwner) =
                    await ((IMasterNodeManager)master).GetManagerHandleAsync(nodeId, timeout.Token)
                        .ConfigureAwait(false);
                Assert.That(liveHandle, Is.SameAs(handle));
                Assert.That(liveOwner, Is.SameAs(published.Object));
                Assert.That(master.LastContext, Is.Null);
            }
        }

        /// <summary>
        /// A custom lookup borrows the request's explicit readiness through the context;
        /// a context without readiness does not see a manager whose readiness is pending.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CustomLookupBorrowsExplicitReadinessAsync(bool withReadiness)
        {
            Mock<IServerInternal> server = CreateServer(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var table = new NodeManagerRoutingTable();
                await using var master = new ContextLookupMaster(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    table);
                server.SetupGet(value => value.NodeManager).Returns(master);
                var manager = new Mock<IAsyncNodeManager>();
                var nodeId = new NodeId("PendingLookup", 1);
                NodeHandle handle = new();
                manager.Setup(value => value.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(handle);
                NodeManagerGeneration generation = table.Generations.CreateAddition(manager.Object);
                generation.ReadinessPending = true;
                table.Add(manager.Object, [1]);

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var readiness = new NodeManagerReadinessScope(server.Object, generation);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Read, RequestLifetime.None)
                {
                    Readiness = withReadiness ? readiness : null
                };
                var routing = (IRequestRouting)master;
                routing.PinRequest(context);

                (NodeHandle? resolved, IAsyncNodeManager? owner) =
                    await routing.GetManagerHandleAsync(context, nodeId, timeout.Token).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(master.LastContext, Is.SameAs(context));
                    Assert.That(resolved, withReadiness ? Is.SameAs(handle) : Is.Null);
                    Assert.That(owner, withReadiness ? Is.SameAs(manager.Object) : Is.Null);
                    Assert.That(readiness.Includes(generation), Is.True);
                }
            }
        }

        /// <summary>
        /// A master that only overrides the obsolete lookup, without installing a lookup, is not consulted by
        /// service dispatch: the dispatcher does not select behavior by the master's runtime type.
        /// </summary>
        [Test]
        public async Task ObsoleteLookupOverrideWithoutOptInIsNotConsultedAsync()
        {
            Mock<IServerInternal> server = CreateServer(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var table = new NodeManagerRoutingTable();
                await using var master = new ObsoleteOverrideMaster(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    table);
                server.SetupGet(value => value.NodeManager).Returns(master);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Read, RequestLifetime.None);
                var routing = (IRequestRouting)master;
                routing.PinRequest(context);
                var nodeId = new NodeId("NotOverridden", 1);

                (NodeHandle? handle, IAsyncNodeManager? owner) =
                    await routing.GetManagerHandleAsync(context, nodeId, timeout.Token).ConfigureAwait(false);
                (NodeHandle? liveHandle, IAsyncNodeManager? liveOwner) =
                    await ((IMasterNodeManager)master).GetManagerHandleAsync(nodeId, timeout.Token)
                        .ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(master.Calls, Is.Zero);
                    Assert.That(handle, Is.Null);
                    Assert.That(owner, Is.Null);
                    Assert.That(liveHandle, Is.Null);
                    Assert.That(liveOwner, Is.Null);
                }
            }
        }

        /// <summary>
        /// A lookup installed on an undecorated master serves dispatch without deriving from the master, and
        /// removing it restores routing-table resolution.
        /// </summary>
        [Test]
        public async Task ComposedLookupServesDispatchUntilRemovedAsync()
        {
            Mock<IServerInternal> server = CreateServer(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var table = new NodeManagerRoutingTable();
                await using var master = new MasterNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    table);
                server.SetupGet(value => value.NodeManager).Returns(master);
                var nodeId = new NodeId("Proxied", 1);
                NodeHandle proxyHandle = new();
                var proxy = new Mock<IAsyncNodeManager>();
                var lookup = new Mock<INodeManagerHandleLookup>();
                lookup.Setup(value => value.GetManagerHandleAsync(
                        It.IsAny<OperationContext?>(), nodeId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync((proxyHandle, proxy.Object));
                master.SetHandleLookup(lookup.Object);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Read, RequestLifetime.None);
                var routing = (IRequestRouting)master;
                routing.PinRequest(context);

                (NodeHandle? handle, IAsyncNodeManager? owner) =
                    await routing.GetManagerHandleAsync(context, nodeId, timeout.Token).ConfigureAwait(false);
                master.SetHandleLookup(null);
                (NodeHandle? removedHandle, IAsyncNodeManager? removedOwner) =
                    await routing.GetManagerHandleAsync(context, nodeId, timeout.Token).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    // An external proxy owner is outside the managed routing lifetime and returned as is.
                    Assert.That(handle, Is.SameAs(proxyHandle));
                    Assert.That(owner, Is.SameAs(proxy.Object));
                    Assert.That(removedHandle, Is.Null);
                    Assert.That(removedOwner, Is.Null);
                }
                lookup.Verify(
                    value => value.GetManagerHandleAsync(context, nodeId, It.IsAny<CancellationToken>()),
                    Times.Once);
            }
        }

        private static Mock<IServerInternal> CreateServer(out MonitoredItemQueueFactory queues)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out queues);
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateServerNodeManager())
                .Returns(server.Object.NodeManager.ServerNodeManager!);
            server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
            return server;
        }

        /// <summary>
        /// Installs itself as the custom lookup and falls back to routing-table resolution.
        /// </summary>
        private sealed class ContextLookupMaster : MasterNodeManager, INodeManagerHandleLookup
        {
            /// <summary>
            /// Creates a master using the supplied routing owner.
            /// </summary>
            public ContextLookupMaster(
                IServerInternal server,
                ApplicationConfiguration configuration,
                NodeManagerRoutingTable table)
                : base(server, configuration, table)
            {
                SetHandleLookup(this);
            }

            /// <summary>
            /// The context the latest lookup invocation received.
            /// </summary>
            public OperationContext? LastContext { get; private set; }

            /// <summary>
            /// Whether the lookup throws instead of falling back.
            /// </summary>
            public bool Fail { get; set; }

            /// <summary>
            /// Invokes the routing-table lookup with an explicit context.
            /// </summary>
            public ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> LookupBaseAsync(
                OperationContext? context,
                NodeId nodeId,
                CancellationToken cancellationToken)
            {
                return ResolveManagerHandleAsync(context, nodeId, cancellationToken);
            }

            /// <inheritdoc/>
            ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> INodeManagerHandleLookup.GetManagerHandleAsync(
                OperationContext? context,
                NodeId nodeId,
                CancellationToken cancellationToken)
            {
                LastContext = context;
                if (Fail)
                {
                    throw new InvalidOperationException(Error);
                }
                return ResolveManagerHandleAsync(context, nodeId, cancellationToken);
            }

            /// <summary>The exception message used by the failure case.</summary>
            public const string Error = "Context lookup failed.";
        }

        /// <summary>
        /// Overrides the obsolete lookup without installing a lookup.
        /// </summary>
        private sealed class ObsoleteOverrideMaster : MasterNodeManager
        {
            /// <summary>
            /// Creates a master using the supplied routing owner.
            /// </summary>
            public ObsoleteOverrideMaster(
                IServerInternal server,
                ApplicationConfiguration configuration,
                NodeManagerRoutingTable table)
                : base(server, configuration, table)
            {
            }

            /// <summary>
            /// The number of times the override ran.
            /// </summary>
            public int Calls => Volatile.Read(ref m_calls);

            /// <inheritdoc/>
#pragma warning disable CS0672 // Member overrides obsolete member: the test pins that dispatch ignores it.
            public override ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
#pragma warning restore CS0672
                OperationContext? context,
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref m_calls);
                return new ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)>(
                    (new NodeHandle(), null));
            }

            private int m_calls;
        }
    }
}
