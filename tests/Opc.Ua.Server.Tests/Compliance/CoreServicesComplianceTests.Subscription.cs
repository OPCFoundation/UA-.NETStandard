// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Subscription Service Set test cases.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private static SubscriptionAcknowledgement[] Ack(PublishResponse response)
        {
            return response.NotificationMessage.NotificationData.Count == 0
                ? []
                :
                [
                    new SubscriptionAcknowledgement
                    {
                        SubscriptionId = response.SubscriptionId,
                        SequenceNumber = response.NotificationMessage.SequenceNumber
                    }
                ];
        }

        /// <summary>
        /// A subscription on a static node: the initial value, then keep-alives; it is
        /// deleted with the session.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Basic | 066")]
        [Property("Compliance", "Subscription Basic | 067")]
        [Property("Compliance", "Subscription Publish Min 02 | 005")]
        [Property("Compliance", "Subscription Publish Min 10 | 004")]
        public async Task SubscriptionOnAStaticNodeAsync()
        {
            ComplianceSession session = await OpenAsync("StaticSubscription").ConfigureAwait(false);
            uint subscriptionId = await session.CreateSubscriptionAsync(publishingInterval: 200, maxKeepAliveCount: 2)
                .ConfigureAwait(false);
            Assert.That(subscriptionId, Is.Not.Zero);
            await session.CreateItemsAsync(subscriptionId, ValueItem(N("Scalar_Static_Int32"), 1)).ConfigureAwait(false);
            PublishResult result = await session.PublishUntilAsync(r => r.KeepAlives >= 2).ConfigureAwait(false);
            Assert.That(result.ForHandle(1).Count(), Is.EqualTo(1));
            Assert.That(result.KeepAlives, Is.GreaterThanOrEqualTo(2));
            await session.CloseAsync().ConfigureAwait(false);

            SetPublishingModeResponse gone = await m_session.SetPublishingModeAsync(true, subscriptionId).ConfigureAwait(false);
            Assert.That(gone.Results[0], Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
        }

        /// <summary>
        /// A changing value is seen to change.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Basic | 068")]
        public async Task ChangingValueIsSeenToChangeAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId,
                ValueItem(VariableIds.Server_ServerStatus_CurrentTime, 1, samplingInterval: 100)).ConfigureAwait(false);
            PublishResult result = await m_session.PublishUntilAsync(r => r.ForHandle(1).Count() >= 3).ConfigureAwait(false);
            DateTimeUtc[] times = result.ForHandle(1)
                .Select(i => i.Value.WrappedValue.TryGetValue(out DateTimeUtc t) ? t : default)
                .ToArray();
            Assert.That(times.Distinct().Count(), Is.GreaterThanOrEqualTo(3));
        }

        /// <summary>
        /// The values of the floating point variables delivered by a subscription match the
        /// values read before.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Basic | 069")]
        public async Task FloatingPointValuesMatchTheReadValuesAsync()
        {
            NodeId[] nodes = [N("Scalar_Static_Float"), N("Scalar_Static_Double")];
            ArrayOf<DataValue> read = await m_session.ReadAsync(nodes
                .Select(n => new ReadValueId { NodeId = n, AttributeId = Attributes.Value }).ToArray()).ConfigureAwait(false);
            uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId,
                nodes.Select((n, ii) => ValueItem(n, (uint)ii + 1)).ToArray()).ConfigureAwait(false);
            PublishResult result = await DrainInitialAsync(m_session, nodes.Length).ConfigureAwait(false);
            for (int ii = 0; ii < nodes.Length; ii++)
            {
                Assert.That(result.ForHandle((uint)ii + 1).First().Value.WrappedValue, Is.EqualTo(read[ii].WrappedValue));
            }
        }

        /// <summary>
        /// N subscriptions each with an event item for the Server object and a data item.
        /// </summary>
        [TestCase(2)]
        [TestCase(5)]
        [Property("Compliance", "Subscription Minimum 02 | 021")]
        [Property("Compliance", "Subscription Publish Min 05 | 004")]
        public async Task SubscriptionsWithEventAndDataItemsAsync(int count)
        {
            string message = UniqueMessage("EventAndData");
            var subscriptions = new List<uint>();
            for (int ii = 0; ii < count; ii++)
            {
                uint subscriptionId = await m_session.CreateSubscriptionAsync().ConfigureAwait(false);
                subscriptions.Add(subscriptionId);
                CreateMonitoredItemsResponse created = await m_session.CreateItemsAsync(
                    subscriptionId,
                    EventItem((uint)(1000 + ii), EventFilterFor(message)),
                    ValueItem(N("Scalar_Static_Int32"), (uint)(2000 + ii))).ConfigureAwait(false);
                Assert.That(created.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
            }
            RaiseSystemEvent(message);
            PublishResult result = await m_session
                .PublishUntilAsync(r => r.Events.Count >= count && r.DataChanges.Count >= count).ConfigureAwait(false);
            foreach (uint subscriptionId in subscriptions)
            {
                Assert.That(result.Events.Count(e => e.SubscriptionId == subscriptionId), Is.EqualTo(1));
                Assert.That(result.DataChanges.Count(d => d.SubscriptionId == subscriptionId), Is.EqualTo(1));
            }
        }

        /// <summary>
        /// MaxSubscriptionsPerSession subscriptions in one session: one for events, the others
        /// for data; the next one is refused.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Publish Min 05 | 002")]
        [Property("Compliance", "Subscription Publish Min 05 | 003")]
        public async Task MaxSubscriptionsPerSessionAsync()
        {
            uint max = await ReadUIntAsync(VariableIds.Server_ServerCapabilities_MaxSubscriptionsPerSession).ConfigureAwait(false);
            Assert.That(max, Is.GreaterThanOrEqualTo(5u), "a Publish Min 05 server supports at least 5 per session");
            Assert.That(max, Is.EqualTo((uint)MaxSubscriptions), "the limit the fixture configures");
            int count = (int)max;
            string message = UniqueMessage("PerSession");
            ComplianceSession session = await OpenAsync("PerSession").ConfigureAwait(false);
            try
            {
                for (int ii = 0; ii < count; ii++)
                {
                    uint subscriptionId = await session.CreateSubscriptionAsync(publishingInterval: 500).ConfigureAwait(false);
                    MonitoredItemCreateRequest item = ii == 0
                        ? EventItem(1, EventFilterFor(message))
                        : ValueItem(N("Scalar_Static_Int32"), (uint)ii + 1);
                    CreateMonitoredItemsResponse created = await session.CreateItemsAsync(subscriptionId, item)
                        .ConfigureAwait(false);
                    Assert.That(created.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                }
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await session.CreateSubscriptionAsync().ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManySubscriptions));
                RaiseSystemEvent(message);
                PublishResult result = await session
                    .PublishUntilAsync(r => r.Events.Count >= 1 && r.DataChanges.Count >= count - 1, 20000)
                    .ConfigureAwait(false);
                Assert.That(result.Events, Has.Count.EqualTo(1));
                Assert.That(result.DataChanges.Select(d => d.SubscriptionId).Distinct().Count(), Is.EqualTo(count - 1));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Publish requests: two queued requests are both answered; two queued requests for a
        /// subscription that is deleted end with BadNoSubscription.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Publish Min 02 | 001")]
        [Property("Compliance", "Subscription Publish Min 02 | 002")]
        public async Task QueuedPublishRequestsAsync()
        {
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 200, maxKeepAliveCount: 2)
                .ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId, ValueItem(N("Scalar_Static_Int32"), 1)).ConfigureAwait(false);
            PublishResponse[] both = await Task.WhenAll(m_session.PublishAsync(), m_session.PublishAsync()).ConfigureAwait(false);
            Assert.That(both.Select(r => r.ResponseHeader.ServiceResult), Is.All.EqualTo(StatusCodes.Good));
            await m_session.PublishAsync(both.SelectMany(Ack).ToArray().ToArrayOf()).ConfigureAwait(false);

            uint slow = await m_session.CreateSubscriptionAsync(publishingInterval: 10000, maxKeepAliveCount: 100)
                .ConfigureAwait(false);
            await m_session.DeleteSubscriptionsAsync(subscriptionId).ConfigureAwait(false);
            Task<PublishResponse> first = m_session.PublishAsync();
            Task<PublishResponse> second = m_session.PublishAsync();
            await ComplianceExtensions.DelayAsync(200).ConfigureAwait(false);
            DeleteSubscriptionsResponse deleted = await m_session.DeleteSubscriptionsAsync(slow).ConfigureAwait(false);
            Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good));
            foreach (Task<PublishResponse> publish in new[] { first, second })
            {
                StatusCode status;
                try
                {
                    PublishResponse response = await publish.ConfigureAwait(false);
                    status = response.ResponseHeader.ServiceResult;
                }
                catch (ServiceResultException e)
                {
                    status = e.StatusCode;
                }
                Assert.That(status, Is.EqualTo(StatusCodes.BadNoSubscription));
            }
        }

        /// <summary>
        /// Two queued Publish requests answer a write to all items; after the publishing
        /// interval is doubled, every write is answered by the next queued Publish request.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Publish Min 02 | 003")]
        public async Task QueuedPublishRequestsFollowAModifiedIntervalAsync()
        {
            string[] names = ["Int16", "Int32", "UInt32"];
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 500, maxKeepAliveCount: 20)
                .ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId,
                names.Select((n, ii) => ValueItem(N("Scalar_Static_" + n), (uint)ii + 1, samplingInterval: -1)).ToArray())
                .ConfigureAwait(false);
            await DrainInitialAsync(m_session, names.Length).ConfigureAwait(false);

            async Task WriteAllAsync(int value)
            {
                await m_session.WriteValueAsync(N("Scalar_Static_Int16"), new DataValue(new Variant((short)value)))
                    .ConfigureAwait(false);
                await m_session.WriteValueAsync(N("Scalar_Static_Int32"), new DataValue(new Variant(value)))
                    .ConfigureAwait(false);
                await m_session.WriteValueAsync(N("Scalar_Static_UInt32"), new DataValue(new Variant((uint)value)))
                    .ConfigureAwait(false);
            }

            Task<PublishResponse> first = m_session.PublishAsync();
            Task<PublishResponse> second = m_session.PublishAsync();
            await WriteAllAsync(41).ConfigureAwait(false);
            PublishResponse[] both = await Task.WhenAll(first, second).ConfigureAwait(false);
            var result = new PublishResult();
            foreach (PublishResponse response in both)
            {
                result.Add(response);
            }
            Assert.That(result.DataChanges, Has.Count.EqualTo(names.Length), "#1");
            ArrayOf<SubscriptionAcknowledgement> acks = both.SelectMany(Ack).ToArray().ToArrayOf();

            ModifySubscriptionResponse modified = await m_session
                .ModifySubscriptionAsync(subscriptionId, publishingInterval: 1000, maxKeepAliveCount: 20).ConfigureAwait(false);
            Assert.That(modified.RevisedPublishingInterval, Is.EqualTo(1000));

            for (int round = 0; round < 4; round++)
            {
                // a publishing cycle may start between the writes; the values are then split
                // over the next Publish responses, each of which carries data.
                Task<PublishResponse> publish = m_session.PublishAsync(acks);
                await WriteAllAsync(50 + round).ConfigureAwait(false);
                var answered = new PublishResult();
                while (true)
                {
                    PublishResponse response = await publish.ConfigureAwait(false);
                    answered.Add(response);
                    acks = Ack(response).ToArrayOf();
                    Assert.That(answered.KeepAlives, Is.Zero, $"round {round}");
                    if (answered.DataChanges.Count >= names.Length)
                    {
                        break;
                    }
                    publish = m_session.PublishAsync(acks);
                }
                Assert.That(answered.DataChanges.Select(d => d.Item.ClientHandle), Is.EquivalentTo(new uint[] { 1, 2, 3 }));
                Assert.That(answered.DataChanges.All(d => d.Item.Value.WrappedValue.ToString() == (50 + round)
                    .ToString(CultureInfo.InvariantCulture)), Is.True);
            }
        }

        /// <summary>
        /// Notifications that were not acknowledged stay available for Republish, at least two
        /// per subscription (the retransmission queue minimum of the Publish Min 02 unit).
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Publish Min 02 | 004")]
        [Property("Compliance", "Subscription Publish Min 02 | 007")]
        public async Task RepublishUnacknowledgedNotificationsAsync()
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 100).ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId, ValueItem(nodeId, 1)).ConfigureAwait(false);
            var sequenceNumbers = new List<uint>();
            for (int ii = 0; ii < 3; ii++)
            {
                await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(500 + ii))).ConfigureAwait(false);
                PublishResponse response = await m_session.PublishUnacknowledgedNotificationAsync().ConfigureAwait(false);

                sequenceNumbers.Add(response.NotificationMessage.SequenceNumber);
            }
            foreach (uint sequenceNumber in sequenceNumbers)
            {
                RepublishResponse republished = await m_server.RepublishAsync(
                    m_session.Channel, m_session.H(), subscriptionId, sequenceNumber, RequestLifetime.None).ConfigureAwait(false);
                Assert.That(republished.NotificationMessage.SequenceNumber, Is.EqualTo(sequenceNumber));
                Assert.That(republished.NotificationMessage.NotificationData.Count, Is.GreaterThan(0));
            }
        }

        /// <summary>
        /// More outstanding Publish requests than the server queues: the oldest request is
        /// answered with BadTooManyPublishRequests and the new one is queued.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription PublishRequest Queue Overflow | 001")]
        [Property("Compliance", "Subscription Publish Discard Policy | 001")]
        [Property("Compliance", "Subscription Publish Discard Policy | 002")]
        [Property("Compliance", "Subscription Publish Discard Policy | 003")]
        [Property("Compliance", "Subscription Publish Min 02 | Err-001")]
        public async Task PublishRequestQueueOverflowDiscardsTheOldestAsync()
        {
            ComplianceSession session = await OpenAsync("PublishOverflow").ConfigureAwait(false);
            try
            {
                string message = UniqueMessage("Discard");
                uint subscriptionId = await session.CreateSubscriptionAsync(publishingInterval: 30000, maxKeepAliveCount: 100)
                    .ConfigureAwait(false);
                await session.CreateItemsAsync(subscriptionId,
                    EventItem(1, EventFilterFor(message)),
                    ValueItem(N("Scalar_Static_Int32"), 2)).ConfigureAwait(false);

                var pending = new List<Task<PublishResponse>>();
                Task<PublishResponse> oldest = session.PublishAsync(requestHandle: 1);
                await ComplianceExtensions.DelayAsync(100).ConfigureAwait(false);
                StatusCode overflow = StatusCodes.Good;
                for (uint ii = 2; ii < 1000 && !oldest.IsCompleted; ii++)
                {
                    pending.Add(session.PublishAsync(requestHandle: ii));
                    await ComplianceExtensions.DelayAsync(1).ConfigureAwait(false);
                }
                Assert.That(oldest.IsCompleted, Is.True, "the server must limit the queued Publish requests");
                try
                {
                    PublishResponse response = await oldest.ConfigureAwait(false);
                    overflow = response.ResponseHeader.ServiceResult;
                }
                catch (ServiceResultException e)
                {
                    overflow = e.StatusCode;
                }
                Assert.That(overflow, Is.EqualTo(StatusCodes.BadTooManyPublishRequests));
                Assert.That(pending[pending.Count - 1].IsCompleted, Is.False, "the newest request is queued");
                TestContext.Out.WriteLine("Queued Publish requests before the overflow: {0}", pending.Count);
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A single subscription: notifications are left unacknowledged, then acknowledged one
        /// at a time in random order.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Minimum 1 | 001")]
        public async Task AcknowledgeInRandomOrderAsync()
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            uint subscriptionId = await m_session.CreateSubscriptionAsync(publishingInterval: 100).ConfigureAwait(false);
            await m_session.CreateItemsAsync(subscriptionId, ValueItem(nodeId, 1)).ConfigureAwait(false);
            var sequenceNumbers = new List<uint>();
            for (int ii = 0; ii < 5; ii++)
            {
                await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(700 + ii))).ConfigureAwait(false);
                PublishResponse response = await m_session.PublishUnacknowledgedNotificationAsync().ConfigureAwait(false);

                sequenceNumbers.Add(response.NotificationMessage.SequenceNumber);
            }
            var random = new Random(3335);
            foreach (uint sequenceNumber in sequenceNumbers.OrderBy(_ => random.Next()))
            {
                PublishResponse response = await m_session.PublishAsync(
                [
                    new SubscriptionAcknowledgement { SubscriptionId = subscriptionId, SequenceNumber = sequenceNumber }
                ]).ConfigureAwait(false);
                Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good));
                Assert.That(response.AvailableSequenceNumbers.ToArray(), Has.No.Member(sequenceNumber));
            }
        }

        /// <summary>
        /// A subscription that is not served for its lifetime expires.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Minimum 1 | 002")]
        public async Task SubscriptionExpiresAfterItsLifetimeAsync()
        {
            ComplianceSession session = await OpenAsync("Lifetime").ConfigureAwait(false);
            try
            {
                CreateSubscriptionResponse created = await session
                    .CreateSubscriptionResponseAsync(publishingInterval: 100, lifetimeCount: 30, maxKeepAliveCount: 10)
                    .ConfigureAwait(false);
                await session.CreateItemsAsync(created.SubscriptionId, ValueItem(N("Scalar_Static_Int32"), 1))
                    .ConfigureAwait(false);
                double lifetime = created.RevisedPublishingInterval * created.RevisedLifetimeCount;
                SetPublishingModeResponse alive = await session.SetPublishingModeAsync(true, created.SubscriptionId)
                    .ConfigureAwait(false);
                Assert.That(alive.Results[0], Is.EqualTo(StatusCodes.Good));

                // The publishing timer can run slower than its interval, so wait for the
                // server to delete the subscription. A service call would restart the lifetime.
                ISubscriptionManager subscriptions = m_server.CurrentInstance.SubscriptionManager;
                var elapsed = Stopwatch.StartNew();
                while (subscriptions.GetSubscriptions().Any(s => s.Id == created.SubscriptionId))
                {
                    Assert.That(elapsed.Elapsed.TotalMilliseconds, Is.LessThan(4 * lifetime),
                        "the subscription did not expire");
                    await ComplianceExtensions.DelayAsync(50).ConfigureAwait(false);
                }
                SetPublishingModeResponse expired = await session.SetPublishingModeAsync(true, created.SubscriptionId)
                    .ConfigureAwait(false);
                Assert.That(expired.Results[0], Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Ten subscriptions in one session: publishing disabled, then enabled; every odd one
        /// disabled; three rounds of writes; all deleted in one call.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Minimum 10 | 002")]
        [Property("Compliance", "Subscription Minimum 10 | 003")]
        [Property("Compliance", "Subscription Minimum 10 | 004")]
        [Property("Compliance", "Subscription Minimum 10 | 005")]
        public async Task TenSubscriptionsInOneSessionAsync()
        {
            NodeId nodeId = N("Scalar_Static_Int32");
            ComplianceSession session = await OpenAsync("TenSubscriptions").ConfigureAwait(false);
            try
            {
                uint[] ids = new uint[10];
                for (int ii = 0; ii < ids.Length; ii++)
                {
                    ids[ii] = await session.CreateSubscriptionAsync(publishingInterval: 200, maxKeepAliveCount: 3,
                        publishingEnabled: false).ConfigureAwait(false);
                    await session.CreateItemsAsync(ids[ii], ValueItem(nodeId, (uint)ii + 1)).ConfigureAwait(false);
                }

                // 003: disabled subscriptions send keep-alives only.
                PublishResult disabled = await session.PublishUntilAsync(r => r.KeepAlives >= 3, 5000).ConfigureAwait(false);
                Assert.That(disabled.DataChanges, Is.Empty, "003 disabled");
                await session.SetPublishingModeAsync(true, ids).ConfigureAwait(false);
                await session.WriteValueAsync(nodeId, new DataValue(new Variant(901))).ConfigureAwait(false);
                PublishResult enabled = await session
                    .PublishUntilAsync(r => r.DataChanges.Select(d => d.SubscriptionId).Distinct().Count() >= 10)
                    .ConfigureAwait(false);
                Assert.That(enabled.DataChanges.Select(d => d.SubscriptionId).Distinct().Count(), Is.EqualTo(10), "003");

                // 004: odd subscriptions disabled.
                uint[] odd = ids.Where((_, ii) => ii % 2 == 1).ToArray();
                await session.SetPublishingModeAsync(false, odd).ConfigureAwait(false);
                await session.WriteValueAsync(nodeId, new DataValue(new Variant(902))).ConfigureAwait(false);
                PublishResult even = await session
                    .PublishUntilAsync(r => r.DataChanges.Select(d => d.SubscriptionId).Distinct().Count() >= 5)
                    .ConfigureAwait(false);
                PublishResult evenFollowUp = await session.PublishUntilAsync(r => r.KeepAlives >= 2, 2000).ConfigureAwait(false);
                Assert.That(even.DataChanges.Select(d => d.SubscriptionId).Intersect(odd), Is.Empty, "004");
                Assert.That(evenFollowUp.DataChanges.Select(d => d.SubscriptionId).Intersect(odd), Is.Empty, "004 follow-up");
                await session.SetPublishingModeAsync(true, odd).ConfigureAwait(false);

                // 005: three rounds of writes reach all ten subscriptions.
                for (int round = 0; round < 3; round++)
                {
                    await session.WriteValueAsync(nodeId, new DataValue(new Variant(910 + round))).ConfigureAwait(false);
                    PublishResult result = await session
                        .PublishUntilAsync(r => r.DataChanges.Count(d =>
                            d.Item.Value.WrappedValue.TryGetValue(out int v) && v == 910 + round) >= 10)
                        .ConfigureAwait(false);
                    Assert.That(result.DataChanges.Count(d =>
                        d.Item.Value.WrappedValue.TryGetValue(out int v) && v == 910 + round), Is.EqualTo(10),
                        round.ToString(CultureInfo.InvariantCulture));
                }

                // 002: delete them all in one call.
                DeleteSubscriptionsResponse deleted = await session.DeleteSubscriptionsAsync(ids).ConfigureAwait(false);
                Assert.That(deleted.Results.ToArray(), Is.All.EqualTo(StatusCodes.Good));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A subscription transferred to another session: the new session modifies and
        /// publishes it, the original session can no longer modify, enable, publish or
        /// republish it.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Transfer | 003")]
        [Property("Compliance", "Subscription Transfer | 004")]
        [Property("Compliance", "Subscription Transfer | 005")]
        [Property("Compliance", "Subscription Transfer | 006")]
        [Property("Compliance", "Subscription Transfer | 007")]
        [Property("Compliance", "Subscription Transfer | 016")]
        public async Task TransferredSubscriptionsBelongToTheNewSessionAsync()
        {
            ComplianceSession s1 = await OpenAsync("TransferSource", UserToken(User1, User1Password)).ConfigureAwait(false);
            ComplianceSession s2 = await OpenAsync("TransferTarget", UserToken(User1, User1Password)).ConfigureAwait(false);
            try
            {
                string message = UniqueMessage("Transfer");
                uint[] ids = new uint[2];
                for (int ii = 0; ii < ids.Length; ii++)
                {
                    ids[ii] = await s1.CreateSubscriptionAsync(publishingInterval: 200).ConfigureAwait(false);
                    await s1.CreateItemsAsync(ids[ii],
                        ValueItem(N("Scalar_Static_Int32"), (uint)ii + 1),
                        EventItem((uint)ii + 100, EventFilterFor(message))).ConfigureAwait(false);
                }
                PublishResponse unacknowledged = await s1.PublishAsync().ConfigureAwait(false);

                TransferSubscriptionsResponse transferred = await m_server.TransferSubscriptionsAsync(
                    s2.Channel, s2.H(), ids.ToArrayOf(), true, RequestLifetime.None).ConfigureAwait(false);
                Assert.That(transferred.Results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));

                // 003: the new owner modifies it.
                ModifySubscriptionResponse modified = await s2.ModifySubscriptionAsync(ids[0], publishingInterval: 300)
                    .ConfigureAwait(false);
                Assert.That(modified.RevisedPublishingInterval, Is.EqualTo(300));

                // 004 / 005: the former owner can neither modify nor disable them.
                ServiceResultException? modifyError = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await s1.ModifySubscriptionAsync(ids[0]).ConfigureAwait(false));
                Assert.That(modifyError!.StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
                SetPublishingModeResponse disable = await s1.SetPublishingModeAsync(false, ids).ConfigureAwait(false);
                Assert.That(disable.Results.ToArray(), Is.All.EqualTo(StatusCodes.BadSubscriptionIdInvalid));

                // 006: Publish on the original session delivers a GoodSubscriptionTransferred
                // status change per subscription (OPC 10000-4 §5.14.7), then has no subscription.
                StatusCode publishStatus = StatusCodes.Good;
                int transferNotices = 0;
                for (int ii = 0; ii < 5 && publishStatus == StatusCodes.Good; ii++)
                {
                    try
                    {
                        PublishResponse response = await s1.PublishAsync().ConfigureAwait(false);
                        publishStatus = response.ResponseHeader.ServiceResult;
                        foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                        {
                            if (data.TryGetValue(out StatusChangeNotification? change) &&
                                change!.Status == StatusCodes.GoodSubscriptionTransferred)
                            {
                                transferNotices++;
                            }
                        }
                    }
                    catch (ServiceResultException e)
                    {
                        publishStatus = e.StatusCode;
                    }
                }
                Assert.That(transferNotices, Is.EqualTo(ids.Length));
                Assert.That(publishStatus, Is.EqualTo(StatusCodes.BadNoSubscription));

                // 007: nor Republish.
                ServiceResultException? republish = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.RepublishAsync(s1.Channel, s1.H(), unacknowledged.SubscriptionId,
                        unacknowledged.NotificationMessage.SequenceNumber, RequestLifetime.None).ConfigureAwait(false));
                Assert.That(republish!.StatusCode, Is.EqualTo(StatusCodes.BadSubscriptionIdInvalid));

                // the subscriptions keep publishing data and events in the new session (016).
                RaiseSystemEvent(message);
                PublishResult result = await s2.PublishUntilAsync(r => r.Events.Count >= 2 && r.DataChanges.Count >= 2)
                    .ConfigureAwait(false);
                Assert.That(result.Events.Select(e => e.SubscriptionId).Distinct().Count(), Is.EqualTo(2));
                Assert.That(result.DataChanges.Select(d => d.SubscriptionId).Distinct().Count(), Is.EqualTo(2));
            }
            finally
            {
                await s1.CloseAsync().ConfigureAwait(false);
                await s2.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A transfer of more subscription ids than the server takes in one call, and a
        /// transfer to a user without the right to take the subscription.
        /// </summary>
        [Test]
        [Property("Compliance", "Subscription Transfer | Err-006")]
        [Property("Compliance", "Subscription Transfer | Err-010")]
        public async Task TransferErrorsAsync()
        {
            ComplianceSession owner = await OpenAsync("TransferOwner", UserToken(User1, User1Password)).ConfigureAwait(false);
            ComplianceSession other = await OpenAsync("TransferOther").ConfigureAwait(false);
            try
            {
                uint subscriptionId = await owner.CreateSubscriptionAsync().ConfigureAwait(false);
                await owner.CreateItemsAsync(subscriptionId, ValueItem(N("Scalar_Static_Int32"), 1)).ConfigureAwait(false);

                // Err-010: an anonymous session may not take user1's subscription.
                TransferSubscriptionsResponse denied = await m_server.TransferSubscriptionsAsync(
                    other.Channel, other.H(), [subscriptionId], false, RequestLifetime.None).ConfigureAwait(false);
                Assert.That(denied.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

                // Err-006: more ids than the server handles in one call.
                uint[] many = Enumerable.Range(1, 20000).Select(ii => (uint)ii + 1_000_000u).ToArray();
                try
                {
                    TransferSubscriptionsResponse response = await m_server.TransferSubscriptionsAsync(
                        other.Channel, other.H(), many.ToArrayOf(), false, RequestLifetime.None).ConfigureAwait(false);
                    Assert.That(response.Results.ToArray()!.Select(r => r.StatusCode),
                        Is.All.EqualTo(StatusCodes.BadSubscriptionIdInvalid));
                }
                catch (ServiceResultException e)
                {
                    Assert.That(e.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
                }
            }
            finally
            {
                await owner.CloseAsync().ConfigureAwait(false);
                await other.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
