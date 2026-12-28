// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.Database;
using Opc.Ua.Gds.Server.Database.Linq;
using Opc.Ua.Gds.Server.Hosting;
using Opc.Ua.Gds.Server.Identity;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Server.UserDatabase;
using ServerAccessTokenProvider = Opc.Ua.Gds.Server.IAccessTokenProvider;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// <see cref="IOpcUaBuilder"/> extensions provided by
    /// <c>Opc.Ua.Gds.Server</c>: register an OPC UA Global
    /// Discovery Server hosted as an <see cref="IHostedService"/> so
    /// the .NET Generic Host owns its lifetime, logging pipeline and
    /// Ctrl+C / SIGTERM handling.
    /// </summary>
    public static class OpcUaGdsServerBuilderExtensions
    {
        /// <summary>
        /// Default <see cref="IConfiguration"/> section name used by the
        /// <see cref="AddGdsServer(IOpcUaBuilder, IConfiguration)"/>
        /// overload.
        /// </summary>
        public const string DefaultConfigurationSection = "OpcUa:Gds:Server";

        /// <summary>
        /// Registers an OPC UA Global Discovery Server hosted as an
        /// <see cref="IHostedService"/> and returns an
        /// <see cref="IGdsServerBuilder"/> for chaining the pluggable
        /// service registrations (applications database, certificate
        /// stores, user database, optional token / key-credential /
        /// managed application stores).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The hosted service builds an <see cref="ApplicationConfiguration"/>
        /// from the supplied <see cref="GdsServerOptions"/>, attaches a
        /// <see cref="GlobalDiscoveryServerConfiguration"/> extension,
        /// ensures the application instance certificate is present, then
        /// starts a <see cref="GlobalDiscoverySampleServer"/> subclass
        /// that wires the resolved services into the
        /// <see cref="ApplicationsNodeManager"/>.
        /// </para>
        /// <para>
        /// Calling this method twice on the same
        /// <see cref="IServiceCollection"/> throws
        /// <see cref="InvalidOperationException"/>: at most one GDS
        /// server may be registered per service collection. A GDS
        /// server can coexist with a regular server registered via
        /// <c>.AddServer(...)</c>.
        /// </para>
        /// </remarks>
        /// <param name="builder">The OPC UA builder.</param>
        /// <param name="configure">Required callback used to populate
        /// <see cref="GdsServerOptions"/>.</param>
        /// <returns>An <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/>
        /// or <paramref name="configure"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">A GDS server is
        /// already registered.</exception>
        public static IGdsServerBuilder AddGdsServer(
            this IOpcUaBuilder builder,
            Action<GdsServerOptions> configure)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            EnsureFirstRegistration(builder.Services);

            builder.Services.AddOptions<GdsServerOptions>().Configure(configure);
            RegisterCommonServices(builder.Services);

            return new GdsServerBuilder(builder.Services);
        }

        /// <summary>
        /// Registers a GDS server with built-in in-memory stores and default identity authenticators.
        /// </summary>
        public static IGdsServerBuilder AddInMemoryGdsServer(
            this IOpcUaBuilder builder,
            Action<GdsServerOptions> configure)
        {
            return builder.AddGdsServer(configure)
                .AddInMemoryStores()
                .AddDefaultIdentityAuthenticators(_ => { });
        }

        /// <summary>
        /// Registers an OPC UA Global Discovery Server hosted as an
        /// <see cref="IHostedService"/> with options bound from the
        /// supplied <paramref name="configuration"/> section
        /// <see cref="DefaultConfigurationSection"/>
        /// (<c>OpcUa:Gds:Server</c>).
        /// </summary>
        /// <remarks>
        /// AOT-safe: bound by the .NET 8+ configuration binding source
        /// generator (<c>EnableConfigurationBindingGenerator</c>).
        /// </remarks>
        /// <param name="builder">The OPC UA builder.</param>
        /// <param name="configuration">Configuration root containing
        /// the <c>OpcUa:Gds:Server</c> section.</param>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/>
        /// or <paramref name="configuration"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">A GDS server is
        /// already registered.</exception>
        public static IGdsServerBuilder AddGdsServer(
            this IOpcUaBuilder builder,
            IConfiguration configuration)
        {
            if (configuration is null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            return builder.AddGdsServer(configuration.GetSection(DefaultConfigurationSection));
        }

        /// <summary>
        /// Registers an OPC UA Global Discovery Server hosted as an
        /// <see cref="IHostedService"/> with options bound from the
        /// supplied <paramref name="section"/>.
        /// </summary>
        /// <remarks>
        /// AOT-safe: bound by the .NET 8+ configuration binding source
        /// generator (<c>EnableConfigurationBindingGenerator</c>).
        /// </remarks>
        /// <param name="builder">The OPC UA builder.</param>
        /// <param name="section">Configuration section to bind.</param>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/>
        /// or <paramref name="section"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">A GDS server is
        /// already registered.</exception>
        public static IGdsServerBuilder AddGdsServer(
            this IOpcUaBuilder builder,
            IConfigurationSection section)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (section is null)
            {
                throw new ArgumentNullException(nameof(section));
            }

            EnsureFirstRegistration(builder.Services);

            builder.Services.AddOptions<GdsServerOptions>().Bind(section);
            RegisterCommonServices(builder.Services);

            return new GdsServerBuilder(builder.Services);
        }

        /// <summary>
        /// Registers a GDS server-side identity authenticator and adds it to
        /// the server registry on startup.
        /// </summary>
        /// <typeparam name="TAuth">The authenticator type.</typeparam>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// is <c>null</c>.</exception>
        public static IGdsServerBuilder AddIdentityAuthenticator<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuth>(
                this IGdsServerBuilder gdsBuilder)
            where TAuth : class, IUserTokenAuthenticator
        {
            ToServerBuilder(gdsBuilder).AddIdentityAuthenticator<TAuth>(
);
            return gdsBuilder;
        }

        /// <summary>
        /// Registers a GDS server-side identity augmenter and adds it to the
        /// server registry on startup.
        /// </summary>
        /// <typeparam name="TAugmenter">The augmenter type.</typeparam>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// is <c>null</c>.</exception>
        public static IGdsServerBuilder AddIdentityAugmenter<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAugmenter>(
                this IGdsServerBuilder gdsBuilder)
            where TAugmenter : class, IIdentityAugmenter
        {
            ToServerBuilder(gdsBuilder).AddIdentityAugmenter<TAugmenter>(
);
            return gdsBuilder;
        }

        /// <summary>
        /// Registers a GDS server-side identity augmenter factory and adds it
        /// to the server registry on startup.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="factory">Factory that materialises the augmenter.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="factory"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddIdentityAugmenter(
            this IGdsServerBuilder gdsBuilder,
            Func<IServiceProvider, IIdentityAugmenter> factory)
        {
            IOpcUaServerBuilder serverBuilder = ToServerBuilder(gdsBuilder);
            if (factory is null)
            {
                throw new ArgumentNullException(nameof(factory));
            }

            serverBuilder.AddIdentityAugmenter(factory);
            return gdsBuilder;
        }

        /// <summary>
        /// Registers the default GDS ApplicationSelfAdmin identity augmenter.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// is <c>null</c>.</exception>
        public static IGdsServerBuilder AddGdsApplicationSelfAdminProvider(
            this IGdsServerBuilder gdsBuilder)
        {
            IOpcUaServerBuilder serverBuilder = ToServerBuilder(gdsBuilder);
            SuppressBuiltInGdsApplicationSelfAdminProvider(gdsBuilder.Services);
            serverBuilder.AddIdentityAugmenter(
                sp => new GdsApplicationSelfAdminProvider(
                    sp.GetRequiredService<IApplicationsDatabase>(),
                    sp.GetRequiredService<ILogger<GdsApplicationSelfAdminProvider>>()));
            return gdsBuilder;
        }

        /// <summary>
        /// Registers the built-in GDS identity authenticators that can be
        /// resolved from DI and server state.
        /// </summary>
        /// <remarks>
        /// UserName and X.509 tokens are handled by the GDS's own
        /// authenticators and not by the generic ones. The UserName
        /// authenticator grants the roles the <see cref="IUserDatabase"/>
        /// assigns (DiscoveryAdmin, CertificateAuthorityAdmin, ...;
        /// OPC 10000-12 §6.2, §7.2); the X.509 authenticator validates the
        /// certificate against the configured user trust list and grants
        /// AuthenticatedUser. Authenticators added with
        /// <see cref="AddIdentityAuthenticator{TAuth}(IGdsServerBuilder)"/>
        /// still replace them.
        /// </remarks>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="configure">Callback used to populate
        /// <see cref="GdsDefaultIdentityAuthenticatorOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="configure"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddDefaultIdentityAuthenticators(
            this IGdsServerBuilder gdsBuilder,
            Action<GdsDefaultIdentityAuthenticatorOptions> configure)
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            var options = new GdsDefaultIdentityAuthenticatorOptions();
            configure(options);
            return RegisterDefaultIdentityAuthenticators(gdsBuilder, options);
        }

        /// <summary>
        /// Imports the Servers registered with LocalDiscoveryServers (LDS or
        /// LDS-ME) into the hosted GDS. Resolve
        /// <see cref="ILdsRegistrationImporter"/> to approve them.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="configure">Callback used to populate
        /// <see cref="LdsImportConfiguration"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="configure"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddLdsImport(
            this IGdsServerBuilder gdsBuilder,
            Action<LdsImportConfiguration> configure)
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            var configuration = new LdsImportConfiguration();
            configure(configuration);
            gdsBuilder.Services.TryAddSingleton(provider => new LdsRegistrationImporter(
                configuration,
                provider.GetRequiredService<IApplicationsDatabase>(),
                provider.GetRequiredService<ITelemetryContext>()));
            gdsBuilder.Services.TryAddSingleton<ILdsRegistrationImporter>(
                provider => provider.GetRequiredService<LdsRegistrationImporter>());
            return gdsBuilder;
        }

        /// <summary>
        /// Registers a singleton task the hosted GDS runs once it has
        /// started. Tasks run in registration order and a failing task stops
        /// the GDS startup. Repeated registration of the same task type is
        /// idempotent.
        /// </summary>
        /// <remarks>
        /// A task registered here runs on the GDS only, also when a regular
        /// server shares the service collection. A task registered directly
        /// as <see cref="IServerStartupTask"/> runs on the GDS only when no
        /// regular server (<c>AddServer</c>) is registered.
        /// </remarks>
        /// <typeparam name="TTask">The startup task type.</typeparam>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// is <c>null</c>.</exception>
        public static IGdsServerBuilder AddStartupTask<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTask>(
                this IGdsServerBuilder gdsBuilder)
            where TTask : class, IServerStartupTask
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }

            gdsBuilder.Services.TryAddSingleton<TTask>();
            if (!HasRegistration<GdsServerStartupTaskRegistration>(
                gdsBuilder.Services,
                registration => registration.TaskType == typeof(TTask)))
            {
                gdsBuilder.Services.AddSingleton(new GdsServerStartupTaskRegistration(
                    sp => sp.GetRequiredService<TTask>(),
                    typeof(TTask)));
            }
            return gdsBuilder;
        }

        /// <summary>
        /// Registers an asynchronous callback the hosted GDS runs once it has
        /// started. Callbacks run in registration order and a failing
        /// callback stops the GDS startup.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="callback">The callback.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="callback"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddStartupTask(
            this IGdsServerBuilder gdsBuilder,
            Func<IServiceProvider, IServerContext, CancellationToken, ValueTask> callback)
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }
            if (callback is null)
            {
                throw new ArgumentNullException(nameof(callback));
            }

            gdsBuilder.Services.AddSingleton(new GdsServerStartupTaskRegistration(
                sp => new DelegateGdsServerStartupTask(sp, callback)));
            return gdsBuilder;
        }

        /// <summary>
        /// Registers a singleton task the hosted GDS runs while it starts,
        /// once the server context exists and before the address space is
        /// created. Repeated registration of the same task type is idempotent.
        /// </summary>
        /// <remarks>
        /// A task registered here runs on the GDS only. A task registered
        /// directly as <see cref="IServerPreStartupTask"/> runs on the GDS
        /// only when no regular server (<c>AddServer</c>) is registered.
        /// </remarks>
        /// <typeparam name="TTask">The pre-startup task type.</typeparam>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// is <c>null</c>.</exception>
        public static IGdsServerBuilder AddPreStartupTask<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTask>(
                this IGdsServerBuilder gdsBuilder)
            where TTask : class, IServerPreStartupTask
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }

            gdsBuilder.Services.TryAddSingleton<TTask>();
            if (!HasRegistration<GdsServerPreStartupTaskRegistration>(
                gdsBuilder.Services,
                registration => registration.TaskType == typeof(TTask)))
            {
                gdsBuilder.Services.AddSingleton(new GdsServerPreStartupTaskRegistration(
                    sp => sp.GetRequiredService<TTask>(),
                    typeof(TTask)));
            }
            return gdsBuilder;
        }

        /// <summary>
        /// Configures the role manager used by the hosted GDS server
        /// using configuration binding.
        /// </summary>
        /// <remarks>
        /// The role manager maps identities to Roles through the configured
        /// identity mapping rules (OPC 10000-18 §4.4), so a rule can grant a
        /// GDS role such as DiscoveryAdmin to a user or certificate. When a
        /// regular server (<c>AddServer</c>) shares the service collection,
        /// the role manager belongs to that server and the GDS keeps its
        /// default one.
        /// </remarks>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="section">Configuration section bound to
        /// <see cref="RoleConfigurationOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="section"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder ConfigureRoles(
            this IGdsServerBuilder gdsBuilder,
            IConfiguration section)
        {
            IOpcUaServerBuilder serverBuilder = ToServerBuilder(gdsBuilder);
            if (section is null)
            {
                throw new ArgumentNullException(nameof(section));
            }

            serverBuilder.ConfigureRoles(section);
            return gdsBuilder;
        }

        /// <summary>
        /// Registers the default identity authenticators without the GDS ApplicationSelfAdmin identity augmenter.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// is <c>null</c>.</exception>
        public static IGdsServerBuilder DisableGdsApplicationSelfAdminProvider(
            this IGdsServerBuilder gdsBuilder)
        {
            return AddDefaultIdentityAuthenticators(
                gdsBuilder,
                options => options.EnableGdsApplicationSelfAdminProvider = false);
        }

        /// <summary>
        /// Registers the built-in GDS identity authenticators with options
        /// bound from a configuration section.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="section">Configuration section bound to
        /// <see cref="GdsDefaultIdentityAuthenticatorOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="section"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddDefaultIdentityAuthenticators(
            this IGdsServerBuilder gdsBuilder,
            IConfiguration section)
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }
            if (section is null)
            {
                throw new ArgumentNullException(nameof(section));
            }

            return RegisterDefaultIdentityAuthenticators(
                gdsBuilder,
                BindDefaultAuthenticatorOptions(section));
        }

        /// <summary>
        /// Registers a trusted JWT issuer with the GDS server from code.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="configure">Callback used to populate
        /// <see cref="JwtIssuerOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="configure"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddJwtIssuer(
            this IGdsServerBuilder gdsBuilder,
            Action<JwtIssuerOptions> configure)
        {
            IOpcUaServerBuilder serverBuilder = ToServerBuilder(gdsBuilder);
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            serverBuilder.AddJwtIssuer(configure);
            return gdsBuilder;
        }

        /// <summary>
        /// Registers a trusted JWT issuer with the GDS server from a
        /// configuration section.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="section">Configuration section bound to
        /// <see cref="JwtIssuerOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="gdsBuilder"/>
        /// or <paramref name="section"/> is <c>null</c>.</exception>
        public static IGdsServerBuilder AddJwtIssuer(
            this IGdsServerBuilder gdsBuilder,
            IConfiguration section)
        {
            IOpcUaServerBuilder serverBuilder = ToServerBuilder(gdsBuilder);
            if (section is null)
            {
                throw new ArgumentNullException(nameof(section));
            }

            serverBuilder.AddJwtIssuer(section);
            return gdsBuilder;
        }

        /// <summary>
        /// Enables the default GDS AuthorizationService backed by an
        /// ECDSA/RSA JWT issuer.
        /// </summary>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="configure">Callback used to populate
        /// <see cref="AuthorizationServiceOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        public static IGdsServerBuilder AddAuthorizationService(
            this IGdsServerBuilder gdsBuilder,
            Action<AuthorizationServiceOptions> configure)
        {
            return AddAuthorizationService<CertificateJwtIssuer>(gdsBuilder, configure);
        }

        /// <summary>
        /// Enables the GDS AuthorizationService with a custom token issuer.
        /// </summary>
        /// <typeparam name="TIssuer">The issuer implementation.</typeparam>
        /// <param name="gdsBuilder">The GDS server builder.</param>
        /// <param name="configure">Callback used to populate
        /// <see cref="AuthorizationServiceOptions"/>.</param>
        /// <returns>The same <see cref="IGdsServerBuilder"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        public static IGdsServerBuilder AddAuthorizationService<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TIssuer>(
                this IGdsServerBuilder gdsBuilder,
                Action<AuthorizationServiceOptions> configure)
            where TIssuer : class, ITokenIssuer
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            gdsBuilder.Services.AddOptions<AuthorizationServiceOptions>().Configure(configure);
            gdsBuilder.Services.TryAddSingleton<TIssuer>();
            gdsBuilder.Services.TryAddSingleton<ITokenIssuer>(sp => sp.GetRequiredService<TIssuer>());
            gdsBuilder.Services.TryAddSingleton<InMemoryAccessTokenProvider>();
            gdsBuilder.Services.TryAddSingleton<AuthorizationServiceManager>();
            gdsBuilder.Services.TryAddSingleton<ServerAccessTokenProvider>(
                sp => sp.GetRequiredService<AuthorizationServiceManager>());
            return gdsBuilder;
        }

        /// <summary>
        /// Enables the built-in OPC TCP transport and returns the same GDS builder.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static IGdsServerBuilder AddOpcTcpTransport(this IGdsServerBuilder builder)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }

            builder.Services.AddOpcUa().AddOpcTcpTransport();
            return builder;
        }

        /// <summary>
        /// Configures server-side reverse connect and returns the same GDS builder.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static IGdsServerBuilder AddReverseConnect(
            this IGdsServerBuilder builder,
            Action<ServerReverseConnectOptions> configure)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            builder.Services.Configure<GdsServerOptions>(options =>
            {
                options.ReverseConnect ??= new ServerReverseConnectOptions();
                configure(options.ReverseConnect);
            });
            return builder;
        }

        private static ForwardingServerBuilder ToServerBuilder(IGdsServerBuilder gdsBuilder)
        {
            if (gdsBuilder is null)
            {
                throw new ArgumentNullException(nameof(gdsBuilder));
            }

            return new ForwardingServerBuilder(gdsBuilder.Services);
        }

        private static void EnsureFirstRegistration(IServiceCollection services)
        {
            foreach (ServiceDescriptor d in services)
            {
                if (d.ServiceType == typeof(GdsServerRegistrationMarker))
                {
                    throw new InvalidOperationException(
                        "AddGdsServer has already been called. At most one GDS server may be registered per service collection.");
                }
            }
            services.AddSingleton<GdsServerRegistrationMarker>();
        }

        private static void RegisterCommonServices(IServiceCollection services)
        {
            // Ensure the shared ITelemetryContext and the default
            // IApplicationInstanceFactory are registered (both
            // idempotent: TryAddSingleton). Mirrors the
            // OpcUaServerBuilderExtensions pattern so the GDS feature
            // can be added independently of AddServer.
            services.AddOpcUa().AddApplicationInstance();
            services.AddOptions<GdsDefaultIdentityAuthenticatorOptions>();

            services.AddHostedService<GdsServerHostedService>();
        }

        private static void SuppressBuiltInGdsApplicationSelfAdminProvider(IServiceCollection services)
        {
            services.PostConfigure<GdsDefaultIdentityAuthenticatorOptions>(
                options => options.EnableGdsApplicationSelfAdminProvider = false);
        }

        private static void CopyDefaultAuthenticatorOptions(
            DefaultAuthenticatorOptions target,
            GdsDefaultIdentityAuthenticatorOptions source)
        {
            target.EnableAnonymous = source.EnableAnonymous;
            target.EnableUserNamePassword = source.EnableUserNamePassword;
            target.EnableX509 = source.EnableX509;
            target.EnableJwt = source.EnableJwt;
            target.UserDatabase = source.UserDatabase;
            target.UserManagement = source.UserManagement;
            target.UserCertificateTrustList = source.UserCertificateTrustList;
            target.IssuerKeyResolver = source.IssuerKeyResolver;
            target.ExpectedAudience = source.ExpectedAudience;
            target.ClockSkewTolerance = source.ClockSkewTolerance;
        }

        private static IGdsServerBuilder RegisterDefaultIdentityAuthenticators(
            IGdsServerBuilder gdsBuilder,
            GdsDefaultIdentityAuthenticatorOptions options)
        {
            IOpcUaServerBuilder serverBuilder = ToServerBuilder(gdsBuilder);
            IServiceCollection services = gdsBuilder.Services;

            // The generic default set stays registered for a regular server that
            // shares the service collection; the hosted GDS takes UserName and
            // X.509 from its own authenticators instead (see
            // GdsDefaultIdentityAuthenticatorsRegistration).
            serverBuilder.AddDefaultIdentityAuthenticators(
                serverOptions => CopyDefaultAuthenticatorOptions(serverOptions, options));
            services.AddSingleton(new GdsDefaultIdentityAuthenticatorsRegistration(options));

            if (options.EnableGdsApplicationSelfAdminProvider)
            {
                AddGdsApplicationSelfAdminProvider(gdsBuilder);
            }
            else
            {
                SuppressBuiltInGdsApplicationSelfAdminProvider(services);
            }
            return gdsBuilder;
        }

        private static GdsDefaultIdentityAuthenticatorOptions BindDefaultAuthenticatorOptions(
            IConfiguration section)
        {
            var options = new GdsDefaultIdentityAuthenticatorOptions
            {
                EnableAnonymous = GetBoolean(
                    section,
                    nameof(GdsDefaultIdentityAuthenticatorOptions.EnableAnonymous),
                    defaultValue: true),
                EnableUserNamePassword = GetBoolean(
                    section,
                    nameof(GdsDefaultIdentityAuthenticatorOptions.EnableUserNamePassword),
                    defaultValue: true),
                EnableX509 = GetBoolean(
                    section,
                    nameof(GdsDefaultIdentityAuthenticatorOptions.EnableX509),
                    defaultValue: true),
                EnableJwt = GetBoolean(
                    section,
                    nameof(GdsDefaultIdentityAuthenticatorOptions.EnableJwt),
                    defaultValue: true),
                EnableGdsApplicationSelfAdminProvider = GetBoolean(
                    section,
                    nameof(GdsDefaultIdentityAuthenticatorOptions.EnableGdsApplicationSelfAdminProvider),
                    defaultValue: true)
            };

            string? expectedAudience = section[nameof(GdsDefaultIdentityAuthenticatorOptions.ExpectedAudience)];
            if (!string.IsNullOrEmpty(expectedAudience))
            {
                options.ExpectedAudience = expectedAudience;
            }

            string? clockSkew = section[nameof(GdsDefaultIdentityAuthenticatorOptions.ClockSkewTolerance)];
            if (!string.IsNullOrEmpty(clockSkew) &&
                TimeSpan.TryParse(clockSkew, CultureInfo.InvariantCulture, out TimeSpan parsedClockSkew))
            {
                options.ClockSkewTolerance = parsedClockSkew;
            }

            string? trustList = section[nameof(GdsDefaultIdentityAuthenticatorOptions.UserCertificateTrustList)] ??
                section.GetSection(nameof(GdsDefaultIdentityAuthenticatorOptions.UserCertificateTrustList))["Name"];
            if (!string.IsNullOrEmpty(trustList))
            {
                options.UserCertificateTrustList = new TrustListIdentifier(trustList);
            }

            return options;
        }

        private static bool GetBoolean(IConfiguration section, string key, bool defaultValue)
        {
            string? value = section[key];
            return string.IsNullOrEmpty(value) ? defaultValue : bool.Parse(value);
        }

        private static bool HasRegistration<T>(IServiceCollection services, Func<T, bool> predicate)
            where T : class
        {
            foreach (ServiceDescriptor descriptor in services)
            {
                if (descriptor.ServiceType == typeof(T) &&
                    descriptor.ImplementationInstance is T registration &&
                    predicate(registration))
                {
                    return true;
                }
            }
            return false;
        }

        private sealed class ForwardingServerBuilder : IOpcUaServerBuilder
        {
            public ForwardingServerBuilder(IServiceCollection services)
            {
                Services = services;
            }

            public IServiceCollection Services { get; }

            public IOpcUaServerBuilder AddNodeManager<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TFactory>()
                where TFactory : class, IAsyncNodeManagerFactory
            {
                Services.AddSingleton<TFactory>();
                Services.AddSingleton(sp => new OpcUaServerNodeManagerRegistration(
                    sp.GetRequiredService<TFactory>()));
                return this;
            }

            IOpcUaServerBuilder IOpcUaServerBuilder.AddNodeManager(
                string namespaceUri,
                Action<INodeManagerBuilder> build)
            {
                throw new NotSupportedException(
                    "The GDS forwarding server builder only forwards identity registrations.");
            }
        }

        /// <summary>
        /// Gets the final configured request store through the binding-aware contract.
        /// </summary>
        /// <param name="serviceProvider">The service provider.</param>
        /// <returns>The configured binding-aware request store.</returns>
        private static IClientCertificateBoundCertificateRequestStore GetBoundCertificateRequestStore(
            IServiceProvider serviceProvider)
        {
            return (IClientCertificateBoundCertificateRequestStore)serviceProvider
                .GetRequiredService<ICertificateRequest>();
        }

        /// <summary>
        /// Updates the automatically registered binding-aware request store without changing explicit registrations.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="isBindingAware">Whether the final request-store registration supports certificate binding.</param>
        private static void UpdateBoundCertificateRequestStoreRegistration(
            IServiceCollection services,
            bool isBindingAware)
        {
            bool hasExplicitRegistration = false;
            for (int i = services.Count - 1; i >= 0; i--)
            {
                ServiceDescriptor descriptor = services[i];
                if (descriptor.ServiceType != typeof(IClientCertificateBoundCertificateRequestStore))
                {
                    continue;
                }

                if (descriptor.ImplementationFactory == s_boundCertificateRequestStoreFactory)
                {
                    services.RemoveAt(i);
                }
                else
                {
                    hasExplicitRegistration = true;
                }
            }

            if (isBindingAware && !hasExplicitRegistration)
            {
                services.AddSingleton(s_boundCertificateRequestStoreFactory);
            }
        }

        /// <summary>
        /// Factory used to keep the binding-aware service aligned with the final request-store registration.
        /// </summary>
        private static readonly Func<IServiceProvider, IClientCertificateBoundCertificateRequestStore>
            s_boundCertificateRequestStoreFactory = GetBoundCertificateRequestStore;

        private sealed class GdsServerBuilder : IGdsServerBuilder
        {
            public GdsServerBuilder(IServiceCollection services)
            {
                Services = services;
            }

            public IServiceCollection Services { get; }

            public IGdsServerBuilder AddInMemoryStores()
            {
                Services.TryAddSingleton<LinqApplicationsDatabase>();
                Services.TryAddSingleton<IApplicationsDatabase>(
                    sp => sp.GetRequiredService<LinqApplicationsDatabase>());
                Services.TryAddSingleton<ICertificateRequest>(
                    sp => sp.GetRequiredService<LinqApplicationsDatabase>());
                // The group opens custom authorities stores through the same resolver as the
                // hosted node manager: a registered resolver or manager, or the registered providers.
                Services.TryAddSingleton<ICertificateGroup>(sp => new CertificateGroup(
                    sp.GetRequiredService<ITelemetryContext>(),
                    GdsServerHostedService.ResolveHostedStoreResolver(sp)));
                Services.TryAddSingleton<LinqUserDatabase>();
                Services.TryAddSingleton<IUserDatabase>(
                    sp => sp.GetRequiredService<LinqUserDatabase>());
                return this;
            }

            public IGdsServerBuilder AddApplicationsDatabase<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, IApplicationsDatabase
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<IApplicationsDatabase>(
                    sp => sp.GetRequiredService<T>());
                return this;
            }

            public IGdsServerBuilder AddApplicationsDatabase(
                Func<IServiceProvider, IApplicationsDatabase> factory)
            {
                if (factory is null)
                {
                    throw new ArgumentNullException(nameof(factory));
                }
                Services.AddSingleton(factory);
                return this;
            }

            public IGdsServerBuilder AddUserDatabase<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, IUserDatabase
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<IUserDatabase>(
                    sp => sp.GetRequiredService<T>());

                // If T also implements IGdsUserDatabase, expose it via
                // that interface too so consumers can resolve the
                // GDS-specific membership API directly.
                if (typeof(IGdsUserDatabase).IsAssignableFrom(typeof(T)))
                {
                    Services.AddSingleton(
                        sp => (IGdsUserDatabase)sp.GetRequiredService<T>());
                }
                return this;
            }

            public IGdsServerBuilder AddCertificateGroup<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, ICertificateGroup
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<ICertificateGroup>(
                    sp => sp.GetRequiredService<T>());
                return this;
            }

            public IGdsServerBuilder AddCertificateRequest<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, ICertificateRequest
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<ICertificateRequest>(
                    sp => sp.GetRequiredService<T>());
                UpdateBoundCertificateRequestStoreRegistration(
                    Services,
                    typeof(IClientCertificateBoundCertificateRequestStore).IsAssignableFrom(typeof(T)));
                return this;
            }

            public IGdsServerBuilder AddAccessTokenProvider<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, ServerAccessTokenProvider
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<ServerAccessTokenProvider>(
                    sp => sp.GetRequiredService<T>());
                return this;
            }

            public IGdsServerBuilder AddKeyCredentialRequestStore<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, IKeyCredentialRequestStore
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<IKeyCredentialRequestStore>(
                    sp => sp.GetRequiredService<T>());
                return this;
            }

            public IGdsServerBuilder AddConfigurationDataStore<
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
                where T : class, IConfigurationDataStore
            {
                Services.AddSingleton<T>();
                Services.AddSingleton<IConfigurationDataStore>(
                    sp => sp.GetRequiredService<T>());
                return this;
            }
        }

        private sealed class GdsServerRegistrationMarker;
    }
}
