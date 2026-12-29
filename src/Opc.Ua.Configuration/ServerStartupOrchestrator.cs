// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Configuration
{
    /// <summary>
    /// Runs the startup sequence shared by the hosted regular server, GDS and LDS:
    /// create and configure the application, check its certificates, create and start
    /// the server, run the post-start work, and only then serve clients.
    /// </summary>
    /// <remarks>
    /// The orchestrator covers the steps around the server. What happens inside
    /// <see cref="IApplicationInstance.StartAsync"/> belongs to the server type.
    /// The host decides when to call <see cref="StopAsync"/> and disposes the server.
    /// </remarks>
    internal sealed class ServerStartupOrchestrator
    {
        /// <summary>
        /// Creates an orchestrator that runs the steps of <paramref name="host"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is <c>null</c>.</exception>
        public ServerStartupOrchestrator(IServerStartupHost host)
        {
            m_host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>
        /// The application, from its creation until <see cref="StopAsync"/>.
        /// </summary>
        public IApplicationInstance? Application => Volatile.Read(ref m_application);

        /// <summary>
        /// Starts the server and completes when <paramref name="stoppingToken"/> is
        /// cancelled. A failure or a cancellation during the startup is thrown; the
        /// caller still has to call <see cref="StopAsync"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">The host assigned no configuration,
        /// or the application has no valid certificate.</exception>
        public async Task RunAsync(CancellationToken stoppingToken)
        {
            IApplicationInstance application = m_host.CreateApplication();
            Volatile.Write(ref m_application, application);

            await m_host.ConfigureApplicationAsync(application, stoppingToken).ConfigureAwait(false);
            ApplicationConfiguration configuration = application.ApplicationConfiguration ??
                throw new InvalidOperationException(
                    "The application configuration was not assigned.");

            if (!await m_host
                .CheckApplicationCertificatesAsync(application, configuration, stoppingToken)
                .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "Application instance certificate invalid.");
            }

            ServerBase server = m_host.CreateServer(application, configuration, stoppingToken);

            // The endpoints are bound by StartAsync but serve clients only once
            // the post-start work has run, unless the host opted out.
            server.AcceptConnectionsOnStart = m_host.ServeClientsDuringStartupTasks;
            await application.StartAsync(server, stoppingToken).ConfigureAwait(false);
            await m_host.OnServerStartedAsync(stoppingToken).ConfigureAwait(false);

            // The activation is not bound to the token once it has begun.
            stoppingToken.ThrowIfCancellationRequested();
            await server.StartAcceptingConnectionsAsync(stoppingToken).ConfigureAwait(false);

            foreach (string url in m_host.GetListenEndpointUrls(configuration))
            {
                m_host.LogListening(url);
            }

            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on host shutdown.
            }
        }

        /// <summary>
        /// Runs <see cref="RunAsync"/> and, when the server fails, stops the application
        /// and disposes the server before the failure is thrown. After a cancellation
        /// nothing is cleaned up here: the host does it when it stops.
        /// </summary>
        /// <param name="disposeServer">Disposes the server that the host created, if any.</param>
        /// <param name="stoppingToken">Cancelled when the host stops.</param>
        public async Task RunWithFailureCleanupAsync(Action disposeServer, CancellationToken stoppingToken)
        {
            try
            {
                await RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await StopCoreAsync(disposeServer, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // The startup failure is the one to report.
                    m_host.LogStopFailed(ex);
                }
                throw;
            }
        }

        /// <summary>
        /// Stops the application and disposes it when the host owns it. Does nothing
        /// when no application was created. A call during or after another one waits for
        /// that one to finish, so the caller can tear down what the application uses.
        /// Cancelling <paramref name="cancellationToken"/> ends only that wait.
        /// </summary>
        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            return StopCoreAsync(disposeServer: null, cancellationToken);
        }

        /// <summary>
        /// Claims the disposal of the server, which must not overlap a shutdown because
        /// the shutdown uses the server. A shutdown in progress runs
        /// <paramref name="disposeServer"/> when it ends, and one that starts after the
        /// claim waits for <see cref="EndServerDisposal"/>.
        /// </summary>
        /// <param name="disposeServer">Disposes the server that the host created, if any.</param>
        /// <returns><c>true</c> when the caller has to dispose the server now and then call
        /// <see cref="EndServerDisposal"/>; <c>false</c> when the shutdown in progress or
        /// another caller disposes it.</returns>
        public bool TryBeginServerDisposal(Action disposeServer)
        {
            lock (m_shutdownLock)
            {
                if (m_shutdown is { IsCompleted: false })
                {
                    m_disposeServer = disposeServer;
                    return false;
                }
                if (m_serverDisposal != null)
                {
                    return false;
                }
                m_serverDisposal = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                return true;
            }
        }

        /// <summary>
        /// Ends the disposal that <see cref="TryBeginServerDisposal"/> let the caller run.
        /// </summary>
        public void EndServerDisposal()
        {
            lock (m_shutdownLock)
            {
                m_serverDisposal?.SetResult(true);
                m_serverDisposal = null;
            }
        }

        private async ValueTask StopCoreAsync(Action? disposeServer, CancellationToken cancellationToken)
        {
            IApplicationInstance? application;
            Task? otherShutdown;
            Task? serverDisposal;
            var shutdown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m_shutdownLock)
            {
                application = m_application;
                Volatile.Write(ref m_application, null);
                otherShutdown = m_shutdown;
                serverDisposal = m_serverDisposal?.Task;
                if (application != null)
                {
                    m_shutdown = shutdown.Task;
                    m_disposeServer = disposeServer;
                }
            }
            if (application == null)
            {
                if (otherShutdown != null)
                {
                    await otherShutdown.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            try
            {
                if (serverDisposal != null)
                {
                    await serverDisposal.ConfigureAwait(false);
                }
                await StopApplicationAsync(application, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CompleteShutdown(shutdown);
            }
        }

        /// <summary>
        /// Disposes the server if that was requested and ends the shutdown. A request that
        /// arrives meanwhile is served here too, so the server is never disposed concurrently.
        /// </summary>
        private void CompleteShutdown(TaskCompletionSource<bool> shutdown)
        {
            while (true)
            {
                Action? disposeServer;
                lock (m_shutdownLock)
                {
                    disposeServer = m_disposeServer;
                    m_disposeServer = null;
                    if (disposeServer == null)
                    {
                        shutdown.SetResult(true);
                        return;
                    }
                }

                try
                {
                    disposeServer();
                }
                catch (Exception ex)
                {
                    m_host.LogStopFailed(ex);
                }
            }
        }

        private async ValueTask StopApplicationAsync(
            IApplicationInstance application,
            CancellationToken cancellationToken)
        {
            m_host.LogStopping();
            try
            {
                await application.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_host.LogStopFailed(ex);
            }
            finally
            {
                if (m_host.OwnsApplication)
                {
                    await application.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Lets the application check its own certificates and create missing ones.
        /// </summary>
        public static ValueTask<bool> CheckOwnCertificatesAsync(
            IApplicationInstance application,
            CancellationToken ct)
        {
            return application.CheckApplicationInstanceCertificatesAsync(
                silent: true,
                CertificateFactory.DefaultLifeTime,
                ct);
        }

        private readonly Lock m_shutdownLock = new();
        private readonly IServerStartupHost m_host;
        private IApplicationInstance? m_application;
        private Task? m_shutdown;
        private Action? m_disposeServer;
        private TaskCompletionSource<bool>? m_serverDisposal;
    }
}
