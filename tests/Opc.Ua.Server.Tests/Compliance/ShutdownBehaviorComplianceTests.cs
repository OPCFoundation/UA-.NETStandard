// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Shutdown behaviour of the reference server (Server test suite,
    /// Behavior Testing / Shutdown, cases 9.2-001 to 9.2-Err-005). The server
    /// is stopped with 0, 1 or 5 clients connected. A client that monitors
    /// the ServerStatus sees State = Shutdown and a SecondsTillShutdown
    /// countdown (OPC 10000-5 6.3.1, 12.6) before its session is closed, a
    /// client that closes its session ends the countdown early, and a client
    /// that ignores the shutdown loses its session after the configured
    /// ShutdownDelay and gets an error instead of hanging.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class ShutdownBehaviorComplianceTests
    {
        /// <summary>
        /// ShutdownDelay in seconds. It is long enough that a stop which
        /// waits out the whole countdown is clearly slower than
        /// <see cref="kCooperativeStopLimit"/>.
        /// </summary>
        private const int kShutdownDelay = 8;

        /// <summary>
        /// Upper bound in seconds for a stop after every client has closed
        /// its session. The server checks for open sessions once a second,
        /// so this leaves scheduling slack while rejecting a stop that waits
        /// the full <see cref="kShutdownDelay"/>.
        /// </summary>
        private const int kCooperativeStopLimit = kShutdownDelay - 3;

        private static readonly TimeSpan s_observeTimeout = TimeSpan.FromSeconds(15);

        private ITelemetryContext m_telemetry = null!;
        private string m_pkiRoot = null!;
        private ServerFixture<ReferenceServer>? m_server;
        private ClientFixture m_client = null!;
        private readonly List<Client.ISession> m_sessions = [];

        [SetUp]
        public async Task SetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            m_server = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true
            };
            await m_server.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_server.Config.ServerConfiguration!.ShutdownDelay = kShutdownDelay;
            await m_server.StartAsync(m_pkiRoot).ConfigureAwait(false);
            m_client = new ClientFixture(m_telemetry) { SessionTimeout = 60_000 };
            await m_client.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            foreach (Client.ISession session in m_sessions)
            {
                session.Dispose();
            }
            m_sessions.Clear();
            if (m_server != null)
            {
                await m_server.StopAsync().ConfigureAwait(false);
                m_server = null;
            }
            await m_client.DisposeAsync().ConfigureAwait(false);
            try
            {
                Directory.Delete(m_pkiRoot, true);
            }
            catch (IOException)
            {
                // best effort
            }
            catch (UnauthorizedAccessException)
            {
                // best effort
            }
        }

        /// <summary>
        /// 9.2-001: with no client connected the server stops at once: there
        /// is nobody to warn, so the ShutdownDelay countdown is skipped.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-001")]
        public async Task ShutdownWithoutClientsStopsWithoutDelayAsync()
        {
            TimeSpan elapsed = await StopServerAsync().ConfigureAwait(false);

            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(kShutdownDelay)),
                "no client is connected, so the server must not wait for the shutdown delay");
        }

        /// <summary>
        /// 9.2-002: one client monitors only the ServerStatus. It sees
        /// State = Shutdown and a SecondsTillShutdown countdown, closes its
        /// session, and the server then stops without waiting out the delay.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-002")]
        public async Task ShutdownNotifiesClientMonitoringServerStatusAsync()
        {
            ClientObserver observer = await ConnectAsync(subscriptions: 0, monitorServerStatus: true)
                .ConfigureAwait(false);

            Task<TimeSpan> stop = StopServerAsync();
            await observer.WaitForShutdownAsync().ConfigureAwait(false);
            observer.AssertCountdown(complete: false);
            await CloseAsync(observer).ConfigureAwait(false);
            TimeSpan elapsed = await stop.ConfigureAwait(false);

            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(kCooperativeStopLimit)),
                "the server stops once the notified client has closed its session");
        }

        /// <summary>
        /// 9.2-003: the client has 2, 5 or 10 active subscriptions. It is
        /// notified through each of them and every subscription is released
        /// with the session.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-003")]
        public Task ShutdownWithSubscriptionsNotifiesClientAsync(
            [Values(2, 5, 10)] int subscriptions)
        {
            return RunShutdownAsync(clients: 1, subscriptions, monitorServerStatus: true, cooperative: true);
        }

        /// <summary>
        /// 9.2-004: 5 clients with 2, 5 or 10 active subscriptions each.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-004")]
        public Task ShutdownWithFiveClientsAndSubscriptionsNotifiesAllAsync(
            [Values(2, 5, 10)] int subscriptions)
        {
            return RunShutdownAsync(clients: 5, subscriptions, monitorServerStatus: true, cooperative: true);
        }

        /// <summary>
        /// 9.2-005: 5 clients; 2 hold a browse continuation point and 3 have
        /// an active subscription.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-005")]
        public Task ShutdownWithBrowseContinuationPointsAndSubscriptionsAsync()
        {
            return RunMixedShutdownAsync(cooperative: true);
        }

        /// <summary>
        /// 9.2-Err-001: the client has active subscriptions but does not
        /// monitor the ServerState, so it does not know of the shutdown. The
        /// server still gives it the full ShutdownDelay, then closes the
        /// session; the client's next call fails instead of hanging.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-Err-001")]
        public Task ShutdownWithUnawareClientClosesSessionAfterDelayAsync()
        {
            return RunShutdownAsync(clients: 1, subscriptions: 2, monitorServerStatus: false, cooperative: false);
        }

        /// <summary>
        /// 9.2-Err-002: the client monitors the ServerStatus but does not
        /// close its session; the server closes it after the ShutdownDelay.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-Err-002")]
        public Task ShutdownWithClientThatStaysConnectedAsync()
        {
            return RunShutdownAsync(clients: 1, subscriptions: 0, monitorServerStatus: true, cooperative: false);
        }

        /// <summary>
        /// 9.2-Err-003: as 9.2-Err-002 with 2, 5 or 10 subscriptions.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-Err-003")]
        public Task ShutdownWithSubscribedClientThatStaysConnectedAsync(
            [Values(2, 5, 10)] int subscriptions)
        {
            return RunShutdownAsync(clients: 1, subscriptions, monitorServerStatus: true, cooperative: false);
        }

        /// <summary>
        /// 9.2-Err-004: 5 clients with 2, 5 or 10 subscriptions each that
        /// stay connected.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-Err-004")]
        public Task ShutdownWithFiveClientsThatStayConnectedAsync(
            [Values(2, 5, 10)] int subscriptions)
        {
            return RunShutdownAsync(clients: 5, subscriptions, monitorServerStatus: true, cooperative: false);
        }

        /// <summary>
        /// 9.2-Err-005: as 9.2-005 with clients that stay connected.
        /// </summary>
        [Test]
        [Property("Compliance", "Shutdown | 9.2-Err-005")]
        public Task ShutdownWithContinuationPointsAndClientsThatStayConnectedAsync()
        {
            return RunMixedShutdownAsync(cooperative: false);
        }

        private async Task RunShutdownAsync(int clients, int subscriptions, bool monitorServerStatus, bool cooperative)
        {
            var observers = new List<ClientObserver>();
            for (int ii = 0; ii < clients; ii++)
            {
                observers.Add(await ConnectAsync(subscriptions, monitorServerStatus).ConfigureAwait(false));
            }
            IServerInternal server = m_server!.Server.CurrentInstance;
            Assert.That(server.SessionManager.GetSessions(), Has.Count.EqualTo(clients));
            int expectedSubscriptions = clients * (monitorServerStatus ? Math.Max(1, subscriptions) : subscriptions);
            Assert.That(server.SubscriptionManager.GetSubscriptions(), Has.Count.EqualTo(expectedSubscriptions));

            await ShutdownAsync(observers, monitorServerStatus, cooperative).ConfigureAwait(false);
        }

        private async Task RunMixedShutdownAsync(bool cooperative)
        {
            var observers = new List<ClientObserver>();
            for (int ii = 0; ii < 2; ii++)
            {
                ClientObserver browser = await ConnectAsync(subscriptions: 0, monitorServerStatus: false)
                    .ConfigureAwait(false);
                ByteString continuationPoint = await BrowseWithContinuationPointAsync(browser.Session)
                    .ConfigureAwait(false);
                Assert.That(continuationPoint.IsEmpty, Is.False, "the browse keeps a continuation point");
                observers.Add(browser);
            }
            for (int ii = 0; ii < 3; ii++)
            {
                observers.Add(await ConnectAsync(subscriptions: 1, monitorServerStatus: true).ConfigureAwait(false));
            }

            await ShutdownAsync(observers, monitorServerStatus: true, cooperative).ConfigureAwait(false);
        }

        private async Task ShutdownAsync(List<ClientObserver> observers, bool monitorServerStatus, bool cooperative)
        {
            Task<TimeSpan> stop = StopServerAsync();
            foreach (ClientObserver observer in observers.Where(o => o.MonitorsServerStatus))
            {
                await observer.WaitForShutdownAsync().ConfigureAwait(false);
                if (cooperative)
                {
                    await CloseAsync(observer).ConfigureAwait(false);
                }
            }
            if (cooperative)
            {
                // Clients that did not monitor the status close as well.
                foreach (ClientObserver observer in observers.Where(o => !o.MonitorsServerStatus))
                {
                    await CloseAsync(observer).ConfigureAwait(false);
                }
            }
            TimeSpan elapsed = await stop.ConfigureAwait(false);

            if (cooperative)
            {
                Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(kCooperativeStopLimit)),
                    "the server stops once every client has closed its session");
            }
            else
            {
                Assert.That(elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(kShutdownDelay - 1)),
                    "the server gives connected clients the configured ShutdownDelay");
                Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(kShutdownDelay + 4)),
                    "the server does not wait for clients beyond the ShutdownDelay");
                foreach (ClientObserver observer in observers)
                {
                    using var cts = new CancellationTokenSource(s_observeTimeout);
                    await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await observer.Session
                            .ReadValueAsync(VariableIds.Server_ServerStatus_State, cts.Token)
                            .ConfigureAwait(false),
                        "a client of the stopped server gets an error, not a hang");
                }
            }
            if (monitorServerStatus)
            {
                foreach (ClientObserver observer in observers.Where(o => o.MonitorsServerStatus))
                {
                    // A client that stays connected sees the seconds count down.
                    observer.AssertCountdown(complete: !cooperative);
                }
            }
        }

        private async Task<TimeSpan> StopServerAsync()
        {
            // Stop the server itself, not the fixture: the fixture logs and
            // suppresses stop failures and bounds the stop with its own 5 s
            // watchdog. A failed or hung stop fails the test here; the
            // fixture stays for the cleanup in TearDownAsync.
            ReferenceServer server = m_server!.Server;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(kShutdownDelay + 15));
            var stopwatch = Stopwatch.StartNew();
            await server.StopAsync(cts.Token).ConfigureAwait(false);
            return stopwatch.Elapsed;
        }

        private async Task<ClientObserver> ConnectAsync(int subscriptions, bool monitorServerStatus)
        {
            var url = new Uri($"opc.tcp://localhost:{m_server!.Port}/{nameof(ReferenceServer)}");
            Client.ISession session = await m_client.ConnectAsync(url, SecurityPolicies.None).ConfigureAwait(false);
            m_sessions.Add(session);
            var observer = new ClientObserver(session, monitorServerStatus);
            int count = monitorServerStatus ? Math.Max(1, subscriptions) : subscriptions;
            for (int ii = 0; ii < count; ii++)
            {
                var subscription = new Client.Subscription(session.MessageContext.Telemetry)
                {
                    DisplayName = "shutdown " + ii,
                    PublishingInterval = 100,
                    KeepAliveCount = 10,
                    LifetimeCount = 100,
                    PublishingEnabled = true
                };
                session.AddSubscription(subscription);
                await subscription.CreateAsync().ConfigureAwait(false);
                if (ii < subscriptions)
                {
                    subscription.AddItem(new Client.MonitoredItem(subscription.DefaultItem)
                    {
                        StartNodeId = VariableIds.Server_ServerStatus_CurrentTime,
                        SamplingInterval = 100
                    });
                }
                if (monitorServerStatus)
                {
                    observer.Monitor(subscription);
                }
                await subscription.ApplyChangesAsync().ConfigureAwait(false);
            }
            return observer;
        }

        private static async Task<ByteString> BrowseWithContinuationPointAsync(Client.ISession session)
        {
            var description = new BrowseDescription
            {
                NodeId = ObjectIds.Server,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse response = await session
                .BrowseAsync(null, null, 1, new[] { description }.ToArrayOf(), CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                response.Results[0].StatusCode.ToString());
            return response.Results[0].ContinuationPoint;
        }

        private static async Task CloseAsync(ClientObserver observer)
        {
            try
            {
                await observer.Session.CloseAsync().ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // The server may already have closed the session.
            }
        }

        /// <summary>
        /// A client session that watches ServerStatus.State and
        /// ServerStatus.SecondsTillShutdown through each of its subscriptions.
        /// </summary>
        private sealed class ClientObserver
        {
            private readonly List<StatusWatch> m_watches = [];

            public ClientObserver(Client.ISession session, bool monitorsServerStatus)
            {
                Session = session;
                MonitorsServerStatus = monitorsServerStatus;
            }

            public Client.ISession Session { get; }

            public bool MonitorsServerStatus { get; }

            public void Monitor(Client.Subscription subscription)
            {
                m_watches.Add(new StatusWatch(subscription));
            }

            /// <summary>
            /// Waits until every subscription has delivered State = Shutdown
            /// and a positive SecondsTillShutdown. The two values arrive in
            /// separate notifications, so waiting for the state alone can run
            /// ahead of the countdown.
            /// </summary>
            public async Task WaitForShutdownAsync()
            {
                Assert.That(m_watches, Is.Not.Empty);
                Task timeout = Task.Delay(s_observeTimeout);
                foreach (StatusWatch watch in m_watches)
                {
                    Task completed = await Task.WhenAny(watch.Shutdown, timeout).ConfigureAwait(false);
                    Assert.That(completed, Is.SameAs(watch.Shutdown),
                        $"subscription '{watch.Name}' did not deliver State = Shutdown");
                    completed = await Task.WhenAny(watch.Countdown, timeout).ConfigureAwait(false);
                    Assert.That(completed, Is.SameAs(watch.Countdown),
                        $"subscription '{watch.Name}' did not deliver a positive SecondsTillShutdown");
                }
            }

            /// <summary>
            /// Every subscription delivered SecondsTillShutdown values within
            /// the configured delay that only go down. A client that stays
            /// for the complete countdown sees more than one value; single
            /// steps may be missing on a slow machine.
            /// </summary>
            public void AssertCountdown(bool complete)
            {
                foreach (StatusWatch watch in m_watches)
                {
                    uint[] seconds = [.. watch.SecondsTillShutdown.Where(s => s > 0)];
                    string seen = $"subscription '{watch.Name}' delivered SecondsTillShutdown {string.Join(", ", seconds)}";
                    Assert.That(seconds, Has.Length.GreaterThanOrEqualTo(complete ? 2 : 1), seen);
                    Assert.That(seconds, Has.All.InRange(1u, (uint)kShutdownDelay), seen);
                    Assert.That(seconds, Is.Unique.And.Ordered.Descending, seen);
                }
            }
        }

        /// <summary>
        /// The ServerStatus notifications of one subscription.
        /// </summary>
        private sealed class StatusWatch
        {
            private readonly TaskCompletionSource<bool> m_shutdown =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_countdown =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly List<uint> m_secondsTillShutdown = [];

            public StatusWatch(Client.Subscription subscription)
            {
                Name = subscription.DisplayName;
                var state = new Client.MonitoredItem(subscription.DefaultItem)
                {
                    StartNodeId = VariableIds.Server_ServerStatus_State,
                    SamplingInterval = 100
                };
                state.Notification += (_, e) =>
                {
                    if (e.NotificationValue is MonitoredItemNotification n &&
                        n.Value.WrappedValue.TryGetValue(out int value) &&
                        value == (int)ServerState.Shutdown)
                    {
                        m_shutdown.TrySetResult(true);
                    }
                };
                var seconds = new Client.MonitoredItem(subscription.DefaultItem)
                {
                    StartNodeId = VariableIds.Server_ServerStatus_SecondsTillShutdown,
                    SamplingInterval = 100
                };
                seconds.Notification += (_, e) =>
                {
                    if (e.NotificationValue is MonitoredItemNotification n &&
                        n.Value.WrappedValue.TryGetValue(out uint value))
                    {
                        lock (m_secondsTillShutdown)
                        {
                            m_secondsTillShutdown.Add(value);
                        }
                        if (value > 0)
                        {
                            m_countdown.TrySetResult(true);
                        }
                    }
                };
                subscription.AddItem(state);
                subscription.AddItem(seconds);
            }

            public string Name { get; }

            public Task Shutdown => m_shutdown.Task;

            public Task Countdown => m_countdown.Task;

            public IReadOnlyList<uint> SecondsTillShutdown
            {
                get
                {
                    lock (m_secondsTillShutdown)
                    {
                        return [.. m_secondsTillShutdown];
                    }
                }
            }
        }
    }
}
