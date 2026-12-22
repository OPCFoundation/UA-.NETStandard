// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.Historian;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.History.Tests.Compliance
{
    public partial class AggregateSubscriptionComplianceTests
    {
        /// <summary>
        /// AnnotationCount counts Annotations and not raw values (Part 13 §5.4.3.20), so the
        /// expected values come from the annotations the test writes and never from a calculator.
        /// </summary>
        /// <remarks>
        /// 1. The shared scenario writes several raw values per interval and no annotation: every
        /// interval counts 0. 2. A historizing node with annotations at chosen offsets, interval
        /// boundaries included, monitored with a 1 s and a 3 s interval: every interval counts the
        /// annotations from its start (included) to its end (excluded).
        /// </remarks>
        [Test]
        [Property("Compliance", "Aggregate Subscription – AnnotationCount | 001")]
        public async Task AnnotationCountAggregateSubscriptionMatchesRawValuesAsync()
        {
            await EnsureScenarioAsync().ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                for (int inner = 0; inner < s_innerTests.Length; inner++)
                {
                    ItemResult item = m_results[("AnnotationCount", inner)];
                    AssertAnnotationCounts(
                        $"no annotations, {s_innerTests[inner].Name}",
                        item,
                        [],
                        (DateTime)m_raw[^1].SourceTimestamp);
                }
            });

            await AssertAnnotatedNodeAsync().ConfigureAwait(false);
        }

        private async Task AssertAnnotatedNodeAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            CancellationToken ct = deadline.Token;
            NodeId nodeId = ToNodeId(new ExpandedNodeId("Scalar_Static_Double", Constants.ReferenceServerNamespaceUri));
            CreateSubscriptionResponse subscription = await Session.CreateSubscriptionAsync(
                null, 100, 600, 3, 0, true, 0, ct).ConfigureAwait(false);
            uint subscriptionId = subscription.SubscriptionId;
            try
            {
                DateTime now = DateTime.UtcNow;
                DateTime startTime = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc)
                    .AddSeconds(3);

                // written before the first interval starts, so no count depends on timing.
                DateTime[] annotations =
                [
                    .. s_annotationOffsets.Select(offset => startTime.AddMilliseconds(offset))
                ];
                ArrayOf<StatusCode> written = await new HistoryClient(Session).WriteAnnotationsAsync(
                    nodeId,
                    annotations.Select((time, i) => new Annotation
                    {
                        AnnotationTime = time,
                        Message = $"annotation-{i}",
                        UserName = "test"
                    }).ToArrayOf(),
                    PerformUpdateType.Insert,
                    ct).ConfigureAwait(false);
                Assert.That(written.ToArray(), Is.All.EqualTo(StatusCodes.GoodEntryInserted));

                double[] intervals = [kDefaultInterval, kLongInterval];
                CreateMonitoredItemsResponse created = await Session.CreateMonitoredItemsAsync(
                    null,
                    subscriptionId,
                    TimestampsToReturn.Both,
                    intervals.Select((interval, i) => CreateRequest(nodeId, (uint)i, new AggregateFilter
                    {
                        AggregateType = ObjectIds.AggregateFunction_AnnotationCount,
                        StartTime = startTime,
                        ProcessingInterval = interval,
                        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
                    })).ToArrayOf(),
                    ct).ConfigureAwait(false);
                Assert.That(created.Results, Has.Count.EqualTo(intervals.Length));
                var items = new List<ItemResult>();
                foreach (MonitoredItemCreateResult result in created.Results)
                {
                    Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                    Assert.That(result.FilterResult.TryGetValue(out AggregateFilterResult? revised), Is.True);
                    items.Add(new ItemResult(result.StatusCode, revised!));
                }

                DateTime end = startTime.AddMilliseconds(kAnnotatedDuration);
                Task writing = WriteUntilAsync(nodeId, startTime.AddMilliseconds(-600), end.AddMilliseconds(600), ct);
                var acks = new List<SubscriptionAcknowledgement>();
                while (items.Exists(item => !item.Values.Exists(
                    value => (DateTime)value.ServerTimestamp >= end)))
                {
                    PublishResponse response = await Session.PublishAsync(
                        new RequestHeader { TimeoutHint = 5000 }, acks.ToArrayOf(), ct).ConfigureAwait(false);
                    acks.Clear();
                    if (response.NotificationMessage.NotificationData.Count > 0)
                    {
                        acks.Add(new SubscriptionAcknowledgement
                        {
                            SubscriptionId = response.SubscriptionId,
                            SequenceNumber = response.NotificationMessage.SequenceNumber
                        });
                    }

                    foreach (ExtensionObject notification in response.NotificationMessage.NotificationData)
                    {
                        if (notification.TryGetValue(out DataChangeNotification? data))
                        {
                            foreach (MonitoredItemNotification change in data!.MonitoredItems)
                            {
                                items[(int)change.ClientHandle].Values.Add(change.Value);
                            }
                        }
                    }
                }

                await writing.ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    foreach (ItemResult item in items)
                    {
                        AssertAnnotationCounts(
                            $"annotated node, {item.Revised.RevisedProcessingInterval} ms", item, annotations, end);
                    }
                });
            }
            finally
            {
                await Session.DeleteSubscriptionsAsync(
                    null, new[] { subscriptionId }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task WriteUntilAsync(NodeId nodeId, DateTime from, DateTime to, CancellationToken ct)
        {
            await DelayUntilAsync(from, ct).ConfigureAwait(false);
            for (int i = 0; DateTime.UtcNow < to; i++)
            {
                await WriteAsync(nodeId, i, StatusCodes.Good, ct).ConfigureAwait(false);
                await Task.Delay(kWriteIntervalMs, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Every interval that ends by <paramref name="end"/> is delivered once, in order, with the
        /// number of annotations in it.
        /// </summary>
        private static void AssertAnnotationCounts(string label, ItemResult item, DateTime[] annotations, DateTime end)
        {
            Assert.That(StatusCode.IsGood(item.CreateStatus), Is.True, $"{label}: {item.CreateStatus}");
            DateTime start = (DateTime)item.Revised.RevisedStartTime;
            double interval = item.Revised.RevisedProcessingInterval;
            Assert.That(item.Values.Select(v => (DateTime)v.SourceTimestamp), Is.Ordered.Ascending, label);

            int intervals = 0;
            for (DateTime from = start; from.AddMilliseconds(interval) <= end; from = from.AddMilliseconds(interval))
            {
                DateTime to = from.AddMilliseconds(interval);
                string at = $"{label}: interval {from:HH:mm:ss.fff}";
                var delivered = item.Values.Where(v => (DateTime)v.SourceTimestamp == from).ToList();
                Assert.That(delivered, Has.Count.EqualTo(1), at);
                intervals++;
                if (delivered.Count != 1)
                {
                    continue;
                }

                // the Partial bit depends on whether the late bound arrived before the interval was
                // published; the count does not.
                Assert.That((DateTime)delivered[0].ServerTimestamp, Is.EqualTo(to), at);
                Assert.That(StatusCode.IsGood(delivered[0].StatusCode), Is.True, $"{at}: {delivered[0].StatusCode}");
                Assert.That(
                    delivered[0].StatusCode.AggregateBits & ~AggregateBits.Partial,
                    Is.EqualTo(AggregateBits.Calculated),
                    at);
                Assert.That(delivered[0].WrappedValue.TryGetValue(out int count), Is.True, $"{at}: not an Int32");
                Assert.That(count, Is.EqualTo(annotations.Count(a => a >= from && a < to)), at);
            }

            Assert.That(intervals, Is.GreaterThanOrEqualTo(interval >= kLongInterval ? 2 : 5), label);
        }

        private const int kAnnotatedDuration = 6000;

        /// <summary>
        /// Offsets from the StartTime in ms: 1 s intervals count 2, 0, 1, 3, 0, 1 (the annotation at
        /// 6000 belongs to the next interval) and 3 s intervals count 3, 4.
        /// </summary>
        private static readonly int[] s_annotationOffsets = [0, 999, 2000, 3100, 3101, 3900, 5500, 6000];
    }
}
