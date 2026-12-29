// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client.Alarms;
using Opc.Ua.Client.AliasNames;
using Opc.Ua.Client.ComplexTypes;
using Opc.Ua.Client.Discovery;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.Client.Historian;
using Opc.Ua.Client.Roles;
using Opc.Ua.Client.Tests.Stack.Client.Fakes;
using Opc.Ua.Client.WebApi;
using Opc.Ua.Identity;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.ClientBuilder
{
    [TestFixture]
    [Category("Client")]
    [Category("ClientBuilder")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class ClientDiFluentApiTests
    {
        [Test]
        public void AddClientChainsAlarmsAndWebApiTransport()
        {
            var services = new ServiceCollection();

            IOpcUaClientBuilder builder = services.AddOpcUa()
                .AddClient(ConfigureValidClient)
                .AddAlarms()
                .AddWebApiTransportChannel(options => options.Encoding = WebApiEncoding.Verbose);

            Assert.That(builder.Services, Is.SameAs(services));
            using ServiceProvider sp = services.BuildServiceProvider();
            Assert.That(sp.GetService<AlarmClientFactory>(), Is.Not.Null);
            Assert.That(sp.GetService<WebApiClientOptions>(), Is.Not.Null);
            Assert.That(sp.GetRequiredService<WebApiClientOptions>().Encoding, Is.EqualTo(WebApiEncoding.Verbose));
        }

        [Test]
        public void ClientBuilderFeatureExtensionsRejectNullBuilders()
        {
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddAlarms(),
                Throws.ArgumentNullException);
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddWebApiTransportChannel(),
                Throws.ArgumentNullException);
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddHistorian(),
                Throws.ArgumentNullException);
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddRoleManagement(),
                Throws.ArgumentNullException);
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddFileTransfer(),
                Throws.ArgumentNullException);
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddAliasNames(),
                Throws.ArgumentNullException);
        }

        [Test]
        public void AddDiscoveryRegistersDiscoveryServiceAndRejectsNullBuilder()
        {
            var services = new ServiceCollection();

            Assert.That(
                () => ((IOpcUaBuilder)null!).AddDiscovery(),
                Throws.ArgumentNullException);

            services.AddOpcUa()
                .AddClient(ConfigureValidClient)
                .AddDiscovery();

            using ServiceProvider sp = services.BuildServiceProvider();

            Assert.That(sp.GetService<IManagedSessionFactory>(), Is.InstanceOf<DefaultManagedSessionFactory>());
            Assert.That(sp.GetService<IOpcUaDiscoveryService>(), Is.InstanceOf<OpcUaDiscoveryService>());
            Assert.That(sp.GetService<Func<CancellationToken, Task<Client.ManagedSession>>>(), Is.Not.Null);
        }

        [Test]
        public void OptionsValidatorRejectsMissingConfiguration()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(_ => { });

            using ServiceProvider sp = services.BuildServiceProvider();
            IOptions<OpcUaClientOptions> options = sp.GetRequiredService<IOptions<OpcUaClientOptions>>();

            Assert.That(
                () => _ = options.Value,
                Throws.TypeOf<OptionsValidationException>()
                    .With.Property(nameof(OptionsValidationException.Failures))
                    .Some.Contains("OpcUaClientOptions.Configuration is required."));
        }

        [Test]
        public void OptionsValidatorPassesWithConfigurationOnly()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(options => options.Configuration = CreateConfig());

            using ServiceProvider sp = services.BuildServiceProvider();
            IOptions<OpcUaClientOptions> options = sp.GetRequiredService<IOptions<OpcUaClientOptions>>();

            Assert.That(() => _ = options.Value, Throws.Nothing);
            Assert.That(options.Value.Configuration, Is.Not.Null);
            Assert.That(options.Value.Session.Endpoint, Is.Null);
        }

        [Test]
        public async Task AddClientResolvesTransportRegistryWithoutExplicitTcpTransportAsync()
        {
            // Regression: AddOpcUa().AddClient(...) must resolve the transport
            // binding registry (and the client channel manager) without an
            // explicit AddOpcTcpTransport() call - AddOpcUa() seeds the
            // mandatory opc.tcp transport.
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(options => options.Configuration = CreateConfig());

            // ClientChannelManager is IAsyncDisposable-only, so dispose the
            // provider asynchronously once it has been resolved.
            await using ServiceProvider sp = services.BuildServiceProvider();

            ITransportBindingRegistry registry = sp.GetRequiredService<ITransportBindingRegistry>();
            Assert.That(registry, Is.InstanceOf<ITransportChannelBindings>());
            Assert.That(registry.HasChannelFactory(Utils.UriSchemeOpcTcp), Is.True);
            Assert.That(() => sp.GetRequiredService<IClientChannelManager>(), Throws.Nothing);
        }

        [Test]
        public void OptionsValidatorPassesWithConfigurationAndEndpoint()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(ConfigureValidClient);

            using ServiceProvider sp = services.BuildServiceProvider();
            IOptions<OpcUaClientOptions> options = sp.GetRequiredService<IOptions<OpcUaClientOptions>>();

            Assert.That(options.Value.Configuration, Is.Not.Null);
            Assert.That(options.Value.Session.Endpoint, Is.Not.Null);
        }

        [Test]
        public void BuildServiceProviderAllowsClientWithoutStaticEndpoint()
        {
            var services = new ServiceCollection();
            services.AddOpcUa()
                .AddClient(options => options.Configuration = CreateConfig())
                .AddDiscovery();

            using ServiceProvider sp = services.BuildServiceProvider();
            IOptions<OpcUaClientOptions> options = sp.GetRequiredService<IOptions<OpcUaClientOptions>>();

            Assert.That(() => _ = options.Value, Throws.Nothing);
            Assert.That(sp.GetService<IManagedSessionFactory>(), Is.Not.Null);
            Assert.That(sp.GetService<IOpcUaDiscoveryService>(), Is.Not.Null);
        }

        [Test]
        public void UnconfiguredClientInheritsTheFactoryPolicyOrUsesManualDiscovery()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(ConfigureValidClient);
            using ServiceProvider provider = services.BuildServiceProvider();
            var factory = (DefaultSessionFactory)provider.GetRequiredService<ISessionFactory>();
            Assert.That(factory.ComplexTypes, Is.Null);
            Assert.That(new ClientComplexTypeOptions().Mode, Is.EqualTo(ComplexTypeMode.Manual));
        }

        /// <summary>
        /// An eager client rejects a lazy session factory before connection cancellation can hide the conflict.
        /// </summary>
        [Test]
        public async Task EagerDiLoadingRejectsLazySessionFactoryBeforeConnectingAsync()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(options =>
            {
                ConfigureValidClient(options);
                options.Session = options.Session with { ComplexTypes = new() { Mode = ComplexTypeMode.Full } };
            });
            await using ServiceProvider provider = services.BuildServiceProvider();
            var lazy = new DefaultSessionFactory(NUnitTelemetryContext.Create())
            {
                ComplexTypes = new ClientComplexTypeOptions { Mode = ComplexTypeMode.Explicit }
            };
            IManagedSessionFactory factory = provider.GetRequiredService<IManagedSessionFactory>();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThatAsync(
                () => factory.ConnectAsync(CreateEndpoint(), builder => builder.UseSessionFactory(lazy),
                    cancellation.Token),
                Throws.ArgumentException.With.Message.Contains("different complex type settings"));
        }

        /// <summary>
        /// A channel manager wraps the transport in a policy-aware lease, even for a custom transport.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ManagedDefaultUsesThePhysicalChannelCapabilityAsync(bool supported)
        {
            await using var channels = new SessionChannelHarness { UseResponsePolicy = supported };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using Client.ManagedSession session = await Client.ManagedSession.CreateAsync(
                new ManagedSessionOptions
                {
                    Endpoint = SessionChannelHarness.CreateEndpoint(),
                    ComplexTypes = ClientComplexTypeOptions.ManagedDefault
                },
                channels.Configuration, new DefaultSessionFactory(channels.Telemetry),
                channelManager: channels.Manager, updateBeforeConnect: false, ct: timeout.Token).ConfigureAwait(false);
            Assert.That(session.ComplexTypes.Mode, Is.EqualTo(
                supported ? ComplexTypeMode.OnDemand : ComplexTypeMode.Manual));
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value }],
                timeout.Token).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// A connection's choice of type builder takes precedence over the host default.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PerConnectionTypeBuilderOverridesTheHostAsync(bool replace)
        {
            await using var channels = new SessionChannelHarness { UseResponsePolicy = true };
            var host = new DefaultComplexTypeFactory();
            var local = new DefaultComplexTypeFactory();
            var services = new ServiceCollection();
            services.AddSingleton<Func<IComplexTypeFactory>>(() => host);
            services.AddSingleton<IClientChannelManager>(channels.Manager);
            services.AddOpcUa().AddClient(options => options.Configuration = channels.Configuration);
            await using ServiceProvider provider = services.BuildServiceProvider();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            IManagedSessionFactory factory = provider.GetRequiredService<IManagedSessionFactory>();
            await using Client.ManagedSession session = await factory.ConnectAsync(
                SessionChannelHarness.CreateEndpoint(),
                builder => builder.WithComplexTypes(ComplexTypeMode.Explicit,
                    policy => replace ? policy with { TypeBuilderFactory = () => local } : policy),
                timeout.Token).ConfigureAwait(false);
            Assert.That(session.ComplexTypes.TypeBuilderFactory(), Is.SameAs(replace ? local : host));
        }

        [Test]
        public void ManagedSessionBuilderWithComplexTypesSelectsFullLoading()
        {
            ManagedSessionOptions options = new ManagedSessionBuilder(
                    CreateConfig(),
                    NUnitTelemetryContext.Create())
                .UseEndpoint(CreateEndpoint())
                .WithComplexTypes(ComplexTypeMode.Full)
                .Build();

            Assert.That(options.ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.Full));
        }

        [Test]
        public async Task ManagedSessionFactoryUsesSuppliedEndpointsAsync()
        {
            var connector = new RecordingManagedSessionConnector();
            var services = new ServiceCollection();
            services.AddSingleton<IManagedSessionConnector>(connector);
            services.AddOpcUa().AddClient(options =>
            {
                options.Configuration = CreateConfig();
                options.Session = new ManagedSessionOptions
                {
                    SessionName = "ConfiguredSession",
                    ComplexTypes = new() { Mode = ComplexTypeMode.Full }
                };
            });

            using ServiceProvider sp = services.BuildServiceProvider();
            IManagedSessionFactory factory = sp.GetRequiredService<IManagedSessionFactory>();
            ConfiguredEndpoint firstEndpoint = CreateEndpoint("opc.tcp://first:4840");
            ConfiguredEndpoint secondEndpoint = CreateEndpoint("opc.tcp://second:4840");

            Client.ManagedSession first = await factory.ConnectAsync(firstEndpoint).ConfigureAwait(false);
            Client.ManagedSession second = await factory.ConnectAsync(secondEndpoint).ConfigureAwait(false);

            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(connector.Options, Has.Count.EqualTo(2));
            Assert.That(connector.Options[0].Endpoint, Is.SameAs(firstEndpoint));
            Assert.That(connector.Options[1].Endpoint, Is.SameAs(secondEndpoint));
            Assert.That(connector.Options[0].SessionName, Is.EqualTo("ConfiguredSession"));
            Assert.That(connector.Options[0].ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.Full));
        }

        [Test]
        public async Task ManagedSessionFactoryRuntimeEndpointDoesNotFailOptionsValidationAsync()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(options => options.Configuration = CreateConfig());

            // ClientChannelManager is IAsyncDisposable-only; once the connect
            // attempt below instantiates it as a singleton the provider must be
            // disposed asynchronously.
            await using ServiceProvider sp = services.BuildServiceProvider();
            IManagedSessionFactory factory = sp.GetRequiredService<IManagedSessionFactory>();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Exception? ex = await Assert.CatchAsync(
                async () => await factory
                    .ConnectAsync(CreateEndpoint("opc.tcp://127.0.0.1:9"), cts.Token)
                    .ConfigureAwait(false));

            Assert.That(
                IsEndpointRequiredOptionsException(ex),
                Is.False);
        }

        [Test]
        public async Task CachedSessionAccessorRequiresStaticEndpoint()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(options => options.Configuration = CreateConfig());

            using ServiceProvider sp = services.BuildServiceProvider();
            Func<CancellationToken, Task<Client.ManagedSession>> factory = sp.GetRequiredService<Func<CancellationToken, Task<Client.ManagedSession>>>();

            OptionsValidationException ex = (await Assert.ThrowsAsync<OptionsValidationException>(
                () => factory(CancellationToken.None)))!;

            Assert.That(ex.Failures, Does.Contain("A session endpoint is required."));
        }

        [Test]
        public void AddHistorianRegistersFactoryAndCreatesClient()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddHistorian();

            using ServiceProvider sp = services.BuildServiceProvider();
            ISession session = CreateSession();
            HistoryClientFactory factory = sp.GetRequiredService<HistoryClientFactory>();

            Assert.That(factory.Create(session).Session, Is.SameAs(session));
        }

        [Test]
        public void AddRoleManagementRegistersFactoryAndCreatesClient()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddRoleManagement();

            using ServiceProvider sp = services.BuildServiceProvider();
            ISession session = CreateSession();
            RoleManagementClientFactory factory = sp.GetRequiredService<RoleManagementClientFactory>();

            Assert.That(factory.Create(session).Session, Is.SameAs(session));
        }

        [Test]
        public void AddFileTransferRegistersFactoryAndCreatesClients()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddFileTransfer();

            using ServiceProvider sp = services.BuildServiceProvider();
            ISession session = CreateSession();
            FileTransferClientFactory factory = sp.GetRequiredService<FileTransferClientFactory>();

            Assert.That(factory.OpenServerFileSystem(session).Session, Is.SameAs(session));
            Assert.That(
                factory.CreateTemporaryFileTransfer(session, ObjectIds.FileSystem).Session,
                Is.SameAs(session));
        }

        [Test]
        public void AddAliasNamesRegistersFactoryAndCreatesClient()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddAliasNames();

            using ServiceProvider sp = services.BuildServiceProvider();
            ISession session = CreateSession();
            AliasNameClientFactory factory = sp.GetRequiredService<AliasNameClientFactory>();

            Assert.That(factory.OpenStandardAliases(session).Session, Is.SameAs(session));
        }

        [Test]
        public void SubClientFactoriesRejectNullSessions()
        {
            var services = new ServiceCollection();
            services.AddOpcUa()
                .AddHistorian()
                .AddRoleManagement()
                .AddFileTransfer()
                .AddAliasNames();

            using ServiceProvider sp = services.BuildServiceProvider();

            Assert.That(
                () => sp.GetRequiredService<HistoryClientFactory>().Create(null!),
                Throws.ArgumentNullException);
            Assert.That(
                () => sp.GetRequiredService<RoleManagementClientFactory>().Create(null!),
                Throws.ArgumentNullException);
            Assert.That(
                () => sp.GetRequiredService<FileTransferClientFactory>().OpenServerFileSystem(null!),
                Throws.ArgumentNullException);
            Assert.That(
                () => sp.GetRequiredService<AliasNameClientFactory>().OpenStandardAliases(null!),
                Throws.ArgumentNullException);
        }

        private static void ConfigureValidClient(OpcUaClientOptions options)
        {
            options.Configuration = CreateConfig();
            options.Session = new ManagedSessionOptions
            {
                Endpoint = CreateEndpoint()
            };
        }

        private static ConfiguredEndpoint CreateEndpoint()
        {
            return CreateEndpoint("opc.tcp://localhost:4840");
        }

        private static ConfiguredEndpoint CreateEndpoint(string endpointUrl)
        {
            return new ConfiguredEndpoint(
                null,
                new EndpointDescription
                {
                    EndpointUrl = endpointUrl
                },
                null);
        }

        private static ApplicationConfiguration CreateConfig()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            return new ApplicationConfiguration(telemetry)
            {
                ApplicationUri = "urn:test:client-di",
                ApplicationName = "client-di",
                ClientConfiguration = new ClientConfiguration()
            };
        }

        private static ISession CreateSession()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var session = new Mock<ISession>(MockBehavior.Loose);
            session.SetupGet(s => s.MessageContext)
                .Returns(ServiceMessageContext.Create(telemetry));
            session.SetupGet(s => s.NamespaceUris)
                .Returns(new NamespaceTable());
            return session.Object;
        }

        private static bool IsEndpointRequiredOptionsException(Exception? ex)
        {
            return ex is OptionsValidationException optionsException &&
                optionsException.Failures.Contains("A session endpoint is required.");
        }

        private static Client.ManagedSession CreateManagedSession(ConfiguredEndpoint endpoint)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            ConstructorInfo constructor = typeof(Client.ManagedSession).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                [
                    typeof(ApplicationConfiguration),
                    typeof(ConfiguredEndpoint),
                    typeof(ISessionFactory),
                    typeof(IReconnectPolicy),
                    typeof(IServerRedundancyHandler),
                    typeof(ILogger),
                    typeof(IUserIdentity),
                    typeof(IClientIdentityProvider),
                    typeof(TimeProvider),
                    typeof(ArrayOf<string>),
                    typeof(string),
                    typeof(uint),
                    typeof(bool),
                    typeof(bool),
                    typeof(bool),
                    typeof(bool),
                    typeof(NetworkRedundancyOptions),
                    typeof(ServerRedundancyOptions),
                    typeof(IClientChannelManager),
                    typeof(IClientConnectGate)
                ],
                null)!;
            return (Client.ManagedSession)constructor.Invoke(
            [
                CreateConfig(),
                endpoint,
                new DefaultSessionFactory(telemetry),
                new ReconnectPolicy(new ReconnectPolicyOptions()),
                null,
                telemetry.CreateLogger<Client.ManagedSession>(),
                null,
                null,
                TimeProvider.System,
                default(ArrayOf<string>),
                "TestSession",
                60000u,
                false,
                false,
                false,
                false,
                null,
                null,
                null,
                null
            ]);
        }

        private sealed class RecordingManagedSessionConnector : IManagedSessionConnector
        {
            public List<ManagedSessionOptions> Options { get; } = [];

            public Task<Client.ManagedSession> ConnectAsync(
                IServiceProvider serviceProvider,
                ManagedSessionOptions sessionOptions,
                Action<ManagedSessionBuilder> configure,
                CancellationToken ct)
            {
                Options.Add(sessionOptions);
                return Task.FromResult(CreateManagedSession(sessionOptions.Endpoint!));
            }
        }
    }
}
