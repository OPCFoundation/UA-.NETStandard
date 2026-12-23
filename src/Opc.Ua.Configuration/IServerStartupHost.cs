// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Configuration
{
    /// <summary>
    /// The host-specific steps of a hosted server's startup and shutdown.
    /// <see cref="ServerStartupOrchestrator"/> calls them in a fixed order.
    /// </summary>
    internal interface IServerStartupHost
    {
        /// <summary>
        /// Whether the orchestrator disposes the application when it stops.
        /// <c>false</c> when the application belongs to a shared provider.
        /// </summary>
        bool OwnsApplication { get; }

        /// <summary>
        /// Whether the endpoints serve clients as soon as the server is started
        /// instead of after <see cref="OnServerStartedAsync"/>.
        /// </summary>
        bool ServeClientsDuringStartupTasks { get; }

        /// <summary>
        /// Creates the application, or returns the shared one. The orchestrator stops
        /// it even when a later step fails, so do the work that can fail in
        /// <see cref="ConfigureApplicationAsync"/>.
        /// </summary>
        IApplicationInstance CreateApplication();

        /// <summary>
        /// Builds or loads the configuration and assigns it to
        /// <see cref="IApplicationInstance.ApplicationConfiguration"/>.
        /// </summary>
        ValueTask ConfigureApplicationAsync(IApplicationInstance application, CancellationToken ct);

        /// <summary>
        /// Checks, and creates if needed, the application instance certificates.
        /// </summary>
        /// <returns><c>false</c> when the application has no valid certificate.</returns>
        ValueTask<bool> CheckApplicationCertificatesAsync(
            IApplicationInstance application,
            ApplicationConfiguration configuration,
            CancellationToken ct);

        /// <summary>
        /// Creates the server and applies everything that must be in place before it
        /// starts. The host keeps and disposes the server.
        /// </summary>
        ServerBase CreateServer(
            IApplicationInstance application,
            ApplicationConfiguration configuration,
            CancellationToken ct);

        /// <summary>
        /// Runs the post-start work, such as the startup tasks. The endpoints are bound
        /// but do not serve clients yet, unless
        /// <see cref="ServeClientsDuringStartupTasks"/> is set.
        /// </summary>
        ValueTask OnServerStartedAsync(CancellationToken ct);

        /// <summary>
        /// The endpoint URLs to report through <see cref="LogListening"/>.
        /// </summary>
        IEnumerable<string> GetListenEndpointUrls(ApplicationConfiguration configuration);

        /// <summary>
        /// Logs an endpoint that now serves clients.
        /// </summary>
        void LogListening(string endpointUrl);

        /// <summary>
        /// Logs that the application stops.
        /// </summary>
        void LogStopping();

        /// <summary>
        /// Logs a failure to stop the application, which does not fail the shutdown.
        /// </summary>
        void LogStopFailed(Exception exception);
    }
}
