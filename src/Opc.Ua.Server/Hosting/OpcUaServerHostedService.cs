// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Opc.Ua.Bindings;
using Opc.Ua.Configuration;
using Opc.Ua.Identity;
using Opc.Ua.Redaction;
using Opc.Ua.Schema;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// <see cref="BackgroundService"/> that hosts an OPC UA
    /// <see cref="StandardServer"/> within a .NET Generic Host. Owns the
    /// <see cref="ApplicationInstance"/> lifetime, builds the configuration
    /// from <see cref="OpcUaServerOptions"/>, and attaches every
    /// <see cref="OpcUaServerNodeManagerRegistration"/> resolved from DI
    /// before starting the server.
    /// </summary>
    internal sealed class OpcUaServerHostedService : BackgroundService, IServerStartupHost
    {
        private readonly OpcUaServerOptions m_options;
        private readonly ITelemetryContext m_telemetry;
        private readonly IApplicationInstanceFactory m_applicationFactory;
        private readonly IOpcUaApplicationConfigurationProvider? m_configurationProvider;
        private readonly IEnumerable<OpcUaServerIdentityAuthenticatorRegistration> m_identityRegistrations;
        private readonly IEnumerable<OpcUaServerIdentityAugmenterRegistration> m_augmenterRegistrations;
        private readonly IEnumerable<KeyCredentialPushSubject> m_keyCredentialPushSubjects;
        private readonly IServiceProvider m_services;
        private readonly IOpcUaServerFactory m_serverFactory;
        private readonly HostedNodeManagerLifecycle m_nodeManagerLifecycle;
        private readonly TimeProvider m_timeProvider;
        private readonly ILogger<OpcUaServerHostedService> m_logger;
        private readonly ServerStartupOrchestrator m_orchestrator;
        private ICertificateManager? m_certificateManager;
        private StandardServer? m_server;
        private StandardNodePreload? m_standardNodes;
        private readonly Lock m_serverDisposalLock = new();
        private bool m_ownsApplication;

        /// <summary>
        /// Initializes the hosted server with its options, injected registrations, factories, and lifecycle services.
        /// </summary>
        public OpcUaServerHostedService(
            IOptions<OpcUaServerOptions> options,
            ITelemetryContext telemetry,
            IApplicationInstanceFactory applicationFactory,
            IEnumerable<IOpcUaApplicationConfigurationProvider> configurationProviders,
            IEnumerable<OpcUaServerIdentityAuthenticatorRegistration> identityRegistrations,
            IEnumerable<OpcUaServerIdentityAugmenterRegistration> augmenterRegistrations,
            IEnumerable<KeyCredentialPushSubject> keyCredentialPushSubjects,
            IServiceProvider services,
            IOpcUaServerFactory serverFactory,
            HostedNodeManagerLifecycle nodeManagerLifecycle,
            ILogger<OpcUaServerHostedService> logger,
            TimeProvider? timeProvider = null)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            m_options = options.Value ?? throw new ArgumentNullException(nameof(options));
            m_telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            m_applicationFactory = applicationFactory ?? throw new ArgumentNullException(nameof(applicationFactory));
            if (configurationProviders is null)
            {
                throw new ArgumentNullException(nameof(configurationProviders));
            }
            foreach (IOpcUaApplicationConfigurationProvider provider in configurationProviders)
            {
                m_configurationProvider = provider;
            }
            m_identityRegistrations = identityRegistrations ??
                throw new ArgumentNullException(nameof(identityRegistrations));
            m_augmenterRegistrations = augmenterRegistrations ??
                throw new ArgumentNullException(nameof(augmenterRegistrations));
            m_keyCredentialPushSubjects = keyCredentialPushSubjects ??
                throw new ArgumentNullException(nameof(keyCredentialPushSubjects));
            m_services = services ?? throw new ArgumentNullException(nameof(services));
            m_serverFactory = serverFactory ?? throw new ArgumentNullException(nameof(serverFactory));
            m_nodeManagerLifecycle = nodeManagerLifecycle ??
                throw new ArgumentNullException(nameof(nodeManagerLifecycle));
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_orchestrator = new ServerStartupOrchestrator(this);
        }

        /// <summary>
        /// Waits for server cleanup before the host disposes its injected services.
        /// </summary>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await base.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (ExecuteTask is { } execution)
                {
                    // Keep dependencies alive through cleanup; execution failures remain on ExecuteTask,
                    // matching BackgroundService.StopAsync rather than rethrowing them during shutdown.
                    await Task.WhenAny(execution).ConfigureAwait(false);
                }
            }
        }

        /// <inheritdoc />
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await m_orchestrator.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await m_orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    DisposeServer();
                }
            }
        }

        /// <summary>
        /// Applies the anonymous access default unless the server factory already set its own
        /// namespace default role permissions.
        /// </summary>
        internal static void ApplyAnonymousAccess(StandardServer server, OpcUaServerOptions options)
        {
            if (options.AnonymousAccess == AnonymousAccess.ReadOnly &&
                server.NamespaceDefaultRolePermissions.IsEmpty)
            {
                server.NamespaceDefaultRolePermissions = ServerDefaultRolePermissions.AnonymousReadOnly;
            }
        }

        /// <summary>
        /// The nodes of namespace 0 that are created in advance, until the server has started or failed.
        /// </summary>
        internal StandardNodePreload? StandardNodes => m_standardNodes;

        /// <inheritdoc/>
        bool IServerStartupHost.OwnsApplication => m_ownsApplication;

        /// <inheritdoc/>
        bool IServerStartupHost.ServeClientsDuringStartupTasks => m_options.ServeClientsDuringStartupTasks;

        /// <inheritdoc/>
        IApplicationInstance IServerStartupHost.CreateApplication()
        {
            if (HasSuppliedConfiguration)
            {
                bool hasConfigurationFile = !string.IsNullOrEmpty(m_options.ConfigurationFile);
                if (hasConfigurationFile && m_options.ConfigurationStream != null)
                {
                    throw new InvalidOperationException(
                        "Set only one of OpcUaServerOptions.ConfigurationFile " +
                        "and OpcUaServerOptions.ConfigurationStream.");
                }
                if (hasConfigurationFile &&
                    string.IsNullOrWhiteSpace(m_options.ConfigurationFile))
                {
                    throw new InvalidOperationException(
                        "OpcUaServerOptions.ConfigurationFile must not be a " +
                        "white-space path.");
                }
            }
            else if (m_configurationProvider != null)
            {
                return m_configurationProvider.Application;
            }

            m_ownsApplication = true;
            return m_applicationFactory.Create(m_telemetry);
        }

        /// <inheritdoc/>
        async ValueTask IServerStartupHost.ConfigureApplicationAsync(
            IApplicationInstance application,
            CancellationToken ct)
        {
            // A registered component creates its own server node manager and has no use for the nodes.
            IServiceProviderIsService? isService = m_services.GetService<IServiceProviderIsService>();
            m_standardNodes = StandardNodePreload.Start(
                m_telemetry,
                includeNodes: isService?.IsService(typeof(IMainNodeManagerFactory)) != true &&
                    isService?.IsService(typeof(IServerComponentFactory<IMainNodeManagerFactory>)) != true);
            ICertificateManager? certificateManager = m_services.GetService<ICertificateManager>();
            // The registration can be transient: check the manager that is configured here.
            m_certificateManager = certificateManager;
            if (HasSuppliedConfiguration)
            {
                // An explicitly supplied configuration document is the most
                // specific intent and therefore wins over a shared
                // application registered via ConfigureApplication(...).
                WarnForIgnoredOptions();
                await LoadSuppliedApplicationConfigurationAsync(
                    application,
                    certificateManager,
                    ct).ConfigureAwait(false);
            }
            else if (m_configurationProvider != null)
            {
                ApplyDependencyInjectedCertificateManager(application, certificateManager);
                await m_configurationProvider.GetAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await CreateApplicationConfigurationAsync(
                    application,
                    certificateManager,
                    ct).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        async ValueTask<bool> IServerStartupHost.CheckApplicationCertificatesAsync(
            IApplicationInstance application,
            ApplicationConfiguration configuration,
            CancellationToken ct)
        {
            ICertificateManager? certificateManager = m_certificateManager;
            return certificateManager is null or CertificateManager
                ? await ServerStartupOrchestrator
                    .CheckOwnCertificatesAsync(application, ct)
                    .ConfigureAwait(false)
                : await HasApplicationCertificateAsync(
                    certificateManager,
                    configuration,
                    ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates the server and applies the host configuration and injected features.
        /// </summary>
        ServerBase IServerStartupHost.CreateServer(
            IApplicationInstance application,
            ApplicationConfiguration configuration,
            CancellationToken ct)
        {
            m_server = m_serverFactory.CreateServer(m_telemetry, m_timeProvider);
            m_services.GetService<ServerApplicationCertificateActivator>()?.Attach(m_server);
            StandardServer server = m_server;
            m_nodeManagerLifecycle.Attach(
                server.NodeManagerLifecycle, () => ResumeServerDisposalAsync(server));
            // Every server type resolves its components from the container; a factory
            // that already did this leaves it unchanged.
            m_server.UseServices(m_services);
            m_server.StandardNodes = m_standardNodes;

            // The components and the registered settings (redundant server set,
            // GetEndpoints director, request parking, transport bindings, rate limiter
            // provider, chunk reassembly budget, session binding, resource isolation and
            // complex types) are resolved by the server from the container when it
            // starts (StandardServer.Services). Only the host options are applied here.
            if (m_options.ConfigureRateLimits != null &&
                m_server.Services.GetService(typeof(IServerRateLimiterProvider)) is null)
            {
                // Only used when no IServerRateLimiterProvider is registered, on the
                // server or in the container.
                var rateLimitOptions = new ServerRateLimitOptions();
                m_options.ConfigureRateLimits(rateLimitOptions);
                m_server.RateLimitOptions = rateLimitOptions;
            }
            // A registered ServerResourceIsolationOptions wins over the host option.
            m_server.ResourceIsolationOptions = m_options.ResourceIsolation;
            ApplyAnonymousAccess(m_server, m_options);

            foreach (OpcUaServerNodeManagerRegistration reg in
                m_services.GetServices<OpcUaServerNodeManagerRegistration>())
            {
                ct.ThrowIfCancellationRequested();
                foreach (IAsyncNodeManagerFactory factory in reg.ResolveAsyncFactories(m_services, configuration))
                {
                    m_server.AddNodeManager(factory ??
                        throw new InvalidOperationException(
                            "The node-manager factories callback returned a null factory."));
                }
            }

            RegisterIdentityAuthenticators(m_server, configuration);
            RegisterIdentityAugmenters(m_server);
            return m_server;
        }

        /// <summary>
        /// Binds the KeyCredential push subjects, then runs the startup tasks (e.g.
        /// distributed address-space wiring) now that the server is fully initialized and
        /// CurrentInstance is available. Features register these without subclassing the
        /// server.
        /// </summary>
        async ValueTask IServerStartupHost.OnServerStartedAsync(CancellationToken ct)
        {
            StandardServer server = m_server!;
            ReleaseStandardNodes();
            await BindKeyCredentialPushAsync(server.CurrentInstance, m_keyCredentialPushSubjects, ct)
                .ConfigureAwait(false);
            await ServerStartupTaskRunner
                .RunAsync(
                    m_services.GetServices<IServerStartupTask>(),
                    server,
                    m_logger.ServerStartupTaskStartupTaskFailedAfterServer,
                    ct)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        void IServerStartupHost.LogListening(string endpointUrl)
        {
            m_logger.OPCUAServerListeningAtEndpoint(endpointUrl);
        }

        /// <inheritdoc/>
        void IServerStartupHost.LogStopping()
        {
            m_logger.StoppingOPCUAServer();
        }

        /// <inheritdoc/>
        void IServerStartupHost.LogStopFailed(Exception exception)
        {
            m_logger.ErrorWhileStoppingOPCUAServer(exception);
        }

        private async Task CreateApplicationConfigurationAsync(
            IApplicationInstance application,
            ICertificateManager? certificateManager,
            CancellationToken ct)
        {
            var identity = new HostedApplicationIdentity(
                m_options.ApplicationName,
                "OpcUaServer",
                m_options.PkiRoot,
                m_options.SubjectName,
                m_logger);

            application.ApplicationName = identity.ApplicationName;
            application.ApplicationType = ApplicationType.Server;

            IApplicationConfigurationBuilderSecurity securityBuilder =
                OpcUaServerApplicationConfigurationFeature.Configure(
                    application.Build(m_options.ApplicationUri, m_options.ProductUri),
                    m_options);
            ApplyDependencyInjectedCertificateManager(application, certificateManager);
            IApplicationConfigurationBuilderSecurityOptions securityOptions = securityBuilder
                .AddSecurityConfiguration(identity.CreateCertificates(), identity.PkiRoot)
                .SetAutoAcceptUntrustedCertificates(m_options.AutoAcceptUntrustedCertificates)
                .SetRejectSHA1SignedCertificates(m_options.RejectSHA1Certificates);
            if (m_options.MinCertificateKeySize > 0)
            {
                securityOptions = securityOptions.SetMinimumCertificateKeySize(
                    m_options.MinCertificateKeySize);
            }

            await securityOptions.CreateAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether an existing configuration XML document was supplied via
        /// <see cref="OpcUaServerOptions.ConfigurationFile"/> or
        /// <see cref="OpcUaServerOptions.ConfigurationStream"/>.
        /// </summary>
        private bool HasSuppliedConfiguration =>
            !string.IsNullOrEmpty(m_options.ConfigurationFile) ||
            m_options.ConfigurationStream != null;

        /// <summary>
        /// Loads the application configuration from the XML configuration
        /// document supplied via <see cref="OpcUaServerOptions.ConfigurationFile"/>
        /// or <see cref="OpcUaServerOptions.ConfigurationStream"/> so every
        /// setting from the document is applied as-is, then applies the
        /// optional <see cref="OpcUaServerOptions.ConfigureLoadedConfiguration"/>
        /// override callback. A supplied stream is read once and disposed.
        /// </summary>
        private async Task LoadSuppliedApplicationConfigurationAsync(
            IApplicationInstance application,
            ICertificateManager? certificateManager,
            CancellationToken ct)
        {
            application.ApplicationType = ApplicationType.Server;
            application.CertificatePasswordProvider =
                m_services.GetService<ICertificatePasswordProvider>();

            ApplicationConfiguration configuration;
            if (m_options.ConfigurationStream is { } configurationStream)
            {
                m_logger.LoadingOPCUAServerConfigurationFromStream();
                using (configurationStream)
                {
                    configuration = await application
                        .LoadApplicationConfigurationAsync(configurationStream, silent: false, ct)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                string configurationFile = m_options.ConfigurationFile!;
                m_logger.LoadingOPCUAServerConfigurationFromFile(configurationFile);
                configuration = await application
                    .LoadApplicationConfigurationAsync(configurationFile, silent: false, ct)
                    .ConfigureAwait(false);
            }

            application.ApplicationName = configuration.ApplicationName;
            m_options.ConfigureLoadedConfiguration?.Invoke(configuration);
            ApplyDependencyInjectedCertificateManager(application, certificateManager);
        }

        /// <summary>
        /// Names the options that have no effect because the supplied
        /// configuration document is authoritative.
        /// </summary>
        private void WarnForIgnoredOptions()
        {
            List<string> ignored = IgnoredServerOptions.Find(m_options);
            if (ignored.Count > 0)
            {
                m_logger.OptionsIgnoredForSuppliedConfiguration(string.Join(", ", ignored));
            }
        }

        /// <summary>
        /// The endpoint URLs to report as listening: the configured
        /// <see cref="OpcUaServerOptions.EndpointUrls"/> when they were applied,
        /// otherwise the base addresses of the effective configuration
        /// (e.g. when it was loaded from a configuration file).
        /// </summary>
        IEnumerable<string> IServerStartupHost.GetListenEndpointUrls(ApplicationConfiguration configuration)
        {
            if (m_options.EndpointUrls.Count > 0 && !HasSuppliedConfiguration)
            {
                string[] urls = new string[m_options.EndpointUrls.Count];
                m_options.EndpointUrls.CopyTo(urls, 0);
                return urls;
            }

            if (configuration.ServerConfiguration is { } serverConfiguration)
            {
                string[] urls = new string[serverConfiguration.BaseAddresses.Count];
                for (int i = 0; i < urls.Length; i++)
                {
                    urls[i] = serverConfiguration.BaseAddresses[i];
                }
                return urls;
            }

            return [];
        }

        /// <summary>
        /// Binds the registered KeyCredential push subjects to the push configuration of
        /// <paramref name="server"/>. Without subjects it does nothing, so a server that hosts
        /// no push configuration starts.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// A subject is registered, but the server hosts no push configuration.
        /// </exception>
        internal static async Task BindKeyCredentialPushAsync(
            IServerInternal server,
            IEnumerable<KeyCredentialPushSubject> subjects,
            CancellationToken ct)
        {
            IServerConfigurationService? serverConfiguration = null;
            foreach (KeyCredentialPushSubject subject in subjects)
            {
                // only a registered subject needs the push configuration; a server without it
                // and without subjects starts as before.
                serverConfiguration ??= server.ServerConfiguration ??
                    throw new InvalidOperationException(
                        "A KeyCredential push subject is registered, but the server hosts no push configuration.");
                await serverConfiguration
                    .BindKeyCredentialPushAsync(subject, ct)
                    .ConfigureAwait(false);
            }
        }

        private void RegisterIdentityAuthenticators(
            StandardServer server,
            ApplicationConfiguration configuration)
        {
            List<IUserTokenAuthenticator> authenticators = CreateIdentityAuthenticators(
                m_identityRegistrations,
                m_services,
                configuration.CertificateManager);
            ServerConfiguration? serverConfiguration = configuration.ServerConfiguration;
            if (authenticators.Exists(a => a is AnonymousRejectingAuthenticator) &&
                m_options.UserTokenPolicies.Count == 0 &&
                !HasSuppliedConfiguration &&
                serverConfiguration != null)
            {
                // The Anonymous policy is only the implicit default: an endpoint lists the
                // user identity tokens the Server accepts (Part 4 7.14, 7.41), so advertise
                // the token types of the registered authenticators instead.
                serverConfiguration.UserTokenPolicies = ReplaceDefaultAnonymousUserTokenPolicy(
                    serverConfiguration.UserTokenPolicies,
                    authenticators);
                if (serverConfiguration.UserTokenPolicies.IsEmpty)
                {
                    // no authenticator accepts a token: the server falls back to the
                    // Anonymous policy, which is always rejected.
                    m_logger.UserTokenPolicyTokenTypeIsConfiguredWithout(UserTokenType.Anonymous);
                }
            }
            else if (authenticators.Exists(a => a is AnonymousRejectingAuthenticator))
            {
                foreach (UserTokenType tokenType in
                    GetAdvertisedUserTokenTypes(configuration))
                {
                    if (tokenType == UserTokenType.Anonymous)
                    {
                        // advertised but always rejected: clients will fail to connect.
                        m_logger.UserTokenPolicyTokenTypeIsConfiguredWithout(tokenType);
                        break;
                    }
                }
            }

            WarnForUnmatchedUserTokenPolicies(authenticators, configuration);

            foreach (IUserTokenAuthenticator authenticator in authenticators)
            {
                // JWT issuer registrations expand to one authenticator per issuer because JwtAuthenticator
                // validates one fixed IssuerUri through its resolver.
                server.RegisterIdentityAuthenticator(authenticator);
            }
        }

        /// <summary>
        /// Materializes the registered identity authenticators. Anonymous tokens are
        /// rejected explicitly only when the default authenticator options disabled
        /// anonymous access; otherwise an unhandled anonymous token falls through to
        /// the session manager, which accepts it whenever the endpoint advertises it.
        /// Custom authenticators alone do not disable anonymous access.
        /// </summary>
        internal static List<IUserTokenAuthenticator> CreateIdentityAuthenticators(
            IEnumerable<OpcUaServerIdentityAuthenticatorRegistration> registrations,
            IServiceProvider services,
            ICertificateValidatorEx? certificateValidator)
        {
            var authenticators = new List<IUserTokenAuthenticator>();
            bool configuresDefaultAuthenticators = false;
            foreach (OpcUaServerIdentityAuthenticatorRegistration registration in registrations)
            {
                configuresDefaultAuthenticators |= registration.ConfiguresDefaultAuthenticators;
                authenticators.AddRange(registration.CreateAuthenticators(
                    services,
                    certificateValidator));
            }

            if (configuresDefaultAuthenticators &&
                !authenticators.Exists(a => a.TokenType == UserTokenType.Anonymous))
            {
                authenticators.Add(new AnonymousRejectingAuthenticator());
            }
            else if (authenticators.Count == 0)
            {
                // no identity configuration at all: keep the anonymous default.
                authenticators.Add(new AnonymousAuthenticator());
            }

            return authenticators;
        }

        /// <summary>
        /// Removes the Anonymous policies and adds one policy for each non-anonymous token
        /// type the authenticators accept that is not advertised yet.
        /// </summary>
        internal static ArrayOf<UserTokenPolicy> ReplaceDefaultAnonymousUserTokenPolicy(
            ArrayOf<UserTokenPolicy> policies,
            IReadOnlyList<IUserTokenAuthenticator> authenticators)
        {
            var result = new List<UserTokenPolicy>();
            for (int i = 0; i < policies.Count; i++)
            {
                if (policies[i].TokenType != UserTokenType.Anonymous)
                {
                    result.Add(policies[i]);
                }
            }

            foreach (IUserTokenAuthenticator authenticator in authenticators)
            {
                if (authenticator.TokenType == UserTokenType.Anonymous ||
                    result.Exists(p =>
                        p.TokenType == authenticator.TokenType &&
                        (authenticator.TokenType != UserTokenType.IssuedToken ||
                            p.IssuedTokenType == authenticator.IssuedTokenProfileUri)))
                {
                    continue;
                }

                var policy = new UserTokenPolicy(authenticator.TokenType);
                if (authenticator.TokenType == UserTokenType.IssuedToken)
                {
                    policy.IssuedTokenType = authenticator.IssuedTokenProfileUri;
                }
                result.Add(policy);
            }

            return new ArrayOf<UserTokenPolicy>(result.ToArray());
        }

        private void RegisterIdentityAugmenters(StandardServer server)
        {
            foreach (OpcUaServerIdentityAugmenterRegistration registration in m_augmenterRegistrations)
            {
                server.RegisterIdentityAugmenter(
                    registration.CreateAugmenter(m_services));
            }
        }

        private static void ApplyDependencyInjectedCertificateManager(
            IApplicationInstance application,
            ICertificateManager? certificateManager)
        {
            if (certificateManager != null)
            {
                application.ApplicationConfiguration?.SetBorrowedCertificateManager(certificateManager);
            }
        }

        private static async Task<bool> HasApplicationCertificateAsync(
            ICertificateManager certificateManager,
            ApplicationConfiguration configuration,
            CancellationToken ct)
        {
            await certificateManager.UpdateAsync(
                configuration.SecurityConfiguration,
                configuration.ApplicationUri,
                ct).ConfigureAwait(false);
            using CertificateEntryCollection certificates =
                certificateManager.SnapshotApplicationCertificates();
            return certificates.Count > 0;
        }

        private void WarnForUnmatchedUserTokenPolicies(
            IReadOnlyList<IUserTokenAuthenticator> authenticators,
            ApplicationConfiguration configuration)
        {
            foreach (UserTokenType tokenType in GetAdvertisedUserTokenTypes(configuration))
            {
                if (tokenType == UserTokenType.Anonymous)
                {
                    continue;
                }

                if (!HasMatchingAuthenticator(tokenType, authenticators))
                {
                    m_logger.UserTokenPolicyTokenTypeIsConfiguredWithout(tokenType);
                }
            }
        }

        /// <summary>
        /// The user token types the server advertises: the option-configured
        /// policies when present, the policies of the loaded configuration
        /// document on the <see cref="OpcUaServerOptions.ConfigurationFile"/> /
        /// <see cref="OpcUaServerOptions.ConfigurationStream"/> path, and the
        /// anonymous fallback otherwise.
        /// </summary>
        private IEnumerable<UserTokenType> GetAdvertisedUserTokenTypes(
            ApplicationConfiguration configuration)
        {
            if (m_options.UserTokenPolicies.Count > 0 && !HasSuppliedConfiguration)
            {
                foreach (OpcUaUserTokenPolicy policy in m_options.UserTokenPolicies)
                {
                    yield return policy.TokenType;
                }
                yield break;
            }

            if (HasSuppliedConfiguration &&
                configuration.ServerConfiguration != null)
            {
                ArrayOf<UserTokenPolicy> policies =
                    configuration.ServerConfiguration.UserTokenPolicies;
                for (int i = 0; i < policies.Count; i++)
                {
                    yield return policies[i].TokenType;
                }
                yield break;
            }

            yield return UserTokenType.Anonymous;
        }

        private static bool HasMatchingAuthenticator(
            UserTokenType tokenType,
            IReadOnlyList<IUserTokenAuthenticator> authenticators)
        {
            foreach (IUserTokenAuthenticator authenticator in authenticators)
            {
                if (tokenType == UserTokenType.UserName && authenticator is UserNamePasswordAuthenticator)
                {
                    return true;
                }
                if (tokenType == UserTokenType.Certificate && authenticator is X509Authenticator)
                {
                    return true;
                }
                if (tokenType == UserTokenType.IssuedToken && authenticator is JwtAuthenticator)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Rejects anonymous identity tokens when the identity configuration
        /// does not enable anonymous access.
        /// </summary>
        internal sealed class AnonymousRejectingAuthenticator : IUserTokenAuthenticator
        {
            /// <inheritdoc/>
            public UserTokenType TokenType => UserTokenType.Anonymous;

            /// <inheritdoc/>
            public string? IssuedTokenProfileUri => null;

            /// <inheritdoc/>
            public ValueTask<AuthenticationResult> AuthenticateAsync(
                AuthenticationContext context,
                CancellationToken ct = default)
            {
                return new ValueTask<AuthenticationResult>(
                    AuthenticationResult.Reject(new ServiceResult(
                        StatusCodes.BadIdentityTokenRejected,
                        new LocalizedText(
                            "Anonymous access is disabled by the server identity configuration."))));
            }
        }

        /// <summary>
        /// Disposes the server before detaching its lifecycle and disposing the background service.
        /// </summary>
        public override void Dispose()
        {
            try
            {
                DisposeServer();
            }
            finally
            {
                base.Dispose();
            }
        }

        /// <summary>
        /// Detaches the server lifecycle, disposes the server and releases the reference.
        /// </summary>
        /// <remarks>
        /// The hosted lifecycle is detached even when disposal fails, because the server no
        /// longer runs. The hosted-service disposal and the cancelled execution can both reach
        /// this method, so disposal is serialized. A failed server disposal keeps its remaining
        /// resources, so the server stays referenced until a later disposal succeeds.
        /// </remarks>
        private void DisposeServer()
        {
            lock (m_serverDisposalLock)
            {
                // A start that failed or was cancelled can leave the nodes behind.
                ReleaseStandardNodes();
                if (m_server is null)
                {
                    return;
                }

                INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
                bool disposed = false;
                try
                {
                    m_server.Dispose();
                    m_server = null;
                    disposed = true;
                }
                finally
                {
                    m_nodeManagerLifecycle.Detach(lifecycle, disposed);
                }
            }
        }

        /// <summary>
        /// Releases the namespace 0 nodes that the server did not take.
        /// </summary>
        private void ReleaseStandardNodes()
        {
            if (m_server is { } server)
            {
                server.StandardNodes = null;
            }
            m_standardNodes?.Discard();
            m_standardNodes = null;
        }

        /// <summary>
        /// Resumes a detached server's ordered disposal after a verified cleanup confirmation.
        /// </summary>
        /// <param name="server">The exact server retained by the host.</param>
        /// <returns>A task that completes after server disposal finishes.</returns>
        private async ValueTask ResumeServerDisposalAsync(StandardServer server)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            lock (m_serverDisposalLock)
            {
                if (ReferenceEquals(m_server, server))
                {
                    m_server = null;
                }
            }
            m_nodeManagerLifecycle.Detach(server.NodeManagerLifecycle, disposed: true);
        }
    }

    /// <summary>
    /// Source-generated log messages for OpcUaServerHostedService.
    /// </summary>
    internal static partial class OpcUaServerHostedServiceLog
    {
        /// <summary>
        /// Logs a startup task failure after the OPC UA server has started.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 0, Level = LogLevel.Error,
            Message = "Server startup task {StartupTask} failed after server start.")]
        public static partial void ServerStartupTaskStartupTaskFailedAfterServer(
            this ILogger logger,
            Exception ex,
            string? startupTask);

        /// <summary>
        /// Logs an endpoint on which the OPC UA server is listening.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 1, Level = LogLevel.Information,
            Message = "OPC UA server listening at {Endpoint}.")]
        public static partial void OPCUAServerListeningAtEndpoint(
            this ILogger logger,
            [NetworkAddress] string endpoint);

        /// <summary>
        /// Logs a configured user token policy that lacks a matching identity authenticator.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 2, Level = LogLevel.Warning,
            Message = "User token policy {TokenType} is configured without a matching identity authenticator.")]
        public static partial void UserTokenPolicyTokenTypeIsConfiguredWithout(
            this ILogger logger,
            UserTokenType tokenType);

        /// <summary>
        /// Logs the start of hosted OPC UA server shutdown.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 3, Level = LogLevel.Information,
            Message = "Stopping OPC UA server...")]
        public static partial void StoppingOPCUAServer(this ILogger logger);

        /// <summary>
        /// Logs an exception while stopping the hosted OPC UA server.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 4, Level = LogLevel.Warning,
            Message = "Error while stopping OPC UA server.")]
        public static partial void ErrorWhileStoppingOPCUAServer(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs the file used to load the OPC UA server configuration.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 5, Level = LogLevel.Information,
            Message = "Loading OPC UA server configuration from file {ConfigurationFile}.")]
        public static partial void LoadingOPCUAServerConfigurationFromFile(
            this ILogger logger,
            [FilePath] string configurationFile);

        /// <summary>
        /// Logs loading of the OPC UA server configuration from a stream.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 6, Level = LogLevel.Information,
            Message = "Loading OPC UA server configuration from a stream.")]
        public static partial void LoadingOPCUAServerConfigurationFromStream(this ILogger logger);

        /// <summary>
        /// Logs the options that a supplied configuration document makes ineffective.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.OpcUaServerHostedService + 7, Level = LogLevel.Warning,
            Message = "The OPC UA server configuration is loaded from a file or stream, so these " +
                "OpcUaServerOptions are ignored: {IgnoredOptions}. Set them in the configuration " +
                "document or through ConfigureLoadedConfiguration.")]
        public static partial void OptionsIgnoredForSuppliedConfiguration(
            this ILogger logger,
            string ignoredOptions);
    }
}
