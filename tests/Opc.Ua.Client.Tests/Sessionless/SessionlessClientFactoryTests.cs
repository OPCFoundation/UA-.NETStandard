// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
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
        /// <summary>
        /// The CertificateManager of a configuration.
        /// </summary>
        public enum CertificateManagerKind
        {
            None,
            Strict,
            AcceptsErrors
        }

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
        /// configuration has no CertificateManager, or one that accepts every error.
        /// </summary>
        [Test]
        public async Task TheCertificateMustHaveTheHostNameAsync(
            [Values("server.test", "other.test")] string domain,
            [Values] bool checkDomain,
            [Values] CertificateManagerKind kind)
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
            await using var acceptsErrors = new CertificateManager(m_telemetry) { AcceptError = (_, _) => true };
            var configuration = new ApplicationConfiguration(m_telemetry);
            if (kind != CertificateManagerKind.None)
            {
                configuration.CertificateManager = kind == CertificateManagerKind.AcceptsErrors
                    ? acceptsErrors
                    : Mock.Of<ICertificateManager>();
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

        /// <summary>
        /// Without a Session only the channel can find out that a certificate is not trusted. It
        /// cannot without a CertificateManager, and the Server could get an access token.
        /// </summary>
        [Test]
        public async Task AnEncryptedEndpointNeedsACertificateManagerAsync(
            [Values(
                Profiles.HttpsBinaryTransport,
                Profiles.HttpsJsonTransport,
                Profiles.UaWssTransport,
                Profiles.UaTcpTransport)] string profile,
            [Values] bool hasFactoryOne,
            [Values] bool hasChannelManagerOne)
        {
            bool isEncrypted = profile != Profiles.UaTcpTransport;
            ConfiguredEndpoint endpoint = CreateEndpoint(profile);
            if (isEncrypted)
            {
                endpoint.Description.EndpointUrl =
                    profile == Profiles.UaWssTransport ? "opc.wss://localhost:4843" : "https://localhost:4843";
            }
            CreateChannel(endpoint, out ITransportChannelBindings bindings, out _);
            await using var certificateManager = new CertificateManager(m_telemetry);
            await using var channelManager = new ClientChannelManager(
                CreateConfiguration(hasChannelManagerOne), m_telemetry, bindings);
            var factory = new SessionlessClientFactory(
                CreateConfiguration(hasFactoryOne), channelManager, m_telemetry);

            if (isEncrypted && !(hasFactoryOne && hasChannelManagerOne))
            {
                ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                    () => factory.CreateAsync(endpoint, checkDomain: false)).ConfigureAwait(false))!;
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                return;
            }
            using SessionlessClient client = await factory.CreateAsync(endpoint).ConfigureAwait(false);
            Assert.That(client.Endpoint.EndpointUrl, Is.EqualTo(endpoint.Description.EndpointUrl));

            ApplicationConfiguration CreateConfiguration(bool hasCertificateManager)
            {
                var configuration = new ApplicationConfiguration(m_telemetry);
                if (hasCertificateManager)
                {
                    configuration.CertificateManager = certificateManager;
                }
                return configuration;
            }
        }

        /// <summary>
        /// A channel keeps the CertificateManager it was opened with. One that was opened without
        /// can be in use when the configuration gets a CertificateManager.
        /// </summary>
        [Test]
        public async Task ASharedChannelWithoutACertificateManagerIsNotUsedAsync()
        {
            ConfiguredEndpoint endpoint = CreateEndpoint(Profiles.HttpsBinaryTransport);
            endpoint.Description.EndpointUrl = "https://localhost:4843";
            CreateChannel(
                endpoint, out ITransportChannelBindings bindings, out List<ICertificateValidatorEx?> validators);
            await using var certificateManager = new CertificateManager(m_telemetry);
            var configuration = new ApplicationConfiguration(m_telemetry);
            await using var channelManager = new ClientChannelManager(configuration, m_telemetry, bindings);
            var factory = new SessionlessClientFactory(configuration, channelManager, m_telemetry);

            using ITransportChannel shared = await new ChannelManagerSessionFactory(channelManager, m_telemetry)
                .CreateChannelAsync(
                    configuration,
                    connection: null,
                    endpoint,
                    updateBeforeConnect: false,
                    checkDomain: false)
                .ConfigureAwait(false);
            configuration.CertificateManager = certificateManager;

            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                () => factory.CreateAsync(endpoint)).ConfigureAwait(false))!;

            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(validators, Is.EqualTo(new ICertificateValidatorEx?[] { null }));

            // The client gets a new channel once nobody uses this one. Only CloseAsync waits for that.
            await shared.CloseAsync().ConfigureAwait(false);
            using SessionlessClient client = await factory.CreateAsync(endpoint).ConfigureAwait(false);
            Assert.That(validators, Is.EqualTo(new ICertificateValidatorEx?[] { null, certificateManager }));
        }

        /// <summary>
        /// A client does not send its access token over a new connection that was opened after the
        /// configuration has lost its CertificateManager.
        /// </summary>
        [Test]
        public async Task ANewConnectionWithoutACertificateManagerIsNotUsedAsync()
        {
            ConfiguredEndpoint endpoint = CreateEndpoint(Profiles.HttpsBinaryTransport);
            endpoint.Description.EndpointUrl = "https://localhost:4843";
            Mock<ITransportChannel> channel = CreateChannel(
                endpoint, out ITransportChannelBindings bindings, out List<ICertificateValidatorEx?> validators);
            channel
                .Setup(value => value.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<IServiceResponse>(new ServiceFault
                {
                    ResponseHeader = new ResponseHeader { ServiceResult = StatusCodes.BadServiceUnsupported }
                }));
            await using var certificateManager = new CertificateManager(m_telemetry);
            var configuration = new ApplicationConfiguration(m_telemetry) { CertificateManager = certificateManager };
            await using var channelManager = new ClientChannelManager(configuration, m_telemetry, bindings);
            using SessionlessClient client = await new SessionlessClientFactory(
                configuration, channelManager, m_telemetry).CreateAsync(endpoint).ConfigureAwait(false);
            client.AccessToken = "token";

            Assert.That(await ReadAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.BadServiceUnsupported));
            configuration.CertificateManager = null!;
            await client.TransportChannel.ReconnectAsync().ConfigureAwait(false);
            Assert.That(await ReadAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.BadConfigurationError));

            Assert.That(validators, Is.EqualTo(new ICertificateValidatorEx?[] { certificateManager, null }));
            channel.Verify(
                value => value.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()),
                Times.Once());

            async Task<StatusCode> ReadAsync()
            {
                ArrayOf<ReadValueId> nodesToRead =
                [
                    new ReadValueId { NodeId = VariableIds.Server_ServerArray, AttributeId = Attributes.Value }
                ];
                ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await client.ReadAsync(
                        null, 0, TimestampsToReturn.Neither, nodesToRead, CancellationToken.None)
                        .ConfigureAwait(false)).ConfigureAwait(false))!;
                return failure.StatusCode;
            }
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

        /// <summary>
        /// Creates bindings that always have the same channel, which can be opened again and again.
        /// </summary>
        /// <param name="endpoint">The endpoint of the channel.</param>
        /// <param name="bindings">The bindings.</param>
        /// <param name="validators">The validators the channel was opened with.</param>
        private Mock<ITransportChannel> CreateChannel(
            ConfiguredEndpoint endpoint,
            out ITransportChannelBindings bindings,
            out List<ICertificateValidatorEx?> validators)
        {
            var opened = new List<ICertificateValidatorEx?>();
            var channel = new Mock<ITransportChannel>();
            channel.SetupGet(value => value.EndpointDescription).Returns(endpoint.Description);
            channel.SetupGet(value => value.MessageContext).Returns(ServiceMessageContext.Create(m_telemetry));
            channel.As<ISecureChannel>()
                .Setup(value => value.OpenAsync(
                    It.IsAny<Uri>(), It.IsAny<TransportChannelSettings>(), It.IsAny<CancellationToken>()))
                .Returns((Uri _, TransportChannelSettings settings, CancellationToken _) =>
                {
                    opened.Add(settings.CertificateValidator);
                    return default;
                });
            var channels = new Mock<ITransportChannelBindings>();
            channels.Setup(value => value.Create(It.IsAny<string>(), It.IsAny<ITelemetryContext>()))
                .Returns(channel.Object);
            bindings = channels.Object;
            validators = opened;
            return channel;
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
