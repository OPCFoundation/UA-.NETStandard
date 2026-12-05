// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

// This fixture intentionally exercises the obsolete synchronous
// StartService/Dispose compatibility wrappers as part of its coverage.
#pragma warning disable CS0618

namespace Opc.Ua.Client.Tests.ClientBuilder
{
    /// <summary>
    /// Unit tests for <see cref="ReverseConnectManager"/> public API:
    /// AddEndpoint overloads, RegisterWaitingConnection, UnregisterWaitingConnection,
    /// ClearWaitingConnections, StartService overloads and failure diagnostics,
    /// and Dispose lifecycle.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("ReverseConnect")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class ReverseConnectManagerTests
    {
        private static ITelemetryContext CreateTelemetry()
        {
            return NUnitTelemetryContext.Create();
        }

        private static ApplicationConfiguration CreateAppConfig(ITelemetryContext telemetry)
        {
            return new ApplicationConfiguration(telemetry)
            {
                ApplicationUri = "urn:test:client",
                ApplicationName = "Test",
                ClientConfiguration = new ClientConfiguration
                {
                    ReverseConnect = new ReverseConnectClientConfiguration()
                }
            };
        }

        private static Uri CreateListenerUri()
        {
            int port = ServerFixtureUtils.GetNextFreeIPPort();
            return new Uri(
                "opc.tcp://localhost:" +
                port.ToString(CultureInfo.InvariantCulture) +
                "/reverse");
        }

        [Test]
        public void Constructor_WithTelemetry_Succeeds()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(manager, Is.Not.Null);
        }

        [Test]
        public void Constructor_WithTelemetryAndTimeProvider_Succeeds()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry, TimeProvider.System);

            Assert.That(manager, Is.Not.Null);
        }

        [Test]
        public void Constructor_WithTelemetryAndNullTimeProvider_UsesSystemTime()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry, timeProvider: null);

            Assert.That(manager, Is.Not.Null);
        }

        [Test]
        public void TransportBindings_DefaultsToNull()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(manager.TransportBindings, Is.Null);
        }

        [Test]
        public void TransportBindings_CanBeAssigned()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var registry = DefaultTransportBindingRegistry.WithDefaultTcp();

            manager.TransportBindings = registry;

            Assert.That(manager.TransportBindings, Is.SameAs(registry));
        }

        [Test]
        public void AddEndpoint_NullUrl_ThrowsArgumentNullException()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(
                () => manager.AddEndpoint(null!),
                Throws.ArgumentNullException);
        }

        [Test]
        public void AddEndpoint_ValidTcpUrl_DoesNotThrow()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54321/reverse");

            // The listener is created here but does not bind until StartService.
            Assert.That(() => manager.AddEndpoint(uri), Throws.Nothing);
        }

        [Test]
        public void AddEndpointHostlessUrlThrowsBadTcpEndpointUrlInvalid()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp:///reverse");

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => manager.AddEndpoint(uri))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadTcpEndpointUrlInvalid));
            Assert.That(exception.Message, Does.Contain(uri.ToString()));
        }

        [Test]
        public void AddEndpointFactoryArgumentExceptionThrowsBadTcpEndpointUrlInvalid()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            var registry = new Mock<ITransportBindingRegistry>();
            registry
                .Setup(r => r.CreateListener("opc.test", telemetry))
                .Throws(new ArgumentException("Invalid listener."));
            using var manager = new ReverseConnectManager(telemetry)
            {
                TransportBindings = registry.Object
            };
            var uri = new Uri("opc.test://localhost:4840");

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => manager.AddEndpoint(uri))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadTcpEndpointUrlInvalid));
            Assert.That(exception.Message, Does.Contain(uri.ToString()));
        }

        [Test]
        public async Task AddEndpoint_AfterStartService_ThrowsBadInvalidState()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            // Start with an empty config so no listeners are opened.
            await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);

            Assert.That(
                () => manager.AddEndpoint(new Uri("opc.tcp://localhost:54321/")),
                Throws.TypeOf<ServiceResultException>()
                      .With.Property(nameof(ServiceResultException.StatusCode))
                           .EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public void AddEndpointWithConfig_NullUrl_ThrowsArgumentNullException()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(
                () => manager.AddEndpoint(null!, null),
                Throws.ArgumentNullException);
        }

        [Test]
        public void AddEndpointWithConfig_NullConfig_DoesNotThrow()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54322/reverse");

            Assert.That(() => manager.AddEndpoint(uri, null), Throws.Nothing);
        }

        [Test]
        public void AddEndpointWithConfig_WithConfiguration_DoesNotThrow()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54323/reverse");
            ApplicationConfiguration cfg = CreateAppConfig(telemetry);

            Assert.That(() => manager.AddEndpoint(uri, cfg), Throws.Nothing);
        }

        [Test]
        public async Task AddEndpointWithConfig_AfterStartService_ThrowsBadInvalidState()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);

            Assert.That(
                () => manager.AddEndpoint(new Uri("opc.tcp://localhost:54324/"), null),
                Throws.TypeOf<ServiceResultException>()
                      .With.Property(nameof(ServiceResultException.StatusCode))
                           .EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task StartServiceClientConfig_NullConfig_ThrowsArgumentNullException()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(
                async () => await manager.StartServiceAsync((ReverseConnectClientConfiguration)null!).ConfigureAwait(false),
                Throws.ArgumentNullException);
        }

        [Test]
        public async Task StartServiceClientConfig_EmptyConfig_Succeeds()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            // StartService with an empty configuration (no endpoints to open)
            // should succeed without trying to bind any network port.
            Assert.That(
                async () => await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false),
                Throws.Nothing);
        }

        [Test]
        public async Task StartServiceClientConfig_CalledTwice_ThrowsBadInvalidState()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);

            Assert.That(
                async () => await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                      .With.Property(nameof(ServiceResultException.StatusCode))
                           .EqualTo(StatusCodes.BadInvalidState));
        }

        [TestCase("not a uri")]
        [TestCase("opc.tcp:///reverse")]
        public async Task StartServiceClientConfigInvalidEndpointThrowsBadTcpEndpointUrlInvalid(
            string endpointUrl)
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var configuration = new ReverseConnectClientConfiguration
            {
                ClientEndpoints = new ArrayOf<ReverseConnectClientEndpoint>(
                new ReverseConnectClientEndpoint[]
                {
                    new ReverseConnectClientEndpoint
                    {
                        EndpointUrl = endpointUrl
                    }
                })
            };

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.StartServiceAsync(configuration).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadTcpEndpointUrlInvalid));
            Assert.That(exception.Message, Does.Contain(endpointUrl));
        }

        [Test]
        public async Task StartServiceClientConfigOccupiedPortThrowsBadNoCommunication()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            Uri listenerUrl = CreateListenerUri();
            using var firstManager = new ReverseConnectManager(telemetry);
            firstManager.AddEndpoint(listenerUrl);
            await firstManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);
            using var secondManager = new ReverseConnectManager(telemetry);
            secondManager.AddEndpoint(listenerUrl);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await secondManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(exception.Message, Does.Contain(listenerUrl.ToString()));
        }

        [Test]
        public async Task StartServiceClientConfigMultipleOccupiedPortsReportsAllEndpoints()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            Uri firstUrl = CreateListenerUri();
            Uri secondUrl;
            do
            {
                secondUrl = CreateListenerUri();
            } while (secondUrl.Port == firstUrl.Port);
            using var occupyingManager = new ReverseConnectManager(telemetry);
            occupyingManager.AddEndpoint(firstUrl);
            occupyingManager.AddEndpoint(secondUrl);
            await occupyingManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);
            using var failingManager = new ReverseConnectManager(telemetry);
            failingManager.AddEndpoint(firstUrl);
            failingManager.AddEndpoint(secondUrl);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await failingManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(exception.Message, Does.Contain(firstUrl.ToString()));
            Assert.That(exception.Message, Does.Contain(secondUrl.ToString()));
            Assert.That(exception.InnerException, Is.TypeOf<AggregateException>());
        }

        [Test]
        public async Task StartServiceClientConfigCreationFailureClosesStagedListeners()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            var listener = new Mock<ITransportListener>();
            listener
                .Setup(l => l.CloseAsync(It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            var factory = new Mock<ITransportListenerFactory>();
            factory.SetupGet(f => f.UriScheme).Returns("opc.first");
            factory
                .Setup(f => f.Create(telemetry))
                .Returns(listener.Object);
            var registry = new DefaultTransportBindingRegistry();
            registry.RegisterListenerFactory(factory.Object);
            using var manager = new ReverseConnectManager(telemetry)
            {
                TransportBindings = registry
            };
            var configuration = new ReverseConnectClientConfiguration
            {
                ClientEndpoints = new ArrayOf<ReverseConnectClientEndpoint>(
                new ReverseConnectClientEndpoint[]
                {
                    new ReverseConnectClientEndpoint
                    {
                        EndpointUrl = "opc.first://localhost:4840"
                    },
                    new ReverseConnectClientEndpoint
                    {
                        EndpointUrl = "opc.missing://localhost:4840"
                    }
                })
            };

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.StartServiceAsync(configuration).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadProtocolVersionUnsupported));
            listener.Verify(
                l => l.CloseAsync(It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Test]
        public async Task StartServiceAppConfig_NullConfig_ThrowsArgumentNullException()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(
                async () => await manager.StartServiceAsync((ApplicationConfiguration)null!).ConfigureAwait(false),
                Throws.ArgumentNullException);
        }

        [Test]
        public async Task StartServiceAppConfig_ValidEmptyConfig_Succeeds()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            ApplicationConfiguration cfg = CreateAppConfig(telemetry);

            Assert.That(async () => await manager.StartServiceAsync(cfg).ConfigureAwait(false), Throws.Nothing);
        }

        [Test]
        public async Task StartServiceAppConfig_CalledTwice_ThrowsBadInvalidState()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            ApplicationConfiguration cfg = CreateAppConfig(telemetry);

            await manager.StartServiceAsync(cfg).ConfigureAwait(false);

            Assert.That(
                async () => await manager.StartServiceAsync(cfg).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                      .With.Property(nameof(ServiceResultException.StatusCode))
                           .EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task StartServiceAppConfigInvalidEndpointThrowsBadTcpEndpointUrlInvalid()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            ApplicationConfiguration configuration = CreateAppConfig(telemetry);
            configuration.ClientConfiguration!.ReverseConnect!.ClientEndpoints =
                new ArrayOf<ReverseConnectClientEndpoint>(
                new ReverseConnectClientEndpoint[]
                {
                    new ReverseConnectClientEndpoint
                    {
                        EndpointUrl = "not a uri"
                    }
                });

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.StartServiceAsync(configuration).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadTcpEndpointUrlInvalid));
            Assert.That(
                async () => await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false),
                Throws.Nothing);
        }

        [Test]
        public async Task StartServiceAppConfigFailureRollsBackOpenedListeners()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            Uri occupiedUrl = CreateListenerUri();
            using var firstManager = new ReverseConnectManager(telemetry);
            firstManager.AddEndpoint(occupiedUrl);
            await firstManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);
            Uri availableUrl = CreateListenerUri();
            using var failingManager = new ReverseConnectManager(telemetry);
            failingManager.AddEndpoint(availableUrl);
            failingManager.AddEndpoint(occupiedUrl);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await failingManager.StartServiceAsync(CreateAppConfig(telemetry)).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(exception.Message, Does.Contain(occupiedUrl.ToString()));

            using var retryManager = new ReverseConnectManager(telemetry);
            retryManager.AddEndpoint(availableUrl);
            Assert.That(
                async () => await retryManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false),
                Throws.Nothing);
        }

        [Test]
        public async Task StartServiceAppConfigWatcherFailureDoesNotBindListener()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            Uri listenerUrl = CreateListenerUri();
            using var failingManager = new ReverseConnectManager(telemetry);
            failingManager.AddEndpoint(listenerUrl);
            ApplicationConfiguration configuration = CreateAppConfig(telemetry);
            string sourceFilePath = Path.Combine(
                Path.GetTempPath(),
                Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                "missing.config.xml");
            typeof(ApplicationConfiguration)
                .GetProperty(nameof(ApplicationConfiguration.SourceFilePath))!
                .SetValue(configuration, sourceFilePath);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await failingManager.StartServiceAsync(configuration).ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));

            using var retryManager = new ReverseConnectManager(telemetry);
            retryManager.AddEndpoint(listenerUrl);
            Assert.That(
                async () => await retryManager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false),
                Throws.Nothing);
        }

        [Test]
        public async Task DisposeAfterStartWithSourceFileDisposesWatcher()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            string sourceFilePath = Path.GetTempFileName();
            try
            {
                using var manager = new ReverseConnectManager(telemetry);
                ApplicationConfiguration configuration = CreateAppConfig(telemetry);
                typeof(ApplicationConfiguration)
                    .GetProperty(nameof(ApplicationConfiguration.SourceFilePath))!
                    .SetValue(configuration, sourceFilePath);

                Assert.That(async () => await manager.StartServiceAsync(configuration).ConfigureAwait(false), Throws.Nothing);
            }
            finally
            {
                File.Delete(sourceFilePath);
            }
        }

        [Test]
        public void RegisterWaitingConnection_NullUrl_ThrowsArgumentNullException()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(
                () => manager.RegisterWaitingConnectionAsync(
                    null!,
                    null,
                    (_, _) => { },
                    ReverseConnectManager.ReverseConnectStrategy.Once),
                Throws.ArgumentNullException);
        }

        [Test]
        public async Task RegisterWaitingConnection_ValidArgs_ReturnsNonZeroHashCode()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54325/");

            int hashCode = await manager.RegisterWaitingConnectionAsync(
                uri,
                null,
                (_, _) => { },
                ReverseConnectManager.ReverseConnectStrategy.Once).ConfigureAwait(false);

            Assert.That(hashCode, Is.Not.Zero);
        }

        [Test]
        public async Task RegisterAndUnregisterWaitingConnection_RoundTrip()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54326/");

            int hashCode = await manager.RegisterWaitingConnectionAsync(
                uri,
                "urn:server:test",
                (_, _) => { },
                ReverseConnectManager.ReverseConnectStrategy.Always).ConfigureAwait(false);

            // Unregistering a known hash should not throw.
            Assert.That(() => manager.UnregisterWaitingConnection(hashCode), Throws.Nothing);
        }

        /// <summary>
        /// Undefined is documented to default to Once; it must not behave as
        /// Always (L8-1).
        /// </summary>
        [TestCase(ReverseConnectManager.ReverseConnectStrategy.Undefined,
            ReverseConnectManager.ReverseConnectStrategy.Once)]
        [TestCase(ReverseConnectManager.ReverseConnectStrategy.Any,
            ReverseConnectManager.ReverseConnectStrategy.AnyOnce)]
        [TestCase(ReverseConnectManager.ReverseConnectStrategy.Always,
            ReverseConnectManager.ReverseConnectStrategy.Always)]
        public async Task RegisterWaitingConnection_UndefinedStrategy_DefaultsToOnce(
            ReverseConnectManager.ReverseConnectStrategy requested,
            ReverseConnectManager.ReverseConnectStrategy expected)
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            await manager.RegisterWaitingConnectionAsync(
                new Uri("opc.tcp://localhost:54329/"),
                null,
                (_, _) => { },
                requested).ConfigureAwait(false);

            FieldInfo registrationsField = typeof(ReverseConnectManager).GetField(
                "m_registrations",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            var registrations = (IList)registrationsField.GetValue(manager)!;
            Assert.That(registrations, Has.Count.EqualTo(1));
            object registration = registrations[0]!;
            object strategy = registration.GetType()
                .GetField("ReverseConnectStrategy")!
                .GetValue(registration)!;
            Assert.That(strategy, Is.EqualTo(expected));
        }

        /// <summary>
        /// Re-adding an endpoint disposes the host it replaces (L8-2).
        /// </summary>
        [Test]
        public async Task AddEndpoint_SameUrlTwice_DisposesReplacedHostAsync()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54330/");

            manager.AddEndpoint(uri);
            ReverseConnectHost first = GetManualHost(manager, uri);
            Assert.That(first.HasListener, Is.True);

            manager.AddEndpoint(uri);
            ReverseConnectHost second = GetManualHost(manager, uri);

            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second.HasListener, Is.True);
            for (int ii = 0; ii < 100 && first.HasListener; ii++)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
            Assert.That(first.HasListener, Is.False, "The replaced host must be disposed.");
        }

        private static ReverseConnectHost GetManualHost(ReverseConnectManager manager, Uri uri)
        {
            FieldInfo endpointsField = typeof(ReverseConnectManager).GetField(
                "m_manualEndpoints",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            var endpoints = (IDictionary)endpointsField.GetValue(manager)!;
            object info = endpoints[uri]!;
            return (ReverseConnectHost)info.GetType()
                .GetField("ReverseConnectHost")!
                .GetValue(info)!;
        }

        [Test]
        public void UnregisterWaitingConnection_UnknownHashCode_DoesNotThrow()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(
                () => manager.UnregisterWaitingConnection(999999),
                Throws.Nothing);
        }

        [Test]
        public async Task RegisterWaitingConnection_MultipleRegistrations_AllReturnDistinctHashCodes()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54327/");

            int hc1 = await manager.RegisterWaitingConnectionAsync(
                uri, null, (_, _) => { }, ReverseConnectManager.ReverseConnectStrategy.Once).ConfigureAwait(false);
            int hc2 = await manager.RegisterWaitingConnectionAsync(
                uri, null, (_, _) => { }, ReverseConnectManager.ReverseConnectStrategy.AnyOnce).ConfigureAwait(false);

            Assert.That(hc1, Is.Not.EqualTo(hc2));
        }

        [Test]
        public async Task ClearWaitingConnections_RemovesAll()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            var uri = new Uri("opc.tcp://localhost:54328/");

            await manager.RegisterWaitingConnectionAsync(
                uri, null, (_, _) => { }, ReverseConnectManager.ReverseConnectStrategy.Once).ConfigureAwait(false);
            await manager.RegisterWaitingConnectionAsync(
                uri, null, (_, _) => { }, ReverseConnectManager.ReverseConnectStrategy.Always).ConfigureAwait(false);

            Assert.That(manager.ClearWaitingConnections, Throws.Nothing);
        }

        [Test]
        public void ClearWaitingConnections_OnEmptyManager_DoesNotThrow()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);

            Assert.That(manager.ClearWaitingConnections, Throws.Nothing);
        }

        [Test]
        public void DefaultWaitTimeout_Is20000Ms()
        {
            Assert.That(ReverseConnectManager.DefaultWaitTimeout, Is.EqualTo(20000));
        }

        [Test]
        public void Dispose_CanBeCalledOnNewManager()
        {
            ITelemetryContext telemetry = CreateTelemetry();
#pragma warning disable CA2000 // Intentionally testing Dispose() directly — not using `using`
            var manager = new ReverseConnectManager(telemetry);
#pragma warning restore CA2000
            Assert.That(manager.Dispose, Throws.Nothing);
        }

        [Test]
        public async Task Dispose_CanBeCalledAfterStartService()
        {
            ITelemetryContext telemetry = CreateTelemetry();
#pragma warning disable CA2000 // Intentionally testing Dispose() directly — not using `using`
            var manager = new ReverseConnectManager(telemetry);
#pragma warning restore CA2000
            await manager.StartServiceAsync(new ReverseConnectClientConfiguration()).ConfigureAwait(false);
            Assert.That(manager.Dispose, Throws.Nothing);
        }

        [Test]
        public void Dispose_CanBeCalledMultipleTimes()
        {
            ITelemetryContext telemetry = CreateTelemetry();
#pragma warning disable CA2000 // Intentionally testing double-Dispose: not using `using`
            var manager = new ReverseConnectManager(telemetry);
#pragma warning restore CA2000
            manager.Dispose();

            // A second Dispose must not throw.
            Assert.That(manager.Dispose, Throws.Nothing);
        }

        [Test]
        public async Task WaitForConnectionAsync_Cancelled_ThrowsServiceResultException()
        {
            ITelemetryContext telemetry = CreateTelemetry();
            using var manager = new ReverseConnectManager(telemetry);
            using var cts = new CancellationTokenSource(millisecondsDelay: 100);
            var uri = new Uri("opc.tcp://localhost:54329/");

            try
            {
                await manager.WaitForConnectionAsync(uri, null, cts.Token)
                    .ConfigureAwait(false);

                Assert.Fail("Expected ServiceResultException or OperationCanceledException.");
            }
            catch (ServiceResultException sre)
            {
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadTimeout));
            }
            catch (OperationCanceledException)
            {
                // Also acceptable — cancellation propagated before the timeout path.
            }
        }
    }
}
