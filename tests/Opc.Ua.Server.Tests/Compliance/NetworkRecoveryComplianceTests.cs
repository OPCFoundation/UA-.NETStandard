// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Reconnect and network recovery of the reference server (Server test
    /// suite, Behavior Testing / Reconnect, Network Recovery). The client
    /// connects through a TCP forwarder that drops every connection and
    /// refuses new ones for a while, which is what the client sees when the
    /// server computer loses its network. A break shorter than the session
    /// timeout keeps the session and its subscription on the server; the
    /// client reactivates the session on a new SecureChannel and receives
    /// data again. A break longer than the session timeout makes the server
    /// close the session; its subscription stays until its own lifetime ends
    /// and can be transferred. The client then gets
    /// Bad_SessionIdInvalid and opens a new session. The lab runs breaks of
    /// minutes; the tests scale them down with the session timeout.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class NetworkRecoveryComplianceTests
    {
        private const uint kShortSessionTimeout = 3_000;

        private ITelemetryContext m_telemetry = null!;
        private string m_pkiRoot = null!;
        private ServerFixture<ReferenceServer> m_server = null!;
        private NetworkBreakProxy m_proxy = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            m_server = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true
            };
            await m_server.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_server.Config.ServerConfiguration!.MinSessionTimeout = (int)kShortSessionTimeout;
            await m_server.StartAsync(m_pkiRoot).ConfigureAwait(false);
            m_proxy = new NetworkBreakProxy(m_server.Port);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_proxy != null)
            {
                await m_proxy.DisposeAsync().ConfigureAwait(false);
            }
            if (m_server != null)
            {
                await m_server.StopAsync().ConfigureAwait(false);
            }
            try
            {
                Directory.Delete(m_pkiRoot, true);
            }
            catch (IOException)
            {
                // best effort
            }
            catch (UnauthorizedAccessException)
            {
                // best effort
            }
        }

        [TearDown]
        public void TearDown()
        {
            m_proxy.Restore();
        }

        /// <summary>
        /// 001 and 003: the network is down for a time shorter than the
        /// session timeout. The session and its subscription survive on the
        /// server; the client reconnects (ActivateSession on a new channel)
        /// and data changes are delivered again.
        /// </summary>
        [Test]
        [Property("Compliance", "Reconnect, Network Recovery | 001")]
        [Property("Compliance", "Reconnect, Network Recovery | 003")]
        public async Task ShortNetworkBreakKeepsSessionAndSubscriptionAsync([Values(1, 4)] int seconds)
        {
            await using ClientFixture client = await CreateClientAsync(30_000).ConfigureAwait(false);
            Client.ISession session = await ConnectThroughProxyAsync(client).ConfigureAwait(false);
            try
            {
                NodeId sessionId = session.SessionId;
                var notifications = new NotificationCounter();
                Client.Subscription subscription = await SubscribeAsync(session, notifications).ConfigureAwait(false);
                await notifications.WaitForMoreAsync().ConfigureAwait(false);

                m_proxy.Break();
                await Task.Delay(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
                Assert.That(ServerHasSession(sessionId), Is.True, "the server keeps the session during the break");
                m_proxy.Restore();

                await ReconnectAsync(session).ConfigureAwait(false);
                Assert.That(session.SessionId, Is.EqualTo(sessionId), "the client resumed the same session");
                await notifications.WaitForMoreAsync().ConfigureAwait(false);
                Assert.That(ServerHasSubscription(subscription.Id), Is.True);
            }
            finally
            {
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 002: the network is down longer than the session timeout, so the
        /// server closes the session. Its subscription stays until its own
        /// lifetime ends (OPC 10000-4 5.14.7). After the network returns the
        /// old session is rejected, and a new session works and takes the
        /// subscription over with TransferSubscriptions.
        /// </summary>
        [Test]
        [Property("Compliance", "Reconnect, Network Recovery | 002")]
        public async Task LongNetworkBreakExpiresSessionAndClientStartsNewOneAsync()
        {
            await using ClientFixture client = await CreateClientAsync(kShortSessionTimeout).ConfigureAwait(false);
            Client.ISession session = await ConnectThroughProxyAsync(client).ConfigureAwait(false);
            Client.ISession? replacement = null;
            try
            {
                NodeId sessionId = session.SessionId;
                var notifications = new NotificationCounter();
                Client.Subscription subscription = await SubscribeAsync(session, notifications).ConfigureAwait(false);
                uint subscriptionId = subscription.Id;

                m_proxy.Break();
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    while (ServerHasSession(sessionId))
                    {
                        await Task.Delay(250, cts.Token).ConfigureAwait(false);
                    }
                }
                // OPC 10000-4 5.14.7: the subscriptions of a timed out session stay
                // until their own lifetime ends, so that a new session can take them over.
                Assert.That(ServerHasSubscription(subscriptionId), Is.True,
                    "the subscription outlives the expired session");
                m_proxy.Restore();

                ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await session.ReconnectAsync(null, null, CancellationToken.None).ConfigureAwait(false));
                Assert.That(sre.StatusCode, Is.AnyOf(
                    StatusCodes.BadSessionIdInvalid,
                    StatusCodes.BadSessionClosed,
                    StatusCodes.BadSessionNotActivated));

                replacement = await ConnectThroughProxyAsync(client).ConfigureAwait(false);
                DataValue state = await replacement.ReadValueAsync(VariableIds.Server_ServerStatus_State)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(state.StatusCode), Is.True);
                TransferSubscriptionsResponse transferred = await replacement.TransferSubscriptionsAsync(
                    null, new[] { subscriptionId }.ToArrayOf(), true, CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(transferred.Results[0].StatusCode), Is.True,
                    "the new session takes over the subscription: " + transferred.Results[0].StatusCode);
                await replacement.DeleteSubscriptionsAsync(null, new[] { subscriptionId }.ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                session.Dispose();
                if (replacement != null)
                {
                    await CloseAsync(replacement).ConfigureAwait(false);
                }
            }
        }

        private async Task<ClientFixture> CreateClientAsync(uint sessionTimeout)
        {
            var client = new ClientFixture(m_telemetry) { SessionTimeout = sessionTimeout, OperationTimeout = 5_000 };
            await client.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            return client;
        }

        private async Task<Client.ISession> ConnectThroughProxyAsync(ClientFixture client)
        {
            var serverUrl = new Uri($"opc.tcp://localhost:{m_server.Port}/{nameof(ReferenceServer)}");
            ArrayOf<EndpointDescription> endpoints = await client.GetEndpointsAsync(serverUrl).ConfigureAwait(false);
            EndpointDescription description = ClientFixture.SelectEndpoint(
                client.Config, endpoints, serverUrl, SecurityPolicies.Basic256Sha256);
            description.EndpointUrl = $"opc.tcp://localhost:{m_proxy.Port}/{nameof(ReferenceServer)}";
            var configuration = EndpointConfiguration.Create(client.Config);
            configuration.OperationTimeout = client.OperationTimeout;
            return await client.ConnectAsync(new ConfiguredEndpoint(null, description, configuration))
                .ConfigureAwait(false);
        }

        private static async Task<Client.Subscription> SubscribeAsync(Client.ISession session, NotificationCounter counter)
        {
            var subscription = new Client.Subscription(session.MessageContext.Telemetry)
            {
                DisplayName = "network recovery",
                PublishingInterval = 200,
                KeepAliveCount = 5,
                LifetimeCount = 300,
                PublishingEnabled = true
            };
            session.AddSubscription(subscription);
            await subscription.CreateAsync().ConfigureAwait(false);
            var item = new Client.MonitoredItem(subscription.DefaultItem)
            {
                StartNodeId = VariableIds.Server_ServerStatus_CurrentTime,
                SamplingInterval = 200
            };
            item.Notification += (_, e) =>
            {
                if (e.NotificationValue is MonitoredItemNotification)
                {
                    counter.Increment();
                }
            };
            subscription.AddItem(item);
            await subscription.ApplyChangesAsync().ConfigureAwait(false);
            return subscription;
        }

        private static async Task ReconnectAsync(Client.ISession session)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                try
                {
                    await session.ReconnectAsync(null, null, cts.Token).ConfigureAwait(false);
                    return;
                }
                catch (ServiceResultException sre) when (
                    !cts.IsCancellationRequested &&
                    sre.StatusCode != StatusCodes.BadSessionIdInvalid)
                {
                    // the network may need a moment; the lab client retries too
                    await Task.Delay(500, cts.Token).ConfigureAwait(false);
                }
            }
        }

        private bool ServerHasSession(NodeId sessionId)
        {
            foreach (Server.ISession serverSession in m_server.Server.CurrentInstance.SessionManager.GetSessions())
            {
                if (serverSession.Id == sessionId)
                {
                    return true;
                }
            }
            return false;
        }

        private bool ServerHasSubscription(uint subscriptionId)
        {
            foreach (ISubscription subscription in m_server.Server.CurrentInstance.SubscriptionManager.GetSubscriptions())
            {
                if (subscription.Id == subscriptionId)
                {
                    return true;
                }
            }
            return false;
        }

        private static async Task CloseAsync(Client.ISession session)
        {
            try
            {
                if (session.Connected)
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }
            }
            catch (ServiceResultException)
            {
                // best effort
            }
            session.Dispose();
        }

        private sealed class NotificationCounter
        {
            private int m_count;

            public void Increment()
            {
                Interlocked.Increment(ref m_count);
            }

            public async Task WaitForMoreAsync()
            {
                int start = Volatile.Read(ref m_count);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (Volatile.Read(ref m_count) < start + 2)
                {
                    await Task.Delay(100, cts.Token).ConfigureAwait(false);
                }
            }
        }
    }
}
