// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335, test case 009 of the aggregates whose status follows PercentDataGood
    /// and PercentDataBad: ReadProcessed with PercentDataGood 90 and PercentDataBad 10.
    /// </summary>
    /// <remarks>
    /// The expected values are worked out by hand from the raw samples and Part 13:
    /// <list type="bullet">
    /// <item>§5.4.3.2.1: the status is Bad if the Bad share is at least PercentDataBad, otherwise
    /// Good if the Good share is at least PercentDataGood, otherwise Uncertain_DataSubNormal.
    /// Uncertain data counts as Bad because TreatUncertainAsBad is true.</item>
    /// <item>§4.2.1.2: if PercentDataGood = 100 - PercentDataBad, as with 90/10, the result of the
    /// PercentDataGood calculation is used, so an interval below it is Uncertain and not Bad (see
    /// also the 50/50 examples of Annex A).</item>
    /// <item>PercentValues aggregates count the raw values in [start, end).</item>
    /// <item>PercentTime aggregates add up the regions between the values. The variable is sloped,
    /// so a region that ends in a Bad or Uncertain value is Uncertain (§5.4.3.2.2).</item>
    /// </list>
    /// The seeded shares are not 10 %, so other percentages put a share exactly on a threshold.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("Aggregates")]
    public class AggregatePercentDataComplianceTests : HistoryComplianceFixture
    {
        private const double kInterval = 70_000;
        private const int kIntervalCount = 10;

        /// <summary>
        /// Ten intervals of ten samples from sample 0 on. Relative to the first sample b of an
        /// interval, b+7 is Bad, b+9 is Uncertain and the others are Good, with value = sample index.
        /// PercentValues: 2 of 10 values (20 %) are non-Good. PercentTime: the regions b+6..b+7,
        /// b+7..b+8, b+8..b+9 and b+9..b+10 (40 %) are non-Good.
        /// </summary>
        private const int kMixedSamples = 10;

        /// <summary>
        /// One interval from sample 229 to 269. Only sample 268 is Bad: 1 of 40 values (2.5 %), or
        /// the regions 267..268 and 268..269 (5 %), so the interval is Good with 90/10.
        /// </summary>
        private const int kMostlyGoodStart = 229;
        private const int kMostlyGoodSamples = 40;

        /// <summary>
        /// Part 13 §5.4.3.19 Table 67: Range2 is Bad_NoData if Minimum2 or Maximum2 is Bad,
        /// Uncertain_DataSubNormal if one is Uncertain and Good otherwise. Each interval holds seven
        /// samples of the fixed-date segment. From sample 280 on every interval holds or ends
        /// at a Bad or Uncertain sample, so at least 1/7 (14.3 %) of it is Bad with
        /// TreatUncertainAsBad. With 90/10 that is Uncertain (§4.2.1.2), with 90/14 it is Bad.
        /// </summary>
        [TestCase(280, (byte)90, (byte)14, 0x80000000u, 0x809B0000u, TestName = "Range2IsBadNoDataWhenBoundsAreBad")]
        [TestCase(280, (byte)90, (byte)10, 0x40A40000u, 0x40A40000u, TestName = "Range2IsUncertainWhenBoundsAreUncertain")]
        [TestCase(280, (byte)90, (byte)90, 0x40A40000u, 0x40A40000u, TestName = "Range2IsUncertainBelowBothThresholds")]
        [TestCase(160, (byte)90, (byte)10, 0x00000000u, 0x00000000u, TestName = "Range2IsGoodWhenBoundsAreGood")]
        [Property("Compliance", "Aggregate – Range2 | 009")]
        public async Task Range2StatusFollowsMinimum2AndMaximum2Async(
            int firstSample,
            byte percentDataGood,
            byte percentDataBad,
            uint expectedMinMax,
            uint expectedRange)
        {
            NodeId[] aggregates =
            [
                ObjectIds.AggregateFunction_Minimum2,
                ObjectIds.AggregateFunction_Maximum2,
                ObjectIds.AggregateFunction_Range2
            ];
            DateTime start = Sample(firstSample);
            NodeId node = Node("Double");
            HistoryReadResponse response = await ReadAsync(
                new ReadProcessedDetails
                {
                    StartTime = start,
                    EndTime = start.AddMilliseconds(kInterval * kIntervalCount),
                    ProcessingInterval = kInterval,
                    AggregateType = aggregates.ToArrayOf(),
                    AggregateConfiguration = new AggregateConfiguration
                    {
                        UseServerCapabilitiesDefaults = false,
                        TreatUncertainAsBad = true,
                        PercentDataGood = percentDataGood,
                        PercentDataBad = percentDataBad,
                        UseSlopedExtrapolation = false
                    }
                },
                TimestampsToReturn.Source,
                [.. aggregates.Select(_ => new HistoryReadValueId { NodeId = node })]).ConfigureAwait(false);

            List<DataValue> minimum = Values(response.Results[0]);
            List<DataValue> maximum = Values(response.Results[1]);
            List<DataValue> range = Values(response.Results[2]);
            Assert.That(minimum, Has.Count.EqualTo(kIntervalCount), "Minimum2");
            Assert.That(maximum, Has.Count.EqualTo(kIntervalCount), "Maximum2");
            Assert.That(range, Has.Count.EqualTo(kIntervalCount), "Range2");

            Assert.Multiple(() =>
            {
                for (int ii = 0; ii < kIntervalCount; ii++)
                {
                    Assert.That(CodeBits(minimum[ii].StatusCode), Is.EqualTo(expectedMinMax), $"Minimum2 [{ii}]");
                    Assert.That(CodeBits(maximum[ii].StatusCode), Is.EqualTo(expectedMinMax), $"Maximum2 [{ii}]");
                    Assert.That(CodeBits(range[ii].StatusCode), Is.EqualTo(expectedRange), $"Range2 [{ii}]");
                    Assert.That(
                        range[ii].StatusCode.AggregateBits & AggregateBits.Calculated,
                        Is.EqualTo(AggregateBits.Calculated),
                        $"Range2 [{ii}] Calculated");
                    if (StatusCode.IsBad(range[ii].StatusCode))
                    {
                        Assert.That(range[ii].WrappedValue.IsNull, Is.True, $"Range2 [{ii}] value");
                    }
                    else
                    {
                        Assert.That(
                            ToDouble(range[ii]),
                            Is.EqualTo(ToDouble(maximum[ii]) - ToDouble(minimum[ii])).Within(1e-9),
                            $"Range2 [{ii}] value");
                    }
                }
            });
        }

        [Test]
        [Property("Compliance", "Aggregate – Average | 009")]
        public Task AverageStatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_Average,
                timeWeighted: false,
                // sum of the Good values b..b+6 and b+8 is 8b + 29.
                mixed: b => b + (29.0 / 8),
                allGood: b => b + 4.5,
                mostlyGood: 248,
                goodThenBad: 6);
        }

        [Test]
        [Property("Compliance", "Aggregate – Count | 009")]
        public Task CountStatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_Count,
                timeWeighted: false,
                mixed: _ => 8,
                allGood: _ => 10,
                mostlyGood: 39,
                goodThenBad: 1);
        }

        [Test]
        [Property("Compliance", "Aggregate – NumberOfTransitions | 009")]
        public Task NumberOfTransitionsStatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_NumberOfTransitions,
                timeWeighted: false,
                // every non-Bad value differs from the previous non-Bad one; the Uncertain value counts (§5.4.3.24).
                mixed: _ => 9,
                allGood: _ => 10,
                mostlyGood: 39,
                goodThenBad: 1);
        }

        /// <summary>
        /// The only value, sample 9, is Uncertain. It counts as Bad for the share, but it is a
        /// transition (§5.4.3.24), so there is a result and it is Uncertain with 90/10.
        /// </summary>
        [Test]
        [Property("Compliance", "Aggregate – NumberOfTransitions | 009")]
        public Task NumberOfTransitionsIsUncertainWithOnlyUncertainValuesAsync()
        {
            return AssertIntervalsAsync(
                ObjectIds.AggregateFunction_NumberOfTransitions,
                9,
                1,
                90,
                10,
                StatusCodes.UncertainDataSubNormal,
                _ => 1,
                1);
        }

        [Test]
        [Property("Compliance", "Aggregate – DurationInStateNonZero | 009")]
        public Task DurationInStateNonZeroStatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_DurationInStateNonZero,
                timeWeighted: true,
                // each Good non-zero value lasts 10 s; only sample 0 is zero.
                mixed: b => b == 0 ? 70_000 : 80_000,
                allGood: _ => 100_000,
                mostlyGood: 390_000,
                goodThenBad: 10_000);
        }

        [Test]
        [Property("Compliance", "Aggregate – DurationInStateZero | 009")]
        public Task DurationInStateZeroStatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_DurationInStateZero,
                timeWeighted: true,
                // only sample 0 is zero; it lasts 10 s.
                mixed: b => b == 0 ? 10_000 : 0,
                allGood: _ => 0,
                mostlyGood: 0,
                goodThenBad: 0);
        }

        [Test]
        [Property("Compliance", "Aggregate – Minimum2 | 009")]
        public Task Minimum2StatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_Minimum2,
                timeWeighted: true,
                // the start bound.
                mixed: b => b,
                allGood: b => b,
                mostlyGood: 229,
                goodThenBad: 6);
        }

        [Test]
        [Property("Compliance", "Aggregate – Maximum2 | 009")]
        public Task Maximum2StatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_Maximum2,
                timeWeighted: true,
                // the raw value at the end time is the end bound.
                mixed: b => b + 10,
                allGood: b => b + 10,
                mostlyGood: 269,
                goodThenBad: 8);
        }

        [Test]
        [Property("Compliance", "Aggregate – MinimumActualTime2 | 009")]
        public Task MinimumActualTime2StatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_MinimumActualTime2,
                timeWeighted: true,
                // the start bound, at the start time.
                mixed: b => b,
                allGood: b => b,
                mostlyGood: 229,
                goodThenBad: 6);
        }

        [Test]
        [Property("Compliance", "Aggregate – MaximumActualTime2 | 009")]
        public Task MaximumActualTime2StatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_MaximumActualTime2,
                timeWeighted: true,
                // the end bound, at the EffectiveEndTime (§3.1.3), 1 ms before the end time.
                mixed: b => b + 10,
                allGood: b => b + 10,
                mostlyGood: 269,
                goodThenBad: 8);
        }

        [Test]
        [Property("Compliance", "Aggregate – TimeAverage2 | 009")]
        public Task TimeAverage2StatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_TimeAverage2,
                timeWeighted: true,
                // 60 s sloped from b to b+6, then b+6 and b+8 for 10 s each: (6 * (b+3) + (b+6) + (b+8)) / 8.
                mixed: b => b + 4,
                allGood: b => b + 5,
                mostlyGood: 9691.0 / 39,
                goodThenBad: 6);
        }

        [Test]
        [Property("Compliance", "Aggregate – Total2 | 009")]
        public Task Total2StatusFollowsPercentDataAsync()
        {
            return AssertPercentDataAsync(
                ObjectIds.AggregateFunction_Total2,
                timeWeighted: true,
                // TimeAverage2 times 80 s, 100 s and 390 s of Good data.
                mixed: b => 80 * (b + 4),
                allGood: b => 100 * (b + 5),
                mostlyGood: 96_910,
                goodThenBad: 60);
        }

        private async Task AssertPercentDataAsync(
            NodeId aggregate,
            bool timeWeighted,
            Func<int, double> mixed,
            Func<int, double> allGood,
            double mostlyGood,
            double goodThenBad)
        {
            byte badShare = timeWeighted ? (byte)40 : (byte)20;
            byte goodShare = (byte)(100 - badShare);

            // 90/10, below 90 % Good: Uncertain although the Bad share is above PercentDataBad (§4.2.1.2).
            await AssertIntervalsAsync(
                aggregate, 0, kMixedSamples, 90, 10, StatusCodes.UncertainDataSubNormal, mixed)
                .ConfigureAwait(false);

            // both shares exactly on their thresholds: the PercentDataGood calculation decides (§4.2.1.2).
            await AssertIntervalsAsync(aggregate, 0, kMixedSamples, goodShare, badShare, StatusCodes.Good, mixed)
                .ConfigureAwait(false);

            // Bad: the Bad share is above, and then exactly on, PercentDataBad.
            await AssertIntervalsAsync(
                aggregate, 0, kMixedSamples, 90, (byte)(badShare - 1), StatusCodes.Bad, mixed)
                .ConfigureAwait(false);
            await AssertIntervalsAsync(aggregate, 0, kMixedSamples, 90, badShare, StatusCodes.Bad, mixed)
                .ConfigureAwait(false);

            // Uncertain: the Bad share is just below PercentDataBad, the Good share below PercentDataGood.
            await AssertIntervalsAsync(
                aggregate, 0, kMixedSamples, 90, (byte)(badShare + 1), StatusCodes.UncertainDataSubNormal, mixed)
                .ConfigureAwait(false);
            await AssertIntervalsAsync(
                aggregate, 0, kMixedSamples, (byte)(goodShare + 1), 100, StatusCodes.UncertainDataSubNormal, mixed)
                .ConfigureAwait(false);

            // Good: the Good share is exactly on PercentDataGood.
            await AssertIntervalsAsync(aggregate, 0, kMixedSamples, goodShare, 100, StatusCodes.Good, mixed)
                .ConfigureAwait(false);

            // Good with 90/10: no Bad data, and a Bad share below 10 %.
            await AssertIntervalsAsync(aggregate, 160, kMixedSamples, 90, 10, StatusCodes.Good, allGood)
                .ConfigureAwait(false);
            await AssertIntervalsAsync(
                aggregate, kMostlyGoodStart, kMostlyGoodSamples, 90, 10, StatusCodes.Good, _ => mostlyGood, 1)
                .ConfigureAwait(false);

            // Uncertain with 90/10: sample 6 is Good, 7 is Bad and the end bound 8 is Good. Both sloped
            // regions are non-Good, so no time is Good, but there is Good data for a result.
            await AssertIntervalsAsync(
                aggregate, 6, 2, 90, 10, StatusCodes.UncertainDataSubNormal, _ => goodThenBad, 1)
                .ConfigureAwait(false);

            // Bad with 90/10: samples 275-279 are all Bad, so there is no Good data to use.
            // Bad_NoData or Bad, depending on the aggregate.
            HistoryReadResponse noGoodData = await ReadPercentDataAsync(aggregate, 275, 4, 90, 10, 1).ConfigureAwait(false);
            DataValue value = Values(noGoodData.Results[0]).Single();
            Assert.That(StatusCode.IsBad(value.StatusCode), Is.True, $"no Good data: {value.StatusCode}");
            Assert.That(value.WrappedValue.IsNull, Is.True, "no Good data: value");
        }

        private Task<HistoryReadResponse> ReadPercentDataAsync(
            NodeId aggregate,
            int firstSample,
            int samplesPerInterval,
            byte percentDataGood,
            byte percentDataBad,
            int intervalCount)
        {
            return ReadAsync(
                new ReadProcessedDetails
                {
                    StartTime = Sample(firstSample),
                    EndTime = Sample(firstSample + (samplesPerInterval * intervalCount)),
                    ProcessingInterval = samplesPerInterval * 10_000,
                    AggregateType = new[] { aggregate }.ToArrayOf(),
                    AggregateConfiguration = new AggregateConfiguration
                    {
                        UseServerCapabilitiesDefaults = false,
                        TreatUncertainAsBad = true,
                        PercentDataGood = percentDataGood,
                        PercentDataBad = percentDataBad,
                        UseSlopedExtrapolation = false
                    }
                },
                TimestampsToReturn.Source,
                [new HistoryReadValueId { NodeId = Node("Double") }]);
        }

        private async Task AssertIntervalsAsync(
            NodeId aggregate,
            int firstSample,
            int samplesPerInterval,
            byte percentDataGood,
            byte percentDataBad,
            StatusCode expectedStatus,
            Func<int, double> expectedValue,
            int intervalCount = kIntervalCount)
        {
            string request = $"from sample {firstSample}, {percentDataGood}/{percentDataBad}";
            HistoryReadResponse response = await ReadPercentDataAsync(
                aggregate, firstSample, samplesPerInterval, percentDataGood, percentDataBad, intervalCount)
                .ConfigureAwait(false);

            List<DataValue> values = Values(response.Results[0]);
            Assert.That(values, Has.Count.EqualTo(intervalCount), request);

            Assert.Multiple(() =>
            {
                for (int ii = 0; ii < intervalCount; ii++)
                {
                    int start = firstSample + (ii * samplesPerInterval);
                    string message = $"{request} [{ii}]";
                    Assert.That(CodeBits(values[ii].StatusCode), Is.EqualTo(expectedStatus.Code), message);
                    if (StatusCode.IsBad(expectedStatus))
                    {
                        Assert.That(values[ii].WrappedValue.IsNull, Is.True, $"{message} value");
                        continue;
                    }

                    Assert.That(ToDouble(values[ii]), Is.EqualTo(expectedValue(start)).Within(1e-9), $"{message} value");
                    DateTime expectedTime = aggregate == ObjectIds.AggregateFunction_MaximumActualTime2
                        ? Sample(start + samplesPerInterval).AddMilliseconds(-1)
                        : Sample(start);
                    Assert.That((DateTime)values[ii].SourceTimestamp, Is.EqualTo(expectedTime), $"{message} timestamp");
                }
            });
        }
    }
}
