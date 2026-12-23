// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Subscription Durable test cases on a reference server with durable subscriptions.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    public class DurableSubscriptionComplianceTests
    {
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
                DurableSubscriptionsEnabled = true
            };
            await m_fixture.LoadConfigurationAsync().ConfigureAwait(false);
            m_fixture.Config.ServerConfiguration!.UserTokenPolicies =
            [
                new UserTokenPolicy(UserTokenType.Anonymous),
                new UserTokenPolicy(UserTokenType.UserName)
            ];
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        private async Task<ComplianceSession> OpenUserSessionAsync()
        {
            EndpointDescription endpoint = m_server.GetEndpoints().Find(e =>
                e.TransportProfileUri == Profiles.UaTcpTransport)!;
            UserTokenPolicy policy = endpoint.UserIdentityTokens.Find(p => p.TokenType == UserTokenType.UserName)!;
            (RequestHeader header, SecureChannelContext channel) = await m_server.CreateAndActivateSessionAsync(
                "Durable",
                identityToken: new UserNameIdentityToken
                {
                    UserName = CoreServicesComplianceTests.User1,
                    Password = System.Text.Encoding.UTF8.GetBytes(CoreServicesComplianceTests.User1Password).ToByteString(),
                    PolicyId = policy.PolicyId
                },
                clientApplicationUri: CoreServicesComplianceTests.ClientApplicationUri).ConfigureAwait(false);
            return new ComplianceSession(m_server, channel, header);
        }

        private static async Task<(StatusCode Status, uint RevisedHours)> SetDurableAsync(
            ComplianceSession session,
            uint subscriptionId,
            uint lifetimeInHours)
        {
            CallResponse response = await session.CallAsync(new CallMethodRequest
            {
                ObjectId = ObjectIds.Server,
                MethodId = MethodIds.Server_SetSubscriptionDurable,
                InputArguments = [new Variant(subscriptionId), new Variant(lifetimeInHours)]
            }).ConfigureAwait(false);
            CallMethodResult result = response.Results[0];
            uint revised = result.OutputArguments.Count > 0 && result.OutputArguments[0].TryGetValue(out uint hours)
                ? hours
                : 0;
            return (result.StatusCode, revised);
        }

        /// <summary>
        /// A durable subscription of a user session: the lifetime of MaxUInt32 hours is
        /// revised to the configured maximum, data and Server object event items are added
        /// afterwards and deliver their notifications.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Durable | 002")]
        [Property("Compliance", "Subscription Durable | 006")]
        [Property("Compliance", "Subscription Durable | 007")]
        [Property("Compliance", "Subscription Durable | 009")]
        public async Task DurableSubscriptionWithDataAndEventItemsAsync()
        {
            ComplianceSession session = await OpenUserSessionAsync().ConfigureAwait(false);
            try
            {
                uint subscriptionId = await session.CreateSubscriptionAsync(publishingInterval: 200).ConfigureAwait(false);
                (StatusCode status, uint revised) = await SetDurableAsync(session, subscriptionId, uint.MaxValue)
                    .ConfigureAwait(false);
                Assert.That(status, Is.EqualTo(StatusCodes.Good));
                Assert.That(revised, Is.GreaterThan(0u).And.LessThan(uint.MaxValue), "002 RevisedLifetimeInHours");

                string message = "Durable-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
                ushort ns = (ushort)m_server.CurrentInstance.NamespaceUris.GetIndex(CoreServicesComplianceTests.Ns);
                string[] names = ["Scalar_Static_Int32", "Scalar_Static_Double", "Scalar_Static_String"];
                MonitoredItemCreateRequest[] items =
                [
                    .. names.Select((n, ii) => CoreServicesComplianceTests.ValueItem(new NodeId(n, ns), (uint)ii + 1)),
                    CoreServicesComplianceTests.EventItem(100, CoreServicesComplianceTests.EventFilterFor(message))
                ];
                CreateMonitoredItemsResponse created = await session.CreateItemsAsync(subscriptionId, items)
                    .ConfigureAwait(false);
                Assert.That(created.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));

                ISystemContext context = m_server.CurrentInstance.DefaultSystemContext;
                var e = new SystemEventState(null);
                e.Initialize(context, null, EventSeverity.Medium, new LocalizedText(message));
                e.SetChildValue(context, BrowseNames.SourceNode, ObjectIds.Server, false);
                e.SetChildValue(context, BrowseNames.SourceName, "Server", false);
                m_server.CurrentInstance.ReportEvent(e);

                PublishResult result = await session
                    .PublishUntilAsync(r => r.DataChanges.Count >= names.Length && r.EventsForHandle(100).Any())
                    .ConfigureAwait(false);
                Assert.That(result.DataChanges.Select(d => d.Item.ClientHandle).Distinct().Count(), Is.EqualTo(names.Length));
                Assert.That(result.EventsForHandle(100).Count(), Is.EqualTo(1), "009 events");

                // a subscription with items can no longer be made durable.
                (StatusCode again, _) = await SetDurableAsync(session, subscriptionId, 1).ConfigureAwait(false);
                Assert.That(again, Is.EqualTo(StatusCodes.BadInvalidState));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
