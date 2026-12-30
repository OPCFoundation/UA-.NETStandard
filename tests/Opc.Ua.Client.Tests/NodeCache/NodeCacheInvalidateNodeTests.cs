// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// Unit tests for <see cref="NodeCache.InvalidateNode"/>.
    /// Verifies the no-op contract for null ids and that invalidation
    /// removes entries from every internal cache (nodes, references,
    /// values) — observed via subsequent fetch counts on the mocked
    /// <see cref="INodeCacheContext"/>.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Parallelizable]
    public sealed class NodeCacheInvalidateNodeTests
    {
        private static Mock<INodeCacheContext> CreateContextMock()
        {
            var context = new Mock<INodeCacheContext>();
            context.Setup(c => c.NamespaceUris).Returns(new NamespaceTable());
            context.Setup(c => c.FetchReferencesAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ArrayOf<ReferenceDescription>());
            return context;
        }

        [Test]
        public void InvalidateNodeWithNullNodeIdIsNoOp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Mock<INodeCacheContext> context = CreateContextMock();
            using var cache = new NodeCache(context.Object, telemetry);

            Assert.That(() => cache.InvalidateNode(NodeId.Null),
                Throws.Nothing);
        }

        /// <summary>
        /// A stream of model changes must not keep every deleted node's identifier alive.
        /// </summary>
        [Test]
        public void InvalidatingUncachedNodesReleasesOldIdentifiers()
        {
            using var cache = new NodeCache(CreateContextMock().Object, NUnitTelemetryContext.Create(), capacity: 6);
            WeakReference<string> identifier = InvalidateFirstNode(cache);
            for (uint i = 1; i <= 1000; i++)
            {
                cache.InvalidateNode(new NodeId(i, 2));
            }

            GC.Collect();
            Assert.That(identifier.TryGetTarget(out _), Is.False);
            GC.KeepAlive(cache);

            [MethodImpl(MethodImplOptions.NoInlining)]
            static WeakReference<string> InvalidateFirstNode(NodeCache cache)
            {
                string value = new('x', 64);
                cache.InvalidateNode(new NodeId(value, 2));
                return new WeakReference<string>(value);
            }
        }

        [Test]
        public async Task InvalidateNodeRemovesEntryFromAllInternalDictionaries()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var id = new NodeId("inv-test", 0);

            Mock<INodeCacheContext> context = CreateContextMock();
            context.Setup(c => c.FetchNodeAsync(
                    It.IsAny<RequestHeader>(),
                    It.Is<NodeId>(i => i == id),
                    NodeClass.Unspecified,
                    false,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Node { NodeId = id });
            context.Setup(c => c.FetchValueAsync(
                    It.IsAny<RequestHeader>(),
                    It.Is<NodeId>(i => i == id),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DataValue(new Variant(123)));

            using var cache = new NodeCache(context.Object, telemetry);

            // Populate node + value + references caches.
            _ = await cache.GetNodeAsync(id, default).ConfigureAwait(false);
            _ = await cache.GetValueAsync(id, default).ConfigureAwait(false);

            // Second read of value should hit cache, not fetch.
            _ = await cache.GetValueAsync(id, default).ConfigureAwait(false);

            context.Verify(c => c.FetchNodeAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(i => i == id),
                NodeClass.Unspecified, false,
                It.IsAny<CancellationToken>()), Times.Once());
            context.Verify(c => c.FetchValueAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(i => i == id),
                It.IsAny<CancellationToken>()), Times.Once());

            // Invalidate — should clear node, value and references caches.
            cache.InvalidateNode(id);

            // Subsequent calls force fresh fetches.
            _ = await cache.GetNodeAsync(id, default).ConfigureAwait(false);
            _ = await cache.GetValueAsync(id, default).ConfigureAwait(false);

            context.Verify(c => c.FetchNodeAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(i => i == id),
                NodeClass.Unspecified, false,
                It.IsAny<CancellationToken>()), Times.Exactly(2));
            context.Verify(c => c.FetchValueAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(i => i == id),
                It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Test]
        public async Task InvalidateNodeLeavesOtherNodesIntact()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var id1 = new NodeId("keep", 0);
            var id2 = new NodeId("drop", 0);

            Mock<INodeCacheContext> context = CreateContextMock();
            context.Setup(c => c.FetchNodeAsync(
                    It.IsAny<RequestHeader>(),
                    It.Is<NodeId>(i => i == id1),
                    NodeClass.Unspecified, false,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Node { NodeId = id1 });
            context.Setup(c => c.FetchNodeAsync(
                    It.IsAny<RequestHeader>(),
                    It.Is<NodeId>(i => i == id2),
                    NodeClass.Unspecified, false,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Node { NodeId = id2 });

            using var cache = new NodeCache(context.Object, telemetry);

            _ = await cache.GetNodeAsync(id1, default).ConfigureAwait(false);
            _ = await cache.GetNodeAsync(id2, default).ConfigureAwait(false);

            cache.InvalidateNode(id2);

            // Re-fetching id1 should hit the cache — fetch count remains 1.
            _ = await cache.GetNodeAsync(id1, default).ConfigureAwait(false);
            // Re-fetching id2 should miss the cache — fetch count goes to 2.
            _ = await cache.GetNodeAsync(id2, default).ConfigureAwait(false);

            context.Verify(c => c.FetchNodeAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(i => i == id1),
                NodeClass.Unspecified, false,
                It.IsAny<CancellationToken>()), Times.Once());
            context.Verify(c => c.FetchNodeAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(i => i == id2),
                NodeClass.Unspecified, false,
                It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        /// <summary>
        /// A changing node must not keep a scoped Read or Browse inside the cache indefinitely.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task DiscoveryBoundsInvalidatedLookupsAsync(bool read, bool batch)
        {
            var id = new NodeId("changing", 2);
            Mock<INodeCacheContext> context = CreateContextMock();
            using var cache = new NodeCache(context.Object, NUnitTelemetryContext.Create());
            int attempts = 0;
            if (read && batch)
            {
                context.Setup(c => c.FetchNodesAsync(
                        null, It.IsAny<ArrayOf<NodeId>>(), false, It.IsAny<CancellationToken>()))
                    .Callback(Invalidate)
                    .ReturnsAsync(new ResultSet<Node>([new Node { NodeId = id }], [ServiceResult.Good]));
            }
            else if (read)
            {
                context.Setup(c => c.FetchNodeAsync(
                        null, id, NodeClass.Unspecified, false, It.IsAny<CancellationToken>()))
                    .Callback(Invalidate)
                    .ReturnsAsync(new Node { NodeId = id });
            }
            else
            {
                context.Setup(c => c.FetchReferencesAsync(null, id, It.IsAny<CancellationToken>()))
                    .Callback(Invalidate)
                    .ReturnsAsync([]);
            }

            using (cache.BeginDiscovery())
            {
                await Assert.ThatAsync(LookupAsync, Throws.InstanceOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState))
                    .ConfigureAwait(false);
                Assert.That(attempts, Is.EqualTo(3));
            }

            // The same cache outside a load still retries until the node stabilizes.
            attempts = 0;
            await LookupAsync().ConfigureAwait(false);
            Assert.That(attempts, Is.EqualTo(5));

            void Invalidate()
            {
                if (++attempts <= 4)
                {
                    cache.InvalidateNode(id);
                }
            }

            async Task LookupAsync()
            {
                if (read && batch)
                {
                    _ = await cache.GetNodesAsync([id], default).ConfigureAwait(false);
                }
                else if (read)
                {
                    _ = await cache.GetNodeAsync(id, default).ConfigureAwait(false);
                }
                else if (batch)
                {
                    _ = await cache.GetReferencesAsync(
                        [id], [ReferenceTypeIds.HasEncoding], false, false, default).ConfigureAwait(false);
                }
                else
                {
                    _ = await cache.GetReferencesAsync(
                        id, ReferenceTypeIds.HasEncoding, false, false, default).ConfigureAwait(false);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ActiveDiscoveryDoesNotReturnInvalidatedEntriesFromAnotherFlowAsync(bool clear)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var id = new NodeId("active-discovery", 0);
            int fetchCount = 0;
            Mock<INodeCacheContext> context = CreateContextMock();
            context.Setup(c => c.FetchNodeAsync(
                    It.IsAny<RequestHeader>(),
                    It.Is<NodeId>(nodeId => nodeId == id),
                    NodeClass.Unspecified,
                    false,
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Node>(new Node
                {
                    NodeId = id,
                    BrowseName = new QualifiedName(
                        Interlocked.Increment(ref fetchCount) == 1 ? "Stale" : "Fresh")
                }));
            using var cache = new NodeCache(context.Object, telemetry);
            var discovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var continueLookup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task<(INode First, INode Refreshed)> lookup = Task.Run(async () =>
            {
                using IDisposable scope = cache.BeginDiscovery();
                INode first = await cache.GetNodeAsync(id, default).ConfigureAwait(false);
                discovered.SetResult(true);
                await continueLookup.Task.ConfigureAwait(false);
                INode refreshed = await cache.GetNodeAsync(id, default).ConfigureAwait(false);
                return (first, refreshed);
            });

            await discovered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (clear)
            {
                cache.Clear();
            }
            else
            {
                cache.InvalidateNode(id);
            }
            continueLookup.SetResult(true);
            (INode firstResult, INode refreshedResult) = await lookup.ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(firstResult.BrowseName.Name, Is.EqualTo("Stale"));
                Assert.That(refreshedResult.BrowseName.Name, Is.EqualTo("Fresh"));
            });
            context.Verify(c => c.FetchNodeAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(nodeId => nodeId == id),
                NodeClass.Unspecified,
                false,
                It.IsAny<CancellationToken>()), Times.Exactly(2));
            context.Verify(c => c.FetchReferencesAsync(
                It.IsAny<RequestHeader>(),
                It.Is<NodeId>(nodeId => nodeId == id),
                It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
    }
}
