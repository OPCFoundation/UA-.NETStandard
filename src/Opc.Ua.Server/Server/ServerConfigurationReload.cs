// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Configuration hot-reload of the server: watches the configuration file,
    /// reloads it when it changes, applies the trust-list part of the security
    /// configuration, and fans certificate changes of the certificate manager out
    /// to the endpoints.
    /// </summary>
    /// <remarks>
    /// A file change is dispatched through the protected virtual
    /// <c>OnConfigurationChangedAsync</c> and <c>OnUpdateConfigurationAsync</c> hooks
    /// of the server (see <see cref="IServerBootstrapHost"/>), which derived servers
    /// override. Reloads run one at a time; the server stop cancels the running reload
    /// and waits for it, so a configuration change cannot race the server stop.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "The owning server releases the watcher and the subscription as separate shutdown stages.")]
    internal sealed class ServerConfigurationReload
    {
        /// <summary>
        /// Creates the configuration hot-reload of a server.
        /// </summary>
        /// <param name="server">The server whose configuration is reloaded.</param>
        /// <param name="serverLock">The server lock an update is applied under.</param>
        /// <param name="logger">The logger of the server.</param>
        public ServerConfigurationReload(IServerBootstrapHost server, SemaphoreSlim serverLock, ILogger logger)
        {
            m_host = server;
            m_serverLock = serverLock;
            m_logger = logger;
        }

        /// <summary>
        /// Starts watching the configuration file (when the configuration was loaded
        /// from a file) and subscribes to the certificate changes of the certificate
        /// manager.
        /// </summary>
        /// <param name="configuration">The configuration the server started with.</param>
        public void Start(ApplicationConfiguration configuration)
        {

            lock (m_reloadLock)
            {
                m_reloadCancellation?.Dispose();
                m_reloadCancellation = new CancellationTokenSource();
                m_reloadTask = Task.CompletedTask;
            }

            // monitor the configuration file.
            if (!string.IsNullOrEmpty(configuration.SourceFilePath))
            {
                m_logger.ServerConfigurationWatcherStarted();
                m_configurationWatcher = new ConfigurationWatcher(configuration, m_host.MessageContext.Telemetry);
                m_configurationWatcher!.Changed += OnConfigurationFileChanged;
            }

            // Log availability of the new CertificateManager
            if (m_host.CertificateManager != null)
            {
                m_logger.CertificateManagerInitializedWithCountTrustLists(
                    m_host.CertificateManager.TrustLists.Count);

                // Subscribe to CertificateManager change notifications and
                // fan-out to OnCertificateUpdateAsync so endpoint descriptions
                // and transport listeners pick up cert hot-updates.
                m_certManagerSubscription = m_host.CertificateManager.CertificateChanges
                    .Subscribe(new CertificateManagerChangeObserver(m_host, m_logger));
            }
        }

        /// <summary>
        /// Stops watching the configuration file.
        /// </summary>
        public void DisposeConfigurationWatcher()
        {
            if (m_configurationWatcher is { } watcher)
            {
                watcher.Changed -= OnConfigurationFileChanged;
                watcher.Dispose();
            }
            m_configurationWatcher = null;
        }

        /// <summary>
        /// Stops watching the configuration file, cancels the reload in flight and
        /// waits until it has finished. Reloads queued afterwards are dropped until
        /// the next <see cref="Start"/>.
        /// </summary>
        /// <returns>A task that completes when no reload runs any more.</returns>
        public async ValueTask StopAsync()
        {
            DisposeConfigurationWatcher();
            Task reload;
            CancellationTokenSource? cancellation;
            lock (m_reloadLock)
            {
                cancellation = m_reloadCancellation;
                m_reloadCancellation = null;
                reload = m_reloadTask;
            }
            if (cancellation is null)
            {
                return;
            }
            try
            {
                cancellation.Cancel();
            }
            finally
            {
                // The queued reloads do not throw; they log their failures.
                await reload.ConfigureAwait(false);
                cancellation.Dispose();
            }
        }

        /// <summary>
        /// Queues a reload behind the reload in flight. Dropped while the server is
        /// stopped.
        /// </summary>
        /// <param name="args">The change of the configuration file.</param>
        public void QueueReload(ConfigurationWatcherEventArgs args)
        {
            lock (m_reloadLock)
            {
                if (m_reloadCancellation is not { } cancellation)
                {
                    return;
                }
                Task previous = m_reloadTask;
                CancellationToken token = cancellation.Token;
                // Task.Run keeps the overridable hook out of this lock.
                m_reloadTask = Task.Run(() => RunQueuedReloadAsync(previous, args, token), CancellationToken.None);
            }
        }

        /// <summary>
        /// Queues a reload when the configuration file changes.
        /// </summary>
        private void OnConfigurationFileChanged(object? sender, ConfigurationWatcherEventArgs args)
        {
            QueueReload(args);
        }

        /// <summary>
        /// Runs a reload after the previous one finished and logs its failure.
        /// </summary>
        private async Task RunQueuedReloadAsync(
            Task previous,
            ConfigurationWatcherEventArgs args,
            CancellationToken cancellationToken)
        {
            await previous.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await m_host.OnConfigurationChangedAsync(args, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // the server stopped.
            }
            catch (Exception e)
            {
                m_logger.FailedToUpdateConfiguration(e);
            }
        }

        /// <summary>
        /// Stops the fan-out of certificate changes.
        /// </summary>
        public void DisposeCertificateManagerSubscription()
        {
            m_certManagerSubscription?.Dispose();
            m_certManagerSubscription = null;
        }

        /// <summary>
        /// Loads the changed configuration file and applies it through the
        /// <c>OnUpdateConfigurationAsync</c> hook of the server.
        /// </summary>
        /// <param name="args">The change of the configuration file.</param>
        /// <param name="cancellationToken">Cancelled when the server stops.</param>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("ReflectionAnalysis", "IL2072",
            Justification = "Configuration.GetType() returns a concrete type whose constructor is preserved at the call site.")]
        public async Task ReloadAsync(ConfigurationWatcherEventArgs args, CancellationToken cancellationToken)
        {
            ApplicationConfiguration? configuration = null;
            try
            {
                configuration = await ApplicationConfiguration
                    .LoadWithStoreProvidersAsync(
                        new FileInfo(args.FilePath),
                        m_host.Configuration!.ApplicationType,
                        m_host.Configuration!.GetType(),
                        m_host.MessageContext.Telemetry,
                        m_host.Configuration!.GetActiveCertificateStoreProviders(),
                        certificatePasswordProvider: null,
                        m_host.Configuration!.GetApplicationSuppliedCertificateManager(),
                        cancellationToken)
                    .ConfigureAwait(false);

                await m_host.OnUpdateConfigurationAsync(configuration, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                m_logger.NotLoadUpdatedConfigurationFileFromFilePath(e, args.FilePath);
            }
            finally
            {
                if (configuration != null)
                {
                    await ReleaseLoadedConfigurationAsync(configuration).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Releases the certificate managers that loading created for a reloaded
        /// configuration once its settings were applied to the running configuration.
        /// </summary>
        /// <remarks>
        /// Only the trust-list store identifiers are copied onto the running configuration,
        /// so the loaded configuration and the managers its validation created are discarded.
        /// The running server's manager, and managers that an application or container holds,
        /// are left alone; an update hook that swapped the running manager into the loaded
        /// configuration still gets the manager the load created released.
        /// </remarks>
        /// <param name="configuration">The loaded configuration.</param>
        private async ValueTask ReleaseLoadedConfigurationAsync(ApplicationConfiguration configuration)
        {
            if (ReferenceEquals(configuration, m_host.Configuration))
            {
                return;
            }
            try
            {
                await configuration.ReleaseValidationCertificateManagersAsync(m_host.CertificateManager)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.FailedToUpdateConfiguration(e);
            }
        }

        /// <summary>
        /// Applies the trusted issuer, trusted peer and rejected certificate stores of
        /// an updated configuration and updates the certificate manager.
        /// </summary>
        /// <param name="configuration">The updated configuration.</param>
        /// <param name="cancellationToken">Cancels waiting for the server lock.</param>
        public async ValueTask ApplyAsync(
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken)
        {
            await m_serverLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // update security configuration.
                // Open the updated stores through the resolver of the running configuration,
                // its certificate manager when it has one, so a custom store type validates as
                // it did when the file was loaded.
                configuration.SecurityConfiguration.Validate(
                    m_host.MessageContext.Telemetry,
                    m_host.Configuration!.GetActiveCertificateStoreResolver(
                        m_host.MessageContext.Telemetry));

                ApplicationConfiguration currentConfiguration = m_host.Configuration!;
                SecurityConfiguration currentSecurityConfiguration = currentConfiguration
                    .SecurityConfiguration;

                currentSecurityConfiguration.TrustedIssuerCertificates = configuration
                    .SecurityConfiguration
                    .TrustedIssuerCertificates;
                currentSecurityConfiguration.TrustedPeerCertificates = configuration
                    .SecurityConfiguration
                    .TrustedPeerCertificates;
                currentSecurityConfiguration.RejectedCertificateStore = configuration
                    .SecurityConfiguration
                    .RejectedCertificateStore;

                if (m_host.CertificateManager != null)
                {
                    await m_host.CertificateManager.UpdateAsync(
                            m_host.Configuration!.SecurityConfiguration,
                            m_host.Configuration.ApplicationUri,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                m_logger.FailedToUpdateConfiguration(e);
            }
            finally
            {
                m_serverLock.Release();
            }
        }

        private readonly IServerBootstrapHost m_host;
        private readonly SemaphoreSlim m_serverLock;
        private readonly ILogger m_logger;
        private readonly Lock m_reloadLock = new();
        private ConfigurationWatcher? m_configurationWatcher;
        private CancellationTokenSource? m_reloadCancellation;
        private Task m_reloadTask = Task.CompletedTask;
        private IDisposable? m_certManagerSubscription;

        private sealed class CertificateManagerChangeObserver : IObserver<CertificateChangeEvent>
        {
            private readonly IServerBootstrapHost _server;
            private readonly ILogger _logger;

            public CertificateManagerChangeObserver(IServerBootstrapHost server, ILogger logger)
            {
                _server = server;
                _logger = logger;
            }

            public void OnNext(CertificateChangeEvent value)
            {
                if (value.Kind == CertificateChangeKind.ApplicationCertificateUpdated)
                {
                    _logger.CertificateManagerApplicationCertificateUpdated(value.CertificateType);

                    // Fan-out the cert update to endpoint descriptions and
                    // transport listeners. The reload itself was performed by
                    // CertificateManager.UpdateAsync /
                    // ReloadApplicationCertificatesAsync before this notification
                    // fired, so we only need to refresh downstream consumers.
                    try
                    {
                        ICertificateValidatorEx validator = _server.CertificateManager!;
                        var args = new CertificateUpdateEventArgs(
                            _server.Configuration?.SecurityConfiguration!,
                            validator);
                        _server.OnCertificateUpdate(args);
                    }
                    catch (Exception ex)
                    {
                        _logger.CertificateManagerChangeObserverFailedToFanOut(ex);
                    }
                }
            }

            public void OnError(Exception error)
            {
            }

            public void OnCompleted()
            {
            }
        }
    }
}
