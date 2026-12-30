// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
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

        /// <summary>
        /// The certificate must have the host name of the endpoint, or an access token could go
        /// to another Server. That is checked before the client gets a channel, also if the
        /// configuration has no CertificateManager.
        /// </summary>
        [Test]
        public async Task TheCertificateMustHaveTheHostNameAsync(
            [Values("server.test", "other.test")] string domain,
            [Values] bool checkDomain,
            [Values] bool hasCertificateManager)
        {
            bool isRefused = checkDomain && domain == "other.test";
            using Certificate certificate = CertificateBuilder.Create("CN=Session-less Server")
                .AddExtension(new X509SubjectAltNameExtension("urn:sessionless:server", [domain]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
            ConfiguredEndpoint endpoint = CreateEndpoint(Profiles.UaTcpTransport, "server.test");
            endpoint.Description.ServerCertificate = certificate.RawData.ToByteString();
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
            var configuration = new ApplicationConfiguration(m_telemetry);
            if (hasCertificateManager)
            {
                configuration.CertificateManager = Mock.Of<ICertificateManager>();
            }
            var factory = new SessionlessClientFactory(configuration, channelManager.Object, m_telemetry);
            // true is the default
            Task<SessionlessClient> CreateAsync()
            {
                return checkDomain ? factory.CreateAsync(endpoint) : factory.CreateAsync(endpoint, checkDomain: false);
            }

            if (isRefused)
            {
                ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(CreateAsync)
                    .ConfigureAwait(false))!;
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadCertificateHostNameInvalid));
            }
            else
            {
                using SessionlessClient client = await CreateAsync().ConfigureAwait(false);
                Assert.That(client.Endpoint, Is.SameAs(endpoint.Description));
            }

            channelManager.Verify(
                manager => manager.GetAsync(
                    It.IsAny<ConfiguredEndpoint>(),
                    It.IsAny<Func<IManagedTransportChannel, IReconnectParticipant>>(),
                    It.IsAny<ITransportWaitingConnection?>(),
                    It.IsAny<CancellationToken>()),
                isRefused ? Times.Never() : Times.Once());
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

        private static ConfiguredEndpoint CreateEndpoint(string profile, string host = "localhost")
        {
            return new ConfiguredEndpoint(null, new EndpointDescription
            {
                EndpointUrl = "opc.tcp://" + host + ":4840",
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
