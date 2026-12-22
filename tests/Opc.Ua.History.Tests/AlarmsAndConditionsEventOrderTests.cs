// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// A client that monitors an alarm source and its conditions can pair every condition event
    /// with the source value that caused it.
    /// </summary>
    [TestFixture]
    [Category("Alarms")]
    public class AlarmsAndConditionsEventOrderTests : AlarmsAndConditionsTestFixture
    {
        private const uint kEventHandle = 1;
        private const uint kValueHandle = 2;
        private const int kExpectedEvents = 20;

        /// <summary>
        /// The Time of a simulated condition event is the SourceTimestamp of the InputNode value
        /// that caused it, and that value is delivered before or with the event.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task ConditionEventCarriesTimeOfDeliveredSourceValueAsync(CancellationToken ct)
        {
            NodeId source = await FindConditionSourceAsync(RequireAlarm("ExclusiveLimitAlarmType"))
                .ConfigureAwait(false);
            CreateSubscriptionResponse subscription = await Session.CreateSubscriptionAsync(
                null, 250, 1200, 30, 0, true, 0, ct).ConfigureAwait(false);
            uint subscriptionId = subscription.SubscriptionId;
            try
            {
                var filter = new EventFilter
                {
                    SelectClauses = new[]
                    {
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Time),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.AlarmConditionType, BrowseNames.InputNode)
                    }.ToArrayOf()
                };
                // The value item comes first and in its own request: the server installs event items
                // before data items, and an event of a simulation tick in between has no value.
                foreach (MonitoredItemCreateRequest item in new[]
                {
                    CreateItem(source, Attributes.Value, kValueHandle, default),
                    CreateItem(ObjectIds.Server, Attributes.EventNotifier, kEventHandle, new ExtensionObject(filter))
                })
                {
                    CreateMonitoredItemsResponse created = await Session.CreateMonitoredItemsAsync(
                        null,
                        subscriptionId,
                        TimestampsToReturn.Both,
                        new[] { item }.ToArrayOf(),
                        ct).ConfigureAwait(false);
                    StatusCode status = created.Results[0].StatusCode;
                    Assert.That(StatusCode.IsGood(status), Is.True, status.ToString());
                }

                var sourceTimestamps = new HashSet<DateTimeUtc>();
                var unmatched = new List<string>();
                int checkedEvents = 0;
                var stopwatch = Stopwatch.StartNew();
                ArrayOf<SubscriptionAcknowledgement> acks = default;
                while (checkedEvents < kExpectedEvents && stopwatch.Elapsed < DefaultEventWaitTimeout)
                {
                    PublishResponse response = await Session.PublishAsync(null, acks, ct).ConfigureAwait(false);
                    acks = default;
                    NotificationMessage message = response.NotificationMessage;
                    if (response.SubscriptionId != subscriptionId || message.NotificationData.Count == 0)
                    {
                        continue;
                    }
                    acks = new[]
                    {
                        new SubscriptionAcknowledgement
                        {
                            SubscriptionId = subscriptionId,
                            SequenceNumber = message.SequenceNumber
                        }
                    }.ToArrayOf();

                    // the order of the lists within one NotificationMessage does not matter
                    var eventTimes = new List<DateTimeUtc>();
                    foreach (ExtensionObject data in message.NotificationData)
                    {
                        if (data.TryGetValue(out DataChangeNotification? changes))
                        {
                            foreach (MonitoredItemNotification change in changes.MonitoredItems)
                            {
                                sourceTimestamps.Add(change.Value.SourceTimestamp);
                            }
                        }
                        else if (data.TryGetValue(out EventNotificationList? events))
                        {
                            foreach (EventFieldList fields in events.Events)
                            {
                                if (fields.EventFields[1].TryGetValue(out NodeId inputNode) &&
                                    inputNode == source &&
                                    fields.EventFields[0].TryGetValue(out DateTimeUtc time))
                                {
                                    eventTimes.Add(time);
                                }
                            }
                        }
                    }
                    foreach (DateTimeUtc time in eventTimes)
                    {
                        checkedEvents++;
                        if (!sourceTimestamps.Contains(time))
                        {
                            unmatched.Add(((DateTime)time).ToString("O", CultureInfo.InvariantCulture));
                        }
                    }
                }

                Assert.That(checkedEvents, Is.GreaterThanOrEqualTo(kExpectedEvents), "The simulation reports events.");
                Assert.That(
                    unmatched,
                    Is.Empty,
                    $"{unmatched.Count} of {checkedEvents} events have no source value with their Time.");
            }
            finally
            {
                await Session.DeleteSubscriptionsAsync(
                    null, new[] { subscriptionId }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            }
        }

        private static MonitoredItemCreateRequest CreateItem(
            NodeId nodeId,
            uint attributeId,
            uint clientHandle,
            ExtensionObject filter)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = attributeId },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = clientHandle,
                    SamplingInterval = 0,
                    Filter = filter,
                    QueueSize = 1000,
                    DiscardOldest = true
                }
            };
        }
    }
}
