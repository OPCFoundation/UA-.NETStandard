// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Bindings;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The bootstrap host of the server: each member forwards to the protected (virtual)
    /// member or the state of the same name, so the overrides of derived servers are what
    /// <see cref="ServerBootstrapper"/> calls.
    /// </summary>
    public partial class StandardServer
    {
        /// <inheritdoc/>
        ServerInternalData? IServerBootstrapHost.ServerInternal
        {
            get => m_serverInternal;
            set => m_serverInternal = value;
        }

        /// <inheritdoc/>
        IDynamicNodeManagerHost? IServerBootstrapHost.NodeManagerHost
        {
            get => Volatile.Read(ref m_nodeManagerHost);
            set => Volatile.Write(ref m_nodeManagerHost, value);
        }

        /// <inheritdoc/>
        ApplicationConfiguration? IServerBootstrapHost.Configuration => Configuration;

        /// <inheritdoc/>
        ServerProperties? IServerBootstrapHost.ServerProperties => ServerProperties;

        /// <inheritdoc/>
        TimeProvider IServerBootstrapHost.TimeProvider => TimeProvider;

        /// <inheritdoc/>
        IReadOnlyList<IUserTokenAuthenticator> IServerBootstrapHost.PreStartAuthenticators => m_preStartAuthenticators;

        /// <inheritdoc/>
        IReadOnlyList<IIdentityAugmenter> IServerBootstrapHost.PreStartIdentityAugmenters => m_preStartIdentityAugmenters;

        /// <inheritdoc/>
        IReadOnlyList<HistorianProviderRegistration> IServerBootstrapHost.HistorianProviders => m_historianProviders;

        /// <inheritdoc/>
        IReadOnlyList<Hosting.IServerPreStartupTask> IServerBootstrapHost.PreStartupTasks => m_preStartupTasks;

        /// <inheritdoc/>
        ServiceResult IServerBootstrapHost.ServerError
        {
            get => ServerError;
            set => ServerError = value;
        }

        /// <inheritdoc/>
        ApplicationDescription? IServerBootstrapHost.ServerDescription => ServerDescription;

        /// <inheritdoc/>
        List<Uri?> IServerBootstrapHost.GetBaseDiscoveryUrls()
        {
            return BaseAddresses.Select(address => address.DiscoveryUrl).ToList();
        }

        /// <inheritdoc/>
        IReadOnlyList<ITransportListener> IServerBootstrapHost.GetTransportListeners()
        {
            return TransportListeners.AsReadOnly();
        }

        /// <inheritdoc/>
        ServerState IServerBootstrapHost.StartupServerState => StartupServerState;

        /// <inheritdoc/>
        void IServerBootstrapHost.OnSessionChannelKeepAlive(ISession session, SessionEventReason reason)
        {
            SessionChannelKeepAliveEvent(session, reason);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.BindSessionEstablishment(ServerInternalData serverInternal)
        {
            BindSessionEstablishment(serverInternal);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.UnbindSessionEstablishment()
        {
            m_sessionEstablishment.Unbind();
        }

        /// <inheritdoc/>
        ValueTask<IMasterNodeManager> IServerBootstrapHost.CreateMasterNodeManagerAsync(
            IServerInternal server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken)
        {
            return CreateMasterNodeManagerAsync(server, configuration, cancellationToken);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.OnNodeManagerStarted(IServerInternal server)
        {
            OnNodeManagerStarted(server);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.OnNodeManagerStartedAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            return OnNodeManagerStartedAsync(server, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.PublishNamespaceMetadataAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            return PublishNamespaceMetadataAsync(server, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.SetServerStateAsync(ServerState state, CancellationToken cancellationToken)
        {
            return SetServerStateAsync(state, cancellationToken);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.OnServerStarted(IServerInternal server)
        {
            OnServerStarted(server);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.StopAsync(CancellationToken cancellationToken)
        {
            return StopAsync(cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.StopBaseAsync(CancellationToken cancellationToken)
        {
            return StopBaseAsync(cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.StopRequestQueueAsync(CancellationToken cancellationToken)
        {
            return StopRequestQueueAsync(cancellationToken);
        }

        /// <inheritdoc/>
        Task IServerBootstrapHost.OnConfigurationChangedAsync(
            ConfigurationWatcherEventArgs args,
            CancellationToken cancellationToken)
        {
            return OnConfigurationChangedAsync(args, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IServerBootstrapHost.OnUpdateConfigurationAsync(
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken)
        {
            return OnUpdateConfigurationAsync(configuration, cancellationToken);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.OnCertificateUpdate(CertificateUpdateEventArgs args)
        {
            OnCertificateUpdateAsync(this, args);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.DisposeBaseResources()
        {
            base.Dispose(true);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.ClearResourceIsolationProvider()
        {
            ResourceIsolationProvider = null;
        }

        /// <inheritdoc/>
        Task IServerBootstrapHost.EnterServerLockAsync(CancellationToken cancellationToken)
        {
            return m_semaphoreSlim.WaitAsync(cancellationToken);
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.ExitServerLock()
        {
            m_semaphoreSlim.Release();
        }

        /// <inheritdoc/>
        void IServerBootstrapHost.DisposeServerLock()
        {
            m_semaphoreSlim.Dispose();
        }
    }
}
