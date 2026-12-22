// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Session and subscription capacity test cases of the Session Minimum N and
    /// Subscription Minimum N conformance units, on a reference server that allows
    /// <see cref="kMaxSessions"/> sessions.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    public class SessionCapacityComplianceTests
    {
        private const int kMaxSessions = 500;
        private ServerFixture<ReferenceServer> m_fixture = null!;
        private ReferenceServer m_server = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AllNodeManagers = false,
                OperationLimits = true,
                AutoAccept = true,
                MaxChannelCount = kMaxSessions + 10
            };
            await m_fixture.LoadConfigurationAsync().ConfigureAwait(false);
            m_fixture.Config.ServerConfiguration!.MaxSessionCount = kMaxSessions;
            m_fixture.Config.ServerConfiguration.MaxSubscriptionCount = 2 * kMaxSessions;
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        private async Task<List<(RequestHeader Header, SecureChannelContext Channel)>> OpenAsync(int count, string? name)
        {
            var sessions = new List<(RequestHeader, SecureChannelContext)>();
            for (int ii = 0; ii < count; ii++)
            {
                sessions.Add(await m_server.CreateAndActivateSessionAsync(
                    name ?? "Parallel").ConfigureAwait(false));
            }
            return sessions;
        }

        private async Task CloseAsync(IEnumerable<(RequestHeader Header, SecureChannelContext Channel)> sessions)
        {
            foreach ((RequestHeader header, SecureChannelContext channel) in sessions)
            {
                header.Timestamp = DateTimeUtc.Now;
                CloseSessionResponse response = await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None)
                    .ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            }
        }

        /// <summary>
        /// N sessions are created, activated and used in parallel, then closed; the server
        /// reports its documented maximum and refuses the session above it.
        /// </summary>
        [TestCase(2)]
        [TestCase(10)]
        [TestCase(50)]
        [TestCase(kMaxSessions)]
        [Property("Compliance", "Session Minimum 1 | 001")]
        [Property("Compliance", "Session Minimum 1 | 002")]
        [Property("Compliance", "Session Minimum 2 Parallel | 001")]
        [Property("Compliance", "Session Minimum 10 Parallel | 001")]
        [Property("Compliance", "Session Minimum 10 Parallel | 003")]
        [Property("Compliance", "Session Minimum 50 Parallel | 001")]
        [Property("Compliance", "Session Minimum 50 Parallel | 002")]
        [Property("Compliance", "Session Minimum 500 Parallel | 001")]
        [Property("Compliance", "Session Minimum 500 Parallel | 002")]
        public async Task ParallelSessionsUpToTheMaximumAsync(int count)
        {
            List<(RequestHeader Header, SecureChannelContext Channel)> sessions = await OpenAsync(count, null)
                .ConfigureAwait(false);
            try
            {
                await Task.WhenAll(sessions.Select(async s =>
                {
                    var header = (RequestHeader)s.Header.Clone();
                    header.Timestamp = DateTimeUtc.Now;
                    ReadResponse read = await m_server.ReadAsync(
                        s.Channel, header, 0, TimestampsToReturn.Neither,
                        [new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value }],
                        RequestLifetime.None).ConfigureAwait(false);
                    Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                })).ConfigureAwait(false);

                if (count == kMaxSessions)
                {
                    ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                        await m_server.CreateAndActivateSessionAsync("OneTooMany").ConfigureAwait(false));
                    Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManySessions));
                }
            }
            finally
            {
                await CloseAsync(sessions).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Five sessions may use the same session name.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Minimum 10 Parallel | 002")]
        public async Task SessionsWithTheSameNameAsync()
        {
            List<(RequestHeader Header, SecureChannelContext Channel)> sessions = await OpenAsync(5, "SameName")
                .ConfigureAwait(false);
            Assert.That(sessions.Select(s => s.Header.AuthenticationToken).Distinct().Count(), Is.EqualTo(5));
            await CloseAsync(sessions).ConfigureAwait(false);
        }

        /// <summary>
        /// Ten sessions with a subscription each publish independently.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Minimum 10 | 001")]
        public async Task TenSessionsWithOneSubscriptionEachAsync()
        {
            List<(RequestHeader Header, SecureChannelContext Channel)> sessions = await OpenAsync(10, "TenSessions")
                .ConfigureAwait(false);
            try
            {
                foreach ((RequestHeader header, SecureChannelContext channel) in sessions)
                {
                    var session = new ComplianceSession(m_server, channel, header);
                    uint subscriptionId = await session.CreateSubscriptionAsync(publishingInterval: 200, maxKeepAliveCount: 2)
                        .ConfigureAwait(false);
                    await session.CreateItemsAsync(subscriptionId,
                        CoreServicesComplianceTests.ValueItem(VariableIds.Server_ServerStatus_CurrentTime, 1, samplingInterval: 100))
                        .ConfigureAwait(false);
                }
                await Task.WhenAll(sessions.Select(async s =>
                {
                    var session = new ComplianceSession(m_server, s.Channel, s.Header);
                    PublishResult result = await session.PublishUntilAsync(r => r.ForHandle(1).Count() >= 3)
                        .ConfigureAwait(false);
                    Assert.That(result.ForHandle(1).Count(), Is.GreaterThanOrEqualTo(3));
                })).ConfigureAwait(false);
            }
            finally
            {
                await CloseAsync(sessions).ConfigureAwait(false);
            }
        }
    }
}
