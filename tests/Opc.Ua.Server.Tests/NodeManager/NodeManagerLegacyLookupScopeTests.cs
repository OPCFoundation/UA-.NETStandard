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
    /// Verifies the routing view and readiness a derived master's lookup override receives.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerLegacyLookupScopeTests
    {
        /// <summary>
        /// An override of the context overload receives the operation's context, and its base delegation
        /// resolves through the image the operation pinned, also after the override returned. A lookup
        /// without a context resolves on live routing.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ContextLookupOverrideResolvesThroughPinnedViewAsync(bool fail)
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
                object handle = new();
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
                    (object? pinnedHandle, IAsyncNodeManager? pinnedOwner) =
                        await routing.GetManagerHandleAsync(context, nodeId, timeout.Token).ConfigureAwait(false);
                    Assert.That(pinnedHandle, Is.Null);
                    Assert.That(pinnedOwner, Is.Null);
                }
                Assert.That(master.LastContext, Is.SameAs(context));
                Assert.That(context.RoutingSnapshot, Is.SameAs(pinned));
                published.Verify(
                    value => value.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()),
                    Times.Never);

                // The explicit context keeps selecting its pinned image after the override returned.
                (object? laterHandle, IAsyncNodeManager? laterOwner) =
                    await master.LookupBaseAsync(context, nodeId, timeout.Token).ConfigureAwait(false);
                Assert.That(laterHandle, Is.Null);
                Assert.That(laterOwner, Is.Null);

                master.Fail = false;
                (object? liveHandle, IAsyncNodeManager? liveOwner) =
                    await ((IMasterNodeManager)master).GetManagerHandleAsync(nodeId, timeout.Token)
                        .ConfigureAwait(false);
                Assert.That(liveHandle, Is.SameAs(handle));
                Assert.That(liveOwner, Is.SameAs(published.Object));
                Assert.That(master.LastContext, Is.Null);
            }
        }

        /// <summary>
        /// An override of the context overload borrows the request's explicit readiness through the context;
        /// a context without readiness does not see a manager whose readiness is pending.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ContextLookupOverrideBorrowsExplicitReadinessAsync(bool withReadiness)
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
                object handle = new();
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

                (object? resolved, IAsyncNodeManager? owner) =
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
        /// An override of the obsolete context-free overload is still called by service dispatch and does not
        /// fail. It receives no context, so its base delegation resolves on live routing without the request's
        /// readiness, and dispatch still confines a managed owner to the pinned image.
        /// </summary>
        [Test]
        public async Task ObsoleteLookupOverrideStillDispatchesWithoutContextAsync()
        {
            Mock<IServerInternal> server = CreateServer(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var table = new NodeManagerRoutingTable();
                await using var master = new LegacyLookupMaster(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    table);
                server.SetupGet(value => value.NodeManager).Returns(master);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

                var pending = new Mock<IAsyncNodeManager>();
                var pendingId = new NodeId("LegacyPending", 1);
                pending.Setup(value => value.GetManagerHandleAsync(pendingId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new object());
                NodeManagerGeneration generation = table.Generations.CreateAddition(pending.Object);
                generation.ReadinessPending = true;
                table.Add(pending.Object, [1]);

                using var readiness = new NodeManagerReadinessScope(server.Object, generation);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Read, RequestLifetime.None)
                {
                    Readiness = readiness
                };
                var routing = (IRequestRouting)master;
                routing.PinRequest(context);

                var laterId = new NodeId("LegacyLater", 2);
                var later = new Mock<IAsyncNodeManager>();
                later.Setup(value => value.GetManagerHandleAsync(laterId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new object());
                table.Add(later.Object, [2]);

                (object? pendingHandle, IAsyncNodeManager? pendingOwner) =
                    await routing.GetManagerHandleAsync(context, pendingId, timeout.Token).ConfigureAwait(false);
                (object? laterHandle, IAsyncNodeManager? laterOwner) =
                    await routing.GetManagerHandleAsync(context, laterId, timeout.Token).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(master.LookupCount, Is.EqualTo(2));
                    Assert.That(pendingHandle, Is.Null);
                    Assert.That(pendingOwner, Is.Null);
                    Assert.That(laterHandle, Is.Null);
                    Assert.That(laterOwner, Is.Null);
                }
            }
        }

        private static Mock<IServerInternal> CreateServer(out MonitoredItemQueueFactory queues)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out queues);
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateConfigurationNodeManager())
                .Returns(server.Object.NodeManager.ConfigurationNodeManager!);
            factory.Setup(value => value.CreateDiagnosticsNodeManager())
                .Returns(server.Object.NodeManager.DiagnosticsNodeManager);
            factory.Setup(value => value.CreateCoreNodeManager(It.IsAny<ushort>()))
                .Returns(server.Object.CoreNodeManager);
            server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
            return server;
        }

        /// <summary>
        /// Overrides the context lookup and delegates to the base implementation.
        /// </summary>
        private sealed class ContextLookupMaster : MasterNodeManager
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
            }

            /// <summary>
            /// The context the latest override invocation received.
            /// </summary>
            public OperationContext? LastContext { get; private set; }

            /// <summary>
            /// Whether the override throws instead of delegating.
            /// </summary>
            public bool Fail { get; set; }

            /// <summary>
            /// Invokes the base lookup with an explicit context.
            /// </summary>
            public ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> LookupBaseAsync(
                OperationContext? context,
                NodeId nodeId,
                CancellationToken cancellationToken)
            {
                return base.GetManagerHandleAsync(context, nodeId, cancellationToken);
            }

            /// <inheritdoc/>
            public override ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
                OperationContext? context,
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                LastContext = context;
                if (Fail)
                {
                    throw new InvalidOperationException(Error);
                }
                return base.GetManagerHandleAsync(context, nodeId, cancellationToken);
            }

            /// <summary>The exception message used by the failure case.</summary>
            public const string Error = "Context lookup failed.";
        }

        /// <summary>
        /// Overrides only the obsolete context-free lookup and delegates to the base implementation.
        /// </summary>
        private sealed class LegacyLookupMaster : MasterNodeManager
        {
            /// <summary>
            /// Creates a master using the supplied routing owner.
            /// </summary>
            public LegacyLookupMaster(
                IServerInternal server,
                ApplicationConfiguration configuration,
                NodeManagerRoutingTable table)
                : base(server, configuration, table)
            {
            }

            /// <summary>
            /// Gets the number of legacy override invocations.
            /// </summary>
            public int LookupCount => Volatile.Read(ref m_lookupCount);

            /// <inheritdoc/>
#pragma warning disable CS0672 // Member overrides obsolete member
            public override ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
                NodeId nodeId,
                CancellationToken cancellationToken = default)
#pragma warning restore CS0672 // Member overrides obsolete member
            {
                Interlocked.Increment(ref m_lookupCount);
#pragma warning disable CS0618 // Type or member is obsolete
                return base.GetManagerHandleAsync(nodeId, cancellationToken);
#pragma warning restore CS0618 // Type or member is obsolete
            }

            private int m_lookupCount;
        }
    }
}
