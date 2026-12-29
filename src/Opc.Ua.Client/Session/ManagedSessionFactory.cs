// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client
{
    /// <summary>
    /// The default session factory that creates <see cref="ManagedSession"/>
    /// instances which automatically handle reconnection and failover.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each <c>CreateAsync</c> overload creates a raw
    /// <see cref="Session"/> via an inner <see cref="DefaultSessionFactory"/>
    /// and wraps it in a <see cref="ManagedSession"/>.
    /// </para>
    /// <para>
    /// Use <see cref="DefaultSessionFactory"/> directly if you need raw
    /// <see cref="Session"/> instances without automatic reconnection.
    /// </para>
    /// </remarks>
    public class ManagedSessionFactory : ISessionFactory
    {
        /// <summary>
        /// Creates a new instance of the <see cref="ManagedSessionFactory"/>.
        /// </summary>
        /// <param name="telemetry">The telemetry context to use.</param>
        public ManagedSessionFactory(ITelemetryContext telemetry)
        {
            Telemetry = telemetry;
            m_innerFactory = new DefaultSessionFactory(telemetry);
        }

        /// <inheritdoc/>
        public ITelemetryContext Telemetry { get; init; }

        /// <summary>
        /// Gets the optional type discovery and delivery policy for managed and direct creation.
        /// </summary>
        public ClientComplexTypeOptions? ComplexTypes
        {
            get => m_innerFactory.ComplexTypes;
            init => m_innerFactory = new DefaultSessionFactory(Telemetry)
            {
                ComplexTypes = value,
                ReturnDiagnostics = m_innerFactory.ReturnDiagnostics
            };
        }

        /// <inheritdoc/>
        public ISubscriptionEngineFactory? SubscriptionEngineFactory
            => m_innerFactory.SubscriptionEngineFactory;

        /// <inheritdoc/>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="engineFactory"/> is <see langword="null"/>.
        /// </exception>
        public virtual ISessionFactory WithSubscriptionEngine(
            ISubscriptionEngineFactory engineFactory,
            TimeProvider? timeProvider = null)
        {
            // A shallow copy keeps the runtime type and its overrides; only
            // the inner factory is swapped, so this instance is untouched.
            var copy = (ManagedSessionFactory)MemberwiseClone();
            copy.m_innerFactory = (DefaultSessionFactory)m_innerFactory
                .WithSubscriptionEngine(engineFactory, timeProvider);
            return copy;
        }

        /// <inheritdoc/>
        public DiagnosticsMasks ReturnDiagnostics
        {
            get => m_innerFactory.ReturnDiagnostics;
            set => m_innerFactory.ReturnDiagnostics = value;
        }

        /// <inheritdoc/>
        public virtual async Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return await CreateManagedSessionAsync(
                configuration,
                endpoint,
                identity,
                sessionName,
                sessionTimeout,
                preferredLocales,
                checkDomain: false,
                updateBeforeConnect,
                connection: null,
                reverseConnectManager: null,
                ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public virtual async Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return await CreateManagedSessionAsync(
                configuration,
                endpoint,
                identity,
                sessionName,
                sessionTimeout,
                preferredLocales,
                checkDomain,
                updateBeforeConnect,
                connection: null,
                reverseConnectManager: null,
                ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public virtual async Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return await CreateManagedSessionAsync(
                configuration,
                endpoint,
                identity,
                sessionName,
                sessionTimeout,
                preferredLocales,
                checkDomain,
                updateBeforeConnect,
                connection,
                reverseConnectManager: null,
                ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public virtual async Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ReverseConnectManager reverseConnectManager,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? userIdentity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return await CreateManagedSessionAsync(
                configuration,
                endpoint,
                userIdentity,
                sessionName,
                sessionTimeout,
                preferredLocales,
                checkDomain,
                updateBeforeConnect,
                connection: null,
                reverseConnectManager,
                ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public virtual Task<ITransportChannel> CreateChannelAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection? connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            CancellationToken ct = default)
        {
            return m_innerFactory.CreateChannelAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect,
                checkDomain,
                ct);
        }

        /// <inheritdoc/>
        public virtual Task<ISession> RecreateAsync(
            ISession sessionTemplate,
            CancellationToken ct = default)
        {
            return m_innerFactory.RecreateAsync(sessionTemplate, ct);
        }

        /// <inheritdoc/>
        public virtual Task<ISession> RecreateAsync(
            ISession sessionTemplate,
            ITransportWaitingConnection connection,
            CancellationToken ct = default)
        {
            return m_innerFactory.RecreateAsync(sessionTemplate, connection, ct);
        }

        /// <inheritdoc/>
        public virtual Task<ISession> RecreateAsync(
            ISession sessionTemplate,
            ITransportChannel transportChannel,
            CancellationToken ct = default)
        {
            return m_innerFactory.RecreateAsync(sessionTemplate, transportChannel, ct);
        }

        /// <inheritdoc/>
        public virtual ISession Create(
            ITransportChannel channel,
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            Certificate? clientCertificate = null,
            CertificateCollection? clientCertificateChain = null,
            ArrayOf<EndpointDescription> availableEndpoints = default,
            ArrayOf<string> discoveryProfileUris = default)
        {
            return m_innerFactory.Create(
                channel,
                configuration,
                endpoint,
                clientCertificate,
                clientCertificateChain,
                availableEndpoints,
                discoveryProfileUris);
        }

        private Task<ManagedSession> CreateManagedSessionAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            IUserIdentity? identity,
            string sessionName,
            uint sessionTimeout,
            ArrayOf<string> preferredLocales,
            bool checkDomain,
            bool updateBeforeConnect,
            ITransportWaitingConnection? connection,
            ReverseConnectManager? reverseConnectManager,
            CancellationToken ct)
        {
            return ManagedSession.CreateAsync(
                configuration,
                endpoint,
                m_innerFactory,
                identity,
                telemetry: Telemetry,
                sessionName: sessionName,
                sessionTimeout: sessionTimeout,
                preferredLocales: preferredLocales,
                checkDomain: checkDomain,
                reverseConnectManager: reverseConnectManager,
                connection: connection,
                updateBeforeConnect: updateBeforeConnect,
                ct: ct);
        }

        private DefaultSessionFactory m_innerFactory;
    }
}
