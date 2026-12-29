// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.Sessionless
{
    /// <summary>
    /// Tests how <see cref="SessionlessClientFactory"/> connects a client, and what it does if
    /// that fails.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("SessionLess")]
    [Parallelizable]
    public sealed class SessionlessClientFactoryTests
    {
        private readonly ITelemetryContext m_telemetry = NUnitTelemetryContext.Create();

        /// <summary>
        /// The OpenAPI transports have no envelope, which shows when the channel is open. Nobody
        /// else can release it then.
        /// </summary>
        [TestCase(Profiles.HttpsOpenApiTransport)]
        [TestCase(Profiles.WssOpenApiTransport)]
        public async Task AChannelThatCarriesNoEnvelopeIsReleasedAsync(string profile)
        {
            ConfiguredEndpoint endpoint = CreateEndpoint(profile);
            var channel = new Mock<IManagedTransportChannel>();
            channel.SetupGet(value => value.EndpointDescription).Returns(endpoint.Description);
            channel.SetupGet(value => value.MessageContext).Returns(ServiceMessageContext.Create(m_telemetry));
            var channelManager = new Mock<IClientChannelManager>();
            channelManager
                .Setup(manager => manager.GetAsync(
                    endpoint,
                    It.IsAny<Func<IManagedTransportChannel, IReconnectParticipant>>(),
                    null,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(channel.Object);
            var factory = new SessionlessClientFactory(
                new ApplicationConfiguration(m_telemetry), channelManager.Object, m_telemetry);

            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                () => factory.CreateAsync(endpoint)).ConfigureAwait(false))!;

            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            channel.Verify(value => value.Dispose(), Times.Once);
        }

        [Test]
        public async Task TheConfigurationAndTheEndpointAreRequiredAsync()
        {
            IClientChannelManager channelManager = Mock.Of<IClientChannelManager>();
            var factory = new SessionlessClientFactory(
                new ApplicationConfiguration(m_telemetry), channelManager, m_telemetry);

            Assert.That(
                () => new SessionlessClientFactory(null!, channelManager, m_telemetry),
                Throws.ArgumentNullException);
            await Assert.ThrowsAsync<ArgumentNullException>(
                () => factory.CreateAsync(null!)).ConfigureAwait(false);
        }

        /// <summary>
        /// The factory of the service container says what is missing if the client was added
        /// without a configuration.
        /// </summary>
        [Test]
        public async Task TheServiceContainerNeedsAConfigurationAsync()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddClient(_ => { });
            await using ServiceProvider provider = services.BuildServiceProvider();
            ISessionlessClientFactory factory = provider.GetRequiredService<ISessionlessClientFactory>();

            InvalidOperationException failure = (await Assert.ThrowsAsync<InvalidOperationException>(
                () => factory.CreateAsync(CreateEndpoint(Profiles.UaTcpTransport))).ConfigureAwait(false))!;

            Assert.That(failure.Message, Does.Contain("OpcUaClientOptions.Configuration"));
        }

        private static ConfiguredEndpoint CreateEndpoint(string profile)
        {
            return new ConfiguredEndpoint(null, new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840",
                TransportProfileUri = profile,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            }, configuration: null)
            {
                UpdateBeforeConnect = false
            };
        }
    }
}
