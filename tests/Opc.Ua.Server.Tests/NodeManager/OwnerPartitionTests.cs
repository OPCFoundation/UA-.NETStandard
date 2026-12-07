// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies the owner partition used by the route-once dispatch: grouping beyond the
    /// initial owner capacity, request order within each owner, and fault isolation when
    /// several owners run concurrently.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed class OwnerPartitionTests
    {
        [Test]
        public async Task ManyOwnersReceiveTheirOperationsInRequestOrderAsync()
        {
            // more owners than the initial pooled capacity (4) forces the owner arrays to grow.
            const int ownerCount = 9;
            const int operationCount = 50;
            IAsyncNodeManager[] owners = Enumerable.Range(0, ownerCount)
                .Select(_ => new Mock<IAsyncNodeManager>().Object)
                .ToArray();

            OwnerPartition partition = OwnerPartition.Create(operationCount);
            try
            {
                for (int ii = 0; ii < operationCount; ii++)
                {
                    // leave every 7th operation unrouted.
                    if (ii % 7 != 3)
                    {
                        partition.Assign(ii, owners[(ii * 5) % ownerCount]);
                    }
                }
                partition.BeginPlacement();
                int[] placed = new int[partition.RoutedCount];
                for (int ii = 0; ii < operationCount; ii++)
                {
                    if (partition.IsRouted(ii))
                    {
                        placed[partition.Place(ii)] = ii;
                    }
                }

                Assert.That(partition.OwnerCount, Is.EqualTo(ownerCount));
                var received = new ConcurrentDictionary<IAsyncNodeManager, int[]>();
                await partition.InvokeAsync(placed, received, (owner, slice, state) =>
                {
                    Assert.That(state.TryAdd(owner, slice.ToArray()), Is.True, "Each owner is invoked once.");
                    return default;
                }).ConfigureAwait(false);

                Assert.That(received, Has.Count.EqualTo(ownerCount));
                foreach (KeyValuePair<IAsyncNodeManager, int[]> entry in received)
                {
                    int ownerIndex = Array.IndexOf(owners, entry.Key);
                    int[] expected = Enumerable.Range(0, operationCount)
                        .Where(ii => ii % 7 != 3 && (ii * 5) % ownerCount == ownerIndex)
                        .ToArray();
                    Assert.That(entry.Value, Is.EqualTo(expected));
                }
            }
            finally
            {
                partition.Return();
            }
        }

        [Test]
        public async Task SynchronousThrowOfOneOwnerDoesNotSkipTheOthersAsync()
        {
            IAsyncNodeManager failing = new Mock<IAsyncNodeManager>().Object;
            IAsyncNodeManager healthy = new Mock<IAsyncNodeManager>().Object;
            OwnerPartition partition = OwnerPartition.Create(2);
            try
            {
                partition.Assign(0, failing);
                partition.Assign(1, healthy);
                partition.BeginPlacement();
                int[] placed = new int[2];
                placed[partition.Place(0)] = 0;
                placed[partition.Place(1)] = 1;

                bool healthyInvoked = false;
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await partition.InvokeAsync(placed, failing, (owner, slice, state) =>
                    {
                        if (ReferenceEquals(owner, state))
                        {
                            throw new InvalidOperationException("synchronous failure");
                        }
                        healthyInvoked = true;
                        return default;
                    }).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(healthyInvoked, Is.True);
            }
            finally
            {
                partition.Return();
            }
        }

        [Test]
        public void NoRoutedOperationsInvokesNothing()
        {
            OwnerPartition partition = OwnerPartition.Create(3);
            try
            {
                partition.BeginPlacement();
                ValueTask invocation = partition.InvokeAsync(
                    Array.Empty<int>(), 0, (_, _, _) => throw new AssertionException("No owner expected."));
                Assert.That(invocation.IsCompletedSuccessfully, Is.True);
                Assert.That(partition.OwnerCount, Is.Zero);
            }
            finally
            {
                partition.Return();
            }
        }
    }
}
