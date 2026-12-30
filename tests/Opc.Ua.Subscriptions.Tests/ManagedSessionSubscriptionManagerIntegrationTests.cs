// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2016: integration tests intentionally call cleanup in finally without forwarding the test
// cancellation token. The test CT may already be cancelled (the [CancelAfter] timeout), which
// would prevent cleanup from running. CloseAsync/DisposeAsync must complete regardless.
#pragma warning disable CA2016

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.Subscriptions;
using Opc.Ua.Client.Subscriptions.MonitoredItems;
using Opc.Ua.Client.TestFramework;
using ManagedSessionType = Opc.Ua.Client.ManagedSession;

namespace Opc.Ua.Subscriptions.Tests
{
    /// <summary>
    /// End-to-end integration tests for <see cref="ManagedSessionBuilder"/>
    /// + <see cref="ManagedSessionExtensions"/> against the
    /// in-process reference fixture server. Verifies that the V2
    /// subscription engine, exposed through
    /// <see cref="ISession.TryGetSubscriptionManager"/>, can
    /// drive subscriptions and deliver data change notifications.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("ClientBuilder")]
    [Category("ManagedSession")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class ManagedSessionSubscriptionManagerIntegrationTests
        : ClientTestFramework
    {
        [OneTimeSetUp]
        public override Task OneTimeSetUpAsync()
        {
            SupportsExternalServerUrl = true;
            SingleSession = false;
            return OneTimeSetUpCoreAsync(securityNone: true);
        }

        [OneTimeTearDown]
        public override Task OneTimeTearDownAsync()
        {
            return base.OneTimeTearDownAsync();
        }

        [SetUp]
        public override Task SetUpAsync()
        {
            return base.SetUpAsync();
        }

        [TearDown]
        public override Task TearDownAsync()
        {
            return base.TearDownAsync();
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task BuilderCreatesManagedSessionWithV2Engine(
            CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);

            ManagedSessionType session = await new ManagedSessionBuilder(
                    ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName(nameof(BuilderCreatesManagedSessionWithV2Engine))
                .WithSessionTimeout(TimeSpan.FromSeconds(60))
                .ConnectAsync(ct)
                .ConfigureAwait(false);

            try
            {
                Assert.That(session, Is.Not.Null);
                Assert.That(session.Connected, Is.True);

                Assert.That(
                    session.TryGetSubscriptionManager(out ISubscriptionManager? manager),
                    Is.True);
                Assert.That(manager, Is.Not.Null);
                Assert.That(manager.Count, Is.Zero);

                TestContext.Out.WriteLine(
                    "ManagedSession connected, SessionId: {0}",
                    session.SessionId);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        [Test]
        [CancelAfter(60_000)]
        [DependsOnTest(nameof(BuilderCreatesManagedSessionWithV2Engine), AllowFailure = true)]
        public async Task BuilderAddSubscriptionCreatesServerSubscription(
            CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);

            ManagedSessionType session = await new ManagedSessionBuilder(
                    ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName(nameof(BuilderAddSubscriptionCreatesServerSubscription))
                .ConnectAsync(ct)
                .ConfigureAwait(false);

            var handler = new RecordingHandler();
            try
            {
                ISubscription subscription = session.AddSubscription(
                    handler,
                    new Client.Subscriptions.SubscriptionOptions
                    {
                        PublishingInterval = TimeSpan.FromMilliseconds(500),
                        KeepAliveCount = 10,
                        LifetimeCount = 100,
                        Priority = 0
                    });

                Assert.That(subscription, Is.Not.Null);
                Assert.That(session.RequireSubscriptionManager().Count, Is.EqualTo(1));

                // Wait for the subscription state machine to create
                // the subscription on the server (asynchronously after
                // Add returns).
                bool created = await WaitForAsync(
                    () => subscription.Created,
                    TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                Assert.That(
                    created,
                    Is.True,
                    "Subscription should be created on the server");

                TestContext.Out.WriteLine(
                    "V2 subscription created: PublishingInterval={0}, KeepAliveCount={1}, LifetimeCount={2}",
                    subscription.CurrentPublishingInterval,
                    subscription.CurrentKeepAliveCount,
                    subscription.CurrentLifetimeCount);

                Assert.That(
                    subscription.CurrentPublishingInterval,
                    Is.EqualTo(TimeSpan.FromMilliseconds(500)));

                await subscription.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        [Test]
        [CancelAfter(60_000)]
        [DependsOnTest(nameof(BuilderAddSubscriptionCreatesServerSubscription), AllowFailure = true)]
        public async Task SubscriptionWithMonitoredItemDeliversDataChanges(
            CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);

            ManagedSessionType session = await new ManagedSessionBuilder(
                    ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName(nameof(SubscriptionWithMonitoredItemDeliversDataChanges))
                .WithSessionTimeout(TimeSpan.FromSeconds(60))
                .ConnectAsync(ct)
                .ConfigureAwait(false);

            var handler = new RecordingHandler();
            try
            {
                // Regression: a V2 subscription must have PublishingEnabled set
                // AND a monitored item added through the subscription for
                // data-change notifications to reach the handler. The
                // RedundantClient sample previously used the classic
                // Subscription.FastDataChangeCallback (ignored by the V2 engine)
                // and left PublishingEnabled at its false default, so it received
                // no notifications at all.
                ISubscription subscription = session.AddSubscription(
                    handler,
                    new Client.Subscriptions.SubscriptionOptions
                    {
                        PublishingInterval = TimeSpan.FromMilliseconds(500),
                        PublishingEnabled = true,
                        KeepAliveCount = 10,
                        LifetimeCount = 100
                    });

                Assert.That(
                    subscription.TryAddMonitoredItem(
                        "CurrentTime",
                        VariableIds.Server_ServerStatus_CurrentTime,
                        o => o with
                        {
                            SamplingInterval = TimeSpan.FromMilliseconds(500),
                            QueueSize = 10
                        },
                        out _),
                    Is.True);

                bool created = await WaitForAsync(
                    () => subscription.Created,
                    TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                Assert.That(created, Is.True, "Subscription should be created on the server");

                bool gotData = await handler
                    .WaitForDataAsync(TimeSpan.FromSeconds(20), ct)
                    .ConfigureAwait(false);
                Assert.That(
                    gotData,
                    Is.True,
                    "A data-change notification should be delivered to the handler");
                Assert.That(handler.DataChangeCount, Is.GreaterThan(0));

                await subscription.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task OptedInSubscriptionReceivesResentValueAfterReactivationAsync(CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture.GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);
            await using ManagedSessionType session = await new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName(nameof(OptedInSubscriptionReceivesResentValueAfterReactivationAsync))
                .ConnectAsync(ct)
                .ConfigureAwait(false);
            var handler = new RecordingHandler();
            await using ISubscription subscription = session.AddSubscription(handler, options => options with
            {
                PublishingEnabled = true,
                PublishingInterval = TimeSpan.FromMilliseconds(250),
                KeepAliveCount = 10,
                LifetimeCount = 100,
                RefreshValuesOnRecovery = true
            });
            Assert.That(subscription.TryAddMonitoredItem("StartTime", VariableIds.Server_ServerStatus_StartTime,
                o => o with { SamplingInterval = TimeSpan.FromMilliseconds(250), QueueSize = 1 },
                out IMonitoredItem? item), Is.True);
            Assert.That(await handler.WaitForDataAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false), Is.True);
            NodeId sessionId = session.SessionId;
            uint itemId = item!.ServerId;

            await session.ReconnectAsync(null, null, ct).ConfigureAwait(false);
            await handler.WaitForSecondDataAsync(ct).ConfigureAwait(false);

            Assert.That(session.SessionId, Is.EqualTo(sessionId));
            Assert.That(item.ServerId, Is.EqualTo(itemId));
            Assert.That(handler.SnapshotCount, Is.Zero, "A successful resend must use the regular Publish callback.");
        }

        private static async Task<bool> WaitForAsync(
            Func<bool> predicate,
            TimeSpan timeout,
            CancellationToken ct)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return true;
                }
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            return predicate();
        }

        [Test]
        [CancelAfter(60_000)]
        [DependsOnTest(nameof(SubscriptionWithMonitoredItemDeliversDataChanges), AllowFailure = true)]
        public async Task ClassicEngineDoesNotExposeSubscriptionManager(
            CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);

            ManagedSessionType session = await new ManagedSessionBuilder(
                    ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName(nameof(ClassicEngineDoesNotExposeSubscriptionManager))
                .UseSubscriptionEngine(ClassicSubscriptionEngineFactory.Instance)
                .ConnectAsync(ct)
                .ConfigureAwait(false);

            try
            {
                Assert.That(session.Connected, Is.True);
                Assert.That(
                    session.TryGetSubscriptionManager(out ISubscriptionManager? manager),
                    Is.False);
                Assert.That(manager, Is.Null);

                // The V2-only fluent surfaces are unavailable on the classic
                // engine and fail fast (InvalidOperationException) rather than
                // silently no-op'ing.
                Assert.Throws<InvalidOperationException>(
                    () => session.AddSubscription(
                        new RecordingHandler(),
                        new Client.Subscriptions.SubscriptionOptions()));
                Assert.Throws<InvalidOperationException>(
                    () => _ = session.DefaultStreaming);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The first structured value must survive handler return and pooled message release.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        [CancelAfter(60_000)]
        public async Task LazyPooledFirstSampleAsync(ComplexTypeMode delivery, CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture.GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);
            await using ManagedSessionType session = await new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithPoolNotifications()
                .WithComplexTypes(delivery)
                .ConnectAsync(ct).ConfigureAwait(false);
            var handler = new CopyingHandler(expected: 1);
            ISubscription subscription = session.AddSubscription(handler, new Client.Subscriptions.SubscriptionOptions
            {
                PublishingEnabled = true,
                PublishingInterval = TimeSpan.FromMilliseconds(100),
                KeepAliveCount = 10,
                LifetimeCount = 100
            });
            Assert.That(subscription.TryAddMonitoredItem("BuildInfo", VariableIds.Server_ServerStatus_BuildInfo,
                options => options with { SamplingInterval = TimeSpan.FromMilliseconds(100) }, out _), Is.True);
            await handler.Completed.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            DataValue sample = handler.Snapshot()[0].Value;
            await subscription.DisposeAsync().ConfigureAwait(false);
            Assert.That(sample.WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
            Assert.That(body.TryGetAsBinary(out ByteString _), Is.EqualTo(delivery == ComplexTypeMode.Explicit));
            if (delivery == ComplexTypeMode.Explicit)
            {
                body = await body.ResolveAsync(ct).ConfigureAwait(false);
            }
            Assert.That(body.TryGetValue(out BuildInfo? _), Is.True);
        }

        /// <summary>
        /// With pooled notifications the client recycles the Publish response, its
        /// notification message and the monitored item arrays of the notification
        /// bodies after every dispatch. Values copied by the handler must stay intact
        /// over many recycle cycles: no notification reads another's recycled state.
        /// </summary>
        [Test]
        [CancelAfter(60_000)]
        public async Task PooledNotificationsDeliverIntactValuesOverManyPublishesAsync(
            CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);

            await using ManagedSessionType session = await new ManagedSessionBuilder(
                    ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName(nameof(PooledNotificationsDeliverIntactValuesOverManyPublishesAsync))
                .WithSessionTimeout(TimeSpan.FromSeconds(60))
                .WithPoolNotifications()
                .ConnectAsync(ct)
                .ConfigureAwait(false);

            var handler = new CopyingHandler(expected: 20);
            try
            {
                ISubscription subscription = session.AddSubscription(
                    handler,
                    new Client.Subscriptions.SubscriptionOptions
                    {
                        PublishingInterval = TimeSpan.FromMilliseconds(100),
                        PublishingEnabled = true,
                        KeepAliveCount = 10,
                        LifetimeCount = 100
                    });
                Assert.That(
                    subscription.TryAddMonitoredItem(
                        "CurrentTime",
                        VariableIds.Server_ServerStatus_CurrentTime,
                        o => o with { SamplingInterval = TimeSpan.FromMilliseconds(100), QueueSize = 10 },
                        out _),
                    Is.True);
                Assert.That(
                    subscription.TryAddMonitoredItem(
                        "StartTime",
                        VariableIds.Server_ServerStatus_StartTime,
                        o => o with { SamplingInterval = TimeSpan.FromMilliseconds(100) },
                        out _),
                    Is.True);

                bool done = await handler.Completed.WaitAsync(TimeSpan.FromSeconds(30), ct)
                    .ConfigureAwait(false);
                Assert.That(done, Is.True);

                List<(string Name, DataValue Value)> values = handler.Snapshot();
                Assert.That(values, Has.Count.GreaterThanOrEqualTo(20));
                DateTime last = DateTime.MinValue;
                foreach ((string name, DataValue value) in values)
                {
                    Assert.That(name, Is.EqualTo("CurrentTime").Or.EqualTo("StartTime"));
                    Assert.That(StatusCode.IsGood(value.StatusCode), Is.True);
                    Assert.That(value.WrappedValue.TryGetValue(out DateTimeUtc time), Is.True,
                        "a recycled notification must not leak another value");
                    if (name == "CurrentTime")
                    {
                        Assert.That((DateTime)time, Is.GreaterThanOrEqualTo(last));
                        last = (DateTime)time;
                    }
                }

                await subscription.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Copies every data change by value inside the handler, as the pooled
        /// notification contract requires.
        /// </summary>
        private sealed class CopyingHandler(int expected) : ISubscriptionNotificationHandler
        {
            private readonly List<(string, DataValue)> m_values = [];

            private readonly TaskCompletionSource<bool> m_completed
                = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<bool> Completed => m_completed.Task;

            public List<(string Name, DataValue Value)> Snapshot()
            {
                lock (m_values)
                {
                    return [.. m_values];
                }
            }

            public ValueTask OnDataChangeNotificationAsync(
                ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                ReadOnlyMemory<DataValueChange> notification,
                PublishState publishStateMask,
                IReadOnlyList<string> stringTable)
            {
                lock (m_values)
                {
                    foreach (DataValueChange change in notification.Span)
                    {
                        m_values.Add((change.MonitoredItem?.Name ?? "?", change.Value));
                    }
                    if (m_values.Count >= expected)
                    {
                        m_completed.TrySetResult(true);
                    }
                }
                return default;
            }

            public ValueTask OnEventDataNotificationAsync(
                ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                ReadOnlyMemory<EventNotification> notification,
                PublishState publishStateMask,
                IReadOnlyList<string> stringTable)
            {
                return default;
            }

            public ValueTask OnKeepAliveNotificationAsync(
                ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                PublishState publishStateMask)
            {
                return default;
            }

            public ValueTask OnSubscriptionStateChangedAsync(
                ISubscription subscription,
                Client.Subscriptions.SubscriptionState state,
                PublishState publishStateMask,
                CancellationToken ct = default)
            {
                return default;
            }
        }

        private sealed class RecordingHandler : ISubscriptionNotificationHandler, ISubscriptionValueSnapshotHandler
        {
            private readonly TaskCompletionSource<bool> m_firstData
                = new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_secondData
                = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int DataChangeCount;
            public int KeepAliveCount;
            public int EventCount;
            public int SnapshotCount;

            public ValueTask OnDataChangeNotificationAsync(
                ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                ReadOnlyMemory<DataValueChange> notification,
                PublishState publishStateMask,
                IReadOnlyList<string> stringTable)
            {
                if (Interlocked.Add(ref DataChangeCount, notification.Length) >= 2)
                {
                    m_secondData.TrySetResult(true);
                }
                m_firstData.TrySetResult(true);
                return default;
            }

            public ValueTask OnValueSnapshotAsync(
                ISubscription subscription, IMonitoredItem monitoredItem, DataValue value, CancellationToken ct)
            {
                Interlocked.Increment(ref SnapshotCount);
                return default;
            }

            public ValueTask OnEventDataNotificationAsync(
                ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                ReadOnlyMemory<EventNotification> notification,
                PublishState publishStateMask,
                IReadOnlyList<string> stringTable)
            {
                Interlocked.Add(ref EventCount, notification.Length);
                return default;
            }

            public ValueTask OnKeepAliveNotificationAsync(
                ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                PublishState publishStateMask)
            {
                Interlocked.Increment(ref KeepAliveCount);
                return default;
            }

            public ValueTask OnSubscriptionStateChangedAsync(
                ISubscription subscription,
                Client.Subscriptions.SubscriptionState state,
                PublishState publishStateMask,
                CancellationToken ct = default)
            {
                return default;
            }

            public async Task<bool> WaitForDataAsync(
                TimeSpan timeout, CancellationToken ct)
            {
                using var timeoutCts = new CancellationTokenSource(timeout);
                using var linked = CancellationTokenSource
                    .CreateLinkedTokenSource(timeoutCts.Token, ct);
                using (linked.Token.Register(() => m_firstData.TrySetResult(false)))
                {
                    return await m_firstData.Task.ConfigureAwait(false);
                }
            }

            public Task<bool> WaitForSecondDataAsync(CancellationToken ct)
            {
                return m_secondData.Task.WaitAsync(ct);
            }
        }
    }
}
