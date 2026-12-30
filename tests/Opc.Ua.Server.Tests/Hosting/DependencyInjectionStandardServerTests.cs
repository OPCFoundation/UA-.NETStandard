// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Hosting
{
    [TestFixture]
    [Category("Hosting")]
    [Parallelizable]
    public class DependencyInjectionStandardServerTests
    {
        /// <summary>
        /// A monitored item queue factory resolved from the container is owned by the
        /// container, so the server must not dispose it on stop (restart or a second
        /// server from the same container would otherwise receive a disposed factory).
        /// </summary>
        [Test]
        public void ContainerMonitoredItemQueueFactoryIsNotOwnedByTheServer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var containerFactory = new MonitoredItemQueueFactory(telemetry);
            var services = new ServiceCollection();
            services.AddSingleton<IMonitoredItemQueueFactory>(containerFactory);
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.UseServices(provider);

            IMonitoredItemQueueFactory resolved = server.ComponentResolver.CreateMonitoredItemQueueFactory(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration(), out bool owned);

            Assert.That(resolved, Is.SameAs(containerFactory));
            Assert.That(owned, Is.False);
        }

        /// <summary>
        /// A factory registered on the server creates a queue factory the server owns.
        /// </summary>
        [Test]
        public void ComponentFactoryMonitoredItemQueueFactoryIsOwnedByTheServer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var createdFactory = new MonitoredItemQueueFactory(telemetry);
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.Services.AddComponent<IMonitoredItemQueueFactory>((_, _) => createdFactory);

            IMonitoredItemQueueFactory resolved = server.ComponentResolver.CreateMonitoredItemQueueFactory(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration(), out bool owned);

            Assert.That(resolved, Is.SameAs(createdFactory));
            Assert.That(owned, Is.True);
        }

        /// <summary>
        /// A queue factory supplied through the legacy property stays owned by the caller.
        /// </summary>
        [Test]
        public void PropertyMonitoredItemQueueFactoryIsNotOwnedByTheServer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var suppliedFactory = new MonitoredItemQueueFactory(telemetry);
            using var server = new StandardServer(telemetry, TimeProvider.System)
            {
                MonitoredItemQueueFactory = suppliedFactory
            };

            IMonitoredItemQueueFactory resolved = server.ComponentResolver.CreateMonitoredItemQueueFactory(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration(), out bool owned);

            Assert.That(resolved, Is.SameAs(suppliedFactory));
            Assert.That(owned, Is.False);
        }

        /// <summary>
        /// A component registered on the server wins over the host container.
        /// </summary>
        [Test]
        public void ServerRegistrationWinsOverTheHostContainer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var containerFactory = new MonitoredItemQueueFactory(telemetry);
            using var localFactory = new MonitoredItemQueueFactory(telemetry);
            var services = new ServiceCollection();
            services.AddSingleton<IMonitoredItemQueueFactory>(containerFactory);
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.UseServices(provider);
            server.Services.AddSingleton<IMonitoredItemQueueFactory>(localFactory);

            IMonitoredItemQueueFactory resolved = server.ComponentResolver.CreateMonitoredItemQueueFactory(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration(), out bool owned);

            Assert.That(resolved, Is.SameAs(localFactory));
            Assert.That(owned, Is.False);
        }

        /// <summary>
        /// A server accepts the same host provider twice but refuses a second one.
        /// </summary>
        [Test]
        public void UseServicesRejectsASecondProvider()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using ServiceProvider first = new ServiceCollection().BuildServiceProvider();
            using ServiceProvider second = new ServiceCollection().BuildServiceProvider();
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.UseServices(first);

            Assert.That(() => server.UseServices(first), Throws.Nothing);
            Assert.That(() => server.UseServices(second), Throws.InvalidOperationException);
        }

        /// <summary>
        /// A session manager registered on the server wins over a component factory in
        /// the host container: each level is tried in full before the next.
        /// </summary>
        [Test]
        public void ServerSessionManagerWinsOverAHostComponentFactory()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            ISessionManager local = CreateTestSessionManager();
            bool hostFactoryCalled = false;
            var services = new ServiceCollection();
            services.AddOpcUa().AddServer(static _ => { }).AddServerComponent<ISessionManager>((_, _, _) =>
            {
                hostFactoryCalled = true;
                return CreateTestSessionManager();
            });
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.UseServices(provider);
            server.Services.AddSingleton(local);

            ISessionManager resolved = server.ComponentResolver.CreateSessionManager(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration());

            Assert.That(resolved, Is.SameAs(local));
            Assert.That(hostFactoryCalled, Is.False);
        }

        /// <summary>
        /// A session manager factory registered on the server wins over a session manager
        /// instance in the host container.
        /// </summary>
        [Test]
        public void ServerSessionManagerFactoryWinsOverAHostSessionManager()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            SessionManager created = CreateTestSessionManager();
            var factory = new Mock<ISessionManagerFactory>();
            factory.Setup(f => f.Create(
                    It.IsAny<IServerInternal>(),
                    It.IsAny<ApplicationConfiguration>(),
                    It.IsAny<TimeProvider>(),
                    It.IsAny<Func<string, Opc.Ua.Security.Certificates.Certificate?>>()))
                .Returns(created);
            var services = new ServiceCollection();
            services.AddSingleton<ISessionManager>(CreateTestSessionManager());
            using ServiceProvider provider = services.BuildServiceProvider();
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.UseServices(provider);
            server.Services.AddSingleton(factory.Object);

            ISessionManager resolved = server.ComponentResolver.CreateSessionManager(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration());

            Assert.That(resolved, Is.SameAs(created));
        }

        /// <summary>
        /// A registered resource manager stays owned by the caller; one a factory creates
        /// is owned by the server.
        /// </summary>
        [Test]
        public void RegisteredResourceManagerIsNotOwnedByTheServer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration();
            using var registered = new ResourceManager(configuration);
            using var created = new ResourceManager(configuration);
            using var registeringServer = new StandardServer(telemetry, TimeProvider.System);
            registeringServer.Services.AddSingleton(registered);
            using var factoryServer = new StandardServer(telemetry, TimeProvider.System);
            factoryServer.Services.AddComponent<ResourceManager>((_, _) => created);

            ResourceManager fromInstance = registeringServer.ComponentResolver.CreateResourceManager(
                Mock.Of<IServerInternal>(), configuration, out bool instanceOwned);
            ResourceManager fromFactory = factoryServer.ComponentResolver.CreateResourceManager(
                Mock.Of<IServerInternal>(), configuration, out bool factoryOwned);

            Assert.That(fromInstance, Is.SameAs(registered));
            Assert.That(instanceOwned, Is.False);
            Assert.That(fromFactory, Is.SameAs(created));
            Assert.That(factoryOwned, Is.True);
        }

        /// <summary>
        /// The server internals dispose a component a factory created once, after the
        /// managers, and keep a borrowed resource manager.
        /// </summary>
        [Test]
        public async Task OwnedComponentsAreDisposedAndBorrowedResourceManagerIsKeptAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:owned-components",
                ApplicationName = "Owned components",
                ServerConfiguration = new ServerConfiguration(),
                SecurityConfiguration = new SecurityConfiguration(),
                TransportQuotas = new TransportQuotas()
            };
            using var borrowed = new CountingResourceManager(configuration);
            var owned = new Mock<IDisposable>();
            var notDisposable = new object();
            var data = new ServerInternalData(
                new ServerProperties(), configuration, ServiceMessageContext.Create(telemetry));
            data.BindRequestManagers(borrowed, new RequestManager(data), ownsResourceManager: false);
            data.AddOwnedComponent(owned.Object);
            data.AddOwnedComponent(owned.Object);
            data.AddOwnedComponent(notDisposable);

            await data.DisposeAsync().ConfigureAwait(false);

            owned.Verify(component => component.Dispose(), Times.Once);
            Assert.That(borrowed.DisposeCount, Is.Zero);
        }

        /// <summary>
        /// A reverse connect component first used after the server was disposed is
        /// disposed too: adding a connection starts no timer.
        /// </summary>
        [Test]
        public async Task ReverseConnectFirstUsedAfterDisposalStartsNoTimerAsync()
        {
            var timeProvider = new CountingTimeProvider();
            var server = new StandardServer(NUnitTelemetryContext.Create(isServer: true), timeProvider);
            await server.DisposeAsync().ConfigureAwait(false);
            int timersBefore = timeProvider.TimerCount;

            server.ReverseConnect.AddReverseConnection(new Uri("opc.tcp://localhost:4840"));

            Assert.That(timeProvider.TimerCount, Is.EqualTo(timersBefore));
        }

        /// <summary>
        /// A reverse connect component used before disposal is disposed with the server:
        /// a later connection starts no timer.
        /// </summary>
        [Test]
        public async Task ReverseConnectUsedBeforeDisposalStartsNoTimerAfterwardsAsync()
        {
            var timeProvider = new CountingTimeProvider();
            var server = new StandardServer(NUnitTelemetryContext.Create(isServer: true), timeProvider);
            IReverseConnectService reverseConnect = server.ReverseConnect;
            await server.DisposeAsync().ConfigureAwait(false);
            int timersBefore = timeProvider.TimerCount;

            reverseConnect.AddReverseConnection(new Uri("opc.tcp://localhost:4840"));

            Assert.That(server.ReverseConnect, Is.SameAs(reverseConnect));
            Assert.That(timeProvider.TimerCount, Is.EqualTo(timersBefore));
        }

        /// <summary>
        /// A manager that fails to dispose does not keep the owned components alive:
        /// they are still disposed and the failure is reported.
        /// </summary>
        [Test]
        public async Task OwnedComponentsAreDisposedWhenAManagerDisposalFailsAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:owned-components-failure",
                ApplicationName = "Owned components failure",
                ServerConfiguration = new ServerConfiguration(),
                SecurityConfiguration = new SecurityConfiguration(),
                TransportQuotas = new TransportQuotas()
            };
            var sessions = new Mock<ISessionManager>();
            sessions.As<IDisposable>().Setup(manager => manager.Dispose()).Throws(new InvalidOperationException("session"));
            var subscriptions = new Mock<ISubscriptionManager>();
            subscriptions.As<IDisposable>();
            var owned = new Mock<IDisposable>();
            var data = new ServerInternalData(
                new ServerProperties(), configuration, ServiceMessageContext.Create(telemetry));
            data.SetSessionManager(sessions.Object, subscriptions.Object);
            data.AddOwnedComponent(owned.Object);

            AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(
                async () => await data.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(failure!.InnerExceptions, Has.Some.Message.EqualTo("session"));
            subscriptions.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Once);
            owned.Verify(component => component.Dispose(), Times.Once);
        }

        /// <summary>
        /// A role manager that fails to dispose does not keep the owned components alive.
        /// </summary>
        [Test]
        public async Task OwnedComponentsAreDisposedWhenTheRoleManagerDisposalFailsAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:owned-components-role-failure",
                ApplicationName = "Owned components role failure",
                ServerConfiguration = new ServerConfiguration(),
                SecurityConfiguration = new SecurityConfiguration(),
                TransportQuotas = new TransportQuotas()
            };
            var roles = new Mock<IRoleManager>();
            roles.As<IDisposable>().Setup(manager => manager.Dispose()).Throws(new InvalidOperationException("roles"));
            var owned = new Mock<IDisposable>();
            var data = new ServerInternalData(
                new ServerProperties(), configuration, ServiceMessageContext.Create(telemetry));
            data.SetRoleManager(roles.Object);
            data.AddOwnedComponent(owned.Object);

            AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(
                async () => await data.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(failure!.InnerExceptions, Has.Some.Message.EqualTo("roles"));
            owned.Verify(component => component.Dispose(), Times.Once);
        }

        /// <summary>
        /// Registered session, subscription and role managers stay with their owner:
        /// the server internals do not dispose them.
        /// </summary>
        [Test]
        public async Task RegisteredManagersAreNotDisposedAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:registered-managers",
                ApplicationName = "Registered managers",
                ServerConfiguration = new ServerConfiguration(),
                SecurityConfiguration = new SecurityConfiguration(),
                TransportQuotas = new TransportQuotas()
            };
            var sessions = new Mock<ISessionManager>();
            sessions.As<IDisposable>();
            var subscriptions = new Mock<ISubscriptionManager>();
            subscriptions.As<IDisposable>();
            var roles = new Mock<IRoleManager>();
            Mock<IDisposable> disposableRoles = roles.As<IDisposable>();
            var data = new ServerInternalData(
                new ServerProperties(), configuration, ServiceMessageContext.Create(telemetry));
            data.BindSessionManager(sessions.Object, ownsSessionManager: false);
            data.SetSessionManager(sessions.Object, subscriptions.Object, ownsSubscriptionManager: false);
            data.SetRoleManager(roles.Object, ownsRoleManager: false);

            await data.DisposeAsync().ConfigureAwait(false);

            sessions.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Never);
            subscriptions.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Never);
            disposableRoles.Verify(manager => manager.Dispose(), Times.Never);
        }

        /// <summary>
        /// An owned resource manager that fails to dispose does not keep the owned
        /// components or the managers alive.
        /// </summary>
        [Test]
        public async Task OwnedComponentsAreDisposedWhenTheResourceManagerDisposalFailsAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:owned-components-resource-failure",
                ApplicationName = "Owned components resource failure",
                ServerConfiguration = new ServerConfiguration(),
                SecurityConfiguration = new SecurityConfiguration(),
                TransportQuotas = new TransportQuotas()
            };
            var resources = new CountingResourceManager(configuration) { ThrowOnDispose = true };
            var sessions = new Mock<ISessionManager>();
            sessions.As<IDisposable>();
            var subscriptions = new Mock<ISubscriptionManager>();
            subscriptions.As<IDisposable>();
            var owned = new Mock<IDisposable>();
            var data = new ServerInternalData(
                new ServerProperties(), configuration, ServiceMessageContext.Create(telemetry));
            data.BindRequestManagers(resources, new RequestManager(data), ownsResourceManager: true);
            data.SetSessionManager(sessions.Object, subscriptions.Object);
            data.AddOwnedComponent(owned.Object);

            AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(
                async () => await data.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(failure!.InnerExceptions, Has.Some.Message.EqualTo("resources"));
            sessions.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Once);
            subscriptions.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Once);
            owned.Verify(component => component.Dispose(), Times.Once);
        }

        /// <summary>
        /// A registered session manager loses the session count handlers of the
        /// disposed internals, so a later start does not keep them.
        /// </summary>
        [Test]
        public async Task RegisteredSessionManagerHandlersAreDetachedOnDisposalAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:registered-session-handlers",
                ApplicationName = "Registered session handlers",
                ServerConfiguration = new ServerConfiguration(),
                SecurityConfiguration = new SecurityConfiguration(),
                TransportQuotas = new TransportQuotas()
            };
            var sessions = new Mock<ISessionManager>();
            sessions.As<IDisposable>();
            sessions.SetupAdd(manager => manager.SessionCreated += It.IsAny<SessionEventHandler>());
            sessions.SetupRemove(manager => manager.SessionCreated -= It.IsAny<SessionEventHandler>());
            sessions.SetupAdd(manager => manager.SessionClosing += It.IsAny<SessionEventHandler>());
            sessions.SetupRemove(manager => manager.SessionClosing -= It.IsAny<SessionEventHandler>());
            var data = new ServerInternalData(
                new ServerProperties(), configuration, ServiceMessageContext.Create(telemetry));
            data.BindSessionManager(sessions.Object, ownsSessionManager: false);

            await data.DisposeAsync().ConfigureAwait(false);

            sessions.VerifyRemove(
                manager => manager.SessionCreated -= It.IsAny<SessionEventHandler>(), Times.Once);
            sessions.VerifyRemove(
                manager => manager.SessionClosing -= It.IsAny<SessionEventHandler>(), Times.Once);
            sessions.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Never);
        }

        /// <summary>
        /// A registered session manager is not owned; one a factory creates is.
        /// </summary>
        [Test]
        public void RegisteredSessionManagerIsNotOwnedByTheServer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            ISessionManager registered = CreateTestSessionManager();
            ISessionManager created = CreateTestSessionManager();
            using var registeringServer = new StandardServer(telemetry, TimeProvider.System);
            registeringServer.Services.AddSingleton(registered);
            using var factoryServer = new StandardServer(telemetry, TimeProvider.System);
            factoryServer.Services.AddComponent<ISessionManager>((_, _) => created);

            ISessionManager fromInstance = registeringServer.ComponentResolver.CreateSessionManager(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration(), out bool instanceOwned);
            ISessionManager fromFactory = factoryServer.ComponentResolver.CreateSessionManager(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration(), out bool factoryOwned);

            Assert.That(fromInstance, Is.SameAs(registered));
            Assert.That(instanceOwned, Is.False);
            Assert.That(fromFactory, Is.SameAs(created));
            Assert.That(factoryOwned, Is.True);
        }

        /// <summary>
        /// A session manager that does not derive from SessionManager is refused at startup.
        /// </summary>
        [Test]
        public void SessionManagerOfAnotherTypeIsRefused()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var server = new StandardServer(telemetry, TimeProvider.System);
            server.Services.AddSingleton(Mock.Of<ISessionManager>());

            ServiceResultException error = Assert.Throws<ServiceResultException>(() => server.ComponentResolver.CreateSessionManager(
                Mock.Of<IServerInternal>(), new ApplicationConfiguration()))!;

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
        }

        /// <summary>
        /// A subscription manager that does not derive from SubscriptionManager is refused at
        /// startup; a registered instance stays with its owner.
        /// </summary>
        [Test]
        public async Task SubscriptionManagerOfAnotherTypeIsRefusedAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var server = new StandardServer(telemetry, TimeProvider.System);
            var registered = new Mock<ISubscriptionManager>();
            registered.As<IDisposable>();
            server.Services.AddSingleton(registered.Object);

            ServiceResultException error = await RefuseSubscriptionManagerAsync(server).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            registered.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Never);
        }

        /// <summary>
        /// A subscription manager of another type that a registered factory created is
        /// disposed when startup refuses it.
        /// </summary>
        [Test]
        public async Task SubscriptionManagerOfAnotherTypeFromAFactoryIsDisposedAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var server = new StandardServer(telemetry, TimeProvider.System);
            var created = new Mock<ISubscriptionManager>();
            created.As<IDisposable>();
            server.Services.AddComponent<ISubscriptionManager>((_, _) => created.Object);

            ServiceResultException error = await RefuseSubscriptionManagerAsync(server).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            created.As<IDisposable>().Verify(manager => manager.Dispose(), Times.Once);
        }

        /// <summary>
        /// A refused subscription manager that a registered factory created and that is only
        /// asynchronously disposable is disposed asynchronously.
        /// </summary>
        [Test]
        public async Task SubscriptionManagerOfAnotherTypeThatIsOnlyAsyncDisposableIsDisposedAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var server = new StandardServer(telemetry, TimeProvider.System);
            var created = new Mock<ISubscriptionManager>();
            created.As<IAsyncDisposable>().Setup(manager => manager.DisposeAsync()).Returns(default(ValueTask));
            server.Services.AddComponent<ISubscriptionManager>((_, _) => created.Object);

            ServiceResultException error = await RefuseSubscriptionManagerAsync(server).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            created.As<IAsyncDisposable>().Verify(manager => manager.DisposeAsync(), Times.Once);
        }

        /// <summary>
        /// The asynchronous disposal of a refused subscription manager is awaited: a disposer
        /// that suspends has finished before startup reports the configuration error.
        /// </summary>
        [Test]
        public async Task SubscriptionManagerOfAnotherTypeWithASuspendingDisposerIsAwaitedAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            using var server = new StandardServer(telemetry, TimeProvider.System);
            bool disposed = false;
            var created = new Mock<ISubscriptionManager>();
            created.As<IAsyncDisposable>().Setup(manager => manager.DisposeAsync()).Returns(() => new ValueTask(
                SuspendThenDisposeAsync()));
            server.Services.AddComponent<ISubscriptionManager>((_, _) => created.Object);

            ServiceResultException error = await RefuseSubscriptionManagerAsync(server).ConfigureAwait(false);

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(disposed, Is.True);

            async Task SuspendThenDisposeAsync()
            {
                await Task.Delay(10).ConfigureAwait(false);
                disposed = true;
            }
        }

        private static async Task<ServiceResultException> RefuseSubscriptionManagerAsync(StandardServer server)
        {
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await server.ComponentResolver.CreateSubscriptionManagerAsync(
                    Mock.Of<IServerInternal>(),
                    new ApplicationConfiguration()).ConfigureAwait(false)).ConfigureAwait(false);
            return error!;
        }

        private static SessionManager CreateTestSessionManager()
        {
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.SetupGet(s => s.Telemetry).Returns(NUnitTelemetryContext.Create(isServer: true));
            server.SetupGet(s => s.NamespaceUris).Returns(new NamespaceTable());
            return new SessionManager(
                server.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() });
        }

        /// <summary>
        /// A reverse connect component first used after the server stopped starts
        /// stopped: adding a connection starts no timer.
        /// </summary>
        [Test]
        public async Task ReverseConnectFirstUsedAfterStopStartsNoTimerAsync()
        {
            var timeProvider = new CountingTimeProvider();
            await using var server = new StoppableServer(timeProvider);
            await server.SignalStoppingAsync().ConfigureAwait(false);
            int timersBefore = timeProvider.TimerCount;

            server.ReverseConnect.AddReverseConnection(new Uri("opc.tcp://localhost:4840"));

            Assert.That(timeProvider.TimerCount, Is.EqualTo(timersBefore));
        }

        /// <summary>
        /// Keyed services resolve from the host, so resource callbacks that use them keep
        /// working with the server's services.
        /// </summary>
        [Test]
        public void KeyedServicesResolveFromTheHost()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(isServer: true);
            var keyed = new object();
            var services = new ServiceCollection();
            services.AddKeyedSingleton("texts", keyed);
            using ServiceProvider provider = services.BuildServiceProvider();
            using var hosted = new StandardServer(telemetry, TimeProvider.System);
            hosted.UseServices(provider);
            using var standalone = new StandardServer(telemetry, TimeProvider.System);

            Assert.That(hosted.Services.GetRequiredKeyedService<object>("texts"), Is.SameAs(keyed));
            Assert.That(hosted.Services.GetKeyedService<object>("other"), Is.Null);
            Assert.That(standalone.Services.GetKeyedService<object>("texts"), Is.Null);
            Assert.That(
                () => standalone.Services.GetRequiredKeyedService<object>("texts"),
                Throws.InvalidOperationException);
            Assert.That(() => hosted.Services.GetKeyedService(null!, "texts"), Throws.ArgumentNullException);
            Assert.That(
                () => hosted.Services.GetRequiredKeyedService(null!, "texts"),
                Throws.ArgumentNullException);
        }

        private sealed class StoppableServer : StandardServer
        {
            public StoppableServer(TimeProvider timeProvider)
                : base(NUnitTelemetryContext.Create(isServer: true), timeProvider)
            {
            }

            public ValueTask SignalStoppingAsync()
            {
                return OnServerStoppingAsync(CancellationToken.None);
            }
        }

        private sealed class CountingResourceManager : ResourceManager
        {
            public CountingResourceManager(ApplicationConfiguration configuration)
                : base(configuration)
            {
            }

            public int DisposeCount { get; private set; }

            public bool ThrowOnDispose { get; set; }

            protected override void Dispose(bool disposing)
            {
                DisposeCount++;
                base.Dispose(disposing);
                if (ThrowOnDispose)
                {
                    throw new InvalidOperationException("resources");
                }
            }
        }

        private sealed class CountingTimeProvider : TimeProvider
        {
            public int TimerCount => Volatile.Read(ref m_timerCount);

            public override ITimer CreateTimer(
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                Interlocked.Increment(ref m_timerCount);
                return System.CreateTimer(callback, state, dueTime, period);
            }

            private int m_timerCount;
        }
    }
}
