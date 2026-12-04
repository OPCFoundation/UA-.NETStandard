// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The managers of <see cref="ServerInternalData"/> are bound before the code that
    /// reads them runs, and reads outside the bound lifetime fail clearly instead of
    /// returning <see langword="null"/> (RT-7).
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable]
    public sealed class ServerBindingOrderTests
    {
        /// <summary>
        /// The master node manager is created and started, and OnNodeManagerStarted
        /// runs, after the session manager is bound. They used to run before
        /// SetSessionManager and read a null SessionManager.
        /// </summary>
        [Test]
        public async Task NodeManagerStartupSeesBoundSessionManagerAsync()
        {
            var observed = new ObservedManagers();
            var fixture = new ServerFixture<StandardServer>(t => new BindingObservingServer(t, observed));
            try
            {
                StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                ISessionManager bound = server.CurrentInstance.SessionManager;

                Assert.Multiple(() =>
                {
                    Assert.That(observed.AtMasterNodeManagerCreation, Is.SameAs(bound));
                    Assert.That(observed.AtNodeManagerStarted, Is.SameAs(bound));
                    Assert.That(observed.ResourceManagerAtMasterNodeManagerCreation, Is.Not.Null);
                    Assert.That(observed.RequestManagerAtMasterNodeManagerCreation, Is.Not.Null);
                });
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A subscription the server deletes on its own (expiry, abandonment) is deleted
        /// with a real server-initiated context, not a null one.
        /// </summary>
        [Test]
        public async Task DeleteSubscriptionPassesServerInitiatedContextAsync()
        {
            await using ServerInternalData data = CreateData();
            OperationContext? received = null;
            var subscriptions = new Mock<ISubscriptionManager>();
            subscriptions
                .Setup(s => s.DeleteSubscriptionAsync(It.IsAny<OperationContext>(), 7u, It.IsAny<CancellationToken>()))
                .Callback<OperationContext, uint, CancellationToken>((context, _, _) => received = context)
                .Returns(new ValueTask<StatusCode>(StatusCodes.Good));
            data.SetSessionManager(new Mock<ISessionManager>().Object, subscriptions.Object);

            await data.DeleteSubscriptionAsync(7).ConfigureAwait(false);

            Assert.That(received, Is.Not.Null);
            Assert.That(received!.IsServerInitiated, Is.True);
            Assert.That(received.Session, Is.Null);
        }

        /// <summary>
        /// The server-initiated delete removes a subscription whatever Session owns it,
        /// while a context of another Session is still refused.
        /// </summary>
        [Test]
        public void ServerInitiatedContextIsNotASessionContext()
        {
            using OperationContext context = OperationContext.CreateServerInitiated();
            using var request = new OperationContext(
                new RequestHeader(), null, RequestType.DeleteSubscriptions, RequestLifetime.None);

            Assert.That(context.IsServerInitiated, Is.True);
            Assert.That(request.IsServerInitiated, Is.False);
        }

        /// <summary>
        /// Reading a guarded manager before it is bound throws a clear
        /// InvalidOperationException instead of returning null.
        /// </summary>
        [Test]
        public async Task ReadingManagerBeforeBindingThrowsAsync()
        {
            await using ServerInternalData data = CreateData();

            InvalidOperationException? sessions = Assert.Throws<InvalidOperationException>(
                () => _ = data.SessionManager);
            Assert.That(sessions!.Message, Does.Contain("not bound yet"));
            Assert.Throws<InvalidOperationException>(() => _ = data.ResourceManager);
            Assert.Throws<InvalidOperationException>(() => _ = data.RequestManager);
            Assert.That(data.BoundSessionManager, Is.Null);
            Assert.That(((IServerInternal)data).TryGetSessionManager(), Is.Null);
        }

        /// <summary>
        /// Code that may run before startup binds the address-space managers (startup
        /// cleanup, generation retirement, node managers created before the master)
        /// reads them through the tolerant readers and sees null, while a plain read
        /// throws.
        /// </summary>
        [Test]
        public async Task AddressSpaceManagersReadAsNullThroughTheTolerantReadersAsync()
        {
            await using ServerInternalData data = CreateData();
            IServerInternal server = data;

            Assert.Throws<InvalidOperationException>(() => _ = data.NodeManager);
            Assert.Throws<InvalidOperationException>(() => _ = data.EventManager);
            Assert.Throws<InvalidOperationException>(() => _ = data.ConformanceUnitsManager);
            Assert.Multiple(() =>
            {
                Assert.That(server.TryGetNodeManager(), Is.Null);
                Assert.That(server.TryGetEventManager(), Is.Null);
                Assert.That(server.TryGetSubscriptionManager(), Is.Null);
                Assert.That(server.TryGetServerNodeManager(), Is.Null);
                Assert.That(server.TryGetDiagnostics(), Is.Null);
                Assert.That(server.TryGetCapabilities(), Is.Null);
                Assert.That(server.TryGetAggregateManager(), Is.Null);
                Assert.That(server.TryGetServerObject(), Is.Null);
                Assert.That(data.ServerObject, Is.Null, "created late in startup, so not guarded");
                Assert.That(((IConformanceUnitsManagerProvider)data).ConformanceUnitsManager, Is.Null);
                Assert.That(data.SubscriptionStore, Is.Null, "the store is optional, not guarded");
                Assert.That(data.MonitoredItemQueueFactory, Is.Null, "the factory is optional, not guarded");
            });
        }

        /// <summary>
        /// A candidate node manager reads the server through a staging facade whose
        /// getters forward to the guarded ones. The tolerant readers read through the
        /// facade, so they return null before binding and after shutdown.
        /// </summary>
        [Test]
        public async Task TolerantReadersReadThroughTheStagingFacadeAsync()
        {
            ServerInternalData data = CreateData();
            ChangePreparer.StagingServer staging = new ChangePreparer(data).CreateServer();
            try
            {
                IServerInternal server = staging;
                Assert.Throws<InvalidOperationException>(() => _ = staging.EventManager);
                Assert.Throws<InvalidOperationException>(() => _ = staging.NodeManager);
                Assert.Multiple(() =>
                {
                    Assert.That(server.TryGetEventManager(), Is.Null);
                    Assert.That(server.TryGetNodeManager(), Is.Null);
                    Assert.That(server.TryGetSessionManager(), Is.Null);
                    Assert.That(server.TryGetSubscriptionManager(), Is.Null);
                    Assert.That(server.TryGetServerNodeManager(), Is.Null);
                    Assert.That(server.TryGetDiagnostics(), Is.Null);
                    Assert.That(server.TryGetCapabilities(), Is.Null);
                    Assert.That(((IServerContext)staging).TryGetServerObject(), Is.Null);
                });

                ISessionManager sessions = new Mock<ISessionManager>().Object;
                data.SetSessionManager(sessions, new Mock<ISubscriptionManager>().Object);
                Assert.That(server.TryGetSessionManager(), Is.SameAs(sessions));

                await data.DisposeAsync().ConfigureAwait(false);

                Assert.Throws<ObjectDisposedException>(() => _ = staging.SessionManager);
                Assert.That(server.TryGetSessionManager(), Is.Null);
                Assert.That(server.TryGetSubscriptionManager(), Is.Null);
            }
            finally
            {
                await staging.DisposeAsync().ConfigureAwait(false);
                await data.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reading a guarded manager after the server shut down throws
        /// ObjectDisposedException; the probes return null.
        /// </summary>
        [Test]
        public async Task ReadingManagerAfterDisposeThrowsObjectDisposedAsync()
        {
            ServerInternalData data = CreateData();
            data.SetSessionManager(
                new Mock<ISessionManager>().Object,
                new Mock<ISubscriptionManager>().Object);
            Assert.That(data.SessionManager, Is.Not.Null);

            await data.DisposeAsync().ConfigureAwait(false);

            Assert.Throws<ObjectDisposedException>(() => _ = data.SessionManager);
            Assert.That(((IServerInternal)data).TryGetSessionManager(), Is.Null);
        }

        private static ServerInternalData CreateData()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var configuration = new ApplicationConfiguration
            {
                ApplicationUri = "urn:test:binding-order",
                ServerConfiguration = new ServerConfiguration()
            };
            return new ServerInternalData(
                new ServerProperties(),
                configuration,
                new ServiceMessageContext(telemetry, EncodeableFactory.Create()));
        }

        private sealed class ObservedManagers
        {
            public ISessionManager? AtMasterNodeManagerCreation { get; set; }

            public ResourceManager? ResourceManagerAtMasterNodeManagerCreation { get; set; }

            public RequestManager? RequestManagerAtMasterNodeManagerCreation { get; set; }

            public ISessionManager? AtNodeManagerStarted { get; set; }
        }

        private sealed class BindingObservingServer : StandardServer
        {
            public BindingObservingServer(ITelemetryContext telemetry, ObservedManagers observed)
                : base(telemetry)
            {
                m_observed = observed;
            }

            protected override ValueTask<IMasterNodeManager> CreateMasterNodeManagerAsync(
                IServerInternal server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                m_observed.AtMasterNodeManagerCreation = server.SessionManager;
                m_observed.ResourceManagerAtMasterNodeManagerCreation = server.ResourceManager;
                m_observed.RequestManagerAtMasterNodeManagerCreation = server.RequestManager;
                return base.CreateMasterNodeManagerAsync(server, configuration, cancellationToken);
            }

            protected override void OnNodeManagerStarted(IServerInternal server)
            {
                m_observed.AtNodeManagerStarted = server.SessionManager;
                base.OnNodeManagerStarted(server);
            }

            private readonly ObservedManagers m_observed;
        }
    }
}
