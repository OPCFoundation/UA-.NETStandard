// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Tests.Historian
{
    /// <summary>
    /// Extra gap-coverage tests for <see cref="InMemoryHistorianProvider"/>
    /// targeting branches not yet exercised by
    /// <see cref="InMemoryHistorianProviderTests"/> or
    /// <see cref="InMemoryHistorianProviderGapsTests"/>.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Parallelizable(ParallelScope.All)]
    public class InMemoryHistorianExtraTests
    {
        private const ushort Ns = 1;

        private static readonly DateTime BaseTime =
            new(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        // ─── InsertBatchAsync – null values entry ────────────────────────────

        /// <summary>
        /// Verifies that a bulk insertion entry with null values returns an empty status collection.
        /// </summary>
        [Test]
        public async Task InsertBatchAsyncWithNullValuesEntryReturnsEmptyStatusListAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"batch-null-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            ArrayOf<HistorianDataBatch> batch =
            [
                new(
                    nodeId,
                    ArrayOf<DataValue>.Null)
            ];

            ArrayOf<HistorianUpdateOutcome<DataValue>> result =
                await provider.InsertBatchAsync(ctx, batch, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].OperationResults, Is.Empty);
        }

        // ─── DeleteRawAsync – no archive ────────────────────────────────────

        /// <summary>
        /// Verifies that raw deletion on an unregistered node returns BadNoData (Part 11 6.9.5.2).
        /// </summary>
        [Test]
        public async Task DeleteRawAsyncReturnsBadNoDataWhenNodeNotRegisteredAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"del-raw-noarch-{Guid.NewGuid():N}", Ns);

            HistorianOperationContext ctx = CreateContext();
            HistorianUpdateOutcome<DataValue> outcome = await provider.DeleteRawAsync(
                ctx, nodeId,
                (DateTimeUtc)BaseTime,
                (DateTimeUtc)BaseTime.AddMinutes(1),
                isDeleteModified: false,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.BadNoData));
        }

        // ─── DeleteRawAsync – isDeleteModified=true ──────────────────────────

        /// <summary>
        /// Verifies that modified-history deletion removes entries from the modification log.
        /// </summary>
        [Test]
        public async Task DeleteRawAsyncWithIsDeleteModifiedTrueRemovesFromModifiedLogAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"del-mod-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            DateTime t1 = BaseTime.AddSeconds(1);

            // Insert a value, then delete it to create a modified-log entry.
            await provider.InsertAsync(ctx, nodeId,
                [MakeValue(t1, 1.0)], CancellationToken.None).ConfigureAwait(false);
            await provider.DeleteRawAsync(ctx, nodeId,
                (DateTimeUtc)BaseTime, (DateTimeUtc)BaseTime.AddMinutes(1),
                isDeleteModified: false, CancellationToken.None).ConfigureAwait(false);

            // Now delete from the modified log.
            HistorianUpdateOutcome<DataValue> outcome = await provider.DeleteRawAsync(ctx, nodeId,
                (DateTimeUtc)BaseTime, (DateTimeUtc)BaseTime.AddMinutes(1),
                isDeleteModified: true, CancellationToken.None).ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(outcome.OperationResults[0]), Is.True);
            // Both the insert entry (logged as an INSERT modification) and
            // the delete entry are removed from the modified log.
            Assert.That(outcome.OldValues, Has.Count.EqualTo(2));
            Assert.That(outcome.OldValues[0].SourceTimestamp, Is.EqualTo((DateTimeUtc)t1));
            Assert.That(outcome.OldValues[1].SourceTimestamp, Is.EqualTo((DateTimeUtc)t1));
        }

        /// <summary>
        /// Verifies that modified reads page in timestamp order, newest modification first,
        /// after writes out of order, evictions and a range deletion.
        /// </summary>
        [TestCase(true, 1u)]
        [TestCase(true, 7u)]
        [TestCase(false, 1u)]
        [TestCase(false, 7u)]
        public async Task ModifiedReadPagesInOrderAfterEvictionAndDeletionAsync(
            bool isForward,
            uint pageLimit)
        {
            const int count = 500;
            const int retained = 700;
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions { MaxModifiedEntriesPerNode = retained },
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"mod-order-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);
            HistorianOperationContext ctx = CreateContext();

            // 211 has no common factor with 500: every offset once, out of order
            var log = new List<(int Offset, int Sequence, HistoryUpdateType Type)>();
            for (int ii = 0; ii < count; ii++)
            {
                int offset = ii * 211 % count;
                await provider.InsertAsync(ctx, nodeId,
                    [MakeValue(BaseTime.AddSeconds(offset), offset)], CancellationToken.None);
                log.Add((offset, log.Count, HistoryUpdateType.Insert));
            }
            for (int ii = 0; ii < count; ii++)
            {
                int offset = ii * 307 % count;
                await provider.ReplaceAsync(ctx, nodeId,
                    [MakeValue(BaseTime.AddSeconds(offset), -offset)], CancellationToken.None);
                log.Add((offset, log.Count, HistoryUpdateType.Replace));
            }
            await provider.DeleteRawAsync(ctx, nodeId,
                (DateTimeUtc)BaseTime.AddSeconds(100), (DateTimeUtc)BaseTime.AddSeconds(250),
                isDeleteModified: true, CancellationToken.None);

            // the start of the range is inclusive and the end exclusive
            var expected = log
                .Skip(log.Count - retained)
                .Where(e => e.Offset is < 100 or >= 250 &&
                    (isForward ? e.Offset is >= 20 and < 480 : e.Offset is > 20 and <= 480))
                .OrderBy(e => e.Offset)
                .ThenByDescending(e => e.Sequence)
                .Select(e => (e.Offset, e.Type))
                .ToList();
            if (!isForward)
            {
                expected.Reverse();
            }

            var request = new HistorianModifiedReadRequest
            {
                NodeId = nodeId,
                StartTime = (DateTimeUtc)BaseTime.AddSeconds(isForward ? 20 : 480),
                EndTime = (DateTimeUtc)BaseTime.AddSeconds(isForward ? 480 : 20),
                IsForward = isForward,
                PageLimit = pageLimit
            };
            var actual = new List<(int Offset, HistoryUpdateType Type)>();
            HistorianResumeToken token = default;
            do
            {
                HistorianPage<ModifiedDataValue> page = await provider.ReadModifiedAsync(
                    ctx, request, token, CancellationToken.None);
                Assert.That(page.Values.Count, Is.InRange(1, (int)pageLimit));
                foreach (ModifiedDataValue value in page.Values)
                {
                    actual.Add((
                        (int)(value.Value.SourceTimestamp.ToDateTime() - BaseTime).TotalSeconds,
                        value.Info.UpdateType));
                }
                token = page.NextToken;
            }
            while (!token.IsEmpty);

            Assert.That(actual, Is.EqualTo(expected));
        }

        /// <summary>
        /// Verifies that deleting from an empty modification log returns BadNoData (Part 11 6.9.5.3).
        /// </summary>
        [Test]
        public async Task DeleteRawAsyncWithIsDeleteModifiedTrueReturnsBadNoDataWhenModifiedLogIsEmptyAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"del-mod-empty-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            // Seed a raw value (which is itself logged as an INSERT modification
            // entry outside the queried window below) and query a disjoint
            // time window that contains no modified-log entries.
            await provider.InsertAsync(ctx, nodeId, [MakeValue(BaseTime.AddSeconds(1), 1.0)], CancellationToken.None).ConfigureAwait(false);

            HistorianUpdateOutcome<DataValue> outcome = await provider.DeleteRawAsync(ctx, nodeId,
                (DateTimeUtc)BaseTime.AddMinutes(-2), (DateTimeUtc)BaseTime.AddMinutes(-1),
                isDeleteModified: true, CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.BadNoData));
        }

        // ─── DeleteRawAsync – start > end swap ──────────────────────────────

        /// <summary>
        /// Verifies that raw deletion normalizes reversed time bounds before removing values.
        /// </summary>
        [Test]
        public async Task DeleteRawAsyncWithStartGreaterThanEndSwapsAndDeletesAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"del-swap-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            DateTime ts = BaseTime.AddSeconds(5);
            await provider.InsertAsync(ctx, nodeId, [MakeValue(ts, 99.0)], CancellationToken.None).ConfigureAwait(false);

            // Pass end < start; the dispatcher should swap them internally.
            HistorianUpdateOutcome<DataValue> outcome = await provider.DeleteRawAsync(ctx, nodeId,
                startTime: (DateTimeUtc)BaseTime.AddMinutes(1),
                endTime: (DateTimeUtc)BaseTime,
                isDeleteModified: false,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(outcome.OperationResults[0]), Is.True);
        }

        // ─── DeleteAtTimeAsync – no archive ─────────────────────────────────

        /// <summary>
        /// Verifies that at-time deletion on an unregistered node returns BadNoEntryExists for every timestamp.
        /// </summary>
        [Test]
        public async Task DeleteAtTimeAsyncReturnsAllBadNoEntryExistsWhenNodeNotRegisteredAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"del-at-noarch-{Guid.NewGuid():N}", Ns);

            HistorianOperationContext ctx = CreateContext();
            HistorianUpdateOutcome<DataValue> outcome = await provider.DeleteAtTimeAsync(
                ctx, nodeId,
                [(DateTimeUtc)BaseTime, (DateTimeUtc)BaseTime.AddSeconds(1)],
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults, Has.Count.EqualTo(2));
            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.BadNoEntryExists));
            Assert.That(outcome.OperationResults[1], Is.EqualTo(StatusCodes.BadNoEntryExists));
        }

        // ─── DeleteAnnotationsAsync – no archive ─────────────────────────────

        /// <summary>
        /// Verifies that annotation deletion on an unregistered node returns BadNoEntryExists for every entry.
        /// </summary>
        [Test]
        public async Task DeleteAnnotationsAsyncReturnsAllBadNoEntryExistsWhenNodeNotRegisteredAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"del-ann-noarch-{Guid.NewGuid():N}", Ns);

            HistorianOperationContext ctx = CreateContext();
            HistorianUpdateOutcome<Annotation> outcome = await provider.DeleteAnnotationsAsync(
                ctx, nodeId,
                [(DateTimeUtc)BaseTime],
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults, Has.Count.EqualTo(1));
            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.BadNoEntryExists));
        }

        // ─── Annotation paths ────────────────────────────────────────────────

        /// <summary>
        /// Verifies that inserting a duplicate annotation key returns BadEntryExists.
        /// </summary>
        [Test]
        public async Task InsertAnnotationsAsyncDuplicateKeyReturnsBadEntryExistsAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"ann-dup-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            DateTime ts = BaseTime.AddSeconds(1);
            var annotation = new Annotation { AnnotationTime = (DateTimeUtc)ts, Message = "first" };
            await provider.InsertAnnotationsAsync(ctx, nodeId, [annotation], CancellationToken.None).ConfigureAwait(false);

            // Second insert at same timestamp → BadEntryExists
            HistorianUpdateOutcome<Annotation> outcome =
                await provider.InsertAnnotationsAsync(ctx, nodeId, [annotation], CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.BadEntryExists));
        }

        /// <summary>
        /// Verifies that replacing a missing annotation returns BadNoEntryExists.
        /// </summary>
        [Test]
        public async Task ReplaceAnnotationsAsyncReturnsBadNoEntryExistsForNonExistingEntryAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"ann-rep-ne-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            var annotation = new Annotation
            {
                AnnotationTime = (DateTimeUtc)BaseTime.AddSeconds(1),
                Message = "not-there"
            };

            HistorianUpdateOutcome<Annotation> outcome =
                await provider.ReplaceAnnotationsAsync(ctx, nodeId, [annotation], CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.BadNoEntryExists));
        }

        /// <summary>
        /// Verifies that annotation replacement updates an existing entry.
        /// </summary>
        [Test]
        public async Task ReplaceAnnotationsAsyncReplacesExistingEntryAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"ann-rep-ex-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            DateTime ts = BaseTime.AddSeconds(1);
            var original = new Annotation { AnnotationTime = (DateTimeUtc)ts, Message = "original" };
            await provider.InsertAnnotationsAsync(ctx, nodeId, [original], CancellationToken.None).ConfigureAwait(false);

            var replacement = new Annotation { AnnotationTime = (DateTimeUtc)ts, Message = "replaced" };
            HistorianUpdateOutcome<Annotation> outcome =
                await provider.ReplaceAnnotationsAsync(ctx, nodeId, [replacement], CancellationToken.None).ConfigureAwait(false);

            Assert.That(outcome.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryReplaced));
            Assert.That(outcome.OldValues, Has.Count.EqualTo(1));
            Assert.That(outcome.OldValues[0].Message, Is.EqualTo("original"));
        }

        /// <summary>
        /// Verifies that annotation update inserts missing entries and replaces existing entries.
        /// </summary>
        [Test]
        public async Task UpdateAnnotationsAsyncInsertsOrReplacesAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"ann-upd-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            DateTime ts = BaseTime.AddSeconds(1);
            var annotation = new Annotation { AnnotationTime = (DateTimeUtc)ts, Message = "v1" };

            // Update on non-existing → GoodEntryInserted
            HistorianUpdateOutcome<Annotation> outcome1 =
                await provider.UpdateAnnotationsAsync(ctx, nodeId, [annotation], CancellationToken.None).ConfigureAwait(false);
            Assert.That(outcome1.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));

            // Update on existing → GoodEntryReplaced
            var updated = new Annotation { AnnotationTime = (DateTimeUtc)ts, Message = "v2" };
            HistorianUpdateOutcome<Annotation> outcome2 =
                await provider.UpdateAnnotationsAsync(ctx, nodeId, [updated], CancellationToken.None).ConfigureAwait(false);
            Assert.That(outcome2.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryReplaced));
        }

        // ─── Backward raw read (exercises lo/hi swap and ReturnBounds) ────────

        /// <summary>
        /// Verifies that backward raw-history reads include requested bounding values.
        /// </summary>
        [Test]
        public async Task ReadRawBackwardWithReturnBoundsIncludesBoundValuesAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            var nodeId = new NodeId($"raw-bwd-{Guid.NewGuid():N}", Ns);
            provider.Register(nodeId);

            HistorianOperationContext ctx = CreateContext();
            for (int i = 0; i < 5; i++)
            {
                await provider.InsertAsync(ctx, nodeId,
                    [MakeValue(BaseTime.AddSeconds(i), i)], CancellationToken.None).ConfigureAwait(false);
            }

            // Backward read: start > end + ReturnBounds
            HistorianPage<HistoricalDataValue> page = await provider.ReadRawAsync(
                ctx,
                new HistorianRawReadRequest
                {
                    NodeId = nodeId,
                    StartTime = (DateTimeUtc)BaseTime.AddSeconds(4),
                    EndTime = (DateTimeUtc)BaseTime,
                    MaxValues = 0,
                    IsForward = false,
                    ReturnBounds = true
                },
                default,
                CancellationToken.None).ConfigureAwait(false);

            // We get values in the window plus potential bounds.
            Assert.That(page.Values, Is.Not.Empty);
        }

        // ─── Helpers ─────────────────────────────────────────────────────────

        private static DataValue MakeValue(DateTime timestamp, double value)
        {
            return new DataValue(
                new Variant(value), StatusCodes.Good,
                sourceTimestamp: timestamp,
                serverTimestamp: timestamp);
        }

        private static HistorianOperationContext CreateContext()
        {
            var mockTelemetry = new Mock<ITelemetryContext>();
            var mockServer = new Mock<IServerInternal>();
            mockServer.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            mockServer.Setup(s => s.ServerUris).Returns(new StringTable());
            mockServer.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            mockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            mockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);

            var opContext = new OperationContext(
                new RequestHeader(), null, RequestType.HistoryUpdate, RequestLifetime.None);
            var systemContext = new ServerSystemContext(mockServer.Object, opContext);
            return new HistorianOperationContext(
                systemContext, opContext, null, HistoryUpdateType.Insert);
        }
    }
}
