// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Configurable timeouts and administrative access of the reference
    /// server (Server test suite, Best Practice - Timeouts and Best Practice
    /// - Administrative Access). The server is configured with narrow
    /// limits for the SecureChannel lifetime, the session timeout, the
    /// publishing interval and the subscription lifetime, and the tests
    /// check that the server revises client requests into those limits.
    /// Security configuration (the ServerConfiguration object) is only
    /// usable by a SecurityAdmin; anonymous and plain authenticated users are
    /// denied.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class BestPracticeConfigurationComplianceTests
    {
        private const int kSecurityTokenLifetime = 120_000;
        private const int kMinSessionTimeout = 5_000;
        private const int kMaxSessionTimeout = 60_000;
        private const int kMinPublishingInterval = 200;
        private const int kMaxPublishingInterval = 10_000;
        private const int kMinSubscriptionLifetime = 10_000;
        private const int kMaxSubscriptionLifetime = 120_000;

        private ITelemetryContext m_telemetry = null!;
        private string m_pkiRoot = null!;
        private ServerFixture<ReferenceServer> m_server = null!;
        private ClientFixture m_client = null!;
        private Uri m_url = null!;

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
            ApplicationConfiguration config = m_server.Config;
            config.TransportQuotas!.SecurityTokenLifetime = kSecurityTokenLifetime;
            ServerConfiguration server = config.ServerConfiguration!;
            server.MinSessionTimeout = kMinSessionTimeout;
            server.MaxSessionTimeout = kMaxSessionTimeout;
            server.MinPublishingInterval = kMinPublishingInterval;
            server.MaxPublishingInterval = kMaxPublishingInterval;
            server.PublishingResolution = 100;
            server.MinSubscriptionLifetime = kMinSubscriptionLifetime;
            server.MaxSubscriptionLifetime = kMaxSubscriptionLifetime;
            server.UserTokenPolicies += new UserTokenPolicy(UserTokenType.UserName);
            await m_server.StartAsync(m_pkiRoot).ConfigureAwait(false);
            m_url = new Uri($"opc.tcp://localhost:{m_server.Port}/{nameof(ReferenceServer)}");
            m_client = new ClientFixture(m_telemetry);
            await m_client.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_server != null)
            {
                await m_server.StopAsync().ConfigureAwait(false);
            }
            if (m_client != null)
            {
                await m_client.DisposeAsync().ConfigureAwait(false);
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

        /// <summary>
        /// Timeouts 001: the SecureChannel (security token) lifetime is
        /// configurable: a longer requested lifetime is revised down to the
        /// configured one, a shorter one inside the limits is granted.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Timeouts | 001")]
        public async Task SecureChannelLifetimeIsConfigurableAsync()
        {
            Assert.That(await OpenChannelAsync(3_600_000).ConfigureAwait(false), Is.EqualTo((uint)kSecurityTokenLifetime));
            Assert.That(await OpenChannelAsync(90_000).ConfigureAwait(false), Is.EqualTo(90_000u));
        }

        /// <summary>
        /// Timeouts 002: the session timeout is revised into the configured
        /// MinSessionTimeout..MaxSessionTimeout.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Timeouts | 002")]
        public async Task SessionTimeoutIsConfigurableAsync()
        {
            Assert.That(await GetRevisedSessionTimeoutAsync(3_600_000).ConfigureAwait(false),
                Is.EqualTo((double)kMaxSessionTimeout));
            Assert.That(await GetRevisedSessionTimeoutAsync(1_000).ConfigureAwait(false),
                Is.EqualTo((double)kMinSessionTimeout));
            Assert.That(await GetRevisedSessionTimeoutAsync(30_000).ConfigureAwait(false),
                Is.EqualTo(30_000d));
        }

        /// <summary>
        /// Timeouts 003: the publishing interval is revised into the
        /// configured MinPublishingInterval..MaxPublishingInterval.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Timeouts | 003")]
        public async Task PublishingIntervalIsConfigurableAsync()
        {
            await WithSessionAsync(async session =>
            {
                CreateSubscriptionResponse fast = await CreateSubscriptionAsync(session, 10, 100, 3).ConfigureAwait(false);
                Assert.That(fast.RevisedPublishingInterval, Is.EqualTo((double)kMinPublishingInterval));
                CreateSubscriptionResponse slow = await CreateSubscriptionAsync(session, 600_000, 30, 3).ConfigureAwait(false);
                Assert.That(slow.RevisedPublishingInterval, Is.LessThanOrEqualTo((double)kMaxPublishingInterval));
                await DeleteAsync(session, fast, slow).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Timeouts 004: the subscription lifetime (LifetimeCount x
        /// interval) is revised into MinSubscriptionLifetime..MaxSubscriptionLifetime.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Timeouts | 004")]
        public async Task SubscriptionLifetimeCountIsConfigurableAsync()
        {
            await WithSessionAsync(async session =>
            {
                CreateSubscriptionResponse longLived = await CreateSubscriptionAsync(session, 1000, 100_000, 3)
                    .ConfigureAwait(false);
                Assert.That(longLived.RevisedLifetimeCount * longLived.RevisedPublishingInterval,
                    Is.LessThanOrEqualTo((double)kMaxSubscriptionLifetime));
                CreateSubscriptionResponse shortLived = await CreateSubscriptionAsync(session, 1000, 3, 1)
                    .ConfigureAwait(false);
                Assert.That(shortLived.RevisedLifetimeCount * shortLived.RevisedPublishingInterval,
                    Is.GreaterThanOrEqualTo((double)kMinSubscriptionLifetime));
                Assert.That(shortLived.RevisedLifetimeCount,
                    Is.GreaterThanOrEqualTo(3 * shortLived.RevisedMaxKeepAliveCount));
                await DeleteAsync(session, longLived, shortLived).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Timeouts 005: the MaxKeepAliveCount is revised so that the
        /// keep-alive interval stays within the MaxPublishingInterval.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Timeouts | 005")]
        public async Task MaxKeepAliveCountIsConfigurableAsync()
        {
            await WithSessionAsync(async session =>
            {
                CreateSubscriptionResponse created = await CreateSubscriptionAsync(session, 1000, 1000, 100)
                    .ConfigureAwait(false);
                Assert.That(created.RevisedMaxKeepAliveCount * created.RevisedPublishingInterval,
                    Is.LessThanOrEqualTo((double)kMaxPublishingInterval));
                Assert.That(created.RevisedMaxKeepAliveCount, Is.GreaterThan(0u));
                await DeleteAsync(session, created).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Administrative Access 001: security relevant configuration (the
        /// rejected certificate list of the ServerConfiguration object) is
        /// restricted to administrators: anonymous is denied.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Administrative Access | 001")]
        public async Task SecurityConfigurationIsRestrictedToAdministratorsAsync()
        {
            Assert.That(await CallGetRejectedListAsync(null).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(StatusCode.IsGood(await CallGetRejectedListAsync(new UserIdentity("sysadmin", "demo"u8))
                .ConfigureAwait(false)), Is.True);
        }

        /// <summary>
        /// Administrative Access 002: there are several levels of access: an
        /// authenticated user without the SecurityAdmin role is denied, a
        /// SecurityAdmin is allowed.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Administrative Access | 002")]
        [Property("Compliance", "Runtime Changes | 005")]
        public async Task SeveralLevelsOfAdministrativeAccessAsync()
        {
            Assert.That(await CallGetRejectedListAsync(new UserIdentity("user1", "password"u8)).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadUserAccessDenied), "AuthenticatedUser");
            Assert.That(await CallGetRejectedListAsync(new UserIdentity("AppAdmin", Encoding.UTF8.GetBytes("demo")))
                .ConfigureAwait(false), Is.EqualTo(StatusCodes.BadUserAccessDenied), "a GDS admin is no SecurityAdmin");
            Assert.That(StatusCode.IsGood(await CallGetRejectedListAsync(new UserIdentity("SystemAdmin", Encoding.UTF8.GetBytes("demo")))
                .ConfigureAwait(false)), Is.True, "SecurityAdmin");
        }

        /// <summary>
        /// Diagnostics 001 and 003: the server has runtime diagnostics of the
        /// client/server communication (ServerDiagnostics, the session
        /// diagnostics of the connected session), and an administrator turns
        /// them off and on while the server runs (EnabledFlag); an anonymous
        /// client cannot.
        /// </summary>
        [Test]
        [Property("Compliance", "Diagnostics | 001")]
        [Property("Compliance", "Diagnostics | 003")]
        public async Task DiagnosticsAreAvailableAndSwitchableAtRuntimeAsync()
        {
            Client.ISession admin = await m_client
                .ConnectAsync(m_url, SecurityPolicies.Basic256Sha256, default,
                    new UserIdentity("SystemAdmin", Encoding.UTF8.GetBytes("demo")))
                .ConfigureAwait(false);
            Client.ISession anonymous = await m_client.ConnectAsync(m_url, SecurityPolicies.None).ConfigureAwait(false);
            try
            {
                DataValue summary = await admin
                    .ReadValueAsync(VariableIds.Server_ServerDiagnostics_ServerDiagnosticsSummary)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(summary.StatusCode), Is.True, summary.StatusCode.ToString());
                ServerDiagnosticsSummaryDataType counters = null!;
                Assert.That(summary.WrappedValue.TryGetStructure(out counters!), Is.True);
                Assert.That(counters.CurrentSessionCount, Is.GreaterThanOrEqualTo(2u));

                StatusCode denied = await WriteEnabledFlagAsync(anonymous, false).ConfigureAwait(false);
                Assert.That(StatusCode.IsBad(denied), Is.True, "an anonymous client switched the diagnostics");

                Assert.That(await WriteEnabledFlagAsync(admin, false).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
                DataValue off = await admin.ReadValueAsync(VariableIds.Server_ServerDiagnostics_EnabledFlag)
                    .ConfigureAwait(false);
                Assert.That(off.WrappedValue.TryGetValue(out bool disabled) && !disabled, Is.True);

                Assert.That(await WriteEnabledFlagAsync(admin, true).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
                DataValue on = await admin.ReadValueAsync(VariableIds.Server_ServerDiagnostics_EnabledFlag)
                    .ConfigureAwait(false);
                Assert.That(on.WrappedValue.TryGetValue(out bool enabled) && enabled, Is.True);
            }
            finally
            {
                await admin.CloseAsync().ConfigureAwait(false);
                admin.Dispose();
                await anonymous.CloseAsync().ConfigureAwait(false);
                anonymous.Dispose();
            }
        }

        private static async Task<StatusCode> WriteEnabledFlagAsync(Client.ISession session, bool enabled)
        {
            WriteValue[] writes =
            [
                new WriteValue
                {
                    NodeId = VariableIds.Server_ServerDiagnostics_EnabledFlag,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(new Variant(enabled))
                }
            ];
            WriteResponse response = await session.WriteAsync(null, writes.ToArrayOf(), CancellationToken.None)
                .ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<StatusCode> CallGetRejectedListAsync(IUserIdentity? identity)
        {
            Client.ISession session = await m_client
                .ConnectAsync(m_url, SecurityPolicies.Basic256Sha256, default, identity)
                .ConfigureAwait(false);
            try
            {
                CallMethodRequest[] request =
                [
                    new CallMethodRequest
                    {
                        ObjectId = ObjectIds.ServerConfiguration,
                        MethodId = MethodIds.ServerConfiguration_GetRejectedList
                    }
                ];
                CallResponse response = await session.CallAsync(null, request.ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);
                return response.Results[0].StatusCode;
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                session.Dispose();
            }
        }

        private async Task<uint> OpenChannelAsync(uint requestedLifetime)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var peer = new RawUaTcpPeer(m_url);
            await peer.ConnectAsync().ConfigureAwait(false);
            Assert.That(await peer.HelloAsync(cts.Token).ConfigureAwait(false), Is.EqualTo(TcpMessageType.Acknowledge));
            uint answer = await peer.OpenAsync(requestedLifetime, cts.Token).ConfigureAwait(false);
            Assert.That(answer & TcpMessageType.MessageTypeMask, Is.EqualTo(TcpMessageType.Open));
            return peer.RevisedLifetime;
        }

        private async Task<double> GetRevisedSessionTimeoutAsync(uint requested)
        {
            var client = new ClientFixture(m_telemetry) { SessionTimeout = requested };
            await using (client.ConfigureAwait(false))
            {
                await client.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
                Client.ISession session = await client.ConnectAsync(m_url, SecurityPolicies.None).ConfigureAwait(false);
                try
                {
                    return session.SessionTimeout;
                }
                finally
                {
                    await session.CloseAsync().ConfigureAwait(false);
                    session.Dispose();
                }
            }
        }

        private async Task WithSessionAsync(Func<Client.ISession, Task> action)
        {
            Client.ISession session = await m_client.ConnectAsync(m_url, SecurityPolicies.None).ConfigureAwait(false);
            try
            {
                await action(session).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
                session.Dispose();
            }
        }

        private static async Task<CreateSubscriptionResponse> CreateSubscriptionAsync(
            Client.ISession session,
            double publishingInterval,
            uint lifetimeCount,
            uint keepAliveCount)
        {
            CreateSubscriptionResponse response = await session.CreateSubscriptionAsync(
                null, publishingInterval, lifetimeCount, keepAliveCount, 0, true, 0, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            return response;
        }

        private static async Task DeleteAsync(Client.ISession session, params CreateSubscriptionResponse[] subscriptions)
        {
            uint[] ids = Array.ConvertAll(subscriptions, s => s.SubscriptionId);
            await session.DeleteSubscriptionsAsync(null, ids.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
        }
    }
}
