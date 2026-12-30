// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Server.Tests.NodeManager;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Regression tests for the subscription manager: expiry cleanup, session
    /// closing races, diagnostics bookkeeping and revised subscription limits.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    [Parallelizable]
    public sealed class SubscriptionManagerRegressionTests
    {
        private Mock<IServerInternal> m_serverMock;
        private Mock<IMasterNodeManager> m_nodeManagerMock;
        private readonly Lock m_diagnosticsLock = new();
        private ServerDiagnosticsSummaryDataType m_serverDiagnostics;
        private ITelemetryContext m_telemetry;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_serverMock = new Mock<IServerInternal>().WithServerDefaults();
            m_nodeManagerMock = new Mock<IMasterNodeManager>();
            var diagnostics = new Mock<IServerDiagnostics>();
            var capabilities = new Mock<IServerCapabilitiesRegistry>();
            var serverNodeManager = new Mock<IServerNodeManager>();
            serverNodeManager.Setup(d => d.Diagnostics).Returns(diagnostics.Object);
            serverNodeManager.Setup(d => d.Capabilities).Returns(capabilities.Object);
            diagnostics
                .Setup(d => d.CreateSubscriptionDiagnosticsAsync(
                    It.IsAny<ServerSystemContext>(),
                    It.IsAny<SubscriptionDiagnosticsDataType>(),
                    It.IsAny<DiagnosticsUpdateHandler>()))
                .ReturnsAsync(new NodeId(1));

            m_serverMock.Setup(s => s.Telemetry).Returns(m_telemetry);
            m_serverMock.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
            m_serverMock.Setup(s => s.Diagnostics).Returns(diagnostics.Object);
            m_serverMock.Setup(s => s.Capabilities).Returns(capabilities.Object);
            m_serverMock.Setup(s => s.NodeManager).Returns(m_nodeManagerMock.Object);
            m_serverMock.Setup(s => s.MonitoredItemQueueFactory)
                .Returns(new Mock<IMonitoredItemQueueFactory>().Object);
            m_serverDiagnostics = new ServerDiagnosticsSummaryDataType();
            m_serverMock
                .Setup(s => s.UpdateServerDiagnostics(
                    It.IsAny<Action<ServerDiagnosticsSummaryDataType>>()))
                .Callback<Action<ServerDiagnosticsSummaryDataType>>(
                    update =>
                    {
                        lock (m_diagnosticsLock)
                        {
                            update(m_serverDiagnostics);
                        }
                    });

            var namespaceUris = new NamespaceTable();
            m_serverMock.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            m_serverMock.Setup(s => s.ServerUris).Returns(new StringTable());
            m_serverMock.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            m_serverMock.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            m_serverMock.Setup(s => s.DefaultSystemContext)
                .Returns(new ServerSystemContext(m_serverMock.Object));
        }

        /// <summary>
        /// A session closing right after the publish sweep claimed an expiry used to
        /// cancel the cleanup (it ran on the closing session's queue scope) and leak
        /// the subscription forever (M2-1).
        /// </summary>
        [Test]
        public async Task ExpiredSubscriptionIsDeletedWhenItsSessionClosesDuringCleanupAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, session)
                .ConfigureAwait(false);

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var deleted = new TaskCompletionSource<StatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_serverMock
                .Setup(s => s.DeleteSubscriptionAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                .Returns(async (uint id, CancellationToken ct) =>
                {
                    await gate.Task.ConfigureAwait(false);
                    try
                    {
                        deleted.TrySetResult(
                            await manager.DeleteSubscriptionAsync(null!, id, ct).ConfigureAwait(false));
                    }
                    catch (Exception e)
                    {
                        deleted.TrySetException(e);
                        throw;
                    }
                });

            SessionPublishQueue queue = GetPublishQueue(manager, session.Id);
            ExpireOnNextPublishTimer(subscription);
            queue.PublishTimerExpired(queue.CapturePublishTimerSnapshot());

            await manager.SessionClosingAsync(
                    new OperationContext(session.Session, DiagnosticsMasks.None),
                    session.Id,
                    deleteSubscriptions: true,
                    CancellationToken.None)
                .ConfigureAwait(false);
            gate.TrySetResult(true);

            StatusCode result = await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(result, Is.EqualTo(StatusCodes.Good));
            Assert.That(manager.TryGetSubscription(subscription.Id, out _), Is.False);
            Assert.That(subscription.IsDeleted, Is.True);
        }

        /// <summary>
        /// One failing deletion must not drop the other expired subscriptions of the
        /// same cleanup batch (M2-1).
        /// </summary>
        [Test]
        public async Task ExpiryCleanupContinuesAfterAFailedDeletionAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription first = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            Subscription second = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);

            int calls = 0;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_serverMock
                .Setup(s => s.DeleteSubscriptionAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                .Returns(async (uint id, CancellationToken ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        throw new ServiceResultException(StatusCodes.BadUnexpectedError);
                    }

                    await manager.DeleteSubscriptionAsync(null!, id, ct).ConfigureAwait(false);
                    done.TrySetResult(true);
                });

            SessionPublishQueue queue = GetPublishQueue(manager, session.Id);
            ExpireOnNextPublishTimer(first);
            ExpireOnNextPublishTimer(second);
            queue.PublishTimerExpired(queue.CapturePublishTimerSnapshot());

            await done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(manager.GetSubscriptions(), Has.Count.EqualTo(1));
        }

        /// <summary>
        /// A restarted manager must still delete expired abandoned subscriptions (M2-8).
        /// </summary>
        [Test]
        public async Task RestartedManagerStillDeletesExpiredAbandonedSubscriptionsAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            await manager.StartupAsync().ConfigureAwait(false);
            await manager.ShutdownAsync().ConfigureAwait(false);
            await manager.StartupAsync().ConfigureAwait(false);
            try
            {
                TestSession session = CreateSession();
                Subscription subscription = await CreateSubscriptionAsync(manager, session)
                    .ConfigureAwait(false);
                var deleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                m_serverMock
                    .Setup(s => s.DeleteSubscriptionAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                    .Returns(async (uint id, CancellationToken ct) =>
                    {
                        await manager.DeleteSubscriptionAsync(null!, id, ct).ConfigureAwait(false);
                        deleted.TrySetResult(true);
                    });

                session.Closing = true;
                await manager.SessionClosingAsync(
                        new OperationContext(session.Session, DiagnosticsMasks.None),
                        session.Id,
                        deleteSubscriptions: false,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                ExpireOnNextPublishTimer(subscription);
                manager.Expiry.ProcessAbandonedPublishTimers(manager.Expiry.CaptureAbandonedPublishTimerSnapshot());

                await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(manager.TryGetSubscription(subscription.Id, out _), Is.False);
            }
            finally
            {
                await manager.ShutdownAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A durable subscription whose expiry was claimed but not deleted before
        /// shutdown must not be stored and resurrected on restart (M2-6).
        /// </summary>
        [Test]
        public async Task ExpiredDurableSubscriptionIsNotStoredAtShutdownAsync()
        {
            var clock = new FakeTimeProvider();
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory, clock);
            using (queueFactory)
            {
                server.SetupGet(value => value.IsRunning).Returns(false);
                IServerNodeManager serverNodeManager = Mock.Of<IServerNodeManager>(
                    value => value.Diagnostics == server.Object.Diagnostics &&
                        value.Capabilities == server.Object.Capabilities);
                server.SetupGet(value => value.ServerNodeManager).Returns(serverNodeManager);
                var factory = new Mock<IMainNodeManagerFactory>();
                factory.Setup(value => value.CreateServerNodeManager())
                    .Returns(serverNodeManager);
                server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                var stored = new StoredSubscription
                {
                    Id = 41,
                    IsDurable = true,
                    PublishingInterval = 1_000,
                    MaxKeepaliveCount = 1,
                    MaxLifetimeCount = 3,
                    LifetimeCounter = 2,
                    MaxMessageCount = 10,
                    SequenceNumber = 1,
                    UserIdentityToken = new AnonymousIdentityToken(),
                    SentMessages = [],
                    MonitoredItems = []
                };
                var store = new Mock<ISubscriptionStore>();
                store.Setup(value => value.RestoreSubscriptionsAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new RestoreSubscriptionResult(true, [stored]));
                server.SetupGet(value => value.SubscriptionStore).Returns(store.Object);
                var configuration = new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        DurableSubscriptionsEnabled = true,
                        MaxSubscriptionCount = 10,
                        MinSubscriptionLifetime = 0,
                        MaxDurableSubscriptionLifetimeInHours = 24
                    }
                };
                using var master = new MasterNodeManager(server.Object, configuration);
                server.SetupGet(value => value.NodeManager).Returns(master);
                using var manager = new SubscriptionManager(server.Object, configuration, clock);

                // the deletion is lost (for instance the cleanup could not be scheduled)
                var cleanupRan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                server.Setup(value => value.DeleteSubscriptionAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        cleanupRan.TrySetResult(true);
                        return default;
                    });

                await manager.RestoreSubscriptionsAsync().ConfigureAwait(false);
                ISubscription restored = manager.GetSubscriptions()[0];
                Assert.That(restored.IsDurable, Is.True);
                clock.Advance(TimeSpan.FromMilliseconds(1_001));
                manager.Expiry.ProcessAbandonedPublishTimers(manager.Expiry.CaptureAbandonedPublishTimerSnapshot());
                clock.Advance(TimeSpan.FromMilliseconds(1_000));
                manager.Expiry.ProcessAbandonedPublishTimers(manager.Expiry.CaptureAbandonedPublishTimerSnapshot());
                await cleanupRan.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(manager.GetSubscriptions(), Has.Count.EqualTo(1));

                await manager.ShutdownAsync().ConfigureAwait(false);

                store.Verify(
                    value => value.StoreSubscriptionsAsync(
                        It.IsAny<IEnumerable<IStoredSubscription>>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        /// <summary>
        /// A CreateSubscription that passed the closing check before CloseSession
        /// marked the session closing must not re-create the publish and status
        /// queues of the closed session (M2-2).
        /// </summary>
        [Test]
        public async Task CreateSubscriptionRacingCloseSessionIsRejectedAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            SemaphoreSlim semaphore = GetPrivateField<SemaphoreSlim>(manager, "m_registry.m_gate");

            await semaphore.WaitAsync().ConfigureAwait(false);
            Task<CreateSubscriptionResponse> creating;
            try
            {
                // TODO: Remove when CA2025 recognizes NUnit's Assert.ThrowsAsync task completion.
#pragma warning disable CA2025 // awaited below, before the manager is disposed
                creating = StartCreateSubscription(manager, session);
#pragma warning restore CA2025
                Assert.That(creating.IsCompleted, Is.False);
                session.Closing = true;
            }
            finally
            {
                semaphore.Release();
            }

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await creating.ConfigureAwait(false));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
            Assert.That(manager.GetSubscriptions(), Is.Empty);
            Assert.That(HasPublishQueue(manager, session.Id), Is.False);
            Assert.That(HasStatusQueue(manager, session.Id), Is.False);
            Assert.That(m_serverDiagnostics.CurrentSubscriptionCount, Is.Zero);
            Assert.That(session.Diagnostics.CurrentSubscriptionsCount, Is.Zero);
        }

        /// <summary>
        /// A TransferSubscriptions to a destination session that starts closing while
        /// the transfer waits for the manager must not attach the subscription to the
        /// closed session (M2-2).
        /// </summary>
        [Test]
        public async Task TransferToSessionClosedWhileWaitingIsRejectedAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession source = CreateSession();
            TestSession destination = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, source).ConfigureAwait(false);
            SemaphoreSlim semaphore = GetPrivateField<SemaphoreSlim>(manager, "m_registry.m_gate");

            await semaphore.WaitAsync().ConfigureAwait(false);
            Task<TransferSubscriptionsResponse> transferring;
            try
            {
                transferring = manager.TransferSubscriptionsAsync(
                    new OperationContext(destination.Session, DiagnosticsMasks.None),
                    [subscription.Id],
                    sendInitialValues: false).AsTask();
                Assert.That(transferring.IsCompleted, Is.False);
                destination.Closing = true;
            }
            finally
            {
                semaphore.Release();
            }

            TransferSubscriptionsResponse response = await transferring.ConfigureAwait(false);
            Assert.That(response.Results, Has.Count.EqualTo(1));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadSessionClosed));
            Assert.That(subscription.Session, Is.SameAs(source.Session));
            Assert.That(HasPublishQueue(manager, destination.Id), Is.False);
            Assert.That(HasStatusQueue(manager, destination.Id), Is.False);
        }

        /// <summary>
        /// Concurrent CreateSubscription requests must not exceed MaxSubscriptionCount (M2-7).
        /// </summary>
        [Test]
        public async Task ConcurrentCreateSubscriptionHonoursMaxSubscriptionCountAsync()
        {
            using SubscriptionManager manager = CreateManager(
                new ServerConfiguration { MaxSubscriptionCount = 1 });
            TestSession session = CreateSession();
            SemaphoreSlim semaphore = GetPrivateField<SemaphoreSlim>(manager, "m_registry.m_gate");

            await semaphore.WaitAsync().ConfigureAwait(false);
            Task<(int Succeeded, int Rejected)> creating;
            try
            {
                // TODO: Remove when CA2025 recognizes the helper's finally drain.
#pragma warning disable CA2025 // The helper drains every started request before completing.
                creating = StartConcurrentCreateSubscriptionsAsync(
                    () => StartCreateSubscription(manager, session));
#pragma warning restore CA2025
            }
            finally
            {
                semaphore.Release();
            }

            (int succeeded, int rejected) = await creating.ConfigureAwait(false);
            Assert.That(succeeded, Is.EqualTo(1));
            Assert.That(rejected, Is.EqualTo(2));
            Assert.That(manager.GetSubscriptions(), Has.Count.EqualTo(1));
            Assert.That(m_serverDiagnostics.CurrentSubscriptionCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Deleting a subscription without a context (the expiry cleanup) must update
        /// the owning session's diagnostics (M2-3).
        /// </summary>
        [Test]
        public async Task ExpiryDeletionUpdatesTheOwnerSessionDiagnosticsAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            session.Diagnostics.CurrentMonitoredItemsCount = 4;
            SetMonitoredItemCount(subscription, 3);
            Assert.That(session.Diagnostics.CurrentSubscriptionsCount, Is.EqualTo(1));

            StatusCode result = await manager.DeleteSubscriptionAsync(null!, subscription.Id).ConfigureAwait(false);

            Assert.That(result, Is.EqualTo(StatusCodes.Good));
            Assert.That(session.Diagnostics.CurrentSubscriptionsCount, Is.Zero);
            Assert.That(session.Diagnostics.CurrentMonitoredItemsCount, Is.EqualTo(1));
        }

        /// <summary>
        /// The server deletes a subscription on its own (expiry, abandonment) with a
        /// server-initiated context, which is not the owner's: the subscription is
        /// removed and the owner's diagnostics are updated (RT-7).
        /// </summary>
        [Test]
        public async Task ServerInitiatedDeletionRemovesASessionOwnedSubscriptionAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession owner = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, owner).ConfigureAwait(false);
            owner.Diagnostics.CurrentMonitoredItemsCount = 4;
            SetMonitoredItemCount(subscription, 3);
            using OperationContext context = OperationContext.CreateServerInitiated();

            StatusCode result = await manager.DeleteSubscriptionAsync(context, subscription.Id).ConfigureAwait(false);

            Assert.That(result, Is.EqualTo(StatusCodes.Good));
            Assert.That(manager.GetSubscriptions(), Is.Empty);
            Assert.That(owner.Diagnostics.CurrentSubscriptionsCount, Is.Zero);
            Assert.That(owner.Diagnostics.CurrentMonitoredItemsCount, Is.EqualTo(1));
        }

        /// <summary>
        /// A request of another session cannot delete a subscription it does not own;
        /// the subscription and the owner's diagnostics stay as they are.
        /// </summary>
        [Test]
        public async Task DeletionByAnotherSessionIsRejectedAndKeepsTheSubscriptionAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession owner = CreateSession("urn:client:a");
            TestSession other = CreateSession("urn:client:b");
            Subscription subscription = await CreateSubscriptionAsync(manager, owner).ConfigureAwait(false);
            using var context = new OperationContext(other.Session, DiagnosticsMasks.None);

            ServiceResultException? exception = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.DeleteSubscriptionAsync(context, subscription.Id).ConfigureAwait(false));

            Assert.That(exception!.StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
            Assert.That(manager.GetSubscriptions(), Has.Count.EqualTo(1));
            Assert.That(owner.Diagnostics.CurrentSubscriptionsCount, Is.EqualTo(1));
        }

        /// <summary>
        /// A transfer counts as same-client or alternate-client by the ApplicationUri
        /// of the two sessions and moves the monitored item count to the new session (M2-4).
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task TransferCountsTheClientKindAndMovesMonitoredItemCountsAsync(bool sameClient)
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession source = CreateSession("urn:client:a");
            TestSession destination = CreateSession(sameClient ? "urn:client:a" : "urn:client:b");
            Subscription subscription = await CreateSubscriptionAsync(manager, source).ConfigureAwait(false);
            SetMonitoredItemCount(subscription, 2);
            source.Diagnostics.CurrentMonitoredItemsCount = 2;

            TransferSubscriptionsResponse response = await manager.TransferSubscriptionsAsync(
                new OperationContext(destination.Session, DiagnosticsMasks.None),
                [subscription.Id],
                sendInitialValues: false).ConfigureAwait(false);

            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(subscription.Diagnostics.TransferredToSameClientCount, Is.EqualTo(sameClient ? 1u : 0u));
            Assert.That(subscription.Diagnostics.TransferredToAltClientCount, Is.EqualTo(sameClient ? 0u : 1u));
            Assert.That(source.Diagnostics.CurrentSubscriptionsCount, Is.Zero);
            Assert.That(source.Diagnostics.CurrentMonitoredItemsCount, Is.Zero);
            Assert.That(destination.Diagnostics.CurrentSubscriptionsCount, Is.EqualTo(1));
            Assert.That(destination.Diagnostics.CurrentMonitoredItemsCount, Is.EqualTo(2));
        }

        /// <summary>
        /// A session that never publishes collects a Good_SubscriptionTransferred status
        /// message for every subscription transferred away from it. A create, transfer and
        /// delete loop used to grow that queue without bound (audit finding #41); it now
        /// keeps the newest messages up to the server's subscription limit.
        /// </summary>
        [Test]
        public async Task StatusMessagesOfASessionThatDoesNotPublishAreBoundedAsync()
        {
            var configuration = new ServerConfiguration { MaxSubscriptionCount = 20 };
            using SubscriptionManager manager = CreateManager(configuration);
            TestSession source = CreateSession("urn:client:a");
            TestSession destination = CreateSession("urn:client:a");
            using var destinationContext = new OperationContext(destination.Session, DiagnosticsMasks.None);

            const int cycles = 100;
            uint lastSubscriptionId = 0;
            for (int ii = 0; ii < cycles; ii++)
            {
                Subscription subscription = await CreateSubscriptionAsync(manager, source).ConfigureAwait(false);
                TransferSubscriptionsResponse response = await manager.TransferSubscriptionsAsync(
                    destinationContext,
                    [subscription.Id],
                    sendInitialValues: false).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    await manager.DeleteSubscriptionAsync(destinationContext, subscription.Id).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                lastSubscriptionId = subscription.Id;
            }

            System.Collections.IDictionary statusMessages =
                GetPrivateField<System.Collections.IDictionary>(manager, "m_statusMessages.m_statusMessages");
            var sourceQueue = (System.Collections.ICollection)statusMessages[source.Id]!;
            int bound = Math.Max(configuration.MaxSubscriptionCount, SessionStatusMessageQueues.kMinStatusMessagesPerSession);
            Assert.That(sourceQueue, Has.Count.EqualTo(bound),
                "the status queue of a session that does not publish keeps only the newest messages");

            // the newest message is still delivered.
            object? newest = null;
            foreach (object message in sourceQueue)
            {
                newest = message;
            }
            Assert.That(
                (uint)newest!.GetType().GetProperty("SubscriptionId")!.GetValue(newest)!,
                Is.EqualTo(lastSubscriptionId));
        }

        /// <summary>
        /// A queued ConditionRefresh or ConditionRefresh2 of a subscription blocks any
        /// further refresh of the same subscription with Bad_RefreshInProgress, whatever
        /// the monitored item (review U14, Part 9 5.5.7/5.5.8).
        /// </summary>
        [TestCase(0u, 1u)]
        [TestCase(1u, 0u)]
        [TestCase(1u, 2u)]
        public async Task QueuedConditionRefreshBlocksAnyRefreshOfTheSubscriptionAsync(
            uint firstItemId,
            uint secondItemId)
        {
            // the manager is not started, so the refresh stays queued
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            SetMonitoredItemCount(subscription, 2);
            using var context = new OperationContext(session.Session, DiagnosticsMasks.None);

            Refresh(firstItemId);
            ServiceResultException error = Assert.Throws<ServiceResultException>(() => Refresh(secondItemId));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadRefreshInProgress));

            void Refresh(uint monitoredItemId)
            {
                if (monitoredItemId == 0)
                {
                    manager.ConditionRefresh(context, subscription.Id);
                }
                else
                {
                    manager.ConditionRefresh2(context, subscription.Id, monitoredItemId);
                }
            }
        }

        /// <summary>
        /// Refreshes of different subscriptions do not block each other (review U14).
        /// </summary>
        [Test]
        public async Task QueuedConditionRefreshDoesNotBlockOtherSubscriptionsAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription first = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            Subscription second = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            using var context = new OperationContext(session.Session, DiagnosticsMasks.None);

            manager.ConditionRefresh(context, first.Id);
            Assert.DoesNotThrow(() => manager.ConditionRefresh(context, second.Id));
        }

        /// <summary>
        /// An item the subscription removed is subtracted from the session's
        /// CurrentMonitoredItemsCount even when its NodeManager reports
        /// Bad_MonitoredItemIdInvalid for it (review U7).
        /// </summary>
        [Test]
        public async Task DeleteCountsRemovedItemsReportedInvalidByTheNodeManagerAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            SetMonitoredItemCount(subscription, 2);
            session.Diagnostics.CurrentMonitoredItemsCount = 2;
            m_nodeManagerMock
                .Setup(n => n.DeleteMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<uint>(),
                    It.IsAny<IList<IMonitoredItem>>(),
                    It.IsAny<IList<ServiceResult>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    OperationContext _, uint _, IList<IMonitoredItem> _, IList<ServiceResult> errors,
                    CancellationToken _) =>
                {
                    // e.g. the node of the item was deleted concurrently
                    errors[0] = StatusCodes.BadMonitoredItemIdInvalid;
                    return default;
                });
            using var context = new OperationContext(session.Session, DiagnosticsMasks.None);

            DeleteMonitoredItemsResponse response = await manager.DeleteMonitoredItemsAsync(
                context,
                subscription.Id,
                new uint[] { 1, 99 }.ToArrayOf()).ConfigureAwait(false);

            Assert.That(response.Results[0], Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
            Assert.That(response.Results[1], Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
            Assert.That(subscription.MonitoredItemCount, Is.EqualTo(1));
            Assert.That(session.Diagnostics.CurrentMonitoredItemsCount, Is.EqualTo(1));
        }

        /// <summary>
        /// An item the subscription added is counted in the session's
        /// CurrentMonitoredItemsCount even when its create result is Bad (review U7).
        /// </summary>
        [Test]
        public async Task CreateCountsItemsAddedWithABadCreateResultAsync()
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            TestSession session = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            SetupNodeManagerCreate(StatusCodes.BadMonitoredItemFilterUnsupported);
            using var context = new OperationContext(session.Session, DiagnosticsMasks.None);

            CreateMonitoredItemsResponse response = await manager.CreateMonitoredItemsAsync(
                context,
                subscription.Id,
                TimestampsToReturn.Both,
                CreateRequests(1)).ConfigureAwait(false);

            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));
            Assert.That(subscription.MonitoredItemCount, Is.EqualTo(1));
            Assert.That(session.Diagnostics.CurrentMonitoredItemsCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Items of an in-flight CreateMonitoredItems call that are already part of the
        /// subscription are not counted a second time through the call's reservation, so a
        /// concurrent create is not rejected with Bad_TooManyMonitoredItems too early
        /// (review SWEEP-1).
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ConcurrentCreateDoesNotCountAddedItemsTwiceAsync(bool perSubscriptionLimit)
        {
            using SubscriptionManager manager = CreateManager(
                perSubscriptionLimit
                    ? new ServerConfiguration { MaxMonitoredItemsPerSubscription = 100 }
                    : new ServerConfiguration { MaxMonitoredItemCount = 100 });
            TestSession session = CreateSession();
            Subscription subscription = await CreateSubscriptionAsync(manager, session).ConfigureAwait(false);
            SetupNodeManagerCreate(StatusCodes.Good);

            // request A reserved 60 items and the subscription already added all of them,
            // but A has not returned (and released its reservation) yet.
            var addedByA = new MonitoredItemCountChange();
            MonitoredItemQuota.Reservation? reservationA =
                GetPrivateField<MonitoredItemQuota>(manager, "m_monitoredItemQuota")
                    .Reserve(subscription, 60, addedByA);
            Assert.That(reservationA, Is.Not.Null);
            SetMonitoredItemCount(subscription, 60);
            for (int ii = 0; ii < 60; ii++)
            {
                addedByA.Increment();
            }

            using var context = new OperationContext(session.Session, DiagnosticsMasks.None);
            CreateMonitoredItemsResponse response = await manager.CreateMonitoredItemsAsync(
                context,
                subscription.Id,
                TimestampsToReturn.Both,
                CreateRequests(41)).ConfigureAwait(false);

            int good = 0;
            int tooMany = 0;
            foreach (MonitoredItemCreateResult result in response.Results)
            {
                if (result.StatusCode == StatusCodes.Good)
                {
                    good++;
                }
                else if (result.StatusCode == StatusCodes.BadTooManyMonitoredItems)
                {
                    tooMany++;
                }
            }
            Assert.That(good, Is.EqualTo(40));
            Assert.That(tooMany, Is.EqualTo(1));
            Assert.That(subscription.MonitoredItemCount, Is.EqualTo(100));
        }

        /// <summary>
        /// The revised lifetime never exceeds MaxSubscriptionLifetime, also when the
        /// requested publishing interval is longer than a third of it (review U22).
        /// </summary>
        [TestCase(3_600_000.0, 10u, 0u)]
        [TestCase(2_000_000.0, 10u, 0u)]
        [TestCase(1_300_000.0, 3u, 1u)]
        [TestCase(7_000.0, 1_000u, 10u)]
        [TestCase(1_000.0, 10_000u, 10u)]
        public async Task RevisedLifetimeStaysWithinMaxSubscriptionLifetimeAsync(
            double requestedPublishingInterval,
            uint requestedLifetimeCount,
            uint requestedMaxKeepAliveCount)
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration
            {
                MinPublishingInterval = 100,
                MaxPublishingInterval = 3_600_000,
                PublishingResolution = 50,
                MinSubscriptionLifetime = 0,
                MaxSubscriptionLifetime = 3_600_000
            });
            TestSession session = CreateSession();
            using var context = new OperationContext(session.Session, DiagnosticsMasks.None);

            CreateSubscriptionResponse created = await manager.CreateSubscriptionAsync(
                context,
                requestedPublishingInterval,
                requestedLifetimeCount,
                requestedMaxKeepAliveCount,
                maxNotificationsPerPublish: 0,
                publishingEnabled: true,
                priority: 0).ConfigureAwait(false);

            Assert.That(
                created.RevisedPublishingInterval * created.RevisedLifetimeCount,
                Is.LessThanOrEqualTo(3_600_000));
            Assert.That(created.RevisedLifetimeCount, Is.GreaterThanOrEqualTo(3 * created.RevisedMaxKeepAliveCount));
            Assert.That(created.RevisedPublishingInterval % 50, Is.Zero);
        }

        /// <summary>
        /// A transfer, a client delete, the expiry of the lifetime and Publish calls race for
        /// the same subscription. Whichever wins, the subscription is afterwards either gone
        /// from every set or owned by exactly one session, and it is counted once.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task TransferExpiryAndDeleteRacingPublishLeaveOneOutcomeAsync(CancellationToken cancellationToken)
        {
            using SubscriptionManager manager = CreateManager(new ServerConfiguration());
            m_serverMock
                .Setup(s => s.DeleteSubscriptionAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                .Returns(async (uint id, CancellationToken ct) =>
                {
                    await manager.DeleteSubscriptionAsync(null!, id, ct).ConfigureAwait(false);
                });
            TestSession source = CreateSession();
            TestSession target = CreateSession();

            // a subscription each keeps the publish queues of both sessions alive. Nobody publishes
            // for them, so their lifetime must be longer than the test takes on a slow machine.
            const uint lifetimeCount = 3600;
            await CreateSubscriptionAsync(manager, source, lifetimeCount).ConfigureAwait(false);
            await CreateSubscriptionAsync(manager, target, lifetimeCount).ConfigureAwait(false);
            SessionPublishQueue sourceQueue = GetPublishQueue(manager, source.Id);
            SessionPublishQueue targetQueue = GetPublishQueue(manager, target.Id);

            const int rounds = 60;
            int live = 0;
            int deleted = 0;
            int transferred = 0;
            for (int round = 0; round < rounds; round++)
            {
                Subscription subscription = await CreateSubscriptionAsync(manager, source).ConfigureAwait(false);
                ISubscriptionPublishPipeline pipeline = subscription;
                bool delete = round % 3 != 0;
                bool expire = round % 3 != 1;
                if (expire)
                {
                    ExpireOnNextPublishTimer(subscription);
                }

                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task Race(Func<Task> action)
                {
                    return Task.Run(
                        async () =>
                        {
                            await start.Task.ConfigureAwait(false);
                            await action().ConfigureAwait(false);
                        },
                        cancellationToken);
                }

                void Publish(TestSession session)
                {
                    using var context = new OperationContext(session.Session, DiagnosticsMasks.None);
                    for (int ii = 0; ii < 20; ii++)
                    {
                        try
                        {
                            _ = pipeline.Publish(context, out _, out _);
                        }
                        catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadSubscriptionIdInvalid)
                        {
                            // the session does not own the subscription (any more).
                        }
                    }
                }

                Task[] racing =
                [
                    Race(async () =>
                    {
                        using var context = new OperationContext(target.Session, DiagnosticsMasks.None);
                        TransferSubscriptionsResponse response = await manager.TransferSubscriptionsAsync(
                            context, [subscription.Id], true, cancellationToken).ConfigureAwait(false);
                        Assert.That(response.Results.Count, Is.EqualTo(1));
                        StatusCode transferResult = response.Results[0].StatusCode;
                        Assert.That(
                            transferResult,
                            Is.EqualTo(StatusCodes.Good).Or.EqualTo(StatusCodes.BadSubscriptionIdInvalid),
                            "The transfer wins, or the subscription is already gone.");
                        if (StatusCode.IsGood(transferResult))
                        {
                            transferred++;
                        }
                    }),
                    Race(async () =>
                    {
                        if (delete)
                        {
                            await manager.DeleteSubscriptionAsync(null!, subscription.Id, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }),
                    Race(() =>
                    {
                        sourceQueue.PublishTimerExpired(sourceQueue.CapturePublishTimerSnapshot());
                        targetQueue.PublishTimerExpired(targetQueue.CapturePublishTimerSnapshot());
                        return Task.CompletedTask;
                    }),
                    Race(() =>
                    {
                        Publish(source);
                        return Task.CompletedTask;
                    }),
                    Race(() =>
                    {
                        Publish(target);
                        return Task.CompletedTask;
                    })
                ];
                start.SetResult(true);
                await Task.WhenAll(racing).ConfigureAwait(false);

                // the deletion of an expired subscription runs in the background.
                while (manager.TryGetSubscription(subscription.Id, out _)
                    ? pipeline.IsExpirationClaimed
                    : !subscription.IsDeleted)
                {
                    await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                }

                Assert.That(
                    manager.Expiry.CaptureAbandonedPublishTimerSnapshot(),
                    Has.No.Member(subscription),
                    "No session was closed, so the subscription is not abandoned.");
                int queued = CountQueued(sourceQueue, subscription) + CountQueued(targetQueue, subscription);
                if (manager.TryGetSubscription(subscription.Id, out _))
                {
                    Assert.That(delete, Is.False, "A deleted subscription is still registered.");
                    Assert.That(subscription.IsDeleted, Is.False);
                    Assert.That(queued, Is.EqualTo(1), "A live subscription is in the queue of its owner only.");
                    TestSession owner = ReferenceEquals(subscription.Session, target.Session) ? target : source;
                    Assert.That(subscription.Session, Is.SameAs(owner.Session));
                    Assert.That(CountQueued(GetPublishQueue(manager, owner.Id), subscription), Is.EqualTo(1));
                    live++;
                    StatusCode result = await manager.DeleteSubscriptionAsync(null!, subscription.Id, cancellationToken)
                        .ConfigureAwait(false);
                    Assert.That(result, Is.EqualTo(StatusCodes.Good));
                }
                else
                {
                    Assert.That(queued, Is.Zero, "A deleted subscription is still in a publish queue.");
                    deleted++;
                }
            }

            Assert.That(live + deleted, Is.EqualTo(rounds));
            TestContext.Out.WriteLine("live {0}, deleted {1}, transferred {2}", live, deleted, transferred);
            await WaitForSubscriptionCountAsync(2, cancellationToken).ConfigureAwait(false);
        }

        private static int CountQueued(SessionPublishQueue queue, Subscription subscription)
        {
            int count = 0;
            foreach (SessionPublishQueue.QueuedSubscription queued in queue.CapturePublishTimerSnapshot())
            {
                if (ReferenceEquals(queued.Subscription, subscription))
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Waits for the bookkeeping of deletions in the background.
        /// </summary>
        private async Task WaitForSubscriptionCountAsync(uint expected, CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < 500; ii++)
            {
                lock (m_diagnosticsLock)
                {
                    if (m_serverDiagnostics.CurrentSubscriptionCount == expected)
                    {
                        return;
                    }
                }
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
            lock (m_diagnosticsLock)
            {
                Assert.That(m_serverDiagnostics.CurrentSubscriptionCount, Is.EqualTo(expected));
            }
        }

        private void SetupNodeManagerCreate(StatusCode createResult)
        {
            int nextId = 1000;
            m_nodeManagerMock
                .Setup(n => n.CreateMonitoredItemsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<uint>(), It.IsAny<double>(),
                    It.IsAny<TimestampsToReturn>(), It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(),
                    It.IsAny<IList<ServiceResult>>(), It.IsAny<IList<MonitoringFilterResult>>(),
                    It.IsAny<IList<IMonitoredItem>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns((
                    OperationContext _, uint _, double _, TimestampsToReturn _,
                    ArrayOf<MonitoredItemCreateRequest> _, IList<ServiceResult> errors,
                    IList<MonitoringFilterResult> _, IList<IMonitoredItem> items, bool _, CancellationToken _) =>
                {
                    for (int ii = 0; ii < items.Count; ii++)
                    {
                        uint id = (uint)Interlocked.Increment(ref nextId);
                        var item = new Mock<IMonitoredItem>();
                        item.SetupGet(value => value.Id).Returns(id);
                        item.SetupGet(value => value.NodeManager).Returns(new Mock<IAsyncNodeManager>().Object);
                        var created = new MonitoredItemCreateResult
                        {
                            MonitoredItemId = id,
                            StatusCode = createResult,
                            RevisedSamplingInterval = 1000
                        };
                        item.Setup(value => value.GetCreateResult(out created))
                            .Returns(new ServiceResult(createResult));
                        items[ii] = item.Object;
                        errors[ii] = ServiceResult.Good;
                    }
                    return default;
                });
        }

        private static ArrayOf<MonitoredItemCreateRequest> CreateRequests(int count)
        {
            var requests = new MonitoredItemCreateRequest[count];
            for (int ii = 0; ii < count; ii++)
            {
                requests[ii] = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = new NodeId(1000u + (uint)ii), AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting
                };
            }
            return requests.ToArrayOf();
        }

        private static void SetMonitoredItemCount(Subscription subscription, int count)
        {
            SubscriptionItemTable items = GetPrivateField<SubscriptionItemTable>(subscription, "m_items");
            for (uint ii = 1; ii <= count; ii++)
            {
                var item = new Mock<IMonitoredItem>();
                item.SetupGet(value => value.Id).Returns(ii);
                item.SetupGet(value => value.NodeManager).Returns(new Mock<IAsyncNodeManager>().Object);
                items.Add(item.Object);
            }
        }

        private static bool HasPublishQueue(SubscriptionManager manager, NodeId sessionId)
        {
            return GetPrivateField<System.Collections.IDictionary>(manager, "m_registry.m_publishQueues").Contains(sessionId);
        }

        private static bool HasStatusQueue(SubscriptionManager manager, NodeId sessionId)
        {
            return GetPrivateField<System.Collections.IDictionary>(manager, "m_statusMessages.m_statusMessages").Contains(sessionId);
        }

        private SubscriptionManager CreateManager(ServerConfiguration serverConfiguration)
        {
            var manager = new SubscriptionManager(
                m_serverMock.Object,
                new ApplicationConfiguration { ServerConfiguration = serverConfiguration });
            m_serverMock.SetupGet(server => server.SubscriptionManager).Returns(manager);
            return manager;
        }

        private TestSession CreateSession(
            string applicationUri = "urn:localhost:opcfoundation.org:SubscriptionManagerRegressionTests",
            UserIdentity? identity = null)
        {
            identity ??= new UserIdentity("manager-user", [1, 2, 3]);
            return new TestSession(TestSessions.Create(
                m_serverMock.Object,
                identity,
                sessionId: new NodeId(Guid.NewGuid()),
                clientApplicationUri: applicationUri));
        }

        private static async Task<Subscription> CreateSubscriptionAsync(
            SubscriptionManager manager,
            TestSession session,
            uint requestedLifetimeCount = 30)
        {
            CreateSubscriptionResponse created = await StartCreateSubscription(manager, session, requestedLifetimeCount)
                .ConfigureAwait(false);
            Assert.That(manager.TryGetSubscription(created.SubscriptionId, out ISubscription? subscription), Is.True);
            return (Subscription)subscription!;
        }

        private static Task<CreateSubscriptionResponse> StartCreateSubscription(
            SubscriptionManager manager,
            TestSession session,
            uint requestedLifetimeCount = 30)
        {
            return manager.CreateSubscriptionAsync(
                new OperationContext(session.Session, DiagnosticsMasks.None),
                requestedPublishingInterval: 1000,
                requestedLifetimeCount: requestedLifetimeCount,
                requestedMaxKeepAliveCount: 10,
                maxNotificationsPerPublish: 0,
                publishingEnabled: true,
                priority: 0).AsTask();
        }

        /// <summary>
        /// Starts the concurrent subscription requests and drains every request before returning.
        /// </summary>
        private static async Task<(int Succeeded, int Rejected)> StartConcurrentCreateSubscriptionsAsync(
            Func<Task<CreateSubscriptionResponse>> startCreateSubscription)
        {
            var creating = new List<Task<CreateSubscriptionResponse>>();
            int succeeded = 0;
            int rejected = 0;
            ExceptionDispatchInfo? failure = null;
            try
            {
                for (int ii = 0; ii < 3; ii++)
                {
                    creating.Add(startCreateSubscription());
                }

                foreach (Task<CreateSubscriptionResponse> task in creating)
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                        succeeded++;
                    }
                    catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadTooManySubscriptions)
                    {
                        rejected++;
                    }
                }
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                try
                {
                    await Task.WhenAll(creating).ConfigureAwait(false);
                }
                catch (ServiceResultException) when (failure is null)
                {
                }
                catch (Exception exception)
                {
                    failure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            failure?.Throw();
            return (succeeded, rejected);
        }

        private static SessionPublishQueue GetPublishQueue(SubscriptionManager manager, NodeId sessionId)
        {
            return GetPrivateField<NodeIdDictionary<SessionPublishQueue>>(manager, "m_registry.m_publishQueues")[sessionId];
        }

        private static void ExpireOnNextPublishTimer(Subscription subscription)
        {
            uint maxLifetimeCount = GetPrivateField<uint>(subscription, "m_cycle.m_maxLifetimeCount");
            SetPrivateField(subscription, "m_cycle.m_lifetimeCounter", maxLifetimeCount - 1);
            SetPrivateField(subscription, "m_cycle.m_waitingForPublish", true);
            SetPrivateField(
                subscription,
                "m_cycle.m_publishTimerExpiry",
                TimeProvider.System.GetTimestampMilliseconds() - 100);
        }

        private static T GetPrivateField<T>(object instance, string fieldName)
        {
            // A dotted path reaches the field of a collaborator.
            object? value = instance;
            foreach (string name in fieldName.Split('.'))
            {
                FieldInfo field = value!.GetType().GetField(
                    name,
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException($"Field {name} not found.");
                value = field.GetValue(value);
            }
            return (T)(value ?? throw new InvalidOperationException($"Field {fieldName} is null."));
        }

        private static void SetPrivateField<T>(object instance, string fieldName, T value)
        {
            // A dotted path reaches the field of a collaborator.
            string[] path = fieldName.Split('.');
            object owner = path.Length == 1
                ? instance
                : GetPrivateField<object>(instance, string.Join(".", path, 0, path.Length - 1));
            string name = path[^1];
            FieldInfo field = owner.GetType().GetField(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Field {name} not found.");
            field.SetValue(owner, value);
        }

        private sealed class TestSession(Opc.Ua.Server.Session session)
        {
            public Opc.Ua.Server.Session Session { get; } = session;

            public NodeId Id => Session.Id;

            /// <summary>
            /// The live diagnostics of the session, for tests that seed or read its counters.
            /// </summary>
            public SessionDiagnosticsDataType Diagnostics => Session.ReadDiagnostics(static diagnostics => diagnostics);

            /// <summary>
            /// Whether the session is closing; closing is entered once and never left.
            /// </summary>
            public bool Closing
            {
                get => Session.IsClosing;
                set
                {
                    if (value)
                    {
                        _ = Session.MarkClosing();
                    }
                }
            }
        }
    }
}
