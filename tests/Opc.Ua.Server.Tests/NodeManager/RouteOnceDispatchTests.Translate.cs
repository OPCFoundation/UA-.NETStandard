// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
        public async Task TranslateRoutesTheNextStepOfEveryPathToItsOwnerInOneCallAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences("a1", harness.A.Node("x"), harness.B.Node("y"));
            harness.A.AddReferences("a2", harness.B.Node("y"));
            harness.B.AddReferences("y", harness.B.Node("leaf"));
            harness.B.AddReferences("b1", harness.C.Node("z"));

            ArrayOf<BrowsePathResult> results = await harness.TranslateAsync(
                harness.Path(harness.B.Node("b1"), harness.C.Name("z")),
                harness.Path(harness.A.Node("a1"), harness.B.Name("y"), harness.B.Name("leaf")),
                harness.Path(harness.A.Node("a2"), harness.B.Name("y"), harness.B.Name("leaf")),
                harness.Path(harness.A.Node("a1"), harness.A.Name("x"))).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(Targets(results[0]), Is.EqualTo(new[] { harness.C.Node("z") }));
                Assert.That(Targets(results[1]), Is.EqualTo(new[] { harness.B.Node("leaf") }));
                Assert.That(Targets(results[2]), Is.EqualTo(new[] { harness.B.Node("leaf") }));
                Assert.That(Targets(results[3]), Is.EqualTo(new[] { harness.A.Node("x") }));
                Assert.That(harness.A.Calls("Translate"), Is.EqualTo(new[] { new[] { 1, 2, 3 } }));
                Assert.That(harness.B.Calls("Translate"), Is.EqualTo(new[] { new[] { 0 }, new[] { 1, 2 } }));
                Assert.That(harness.C.Calls("Translate"), Is.Empty);
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task TranslateOfDeniedAndUnknownNodesNeverReachesTheOwnerAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences(Harness.NoBrowse, harness.A.Node("x"));
            harness.A.AddReferences("a1", harness.A.Node(Harness.NoBrowse));

            ArrayOf<BrowsePathResult> results = await harness.TranslateAsync(
                harness.Path(harness.A.Node(Harness.NoBrowse), harness.A.Name("x")),
                harness.Path(harness.A.Node(Harness.Unknown), harness.A.Name("x")),
                harness.Path(harness.A.Node("a1"), harness.A.Name(Harness.NoBrowse), harness.A.Name("x")),
                harness.Path(harness.A.Node("a1"), harness.A.Name(Harness.NoBrowse))).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.BadUserAccessDenied,
                    StatusCodes.BadNodeIdUnknown,
                    StatusCodes.BadNoMatch,
                    StatusCodes.BadNoMatch
                }));

                // the denied node is neither expanded as a start nor as an intermediate node.
                Assert.That(harness.A.Calls("Translate"), Is.EqualTo(new[] { new[] { 2, 3 } }));
            });
        }

        [Test]
        public async Task ThrowingOwnerFailsOnlyItsTranslateOperationsAsync()
        {
            using var harness = new Harness();
            harness.A.AddReferences("a1", harness.A.Node("x"));
            harness.B.AddReferences("b1", harness.B.Node("y"));
            harness.B.Failure = new ServiceResultException(StatusCodes.BadServerNotConnected);

            ArrayOf<BrowsePathResult> results = await harness.TranslateAsync(
                harness.Path(harness.B.Node("b1"), harness.B.Name("y")),
                harness.Path(harness.A.Node("a1"), harness.A.Name("x"))).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadServerNotConnected));
                Assert.That(Targets(results[1]), Is.EqualTo(new[] { harness.A.Node("x") }));
            });
        }

        private static NodeId[] Targets(BrowsePathResult result)
        {
            return result.Targets.IsNull
                ? []
                : Items(result.Targets).Select(target => (NodeId)target.TargetId).ToArray();
        }

        private sealed partial class Harness
        {
            public BrowsePath Path(NodeId start, params QualifiedName[] names)
            {
                return new BrowsePath
                {
                    StartingNode = start,
                    RelativePath = new RelativePath
                    {
                        Elements = names.Select(name => new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            TargetName = name
                        }).ToArray().ToArrayOf()
                    }
                };
            }

            public async Task<ArrayOf<BrowsePathResult>> TranslateAsync(params BrowsePath[] paths)
            {
                (ArrayOf<BrowsePathResult> results, _) = await Master.TranslateBrowsePathsToNodeIdsAsync(
                    Client(RequestType.TranslateBrowsePathsToNodeIds), paths.ToArrayOf()).ConfigureAwait(false);
                return results;
            }
        }

        private sealed partial class FakeOwner
        {
            public QualifiedName Name(string name)
            {
                return new QualifiedName(name, NamespaceIndex);
            }

            private void SetupTranslate()
            {
                m_mock.Setup(m => m.TranslateBrowsePathsAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<TranslateOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, ReadOnlyMemory<TranslateOperation> operations, CancellationToken _) =>
                        new ValueTask(TranslateAsync(operations)));
            }

            private async Task TranslateAsync(ReadOnlyMemory<TranslateOperation> operations)
            {
                TranslateOperation[] items = operations.ToArray();
                await EnterAsync("Translate", [.. items.Select(o => o.Index)], items.Select(o => o.Handle.NodeId))
                    .ConfigureAwait(false);
                foreach (TranslateOperation operation in items)
                {
                    foreach (NodeId target in GetReferences(operation.Handle.NodeId))
                    {
                        if (target.NamespaceIndex != NamespaceIndex)
                        {
                            operation.AddUnresolvedTarget(target);
                        }
                        else if (operation.Element.TargetName == Name(Name(target)))
                        {
                            operation.AddTarget(target);
                        }
                    }
                }
            }
        }
    }
}
