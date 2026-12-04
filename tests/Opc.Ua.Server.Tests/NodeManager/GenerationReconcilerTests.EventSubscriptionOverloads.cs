// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class GenerationReconcilerTests
    {
        /// <summary>
        /// A manager that overrides only the obsolete event subscription overloads, or only their replacements,
        /// is reached through both the framework and the obsolete entry point, and subscribes and releases its
        /// root without failing.
        /// </summary>
        /// <param name="obsoleteOverrides">Whether the manager overrides the obsolete overloads.</param>
        [TestCase(true)]
        [TestCase(false)]
        public async Task EventSubscriptionOverridesAreReachedFromEveryEntryPointAsync(bool obsoleteOverrides)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var resources = new ResourceManager(new ApplicationConfiguration()))
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            await using (CountingEventManager manager = obsoleteOverrides
                ? new ObsoleteOverloadEventManager(server.Object)
                : new CurrentOverloadEventManager(server.Object))
            {
                server.SetupGet(value => value.ResourceManager).Returns(resources);
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("overload-root", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                manager.AddRootNotifierSynchronously(root);
                IEventMonitoredItem item = CreateAllEventsItem(events, manager, context);
                NodeManagerGeneration generation = NodeManagerGenerationRegistry.Of(server.Object).GetOrCreate(manager);
                var reconciler = new GenerationReconciler(server.Object);
                try
                {
                    GenerationReconciler.Bindings bindings = await reconciler.BindAsync(
                        generation, CancellationToken.None).ConfigureAwait(false);
                    Assert.That(bindings.EventMonitoredItems, Has.Count.EqualTo(1));
                    Assert.That(manager.AllEventsCalls, Is.EqualTo(1));
                    Assert.That(manager.RootCalls, Is.EqualTo(1));
                    AssertLinked(true);

                    await reconciler.UnbindAsync(generation, bindings, CancellationToken.None).ConfigureAwait(false);
                    Assert.That(manager.AllEventsCalls, Is.EqualTo(2));
                    Assert.That(manager.RootCalls, Is.EqualTo(2));
                    AssertLinked(false);

                    // The obsolete entry point reaches the same overrides.
                    ServiceResult subscribed = await manager.SubscribeToAllEventsAsync(
                        context, item.SubscriptionId, item, false).ConfigureAwait(false);
                    Assert.That(ServiceResult.IsGood(subscribed), Is.True);
                    Assert.That(manager.AllEventsCalls, Is.EqualTo(3));
                    Assert.That(manager.RootCalls, Is.EqualTo(3));
                    AssertLinked(true);
                    ServiceResult released = await manager.SubscribeToAllEventsAsync(
                        context, item.SubscriptionId, item, true).ConfigureAwait(false);
                    Assert.That(ServiceResult.IsGood(released), Is.True);
                    Assert.That(manager.AllEventsCalls, Is.EqualTo(4));
                    Assert.That(manager.RootCalls, Is.EqualTo(4));
                    AssertLinked(false);
                }
                finally
                {
                    events.DeleteMonitoredItem(item.Id);
                }

                void AssertLinked(bool linked)
                {
                    bool actual = manager.MonitoredNodes.TryGetValue(root.NodeId, out MonitoredNode2? monitored) &&
                        monitored.EventMonitoredItems.ContainsKey(item.Id);
                    Assert.That(actual, Is.EqualTo(linked));
                    Assert.That(root.AreEventsMonitored, Is.EqualTo(linked));
                }
            }
        }

        /// <summary>
        /// A facade that forwards only the obsolete member loses the binding, so its release is not kept apart
        /// from another owner of the same item, but it subscribes and releases without failing.
        /// </summary>
        [Test]
        public async Task FacadeForwardingOnlyTheObsoleteMemberStillBindsAndReleasesAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var resources = new ResourceManager(new ApplicationConfiguration()))
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            await using (var raw = new TestableAsyncCustomNodeManager(
                server.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                NullLogger.Instance,
                DeterministicServerMock.TestNamespaceUri))
            {
                server.SetupGet(value => value.ResourceManager).Returns(resources);
                server.SetupGet(value => value.EventManager).Returns(events);
                var sessions = new Mock<ISessionManager>();
                sessions.Setup(value => value.GetSessions()).Returns([]);
                server.SetupGet(value => value.SessionManager).Returns(sessions.Object);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("legacy-facade-root", raw.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                raw.AddRootNotifierSynchronously(root);
                IEventMonitoredItem item = CreateAllEventsItem(events, raw, context);
                var facade = new Mock<IAsyncNodeManager>();
                facade.SetupGet(value => value.NamespaceUris).Returns(Array.Empty<string>());
                facade.SetupGet(value => value.SyncNodeManager).Returns(raw.SyncNodeManager);
                facade.Setup(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<uint>(),
                        It.IsAny<IEventMonitoredItem>(),
                        It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext operation, uint subscriptionId, IEventMonitoredItem target,
                        bool unsubscribe, CancellationToken token) => raw.SubscribeToAllEventsAsync(
                            operation, subscriptionId, target, unsubscribe, token));
                var routing = new NodeManagerRoutingTable();
                routing.Add(facade.Object, [1]);
                NodeManagerGeneration generation = routing.Revision.GetGeneration(facade.Object);
                var reconciler = new GenerationReconciler(server.Object);
                try
                {
                    GenerationReconciler.Bindings bindings = await reconciler.BindAsync(
                        generation, CancellationToken.None).ConfigureAwait(false);
                    Assert.That(bindings.EventMonitoredItems, Has.Count.EqualTo(1));
                    Assert.That(raw.MonitoredNodes.ContainsKey(root.NodeId), Is.True);
                    Assert.That(root.AreEventsMonitored, Is.True);

                    routing.Remove(facade.Object);
                    await reconciler.ReleaseRetiredEventsAsync(generation, CancellationToken.None)
                        .ConfigureAwait(false);
                    facade.Verify(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), item.SubscriptionId, item, false,
                        It.IsAny<CancellationToken>()), Times.Once);
                    facade.Verify(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), item.SubscriptionId, item, true,
                        It.IsAny<CancellationToken>()), Times.Once);
                    Assert.That(raw.MonitoredNodes.ContainsKey(root.NodeId), Is.False);
                    Assert.That(root.AreEventsMonitored, Is.False);
                }
                finally
                {
                    events.DeleteMonitoredItem(item.Id);
                }
            }
        }

        /// <summary>
        /// Counts the all-events and per-root event subscription calls that reach the overrides.
        /// </summary>
        private abstract class CountingEventManager : TestableAsyncCustomNodeManager
        {
            /// <summary>
            /// Creates the manager in the deterministic server's test namespace.
            /// </summary>
            protected CountingEventManager(IServerInternal server)
                : base(
                    server,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    NullLogger.Instance,
                    DeterministicServerMock.TestNamespaceUri)
            {
            }

            /// <summary>
            /// Gets the number of all-events calls that reached the override.
            /// </summary>
            public int AllEventsCalls => Volatile.Read(ref m_allEventsCalls);

            /// <summary>
            /// Gets the number of per-root calls that reached the override.
            /// </summary>
            public int RootCalls => Volatile.Read(ref m_rootCalls);

            /// <summary>
            /// Records one all-events call.
            /// </summary>
            protected void CountAllEvents()
            {
                Interlocked.Increment(ref m_allEventsCalls);
            }

            /// <summary>
            /// Records one per-root call.
            /// </summary>
            protected void CountRoot()
            {
                Interlocked.Increment(ref m_rootCalls);
            }

            private int m_allEventsCalls;
            private int m_rootCalls;
        }

        /// <summary>
        /// Overrides only the obsolete overloads, as a manager written before the binding-aware overloads.
        /// </summary>
        private sealed class ObsoleteOverloadEventManager : CountingEventManager
        {
            /// <summary>
            /// Creates the manager.
            /// </summary>
            public ObsoleteOverloadEventManager(IServerInternal server)
                : base(server)
            {
            }

            /// <inheritdoc/>
            [Obsolete("Exercises the obsolete overload.")]
            public override ValueTask<ServiceResult> SubscribeToAllEventsAsync(
                OperationContext context,
                uint subscriptionId,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                CancellationToken cancellationToken = default)
            {
                CountAllEvents();
                return base.SubscribeToAllEventsAsync(
                    context, subscriptionId, monitoredItem, unsubscribe, cancellationToken);
            }

            /// <inheritdoc/>
            [Obsolete("Exercises the obsolete overload.")]
            protected override ValueTask<ServiceResult> SubscribeToEventsAsync(
                ServerSystemContext context,
                NodeState source,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                CancellationToken cancellationToken = default)
            {
                CountRoot();
                return base.SubscribeToEventsAsync(context, source, monitoredItem, unsubscribe, cancellationToken);
            }
        }

        /// <summary>
        /// Overrides only the binding-aware overloads.
        /// </summary>
        private sealed class CurrentOverloadEventManager : CountingEventManager
        {
            /// <summary>
            /// Creates the manager.
            /// </summary>
            public CurrentOverloadEventManager(IServerInternal server)
                : base(server)
            {
            }

            /// <inheritdoc/>
            public override ValueTask<ServiceResult> SubscribeToAllEventsAsync(
                OperationContext context,
                uint subscriptionId,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                AllEventsBinding? binding,
                CancellationToken cancellationToken = default)
            {
                CountAllEvents();
                return base.SubscribeToAllEventsAsync(
                    context, subscriptionId, monitoredItem, unsubscribe, binding, cancellationToken);
            }

            /// <inheritdoc/>
            protected override ValueTask<ServiceResult> SubscribeToEventsAsync(
                ServerSystemContext context,
                NodeState source,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                AllEventsRootChange? rootChange,
                CancellationToken cancellationToken = default)
            {
                CountRoot();
                return base.SubscribeToEventsAsync(
                    context, source, monitoredItem, unsubscribe, rootChange, cancellationToken);
            }
        }
    }
}
