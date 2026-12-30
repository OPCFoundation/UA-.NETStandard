// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Configuration;
using Opc.Ua.Identity;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Server.UserDatabase;
using Opc.Ua.Server.UserManagement;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Hosting
{
    /// <summary>
    /// Directly exercises <see cref="OpcUaServerHostedService"/> paths that
    /// are not reached by the broader fluent-API hosting tests: the
    /// constructor's null-argument guards, early historian and alias
    /// alias registry wiring on a plain
    /// (non dependency-injection-aware) <see cref="StandardServer"/>, and
    /// the matched-authenticator branches of <c>HasMatchingAuthenticator</c>
    /// for <see cref="UserTokenType.Certificate"/> and
    /// <see cref="UserTokenType.IssuedToken"/>.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Hosting")]
    [NonParallelizable]
    public sealed class OpcUaServerHostedServiceCoverageTests
    {
        /// <summary>
        /// Verifies that the default certificate store root is a per-user
        /// application-data directory and not the shared temporary directory.
        /// </summary>
        [Test]
        public void DefaultPkiRootIsNotInTempDirectory()
        {
            string pkiRoot = DefaultPkiRoot.Get("DefaultPkiApp");
            string appData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);

            Assert.That(
                pkiRoot,
                Is.EqualTo(System.IO.Path.Combine(appData, "OPC Foundation", "DefaultPkiApp", "pki")));
            Assert.That(
                pkiRoot,
                Does.Not.StartWith(System.IO.Path.GetTempPath()));
        }

        /// <summary>
        /// Verifies that hosted-service construction rejects null options.
        /// </summary>
        [Test]
        public void ConstructorThrowsForNullOptions()
        {
            Assert.That(
                () => new OpcUaServerHostedService(
                    null!,
                    NUnitTelemetryContext.Create(isServer: true),
                    Mock.Of<IApplicationInstanceFactory>(),
                    [],
                    [],
                    [],
                    [],
                    Mock.Of<IServiceProvider>(),
                    Mock.Of<IOpcUaServerFactory>(),
                    new HostedNodeManagerLifecycle(),
                    NullLogger<OpcUaServerHostedService>.Instance),
                Throws.ArgumentNullException.With.Property(nameof(ArgumentNullException.ParamName))
                    .EqualTo("options"));
        }

        /// <summary>
        /// Verifies that hosted-service construction rejects null configuration providers.
        /// </summary>
        [Test]
        public void ConstructorThrowsForNullConfigurationProviders()
        {
            Assert.That(
                () => new OpcUaServerHostedService(
                    Options.Create(new OpcUaServerOptions()),
                    NUnitTelemetryContext.Create(isServer: true),
                    Mock.Of<IApplicationInstanceFactory>(),
                    null!,
                    [],
                    [],
                    [],
                    Mock.Of<IServiceProvider>(),
                    Mock.Of<IOpcUaServerFactory>(),
                    new HostedNodeManagerLifecycle(),
                    NullLogger<OpcUaServerHostedService>.Instance),
                Throws.ArgumentNullException.With.Property(nameof(ArgumentNullException.ParamName))
                    .EqualTo("configurationProviders"));
        }

        /// <summary>
        /// Verifies that hosted startup wires historian and alias stores on an ordinary server.
        /// </summary>
        [Test]
        public async Task HostedStartupWiresHistorianAndAliasStoresOnPlainServerAsync()
        {
            RegistryCaptureServer.Reset();
            var historian = new Mock<IHistorianProvider>();
            var directStore = new Mock<IAliasNameStore>();
            directStore.SetupGet(s => s.RootCategories).Returns([]);
            var registrySourcedStore = new Mock<IAliasNameStore>();
            registrySourcedStore.SetupGet(s => s.RootCategories).Returns([]);
            var sourceRegistry = new Mock<IAliasNameStoreRegistry>();
            sourceRegistry.SetupGet(r => r.Stores).Returns([registrySourcedStore.Object]);
            IHistoryContinuationPointStore continuationStore =
                Mock.Of<IHistoryContinuationPointStore>();

            var loggerProvider = new CapturingLoggerProvider();
            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging(builder => builder.AddProvider(loggerProvider));
                    services.AddSingleton(continuationStore);
                    services.AddOpcUa()
                        .AddServer<RegistryCaptureServer>(o => ConfigureHostedOptions(o, "EarlyRegistries"))
                        .AddHistorian(historian.Object)
                        .AddAliasNameStore(directStore.Object)
                        .AddAliasNameStoreRegistry(sourceRegistry.Object);
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True,
                "Hosted service registry wiring did not complete.");

            IServerInternal server = RegistryCaptureServer.StartedServer ??
                throw new InvalidOperationException("The server did not start.");

            var historianRegistryProvider = (IHistorianRegistryProvider)server;
            var aliasRegistryProvider = (IAliasNameStoreRegistryProvider)server;

            Assert.That(
                await WaitForAsync(
                    () =>
                        historianRegistryProvider.HistorianRegistry.Providers.Contains(
                            historian.Object) &&
                        aliasRegistryProvider.AliasNameStoreRegistry.Stores.Contains(
                            directStore.Object) &&
                        aliasRegistryProvider.AliasNameStoreRegistry.Stores.Contains(
                            registrySourcedStore.Object),
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);

            Assert.That(
                historianRegistryProvider.HistorianRegistry.Providers.Contains(
                    historian.Object),
                Is.True);
            Assert.That(
                ((IHistoryContinuationPointStoreProvider)server).HistoryContinuationPointStore,
                Is.SameAs(continuationStore));

            Assert.That(
                aliasRegistryProvider.AliasNameStoreRegistry.Stores,
                Has.Member(directStore.Object));
            Assert.That(
                aliasRegistryProvider.AliasNameStoreRegistry.Stores,
                Has.Member(registrySourcedStore.Object));
        }

        /// <summary>
        /// Verifies that the server takes the namespace 0 nodes that the host creates in advance.
        /// </summary>
        [Test]
        public async Task HostedServerTakesTheStandardNodesOfTheHostAsync()
        {
            Assume.That(Environment.ProcessorCount, Is.GreaterThan(1));
            RegistryCaptureServer.Reset();
            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddOpcUa()
                        .AddServer<RegistryCaptureServer>(o => ConfigureHostedOptions(o, "StandardNodes"));
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);
            Assert.That(RegistryCaptureServer.UsedStandardNodes, Is.True);
        }

        /// <summary>
        /// Verifies that a failed start releases the namespace 0 nodes, before and after the server exists.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedStartReleasesTheStandardNodesAsync(bool createsServer)
        {
            Assume.That(Environment.ProcessorCount, Is.GreaterThan(1));
            FailingStartServer.Reset();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOpcUa().AddServer<FailingStartServer>(o =>
            {
                ConfigureHostedOptions(o, "FailedStart");
                if (!createsServer)
                {
                    o.ConfigurationFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xml");
                }
            });
            await using ServiceProvider provider = services.BuildServiceProvider();
            var service = (OpcUaServerHostedService)provider.GetServices<IHostedService>().Single();

            // The start fails here or in the background, depending on the framework version.
            Assert.That(
                async () =>
                {
                    await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    await service.ExecuteTask!.ConfigureAwait(false);
                },
                Throws.Exception);

            Assert.That(service.StandardNodes, Is.Null);
            Assert.That(FailingStartServer.Nodes != null, Is.EqualTo(createsServer));
            Assert.That(FailingStartServer.Nodes?.IsTaken, Is.EqualTo(createsServer ? true : (bool?)null));
        }

        /// <summary>
        /// Verifies that hosted shutdown keeps lifecycle forwarding attached until manager cleanup finishes.
        /// </summary>
        [Test]
        public async Task HostedShutdownKeepsLifecycleAttachedThroughManagerCleanupAsync()
        {
            RegistryCaptureServer.Reset();
            INodeManagerLifecycle? lifecycle = null;
            CleanupLifecycleNodeManager? manager = null;
            var factory = new Mock<IAsyncNodeManagerFactory>(MockBehavior.Strict);
            factory.SetupGet(value => value.NamespacesUris).Returns(["urn:hosting:cleanup-lifecycle"]);
            factory.Setup(value => value.CreateAsync(
                    It.IsAny<INodeProviderContext>(), It.IsAny<ApplicationConfiguration>(), It.IsAny<CancellationToken>()))
                .Returns((INodeProviderContext server, ApplicationConfiguration configuration, CancellationToken _) =>
                {
                    manager = new CleanupLifecycleNodeManager(server.GetServer(), configuration, lifecycle!);
                    return new ValueTask<IAsyncNodeManager>(manager);
                });
            HostedServerFixture fixture = await HostedServerFixture.StartAsync(services =>
            {
                services.AddLogging();
                services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                services.AddOpcUa()
                    .AddServer<RegistryCaptureServer>(options => ConfigureHostedOptions(options, "CleanupLifecycle"))
                    .AddNodeManagers((provider, _) =>
                    {
                        lifecycle = provider.GetRequiredService<INodeManagerLifecycle>();
                        return [factory.Object];
                    });
            }).ConfigureAwait(false);
            await using (fixture.ConfigureAwait(false))
            {
                Assert.That(await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer is not null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false), Is.True);
            }

            Assert.That(manager, Is.Not.Null);
            Assert.That(manager!.CleanupCalls, Is.EqualTo(1));
            Assert.That(manager.CleanupObservedShutdown, Is.True);
            Assert.Throws<InvalidOperationException>(() => _ = lifecycle!.IsShuttingDown);
            factory.Verify(value => value.CreateAsync(
                It.IsAny<INodeProviderContext>(), It.IsAny<ApplicationConfiguration>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// Verifies that matching certificate and issued-token policies do not produce unmatched-authenticator
        /// warnings.
        /// </summary>
        [Test]
        public async Task MatchingCertificateAndIssuedTokenPoliciesDoNotLogUnmatchedWarningAsync()
        {
            using var rsa = RSA.Create(2048);
            RSAParameters parameters = rsa.ExportParameters(false);
            var loggerProvider = new CapturingLoggerProvider();

            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging(builder => builder.AddProvider(loggerProvider));
                    services.AddSingleton(Mock.Of<ICertificateValidatorEx>());
                    services.AddOpcUa().AddServer(o =>
                    {
                        ConfigureHostedOptions(o, "MatchedAuthenticators");
                        o.UserTokenPolicies.Clear();
                        o.UserTokenPolicies.Add(
                            new OpcUaUserTokenPolicy { TokenType = UserTokenType.Certificate });
                        o.UserTokenPolicies.Add(
                            new OpcUaUserTokenPolicy { TokenType = UserTokenType.IssuedToken });
                        o.Identity.Defaults.EnableAnonymous = false;
                        o.Identity.Defaults.EnableUserNamePassword = false;
                        o.Identity.Defaults.EnableX509 = true;
                        o.Identity.Defaults.EnableJwt = true;
                        o.Identity.Defaults.ExpectedAudience = "urn:opcua:test-server";
                        o.Identity.Issuers.Add(new JwtIssuerOptions
                        {
                            IssuerUri = "https://issuer.example.test",
                            StaticKeys =
                            {
                                new JwtStaticKeyOptions
                                {
                                    Kid = "kid-rsa",
                                    Algorithm = "RS256",
                                    RsaModulus = Base64UrlEncode(parameters.Modulus!),
                                    RsaExponent = Base64UrlEncode(parameters.Exponent!)
                                }
                            }
                        });
                    });
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => loggerProvider.Messages.Any(
                        message => message.Contains("OPC UA server listening", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(30)).ConfigureAwait(false),
                Is.True);

            Assert.That(
                loggerProvider.Messages.Any(
                    message => message.Contains(
                        "without a matching identity authenticator", StringComparison.Ordinal)),
                Is.False);
        }

        /// <summary>
        /// Verifies that hosted startup wires optional features and matches the username authentication policy.
        /// </summary>
        [Test]
        public async Task HostedServiceWiresOptionalFeaturesAndMatchesUserNamePolicyAsync()
        {
            RegistryCaptureServer.Reset();
            var augmenter = new Mock<IIdentityAugmenter>();
            var loggerProvider = new CapturingLoggerProvider();
            bool rateLimitsConfigured = false;

            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging(builder => builder.AddProvider(loggerProvider));
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    services.AddSingleton<IUserDatabase>(new LinqUserDatabase());
                    // the server binds the registered user management into its address space, so it must be a working one.
                    services.AddSingleton<IUserManagement>(sp => new Opc.Ua.Server.UserManagement.UserManagement(sp.GetRequiredService<IUserDatabase>()));
                    services.AddOpcUa()
                        .AddServer<RegistryCaptureServer>(o =>
                        {
                            ConfigureHostedOptions(o, "OptionalFeatures");
                            o.UserTokenPolicies.Clear();
                            o.UserTokenPolicies.Add(
                                new OpcUaUserTokenPolicy { TokenType = UserTokenType.UserName });
                            o.Identity.Defaults.EnableAnonymous = false;
                            o.Identity.Defaults.EnableUserNamePassword = true;
                            o.ConfigureRateLimits = _ => rateLimitsConfigured = true;
                        })
                        .AddIdentityAugmenter(_ => augmenter.Object);
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);

            IServerInternal server = RegistryCaptureServer.StartedServer ??
                throw new InvalidOperationException("The server did not start.");

            Assert.That(RegistryCaptureServer.StartedInstance, Is.Not.Null);
            Assert.That(RegistryCaptureServer.StartedInstance!.LoadComplexTypes, Is.False);
            Assert.That(RegistryCaptureServer.StartedInstance.TransportBindings, Is.Not.Null);
            Assert.That(rateLimitsConfigured, Is.True);
            Assert.That(
                loggerProvider.Messages.Any(
                    message => message.Contains(
                        "without a matching identity authenticator", StringComparison.Ordinal)),
                Is.False);
            // The augmenter is registered during the hosted service's post-start
            // phase (RegisterIdentityAugmenters), which runs after OnServerStarted
            // sets StartedServer. Poll UnregisterAugmenter (which returns false
            // until the augmenter is present, then true once, removing it) so the
            // assertion does not race that background registration.
            Assert.That(
                await WaitForAsync(
                    () => server.IdentityRegistry.UnregisterAugmenter(augmenter.Object),
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);
        }

        /// <summary>
        /// Verifies that an identity configuration that disables anonymous access but yields no
        /// authenticator (UserName enabled without a user database) does not re-enable anonymous
        /// logins: anonymous tokens are rejected instead of falling back to acceptance.
        /// </summary>
        [Test]
        public async Task HostedServiceRejectsAnonymousWhenDisabledAndNoAuthenticatorIsCreatedAsync()
        {
            RegistryCaptureServer.Reset();

            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    services.AddOpcUa()
                        .AddServer<RegistryCaptureServer>(o =>
                        {
                            ConfigureHostedOptions(o, "AnonymousDisabled");
                            o.Identity.Defaults.EnableAnonymous = false;
                            o.Identity.Defaults.EnableUserNamePassword = true;
                            o.Identity.Defaults.EnableX509 = false;
                            o.Identity.Defaults.EnableJwt = false;
                        });
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);
            IServerInternal server = RegistryCaptureServer.StartedServer ??
                throw new InvalidOperationException("The server did not start.");

            var context = new AuthenticationContext(
                new AnonymousIdentityTokenHandler(),
                new UserTokenPolicy { TokenType = UserTokenType.Anonymous },
                new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt },
                ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create()));

            // the authenticators are registered after the server started; poll until they are.
            AuthenticationResult result = AuthenticationResult.NotHandled;
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (result.Outcome == AuthenticationOutcome.NotHandled && DateTime.UtcNow < deadline)
            {
                result = await server.IdentityRegistry.AuthenticateAsync(context).ConfigureAwait(false);
                if (result.Outcome == AuthenticationOutcome.NotHandled)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }

            Assert.That(result.Outcome, Is.EqualTo(AuthenticationOutcome.Rejected));
            Assert.That(result.Error!.StatusCode, Is.EqualTo(StatusCodes.BadIdentityTokenRejected));
        }

        /// <summary>
        /// Verifies that disabling anonymous access without explicit UserTokenPolicies does not
        /// advertise the implicit Anonymous policy: endpoints list the user identity tokens the
        /// server accepts (Part 4 7.14, 7.41), here the UserName token of the default authenticator.
        /// </summary>
        [Test]
        public async Task HostedServiceDoesNotAdvertiseAnonymousWhenDisabledByDefaultsAsync()
        {
            RegistryCaptureServer.Reset();

            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    services.AddSingleton<IUserDatabase>(new LinqUserDatabase());
                    // the server binds the registered user management into its address space, so it must be a working one.
                    services.AddSingleton<IUserManagement>(sp => new Opc.Ua.Server.UserManagement.UserManagement(sp.GetRequiredService<IUserDatabase>()));
                    services.AddOpcUa()
                        .AddServer<RegistryCaptureServer>(o =>
                        {
                            ConfigureHostedOptions(o, "AnonymousNotAdvertised");
                            o.Identity.Defaults.EnableAnonymous = false;
                            o.Identity.Defaults.EnableUserNamePassword = true;
                            o.Identity.Defaults.EnableX509 = false;
                            o.Identity.Defaults.EnableJwt = false;
                        });
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);

            EndpointDescription[] endpoints = [.. RegistryCaptureServer.StartedInstance!.GetEndpoints()];
            Assert.That(endpoints, Is.Not.Empty);
            foreach (EndpointDescription endpoint in endpoints)
            {
                UserTokenPolicy[] policies = [.. endpoint.UserIdentityTokens];
                UserTokenType[] tokenTypes = [.. policies.Select(p => p.TokenType)];
                Assert.That(tokenTypes, Does.Not.Contain(UserTokenType.Anonymous));
                Assert.That(tokenTypes, Does.Contain(UserTokenType.UserName));
            }
        }

        /// <summary>
        /// Verifies that the budget registered through the fluent builder is the
        /// one the hosted server bounds incomplete messages with.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HostedServiceAppliesTheRegisteredChunkReassemblyBudgetAsync(bool explicitShare)
        {
            RegistryCaptureServer.Reset();
            const long maxBytes = 48L * 1024 * 1024;

            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    IOpcUaServerBuilder builder = services.AddOpcUa()
                        .AddServer<RegistryCaptureServer>(o => ConfigureHostedOptions(o, "ChunkReassemblyBudget"));
                    if (explicitShare)
                    {
                        builder.WithChunkReassemblyBudget(maxBytes, maxBytes / 4);
                    }
                    else
                    {
                        builder.WithChunkReassemblyBudget(maxBytes);
                    }
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);

            ChunkReassemblyBudget? budget = RegistryCaptureServer.StartedInstance?.ChunkReassemblyBudget;
            Assert.That(budget, Is.Not.Null);
            Assert.That(budget!.MaxBytes, Is.EqualTo(maxBytes));
            Assert.That(budget.MaxBytesWithoutSession, Is.EqualTo(maxBytes / (explicitShare ? 4 : 2)));
        }

        /// <summary>
        /// The host's rate-limit callback is not run when a rate limiter provider is
        /// registered: the registered provider is the one the server uses.
        /// </summary>
        [Test]
        public async Task ConfigureRateLimitsIsSkippedWhenAProviderIsRegisteredAsync()
        {
            RegistryCaptureServer.Reset();
            using var configured = new DefaultServerRateLimiterProvider(new ServerRateLimitOptions());
            bool rateLimitsConfigured = false;
            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton<IServerRateLimiterProvider>(configured);
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    services.AddOpcUa().AddServer<RegistryCaptureServer>(options =>
                    {
                        ConfigureHostedOptions(options, "RegisteredRateLimiter");
                        options.ConfigureRateLimits = _ => rateLimitsConfigured = true;
                    });
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);
            Assert.That(rateLimitsConfigured, Is.False);
            Assert.That(RegistryCaptureServer.StartedInstance!.RateLimiterProvider, Is.SameAs(configured));
        }

        [Test]
        public async Task HostedServiceAppliesTheRegisteredSessionBindingProviderAsync()
        {
            RegistryCaptureServer.Reset();
            IServerSessionBindingProvider configured = Mock.Of<IServerSessionBindingProvider>();
            await using HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton(configured);
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    services.AddOpcUa().AddServer<RegistryCaptureServer>(
                        options => ConfigureHostedOptions(options, "SessionBindings"));
                }).ConfigureAwait(false);

            Assert.That(
                await WaitForAsync(
                    () => RegistryCaptureServer.StartedServer != null,
                    TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                Is.True);
            Assert.That(RegistryCaptureServer.StartedInstance!.SessionBindingProvider, Is.SameAs(configured));
        }

        /// <summary>
        /// A failed server disposal detaches the lifecycle and can be retried by hosted-service disposal.
        /// </summary>
        [Test]
        public async Task FailedServerDisposalDetachesLifecycleAndRetainsServerForRetryAsync()
        {
            RetryDisposalServer.Reset();
            HostedServerFixture fixture = await HostedServerFixture.StartAsync(
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton<ITransportBindingRegistry>(TestTransportBindings.WithAllSchemes());
                    services.AddSingleton(new ServerComplexTypeOptions { Enabled = false });
                    services.AddOpcUa().AddServer<RetryDisposalServer>(
                        options => ConfigureHostedOptions(options, "RetryServerDisposal"));
                }).ConfigureAwait(false);
            INodeManagerLifecycle lifecycle = fixture.Services.GetRequiredService<INodeManagerLifecycle>();

            try
            {
                Assert.That(
                    await WaitForAsync(
                        () => RetryDisposalServer.StartedInstance is not null,
                        TimeSpan.FromSeconds(60)).ConfigureAwait(false),
                    Is.True);

                await fixture.StopAsync().ConfigureAwait(false);

                Assert.That(RetryDisposalServer.DisposeAttempts, Is.EqualTo(2));
                Assert.That(() => lifecycle.IsShuttingDown, Throws.InvalidOperationException);
            }
            finally
            {
                await fixture.DisposeAsync().ConfigureAwait(false);
            }

            Assert.That(RetryDisposalServer.DisposeAttempts, Is.EqualTo(3));
            Assert.That(() => lifecycle.IsShuttingDown, Throws.InvalidOperationException);
        }

        /// <summary>
        /// Verifies that the fluent builder rejects a budget that is not positive.
        /// </summary>
        [Test]
        public void WithChunkReassemblyBudgetRejectsABudgetThatIsNotPositive()
        {
            IOpcUaServerBuilder builder = new ServiceCollection().AddOpcUa().AddServer(_ => { });

            Assert.That(
                () => builder.WithChunkReassemblyBudget(0),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(
                () => ((IOpcUaServerBuilder)null!).WithChunkReassemblyBudget(1),
                Throws.ArgumentNullException);
        }

        [TestCase(0, 0)]
        [TestCase(1024, -1)]
        [TestCase(1024, 1025)]
        public void ExplicitChunkBudgetShareIsValidatedDuringRegistration(long maxBytes, long sessionlessBytes)
        {
            IOpcUaServerBuilder builder = new ServiceCollection().AddOpcUa().AddServer(_ => { });

            Assert.That(
                () => builder.WithChunkReassemblyBudget(maxBytes, sessionlessBytes),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        /// <summary>
        /// A server that hosts no push configuration starts when no KeyCredential push subject
        /// is registered.
        /// </summary>
        [Test]
        public async Task KeyCredentialPushBindingWithoutSubjectsNeedsNoPushConfigurationAsync()
        {
            var server = new Mock<IServerInternal>(MockBehavior.Strict);

            await Assert.ThatAsync(
                () => OpcUaServerHostedService.BindKeyCredentialPushAsync(server.Object, [], CancellationToken.None),
                Throws.Nothing).ConfigureAwait(false);
        }

        /// <summary>
        /// A registered subject binds to the push configuration, and fails clearly when the
        /// server hosts none.
        /// </summary>
        [Test]
        public async Task KeyCredentialPushBindingUsesPushConfigurationForRegisteredSubjectAsync()
        {
            var subject = new KeyCredentialPushSubject(Mock.Of<IKeyCredentialStore>());

            var withoutPush = new Mock<IServerInternal>();
            withoutPush.SetupGet(value => value.ServerConfiguration).Returns((IServerConfigurationService?)null);
            await Assert.ThatAsync(
                () => OpcUaServerHostedService.BindKeyCredentialPushAsync(
                    withoutPush.Object, [subject], CancellationToken.None),
                Throws.InvalidOperationException).ConfigureAwait(false);

            var push = new Mock<IServerConfigurationService>();
            push.Setup(value => value.BindKeyCredentialPushAsync(subject, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());
            var withPush = new Mock<IServerInternal>();
            withPush.SetupGet(value => value.ServerConfiguration).Returns(push.Object);
            await OpcUaServerHostedService.BindKeyCredentialPushAsync(
                withPush.Object, [subject], CancellationToken.None).ConfigureAwait(false);
            push.Verify(value => value.BindKeyCredentialPushAsync(subject, It.IsAny<CancellationToken>()), Times.Once);
        }

        private static void ConfigureHostedOptions(OpcUaServerOptions options, string applicationName)
        {
            string testRoot = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                nameof(OpcUaServerHostedServiceCoverageTests),
                applicationName,
                Guid.NewGuid().ToString("N"));
            options.ApplicationName = applicationName;
            options.ApplicationUri = "urn:localhost:" + applicationName;
            options.ProductUri = "urn:localhost:" + applicationName + ":product";
            options.PkiRoot = System.IO.Path.Combine(testRoot, "pki");
            options.AutoAcceptUntrustedCertificates = true;
            options.IncludeUnsecurePolicyNone = true;
            options.EndpointUrls.Clear();
            options.EndpointUrls.Add(
                "opc.tcp://localhost:" +
                GetAvailablePort().ToString(CultureInfo.InvariantCulture) +
                "/" +
                applicationName);
        }

        private static int GetAvailablePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            return condition();
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        /// <summary>
        /// A plain <see cref="StandardServer"/> (i.e. not a
        /// <see cref="StandardServer"/>) whose
        /// <c>CurrentInstance</c> is the stock <c>ServerInternalData</c>,
        /// which implements <see cref="IHistorianRegistryProvider"/> and
        /// <see cref="IAliasNameStoreRegistryProvider"/>. The hosted service
        /// stages both registries before this server's node managers start.
        /// </summary>
        [SuppressMessage(
            "Performance",
            "CA1812:Avoid uninstantiated internal classes",
            Justification = "Instantiated by the DI container through AddServer<TServer>.")]
        private sealed class RegistryCaptureServer : StandardServer
        {
            public RegistryCaptureServer(ITelemetryContext telemetry, TimeProvider timeProvider)
                : base(telemetry, timeProvider)
            {
                StartedInstance = this;
            }

            public static IServerInternal? StartedServer { get; private set; }

            public static RegistryCaptureServer? StartedInstance { get; private set; }

            public static void Reset()
            {
                StartedServer = null;
                StartedInstance = null;
                UsedStandardNodes = null;
            }

            /// <summary>
            /// Whether the server node manager took the nodes that the host created in advance.
            /// Null without such nodes.
            /// </summary>
            public static bool? UsedStandardNodes { get; private set; }

            protected override void OnServerStarted(IServerInternal server)
            {
                UsedStandardNodes = StandardNodes?.IsTaken;
                StartedServer = server;
                base.OnServerStarted(server);
            }
        }

        /// <summary>
        /// Fails to start before a node manager takes the namespace 0 nodes.
        /// </summary>
        [SuppressMessage(
            "Performance",
            "CA1812:Avoid uninstantiated internal classes",
            Justification = "Instantiated by the DI container through AddServer<TServer>.")]
        private sealed class FailingStartServer : StandardServer
        {
            public FailingStartServer(ITelemetryContext telemetry, TimeProvider timeProvider)
                : base(telemetry, timeProvider)
            {
            }

            public static StandardNodePreload? Nodes { get; private set; }

            public static void Reset()
            {
                Nodes = null;
            }

            protected override void OnServerStarting(ApplicationConfiguration configuration)
            {
                Nodes = StandardNodes;
                throw new InvalidOperationException("Injected start failure.");
            }
        }

        [SuppressMessage(
            "Performance",
            "CA1812:Avoid uninstantiated internal classes",
            Justification = "Instantiated by the DI container through AddServer<TServer>.")]
        private sealed class RetryDisposalServer : StandardServer
        {
            public RetryDisposalServer(ITelemetryContext telemetry, TimeProvider timeProvider)
                : base(telemetry, timeProvider)
            {
                StartedInstance = this;
            }

            public static RetryDisposalServer? StartedInstance { get; private set; }

            public static int DisposeAttempts => Volatile.Read(ref s_disposeAttempts);

            public static void Reset()
            {
                StartedInstance = null;
                Interlocked.Exchange(ref s_disposeAttempts, 0);
            }

            protected override ValueTask DisposeAsyncCore()
            {
                if (Interlocked.Increment(ref s_disposeAttempts) == 2)
                {
                    return new ValueTask(Task.FromException(
                        new InvalidOperationException("Injected disposal failure.")));
                }

                return base.DisposeAsyncCore();
            }

            private static int s_disposeAttempts;
        }

        /// <summary>
        /// Observes the injected lifecycle while the server reclaims its owned manager.
        /// </summary>
        /// <param name="server">The owning server.</param>
        /// <param name="configuration">The server configuration.</param>
        /// <param name="lifecycle">The injected hosted lifecycle.</param>
        private sealed class CleanupLifecycleNodeManager(
            IServerInternal server, ApplicationConfiguration configuration, INodeManagerLifecycle lifecycle)
            : AsyncCustomNodeManager(server.AsNodeProviderContext(), configuration, NullLogger.Instance, "urn:hosting:cleanup-lifecycle")
        {
            /// <summary>
            /// Gets the number of cleanup attempts.
            /// </summary>
            public int CleanupCalls { get; private set; }

            /// <summary>
            /// Gets whether cleanup observed the attached server's shutdown state.
            /// </summary>
            public bool CleanupObservedShutdown { get; private set; }

            /// <inheritdoc/>
            public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
            {
                CleanupCalls++;
                CleanupObservedShutdown = lifecycle.IsShuttingDown;
                await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private sealed class HostedServerFixture : IAsyncDisposable
        {
            private HostedServerFixture(ServiceProvider provider, IHostedService hostedService)
            {
                m_provider = provider;
                m_hostedService = hostedService;
            }

            public IServiceProvider Services => m_provider;

            public Task StopAsync()
            {
                return m_hostedService.StopAsync(CancellationToken.None);
            }

            public static async ValueTask<HostedServerFixture> StartAsync(
                Action<IServiceCollection> configureServices)
            {
                var services = new ServiceCollection();
                configureServices(services);
                ServiceProvider provider = services.BuildServiceProvider();
                IHostedService hostedService = provider.GetServices<IHostedService>().Single();
                try
                {
                    await hostedService.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    return new HostedServerFixture(provider, hostedService);
                }
                catch
                {
                    await provider.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            public async ValueTask DisposeAsync()
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await m_hostedService.StopAsync(cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    await m_provider.DisposeAsync().ConfigureAwait(false);
                }
            }

            private readonly ServiceProvider m_provider;
            private readonly IHostedService m_hostedService;
        }

        private sealed class CapturingLoggerProvider : ILoggerProvider
        {
            public ConcurrentBag<string> Messages { get; } = [];

            public ILogger CreateLogger(string categoryName)
            {
                return new CapturingLogger(Messages);
            }

            public void Dispose()
            {
            }
        }

        private sealed class CapturingLogger : ILogger
        {
            public CapturingLogger(ConcurrentBag<string> messages)
            {
                m_messages = messages;
            }

            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull
            {
                return NoopDisposable.Instance;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                m_messages.Add(formatter(state, exception));
            }

            private readonly ConcurrentBag<string> m_messages;
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
