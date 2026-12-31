// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.Subscriptions.Fakes;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Subscriptions.MonitoredItems
{
    [TestFixture]
    public sealed class MonitoredItemManagerTests
    {
        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_context = new FakeMonitoredItemManagerContext
            {
                CreateMonitoredItemFactory = (name, options, context) =>
                    new TestMonitoredItem(context, name,
                        (OptionsMonitor<MonitoredItemOptions>)options,
                        m_telemetry.CreateLogger("TestMonitoredItem"))
            };
        }

        /// <summary>
        /// A completed create may return an opaque filter or fail locally. In both
        /// cases the monitored item remains bound and no second create is issued.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FilterDeliveryFailureDoesNotRequeueCreatedItemAsync(bool failed)
        {
            var services = new Mock<IMonitoredItemServiceSetClientMethods>(MockBehavior.Strict);
            m_context.MonitoredItemServiceSet = services.Object;
            var raw = new ExtensionObject(new ExpandedNodeId(6001u, 2), ByteString.From(1, 2));
            var response = new CreateMonitoredItemsResponse
            {
                Results = [new MonitoredItemCreateResult { MonitoredItemId = 123, FilterResult = raw }]
            };
            var failure = new ComplexTypeDeliveryException(
                response, ["Results[0].FilterResult"], new ServiceResultException(StatusCodes.BadDecodingError));
            services.Setup(service => service.CreateMonitoredItemsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(), It.IsAny<CancellationToken>()))
                .Returns(() => failed ? throw failure : new ValueTask<CreateMonitoredItemsResponse>(response));
            await using var manager = new MonitoredItemManager(m_context, m_telemetry);
            Assert.That(manager.TryAdd("Item", OptionsFactory.Create<MonitoredItemOptions>(),
                out IMonitoredItem? item), Is.True);
            await manager.ApplyChangesAsync(false, false, default).ConfigureAwait(false);
            Assert.That(item!.ServerId, Is.EqualTo(123));
            Assert.That(item.FilterResult, Is.Null);
            var filter = (IMonitoredItemFilterResult)item;
            Assert.That(filter.RawFilterResult, Is.EqualTo(failed ? ExtensionObject.Null : raw));
            Assert.That(filter.FilterResultError, Is.SameAs(failed ? failure : null));
            Assert.That(manager.HasPendingChanges, Is.False);
            services.Verify(service => service.CreateMonitoredItemsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<TimestampsToReturn>(),
                It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// A local call failure is reported separately while the received handles synchronize transferred items.
        /// </summary>
        [Test]
        public async Task TransferUsesReceivedHandlesAfterLocalCallFailureAsync()
        {
            var services = new Mock<IMethodServiceSetClientMethods>(MockBehavior.Strict);
            m_context.MethodServiceSet = services.Object;
            await using var manager = new MonitoredItemManager(m_context, m_telemetry);
            Assert.That(manager.TryAdd("Item", OptionsFactory.Create<MonitoredItemOptions>(),
                out IMonitoredItem? item), Is.True);
            var response = new CallResponse
            {
                Results = [new CallMethodResult
                {
                    OutputArguments = [Variant.From(new uint[] { 123 }), Variant.From(new[] { item!.ClientHandle })]
                }]
            };
            var failure = new ComplexTypeDeliveryException(
                response, ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadTimeout));
            services.Setup(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(),
                It.IsAny<CancellationToken>())).Throws(failure);
            Assert.That(await manager.TrySynchronizeHandlesAsync(false, default), Is.True);
            Assert.That(item.ServerId, Is.EqualTo(123));
            Assert.That(m_context.DeliveryFailure, Is.SameAs(failure));
        }

        /// <summary>
        /// A confirmed mode change takes effect and leaves no retry pending after a delivery failure.
        /// </summary>
        [Test]
        public async Task CompletedMonitoringModeChangeIsNotReplayedAfterDeliveryFailureAsync()
        {
            var services = new Mock<IMonitoredItemServiceSetClientMethods>(MockBehavior.Strict);
            m_context.MonitoredItemServiceSet = services.Object;
            services.Setup(service => service.CreateMonitoredItemsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<TimestampsToReturn>(),
                It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CreateMonitoredItemsResponse
                {
                    Results = [new MonitoredItemCreateResult { MonitoredItemId = 123 }]
                });
            var failure = new ComplexTypeDeliveryException(
                new SetMonitoringModeResponse { Results = [StatusCodes.Good] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            services.Setup(service => service.SetMonitoringModeAsync(
                null, It.IsAny<uint>(), MonitoringMode.Sampling, It.Is<ArrayOf<uint>>(ids => ids[0] == 123),
                It.IsAny<CancellationToken>())).Throws(failure);
            await using var manager = new MonitoredItemManager(m_context, m_telemetry);
            OptionsMonitor<MonitoredItemOptions> options = OptionsFactory.Create<MonitoredItemOptions>(
                o => o with { MonitoringMode = MonitoringMode.Reporting });
            Assert.That(manager.TryAdd("Item", options, out IMonitoredItem? item), Is.True);
            await manager.ApplyChangesAsync(false, false, default);
            options.Configure(o => o with { MonitoringMode = MonitoringMode.Sampling });
            await manager.ApplyChangesAsync(false, false, default);
            await manager.ApplyChangesAsync(false, false, default);
            Assert.That(item!.CurrentMonitoringMode, Is.EqualTo(MonitoringMode.Sampling));
            Assert.That(m_context.DeliveryFailure, Is.SameAs(failure));
            Assert.That(manager.HasPendingChanges, Is.False);
            services.Verify(service => service.SetMonitoringModeAsync(
                null, It.IsAny<uint>(), MonitoringMode.Sampling, It.IsAny<ArrayOf<uint>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// The manager reports a header error without scheduling a second deletion for an already removed item.
        /// </summary>
        [Test]
        public async Task CompletedDeleteIsNotRequeuedAfterHeaderConversionFailureAsync()
        {
            var services = new Mock<IMonitoredItemServiceSetClientMethods>(MockBehavior.Strict);
            m_context.MonitoredItemServiceSet = services.Object;
            services.Setup(service => service.CreateMonitoredItemsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<TimestampsToReturn>(),
                It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CreateMonitoredItemsResponse
                {
                    Results = [new MonitoredItemCreateResult { MonitoredItemId = 123 }]
                });
            var failure = new ComplexTypeDeliveryException(
                new DeleteMonitoredItemsResponse { Results = [StatusCodes.Good] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            services.Setup(service => service.DeleteMonitoredItemsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                .Throws(failure);
            await using var manager = new MonitoredItemManager(m_context, m_telemetry);
            Assert.That(manager.TryAdd("Item", OptionsFactory.Create<MonitoredItemOptions>(),
                out IMonitoredItem? item), Is.True);
            await manager.ApplyChangesAsync(false, false, default);
            Assert.That(manager.TryRemove(item!.ClientHandle), Is.True);
            await manager.ApplyChangesAsync(false, false, default);
            await manager.ApplyChangesAsync(false, false, default);
            Assert.That(m_context.DeliveryFailure, Is.SameAs(failure));
            Assert.That(manager.HasPendingChanges, Is.False);
            services.Verify(service => service.DeleteMonitoredItemsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.Is<ArrayOf<uint>>(ids => ids[0] == 123),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task TryAddItemSucceedsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                // Act
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem3);
                Assert.That(sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem3Again), Is.False);

                // Assert
                Assert.That(existingItem3Again, Is.SameAs(existingItem3));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task TryRemoveItemSucceedsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                // Act
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem3);
                Assert.That(sut.TryAdd("Item4", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem4), Is.True);

                Assert.That(existingItem4, Is.Not.Null);
                Assert.That(sut.TryRemove(existingItem4.ClientHandle), Is.True);

                // Assert
                Assert.That(sut.Items, Has.Exactly(1).Items);
                Assert.That(sut.Items.First().Name, Is.EqualTo("Item3"));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task TryRemoveItemSucceedsRemoveAgainAndItFailsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                // Act
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem3);
                Assert.That(sut.TryAdd("Item4", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem4), Is.True);

                Assert.That(existingItem4, Is.Not.Null);
                Assert.That(sut.TryRemove(existingItem4.ClientHandle), Is.True);
                Assert.That(sut.TryRemove(existingItem4.ClientHandle), Is.False);

                // Assert
                Assert.That(sut.Items, Has.Exactly(1).Items);
                Assert.That(sut.Items.First().Name, Is.EqualTo("Item3"));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task TryRequeueFailedItemSucceedsAsync()
        {
            OptionsMonitor<MonitoredItemOptions> options = OptionsFactory.Create<MonitoredItemOptions>();
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                Assert.That(sut.TryAdd("Item", options,
                    out IMonitoredItem? monitoredItem), Is.True);
                var item = (TestMonitoredItem)monitoredItem!;
                Assert.That(item!.TryGetPendingChange(
                    out MonitoredItem.Change? change), Is.True);
                var request = new MonitoredItemCreateRequest
                {
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = item.ClientHandle,
                        SamplingInterval = 1000,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                };
                var result = new MonitoredItemCreateResult
                {
                    StatusCode = StatusCodes.BadNodeIdUnknown
                };
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    change!.SetCreateResult(request, result,
                        0, [], new ResponseHeader());
                }

                Assert.That(change!.RetryCount, Is.EqualTo(6));
                Assert.That(item.HasPendingChanges, Is.False);
                Assert.That(item.Error.StatusCode,
                    Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(sut.TryRequeue(item.ClientHandle), Is.True);
                Assert.That(item.HasPendingChanges, Is.True);
                Assert.That(sut.TryRequeue(item.ClientHandle), Is.False);
                Assert.That(sut.TryRequeue(uint.MaxValue), Is.False);
            }
        }

        /// <summary>
        /// Adoption requeues pending snapshot items without recreating established monitored items.
        /// </summary>
        /// <param name="includeEstablishedItem">Whether the snapshot also contains an established item.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AdoptionRequeuesPendingMonitoredItemsAsync(bool includeEstablishedItem)
        {
            var services = new Mock<IMonitoredItemServiceSetClientMethods>(MockBehavior.Strict);
            m_context.MonitoredItemServiceSet = services.Object;

            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                if (includeEstablishedItem)
                {
                    Assert.That(sut.AddLoaded(
                        new MonitoredItemLoadState(
                            "Established",
                            OptionsFactory.Create<MonitoredItemOptions>(),
                            42,
                            101,
                            [])), Is.True);
                }
                Assert.That(sut.AddLoaded(
                    new MonitoredItemLoadState(
                        "Pending",
                        OptionsFactory.Create<MonitoredItemOptions>(),
                        43,
                        0,
                        [])), Is.True);

                Assert.That(await sut.TrySynchronizeHandlesAsync(cachedOnly: true, default)
                    .ConfigureAwait(false), Is.True);

                Assert.That(sut.TryGetMonitoredItemByClientHandle(43, out IMonitoredItem? pending), Is.True);
                Assert.That(pending!.ServerId, Is.Zero);
                var pendingItem = (TestMonitoredItem)pending;
                Assert.That(pendingItem.TryGetPendingChange(out MonitoredItem.Change? pendingChange), Is.True);
                Assert.That(pendingChange!.Create, Is.Not.Null);
                if (includeEstablishedItem)
                {
                    Assert.That(sut.TryGetMonitoredItemByClientHandle(42, out IMonitoredItem? established), Is.True);
                    var establishedItem = (TestMonitoredItem)established!;
                    Assert.That(establishedItem.ServerId, Is.EqualTo(101));
                    Assert.That(establishedItem.Created, Is.True);
                    if (establishedItem.TryGetPendingChange(out MonitoredItem.Change? establishedChange))
                    {
                        Assert.That(establishedChange!.Create, Is.Null);
                    }
                }
            }
        }

        /// <summary>
        /// A transient per-item create failure must not be retried
        /// back-to-back inside one apply pass: that would exhaust the retry
        /// budget within milliseconds and leave the item un-created with no
        /// pending change for the owner's backoff to reschedule.
        /// </summary>
        [Test]
        public async Task ApplyChangesDoesNotRetryFailedCreateWithinOnePassAsync()
        {
            var services = new Mock<IMonitoredItemServiceSetClientMethods>();
            int createCalls = 0;
            services
                .Setup(s => s.CreateMonitoredItemsAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(),
                    It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    createCalls++;
                    return new CreateMonitoredItemsResponse
                    {
                        Results =
                        [
                            new MonitoredItemCreateResult
                            {
                                StatusCode = StatusCodes.BadResourceUnavailable
                            }
                        ]
                    };
                });
            m_context.MonitoredItemServiceSet = services.Object;

            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                Assert.That(sut.TryAdd("Item", OptionsFactory.Create<MonitoredItemOptions>(),
                    out IMonitoredItem? monitoredItem), Is.True);
                var item = (TestMonitoredItem)monitoredItem!;

                await sut.ApplyChangesAsync(false, false, default).ConfigureAwait(false);

                Assert.That(createCalls, Is.EqualTo(1));
                Assert.That(item!.Created, Is.False);
                Assert.That(item.HasPendingChanges, Is.True,
                    "the failed create must stay queued for the next pass");
                Assert.That(sut.HasPendingChanges, Is.True);

                // The next pass (after the owner's backoff) retries it.
                await sut.ApplyChangesAsync(false, false, default).ConfigureAwait(false);
                Assert.That(createCalls, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task PauseAndUnpauseMonitoredItemsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                // Act
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem3);
                sut.TryAdd("Item4", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem4);

                sut.NotifySubscriptionManagerPaused(true);
                Assert.That(sut.Items, Has.All.Matches<IMonitoredItem>(i => i is not null && ((TestMonitoredItem)i).Paused));
                sut.NotifySubscriptionManagerPaused(false);
                Assert.That(sut.Items, Has.All.Matches<IMonitoredItem>(i => i is not null && !((TestMonitoredItem)i).Paused));
                sut.NotifySubscriptionManagerPaused(false);
                Assert.That(sut.Items, Has.All.Matches<IMonitoredItem>(i => i is not null && !((TestMonitoredItem)i).Paused));
                sut.NotifySubscriptionManagerPaused(true);
                Assert.That(sut.Items, Has.All.Matches<IMonitoredItem>(i => i is not null && ((TestMonitoredItem)i).Paused));

                // Assert
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task CreateNotificationDataChangeNotificationCreatesCorrectNotificationsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var monitoredItemMock = new Mock<IMonitoredItem>();
                monitoredItemMock.SetupGet(m => m.ClientHandle).Returns(1);

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem);
                Assert.That(monitoredItem, Is.Not.Null);
                var dataChangeNotification = new DataChangeNotification
                {
                    MonitoredItems =
                    [
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem.ClientHandle,
                            Value = new DataValue("test")
                        }
                    ]
                };
                // Act
                ReadOnlyMemory<DataValueChange> result = sut.CreateNotification(dataChangeNotification);

                // Assert
                Assert.That(result.ToArray(), Has.Exactly(1).Items);
                Assert.That(result.ToArray().Single(), Is.TypeOf<DataValueChange>());
                DataValueChange single = result.ToArray().Single();
            }
        }

        /// <summary>
        /// V2 projection uses indexed wire diagnostics, not stale client-side cache annotations.
        /// An empty diagnostics array must remain empty in the projection.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task DataChangeProjectionUsesWireDiagnosticsAsync(bool includeDiagnostics)
        {
            await using var manager = new MonitoredItemManager(m_context, m_telemetry);
            var first = new DiagnosticInfo { AdditionalInfo = "first wire diagnostic" };
            var second = new DiagnosticInfo { AdditionalInfo = "second wire diagnostic" };
            var notification = new DataChangeNotification
            {
                MonitoredItems =
                [
                    new MonitoredItemNotification { ClientHandle = 1 },
                    new MonitoredItemNotification { ClientHandle = 2 }
                ],
                DiagnosticInfos = includeDiagnostics ? [first, second] : []
            };

            ReadOnlyMemory<DataValueChange> result = manager.CreateNotification(notification);

            Assert.That(result.Span[0].DiagnosticInfo, Is.SameAs(includeDiagnostics ? first : null));
            Assert.That(result.Span[1].DiagnosticInfo, Is.SameAs(includeDiagnostics ? second : null));
        }

        [Test]
        public async Task CreateNotificationDataChangeNotificationCreatesCorrectNotificationsInOrderAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var monitoredItemMock = new Mock<IMonitoredItem>();
                monitoredItemMock.SetupGet(m => m.ClientHandle).Returns(1);

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(o => o with { Order = 1 }), out IMonitoredItem? monitoredItem1);
                sut.TryAdd("Item2", OptionsFactory.Create<MonitoredItemOptions>(o => o with { Order = 2 }), out IMonitoredItem? monitoredItem2);
                Assert.That(monitoredItem1, Is.Not.Null);
                Assert.That(monitoredItem1.Order, Is.EqualTo(1));
                Assert.That(monitoredItem2, Is.Not.Null);
                Assert.That(monitoredItem2.Order, Is.EqualTo(2));
                var dataChangeNotification = new DataChangeNotification
                {
                    MonitoredItems =
                    [
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem2.ClientHandle,
                            Value = new DataValue("test1", StatusCodes.Good, DateTimeUtc.Now)
                        },
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem2.ClientHandle,
                            Value = new DataValue("test2", StatusCodes.Good, DateTimeUtc.Now)
                        },
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem1.ClientHandle,
                            Value = new DataValue("test3", StatusCodes.Good, DateTimeUtc.Now)
                        }
                    ]
                };
                // Act
                ReadOnlyMemory<DataValueChange> result = sut.CreateNotification(dataChangeNotification);

                // Assert
                Assert.That(result.Length, Is.EqualTo(3));
                Assert.That(result.Span[0], Is.TypeOf<DataValueChange>());
                Assert.That(result.Span[0].Value.WrappedValue.AsBoxedObject(), Is.EqualTo("test1"));
                Assert.That(result.Span[0].MonitoredItem, Is.SameAs(monitoredItem2));
                Assert.That(result.Span[1], Is.TypeOf<DataValueChange>());
                Assert.That(result.Span[1].Value.WrappedValue.AsBoxedObject(), Is.EqualTo("test2"));
                Assert.That(result.Span[1].MonitoredItem, Is.SameAs(monitoredItem2));
                Assert.That(result.Span[2], Is.TypeOf<DataValueChange>());
                Assert.That(result.Span[2].Value.WrappedValue.AsBoxedObject(), Is.EqualTo("test3"));
                Assert.That(result.Span[2].MonitoredItem, Is.SameAs(monitoredItem1));
            }
        }

        [Test]
        public async Task CreateNotificationDataChangeNotificationCreatesCorrectNotificationsInDefaultOrderAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var monitoredItemMock = new Mock<IMonitoredItem>();
                monitoredItemMock.SetupGet(m => m.ClientHandle).Returns(1);

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem1);
                sut.TryAdd("Item2", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem2);
                Assert.That(monitoredItem1, Is.Not.Null);
                Assert.That(monitoredItem1.Order, Is.Zero);
                Assert.That(monitoredItem2, Is.Not.Null);
                Assert.That(monitoredItem2.Order, Is.Zero);
                var dataChangeNotification = new DataChangeNotification
                {
                    MonitoredItems =
                    [
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem2.ClientHandle,
                            Value = new DataValue("test1", StatusCodes.Good, DateTimeUtc.Now)
                        },
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem2.ClientHandle,
                            Value = new DataValue("test2", StatusCodes.Good, DateTimeUtc.Now)
                        },
                        new MonitoredItemNotification
                        {
                            ClientHandle = monitoredItem1.ClientHandle,
                            Value = new DataValue("test3", StatusCodes.Good, DateTimeUtc.Now)
                        }
                    ]
                };
                // Act
                ReadOnlyMemory<DataValueChange> result = sut.CreateNotification(dataChangeNotification);

                // Assert
                Assert.That(result.Length, Is.EqualTo(3));
                Assert.That(result.Span[0], Is.TypeOf<DataValueChange>());
                Assert.That(result.Span[0].Value.WrappedValue.AsBoxedObject(), Is.EqualTo("test1"));
                Assert.That(result.Span[0].MonitoredItem, Is.SameAs(monitoredItem2));
                Assert.That(result.Span[1], Is.TypeOf<DataValueChange>());
                Assert.That(result.Span[1].Value.WrappedValue.AsBoxedObject(), Is.EqualTo("test2"));
                Assert.That(result.Span[1].MonitoredItem, Is.SameAs(monitoredItem2));
                Assert.That(result.Span[2], Is.TypeOf<DataValueChange>());
                Assert.That(result.Span[2].Value.WrappedValue.AsBoxedObject(), Is.EqualTo("test3"));
                Assert.That(result.Span[2].MonitoredItem, Is.SameAs(monitoredItem1));
            }
        }

        [Test]
        public async Task CreateNotificationEventNotificationListCreatesCorrectNotificationsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var monitoredItemMock = new Mock<IMonitoredItem>();
                monitoredItemMock.SetupGet(m => m.ClientHandle).Returns(1);

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem);
                Assert.That(monitoredItem, Is.Not.Null);

                var eventNotificationList = new EventNotificationList
                {
                    Events =
                    [
                        new EventFieldList
                        {
                            ClientHandle = monitoredItem.ClientHandle,
                            EventFields = [new Variant("Event1")]
                        }
                    ]
                };

                // Act
                ReadOnlyMemory<EventNotification> result = sut.CreateNotification(eventNotificationList);

                // Assert
                Assert.That(result.ToArray(), Has.Exactly(1).Items);
                Assert.That(result.ToArray().Single(), Is.TypeOf<EventNotification>());
                EventNotification single = result.ToArray().Single();
            }
        }

        [Test]
        public async Task CreateNotificationEventNotificationListCreatesCorrectNotificationsInDefaultOrderAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var monitoredItemMock = new Mock<IMonitoredItem>();
                monitoredItemMock.SetupGet(m => m.ClientHandle).Returns(1);

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem1);
                sut.TryAdd("Item2", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem2);
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? monitoredItem3);
                Assert.That(monitoredItem1, Is.Not.Null);
                Assert.That(monitoredItem3, Is.Not.Null);

                var eventNotificationList = new EventNotificationList
                {
                    Events =
                    [
                        new EventFieldList
                        {
                            ClientHandle = monitoredItem1.ClientHandle,
                            EventFields = [new Variant("Event1")]
                        },
                        new EventFieldList
                        {
                            ClientHandle = monitoredItem3.ClientHandle,
                            EventFields = [new Variant("Event2")]
                        }
                    ]
                };

                // Act
                ReadOnlyMemory<EventNotification> result = sut.CreateNotification(eventNotificationList);

                // Assert
                Assert.That(result.Length, Is.EqualTo(2));
                Assert.That(result.Span[0], Is.TypeOf<EventNotification>());
                Assert.That(result.Span[0].Fields[0].AsBoxedObject(), Is.EqualTo("Event1"));
                Assert.That(result.Span[0].MonitoredItem, Is.SameAs(monitoredItem1));
                Assert.That(result.Span[1], Is.TypeOf<EventNotification>());
                Assert.That(result.Span[1].Fields[0].AsBoxedObject(), Is.EqualTo("Event2"));
                Assert.That(result.Span[1].MonitoredItem, Is.SameAs(monitoredItem3));
            }
        }

        [Test]
        public async Task CreateNotificationEventNotificationListCreatesCorrectNotificationsInOrderAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var monitoredItemMock = new Mock<IMonitoredItem>();
                monitoredItemMock.SetupGet(m => m.ClientHandle).Returns(1);

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(o => o with { Order = 5 }), out IMonitoredItem? monitoredItem1);
                sut.TryAdd("Item2", OptionsFactory.Create<MonitoredItemOptions>(o => o with { Order = 3 }), out IMonitoredItem? monitoredItem2);
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(o => o with { Order = 1 }), out IMonitoredItem? monitoredItem3);
                Assert.That(monitoredItem1, Is.Not.Null);
                Assert.That(monitoredItem1.Order, Is.EqualTo(5));
                Assert.That(monitoredItem3, Is.Not.Null);
                Assert.That(monitoredItem3.Order, Is.EqualTo(1));

                var eventNotificationList = new EventNotificationList
                {
                    Events =
                    [
                        new EventFieldList
                        {
                            ClientHandle = monitoredItem1.ClientHandle,
                            EventFields = [new Variant("Event1")]
                        },
                        new EventFieldList
                        {
                            ClientHandle = monitoredItem3.ClientHandle,
                            EventFields = [new Variant("Event2")]
                        }
                    ]
                };

                // Act
                ReadOnlyMemory<EventNotification> result = sut.CreateNotification(eventNotificationList);

                // Assert
                Assert.That(result.Length, Is.EqualTo(2));
                Assert.That(result.Span[0], Is.TypeOf<EventNotification>());
                Assert.That(result.Span[0].Fields[0].AsBoxedObject(), Is.EqualTo("Event1"));
                Assert.That(result.Span[0].MonitoredItem, Is.SameAs(monitoredItem1));
                Assert.That(result.Span[1], Is.TypeOf<EventNotification>());
                Assert.That(result.Span[1].Fields[0].AsBoxedObject(), Is.EqualTo("Event2"));
                Assert.That(result.Span[1].MonitoredItem, Is.SameAs(monitoredItem3));
            }
        }

        [Test]
        public async Task UpdateAddsNewItemsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var state = new List<(string Name, IOptionsMonitor<MonitoredItemOptions> Options)>
                {
                    ("Item1", OptionsFactory.Create<MonitoredItemOptions>()),
                    ("Item2", OptionsFactory.Create<MonitoredItemOptions>())
                };

                // Act
                IReadOnlyList<IMonitoredItem> result = sut.Update(state);

                // Assert
                Assert.That(result, Has.Count.EqualTo(2));
                Assert.That(result.Select(i => i.Name), Does.Contain("Item1").And.Contain("Item2"));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task UpdateUpdatesExistingItemsAndRemovesRemainingAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var state = new List<(string Name, IOptionsMonitor<MonitoredItemOptions> Options)>
                {
                    ("Item1", OptionsFactory.Create<MonitoredItemOptions>())
                };

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem);
                sut.TryAdd("Item2", OptionsFactory.Create<MonitoredItemOptions>(), out _);
                sut.TryAdd("Item3", OptionsFactory.Create<MonitoredItemOptions>(), out _);

                // Act
                IReadOnlyList<IMonitoredItem> result = sut.Update(state);

                // Assert
                Assert.That(result, Has.Exactly(1).Items);
                Assert.That(result[0], Is.TypeOf<TestMonitoredItem>());
                Assert.That(result[0], Is.EqualTo(existingItem));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task UpdateUpdatesRemovesExistingItemAndAddsNewItemAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var state = new List<(string Name, IOptionsMonitor<MonitoredItemOptions> Options)>
                {
                    ("Item2", OptionsFactory.Create<MonitoredItemOptions>())
                };

                sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem);

                // Act
                IReadOnlyList<IMonitoredItem> result = sut.Update(state);

                // Assert
                Assert.That(result, Has.Exactly(1).Items);
                Assert.That(result[0], Is.TypeOf<TestMonitoredItem>());
                Assert.That(result[0], Is.Not.EqualTo(existingItem));
                Assert.That(result[0].Name, Is.EqualTo("Item2"));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task UpdateRemovesItemsNotInStateAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                var state = new List<(string Name, IOptionsMonitor<MonitoredItemOptions> Options)>
                {
                    ("Item1", OptionsFactory.Create<MonitoredItemOptions>())
                };

                OptionsMonitor<MonitoredItemOptions> item1 = OptionsFactory.Create<MonitoredItemOptions>();
                OptionsMonitor<MonitoredItemOptions> item2 = OptionsFactory.Create<MonitoredItemOptions>();

                sut.TryAdd("Item1", item1, out IMonitoredItem? existingItem1);
                sut.TryAdd("Item2", item2, out _);

                // Act
                IReadOnlyList<IMonitoredItem> result = sut.Update(state);

                // Assert
                Assert.That(result, Has.Exactly(1).Items);
                Assert.That(result[0], Is.TypeOf<TestMonitoredItem>());
                Assert.That(result[0], Is.EqualTo(existingItem1));
                Assert.That(sut.TryGetMonitoredItemByName("Item2", out _), Is.False);
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        [Test]
        public async Task UpdateUpdatesItemOptionsAsync()
        {
            // Arrange
            var sut = new MonitoredItemManager(m_context, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                bool success = sut.TryAdd("Item1", OptionsFactory.Create<MonitoredItemOptions>(), out IMonitoredItem? existingItem);
                Assert.That(existingItem, Is.TypeOf<TestMonitoredItem>());
                Assert.That(((TestMonitoredItem)existingItem).Options.CurrentValue.SamplingInterval, Is.Not.EqualTo(TimeSpan.FromSeconds(100)));
                OptionsMonitor<MonitoredItemOptions> options = OptionsFactory.Create<MonitoredItemOptions>(o => o with
                {
                    SamplingInterval = TimeSpan.FromSeconds(100)
                });
                var state = new List<(string Name, IOptionsMonitor<MonitoredItemOptions> Options)>
                {
                    ("Item1", options)
                };

                // Act
                IReadOnlyList<IMonitoredItem> result = sut.Update(state);

                // Assert
                Assert.That(result, Has.Exactly(1).Items);
                Assert.That(result[0], Is.TypeOf<TestMonitoredItem>());
                Assert.That(((TestMonitoredItem)result[0]).Options.CurrentValue.SamplingInterval, Is.EqualTo(TimeSpan.FromSeconds(100)));
                // no-op: FakeMonitoredItemManagerContext records calls; verifications are inline.
            }
        }

        private sealed class TestMonitoredItem : MonitoredItem
        {
            public bool Paused { get; private set; }

            public TestMonitoredItem(IMonitoredItemContext subscription, string name,
                OptionsMonitor<MonitoredItemOptions> options, ILogger logger)
                : base(subscription, name, options, logger)
            {
                options.Configure(o => o with
                {
                    StartNodeId = new NodeId(name, 0)
                });
            }

            protected internal override void NotifySubscriptionManagerPaused(bool paused)
            {
                Paused = paused;
                base.NotifySubscriptionManagerPaused(paused);
            }
        }

        private FakeMonitoredItemManagerContext m_context;
        private ITelemetryContext m_telemetry;
    }
}
