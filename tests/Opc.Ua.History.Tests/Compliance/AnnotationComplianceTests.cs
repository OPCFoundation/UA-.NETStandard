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
    /// <summary>
    /// Server test suite 3335: Historical Access Annotations 000-016 (manual.js only in the CTT)
    /// and Aggregate – AnnotationCount 009-011 (no CTT script). Five annotations are written on
    /// Scalar_Static_Double, whose history starts at the fixed-date segment (2026-01-01), and
    /// counted with the AnnotationCount aggregate (Part 13 §5.4.3.37).
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("HistoricalAccess")]
    [Category("Aggregates")]
    public class AnnotationComplianceTests : HistoryComplianceFixture
    {
        private static readonly DateTime[] s_annotations =
        [
            FixedStart.AddSeconds(100),
            FixedStart.AddSeconds(300),
            FixedStart.AddSeconds(310),
            FixedStart.AddSeconds(1000),
            FixedStart.AddSeconds(2000)
        ];

        private Task? m_written;

        [Test]
        [Property("Compliance", "Historical Access Annotations | 000")]
        public async Task AnnotationCountIsListedInHistoryAggregateFunctionsAsync()
        {
            BrowseResponse response = await Session.BrowseAsync(
                null,
                null,
                0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = ObjectIds.HistoryServerCapabilities_AggregateFunctions,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0].References.ToArray()!.Select(r => ToNodeId(r.NodeId)),
                Has.Member(ObjectIds.AggregateFunction_AnnotationCount));
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 001")]
        public async Task CountAnnotationsInTimeFrameAsync()
        {
            await AssertCountsAsync(FixedStart, FixedStart.AddSeconds(400), 200_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 002")]
        public async Task CountAnnotationsWithNonDefaultConfigurationAsync()
        {
            await AssertCountsAsync(FixedStart, FixedStart.AddSeconds(400), 200_000, new AggregateConfiguration
            {
                UseServerCapabilitiesDefaults = false,
                TreatUncertainAsBad = false,
                PercentDataBad = 50,
                PercentDataGood = 50,
                UseSlopedExtrapolation = true
            }).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 003")]
        public async Task CountAnnotationsOverLargeTimeSpanAsync()
        {
            await AssertCountsAsync(FixedStart, FixedStart.AddHours(1), 600_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 004")]
        public async Task CountAnnotationsOverLargeTimeSpanReverseAsync()
        {
            await AssertReverseTotalAsync(FixedStart.AddHours(1), FixedStart, 600_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 005")]
        public async Task CountAnnotationsWhereNoneExistAsync()
        {
            await AssertCountsAsync(FixedStart.AddSeconds(3000), FixedStart.AddSeconds(3600), 200_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 006")]
        public async Task CountAnnotationsBeforeHistoryAsync()
        {
            await AssertCountsAsync(FixedStart.AddHours(-2), FixedStart.AddHours(-1), 600_000, outside: true).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 007")]
        [Property("Compliance", "Historical Access Annotations | 008")]
        public async Task CountAnnotationsStartingBeforeHistoryAsync()
        {
            await AssertCountsAsync(FixedStart.AddSeconds(-600), FixedStart.AddSeconds(600), 300_000, outside: true).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 009")]
        [Property("Compliance", "Aggregate – AnnotationCount | 009")]
        public async Task CountAnnotationsAfterHistoryAsync()
        {
            DateTime start = DateTime.UtcNow.AddHours(1);
            await AssertCountsAsync(start, start.AddHours(1), 600_000, outside: true).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 010")]
        [Property("Compliance", "Historical Access Annotations | 011")]
        [Property("Compliance", "Aggregate – AnnotationCount | 010")]
        [Property("Compliance", "Aggregate – AnnotationCount | 011")]
        public async Task CountAnnotationsEndingAfterHistoryAsync()
        {
            // the history of the node ends with the samples seeded relative to the server start
            // (now); the request starts inside it at the third annotation and ends after it.
            DateTime start = FixedStart.AddSeconds(300);
            DateTime end = DateTime.UtcNow.AddHours(1);
            double interval = Math.Ceiling((end - start).TotalMilliseconds / 4);
            await AssertCountsAsync(start, end, interval, outside: true).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 012")]
        public async Task CountAnnotationsSlightlyAroundPeriodWithAnnotationsAsync()
        {
            await AssertCountsAsync(FixedStart.AddSeconds(299), FixedStart.AddSeconds(311), 6_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 013")]
        public async Task CountAnnotationsFromAnnotationToAnnotationAsync()
        {
            // the interval includes its start and excludes its end (Part 13 §5.4.2.2).
            await AssertCountsAsync(s_annotations[1], s_annotations[3], 350_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 014")]
        public async Task CountAnnotationsFromAnnotationToAnnotationReverseAsync()
        {
            await AssertReverseTotalAsync(s_annotations[3], s_annotations[1], 350_000).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 015")]
        public async Task CountAnnotationsWithUnevenProcessingIntervalAsync()
        {
            // 2100 s / 400 s: five full intervals and a last one of 100 s.
            List<DataValue> values = await AssertCountsAsync(FixedStart, FixedStart.AddSeconds(2100), 400_000).ConfigureAwait(false);
            Assert.That(values, Has.Count.EqualTo(6));
        }

        [Test]
        [Property("Compliance", "Historical Access Annotations | 016")]
        public async Task CountAnnotationsWithContinuationPointAsync()
        {
            await EnsureAnnotationsAsync().ConfigureAwait(false);
            DataValue max = await ReadValueAsync(VariableIds.HistoryServerCapabilities_MaxReturnDataValues).ConfigureAwait(false);
            max.WrappedValue.TryGetValue(out uint maxValues);
            if (maxValues == 0)
            {
                // no server limit: ask for more intervals than one response returns by default.
                maxValues = 1000;
            }

            // one interval per 1 s from FixedStart: maxValues + 10 intervals need a continuation point
            // when the server enforces MaxReturnDataValues.
            DateTime end = FixedStart.AddSeconds(maxValues + 10);
            ReadProcessedDetails details = Processed(FixedStart, end, 1000, null);
            var counts = new List<DataValue>();
            HistoryReadResponse page = await ReadAsync(details, TimestampsToReturn.Source, [new() { NodeId = Node("Double") }]).ConfigureAwait(false);
            for (int pages = 0; ; pages++)
            {
                HistoryReadResult result = page.Results[0];
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                List<DataValue> values = Values(result);
                Assert.That(values, Has.Count.LessThanOrEqualTo((int)maxValues));
                counts.AddRange(values);
                if (result.ContinuationPoint.IsEmpty)
                {
                    break;
                }

                Assert.That(pages, Is.LessThan(100));
                page = await ReadAsync(details, TimestampsToReturn.Source,
                    [new() { NodeId = Node("Double"), ContinuationPoint = result.ContinuationPoint }]).ConfigureAwait(false);
            }

            Assert.That(counts, Has.Count.EqualTo(maxValues + 10));
            Assert.That(counts.Sum(Count), Is.EqualTo(s_annotations.Count(a => a < end)));
        }

        private async Task<List<DataValue>> AssertCountsAsync(
            DateTime start,
            DateTime end,
            double interval,
            AggregateConfiguration? configuration = null,
            bool outside = false)
        {
            await EnsureAnnotationsAsync().ConfigureAwait(false);
            HistoryReadResponse read = await ReadAsync(Processed(start, end, interval, configuration),
                TimestampsToReturn.Source, [new() { NodeId = Node("Double") }]).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            List<DataValue> values = Values(result);
            int expectedIntervals = (int)Math.Ceiling((end - start).TotalMilliseconds / interval);
            Assert.That(values, Has.Count.EqualTo(expectedIntervals), "one value per interval");

            for (int i = 0; i < values.Count; i++)
            {
                DateTime from = start.AddMilliseconds(i * interval);
                DateTime to = new[] { from.AddMilliseconds(interval), end }.Min();
                DataValue value = values[i];
                Assert.That((DateTime)value.SourceTimestamp, Is.EqualTo(from), $"interval {i} start");
                int expected = s_annotations.Count(a => a >= from && a < to);
                if (outside && expected == 0 && value.StatusCode == StatusCodes.BadNoData)
                {
                    // an interval without data outside the archive may report BadNoData.
                    continue;
                }

                Assert.That(StatusCode.IsBad(value.StatusCode), Is.False, $"interval {i}: {value.StatusCode}");
                Assert.That(Count(value), Is.EqualTo(expected), $"interval {i} ({from:HH:mm:ss}-{to:HH:mm:ss})");
            }

            return values;
        }

        private async Task AssertReverseTotalAsync(DateTime start, DateTime end, double interval)
        {
            await EnsureAnnotationsAsync().ConfigureAwait(false);
            HistoryReadResponse read = await ReadAsync(Processed(start, end, interval, null),
                TimestampsToReturn.Source, [new() { NodeId = Node("Double") }]).ConfigureAwait(false);
            List<DataValue> values = Values(read.Results[0]);
            Assert.That(values, Has.Count.EqualTo((int)Math.Ceiling((start - end).TotalMilliseconds / interval)));
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.Ordered.Descending);

            // time flows backward: each interval includes its later end and excludes its earlier one.
            int expected = s_annotations.Count(a => a > end && a <= start);
            Assert.That(values.Sum(Count), Is.EqualTo(expected));
        }

        private static ReadProcessedDetails Processed(DateTime start, DateTime end, double interval, AggregateConfiguration? configuration)
        {
            return new ReadProcessedDetails
            {
                StartTime = start,
                EndTime = end,
                ProcessingInterval = interval,
                AggregateType = new[] { ObjectIds.AggregateFunction_AnnotationCount }.ToArrayOf(),
                AggregateConfiguration = configuration ?? new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            };
        }

        private static int Count(DataValue value)
        {
            return value.WrappedValue.IsNull ? 0 : Convert.ToInt32(value.WrappedValue.AsBoxedObject(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private Task EnsureAnnotationsAsync()
        {
            return m_written ??= WriteAnnotationsAsync();
        }

        private async Task WriteAnnotationsAsync()
        {
            var client = new HistoryClient(Session);
            ArrayOf<StatusCode> results = await client.WriteAnnotationsAsync(
                Node("Double"),
                s_annotations.Select((t, i) => new Annotation { AnnotationTime = t, Message = $"compliance-{i}", UserName = "test" }).ToArrayOf(),
                PerformUpdateType.Insert).ConfigureAwait(false);
            Assert.That(results.ToArray(), Is.All.EqualTo(StatusCodes.GoodEntryInserted));
        }
    }
}
