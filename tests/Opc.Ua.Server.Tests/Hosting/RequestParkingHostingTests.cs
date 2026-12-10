// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Hosting
{
    [TestFixture]
    [Category("Server")]
    [Category("Hosting")]
    [Parallelizable(ParallelScope.All)]
    public sealed class RequestParkingHostingTests
    {
        [Test]
        public async Task FluentPolicyRegistrationIsAppliedBeforeHostedStartupAsync()
        {
            var services = new ServiceCollection();
            IOpcUaServerBuilder builder = services.AddOpcUa().AddServer(static _ => { });
            var policy = new DelegateRequestParkingPolicy(static request => request is CallRequest);
            Assert.That(builder.WithRequestParking(policy), Is.SameAs(builder));
            using ServiceProvider container = services.BuildServiceProvider();
            await using var server = new StandardServer(NUnitTelemetryContext.Create());
            server.UseServices(container);

            server.ApplyServiceSettings();

            Assert.That(container.GetRequiredService<IRequestParkingPolicy>(), Is.SameAs(policy));
            Assert.That(server.RequestParkingPolicy, Is.SameAs(policy));
            Assert.That(server.RequestParkingPolicy.CanPark(new CallRequest()), Is.True);
            Assert.That(server.RequestParkingPolicy.CanPark(new ReadRequest()), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task OptionalInjectedPolicyOverridesOrPreservesDirectPolicyAsync(bool register)
        {
            var direct = new DelegateRequestParkingPolicy(static request => request is CallRequest);
            var injected = new DelegateRequestParkingPolicy(static request => request is ReadRequest);
            var services = new ServiceCollection();
            if (register)
            {
                services.AddSingleton<IRequestParkingPolicy>(_ => injected);
            }
            using ServiceProvider container = services.BuildServiceProvider();
            await using var server = new StandardServer(NUnitTelemetryContext.Create())
            {
                RequestParkingPolicy = direct
            };
            server.UseServices(container);

            Assert.That(server.RequestParkingPolicy, Is.SameAs(direct));
            server.ApplyServiceSettings();

            Assert.That(server.RequestParkingPolicy, Is.SameAs(register ? injected : direct));
        }

        [Test]
        public async Task PolicyRegisteredOnTheServerIsAppliedWithoutHostAsync()
        {
            var policy = new DelegateRequestParkingPolicy(static request => request is CallRequest);
            await using var server = new StandardServer(NUnitTelemetryContext.Create());
            server.Services.AddSingleton<IRequestParkingPolicy>(policy);

            server.ApplyServiceSettings();

            Assert.That(server.RequestParkingPolicy, Is.SameAs(policy));
        }

        [Test]
        public async Task MissingPolicyLeavesDefaultServerUnchangedAsync()
        {
            using ServiceProvider container = new ServiceCollection().BuildServiceProvider();
            await using var server = new StandardServer(NUnitTelemetryContext.Create());
            server.UseServices(container);
            server.ApplyServiceSettings();
            Assert.That(server.RequestParkingPolicy, Is.Null);
        }

        [Test]
        public void FluentRegistrationRejectsNullArguments()
        {
            var policy = new DelegateRequestParkingPolicy(static _ => false);
            Assert.That(() => OpcUaServerBuilderExtensions.WithRequestParking(null!, policy),
                Throws.ArgumentNullException);
            IOpcUaServerBuilder builder = new ServiceCollection().AddOpcUa().AddServer(static _ => { });
            Assert.That(() => builder.WithRequestParking(null!), Throws.ArgumentNullException);
        }
    }
}
