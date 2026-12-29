// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Net;
#if NETFRAMEWORK
using System.Net.Security;
#endif
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if NETFRAMEWORK
using MQTTnet.Client;
#else
using MQTTnet;
#endif
using NUnit.Framework;
using Opc.Ua.WotCon.Bindings.Mqtt;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Unit tests for the MQTT transport-security policy: <c>mqtts</c> enables TLS
    /// and defaults to port 8883, credentials / trust are applied through the
    /// provider, the executor fails closed when a required credential is
    /// unresolved, and username / password material never downgrades to a
    /// plaintext connection.
    /// </summary>
    [TestFixture]
    public sealed class MqttWotConnectionTests
    {
        private static WotCompiledForm Compiled(string href, bool withSecurity)
        {
            string security = withSecurity
                ? "\"securityDefinitions\":{\"basic_sc\":{\"scheme\":\"basic\"}},\"security\":\"basic_sc\","
                : string.Empty;
            string td = "{\"@context\":\"https://www.w3.org/2022/wot/td/v1.1\",\"title\":\"t\"," +
                security +
                "\"properties\":{\"p\":{\"type\":\"number\",\"forms\":[{\"href\":\"" +
                href +
                "\",\"op\":[\"writeproperty\"]}]}}}";
            var registry = new WotProtocolBinderRegistry([new MqttBindingPlanner()]);
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "xid", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(td)));
            return plan.CompiledForms.First(f => f.Operation == WoTBindingCapabilityEnum.WriteProperty);
        }

        private static WotExecutorContext Context(IWotCredentialProvider credentials)
        {
            return new WotExecutorContext(credentials);
        }

        private static Task<MqttWotConnection.MqttWotConnectPlan> PrepareAsync(
            WotCompiledForm form, MqttWotBindingOptions options, IWotCredentialProvider credentials)
        {
            return MqttWotConnection
                .PrepareAsync(form, Context(credentials), options, "client-id", CancellationToken.None)
                .AsTask();
        }

        [Test]
        public async Task PlainMqttUsesPlaintextDefaultPort1883()
        {
            WotCompiledForm form = Compiled("mqtt://broker/things/p", withSecurity: false);

            MqttWotConnection.MqttWotConnectPlan plan = await PrepareAsync(
                form, new MqttWotBindingOptions(), NullWotCredentialProvider.Instance).ConfigureAwait(false);

            Assert.That(plan.UseTls, Is.False);
            Assert.That(plan.Port, Is.EqualTo(1883));
            Assert.That(plan.HasCredentials, Is.False);
        }

        /// <summary>
        /// Ensures a pinned IP determines the socket without replacing the original broker's TLS name.
        /// </summary>
        [Test]
        public async Task PinnedMqttAddressKeepsOriginalTlsAuthority()
        {
            WotCompiledForm form = Compiled("mqtts://broker:9943/things/p", withSecurity: false);
            var policy = new WotEndpointPolicy { AllowLoopback = true };
            policy.AllowedHosts.Add("broker");
            policy.AllowedHosts.Add(IPAddress.Loopback.ToString());
            var options = new MqttWotBindingOptions
            {
                PinnedAddressResolver = (host, port, _) =>
                {
                    Assert.That(host, Is.EqualTo("broker"));
                    Assert.That(port, Is.EqualTo(9943));
                    return new ValueTask<IPAddress>(IPAddress.Loopback);
                }
            };
            MqttWotConnection.MqttWotConnectPlan plan = await MqttWotConnection.PrepareAsync(
                form, new WotExecutorContext(endpointPolicy: policy), options, "client-id", CancellationToken.None)
                .ConfigureAwait(false);
            var channel = (MqttClientTcpOptions)plan.Options.ChannelOptions;

            Assert.That(channel.RemoteEndpoint, Is.EqualTo(new IPEndPoint(IPAddress.Loopback, 9943)));
            Assert.That(channel.TlsOptions.TargetHost, Is.EqualTo("broker"));
        }

        /// <summary>
        /// Ensures a named authority does not bypass the policy for its pinned address.
        /// </summary>
        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task PinnedMqttAddressCannotBypassEndpointPolicy(bool allowLoopback, bool allowAddress)
        {
            WotCompiledForm form = Compiled("mqtts://broker/things/p", withSecurity: true);
            var policy = new WotEndpointPolicy { AllowLoopback = allowLoopback };
            policy.AllowedHosts.Add("broker");
            if (allowAddress)
            {
                policy.AllowedHosts.Add(IPAddress.Loopback.ToString());
            }
            var options = new MqttWotBindingOptions
            {
                PinnedAddressResolver = (_, _, _) => new ValueTask<IPAddress>(IPAddress.Loopback)
            };

            ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await MqttWotConnection.PrepareAsync(
                    form, new WotExecutorContext(endpointPolicy: policy), options, "client-id", CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(refusal!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        [Test]
        public async Task MqttsEnablesTlsDefaultPort8883()
        {
            WotCompiledForm form = Compiled("mqtts://broker/things/p", withSecurity: false);

            MqttWotConnection.MqttWotConnectPlan plan = await PrepareAsync(
                form, new MqttWotBindingOptions(), NullWotCredentialProvider.Instance).ConfigureAwait(false);

            Assert.That(plan.UseTls, Is.True);
            Assert.That(plan.Port, Is.EqualTo(8883));
        }

        [Test]
        public async Task MqttsHonoursExplicitPort()
        {
            WotCompiledForm form = Compiled("mqtts://broker:9999/things/p", withSecurity: false);

            MqttWotConnection.MqttWotConnectPlan plan = await PrepareAsync(
                form, new MqttWotBindingOptions(), NullWotCredentialProvider.Instance).ConfigureAwait(false);

            Assert.That(plan.UseTls, Is.True);
            Assert.That(plan.Port, Is.EqualTo(9999));
        }

        [Test]
        public async Task MqttsWithResolvedCredentialsAppliesThem()
        {
            WotCompiledForm form = Compiled("mqtts://broker/things/p", withSecurity: true);

            MqttWotConnection.MqttWotConnectPlan plan = await PrepareAsync(
                form, new MqttWotBindingOptions(), new UserPasswordCredentialProvider()).ConfigureAwait(false);

            Assert.That(plan.UseTls, Is.True);
            Assert.That(plan.HasCredentials, Is.True);
        }

        /// <summary>
        /// Verifies custom trust never replaces broker identity validation.
        /// </summary>
        [Test]
        public async Task MqttsWithCustomTrustPreservesBrokerIdentityValidation()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=broker", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using X509Certificate2 certificate = request.CreateSelfSigned(
                new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
            WotCompiledForm form = Compiled("mqtts://broker/things/p", withSecurity: true);
            MqttWotConnection.MqttWotConnectPlan plan = await PrepareAsync(
                form, new MqttWotBindingOptions(), new UserPasswordCredentialProvider(certificate))
                .ConfigureAwait(false);
            var channel = (MqttClientTcpOptions)plan.Options.ChannelOptions;

            Assert.That(channel.TlsOptions.UseTls, Is.True);
            Assert.That(channel.TlsOptions.AllowUntrustedCertificates, Is.False);
#if NETFRAMEWORK
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            _ = chain.Build(certificate);
            Func<MqttClientCertificateValidationEventArgs, bool>? validate =
                channel.TlsOptions.CertificateValidationHandler;
            Assert.That(validate, Is.Not.Null);
            Assert.That(validate!(new MqttClientCertificateValidationEventArgs(
                certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors, channel)), Is.True);
            Assert.That(validate(new MqttClientCertificateValidationEventArgs(
                certificate, chain, SslPolicyErrors.RemoteCertificateNameMismatch, channel)), Is.False);

            // Framework certificate equality compares only issuer and serial, not the complete certificate.
            using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var otherRequest = new CertificateRequest(certificate.SubjectName, otherKey, HashAlgorithmName.SHA256);
            otherRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            byte[] serial = certificate.GetSerialNumber();
            Array.Reverse(serial);
            using X509Certificate2 other = otherRequest.Create(
                certificate.IssuerName, X509SignatureGenerator.CreateForECDsa(otherKey),
                certificate.NotBefore, certificate.NotAfter, serial);
            using var otherChain = new X509Chain();
            otherChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            _ = otherChain.Build(other);
            Assert.That(validate(new MqttClientCertificateValidationEventArgs(
                other, otherChain, SslPolicyErrors.RemoteCertificateChainErrors, channel)), Is.False);
#else
            Assert.That(channel.TlsOptions.TrustChain, Is.EqualTo(new X509Certificate2Collection(certificate)));
            Assert.That(channel.TlsOptions.CertificateValidationHandler, Is.Null);
#endif
        }

        [Test]
        public async Task MqttsRequiredCredentialUnresolvedFailsClosed()
        {
            WotCompiledForm form = Compiled("mqtts://broker/things/p", withSecurity: true);

            Assert.That(form.Security, Is.Not.Empty, "The form must declare a security scheme.");
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await PrepareAsync(
                    form, new MqttWotBindingOptions(), NullWotCredentialProvider.Instance).ConfigureAwait(false));
        }

        [Test]
        public async Task PlainMqttWithCredentialsFailsClosedNoPlaintextDowngrade()
        {
            WotCompiledForm form = Compiled("mqtt://broker/things/p", withSecurity: true);

            // The provider resolves username / password but the connection is plain
            // mqtt://, so sending the credentials would leak them in clear text.
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await PrepareAsync(
                    form, new MqttWotBindingOptions(), new UserPasswordCredentialProvider()).ConfigureAwait(false));
        }

        [Test]
        public async Task PlainMqttWithCredentialsAllowedWhenExplicitlyOptedIn()
        {
            WotCompiledForm form = Compiled("mqtt://broker/things/p", withSecurity: true);

            MqttWotConnection.MqttWotConnectPlan plan = await PrepareAsync(
                form,
                new MqttWotBindingOptions { AllowCredentialsOverPlaintext = true },
                new UserPasswordCredentialProvider()).ConfigureAwait(false);

            Assert.That(plan.UseTls, Is.False);
            Assert.That(plan.HasCredentials, Is.True);
        }

        private sealed class UserPasswordCredentialProvider : IWotCredentialProvider
        {
            public UserPasswordCredentialProvider(X509Certificate2? trustAnchor = null)
            {
                m_trustAnchor = trustAnchor;
            }

            public ValueTask<WotCredential?> ResolveAsync(
                WotCredentialReference reference, CancellationToken cancellationToken = default)
            {
                return new ValueTask<WotCredential?>(new WotCredential(
                                WotSecurityScheme.Basic,
                                properties: ImmutableDictionary<string, string>.Empty
                                    .Add("username", "device")
                                    .Add("password", "secret"),
                                trustedCertificates: m_trustAnchor is { } anchor ? [anchor] : []));
            }

            private readonly X509Certificate2? m_trustAnchor;
        }
    }
}
