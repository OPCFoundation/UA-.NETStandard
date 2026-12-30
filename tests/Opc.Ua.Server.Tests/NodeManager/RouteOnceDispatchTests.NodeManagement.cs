// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
        public async Task AbortedInverseCallRollsBackTheUnfinishedReferencesAsync([Values] bool delete)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();

            // for a single inverse this status means that there is nothing to change.
            harness.B.AbortAt = "object-2";
            harness.B.AbortStatus = delete ? StatusCodes.BadNoMatch : StatusCodes.BadDuplicateReferenceNotAllowed;
            NodeId[] sources = [harness.A.Node("object-1"), harness.A.Node("object-2"), harness.A.Node("object-3")];
            NodeId[] targets = [harness.B.Node("object-1"), harness.B.Node("object-2"), harness.B.Node("object-3")];

            ArrayOf<StatusCode> results = delete
                ? await harness.DeleteReferencesAsync(
                    sources.Zip(targets, Harness.DeleteReference).ToArray()).ConfigureAwait(false)
                : await harness.AddReferencesAsync(
                    sources.Zip(targets, Harness.AddReference).ToArray()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadUnexpectedError, StatusCodes.BadUnexpectedError
                }));
                Assert.That(
                    harness.A.Calls(delete ? "AddReferences" : "DeleteReferences"),
                    Is.EqualTo(new[] { new[] { 1, 2 } }));
            });
        }

        [Test]
        public async Task SlowRollbackOfAnOwnerDoesNotSkipTheNextOwnerAsync([Values] bool delete)
        {
            var clock = new FakeTimeProvider();
            using var harness = new Harness(timeProvider: clock);
            harness.AllowNodeManagement();
            harness.C.FailAt = "object-bad";
            string service = delete ? "DeleteReferences" : "AddReferences";
            string undo = delete ? "AddReferences" : "DeleteReferences";
            harness.A.AfterChange = () =>
            {
                if (harness.A.Calls(undo).Length != 0)
                {
                    // the first owner uses up its time for the rollback.
                    clock.Advance(TimeSpan.FromMinutes(1));
                    throw new OperationCanceledException();
                }
            };
            NodeId[] sources = [harness.A.Node("object-1"), harness.B.Node("object-1")];
            NodeId[] targets = [harness.C.Node("object-bad"), harness.C.Node("object-bad")];

            ArrayOf<StatusCode> results = delete
                ? await harness.DeleteReferencesAsync(
                    sources.Zip(targets, Harness.DeleteReference).ToArray()).ConfigureAwait(false)
                : await harness.AddReferencesAsync(
                    sources.Zip(targets, Harness.AddReference).ToArray()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.All.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(harness.C.Calls(service), Is.EqualTo(new[] { new[] { 0, 1 } }));
                Assert.That(harness.A.Calls(undo), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls(undo), Is.EqualTo(new[] { new[] { 1 } }));
            });
        }

        [Test]
        [CancelAfter(60000)]
        public async Task RollbackThatIgnoresItsCancellationDoesNotBlockTheNextOwnerAsync(
            [Values] bool delete, [Values] bool fails, [Values] bool blocks, CancellationToken ct)
        {
            var clock = new FakeTimeProvider();
            using var harness = new Harness(timeProvider: clock);
            harness.AllowNodeManagement();
            harness.C.FailAt = "object-bad";
            string undo = delete ? "AddReferences" : "DeleteReferences";
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.A.BeforeService = () =>
            {
                if (harness.A.Calls(undo).Length == 0)
                {
                    return Task.CompletedTask;
                }
                if (blocks)
                {
                    release.Task.GetAwaiter().GetResult();
                }
                return release.Task;
            };
            NodeId[] sources = [harness.A.Node("object-1"), harness.B.Node("object-1")];
            NodeId[] targets = [harness.C.Node("object-bad"), harness.C.Node("object-bad")];

            Task<ArrayOf<StatusCode>> request = Task.Run(
                () => delete
                    ? harness.DeleteReferencesAsync(sources.Zip(targets, Harness.DeleteReference).ToArray())
                    : harness.AddReferencesAsync(sources.Zip(targets, Harness.AddReference).ToArray()),
                CancellationToken.None);
            try
            {
                while (harness.B.Calls(undo).Length == 0)
                {
                    clock.Advance(TimeSpan.FromMinutes(1));
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }

                // the request holds the operations and the node managers until the call ends.
                await Task.Delay(50, ct).ConfigureAwait(false);
                Assert.That(request.IsCompleted, Is.False);
            }
            finally
            {
                if (fails)
                {
                    release.SetException(new InvalidOperationException("Rollback failed."));
                }
                else
                {
                    release.SetResult(true);
                }
            }

            ArrayOf<StatusCode> results = await request.ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.All.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(harness.A.Calls(undo), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls(undo), Is.EqualTo(new[] { new[] { 1 } }));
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

        [Test]
        public async Task AddedTypeReachesItsOwnerAfterTheItemsBeforeItAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            AddNodesItem type = Harness.AddNode(harness.A, "object-p", harness.A, "type");
            type.NodeClass = NodeClass.ObjectType;
            type.TypeDefinition = ExpandedNodeId.Null;
            type.NodeAttributes = new ExtensionObject(new ObjectTypeAttributes());
            int callsBeforeInstance = -1;
            harness.B.BeforeService = () =>
            {
                callsBeforeInstance = harness.A.Calls("AddNodes").Length;
                return Task.CompletedTask;
            };

            ArrayOf<AddNodesResult> results = await harness.AddNodesAsync(
                Harness.AddNode(harness.A, "object-p", harness.A, "a1"),
                Harness.AddNode(harness.A, "object-p", harness.B, "b1"),
                type).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("AddNodes"), Is.EqualTo(new[] { new[] { 0 }, new[] { 2 } }));
                Assert.That(callsBeforeInstance, Is.EqualTo(1), "the type was added before the instance");
            });
        }

        /// <summary>
        /// The callback of an earlier item can revoke the permission a type was validated with, so
        /// the type is validated again after the items it waits for.
        /// </summary>
        [Test]
        public async Task AddedTypeIsAuthorizedAfterTheItemsBeforeItAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            AddNodesItem type = Harness.AddNode(harness.A, "object-p", harness.A, "type");
            type.NodeClass = NodeClass.ObjectType;
            type.TypeDefinition = ExpandedNodeId.Null;
            type.NodeAttributes = new ExtensionObject(new ObjectTypeAttributes());
            harness.A.AfterChange = () => harness.A.Revoked["object-p"] = true;

            ArrayOf<AddNodesResult> results = await harness.AddNodesAsync(
                Harness.AddNode(harness.A, "object-p", harness.A, "a1"), type).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadUserAccessDenied
                }));
                Assert.That(harness.A.Calls("AddNodes"), Is.EqualTo(new[] { new[] { 0 } }));
            });
        }

        /// <summary>
        /// The rollback of the first deletion restores the reference before the second item
        /// deletes it.
        /// </summary>
        [Test]
        public async Task OneSidedDeleteFollowsBidirectionalDeleteOfTheSameReferenceAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            harness.B.FailAt = "object-bad";
            NodeId source = harness.A.Node("object-1");
            NodeId target = harness.B.Node("object-bad");
            DeleteReferencesItem oneSided = Harness.DeleteReference(source, target);
            oneSided.DeleteBidirectional = false;

            ArrayOf<StatusCode> results = await harness.DeleteReferencesAsync(
                Harness.DeleteReference(source, target), oneSided).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.BadUnexpectedError, StatusCodes.Good
                }));
                Assert.That(harness.A.Calls("DeleteReferences"), Is.EqualTo(new[] { new[] { 0 }, new[] { 1 } }));
                Assert.That(harness.A.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls("DeleteReferences"), Is.EqualTo(new[] { new[] { 0 } }));
            });
        }

        /// <summary>
        /// A cancelled request ends even when the owner reported a result for every item: no
        /// other owner is called, and no reference keeps an end without the other one.
        /// </summary>
        /// <param name="service">The service.</param>
        /// <param name="ownerThrows">Whether the owner reports the cancellation.</param>
        [Test]
        public void CancellationAfterTheResultsOfAnOwnerEndsTheRequest(
            [Values("AddNodes", "DeleteNodes", "AddReferences", "DeleteReferences")] string service,
            [Values] bool ownerThrows)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            using var cancellation = new CancellationTokenSource();
            harness.A.AfterChange = () =>
            {
                harness.A.AfterChange = null;
                cancellation.Cancel();
                if (ownerThrows)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                }
            };

            Assert.That(
                () => harness.ChangeAsync(service, cancellation.Token),
                Throws.InstanceOf<OperationCanceledException>());

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Calls(service), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls(service), Is.Empty);
                if (service.EndsWith("References", StringComparison.Ordinal))
                {
                    string undo = service == "AddReferences" ? "DeleteReferences" : "AddReferences";
                    Assert.That(harness.A.Calls(undo), Is.EqualTo(new[] { new[] { 0 } }));
                }
            });
        }

        /// <summary>
        /// A cancellation during the last owner call ends the request as well. A reference that
        /// has both ends by then is kept.
        /// </summary>
        /// <param name="service">The service.</param>
        /// <param name="ownerFails">Whether the owner also fails, after it reported its results.</param>
        [Test]
        public void CancellationDuringTheLastOwnerCallEndsTheRequest(
            [Values("AddNodes", "DeleteNodes", "AddReferences", "DeleteReferences")] string service,
            [Values] bool ownerFails)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            using var cancellation = new CancellationTokenSource();
            harness.B.AfterChange = () =>
            {
                cancellation.Cancel();
                if (ownerFails)
                {
                    throw new InvalidOperationException("The owner failed.");
                }
            };

            Assert.That(
                () => harness.ChangeAsync(service, cancellation.Token),
                Throws.InstanceOf<OperationCanceledException>());

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Calls(service), Has.Length.EqualTo(1));
                Assert.That(harness.B.Calls(service), Has.Length.EqualTo(1));
                if (service.EndsWith("References", StringComparison.Ordinal))
                {
                    string undo = service == "AddReferences" ? "DeleteReferences" : "AddReferences";
                    Assert.That(harness.A.Calls(undo), Is.Empty);
                }
            });
        }

        [Test]
        public void CancellationDuringTheOnlyOwnerCallEndsTheRequest([Values] bool delete)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            using var cancellation = new CancellationTokenSource();
            harness.A.AfterChange = cancellation.Cancel;

            Assert.That(
                async () =>
                {
                    if (delete)
                    {
                        await harness.Master.DeleteNodesAsync(
                            harness.Client(RequestType.DeleteNodes),
                            [new DeleteNodesItem { NodeId = harness.A.Node("object-1") }],
                            cancellation.Token).ConfigureAwait(false);
                        return;
                    }
                    await harness.Master.AddNodesAsync(
                        harness.Client(RequestType.AddNodes),
                        [Harness.AddNode(harness.A, "object-p", harness.A, "a1")],
                        cancellation.Token).ConfigureAwait(false);
                },
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(harness.A.Calls(delete ? "DeleteNodes" : "AddNodes"), Has.Length.EqualTo(1));
        }

        /// <summary>
        /// The callback of an earlier item can revoke the permission a dependent item was
        /// validated with, so the item is validated again after the batch it depends on.
        /// </summary>
        /// <param name="delete">Whether references are deleted.</param>
        [Test]
        public async Task DependentReferenceIsAuthorizedAfterTheItemsBeforeItAsync([Values] bool delete)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            NodeId first = harness.A.Node("object-1");
            NodeId shared = harness.B.Node("object-1");
            NodeId last = harness.C.Node("object-1");
            harness.A.AfterChange = () => harness.B.Revoked["object-1"] = true;

            // the target of the first item is the source of the second one.
            ArrayOf<StatusCode> results = delete
                ? await harness.DeleteReferencesAsync(
                    Harness.DeleteReference(first, shared), Harness.DeleteReference(shared, last)).ConfigureAwait(false)
                : await harness.AddReferencesAsync(
                    Harness.AddReference(first, shared), Harness.AddReference(shared, last)).ConfigureAwait(false);

            string service = delete ? "DeleteReferences" : "AddReferences";
            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadUserAccessDenied
                }));
                Assert.That(harness.A.Calls(service), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls(service), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls(service), Is.Empty);
            });
        }

        /// <summary>
        /// The callback of an earlier item can grant the permission a later item needs, so an item
        /// is refused only after the items before it took effect.
        /// </summary>
        /// <param name="delete">Whether references are deleted.</param>
        [Test]
        public async Task ReferenceIsRefusedOnlyAfterTheItemsBeforeItAsync([Values] bool delete)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            NodeId first = harness.A.Node("object-1");
            NodeId second = harness.A.Node("object-2");
            NodeId granted = harness.B.Node("object-1");
            NodeId revoked = harness.B.Node("object-2");
            NodeId target = harness.C.Node("object-1");
            harness.B.Revoked["object-1"] = true;
            harness.B.Revoked["object-2"] = true;
            harness.A.AfterChange = () => harness.B.Revoked.TryRemove("object-1", out _);

            // no item shares a node with an item before it, apart from the target.
            ArrayOf<StatusCode> results = delete
                ? await harness.DeleteReferencesAsync(
                    Harness.DeleteReference(first, target),
                    Harness.DeleteReference(granted, target),
                    Harness.DeleteReference(revoked, target),
                    Harness.DeleteReference(second, target)).ConfigureAwait(false)
                : await harness.AddReferencesAsync(
                    Harness.AddReference(first, target),
                    Harness.AddReference(granted, target),
                    Harness.AddReference(revoked, target),
                    Harness.AddReference(second, target)).ConfigureAwait(false);

            string service = delete ? "DeleteReferences" : "AddReferences";
            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.Good, StatusCodes.BadUserAccessDenied, StatusCodes.Good
                }));
                Assert.That(harness.B.Calls(service), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.A.Calls(service), Is.EqualTo(new[] { new[] { 0 }, new[] { 3 } }));
            });
        }

        /// <summary>
        /// The data model allows one type definition, so the second one is checked after the
        /// owner added the first one, and the reference after them is added in its own call.
        /// </summary>
        [Test]
        public async Task ConstrainedReferencesOfOneSourceAreAddedInRequestOrderAsync()
        {
            using var harness = new Harness();
            using var sequential = new Harness();
            ArrayOf<StatusCode> results = await harness.AddReferencesAsync(Prepare(harness)).ConfigureAwait(false);
            var expected = new List<StatusCode>();
            foreach (AddReferencesItem item in Prepare(sequential))
            {
                expected.AddRange(Items(await sequential.AddReferencesAsync(item).ConfigureAwait(false)));
            }

            Assert.Multiple(() =>
            {
                Assert.That(expected, Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadReferenceNotAllowed, StatusCodes.Good
                }));
                Assert.That(Items(results), Is.EqualTo(expected));
                Assert.That(harness.A.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0 }, new[] { 2 } }));
                Assert.That(harness.B.Calls("AddReferences"), Is.EqualTo(new[] { new[] { 0 }, new[] { 2 } }));
            });

            static AddReferencesItem[] Prepare(Harness harness)
            {
                harness.AllowNodeManagement();
                harness.A.KeepReferences("object-1");
                NodeId source = harness.A.Node("object-1");
                return
                [
                    TypeDefinition(source, harness.B.Node(FakeOwner.TypePrefix + "1")),
                    TypeDefinition(source, harness.B.Node(FakeOwner.TypePrefix + "2")),
                    Harness.AddReference(source, harness.B.Node("object-2"))
                ];
            }
        }

        /// <summary>
        /// A type definition that is accepted only after the items before it still restricts the
        /// items after it.
        /// </summary>
        [Test]
        public async Task TypeDefinitionAcceptedAfterTheItemsBeforeItAllowsNoSecondOneAsync()
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            harness.A.KeepReferences("object-1");
            harness.A.Revoked["object-1"] = true;
            harness.C.AfterChange = () => harness.A.Revoked.TryRemove("object-1", out _);
            NodeId source = harness.A.Node("object-1");

            ArrayOf<StatusCode> results = await harness.AddReferencesAsync(
                Harness.AddReference(harness.C.Node("object-1"), harness.C.Node("object-2")),
                TypeDefinition(source, harness.B.Node(FakeOwner.TypePrefix + "1")),
                TypeDefinition(source, harness.B.Node(FakeOwner.TypePrefix + "2"))).ConfigureAwait(false);

            Assert.That(Items(results), Is.EqualTo(new StatusCode[]
            {
                StatusCodes.Good, StatusCodes.Good, StatusCodes.BadReferenceNotAllowed
            }));
        }

        private static AddReferencesItem TypeDefinition(NodeId source, NodeId target)
        {
            AddReferencesItem item = Harness.AddReference(source, target);
            item.ReferenceTypeId = ReferenceTypeIds.HasTypeDefinition;
            item.TargetNodeClass = NodeClass.ObjectType;
            return item;
        }

        [Test]
        public async Task ReferencesOfOneSourceInBothDirectionsAreChangedInRequestOrderAsync([Values] bool delete)
        {
            using var harness = new Harness();
            using var sequential = new Harness();
            harness.AllowNodeManagement();
            sequential.AllowNodeManagement();
            harness.B.FailAt = sequential.B.FailAt = "object-bad";

            ArrayOf<StatusCode> results = await ChangeAsync(harness, 0, 1, 2).ConfigureAwait(false);
            var expected = new List<StatusCode>();
            for (int ii = 0; ii < 3; ii++)
            {
                expected.AddRange(Items(await ChangeAsync(sequential, ii).ConfigureAwait(false)));
            }

            string service = delete ? "DeleteReferences" : "AddReferences";
            Assert.Multiple(() =>
            {
                Assert.That(expected, Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadUnexpectedError, StatusCodes.Good
                }));
                Assert.That(Items(results), Is.EqualTo(expected));
                Assert.That(harness.A.Calls(service), Is.EqualTo(new[] { new[] { 0 }, new[] { 1 }, new[] { 2 } }));
                Assert.That(harness.B.Calls(service), Is.EqualTo(new[] { new[] { 0 }, new[] { 1 }, new[] { 2 } }));
            });

            Task<ArrayOf<StatusCode>> ChangeAsync(Harness target, params int[] indexes)
            {
                NodeId source = target.A.Node("object-1");
                NodeId[] targets = [target.B.Node("object-1"), target.B.Node("object-bad"), target.B.Node("object-3")];
                if (delete)
                {
                    return target.DeleteReferencesAsync([.. indexes.Select(index =>
                    {
                        DeleteReferencesItem item = Harness.DeleteReference(source, targets[index]);
                        item.IsForward = index != 1;
                        return item;
                    })]);
                }
                return target.AddReferencesAsync([.. indexes.Select(index =>
                {
                    AddReferencesItem item = Harness.AddReference(source, targets[index]);
                    item.IsForward = index != 1;
                    return item;
                })]);
            }
        }

        /// <summary>
        /// The changes of an owner are visible when it returns, so cached verdicts are retired before
        /// the next owner is called.
        /// </summary>
        [Test]
        public async Task ChangedNodesRetireCachedVerdictsBeforeTheNextOwnerIsCalledAsync([Values] bool delete)
        {
            using var harness = new Harness();
            harness.AllowNodeManagement();
            long afterFirst = 0;
            long beforeSecond = 0;
            harness.A.AfterChange = () => afterFirst = NodeState.AddressSpaceVersion;
            harness.B.BeforeService = () =>
            {
                beforeSecond = NodeState.AddressSpaceVersion;
                return Task.CompletedTask;
            };

            await harness.ChangeAsync(delete ? "DeleteNodes" : "AddNodes", CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(afterFirst, Is.Not.Zero);
            Assert.That(beforeSecond, Is.GreaterThan(afterFirst));
        }

        /// <summary>
        /// Two items of one call get a context each. The one of the first item grants nothing while the
        /// second item runs, and an item cannot borrow while the call does.
        /// </summary>
        [Test]
        public async Task EveryItemOfACallHasItsOwnPermitAsync([Values] bool delete)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using MonitoredItemQueueFactory disposableQueues = queues;
            using CancellingNodeManager manager = CreateCancellingNodeManager(server);
            using var request = new OperationContext(
                new RequestHeader(), null, RequestType.AddNodes, RequestLifetime.None);
            const NodeManagerAdmissionCapability capability = NodeManagerAdmissionCapability.AddressSpaceMutation;
            var call = new NodeManagerCallbackPermit(capability, hostId: Guid.NewGuid());
            using var context = new OperationContext(request, call);
            var permits = new List<NodeManagerCallbackPermit>();
            manager.ItemCalled = itemContext =>
            {
                NodeManagerCallbackPermit permit = itemContext.Execution.NodeManagerCallbackPermit!;
                Assert.That(permit, Is.Not.SameAs(call));
                Assert.That(permit.HostId, Is.EqualTo(call.HostId));
                Assert.That(permit.IsActive, Is.True);
                foreach (NodeManagerCallbackPermit earlier in permits)
                {
                    Assert.That(earlier, Is.Not.SameAs(permit));
                    Assert.That(earlier.IsActive, Is.False);
                    Assert.That(earlier.Previous, Is.Null);
                    Assert.That(earlier.TryBorrow(capability), Is.Null);
                }
                using (NodeManagerCallbackPermit.Borrow? borrow = permit.TryBorrow(capability))
                {
                    Assert.That(borrow, Is.Not.Null);
                    Assert.That(call.TryBorrow(capability), Is.Null);
                }
                using (NodeManagerCallbackPermit.Borrow? borrow = call.TryBorrow(capability))
                {
                    Assert.That(borrow, Is.Not.Null);
                    Assert.That(permit.TryBorrow(capability), Is.Null);
                }
                permits.Add(permit);
            };

            if (delete)
            {
                await manager.DeleteNodesAsync(context, new DeleteNodeOperation[]
                {
                    new(Change(0, new DeleteNodesItem())), new(Change(1, new DeleteNodesItem()))
                }).ConfigureAwait(false);
            }
            else
            {
                await manager.AddNodesAsync(context, new AddNodeOperation[]
                {
                    new(Change(0, new AddNodesItem())), new(Change(1, new AddNodesItem()))
                }).ConfigureAwait(false);
            }

            Assert.That(permits, Has.Count.EqualTo(2));
            Assert.That(call.IsActive, Is.True);
            await call.DisposeAsync().ConfigureAwait(false);

            NodeManagementChange<TItem> Change<TItem>(int index, TItem item)
            {
                return new NodeManagementChange<TItem>(
                    index, item, manager, handle: null, StatusCodes.BadNotSupported);
            }
        }

        [Test]
        public async Task DefaultAddNodesKeepsTheResultOfAnAddedNodeAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using MonitoredItemQueueFactory disposableQueues = queues;
            using CancellingNodeManager manager = CreateCancellingNodeManager(server);
            manager.Result = StatusCodes.UncertainInitialValue;
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.AddNodes, RequestLifetime.None);
            var change = new NodeManagementChange<AddNodesItem>(
                0, new AddNodesItem(), manager, handle: null, StatusCodes.BadNotSupported);

            await manager.AddNodesAsync(context, new AddNodeOperation[] { new(change) }).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(change.Succeeded, Is.True);
                Assert.That(change.Result.StatusCode, Is.EqualTo(StatusCodes.UncertainInitialValue));
                Assert.That(change.AddedNodeId, Is.EqualTo(new NodeId(1)));
            });
        }

        [Test]
        public void DefaultEventSubscriptionStopsAtTheItemThatIsCancelled([Values] bool allEvents)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using MonitoredItemQueueFactory disposableQueues = queues;
            using CancellingNodeManager manager = CreateCancellingNodeManager(server);
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
            EventSubscriptionOperation[] operations = [.. Enumerable.Range(0, 3).Select(index =>
                new EventSubscriptionOperation(new EventSubscriptionChange(
                    index,
                    manager,
                    allEvents ? null : new NodeHandle(),
                    1,
                    new Mock<IEventMonitoredItem>().Object,
                    unsubscribe: false)))];

            Task task = manager.SubscribeToEventsAsync(context, operations, manager.Cancellation.Token).AsTask();

            Assert.That(() => task, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(manager.Changes, Is.EqualTo(1));
        }

        [Test]
        public void DefaultNodeManagementStopsAtTheItemThatIsCancelled(
            [Values("AddNodes", "DeleteNodes", "AddReferences", "DeleteReferences")] string service)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using MonitoredItemQueueFactory disposableQueues = queues;
            using CancellingNodeManager manager = CreateCancellingNodeManager(server);
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.AddNodes, RequestLifetime.None);
            CancellationToken token = manager.Cancellation.Token;

            ValueTask call = service switch
            {
                "AddNodes" => manager.AddNodesAsync(
                    context, Operations(new AddNodesItem(), change => new AddNodeOperation(change)), token),
                "DeleteNodes" => manager.DeleteNodesAsync(
                    context, Operations(new DeleteNodesItem(), change => new DeleteNodeOperation(change)), token),
                "AddReferences" => manager.AddReferencesAsync(
                    context, Operations(new AddReferencesItem(), change => new AddReferenceOperation(change)), token),
                _ => manager.DeleteReferencesAsync(
                    context, Operations(new DeleteReferencesItem(), change => new DeleteReferenceOperation(change)), token)
            };
            Task task = call.AsTask();

            Assert.That(() => task, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(manager.Changes, Is.EqualTo(1));

            ReadOnlyMemory<TOperation> Operations<TItem, TOperation>(
                TItem item, Func<NodeManagementChange<TItem>, TOperation> create)
            {
                return Enumerable.Range(0, 3).Select(index => create(new NodeManagementChange<TItem>(
                    index, item, manager, handle: null, StatusCodes.BadNotSupported))).ToArray();
            }
        }

        private static CancellingNodeManager CreateCancellingNodeManager(Mock<IServerInternal> server)
        {
            return new CancellingNodeManager(
                server.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                NullLogger.Instance,
                "urn:route-once:cancelling");
        }

        /// <summary>
        /// A node manager whose first change cancels the request and succeeds.
        /// </summary>
        private sealed class CancellingNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            params string[] namespaceUris)
            : TestableAsyncCustomNodeManager(server, configuration, logger, namespaceUris)
        {
            public CancellationTokenSource Cancellation { get; } = new();

            public int Changes { get; private set; }

            public ServiceResult Result { get; set; } = ServiceResult.Good;

            /// <summary>
            /// Called with the context of every item of a node management call.
            /// </summary>
            public Action<OperationContext>? ItemCalled { get; set; }

            public override ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
                OperationContext context, AddNodesItem item, CancellationToken cancellationToken = default)
            {
                ItemCalled?.Invoke(context);
                return new ValueTask<(ServiceResult, NodeId)>((Record(), new NodeId(1)));
            }

            public override ValueTask<ServiceResult> SubscribeToEventsAsync(
                OperationContext context,
                NodeHandle sourceId,
                uint subscriptionId,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<ServiceResult>(Record());
            }

            public override ValueTask<ServiceResult> SubscribeToAllEventsAsync(
                OperationContext context,
                uint subscriptionId,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                AllEventsBinding? binding,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<ServiceResult>(Record());
            }

            public override ValueTask<ServiceResult> DeleteNodeAsync(
                OperationContext context, DeleteNodesItem item, CancellationToken cancellationToken = default)
            {
                ItemCalled?.Invoke(context);
                return new ValueTask<ServiceResult>(Record());
            }

            public override ValueTask<ServiceResult> AddReferenceAsync(
                OperationContext context, AddReferencesItem item, CancellationToken cancellationToken = default)
            {
                return new ValueTask<ServiceResult>(Record());
            }

            public override ValueTask<ServiceResult> DeleteReferenceAsync(
                OperationContext context, DeleteReferencesItem item, CancellationToken cancellationToken = default)
            {
                return new ValueTask<ServiceResult>(Record());
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Cancellation.Dispose();
                }
                base.Dispose(disposing);
            }

            private ServiceResult Record()
            {
                Changes++;
                Cancellation.Cancel();
                return Result;
            }
        }

        private sealed partial class Harness
        {
            /// <summary>
            /// Calls a service with one change of the first owner and one of the second.
            /// </summary>
            public async Task ChangeAsync(string service, CancellationToken cancellationToken)
            {
                NodeId first = A.Node("object-1");
                NodeId second = B.Node("object-1");
                switch (service)
                {
                    case "AddNodes":
                        await Master.AddNodesAsync(
                            Client(RequestType.AddNodes),
                            [AddNode(A, "object-p", A, "a1"), AddNode(A, "object-p", B, "b1")],
                            cancellationToken).ConfigureAwait(false);
                        break;
                    case "DeleteNodes":
                        await Master.DeleteNodesAsync(
                            Client(RequestType.DeleteNodes),
                            [new DeleteNodesItem { NodeId = first }, new DeleteNodesItem { NodeId = second }],
                            cancellationToken).ConfigureAwait(false);
                        break;
                    case "AddReferences":
                        await Master.AddReferencesAsync(
                            Client(RequestType.AddReferences), [AddReference(first, second)], cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    default:
                        await Master.DeleteReferencesAsync(
                            Client(RequestType.DeleteReferences), [DeleteReference(first, second)], cancellationToken)
                            .ConfigureAwait(false);
                        break;
                }
            }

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
                types.AddSubtype(ReferenceTypeIds.NonHierarchicalReferences, ReferenceTypeIds.References);
                types.AddSubtype(ReferenceTypeIds.HasTypeDefinition, ReferenceTypeIds.NonHierarchicalReferences);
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
            /// Runs after the owner reported the results of a node management call.
            /// </summary>
            public Action? AfterChange { get; set; }

            /// <summary>
            /// The name of the source node at which a reference call throws.
            /// </summary>
            public string? AbortAt { get; set; }

            /// <summary>
            /// The status a call aborts with.
            /// </summary>
            public StatusCode AbortStatus { get; set; }

            /// <summary>
            /// The names of the nodes that lost every permission except Browse.
            /// </summary>
            public ConcurrentDictionary<string, bool> Revoked { get; } = new();

            /// <summary>
            /// Makes a node unknown until it is added.
            /// </summary>
            public void SetMissing(string name)
            {
                m_missing[name] = true;
            }

            /// <summary>
            /// Routes a node as an in-memory node that keeps the references added to it.
            /// </summary>
            public void KeepReferences(string name)
            {
                m_nodes[name] = new BaseObjectState(null) { NodeId = Node(name) };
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
                        AfterChange?.Invoke();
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
                        AfterChange?.Invoke();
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
                            if (m_nodes.TryGetValue(Name(operation.Item.SourceNodeId), out NodeState? node))
                            {
                                node.AddReference(
                                    operation.Item.ReferenceTypeId,
                                    !operation.Item.IsForward,
                                    operation.Item.TargetNodeId);
                            }
                            operation.SetError(GetReferenceResult(operation.Item.SourceNodeId));
                        }
                        AfterChange?.Invoke();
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
                        AfterChange?.Invoke();
                    });
            }

            private ServiceResult GetReferenceResult(NodeId sourceId)
            {
                if (Name(sourceId).Equals(AbortAt, StringComparison.Ordinal))
                {
                    throw new ServiceResultException(AbortStatus);
                }
                return Name(sourceId).Equals(FailAt, StringComparison.Ordinal)
                    ? StatusCodes.BadUnexpectedError
                    : ServiceResult.Good;
            }

            private readonly ConcurrentDictionary<string, bool> m_missing = new(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, NodeState> m_nodes = new(StringComparer.Ordinal);
        }
    }
}
