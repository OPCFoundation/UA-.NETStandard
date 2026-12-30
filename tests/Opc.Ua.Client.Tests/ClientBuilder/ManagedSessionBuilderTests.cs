// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.ClientBuilder
{
    [TestFixture]
    [Category("Client")]
    [Category("ClientBuilder")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class ManagedSessionBuilderTests
    {
        private static ApplicationConfiguration CreateConfig(ITelemetryContext telemetry)
        {
            return new ApplicationConfiguration(telemetry)
            {
                ApplicationUri = "urn:test:client",
                ApplicationName = "test",
                ClientConfiguration = new ClientConfiguration()
            };
        }

        [Test]
        public void BuildReturnsDefaultsWhenNotConfigured()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry);

            ManagedSessionOptions opts = builder.Build();

            Assert.That(opts, Is.Not.Null);
            Assert.That(opts.SessionName, Is.EqualTo("ManagedSession"));
            Assert.That(opts.SessionTimeout, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(opts.CheckDomain, Is.False);
            Assert.That(opts.EnableServerRedundancy, Is.False);
            Assert.That(opts.ReconnectPolicy.Strategy, Is.EqualTo(BackoffStrategy.Exponential));
            Assert.That(opts.Endpoint, Is.Null);
            Assert.That(opts.SubscriptionEngineFactory, Is.Null);
        }

        /// <summary>
        /// An invalid mode or discovery limit is rejected before connecting.
        /// </summary>
        [Test]
        public void ComplexTypesRejectInvalidModesAndLimits()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry);
            Assert.That(() => builder.WithComplexTypes(
                ComplexTypeMode.OnDemand, o => o with { MaxCachedTypes = 0 }), Throws.ArgumentException);
            Assert.That(() => builder.WithComplexTypes(
                ComplexTypeMode.Explicit, o => o with { ResolutionTimeout = TimeSpan.Zero }),
                Throws.InstanceOf<ArgumentException>());
            Assert.That(() => builder.WithComplexTypes((ComplexTypeMode)99),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => builder.WithComplexTypes(
                ComplexTypeMode.Full, o => o with { Mode = ComplexTypeMode.Explicit }),
                Throws.ArgumentException);
        }

        /// <summary>
        /// A later selection replaces the entire policy without mutating a previously built snapshot.
        /// </summary>
        [Test]
        public void WithComplexTypesDefaultsToOnDemandAndReplacesPreviousPolicy()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry);
            ManagedSessionOptions first = builder.WithComplexTypes().Build();
            ManagedSessionOptions tuned = builder.WithComplexTypes(
                ComplexTypeMode.Explicit, o => o with { MaxCachedTypes = 42 }).Build();
            ManagedSessionOptions last = builder.WithComplexTypes(ComplexTypeMode.Manual).Build();
            Assert.That(first.ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.OnDemand));
            Assert.That(tuned.ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.Explicit));
            Assert.That(tuned.ComplexTypes.MaxCachedTypes, Is.EqualTo(42));
            Assert.That(last.ComplexTypes!.Mode, Is.EqualTo(ComplexTypeMode.Manual));
            Assert.That(last.ComplexTypes.MaxCachedTypes, Is.Null);
        }

        /// <summary>
        /// Conflicting delivery modes on the builder and session factory fail before an endpoint is required.
        /// </summary>
        [Test]
        public async Task ConflictingFactorySettingsFailBeforeEndpointSelectionAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var factory = new DefaultSessionFactory(telemetry)
            {
                ComplexTypes = new ClientComplexTypeOptions { Mode = ComplexTypeMode.Explicit }
            };
            ManagedSessionBuilder builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry)
                .UseSessionFactory(factory)
                .WithComplexTypes(ComplexTypeMode.OnDemand);
            await Assert.ThatAsync(() => builder.ConnectAsync(), Throws.ArgumentException
                .With.Message.Contains("different complex type settings")).ConfigureAwait(false);
        }

        [Test]
        public void WithMethodsCaptureValuesIntoSnapshot()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var endpoint = new ConfiguredEndpoint(null, new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840"
            }, configuration: null);
            ManagedSessionBuilder builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry)
                .UseEndpoint(endpoint)
                .WithSessionName("Custom")
                .WithSessionTimeout(TimeSpan.FromSeconds(30))
                .WithPreferredLocales("en-US", "de-DE")
                .WithCheckDomain()
                .WithReconnectPolicy(p => p with
                {
                    Strategy = BackoffStrategy.Linear,
                    MaxRetries = 5
                })
                .WithServerRedundancy();

            ManagedSessionOptions opts = builder.Build();

            Assert.That(opts.Endpoint, Is.SameAs(endpoint));
            Assert.That(opts.SessionName, Is.EqualTo("Custom"));
            Assert.That(opts.SessionTimeout, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(opts.PreferredLocales, Is.EquivalentTo(["en-US", "de-DE"]));
            Assert.That(opts.CheckDomain, Is.True);
            Assert.That(opts.ReconnectPolicy.Strategy, Is.EqualTo(BackoffStrategy.Linear));
            Assert.That(opts.ReconnectPolicy.MaxRetries, Is.EqualTo(5));
            Assert.That(opts.EnableServerRedundancy, Is.True);
        }

        [Test]
        public void ConnectAsyncWithoutEndpointThrows()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry);

            Assert.That(() => builder.ConnectAsync().GetAwaiter().GetResult(),
                Throws.InvalidOperationException);
        }

        [Test]
        public void NullArgumentsThrow()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            Assert.That(() => new ManagedSessionBuilder(null!, telemetry),
                Throws.ArgumentNullException);
            Assert.That(() => new ManagedSessionBuilder(CreateConfig(telemetry), null!),
                Throws.ArgumentNullException);

            var builder = new ManagedSessionBuilder(CreateConfig(telemetry), telemetry);

#pragma warning disable IDE0004 // Remove Unnecessary Cast
            Assert.That(() => builder.UseEndpoint((ConfiguredEndpoint)null!),
                Throws.ArgumentNullException);
#pragma warning restore IDE0004 // Remove Unnecessary Cast
            Assert.That(() => builder.UseEndpoint((string)null!),
                Throws.ArgumentNullException);
            Assert.That(() => builder.WithSessionName(string.Empty),
                Throws.ArgumentException);
            Assert.That(() => builder.WithSessionTimeout(TimeSpan.Zero),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void ReconnectPolicyOptionsBackedReconnectPolicy()
        {
            var options = new ReconnectPolicyOptions
            {
                Strategy = BackoffStrategy.Linear,
                MaxRetries = 3,
                JitterFactor = 0
            };
            var policy = new ReconnectPolicy(options);

            Assert.That(policy.Strategy, Is.EqualTo(BackoffStrategy.Linear));
            Assert.That(policy.MaxRetries, Is.EqualTo(3));
            Assert.That(policy.JitterFactor, Is.Zero);
        }
    }
}
