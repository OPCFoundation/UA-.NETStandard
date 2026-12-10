// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// A server whose durable subscription restore fails does not start. It
    /// must release the session and subscription managers it already created
    /// without storing a partial restore, so that starting again restores
    /// every stored subscription.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    public sealed class SubscriptionRestoreStartupTests
    {
        private static readonly uint[] s_restoredIds = [41u, 42u];

        [Test]
        public async Task FailedRestoreReleasesTheManagersAndARetryRestoresEverySubscriptionAsync()
        {
            var state = new StartupState();
            state.Store
                .Setup(value => value.RestoreSubscriptionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new RestoreSubscriptionResult(
                    true,
                    [
                        SubscriptionRestoreFailureTests.CreateStored(41),
                        SubscriptionRestoreFailureTests.CreateStored(42)
                    ]));
            var fixture = new ServerFixture<RestoreRetryServer>(t => state.CreateServer(t))
            {
                DurableSubscriptionsEnabled = true
            };
            try
            {
                // 41 fails and 42 is restored, so the restore and the startup fail.
                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await fixture.StartAsync().ConfigureAwait(false));

                Assert.That(state.SessionManagers, Has.Count.EqualTo(1));
                Assert.That(state.SubscriptionManagers, Has.Count.EqualTo(1));
                Assert.Multiple(() =>
                {
                    Assert.That(state.SessionManagers[0].ShutDown, Is.True,
                        "the session monitor of the failed startup is stopped");
                    Assert.That(state.SessionManagers[0].Disposed, Is.True,
                        "the session manager of the failed startup is released");
                    Assert.That(state.SubscriptionManagers[0].Disposed, Is.True,
                        "the subscription manager of the failed startup is released");
                });
                state.Store.Verify(
                    value => value.StoreSubscriptionsAsync(
                        It.IsAny<IEnumerable<IStoredSubscription>>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
                state.Store.Verify(
                    value => value.OnSubscriptionRestoreCompleteAsync(
                        It.IsAny<Dictionary<uint, ArrayOf<uint>>>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);

                state.FailRestoreOf41 = false;
                RestoreRetryServer server = await fixture.StartAsync().ConfigureAwait(false);

                Assert.That(
                    server.CurrentInstance.SubscriptionManager.GetSubscriptions()
                        .Select(subscription => subscription.Id),
                    Is.EquivalentTo(s_restoredIds));
                Assert.That(state.SessionManagers[1].Disposed, Is.False);
                state.Store.Verify(
                    value => value.OnSubscriptionRestoreCompleteAsync(
                        It.Is<Dictionary<uint, ArrayOf<uint>>>(created =>
                            created.Count == 2 && created.ContainsKey(41u) && created.ContainsKey(42u)),
                        It.IsAny<CancellationToken>()),
                    Times.Once);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                state.Servers[0].Dispose();
            }
        }

        /// <summary>
        /// A startup that fails after both managers started and were bound (here in the
        /// discovery setup) still shuts them down before the datastore is disposed.
        /// </summary>
        [Test]
        public async Task FailureAfterBindingShutsDownTheStartedManagersAsync()
        {
            var state = new StartupState { FailDiscoveryAfterStartup = true };
            state.Store
                .Setup(value => value.RestoreSubscriptionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new RestoreSubscriptionResult(true, []));
            var fixture = new ServerFixture<RestoreRetryServer>(t => state.CreateServer(t))
            {
                DurableSubscriptionsEnabled = true
            };
            try
            {
                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await fixture.StartAsync().ConfigureAwait(false));

                Assert.That(state.SessionManagers, Has.Count.EqualTo(1));
                Assert.That(state.SubscriptionManagers, Has.Count.EqualTo(1));
                Assert.Multiple(() =>
                {
                    Assert.That(state.SubscriptionManagers[0].ShutDown, Is.True,
                        "the started subscription manager is stopped");
                    Assert.That(state.SessionManagers[0].ShutDown, Is.True,
                        "the started session manager is stopped");
                    Assert.That(state.SubscriptionManagers[0].Disposed, Is.True);
                    Assert.That(state.SessionManagers[0].Disposed, Is.True);
                });
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                state.Servers[0].Dispose();
            }
        }

        /// <summary>
        /// A subscription manager that fails to shut down after a post-bind startup failure
        /// keeps its dependencies: nothing is disposed, and a later stop retries only the
        /// failed stage and then releases everything.
        /// </summary>
        [Test]
        public async Task FailedShutdownAfterBindingKeepsTheDependenciesForAStopRetryAsync()
        {
            var state = new StartupState { FailDiscoveryAfterStartup = true, FailFirstSubscriptionShutdown = true };
            state.Store
                .Setup(value => value.RestoreSubscriptionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new RestoreSubscriptionResult(true, []));
            var fixture = new ServerFixture<RestoreRetryServer>(t => state.CreateServer(t))
            {
                DurableSubscriptionsEnabled = true
            };
            try
            {
                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await fixture.StartAsync().ConfigureAwait(false));

                TrackingSubscriptionManager subscriptions = state.SubscriptionManagers[0];
                TrackingSessionManager sessions = state.SessionManagers[0];
                Assert.Multiple(() =>
                {
                    Assert.That(subscriptions.ShutdownCount, Is.EqualTo(1));
                    Assert.That(subscriptions.Disposed, Is.False,
                        "the manager that failed to stop keeps its datastore");
                    Assert.That(sessions.ShutDown, Is.True);
                    Assert.That(sessions.Disposed, Is.False,
                        "the datastore is retained for the stop retry");
                });

                await state.Servers[0].StopAsync().ConfigureAwait(false);

                Assert.Multiple(() =>
                {
                    Assert.That(subscriptions.ShutdownCount, Is.EqualTo(2));
                    Assert.That(subscriptions.Disposed, Is.True);
                    Assert.That(sessions.ShutdownCount, Is.EqualTo(1),
                        "the session stage completed during the failed startup");
                    Assert.That(sessions.Disposed, Is.True);
                });
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                state.Servers[0].Dispose();
            }
        }

        private sealed class StartupState
        {
            public Mock<ISubscriptionStore> Store { get; } = new Mock<ISubscriptionStore>();

            public bool FailRestoreOf41 { get; set; } = true;

            public bool FailDiscoveryAfterStartup { get; set; }

            public bool FailFirstSubscriptionShutdown { get; set; }

            public List<RestoreRetryServer> Servers { get; } = [];

            public List<TrackingSessionManager> SessionManagers { get; } = [];

            public List<TrackingSubscriptionManager> SubscriptionManagers { get; } = [];

            public RestoreRetryServer CreateServer(ITelemetryContext telemetry)
            {
                var server = new RestoreRetryServer(telemetry, this);
                Servers.Add(server);
                return server;
            }
        }

        /// <summary>
        /// Server that records the managers it creates and restores from a
        /// shared subscription store.
        /// </summary>
        private sealed class RestoreRetryServer : StandardServer
        {
            private readonly StartupState m_state;

            public RestoreRetryServer(ITelemetryContext telemetry, StartupState state)
                : base(telemetry)
            {
                m_state = state;
                Services
                    .AddComponent<ISessionManager>(CreateTrackingSessionManager)
                    .AddComponent<ISubscriptionManager>(CreateTrackingSubscriptionManager)
                    .AddComponent<ISubscriptionStore>((_, _) => m_state.Store.Object);
            }

            private TrackingSessionManager CreateTrackingSessionManager(
                IServerInternal server,
                ApplicationConfiguration configuration)
            {
                var manager = new TrackingSessionManager(server, configuration);
                m_state.SessionManagers.Add(manager);
                return manager;
            }

            private TrackingSubscriptionManager CreateTrackingSubscriptionManager(
                IServerInternal server,
                ApplicationConfiguration configuration)
            {
                var manager = new TrackingSubscriptionManager(server, configuration, m_state);
                m_state.SubscriptionManagers.Add(manager);
                return manager;
            }
        }

        private sealed class TrackingSessionManager : SessionManager
        {
            public TrackingSessionManager(IServerInternal server, ApplicationConfiguration configuration)
                : base(server, configuration)
            {
            }

            public bool Disposed { get; private set; }

            public bool ShutDown => ShutdownCount > 0;

            public int ShutdownCount { get; private set; }

            public override ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
            {
                ShutdownCount++;
                return base.ShutdownAsync(cancellationToken);
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class TrackingSubscriptionManager : SubscriptionManager
        {
            private readonly StartupState m_state;
            private readonly ApplicationConfiguration m_configuration;

            public TrackingSubscriptionManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                StartupState state)
                : base(server, configuration)
            {
                m_state = state;
                m_configuration = configuration;
            }

            public bool Disposed { get; private set; }

            public bool ShutDown => ShutdownCount > 0;

            public int ShutdownCount { get; private set; }

            public override async ValueTask StartupAsync(CancellationToken cancellationToken = default)
            {
                await base.StartupAsync(cancellationToken).ConfigureAwait(false);
                if (m_state.FailDiscoveryAfterStartup)
                {
                    // the discovery setup after the binding rejects an endpoint without a URL.
                    m_configuration.ServerConfiguration!.RegistrationEndpoint =
                        new EndpointDescription { EndpointUrl = string.Empty };
                }
            }

            public override ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
            {
                ShutdownCount++;
                if (m_state.FailFirstSubscriptionShutdown && ShutdownCount == 1)
                {
                    throw new ServiceResultException(StatusCodes.BadInternalError);
                }
                return base.ShutdownAsync(cancellationToken);
            }

            protected override ValueTask<ISubscription> RestoreSubscriptionAsync(
                IStoredSubscription storedSubscription,
                CancellationToken cancellationToken = default)
            {
                if (m_state.FailRestoreOf41 && storedSubscription.Id == 41)
                {
                    throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
                }

                return base.RestoreSubscriptionAsync(storedSubscription, cancellationToken);
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
