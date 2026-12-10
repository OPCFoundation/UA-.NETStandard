// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Hosting
{
    /// <summary>
    /// Tests the one component resolution path of the server: the builder registration,
    /// <see cref="StandardServer.UseServices"/> and <see cref="ServerServices"/>.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Hosting")]
    [Parallelizable(ParallelScope.All)]
    public sealed class ServerComponentResolutionTests
    {
        [Test]
        public void AddServerComponentRejectsNullArguments()
        {
            IOpcUaServerBuilder builder = new ServiceCollection().AddOpcUa().AddServer(static _ => { });
            Assert.That(
                () => OpcUaServerBuilderExtensions.AddServerComponent<TestComponent>(
                    null!, static (_, _, _) => new TestComponent()),
                Throws.ArgumentNullException);
            Assert.That(
                () => builder.AddServerComponent<TestComponent>(null!),
                Throws.ArgumentNullException);
        }

        [Test]
        public void AddServerComponentRegistersFactoryThatReceivesTheContainer()
        {
            var services = new ServiceCollection();
            var marker = new TestComponent();
            services.AddSingleton(marker);
            IServiceProvider? seenProvider = null;
            IServerInternal? seenServer = null;
            ApplicationConfiguration? seenConfiguration = null;
            IOpcUaServerBuilder builder = services.AddOpcUa().AddServer(static _ => { });

            Assert.That(
                builder.AddServerComponent<TestComponent>((provider, server, configuration) =>
                {
                    seenProvider = provider;
                    seenServer = server;
                    seenConfiguration = configuration;
                    return provider.GetRequiredService<TestComponent>();
                }),
                Is.SameAs(builder));

            using ServiceProvider container = services.BuildServiceProvider();
            IServerInternal serverInternal = Mock.Of<IServerInternal>();
            var configuration = new ApplicationConfiguration();
            TestComponent? created = container
                .GetRequiredService<IServerComponentFactory<TestComponent>>()
                .Create(serverInternal, configuration);

            Assert.That(created, Is.SameAs(marker));
            Assert.That(seenProvider, Is.Not.Null);
            Assert.That(seenServer, Is.SameAs(serverInternal));
            Assert.That(seenConfiguration, Is.SameAs(configuration));
        }

        [Test]
        public void AddServerComponentKeepsTheFirstRegistration()
        {
            var first = new TestComponent();
            var second = new TestComponent();
            var services = new ServiceCollection();
            services.AddOpcUa().AddServer(static _ => { })
                .AddServerComponent<TestComponent>((_, _, _) => first)
                .AddServerComponent<TestComponent>((_, _, _) => second);
            using ServiceProvider container = services.BuildServiceProvider();

            TestComponent? created = container
                .GetRequiredService<IServerComponentFactory<TestComponent>>()
                .Create(Mock.Of<IServerInternal>(), new ApplicationConfiguration());

            Assert.That(created, Is.SameAs(first));
        }

        [Test]
        public async Task UseServicesRejectsNullAndAnotherProviderAsync()
        {
            using ServiceProvider first = new ServiceCollection().BuildServiceProvider();
            using ServiceProvider second = new ServiceCollection().BuildServiceProvider();
            await using var server = new StandardServer(NUnitTelemetryContext.Create());

            Assert.That(() => server.UseServices(null!), Throws.ArgumentNullException);
            server.UseServices(first);
            Assert.That(() => server.UseServices(first), Throws.Nothing);
            Assert.That(server.Services.Parent, Is.SameAs(first));
            Assert.That(() => server.UseServices(second), Throws.InvalidOperationException);
            Assert.That(server.Services.Parent, Is.SameAs(first));
        }

        [Test]
        public async Task ServerRegistrationWinsOverTheHostContainerAsync()
        {
            var hostComponent = new TestComponent();
            var serverComponent = new TestComponent();
            var services = new ServiceCollection();
            services.AddSingleton(hostComponent);
            using ServiceProvider container = services.BuildServiceProvider();
            await using var server = new StandardServer(NUnitTelemetryContext.Create());
            server.UseServices(container);

            Assert.That(server.Services.GetService(typeof(TestComponent)), Is.SameAs(hostComponent));
            server.Services.AddSingleton(serverComponent);
            Assert.That(server.Services.GetService(typeof(TestComponent)), Is.SameAs(serverComponent));
        }

        [Test]
        public async Task ServerServicesRejectsNullArgumentsAsync()
        {
            await using var server = new StandardServer(NUnitTelemetryContext.Create());

            Assert.That(() => server.Services.AddSingleton<TestComponent>(null!), Throws.ArgumentNullException);
            Assert.That(() => server.Services.GetService(null!), Throws.ArgumentNullException);
        }

        /// <summary>
        /// A component type the server does not know.
        /// </summary>
        private sealed class TestComponent;
    }
}
