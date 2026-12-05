// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
        /// A manager that overrides the binding-aware event subscription overloads is reached when the framework
        /// binds and releases its generation, and subscribes and releases its root without failing.
        /// </summary>
        [Test]
        public async Task EventSubscriptionOverridesAreReachedFromTheFrameworkAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var resources = new ResourceManager(new ApplicationConfiguration()))
            using (var events = new EventManager(server.Object, 100, 100))
            using (var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None))
            await using (var manager = new CurrentOverloadEventManager(server.Object))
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
