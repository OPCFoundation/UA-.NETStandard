// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.WotCon.Bindings.Mqtt;
using Opc.Ua.WotCon.Bindings.Planners;
using static Opc.Ua.WotCon.Bindings.Tests.Support.TestMqttBroker;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// End-to-end tests for the MQTT executor against an ephemeral in-process broker.
    /// </summary>
    [TestFixture]
    public sealed class MqttWotExecutorTests
    {
        private static WotProtocolBinderRegistry Registry(uint maximumPacketSize = 0)
        {
            return new WotProtocolBinderRegistry(
                        [new MqttBindingPlanner()],
                        [ new MqttWotBindingExecutor(
                    new MqttWotBindingOptions
                    {
                        ReadTimeout = TimeSpan.FromSeconds(5),
                        MaximumPacketSize = maximumPacketSize
                    }) ],
                        endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
        }

        private static WotBindingPlan Plan(WotProtocolBinderRegistry registry, string td)
        {
            return registry.Prepare(WotBindingPlanRequest.FromDocument(
                        "xid", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(td)));
        }

        [Test]
        public async Task MqttPublishSubscribeObserveEndToEnd()
        {
            int port = FreePort();
            using MqttServer broker = await StartBrokerAsync(port).ConfigureAwait(false);
            try
            {
                string td = "{\"@context\":\"https://www.w3.org/2022/wot/td/v1.1\",\"title\":\"t\"," +
                    "\"properties\":{" +
                    "\"temp\":{\"type\":\"number\",\"forms\":[{\"href\":\"mqtt://127.0.0.1:" +
                    port +
                    "/things/temp\",\"mqv:qos\":1,\"mqv:retain\":true}]}," +
                    "\"watch\":{\"type\":\"number\",\"observable\":true,\"forms\":[{\"href\":\"mqtt://127.0.0.1:" +
                    port +
                    "/things/temp\",\"mqv:qos\":1,\"op\":[\"observeproperty\"]}]}}}";

                WotProtocolBinderRegistry registry = Registry();
                WotBindingPlan plan = Plan(registry, td);
                WotCompiledForm write = plan.CompiledForms.First(
                    f => f.AffordanceName == "temp" && f.Operation == WoTBindingCapabilityEnum.WriteProperty);
                WotCompiledForm read = plan.CompiledForms.First(
                    f => f.AffordanceName == "temp" && f.Operation == WoTBindingCapabilityEnum.ReadProperty);
                WotCompiledForm observe = plan.CompiledForms.First(
                    f => f.Operation == WoTBindingCapabilityEnum.ObserveProperty);

                // Publish a retained value, then read it back.
                IWotBindingChannel writeChannel = await registry.OpenChannelAsync(write).ConfigureAwait(false);
                await using (writeChannel.ConfigureAwait(false))
                {
                    Assert.That((await writeChannel.WriteAsync(
                        new DataValue(new Variant(42L))).ConfigureAwait(false)).Success, Is.True);
                }

                IWotBindingChannel readChannel = await registry.OpenChannelAsync(read).ConfigureAwait(false);
                await using (readChannel.ConfigureAwait(false))
                {
                    WotReadResult result = await readChannel.ReadAsync().ConfigureAwait(false);
                    Assert.That(result.Success, Is.True);
                    Assert.That(result.Value.WrappedValue.AsBoxedObject(), Is.EqualTo(42L));
                }

                // Observe, then publish a new value and expect a notification.
                var received = new ConcurrentQueue<long>();
                IWotBindingChannel observeChannel = await registry.OpenChannelAsync(observe).ConfigureAwait(false);
                await using (observeChannel.ConfigureAwait(false))
                {
                    IWotSubscription subscription = await observeChannel.ObserveAsync(n =>
                    {
                        if (n.Value.WrappedValue.AsBoxedObject() is long value)
                        {
                            received.Enqueue(value);
                        }
                    }).ConfigureAwait(false);
                    await using (subscription.ConfigureAwait(false))
                    {
                        await Task.Delay(200).ConfigureAwait(false);
                        IWotBindingChannel publisher = await registry.OpenChannelAsync(write).ConfigureAwait(false);
                        await using (publisher.ConfigureAwait(false))
                        {
                            await publisher.WriteAsync(new DataValue(new Variant(77L))).ConfigureAwait(false);
                        }
                        Assert.That(await WaitForAsync(received, 77).ConfigureAwait(false), Is.True,
                            "The MQTT observe channel must deliver the published change.");
                    }
                }
            }
            finally
            {
                await broker.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Verifies that MQTT 5 CONNECT advertises the packet limit and cannot activate after a broker refusal.
        /// </summary>
        [Test]
        public async Task BrokerAuthorizationRefusalDoesNotActivateMqttChannel()
        {
            int port = FreePort();
            var attempted = new TaskCompletionSource<(MqttProtocolVersion Protocol, uint? MaximumPacketSize)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using MqttServer broker = await StartBrokerAsync(port, args =>
            {
                args.ReasonCode = MqttConnectReasonCode.NotAuthorized;
                attempted.TrySetResult((args.ProtocolVersion, args.MaximumPacketSize));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            try
            {
                string endpoint = "mqtt://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
                string td = $$"""
                    {
                      "@context":"https://www.w3.org/2022/wot/td/v1.1",
                      "title":"Denied broker",
                      "properties": {
                        "p": {"type":"number","forms":[{"href":"{{endpoint}}/status","op":"writeproperty"}]}
                      }
                    }
                    """;
                WotProtocolBinderRegistry registry = Registry(maximumPacketSize: 4096);
                WotCompiledForm form = Plan(registry, td).CompiledForms.Single();
                ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    await using IWotBindingChannel channel = await registry.OpenChannelAsync(form)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);

                Assert.That(refusal!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                (MqttProtocolVersion protocol, uint? maximumPacketSize) = await attempted.Task
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(protocol, Is.EqualTo(MqttProtocolVersion.V500));
                Assert.That(maximumPacketSize, Is.EqualTo(4096u));
            }
            finally
            {
                await broker.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Exercises the real TLS handshake and MQTT authorization without installing any trust anchors.
        /// </summary>
        [TestCase("localhost", true, true)]
        [TestCase("127.0.0.1", true, false)]
        [TestCase("localhost", false, false)]
        public async Task PinnedMqttTlsRequiresMatchingAuthorityAndExplicitTrust(
            string authority, bool trustCertificate, bool accept)
        {
            // Directly trust the test certificate without installing a root or disabling revocation checks.
            using Certificate identity = CertificateBuilder.Create("CN=localhost")
                .AddExtension(new X509SubjectAltNameExtension("urn:opcua:test:mqtt", ["localhost"]))
                .SetRSAKeySize(2048).CreateForRSA();
            using X509Certificate2 serverCertificate = identity.AsX509Certificate2();
            int port = FreePort();
            var connected = new TaskCompletionSource<MqttProtocolVersion>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            int connectAttempts = 0;
            using MqttServer broker = await StartBrokerAsync(port, args =>
            {
                Interlocked.Increment(ref connectAttempts);
                if (!args.IsSecureConnection ||
                    !string.Equals(args.UserName, k_tlsTestUser, StringComparison.Ordinal))
                {
                    args.ReasonCode = MqttConnectReasonCode.NotAuthorized;
                    return Task.CompletedTask;
                }
                connected.TrySetResult(args.ProtocolVersion);
                return Task.CompletedTask;
            }, serverCertificate).ConfigureAwait(false);
            try
            {
                var endpoint = new UriBuilder("mqtts", authority, port, "/status");
                string td = $$$"""
                    {
                      "@context":"https://www.w3.org/2022/wot/td/v1.1",
                      "title":"Test MQTT TLS endpoint",
                      "securityDefinitions":{"basic_fixture":{"scheme":"basic"}},
                      "security":"basic_fixture",
                      "properties":{
                        "p":{"type":"number","forms":[{"href":"{{{endpoint.Uri.AbsoluteUri}}}","op":"writeproperty"}]}
                      }
                    }
                    """;
                var policy = new WotEndpointPolicy { AllowLoopback = true };
                policy.AllowedHosts.Add(authority);
                policy.AllowedHosts.Add(IPAddress.Loopback.ToString());
                var options = new MqttWotBindingOptions
                {
                    PinnedAddressResolver = (_, _, _) => new ValueTask<IPAddress>(IPAddress.Loopback)
                };
                var credentials = new TestTlsCredentialProvider(trustCertificate ? serverCertificate : null);
                var executor = new MqttWotBindingExecutor(options);
                var registry = new WotProtocolBinderRegistry(
                    [new MqttBindingPlanner()], [executor], credentials, endpointPolicy: policy);
                WotCompiledForm form = Plan(registry, td).CompiledForms.Single();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

                if (accept)
                {
                    await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, deadline.Token)
                        .ConfigureAwait(false);
                    MqttProtocolVersion protocol = await connected.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                    Assert.That(protocol, Is.EqualTo(MqttProtocolVersion.V500));
                    WotWriteResult result = await channel.WriteAsync(new DataValue(Variant.From(42)), deadline.Token)
                        .ConfigureAwait(false);
                    Assert.That(result.Success, Is.True, result.Error);
                }
                else
                {
                    Exception? error = await Assert.CatchAsync<Exception>(async () =>
                    {
                        await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, deadline.Token)
                            .ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    Assert.That(IsAuthenticationFailure(error), Is.True, error?.ToString());
                    Assert.That(Volatile.Read(ref connectAttempts), Is.Zero);
                }
            }
            finally
            {
                await broker.StopAsync().ConfigureAwait(false);
            }
        }

        private static bool IsAuthenticationFailure(Exception? error)
        {
            for (; error is not null; error = error.InnerException)
            {
                if (error is AuthenticationException)
                {
                    return true;
                }
            }
            return false;
        }

        private static async Task<bool> WaitForAsync(ConcurrentQueue<long> queue, long expected)
        {
            for (int i = 0; i < 60; i++)
            {
                if (queue.Contains(expected))
                {
                    return true;
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
            return false;
        }

        private sealed class TestTlsCredentialProvider(X509Certificate2? trustAnchor) : IWotCredentialProvider
        {
            public ValueTask<WotCredential?> ResolveAsync(
                WotCredentialReference reference, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ValueTask<WotCredential?>(new WotCredential(
                    reference.Scheme,
                    properties: ImmutableDictionary<string, string>.Empty.Add("username", k_tlsTestUser),
                    trustedCertificates: trustAnchor is null ? [] : [trustAnchor]));
            }
        }

        private const string k_tlsTestUser = "loopback-fixture";
    }
}
