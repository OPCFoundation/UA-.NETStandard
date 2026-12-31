// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client.Alarms;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Client.WebApi;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.ComplexTypes.Tests.Hosting
{
    [TestFixture]
    [Category("Client")]
    [Category("ComplexTypes")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class ManagedClientBuilderTests
    {
        [Test]
        public void AddClientChainsComplexTypes()
        {
            var services = new ServiceCollection();

            IOpcUaClientBuilder builder = services.AddOpcUa()
                .AddClient(ConfigureValidClient)
                .AddComplexTypes()
                .AddAlarms()
                .AddWebApiTransportChannel(options => options.Encoding = WebApiEncoding.Verbose);

            Assert.That(builder.Services, Is.SameAs(services));
            using ServiceProvider sp = services.BuildServiceProvider();
            Assert.That(sp.GetService<ComplexTypeSystemFactory>(), Is.Not.Null);
            Assert.That(sp.GetService<IComplexTypeSystemFactory>(), Is.Not.Null);
            Assert.That(sp.GetRequiredService<OpcUaClientOptions>().Session.ComplexTypes, Is.Null);
            Assert.That(sp.GetService<AlarmClientFactory>(), Is.Not.Null);
            Assert.That(sp.GetService<WebApiClientOptions>(), Is.Not.Null);
            Assert.That(sp.GetRequiredService<WebApiClientOptions>().Encoding, Is.EqualTo(WebApiEncoding.Verbose));
        }

        [Test]
        public void AddComplexTypesRejectsNullClientBuilder()
        {
            Assert.That(
                () => ((IOpcUaClientBuilder)null!).AddComplexTypes(),
                Throws.ArgumentNullException);
        }

        [Test]
        public void AddManagedClientRegistersClientReconnectAndComplexTypes()
        {
            var services = new ServiceCollection();

            IOpcUaClientBuilder builder = services.AddOpcUa()
                .AddManagedClient(ConfigureValidClient);

            using ServiceProvider sp = services.BuildServiceProvider();
            OpcUaClientOptions options = sp.GetRequiredService<OpcUaClientOptions>();

            Assert.That(builder.Services, Is.SameAs(services));
            Assert.That(options.Session.ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.OnDemand));
            Assert.That(options.Session.ReconnectPolicy, Is.Not.Null);
            Assert.That(sp.GetService<IManagedSessionFactory>(), Is.Not.Null);
            Assert.That(sp.GetService<System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<ManagedSession>>>(),
                Is.Not.Null);
            Assert.That(sp.GetService<ComplexTypeSystemFactory>(), Is.Not.Null);
            Assert.That(sp.GetService<IComplexTypeSystemFactory>(), Is.Not.Null);
        }

        /// <summary>
        /// An explicit selection, including Manual, replaces the managed registration's default.
        /// </summary>
        [TestCase(ComplexTypeMode.Manual)]
        [TestCase(ComplexTypeMode.Full)]
        [TestCase(ComplexTypeMode.Explicit)]
        public void AddManagedClientPreservesConfiguredPolicy(ComplexTypeMode mode)
        {
            var services = new ServiceCollection();
            var policy = new ClientComplexTypeOptions { Mode = mode };
            services.AddOpcUa().AddManagedClient(options =>
            {
                ConfigureValidClient(options);
                options.Session = options.Session with { ComplexTypes = policy };
            });

            using ServiceProvider sp = services.BuildServiceProvider();
            ManagedSessionOptions session = sp.GetRequiredService<OpcUaClientOptions>().Session;
            Assert.That(session.ComplexTypes, Is.SameAs(policy));
            // GDS and other auxiliary clients use this factory and register their own generated types.
            ISessionFactory direct = sp.GetRequiredService<ISessionFactory>();
            using var source = SessionMock.Create();
            using ISession auxiliary = direct.Create(
                source.TransportChannel, CreateConfig(), source.ConfiguredEndpoint);
            Assert.That(((Session)auxiliary).ComplexTypes.Mode, Is.EqualTo(ComplexTypeMode.Manual));
            Assert.That(ObjectTypeClient.RequireTypedOutputs(auxiliary), Is.SameAs(auxiliary));
            Assert.That(sp.GetRequiredService<ManagedSessionFactory>().ComplexTypes!.Mode, Is.EqualTo(mode));
        }

        /// <summary>
        /// Only the implicit managed default may fall back on a transport without per-response decoding.
        /// </summary>
        [TestCase(null)]
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        public void CustomChannelFallsBackOnlyForTheManagedDefault(ComplexTypeMode? mode)
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddManagedClient(options =>
            {
                ConfigureValidClient(options);
                if (mode.HasValue)
                {
                    options.Session = options.Session with { ComplexTypes = new() { Mode = mode.Value } };
                }
            });
            using ServiceProvider sp = services.BuildServiceProvider();
            using var source = SessionMock.Create();
            ManagedSessionFactory factory = sp.GetRequiredService<ManagedSessionFactory>();
            ISession Create() => factory.Create(source.TransportChannel, CreateConfig(), source.ConfiguredEndpoint);
            if (mode.HasValue)
            {
                Assert.That(Create, Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
                return;
            }
            using ISession session = Create();
            Assert.That(((Session)session).ComplexTypes.Mode, Is.EqualTo(ComplexTypeMode.Manual));
        }

        /// <summary>
        /// An omitted idle timeout inherits the default. An explicitly empty or null setting disables expiry.
        /// </summary>
        [TestCase(false, null, 300)]
        [TestCase(true, null, null)]
        [TestCase(true, "", null)]
        [TestCase(true, "00:00:19", 19)]
        public void IdleTimeoutDistinguishesAnAbsentKeyFromNull(bool present, string? value, int? seconds)
        {
            const string prefix = "OpcUa:Client:Session:ComplexTypes:";
            var settings = new Dictionary<string, string?> { [prefix + "Mode"] = "OnDemand" };
            if (present)
            {
                settings[prefix + "TypeIdleTimeout"] = value;
            }
            var services = new ServiceCollection();
            services.AddOpcUa().AddManagedClient(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            using ServiceProvider sp = services.BuildServiceProvider();
            ClientComplexTypeOptions policy = sp.GetRequiredService<OpcUaClientOptions>().Session.ComplexTypes!;
            Assert.That(policy.TypeIdleTimeout?.TotalSeconds, Is.EqualTo(seconds));
        }

        /// <summary>
        /// The configuration section selects the same mode and discovery limits as the fluent builder.
        /// </summary>
        [TestCase(ComplexTypeMode.Explicit)]
        [TestCase(ComplexTypeMode.Manual)]
        public void AddManagedClientBindsComplexTypePolicy(ComplexTypeMode mode)
        {
            var settings = new Dictionary<string, string?>
            {
                ["OpcUa:Client:Session:ComplexTypes:Mode"] = mode.ToString()
            };
            if (mode == ComplexTypeMode.Explicit)
            {
                settings["OpcUa:Client:Session:ComplexTypes:MaxCachedTypes"] = "93";
                settings["OpcUa:Client:Session:ComplexTypes:ResolutionTimeout"] = "00:00:04";
            }
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddOpcUa().AddManagedClient(configuration);
            using ServiceProvider sp = services.BuildServiceProvider();
            ClientComplexTypeOptions policy = sp.GetRequiredService<OpcUaClientOptions>().Session.ComplexTypes!;
            Assert.That(policy.Mode, Is.EqualTo(mode));
            if (mode == ComplexTypeMode.Explicit)
            {
                Assert.That(policy.MaxCachedTypes, Is.EqualTo(93));
                Assert.That(policy.ResolutionTimeout, Is.EqualTo(TimeSpan.FromSeconds(4)));
            }
        }

        /// <summary>
        /// Removed keys must not silently fall back to a different delivery mode.
        /// </summary>
        [TestCase("LoadComplexTypes", "true")]
        [TestCase("LazyComplexTypes:Delivery", "Explicit")]
        public void OldComplexTypeKeysReportTheReplacement(string key, string value)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["OpcUa:Client:Session:" + key] = value }).Build();
            var services = new ServiceCollection();
            Assert.That(() => services.AddOpcUa().AddManagedClient(configuration),
                Throws.InvalidOperationException.With.Message.Contains("Session.ComplexTypes.Mode"));
        }

        [Test]
        public void AddManagedClientConfigurationOverloadEnablesComplexTypes()
        {
            var services = new ServiceCollection();
            IConfiguration configuration = new ConfigurationBuilder().Build();

            IOpcUaClientBuilder builder = services.AddOpcUa()
                .AddManagedClient(configuration);

            using ServiceProvider sp = services.BuildServiceProvider();
            OpcUaClientOptions options = sp.GetRequiredService<OpcUaClientOptions>();

            Assert.That(builder.Services, Is.SameAs(services));
            Assert.That(options.Session.ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.OnDemand));
            Assert.That(sp.GetService<IComplexTypeSystemFactory>(), Is.Not.Null);
        }

        [Test]
        public void AddManagedClientRejectsNullArguments()
        {
            var services = new ServiceCollection();

            Assert.That(
                () => OpcUaComplexTypesBuilderExtensions.AddManagedClient(null!, ConfigureValidClient),
                Throws.ArgumentNullException);
            Assert.That(
                () => services.AddOpcUa().AddManagedClient((System.Action<OpcUaClientOptions>)null!),
                Throws.ArgumentNullException);
        }

        private static void ConfigureValidClient(OpcUaClientOptions options)
        {
            options.Configuration = CreateConfig();
            options.Session = new ManagedSessionOptions
            {
                Endpoint = new ConfiguredEndpoint(
                    null,
                    new EndpointDescription
                    {
                        EndpointUrl = "opc.tcp://localhost:4840"
                    },
                    null)
            };
        }

        private static ApplicationConfiguration CreateConfig()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            return new ApplicationConfiguration(telemetry)
            {
                ApplicationUri = "urn:test:managed-client",
                ApplicationName = "managed-client",
                ClientConfiguration = new ClientConfiguration()
            };
        }
    }
}
