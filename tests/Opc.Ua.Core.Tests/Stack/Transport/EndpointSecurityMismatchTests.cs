// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// A security mode other than None needs a security policy other than None.
    /// The mismatch is rejected before a transport exists.
    /// </summary>
    [TestFixture]
    [Category("TcpTransport")]
    [Category("Security")]
    [Parallelizable]
    public sealed class EndpointSecurityMismatchTests
    {
        private const string kTransportCreated = "The transport was created.";

        [TestCase(MessageSecurityMode.None, SecurityPolicies.None, false, false)]
        [TestCase(MessageSecurityMode.None, null, false, false)]
        [TestCase(MessageSecurityMode.Sign, SecurityPolicies.None, true, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None, true, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, "None", true, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, "", true, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, null, true, false)]
        [TestCase(MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, false, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, false, true)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, "urn:test:unknown", false, true)]
        public void RulesClassifyModeAndPolicy(
            MessageSecurityMode mode,
            string? policy,
            bool mismatch,
            bool confidential)
        {
            Assert.That(MessageSecurityRules.IsMismatch(mode, policy), Is.EqualTo(mismatch));
            Assert.That(MessageSecurityRules.ProvidesConfidentiality(mode, policy), Is.EqualTo(confidential));
        }

        [TestCase(MessageSecurityMode.Sign, true)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, true)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, false)]
        public void ClientChannelRejectsMismatch(MessageSecurityMode mode, bool withCertificate)
        {
            using Certificate? certificate = withCertificate ? CreateCertificate() : null;
            Mock<IUaSCByteTransportFactory> factory = CreateTransportFactory();

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => CreateClientChannel(factory.Object, mode, SecurityPolicies.None, certificate).Dispose())!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            VerifyNoTransport(factory);
        }

        [TestCase(MessageSecurityMode.None, SecurityPolicies.None)]
        [TestCase(MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256)]
        public void ClientChannelAcceptsMatchingModeAndPolicy(MessageSecurityMode mode, string policy)
        {
            using Certificate certificate = CreateCertificate();
            using UaSCUaBinaryClientChannel channel = CreateClientChannel(
                CreateTransportFactory().Object, mode, policy, certificate.AddRef());

            Assert.That(channel.EndpointDescription!.SecurityMode, Is.EqualTo(mode));
        }

        /// <summary>
        /// A shared manager keeps the client certificate of an earlier secured
        /// connection. It must not reach the wire for a mismatched endpoint. The
        /// other cases show that the same setup does get as far as the transport.
        /// </summary>
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None, false)]
        [TestCase(MessageSecurityMode.Sign, SecurityPolicies.None, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, true)]
        [TestCase(MessageSecurityMode.None, SecurityPolicies.None, true)]
        [CancelAfter(30000)]
        public async Task SharedManagerWithStaleClientCertificateAsync(
            MessageSecurityMode mode,
            string policy,
            bool reachesTransport)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate serverCertificate = CreateCertificate();
            using Certificate clientCertificate = CreateCertificate();
            Mock<IUaSCByteTransportFactory> factory = CreateTransportFactory();
            var bindings = new Mock<ITransportChannelBindings>();
            bindings.Setup(b => b.Create(It.IsAny<string>(), It.IsAny<ITelemetryContext>()))
                .Returns(() => new UaSCUaBinaryTransportChannel(factory.Object, telemetry));
            await using var manager = new ClientChannelManager(
                new ApplicationConfiguration(telemetry), telemetry, bindings.Object);
            manager.UpdateClientCertificate(clientCertificate.AddRef(), null);

            var endpoint = new ConfiguredEndpoint { Configuration = new EndpointConfiguration { OperationTimeout = 5000 } };
            endpoint.Description.EndpointUrl = "opc.tcp://localhost:4840";
            endpoint.Description.SecurityMode = mode;
            endpoint.Description.SecurityPolicyUri = policy;
            endpoint.Description.ServerCertificate = serverCertificate.RawData.ToByteString();
            var participant = new Mock<IReconnectParticipant>();
            participant.SetupGet(p => p.Id).Returns("p1");
            participant.SetupGet(p => p.Endpoint).Returns(endpoint);

            Exception exception = (await Assert.CatchAsync(
                async () => await manager.GetAsync(participant.Object).ConfigureAwait(false))
                .ConfigureAwait(false))!;

            if (reachesTransport)
            {
                Assert.That(exception.ToString(), Does.Contain(kTransportCreated));
                return;
            }
            Assert.That(exception, Is.InstanceOf<ServiceResultException>());
            Assert.That(
                ((ServiceResultException)exception).StatusCode,
                Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            VerifyNoTransport(factory);
        }

        /// <summary>
        /// The configuration loader drops the entry and keeps the usable ones.
        /// </summary>
        [Test]
        public void ServerConfigurationDropsMismatch()
        {
            var configuration = new ServerConfiguration
            {
                SecurityPolicies =
                [
                    CreatePolicy(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None),
                    CreatePolicy(MessageSecurityMode.Sign, SecurityPolicies.None),
                    CreatePolicy(MessageSecurityMode.None, SecurityPolicies.None),
                    CreatePolicy(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256)
                ]
            };

            configuration.ValidateSecurityPolicies();

            Assert.That(configuration.SecurityPolicies, Has.Count.EqualTo(2));
            Assert.That(configuration.SecurityPolicies[0].SecurityMode, Is.EqualTo(MessageSecurityMode.None));
            Assert.That(
                configuration.SecurityPolicies[1].SecurityPolicyUri,
                Is.EqualTo(SecurityPolicies.Basic256Sha256));
        }

        /// <summary>
        /// A policy set through the API bypasses the loader, so the start fails.
        /// </summary>
        [Test]
        public async Task ServerStartRejectsMismatchAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var configuration = new ApplicationConfiguration(telemetry)
            {
                ApplicationUri = "urn:localhost:mismatch",
                ServerConfiguration = new ServerConfiguration
                {
                    SecurityPolicies = [CreatePolicy(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None)]
                }
            };
            using var server = new ServerBase(telemetry);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await server.StartAsync(configuration).ConfigureAwait(false))
                .ConfigureAwait(false))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(exception.Message, Does.Contain("security policy other than None"));
        }

        private static ServerSecurityPolicy CreatePolicy(MessageSecurityMode mode, string policy)
        {
            return new ServerSecurityPolicy { SecurityMode = mode, SecurityPolicyUri = policy };
        }

        private static Certificate CreateCertificate()
        {
            return DefaultCertificateFactory.Instance.CreateCertificate("CN=mismatch").CreateForRSA();
        }

        private static Mock<IUaSCByteTransportFactory> CreateTransportFactory()
        {
            var factory = new Mock<IUaSCByteTransportFactory>();
            factory.SetupGet(f => f.Implementation).Returns("UA-FAKE");
            factory.Setup(f => f.Create(
                    It.IsAny<BufferManager>(), It.IsAny<int>(), It.IsAny<ITelemetryContext>()))
                .Throws(new ServiceResultException(StatusCodes.BadNotSupported, kTransportCreated));
            return factory;
        }

        /// <summary>
        /// Without a transport nothing can have been written.
        /// </summary>
        private static void VerifyNoTransport(Mock<IUaSCByteTransportFactory> factory)
        {
            factory.Verify(f => f.Create(
                It.IsAny<BufferManager>(), It.IsAny<int>(), It.IsAny<ITelemetryContext>()), Times.Never);
        }

        private static UaSCUaBinaryClientChannel CreateClientChannel(
            IUaSCByteTransportFactory factory,
            MessageSecurityMode mode,
            string policy,
            Certificate? clientCertificate)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            return new UaSCUaBinaryClientChannel(
                "mismatch",
                new BufferManager(nameof(EndpointSecurityMismatchTests), 65536, telemetry),
                factory,
                new ChannelQuotas(ServiceMessageContext.Create(telemetry)),
                clientCertificate,
                null,
                null,
                new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://localhost:4840",
                    SecurityMode = mode,
                    SecurityPolicyUri = policy
                },
                telemetry);
        }
    }
}
