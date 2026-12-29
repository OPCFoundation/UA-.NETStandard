// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

// the expected arrays are test data, created once per test.
#pragma warning disable CA1861

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class RouteOnceDispatchTests
    {
        [Test]
        public async Task BrowseOfInterleavedOwnersReturnsEveryPageAtItsRequestIndexAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences("a1", harness.A.Node("x"));
            harness.B.AddReferences("b1", harness.B.Node("y"), harness.B.Node("z"));

            (ArrayOf<BrowseResult> results, _) = await harness.BrowseAsync(
                0,
                harness.B.Node("b1"),
                harness.A.Node("a1"),
                harness.C.Node("c1"),
                harness.B.Node("b2")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(Targets(results[0]), Is.EqualTo(new[] { harness.B.Node("y"), harness.B.Node("z") }));
                Assert.That(Targets(results[1]), Is.EqualTo(new[] { harness.A.Node("x") }));
                Assert.That(Targets(results[2]), Is.Empty);
                Assert.That(Targets(results[3]), Is.Empty);
                Assert.That(harness.A.Calls("Browse"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls("Browse"), Is.EqualTo(new[] { new[] { 0, 3 } }));
                Assert.That(harness.C.Calls("Browse"), Is.EqualTo(new[] { new[] { 2 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task BrowseOfDeniedUnknownAndInvalidNodesNeverReachesTheOwnerAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences(Harness.NoBrowse, harness.A.Node("x"));
            BrowseDescription[] nodesToBrowse =
            [
                Harness.Browse(harness.A.Node(Harness.NoBrowse)),
                Harness.Browse(harness.A.Node("a1")),
                Harness.Browse(harness.A.Node(Harness.Unknown)),
                new BrowseDescription { NodeId = harness.A.Node("a2"), BrowseDirection = (BrowseDirection)7 },
                Harness.Browse(harness.B.Node(Harness.LeftAlone))
            ];

            (ArrayOf<BrowseResult> results, _) = await harness.Master.BrowseAsync(
                harness.Client(RequestType.Browse), new ViewDescription(), 0, nodesToBrowse.ToArrayOf())
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.BadUserAccessDenied,
                    StatusCodes.Good,
                    StatusCodes.BadNodeIdUnknown,
                    StatusCodes.BadBrowseDirectionInvalid,
                    StatusCodes.BadNodeIdUnknown
                }));
                Assert.That(Targets(results[0]), Is.Empty);
                Assert.That(harness.A.Calls("Browse"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls("Browse"), Is.EqualTo(new[] { new[] { 4 } }), "left alone");
            });
        }

        /// <summary>
        /// The dispatcher drops the references whose foreign target does not match the node
        /// class filter, and calls the owner again only for the node whose page is not full.
        /// </summary>
        [Test]
        public async Task BrowseRefillsOnlyThePageThatFilteringLeftOpenAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences(
                "a1",
                harness.B.Node(FakeOwner.ObjectPrefix + "1"),
                harness.B.Node("v1"),
                harness.B.Node("v2"),
                harness.B.Node("v3"));
            harness.A.AddReferences("a2", harness.C.Node("w1"), harness.C.Node("w2"), harness.C.Node("w3"));
            BrowseDescription first = Harness.Browse(harness.A.Node("a1"));
            BrowseDescription second = Harness.Browse(harness.A.Node("a2"));
            first.NodeClassMask = second.NodeClassMask = (uint)NodeClass.Variable;
            OperationContext context = harness.Client(RequestType.Browse);

            (ArrayOf<BrowseResult> results, _) = await harness.Master.BrowseAsync(
                context, new ViewDescription(), 2, new[] { first, second }.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Targets(results[0]), Is.EqualTo(new[] { harness.B.Node("v1"), harness.B.Node("v2") }));
                Assert.That(Targets(results[1]), Is.EqualTo(new[] { harness.C.Node("w1"), harness.C.Node("w2") }));
                Assert.That(results[0].References[0].NodeClass, Is.EqualTo(NodeClass.Variable), "filled in");
                Assert.That(results[0].References[0].Unfiltered, Is.False);
                Assert.That(results[0].ContinuationPoint.IsEmpty, Is.False);
                Assert.That(results[1].ContinuationPoint.IsEmpty, Is.False);
                Assert.That(harness.A.Calls("Browse"), Is.EqualTo(new[] { new[] { 0, 1 }, new[] { 0 } }));
            });

            (ArrayOf<BrowseResult> next, _) = await harness.Master.BrowseNextAsync(
                context, false, [results[1].ContinuationPoint, results[0].ContinuationPoint]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Targets(next[0]), Is.EqualTo(new[] { harness.C.Node("w3") }));
                Assert.That(Targets(next[1]), Is.EqualTo(new[] { harness.B.Node("v3") }));
                Assert.That(Items(next).Select(r => r.ContinuationPoint.IsEmpty), Is.All.True);
                Assert.That(harness.A.Calls("Browse").Last(), Is.EqualTo(new[] { 0, 1 }), "one slice");
            });
        }

        [Test]
        public async Task BrowseNextOfInterleavedOwnersResumesEveryNodeAtItsRequestIndexAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences("a1", harness.A.Node("x1"), harness.A.Node("x2"));
            harness.B.AddReferences("b1", harness.B.Node("y1"), harness.B.Node("y2"));
            OperationContext context = harness.Client(RequestType.Browse);
            (ArrayOf<BrowseResult> first, _) = await harness.Master.BrowseAsync(
                context,
                new ViewDescription(),
                1,
                new[] { Harness.Browse(harness.A.Node("a1")), Harness.Browse(harness.B.Node("b1")) }.ToArrayOf())
                .ConfigureAwait(false);

            (ArrayOf<BrowseResult> next, _) = await harness.Master.BrowseNextAsync(
                context,
                false,
                [first[1].ContinuationPoint, Guid.NewGuid().ToByteArray().ToByteString(), first[0].ContinuationPoint])
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Targets(next[0]), Is.EqualTo(new[] { harness.B.Node("y2") }));
                Assert.That(next[1].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
                Assert.That(Targets(next[2]), Is.EqualTo(new[] { harness.A.Node("x2") }));
                Assert.That(harness.B.Calls("Browse").Last(), Is.EqualTo(new[] { 0 }));
                Assert.That(harness.A.Calls("Browse").Last(), Is.EqualTo(new[] { 2 }));
            });
        }

        [Test]
        public async Task ThrowingOwnerFailsOnlyItsUnansweredBrowseOperationsAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences("a1", harness.A.Node("x"));
            harness.B.AddReferences("b1", harness.B.Node("y"));
            harness.B.FailAt = "b2";

            (ArrayOf<BrowseResult> results, _) = await harness.BrowseAsync(
                0,
                harness.B.Node("b1"),
                harness.A.Node("a1"),
                harness.B.Node("b2"),
                harness.B.Node("b3")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good,
                    StatusCodes.Good,
                    StatusCodes.BadUnexpectedError,
                    StatusCodes.BadUnexpectedError
                }));
                Assert.That(Targets(results[0]), Is.EqualTo(new[] { harness.B.Node("y") }));
                Assert.That(Targets(results[1]), Is.EqualTo(new[] { harness.A.Node("x") }));
            });
        }

        /// <summary>
        /// The nodes of a request share the references the response can hold: a request that
        /// cannot be answered does not collect a full page for each of its nodes first.
        /// </summary>
        [Test]
        public async Task BrowseStopsCollectingOnceTheResponseCannotHoldTheReferencesAsync()
        {
            using var harness = new Harness();
            const int maxMessageSize = 2200;
            const int perNode = 80;
            foreach (FakeOwner owner in new[] { harness.A, harness.B })
            {
                for (int ii = 0; ii < 5; ii++)
                {
                    owner.AddReferences(
                        "n" + ii,
                        Enumerable.Range(0, perNode).Select(jj => owner.Node("t" + jj)).ToArray());
                }
            }
            BrowseDescription[] nodesToBrowse = Enumerable.Range(0, 5)
                .SelectMany(ii => new[]
                {
                    Harness.Browse(harness.A.Node("n" + ii)),
                    Harness.Browse(harness.B.Node("n" + ii))
                })
                .ToArray();
            OperationContext context = harness.Client(RequestType.Browse);
            context.Execution.StartResponseBudget(maxMessageSize);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await harness.Master.BrowseAsync(
                    context, new ViewDescription(), 0, nodesToBrowse.ToArrayOf()).ConfigureAwait(false))
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));

                // one more than fits, and one of each owner that was adding at the same time.
                Assert.That(
                    harness.A.ReferencesAdded + harness.B.ReferencesAdded,
                    Is.LessThanOrEqualTo((maxMessageSize / ResponseSizeEstimator.MinReferenceDescriptionSize) + 2));
            });
        }

        private static NodeId[] Targets(BrowseResult result)
        {
            return result.References.IsNull
                ? []
                : Items(result.References).Select(r => (NodeId)r.NodeId).ToArray();
        }

        private sealed partial class Harness
        {
            public const string NoBrowse = "no-browse";

            public static BrowseDescription Browse(NodeId nodeId)
            {
                return new BrowseDescription
                {
                    NodeId = nodeId,
                    BrowseDirection = BrowseDirection.Forward,
                    ResultMask = (uint)BrowseResultMask.All
                };
            }

            public ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> BrowseAsync(
                uint maxReferences,
                params NodeId[] nodeIds)
            {
                return Master.BrowseAsync(
                    Internal(RequestType.Browse),
                    new ViewDescription(),
                    maxReferences,
                    nodeIds.Select(Browse).ToArray().ToArrayOf());
            }
        }

        private sealed partial class FakeOwner
        {
            /// <summary>
            /// The nodes with this prefix are objects, all others are variables.
            /// </summary>
            public const string ObjectPrefix = "object-";

            /// <summary>
            /// The node whose operation throws out of the service call.
            /// </summary>
            public string? FailAt { get; set; }

            public int ReferencesAdded => Volatile.Read(ref m_referencesAdded);

            public void AddReferences(string source, params NodeId[] targets)
            {
                m_references[source] = targets;
            }

            private void SetupBrowse()
            {
                m_mock.Setup(m => m.BrowseAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<BrowseOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, ReadOnlyMemory<BrowseOperation> operations, CancellationToken _) =>
                        new ValueTask(BrowseAsync(operations)));
            }

            private async Task BrowseAsync(ReadOnlyMemory<BrowseOperation> operations)
            {
                BrowseOperation[] items = operations.ToArray();
                await EnterAsync("Browse", [.. items.Select(o => o.Index)], items.Select(o => o.Handle.NodeId))
                    .ConfigureAwait(false);
                foreach (BrowseOperation operation in items)
                {
                    if (IsLeftAlone(operation.Handle.NodeId))
                    {
                        continue;
                    }
                    ThrowIfFailing(operation.Handle.NodeId);
                    ContinuationPoint point = operation.ContinuationPoint;
                    NodeId[] targets = GetReferences(operation.Handle.NodeId);
                    while (point.Index < targets.Length && !operation.IsPageFull)
                    {
                        operation.AddReference(new ReferenceDescription
                        {
                            NodeId = targets[point.Index++],
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            Unfiltered = true
                        });
                        Interlocked.Increment(ref m_referencesAdded);
                    }
                    if (point.Index < targets.Length)
                    {
                        operation.Suspend();
                    }
                    else
                    {
                        operation.Complete();
                    }
                }
            }

            private NodeId[] GetReferences(NodeId source)
            {
                return m_references.TryGetValue(Name(source), out NodeId[]? targets) ? targets : [];
            }

            private void ThrowIfFailing(NodeId nodeId)
            {
                if (Name(nodeId).Equals(FailAt, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("owner failure");
                }
            }

            private readonly ConcurrentDictionary<string, NodeId[]> m_references = new();
            private int m_referencesAdded;
        }
    }
}
