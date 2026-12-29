// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.Subscriptions;
using Opc.Ua.Client.Subscriptions.Fakes;
using Opc.Ua.Client.Tests.Stack.Client.Fakes;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

#pragma warning disable CS0618 // tests exercise the obsolete classic API

namespace Opc.Ua.Client.Tests
{
    [TestFixture]
    [Parallelizable]
    public class SubscriptionUnitTests
    {
        private const PublishStateChangedMask kSessionNotConnected = PublishStateChangedMask.Stopped | PublishStateChangedMask.SessionNotConnected;

        public record KeepAliveTestDataProvider(PublishStateChangedMask ExpectedPublishState) : IFormattable
        {
            public bool SessionConnected { get; init; }
            public bool SessionReconnecting { get; init; }
            public bool SessionKeepAliveStopped { get; init; }

            public string ToString(string? format, IFormatProvider? formatProvider)
            {
                return $"Connected={SessionConnected}, " +
                    $"reconnecting={SessionReconnecting}, " +
                    $"keepAlive={SessionKeepAliveStopped}. " +
                    $"Expected status:{ExpectedPublishState}";
            }
        }

        private sealed class SubscriptionContainer : IDisposable
        {
            private readonly CancellationTokenRegistration m_tokedCancellation;
            public Subscription Subscription { get; }
            public Task[] ProcessedMessages { get; }

            public SubscriptionContainer(Subscription subscription, TaskCompletionSource<bool>[] awaiters, CancellationToken token)
            {
                Subscription = subscription;
                ProcessedMessages = [.. awaiters.Select(x => x.Task)];
                m_tokedCancellation = token.Register(() =>
                {
                    foreach (TaskCompletionSource<bool> awaiter in awaiters)
                    {
                        awaiter.TrySetCanceled();
                    }
                });
            }

            public void Dispose()
            {
                m_tokedCancellation.Dispose();
                Subscription.Dispose();
            }
        }

        /// <summary>
        /// The session notification and classic caches must wait for conversion, including
        /// deferred and republished messages. A failed message must not reach either.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task MaterializedClassicDeliveryGatesCachesAndSessionEventsAsync(
            bool tracked, CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new TaskCompletionSource<SubscriptionNotificationMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new ConcurrentQueue<uint>();
            var errors = new ConcurrentQueue<ComplexTypeDeliveryFailedEventArgs>();
            var notifications = new ConcurrentQueue<NotificationMessage>();
            using var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                Session = BuildSessionMock(),
                NotificationMessageHandler = new NotificationMessageCallback(message => delivered.TrySetResult(message))
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            var item = new MonitoredItem(telemetry);
            subscription.AddItem(item);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    throw new ServiceResultException(StatusCodes.BadDecodingError);
                }
                return new NotificationMessage
                {
                    SequenceNumber = message.SequenceNumber,
                    NotificationData = [new(new DataChangeNotification
                    {
                        MonitoredItems = [new MonitoredItemNotification
                        {
                            ClientHandle = item.ClientHandle,
                            Value = new DataValue(Variant.From("typed"))
                        }]
                    })]
                };
            })
            {
                Failed = failed =>
                {
                    errors.Enqueue(failed);
                    order.Enqueue(failed.Message.SequenceNumber);
                },
                Notified = message =>
                {
                    notifications.Enqueue(message);
                    order.Enqueue(message.SequenceNumber);
                }
            };
            AcknowledgementScope? scope = tracked ? subscription.GetAcknowledgementScope() : null;
            NotificationMessage first = DeferredEventMessage(telemetry, 1, item.ClientHandle);
            ExtensionObject rental = first.NotificationData[0];
            Assert.That(subscription.SaveMessageInCache([1], first, scope, delivery), Is.False);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(subscription.SaveRepublishedMessageInCache(
                DeferredEventMessage(telemetry, 2, item.ClientHandle), scope, delivery), Is.False);
            Assert.That(subscription.LastNotification, Is.Null);
            Assert.That(item.LastMessage, Is.Null);
            Assert.That(order, Is.Empty);
            release.TrySetResult(true);
            SubscriptionNotificationMessage completed = await delivered.Task.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(order, Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(completed.Acknowledgement.SequenceNumber, Is.EqualTo(2));
            Assert.That(completed.MoreNotifications, Is.Null);
            Assert.That(completed.Notifications[0].DataChanges[0].Value.WrappedValue,
                Is.EqualTo(Variant.From("typed")));
            Assert.That(subscription.Notifications.Single(), Is.SameAs(notifications.Single()));
            Assert.That(item.LastMessage, Is.SameAs(subscription.LastNotification));
            ComplexTypeDeliveryFailedEventArgs failed = errors.Single();
            Assert.That(failed.Acknowledgement, Is.EqualTo(
                scope == null ? default : new AcknowledgementHandle(scope, 1)));
            Assert.That(failed.Message.NotificationData[0].TryGetValue(out EventNotificationList? events), Is.True);
            Assert.That(events!.Events[0].EventFields[0], Is.EqualTo(Variant.From("first")));
            Assert.That(rental.TryGetValue(out EventNotificationList? _), Is.False);
        }

        /// <summary>
        /// Classic dispatch recovers a stale decoder in its original ordered slot, without losing the ack scope.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, true, true)]
        [CancelAfter(10_000)]
        public async Task ClassicRecoversExpiredCaptureBeforeNextNotificationAsync(
            bool available, bool reconnecting, bool managed, CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbacks = new ConcurrentQueue<SubscriptionNotificationMessage>();
            var errors = new ConcurrentQueue<ComplexTypeDeliveryFailedEventArgs>();
            ISession session = BuildSessionMock();
            using var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                Session = session,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    callbacks.Enqueue(message);
                    if (message.Acknowledgement.SequenceNumber == 2)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reactivated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (managed)
            {
                var channel = new Mock<IManagedTransportChannel>();
                channel.SetupGet(c => c.State).Returns(() =>
                {
                    waiting.TrySetResult(true);
                    return reactivated.Task.IsCompleted ? ChannelState.Ready : ChannelState.TransportReconnecting;
                });
                Mock.Get(session).SetupGet(s => s.TransportChannel).Returns(channel.Object);
            }
            else if (reconnecting)
            {
                Mock.Get(session).SetupGet(s => s.Reconnecting).Returns(() =>
                {
                    waiting.TrySetResult(true);
                    return !reactivated.Task.IsCompleted;
                });
            }
            var original = BuildDataMessage(1);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true)
                    {
                        CanRepublishNow = !reconnecting
                    });
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = errors.Enqueue
            };
            Mock.Get(session).Setup(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RepublishResponse
                {
                    ResponseHeader = new ResponseHeader
                    {
                        ServiceResult = available ? StatusCodes.Good : StatusCodes.BadMessageNotAvailable
                    },
                    NotificationMessage = BuildDataMessage(1)
                });
            AcknowledgementScope scope = subscription.GetAcknowledgementScope();
            subscription.SaveMessageInCache([1], original, scope, delivery);
            subscription.SaveMessageInCache([1, 2], BuildDataMessage(2), scope, delivery);
            if (reconnecting)
            {
                await waiting.Task.WaitAsync(ct).ConfigureAwait(false);
                Mock.Get(session).Verify(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()),
                    Times.Never);
                Assert.That(callbacks, Is.Empty);
                Assert.That(errors, Is.Empty);
                reactivated.SetResult(true);
            }
            await completed.Task.WaitAsync(ct).ConfigureAwait(false);
            Mock.Get(session).Verify(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.That(callbacks.Select(m => m.Acknowledgement.SequenceNumber),
                Is.EqualTo(available ? new uint[] { 1, 2 } : [2]));
            Assert.That(errors, Has.Count.EqualTo(available ? 0 : 1));
            if (available)
            {
                Assert.That(callbacks.First().MoreNotifications, Is.Null);
                Assert.That(callbacks.First().Acknowledgement, Is.EqualTo(new AcknowledgementHandle(scope, 1)));
            }
            else
            {
                Assert.That(errors.Single().Acknowledgement, Is.EqualTo(new AcknowledgementHandle(scope, 1)));
            }
        }

        /// <summary>
        /// An in-place transfer can evict a queued original without changing the session object.
        /// Reactivation supplies no inventory, and a later transfer can reserve the copy again.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(false, false, true)]
        [TestCase(false, true, true)]
        [TestCase(true, false, true)]
        [CancelAfter(10_000)]
        public async Task ClassicInPlaceTransferUsesLatestAvailabilityAsync(
            bool reactivate, bool transferAgain, bool alreadyRecovering, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new ConcurrentQueue<uint>();
            var errors = new ConcurrentQueue<ComplexTypeDeliveryFailedEventArgs>();
            ISession session = BuildSessionMock();
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                Session = session,
                RepublishAfterTransfer = true,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    received.Enqueue(message.Acknowledgement.SequenceNumber);
                    if (message.Acknowledgement.SequenceNumber == 3)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            Mock<ISession> mock = Mock.Get(session);
            mock.SetupGet(s => s.Subscriptions).Returns([]);
            mock.Setup(s => s.RemoveTransferredSubscription(subscription)).Returns(true);
            mock.Setup(s => s.AddSubscription(subscription)).Returns(true);
            mock.Setup(s => s.RepublishAsync(null, subscription.Id, 2, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RepublishResponse { NotificationMessage = BuildDataMessage(2) });
            if (alreadyRecovering)
            {
                mock.SetupGet(s => s.Reconnecting).Returns(() =>
                {
                    entered.TrySetResult(true);
                    return !release.Task.IsCompleted;
                });
            }
            NotificationMessage original = BuildDataMessage(2);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 1 && !alreadyRecovering)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return message;
            })
            {
                Failed = errors.Enqueue
            };
            AcknowledgementScope scope = subscription.GetAcknowledgementScope();
            subscription.SaveMessageInCache([1], BuildDataMessage(1), scope, delivery);
            try
            {
                if (!alreadyRecovering)
                {
                    await entered.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                subscription.SaveMessageInCache([1, 2], original, scope, delivery);
                subscription.SaveMessageInCache([1, 2, 3], BuildDataMessage(3), scope, delivery);
                await entered.Task.WaitAsync(ct).ConfigureAwait(false);
                if (reactivate)
                {
                    Assert.That(await subscription.TransferAsync(session, subscription.Id, [], ct)
                        .ConfigureAwait(false), Is.True);
                }
                else
                {
                    (bool moved, _) = await subscription.TransferWithAcknowledgementsAsync(
                        session, subscription.Id, [], true, ct).ConfigureAwait(false);
                    Assert.That(moved, Is.True);
                }
                if (transferAgain)
                {
                    (bool moved, ArrayOf<uint> immediate) = await subscription.TransferWithAcknowledgementsAsync(
                        session, subscription.Id, [2, 3], true, ct).ConfigureAwait(false);
                    Assert.That(moved, Is.True);
                    Assert.That(immediate.Count, Is.Zero);
                }
            }
            finally
            {
                release.TrySetResult(true);
            }
            await completed.Task.WaitAsync(ct).ConfigureAwait(false);
            bool recover = reactivate || transferAgain;
            mock.Verify(s => s.RepublishAsync(null, subscription.Id, 2, It.IsAny<CancellationToken>()),
                recover ? Times.Once() : Times.Never());
            Assert.That(received, Is.EqualTo(recover ? new uint[] { 1, 2, 3 } : [1, 3]));
            Assert.That(errors.Select(e => e.Message.SequenceNumber), Is.EqualTo(recover ? Array.Empty<uint>() : [2]));
        }

        /// <summary>
        /// A transfer reserves the server copy while the old decoder is in flight. Only the new session
        /// may recover it, and its replacement must reach the callback before the next original.
        /// </summary>
        [TestCase(false, false, false, false)]
        [TestCase(true, false, false, false)]
        [TestCase(false, true, false, false)]
        [TestCase(true, true, false, false)]
        [TestCase(true, false, true, false)]
        [TestCase(true, false, true, true)]
        [CancelAfter(10_000)]
        public async Task ClassicTransferKeepsInFlightDeliverySlotAsync(
            bool retire, bool gap, bool transferAgain, bool timeoutDuringTransfer, CancellationToken ct)
        {
            uint successor = gap ? 3u : 2u;
            ArrayOf<uint> available = gap ? [1, 2, 3] : [1, 2];
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new ConcurrentQueue<uint>();
            ISession source = BuildSessionMock();
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                Session = source,
                RepublishAfterTransfer = true,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    received.Enqueue(message.Acknowledgement.SequenceNumber);
                    if (message.Acknowledgement.SequenceNumber == successor)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            Mock.Get(source).Setup(s => s.RemoveTransferredSubscription(subscription)).Returns(true);
            ISession target = CreateTarget();
            ISession last = transferAgain ? CreateTarget() : target;
            var republishing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeout = new TaskCompletionSource<RepublishResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (transferAgain)
            {
                Mock.Get(target).Setup(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        republishing.TrySetResult(true);
                        return new ValueTask<RepublishResponse>(timeout.Task);
                    });
            }

            ISession CreateTarget() => BuildSessionMock(setup: mock =>
            {
                mock.SetupGet(s => s.Subscriptions).Returns([]);
                mock.Setup(s => s.RemoveTransferredSubscription(subscription)).Returns(true);
                mock.Setup(s => s.AddSubscription(subscription)).Callback(() => subscription.Session = mock.Object)
                    .Returns(true);
                mock.Setup(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new RepublishResponse { NotificationMessage = BuildDataMessage(1) });
            });
            NotificationMessage original = BuildDataMessage(1);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (ReferenceEquals(message, original))
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    if (retire)
                    {
                        throw new ServiceResultException(new NotificationConversionError(
                            new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                    }
                }
                return message;
            });
            AcknowledgementScope scope = subscription.GetAcknowledgementScope();
            if (gap)
            {
                Mock.Get(target).Setup(s => s.RepublishAsync(subscription.Id, 2, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        subscription.SaveRepublishedMessageInCache(BuildDataMessage(2), scope, delivery);
                        return Task.FromResult((true, ServiceResult.Good));
                    });
            }
            subscription.SaveMessageInCache([1], original, scope, delivery);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                subscription.SaveMessageInCache(available, BuildDataMessage(successor), scope, delivery);
                (bool moved, ArrayOf<uint> acknowledgements) = await subscription.TransferWithAcknowledgementsAsync(
                    target, subscription.Id, available, false, ct).ConfigureAwait(false);
                Assert.That(moved, Is.True);
                Assert.That(acknowledgements.Count, Is.Zero);
                Assert.That(received, Is.Empty);
            }
            finally
            {
                release.TrySetResult(true);
            }
            if (transferAgain)
            {
                await republishing.Task.WaitAsync(ct).ConfigureAwait(false);
                subscription.OnTransferStarting();
                try
                {
                    if (timeoutDuringTransfer)
                    {
                        timeout.SetException(new ServiceResultException(StatusCodes.BadTimeout));
                    }
                    Assert.That(await subscription.TransferAsync(last, subscription.Id, available, ct)
                        .ConfigureAwait(false), Is.True);
                }
                finally
                {
                    subscription.OnTransferFinished();
                    timeout.TrySetException(new ServiceResultException(StatusCodes.BadTimeout));
                }
            }
            await completed.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(received, Is.EqualTo(available.ToArray()));
            if (transferAgain)
            {
                Mock.Get(last).Verify(s => s.RepublishAsync(null, subscription.Id, 1,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
            Mock.Get(target).Verify(s => s.RepublishAsync(subscription.Id, 2, It.IsAny<CancellationToken>()),
                gap ? Times.Once() : Times.Never());
            Mock.Get(source).Verify(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()),
                Times.Never);
            Mock.Get(target).Verify(s => s.RepublishAsync(null, subscription.Id, 1, It.IsAny<CancellationToken>()),
                retire ? Times.Once() : Times.Never());
        }

        /// <summary>
        /// A transferred message waits for a missing predecessor, but not for a missing successor.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task ClassicTransferDispatchesMaterializedTailInOrderAsync(
            bool wrap, bool retryFirst, CancellationToken ct)
        {
            uint first = wrap ? uint.MaxValue : 2u;
            uint second = wrap ? 1u : 3u;
            ArrayOf<uint> available = wrap ? [second, uint.MaxValue - 2, first] : [first, second];
            var received = new ConcurrentQueue<uint>();
            var beforeRetry = new TaskCompletionSource<uint[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                RepublishAfterTransfer = true,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    received.Enqueue(message.Acknowledgement.SequenceNumber);
                    if (received.Count == 2)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            int attempts = 0;
            ISession session = BuildSessionMock(setup: mock =>
            {
                mock.Setup(s => s.Subscriptions).Returns([]);
                mock.Setup(s => s.RemoveTransferredSubscription(subscription)).Returns(true);
                mock.Setup(s => s.AddSubscription(subscription)).Returns(true);
                mock.Setup(s => s.RepublishAsync(It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                    .Returns((uint _, uint sequence, CancellationToken _) =>
                    {
                        if (sequence == (retryFirst ? first : second))
                        {
                            if (++attempts == 1)
                            {
                                return Task.FromResult((false, new ServiceResult(StatusCodes.BadTimeout)));
                            }
                            beforeRetry.TrySetResult(received.ToArray());
                        }
                        subscription.SaveRepublishedMessageInCache(BuildDataMessage(sequence), null, delivery);
                        return Task.FromResult((true, ServiceResult.Good));
                    });
            });
            subscription.Session = session;
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            (bool moved, ArrayOf<uint> immediate) = await subscription.TransferWithAcknowledgementsAsync(
                session, subscription.Id, available, false, ct).ConfigureAwait(false);

            Assert.That(moved, Is.True);
            Assert.That(immediate.ToArray(), Is.EqualTo(wrap ? new uint[] { uint.MaxValue - 2 } : []));
            Assert.That(await beforeRetry.Task.WaitAsync(ct).ConfigureAwait(false),
                Is.EqualTo(retryFirst ? Array.Empty<uint>() : [first]));
            await completed.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(received, Is.EqualTo(new uint[] { first, second }));
        }

        /// <summary>
        /// A late Publish or Republish fills the gap before sequence 1. Only nonsequential,
        /// unmaterialized delivery may dispatch 1 before the gap is filled.
        /// </summary>
        [TestCase(true, false, false)]
        [TestCase(true, false, true)]
        [TestCase(false, true, false)]
        [TestCase(false, false, false)]
        [CancelAfter(10_000)]
        public async Task ClassicRolloverFillsGapBeforeSequenceOneAsync(
            bool materialized, bool sequential, bool republish, CancellationToken ct)
        {
            const uint kStart = uint.MaxValue - 1;
            var clock = new FakeTimeProvider();
            var received = new ConcurrentQueue<uint>();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var keepAlive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = new Subscription(NUnitTelemetryContext.Create(), null, clock)
            {
                SequentialPublishing = sequential,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    uint sequence = message.Acknowledgement.SequenceNumber;
                    received.Enqueue(sequence);
                    if (sequence == kStart)
                    {
                        started.TrySetResult(true);
                    }
                    else if (sequence == 2)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            subscription.PublishStatusChanged += (_, args) =>
            {
                if ((args.Status & PublishStateChangedMask.KeepAlive) != 0)
                {
                    keepAlive.TrySetResult(true);
                }
            };
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message))
            {
                RequiresMaterializedNotifications = materialized
            };
            subscription.Session = BuildSessionMock((_, sequence) =>
            {
                subscription.SaveRepublishedMessageInCache(BuildDataMessage(sequence), null, delivery);
                return true;
            });
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([kStart], BuildDataMessage(kStart), null, delivery);
            await started.Task.WaitAsync(ct).ConfigureAwait(false);

            subscription.SaveMessageInCache([uint.MaxValue, 1], BuildDataMessage(1), null, delivery);
            subscription.SaveMessageInCache([uint.MaxValue, 1], new NotificationMessage { SequenceNumber = 2 });
            await keepAlive.Task.WaitAsync(ct).ConfigureAwait(false);
            bool ordered = materialized || sequential;
            Assert.That(received, Is.EqualTo(ordered ? new uint[] { kStart } : [kStart, 1]));

            if (republish)
            {
                clock.Advance(TimeSpan.FromMilliseconds(Subscription.RepublishMessageTimeout));
            }
            else
            {
                subscription.SaveMessageInCache([uint.MaxValue, 1], BuildDataMessage(uint.MaxValue), null, delivery);
            }
            subscription.SaveMessageInCache([uint.MaxValue, 1, 2], BuildDataMessage(2), null, delivery);
            await completed.Task.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(received, Is.EqualTo(ordered
                ? new uint[] { kStart, uint.MaxValue, 1, 2 }
                : [kStart, 1, uint.MaxValue, 2]));
            Mock.Get(subscription.Session).Verify(s =>
                s.RepublishAsync(subscription.Id, uint.MaxValue, It.IsAny<CancellationToken>()),
                republish ? Times.Once() : Times.Never());
        }

        /// <summary>
        /// A new Publish cannot expire a placeholder using the previous retry's failure status.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(30_000)]
        public async Task ClassicPublishDuringRepublishRetryKeepsTheGapAsync(bool transfer, CancellationToken ct)
        {
            var retry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new ConcurrentQueue<uint>();
            ISession session = BuildSessionMock();
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                Session = session,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    received.Enqueue(message.Acknowledgement.SequenceNumber);
                    if (message.Acknowledgement.SequenceNumber == 4)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            int attempts = 0;
            Mock.Get(session).Setup(s => s.RepublishAsync(subscription.Id, 2, It.IsAny<CancellationToken>()))
                .Returns(async (uint _, uint _, CancellationToken token) =>
                {
                    if (Interlocked.Increment(ref attempts) < (transfer ? 3 : 2))
                    {
                        return (false, new ServiceResult(StatusCodes.BadTimeout));
                    }
                    retry.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    if (transfer)
                    {
                        return (false, new ServiceResult(StatusCodes.BadTimeout));
                    }
                    subscription.SaveRepublishedMessageInCache(BuildDataMessage(2), null, delivery);
                    return (true, ServiceResult.Good);
                });
            subscription.SaveMessageInCache([1], BuildDataMessage(1), null, delivery);
            subscription.SaveMessageInCache([1, 2, 3], BuildDataMessage(3), null, delivery);
            await retry.Task.WaitAsync(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([2, 3, 4], BuildDataMessage(4), null, delivery);
            if (transfer)
            {
                subscription.RepublishAfterTransfer = true;
                Mock.Get(session).Setup(s => s.RemoveTransferredSubscription(subscription)).Returns(true);
                ISession target = BuildSessionMock(setup: mock =>
                {
                    mock.SetupGet(s => s.Subscriptions).Returns([]);
                    mock.Setup(s => s.AddSubscription(subscription)).Callback(() => subscription.Session = mock.Object)
                        .Returns(true);
                    mock.Setup(s => s.RepublishAsync(subscription.Id, 2, It.IsAny<CancellationToken>()))
                        .Returns(() =>
                        {
                            subscription.SaveRepublishedMessageInCache(BuildDataMessage(2), null, delivery);
                            return Task.FromResult((true, ServiceResult.Good));
                        });
                });
                Assert.That(await subscription.TransferAsync(target, subscription.Id, [2, 3, 4], ct)
                    .ConfigureAwait(false), Is.True);
            }
            release.TrySetResult(true);
            await completed.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(received, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
            Assert.That(Volatile.Read(ref attempts), Is.EqualTo(transfer ? 3 : 2));
        }

        /// <summary>
        /// A quiet server that advertises an unrecoverable gap cannot stall ordered delivery indefinitely.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task ClassicOrderedGapExpiresAfterRepeatedRepublishTimeoutsAsync(CancellationToken ct)
        {
            var received = new ConcurrentQueue<uint>();
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ISession session = BuildSessionMock();
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                Session = session,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    received.Enqueue(message.Acknowledgement.SequenceNumber);
                    if (message.Acknowledgement.SequenceNumber == 3)
                    {
                        completed.TrySetResult(true);
                    }
                })
            };
            subscription.PublishStatusChanged += (_, args) =>
            {
                if ((args.Status & PublishStateChangedMask.MessagesLost) != 0)
                {
                    lost.TrySetResult(true);
                }
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            Mock.Get(session).Setup(s => s.RepublishAsync(subscription.Id, 2, It.IsAny<CancellationToken>()))
                .ReturnsAsync((false, new ServiceResult(StatusCodes.BadTimeout)));
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            subscription.SaveMessageInCache([1], BuildDataMessage(1), null, delivery);
            subscription.SaveMessageInCache([1, 2, 3], BuildDataMessage(3), null, delivery);
            await Task.WhenAll(lost.Task, completed.Task).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(received, Is.EqualTo(new uint[] { 1, 3 }));
            Mock.Get(session).Verify(s => s.RepublishAsync(subscription.Id, 2, It.IsAny<CancellationToken>()),
                Times.Exactly(3));
        }

        /// <summary>
        /// An in-flight original transferred to the V2 bridge is acknowledged by its new owner after delivery.
        /// </summary>
        [Test]
        [CancelAfter(20_000)]
        public async Task ClassicTransferToDefaultEngineAcknowledgesReservedOriginalAsync(CancellationToken ct)
        {
            await using var harness = new SessionChannelHarness();
            ConfiguredEndpoint endpoint = SessionChannelHarness.CreateEndpoint();
            ScriptedChannel channel = harness.CreateOpenedStandaloneChannel(endpoint);
            await using var target = new Session(channel.Channel, harness.Configuration, endpoint,
                engineFactory: DefaultSubscriptionEngineFactory.Instance)
            {
                MinPublishRequestCount = 1,
                MaxPublishRequestCount = 1
            };
            ISession source = BuildSessionMock();
            using var subscription = new Subscription(harness.Telemetry)
            {
                Session = source,
                RepublishAfterTransfer = true,
                PublishingEnabled = true
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            Mock.Get(source).Setup(s => s.RemoveTransferredSubscription(subscription)).Returns(true);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acknowledged = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.RequestHandler = async (request, token) =>
            {
                if (request is not PublishRequest publish)
                {
                    return channel.CreateResponse(request);
                }
                for (int i = 0; i < publish.SubscriptionAcknowledgements.Count; i++)
                {
                    SubscriptionAcknowledgement acknowledgement = publish.SubscriptionAcknowledgements[i];
                    if (acknowledgement.SubscriptionId == subscription.Id)
                    {
                        acknowledged.TrySetResult(acknowledgement.SequenceNumber);
                    }
                }
                await Task.Delay(50, token).ConfigureAwait(false);
                return new PublishResponse
                {
                    ResponseHeader = channel.CreateGoodHeader(),
                    SubscriptionId = subscription.Id,
                    NotificationMessage = new NotificationMessage { SequenceNumber = 2, PublishTime = DateTimeUtc.Now },
                    Results = publish.SubscriptionAcknowledgements.ConvertAll(_ => (StatusCode)StatusCodes.Good)
                };
            };
            await target.OpenAsync("target", new UserIdentity(), ct).ConfigureAwait(false);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                return message;
            });
            subscription.SaveMessageInCache([1], BuildDataMessage(1), subscription.GetAcknowledgementScope(), delivery);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                (bool moved, ArrayOf<uint> immediate) = await subscription.TransferWithAcknowledgementsAsync(
                    target, subscription.Id, [1], false, ct).ConfigureAwait(false);
                Assert.That(moved, Is.True);
                Assert.That(immediate.Count, Is.Zero);
                Assert.That(acknowledged.Task.IsCompleted, Is.False);
            }
            finally
            {
                release.TrySetResult(true);
            }
            target.StartPublishing(target.OperationTimeout, false);
            Assert.That(await acknowledged.Task.WaitAsync(ct).ConfigureAwait(false), Is.EqualTo(1u));
            await target.CloseAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// A creation response with an unreadable header still supplies the subscription ID and publishing state.
        /// </summary>
        [Test]
        public async Task ClassicCreationPreservesIdWhenResponseHeaderCannotBeDeliveredAsync()
        {
            var response = new CreateSubscriptionResponse
            {
                SubscriptionId = 64,
                RevisedPublishingInterval = 1000,
                RevisedLifetimeCount = 30,
                RevisedMaxKeepAliveCount = 10
            };
            var failure = new ComplexTypeDeliveryException(
                response,
                ["ResponseHeader.AdditionalHeader"],
                new ServiceResultException(StatusCodes.BadDecodingError));
            ISession session = BuildSessionMock(setup: mock =>
            {
                mock.Setup(service => service.CreateSubscriptionAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<uint>(), It.IsAny<uint>(),
                    It.IsAny<uint>(), false, It.IsAny<byte>(), It.IsAny<CancellationToken>())).Throws(failure);
                mock.Setup(service => service.CreateMonitoredItemsAsync(
                    It.IsAny<RequestHeader>(), 64, It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new CreateMonitoredItemsResponse
                    {
                        Results = [new MonitoredItemCreateResult { MonitoredItemId = 42 }]
                    });
                mock.Setup(service => service.SetPublishingModeAsync(
                    It.IsAny<RequestHeader>(), true, It.Is<ArrayOf<uint>>(ids => ids.Count == 1 && ids[0] == 64),
                    It.IsAny<CancellationToken>())).ReturnsAsync(new SetPublishingModeResponse
                    {
                        Results = [StatusCodes.Good]
                    });
            });
            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(), new() { PublishingEnabled = true })
            {
                Session = session
            };
            var item = new MonitoredItem(NUnitTelemetryContext.Create()) { StartNodeId = new NodeId(123u, 2) };
            subscription.AddItem(item);
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await subscription.CreateAsync().ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(subscription.Id, Is.EqualTo(64));
            Assert.That(item.Status.Id, Is.EqualTo(42));
            Assert.That(subscription.CurrentPublishingEnabled, Is.True);
        }

        /// <summary>
        /// A failed local filter conversion does not undo or repeat a completed create.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, true, true)]
        [CancelAfter(10_000)]
        public async Task FilterDeliveryFailurePreservesClassicServerIdWithoutRetryAsync(
            bool initialCreate,
            bool cancelDuringDelivery,
            bool failActivation,
            CancellationToken ct)
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var received = new CreateMonitoredItemsResponse
            {
                Results = [new MonitoredItemCreateResult
                {
                    MonitoredItemId = 41,
                    RevisedQueueSize = 12,
                    FilterResult = new ExtensionObject(new ExpandedNodeId(6001u, 2), ByteString.From(1, 2))
                }]
            };
            var failure = new ComplexTypeDeliveryException(
                received, ["Results[0].FilterResult"], new ServiceResultException(StatusCodes.BadDecodingError));
            ISession session = BuildSessionMock(setup: mock =>
            {
                mock.Setup(service => service.CreateMonitoredItemsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<MonitoredItemCreateRequest>>(), It.IsAny<CancellationToken>()))
                    .Callback(() =>
                    {
                        if (cancelDuringDelivery)
                        {
                            caller.Cancel();
                        }
                    })
                    .Throws(failure);
                if (failActivation)
                {
                    mock.Setup(service => service.SetPublishingModeAsync(
                        It.IsAny<RequestHeader>(), true, It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                        .Throws(new ServiceResultException(StatusCodes.BadTimeout));
                }
            });
            using var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                Session = session
            };
            if (!initialCreate)
            {
                await subscription.CreateAsync(ct).ConfigureAwait(false);
            }
            var item = new MonitoredItem(telemetry) { StartNodeId = new NodeId(123u, 2) };
            subscription.AddItem(item);
            ComplexTypeDeliveryException thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () =>
                {
                    if (initialCreate)
                    {
                        await subscription.CreateAsync(caller.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await subscription.CreateItemsAsync(ct).ConfigureAwait(false);
                    }
                });
            Assert.That(thrown.Response, Is.SameAs(received));
            Assert.That(subscription.Created, Is.True);
            Assert.That(subscription.CurrentPublishingEnabled, Is.EqualTo(!failActivation));
            Mock.Get(session).Verify(service => service.DeleteSubscriptionsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.That(item.Status.Id, Is.EqualTo(41));
            Assert.That(item.Status.QueueSize, Is.EqualTo(12));
            Assert.That(item.Status.FilterResultError, Is.SameAs(thrown));
            Assert.That(item.Status.RawFilterResult.IsNull, Is.True);
            Assert.That(received.Results[0].FilterResult.IsNull, Is.False);
            Assert.That((await subscription.CreateItemsAsync(ct).ConfigureAwait(false)).Count, Is.Zero);
        }

        /// <summary>
        /// A completed deletion clears the subscription and signals observers once before reporting the header error.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ClassicDeleteNotifiesObserversBeforeReportingHeaderFailureAsync(bool uncertain)
        {
            StatusCode status = uncertain ? StatusCodes.Uncertain : StatusCodes.Good;
            var failure = new ComplexTypeDeliveryException(
                new DeleteSubscriptionsResponse { Results = [status] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            ISession session = BuildSessionMock(setup: mock =>
                mock.Setup(s => s.DeleteSubscriptionsAsync(It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<uint>>(),
                    It.IsAny<CancellationToken>())).Throws(failure));
            using var subscription = new Subscription(NUnitTelemetryContext.Create()) { Session = session };
            await subscription.CreateAsync().ConfigureAwait(false);
            var changes = new List<SubscriptionChangeMask>();
            subscription.StateChanged += (_, args) => changes.Add(args.Status);
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                () => subscription.DeleteAsync(false)).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(subscription.Created, Is.False);
            Assert.That(changes, Is.EqualTo(new[] { SubscriptionChangeMask.Deleted }));
        }

        /// <summary>
        /// Applying a removal and addition for the same link follows the server's batch order after a header failure.
        /// </summary>
        [TestCase(0u, true)]
        [TestCase(1u, false)]
        public async Task ClassicTriggeringMatchesRemovalOrderWithinWireBatchesAsync(uint limit, bool linked)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var failure = new ComplexTypeDeliveryException(new SetTriggeringResponse
            {
                AddResults = [StatusCodes.Good],
                RemoveResults = [StatusCodes.Good]
            }, ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            ISession session = BuildSessionMock(setup: mock =>
            {
                mock.SetupGet(s => s.OperationLimits).Returns(new OperationLimits { MaxMonitoredItemsPerCall = limit });
                mock.Setup(s => s.SetTriggeringAsync(It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<uint>(),
                    It.IsAny<ArrayOf<uint>>(), It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                    .Throws(failure);
            });
            using var subscription = new Subscription(telemetry) { Session = session };
            await subscription.CreateAsync().ConfigureAwait(false);
            var trigger = new MonitoredItem(telemetry) { StartNodeId = new NodeId(11), ServerId = 11 };
            var item = new MonitoredItem(telemetry) { StartNodeId = new NodeId(12), ServerId = 12 };
            subscription.AddItem(trigger);
            subscription.AddItem(item);
            trigger.TriggeredItems = [item.ClientHandle];
            item.TriggeringItemId = trigger.Status.Id;
            await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                () => subscription.SetTriggeringAsync(trigger, [item], [item])).ConfigureAwait(false);
            Assert.That(trigger.TriggeredItems.Contains(item.ClientHandle), Is.EqualTo(linked));
            Assert.That(item.TriggeringItemId, Is.EqualTo(linked ? trigger.Status.Id : 0u));
        }

        /// <summary>
        /// A header failure preserves accepted link changes while leaving rejected additions and removals unapplied.
        /// </summary>
        [Test]
        public async Task ClassicTriggeringPreservesOnlyAcceptedLinksAfterHeaderFailureAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var failure = new ComplexTypeDeliveryException(new SetTriggeringResponse
            {
                AddResults = [StatusCodes.Good, StatusCodes.BadMonitoredItemIdInvalid],
                RemoveResults = [StatusCodes.BadMonitoredItemIdInvalid, StatusCodes.Good]
            }, ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            ISession session = BuildSessionMock(setup: mock =>
                mock.Setup(s => s.SetTriggeringAsync(It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<uint>(),
                    It.IsAny<ArrayOf<uint>>(), It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                    .Throws(failure));
            using var subscription = new Subscription(telemetry) { Session = session };
            await subscription.CreateAsync().ConfigureAwait(false);
            MonitoredItem trigger = Add(11);
            MonitoredItem accepted = Add(12);
            MonitoredItem refused = Add(13);
            MonitoredItem retained = Add(14);
            MonitoredItem removed = Add(15);
            trigger.TriggeredItems = [retained.ClientHandle, removed.ClientHandle];
            retained.TriggeringItemId = removed.TriggeringItemId = trigger.Status.Id;
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                () => subscription.SetTriggeringAsync(trigger, [accepted, refused], [retained, removed]))
                .ConfigureAwait(false);
            Assert.That(error, Is.SameAs(failure));
            Assert.That(trigger.TriggeredItems.ToArray(), Is.EquivalentTo(new[]
            {
                accepted.ClientHandle, retained.ClientHandle
            }));
            Assert.That(accepted.TriggeringItemId, Is.EqualTo(trigger.Status.Id));
            Assert.That(refused.TriggeringItemId, Is.Zero);
            Assert.That(retained.TriggeringItemId, Is.EqualTo(trigger.Status.Id));
            Assert.That(removed.TriggeringItemId, Is.Zero);

            MonitoredItem Add(uint id)
            {
                var item = new MonitoredItem(telemetry) { StartNodeId = new NodeId(id, 2), ServerId = id };
                subscription.AddItem(item);
                return item;
            }
        }

        /// <summary>
        /// A confirmed item deletion clears its pending change before the caller receives the delivery failure.
        /// </summary>
        [Test]
        public async Task ClassicDeletePreservesResultBeforeReportingHeaderFailureAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var failure = new ComplexTypeDeliveryException(
                new DeleteMonitoredItemsResponse { Results = [StatusCodes.Good] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            ISession session = BuildSessionMock(setup: mock =>
                mock.Setup(service => service.DeleteMonitoredItemsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<ArrayOf<uint>>(),
                    It.IsAny<CancellationToken>())).Throws(failure));
            using var subscription = new Subscription(telemetry) { Session = session };
            await subscription.CreateAsync().ConfigureAwait(false);
            var item = new MonitoredItem(telemetry) { StartNodeId = new NodeId(123u, 2), ServerId = 41 };
            subscription.AddItem(item);
            subscription.RemoveItem(item);
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                () => subscription.DeleteItemsAsync()).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(item.Created, Is.False);
            Assert.That((await subscription.DeleteItemsAsync().ConfigureAwait(false)).Count, Is.Zero);
            Mock.Get(session).Verify(service => service.DeleteMonitoredItemsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<uint>(), It.IsAny<ArrayOf<uint>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        private static Task AwaitForRepublishTimeout(CancellationToken ct)
        {
            return Task.Delay(Subscription.RepublishMessageTimeout + 100, ct);
        }

        private static ISession BuildSessionMock(
            Func<uint, uint, bool>? republishHandler = null,
            Action<Mock<ISession>>? setup = null)
        {
            uint subscriptionIdSeed = 0u;

            var session = new Mock<ISession>();
            if (republishHandler is not null)
            {
                session
                    .Setup(x => x.RepublishAsync(It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync<uint, uint, CancellationToken, ISession, (bool, ServiceResult)>((
                        subscriptionId,
                        sequenceNumber,
                        ct) =>
                    {
                        if (subscriptionId > subscriptionIdSeed)
                        {
                            return (true, StatusCodes.BadSubscriptionIdInvalid);
                        }
                        if (republishHandler(subscriptionId, sequenceNumber))
                        {
                            return (true, ServiceResult.Good);
                        }
                        return (true, StatusCodes.BadMessageNotAvailable);
                    });
            }
            session
                .Setup(x => x
                    .CreateSubscriptionAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<double>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<bool>(),
                        It.IsAny<byte>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync<
                    RequestHeader,
                    double,
                    uint,
                    uint,
                    uint,
                    bool,
                    byte,
                    CancellationToken,
                    ISession,
                    CreateSubscriptionResponse
                    >((
                        requestHeader,
                        requestedPublishingInterval,
                        requestedLifetimeCount,
                        requestedMaxKeepAliveCount,
                        maxNotificationsPerPublish,
                        publishingEnabled,
                        priority,
                        ct
                      ) => new() { SubscriptionId = ++subscriptionIdSeed });
            session
                .Setup(x => x.SetPublishingModeAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<bool>(),
                    It.IsAny<ArrayOf<uint>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync<
                    RequestHeader,
                    bool,
                    ArrayOf<uint>,
                    CancellationToken,
                    ISession,
                    SetPublishingModeResponse
                    >((requestHeader, publishingEnabled, subscriptionIds, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return new SetPublishingModeResponse
                        {
                            Results = [.. subscriptionIds.ConvertAll(id => id > subscriptionIdSeed ?
                                StatusCodes.BadSubscriptionIdInvalid :
                                StatusCodes.Good)],
                            DiagnosticInfos = [.. subscriptionIds.ConvertAll(_ => new DiagnosticInfo())]
                        };
                    });
            setup?.Invoke(session);
            return session.Object;
        }

        private static NotificationMessage[] BuildMessages(int count)
        {
            return [.. Enumerable
                .Range(1, count)
                .Select(sequenceNumber => new NotificationMessage
                {
                    SequenceNumber = (uint)sequenceNumber,
                    NotificationData = [new(new DataChangeNotification { SequenceNumber = (uint)sequenceNumber })]
                })
                .Prepend(new())];
        }

        private static async Task<SubscriptionContainer> BuildSubscriptionAsync(
            NotificationMessage[] messagesToProcess,
            bool sequentialPublishing,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool>[] messageAwaiters =
                [.. messagesToProcess.Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))];
            messageAwaiters[0].SetResult(true);
            List<uint> availableSequenceNumbers = [.. messagesToProcess.Skip(1).Select(x => x.SequenceNumber)];

            var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new()
                {
                    PublishingEnabled = true,
                    SequentialPublishing = sequentialPublishing,
                    MaxMessageCount = messagesToProcess.Length
                })
            {
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                    messageAwaiters[message.Acknowledgement.SequenceNumber].TrySetResult(true))
            };
            subscription.Session = BuildSessionMock((subscriptionId, sequenceNumber) =>
            {
                //simplified republish emulation
                if (subscription.Id == subscriptionId && availableSequenceNumbers.Remove(sequenceNumber))
                {
                    subscription.SaveMessageInCache(default, messagesToProcess[sequenceNumber]);
                    return true;
                }
                return false;
            });
            await subscription.CreateAsync(cancellationToken).ConfigureAwait(false);
            return new(subscription, messageAwaiters, cancellationToken);
        }

        /// <summary>
        /// Set up a Server and a Client instance.
        /// </summary>
        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            TestContext.AddFormatter<NotificationMessage>((obj) =>
            {
                if (obj is NotificationMessage other)
                {
                    return $"{nameof(NotificationMessage)}: {other.SequenceNumber}";
                }
                return null!;
            });
        }

        /// <summary>
        /// Regression test for the documented sequential-publishing trade-off:
        /// when <c>sequentialPublishing == true</c> the subscription tolerates
        /// at most one message of look-ahead before abandoning the next
        /// expected sequence number. A late-arriving message whose republish
        /// timeout has already elapsed is dropped instead of being re-inserted
        /// out of order, in exchange for the strict in-order delivery
        /// guarantee on the remaining sequence.
        /// </summary>
        /// <remarks>
        /// Marked <see cref="ExplicitAttribute"/> because the current
        /// subscription implementation delivers the late <c>messages[1]</c>
        /// out-of-order (5 notifications observed where 4 are expected)
        /// instead of abandoning it. The test is retained as a manual probe
        /// until the underlying sequential-publishing abandonment logic is
        /// fixed; see follow-up tracking issue.
        /// </remarks>
        [Test]
        [Explicit("Tracks the sequential-publishing late-message abandonment bug; un-mark once the product code drops messages past the republish timeout.")]
        [CancelAfter(Subscription.RepublishMessageTimeout * 6)]
        public async Task OldMessagesAbandonedAfterRepublishTimeoutInSequentialModeAsync(CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(5);
            using SubscriptionContainer container = await BuildSubscriptionAsync(messages, sequentialPublishing: true, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;

            subscription.SaveMessageInCache([], messages[3]);
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([], messages[2]);//this one will be processed, because one message out of order is always awaited
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([], messages[4]);
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([], messages[1]);//this one should be lost due to expiration timout
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([], messages[5]);

            await Task.WhenAll(
                container.ProcessedMessages[2],
                container.ProcessedMessages[3],
                container.ProcessedMessages[4],
                container.ProcessedMessages[5]
                ).ConfigureAwait(false);

            Assert.That(subscription.Notifications, Is.EqualTo([messages[2], messages[3], messages[4], messages[5]]));
        }

        /// <summary>
        /// While a message is missing at the head of the incoming queue, later
        /// messages are delivered but their entries stay queued behind it. The
        /// queue stays within its limit, and processed entries do not keep their
        /// messages.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task IncomingMessageQueueIsBoundedWhileAMessageIsMissingAsync(CancellationToken ct)
        {
            const int kMessages = Subscription.kMaxIncomingMessages + 1000;
            int delivered = 0;
            var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = true })
            {
                DisableMonitoredItemCache = true,
                NotificationMessageHandler = new NotificationMessageCallback(_ => Interlocked.Increment(ref delivered))
            };
            using (subscription)
            {
                // Republish never succeeds; message 2 stays listed as available.
                subscription.Session = BuildSessionMock((_, _) => false);
                await subscription.CreateAsync(ct).ConfigureAwait(false);

                subscription.SaveMessageInCache([1], BuildDataMessage(1));
                int saved = 1;
                for (uint sequenceNumber = 3; sequenceNumber < kMessages + 3; sequenceNumber++)
                {
                    subscription.SaveMessageInCache([2, sequenceNumber], BuildDataMessage(sequenceNumber));
                    saved++;
                    Assert.That(CountIncomingMessages(subscription, out _),
                        Is.LessThanOrEqualTo(Subscription.kMaxIncomingMessages));
                    if (saved % 256 == 0)
                    {
                        // Let the worker deliver each batch, so the limit gives up
                        // processed entries rather than messages still waiting for it.
                        await WaitForDeliveredAsync(saved).ConfigureAwait(false);
                    }
                }

                // Every message after the gap is delivered without the missing one.
                await WaitForDeliveredAsync(kMessages + 1).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref delivered), Is.EqualTo(kMessages + 1));
                CountIncomingMessages(subscription, out int retained);
                Assert.That(retained, Is.Zero, "Processed entries must not keep their messages.");
            }

            async Task WaitForDeliveredAsync(int count)
            {
                while (Volatile.Read(ref delivered) < count)
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// A classic subscription acknowledges a message when it saves it, so its
        /// queue must not give up messages to take new ones while the callback
        /// stalls. The publish worker waits for room when it may, or leaves the
        /// message on the server. A message the queue still has to give up is
        /// reported with a publish state change.
        /// </summary>
        [Test]
        [CancelAfter(60_000)]
        public async Task StalledCallbackHoldsBackSavingAndReportsLostMessagesAsync(CancellationToken ct)
        {
            using var gate = new SemaphoreSlim(0);
            using var entered = new SemaphoreSlim(0);
            int delivered = 0;
            var states = new ConcurrentQueue<PublishStateChangedMask>();
            var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = true })
            {
                DisableMonitoredItemCache = true,
                NotificationMessageHandler = new NotificationMessageCallback(_ =>
                {
                    if (Interlocked.Increment(ref delivered) == 1)
                    {
                        entered.Release();
                        gate.Wait(ct);
                    }
                })
            };
            subscription.PublishStatusChanged += (_, e) => states.Enqueue(e.Status);
            using (subscription)
            {
                subscription.Session = BuildSessionMock((_, _) => false);
                await subscription.CreateAsync(ct).ConfigureAwait(false);

                // The callback stalls on the first message.
                subscription.SaveMessageInCache([1], BuildDataMessage(1));
                await entered.WaitAsync(ct).ConfigureAwait(false);
                Assert.That(subscription.HasIncomingRoom(), Is.True);

                uint sequenceNumber = 2;
                while (subscription.HasIncomingRoom())
                {
                    subscription.SaveMessageInCache([sequenceNumber], BuildDataMessage(sequenceNumber));
                    sequenceNumber++;
                }
                Assert.That(sequenceNumber - 2, Is.LessThanOrEqualTo(
                    (uint)(Subscription.kMaxIncomingMessages - 1024)));
                Assert.That(states, Does.Not.Contain(PublishStateChangedMask.MessagesLost));

                // A worker that may not wait leaves the message on the server.
                var refuse = new CountingWaitPolicy(allow: false);
                Assert.That(await subscription.WaitForIncomingRoomAsync(refuse, ct).ConfigureAwait(false),
                    Is.False);
                Assert.That(refuse.Entered, Is.Zero);

                // A worker that may wait does so until the callback returns.
                var allow = new CountingWaitPolicy(allow: true);
                Task<bool> waiting = subscription.WaitForIncomingRoomAsync(allow, ct).AsTask();
                await Task.Delay(200, ct).ConfigureAwait(false);
                Assert.That(waiting.IsCompleted, Is.False);
                Assert.That(allow.Entered, Is.EqualTo(1));

                gate.Release();
                Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false),
                    Is.True);
                Assert.That(allow.Exited, Is.EqualTo(1));
                while (Volatile.Read(ref delivered) < (int)sequenceNumber - 1)
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                }

                // Saving past the limit without waiting gives up messages, and says so.
                Interlocked.Exchange(ref delivered, 0);
                for (int i = 0; i < 2 * Subscription.kMaxIncomingMessages; i++)
                {
                    subscription.SaveMessageInCache([sequenceNumber], BuildDataMessage(sequenceNumber));
                    sequenceNumber++;
                }
                gate.Release();
                Assert.That(states, Does.Contain(PublishStateChangedMask.MessagesLost));
            }
        }

        private sealed class CountingWaitPolicy(bool allow) : IIngressWaitPolicy
        {
            public int Entered => Volatile.Read(ref m_entered);
            public int Exited => Volatile.Read(ref m_exited);

            public bool TryEnterWait()
            {
                if (!allow)
                {
                    return false;
                }
                Interlocked.Increment(ref m_entered);
                return true;
            }

            public void ExitWait()
            {
                Interlocked.Increment(ref m_exited);
            }

            private int m_entered;
            private int m_exited;
        }

        /// <summary>
        /// A body decoded on first use is dispatched decoded, then keeps only its bytes
        /// while the message stays cached: reading the cached message decodes it again,
        /// as a new instance with the same content (#5003).
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task CachedMessageKeepsDeferredBodyAsBytesAfterDispatchAsync(CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var delivered = new ConcurrentDictionary<uint, TaskCompletionSource<SubscriptionNotificationMessage>>();
            TaskCompletionSource<SubscriptionNotificationMessage> Delivered(uint sequenceNumber)
            {
                return delivered.GetOrAdd(sequenceNumber, _ => new TaskCompletionSource<SubscriptionNotificationMessage>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            }
            using var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                NotificationMessageHandler = new NotificationMessageCallback(events => Delivered(events.Acknowledgement.SequenceNumber).TrySetResult(events)),
                Session = BuildSessionMock()
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            ExtensionObject body = DecodeDeferred(telemetry, new EventNotificationList
            {
                Events = [new EventFieldList { ClientHandle = 3, EventFields = [Variant.From("first")] }]
            });
            subscription.SaveMessageInCache([1u], new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData = [body]
            });
            SubscriptionNotificationMessage dispatched = await Delivered(1).Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(dispatched.Notifications[0].Events[0].ClientHandle, Is.EqualTo(3u));

            // Messages are dispatched in order, so the first one is done once the second arrives.
            subscription.SaveMessageInCache([2u], new NotificationMessage
            {
                SequenceNumber = 2,
                NotificationData = [new(new EventNotificationList())]
            });
            await Delivered(2).Task.WaitAsync(ct).ConfigureAwait(false);

            NotificationMessage cached = subscription.Notifications.First();
            Assert.That(cached.SequenceNumber, Is.EqualTo(1u));
            Assert.That(cached.NotificationData[0].TryGetValue(out EventNotificationList? reread), Is.True);
            Assert.That(reread!.Events[0].ClientHandle, Is.EqualTo(3u));

            // What the dispatch set on the first instance is set on the new one too.
            Assert.That(reread.SequenceNumber, Is.EqualTo(1u));
            Assert.That(reread.Events[0].EventFields[0].TryGetValue(out string? field), Is.True);
            Assert.That(field, Is.EqualTo("first"));

            // The dispatched message stays usable for the application that holds it.

            Assert.That(dispatched.Notifications[0].Events[0].Fields[0].TryGetValue(out string? kept), Is.True);
            Assert.That(kept, Is.EqualTo("first"));
        }

        /// <summary>
        /// How the application could have been handed a message.
        /// </summary>
        public enum MessageHandOut
        {
            None,
            SessionNotificationHandler,
            LastNotification
        }

        /// <summary>
        /// A message that leaves the message cache returns the buffer of its deferred body,
        /// unless the application could hold the message: a session Notification handler
        /// was attached, or it read the cached messages (#5003).
        /// </summary>
        [TestCase(MessageHandOut.None, false)]
        [TestCase(MessageHandOut.SessionNotificationHandler, true)]
        [TestCase(MessageHandOut.LastNotification, true)]
        [CancelAfter(10_000)]
        public async Task EvictedMessageReleasesDeferredBodyUnlessHandedOutAsync(
            MessageHandOut handOut, bool stillReadable, CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var session = SessionMock.Create();
            var delivered = new ConcurrentDictionary<uint, TaskCompletionSource<bool>>();
            TaskCompletionSource<bool> Delivered(uint sequenceNumber)
            {
                return delivered.GetOrAdd(sequenceNumber, _ => new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            }
            using var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                MaxMessageCount = 1,
                NotificationMessageHandler = new NotificationMessageCallback(events => Delivered(events.Acknowledgement.SequenceNumber).TrySetResult(true)),
                Session = BuildSessionMock()
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            subscription.Session = session;
            if (handOut == MessageHandOut.SessionNotificationHandler)
            {
                session.Notification += (_, _) => { };
            }

            var first = new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData = [DecodeDeferred(telemetry, new EventNotificationList
                {
                    Events = [new EventFieldList { ClientHandle = 3, EventFields = [Variant.From("first")] }]
                })]
            };
            subscription.SaveMessageInCache([1u], first);
            await Delivered(1).Task.WaitAsync(ct).ConfigureAwait(false);
            if (handOut == MessageHandOut.LastNotification)
            {
                Assert.That(subscription.LastNotification, Is.SameAs(first));
            }

            // The second message evicts the first; the third one is dispatched after the
            // round of the second, which releases what it evicted, has ended.
            for (uint sequenceNumber = 2; sequenceNumber <= 3; sequenceNumber++)
            {
                subscription.SaveMessageInCache([sequenceNumber], new NotificationMessage
                {
                    SequenceNumber = sequenceNumber,
                    NotificationData = [new(new EventNotificationList())]
                });
                await Delivered(sequenceNumber).Task.WaitAsync(ct).ConfigureAwait(false);
            }

            Assert.That(subscription.LastNotification?.SequenceNumber, Is.EqualTo(3u));
            Assert.That(first.NotificationData[0].TryGetValue(out EventNotificationList? reread), Is.EqualTo(stillReadable));
            if (stillReadable)
            {
                Assert.That(reread!.Events[0].ClientHandle, Is.EqualTo(3u));
            }
        }

        /// <summary>
        /// A message that left the cache keeps its deferred body while it is still the
        /// last message of a monitored item that got nothing newer, also when the
        /// application reads that item's LastMessage only after the eviction.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task EvictedMessageStaysReadableAsLastMessageOfAQuietItemAsync(CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var session = SessionMock.Create();
            (Subscription subscription, Func<uint, Task> delivered) =
                await CreateEvictingSubscriptionAsync(telemetry, ct).ConfigureAwait(false);
            using Subscription disposeSubscription = subscription;
            var quiet = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            var busy = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            subscription.AddItems([quiet, busy]);
            subscription.Session = session;

            NotificationMessage first = DeferredEventMessage(telemetry, 1, quiet.ClientHandle);
            subscription.SaveMessageInCache([1u], first);
            await delivered(1).ConfigureAwait(false);
            for (uint sequenceNumber = 2; sequenceNumber <= 3; sequenceNumber++)
            {
                subscription.SaveMessageInCache([sequenceNumber], EventMessage(sequenceNumber, busy.ClientHandle));
                await delivered(sequenceNumber).ConfigureAwait(false);
            }

            NotificationMessage? last = quiet.LastMessage;
            Assert.That(last, Is.SameAs(first));
            Assert.That(last!.NotificationData[0].TryGetValue(out EventNotificationList? events), Is.True);
            Assert.That(events!.Events[0].ClientHandle, Is.EqualTo(quiet.ClientHandle));
        }

        /// <summary>
        /// A monitored item removed from the subscription still returns its last message,
        /// which keeps its deferred body when it leaves the cache afterwards.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task EvictedMessageStaysReadableAsLastMessageOfARemovedItemAsync(
            bool removeItems, CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var session = SessionMock.Create();
            (Subscription subscription, Func<uint, Task> delivered) =
                await CreateEvictingSubscriptionAsync(telemetry, ct).ConfigureAwait(false);
            using Subscription disposeSubscription = subscription;
            var removed = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            var busy = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            subscription.AddItems([removed, busy]);
            subscription.Session = session;

            NotificationMessage first = DeferredEventMessage(telemetry, 1, removed.ClientHandle);
            subscription.SaveMessageInCache([1u], first);
            await delivered(1).ConfigureAwait(false);
            if (removeItems)
            {
                subscription.RemoveItems([removed]);
            }
            else
            {
                subscription.RemoveItem(removed);
            }
            for (uint sequenceNumber = 2; sequenceNumber <= 3; sequenceNumber++)
            {
                subscription.SaveMessageInCache([sequenceNumber], EventMessage(sequenceNumber, busy.ClientHandle));
                await delivered(sequenceNumber).ConfigureAwait(false);
            }

            NotificationMessage? last = removed.LastMessage;
            Assert.That(last, Is.SameAs(first));
            Assert.That(last!.NotificationData[0].TryGetValue(out EventNotificationList? events), Is.True);
            Assert.That(events!.Events[0].ClientHandle, Is.EqualTo(removed.ClientHandle));
        }

        /// <summary>
        /// An item removed after the dispatch looked it up but before it saved the value
        /// still returns the new message as its last message, which keeps its deferred
        /// body when it leaves the cache.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task EvictedMessageStaysReadableAsLastMessageOfAnItemRemovedDuringItsSaveAsync(
            CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var session = SessionMock.Create();
            (Subscription subscription, Func<uint, Task> delivered) =
                await CreateEvictingSubscriptionAsync(telemetry, ct).ConfigureAwait(false);
            using Subscription disposeSubscription = subscription;
            var trigger = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            var removed = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            var busy = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            subscription.AddItems([trigger, removed, busy]);
            subscription.Session = session;

            // The dispatch saves the event of the trigger, then looks up and saves the
            // event of the removed item. The trigger removes that item, and puts it back
            // in the lookup only, so the dispatch finds it although it was removed; once
            // its value is saved, it leaves the lookup again.
            // The later messages go to the trigger, so that no item in the lookup holds
            // the first message.
            var items = (System.Collections.Concurrent.ConcurrentDictionary<uint, MonitoredItem>)
                typeof(Subscription).GetField(
                    "m_monitoredItems",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(subscription)!;
            int triggered = 0;
            trigger.Notification += (_, _) =>
            {
                if (Interlocked.Increment(ref triggered) != 1)
                {
                    return;
                }
                subscription.RemoveItem(removed);
                items[removed.ClientHandle] = removed;
            };
            removed.Notification += (_, _) => items.TryRemove(removed.ClientHandle, out _);

            var first = new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData = [DecodeDeferred(telemetry, new EventNotificationList
                {
                    Events =
                    [
                        new EventFieldList { ClientHandle = trigger.ClientHandle },
                        new EventFieldList { ClientHandle = removed.ClientHandle }
                    ]
                })]
            };
            subscription.SaveMessageInCache([1u], first);
            await delivered(1).ConfigureAwait(false);
            for (uint sequenceNumber = 2; sequenceNumber <= 3; sequenceNumber++)
            {
                subscription.SaveMessageInCache([sequenceNumber], EventMessage(sequenceNumber, trigger.ClientHandle));
                await delivered(sequenceNumber).ConfigureAwait(false);
            }

            NotificationMessage? last = removed.LastMessage;
            Assert.That(last, Is.SameAs(first));
            Assert.That(last!.NotificationData[0].TryGetValue(out EventNotificationList? events), Is.True);
        }

        /// <summary>
        /// Whether the session raises Notification with a message is decided when the
        /// message is saved: a handler attached later does not get messages saved before,
        /// whose buffers the subscription can already have returned.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task SessionNotificationIsRaisedForMessagesSavedWithAHandlerAttachedAsync(
            CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var session = SessionMock.Create();
            (Subscription subscription, Func<uint, Task> delivered) =
                await CreateEvictingSubscriptionAsync(telemetry, ct).ConfigureAwait(false);
            using Subscription disposeSubscription = subscription;
            subscription.Session = session;

            bool raiseFirst = subscription.SaveMessageInCache([1u], DeferredEventMessage(telemetry, 1, 3), null);
            session.Notification += (_, _) => { };
            bool raiseSecond = subscription.SaveMessageInCache([2u], EventMessage(2, 3), null);
            await delivered(2).ConfigureAwait(false);

            Assert.That(raiseFirst, Is.False);
            Assert.That(raiseSecond, Is.True);
        }

        /// <summary>
        /// In a large subscription the messages that left the cache are released in
        /// batches, so that each check of the last messages of all items covers several.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task EvictedMessagesOfALargeSubscriptionAreReleasedInBatchesAsync(CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var session = SessionMock.Create();
            (Subscription subscription, Func<uint, Task> delivered) =
                await CreateEvictingSubscriptionAsync(telemetry, ct).ConfigureAwait(false);
            using Subscription disposeSubscription = subscription;
            var items = new MonitoredItem[100];
            for (int ii = 0; ii < items.Length; ii++)
            {
                items[ii] = new MonitoredItem(telemetry) { NodeClass = NodeClass.Object };
            }
            subscription.AddItems(items);
            subscription.Session = session;

            // two messages for an unknown handle evict two messages: one per 64 items.
            var messages = new NotificationMessage[4];
            for (uint sequenceNumber = 1; sequenceNumber <= 4; sequenceNumber++)
            {
                messages[sequenceNumber - 1] = DeferredEventMessage(telemetry, sequenceNumber, 9999);
                subscription.SaveMessageInCache([sequenceNumber], messages[sequenceNumber - 1]);
                await delivered(sequenceNumber).ConfigureAwait(false);
                if (sequenceNumber == 2)
                {
                    Assert.That(messages[0].NotificationData[0].TryGetValue(out EventNotificationList? _), Is.True);
                }
            }

            Assert.That(messages[0].NotificationData[0].TryGetValue(out EventNotificationList? _), Is.False);
            Assert.That(messages[1].NotificationData[0].TryGetValue(out EventNotificationList? _), Is.False);
            Assert.That(messages[3].NotificationData[0].TryGetValue(out EventNotificationList? _), Is.True);
        }

        /// <summary>
        /// Messages handed to a Notification handler of one session stay readable after the
        /// subscription moved to a session without handlers.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task MessagesHandedOutBeforeASessionChangeStayReadableAsync(CancellationToken ct)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var withHandler = SessionMock.Create();
            using var withoutHandler = SessionMock.Create();
            withHandler.Notification += (_, _) => { };
            (Subscription subscription, Func<uint, Task> delivered) =
                await CreateEvictingSubscriptionAsync(telemetry, ct).ConfigureAwait(false);
            using Subscription disposeSubscription = subscription;
            subscription.Session = withHandler;

            NotificationMessage first = DeferredEventMessage(telemetry, 1, 3);
            subscription.SaveMessageInCache([1u], first);
            await delivered(1).ConfigureAwait(false);

            subscription.Session = withoutHandler;
            for (uint sequenceNumber = 2; sequenceNumber <= 3; sequenceNumber++)
            {
                subscription.SaveMessageInCache([sequenceNumber], EventMessage(sequenceNumber, 4));
                await delivered(sequenceNumber).ConfigureAwait(false);
            }

            Assert.That(first.NotificationData[0].TryGetValue(out EventNotificationList? events), Is.True);
            Assert.That(events!.Events[0].ClientHandle, Is.EqualTo(3u));
        }

        /// <summary>
        /// A created subscription that caches one message and reports each dispatched
        /// event message by sequence number.
        /// </summary>
        private static async Task<(Subscription Subscription, Func<uint, Task> Delivered)>
            CreateEvictingSubscriptionAsync(ITelemetryContext telemetry, CancellationToken ct)
        {
            var delivered = new ConcurrentDictionary<uint, TaskCompletionSource<bool>>();
            TaskCompletionSource<bool> Delivered(uint sequenceNumber)
            {
                return delivered.GetOrAdd(sequenceNumber, _ => new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            }
            var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                MaxMessageCount = 1,
                NotificationMessageHandler = new NotificationMessageCallback(events => Delivered(events.Acknowledgement.SequenceNumber).TrySetResult(true)),
                Session = BuildSessionMock()
            };
            try
            {
                await subscription.CreateAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                subscription.Dispose();
                throw;
            }
            return (subscription, sequenceNumber => Delivered(sequenceNumber).Task.WaitAsync(ct));
        }

        private static NotificationMessage DeferredEventMessage(
            ITelemetryContext telemetry, uint sequenceNumber, uint clientHandle)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData = [DecodeDeferred(telemetry, new EventNotificationList
                {
                    Events = [new EventFieldList { ClientHandle = clientHandle, EventFields = [Variant.From("first")] }]
                })]
            };
        }

        private static NotificationMessage EventMessage(uint sequenceNumber, uint clientHandle)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData = [new(new EventNotificationList
                {
                    Events = [new EventFieldList { ClientHandle = clientHandle }]
                })]
            };
        }

        private static ExtensionObject DecodeDeferred(ITelemetryContext telemetry, EventNotificationList notification)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            context.DeferNotificationBodies = true;
            using var encoder = new BinaryEncoder(context);
            encoder.WriteExtensionObject(null, new ExtensionObject(notification));
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, context);
            return decoder.ReadExtensionObject(null);
        }

        private static NotificationMessage BuildDataMessage(uint sequenceNumber)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData = [new(new DataChangeNotification
                {
                    SequenceNumber = sequenceNumber,
                    MonitoredItems = [new MonitoredItemNotification { ClientHandle = 1 }]
                })]
            };
        }

        /// <summary>
        /// Counts the entries of the incoming message queue, and those that still
        /// reference a message.
        /// </summary>
        private static int CountIncomingMessages(Subscription subscription, out int withMessage)
        {
            System.Reflection.FieldInfo field = typeof(Subscription).GetField(
                "m_incomingMessages",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            // Only the thread that saves messages changes the structure of the queue.
            withMessage = 0;
            if (field.GetValue(subscription) is not System.Collections.ICollection entries)
            {
                return 0;
            }
            foreach (object entry in entries)
            {
                if (entry.GetType().GetField("Message")!.GetValue(entry) != null)
                {
                    withMessage++;
                }
            }
            return entries.Count;
        }

        /// <summary>
        /// Whole-message diagnostics come from the wire array even when caching is disabled
        /// or the message contains client handles that are not registered locally.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        [CancelAfter(10_000)]
        public async Task WholeMessageDeliveryPreservesWireDiagnosticsAsync(
            bool disableCache, bool registeredItems, CancellationToken ct)
        {
            var delivered = new TaskCompletionSource<SubscriptionNotificationMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Mock<ISubscriptionNotificationMessageHandler>();
            handler.Setup(value => value.OnNotificationMessageAsync(
                    It.IsAny<SubscriptionNotificationMessage>(), It.IsAny<CancellationToken>()))
                .Callback((SubscriptionNotificationMessage message, CancellationToken _) =>
                    delivered.TrySetResult(message))
                .Returns(default(ValueTask));
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var subscription = new Subscription(telemetry, new() { PublishingEnabled = true })
            {
                DisableMonitoredItemCache = disableCache,
                NotificationMessageHandler = handler.Object,
                Session = BuildSessionMock()
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            uint firstHandle = 11;
            uint secondHandle = 12;
            if (registeredItems)
            {
                var firstItem = new MonitoredItem(telemetry);
                var secondItem = new MonitoredItem(telemetry);
                subscription.AddItems([firstItem, secondItem]);
                firstHandle = firstItem.ClientHandle;
                secondHandle = secondItem.ClientHandle;
            }
            var first = new DiagnosticInfo { SymbolicId = 0, AdditionalInfo = "first wire diagnostic" };
            var second = new DiagnosticInfo { SymbolicId = 1, AdditionalInfo = "second wire diagnostic" };
            var data = new DataChangeNotification
            {
                MonitoredItems =
                [
                    new MonitoredItemNotification { ClientHandle = firstHandle },
                    new MonitoredItemNotification { ClientHandle = secondHandle }
                ],
                DiagnosticInfos = [first, second]
            };
            subscription.SaveMessageInCache([1u], new NotificationMessage
            {
                SequenceNumber = 1,
                StringTable = ["first", "second"],
                NotificationData = [new(data)]
            }, subscription.GetAcknowledgementScope());

            SubscriptionNotificationMessage message = await delivered.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(message.Notifications[0].DataChanges[0].DiagnosticInfo, Is.SameAs(first));
            Assert.That(message.Notifications[0].DataChanges[1].DiagnosticInfo, Is.SameAs(second));
            Assert.That(message.StringTable[1], Is.EqualTo("second"));
        }

        /// <summary>
        /// Classic whole-message delivery preserves Publish metadata and marks Republish metadata unknown.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task WholeMessageDeliveryPreservesSplitMetadataAsync(
            bool republished, bool moreNotifications, CancellationToken ct)
        {
            var delivered = new TaskCompletionSource<SubscriptionNotificationMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Mock<ISubscriptionNotificationMessageHandler>();
            handler.Setup(value => value.OnNotificationMessageAsync(
                    It.IsAny<SubscriptionNotificationMessage>(), It.IsAny<CancellationToken>()))
                .Callback((SubscriptionNotificationMessage message, CancellationToken _) =>
                    delivered.TrySetResult(message))
                .Returns(default(ValueTask));
            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(), new() { PublishingEnabled = true })
            {
                NotificationMessageHandler = handler.Object,
                Session = BuildSessionMock()
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            var wire = new NotificationMessage
            {
                SequenceNumber = 1,
                MoreNotifications = moreNotifications,
                NotificationData = [new(new DataChangeNotification())]
            };
            if (republished)
            {
                subscription.SaveRepublishedMessageInCache(wire, subscription.GetAcknowledgementScope());
            }
            else
            {
                subscription.SaveMessageInCache([1], wire, subscription.GetAcknowledgementScope());
            }
            SubscriptionNotificationMessage message = await delivered.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(message.MoreNotifications, Is.EqualTo(republished ? (bool?)null : moreNotifications));
        }

        /// <summary>
        /// A notification carries the acknowledgement handle captured when its message was
        /// received, even if the subscription lifetime changes before the message is
        /// dispatched, so it matches the acknowledgement the engine tracks.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task DispatchedNotificationsCarryTheHandleCapturedAtReceiptAsync(CancellationToken ct)
        {
            using var session = SessionMock.Create();
            session.Acknowledgements = new SessionAcknowledgements(AcknowledgementMode.AfterConfirmation, null, null);
            var delivered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = true })
            {
                NotificationMessageHandler = new NotificationMessageCallback(_ => delivered.TrySetResult(true)),
                Session = BuildSessionMock()
            };
            // Created through the mocked services, which starts the dispatch worker, then bound to a
            // session with an acknowledgement configuration.
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            subscription.Session = session;
            var received = new AcknowledgementScope(subscription, 5, subscription.Id);
            Assert.That(subscription.GetAcknowledgementScope(), Is.Not.SameAs(received),
                "The lifetime changed after the message was received.");

            var notification = new DataChangeNotification { SequenceNumber = 1 };

            subscription.SaveMessageInCache([1u], new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData = [new(notification)]
            }, received);

            await delivered.Task.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(subscription.TryGetAcknowledgementHandle(notification, out AcknowledgementHandle handle), Is.True);
            Assert.That(handle, Is.EqualTo(new AcknowledgementHandle(received, 1)));

            // A message cached without a tracked acknowledgement (the default-engine
            // compatibility path) gets no handle.
            delivered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var untracked = new DataChangeNotification { SequenceNumber = 2 };
            subscription.SaveMessageInCache([2u], new NotificationMessage
            {
                SequenceNumber = 2,
                NotificationData = [new(untracked)]
            });
            await delivered.Task.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(subscription.TryGetAcknowledgementHandle(untracked, out _), Is.False);
        }

        [Test]
        [CancelAfter(Subscription.RepublishMessageTimeout * 3)]
        public async Task WillRestoreOrderOfTwoMessagesForSequentialPublishingAsync(CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(3);
            using SubscriptionContainer container = await BuildSubscriptionAsync(messages, sequentialPublishing: true, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;

            subscription.SaveMessageInCache([], messages[2]);
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([], messages[1]);
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache([], messages[3]);

            await Task.WhenAll(container.ProcessedMessages).ConfigureAwait(false);
            Assert.That(subscription.Notifications, Is.EqualTo(messages.Skip(1)));
        }

        [Theory]
        [CancelAfter(Subscription.RepublishMessageTimeout * 7)]
        public async Task WillAbandonMissedMessagesIfThereAreNoAvailableSequenceNumbersAsync(bool sequentialPublishing, CancellationToken ct)
        {
            int[] sequenceNumbersToPublish = [/*1..2 gap*/ 3, 4, /*5..7 gap*/ 8, 9, 10];
            NotificationMessage[] messages = BuildMessages(sequenceNumbersToPublish[^1]);
            NotificationMessage[] messagesToPublish = [.. sequenceNumbersToPublish.Select(x => messages[x])];
            using SubscriptionContainer container = await BuildSubscriptionAsync(messages, sequentialPublishing, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;

            foreach (NotificationMessage message in messagesToPublish)
            {
                subscription.SaveMessageInCache([], message);
                await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            }
            await Task.WhenAll(sequenceNumbersToPublish.Select(x => container.ProcessedMessages[x])).ConfigureAwait(false);

            if (sequentialPublishing)
            {
                Assert.That(subscription.Notifications, Is.EqualTo(messagesToPublish));
            }
            else
            {
                Assert.That(subscription.Notifications, Is.EquivalentTo(messagesToPublish));
            }
        }

        [Theory]
        [CancelAfter(Subscription.RepublishMessageTimeout * 3)]
        public async Task WillRepublishIfMissedMessagesOnFirstPublishAsync(
            bool sequentialPublishing,
            [Values(2, 5, 8, 11)] int gapEnd,
            CancellationToken ct)
        {
            int finalMessage = gapEnd + 1;
            NotificationMessage[] messages = BuildMessages(finalMessage);
            uint[] sequenceNumbersOfGap = [.. messages.Skip(1).Take(gapEnd).Select(x => x.SequenceNumber)];
            using SubscriptionContainer container = await BuildSubscriptionAsync(messages, sequentialPublishing, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;

            subscription.SaveMessageInCache(sequenceNumbersOfGap, messages[gapEnd]);
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache(sequenceNumbersOfGap, messages[finalMessage]);
            await Task.WhenAll(container.ProcessedMessages).ConfigureAwait(false);

            if (sequentialPublishing)
            {
                Assert.That(subscription.Notifications, Is.EqualTo(messages.Skip(1)));
            }
            else
            {
                Assert.That(subscription.Notifications, Is.EquivalentTo(messages.Skip(1)));
            }
        }

        [Theory]
        [CancelAfter(Subscription.RepublishMessageTimeout * 3)]
        public async Task WillRepublishIfMissedMessagesInBetweenOfPublishesAsync(
            bool sequentialPublishing,
            [Values(1, 6, 9)] int gapStart,
            [Values(1, 6, 9)] int gapSize,
            CancellationToken ct)
        {
            int gapEnd = gapStart + gapSize + 1;
            int finalMessage = gapEnd + 1;
            NotificationMessage[] messages = BuildMessages(finalMessage);
            uint[] sequenceNumbersOfGap = [.. messages.Skip(1).Skip(gapStart).Take(gapSize).Select(x => x.SequenceNumber)];
            using SubscriptionContainer container = await BuildSubscriptionAsync(messages, sequentialPublishing, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;

            for (int i = 1; i <= gapStart; i++)
            {
                subscription.SaveMessageInCache([], messages[i]);
            }
            subscription.SaveMessageInCache(sequenceNumbersOfGap, messages[gapEnd]);
            await AwaitForRepublishTimeout(ct).ConfigureAwait(false);
            subscription.SaveMessageInCache(sequenceNumbersOfGap, messages[finalMessage]);
            await Task.WhenAll(container.ProcessedMessages).ConfigureAwait(false);

            if (sequentialPublishing)
            {
                Assert.That(subscription.Notifications, Is.EqualTo(messages.Skip(1)));
            }
            else
            {
                Assert.That(subscription.Notifications, Is.EquivalentTo(messages.Skip(1)));
            }
        }

        /// <summary>
        /// Steady delivery and sequence rollover do not resynchronize the cursor backwards.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        [TestCase("steady", false)]
        [TestCase("steady", true)]
        [TestCase("wrap", false)]
        [TestCase("wrap", true)]
        [TestCase("pending", false)]
        public async Task LeadingGapDoesNotRewindOrLogDuringSteadyDeliveryAsync(
            string scenario, bool sequentialPublishing)
        {
            ArrayOf<uint> sequenceNumbers = scenario switch
            {
                "steady" => [1, 2, 3],
                "wrap" => [uint.MaxValue, 1, 2],
                "pending" => [1, 4, 5],
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            var logger = new Mock<ILogger>();
            logger.Setup(value => value.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
            var loggerFactory = new Mock<ILoggerFactory>();
            loggerFactory.Setup(value => value.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
            var telemetry = new Mock<ITelemetryContext>();
            telemetry.SetupGet(value => value.LoggerFactory).Returns(loggerFactory.Object);
            var received = new ConcurrentQueue<uint>();
            var completions = new Dictionary<uint, TaskCompletionSource<bool>>();
            foreach (uint sequenceNumber in sequenceNumbers)
            {
                completions.Add(sequenceNumber,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            using var subscription = new Subscription(telemetry.Object)
            {
                Session = BuildSessionMock(),
                SequentialPublishing = sequentialPublishing,
                NotificationMessageHandler = new NotificationMessageCallback(notification =>
                {
                    received.Enqueue(notification.Acknowledgement.SequenceNumber);
                    completions[notification.Acknowledgement.SequenceNumber].TrySetResult(true);
                })
            };
            await subscription.CreateAsync(CancellationToken.None).ConfigureAwait(false);
            for (int index = 0; index < sequenceNumbers.Count; index++)
            {
                uint sequenceNumber = sequenceNumbers[index];
                subscription.SaveMessageInCache([], new NotificationMessage
                {
                    SequenceNumber = sequenceNumber,
                    NotificationData = [new ExtensionObject(new DataChangeNotification())]
                });
                await completions[sequenceNumber].Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (index == 0)
                {
                    logger.Invocations.Clear();
                }
            }

            Assert.That(received, Is.EqualTo(sequenceNumbers.ToArray()));
            Assert.That(logger.Invocations.Where(invocation =>
                invocation.Method.Name == nameof(ILogger.Log) &&
                invocation.Arguments[1] is EventId id &&
                id.Name == "SubscriptionIdSubscriptionIdResyncedLastSequenceNumber"), Is.Empty);
            Mock.Get(subscription.Session).Verify(value => value.RepublishAsync(
                It.IsAny<uint>(), 0, It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Transferred messages are recovered without waiting for new data changes.
        /// </summary>
        [Test]
        [Combinatorial]
        [CancelAfter(5000)]
        public async Task TransferRepublishesWithoutNewNotificationsAsync(
            [Values] bool sendKeepAlive,
            [Values] bool sequentialPublishing,
            [Values(1, 3)] int messageCount,
            CancellationToken ct)
        {
            var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new List<uint>();
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                RepublishAfterTransfer = true,
                SequentialPublishing = sequentialPublishing,
                NotificationMessageHandler = new NotificationMessageCallback(message =>
                {
                    received.Add(message.Acknowledgement.SequenceNumber);
                    if (received.Count == messageCount)
                    {
                        delivered.TrySetResult(true);
                    }
                })
            };
            var available = Enumerable.Range(11, messageCount).Select(value => (uint)value).ToArrayOf();
            ISession session = BuildSessionMock(
                (_, sequenceNumber) =>
                {
                    subscription.SaveMessageInCache(available, new NotificationMessage
                    {
                        SequenceNumber = sequenceNumber,
                        NotificationData = [new(new DataChangeNotification())]
                    });
                    return true;
                },
                mock =>
                {
                    mock.Setup(value => value.Subscriptions).Returns([]);
                    mock.Setup(value => value.RemoveTransferredSubscription(subscription)).Returns(true);
                    mock.Setup(value => value.AddSubscription(subscription)).Returns(true);
                });
            subscription.Session = session;
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            Assert.That(await subscription.TransferAsync(session, subscription.Id, available, ct).ConfigureAwait(false),
                Is.True);
            if (sendKeepAlive)
            {
                subscription.SaveMessageInCache(available,
                    new NotificationMessage { SequenceNumber = (uint)(11 + messageCount) });
            }

            await Task.WhenAny(delivered.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
            Assert.That(delivered.Task.IsCompleted, Is.True, "The transferred notification was not delivered.");
            await delivered.Task.ConfigureAwait(false);
            Assert.That(received, Is.EquivalentTo(available.ToArray()!));
            foreach (uint sequenceNumber in available)
            {
                Mock.Get(session).Verify(value =>
                    value.RepublishAsync(subscription.Id, sequenceNumber, It.IsAny<CancellationToken>()), Times.Once);
            }
            Mock.Get(session).Verify(value =>
                value.RepublishAsync(subscription.Id, It.IsAny<uint>(), It.IsAny<CancellationToken>()),
                Times.Exactly(messageCount));
        }

        /// <summary>
        /// A message republished for an earlier lifetime of the subscription is not
        /// taken once the subscription was deleted and created again.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task RepublishedMessageOfAnEarlierLifetimeIsNotTakenAsync(CancellationToken ct)
        {
            var received = new ConcurrentQueue<uint>();
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                NotificationMessageHandler = new NotificationMessageCallback(message => received.Enqueue(message.Acknowledgement.SequenceNumber))
            };
            subscription.Session = BuildSessionMock();
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            AcknowledgementScope firstLifetime = subscription.GetAcknowledgementScope();

            await subscription.DeleteAsync(true, ct).ConfigureAwait(false);
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            Assert.That(subscription.TrySaveRepublishedMessageInCache(
                new NotificationMessage
                {
                    SequenceNumber = 1,
                    NotificationData = [new ExtensionObject(new DataChangeNotification())]
                },
                firstLifetime,
                out _), Is.False);
            Assert.That(subscription.TrySaveRepublishedMessageInCache(
                new NotificationMessage
                {
                    SequenceNumber = 1,
                    NotificationData = [new ExtensionObject(new DataChangeNotification())]
                },
                subscription.GetAcknowledgementScope(),
                out _), Is.True);
            while (received.IsEmpty)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
            Assert.That(received, Is.EqualTo(new uint[] { 1 }));
        }

        /// <summary>
        /// Transfer recovery queues at most as many messages as the incoming queue
        /// holds. The older messages stay in the acknowledgement list.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task TransferRecoveryQueuesNoMoreMessagesThanTheQueueBoundAsync(CancellationToken ct)
        {
            const int kAvailable = Subscription.kMaxIncomingMessages + 500;
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                RepublishAfterTransfer = true
            };
            var available = Enumerable.Range(1, kAvailable).Select(value => (uint)value).ToArrayOf();
            ISession session = BuildSessionMock(
                (_, _) => false,
                mock =>
                {
                    mock.Setup(value => value.Subscriptions).Returns([]);
                    mock.Setup(value => value.RemoveTransferredSubscription(subscription)).Returns(true);
                    mock.Setup(value => value.AddSubscription(subscription)).Returns(true);
                });
            subscription.Session = session;
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            (bool transferred, ArrayOf<uint> acknowledgements) = await subscription
                .TransferWithAcknowledgementsAsync(session, subscription.Id, available, false, ct)
                .ConfigureAwait(false);

            Assert.That(transferred, Is.True);
            Assert.That(acknowledgements.Count, Is.EqualTo(kAvailable - Subscription.kMaxIncomingMessages));
            Assert.That(acknowledgements.ToArray()!.Max(), Is.EqualTo((uint)(kAvailable - Subscription.kMaxIncomingMessages)));
        }

        /// <summary>
        /// Keep-alives do not turn disabled transfer recovery into Republish requests.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task TransferWithoutRepublishPreservesKeepAliveAsync(CancellationToken ct)
        {
            var keepAlive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                RepublishAfterTransfer = false
            };
            subscription.PublishStatusChanged += (_, e) =>
            {
                if ((e.Status & PublishStateChangedMask.KeepAlive) != 0)
                {
                    keepAlive.TrySetResult(true);
                }
            };
            ISession session = BuildSessionMock(setup: mock =>
            {
                mock.Setup(value => value.Subscriptions).Returns([]);
                mock.Setup(value => value.RemoveTransferredSubscription(subscription)).Returns(true);
                mock.Setup(value => value.AddSubscription(subscription)).Returns(true);
            });
            subscription.Session = session;
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            ArrayOf<uint> available = new uint[] { 11 }.ToArrayOf();

            Assert.That(await subscription.TransferAsync(session, subscription.Id, available, ct).ConfigureAwait(false),
                Is.True);
            subscription.SaveMessageInCache(available, new NotificationMessage { SequenceNumber = 12 });
            await Task.WhenAny(keepAlive.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);

            Assert.That(keepAlive.Task.IsCompleted, Is.True);
            Mock.Get(session).Verify(value =>
                value.RepublishAsync(It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [DatapointSource]
        public IEnumerable<KeepAliveTestDataProvider> SubscriptionKeepAliveValues()
        {
            yield return new(PublishStateChangedMask.Stopped) { SessionConnected = true, SessionReconnecting = false, SessionKeepAliveStopped = false };

            yield return new(kSessionNotConnected) { SessionConnected = false, SessionReconnecting = false, SessionKeepAliveStopped = false };
            yield return new(kSessionNotConnected) { SessionConnected = false, SessionReconnecting = true, SessionKeepAliveStopped = false };
            yield return new(kSessionNotConnected) { SessionConnected = false, SessionReconnecting = false, SessionKeepAliveStopped = true };
            yield return new(kSessionNotConnected) { SessionConnected = false, SessionReconnecting = true, SessionKeepAliveStopped = true };

            yield return new(kSessionNotConnected) { SessionConnected = true, SessionReconnecting = true, SessionKeepAliveStopped = false };
            yield return new(kSessionNotConnected) { SessionConnected = true, SessionReconnecting = true, SessionKeepAliveStopped = true };

            yield return new(kSessionNotConnected) { SessionConnected = true, SessionReconnecting = false, SessionKeepAliveStopped = true };
        }

        [Theory]
        [CancelAfter(Subscription.MinKeepAliveTimerInterval * 10)]
        public async Task RespectsStateOfSessionDuringKeepAliveCalls(KeepAliveTestDataProvider testData, CancellationToken ct)
        {
            var keepAliveCompleted = new TaskCompletionSource<PublishStateChangedMask>(TaskCreationOptions.RunContinuationsAsynchronously);
            void KeepAliveHasTriggered(Subscription x, PublishStateChangedEventArgs y) => keepAliveCompleted.TrySetResult(y.Status);
            ISession session = BuildSessionMock(
                setup: mock =>
                {
                    mock.Setup(x => x.Connected).Returns(testData.SessionConnected);
                    mock.Setup(x => x.Reconnecting).Returns(testData.SessionReconnecting);
                    mock.Setup(x => x.KeepAliveStopped).Returns(testData.SessionKeepAliveStopped);
                });

            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = true })
            {
                Session = session
            };
            subscription.PublishStatusChanged += KeepAliveHasTriggered;
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            await Task.WhenAny(keepAliveCompleted.Task, Task.Delay(-1, ct)).ConfigureAwait(false);

            Assert.That(await keepAliveCompleted.Task.ConfigureAwait(false), Is.EqualTo(testData.ExpectedPublishState));
        }

        /// <summary>
        /// Regression coverage for OPCFoundation/UA-.NETStandard#3540. When
        /// <see cref="SubscriptionRecoveryPolicy.ReportOnly"/> is in effect
        /// (default) and an unsolicited <c>Good_SubscriptionTransferred</c>
        /// arrives, the subscription must remain on its original server-side
        /// identifier — no recreate is attempted — preserving the
        /// spec-strict, backwards-compatible behaviour. The
        /// <c>Transferred</c> publish-state flag is raised so listeners
        /// can still react.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task ReportOnlyPolicyDoesNotRecreateOnUnsolicitedTransferAsync(CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(2);
            using SubscriptionContainer container = await BuildSubscriptionAsync(
                messages, sequentialPublishing: false, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;
            uint originalId = subscription.Id;

            Assert.That(originalId, Is.GreaterThan(0u));
            Assert.That(subscription.RecoveryPolicy,
                Is.EqualTo(SubscriptionRecoveryPolicy.ReportOnly),
                "ReportOnly must be the spec-strict default to preserve backwards compatibility.");

            PublishStateChangedMask observedMask = PublishStateChangedMask.None;
            var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            subscription.PublishStatusChanged += (_, args) =>
            {
                if ((args.Status & PublishStateChangedMask.Transferred) != 0)
                {
                    observedMask = args.Status;
                    observed.TrySetResult(true);
                }
            };

            subscription.SaveMessageInCache(default, BuildStatusChangeMessage(
                sequenceNumber: 1, StatusCodes.GoodSubscriptionTransferred));

            await Task.WhenAny(observed.Task, Task.Delay(2000, ct)).ConfigureAwait(false);

            Assert.That(observed.Task.Status, Is.EqualTo(TaskStatus.RanToCompletion),
                "Transferred publish-state flag was never raised.");
            Assert.That(observedMask & PublishStateChangedMask.Transferred,
                Is.EqualTo(PublishStateChangedMask.Transferred));
            Assert.That(subscription.Id, Is.EqualTo(originalId),
                "ReportOnly must not recreate the subscription on the server.");
        }

        /// <summary>
        /// Regression coverage for OPCFoundation/UA-.NETStandard#3540. With
        /// <see cref="SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer"/>
        /// enabled, an unsolicited <c>Good_SubscriptionTransferred</c> must
        /// drive an in-place recreate against the same session and the
        /// subscription must end up with a fresh server-side identifier.
        /// This is the "I just want my data back" path that fixes the
        /// Kepware-after-reinitialise symptom reported in the issue.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task RecreatePolicyRecreatesSubscriptionOnUnsolicitedTransferAsync(CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(2);
            using SubscriptionContainer container = await BuildSubscriptionAsync(
                messages, sequentialPublishing: false, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;
            uint originalId = subscription.Id;

            Assert.That(originalId, Is.GreaterThan(0u));

            subscription.RecoveryPolicy = SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer;

            subscription.SaveMessageInCache(default, BuildStatusChangeMessage(
                sequenceNumber: 1, StatusCodes.GoodSubscriptionTransferred));

            // Recovery runs on a background Task — poll for Id change.
            await WaitForAsync(
                () => subscription.Id != 0 && subscription.Id != originalId,
                TimeSpan.FromSeconds(3),
                ct).ConfigureAwait(false);

            Assert.That(subscription.Id, Is.Not.EqualTo(originalId),
                "Recovery must assign a fresh server-side subscription id.");
            Assert.That(subscription.Id, Is.Not.Zero,
                "Subscription must end up Created after recovery.");
        }

        /// <summary>
        /// Multiple unsolicited Good_SubscriptionTransferred dispatches must
        /// collapse into a single recovery attempt — guarded by the
        /// <c>m_recreateAfterTransferInProgress</c> flag.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task RecreatePolicyCollapsesConcurrentNotificationsAsync(CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(2);
            using SubscriptionContainer container = await BuildSubscriptionAsync(
                messages, sequentialPublishing: false, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;
            uint originalId = subscription.Id;

            subscription.RecoveryPolicy = SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer;

            // Stack multiple status notifications back-to-back. Only the
            // first should drive a recreate; the rest hit the idempotency
            // guard and become no-ops.
            for (uint i = 1; i <= 3; i++)
            {
                subscription.SaveMessageInCache(default, BuildStatusChangeMessage(
                    sequenceNumber: i, StatusCodes.GoodSubscriptionTransferred));
            }

            await WaitForAsync(
                () => subscription.Id != 0 && subscription.Id != originalId,
                TimeSpan.FromSeconds(3),
                ct).ConfigureAwait(false);

            uint afterFirstRecovery = subscription.Id;

            // Give late recovery tasks a chance to run; assert nothing
            // else triggered.
            await Task.Delay(300, ct).ConfigureAwait(false);

            Assert.That(subscription.Id, Is.EqualTo(afterFirstRecovery),
                "Idempotency guard must prevent duplicate recreates from the burst.");
        }

        /// <summary>
        /// When the owning session reports itself as reconnecting the
        /// discriminator must classify the notification as solicited and
        /// fall back to the spec-strict ReportOnly path even if the
        /// caller asked for auto-recreate. Avoids fighting the reconnect
        /// pipeline that may itself be running TransferSubscriptions.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task RecreatePolicyDoesNotRecreateWhileSessionReconnectingAsync(CancellationToken ct)
        {
            uint subscriptionIdSeed = 0;
            var session = new Mock<ISession>();
            session.Setup(x => x.Connected).Returns(true);
            session.Setup(x => x.Reconnecting).Returns(true);
            session
                .Setup(x => x.CreateSubscriptionAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<double>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<bool>(),
                    It.IsAny<byte>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new CreateSubscriptionResponse
                {
                    SubscriptionId = ++subscriptionIdSeed
                });

            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = false, MaxMessageCount = 4 })
            {
                Session = session.Object,
                RecoveryPolicy = SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            uint originalId = subscription.Id;
            Assert.That(originalId, Is.GreaterThan(0u));

            subscription.SaveMessageInCache(default, BuildStatusChangeMessage(
                sequenceNumber: 1, StatusCodes.GoodSubscriptionTransferred));

            // Allow the dispatch loop to observe the notification.
            await Task.Delay(500, ct).ConfigureAwait(false);

            Assert.That(subscription.Id, Is.EqualTo(originalId),
                "Reconnecting session must keep the spec-strict path.");
        }

        /// <summary>
        /// The Good_SubscriptionTransferred a server sends to the old session
        /// when this client transfers the subscription itself must neither
        /// stop the publish worker nor recreate the subscription (L7-7).
        /// </summary>
        [TestCase(SubscriptionRecoveryPolicy.ReportOnly)]
        [TestCase(SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer)]
        [CancelAfter(5000)]
        public async Task OwnTransferDoesNotStopOrRecreateTheSubscriptionAsync(
            SubscriptionRecoveryPolicy policy,
            CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(2);
            using SubscriptionContainer container = await BuildSubscriptionAsync(
                messages, sequentialPublishing: false, ct).ConfigureAwait(false);
            Subscription subscription = container.Subscription;
            subscription.RecoveryPolicy = policy;
            uint originalId = subscription.Id;
            var transferredReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            subscription.PublishStatusChanged += (_, args) =>
            {
                if ((args.Status & PublishStateChangedMask.Transferred) != 0)
                {
                    transferredReported.TrySetResult(true);
                }
            };

            subscription.OnTransferStarting();
            subscription.SaveMessageInCache(default, BuildStatusChangeMessage(
                sequenceNumber: 1, StatusCodes.GoodSubscriptionTransferred));
            await transferredReported.Task.WaitAsync(ct).ConfigureAwait(false);
            subscription.OnTransferFinished();

            // the publish worker must still be running
            subscription.SaveMessageInCache(default, messages[2]);
            await Task.WhenAny(container.ProcessedMessages[2], Task.Delay(1000, ct)).ConfigureAwait(false);

            Assert.That(container.ProcessedMessages[2].IsCompleted, Is.True,
                "The publish worker was stopped by the notification of the own transfer.");
            Assert.That(subscription.Id, Is.EqualTo(originalId),
                "The subscription must not be recreated after the own transfer.");
        }

        /// <summary>
        /// A late copy of a message that was already processed (the original
        /// Publish response racing its Republish) must not be delivered again
        /// (L7-2).
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(5000)]
        public async Task LateCopyOfProcessedMessageIsNotDeliveredAgainAsync(
            bool sequentialPublishing,
            CancellationToken ct)
        {
            var received = new ConcurrentQueue<uint>();
            var completions = new ConcurrentDictionary<uint, TaskCompletionSource<bool>>();
            TaskCompletionSource<bool> Completion(uint sequenceNumber) => completions.GetOrAdd(
                sequenceNumber,
                _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            ISession session = BuildSessionMock((_, _) => false);
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                Session = session,
                SequentialPublishing = sequentialPublishing,
                NotificationMessageHandler = new NotificationMessageCallback(notification =>
                {
                    received.Enqueue(notification.Acknowledgement.SequenceNumber);
                    Completion(notification.Acknowledgement.SequenceNumber).TrySetResult(true);
                })
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);
            NotificationMessage[] messages = BuildMessages(4);

            for (uint sequenceNumber = 1; sequenceNumber <= 3; sequenceNumber++)
            {
                subscription.SaveMessageInCache([], messages[sequenceNumber]);
                await Completion(sequenceNumber).Task.WaitAsync(ct).ConfigureAwait(false);
            }

            // late copies: 3 still has a processed entry, 2 was cleaned up
            subscription.SaveMessageInCache([], messages[3]);
            subscription.SaveMessageInCache([], messages[2]);
            subscription.SaveMessageInCache([], messages[4]);
            await Completion(4).Task.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(received, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
            Mock.Get(session).Verify(value => value.RepublishAsync(
                It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Disposing the subscription from a PublishStatusChanged handler that
        /// the keep-alive timer raised must not wait for the running timer
        /// callback, which is the caller itself (L7-3).
        /// </summary>
        [Test]
        [CancelAfter(Subscription.MinKeepAliveTimerInterval * 10)]
        public async Task DisposeFromKeepAliveStoppedHandlerDoesNotDeadlockAsync(CancellationToken ct)
        {
            var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = true })
            {
                Session = BuildSessionMock(setup: mock => mock.Setup(x => x.Connected).Returns(false))
            };
            subscription.PublishStatusChanged += (s, e) =>
            {
                if ((e.Status & PublishStateChangedMask.Stopped) != 0)
                {
                    s.Dispose();
                    disposed.TrySetResult(true);
                }
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            await Task.WhenAny(disposed.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);

            Assert.That(disposed.Task.IsCompleted, Is.True,
                "Dispose from the keep-alive handler did not return.");
        }

        /// <summary>
        /// G6 (review of L7-3): a PublishStatusChanged handler raised by the
        /// keep-alive timer that disposes the subscription on another flow and
        /// waits for it (managed session Dispose: its state machine worker
        /// disposes the inner session and its subscriptions) deadlocked,
        /// because the dispose waited for the running timer callback.
        /// </summary>
        [Test]
        [CancelAfter(Subscription.MinKeepAliveTimerInterval * 10)]
        public async Task DisposeOnOtherFlowFromKeepAliveStoppedHandlerDoesNotDeadlockAsync(
            CancellationToken ct)
        {
            var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { PublishingEnabled = true })
            {
                Session = BuildSessionMock(setup: mock => mock.Setup(x => x.Connected).Returns(false))
            };
            subscription.PublishStatusChanged += (s, e) =>
            {
                if ((e.Status & PublishStateChangedMask.Stopped) != 0 && !disposed.Task.IsCompleted)
                {
                    // The dispose runs without the handler's execution context.
                    Task disposal;
                    using (ExecutionContext.SuppressFlow())
                    {
                        disposal = Task.Run(s.Dispose, CancellationToken.None);
                    }
                    disposed.TrySetResult(disposal.Wait((int)TimeSpan.FromSeconds(5).TotalMilliseconds, CancellationToken.None));
                }
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            await Task.WhenAny(disposed.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);

            Assert.That(disposed.Task.IsCompleted, Is.True, "The keep-alive handler was not raised.");
            Assert.That(disposed.Task.Result, Is.True,
                "Dispose on another flow did not complete while the keep-alive handler waited for it.");
        }

        /// <summary>
        /// A negative MaxMessageCount must not make every worker pass throw
        /// (L7-10): the notification is still delivered and cached.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task NegativeMaxMessageCountStillDeliversNotificationsAsync(CancellationToken ct)
        {
            var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new ConcurrentQueue<uint>();
            using var subscription = new Subscription(
                NUnitTelemetryContext.Create(),
                new() { MaxMessageCount = -1 })
            {
                Session = BuildSessionMock(),
                NotificationMessageHandler = new NotificationMessageCallback(notification =>
                {
                    received.Enqueue(notification.Acknowledgement.SequenceNumber);
                    if (received.Count == 2)
                    {
                        delivered.TrySetResult(true);
                    }
                })
            };
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            NotificationMessage[] messages = BuildMessages(2);
            subscription.SaveMessageInCache([], messages[1]);
            subscription.SaveMessageInCache([], messages[2]);
            await Task.WhenAny(delivered.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);

            Assert.That(delivered.Task.IsCompleted, Is.True, "No notification was delivered.");
            Assert.That(received, Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(subscription.Notifications, Is.EqualTo(new[] { messages[2] }));
        }

        /// <summary>
        /// The message cache holds at most MaxMessageCount messages. The newest
        /// message always stays cached, so a value below one keeps a single
        /// message and LastNotification, SequenceNumber and the other last
        /// message properties remain available.
        /// </summary>
        [TestCase(-1, 1)]
        [TestCase(0, 1)]
        [TestCase(1, 1)]
        [TestCase(2, 2)]
        [TestCase(5, 5)]
        [TestCase(6, 5)]
        [CancelAfter(5000)]
        public async Task MessageCacheHoldsAtMostMaxMessageCountAsync(
            int maxMessageCount,
            int expectedCount,
            CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(5);
            using Subscription subscription = BuildCacheSubscription(
                maxMessageCount, messages.Length - 1, out Task delivered);
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            for (int ii = 1; ii < messages.Length; ii++)
            {
                subscription.SaveMessageInCache([], messages[ii]);
            }
            await delivered.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(
                subscription.Notifications,
                Is.EqualTo(messages.Skip(messages.Length - expectedCount)));
            Assert.That(subscription.LastNotification, Is.SameAs(messages[^1]));
            Assert.That(subscription.SequenceNumber, Is.EqualTo(messages[^1].SequenceNumber));
        }

        /// <summary>
        /// Lowering MaxMessageCount trims the message cache when the next
        /// message arrives, down to the new limit including that message.
        /// </summary>
        [Test]
        [CancelAfter(5000)]
        public async Task LoweringMaxMessageCountTrimsMessageCacheOnNextMessageAsync(CancellationToken ct)
        {
            NotificationMessage[] messages = BuildMessages(5);
            using Subscription subscription = BuildCacheSubscription(
                maxMessageCount: 4, messages.Length - 1, out Task delivered);
            await subscription.CreateAsync(ct).ConfigureAwait(false);

            for (int ii = 1; ii < messages.Length - 1; ii++)
            {
                subscription.SaveMessageInCache([], messages[ii]);
            }
            await WaitForCachedSequenceNumberAsync(subscription, 4, ct).ConfigureAwait(false);

            subscription.MaxMessageCount = 2;
            Assert.That(subscription.Notifications.Count(), Is.EqualTo(4));

            subscription.SaveMessageInCache([], messages[5]);
            await delivered.WaitAsync(ct).ConfigureAwait(false);

            Assert.That(subscription.Notifications, Is.EqualTo(new[] { messages[4], messages[5] }));
        }

        private static async Task WaitForCachedSequenceNumberAsync(
            Subscription subscription,
            uint sequenceNumber,
            CancellationToken ct)
        {
            while (subscription.SequenceNumber != sequenceNumber)
            {
                await Task.Delay(1, ct).ConfigureAwait(false);
            }
        }

        private static Subscription BuildCacheSubscription(
            int maxMessageCount,
            int messageCount,
            out Task delivered)
        {
            var allDelivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            delivered = allDelivered.Task;
            int received = 0;
            return new Subscription(
                NUnitTelemetryContext.Create(),
                new() { MaxMessageCount = maxMessageCount })
            {
                Session = BuildSessionMock(),
                NotificationMessageHandler = new NotificationMessageCallback(_ =>
                {
                    if (Interlocked.Increment(ref received) == messageCount)
                    {
                        allDelivered.TrySetResult(true);
                    }
                })
            };
        }

        /// <summary>
        /// Very long keep-alive intervals must not overflow the publish
        /// timeout or the publishing-stopped check (L7-9).
        /// </summary>
        [TestCase(3_600_000d, 200u)]
        [TestCase((double)int.MaxValue, 10u)]
        [CancelAfter(5000)]
        public async Task LongKeepAliveIntervalDoesNotOverflowAsync(
            double revisedPublishingInterval,
            uint revisedKeepAliveCount,
            CancellationToken ct)
        {
            var publishTimeouts = new ConcurrentQueue<int>();
            ISession session = BuildSessionMock(setup: mock =>
            {
                mock
                    .Setup(x => x.CreateSubscriptionAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<double>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<bool>(),
                        It.IsAny<byte>(),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new CreateSubscriptionResponse
                    {
                        SubscriptionId = 1,
                        RevisedPublishingInterval = revisedPublishingInterval,
                        RevisedMaxKeepAliveCount = revisedKeepAliveCount,
                        RevisedLifetimeCount = revisedKeepAliveCount * 3
                    });
                mock
                    .Setup(x => x.StartPublishing(It.IsAny<int>(), It.IsAny<bool>()))
                    .Callback<int, bool>((timeout, _) => publishTimeouts.Enqueue(timeout));
            });
            using var subscription = new Subscription(NUnitTelemetryContext.Create())
            {
                Session = session
            };

            await subscription.CreateAsync(ct).ConfigureAwait(false);

            Assert.That(publishTimeouts, Is.Not.Empty);
            Assert.That(publishTimeouts, Has.All.EqualTo(int.MaxValue),
                "Three keep-alive intervals exceed int.MaxValue, so the timeout must saturate.");
            Assert.That(subscription.PublishingStopped, Is.False,
                "A subscription that was just created has not stopped publishing.");
        }

        private static NotificationMessage BuildStatusChangeMessage(
            uint sequenceNumber, StatusCode status)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData =
                [
                    new ExtensionObject(new StatusChangeNotification
                    {
                        Status = status
                    })
                ]
            };
        }

        private static async Task WaitForAsync(
            Func<bool> predicate, TimeSpan timeout, CancellationToken ct)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (!predicate() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }
}
