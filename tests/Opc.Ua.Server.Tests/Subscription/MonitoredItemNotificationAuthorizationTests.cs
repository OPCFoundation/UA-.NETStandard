// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The queue and publish paths discard values that were queued under grants the
    /// session no longer holds, while they hold the item lock.
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    [Category("Subscription")]
    [Parallelizable(ParallelScope.All)]
    public sealed class MonitoredItemNotificationAuthorizationTests
    {
        /// <summary>
        /// Values queued before the session's grants change are not published afterwards.
        /// </summary>
        [Test]
        public void PublishDiscardsValuesQueuedBeforeGrantsChange()
        {
            using var harness = new Harness();
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);
            harness.Item.AsData().QueueValue(new DataValue(2), ServiceResult.Good);

            harness.SetOperator(true);

            Assert.That(harness.Publish(), Is.Empty);
            harness.Item.AsData().QueueValue(new DataValue(3), ServiceResult.Good);
            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(3) }));
        }

        /// <summary>
        /// A value queued after the grants change discards the older values but is kept itself.
        /// </summary>
        [Test]
        public void QueueValueDiscardsValuesQueuedBeforeGrantsChange()
        {
            using var harness = new Harness();
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);

            harness.SetOperator(true);
            harness.Item.AsData().QueueValue(new DataValue(2), ServiceResult.Good);

            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(2) }));
        }

        /// <summary>
        /// Revoking a grant discards the queued values just like adding one.
        /// </summary>
        [Test]
        public void RevokedGrantDiscardsQueuedValues()
        {
            using var harness = new Harness(operatorRole: true);
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);

            harness.SetOperator(false);

            Assert.That(harness.Publish(), Is.Empty);
        }

        /// <summary>
        /// Unchanged grants keep every queued value, although each check captures a new snapshot.
        /// </summary>
        [Test]
        public void UnchangedGrantsKeepQueuedValues()
        {
            using var harness = new Harness();
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);
            harness.Item.AsData().QueueValue(new DataValue(2), ServiceResult.Good);

            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(1), new Variant(2) }));
            harness.Item.AsData().QueueValue(new DataValue(3), ServiceResult.Good);
            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(3) }));
        }

        /// <summary>
        /// The locking entry point that the subscription calls discards values queued before
        /// the grants changed.
        /// </summary>
        [Test]
        public void SubscriptionCheckDiscardsValuesQueuedBeforeGrantsChange()
        {
            using var harness = new Harness();
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);

            harness.SetOperator(true);
            harness.Item.EnsureNotificationAuthorization();

            // the grants are unchanged since that check, so Publish itself discards nothing.
            Assert.That(harness.Publish(), Is.Empty);
            harness.Item.AsData().QueueValue(new DataValue(2), ServiceResult.Good);
            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(2) }));
        }

        /// <summary>
        /// A resend after the grants changed has no last value to repeat, so it publishes
        /// nothing instead of an empty value, and the next value is reported.
        /// </summary>
        [Test]
        public void ResendAfterGrantsChangePublishesNoEmptyValue()
        {
            using var harness = new Harness();
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);
            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(1) }));

            harness.SetOperator(true);
            harness.Item.EnsureNotificationAuthorization();
            harness.Item.SetupResendDataTrigger();

            Assert.That(harness.Publish(), Is.Empty);
            harness.Item.AsData().QueueValue(new DataValue(2), ServiceResult.Good);
            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(2) }));
        }

        /// <summary>
        /// An item without a subscription has no session to check and keeps its queued values.
        /// </summary>
        [Test]
        public void ItemWithoutSubscriptionKeepsQueuedValues()
        {
            using var harness = new Harness();
            harness.Item.SubscriptionCallback = null!;
            harness.Item.AsData().QueueValue(new DataValue(1), ServiceResult.Good);

            harness.SetOperator(true);

            Assert.That(harness.Publish(), Is.EqualTo(new[] { new Variant(1) }));
        }

        /// <summary>
        /// Grants that change while values are queued and published concurrently never let a
        /// value queued before a change through a publish that starts after that change.
        /// </summary>
        /// <remarks>
        /// The writer queues increasing values under a gate. Each grant change takes the gate,
        /// so it records the last value queued under the old grants as its boundary. A publish
        /// that starts after change k may only return values above boundary k.
        /// The writer and publisher spin on dedicated threads, and the test thread blocks on
        /// events that the writer and publisher set, so no step waits for a thread pool thread.
        /// Under a busy pool, a wait that resumed on the pool per change starved the test.
        /// The writer pauses while a grant change is requested. The gate is not fair, so without
        /// the pause the writer re-takes it and the test thread waits up to about 100 ms per
        /// change on a busy machine.
        /// </remarks>
        [Test]
        [CancelAfter(30_000)]
        public void GrantChangesDuringConcurrentQueueAndPublishDiscardOlderValues(
            CancellationToken ct)
        {
            const int changes = 200;
            using var harness = new Harness();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var boundaryPassed = new ManualResetEventSlim(false);
            using var firstPublished = new ManualResetEventSlim(false);
            // reset while a grant change waits for the gate, so that the writer leaves it free.
            using var writerMayQueue = new ManualResetEventSlim(true);
            Lock gate = new();
            // both guarded by the gate. The writer sets boundaryPassed once it queues a value
            // above the awaited boundary.
            int lastQueued = 0;
            int awaitedBoundary = int.MaxValue;
            int completedChanges = 0;
            int[] boundaries = new int[changes];
            var published = new List<int>();
            var violations = new List<string>();

            Task writer = StartDedicated(() =>
            {
                int next = 0;
                while (!stop.IsCancellationRequested)
                {
                    // no token: the test sets this after it cancels stop.
                    writerMayQueue.Wait(CancellationToken.None);
                    lock (gate)
                    {
                        harness.Item.AsData().QueueValue(new DataValue(++next), ServiceResult.Good);
                        lastQueued = next;
                        if (next > awaitedBoundary)
                        {
                            awaitedBoundary = int.MaxValue;
                            boundaryPassed.Set();
                        }
                    }
                }
            });
            Task publisher = StartDedicated(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    // read before Publish starts: every change counted here completed before it.
                    int completed = Volatile.Read(ref completedChanges);
                    int boundary = completed == 0 ? 0 : Volatile.Read(ref boundaries[completed - 1]);
                    foreach (Variant variant in harness.Publish())
                    {
                        int value = (int)variant;
                        published.Add(value);
                        if (value <= boundary)
                        {
                            violations.Add(
                                $"value {value} queued before change {completed} (boundary {boundary})");
                        }
                    }
                    if (published.Count > 0 && !firstPublished.IsSet)
                    {
                        firstPublished.Set();
                    }
                }
            });

            bool operatorRole = false;
            try
            {
                for (int i = 0; i < changes; i++)
                {
                    // the writer queues at most one more value before it pauses.
                    writerMayQueue.Reset();
                    lock (gate)
                    {
                        int boundary = lastQueued;
                        operatorRole = !operatorRole;
                        harness.SetOperator(operatorRole);
                        Volatile.Write(ref boundaries[i], boundary);
                        Volatile.Write(ref completedChanges, i + 1);
                        boundaryPassed.Reset();
                        awaitedBoundary = boundary;
                    }
                    writerMayQueue.Set();
                    // let the item observe these grants before the next change.
                    boundaryPassed.Wait(ct);
                }
                // the grants no longer change, so the publisher gets the writer's next values.
                firstPublished.Wait(ct);
            }
            finally
            {
                stop.Cancel();
                writerMayQueue.Set();
                // the workers end on stop, which this cancels, so the join must not stop on ct.
                Task.WaitAll([writer, publisher], CancellationToken.None);
            }

            Assert.That(violations, Is.Empty);
            Assert.That(published, Is.Not.Empty);

            // the writer has stopped, so everything still queued predates this change.
            harness.SetOperator(!operatorRole);
            Assert.That(harness.Publish(), Is.Empty);
        }

        private static Task StartDedicated(Action action)
        {
            return Task.Factory.StartNew(
                action,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        private sealed class Harness : IDisposable
        {
            public Harness(bool operatorRole = false)
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                m_logger = telemetry.CreateLogger<MonitoredItemNotificationAuthorizationTests>();
                m_queueFactory = new MonitoredItemQueueFactory(telemetry);
                var server = new Mock<IServerInternal>();
                server.SetupGet(value => value.Telemetry).Returns(telemetry);
                server.SetupGet(value => value.NamespaceUris).Returns(m_namespaces);
                server.SetupGet(value => value.MonitoredItemQueueFactory).Returns(m_queueFactory);
                server.SetupGet(value => value.TypeTree).Returns(new TypeTable(m_namespaces));
                server.SetupGet(value => value.ServerUris).Returns(new StringTable());
                server.SetupGet(value => value.Factory).Returns(new Mock<IEncodeableFactory>().Object);
                server.SetupGet(value => value.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
                var diagnostics = new Mock<IServerDiagnostics>();
                diagnostics.Setup(value => value.CreateSubscriptionDiagnosticsAsync(
                    It.IsAny<ServerSystemContext>(),
                    It.IsAny<SubscriptionDiagnosticsDataType>(),
                    It.IsAny<DiagnosticsUpdateHandler>(),
                    It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new NodeId(1));
                var capabilities = new Mock<IServerCapabilitiesRegistry>();
                var serverNodeManager = new Mock<IServerNodeManager>();
                serverNodeManager.SetupGet(value => value.Diagnostics).Returns(diagnostics.Object);
                serverNodeManager.SetupGet(value => value.Capabilities).Returns(capabilities.Object);
                server.SetupGet(value => value.ServerNodeManager).Returns(serverNodeManager.Object);
                server.SetupGet(value => value.Diagnostics).Returns(diagnostics.Object);
                server.SetupGet(value => value.Capabilities).Returns(capabilities.Object);
                m_aggregateManager = new AggregateManager(server.Object);
                server.SetupGet(value => value.AggregateManager).Returns(m_aggregateManager);

                m_identity = new UserIdentity(new AnonymousIdentityToken());
                SetOperator(operatorRole);
                m_session = TestSessions.Create(server.Object, m_identity, m_effectiveIdentity, new NodeId(1));

                var clock = new FakeTimeProvider();
                m_subscription = new Subscription(
                    server.Object, Session, 1, 100, 100, 10, 1, 0, true, 10, clock);
                Item = new DataChangeMonitoredItem(
                    server.Object,
                    new Mock<IAsyncNodeManager>().Object,
                    null!,
                    1,
                    1,
                    new ReadValueId { NodeId = new NodeId("Value", 1), AttributeId = Attributes.Value },
                    DiagnosticsMasks.None,
                    TimestampsToReturn.Both,
                    MonitoringMode.Reporting,
                    1,
                    null,
                    null,
                    null,
                    0,
                    1000,
                    true,
                    0,
                    false,
                    clock)
                {
                    SubscriptionCallback = m_subscription
                };
            }

            public DataChangeMonitoredItem Item { get; }

            public ISession Session => m_session!;

            /// <summary>
            /// Replaces the session's effective identity with one that holds or lacks the Operator role.
            /// </summary>
            public void SetOperator(bool granted)
            {
                Role[] roles = granted
                    ? [Role.Anonymous, Role.Operator]
                    : [Role.Anonymous];
                var effectiveIdentity = new RoleBasedIdentity(m_identity, roles, m_namespaces);
                Volatile.Write(ref m_effectiveIdentity, effectiveIdentity);

                // a grant change reaches the session as a role re-evaluation does.
                m_session?.RefreshEffectiveIdentity(effectiveIdentity);
            }

            public List<Variant> Publish()
            {
                var notifications = new Queue<MonitoredItemNotification>();
                using var context = new OperationContext(Session, DiagnosticsMasks.None);
                Item.AsData().Publish(context, notifications, new Queue<DiagnosticInfo>(), uint.MaxValue, m_logger);
                return notifications.Select(notification => notification.Value.WrappedValue).ToList();
            }

            public void Dispose()
            {
                Item.Dispose();
                m_subscription.Dispose();
                m_session?.Dispose();
                m_queueFactory.Dispose();
                m_aggregateManager.Dispose();
            }

            private readonly ILogger m_logger;
            private readonly NamespaceTable m_namespaces = new();
            private readonly UserIdentity m_identity;
            private readonly MonitoredItemQueueFactory m_queueFactory;
            private readonly Subscription m_subscription;
            private readonly AggregateManager m_aggregateManager;
            private IUserIdentity m_effectiveIdentity = null!;
            private readonly Opc.Ua.Server.Session? m_session;
        }
    }
}
