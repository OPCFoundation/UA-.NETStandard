// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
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
        public async Task AddNodesOfInterleavedOwnersReachEachOwnerInOneCallAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();

            ArrayOf<AddNodesResult> results = await harness.AddNodesAsync(
                Harness.AddNode(harness.A, "object-p", harness.B, "b1"),
                Harness.AddNode(harness.A, "object-p", harness.A, "a1"),
                Harness.AddNode(harness.B, "object-p", harness.B, "b2")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(Items(results).Select(r => r.AddedNodeId), Is.EqualTo(new[]
                {
                    harness.B.Node("b1"), harness.A.Node("a1"), harness.B.Node("b2")
                }));
                Assert.That(harness.A.Calls("AddNodes"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls("AddNodes"), Is.EqualTo(new[] { new[] { 0, 2 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task AddNodesBelowNodeOfSameRequestIsCalledAfterItsParentAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            harness.B.SetMissing("object-new");

            ArrayOf<AddNodesResult> results = await harness.AddNodesAsync(
                Harness.AddNode(harness.A, "object-p", harness.B, "object-new"),
                Harness.AddNode(harness.B, "object-new", harness.A, "child")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.B.Calls("AddNodes"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.A.Calls("AddNodes"), Is.EqualTo(new[] { new[] { 1 } }));
            });
        }

        [Test]
        public async Task DeniedNodeManagementNeverReachesTheOwnerAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            NodeId denied = harness.A.Node(Harness.Denied);
            NodeId target = harness.B.Node("object-t");

            ArrayOf<StatusCode> added = await harness.AddReferencesAsync(
                Harness.AddReference(denied, target),
                Harness.AddReference(target, denied)).ConfigureAwait(false);
            ArrayOf<StatusCode> removed = await harness.DeleteReferencesAsync(
                Harness.DeleteReference(denied, target),
                Harness.DeleteReference(target, denied)).ConfigureAwait(false);
            ArrayOf<StatusCode> deleted = await harness.DeleteNodesAsync(denied).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(added), Is.All.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(Items(removed), Is.All.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(Items(deleted), Is.All.EqualTo(StatusCodes.BadUserAccessDenied));
                foreach (FakeOwner owner in new[] { harness.A, harness.B })
                {
                    Assert.That(owner.Calls("AddReferences"), Is.Empty);
                    Assert.That(owner.Calls("DeleteReferences"), Is.Empty);
                    Assert.That(owner.Calls("DeleteNodes"), Is.Empty);
                }
            });
        }

        [Test]
        public async Task DeleteNodesOfMixedOwnersKeepsTheRequestOrderAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            harness.B.FailAt = "object-bad";

            ArrayOf<StatusCode> results = await harness.DeleteNodesAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-bad"),
                harness.A.Node(Harness.Unknown),
                harness.B.Node("object-2")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good,
                    StatusCodes.BadUnexpectedError,
                    StatusCodes.BadNodeIdUnknown,
                    StatusCodes.Good
                }));
                Assert.That(harness.A.Calls("DeleteNodes"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls("DeleteNodes"), Is.EqualTo(new[] { new[] { 1 }, new[] { 3 } }));
            });
        }

        [Test]
        public async Task AddReferencesPassesSourcesAndInversesToTheirOwnersInOneCallEachAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();

            ArrayOf<StatusCode> results = await harness.AddReferencesAsync(
                Harness.AddReference(harness.A.Node("object-1"), harness.B.Node("object-1")),
                Harness.AddReference(harness.A.Node("object-2"), harness.B.Node("object-2")),
                Harness.AddReference(harness.A.Node("object-3"), harness.C.Node("object-3"))).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0, 1, 2 } }));
                Assert.That(harness.B.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0, 1 } }));
                Assert.That(harness.C.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 2 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task FailedInverseRollsBackOnlyItsReferenceAsync([Values] bool delete)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            harness.B.FailAt = "object-bad";
            NodeId[] sources = [harness.A.Node("object-1"), harness.A.Node("object-2"), harness.A.Node("object-3")];
            NodeId[] targets = [harness.B.Node("object-1"), harness.B.Node("object-bad"), harness.B.Node("object-3")];

            ArrayOf<StatusCode> results = delete
                ? await harness.DeleteReferencesAsync(
                    sources.Zip(targets, Harness.DeleteReference).ToArray()).ConfigureAwait(false)
                : await harness.AddReferencesAsync(
                    sources.Zip(targets, Harness.AddReference).ToArray()).ConfigureAwait(false);

            string service = delete ? "DeleteReferences" : "AddReferences";
            string undo = delete ? "AddReferences" : "DeleteReferences";
            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadUnexpectedError, StatusCodes.Good
                }));
                Assert.That(harness.A.Calls(service), Is.EqualTo(new[] { new[] { 0, 1, 2 } }));
                Assert.That(harness.B.Calls(service), Is.EqualTo(new[] { new[] { 0, 1, 2 } }));
                Assert.That(harness.A.Calls(undo), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls(undo), Is.Empty);
            });
        }

        [Test]
        public async Task ReferencesThatDependOnEachOtherAreChangedInRequestOrderAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            NodeId first = harness.A.Node("object-1");
            NodeId second = harness.B.Node("object-2");

            ArrayOf<StatusCode> results = await harness.AddReferencesAsync(
                Harness.AddReference(first, second),
                Harness.AddReference(second, first)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0 }, new[] { 1 } }));
                Assert.That(harness.B.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0 }, new[] { 1 } }));
            });
        }

        private sealed partial class Harness
        {
            public static AddNodesItem AddNode(FakeOwner parentOwner, string parent, FakeOwner owner, string name)
            {
                return new AddNodesItem
                {
                    ParentNodeId = parentOwner.Node(parent),
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    RequestedNewNodeId = owner.Node(name),
                    BrowseName = owner.Name(name),
                    NodeClass = NodeClass.Object,
                    TypeDefinition = ObjectTypeIds.BaseObjectType,
                    NodeAttributes = new ExtensionObject(new ObjectAttributes())
                };
            }

            public static AddReferencesItem AddReference(NodeId source, NodeId target)
            {
                return new AddReferencesItem
                {
                    SourceNodeId = source,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    IsForward = true,
                    TargetNodeId = target,
                    TargetNodeClass = NodeClass.Object
                };
            }

            public static DeleteReferencesItem DeleteReference(NodeId source, NodeId target)
            {
                return new DeleteReferencesItem
                {
                    SourceNodeId = source,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    IsForward = true,
                    TargetNodeId = target,
                    DeleteBidirectional = true
                };
            }

            public void AllowNodeManagement()
            {
                TypeTable types = m_server.Object.TypeTree;
                types.AddSubtype(ReferenceTypeIds.References, NodeId.Null);
                types.AddSubtype(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.References);
                types.AddSubtype(ReferenceTypeIds.Organizes, ReferenceTypeIds.HierarchicalReferences);
                A.SetupNodeManagement();
                B.SetupNodeManagement();
                C.SetupNodeManagement();
            }

            public async Task<ArrayOf<AddNodesResult>> AddNodesAsync(params AddNodesItem[] items)
            {
                (ArrayOf<AddNodesResult> results, _) = await Master.AddNodesAsync(
                    Client(RequestType.AddNodes), items.ToArrayOf()).ConfigureAwait(false);
                return results;
            }

            public async Task<ArrayOf<StatusCode>> DeleteNodesAsync(params NodeId[] nodeIds)
            {
                (ArrayOf<StatusCode> results, _) = await Master.DeleteNodesAsync(
                    Client(RequestType.DeleteNodes),
                    nodeIds.Select(nodeId => new DeleteNodesItem { NodeId = nodeId }).ToArray().ToArrayOf())
                    .ConfigureAwait(false);
                return results;
            }

            public async Task<ArrayOf<StatusCode>> AddReferencesAsync(params AddReferencesItem[] items)
            {
                (ArrayOf<StatusCode> results, _) = await Master.AddReferencesAsync(
                    Client(RequestType.AddReferences), items.ToArrayOf()).ConfigureAwait(false);
                return results;
            }

            public async Task<ArrayOf<StatusCode>> DeleteReferencesAsync(params DeleteReferencesItem[] items)
            {
                (ArrayOf<StatusCode> results, _) = await Master.DeleteReferencesAsync(
                    Client(RequestType.DeleteReferences), items.ToArrayOf()).ConfigureAwait(false);
                return results;
            }
        }

        private sealed partial class FakeOwner
        {
            /// <summary>
            /// Makes a node unknown until it is added.
            /// </summary>
            public void SetMissing(string name)
            {
                m_missing[name] = true;
            }

            public void SetupNodeManagement()
            {
                m_mock.SetupGet(m => m.AllowNodeManagement).Returns(true);
                m_mock.Setup(m => m.AddNodesAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<AddNodeOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (OperationContext _, ReadOnlyMemory<AddNodeOperation> operations, CancellationToken _) =>
                    {
                        AddNodeOperation[] items = operations.ToArray();
                        await EnterAsync(
                            "AddNodes",
                            [.. items.Select(o => o.Index)],
                            items.Select(o => (NodeId)o.Item.RequestedNewNodeId)).ConfigureAwait(false);
                        foreach (AddNodeOperation operation in items)
                        {
                            var nodeId = (NodeId)operation.Item.RequestedNewNodeId;
                            ThrowIfFailing(nodeId);
                            m_missing.TryRemove(Name(nodeId), out _);
                            operation.SetResult(nodeId);
                        }
                    });
                m_mock.Setup(m => m.DeleteNodesAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<DeleteNodeOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (OperationContext _, ReadOnlyMemory<DeleteNodeOperation> operations, CancellationToken _) =>
                    {
                        DeleteNodeOperation[] items = operations.ToArray();
                        await EnterAsync("DeleteNodes", [.. items.Select(o => o.Index)], items.Select(o => o.Item.NodeId))
                            .ConfigureAwait(false);
                        foreach (DeleteNodeOperation operation in items)
                        {
                            ThrowIfFailing(operation.Item.NodeId);
                            operation.SetError(ServiceResult.Good);
                        }
                    });
                m_mock.Setup(m => m.AddReferencesAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<AddReferenceOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (OperationContext _, ReadOnlyMemory<AddReferenceOperation> operations, CancellationToken _) =>
                    {
                        AddReferenceOperation[] items = operations.ToArray();
                        await EnterAsync(
                            "AddReferences",
                            [.. items.Select(o => o.Index)],
                            items.Select(o => o.Item.SourceNodeId)).ConfigureAwait(false);
                        foreach (AddReferenceOperation operation in items)
                        {
                            operation.SetError(GetReferenceResult(operation.Item.SourceNodeId));
                        }
                    });
                m_mock.Setup(m => m.DeleteReferencesAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<DeleteReferenceOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (OperationContext _, ReadOnlyMemory<DeleteReferenceOperation> operations, CancellationToken _) =>
                    {
                        DeleteReferenceOperation[] items = operations.ToArray();
                        await EnterAsync(
                            "DeleteReferences",
                            [.. items.Select(o => o.Index)],
                            items.Select(o => o.Item.SourceNodeId)).ConfigureAwait(false);
                        foreach (DeleteReferenceOperation operation in items)
                        {
                            operation.SetError(GetReferenceResult(operation.Item.SourceNodeId));
                        }
                    });
            }

            private ServiceResult GetReferenceResult(NodeId sourceId)
            {
                return Name(sourceId).Equals(FailAt, StringComparison.Ordinal)
                    ? StatusCodes.BadUnexpectedError
                    : ServiceResult.Good;
            }

            private readonly ConcurrentDictionary<string, bool> m_missing = new(StringComparer.Ordinal);
        }
    }
}
