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
                IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(items[1]);
                Assert.That(
                    binding.TryBindSource(
                        binding.SourceRevision,
                        harness.C.Object,
                        new NodeHandle { NodeId = harness.C.Node("object-1") },
                        out _),
                    Is.True);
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

            public async Task<(ServiceResult[] Errors, IMonitoredItem[] Items)> CreateEventItemsAsync(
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
                    requests.ToArrayOf(), errors, new MonitoringFilterResult[requests.Length], items, false)
                    .ConfigureAwait(false);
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
                                    : ServiceResult.Good);
                        }
                    });
                m_mock.Setup(m => m.ConditionRefreshAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<ConditionRefreshOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, ReadOnlyMemory<ConditionRefreshOperation> operations,
                        CancellationToken _) =>
                    {
                        m_refreshed.Enqueue(string.Join(
                            ",", operations.ToArray().Select(o => o.Handle is { } handle ? Name(handle.NodeId) : "*")));
                        return default;
                    });
            }

            private readonly ConcurrentQueue<string> m_refreshed = new();
        }
    }
}
