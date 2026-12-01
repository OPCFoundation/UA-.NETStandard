// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The asynchronous startup hooks of <see cref="StandardServer"/>: the startup
    /// awaits the node-manager hook with its cancellation token, keeps calling a
    /// legacy synchronous override, and the server stop cancels and awaits a
    /// configuration reload in flight.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class ServerStartupHooksTests
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The startup awaits an overridden <c>CreateMasterNodeManagerAsync</c> and passes it
        /// the startup cancellation token.
        /// </summary>
        [Test]
        public async Task StartupAwaitsCustomAsyncNodeManagerHookAsync()
        {
            var fixture = new ServerFixture<AsyncHookServer>(telemetry => new AsyncHookServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                Assert.That(fixture.Server.AsyncCalls, Is.EqualTo(1));
                Assert.That(fixture.Server.TokenCanBeCanceled, Is.True);
                Assert.That(fixture.Server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A subclass that still overrides the obsolete synchronous
        /// <c>CreateMasterNodeManager</c> keeps its override; its call to the base reaches
        /// the asynchronous hook.
        /// </summary>
        [Test]
        public async Task StartupCallsLegacySyncNodeManagerOverrideAsync()
        {
            var fixture = new ServerFixture<SyncHookServer>(telemetry => new SyncHookServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                Assert.That(fixture.Server.SyncCalls, Is.EqualTo(1));
                Assert.That(fixture.Server.AsyncCalls, Is.EqualTo(1));
                Assert.That(fixture.Server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Cancelling the startup while the node-manager hook runs ends the startup with
        /// an <see cref="OperationCanceledException"/>.
        /// </summary>
        [Test]
        public async Task StartupCancellationReachesNodeManagerHookAsync()
        {
            using var startup = new CancellationTokenSource();
            BlockingHookServer? server = null;
            var fixture = new ServerFixture<BlockingHookServer>(telemetry =>
                server = new BlockingHookServer(telemetry))
            {
                SecurityNone = true,
                StartupCancellationToken = startup.Token
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            Task start = fixture.StartAsync();
            try
            {
                await WaitAsync(start, BlockingHookServer.Entered(() => server)).ConfigureAwait(false);
                startup.Cancel();

                Assert.That(await WhenCompletedAsync(start).ConfigureAwait(false), Is.True,
                    "The startup did not observe the cancellation.");
                Assert.That(async () => await start.ConfigureAwait(false),
                    Throws.InstanceOf<OperationCanceledException>());
                Assert.That(server!.ObservedCancellation, Is.True);
            }
            finally
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A synchronous <c>OnServerStarting</c> override that calls <c>SetServerError</c>
        /// before or after calling the base does not deadlock on the server lock.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task OnServerStartingOverrideCanSetServerErrorAsync(bool beforeBase)
        {
            var fixture = new ServerFixture<StartingHookServer>(
                telemetry => new StartingHookServer(telemetry, beforeBase))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            Task start = fixture.StartAsync();
            Assert.That(await WhenCompletedAsync(start).ConfigureAwait(false), Is.True,
                "The startup deadlocked in the OnServerStarting override.");
            await start.ConfigureAwait(false);
            try
            {
                Assert.That(fixture.Server.ServerErrorSet, Is.True);
                Assert.That(fixture.Server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The server stop cancels a configuration reload in flight and waits for it; a
        /// change raised after the stop does not start another reload.
        /// </summary>
        [Test]
        public async Task ConfigurationChangeDuringShutdownIsCancelledAndAwaitedAsync()
        {
            var fixture = new ServerFixture<ReloadProbeServer>(telemetry => new ReloadProbeServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            ReloadProbeServer server = fixture.Server;
            var args = new ConfigurationWatcherEventArgs(fixture.Config, "probe.xml");
            try
            {
                server.RaiseConfigurationChanged(args);
                Assert.That(await WhenCompletedAsync(server.FirstReloadEntered.Task).ConfigureAwait(false), Is.True,
                    "The reload did not start.");

                Assert.That(
                    async () => await server.StopAsync(CancellationToken.None).ConfigureAwait(false),
                    Throws.Nothing);

                Assert.That(server.ReloadFinished, Is.True, "The stop returned before the reload finished.");
                Assert.That(server.ReloadCancelled, Is.True, "The stop did not cancel the reload.");

                Assert.That(() => server.RaiseConfigurationChanged(args), Throws.Nothing);
                await Task.Delay(200).ConfigureAwait(false);
                Assert.That(server.ReloadCalls, Is.EqualTo(1), "A change after the stop started a reload.");
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A reload that throws is logged instead of being lost on an async void handler,
        /// and does not stop the next reload.
        /// </summary>
        [Test]
        public async Task FailingConfigurationReloadDoesNotBlockNextReloadAsync()
        {
            var fixture = new ServerFixture<ReloadProbeServer>(telemetry => new ReloadProbeServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            ReloadProbeServer server = fixture.Server;
            server.ThrowFromReload = true;
            var args = new ConfigurationWatcherEventArgs(fixture.Config, "probe.xml");
            try
            {
                server.RaiseConfigurationChanged(args);
                server.RaiseConfigurationChanged(args);
                Assert.That(await server.Calls.WaitAsync(s_timeout).ConfigureAwait(false), Is.True);
                Assert.That(await server.Calls.WaitAsync(s_timeout).ConfigureAwait(false), Is.True);
                Assert.That(server.ReloadCalls, Is.EqualTo(2));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// <c>SetServerStateAsync</c> and <c>SetServerErrorAsync</c> update a running server,
        /// and a bad server error makes the next state change fail.
        /// </summary>
        [Test]
        public async Task AsyncStateAndErrorSettersUpdateRunningServerAsync()
        {
            var fixture = new ServerFixture<StateProbeServer>(telemetry => new StateProbeServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            StateProbeServer server = fixture.Server;
            try
            {
                await server.CallSetServerStateAsync(ServerState.Running).ConfigureAwait(false);
                Assert.That(server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));

                await server.CallSetServerErrorAsync(new ServiceResult(StatusCodes.BadInternalError))
                    .ConfigureAwait(false);
                Assert.That(
                    async () => await server.CallSetServerStateAsync(ServerState.Running).ConfigureAwait(false),
                    Throws.InstanceOf<ServiceResultException>());

                await server.CallSetServerErrorAsync(ServiceResult.Good).ConfigureAwait(false);
                await server.CallSetServerStateAsync(ServerState.Running).ConfigureAwait(false);
                Assert.That(server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A subclass that overrides the synchronous <c>SetServerState</c> keeps observing
        /// the state changes the startup makes through <c>SetServerStateAsync</c>.
        /// </summary>
        [Test]
        public async Task StartupCallsLegacySyncSetServerStateOverrideAsync()
        {
            var fixture = new ServerFixture<SyncStateServer>(telemetry => new SyncStateServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                Assert.That(fixture.Server.SyncStateCalls, Is.GreaterThanOrEqualTo(1));
                Assert.That(fixture.Server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The obsolete <c>ShutDownDelay</c> returns at once when no session is connected.
        /// </summary>
        [Test]
        public async Task ObsoleteShutDownDelayReturnsWithoutSessionsAsync()
        {
            var fixture = new ServerFixture<StateProbeServer>(telemetry => new StateProbeServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                Task delay = Task.Run(fixture.Server.CallShutDownDelay);
                Assert.That(await WhenCompletedAsync(delay).ConfigureAwait(false), Is.True);
                Assert.That(fixture.Server.CurrentInstance.CurrentState, Is.EqualTo(ServerState.Running));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The default configuration reload loads the changed file and applies it; a file
        /// that cannot be loaded is logged, and a cancelled reload throws.
        /// </summary>
        [Test]
        public async Task DefaultConfigurationReloadAppliesLogsAndCancelsAsync()
        {
            var fixture = new ServerFixture<StateProbeServer>(telemetry => new StateProbeServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            StateProbeServer server = fixture.Server;
            string filePath = Path.Combine(Path.GetTempPath(), $"rt6-reload-{Guid.NewGuid():N}.xml");
            try
            {
                fixture.Config.SaveToFile(filePath);
                await server.CallDefaultReloadAsync(
                    new ConfigurationWatcherEventArgs(fixture.Config, filePath),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(server.UpdateCalls, Is.EqualTo(1));
                Assert.That(server.LoadedOwnCertificateManager, Is.True,
                    "The reloaded configuration must get its own certificate manager.");

                string missing = Path.Combine(Path.GetTempPath(), $"rt6-missing-{Guid.NewGuid():N}.xml");
                Assert.That(
                    async () => await server.CallDefaultReloadAsync(
                        new ConfigurationWatcherEventArgs(fixture.Config, missing),
                        CancellationToken.None).ConfigureAwait(false),
                    Throws.Nothing);
                Assert.That(server.UpdateCalls, Is.EqualTo(1));

                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                Assert.That(
                    async () => await server.CallDefaultReloadAsync(
                        new ConfigurationWatcherEventArgs(fixture.Config, filePath),
                        cancelled.Token).ConfigureAwait(false),
                    Throws.InstanceOf<OperationCanceledException>());
            }
            finally
            {
                File.Delete(filePath);
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static async Task<bool> WhenCompletedAsync(Task task)
        {
            return await Task.WhenAny(task, Task.Delay(s_timeout)).ConfigureAwait(false) == task;
        }

        private static async Task WaitAsync(Task start, Func<Task> entered)
        {
            Task hook = entered();
            Task completed = await Task.WhenAny(hook, start, Task.Delay(s_timeout)).ConfigureAwait(false);
            if (completed == start)
            {
                await start.ConfigureAwait(false);
                Assert.Fail("The startup completed without reaching the node-manager hook.");
            }
            Assert.That(completed, Is.SameAs(hook), "The startup did not reach the node-manager hook.");
        }

        private sealed class AsyncHookServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            public int AsyncCalls { get; private set; }

            public bool TokenCanBeCanceled { get; private set; }

            protected override ValueTask<IMasterNodeManager> CreateMasterNodeManagerAsync(
                IServerInternal server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                AsyncCalls++;
                TokenCanBeCanceled = cancellationToken.CanBeCanceled;
                return base.CreateMasterNodeManagerAsync(server, configuration, cancellationToken);
            }
        }

#pragma warning disable CS0618, CS0672 // the legacy synchronous hook is obsolete
        private sealed class SyncHookServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            public int SyncCalls { get; private set; }

            public int AsyncCalls { get; private set; }

            protected override IMasterNodeManager CreateMasterNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration)
            {
                SyncCalls++;
                return base.CreateMasterNodeManager(server, configuration);
            }

            protected override ValueTask<IMasterNodeManager> CreateMasterNodeManagerAsync(
                IServerInternal server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                AsyncCalls++;
                return base.CreateMasterNodeManagerAsync(server, configuration, cancellationToken);
            }
        }
#pragma warning restore CS0618, CS0672

        private sealed class BlockingHookServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            private readonly TaskCompletionSource<bool> m_entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool m_observedCancellation;

            public bool ObservedCancellation => m_observedCancellation;

            /// <summary>
            /// Waits until the server is created and its node-manager hook runs.
            /// </summary>
            public static Func<Task> Entered(Func<BlockingHookServer?> server)
            {
                return async () =>
                {
                    while (server() is null)
                    {
                        await Task.Delay(10).ConfigureAwait(false);
                    }
                    await server()!.m_entered.Task.ConfigureAwait(false);
                };
            }

            protected override async ValueTask<IMasterNodeManager> CreateMasterNodeManagerAsync(
                IServerInternal server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                m_entered.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    m_observedCancellation = true;
                    throw;
                }
                throw new InvalidOperationException("The startup was not cancelled.");
            }
        }

        private sealed class StateProbeServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            private int m_updateCalls;

            public int UpdateCalls => Volatile.Read(ref m_updateCalls);

            public ValueTask CallSetServerStateAsync(ServerState state)
            {
                return SetServerStateAsync(state);
            }

            public ValueTask CallSetServerErrorAsync(ServiceResult error)
            {
                return SetServerErrorAsync(error);
            }

            public void CallShutDownDelay()
            {
#pragma warning disable CS0618 // the blocking shutdown delay is obsolete
                ShutDownDelay();
#pragma warning restore CS0618
            }

            public Task CallDefaultReloadAsync(
                ConfigurationWatcherEventArgs args,
                CancellationToken cancellationToken)
            {
                return OnConfigurationChangedAsync(args, cancellationToken);
            }

            public bool LoadedOwnCertificateManager { get; private set; }

            protected override async ValueTask OnUpdateConfigurationAsync(
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                // Records the reload without re-applying the stores of the running test server,
                // and releases the certificate manager the load created for the new configuration.
                Interlocked.Increment(ref m_updateCalls);
                if (configuration.CertificateManager is CertificateManager loaded &&
                    !ReferenceEquals(loaded, CertificateManager) &&
                    !ReferenceEquals(loaded, Configuration?.CertificateManager))
                {
                    LoadedOwnCertificateManager = true;
                    await loaded.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private sealed class SyncStateServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            private int m_syncStateCalls;

            public int SyncStateCalls => Volatile.Read(ref m_syncStateCalls);

            protected override void SetServerState(ServerState state)
            {
                Interlocked.Increment(ref m_syncStateCalls);
                base.SetServerState(state);
            }
        }

        private sealed class StartingHookServer(ITelemetryContext telemetry, bool beforeBase)
            : StandardServer(telemetry)
        {
            public bool ServerErrorSet { get; private set; }

            protected override void OnServerStarting(ApplicationConfiguration configuration)
            {
                if (beforeBase)
                {
                    SetServerError(ServiceResult.Good);
                    ServerErrorSet = true;
                }
                base.OnServerStarting(configuration);
                if (!beforeBase)
                {
                    SetServerError(ServiceResult.Good);
                    ServerErrorSet = true;
                }
            }
        }

        private sealed class ReloadProbeServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            private int m_reloadCalls;
            private volatile bool m_reloadCancelled;
            private volatile bool m_reloadFinished;

            public TaskCompletionSource<bool> FirstReloadEntered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public SemaphoreSlim Calls { get; } = new(0);

            public bool ThrowFromReload { get; set; }

            public int ReloadCalls => Volatile.Read(ref m_reloadCalls);

            public bool ReloadCancelled => m_reloadCancelled;

            public bool ReloadFinished => m_reloadFinished;

            public void RaiseConfigurationChanged(ConfigurationWatcherEventArgs args)
            {
#pragma warning disable CS0618 // the event handler hook is obsolete
                OnConfigurationChangedAsync(this, args);
#pragma warning restore CS0618
            }

            protected override async Task OnConfigurationChangedAsync(
                ConfigurationWatcherEventArgs args,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref m_reloadCalls);
                Calls.Release();
                FirstReloadEntered.TrySetResult(true);
                if (ThrowFromReload)
                {
                    throw new InvalidOperationException("Reload failed.");
                }
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    m_reloadCancelled = true;
                    throw;
                }
                finally
                {
                    m_reloadFinished = true;
                }
            }
        }
    }
}
