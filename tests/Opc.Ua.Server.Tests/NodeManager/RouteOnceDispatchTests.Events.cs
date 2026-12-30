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
        public async Task EventItemsOfInterleavedOwnersAreSubscribedInOneCallPerOwnerAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.B.Node("object-1"),
                harness.A.Node("object-1"),
                harness.A.Node(Harness.DeniedObject),
                harness.B.Node("object-2")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.Good, StatusCodes.BadUserAccessDenied, StatusCodes.Good
                }));
                Assert.That(items.Select(item => item != null), Is.EqualTo(new[] { true, true, false, true }));
                Assert.That(harness.A.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0, 3 } }));
                Assert.That(harness.C.Calls("Subscribe"), Is.Empty);
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task RefusedEventItemIsReleasedAndTheOthersStaySubscribedAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.A.FailAt = "object-bad";

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.A.Node("object-bad"),
                harness.B.Node("object-1")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadServerNotConnected, StatusCodes.Good
                }));
                Assert.That(items[1], Is.Null);
                Assert.That(harness.A.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0, 1 } }));
                Assert.That(harness.A.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls("Unsubscribe"), Is.Empty);
                Assert.That(harness.Events!.GetMonitoredItems(), Has.Count.EqualTo(2));
            });
        }

        [Test]
        public async Task DeletedEventItemsAreReleasedInOneCallPerOwnerAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-1"),
                harness.A.Node("object-2")).ConfigureAwait(false);

            var errors = new ServiceResult[items.Length];
            await harness.Master.DeleteMonitoredItemsAsync(
                harness.Client(RequestType.DeleteMonitoredItems), 1, items, errors).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 0, 2 } }));
                Assert.That(harness.B.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.Events!.GetMonitoredItems(), Is.Empty);
            });
        }

        [Test]
        public async Task ConditionRefreshReachesOnlyTheOwnersOfTheItemsAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.B.Node("object-1"),
                harness.A.Node("object-1"),
                harness.B.Node("object-2")).ConfigureAwait(false);

            await harness.Master.ConditionRefreshAsync(
                harness.Client(RequestType.Call),
                [.. items.Cast<IEventMonitoredItem>()]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Refreshed, Is.EqualTo(new[] { "object-1" }));
                Assert.That(harness.B.Refreshed, Is.EqualTo(new[] { "object-1,object-2" }));
                Assert.That(harness.C.Refreshed, Is.Empty);
            });
        }

        /// <summary>
        /// The all-events change can suspend while the owners of the other items change, so the
        /// items before it take effect first. Its operations have the request index of the item.
        /// </summary>
        [Test]
        public async Task AllEventsItemKeepsItsRequestIndexAndFollowsTheItemsBeforeItAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.UseServerObject();
            var before = new ConcurrentQueue<(int Subscribed, int Unsubscribed)>();
            harness.C.BeforeService = () =>
            {
                before.Enqueue((harness.B.Calls("Subscribe").Length, harness.B.Calls("Unsubscribe").Length));
                return Task.CompletedTask;
            };

            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.B.Node("object-1"),
                ObjectIds.Server).ConfigureAwait(false);
            var modified = new ServiceResult[items.Length];
            await harness.Master.ModifyMonitoredItemsAsync(
                harness.Client(RequestType.ModifyMonitoredItems),
                TimestampsToReturn.Both,
                items,
                items.Select(item => new MonitoredItemModifyRequest
                {
                    MonitoredItemId = item.Id,
                    RequestedParameters = Harness.EventParameters()
                }).ToArray().ToArrayOf(),
                modified,
                new MonitoringFilterResult[items.Length]).ConfigureAwait(false);
            var deleted = new ServiceResult[items.Length];
            await harness.Master.DeleteMonitoredItemsAsync(
                harness.Client(RequestType.DeleteMonitoredItems), 1, items, deleted).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(modified.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(deleted.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.C.Calls("SubscribeAll"), Is.EqualTo(new[] { new[] { 1 }, new[] { 1 } }));
                Assert.That(harness.C.Calls("UnsubscribeAll"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(before, Is.EqualTo(new[] { (1, 0), (2, 0), (2, 1) }));
            });
        }

        /// <summary>
        /// A node manager gets a refresh of an item on the Server object once it subscribed the
        /// item, and also while the item is subscribed again.
        /// </summary>
        [Test]
        public async Task ConditionRefreshWaitsForTheFirstSubscriptionToAllEventsAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.UseServerObject();
            harness.C.BeforeService = RefreshAsync;

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(ObjectIds.Server)
                .ConfigureAwait(false);
            int whileSubscribing = harness.C.Refreshed.Length;
            harness.C.BeforeService = null;
            await RefreshAsync().ConfigureAwait(false);
            int afterwards = harness.C.Refreshed.Length;

            harness.C.BeforeService = RefreshAsync;
            var modified = new ServiceResult[1];
            await harness.Master.ModifyMonitoredItemsAsync(
                harness.Client(RequestType.ModifyMonitoredItems),
                TimestampsToReturn.Both,
                items,
                new[]
                {
                    new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = items[0].Id,
                        RequestedParameters = Harness.EventParameters()
                    }
                }.ToArrayOf(),
                modified,
                new MonitoringFilterResult[1]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(modified[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.C.Calls("SubscribeAll"), Has.Length.EqualTo(2));
                Assert.That(whileSubscribing, Is.Zero, "refreshed before the item was subscribed");
                Assert.That(afterwards, Is.EqualTo(1));
                Assert.That(harness.C.Refreshed, Has.Length.EqualTo(2), "not refreshed while subscribed again");
            });

            async Task RefreshAsync()
            {
                await harness.Master.ConditionRefreshAsync(
                    harness.Client(RequestType.Call),
                    [.. harness.Events!.GetMonitoredItems()]).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The callback of one owner can replace the node manager of a later item. The item is
        /// then subscribed at its new owner only, whether or not the replaced one was already called.
        /// </summary>
        /// <param name="whileCalled">Whether the owner is replaced during its own call.</param>
        [Test]
        public async Task ModifiedEventItemFollowsItsReplacedOwnerAsync([Values] bool whileCalled)
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-1")).ConfigureAwait(false);
            FakeOwner trigger = whileCalled ? harness.B : harness.A;
            trigger.BeforeService = () =>
            {
                trigger.BeforeService = null;
                harness.MoveToC(items[1]);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ModifyEventItemsAsync(items).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0 }, new[] { 0 } }));
                Assert.That(harness.B.Calls("Subscribe"), Has.Length.EqualTo(whileCalled ? 2 : 1));
                Assert.That(harness.B.Calls("Unsubscribe"), Has.Length.EqualTo(whileCalled ? 1 : 0));
                Assert.That(harness.C.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.C.Calls("Unsubscribe"), Is.Empty);
                Assert.That(items.Select(item => item.ClientHandle), Is.EqualTo(new uint[] { 100, 101 }));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// A new item whose source is replaced while the request runs is subscribed at its new
        /// owner only.
        /// </summary>
        /// <param name="whileCalled">Whether the owner is replaced during its own call.</param>
        [Test]
        public async Task CreatedEventItemFollowsItsReplacedOwnerAsync([Values] bool whileCalled)
        {
            using var harness = new Harness();
            harness.UseEvents();
            FakeOwner trigger = whileCalled ? harness.B : harness.A;
            trigger.BeforeService = () =>
            {
                trigger.BeforeService = null;
                harness.MoveToC(harness.Events!.GetMonitoredItems()
                    .Single(item => ReferenceEquals(item.NodeManager, harness.B.Object)));
                return Task.CompletedTask;
            };

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-1")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(items, Has.None.Null);
                Assert.That(harness.B.Calls("Subscribe"), Has.Length.EqualTo(whileCalled ? 1 : 0));
                Assert.That(harness.B.Calls("Unsubscribe"), Has.Length.EqualTo(whileCalled ? 1 : 0));
                Assert.That(harness.C.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.C.Calls("Unsubscribe"), Is.Empty);
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// An item whose creation is cancelled while it moves to another owner is not left behind.
        /// </summary>
        [Test]
        public async Task CancelledMoveOfCreatedEventItemLeavesNothingBehindAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            using var cancellation = new CancellationTokenSource();
            harness.B.BeforeService = () =>
            {
                harness.B.BeforeService = null;
                harness.MoveToC(harness.Events!.GetMonitoredItems().Single());
                cancellation.Cancel();
                return Task.CompletedTask;
            };

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                cancellation.Token, harness.B.Node("object-1")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
                Assert.That(items[0], Is.Null);
                Assert.That(harness.B.Calls("Unsubscribe"), Has.Length.EqualTo(1));
                Assert.That(harness.C.Calls("Subscribe"), Is.Empty);
                Assert.That(harness.Events!.GetMonitoredItems(), Is.Empty);
            });
        }

        /// <summary>
        /// A deleted item whose source is replaced while the request runs is released at its new owner.
        /// </summary>
        /// <param name="whileCalled">Whether the owner is replaced during its own call.</param>
        [Test]
        public async Task DeletedEventItemIsReleasedAtItsReplacedOwnerAsync([Values] bool whileCalled)
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-1")).ConfigureAwait(false);
            FakeOwner trigger = whileCalled ? harness.B : harness.A;
            harness.B.ReleaseResult = StatusCodes.BadNodeIdUnknown;
            trigger.BeforeService = () =>
            {
                trigger.BeforeService = null;
                harness.MoveToC(items[1]);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.DeleteEventItemsAsync(items).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.B.Calls("Unsubscribe"), Has.Length.EqualTo(whileCalled ? 1 : 0));
                Assert.That(harness.C.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// The deletion of an item succeeds when its node is deleted while the request runs. While
        /// the item has its source, an error of the owner is reported.
        /// </summary>
        /// <param name="sourceLost">Whether the item loses its source.</param>
        [Test]
        public async Task DeletedEventItemThatLostItsSourceSucceedsAsync([Values] bool sourceLost)
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(harness.A.Node("object-1"))
                .ConfigureAwait(false);
            harness.A.ReleaseResult = StatusCodes.BadNodeIdUnknown;
            harness.A.BeforeService = () =>
            {
                IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(items[0]);
                Assert.That(!sourceLost || binding.TryClearSource(binding.SourceRevision), Is.True);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.DeleteEventItemsAsync(items).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    errors[0].StatusCode,
                    Is.EqualTo(sourceLost ? StatusCodes.Good : StatusCodes.BadNodeIdUnknown));
                Assert.That(harness.A.Calls("Unsubscribe"), Has.Length.EqualTo(1));
            });
        }

        /// <summary>
        /// An item whose source is replaced during a refresh is refreshed at its new owner. The
        /// replaced owner never gets the handle of another node manager.
        /// </summary>
        /// <param name="whileCalled">Whether the owner is replaced during its own call.</param>
        [Test]
        public async Task ConditionRefreshFollowsAReplacedOwnerAsync([Values] bool whileCalled)
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-2")).ConfigureAwait(false);
            FakeOwner trigger = whileCalled ? harness.B : harness.A;
            trigger.BeforeRefresh = () =>
            {
                trigger.BeforeRefresh = null;
                harness.MoveToC(items[1]);
            };

            await harness.Master.ConditionRefreshAsync(
                harness.Client(RequestType.Call),
                [.. items.Cast<IEventMonitoredItem>()]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Refreshed, Is.EqualTo(new[] { "object-1" }));
                Assert.That(harness.B.Refreshed, Is.EqualTo(whileCalled ? new[] { "object-2" } : []));
                Assert.That(harness.C.Refreshed, Is.EqualTo(new[] { "object-1" }));
            });
        }

        /// <summary>
        /// The callback of a later owner can replace the source of an item that was refreshed
        /// already. The item is then refreshed at its new owner too.
        /// </summary>
        /// <param name="whileRetried">Whether the source is replaced while another moved item is refreshed.</param>
        [Test]
        public async Task ConditionRefreshFollowsAnItemRefreshedBeforeAsync([Values] bool whileRetried)
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-2")).ConfigureAwait(false);
            harness.B.BeforeRefresh = () =>
            {
                harness.B.BeforeRefresh = null;
                harness.MoveToC(items[whileRetried ? 1 : 0]);
            };
            harness.C.BeforeRefresh = () =>
            {
                harness.C.BeforeRefresh = null;
                if (whileRetried)
                {
                    harness.MoveToC(items[0]);
                }
            };

            await harness.Master.ConditionRefreshAsync(
                harness.Client(RequestType.Call),
                [.. items.Cast<IEventMonitoredItem>()]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Refreshed, Is.EqualTo(new[] { "object-1" }));
                Assert.That(harness.B.Refreshed, Is.EqualTo(new[] { "object-2" }));
                Assert.That(
                    harness.C.Refreshed,
                    Is.EqualTo(whileRetried ? new[] { "object-1", "object-1" } : ["object-1"]));
            });
        }

        /// <summary>
        /// Items of other implementations can compare equal. One that moved is refreshed at its new
        /// owner although an equal one kept its source.
        /// </summary>
        [Test]
        public async Task ConditionRefreshTellsEqualItemsApartAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            IAsyncNodeManager owner = harness.A.Object;
            var handle = new NodeHandle { NodeId = harness.A.Node("object-1") };
            var moved = new Mock<IEventMonitoredItem>();
            moved.SetupGet(item => item.NodeManager).Returns(() => owner);
            moved.SetupGet(item => item.ManagerHandle).Returns(() => handle);
            var stable = new Mock<IEventMonitoredItem>();
            stable.SetupGet(item => item.NodeManager).Returns(harness.A.Object);
            stable.SetupGet(item => item.ManagerHandle).Returns(
                new NodeHandle { NodeId = harness.A.Node("object-2") });
            foreach (Mock<IEventMonitoredItem> mock in new[] { moved, stable })
            {
                mock.Setup(item => item.Equals(It.IsAny<object>())).Returns(true);
                mock.Setup(item => item.GetHashCode()).Returns(1);
            }
            Assert.That(moved.Object, Is.EqualTo(stable.Object));
            harness.A.BeforeRefresh = () =>
            {
                owner = harness.C.Object;
                handle = new NodeHandle { NodeId = harness.C.Node("object-1") };
            };

            await harness.Master.ConditionRefreshAsync(
                harness.Client(RequestType.Call), [moved.Object, stable.Object]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.A.Refreshed, Is.EqualTo(new[] { "object-1,object-2" }));
                Assert.That(harness.C.Refreshed, Is.EqualTo(new[] { "object-1" }));
            });
        }

        /// <summary>
        /// An item can move to a node manager that was added after the request started. When that
        /// one is removed during its callback, it is not disposed before the request is done with it.
        /// </summary>
        /// <param name="requestType">The service that calls the node manager.</param>
        [Test]
        public async Task AddedOwnerIsHeldUntilTheRequestIsDoneAsync(
            [Values(
                RequestType.CreateMonitoredItems,
                RequestType.ModifyMonitoredItems,
                RequestType.DeleteMonitoredItems)]
            RequestType requestType)
        {
            var routing = new NodeManagerRoutingTable();
            using var harness = new Harness(routing);
            harness.UseEvents();
            NodeManagerGeneration? generation = null;
            var held = new ConcurrentQueue<bool>();

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(requestType, item =>
            {
                routing.Add(harness.C.Object, [harness.C.NamespaceIndex]);
                generation = routing.GetGeneration(harness.C.Object);
                harness.C.BeforeService = () =>
                {
                    if (held.IsEmpty)
                    {
                        Harness.MoveTo(harness.B, item);
                        routing.Remove(harness.C.Object);
                    }
                    held.Enqueue(!generation.Gate.WaitForDrainAsync().IsCompleted);
                    return Task.CompletedTask;
                };
                harness.MoveToC(item);
            }).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(held, Has.Count.EqualTo(requestType == RequestType.DeleteMonitoredItems ? 1 : 2));
                Assert.That(held, Is.All.True, "the owner could be disposed during its callback");
                Assert.That(harness.C.Calls("Unsubscribe"), Has.Length.EqualTo(1));
                Assert.That(generation!.Gate.ActiveCount, Is.Zero);
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// A node manager that was added after the request started and is removed before it gets the
        /// moved item is not called: it can be disposed at any time.
        /// </summary>
        /// <param name="requestType">The service that would call the node manager.</param>
        [Test]
        public async Task RemovedOwnerDoesNotGetMovedItemsAsync(
            [Values(
                RequestType.CreateMonitoredItems,
                RequestType.ModifyMonitoredItems,
                RequestType.DeleteMonitoredItems)]
            RequestType requestType)
        {
            var routing = new NodeManagerRoutingTable();
            using var harness = new Harness(routing);
            harness.UseEvents();

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(requestType, item =>
            {
                routing.Add(harness.C.Object, [harness.C.NamespaceIndex]);
                harness.MoveToC(item);
                routing.Remove(harness.C.Object);
            }).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    errors[1].StatusCode,
                    Is.EqualTo(requestType == RequestType.DeleteMonitoredItems
                        ? StatusCodes.Good
                        : StatusCodes.BadInvalidState));
                Assert.That(harness.C.Calls("Subscribe"), Is.Empty);
                Assert.That(harness.C.Calls("Unsubscribe"), Is.Empty);
            });
        }

        /// <summary>
        /// The callback of an item before the Server item can revoke the permission for that one.
        /// </summary>
        [Test]
        public async Task ServerItemIsAuthorizedAfterTheItemsBeforeItAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.UseServerObject();
            harness.B.BeforeService = () =>
            {
                // the name of a numeric node id is empty.
                harness.A.Revoked[string.Empty] = true;
                return Task.CompletedTask;
            };

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.B.Node("object-1"), ObjectIds.Server).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(items[1], Is.Null);
                Assert.That(harness.C.Calls("SubscribeAll"), Is.Empty);
            });
        }

        /// <summary>
        /// An item whose source is replaced in every call ends with an error, not in a loop.
        /// </summary>
        [Test]
        public async Task ModifiedEventItemWithoutStableSourceFailsAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(harness.A.Node("object-1"))
                .ConfigureAwait(false);
            harness.A.BeforeService = () =>
            {
                IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(items[0]);
                binding.TryBindSource(
                    binding.SourceRevision,
                    harness.A.Object,
                    new NodeHandle { NodeId = harness.A.Node("object-1") },
                    out _);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ModifyEventItemsAsync(items).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(harness.A.Calls("Subscribe"), Has.Length.EqualTo(4));
                Assert.That(harness.A.Calls("Unsubscribe"), Is.Empty);
                Assert.That(items[0].ClientHandle, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// The callback for a moved item can move an item whose own call was already done. That
        /// one follows its source as well.
        /// </summary>
        /// <param name="requestType">The service to call.</param>
        [Test]
        public async Task CompletedEventItemFollowsItsSourceWhenARetryMovesItAsync(
            [Values(
                RequestType.CreateMonitoredItems,
                RequestType.ModifyMonitoredItems,
                RequestType.DeleteMonitoredItems)] RequestType requestType)
        {
            using var harness = new Harness();
            harness.UseEvents();
            (IMonitoredItem First, IMonitoredItem Second) items = (null!, null!);
            harness.C.BeforeService = () =>
            {
                harness.C.BeforeService = null;
                harness.MoveToC(items.First);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(
                requestType,
                (first, second) =>
                {
                    items = (first, second);
                    harness.MoveToC(second);
                }).ConfigureAwait(false);

            string service = requestType == RequestType.DeleteMonitoredItems ? "Unsubscribe" : "Subscribe";
            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls(service), Is.EqualTo(new[] { new[] { 1 }, new[] { 0 } }));
                Assert.That(items.First.NodeManager, Is.SameAs(harness.C.Object));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// The release of an item that lost its source can move an item whose own call was already
        /// done, although no other item has to be passed to an owner again.
        /// </summary>
        /// <param name="requestType">The service to call.</param>
        [Test]
        public async Task CompletedEventItemFollowsItsSourceWhenAReleaseMovesItAsync(
            [Values(RequestType.CreateMonitoredItems, RequestType.ModifyMonitoredItems)] RequestType requestType)
        {
            using var harness = new Harness();
            harness.UseEvents();

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(
                requestType,
                (first, second) => harness.B.BeforeService = () =>
                {
                    // the item of this owner loses its source while it is subscribed.
                    IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(second);
                    Assert.That(binding.TryClearSource(binding.SourceRevision), Is.True);
                    harness.B.BeforeService = () =>
                    {
                        harness.B.BeforeService = null;
                        harness.MoveToC(first);
                        return Task.CompletedTask;
                    };
                    return Task.CompletedTask;
                }).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls("Unsubscribe"), Is.Empty);
            });
        }

        /// <summary>
        /// The release of a refused new item can move an item that was subscribed before. That one
        /// follows its source, and is released as well when its new owner refuses it.
        /// </summary>
        /// <param name="refusedAgain">Whether the new owner refuses the moved item.</param>
        [Test]
        public async Task CreatedEventItemFollowsItsSourceWhenTheReleaseOfARefusedItemMovesItAsync(
            [Values] bool refusedAgain)
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.B.FailAt = "object-bad";
            harness.C.FailAt = refusedAgain ? "object-1" : string.Empty;
            harness.B.BeforeService = () =>
            {
                harness.B.BeforeService = () =>
                {
                    harness.B.BeforeService = null;
                    harness.MoveToC(harness.Events!.GetMonitoredItems().Single());
                    return Task.CompletedTask;
                };
                return Task.CompletedTask;
            };

            (ServiceResult[] errors, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-bad")).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    errors[0].StatusCode,
                    Is.EqualTo(refusedAgain ? StatusCodes.BadServerNotConnected : StatusCodes.Good));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.BadServerNotConnected));
                Assert.That(items[0], refusedAgain ? Is.Null : Is.Not.Null);
                Assert.That(items[1], Is.Null);
                Assert.That(harness.A.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.C.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls("Unsubscribe"), Has.Length.EqualTo(refusedAgain ? 1 : 0));
                Assert.That(harness.Events!.GetMonitoredItems(), Has.Count.EqualTo(refusedAgain ? 0 : 1));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// The callback of an item on the Server object can move an item before it that was done
        /// already. That one follows its source, and reports the error when its new owner refuses it.
        /// </summary>
        /// <param name="requestType">The service to call.</param>
        /// <param name="refused">Whether the new owner refuses the moved item.</param>
        [Test]
        public async Task EventItemFollowsItsSourceWhenALaterServerItemMovesItAsync(
            [Values(
                RequestType.CreateMonitoredItems,
                RequestType.ModifyMonitoredItems,
                RequestType.DeleteMonitoredItems)] RequestType requestType,
            [Values] bool refused)
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.UseServerObject();
            NodeId[] nodeIds = [harness.B.Node("object-1"), ObjectIds.Server];
            IMonitoredItem[] items = [];
            if (requestType != RequestType.CreateMonitoredItems)
            {
                (_, items) = await harness.CreateEventItemsAsync(nodeIds).ConfigureAwait(false);
            }
            int subscribed = harness.B.Calls("Subscribe").Length;
            harness.C.FailAt = refused ? "object-1" : string.Empty;
            harness.C.ReleaseResult = refused ? StatusCodes.BadServerNotConnected : StatusCodes.Good;
            harness.C.BeforeService = () =>
            {
                harness.C.BeforeService = null;
                harness.MoveToC(items.Length > 0
                    ? items[0]
                    : harness.Events!.GetMonitoredItems().Single(
                        item => ReferenceEquals(item.NodeManager, harness.B.Object)));
                return Task.CompletedTask;
            };

            ServiceResult[] errors;
            switch (requestType)
            {
                case RequestType.CreateMonitoredItems:
                    (errors, items) = await harness.CreateEventItemsAsync(nodeIds).ConfigureAwait(false);
                    Assert.That(items[0], refused ? Is.Null : Is.Not.Null);
                    break;
                case RequestType.ModifyMonitoredItems:
                    errors = await harness.ModifyEventItemsAsync(items).ConfigureAwait(false);
                    // a refused item keeps the parameters it had.
                    Assert.That(items[0].ClientHandle, Is.EqualTo(refused ? 1 : 100));
                    break;
                default:
                    errors = await harness.DeleteEventItemsAsync(items).ConfigureAwait(false);
                    break;
            }

            bool deletes = requestType == RequestType.DeleteMonitoredItems;
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsBad(errors[0]), Is.EqualTo(refused));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.B.Calls("Subscribe"), Has.Length.EqualTo(deletes ? subscribed : subscribed + 1));
                Assert.That(harness.B.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls(deletes ? "Unsubscribe" : "Subscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// A modification that is repeated for an item puts the one before it into effect, whose item
        /// a later callback can move.
        /// </summary>
        [Test]
        public async Task ModifiedEventItemFollowsItsSourceWhenALaterModificationMovesItAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-1")).ConfigureAwait(false);
            harness.B.BeforeService = () =>
            {
                harness.B.BeforeService = () =>
                {
                    harness.B.BeforeService = null;
                    harness.MoveToC(items[0]);
                    return Task.CompletedTask;
                };
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ModifyEventItemsAsync(items[0], items[1], items[1])
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.C.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(items[0].ClientHandle, Is.EqualTo(100));
            });
        }

        /// <summary>
        /// An owner that fails to release an item that left it is asked again. The item reports the
        /// failure when the owner does not release it in the end.
        /// </summary>
        /// <param name="requestType">The service to call.</param>
        /// <param name="recovers">Whether the owner releases the item when it is asked again.</param>
        [Test]
        public async Task FailedReleaseAtTheOwnerAnItemLeftIsRepeatedAsync(
            [Values(
                RequestType.CreateMonitoredItems,
                RequestType.ModifyMonitoredItems,
                RequestType.DeleteMonitoredItems)] RequestType requestType,
            [Values] bool recovers)
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.A.ReleaseResult = StatusCodes.BadServerNotConnected;

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(
                requestType,
                (first, _) =>
                {
                    harness.MoveToC(first);
                    int releases = 0;
                    harness.A.BeforeService = () =>
                    {
                        // the call that moves the item is the first release of a deleted item.
                        if (++releases == (requestType == RequestType.DeleteMonitoredItems ? 1 : 2) && recovers)
                        {
                            harness.A.ReleaseResult = StatusCodes.Good;
                        }
                        return Task.CompletedTask;
                    };
                }).ConfigureAwait(false);

            bool creates = requestType == RequestType.CreateMonitoredItems;
            Assert.Multiple(() =>
            {
                Assert.That(
                    errors[0].StatusCode,
                    Is.EqualTo(recovers ? StatusCodes.Good : StatusCodes.BadServerNotConnected));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Has.Length.EqualTo(recovers ? 2 : 3));
                Assert.That(
                    harness.C.Calls("Unsubscribe"),
                    Has.Length.EqualTo((creates && !recovers) || requestType == RequestType.DeleteMonitoredItems ? 1 : 0));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// The failure of an owner to release an item that left it is not forgotten when the item
        /// leaves the next owner too. That one releases it, and the first owner is asked again.
        /// </summary>
        /// <param name="requestType">The service to call.</param>
        /// <param name="recovers">Whether the first owner releases the item after the second move.</param>
        [TestCase(RequestType.CreateMonitoredItems, false)]
        [TestCase(RequestType.CreateMonitoredItems, true)]
        [TestCase(RequestType.ModifyMonitoredItems, false)]
        [TestCase(RequestType.ModifyMonitoredItems, true)]
        [TestCase(RequestType.DeleteMonitoredItems, false)]
        public async Task FailedReleaseIsKeptWhenTheItemMovesAgainAsync(RequestType requestType, bool recovers)
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.A.ReleaseResult = StatusCodes.BadServerNotConnected;

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(
                requestType,
                (first, _) =>
                {
                    Harness.MoveTo(harness.B, first);
                    int calls = 0;
                    harness.B.BeforeService = () =>
                    {
                        // the first call is the one for the other item.
                        if (++calls == 2)
                        {
                            harness.MoveToC(first);
                            harness.A.ReleaseResult = recovers ? StatusCodes.Good : StatusCodes.BadServerNotConnected;
                        }
                        return Task.CompletedTask;
                    };
                }).ConfigureAwait(false);

            bool deletes = requestType == RequestType.DeleteMonitoredItems;
            Assert.Multiple(() =>
            {
                Assert.That(
                    errors[0].StatusCode,
                    Is.EqualTo(recovers ? StatusCodes.Good : StatusCodes.BadServerNotConnected));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Has.Length.EqualTo(deletes ? 3 : recovers ? 4 : 6));
                Assert.That(harness.C.Calls(deletes ? "Unsubscribe" : "Subscribe"), Is.EqualTo(new[] { new[] { 0 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// An item that moved between two modifications of a request is released from the owner it
        /// left and subscribed once at the new one.
        /// </summary>
        [Test]
        public async Task RepeatedEventItemThatMovedIsSubscribedOnceAtItsNewOwnerAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.UseServerObject();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.B.Node("object-1"), ObjectIds.Server).ConfigureAwait(false);
            harness.C.BeforeService = () =>
            {
                harness.C.BeforeService = null;
                harness.MoveToC(items[0]);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ModifyEventItemsAsync(items[0], items[1], items[0])
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.B.Calls("Unsubscribe"), Has.Length.EqualTo(1));
                Assert.That(harness.C.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 2 } }));
                Assert.That(items[0].ClientHandle, Is.EqualTo(102));
            });
        }

        /// <summary>
        /// An item whose second modification is refused after a later callback moved it keeps the
        /// parameters of the first one, which was reported as Good.
        /// </summary>
        [Test]
        public async Task RefusedRepeatedModificationKeepsTheParametersOfTheOneBeforeAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.UseServerObject();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.B.Node("object-1"), ObjectIds.Server).ConfigureAwait(false);
            harness.C.FailAt = "object-1";
            harness.C.BeforeService = () =>
            {
                harness.C.BeforeService = null;
                harness.MoveToC(items[0]);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ModifyEventItemsAsync(items[0], items[0], items[1])
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good, StatusCodes.BadServerNotConnected, StatusCodes.Good
                }));
                Assert.That(items[0].ClientHandle, Is.EqualTo(100));
                Assert.That(items[1].ClientHandle, Is.EqualTo(102));
            });
        }

        /// <summary>
        /// An item that keeps its source keeps the result of its release while another one moves.
        /// </summary>
        [Test]
        public async Task ReleaseResultOfAnItemIsKeptWhileAnotherItemMovesAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            harness.A.ReleaseResult = StatusCodes.BadNodeIdUnknown;

            ServiceResult[] errors = await harness.ChangeEventItemsAsync(
                RequestType.DeleteMonitoredItems, (_, second) => harness.MoveToC(second)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Unsubscribe"), Has.Length.EqualTo(1));
                Assert.That(harness.C.Calls("Unsubscribe"), Is.EqualTo(new[] { new[] { 1 } }));
            });
        }

        /// <summary>
        /// When a request repeats an item, the callback of the second modification sees the first one.
        /// </summary>
        [Test]
        public async Task RepeatedEventItemIsModifiedBeforeItsNextCallbackAsync()
        {
            using var harness = new Harness();
            harness.UseEvents();
            (_, IMonitoredItem[] items) = await harness.CreateEventItemsAsync(
                harness.A.Node("object-1"),
                harness.B.Node("object-1")).ConfigureAwait(false);
            var seen = new ConcurrentQueue<uint>();
            harness.A.BeforeService = () =>
            {
                seen.Enqueue(items[0].ClientHandle);
                return Task.CompletedTask;
            };

            ServiceResult[] errors = await harness.ModifyEventItemsAsync(items[0], items[1], items[0])
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors.Select(error => error.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(seen, Is.EqualTo(new uint[] { 1, 100 }));
                Assert.That(items[0].ClientHandle, Is.EqualTo(102));
                Assert.That(
                    harness.A.Calls("Subscribe"), Is.EqualTo(new[] { new[] { 0 }, new[] { 0 }, new[] { 2 } }));
            });
        }

        private sealed partial class Harness
        {
            public const string DeniedObject = "object-denied";

            public EventManager? Events { get; private set; }

            public void UseEvents()
            {
                Events = new EventManager(m_server.Object, 100, 100);
                m_server.SetupGet(s => s.EventManager).Returns(Events);
                A.SetupEvents();
                B.SetupEvents();
                C.SetupEvents();
            }

            /// <summary>
            /// Lets the first owner resolve the Server object.
            /// </summary>
            public void UseServerObject()
            {
                Master.RegisterNamespaceManager(Ua.Namespaces.OpcUa, A.Object);
                A.OwnsServer = true;
            }

            public static MonitoringParameters EventParameters()
            {
                var filter = new EventFilter
                {
                    SelectClauses =
                    [
                        new SimpleAttributeOperand
                        {
                            TypeDefinitionId = ObjectTypeIds.BaseEventType,
                            AttributeId = Attributes.Value,
                            BrowsePath = [new QualifiedName(BrowseNames.EventId)]
                        }
                    ]
                };
                return new MonitoringParameters
                {
                    ClientHandle = 1,
                    QueueSize = 1,
                    Filter = new ExtensionObject(filter)
                };
            }

            /// <summary>
            /// Modifies event items; the new client handles are 100 plus the index of the operation.
            /// </summary>
            public async Task<ServiceResult[]> ModifyEventItemsAsync(params IMonitoredItem[] items)
            {
                var errors = new ServiceResult[items.Length];
                await Master.ModifyMonitoredItemsAsync(
                    Client(RequestType.ModifyMonitoredItems),
                    TimestampsToReturn.Both,
                    items,
                    items.Select((item, index) =>
                    {
                        MonitoringParameters parameters = EventParameters();
                        parameters.ClientHandle = 100 + (uint)index;
                        return new MonitoredItemModifyRequest
                        {
                            MonitoredItemId = item.Id,
                            RequestedParameters = parameters
                        };
                    }).ToArray().ToArrayOf(),
                    errors,
                    new MonitoringFilterResult[items.Length]).ConfigureAwait(false);
                return errors;
            }

            /// <summary>
            /// Binds an item to a notifier of the third owner.
            /// </summary>
            public void MoveToC(IMonitoredItem item)
            {
                MoveTo(C, item);
            }

            /// <summary>
            /// Binds an item to a notifier of an owner.
            /// </summary>
            public static void MoveTo(FakeOwner owner, IMonitoredItem item)
            {
                IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(item);
                Assert.That(
                    binding.TryBindSource(
                        binding.SourceRevision,
                        owner.Object,
                        new NodeHandle { NodeId = owner.Node("object-1") },
                        out _),
                    Is.True);
            }

            /// <summary>
            /// Creates, modifies or deletes one event item of each of the first two owners.
            /// </summary>
            /// <param name="requestType">The service to call.</param>
            /// <param name="beforeService">Called with the item of the second owner while the first is called.</param>
            public Task<ServiceResult[]> ChangeEventItemsAsync(
                RequestType requestType,
                Action<IMonitoredItem> beforeService)
            {
                return ChangeEventItemsAsync(requestType, (_, second) => beforeService(second));
            }

            /// <summary>
            /// Creates, modifies or deletes one event item of each of the first two owners.
            /// </summary>
            /// <param name="requestType">The service to call.</param>
            /// <param name="beforeService">Called with the items of both owners while the first is called.</param>
            public async Task<ServiceResult[]> ChangeEventItemsAsync(
                RequestType requestType,
                Action<IMonitoredItem, IMonitoredItem> beforeService)
            {
                NodeId[] nodeIds = [A.Node("object-1"), B.Node("object-1")];
                IMonitoredItem[] items = [];
                if (requestType != RequestType.CreateMonitoredItems)
                {
                    (_, items) = await CreateEventItemsAsync(nodeIds).ConfigureAwait(false);
                }
                A.BeforeService = () =>
                {
                    A.BeforeService = null;
                    if (items.Length > 0)
                    {
                        beforeService(items[0], items[1]);
                    }
                    else
                    {
                        beforeService(CreatedItemOf(A), CreatedItemOf(B));
                    }
                    return Task.CompletedTask;
                };

                IMonitoredItem CreatedItemOf(FakeOwner owner)
                {
                    return Events!.GetMonitoredItems().Single(item => ReferenceEquals(item.NodeManager, owner.Object));
                }

                return requestType switch
                {
                    RequestType.CreateMonitoredItems =>
                        (await CreateEventItemsAsync(nodeIds).ConfigureAwait(false)).Errors,
                    RequestType.ModifyMonitoredItems => await ModifyEventItemsAsync(items).ConfigureAwait(false),
                    _ => await DeleteEventItemsAsync(items).ConfigureAwait(false)
                };
            }

            public async Task<ServiceResult[]> DeleteEventItemsAsync(IMonitoredItem[] items)
            {
                var errors = new ServiceResult[items.Length];
                await Master.DeleteMonitoredItemsAsync(
                    Client(RequestType.DeleteMonitoredItems), 1, items, errors).ConfigureAwait(false);
                return errors;
            }

            public Task<(ServiceResult[] Errors, IMonitoredItem[] Items)> CreateEventItemsAsync(
                params NodeId[] nodeIds)
            {
                return CreateEventItemsAsync(CancellationToken.None, nodeIds);
            }

            public async Task<(ServiceResult[] Errors, IMonitoredItem[] Items)> CreateEventItemsAsync(
                CancellationToken cancellationToken,
                params NodeId[] nodeIds)
            {
                MonitoredItemCreateRequest[] requests = nodeIds.Select(nodeId => new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = EventParameters()
                }).ToArray();
                var errors = new ServiceResult[requests.Length];
                var items = new IMonitoredItem[requests.Length];
                await Master.CreateMonitoredItemsAsync(
                    Client(RequestType.CreateMonitoredItems), 1, 1000, TimestampsToReturn.Both,
                    requests.ToArrayOf(), errors, new MonitoringFilterResult[requests.Length], items, false,
                    cancellationToken).ConfigureAwait(false);
                return (errors, items);
            }
        }

        private sealed partial class FakeOwner
        {
            /// <summary>
            /// Whether the owner has the Server object, whose event items reach every owner.
            /// </summary>
            public bool OwnsServer { get; set; }

            /// <summary>
            /// The names of the notifiers of every condition refresh.
            /// </summary>
            public string[] Refreshed => [.. m_refreshed];

            /// <summary>
            /// The result of releasing an item of a single notifier.
            /// </summary>
            public StatusCode ReleaseResult { get; set; } = StatusCodes.Good;

            /// <summary>
            /// Called when the owner is asked to refresh conditions.
            /// </summary>
            public Action? BeforeRefresh { get; set; }

            public void SetupEvents()
            {
                m_mock.Setup(m => m.SubscribeToEventsAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<EventSubscriptionOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (OperationContext _, ReadOnlyMemory<EventSubscriptionOperation> operations,
                        CancellationToken _) =>
                    {
                        EventSubscriptionOperation[] items = operations.ToArray();
                        if (items[0].IsAllEvents)
                        {
                            await EnterAsync(
                                items[0].Unsubscribe ? "UnsubscribeAll" : "SubscribeAll",
                                [.. items.Select(o => o.Index)],
                                []).ConfigureAwait(false);
                            items[0].SetError(ServiceResult.Good);
                            return;
                        }
                        await EnterAsync(
                            items[0].Unsubscribe ? "Unsubscribe" : "Subscribe",
                            [.. items.Select(o => o.Index)],
                            items.Select(o => o.Handle!.NodeId)).ConfigureAwait(false);
                        foreach (EventSubscriptionOperation operation in items)
                        {
                            operation.SetError(
                                !operation.Unsubscribe &&
                                Name(operation.Handle!.NodeId).Equals(FailAt, StringComparison.Ordinal)
                                    ? StatusCodes.BadServerNotConnected
                                    : operation.Unsubscribe ? ReleaseResult : StatusCodes.Good);
                        }
                    });
                m_mock.Setup(m => m.ConditionRefreshAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<ConditionRefreshOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, ReadOnlyMemory<ConditionRefreshOperation> operations,
                        CancellationToken _) =>
                    {
                        BeforeRefresh?.Invoke();
                        m_refreshed.Enqueue(string.Join(
                            ",", operations.ToArray().Select(o => o.Handle is { } handle ? Name(handle.NodeId) : "*")));
                        return default;
                    });
            }

            private readonly ConcurrentQueue<string> m_refreshed = new();
        }
    }
}
