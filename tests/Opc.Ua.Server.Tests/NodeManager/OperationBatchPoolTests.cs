// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using NUnit.Framework;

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

        private sealed class PoolProbe;

        private sealed class PoolProbe2;
    }
}
