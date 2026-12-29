// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server;

namespace Opc.Ua.History.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335, "Aggregate Subscription – &lt;aggregate&gt;" (Monitor Aggregate Filter):
    /// test case 000 (the aggregate is listed in the AggregateFunctions folders) and test case 001
    /// (a monitoring subscription with an aggregate filter and a control subscription without one,
    /// values written for several processing intervals, the expected aggregates calculated from the
    /// raw values of the control subscription and compared with the values the monitoring
    /// subscription delivered). The CTT ships no scripts for these conformance units.
    /// </summary>
    /// <remarks>
    /// One scenario runs once for all aggregates: one monitored item per aggregate and inner test on
    /// one node, written every 200 ms with Good, Uncertain and Bad values for about 7 seconds. The
    /// inner tests of 001 are: the server defaults with a 1 s interval, a longer (3 s) interval,
    /// PercentDataGood/PercentDataBad 50/50, 90/10 and 10/10, and UseSlopedExtrapolation. The
    /// expected values come from the server's aggregate calculator applied to the control
    /// subscription's raw values, as the CTT procedure does with its own calculator. Whether the
    /// calculators compute each aggregate correctly is checked by the Aggregate conformance units
    /// of the weekly CTT run (HistoryReadProcessed, CTT native oracle); this test checks the
    /// subscription path: filter acceptance and revision, interval alignment to the StartTime, every
    /// completed interval delivered once, value, StatusCode and timestamps. Count, Minimum,
    /// Maximum, Start and End of the default inner test are also checked against values computed
    /// here from the raw samples.
    /// <para>
    /// The non-Good samples are Uncertain, and the inner tests use TreatUncertainAsBad = TRUE, so
    /// they count as Bad data for PercentDataGood/PercentDataBad (Part 13 §4.2.1.2). Every 7th
    /// sample has a Bad StatusCode: the aggregate monitored items pass it to their calculator,
    /// with its SourceTimestamp, like any other raw value.
    /// </para>
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("Aggregates")]
    [Category("AggregateSubscription")]
    [NonParallelizable]
    public partial class AggregateSubscriptionComplianceTests : TestFixture
    {
        private const double kDefaultInterval = 1000;
        private const double kLongInterval = 3000;
        private const int kWriteIntervalMs = 200;
        private const int kWriteCount = 36;
        private const uint kQueueSize = 60;

        private static readonly ExpandedNodeId s_node =
            new("DataAccess_AnalogType_Double", Constants.ReferenceServerNamespaceUri);

        private static readonly InnerTest[] s_innerTests =
        [
            new("defaults", kDefaultInterval, new AggregateConfiguration { UseServerCapabilitiesDefaults = true }),
            new("long interval", kLongInterval, new AggregateConfiguration { UseServerCapabilitiesDefaults = true }),
            new("Good 50 Bad 50", kDefaultInterval, Configuration(50, 50, false)),
            new("Good 90 Bad 10", kDefaultInterval, Configuration(90, 10, false)),
            new("Good 10 Bad 10", kDefaultInterval, Configuration(10, 10, false)),
            new("sloped extrapolation", kDefaultInterval, Configuration(100, 100, true))
        ];

        private readonly Dictionary<(string Aggregate, int Inner), ItemResult> m_results = [];
        private readonly List<DataValue> m_raw = [];
        private Task? m_scenario;

        /// <summary>
        /// Checks test case 000: the aggregate is listed in Server.ServerCapabilities.AggregateFunctions
        /// and in HistoryServerCapabilities.AggregateFunctions.
        /// </summary>
        private async Task AssertAggregateListedAsync(string aggregate)
        {
            NodeId aggregateId = GetAggregateId(aggregate);
            foreach (NodeId folder in new[]
            {
                ObjectIds.Server_ServerCapabilities_AggregateFunctions,
                ObjectIds.HistoryServerCapabilities_AggregateFunctions
            })
            {
                BrowseResponse response = await Session.BrowseAsync(
                    null,
                    null,
                    0,
                    new BrowseDescription[]
                    {
                        new()
                        {
                            NodeId = folder,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                            IncludeSubtypes = true,
                            NodeClassMask = (uint)NodeClass.Object,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);

                Assert.That(response.Results, Has.Count.EqualTo(1));
                Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                    $"Browse of {folder} failed: {response.Results[0].StatusCode}");
                List<ReferenceDescription> references = [.. response.Results[0].References];
                Assert.That(
                    references.Any(r => ToNodeId(r.NodeId) == aggregateId &&
                        r.TypeDefinition == ObjectTypeIds.AggregateFunctionType),
                    Is.True,
                    $"{aggregate} ({aggregateId}) is not listed in {folder}.");
            }
        }

        /// <summary>
        /// Checks test case 001 for one aggregate: every inner test delivers the expected aggregates.
        /// </summary>
        private async Task AssertAggregateSubscriptionAsync(string aggregate)
        {
            await EnsureScenarioAsync().ConfigureAwait(false);
            NodeId aggregateId = GetAggregateId(aggregate);
            AggregateManager manager = ReferenceServer.CurrentInstance!.AggregateManager!;

            Assert.Multiple(() =>
            {
                for (int inner = 0; inner < s_innerTests.Length; inner++)
                {
                    InnerTest test = s_innerTests[inner];
                    ItemResult item = m_results[(aggregate, inner)];
                    string label = $"{aggregate}, {test.Name}";
                    Assert.That(StatusCode.IsGood(item.CreateStatus), Is.True,
                        $"{label}: CreateMonitoredItems returned {item.CreateStatus}.");
                    if (!StatusCode.IsGood(item.CreateStatus))
                    {
                        continue;
                    }

                    // Part 4 §7.22.4: the processing interval is revised up, never down, and the
                    // StartTime is kept (it is in the past by the time the request arrives, or now).
                    Assert.That(item.Revised.RevisedProcessingInterval, Is.EqualTo(test.Interval),
                        $"{label}: revised processing interval");
                    List<DataValue> expected = Calculate(
                        manager, aggregateId, item.Revised, test.Configuration);
                    AssertDelivered(label, item, expected);
                    if (inner == 0)
                    {
                        AssertIndependentOracle(aggregate, item);
                    }
                }
            });
        }

        private void AssertDelivered(string label, ItemResult item, List<DataValue> expected)
        {
            // only intervals that ended before the last raw value are complete in both sequences.
            DateTime lastRaw = (DateTime)m_raw[^1].SourceTimestamp;
            double interval = item.Revised.RevisedProcessingInterval;
            DateTime start = (DateTime)item.Revised.RevisedStartTime;
            List<DataValue> complete = expected
                .Where(v => IntervalStart(start, interval, v.SourceTimestamp).AddMilliseconds(interval) <= lastRaw)
                .ToList();
            Assert.That(complete, Has.Count.GreaterThanOrEqualTo(interval >= kLongInterval ? 2 : 5),
                $"{label}: the scenario produced too few complete intervals.");

            var delivered = item.Values
                .GroupBy(v => (DateTime)v.SourceTimestamp)
                .ToDictionary(g => g.Key, g => g.ToList());
            foreach (List<DataValue> values in delivered.Values)
            {
                Assert.That(values, Has.Count.EqualTo(1),
                    $"{label}: interval {values[0].SourceTimestamp:HH:mm:ss.fff} delivered more than once.");
            }

            bool actualTime = s_actualTimeAggregates.Contains(label.Split(',')[0]);
            foreach (DataValue value in item.Values)
            {
                DateTime from = IntervalStart(start, interval, value.SourceTimestamp);
                if (!actualTime)
                {
                    Assert.That((DateTime)value.SourceTimestamp, Is.EqualTo(from),
                        $"{label}: SourceTimestamp {value.SourceTimestamp:HH:mm:ss.fff} is not an interval start.");
                }

                Assert.That((DateTime)value.ServerTimestamp, Is.EqualTo(from.AddMilliseconds(interval)),
                    $"{label}: ServerTimestamp is not the interval end (Part 4 §7.22.4).");
            }

            foreach (DataValue want in complete)
            {
                DateTime at = (DateTime)want.SourceTimestamp;
                if (!delivered.TryGetValue(at, out List<DataValue>? got))
                {
                    Assert.Fail($"{label}: interval {at:HH:mm:ss.fff} was not delivered.");
                    continue;
                }

                Assert.That(got[0].StatusCode, Is.EqualTo(want.StatusCode),
                    $"{label}: StatusCode of interval {at:HH:mm:ss.fff}");
                AssertValueEqual(label, at, got[0].WrappedValue, want.WrappedValue);
            }
        }

        private static void AssertValueEqual(string label, DateTime at, Variant got, Variant want)
        {
            if (want.TryGetValue(out double expectedDouble) && got.TryGetValue(out double actualDouble))
            {
                Assert.That(actualDouble, Is.EqualTo(expectedDouble).Within(1e-9),
                    $"{label}: value of interval {at:HH:mm:ss.fff}");
                return;
            }

            Assert.That(got, Is.EqualTo(want), $"{label}: value of interval {at:HH:mm:ss.fff}");
        }

        /// <summary>
        /// Count, Minimum, Maximum, Start and End of the default inner test, computed here from the
        /// raw values of the control subscription (Part 13 §5.4.3): Count counts Good values only
        /// (Mantis 11495), Minimum and Maximum take Uncertain values as candidates (Mantis 11426),
        /// Start and End are the first and last raw value with its own StatusCode, Bad included
        /// (Part 13 §5.4.3.25 and §5.4.3.26).
        /// </summary>
        private void AssertIndependentOracle(string aggregate, ItemResult item)
        {
            if (aggregate is not ("Count" or "Minimum" or "Maximum" or "Start" or "End"))
            {
                return;
            }

            DateTime start = (DateTime)item.Revised.RevisedStartTime;
            double interval = item.Revised.RevisedProcessingInterval;
            DateTime lastRaw = (DateTime)m_raw[^1].SourceTimestamp;
            foreach (DataValue got in item.Values)
            {
                DateTime from = IntervalStart(start, interval, got.SourceTimestamp);
                DateTime to = from.AddMilliseconds(interval);
                if (from < start || to > lastRaw)
                {
                    continue;
                }

                var inInterval = m_raw
                    .Where(v => (DateTime)v.SourceTimestamp >= from && (DateTime)v.SourceTimestamp < to)
                    .ToList();
                var good = inInterval.Where(v => StatusCode.IsGood(v.StatusCode)).ToList();
                var nonBad = inInterval.Where(v => !StatusCode.IsBad(v.StatusCode)).ToList();
                string label = $"{aggregate} (independent), interval {from:HH:mm:ss.fff}";
                switch (aggregate)
                {
                    case "Count":
                        Assert.That(Convert.ToInt32(got.WrappedValue.AsBoxedObject(), System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(good.Count), label);
                        break;
                    case "Minimum" when nonBad.Count > 0:
                        Assert.That(ToDouble(got), Is.EqualTo(nonBad.Min(ToDouble)), label);
                        break;
                    case "Maximum" when nonBad.Count > 0:
                        Assert.That(ToDouble(got), Is.EqualTo(nonBad.Max(ToDouble)), label);
                        break;
                    case "Start" when inInterval.Count > 0:
                        AssertRawValue(got, inInterval[0], label);
                        break;
                    case "End" when inInterval.Count > 0:
                        AssertRawValue(got, inInterval[^1], label);
                        break;
                }
            }
        }

        private static void AssertRawValue(DataValue got, DataValue raw, string label)
        {
            Assert.That(got.StatusCode.CodeBits, Is.EqualTo(raw.StatusCode.CodeBits), label);
            Assert.That((DateTime)got.SourceTimestamp, Is.EqualTo((DateTime)raw.SourceTimestamp), label);
            if (!StatusCode.IsBad(raw.StatusCode))
            {
                Assert.That(ToDouble(got), Is.EqualTo(ToDouble(raw)), label);
            }
        }

        private List<DataValue> Calculate(
            AggregateManager manager,
            NodeId aggregateId,
            AggregateFilterResult revised,
            AggregateConfiguration requested)
        {
            AggregateConfiguration configuration = revised.RevisedAggregateConfiguration ?? requested;
            IAggregateCalculator calculator = manager.CreateCalculator(
                aggregateId,
                revised.RevisedStartTime,
                DateTime.MaxValue,
                revised.RevisedProcessingInterval,
                false,
                configuration) ??
                throw new AssertionException($"No calculator for {aggregateId}.");
            var values = new List<DataValue>();
            foreach (DataValue raw in m_raw)
            {
                calculator.QueueRawValue(raw);

                while (calculator.TryGetProcessedValue(false, out DataValue processed))
                {
                    values.Add(processed);
                }
            }

            return values;
        }

        private Task EnsureScenarioAsync()
        {
            return m_scenario ??= RunScenarioAsync();
        }

        private async Task RunScenarioAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            NodeId nodeId = ToNodeId(s_node);

            // the node must accept Value + StatusCode + SourceTimestamp writes.
            await WriteAsync(nodeId, 50, StatusCodes.Good, deadline.Token).ConfigureAwait(false);

            CreateSubscriptionResponse subscription = await Session.CreateSubscriptionAsync(
                null, 100, 600, 3, 0, true, 0, deadline.Token).ConfigureAwait(false);
            uint subscriptionId = subscription.SubscriptionId;
            try
            {
                DateTime startTime = DateTime.UtcNow;
                startTime = new DateTime(startTime.Ticks - (startTime.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc)
                    .AddSeconds(2);

                string[] aggregates = [.. AggregateNames];
                var requests = new List<MonitoredItemCreateRequest>();
                var keys = new List<(string, int)>();
                uint handle = 1;

                // the control item: no filter, every write reported.
                requests.Add(CreateRequest(nodeId, handle++, null));
                foreach (string aggregate in aggregates)
                {
                    for (int inner = 0; inner < s_innerTests.Length; inner++)
                    {
                        InnerTest test = s_innerTests[inner];
                        requests.Add(CreateRequest(nodeId, handle++, new AggregateFilter
                        {
                            AggregateType = GetAggregateId(aggregate),
                            StartTime = startTime,
                            ProcessingInterval = test.Interval,
                            AggregateConfiguration = test.Configuration
                        }));
                        keys.Add((aggregate, inner));
                    }
                }

                CreateMonitoredItemsResponse created = await Session.CreateMonitoredItemsAsync(
                    null,
                    subscriptionId,
                    TimestampsToReturn.Both,
                    requests.ToArrayOf(),
                    deadline.Token).ConfigureAwait(false);
                Assert.That(created.Results, Has.Count.EqualTo(requests.Count));
                Assert.That(StatusCode.IsGood(created.Results[0].StatusCode), Is.True,
                    $"control item: {created.Results[0].StatusCode}");

                var byHandle = new Dictionary<uint, ItemResult>();
                for (int i = 0; i < keys.Count; i++)
                {
                    MonitoredItemCreateResult result = created.Results[i + 1];
                    result.FilterResult.TryGetValue(out AggregateFilterResult? revised);
                    var item = new ItemResult(result.StatusCode, revised ?? new AggregateFilterResult());
                    m_results[keys[i]] = item;
                    byHandle[requests[i + 1].RequestedParameters.ClientHandle] = item;
                }

                Task publishing = PublishLoopAsync(byHandle, deadline.Token);

                // writes start shortly before the StartTime so the first interval has a bound.
                await DelayUntilAsync(startTime.AddMilliseconds(-3 * kWriteIntervalMs), deadline.Token).ConfigureAwait(false);
                for (int i = 0; i < kWriteCount; i++)
                {
                    (double value, StatusCode status) = Sample(i);
                    await WriteAsync(nodeId, value, status, deadline.Token).ConfigureAwait(false);
                    await Task.Delay(kWriteIntervalMs, deadline.Token).ConfigureAwait(false);
                }

                // let the last intervals complete and be published.
                await Task.Delay(1500, deadline.Token).ConfigureAwait(false);
                m_stopPublishing = true;
                await publishing.ConfigureAwait(false);
            }
            finally
            {
                await Session.DeleteSubscriptionsAsync(
                    null, new[] { subscriptionId }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            }

            Assert.That(m_raw, Has.Count.GreaterThanOrEqualTo(kWriteCount),
                "The control subscription did not report every write.");
        }

        private volatile bool m_stopPublishing;

        private async Task PublishLoopAsync(Dictionary<uint, ItemResult> byHandle, CancellationToken ct)
        {
            var acks = new List<SubscriptionAcknowledgement>();
            while (!m_stopPublishing)
            {
                PublishResponse response = await Session.PublishAsync(
                    new RequestHeader { TimeoutHint = 5000 },
                    acks.ToArrayOf(),
                    ct).ConfigureAwait(false);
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
                    if (!notification.TryGetValue(out DataChangeNotification? data))
                    {
                        continue;
                    }

                    foreach (MonitoredItemNotification change in data!.MonitoredItems)
                    {
                        if (change.ClientHandle == 1)
                        {
                            m_raw.Add(change.Value);
                        }
                        else if (byHandle.TryGetValue(change.ClientHandle, out ItemResult? item))
                        {
                            item.Values.Add(change.Value);
                        }
                    }
                }
            }
        }

        private async Task WriteAsync(NodeId nodeId, double value, StatusCode status, CancellationToken ct)
        {
            WriteResponse response = await Session.WriteAsync(
                null,
                new WriteValue[]
                {
                    new()
                    {
                        NodeId = nodeId,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(value), status, DateTimeUtc.Now)
                    }
                }.ToArrayOf(),
                ct).ConfigureAwait(false);
            Assert.That(response.Results[0], Is.EqualTo(StatusCodes.Good),
                $"Write of {value} with {status} failed.");
        }

        /// <summary>
        /// The raw sample i: distinct consecutive values, every 7th Bad, every 4th and every 6th
        /// Uncertain, so the percentages of Good, Uncertain and Bad data differ between the intervals.
        /// </summary>
        private static (double Value, StatusCode Status) Sample(int i)
        {
            double value = 10 + ((i * 7) % 53) + (i * 0.25);
            StatusCode status = i % 7 == 6
                ? StatusCodes.BadSensorFailure
                : i % 4 == 3
                ? StatusCodes.UncertainSensorNotAccurate
                : i % 6 == 5 ? StatusCodes.UncertainLastUsableValue : StatusCodes.Good;
            return (value, status);
        }

        private static MonitoredItemCreateRequest CreateRequest(NodeId nodeId, uint handle, AggregateFilter? filter)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = handle,
                    SamplingInterval = 0,
                    QueueSize = filter == null ? 1000 : kQueueSize,
                    DiscardOldest = true,
                    Filter = filter == null
                        ? new ExtensionObject(new DataChangeFilter { Trigger = DataChangeTrigger.StatusValueTimestamp })
                        : new ExtensionObject(filter)
                }
            };
        }

        private static AggregateConfiguration Configuration(byte good, byte bad, bool sloped)
        {
            return new AggregateConfiguration
            {
                UseServerCapabilitiesDefaults = false,
                TreatUncertainAsBad = true,
                PercentDataGood = good,
                PercentDataBad = bad,
                UseSlopedExtrapolation = sloped
            };
        }

        private static async Task DelayUntilAsync(DateTime utc, CancellationToken ct)
        {
            TimeSpan wait = utc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Start, End and the *ActualTime aggregates return the timestamp of the raw value they
        /// select instead of the interval start (Part 13 §5.4.3).
        /// </summary>
        private static readonly HashSet<string> s_actualTimeAggregates =
        [
            "Start", "End", "MinimumActualTime", "MaximumActualTime", "MinimumActualTime2", "MaximumActualTime2"
        ];

        private static DateTime IntervalStart(DateTime start, double interval, DateTimeUtc timestamp)
        {
            double offset = ((DateTime)timestamp - start).TotalMilliseconds;
            return start.AddMilliseconds(Math.Floor(offset / interval) * interval);
        }

        private static double ToDouble(DataValue value)
        {
            return Convert.ToDouble(value.WrappedValue.AsBoxedObject(), System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The NodeId of the standard aggregate function with the given name (ObjectIds.AggregateFunction_&lt;name&gt;).
        /// </summary>
        internal static NodeId GetAggregateId(string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            string member = "AggregateFunction_" + name;
            object? value = typeof(ObjectIds).GetField(member, flags)?.GetValue(null) ??
                typeof(ObjectIds).GetProperty(member, flags)?.GetValue(null);
            return value is NodeId nodeId ? nodeId : throw new ArgumentException($"Unknown aggregate {name}.", nameof(name));
        }

        private sealed record InnerTest(string Name, double Interval, AggregateConfiguration Configuration);

        private sealed class ItemResult(StatusCode createStatus, AggregateFilterResult revised)
        {
            public StatusCode CreateStatus { get; } = createStatus;
            public AggregateFilterResult Revised { get; } = revised;
            public List<DataValue> Values { get; } = [];
        }
    }
}
