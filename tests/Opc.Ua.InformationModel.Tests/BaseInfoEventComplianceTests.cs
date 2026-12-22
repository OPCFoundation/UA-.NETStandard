// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using static Opc.Ua.InformationModel.Tests.ComplianceEventHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Base Info EventQueueOverflow EventType and
    /// Base Info SemanticChange conformance units. Events are raised by writing the reference
    /// server's <c>NodeIds_Events_TriggerNode01</c> variable (one BaseEvent per written value).
    /// Publishing is disabled while the events are queued so the queue overflow does not
    /// depend on the timing of the publishing cycle.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoEvents")]
    public class BaseInfoEventComplianceTests : TestFixture
    {
        [Test]
        [Property("Compliance", "Base Info EventQueueOverflow EventType | 001")]
        public Task QueueSizeOneOverflowOnServerAsync()
        {
            return RunQueueSizeOneOverflowAsync(ObjectIds.Server);
        }

        [Test]
        [Property("Compliance", "Base Info EventQueueOverflow EventType | 002")]
        public Task QueueSizeOneOverflowOnCttNotifierAsync()
        {
            return RunQueueSizeOneOverflowAsync(RefNode(Session, "CTT"));
        }

        [Test]
        [Property("Compliance", "Base Info EventQueueOverflow EventType | 003")]
        public Task QueueSizeTwoOverflowAsync()
        {
            return RunQueueOverflowAsync(2);
        }

        [Test]
        [Property("Compliance", "Base Info EventQueueOverflow EventType | 004")]
        public async Task QueueSizesFiveTenFiftyOverflowAsync()
        {
            foreach (uint queueSize in new uint[] { 5, 10, 50 })
            {
                await RunQueueOverflowAsync(queueSize).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info SemanticChange | 002")]
        public async Task EuRangeWriteRaisesSemanticChangeAsync()
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            NodeId variable = RefNode(session, "DataAccess_AnalogType_Int32");
            NodeId euRange = RefNode(session, "DataAccess_AnalogType_DataAccess_AnalogType_Int32_EURange");
            DataValue original = await ReadAttributeAsync(session, euRange, Attributes.Value).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(original.StatusCode), Is.True, "EURange read");
            Range range = null!;
            Assert.That(original.WrappedValue.TryGetStructure(out range!), Is.True, "EURange is a Range");
            try
            {
                subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
                var filter = new EventFilter
                {
                    SelectClauses = CreateEventFilter().SelectClauses,
                    WhereClause = new ContentFilter
                    {
                        Elements =
                        [
                            new ContentFilterElement
                            {
                                FilterOperator = FilterOperator.OfType,
                                FilterOperands = new ExtensionObject[]
                                {
                                    new(new LiteralOperand
                                    {
                                        Value = Variant.From(ObjectTypeIds.SemanticChangeEventType)
                                    })
                                }.ToArrayOf()
                            }
                        ]
                    }
                };
                await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(ObjectIds.Server, 1, filter),
                    ValueItem(variable, 2)).ConfigureAwait(false);

                // the initial value notification.
                var dataChanges = new List<(uint Handle, DataValue Value)>();
                var events = new List<ReceivedEvent>();
                var acks = new List<SubscriptionAcknowledgement>();
                for (int i = 0; i < 20 && dataChanges.Count == 0; i++)
                {
                    await PublishOnceAsync(session, acks, events, dataChanges).ConfigureAwait(false);
                }
                Assert.That(dataChanges, Is.Not.Empty, "Initial value notification");
                Assert.That(dataChanges.Any(d => d.Value.StatusCode.SemanticsChanged), Is.False,
                    "SemanticsChanged must not be set before the change.");
                dataChanges.Clear();

                var changed = new Range { Low = range.Low - 1, High = range.High + 1 };
                StatusCode write = await WriteAttributeAsync(
                    session, euRange, Attributes.Value, Variant.FromStructure(changed)).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(write), Is.True, $"EURange write: {write}");

                for (int i = 0; i < 50 &&
                    (events.Count == 0 || !dataChanges.Any(d => d.Value.StatusCode.SemanticsChanged)); i++)
                {
                    await PublishOnceAsync(session, acks, events, dataChanges).ConfigureAwait(false);
                }
                Assert.That(events.Any(e => e.EventType == ObjectTypeIds.SemanticChangeEventType), Is.True,
                    "No SemanticChangeEvent received after the EURange write.");
                Assert.That(dataChanges.Any(d => d.Value.StatusCode.SemanticsChanged), Is.True,
                    "No value notification with the SemanticsChanged bit after the EURange write.");
            }
            finally
            {
                await WriteAttributeAsync(session, euRange, Attributes.Value, original.WrappedValue)
                    .ConfigureAwait(false);
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Queue size 1: one event, Publish, then two events, Publish: the overflow event is
        /// expected with the second Publish.
        /// </summary>
        private async Task RunQueueSizeOneOverflowAsync(NodeId notifier)
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                subscriptionId = await CreateSubscriptionAsync(session, publishingEnabled: false)
                    .ConfigureAwait(false);
                ArrayOf<MonitoredItemCreateResult> results = await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(notifier, 1, CreateEventFilter(trigger), queueSize: 1)).ConfigureAwait(false);
                // Part 4 7.21: for event items a requested queue size of 1 means the minimum
                // queue size the server requires, so the server may revise it upwards.
                uint revised = results[0].RevisedQueueSize;
                Assert.That(revised, Is.GreaterThanOrEqualTo(1u), "RevisedQueueSize");

                await WriteTriggerAsync(session, trigger).ConfigureAwait(false);
                List<ReceivedEvent> first = await PublishQueuedAsync(session, subscriptionId).ConfigureAwait(false);
                Assert.That(first.Count(e => e.SourceNode == trigger), Is.EqualTo(1), "Publish #1");
                Assert.That(first.Any(e => e.EventType == ObjectTypeIds.EventQueueOverflowEventType), Is.False,
                    "No overflow expected with one event.");

                // repeat the action until the (revised) queue is exceeded.
                await WriteTriggerAsync(session, trigger, (int)revised + 1).ConfigureAwait(false);
                List<ReceivedEvent> second = await PublishQueuedAsync(session, subscriptionId).ConfigureAwait(false);
                AssertOverflow(second, trigger, (int)revised);
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Raises more events than the revised queue size and expects the queued events plus
        /// one EventQueueOverflow event.
        /// </summary>
        private async Task RunQueueOverflowAsync(uint queueSize)
        {
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                NodeId trigger = RefNode(session, "NodeIds_Events_TriggerNode01");
                subscriptionId = await CreateSubscriptionAsync(session, publishingEnabled: false)
                    .ConfigureAwait(false);
                ArrayOf<MonitoredItemCreateResult> results = await CreateGoodItemsAsync(session, subscriptionId,
                    EventItem(RefNode(session, "CTT"), 1, CreateEventFilter(trigger), queueSize))
                    .ConfigureAwait(false);
                uint revised = results[0].RevisedQueueSize;
                Assert.That(revised, Is.GreaterThanOrEqualTo(1u), "RevisedQueueSize");

                await WriteTriggerAsync(session, trigger, (int)revised + 3).ConfigureAwait(false);
                List<ReceivedEvent> events = await PublishQueuedAsync(session, subscriptionId).ConfigureAwait(false);
                AssertOverflow(events, trigger, (int)revised);
            }
            finally
            {
                await DeleteSubscriptionAsync(session, subscriptionId).ConfigureAwait(false);
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        private static void AssertOverflow(List<ReceivedEvent> events, NodeId trigger, int queued)
        {
            List<ReceivedEvent> overflow = events
                .Where(e => e.EventType == ObjectTypeIds.EventQueueOverflowEventType)
                .ToList();
            Assert.That(overflow, Has.Count.EqualTo(1), "Exactly one EventQueueOverflow event expected.");
            Assert.That(overflow[0].SourceNode, Is.EqualTo(ObjectIds.Server), "Overflow SourceNode");
            Assert.That(overflow[0].ClientHandle, Is.EqualTo(1u));
            Assert.That(events.Count(e => e.SourceNode == trigger), Is.EqualTo(queued),
                "The queue keeps RevisedQueueSize events.");
        }

        /// <summary>
        /// Enables publishing, publishes until the queued notifications were delivered and
        /// disables publishing again.
        /// </summary>
        private static async Task<List<ReceivedEvent>> PublishQueuedAsync(ISession session, uint subscriptionId)
        {
            await SetPublishingAsync(session, subscriptionId, true).ConfigureAwait(false);
            var events = new List<ReceivedEvent>();
            var acks = new List<SubscriptionAcknowledgement>();
            for (int i = 0; i < 20; i++)
            {
                int before = events.Count;
                PublishResponse response = await PublishOnceAsync(session, acks, events, null).ConfigureAwait(false);
                if (events.Count > before && !response.MoreNotifications)
                {
                    break;
                }
            }
            await SetPublishingAsync(session, subscriptionId, false).ConfigureAwait(false);
            return events;
        }

        private static async Task SetPublishingAsync(ISession session, uint subscriptionId, bool enabled)
        {
            SetPublishingModeResponse response = await session.SetPublishingModeAsync(
                null, enabled, new uint[] { subscriptionId }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True, "SetPublishingMode");
        }

        private static async Task CloseAsync(ISession session)
        {
            try
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
            }
            finally
            {
                session.Dispose();
            }
        }
    }
}
