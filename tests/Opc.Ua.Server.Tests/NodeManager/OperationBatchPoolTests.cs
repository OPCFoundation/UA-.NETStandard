// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies the pool of the per-request <see cref="OperationBatch{TRequest, TResult}"/>.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed class OperationBatchPoolTests
    {
        /// <summary>
        /// Read-ahead across owners must account for both retained and pending results.
        /// </summary>
        [Test]
        public void ReadAheadSharesRemainingCapacityAcrossOperations()
        {
            var context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            var batch = OperationBatch<ReadValueId, DataValue>.Rent(
                new ReadValueId[3], null, null, new DataValue[3], new ServiceResult[3], null);
            try
            {
                var first = new ReadOperation(batch, 0);
                var second = new ReadOperation(batch, 1);
                var third = new ReadOperation(batch, 2);
                first.SetOptionalResult(new DataValue(ByteString.From(new byte[59])), null, context, 100);
                Assert.That(second.TryReserveReadAhead(40, 100), Is.True);
                Assert.That(third.TryReserveReadAhead(1, 100), Is.False);
                second.ReleaseReadAhead(40);
                Assert.That(third.TryReserveReadAhead(41, 100), Is.False);
                Assert.That(third.TryReserveReadAhead(40, 100), Is.True);
                third.ReleaseReadAhead(40);
            }
            finally
            {
                batch.Return();
            }
        }

        /// <summary>
        /// Completed optional samples stay bounded before dispatch finishes, including
        /// when owners finish out of request order and a later value displaces a larger one.
        /// </summary>
        [Test]
        public void ReadResponseBudgetReleasesExcessPayloadsDuringDispatch()
        {
            var context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            var values = new DataValue[4];
            var batch = OperationBatch<ReadValueId, DataValue>.Rent(
                new ReadValueId[4], null, null, values, new ServiceResult[4], null);
            try
            {
                var large = new DataValue(Variant.From(ByteString.From(new byte[90])));
                var small = new DataValue(Variant.From(ByteString.From(new byte[40])));
                new ReadOperation(batch, 0).SetOptionalResult(large, null, context, 100);
                new ReadOperation(batch, 3).SetOptionalResult(small, null, context, 100);
                Assert.That(values[0].WrappedValue.IsNull, Is.True);
                Assert.That(values[3], Is.EqualTo(small));
                new ReadOperation(batch, 2).SetOptionalResult(small, null, context, 100);
                new ReadOperation(batch, 1).SetOptionalResult(small, null, context, 100);
                Assert.That(values[1], Is.EqualTo(small));
                Assert.That(values[2], Is.EqualTo(small));
                Assert.That(values[3].WrappedValue.IsNull, Is.True);
                Assert.That(values[3].StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
            finally
            {
                batch.Return();
            }
        }

        /// <summary>
        /// A rented batch carries what it was rented with, and a returned batch releases
        /// everything it referenced.
        /// </summary>
        [Test]
        public void RentBindsAndReturnReleasesTheRequest()
        {
            // a request type of its own, so no other test shares the pool.
            ArrayOf<PoolProbe> requests = new[] { new PoolProbe(), new PoolProbe() };
            var handles = new NodeHandle?[2];
            var nodes = new NodeState?[2];
            int[] results = [1, 2];
            var errors = new ServiceResult[2];
            NumericRange[] indexRanges = [default, default];

            var batch = OperationBatch<PoolProbe, int>.Rent(requests, handles, nodes, results, errors, indexRanges);
            Assert.Multiple(() =>
            {
                Assert.That(batch.Requests.Count, Is.EqualTo(2));
                Assert.That(batch.Handles, Is.SameAs(handles));
                Assert.That(batch.Nodes, Is.SameAs(nodes));
                Assert.That(batch.Results, Is.SameAs(results));
                Assert.That(batch.Errors, Is.SameAs(errors));
                Assert.That(batch.IndexRanges, Is.SameAs(indexRanges));
            });

            batch.Return();
            Assert.Multiple(() =>
            {
                Assert.That(batch.Requests.Count, Is.Zero);
                Assert.That(batch.Handles, Is.Null);
                Assert.That(batch.Nodes, Is.Null);
                Assert.That(batch.Results, Is.Null);
                Assert.That(batch.Errors, Is.Empty);
                Assert.That(batch.IndexRanges, Is.Null);
            });

            // the next request rents the returned batch, bound to its own storage.
            var next = OperationBatch<PoolProbe, int>.Rent(requests, null, null, null, errors, null);
            Assert.Multiple(() =>
            {
                Assert.That(next, Is.SameAs(batch));
                Assert.That(next.Handles, Is.Null);
                Assert.That(next.IndexRanges, Is.Null);
                Assert.That(next.Requests.Count, Is.EqualTo(2));
            });
            next.Return();
        }

        /// <summary>
        /// Batches rented at the same time are distinct.
        /// </summary>
        [Test]
        public void ConcurrentRentsGetDistinctBatches()
        {
            var errors = new ServiceResult[1];
            var first = OperationBatch<PoolProbe2, int>.Rent(default, null, null, null, errors, null);
            var second = OperationBatch<PoolProbe2, int>.Rent(default, null, null, null, errors, null);

            Assert.That(second, Is.Not.SameAs(first));
            first.Return();
            second.Return();
        }

        /// <summary>
        /// When every slot is taken, a returned batch is dropped instead of kept, so the
        /// pool never holds more batches than it has slots.
        /// </summary>
        [Test]
        public void ReturnDropsTheBatchWhenThePoolIsFull()
        {
            // more than the largest pool (64 slots) can hold.
            const int count = 80;
            var errors = new ServiceResult[1];
            var rented = new OperationBatch<PoolProbe3, int>[count];
            for (int ii = 0; ii < count; ii++)
            {
                rented[ii] = OperationBatch<PoolProbe3, int>.Rent(default, null, null, null, errors, null);
            }
            foreach (OperationBatch<PoolProbe3, int> batch in rented)
            {
                batch.Return();
            }

            var returned = new System.Collections.Generic.HashSet<OperationBatch<PoolProbe3, int>>(rented);
            var again = new OperationBatch<PoolProbe3, int>[count];
            int reused = 0;
            for (int ii = 0; ii < count; ii++)
            {
                again[ii] = OperationBatch<PoolProbe3, int>.Rent(default, null, null, null, errors, null);
                if (returned.Contains(again[ii]))
                {
                    reused++;
                }
            }
            foreach (OperationBatch<PoolProbe3, int> batch in again)
            {
                batch.Return();
            }

            Assert.That(reused, Is.GreaterThan(0).And.LessThan(count));
        }

        private sealed class PoolProbe;

        private sealed class PoolProbe2;

        private sealed class PoolProbe3;
    }
}
