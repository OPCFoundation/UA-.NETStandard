// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

#pragma warning disable CS0618 // tests exercise the obsolete classic API

namespace Opc.Ua.Subscriptions.Classic.Tests
{
    /// <summary>
    /// Integration tests that exercise the classic
    /// <see cref="ClassicSubscriptionEngineFactory"/> end-to-end against
    /// the in-process reference server.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("SubscriptionEngine")]
    [Category("Classic")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class SubscriptionEngineIntegrationTests : ClientTestFramework
    {
        /// <summary>
        /// Set up a Server and a Client instance.
        /// </summary>
        [OneTimeSetUp]
        public override Task OneTimeSetUpAsync()
        {
            SupportsExternalServerUrl = true;
            SingleSession = false;
            // Pin the engine to classic so this test fixture continues to
            // exercise the classic dispatcher after the Session default
            // has been flipped to V2.
            ClientFixtureSubscriptionEngineFactory = ClassicSubscriptionEngineFactory.Instance;
            return OneTimeSetUpCoreAsync(securityNone: true);
        }

        /// <summary>
        /// Tear down the Server and the Client.
        /// </summary>
        [OneTimeTearDown]
        public override Task OneTimeTearDownAsync()
        {
            return base.OneTimeTearDownAsync();
        }

        /// <summary>
        /// Test setup.
        /// </summary>
        [SetUp]
        public override Task SetUpAsync()
        {
            return base.SetUpAsync();
        }

        /// <summary>
        /// Test teardown.
        /// </summary>
        [TearDown]
        public override Task TearDownAsync()
        {
            return base.TearDownAsync();
        }

        [Test]
        public void ClassicEngineSessionHasSubscriptionEngine()
        {
            var session = (Session)Session;

            ISubscriptionEngineFactory factory = session.SubscriptionEngineFactory;
            Assert.That(factory, Is.Not.Null);
            Assert.That(
                factory,
                Is.InstanceOf<ClassicSubscriptionEngineFactory>(),
                "Engine factory should be ClassicSubscriptionEngineFactory");

            TestContext.Out.WriteLine(
                "SubscriptionEngineFactory type: {0}",
                factory.GetType().Name);
        }

        /// <summary>
        /// Closing a session cancels the Publish the server still holds; that is not logged as
        /// an error (issue 5394).
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task ClosingSessionWithOutstandingPublishLogsNoErrorAsync(CancellationToken ct)
        {
            using var logs = new RecordingLoggerProvider(LogLevel.Debug);
            ITelemetryContext telemetry = DefaultTelemetry.Create(builder => builder
                .SetMinimumLevel(LogLevel.Debug)
                .AddProvider(logs));
            await using var fixture = new ClientFixture(telemetry);
            fixture.UseSubscriptionEngineFactory(ClassicSubscriptionEngineFactory.Instance);
            await fixture.LoadClientConfigurationAsync(PkiRoot).ConfigureAwait(false);

            using ISession session = await fixture
                .ConnectAsync(ServerUrl, SecurityPolicies.None).ConfigureAwait(false);
            session.PublishRequestCancelDelayOnCloseSession = 0;
            using var subscription = new TestableSubscription(telemetry)
            {
                PublishingInterval = 500,
                KeepAliveCount = 10,
                LifetimeCount = 100,
                PublishingEnabled = true
            };
            Assert.That(session.AddSubscription(subscription), Is.True);
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            // The first keep-alive is sent after one interval; the next Publish is then held.
            await Task.Delay(1500, ct).ConfigureAwait(false);
            Assert.That(session.OutstandingRequestCount, Is.GreaterThan(0));

            // Keep the channel: closing it also disposes the session, and a Publish that completes
            // after that is dropped without a log entry.
            StatusCode result = await session.CloseAsync(closeChannel: false, ct).ConfigureAwait(false);

            Assert.That(result, Is.EqualTo(StatusCodes.Good));
            string? category = typeof(ClassicSubscriptionEngine).FullName;
            Assert.That(
                () => logs.Records.Where(r => r.CategoryName == category).Select(r => r.Message).ToList(),
                Has.Some.Contains("BadRequestCancelledByClient").After(5000, 50),
                "The cancelled Publish completes.");
            Assert.That(
                logs.Records
                    .Where(r => r.CategoryName == category && r.LogLevel >= LogLevel.Error)
                    .Select(r => r.Message),
                Is.Empty);
        }

        [Test]
        [CancelAfter(30_000)]
        [DependsOnTest(nameof(ClassicEngineSessionHasSubscriptionEngine), AllowFailure = true)]
        public async Task ClassicEngineCreateAndDeleteSubscription()
        {
            using var notificationReceived = new ManualResetEventSlim(false);
            int dataChangeCount = 0;

            using var subscription = new TestableSubscription(Session.MessageContext.Telemetry)
            {
                PublishingInterval = 500,
                KeepAliveCount = 10,
                LifetimeCount = 100,
                MaxNotificationsPerPublish = 0,
                PublishingEnabled = true,
                Priority = 0
            };

            bool added = Session.AddSubscription(subscription);
            Assert.That(added, Is.True);

            await subscription.CreateAsync().ConfigureAwait(false);
            Assert.That(subscription.Created, Is.True);

            TestContext.Out.WriteLine(
                "Subscription Id: {0}, PublishingInterval: {1}",
                subscription.Id,
                subscription.CurrentPublishingInterval);

            var monitoredItem = new TestableMonitoredItem(subscription.DefaultItem)
            {
                DisplayName = "ServerStatusCurrentTime",
                StartNodeId = VariableIds.Server_ServerStatus_CurrentTime,
                SamplingInterval = 250
            };

            monitoredItem.Notification += (item, _) =>
            {
                foreach (DataValue value in item.DequeueValues())
                {
                    Interlocked.Increment(ref dataChangeCount);
                    TestContext.Out.WriteLine(
                        "{0}: {1}, {2}, {3}",
                        item.DisplayName,
                        value.WrappedValue,
                        value.SourceTimestamp,
                        value.StatusCode);
                    notificationReceived.Set();
                }
            };

            subscription.AddItem(monitoredItem);
            await subscription.ApplyChangesAsync().ConfigureAwait(false);

            Assert.That(monitoredItem.Status.Error, Is.Null.Or.Property("StatusCode").EqualTo(StatusCodes.Good));

            bool received = notificationReceived.Wait(10_000);
            Assert.That(received, Is.True, "Should have received at least one data change notification");
            Assert.That(dataChangeCount, Is.GreaterThanOrEqualTo(1));

            OutputSubscriptionInfo(TestContext.Out, subscription);

            bool removed = await Session.RemoveSubscriptionAsync(subscription).ConfigureAwait(false);
            Assert.That(removed, Is.True);

            TestContext.Out.WriteLine("Total data changes received: {0}", dataChangeCount);
        }

        [Test]
        [CancelAfter(30_000)]
        [DependsOnTest(nameof(ClassicEngineCreateAndDeleteSubscription), AllowFailure = true)]
        public async Task ClassicEnginePublishRequestCountScales()
        {
            const int subscriptionCount = 3;
            var subscriptions = new List<Subscription>();

            try
            {
                int initialGoodCount = Session.GoodPublishRequestCount;
                TestContext.Out.WriteLine(
                    "Initial GoodPublishRequestCount: {0}",
                    initialGoodCount);

                for (int i = 0; i < subscriptionCount; i++)
                {
                    var subscription = new TestableSubscription(Session.MessageContext.Telemetry)
                    {
                        PublishingInterval = 1000,
                        KeepAliveCount = 10,
                        LifetimeCount = 100,
                        PublishingEnabled = true,
                        Priority = 255
                    };

                    bool added = Session.AddSubscription(subscription);
                    Assert.That(added, Is.True);

                    await subscription.CreateAsync().ConfigureAwait(false);
                    Assert.That(subscription.Created, Is.True);
                    subscriptions.Add(subscription);

                    TestContext.Out.WriteLine(
                        "Created subscription {0}, Id: {1}",
                        i + 1,
                        subscription.Id);
                }

                // allow publish requests to be sent
                await Task.Delay(3000).ConfigureAwait(false);

                int currentGoodCount = Session.GoodPublishRequestCount;
                TestContext.Out.WriteLine(
                    "GoodPublishRequestCount after {0} subscriptions: {1}",
                    subscriptionCount,
                    currentGoodCount);

                Assert.That(
                    currentGoodCount,
                    Is.GreaterThan(0),
                    "GoodPublishRequestCount should be positive with active subscriptions");
            }
            finally
            {
                foreach (Subscription subscription in subscriptions)
                {
                    bool removed = await Session.RemoveSubscriptionAsync(subscription)
                        .ConfigureAwait(false);
                    Assert.That(removed, Is.True);
                    subscription.Dispose();
                }
            }
        }

        [Test]
        [CancelAfter(30_000)]
        [DependsOnTest(nameof(ClassicEnginePublishRequestCountScales), AllowFailure = true)]
        public async Task ClassicEngineSubscriptionReceivesKeepAlive()
        {
            int keepAliveCount = 0;

            using var subscription = new TestableSubscription(Session.MessageContext.Telemetry)
            {
                PublishingInterval = 500,
                KeepAliveCount = 1,
                LifetimeCount = 100,
                PublishingEnabled = true,
                Priority = 255
            };

            subscription.PublishStatusChanged += (_, e) =>
            {
                if ((e.Status & PublishStateChangedMask.KeepAlive) != 0)
                {
                    int n = Interlocked.Increment(ref keepAliveCount);
                    TestContext.Out.WriteLine(
                        "KeepAlive {0}",
                        n);
                }
            };

            bool added = Session.AddSubscription(subscription);
            Assert.That(added, Is.True);

            await subscription.CreateAsync().ConfigureAwait(false);
            Assert.That(subscription.Created, Is.True);

            TestContext.Out.WriteLine(
                "Subscription Id: {0}, PublishingInterval: {1}, KeepAliveCount: {2}",
                subscription.Id,
                subscription.CurrentPublishingInterval,
                subscription.CurrentKeepAliveCount);

            // Wait for keep-alive. With publishing interval 500ms and
            // keep-alive count of 1, a keep-alive should arrive every ~500ms.
            await Task.Delay(5000).ConfigureAwait(false);

            TestContext.Out.WriteLine("Total keep-alives received: {0}", keepAliveCount);
            Assert.That(
                keepAliveCount,
                Is.GreaterThanOrEqualTo(1),
                "Should have received at least one keep-alive notification");

            OutputSubscriptionInfo(TestContext.Out, subscription);

            bool removed = await Session.RemoveSubscriptionAsync(subscription).ConfigureAwait(false);
            Assert.That(removed, Is.True);
        }
    }
}
