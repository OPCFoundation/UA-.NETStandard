// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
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

            IMonitoredItemQueueFactory resolved = server.CreateMonitoredItemQueueFactory(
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

            IMonitoredItemQueueFactory resolved = server.CreateMonitoredItemQueueFactory(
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

            IMonitoredItemQueueFactory resolved = server.CreateMonitoredItemQueueFactory(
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

            IMonitoredItemQueueFactory resolved = server.CreateMonitoredItemQueueFactory(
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
    }
}
