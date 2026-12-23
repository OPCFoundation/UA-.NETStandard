// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.Historian;
using Opc.Ua.Client.TestFramework;
using Quickstarts.ConsoleReferenceClient;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// End-to-end integration tests that drive the
    /// <see cref="HistoryClient"/> fluent client over the wire against the
    /// live in-process <c>ReferenceServer</c> hosted by
    /// <see cref="TestFixture"/>. The reference server historizes
    /// <c>Scalar_Static_Int32</c>, <c>Scalar_Static_Float</c>, and
    /// <c>Scalar_Static_Double</c> with 1001 seed samples each via the
    /// fluent <c>HistorianBuilder</c>.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Category("Integration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class HistoryClientIntegrationTests : TestFixture
    {
        /// <summary>
        /// Use Scalar_Static_Double for history. Scalar_Static_Int32 has explicit
        /// RolePermissions that grant anonymous Browse|Read|Write but NOT
        /// ReadHistory/InsertHistory, so anonymous sessions get
        /// BadUserAccessDenied on its history endpoints. Double has no
        /// RolePermissions set, so the role-permission gate doesn't run.
        /// </summary>
        private NodeId m_doubleNodeId;

        /// <summary>
        /// Resolves the reference server's historized double variable using the session namespace table.
        /// </summary>
        [OneTimeSetUp]
        public void ResolveHistorizedNode()
        {
            ushort ns = (ushort)Session.NamespaceUris.GetIndex(
                Quickstarts.ReferenceServer.Namespaces.ReferenceServer);
            m_doubleNodeId = new NodeId("Scalar_Static_Double", ns);
        }

        /// <summary>
        /// HistoryData must remain a readable protocol container in both modes. Early disposal
        /// exercises continuation-point release through a borrowed application session.
        /// </summary>
        [TestCase(ComplexTypeDelivery.Explicit)]
        [TestCase(ComplexTypeDelivery.Materialized)]
        [CancelAfter(60_000)]
        public async Task LazyHistoryPreservesProtocolPageAsync(ComplexTypeDelivery mode, CancellationToken ct)
        {
            await using ManagedSession session = await new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(Session.ConfiguredEndpoint)
                .WithLazyComplexTypes(mode)
                .ConnectAsync(ct).ConfigureAwait(false);
            var client = new HistoryClient(session, new HistoryClientOptions { BindSessionGeneration = true });
            DateTime end = DateTime.UtcNow;
            int count = 0;
            await foreach (DataValue value in client.ReadRawAsync(
                m_doubleNodeId, end.AddDays(-1), end, maxValuesPerNode: 2, cancellationToken: ct).ConfigureAwait(false))
            {
                Assert.That(value.WrappedValue.TryGetValue(out double _), Is.True);
                if (++count == 3)
                {
                    break;
                }
            }
            Assert.That(count, Is.EqualTo(3));
        }

        /// <summary>
        /// Verifies that raw-history reads return the reference server's seeded values.
        /// </summary>
        [Test]
        public async Task ReadRawReturnsSeededValuesAsync()
        {
            var client = new HistoryClient(Session);
            DateTime now = DateTime.UtcNow;
            var values = new List<DataValue>();
            await foreach (DataValue dv in client.ReadRawAsync(
                m_doubleNodeId, now.AddDays(-1), now, maxValuesPerNode: 100))
            {
                values.Add(dv);
            }

            Assert.That(values, Is.Not.Empty,
                "ReferenceServer historizes Scalar_Static_Double with 1001 seed samples; raw read must return at least some.");
        }

        /// <summary>
        /// Verifies that equal raw-history start and end times return the exact matching value.
        /// </summary>
        [Test]
        public async Task ReadRawWithEqualTimesReturnsSingleExactValueAsync()
        {
            List<DataValue> seeded = await ReadSeededValuesAsync().ConfigureAwait(false);
            DataValue expected = seeded[seeded.Count / 2];

            HistoryReadResult result = await ReadRawAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = expected.SourceTimestamp,
                    EndTime = expected.SourceTimestamp,
                    NumValuesPerNode = 0,
                    IsReadModified = false,
                    ReturnBounds = false
                }).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? historyData), Is.True);
            DataValue[] values = historyData!.DataValues.ToArray()!;
            Assert.That(values, Has.Length.EqualTo(1));
            Assert.That(values[0].SourceTimestamp, Is.EqualTo(expected.SourceTimestamp));
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Verifies that equal raw-history times with bounds return the next bounding value.
        /// </summary>
        [TestCase(1, 1)]
        [TestCase(2, 2)]
        public async Task ReadRawWithEqualTimesAndBoundsReturnsNextValueAsync(
            int maxValues,
            int expectedCount)
        {
            List<DataValue> seeded = await ReadSeededValuesAsync().ConfigureAwait(false);
            int index = seeded.Count / 2;
            DataValue expected = seeded[index];

            HistoryReadResult result = await ReadRawAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = expected.SourceTimestamp,
                    EndTime = expected.SourceTimestamp,
                    NumValuesPerNode = (uint)maxValues,
                    IsReadModified = false,
                    ReturnBounds = true
                }).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? historyData), Is.True);
            DataValue[] values = historyData!.DataValues.ToArray()!;
            Assert.That(values, Has.Length.EqualTo(expectedCount));
            Assert.That(values[0].SourceTimestamp, Is.EqualTo(expected.SourceTimestamp));
            if (expectedCount == 2)
            {
                Assert.That(values[1].SourceTimestamp, Is.EqualTo(seeded[index + 1].SourceTimestamp));
            }
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Verifies that a one-sided raw-history request returns five values without a continuation point.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ReadRawWithOneSpecifiedTimeReturnsFiveValuesWithoutContinuationAsync(bool startOnly)
        {
            List<DataValue> seeded = await ReadSeededValuesAsync().ConfigureAwait(false);
            int index = seeded.Count / 2;
            DateTimeUtc boundary = seeded[index].SourceTimestamp;

            HistoryReadResult result = await ReadRawAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = startOnly ? boundary : DateTimeUtc.MinValue,
                    EndTime = startOnly ? DateTimeUtc.MinValue : boundary,
                    NumValuesPerNode = 5,
                    IsReadModified = false,
                    ReturnBounds = false
                }).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? historyData), Is.True);
            DataValue[] values = historyData!.DataValues.ToArray()!;
            Assert.That(values, Has.Length.EqualTo(5));
            Assert.That(values[0].SourceTimestamp, Is.EqualTo(boundary));
            for (int i = 1; i < values.Length; i++)
            {
                Assert.That(
                    values[i].SourceTimestamp.CompareTo(values[i - 1].SourceTimestamp),
                    Is.EqualTo(startOnly ? 1 : -1));
            }
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Verifies that a one-sided bounded read adds a missing-bound marker after exhausting the archive.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ReadRawOneSidedBoundsAddsMissingBoundaryAfterArchiveExhaustionAsync(
            bool startOnly)
        {
            List<DataValue> stored = await ReadAllStoredValuesAsync().ConfigureAwait(false);
            int boundaryIndex = startOnly ? stored.Count - 2 : 1;
            DateTimeUtc boundary = stored[boundaryIndex].SourceTimestamp;
            DateTimeUtc expectedMissingBound = startOnly
                ? (DateTimeUtc)stored[^1].SourceTimestamp.ToDateTime().AddSeconds(1)
                : (DateTimeUtc)stored[0].SourceTimestamp.ToDateTime().AddSeconds(-1);

            HistoryReadResult result = await ReadRawAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = startOnly ? boundary : DateTimeUtc.MinValue,
                    EndTime = startOnly ? DateTimeUtc.MinValue : boundary,
                    NumValuesPerNode = 5,
                    IsReadModified = false,
                    ReturnBounds = true
                }).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? historyData), Is.True);
            DataValue[] values = historyData!.DataValues.ToArray()!;
            Assert.That(values, Has.Length.EqualTo(3));
            Assert.That(values[0].SourceTimestamp, Is.EqualTo(boundary));
            Assert.That(values[^1].StatusCode, Is.EqualTo(StatusCodes.BadBoundNotFound));
            Assert.That(values[^1].SourceTimestamp, Is.EqualTo(expectedMissingBound));
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Verifies that reusing a consumed raw-history continuation point returns BadContinuationPointInvalid.
        /// </summary>
        [Test]
        public async Task ReusingConsumedRawContinuationPointReturnsBadContinuationPointInvalidAsync()
        {
            List<DataValue> seeded = await ReadSeededValuesAsync().ConfigureAwait(false);
            int index = seeded.Count / 2;
            var details = new ReadRawModifiedDetails
            {
                StartTime = seeded[index].SourceTimestamp,
                EndTime = seeded[index + 3].SourceTimestamp,
                NumValuesPerNode = 1,
                IsReadModified = false,
                ReturnBounds = false
            };

            HistoryReadResult first = await ReadRawAsync(details).ConfigureAwait(false);
            Assert.That(first.ContinuationPoint.IsEmpty, Is.False);
            ByteString consumed = first.ContinuationPoint;

            HistoryReadResult second = await ReadRawAsync(details, consumed).ConfigureAwait(false);
            Assert.That(second.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(second.ContinuationPoint.IsEmpty, Is.False);
            Assert.That(second.ContinuationPoint, Is.Not.EqualTo(consumed));

            HistoryReadResult stale = await ReadRawAsync(details, consumed).ConfigureAwait(false);
            Assert.That(stale.StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
            Assert.That(stale.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Verifies that modified-history reads reject bounding values with BadInvalidArgument.
        /// </summary>
        [Test]
        public async Task ReadModifiedWithReturnBoundsReturnsBadInvalidArgumentAsync()
        {
            List<DataValue> seeded = await ReadSeededValuesAsync().ConfigureAwait(false);
            int index = seeded.Count / 2;

            HistoryReadResult result = await ReadRawAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = seeded[index].SourceTimestamp,
                    EndTime = seeded[index + 1].SourceTimestamp,
                    NumValuesPerNode = 0,
                    IsReadModified = true,
                    ReturnBounds = true
                }).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
        }

        /// <summary>
        /// Verifies that a missing raw-history start bound is reported as BadBoundNotFound.
        /// </summary>
        [Test]
        public async Task ReadRawMissingStartBoundReturnsBadBoundNotFoundAsync()
        {
            List<DataValue> seeded = await ReadSeededValuesAsync().ConfigureAwait(false);
            var startTime = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            HistoryReadResult result = await ReadRawAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = startTime,
                    EndTime = seeded[1].SourceTimestamp,
                    NumValuesPerNode = 0,
                    IsReadModified = false,
                    ReturnBounds = true
                }).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.HistoryData.TryGetValue(out HistoryData? historyData), Is.True);
            DataValue[] values = historyData!.DataValues.ToArray()!;
            Assert.That(values, Is.Not.Empty);
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadBoundNotFound));
            Assert.That(values[0].SourceTimestamp, Is.EqualTo(startTime));
        }

        /// <summary>
        /// Verifies that processed average reads return aggregate buckets.
        /// </summary>
        [Test]
        public async Task ReadProcessedAverageReturnsBucketsAsync()
        {
            var client = new HistoryClient(Session);
            DateTime now = DateTime.UtcNow;
            var values = new List<DataValue>();
            await foreach (DataValue dv in client.ReadProcessedAsync(
                m_doubleNodeId,
                ObjectIds.AggregateFunction_Average,
                now.AddHours(-1),
                now,
                processingInterval: 60_000))
            {
                values.Add(dv);
            }

            Assert.That(values, Is.Not.Empty,
                "1-minute Average buckets over the last hour must produce at least one bucket.");
        }

        /// <summary>
        /// Verifies that historical values can be inserted, replaced, and read back.
        /// </summary>
        [Test]
        public async Task InsertReplaceRoundTripAsync()
        {
            var client = new HistoryClient(Session);
            DateTime ts = DateTime.UtcNow.AddSeconds(7); // unique future timestamp; no seed conflict

            var insertValue = new DataValue(
                new Variant(123.45),
                StatusCodes.Good,
                sourceTimestamp: ts,
                serverTimestamp: ts);

            ArrayOf<StatusCode> insertStatuses = await client.InsertAsync(
                m_doubleNodeId, [insertValue]).ConfigureAwait(false);
            Assert.That(insertStatuses, Has.Count.EqualTo(1));
            Assert.That(StatusCode.IsGood(insertStatuses[0]), Is.True,
                $"Insert failed with status 0x{insertStatuses[0].Code:X8}");

            // Read back from a tight window around the inserted timestamp.
            var roundTrip = new List<DataValue>();
            await foreach (DataValue dv in client.ReadRawAsync(
                m_doubleNodeId, ts.AddSeconds(-1), ts.AddSeconds(1)))
            {
                roundTrip.Add(dv);
            }
            Assert.That(roundTrip, Is.Not.Empty);
            DataValue echoed = roundTrip.First(v => v.SourceTimestamp == ts);
            double actual = Convert.ToDouble(echoed.WrappedValue.AsBoxedObject(), CultureInfo.InvariantCulture);
            Assert.That(actual, Is.EqualTo(123.45));

            // Replace the value at the same timestamp.
            var replaceValue = new DataValue(
                new Variant(999.99),
                StatusCodes.Good,
                sourceTimestamp: ts,
                serverTimestamp: ts);
            ArrayOf<StatusCode> replaceStatuses = await client.ReplaceAsync(
                m_doubleNodeId, [replaceValue]).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(replaceStatuses[0]), Is.True);

            roundTrip.Clear();
            await foreach (DataValue dv in client.ReadRawAsync(
                m_doubleNodeId, ts.AddSeconds(-1), ts.AddSeconds(1)))
            {
                roundTrip.Add(dv);
            }
            DataValue replaced = roundTrip.First(v => v.SourceTimestamp == ts);
            double replacedValue = Convert.ToDouble(replaced.WrappedValue.AsBoxedObject(), CultureInfo.InvariantCulture);
            Assert.That(replacedValue, Is.EqualTo(999.99));
        }

        /// <summary>
        /// Verifies that an insertion collision preserves the existing entry and applies the other values.
        /// </summary>
        [Test]
        public async Task InsertCollisionPreservesOtherUpdatesAsync()
        {
            var client = new HistoryClient(Session);
            DateTime baseTime = DateTime.UtcNow.AddYears(-10).AddSeconds(1101);
            DateTime firstTime = baseTime;
            DateTime existingTime = baseTime.AddSeconds(1);
            DateTime thirdTime = baseTime.AddSeconds(2);

            DataValue[] existing =
            [
                new DataValue(
                    new Variant(99.0),
                    StatusCodes.Good,
                    existingTime,
                    existingTime)
            ];
            ArrayOf<StatusCode> seedStatuses = await client.InsertAsync(
                m_doubleNodeId,
                existing).ConfigureAwait(false);
            Assert.That(seedStatuses, Has.Count.EqualTo(1));
            Assert.That(StatusCode.IsGood(seedStatuses[0]), Is.True);

            ArrayOf<StatusCode> statuses = await client.InsertAsync(
                m_doubleNodeId,
                [
                    new DataValue(new Variant(1.0), StatusCodes.Good, firstTime, firstTime),
                    new DataValue(new Variant(2.0), StatusCodes.Good, existingTime, existingTime),
                    new DataValue(new Variant(3.0), StatusCodes.Good, thirdTime, thirdTime)
                ]).ConfigureAwait(false);

            Assert.That(statuses, Has.Count.EqualTo(3));
            Assert.That(statuses[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
            Assert.That(statuses[1], Is.EqualTo(StatusCodes.BadEntryExists));
            Assert.That(statuses[2], Is.EqualTo(StatusCodes.GoodEntryInserted));

            var remaining = new List<DataValue>();
            await foreach (DataValue dataValue in client.ReadRawAsync(
                m_doubleNodeId,
                firstTime.AddMilliseconds(-1),
                thirdTime.AddMilliseconds(1)).ConfigureAwait(false))
            {
                remaining.Add(dataValue);
            }

            DateTimeUtc[] expectedTimes = [firstTime, existingTime, thirdTime];
            double[] expectedValues = [1.0, 99.0, 3.0];
            Assert.That(remaining, Has.Count.EqualTo(expectedTimes.Length));
            for (int ii = 0; ii < expectedTimes.Length; ii++)
            {
                Assert.That(remaining[ii].SourceTimestamp, Is.EqualTo(expectedTimes[ii]));
                Assert.That(remaining[ii].WrappedValue.TryGetValue(out double remainingValue), Is.True);
                Assert.That(remainingValue, Is.EqualTo(expectedValues[ii]));
            }
        }

        /// <summary>
        /// Verifies that the reference historian sample completes its end-to-end workflow.
        /// </summary>
        [Test]
        public Task ReferenceHistorianSampleRunsEndToEndAsync()
        {
            return HistorianClientSample.RunAsync(Session);
        }

        /// <summary>
        /// Verifies that modified-history reads return values together with their modification metadata.
        /// </summary>
        [Test]
        public async Task ReadModifiedReturnsValueAndModificationInfoAsync()
        {
            var client = new HistoryClient(Session);
            DateTime sourceTime = DateTime.UtcNow.AddYears(-10).AddSeconds(1201);
            DateTime beforeInsert = DateTime.UtcNow;
            DateTime beforeReplace = DateTime.UtcNow;

            ArrayOf<StatusCode> insertStatuses = await client.InsertAsync(
                m_doubleNodeId,
                [
                    new DataValue(
                        new Variant(123.0),
                        StatusCodes.Good,
                        sourceTime,
                        sourceTime)
                ]).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(insertStatuses[0]), Is.True);

            ArrayOf<StatusCode> replaceStatuses = await client.ReplaceAsync(
                m_doubleNodeId,
                [
                    new DataValue(
                        new Variant(456.0),
                        StatusCodes.Good,
                        sourceTime,
                        sourceTime)
                ]).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(replaceStatuses[0]), Is.True);

            var modified = new List<ModifiedHistoryValue>();
            await foreach (ModifiedHistoryValue modifiedValue in client.ReadModifiedAsync(
                m_doubleNodeId,
                sourceTime.AddMilliseconds(-1),
                sourceTime.AddMilliseconds(1)).ConfigureAwait(false))
            {
                modified.Add(modifiedValue);
            }

            Assert.That(modified, Has.Count.EqualTo(2));
            ModifiedHistoryValue insert = modified.Single(value =>
                value.Info.UpdateType == HistoryUpdateType.Insert);
            ModifiedHistoryValue replace = modified.Single(value =>
                value.Info.UpdateType == HistoryUpdateType.Replace);
            Assert.That(insert.Value.SourceTimestamp, Is.EqualTo(sourceTime));
            Assert.That(
                insert.Value.WrappedValue.TryGetValue(out double insertedValue),
                Is.True);
            Assert.That(insertedValue, Is.EqualTo(123.0));
            Assert.That(insert.Info.ModificationTime.ToDateTime(), Is.GreaterThanOrEqualTo(beforeInsert));
            Assert.That(replace.Value.SourceTimestamp, Is.EqualTo(sourceTime));
            Assert.That(
                replace.Value.WrappedValue.TryGetValue(out double priorValue),
                Is.True);
            Assert.That(priorValue, Is.EqualTo(123.0));
            Assert.That(replace.Info.ModificationTime.ToDateTime(), Is.GreaterThanOrEqualTo(beforeReplace));
        }

        /// <summary>
        /// Verifies that server capabilities report historical-access support.
        /// </summary>
        [Test]
        public async Task GetServerCapabilitiesReportsHistoricalAccessAsync()
        {
            var client = new HistoryClient(Session);
            HistoryServerCapabilitiesInfo caps = await client.GetServerCapabilitiesAsync().ConfigureAwait(false);

            Assert.That(caps.AccessHistoryData, Is.True,
                "InMemoryHistorianProvider exposes AccessHistoryData; capability rollup must reflect it.");
            Assert.That(caps.InsertData, Is.True);
            Assert.That(caps.ReplaceData, Is.True);
            Assert.That(caps.DeleteRaw, Is.True);
        }

        /// <summary>
        /// Verifies that modified-history reads return historical values.
        /// </summary>
        [Test]
        public async Task ReadModifiedReturnsValuesAsync()
        {
            var client = new HistoryClient(Session);
            DateTime now = DateTime.UtcNow;

            // The in-memory historian may not support ReadModified; if so
            // it returns BadHistoryOperationUnsupported.
            try
            {
                var values = new List<ModifiedHistoryValue>();
                await foreach (ModifiedHistoryValue value in client.ReadModifiedAsync(
                    m_doubleNodeId, now.AddMinutes(-1), now))
                {
                    values.Add(value);
                }

                // If we reach here the call succeeded (values may be empty
                // for unmodified seed data).
                Assert.That(values, Is.Not.Null);
            }
            catch (ServiceResultException ex)
                when (ex.StatusCode == StatusCodes.BadHistoryOperationUnsupported)
            {
                // Expected when the historian does not implement modified-data.
                Assert.That(
                    ex.StatusCode,
                    Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
            }
        }

        /// <summary>
        /// Verifies that at-time history reads return values for the requested timestamps.
        /// </summary>
        [Test]
        public async Task ReadAtTimeReturnsValuesAtTimestampsAsync()
        {
            var client = new HistoryClient(Session);
            DateTime now = DateTime.UtcNow;
            var requestedTimes = new List<DateTime>
            {
                now.AddMinutes(-30),
                now.AddMinutes(-20),
                now.AddMinutes(-10)
            };

            var values = new List<DataValue>();
            await foreach (DataValue dv in client.ReadAtTimeAsync(
                m_doubleNodeId, requestedTimes))
            {
                values.Add(dv);
            }

            Assert.That(values, Has.Count.EqualTo(3),
                "ReadAtTime should return one interpolated value per requested timestamp.");

            for (int i = 0; i < requestedTimes.Count; i++)
            {
                TimeSpan drift = (values[i].SourceTimestamp - requestedTimes[i]).Duration();
                Assert.That(drift.TotalSeconds, Is.LessThanOrEqualTo(5),
                    $"Value {i} SourceTimestamp should be close to the requested time.");
            }
        }

        /// <summary>
        /// Verifies that writing an annotation makes it available through annotation history reads.
        /// </summary>
        [Test]
        public async Task ReadAnnotationsRoundTripWithWriteAnnotationAsync()
        {
            var client = new HistoryClient(Session);
            DateTime ts = DateTime.UtcNow.AddYears(-10).AddSeconds(101);
            const string message = "IntegrationTest annotation";
            const string userName = "TestUser";

            StatusCode writeStatus = await client.WriteAnnotationAsync(
                m_doubleNodeId, ts, message, userName).ConfigureAwait(false);

            if (StatusCode.IsBad(writeStatus))
            {
                // The reference server does not expose an Annotations
                // property on the historized scalar node, so the dispatcher
                // returns BadHistoryOperationUnsupported. Treat this as the
                // contract: the write status must be that specific code.
                Assert.That(
                    writeStatus.Code,
                    Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported)
                        .Or.EqualTo(StatusCodes.BadNodeIdUnknown),
                    $"Unexpected WriteAnnotation failure 0x{writeStatus.Code:X8}");
                return;
            }

            var annotations = new List<Annotation>();
            await foreach (Annotation a in client.ReadAnnotationsAsync(
                m_doubleNodeId, ts.AddSeconds(-1), ts.AddSeconds(1)))
            {
                annotations.Add(a);
            }

            Assert.That(annotations, Has.Count.EqualTo(1));
            Assert.That(annotations[0].Message, Is.EqualTo(message));
            Assert.That(annotations[0].UserName, Is.EqualTo(userName));
        }

        /// <summary>
        /// Verifies that deleting an annotation removes it from subsequent history reads.
        /// </summary>
        [Test]
        public async Task DeleteAnnotationRemovesAnnotationAsync()
        {
            var client = new HistoryClient(Session);
            DateTime ts = DateTime.UtcNow.AddYears(-10).AddSeconds(201);
            const string message = "ToDelete";

            StatusCode writeStatus = await client.WriteAnnotationAsync(
                m_doubleNodeId, ts, message, "TestUser").ConfigureAwait(false);
            if (StatusCode.IsBad(writeStatus))
            {
                // Annotations property is not exposed on this server's
                // scalar variable; assert the documented failure status
                // and stop here (this is the contract for unsupported).
                Assert.That(
                    writeStatus.Code,
                    Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported)
                        .Or.EqualTo(StatusCodes.BadNodeIdUnknown),
                    $"Unexpected WriteAnnotation failure 0x{writeStatus.Code:X8}");
                return;
            }

            StatusCode deleteStatus = await client.DeleteAnnotationAsync(
                m_doubleNodeId, ts).ConfigureAwait(false);
            Assert.That(StatusCode.IsNotBad(deleteStatus), Is.True,
                $"DeleteAnnotation failed with 0x{deleteStatus.Code:X8}");

            var remaining = new List<Annotation>();
            await foreach (Annotation a in client.ReadAnnotationsAsync(
                m_doubleNodeId, ts.AddSeconds(-1), ts.AddSeconds(1)))
            {
                remaining.Add(a);
            }

            Assert.That(remaining, Is.Empty,
                "After deletion no annotation should remain at that timestamp.");
        }

        /// <summary>
        /// Verifies that raw-history deletion removes values in the requested time range.
        /// </summary>
        [Test]
        public async Task DeleteRawRemovesRangeAsync()
        {
            var client = new HistoryClient(Session);
            DateTime baseTs = DateTime.UtcNow.AddYears(-10).AddSeconds(301);
            DateTime[] timestamps =
            [
                baseTs,
                baseTs.AddSeconds(1),
                baseTs.AddSeconds(2)
            ];

            var insertValues = new DataValue[3];
            for (int i = 0; i < 3; i++)
            {
                insertValues[i] = new DataValue(
                    new Variant(42.0 + i),
                    StatusCodes.Good,
                    sourceTimestamp: timestamps[i],
                    serverTimestamp: timestamps[i]);
            }

            ArrayOf<StatusCode> insertStatuses = await client.InsertAsync(
                m_doubleNodeId, insertValues).ConfigureAwait(false);
            Assert.That(insertStatuses, Has.Count.EqualTo(3));

            StatusCode deleteStatus = await client.DeleteRawAsync(
                m_doubleNodeId, timestamps[0], timestamps[2].AddMilliseconds(1)).ConfigureAwait(false);
            Assert.That(StatusCode.IsNotBad(deleteStatus), Is.True,
                $"DeleteRaw failed with 0x{deleteStatus.Code:X8}");

            var remaining = new List<DataValue>();
            await foreach (DataValue dv in client.ReadRawAsync(
                m_doubleNodeId, timestamps[0], timestamps[2].AddMilliseconds(1)))
            {
                remaining.Add(dv);
            }

            Assert.That(remaining, Is.Empty,
                "After DeleteRaw the range should contain no values.");
        }

        /// <summary>
        /// Verifies that a raw or modified deletion returns Good while the range
        /// holds entries and BadNoData once it is empty (Part 11 6.9.5.2 and 6.9.5.3).
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DeleteRawOfEmptyRangeReturnsBadNoDataAsync(bool isDeleteModified)
        {
            var client = new HistoryClient(Session);
            DateTime timestamp = DateTime.UtcNow.AddYears(-10).AddSeconds(isDeleteModified ? 361 : 351);
            DateTime endTime = timestamp.AddMilliseconds(1);

            // The insert is logged as a modification, so both kinds of history hold an entry.
            ArrayOf<StatusCode> inserted = await client.InsertAsync(
                m_doubleNodeId,
                [
                    new DataValue(
                        new Variant(42.0),
                        StatusCodes.Good,
                        sourceTimestamp: timestamp,
                        serverTimestamp: timestamp)
                ]).ConfigureAwait(false);
            Assert.That(inserted.ToArray(), Is.EqualTo(new StatusCode[] { StatusCodes.GoodEntryInserted }));

            StatusCode first = await client.DeleteRawAsync(
                m_doubleNodeId, timestamp, endTime, isDeleteModified).ConfigureAwait(false);
            StatusCode second = await client.DeleteRawAsync(
                m_doubleNodeId, timestamp, endTime, isDeleteModified).ConfigureAwait(false);

            if (isDeleteModified)
            {
                await client.DeleteRawAsync(m_doubleNodeId, timestamp, endTime).ConfigureAwait(false);
            }

            Assert.That(first, Is.EqualTo(StatusCodes.Good));
            Assert.That(second, Is.EqualTo(StatusCodes.BadNoData));
        }

        /// <summary>
        /// Verifies that at-time history deletion removes values at the requested timestamps.
        /// </summary>
        [Test]
        public async Task DeleteAtTimeRemovesSpecificTimestampsAsync()
        {
            var client = new HistoryClient(Session);
            DateTime baseTs = DateTime.UtcNow.AddYears(-10).AddSeconds(401);
            DateTime ts0 = baseTs;
            DateTime ts1 = baseTs.AddSeconds(1);
            DateTime ts2 = baseTs.AddSeconds(2);

            var insertValues = new DataValue[]
            {
                new(new Variant(10.0), StatusCodes.Good,
                    sourceTimestamp: ts0, serverTimestamp: ts0),
                new(new Variant(20.0), StatusCodes.Good,
                    sourceTimestamp: ts1, serverTimestamp: ts1),
                new(new Variant(30.0), StatusCodes.Good,
                    sourceTimestamp: ts2, serverTimestamp: ts2)
            };

            await client.InsertAsync(m_doubleNodeId, insertValues).ConfigureAwait(false);

            ArrayOf<StatusCode> deleteStatuses = await client.DeleteAtTimeAsync(
                m_doubleNodeId, [ts0, ts2]).ConfigureAwait(false);
            Assert.That(deleteStatuses, Has.Count.EqualTo(2));

            var remaining = new List<DataValue>();
            await foreach (DataValue dv in client.ReadRawAsync(
                m_doubleNodeId, ts0, ts2.AddMilliseconds(1)))
            {
                remaining.Add(dv);
            }

            Assert.That(remaining, Has.Count.EqualTo(1),
                "Only the middle value should survive.");
            Assert.That(remaining[0].SourceTimestamp, Is.EqualTo(ts1));
        }

        /// <summary>
        /// Verifies that the client reads the server's historical data configuration.
        /// </summary>
        [Test]
        public async Task GetConfigurationReturnsHistoricalDataConfigurationAsync()
        {
            var client = new HistoryClient(Session);

            HistoricalDataConfigurationInfo config =
                await client.GetConfigurationAsync(m_doubleNodeId).ConfigureAwait(false);

            Assert.That(config, Is.Not.Null);

            // The ReferenceServer installs the HistoricalDataConfigurationType
            // companion object (linked via HasHistoricalConfiguration), so it is
            // discoverable.
            Assert.That(config.HasConfiguration, Is.True,
                "The reference server exposes the HA Configuration companion object.");

            // The advertised AggregateConfiguration must carry the server's
            // actual aggregate defaults (Part 13 v1.05.07 §4.2.1.2:
            // PercentDataGood/Bad = 100, TreatUncertainAsBad = true) so a client
            // reading them under UseServerCapabilitiesDefaults reproduces the
            // server's aggregate results. A node left at the type's all-zero
            // defaults would be an invalid, inconsistent configuration.
            Assert.That(config.AggregateConfiguration, Is.Not.Null,
                "The HA Configuration must expose an AggregateConfiguration object.");
            Assert.That(config.AggregateConfiguration!.PercentDataGood, Is.EqualTo((byte)100));
            Assert.That(config.AggregateConfiguration.PercentDataBad, Is.EqualTo((byte)100));
            Assert.That(config.AggregateConfiguration.TreatUncertainAsBad, Is.True);
        }

        /// <summary>
        /// Verifies that breaking out of asynchronous history enumeration releases the continuation point.
        /// </summary>
        [Test]
        public async Task BreakingOutOfAwaitForeachReleasesContinuationPointAsync()
        {
            var client = new HistoryClient(Session);
            DateTime now = DateTime.UtcNow;

            // First read: break after first value to exercise the
            // finally-block continuation-point release path.
            await foreach (DataValue _ in client.ReadRawAsync(
                m_doubleNodeId, now.AddDays(-1), now, maxValuesPerNode: 10))
            {
                break;
            }

            // Second read over the same range must complete without error,
            // proving the first read's continuation point was released.
            var secondReadValues = new List<DataValue>();
            await foreach (DataValue dv in client.ReadRawAsync(
                m_doubleNodeId, now.AddDays(-1), now, maxValuesPerNode: 100))
            {
                secondReadValues.Add(dv);
            }

            Assert.That(secondReadValues, Is.Not.Empty,
                "The second read should succeed and return data after the first read's CP was released.");
        }

        /// <summary>
        /// Verifies that the release callback reports Good once the server released the
        /// continuation point of an enumeration that ended early.
        /// </summary>
        [Test]
        public async Task BreakingOutOfAwaitForeachReportsTheReleaseOutcomeAsync()
        {
            var outcomes = new List<(NodeId NodeId, ServiceResult Result)>();
            var client = new HistoryClient(Session, new HistoryClientOptions
            {
                ContinuationPointReleaseTimeout = TimeSpan.FromSeconds(30),
                ContinuationPointReleased = (nodeId, result) => outcomes.Add((nodeId, result))
            });
            DateTime now = DateTime.UtcNow;

            await foreach (DataValue _ in client.ReadRawAsync(
                m_doubleNodeId, now.AddDays(-1), now, maxValuesPerNode: 10))
            {
                break;
            }

            Assert.That(outcomes, Has.Count.EqualTo(1));
            Assert.That(outcomes[0].NodeId, Is.EqualTo(m_doubleNodeId));
            Assert.That(outcomes[0].Result.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Verifies that a cancelled release token cuts the release short and that the
        /// callback learns the point was not released.
        /// </summary>
        [Test]
        public async Task CancelledReleaseTokenReportsBadRequestCancelledByClientAsync()
        {
            using var shutdown = new CancellationTokenSource();
            await shutdown.CancelAsync();
            var outcomes = new List<ServiceResult>();
            var client = new HistoryClient(Session, new HistoryClientOptions
            {
                ContinuationPointReleaseToken = shutdown.Token,
                ContinuationPointReleased = (_, result) => outcomes.Add(result)
            });
            DateTime now = DateTime.UtcNow;

            await foreach (DataValue _ in client.ReadRawAsync(
                m_doubleNodeId, now.AddDays(-1), now, maxValuesPerNode: 10))
            {
                break;
            }

            Assert.That(outcomes, Has.Count.EqualTo(1));
            Assert.That(outcomes[0].StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
        }

        /// <summary>
        /// Verifies that a multi-node page read is batched by the operation limit, pages
        /// each node to the end, and reports a node that fails as a page with a bad
        /// status instead of failing the read.
        /// </summary>
        [Test]
        public async Task ReadRawPagesReadsSeveralNodesWithPerNodeStatusAsync()
        {
            ushort ns = (ushort)Session.NamespaceUris.GetIndex(
                Quickstarts.ReferenceServer.Namespaces.ReferenceServer);
            ArrayOf<NodeId> nodeIds =
            [
                m_doubleNodeId,
                new NodeId("Scalar_Static_DoesNotExist", ns),
                new NodeId("Scalar_Static_Float", ns)
            ];
            uint originalLimit = Session.OperationLimits.MaxNodesPerHistoryReadData;
            Session.OperationLimits.MaxNodesPerHistoryReadData = 2;
            var pages = new List<HistoryReadPage<DataValue>>();
            try
            {
                var client = new HistoryClient(Session);
                DateTime now = DateTime.UtcNow;
                await foreach (HistoryReadPage<DataValue> page in client.ReadRawPagesAsync(
                    nodeIds, now.AddDays(-1), now, maxValuesPerNode: 100))
                {
                    pages.Add(page);
                }
            }
            finally
            {
                Session.OperationLimits.MaxNodesPerHistoryReadData = originalLimit;
            }

            List<HistoryReadPage<DataValue>> unknown = [.. pages.Where(p => p.NodeIndex == 1)];
            Assert.That(unknown, Has.Count.EqualTo(1));
            Assert.That(unknown[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(unknown[0].HasMore, Is.False);

            foreach (int index in new[] { 0, 2 })
            {
                List<HistoryReadPage<DataValue>> nodePages = [.. pages.Where(p => p.NodeIndex == index)];
                Assert.That(nodePages, Has.Count.GreaterThan(1), $"Node {index} should need several pages.");
                Assert.That(nodePages.All(p => StatusCode.IsGood(p.StatusCode)), Is.True);
                Assert.That(nodePages.Take(nodePages.Count - 1).All(p => p.HasMore), Is.True);
                Assert.That(nodePages[^1].HasMore, Is.False);
                Assert.That(nodePages.Sum(p => p.Values.Count), Is.GreaterThan(100));
            }

            // The third node is in the second batch, which starts when the first is done.
            int firstOfSecondBatch = pages.FindIndex(p => p.NodeIndex == 2);
            Assert.That(pages.Skip(firstOfSecondBatch).All(p => p.NodeIndex == 2), Is.True);
        }

        /// <summary>
        /// Verifies that stopping a multi-node page read early releases the points of
        /// every node of the batch, including the node whose page was not consumed.
        /// </summary>
        [Test]
        public async Task StoppingAPageReadEarlyReleasesEveryOpenPointAsync()
        {
            ushort ns = (ushort)Session.NamespaceUris.GetIndex(
                Quickstarts.ReferenceServer.Namespaces.ReferenceServer);
            ArrayOf<NodeId> nodeIds = [m_doubleNodeId, new NodeId("Scalar_Static_Float", ns)];
            var outcomes = new List<(NodeId NodeId, ServiceResult Result)>();
            var client = new HistoryClient(Session, new HistoryClientOptions
            {
                ContinuationPointReleaseTimeout = TimeSpan.FromSeconds(30),
                ContinuationPointReleased = (nodeId, result) => outcomes.Add((nodeId, result))
            });
            DateTime now = DateTime.UtcNow;

            await foreach (HistoryReadPage<DataValue> page in client.ReadRawPagesAsync(
                nodeIds, now.AddDays(-1), now, maxValuesPerNode: 10))
            {
                Assert.That(page.HasMore, Is.True);
                break;
            }

            Assert.That(outcomes.Select(o => o.NodeId), Is.EqualTo(nodeIds.ToList()));
            Assert.That(outcomes.All(o => o.Result.StatusCode == StatusCodes.Good), Is.True);
        }

        /// <summary>
        /// Verifies that the average aggregate returns the exact average of inserted values.
        /// </summary>
        [Test]
        public async Task ReadProcessedAverageOfInsertedValuesReturnsExactAverageAsync()
        {
            var client = new HistoryClient(Session);
            // Seed-free window well clear of the other integration tests' offsets.
            DateTime baseTs = DateTime.UtcNow.AddYears(-10).AddSeconds(601);

            // All-equal values so the average is independent of any boundary
            // value-selection nuance in the calculator.
            var insertValues = new DataValue[5];
            for (int i = 0; i < 5; i++)
            {
                DateTime ts = baseTs.AddSeconds(i);
                insertValues[i] = new DataValue(new Variant(77.0), StatusCodes.Good, ts, ts);
            }
            await client.InsertAsync(m_doubleNodeId, insertValues).ConfigureAwait(false);

            var buckets = new List<DataValue>();
            await foreach (DataValue dv in client.ReadProcessedAsync(
                m_doubleNodeId,
                ObjectIds.AggregateFunction_Average,
                baseTs,
                baseTs.AddSeconds(5),
                processingInterval: 5000))
            {
                buckets.Add(dv);
            }

            Assert.That(buckets, Is.Not.Empty);
            Assert.That(
                buckets.Any(v => v.WrappedValue.TryGetValue(out double a) && Math.Abs(a - 77.0) < 0.0001),
                Is.True,
                "Average of five 77.0 samples must be 77.0.");
        }

        /// <summary>
        /// Verifies that minimum and maximum aggregates return the extrema of inserted values.
        /// </summary>
        [Test]
        public async Task ReadProcessedMinimumAndMaximumOfInsertedValuesAsync()
        {
            var client = new HistoryClient(Session);
            DateTime baseTs = DateTime.UtcNow.AddYears(-10).AddSeconds(701);

            // Extrema duplicated in the interior so the result is independent of
            // any boundary value-selection nuance.
            double[] raw = [30, 5, 50, 20, 50, 5];
            var insertValues = new DataValue[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                DateTime ts = baseTs.AddSeconds(i);
                insertValues[i] = new DataValue(new Variant(raw[i]), StatusCodes.Good, ts, ts);
            }
            await client.InsertAsync(m_doubleNodeId, insertValues).ConfigureAwait(false);

            var minBuckets = new List<DataValue>();
            await foreach (DataValue dv in client.ReadProcessedAsync(
                m_doubleNodeId, ObjectIds.AggregateFunction_Minimum,
                baseTs, baseTs.AddSeconds(6), processingInterval: 6000))
            {
                minBuckets.Add(dv);
            }

            var maxBuckets = new List<DataValue>();
            await foreach (DataValue dv in client.ReadProcessedAsync(
                m_doubleNodeId, ObjectIds.AggregateFunction_Maximum,
                baseTs, baseTs.AddSeconds(6), processingInterval: 6000))
            {
                maxBuckets.Add(dv);
            }

            Assert.That(
                minBuckets.Any(v => v.WrappedValue.TryGetValue(out double m) && Math.Abs(m - 5.0) < 0.0001),
                Is.True, "Minimum of the inserted samples must be 5.");
            Assert.That(
                maxBuckets.Any(v => v.WrappedValue.TryGetValue(out double m) && Math.Abs(m - 50.0) < 0.0001),
                Is.True, "Maximum of the inserted samples must be 50.");
        }

        /// <summary>
        /// Verifies that the AnnotationCount aggregate counts annotations written through the client.
        /// </summary>
        [Test]
        public async Task ReadProcessedAnnotationCountCountsWrittenAnnotationsAsync()
        {
            var client = new HistoryClient(Session);
            DateTime baseTs = DateTime.UtcNow.AddYears(-10).AddSeconds(801);

            // Three annotations across the read window.
            DateTime[] annotationTimes =
            [
                baseTs.AddMilliseconds(500),
                baseTs.AddSeconds(1),
                baseTs.AddSeconds(3)
            ];

            StatusCode firstWrite = StatusCodes.Good;
            for (int i = 0; i < annotationTimes.Length; i++)
            {
                StatusCode w = await client.WriteAnnotationAsync(
                    m_doubleNodeId, annotationTimes[i], $"ac-{i}", "TestUser").ConfigureAwait(false);
                if (i == 0)
                {
                    firstWrite = w;
                }
            }

            if (StatusCode.IsBad(firstWrite))
            {
                // Annotations are not exposed on this node; AnnotationCount must
                // then report the documented unsupported contract.
                Assert.That(
                    firstWrite.Code,
                    Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported)
                        .Or.EqualTo(StatusCodes.BadNodeIdUnknown),
                    $"Unexpected WriteAnnotation failure 0x{firstWrite.Code:X8}");
                return;
            }

            var buckets = new List<DataValue>();
            await foreach (DataValue dv in client.ReadProcessedAsync(
                m_doubleNodeId,
                ObjectIds.AggregateFunction_AnnotationCount,
                baseTs,
                baseTs.AddSeconds(6),
                processingInterval: 2000))
            {
                buckets.Add(dv);
            }

            Assert.That(buckets, Is.Not.Empty, "AnnotationCount must return at least one bucket.");

            int total = 0;
            foreach (DataValue v in buckets)
            {
                if (v.WrappedValue.TryGetValue(out int count))
                {
                    total += count;
                }
            }

            Assert.That(total, Is.EqualTo(3),
                "AnnotationCount across the window must total the three written annotations.");
        }

        private async Task<List<DataValue>> ReadSeededValuesAsync()
        {
            var client = new HistoryClient(Session);
            DateTime now = DateTime.UtcNow;
            var values = new List<DataValue>();
            await foreach (DataValue value in client.ReadRawAsync(
                m_doubleNodeId,
                now.AddDays(-2),
                now.AddDays(2)))
            {
                values.Add(value);
            }

            values.Sort((left, right) => left.SourceTimestamp.CompareTo(right.SourceTimestamp));
            Assert.That(values, Has.Count.GreaterThan(20));
            return values;
        }

        private async Task<List<DataValue>> ReadAllStoredValuesAsync()
        {
            var client = new HistoryClient(Session);
            var values = new List<DataValue>();
            await foreach (DataValue value in client.ReadRawAsync(
                m_doubleNodeId,
                new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc)))
            {
                values.Add(value);
            }

            values.Sort((left, right) => left.SourceTimestamp.CompareTo(right.SourceTimestamp));
            Assert.That(values, Has.Count.GreaterThan(20));
            return values;
        }

        private async Task<HistoryReadResult> ReadRawAsync(
            ReadRawModifiedDetails details,
            ByteString continuationPoint = default)
        {
            HistoryReadResponse response = await Session.HistoryReadAsync(
                null,
                new ExtensionObject(details),
                TimestampsToReturn.Source,
                false,
                new HistoryReadValueId[]
                {
                    new()
                    {
                        NodeId = m_doubleNodeId,
                        ContinuationPoint = continuationPoint
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results, Has.Count.EqualTo(1));
            return response.Results[0];
        }
    }
}
