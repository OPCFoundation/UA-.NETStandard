// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// The WebSocket client of .NET Framework cannot ask the CertificateManager whether the TLS
    /// certificate of a server is trusted. A client that relies on it does not use such a channel.
    /// </summary>
    [TestFixture]
    [Category("SessionLess")]
    [Parallelizable]
    public sealed class WebSocketServerAuthenticationTests
    {
#if NET5_0_OR_GREATER
        private static bool IsTlsChecked => true;
#else
        private static bool IsTlsChecked => false;
#endif

        private readonly ITelemetryContext m_telemetry = NUnitTelemetryContext.Create();

        /// <summary>
        /// Nothing but TLS protects the messages of the JSON sub-protocol.
        /// </summary>
        [Test]
        public async Task AJsonWebSocketIsRefusedIfTheCertificateManagerCannotCheckTlsAsync()
        {
            var bindings = new Mock<ITransportChannelBindings>();
            bindings.Setup(b => b.Create(It.IsAny<string>(), It.IsAny<ITelemetryContext>()))
                .Returns(() => new WssJsonTransportChannel(m_telemetry));
            await using var certificateManager = new CertificateManager(m_telemetry);
            var configuration = new ApplicationConfiguration(m_telemetry) { CertificateManager = certificateManager };
            await using var manager = new ClientChannelManager(configuration, m_telemetry, bindings.Object);
            var endpoint = new ConfiguredEndpoint(null!, new EndpointDescription
            {
                EndpointUrl = "opc.wss://localhost:4843",
                TransportProfileUri = Profiles.UaWssJsonTransport,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            });
            using IManagedTransportChannel channel = await manager.GetAsync(
                new ClientChannelReconnectParticipant("test", endpoint), CancellationToken.None)
                .ConfigureAwait(false);
            var lease = (ManagedTransportChannelLease)channel;

            if (IsTlsChecked)
            {
                Assert.That(lease.RequireCertificateValidator, Throws.Nothing);
                return;
            }
            ServiceResultException refused = Assert.Throws<ServiceResultException>(
                lease.RequireCertificateValidator)!;
            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            refused = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(new ReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
        }

        /// <summary>
        /// A secure conversation checks the certificate of the server as well, but only its
        /// encryption keeps the messages from a server that TLS alone accepts.
        /// </summary>
        [TestCase(MessageSecurityMode.None, SecurityPolicies.None, false)]
        [TestCase(MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.None, false)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, true)]
        public void ABinaryWebSocketNeedsEncryptionIfTheCertificateManagerCannotCheckTls(
            MessageSecurityMode mode,
            string policy,
            bool isEncrypted)
        {
            using var channel = new WssTransportChannel(m_telemetry);
            var settings = new TransportChannelSettings
            {
                Description = new EndpointDescription
                {
                    EndpointUrl = "opc.wss://127.0.0.1:1",
                    TransportProfileUri = Profiles.UaWssTransport,
                    SecurityMode = mode,
                    SecurityPolicyUri = policy
                },
                Configuration = EndpointConfiguration.Create(),
                Factory = ServiceMessageContext.CreateEmpty(m_telemetry).Factory,
                NamespaceUris = new NamespaceTable()
            };

            // there is no server, but the channel has its settings then
            Assert.That(
                async () => await channel.OpenAsync(
                    new Uri("opc.wss://127.0.0.1:1"), settings, CancellationToken.None).ConfigureAwait(false),
                Throws.Exception);

            Assert.That(
                ((IServerAuthentication)channel).AuthenticatesServer,
                Is.EqualTo(IsTlsChecked || isEncrypted));
        }
    }
}
