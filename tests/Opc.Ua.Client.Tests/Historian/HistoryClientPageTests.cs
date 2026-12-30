// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.Historian;
using Opc.Ua.Client.Tests.SessionContexts;

namespace Opc.Ua.Client.Tests.Historian
{
    /// <summary>
    /// Verifies the page-level, multi-node history reads of <see cref="HistoryClient"/>.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public sealed class HistoryClientPageTests
    {
        /// <summary>
        /// The nodes are read in batches of the operation limit, each follow-up request
        /// carries only the nodes that have more data, and a request is only sent when
        /// the caller asks for the next page.
        /// </summary>
        [Test]
        public async Task ReadRawPagesBatchesNodesAndPagesLazily()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.ManagedSession.OperationLimits.MaxNodesPerHistoryReadData = 2;
            // Even nodes have two pages, odd nodes one.
            fixture.Handler = (request, _) => new ValueTask<IServiceResponse>(Respond(
                (HistoryReadRequest)request,
                (node, point) => point.IsEmpty && Index(node) % 2 == 0
                    ? Data(Index(node), Point(node))
                    : Data(Index(node) + 100)));
            var client = new HistoryClient(fixture.ManagedSession);

            var pages = new List<HistoryReadPage<DataValue>>();
            await using (IAsyncEnumerator<HistoryReadPage<DataValue>> cursor =
                ReadRaw(client, s_nodes).GetAsyncEnumerator())
            {
                Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
                Assert.That(fixture.Requests, Has.Count.EqualTo(1));
                pages.Add(cursor.Current);
                while (await cursor.MoveNextAsync().ConfigureAwait(false))
                {
                    pages.Add(cursor.Current);
                }
            }

            List<HistoryReadRequest> requests = [.. fixture.Requests.Cast<HistoryReadRequest>()];
            Assert.That(requests.Select(Describe), Is.EqualTo(s_batchedRequests));
            Assert.That(requests.All(r => !r.ReleaseContinuationPoints), Is.True);
            Assert.That(pages.Select(p => (p.NodeIndex, Value(p), p.HasMore)), Is.EqualTo(new[]
            {
                (0, 0, true), (1, 101, false), (0, 100, false),
                (2, 2, true), (3, 103, false), (2, 102, false),
                (4, 4, true), (4, 104, false)
            }));
            Assert.That(pages.All(p => p.NodeId == s_nodes[p.NodeIndex]), Is.True);
        }

        /// <summary>
        /// A bad status of a node is returned as a page, ends only that node, and the
        /// other nodes are read to the end.
        /// </summary>
        [Test]
        public async Task BadNodeStatusIsYieldedAsAPageAndOtherNodesContinue()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) => new ValueTask<IServiceResponse>(Respond(
                (HistoryReadRequest)request,
                (node, point) => Index(node) == 1
                    ? new HistoryReadResult { StatusCode = StatusCodes.BadUserAccessDenied }
                    : point.IsEmpty ? Data(Index(node), Point(node)) : Data(Index(node) + 100)));
            var client = new HistoryClient(fixture.ManagedSession);

            List<HistoryReadPage<DataValue>> pages = await ReadAllAsync(
                ReadRaw(client, s_nodes.Slice(0, 3))).ConfigureAwait(false);

            Assert.That(pages.Select(p => (p.NodeIndex, (uint)p.StatusCode.Code, p.Values.Count, p.HasMore)),
                Is.EqualTo(new[]
                {
                    (0, StatusCodes.Good.Code, 1, true),
                    (1, StatusCodes.BadUserAccessDenied.Code, 0, false),
                    (2, StatusCodes.Good.Code, 1, true),
                    (0, StatusCodes.Good.Code, 1, false),
                    (2, StatusCodes.Good.Code, 1, false)
                }));
            Assert.That(((HistoryReadRequest)fixture.Requests[1]).NodesToRead.Count, Is.EqualTo(2));
        }

        /// <summary>
        /// A bad service result fails the enumeration and releases the points the server
        /// still holds.
        /// </summary>
        [Test]
        public async Task BadServiceResultThrowsAndReleasesOpenPoints()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) =>
            {
                var history = (HistoryReadRequest)request;
                if (history.ReleaseContinuationPoints)
                {
                    return new ValueTask<IServiceResponse>(Respond(history, (_, _) => new HistoryReadResult()));
                }
                if (!history.NodesToRead[0].ContinuationPoint.IsEmpty)
                {
                    return new ValueTask<IServiceResponse>(new HistoryReadResponse
                    {
                        ResponseHeader = new ResponseHeader { ServiceResult = StatusCodes.BadTooManyOperations }
                    });
                }
                return new ValueTask<IServiceResponse>(Respond(history, (node, _) => Data(Index(node), Point(node))));
            };
            var client = new HistoryClient(fixture.ManagedSession);

            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                () => ReadAllAsync(ReadRaw(client, s_nodes.Slice(0, 2)))))!;

            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            var release = (HistoryReadRequest)fixture.Requests[^1];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead.ToList().Select(n => n.ContinuationPoint),
                Is.EqualTo(new[] { Point(s_nodes[0]), Point(s_nodes[1]) }));
        }

        /// <summary>
        /// A response with fewer results than nodes fails the read, and the points the
        /// server did return are still released.
        /// </summary>
        [Test]
        public async Task ResultCountMismatchThrowsAndReleasesReturnedPoints()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) =>
            {
                var history = (HistoryReadRequest)request;
                if (history.ReleaseContinuationPoints)
                {
                    return new ValueTask<IServiceResponse>(Respond(history, (_, _) => new HistoryReadResult()));
                }
                return new ValueTask<IServiceResponse>(new HistoryReadResponse
                {
                    Results = [Data(0, Point(s_nodes[0]))]
                });
            };
            var client = new HistoryClient(fixture.ManagedSession);

            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                () => ReadAllAsync(ReadRaw(client, s_nodes.Slice(0, 2)))))!;

            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(fixture.Requests, Has.Count.EqualTo(2));
            var release = (HistoryReadRequest)fixture.Requests[1];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead.ToList().Select(n => (n.NodeId, n.ContinuationPoint)),
                Is.EqualTo(new[] { (s_nodes[0], Point(s_nodes[0])) }));
        }

        /// <summary>
        /// Stopping in the middle of a round releases every point of the batch in one
        /// request, also those of pages the caller has not seen, and reports each one.
        /// </summary>
        [Test]
        public async Task EarlyExitReleasesAllOpenPointsOfTheBatchInOneRequest()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) =>
            {
                var history = (HistoryReadRequest)request;
                return new ValueTask<IServiceResponse>(Respond(history, (node, _) => history.ReleaseContinuationPoints
                    ? new HistoryReadResult()
                    : Data(Index(node), Point(node))));
            };
            var outcomes = new List<(NodeId NodeId, ServiceResult Result)>();
            var client = new HistoryClient(fixture.ManagedSession, new HistoryClientOptions
            {
                ContinuationPointReleased = (nodeId, result) => outcomes.Add((nodeId, result))
            });

            await foreach (HistoryReadPage<DataValue> page in ReadRaw(client, s_nodes.Slice(0, 3)).ConfigureAwait(false))
            {
                Assert.That(page.HasMore, Is.True);
                break;
            }

            Assert.That(fixture.Requests, Has.Count.EqualTo(2));
            var release = (HistoryReadRequest)fixture.Requests[1];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead.ToList().Select(n => (n.NodeId, n.ContinuationPoint)),
                Is.EqualTo(s_nodes.Slice(0, 3).ToList().Select(n => (n, Point(n)))));
            Assert.That(outcomes.Select(o => o.NodeId), Is.EqualTo(s_nodes.Slice(0, 3).ToList()));
            Assert.That(outcomes.All(o => o.Result.StatusCode == StatusCodes.Good), Is.True);
        }

        /// <summary>
        /// An empty page with a continuation point is returned to the caller, who can see
        /// that more data follows.
        /// </summary>
        [Test]
        public async Task EmptyPageWithMoreDataIsYielded()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) => new ValueTask<IServiceResponse>(Respond(
                (HistoryReadRequest)request,
                (node, point) => point.IsEmpty
                    ? new HistoryReadResult
                    {
                        ContinuationPoint = Point(node),
                        HistoryData = new ExtensionObject(new HistoryData())
                    }
                    : Data(7)));
            var client = new HistoryClient(fixture.ManagedSession);

            List<HistoryReadPage<DataValue>> pages = await ReadAllAsync(
                ReadRaw(client, s_nodes.Slice(0, 1))).ConfigureAwait(false);

            Assert.That(pages, Has.Count.EqualTo(2));
            Assert.That(pages[0].Values.IsEmpty, Is.True);
            Assert.That(pages[0].HasMore, Is.True);
            Assert.That(pages[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(Value(pages[1]), Is.EqualTo(7));
            Assert.That(pages[1].HasMore, Is.False);
        }

        /// <summary>
        /// Cancelling the enumeration fails the next request and still releases the open
        /// points, without the cancelled token.
        /// </summary>
        [Test]
        public async Task CancellationFailsTheReadAndReleasesOpenPoints()
        {
            await using var fixture = new SessionRequestContextTestContext();
            using var cancellation = new CancellationTokenSource();
            CancellationToken releaseToken = cancellation.Token;
            fixture.Handler = (request, token) =>
            {
                var history = (HistoryReadRequest)request;
                token.ThrowIfCancellationRequested();
                if (history.ReleaseContinuationPoints)
                {
                    releaseToken = token;
                    return new ValueTask<IServiceResponse>(Respond(history, (_, _) => new HistoryReadResult()));
                }
                return new ValueTask<IServiceResponse>(Respond(history, (node, _) => Data(Index(node), Point(node))));
            };
            var client = new HistoryClient(fixture.ManagedSession);

            IAsyncEnumerator<HistoryReadPage<DataValue>> cursor =
                ReadRaw(client, s_nodes.Slice(0, 2), cancellation.Token).GetAsyncEnumerator(CancellationToken.None);
            try
            {
                Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
                Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
                await cancellation.CancelAsync().ConfigureAwait(false);
                Assert.That(
                    async () => await cursor.MoveNextAsync().ConfigureAwait(false),
                    Throws.InstanceOf<OperationCanceledException>());
            }
            finally
            {
                await cursor.DisposeAsync().ConfigureAwait(false);
            }

            var release = (HistoryReadRequest)fixture.Requests[^1];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead.Count, Is.EqualTo(2));
            Assert.That(releaseToken, Is.EqualTo(CancellationToken.None));
        }

        /// <summary>
        /// Event pages are batched by the event operation limit and the field count of
        /// every event is checked against the filter.
        /// </summary>
        [Test]
        public async Task ReadEventPagesUsesTheEventLimitAndChecksFieldCounts()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.ManagedSession.OperationLimits.MaxNodesPerHistoryReadData = 1;
            fixture.ManagedSession.OperationLimits.MaxNodesPerHistoryReadEvents = 2;
            int fieldCount = 1;
            fixture.Handler = (request, _) => new ValueTask<IServiceResponse>(Respond(
                (HistoryReadRequest)request,
                (_, _) => new HistoryReadResult
                {
                    HistoryData = new ExtensionObject(new HistoryEvent
                    {
                        Events =
                        [
                            new HistoryEventFieldList
                            {
                                EventFields = [.. Enumerable.Repeat(Variant.From(1), fieldCount)]
                            }
                        ]
                    })
                }));
            var client = new HistoryClient(fixture.ManagedSession);
            var filter = new EventFilter
            {
                SelectClauses = [new SimpleAttributeOperand { AttributeId = Attributes.Value }]
            };

            List<HistoryReadPage<HistoryEventFieldList>> pages = await ReadAllAsync(
                client.ReadEventPagesAsync(s_nodes.Slice(0, 3), s_start, s_start.AddHours(1), filter))
                .ConfigureAwait(false);

            Assert.That(pages.Select(p => p.NodeIndex), Is.EqualTo(s_eventNodeIndexes));
            Assert.That(fixture.Requests.Cast<HistoryReadRequest>().Select(r => r.NodesToRead.Count),
                Is.EqualTo(s_eventBatchSizes));

            fieldCount = 2;
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                () => ReadAllAsync(client.ReadEventPagesAsync(
                    s_nodes.Slice(0, 1), s_start, s_start.AddHours(1), filter))))!;
            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        /// <summary>
        /// A null node id is rejected before anything is sent; an empty node list sends
        /// nothing.
        /// </summary>
        [Test]
        public async Task NodeListIsValidatedBeforeTheRead()
        {
            await using var fixture = new SessionRequestContextTestContext();
            var client = new HistoryClient(fixture.ManagedSession);

            Assert.That(
                () => ReadRaw(client, [s_nodes[0], NodeId.Null]),
                Throws.ArgumentException.With.Property("ParamName").EqualTo("nodeIds"));
            Assert.That(await ReadAllAsync(ReadRaw(client, [])).ConfigureAwait(false), Is.Empty);
            Assert.That(fixture.Requests, Is.Empty);
        }

        private static IAsyncEnumerable<HistoryReadPage<DataValue>> ReadRaw(
            HistoryClient client,
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct = default)
        {
            return client.ReadRawPagesAsync(nodeIds, s_start, s_start.AddHours(1), cancellationToken: ct);
        }

        private static async Task<List<HistoryReadPage<T>>> ReadAllAsync<T>(
            IAsyncEnumerable<HistoryReadPage<T>> pages)
        {
            var result = new List<HistoryReadPage<T>>();
            await foreach (HistoryReadPage<T> page in pages.ConfigureAwait(false))
            {
                result.Add(page);
            }
            return result;
        }

        /// <summary>
        /// Answers every node of a request with the result of the script.
        /// </summary>
        private static HistoryReadResponse Respond(
            HistoryReadRequest request,
            Func<NodeId, ByteString, HistoryReadResult> script)
        {
            var results = new HistoryReadResult[request.NodesToRead.Count];
            for (int i = 0; i < results.Length; i++)
            {
                HistoryReadValueId node = request.NodesToRead[i];
                results[i] = script(node.NodeId, node.ContinuationPoint);
            }
            return new HistoryReadResponse { Results = results.ToArrayOf() };
        }

        private static HistoryReadResult Data(int value, ByteString point = default)
        {
            return new HistoryReadResult
            {
                ContinuationPoint = point,
                HistoryData = new ExtensionObject(new HistoryData
                {
                    DataValues = [new DataValue(Variant.From(value))]
                })
            };
        }

        private static int Index(NodeId nodeId)
        {
            for (int i = 0; i < s_nodes.Count; i++)
            {
                if (s_nodes[i] == nodeId)
                {
                    return i;
                }
            }
            throw new AssertionException($"Unknown node {nodeId}.");
        }

        private static ByteString Point(NodeId nodeId)
        {
            return ByteString.From(System.Text.Encoding.UTF8.GetBytes("point-" + Index(nodeId)));
        }

        private static int Value(HistoryReadPage<DataValue> page)
        {
            Assert.That(page.Values.Count, Is.EqualTo(1));
            Assert.That(page.Values[0].WrappedValue.TryGetValue(out int value), Is.True);
            return value;
        }

        /// <summary>
        /// Describes a request as its node indexes, with '+' for a continuation point.
        /// </summary>
        private static string Describe(HistoryReadRequest request)
        {
            return string.Join(",", request.NodesToRead.ToList().Select(
                n => Index(n.NodeId) + (n.ContinuationPoint.IsEmpty ? string.Empty : "+")));
        }

        private static readonly DateTime s_start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly string[] s_batchedRequests = ["0,1", "0+", "2,3", "2+", "4", "4+"];
        private static readonly int[] s_eventNodeIndexes = [0, 1, 2];
        private static readonly int[] s_eventBatchSizes = [2, 1];

        private static readonly ArrayOf<NodeId> s_nodes =
        [
            new NodeId(10u, 1), new NodeId(11u, 1), new NodeId(12u, 1), new NodeId(13u, 1), new NodeId(14u, 1)
        ];
    }
}
