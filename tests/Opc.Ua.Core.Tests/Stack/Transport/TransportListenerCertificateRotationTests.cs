// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// Unit tests for the
    /// <see cref="ITransportListenerCertificateRotation"/> capability
    /// added to <see cref="TcpTransportListener"/> and
    /// <see cref="HttpsTransportListener"/> per OPC UA Part 12 §7.10.9
    /// (ApplyChanges → force renegotiate affected SecureChannels).
    /// </summary>
    [TestFixture]
    [Category("TransportListenerCertificateRotation")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class TransportListenerCertificateRotationTests
    {
        private ITelemetryContext m_telemetry;

        [OneTimeSetUp]
        protected void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
        }

        /// <summary>
        /// The TCP listener implements the optional rotation capability
        /// so <c>ServerConfigurationService</c> ApplyChanges can fan out
        /// post-response channel cuts.
        /// </summary>
        [Test]
        public async Task TcpTransportListenerImplementsCertificateRotationCapabilityAsync()
        {
            await using var listener = new TcpTransportListener(m_telemetry);
            Assert.That(listener, Is.InstanceOf<ITransportListenerCertificateRotation>());
        }

        /// <summary>
        /// The HTTPS listener implements the optional rotation capability
        /// so ApplyChanges can drive a Stop+Start cycle on the Kestrel
        /// host that owns the TLS certificate.
        /// </summary>
        [Test]
        public async Task HttpsTransportListenerImplementsCertificateRotationCapabilityAsync()
        {
            await using var listener = new HttpsTransportListener(Utils.UriSchemeHttps, m_telemetry);
            Assert.That(listener, Is.InstanceOf<ITransportListenerCertificateRotation>());
        }

        /// <summary>
        /// Calling <see cref="ITransportListenerCertificateRotation.CloseChannelsForCertificate"/>
        /// on a fresh, never-opened TCP listener with no channels must
        /// return an empty list rather than throwing.
        /// </summary>
        [Test]
        public async Task TcpListenerCloseChannelsForCertificateOnEmptyListenerReturnsEmptyAsync()
        {
            await using var listener = new TcpTransportListener(m_telemetry);
            using Certificate oldCertificate = CreateSelfSigned("CN=Old");

            System.Collections.Generic.IReadOnlyList<string> closed =
                await CallCloseChannelsForCertificateAsync(listener, oldCertificate).ConfigureAwait(false);

            Assert.That(closed, Is.Not.Null);
            Assert.That(closed, Is.Empty);
        }

        /// <summary>
        /// Passing a <c>null</c> certificate is a contract violation and
        /// must surface an <see cref="ArgumentNullException"/> rather
        /// than corrupting the channel map.
        /// </summary>
        [Test]
        public async Task TcpListenerCloseChannelsForCertificateRejectsNullAsync()
        {
            await using var listener = new TcpTransportListener(m_telemetry);

            Assert.That(
                () => CallCloseChannelsForCertificateAsync(listener, null!),
                Throws.InstanceOf<ArgumentNullException>());
        }

        /// <summary>
        /// HTTPS rotation is a no-op when the listener is not opened —
        /// <see cref="HttpsTransportListener.StopAsync"/> and
        /// <see cref="HttpsTransportListener.StartAsync"/> must be safe in
        /// that state.
        /// </summary>
        [Test]
        public async Task HttpsListenerCloseChannelsForCertificateOnUnopenedListenerIsSafeAsync()
        {
            await using var listener = new HttpsTransportListener(Utils.UriSchemeHttps, m_telemetry);
            using Certificate oldCertificate = CreateSelfSigned("CN=Old");

            System.Collections.Generic.IReadOnlyList<string> closed =
                await CallCloseChannelsForCertificateAsync(listener, oldCertificate).ConfigureAwait(false);

            Assert.That(closed, Is.Not.Null);
            Assert.That(closed, Is.Empty);
        }

        /// <summary>
        /// Passing a <c>null</c> certificate to the HTTPS listener is
        /// also a contract violation.
        /// </summary>
        [Test]
        public async Task HttpsListenerCloseChannelsForCertificateRejectsNullAsync()
        {
            await using var listener = new HttpsTransportListener(Utils.UriSchemeHttps, m_telemetry);

            Assert.That(
                () => CallCloseChannelsForCertificateAsync(listener, null!),
                Throws.InstanceOf<ArgumentNullException>());
        }

        /// <summary>
        /// The certificate is shared by two certificate slots and one of them is
        /// rotated: the TCP listener closes the channels of the rotated slot and
        /// keeps the channels of the other one.
        /// </summary>
        [Test]
        public async Task TcpListenerClosesOnlyChannelsOfTheRotatedCertificateSlotAsync()
        {
            using Certificate shared = CreateSelfSigned("CN=Shared Slot");
            using Certificate renewed = CreateSelfSigned("CN=Renewed Slot");
            var slots = new Dictionary<string, Certificate>
            {
                [SecurityPolicies.Basic256Sha256] = shared,
                [SecurityPolicies.Aes256_Sha256_RsaPss] = shared
            };
            await using var listener = new TcpTransportListener(m_telemetry);
            FieldInfo listenerRegistry = typeof(TcpTransportListener)
                .GetField("m_serverCertificates", BindingFlags.NonPublic | BindingFlags.Instance)!;
            listenerRegistry.SetValue(listener, CreateRegistry(slots));
            ICertificateRegistry registry = CurrentCertificateRegistry.Create(
                () => (ICertificateRegistry)listenerRegistry.GetValue(listener)!);
            using RotationTestChannel rotated = CreateChannel(1, SecurityPolicies.Basic256Sha256, registry);
            using RotationTestChannel other = CreateChannel(2, SecurityPolicies.Aes256_Sha256_RsaPss, registry);
            typeof(TcpTransportListener)
                .GetField("m_channels", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(listener, new ConcurrentDictionary<uint, TcpListenerChannel>
                {
                    [1] = rotated,
                    [2] = other
                });

            Assert.That(
                await CallCloseChannelsForCertificateAsync(listener, shared).ConfigureAwait(false),
                Is.Empty,
                "The certificate is current for both slots.");

            // The listener gets a new registry after the channels were created.
            listenerRegistry.SetValue(listener, CreateRegistry(new Dictionary<string, Certificate>
            {
                [SecurityPolicies.Basic256Sha256] = renewed,
                [SecurityPolicies.Aes256_Sha256_RsaPss] = shared
            }));
            IReadOnlyList<string> closed =
                await CallCloseChannelsForCertificateAsync(listener, shared).ConfigureAwait(false);

            Assert.That(closed, Is.EqualTo([rotated.GlobalChannelId]));
            Assert.That(rotated.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            Assert.That(other.CurrentState, Is.EqualTo(TcpChannelState.Open));
        }

        /// <summary>
        /// While the TLS certificate is unchanged, the HTTPS listener closes only
        /// the WSS channels that use the replaced certificate, accepted and
        /// outbound, and does not restart its host.
        /// </summary>
        [Test]
        public async Task HttpsListenerWithCurrentTlsCertificateClosesOnlyChannelsOfTheOldCertificateAsync()
        {
            using Certificate tls = CreateSelfSigned("CN=Tls");
            using Certificate replaced = CreateSelfSigned("CN=Replaced");
            using Certificate current = CreateSelfSigned("CN=Current");
            var slots = new Dictionary<string, Certificate>
            {
                [SecurityPolicies.Https] = tls,
                [SecurityPolicies.Basic256Sha256] = replaced
            };
            ICertificateRegistry registry = CreateRegistry(slots);
            using RotationTestChannel oldAccepted = CreateChannel(1, SecurityPolicies.Basic256Sha256, registry);
            using RotationTestChannel oldOutbound = CreateChannel(2, SecurityPolicies.Basic256Sha256, registry);
            slots[SecurityPolicies.Basic256Sha256] = current;
            using RotationTestChannel newAccepted = CreateChannel(3, SecurityPolicies.Basic256Sha256, registry);
            using RotationTestChannel newOutbound = CreateChannel(4, SecurityPolicies.Basic256Sha256, registry);

            await using var listener = new HttpsTransportListener(Utils.UriSchemeWss, m_telemetry);
            FieldInfo pinned = GetHttpsField("m_pinnedServerCert");
            GetHttpsField("m_descriptions").SetValue(listener, new List<EndpointDescription>());
            GetHttpsField("m_serverCertProvider").SetValue(listener, registry);
            pinned.SetValue(listener, tls.AddRef());
            object? pinnedBefore = pinned.GetValue(listener);
            var accepted = (ConcurrentDictionary<uint, TcpListenerChannel>)
                GetHttpsField("m_wssChannels").GetValue(listener)!;
            accepted[1] = oldAccepted;
            accepted[3] = newAccepted;
            var outbound = (ConcurrentDictionary<TcpServerChannel, byte>)
                GetHttpsField("m_reverseConnectChannels").GetValue(listener)!;
            outbound[oldOutbound] = 0;
            outbound[newOutbound] = 0;

            IReadOnlyList<string> closed =
                await CallCloseChannelsForCertificateAsync(listener, replaced).ConfigureAwait(false);

            Assert.That(closed, Is.EquivalentTo([oldAccepted.GlobalChannelId, oldOutbound.GlobalChannelId]));
            Assert.That(oldAccepted.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            Assert.That(oldOutbound.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            Assert.That(newAccepted.CurrentState, Is.EqualTo(TcpChannelState.Open));
            Assert.That(newOutbound.CurrentState, Is.EqualTo(TcpChannelState.Open));
            Assert.That(pinned.GetValue(listener), Is.SameAs(pinnedBefore), "The host was not restarted.");
        }

        /// <summary>
        /// The registry of the listener is replaced while the cut waits for a busy
        /// channel: the cut compares with the new registry and closes the channel.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CutWaitingForABusyChannelComparesWithTheReplacedRegistryAsync(bool webSocket)
        {
            using Certificate tls = CreateSelfSigned("CN=Tls");
            using Certificate replaced = CreateSelfSigned("CN=Replaced");
            using Certificate current = CreateSelfSigned("CN=Current");
            await using ITransportListener listener = webSocket
                ? new HttpsTransportListener(Utils.UriSchemeWss, m_telemetry)
                : new TcpTransportListener(m_telemetry);
            FieldInfo listenerRegistry = webSocket
                ? GetHttpsField("m_serverCertProvider")
                : typeof(TcpTransportListener)
                    .GetField("m_serverCertificates", BindingFlags.NonPublic | BindingFlags.Instance)!;
            listenerRegistry.SetValue(listener, CreateRegistry(new Dictionary<string, Certificate>
            {
                [SecurityPolicies.Https] = tls,
                [SecurityPolicies.Basic256Sha256] = replaced
            }));
            using RotationTestChannel channel = CreateChannel(
                1,
                SecurityPolicies.Basic256Sha256,
                CurrentCertificateRegistry.Create(
                    () => (ICertificateRegistry)listenerRegistry.GetValue(listener)!));
            if (webSocket)
            {
                GetHttpsField("m_descriptions").SetValue(listener, new List<EndpointDescription>());
                GetHttpsField("m_pinnedServerCert").SetValue(listener, tls.AddRef());
                ((ConcurrentDictionary<uint, TcpListenerChannel>)
                    GetHttpsField("m_wssChannels").GetValue(listener)!)[1] = channel;
            }
            else
            {
                typeof(TcpTransportListener)
                    .GetField("m_channels", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(listener, new ConcurrentDictionary<uint, TcpListenerChannel> { [1] = channel });
            }

            Task<IReadOnlyList<string>> cut;
            using (await channel.Gate.EnterAsync().ConfigureAwait(false))
            {
                cut = Task.Run(() => CallCloseChannelsForCertificateAsync(listener, replaced));
                Assert.That(
                    SpinWait.SpinUntil(() => IsWaitedFor(channel.Gate), TimeSpan.FromSeconds(30)),
                    Is.True,
                    "The cut waits for the channel.");
                listenerRegistry.SetValue(listener, CreateRegistry(new Dictionary<string, Certificate>
                {
                    [SecurityPolicies.Https] = tls,
                    [SecurityPolicies.Basic256Sha256] = current
                }));
            }

            Assert.That(await cut.ConfigureAwait(false), Is.EqualTo([channel.GlobalChannelId]));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
        }

        private static bool IsWaitedFor(ChannelGate gate)
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            return Equals(
                typeof(ChannelGate).GetField("m_state", flags)!.GetValue(gate),
                typeof(ChannelGate).GetField("kContended", flags)!.GetRawConstantValue());
        }

        private static FieldInfo GetHttpsField(string name)
        {
            return typeof(HttpsTransportListener).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        }

        private static ICertificateRegistry CreateRegistry(Dictionary<string, Certificate> slots)
        {
            var registry = new Mock<ICertificateRegistry>();
            registry.Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns((string policy) =>
                {
                    using var issuers = new CertificateCollection();
                    return new CertificateEntry(
                        slots[policy], issuers, ObjectTypeIds.RsaSha256ApplicationCertificateType);
                });
            return registry.Object;
        }

        private RotationTestChannel CreateChannel(
            uint channelId,
            string securityPolicyUri,
            ICertificateRegistry registry)
        {
            var owner = new Mock<ITcpChannelListener>();
            owner.SetupGet(l => l.EndpointUrl).Returns(new Uri(RotationTestChannel.EndpointUrl));
            return new RotationTestChannel(channelId, securityPolicyUri, registry, owner.Object, m_telemetry);
        }

        /// <summary>
        /// An open channel that took its server certificate from the registry,
        /// staged without a transport.
        /// </summary>
        private sealed class RotationTestChannel : TcpServerChannel
        {
            public const string EndpointUrl = "opc.tcp://localhost:4840";

            public RotationTestChannel(
                uint channelId,
                string securityPolicyUri,
                ICertificateRegistry registry,
                ITcpChannelListener owner,
                ITelemetryContext telemetry)
                : base(
                    "rotation",
                    owner,
                    new BufferManager("rotation-test", 8192, telemetry),
                    new ChannelQuotas(ServiceMessageContext.Create(telemetry)),
                    registry,
                    [
                        new EndpointDescription
                        {
                            EndpointUrl = EndpointUrl,
                            SecurityMode = MessageSecurityMode.SignAndEncrypt,
                            SecurityPolicyUri = securityPolicyUri
                        }
                    ],
                    telemetry)
            {
                ChannelId = channelId;
                Assert.That(SetEndpointUrl(EndpointUrl), Is.True);
                State = TcpChannelState.Open;
            }

            public TcpChannelState CurrentState => State;
        }

        private static async Task<IReadOnlyList<string>> CallCloseChannelsForCertificateAsync(
            ITransportListener listener, Certificate oldCertificate)
        {
            var rotation = (ITransportListenerCertificateRotation)listener;
            return await rotation.CloseChannelsForCertificateAsync(oldCertificate).ConfigureAwait(false);
        }

        private static Certificate CreateSelfSigned(string subjectName)
        {
            return CertificateBuilder.Create(subjectName).CreateForRSA();
        }
    }
}
