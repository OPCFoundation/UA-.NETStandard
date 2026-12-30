// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.Subscriptions.Fakes;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Subscriptions
{
    [TestFixture]
    public sealed class MessageProcessorTests
    {
        private static readonly uint[] s_trackedBeforeDelivery = [4u];

        [SetUp]
        public void SetUp()
        {
            m_completion = new FakeMessageAckQueue();
            m_telemetry = NUnitTelemetryContext.Create();
            m_mockServices = new Mock<ISubscriptionServiceSetClientMethods>();
        }

        /// <summary>
        /// Transfer can finish before discovery. Reset cancels the old delivery and the
        /// same sequence number remains deliverable by the replacement generation.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task MaterializedDeliveryReleasesTransferAndResetGatesAsync(CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            int errors = 0;
            var policy = new FakeNotificationDelivery(async (message, token) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                return message;
            })
            {
                Failed = _ => Interlocked.Increment(ref errors)
            };
            var message = new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData = [new(new DataChangeNotification())]
            };
            m_mockServices.Setup(value => value.RepublishAsync(
                    It.IsAny<RequestHeader>(), 7, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RepublishResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    NotificationMessage = message
                });
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                delivery: policy)
            { Id = 7 };
            await sut.RecoverTransferredMessagesAsync([1], ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.ResetGenerationAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData = [new(new DataChangeNotification())]
            }, [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);

            Assert.That(sut.ReceivedSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            Assert.That(m_completion.QueuedAckGenerations, Is.EqualTo(new long[] { 1 }));
            Assert.That(Volatile.Read(ref errors), Is.Zero);
            Assert.That(Volatile.Read(ref attempts), Is.EqualTo(2));
        }

        [Test]
        public async Task DisposeAsyncShouldCompleteMessageWriterAndCancelTokenAsync()
        {
            // Arrange
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 3
            };

            // Act
            await sut.DisposeAsync().ConfigureAwait(false);

            // Assert
            Assert.That(sut.PublishState, Is.EqualTo(PublishState.Completed));
            Assert.That(m_completion.CompletedSubscriptions,
                Is.EqualTo(new uint[] { 3 }));
            // The subscription must be retired by identity, not only by id.
            Assert.That(m_completion.CompletedProcessors,
                Is.EqualTo(new IMessageProcessor[] { sut }));
        }

        /// <summary>
        /// The ack-wait helper the tests below use must fail on its own
        /// deadline rather than returning quietly. A silent return would push
        /// the diagnosis down to whatever the caller asserts next - a bare
        /// count mismatch that cannot tell an acknowledgement that was never
        /// queued from one that merely arrived late - and would hide the race
        /// entirely if that assertion were ever loosened.
        /// </summary>
        [Test]
        public async Task WaitForQueuedAckAsyncShouldThrowWhenTheAckNeverArrives()
        {
            var queue = new FakeMessageAckQueue();

            TimeoutException ex = await Assert.ThrowsAsync<TimeoutException>(
                async () => await queue.WaitForQueuedAckAsync(1, 200).ConfigureAwait(false));

            Assert.That(ex.Message, Does.Contain("only 0 arrived"));
        }

        [Test]
        public async Task AvailableInRetransmissionQueueShouldReturnACopyOfTheLatestValuesAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                Assert.That(sut.AvailableInRetransmissionQueue, Is.Empty);

                sut.AvailableInRetransmissionQueue = [1, 2, 3];
                IReadOnlyList<uint> first = sut.AvailableInRetransmissionQueue;

                // Shorter than the storage, then longer than it, then none.
                sut.AvailableInRetransmissionQueue = [4];
                Assert.That(first, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(new uint[] { 4 }));

                uint[] many = [.. Enumerable.Range(10, 100).Select(i => (uint)i)];
                sut.AvailableInRetransmissionQueue = many;
                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(many));

                sut.AvailableInRetransmissionQueue = null!;
                Assert.That(sut.AvailableInRetransmissionQueue, Is.Empty);
            }
        }

        [Test]
        public async Task OnPublishReceivedKeepAliveShouldDispatchKeepAliveAsync()
        {
            // Arrange
            var message = new NotificationMessage
            {
                SequenceNumber = 3
            };
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 3
            };
            await using (sut.ConfigureAwait(false))
            {
                // Act
                await sut.OnPublishReceivedAsync(message, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                // Assert
                Assert.That(sut.KeepAliveNotificationReceived.IsSet, Is.True);
                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(availableSequenceNumbers));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(3));
                Assert.That(sut.DataChangeNotificationReceived.IsSet, Is.False);
                Assert.That(m_completion.QueuedAcks, Is.Empty);

                // Arrange
                sut.KeepAliveNotificationReceived.Reset();
                sut.DataChangeNotificationReceived.Reset();
                message = new NotificationMessage
                {
                    SequenceNumber = 4,
                    NotificationData =
                    [
                        new ExtensionObject(new DataChangeNotification
                        {
                            MonitoredItems =
                            [
                                new MonitoredItemNotification()
                            ]
                        })
                    ]
                };

                // Act
                await sut.OnPublishReceivedAsync(message, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.DataChangeNotificationReceived.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(m_completion.TrackedSequenceNumbers, Is.EqualTo(s_trackedBeforeDelivery),
                    "The acknowledgement is tracked before the notification is delivered.");
                // The processor dispatches the notification (which sets the
                // event awaited above) and only then queues the acknowledgement,
                // so asserting on QueuedAcks straight away races that last step.
                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);

                // Assert
                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(availableSequenceNumbers));
                Assert.That(sut.DataChangeNotificationReceived.IsSet, Is.True);
                Assert.That(sut.KeepAliveNotificationReceived.IsSet, Is.False);
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(4));
                Assert.That(m_completion.QueuedAcks, Has.Count.EqualTo(1));
                Assert.That(m_completion.QueuedAcks[0].SubscriptionId, Is.EqualTo(3u));
                Assert.That(m_completion.QueuedAcks[0].SequenceNumber, Is.EqualTo(4u));
            }
        }

        [TestCase("data")]
        [TestCase("event")]
        [TestCase("keepalive")]
        [TestCase("status")]
        public async Task NotificationCallbacksHaveActiveReentryScopeAsync(string kind)
        {
            var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                sut.NotificationCallback = _ =>
                {
                    observed.TrySetResult(sut.IsDispatchingForTest);
                    return default;
                };

                await sut.OnPublishReceivedAsync(BuildNotificationMessage(kind, 1), null, [])
                    .ConfigureAwait(false);

                Assert.That(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.True);
            }
        }

        [TestCase("data")]
        [TestCase("event")]
        [TestCase("keepalive")]
        [TestCase("status")]
        public async Task ChildOfCompletedCallbackCanDisposeDuringLaterDispatchAsync(string kind)
        {
            var releaseChild = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposalStarted = new TaskCompletionSource<InvalidOperationException?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task child = Task.CompletedTask;
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry);
            await using (sut.ConfigureAwait(false))
            {
                sut.NotificationCallback = async sequenceNumber =>
                {
                    if (sequenceNumber == 1)
                    {
                        child = Task.Run(async () =>
                        {
                            await releaseChild.Task.ConfigureAwait(false);
                            try
                            {
                                ValueTask disposing = sut.DisposeAsync();
                                disposalStarted.TrySetResult(null);
                                await disposing.ConfigureAwait(false);
                            }
                            catch (InvalidOperationException exception)
                            {
                                if (!disposalStarted.TrySetResult(exception))
                                {
                                    throw;
                                }
                            }
                        });
                    }
                    else
                    {
                        secondEntered.TrySetResult(true);
                        await releaseSecond.Task.ConfigureAwait(false);
                    }
                };

                try
                {
                    await sut.OnPublishReceivedAsync(BuildNotificationMessage(kind, 1), null, [])
                        .ConfigureAwait(false);
                    await sut.OnPublishReceivedAsync(BuildNotificationMessage(kind, 2), null, [])
                        .ConfigureAwait(false);
                    await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    releaseChild.TrySetResult(true);

                    Assert.That(
                        await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                        Is.Null,
                        "The completed callback's child is not re-entering the later callback.");
                }
                finally
                {
                    releaseChild.TrySetResult(true);
                    releaseSecond.TrySetResult(true);
                    await child.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task DeferredDataCallbackTaskDoesNotInheritDispatchGuardAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 3,
                DeferredCallbackMode = DeferredCallbackMode.Data
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage
                    {
                        SequenceNumber = 1,
                        NotificationData = [new ExtensionObject(new DataChangeNotification())]
                    },
                    null,
                    []).ConfigureAwait(false);
                await sut.DataChangeNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);
                sut.CallbackReturned.TrySetResult(true);
                Assert.That(sut.DeferredDispatchGuard, Is.Not.Null);
                Assert.That(
                    await sut.DeferredDispatchGuard!.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                    Is.False);
            }
        }

        [Test]
        public async Task DeferredEventCallbackTaskDoesNotInheritDispatchGuardAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 3,
                DeferredCallbackMode = DeferredCallbackMode.Event
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage
                    {
                        SequenceNumber = 1,
                        NotificationData = [new ExtensionObject(new EventNotificationList())]
                    },
                    null,
                    []).ConfigureAwait(false);
                await sut.EventNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);
                sut.CallbackReturned.TrySetResult(true);
                Assert.That(sut.DeferredDispatchGuard, Is.Not.Null);
                Assert.That(
                    await sut.DeferredDispatchGuard!.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                    Is.False);
            }
        }

        [Test]
        public async Task DeferredStatusCallbackTaskDoesNotInheritDispatchGuardAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 3,
                DeferredCallbackMode = DeferredCallbackMode.Status
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage
                    {
                        SequenceNumber = 1,
                        NotificationData =
                        [
                            new ExtensionObject(new StatusChangeNotification
                            {
                                Status = StatusCodes.BadTimeout
                            })
                        ]
                    },
                    null,
                    []).ConfigureAwait(false);
                await sut.StatusChangeNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);
                sut.CallbackReturned.TrySetResult(true);
                Assert.That(sut.DeferredDispatchGuard, Is.Not.Null);
                Assert.That(
                    await sut.DeferredDispatchGuard!.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                    Is.False);
            }
        }

        [Test]
        public async Task PublishingDrainDoesNotWaitForIngressBlockedByServiceWriterAsync()
        {
            var session = new FakeSubscriptionManagerContext();
            var manager = new SubscriptionManager(session, m_telemetry.LoggerFactory, DiagnosticsMasks.None)
            {
                MinPublishWorkerCount = 1,
                MaxPublishWorkerCount = 1
            };
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry) { Id = 3 };
            using var serviceGate = new SemaphoreSlim(1, 1);
            var callbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ingressBlocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_completion.ShutdownToken = manager.ShutdownToken;
            await serviceGate.WaitAsync().ConfigureAwait(false);
            sut.NotificationCallback = async _ =>
            {
                callbackEntered.TrySetResult(true);
                await serviceGate.WaitAsync().ConfigureAwait(false);
                serviceGate.Release();
            };
            var subscription = new FakeManagedSubscription
            {
                Id = 3,
                Created = true,
                OnPublishReceivedAsyncFunc = (message, available, strings) =>
                {
                    Task receiving = sut.OnPublishReceivedAsync(message, available, strings).AsTask();
                    ingressBlocked.TrySetResult(!receiving.IsCompleted);
                    return new ValueTask(receiving);
                }
            };
            session.CreateSubscriptionFactory = (_, _, _) => subscription;
            session.OnPublishAsync = (_, _, _) => new ValueTask<PublishResponse>(new PublishResponse
            {
                SubscriptionId = 3,
                MoreNotifications = true,
                NotificationMessage = BuildNotificationMessage("keepalive", 1025)
            });
            Task quiescence = Task.CompletedTask;
            try
            {
                for (uint sequenceNumber = 1; sequenceNumber <= 1024; sequenceNumber++)
                {
                    await sut.OnPublishReceivedAsync(
                        BuildNotificationMessage("keepalive", sequenceNumber), null, []).ConfigureAwait(false);
                }
                await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                manager.Add(Mock.Of<ISubscriptionNotificationHandler>(), OptionsFactory.Create<SubscriptionOptions>());
                manager.Resume();
                Assert.That(
                    await ingressBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.True);

                quiescence = manager.RunWithPublishingQuiescedAsync(_ =>
                {
                    manager.Pause();
                    drained.TrySetResult(true);
                    return default;
                }, CancellationToken.None).AsTask();

                await drained.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(serviceGate.CurrentCount, Is.Zero, "The service writer still owns the gate.");
                Assert.That(session.PublishCalls, Has.Count.EqualTo(1));
                Assert.That(m_completion.ShutdownToken.CanBeCanceled, Is.True);
                Assert.That(m_completion.ShutdownToken.IsCancellationRequested, Is.False,
                    "Quiescing a Publish attempt must not cancel admission of its successful response.");
            }
            finally
            {
                serviceGate.Release();
                await quiescence.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await manager.DisposeAsync().ConfigureAwait(false);
                await sut.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A subscription whose callback blocks fills its ingress queue. Publish
        /// workers that draw a response for it may park on the queue, but never
        /// the last free one: the other subscriptions of the session keep getting
        /// their notifications instead of running into their lifetime.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task FullSubscriptionDoesNotParkTheLastFreePublishWorkerAsync(CancellationToken ct)
        {
            var session = new FakeSubscriptionManagerContext();
            var manager = new SubscriptionManager(session, m_telemetry.LoggerFactory, DiagnosticsMasks.None)
            {
                MinPublishWorkerCount = 2,
                MaxPublishWorkerCount = 2
            };
            var slow = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry) { Id = 3 };
            m_completion.ShutdownToken = manager.ShutdownToken;
            int otherDeliveries = 0;
            int slowResponses = 0;
            var slowSubscription = new FakeManagedSubscription
            {
                Id = 3,
                Created = true,
                OnPublishAdmissionAsyncFunc = (message, waitPolicy) =>
                {
                    Interlocked.Increment(ref slowResponses);
                    return slow.OnPublishReceivedAsync(message, null, [], waitPolicy);
                }
            };
            var otherSubscription = new FakeManagedSubscription
            {
                Id = 4,
                Created = true,
                OnPublishAdmissionAsyncFunc = (_, _) =>
                {
                    Interlocked.Increment(ref otherDeliveries);
                    return new ValueTask<bool>(true);
                }
            };
            var created = new Queue<FakeManagedSubscription>([slowSubscription, otherSubscription]);
            session.CreateSubscriptionFactory = (_, _, _) => created.Dequeue();
            int responses = 0;
            session.OnPublishAsync = (_, _, _) =>
            {
                bool forSlow = (Interlocked.Increment(ref responses) & 1) == 0;
                return new ValueTask<PublishResponse>(new PublishResponse
                {
                    SubscriptionId = forSlow ? 3u : 4u,
                    MoreNotifications = true,
                    NotificationMessage = BuildNotificationMessage("keepalive", 1025)
                });
            };

            // The callback of the slow subscription blocks with its queue full.
            await slow.Block.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                for (uint sequenceNumber = 1; sequenceNumber <= 1024; sequenceNumber++)
                {
                    await slow.OnPublishReceivedAsync(
                        BuildNotificationMessage("keepalive", sequenceNumber), null, [])
                        .AsTask().WaitAsync(ct).ConfigureAwait(false);
                }

                manager.Add(Mock.Of<ISubscriptionNotificationHandler>(), OptionsFactory.Create<SubscriptionOptions>());
                manager.Add(Mock.Of<ISubscriptionNotificationHandler>(), OptionsFactory.Create<SubscriptionOptions>());
                manager.Resume();

                // Both workers have drawn responses for the slow subscription.
                while (Volatile.Read(ref slowResponses) < 4)
                {
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                int before = Volatile.Read(ref otherDeliveries);
                var deadline = Stopwatch.StartNew();
                while (Volatile.Read(ref otherDeliveries) < before + 50 &&
                    deadline.Elapsed < TimeSpan.FromSeconds(10))
                {
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                Assert.That(Volatile.Read(ref otherDeliveries), Is.GreaterThanOrEqualTo(before + 50),
                    "A blocked subscription must not park every publish worker.");
                Assert.That(manager.ParkedPublishWorkerCount, Is.LessThanOrEqualTo(1));
                Assert.That(slow.NotAdmittedMessageCount, Is.Zero,
                    "Keep-alives that are not admitted are not counted as messages left on the server.");
            }
            finally
            {
                slow.Block.Release();
                await manager.DisposeAsync().ConfigureAwait(false);
                await slow.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The byte budget of the ingress queue counts the available sequence numbers
        /// and the string table queued with each message. A server that sends small
        /// messages with maximal lists cannot fill the queue with them unchecked.
        /// </summary>
        [Test]
        [CancelAfter(60_000)]
        public async Task ByteBudgetCountsAvailableSequenceNumbersAndStringTablesAsync()
        {
            const int kAvailable = 65_536;
            var available = new uint[kAvailable];
            for (int i = 0; i < available.Length; i++)
            {
                available[i] = (uint)i + 1;
            }
            string[] stringTable = [new string('x', 32 * 1024)];
            NotificationMessage first = BuildNotificationMessage("keepalive", 1);
            int size = MessageProcessor.EstimateRetainedSize(first, kAvailable, stringTable);
            Assert.That(size, Is.GreaterThan((kAvailable * sizeof(uint)) + (32 * 1024 * sizeof(char))));
            Assert.That(MessageProcessor.EstimateRetainedSize(first), Is.LessThan(1024));
            int fits = (int)(MessageProcessor.kMaxQueuedBytes / size);
            Assert.That(fits, Is.InRange(2, 1000), "The byte budget, not the count, must limit the queue.");

            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry) { Id = 94 };
            await using (sut.ConfigureAwait(false))
            {
                await sut.Block.WaitAsync().ConfigureAwait(false);
                bool blockHeld = true;
                try
                {
                    // The first message is taken by the worker and blocks in its callback.
                    await sut.OnPublishReceivedAsync(
                        BuildDataChangeMessage(1), available, stringTable).ConfigureAwait(false);
                    await sut.DataChangeNotificationReceived.WaitAsync()
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Task overBudget = Task.CompletedTask;
                    int admitted = 0;
                    for (uint i = 0; i < 1024; i++)
                    {
                        Task admission = sut.OnPublishReceivedAsync(
                            BuildNotificationMessage("keepalive", 2), available, stringTable).AsTask();
                        if (!admission.IsCompleted)
                        {
                            overBudget = admission;
                            break;
                        }
                        await admission.ConfigureAwait(false);
                        admitted++;
                    }
                    Assert.That(overBudget.IsCompleted, Is.False,
                        "Messages beyond the byte budget must wait for room.");
                    Assert.That(admitted, Is.LessThanOrEqualTo(fits),
                        "The byte budget, not the message count, must stop the queue.");

                    // A caller that may not wait gets the message back unadmitted.
                    var refuse = new RefusingWaitPolicy();
                    Assert.That(await sut.OnPublishReceivedAsync(
                        BuildDataChangeMessage(5000), available, stringTable, refuse).ConfigureAwait(false),
                        Is.False);
                    Assert.That(refuse.Asked, Is.EqualTo(1));
                    Assert.That(sut.NotAdmittedMessageCount, Is.EqualTo(1));

                    sut.Block.Release();
                    blockHeld = false;
                    await overBudget.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                finally
                {
                    if (blockHeld)
                    {
                        sut.Block.Release();
                    }
                }
            }
        }

        private sealed class RefusingWaitPolicy : IIngressWaitPolicy
        {
            public int Asked { get; private set; }

            public bool TryEnterWait()
            {
                Asked++;
                return false;
            }

            public void ExitWait()
            {
                throw new InvalidOperationException("No wait was entered.");
            }
        }

        [Test]
        public async Task CapacityWaitCannotRelabelRetiredMessageAsNewGenerationAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry);
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            sut.NotificationCallback = sequenceNumber =>
            {
                if (sequenceNumber == 6000)
                {
                    barrier.TrySetResult(true);
                }
                return default;
            };
            await sut.Block.WaitAsync().ConfigureAwait(false);
            await using (sut.ConfigureAwait(false))
            {
                for (uint sequenceNumber = 1; sequenceNumber <= 1024; sequenceNumber++)
                {
                    await sut.OnPublishReceivedAsync(
                        BuildNotificationMessage("keepalive", sequenceNumber), null, []).ConfigureAwait(false);
                }
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Task pending = sut.OnPublishReceivedAsync(BuildDataChangeMessage(5000), null, []).AsTask();
                Assert.That(pending.IsCompleted, Is.False);

                Task reset = sut.ResetGenerationAsync().AsTask();
                sut.Block.Release();
                await reset.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildNotificationMessage("keepalive", 6000), null, [])
                    .ConfigureAwait(false);
                await barrier.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers, Does.Not.Contain(5000u));
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), null, []).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);
                Assert.That(m_completion.QueuedAcks.Single().SequenceNumber, Is.EqualTo(1u));
            }
        }

        /// <summary>
        /// Delivers every notification under sustained backpressure with and without a cancellable manager token.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task BackpressuredBurstDeliversEveryNotificationAsync(bool cancellableAdmission)
        {
            const int kMessageCount = 1100;
            using var admission = new CancellationTokenSource();
            m_completion.ShutdownToken = cancellableAdmission ? admission.Token : CancellationToken.None;
            var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                NotificationCallback = async sequenceNumber =>
                {
                    if (sequenceNumber == 1)
                    {
                        firstEntered.TrySetResult(true);
                        await releaseFirst.Task.ConfigureAwait(false);
                    }
                }
            };
            await using (sut.ConfigureAwait(false))
            {
                Task producing = ProduceAsync();
                try
                {
                    await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Assert.That(producing.IsCompleted, Is.False);
                    releaseFirst.TrySetResult(true);
                    await producing.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    await m_completion.WaitForQueuedAckAsync(kMessageCount).ConfigureAwait(false);

                    Assert.That(sut.ReceivedSequenceNumbers,
                        Is.EqualTo(Enumerable.Range(1, kMessageCount).Select(value => (uint)value)));
                    Assert.That(m_completion.QueuedAcks.Select(acknowledgement => acknowledgement.SequenceNumber),
                        Is.EqualTo(Enumerable.Range(1, kMessageCount).Select(value => (uint)value)));
                }
                finally
                {
                    releaseFirst.TrySetResult(true);
                    await producing.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }

            async Task ProduceAsync()
            {
                for (uint sequenceNumber = 1; sequenceNumber <= kMessageCount; sequenceNumber++)
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(sequenceNumber), null, [])
                        .ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task IngressBackpressureBlocksBeyondBoundedCapacityAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 3
            };
            await sut.Block.WaitAsync().ConfigureAwait(false);
            await using (sut.ConfigureAwait(false))
            {
                var writes = new List<Task>();
                for (uint sequence = 1; sequence <= 1024; sequence++)
                {
                    writes.Add(sut.OnPublishReceivedAsync(
                        new NotificationMessage { SequenceNumber = sequence },
                        null,
                        []).AsTask());
                }
                await Task.WhenAll(writes).ConfigureAwait(false);
                Task blocked = sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 1025 },
                    null,
                    []).AsTask();
                Assert.That(blocked.IsCompleted, Is.False);
                sut.Block.Release();
                await blocked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Cancelling a saturated admission removes its semaphore waiter. The next accepted
        /// message gets the first released slot rather than losing it to an abandoned wait.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task CancelledAdmissionDoesNotConsumeTheNextCapacitySlotAsync(
            bool cancelledBeforeAdmission, CancellationToken ct)
        {
            using var admission = new CancellationTokenSource();
            m_completion.ShutdownToken = admission.Token;
            using var callbackStop = new CancellationTokenSource();
            using var permits = new SemaphoreSlim(0);
            var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                NotificationCallback = sequenceNumber =>
                {
                    if (sequenceNumber == 1)
                    {
                        firstEntered.TrySetResult(true);
                    }
                    if (sequenceNumber == 2)
                    {
                        secondEntered.TrySetResult(true);
                    }
                    return new ValueTask(permits.WaitAsync(callbackStop.Token));
                }
            };
            try
            {
                for (uint sequenceNumber = 1; sequenceNumber <= 1024; sequenceNumber++)
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(sequenceNumber), null, [])
                        .ConfigureAwait(false);
                }
                await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (cancelledBeforeAdmission)
                {
                    await admission.CancelAsync().ConfigureAwait(false);
                }
                Task cancelled = sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(1025), null, []).AsTask();
                if (!cancelledBeforeAdmission)
                {
                    Assert.That(cancelled.IsCompleted, Is.False);
                    await admission.CancelAsync().ConfigureAwait(false);
                }
                await Assert.ThatAsync(async () => await cancelled.ConfigureAwait(false),
                    Throws.InstanceOf<OperationCanceledException>()).ConfigureAwait(false);

                // Reset only the fake owner token to probe the semaphore's permit accounting.
                m_completion.ShutdownToken = CancellationToken.None;
                Task accepted = sut.OnPublishReceivedAsync(BuildDataChangeMessage(1025), null, []).AsTask();
                permits.Release();
                await accepted.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                await secondEntered.Task.WaitAsync(ct).ConfigureAwait(false);

                Assert.That(m_completion.QueuedAcks, Has.Count.EqualTo(1));
                Assert.That(m_completion.QueuedAcks[0].SequenceNumber, Is.EqualTo(1));
                Assert.That(sut.ReceivedSequenceNumbers, Does.Not.Contain(1025u));
            }
            finally
            {
                Task disposing = sut.DisposeAsync().AsTask();
                await callbackStop.CancelAsync().ConfigureAwait(false);
                await disposing.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ProcessMessageAsyncShouldRepublishMissingMessagesAsync()
        {
            // Arrange
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 2
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 1
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);

                m_mockServices
                    .Setup(c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<uint>(id => id == sut.Id),
                        It.Is<uint>(s => s == 2),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new RepublishResponse
                    {
                        NotificationMessage = new NotificationMessage
                        {
                            SequenceNumber = 2,
                            NotificationData =
                            [
                                new ExtensionObject(new DataChangeNotification
                                {
                                    MonitoredItems =
                                    [
                                        new MonitoredItemNotification()
                                    ]
                                })
                            ]
                        }
                    })
                    .Verifiable(Times.Once);

                // Act
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 3,
                    NotificationData =
                    [
                        new ExtensionObject(new EventNotificationList
                        {
                            Events =
                            [
                                new EventFieldList()
                            ]
                        })
                    ]
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.EventNotificationReceived.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                // Assert
                Assert.That(sut.EventNotificationReceived.IsSet, Is.True);
                Assert.That(sut.KeepAliveNotificationReceived.IsSet, Is.True);
                Assert.That(sut.DataChangeNotificationReceived.IsSet, Is.True);

                m_mockServices.Verify();
            }
        }

        [Test]
        public async Task ProcessReceivedMessagesAsyncShouldProcessMessagesInOrderAsync()
        {
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };

            // Arrange
            NotificationMessage[] messages = [.. Enumerable.Range(2, 99).Select(i => new NotificationMessage
            {
                SequenceNumber = (uint)i
            })];

            Array.Reverse(messages);

            var lastNotification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 3,
                NotificationCallback = sequenceNumber =>
                {
                    if (sequenceNumber == 100)
                    {
                        lastNotification.TrySetResult(true);
                    }
                    return default;
                }
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.Block.WaitAsync().ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 1u
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                foreach (NotificationMessage message in messages)
                {
                    await sut.OnPublishReceivedAsync(message, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                }
                sut.Block.Release();

                // Act
                await lastNotification.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers, Is.EqualTo(
                    Enumerable.Range(1, 100).Select(i => (uint)i)));
                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(availableSequenceNumbers));
                Assert.That(sut.DataChangeNotificationReceived.IsSet, Is.False);
                Assert.That(sut.KeepAliveNotificationReceived.IsSet, Is.True);
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(100));
            }
        }

        [Test]
        public async Task DuplicateSequenceNumberShouldNotRedispatchAsync()
        {
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 7
            };
            await using (sut.ConfigureAwait(false))
            {
                var message = new NotificationMessage
                {
                    SequenceNumber = 5,
                    NotificationData =
                    [
                        new ExtensionObject(new DataChangeNotification
                        {
                            MonitoredItems =
                            [
                                new MonitoredItemNotification()
                            ]
                        })
                    ]
                };

                // First arrival
                await sut.OnPublishReceivedAsync(message, availableSequenceNumbers, stringTable)
                    .ConfigureAwait(false);
                await sut.DataChangeNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                int firstCount = sut.ReceivedSequenceNumbers.Count;
                Assert.That(firstCount, Is.GreaterThanOrEqualTo(1));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(5));

                // Reset signaling
                sut.DataChangeNotificationReceived.Reset();

                // Same sequence number arriving again
                await sut.OnPublishReceivedAsync(message, availableSequenceNumbers, stringTable)
                    .ConfigureAwait(false);
                // Give the processor a moment in case it tries to dispatch
                await Task.Delay(50).ConfigureAwait(false);

                // The duplicate should not re-fire the data-change handler.
                Assert.That(
                    sut.DataChangeNotificationReceived.IsSet, Is.False,
                    "Duplicate sequence number must not re-dispatch the notification");
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(5));
            }
        }

        [Test]
        public async Task KeepAliveInterleavedWithNotificationsAsync()
        {
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 5
            };
            await using (sut.ConfigureAwait(false))
            {
                // 1: notification
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 1,
                    NotificationData =
                    [
                        new ExtensionObject(new DataChangeNotification
                        {
                            MonitoredItems = [new MonitoredItemNotification()]
                        })
                    ]
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.DataChangeNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                // 2: keep-alive (no NotificationData)
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 2
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                // 3: another notification
                sut.DataChangeNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 3,
                    NotificationData =
                    [
                        new ExtensionObject(new DataChangeNotification
                        {
                            MonitoredItems = [new MonitoredItemNotification()]
                        })
                    ]
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.DataChangeNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                // All three sequence numbers should appear in order.
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(3));
            }
        }

        /// <summary>
        /// A keep-alive carries the next sequence number to be sent (Part 4
        /// §5.14.1.1), so a keep-alive two ahead of the last data message
        /// proves the message in between was lost. It must be republished
        /// right away instead of waiting for the next data message.
        /// </summary>
        [Test]
        public async Task KeepAliveAfterGapRepublishesMissingMessageAsync()
        {
            SetupRepublish();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 28
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(5),
                    [5], []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 5).ConfigureAwait(false);

                // Data message 6 is lost; the keep-alive names 7 as next.
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 7 },
                    [5, 6], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 5, 6, 7 }));
                Assert.That(sut.MissingMessageCount, Is.EqualTo(1));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(6));

                // A second keep-alive with the same number does not republish
                // again, and the data message that reuses 7 is not a gap.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 7 },
                    [6], []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(7),
                    [6, 7], []).ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 7).ConfigureAwait(false);

                Assert.That(sut.MissingMessageCount, Is.EqualTo(1));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.Is<uint>(s => s == 6),
                        It.IsAny<CancellationToken>()),
                    Times.Once);
            }
        }

        [Test]
        public async Task EmptyNotificationDataIsTreatedAsKeepAliveAsync()
        {
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 9
            };
            await using (sut.ConfigureAwait(false))
            {
                // NotificationData is null/default.
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 7
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.KeepAliveNotificationReceived.IsSet, Is.True);
                Assert.That(sut.DataChangeNotificationReceived.IsSet, Is.False);
                Assert.That(sut.EventNotificationReceived.IsSet, Is.False);
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(7));
            }
        }

        [Test]
        public async Task RepublishFailureDefersLaterMessageUntilGapTimeoutAsync()
        {
            var timeProvider = new FakeTimeProvider();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 11
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                m_mockServices
                    .Setup(c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<uint>(id => id == sut.Id),
                        It.Is<uint>(s => s == 2),
                        It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new ServiceResultException(
                        StatusCodes.BadMessageNotAvailable))
                    .Verifiable(Times.AtLeastOnce);

                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 3,
                    NotificationData =
                    [
                        new ExtensionObject(new EventNotificationList
                        {
                            Events = [new EventFieldList()]
                        })
                    ]
                }, [1, 2, 3], []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [1, 2, 3],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers, Is.EqualTo(new uint[] { 1, 4 }));
                m_mockServices.Verify();

                timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                await sut.EventNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(3));
            }
        }

        [Test]
        public async Task GapRecoveryUsesAvailabilitySnapshotFromTheIncomingMessageAsync()
        {
            var republishEntered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRepublish = new TaskCompletionSource<RepublishResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 11
            };
            await using (sut.ConfigureAwait(false))
            {
                m_mockServices
                    .Setup(c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<uint>(id => id == sut.Id),
                        It.Is<uint>(sequenceNumber => sequenceNumber == 2 || sequenceNumber == 3),
                        It.IsAny<CancellationToken>()))
                    .Returns((RequestHeader _, uint _, uint sequenceNumber, CancellationToken _) =>
                    {
                        if (sequenceNumber == 2)
                        {
                            republishEntered.TrySetResult(true);
                            return new ValueTask<RepublishResponse>(releaseRepublish.Task);
                        }
                        return new ValueTask<RepublishResponse>(new RepublishResponse
                        {
                            NotificationMessage = BuildDataChangeMessage(sequenceNumber)
                        });
                    });

                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(1),
                    [1],
                    []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(4),
                    [1, 2, 3, 4],
                    []).ConfigureAwait(false);
                await republishEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(3),
                    [1, 2, 3],
                    []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(2),
                    [1, 2],
                    []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [1, 2, 3, 4, 5],
                    []).ConfigureAwait(false);

                releaseRepublish.TrySetResult(new RepublishResponse
                {
                    NotificationMessage = BuildDataChangeMessage(2)
                });
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<uint>(id => id == sut.Id),
                        It.Is<uint>(sequenceNumber => sequenceNumber == 3),
                        It.IsAny<CancellationToken>()),
                    Times.Once);
            }
        }

        [Test]
        public async Task KeepAliveRecoveryDispatchesBufferedDataInSequenceAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 14
            };
            await using (sut.ConfigureAwait(false))
            {
                m_mockServices
                    .Setup(c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<uint>(id => id == sut.Id),
                        It.Is<uint>(sequenceNumber => sequenceNumber == 2),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new RepublishResponse
                    {
                        NotificationMessage = BuildDataChangeMessage(2)
                    })
                    .Verifiable(Times.Once);

                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(1),
                    [1],
                    []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(3),
                    [1],
                    []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [1, 2],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(3));
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.Is<uint>(id => id == sut.Id),
                        It.Is<uint>(sequenceNumber => sequenceNumber == 3),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
                m_mockServices.Verify();
            }
        }

        [Test]
        public async Task LateOriginalMessagesAreDispatchedInSequenceBeforeGapTimeoutAsync()
        {
            var sequenceFourDispatched = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 12,
                NotificationCallback = sequenceNumber =>
                {
                    if (sequenceNumber == 4)
                    {
                        sequenceFourDispatched.TrySetResult(true);
                    }
                    return default;
                }
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(1));

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await sequenceFourDispatched.Task.WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(4));
            }
        }

        [Test]
        public async Task UnrecoverableGapIsSkippedAfterTimeoutAndLateOriginalIsAcknowledgedAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var sequenceFourDispatched = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(
                m_mockServices.Object,
                m_completion,
                m_telemetry,
                timeProvider)
            {
                Id = 13,
                NotificationCallback = sequenceNumber =>
                {
                    if (sequenceNumber == 4)
                    {
                        sequenceFourDispatched.TrySetResult(true);
                    }
                    return default;
                }
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                await sequenceFourDispatched.Task.WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 4 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(4));

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 6 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(3).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 4 }));
                Assert.That(m_completion.QueuedAcks,
                    Does.Contain(new SubscriptionAcknowledgement
                    {
                        SubscriptionId = sut.Id,
                        SequenceNumber = 2
                    }));
            }
        }

        [Test]
        public async Task NewerCopyOfBufferedMessageIsNotDeliveredAgainAtGapTimeoutAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 40
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 2).ConfigureAwait(false);

                // A second copy of 4 arrives in a response that advertises
                // the missing messages. Recovery delivers 2, 3 and this copy.
                SetupRepublish();
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [2, 3, 4], [])
                    .ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider,
                    () => sut.DataSequenceNumbers.Contains(4)).ConfigureAwait(false);

                timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [],
                    []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 5).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 1, 2, 3, 4, 5 }));
            }
        }

        [Test]
        public async Task TransferRecoveryDeliversBufferedMessageOnlyOnceAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 41
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);

                SetupRepublish();
                await sut.RecoverTransferredMessagesAsync([2, 3], CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(3));
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    3,
                    It.IsAny<CancellationToken>()), Times.Never);

                timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [],
                    []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 4).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            }
        }

        [Test]
        public async Task KeepAliveDoesNotDispatchBufferedMessageAheadOfMissingOneAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 42
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);

                // The keep-alive advertises only the buffered message. Data 2
                // is still in flight and must not be skipped.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [3],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(1));

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            }
        }

        [Test]
        public async Task DelayedKeepAliveDoesNotRewindDataGateAfterDrainAsync()
        {
            SetupRepublish();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 43
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);

                // A delayed keep-alive for 3 recovers 2, which drains the
                // buffered 3. The gate must stay at 3.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 3 },
                    [2],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(3));

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 4).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
            }
        }

        [Test]
        public async Task GapTimeoutDoesNotLoseWakeUpForNextMessageAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 44
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // Each cycle lets the gap timer win the race against the
                // pending channel read. The next message must still wake
                // the worker.
                uint next = 1;
                for (int cycle = 0; cycle < 3; cycle++)
                {
                    uint buffered = next + 2;
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(buffered), [], [])
                        .ConfigureAwait(false);
                    await AdvanceUntilAsync(timeProvider,
                        () => sut.LastDataSequenceNumberProcessed == buffered)
                        .ConfigureAwait(false);

                    next = buffered + 1;
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(next), [], [])
                        .ConfigureAwait(false);
                    await WaitForDataSeqNumberAsync(sut, next).ConfigureAwait(false);
                }

                Assert.That(sut.DataSequenceNumbers,
                    Is.EqualTo(new uint[] { 1, 3, 4, 6, 7, 9, 10 }));
            }
        }

        [Test]
        public async Task GapTimeoutFiresWhileKeepAliveBacklogIsProcessedAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 45
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                await sut.Block.WaitAsync().ConfigureAwait(false);
                bool blockHeld = true;
                try
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                        .ConfigureAwait(false);
                    await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);

                    // Park the worker in a keep-alive callback, then queue a
                    // backlog so the channel never runs empty.
                    await sut.OnPublishReceivedAsync(
                        new NotificationMessage { SequenceNumber = 4 },
                        [],
                        []).ConfigureAwait(false);
                    await sut.KeepAliveNotificationReceived.WaitAsync()
                        .WaitAsync(TimeSpan.FromSeconds(5))
                        .ConfigureAwait(false);
                    for (int i = 0; i < 5; i++)
                    {
                        await sut.OnPublishReceivedAsync(
                            new NotificationMessage { SequenceNumber = 4 },
                            [],
                            []).ConfigureAwait(false);
                    }

                    timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                    sut.Block.Release();
                    blockHeld = false;

                    await WaitForReceivedCountAsync(sut, 8).ConfigureAwait(false);

                    Assert.That(sut.ReceivedSequenceNumbers,
                        Is.EqualTo(new uint[] { 1, 4, 3, 4, 4, 4, 4, 4 }));
                }
                finally
                {
                    if (blockHeld)
                    {
                        sut.Block.Release();
                    }
                }
            }
        }

        [Test]
        public async Task LateOriginalSkippedByGapTimeoutIsTrackedBeforeAcknowledgementAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var ackQueue = new FakeMessageAckQueue { RequireTracking = true };
            var sut = new TestMessageProcessor(m_mockServices.Object,
                ackQueue, m_telemetry, timeProvider)
            {
                Id = 46
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 4).ConfigureAwait(false);

                // The original 2 arrives after the timeout skipped it, then a
                // duplicate of the delivered 4.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 6 },
                    [],
                    []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 4).ConfigureAwait(false);
                await ackQueue.WaitForQueuedAckAsync(3).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 4 }));
                Assert.That(ackQueue.QueuedAcks.Select(a => a.SequenceNumber),
                    Is.EquivalentTo(new uint[] { 1, 4, 2 }));
                Assert.That(ackQueue.TrackedSequenceNumbers,
                    Is.EquivalentTo(new uint[] { 1, 4, 2 }));
            }
        }

        [Test]
        public async Task GapTimeoutRepublishesAvailableMessageBehindHoleAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var ackQueue = new FakeMessageAckQueue { RequireTracking = true };
            var sut = new TestMessageProcessor(m_mockServices.Object,
                ackQueue, m_telemetry, timeProvider)
            {
                Id = 47
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // 3 is available, but 2 is a hole in front of it, so the walk
                // waits. The timeout skips 2 and still recovers 3.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [3], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [3],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 4).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    3,
                    It.IsAny<CancellationToken>()), Times.Once);
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    2,
                    It.IsAny<CancellationToken>()), Times.Never);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 6 },
                    [],
                    []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 5).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
                Assert.That(ackQueue.QueuedAcks.Select(a => a.SequenceNumber),
                    Does.Contain(2u));
            }
        }

        [Test]
        public async Task KeepAliveDoesNotCountBufferedGapTwiceAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 48
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.MissingMessageCount, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task KeepAliveOnlyGapRetainsAvailabilityAfterOlderResponseAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 49
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // The keep-alive proves 2, 3 and 4 were sent. 2 is a hole, so
                // the walk stops, and no data is buffered to start the timer.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 5 },
                    [3, 4],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));

                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(2).ConfigureAwait(false);
                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(new uint[] { 1 }));

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 4).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    2,
                    It.IsAny<CancellationToken>()), Times.Never);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(5), [], [])
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 5).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4, 5 }));
            }
        }

        /// <summary>
        /// Transfer merges queued originals with advertised sequences in order and republishes only retired originals.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, true, true)]
        [CancelAfter(10_000)]
        public async Task TransferRecoveryMergesOriginalWaitingInIngressAsync(
            bool duplicate, bool retired, bool evicted, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotificationMessage original = BuildDataChangeMessage(2);
            int failures = 0;
            var policy = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                if (retired && ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return message;
            })
            {
                Failed = _ => Interlocked.Increment(ref failures)
            };
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                delivery: policy)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
                uint[] available = retired && !evicted ? [2, 3] : duplicate ? [3, 3] : [3];
                await sut.RecoverTransferredMessagesAsync(available, ct).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
            }
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            if (evicted)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [4], []).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(4).WaitAsync(ct).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
            }
            else
            {
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            }
            Assert.That(Volatile.Read(ref failures), Is.EqualTo(evicted ? 1 : 0));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 2,
                It.IsAny<CancellationToken>()), retired && !evicted ? Times.Once() : Times.Never());
        }

        /// <summary>
        /// A recovery marker that overtakes an original must not leave it waiting for a second activation.
        /// A transfer has an authoritative empty list; reactivation has no such list.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task RecoveryWithoutAdvertisementsSettlesQueuedOriginalAsync(
            bool reactivated, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotificationMessage original = BuildDataChangeMessage(2);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 1)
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
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
                if (reactivated)
                {
                    sut.RecoverAfterReactivation();
                }
                else
                {
                    await sut.RecoverTransferredMessagesAsync([], ct).ConfigureAwait(false);
                }
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
            }
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(reactivated ? new uint[] { 1, 2, 3 } : [1, 3]));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(new uint[] { 1, 2, 3 }));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 2,
                It.IsAny<CancellationToken>()), reactivated ? Times.Once() : Times.Never());
        }

        /// <summary>
        /// An unavailable predecessor cannot decide the outcome of an interrupted buffered original.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task UnavailablePredecessorDoesNotExpireBufferedOriginalAsync(CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(3);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (ReferenceEquals(message, original))
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return message;
            });
            SetupRepublishFailingFirst(2, 1, unavailable: true);
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(original, [2, 3], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 2).ConfigureAwait(false);
            Assert.That(entered.Task.IsCompleted, Is.False);
            clock.Advance(TimeSpan.FromSeconds(3));
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            sut.RecoverAfterReactivation();
            release.SetResult(true);
            await m_completion.WaitForQueuedAckAsync(2).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// A second transfer may overtake an original that arrived while an advertised-only retry was in flight.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task TransferKeepsQueuedOriginalAfterTransientRepublishAsync(
            bool advertiseNext, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<RepublishResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            SetupRepublish();
            m_mockServices.Setup(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    entered.TrySetResult(true);
                    return new ValueTask<RepublishResponse>(result.Task.WaitAsync(ct));
                });
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2], ct).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], []).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync(advertiseNext ? [3] : [], ct).ConfigureAwait(false);
            result.SetException(new ServiceResultException(StatusCodes.BadTimeout));
            await WaitForKeepAliveBarrierAsync(sut, advertiseNext ? 4u : 3u).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(advertiseNext ? new uint[] { 1, 2, 3 } : [1, 2]));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// A terminal Republish failure cannot discard an original admitted while the request was in flight.
        /// </summary>
        [TestCase(1)]
        [TestCase(3)]
        [CancelAfter(10_000)]
        public async Task TransferRechecksOriginalOnLastRepublishFailureAsync(int attempts, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<RepublishResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            int count = 0;
            SetupRepublish();
            m_mockServices.Setup(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    if (++count < attempts)
                    {
                        throw new ServiceResultException(StatusCodes.BadTimeout);
                    }
                    entered.TrySetResult(true);
                    return new ValueTask<RepublishResponse>(result.Task.WaitAsync(ct));
                });
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            for (int i = 1; i < attempts; i++)
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 4 }, [], [])
                    .ConfigureAwait(false);
            }
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], []).ConfigureAwait(false);
            result.SetException(new ServiceResultException(
                attempts == 1 ? StatusCodes.BadMessageNotAvailable : StatusCodes.BadTimeout));
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
            Assert.That(count, Is.EqualTo(attempts));
        }

        /// <summary>
        /// Recovery must include a predecessor admitted while the server was preparing the next copy.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task TransferDeliversOriginalAdmittedDuringSuccessorRepublishAsync(
            bool unavailable, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<RepublishResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            m_mockServices.Setup(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    entered.TrySetResult(true);
                    return new ValueTask<RepublishResponse>(result.Task.WaitAsync(ct));
                });
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([3], ct).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], []).ConfigureAwait(false);
            if (unavailable)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
                result.SetException(new ServiceResultException(StatusCodes.BadMessageNotAvailable));
            }
            else
            {
                result.SetResult(new RepublishResponse { NotificationMessage = BuildDataChangeMessage(3) });
            }

            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
        }

        /// <summary>
        /// A predecessor arriving during conversion is delivered first, regardless of the successor's source.
        /// </summary>
        [TestCase("republished")]
        [TestCase("buffered")]
        [TestCase("queued")]
        [CancelAfter(10_000)]
        public async Task TransferRechecksIngressAfterSuccessorConversionAsync(string source, CancellationToken ct)
        {
            var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (source == "queued" && message.SequenceNumber == 1)
                {
                    first.TrySetResult(true);
                    await resume.Task.WaitAsync(token).ConfigureAwait(false);
                }
                if (message.SequenceNumber == 3)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                return message;
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            if (source == "queued")
            {
                await first.Task.WaitAsync(ct).ConfigureAwait(false);
                await sut.RecoverTransferredMessagesAsync([3], ct).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
                resume.SetResult(true);
            }
            else
            {
                await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
                if (source == "buffered")
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
                    await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
                }
                await sut.RecoverTransferredMessagesAsync([3], ct).ConfigureAwait(false);
            }
            if (source == "buffered")
            {
                // This gap was already proven at receipt, so conversion itself waits for 2.
                await WaitForKeepAliveBarrierAsync(sut, 2).ConfigureAwait(false);
                Assert.That(entered.Task.IsCompleted, Is.False);
            }
            else
            {
                await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], []).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            release.SetResult(true);
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
            if (source != "republished")
            {
                VerifyNoRepublish();
            }
        }

        /// <summary>
        /// Repeated advertisements of the same gap share a retry budget even without a retired original.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task KeepAliveGapRetriesStayBoundedAfterReactivationAsync(bool unavailable, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 10, unavailable);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            sut.RecoverAfterReactivation();
            for (int i = 0; i < 4; i++)
            {
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 3 }, [2], [])
                    .ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            }
            clock.Advance(TimeSpan.FromSeconds(3));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()),
                Times.Exactly(unavailable ? 1 : 3));
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
        }

        /// <summary>
        /// A gap retry waits for a ready Publish rather than spending attempts during reconnect or on a timer.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task GapRetryWaitsForReadyPublishBeyondTimeoutAsync(CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 1);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 3 }, [2], [])
                .ConfigureAwait(false);
            await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            delivery.NotificationRecoveryInProgress = true;
            clock.Advance(TimeSpan.FromSeconds(5));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            delivery.NotificationRecoveryInProgress = false;
            sut.RecoverAfterReactivation();
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
        }

        /// <summary>
        /// Completing a deferred gap resumes the same keep-alive's remaining consecutive advertisements.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task GapRetryResumesRemainingKeepAliveCandidatesAsync(
            bool queued, bool ready, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                return message;
            });
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 1);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            for (int i = 0; i < 2; i++)
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 4 }, [2, 3], [])
                    .ConfigureAwait(false);
            }
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            if (queued)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
            }
            if (ready)
            {
                sut.RecoverAfterReactivation();
            }
            release.TrySetResult(true);
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()),
                queued ? Times.Never() : Times.Once());
        }

        /// <summary>
        /// An unavailable gap delays but does not discard the remainder of a newer transfer list.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task GapRetainsFreshTransferTailUntilOriginalOrTimeoutAsync(
            bool late, bool alreadyUnavailable, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 1, alreadyUnavailable);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 3 }, [2], [])
                .ConfigureAwait(false);
            await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            SetupRepublishFailingFirst(2, 1, unavailable: true);
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            if (late)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(3));
            }
            await m_completion.WaitForQueuedAckAsync(late ? 3 : 2).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(late ? new uint[] { 1, 2, 3 } : [1, 3]));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// A transfer omitting the first gap must not discard later in-flight originals in the same gap.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task OmittedFirstGapRetainsTheOrdinaryIntervalAsync(
            bool buffered, bool omitBoth, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            if (buffered)
            {
                var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                SetupRepublishFailingFirst(2, 1, onLastFailure: () => failed.TrySetResult(true));
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [2, 3, 4], []).ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 2).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 2).ConfigureAwait(false);
                clock.Advance(TimeSpan.FromMilliseconds(150));
                await failed.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 5 }, [3, 4], [])
                    .ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            }
            var missing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetupRepublishFailingFirst(3, 1, unavailable: true, onLastFailure: () => missing.TrySetResult(true));
            await sut.RecoverTransferredMessagesAsync([3, 4], ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
            if (omitBoth)
            {
                await sut.RecoverTransferredMessagesAsync([4], ct).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
            }
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
            if (!omitBoth)
            {
                await missing.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()),
                omitBoth ? Times.Never() : Times.Once());
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(4).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
        }

        /// <summary>
        /// Recovering the first slot from the server or an early original cannot erase the following hole.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task BufferedGapSurvivesEarlyKeepAliveAndPartialTransferAsync(bool early, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            SetupRepublish();
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [4], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 2).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 2).ConfigureAwait(false);
            if (early)
            {
                SetupRepublishFailingFirst(2, 1);
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 3 }, [2], [])
                    .ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
                delivery.NotificationRecoveryInProgress = true;
                await sut.RecoverTransferredMessagesAsync([3, 4], ct).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
                SetupRepublishFailingFirst(3, 1, unavailable: true);
                delivery.NotificationRecoveryInProgress = false;
                sut.RecoverAfterReactivation();
            }
            else
            {
                await sut.RecoverTransferredMessagesAsync([2, 4], ct).ConfigureAwait(false);
            }
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(4).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
        }

        /// <summary>
        /// An older buffered successor establishes the interval as soon as the first data cursor is known.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task TransferSeesSuccessorBufferedBeforeFirstDeliveryAsync(CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            SetupRepublish();
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [3, 4], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2, 4], ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(4).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
        }

        /// <summary>
        /// A newly retired original cannot be settled by a tail saved before its retirement.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task RetiredOriginalBlocksPreviouslyHeldTailUntilReactivationAsync(CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(2);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([3], ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            sut.RecoverAfterReactivation();
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
        }

        /// <summary>
        /// A later buffered hole must not expire on the deadline for the first one.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task LaterBufferedGapGetsItsOwnDeadlineAsync(bool keepAlive, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromMilliseconds(2400));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(5), [], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 2).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, keepAlive ? 6u : 3u).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromMilliseconds(150));
            await m_completion.WaitForQueuedAckAsync(2).WaitAsync(ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(4).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4, 5 }));
        }

        /// <summary>
        /// Expiring an unavailable predecessor must not skip the first transient failure in the held tail.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task GapTimeoutLeavesBufferedSuccessorsToTheTransferWalkAsync(CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 1, unavailable: true);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 5 }, [2, 3, 4], [])
                .ConfigureAwait(false);
            await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetupRepublishFailingFirst(3, 1, onLastFailure: () => failed.TrySetResult(true));
            await sut.RecoverTransferredMessagesAsync([2, 3, 4], ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [3, 4], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(3));
            await failed.Task.WaitAsync(ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 4, It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// An ordinary gap still accepts a late original after a transient failure followed by eviction.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task UnavailableGapRetryStillAcceptsInFlightOriginalAsync(
            bool emptyTransfer, bool freshList, CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            var retried = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            for (int i = 0; i < 2; i++)
            {
                SetupRepublishFailingFirst(2, 1, unavailable: i == 1 && !emptyTransfer,
                    onLastFailure: i == 1 ? () => retried.TrySetResult(true) : null);
                if (i == 1 && freshList)
                {
                    await sut.RecoverTransferredMessagesAsync([2], ct).ConfigureAwait(false);
                    break;
                }
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 3 }, [2], [])
                    .ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            }
            await retried.Task.WaitAsync(ct).ConfigureAwait(false);
            if (emptyTransfer)
            {
                await sut.RecoverTransferredMessagesAsync([], ct).ConfigureAwait(false);
            }
            await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(2).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        /// <summary>
        /// A fresh availability list does not reset the retry budget for the same subscription sequence.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task RepeatedTransfersShareTheBlockingSequenceBudgetAsync(CancellationToken ct)
        {
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 10);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            for (int i = 0; i < 4; i++)
            {
                await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            }
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()), Times.Exactly(3));
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
        }

        /// <summary>
        /// A second recovery that retires a newly arrived predecessor must hold the converted successor.
        /// </summary>
        [TestCase(false, false, null)]
        [TestCase(true, false, null)]
        [TestCase(true, true, null)]
        [TestCase(true, true, "timeout")]
        [TestCase(true, true, "unavailable")]
        [CancelAfter(10_000)]
        public async Task TransferHoldsSuccessorAcrossRetiredPredecessorAsync(
            bool reactivate, bool lateMarker, string? lastFailure, CancellationToken ct)
        {
            bool terminal = lastFailure != null;
            var converting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var earlier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var retire = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotificationMessage original = BuildDataChangeMessage(2);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 3)
                {
                    converting.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                if (ReferenceEquals(message, original))
                {
                    earlier.TrySetResult(true);
                    await retire.Task.WaitAsync(token).ConfigureAwait(false);
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return message;
            });
            SetupRepublish();
            if (terminal)
            {
                int attempts = 0;
                m_mockServices.Setup(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()))
                    .Returns(async (RequestHeader? _, uint _, uint _, CancellationToken token) =>
                    {
                        if (++attempts == 3)
                        {
                            converting.TrySetResult(true);
                            await release.Task.WaitAsync(token).ConfigureAwait(false);
                            if (lastFailure == "unavailable")
                            {
                                throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
                            }
                        }
                        throw new ServiceResultException(StatusCodes.BadTimeout);
                    });
            }
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([3, 4], ct).ConfigureAwait(false);
            if (terminal)
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 5 }, [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 5 }, [], [])
                    .ConfigureAwait(false);
            }
            await converting.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(original, [2], []).ConfigureAwait(false);
            release.SetResult(true);
            await earlier.Task.WaitAsync(ct).ConfigureAwait(false);
            if (lateMarker)
            {
                delivery.NotificationRecoveryInProgress = true;
                retire.SetResult(true);
                await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
                delivery.NotificationRecoveryInProgress = false;
            }
            if (reactivate)
            {
                sut.RecoverAfterReactivation();
            }
            else
            {
                await sut.RecoverTransferredMessagesAsync([2, 3, 4], ct).ConfigureAwait(false);
            }
            retire.TrySetResult(true);
            await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(terminal ? new uint[] { 1, 2, 4 } : [1, 2, 3, 4]));
            Assert.That(sut.RepublishedData.Contains(3), Is.EqualTo(!terminal));
            Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
            if (terminal)
            {
                await sut.RecoverTransferredMessagesAsync([3], ct).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
                Assert.That(m_completion.TrackedSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 4, 3 }));
                Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber),
                    Is.EqualTo(m_completion.TrackedSequenceNumbers));
            }
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()),
                Times.Exactly(terminal ? 3 : 1));
        }

        /// <summary>
        /// A Publish advertisement without a transfer marker cannot restart the retry budget on each keep-alive.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task RetiredSequenceWithoutMarkerHasBoundedRetriesAsync(bool unavailable, CancellationToken ct)
        {
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotificationMessage original = BuildDataChangeMessage(2);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = _ => failed.TrySetResult(true)
            };
            SetupRepublishFailingFirst(2, 10, unavailable);
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
            await failed.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], []).ConfigureAwait(false);
            for (int i = 0; i < 4; i++)
            {
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 4 }, [2, 3], [])
                    .ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            }
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()),
                Times.Exactly(unavailable ? 1 : 3));
        }

        /// <summary>
        /// A second predecessor may arrive while the worker is converting the first one.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task TransferRechecksPredecessorsAfterEachConversionAsync(CancellationToken ct)
        {
            var republishing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<RepublishResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var converting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2)
                {
                    converting.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                return message;
            });
            m_mockServices.Setup(s => s.RepublishAsync(null, 50, 4, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    republishing.TrySetResult(true);
                    return new ValueTask<RepublishResponse>(result.Task.WaitAsync(ct));
                });
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([4], ct).ConfigureAwait(false);
            await republishing.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], []).ConfigureAwait(false);
            result.SetResult(new RepublishResponse { NotificationMessage = BuildDataChangeMessage(4) });
            await converting.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
            release.SetResult(true);
            await m_completion.WaitForQueuedAckAsync(4).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
            Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
        }

        /// <summary>
        /// A successor admitted during conversion of its predecessor does not need a second wire copy.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task TransferRechecksIngressBeforeRequestingSuccessorAsync(CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                return message;
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
            release.SetResult(true);
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 3, It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Giving up on a sequence prevents replay, not acknowledgement of its first late receipt.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task ExhaustedTransferTracksLateAcknowledgementOnceAsync(bool readvertised, CancellationToken ct)
        {
            var queue = new FakeMessageAckQueue { RequireTracking = true };
            var delivery = new FakeNotificationDelivery((message, _) => new ValueTask<NotificationMessage>(message));
            await using var sut = new TestMessageProcessor(m_mockServices.Object, queue, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, 3);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await queue.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            await queue.WaitForQueuedAckAsync(2).WaitAsync(ct).ConfigureAwait(false);
            if (readvertised)
            {
                await sut.RecoverTransferredMessagesAsync([2], ct).ConfigureAwait(false);
            }
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
            Assert.That(queue.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(new uint[] { 1, 3, 2 }));
            Assert.That(queue.TrackedSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 2 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()), Times.Exactly(3));
        }

        /// <summary>
        /// A readiness marker must preserve the unprocessed part of a transfer even on a quiet subscription.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task ReadinessDuringRepublishPreservesAdvertisedTailAsync(
            bool retireFirst, bool signalBeforeReady, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2 && entered.TrySetResult(true))
                {
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    if (retireFirst)
                    {
                        throw new ServiceResultException(new NotificationConversionError(
                            new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                    }
                }
                return message;
            })
            {
                Failed = _ => failed.TrySetResult(true)
            };
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            if (retireFirst)
            {
                release.SetResult(true);
                await failed.Task.WaitAsync(ct).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.Empty);
            }
            delivery.NotificationRecoveryInProgress = signalBeforeReady;
            sut.RecoverAfterReactivation();
            release.TrySetResult(true);
            if (signalBeforeReady)
            {
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.Empty);
                delivery.NotificationRecoveryInProgress = false;
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            }
            await m_completion.WaitForQueuedAckAsync(2).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 2, 3 }));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(new uint[] { 2, 3 }));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()),
                Times.Exactly(retireFirst ? 2 : 1));
        }

        /// <summary>
        /// Responses already queued during managed backoff cannot spend the replacement session's retry budget.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task ManagedBackoffDefersRepublishUntilReadyAsync(bool empty, CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(2);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = _ => failed.TrySetResult(true)
            };
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            delivery.NotificationRecoveryInProgress = true;
            await sut.OnPublishReceivedAsync(original, [2], []).ConfigureAwait(false);
            await failed.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync(empty ? [] : [2, 3], ct).ConfigureAwait(false);
            for (uint sequence = 3; sequence <= 6; sequence++)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(sequence), [2, sequence], [])
                    .ConfigureAwait(false);
            }
            await WaitForKeepAliveBarrierAsync(sut, 7).ConfigureAwait(false);
            VerifyNoRepublish();
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            delivery.NotificationRecoveryInProgress = false;
            sut.RecoverAfterReactivation();
            await m_completion.WaitForQueuedAckAsync(empty ? 5 : 6).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(empty ? new uint[] { 1, 3, 4, 5, 6 } : [1, 2, 3, 4, 5, 6]));
            m_mockServices.Verify(s => s.RepublishAsync(null, 50, 2, It.IsAny<CancellationToken>()),
                empty ? Times.Never() : Times.Once());
        }

        /// <summary>
        /// A transient Republish failure cannot let an advertised successor overtake a retired original.
        /// </summary>
        [TestCase(false, 1, false)]
        [TestCase(true, 1, false)]
        [TestCase(true, 3, false)]
        [TestCase(true, 3, true)]
        [CancelAfter(10_000)]
        public async Task TransferRetriesRetiredSequenceBeforeSuccessorsAsync(
            bool buffered, int failures, bool signalDuringLastFailure, CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(2);
            var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = _ => reported.TrySetResult(true)
            };
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            SetupRepublishFailingFirst(2, failures,
                onLastFailure: signalDuringLastFailure ? sut.RecoverAfterReactivation : null);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            if (buffered)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            }
            await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
            await reported.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [2, 3, 4], []).ConfigureAwait(false);
            if (failures == 3)
            {
                await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
            }
            uint[] delivered = failures == 3 ? [1, 3, 4] : [1, 2, 3, 4];
            await m_completion.WaitForQueuedAckAsync(delivered.Length).WaitAsync(ct).ConfigureAwait(false);
            sut.KeepAliveNotificationReceived.Reset();
            await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 5 }, [2, 3, 4], [])
                .ConfigureAwait(false);
            await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(delivered));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(delivered));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 2,
                It.IsAny<CancellationToken>()), Times.Exactly(failures == 3 ? 3 : 2));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 3,
                It.IsAny<CancellationToken>()), buffered ? Times.Never() : Times.Once());
        }

        /// <summary>
        /// A Publish decoded before reactivation can reach ingress after the activation marker has run.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task LateRetiredPublishDoesNotWaitForAnotherActivationAsync(bool evicted, CancellationToken ct)
        {
            NotificationMessage late = BuildDataChangeMessage(2);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, late))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true)
                    {
                        CanRepublishNow = true
                    });
                }
                return new ValueTask<NotificationMessage>(message);
            });
            SetupRepublishFailingFirst(2, evicted ? 1 : 0, unavailable: true);
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            sut.RecoverAfterReactivation();
            await WaitForKeepAliveBarrierAsync(sut, 2).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(late, [], []).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [3], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(evicted ? new uint[] { 1, 3 } : [1, 2, 3]));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 2,
                It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// An advertised predecessor must finish before a successor gets its own full Republish retry budget.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task TransferRetriesEachAdvertisedSequenceInOrderAsync(bool buffered, CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(3);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            });
            var attempts = new List<uint>();
            m_mockServices.Setup(s => s.RepublishAsync(null, 50, It.IsAny<uint>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, uint _, uint sequence, CancellationToken _) =>
                {
                    attempts.Add(sequence);
                    if (attempts.Count(n => n == sequence) <= (sequence == 2 ? 2 : 1))
                    {
                        throw new ServiceResultException(StatusCodes.BadTimeout);
                    }
                    return new ValueTask<RepublishResponse>(new RepublishResponse
                    {
                        NotificationMessage = BuildDataChangeMessage(sequence)
                    });
                });
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            if (buffered)
            {
                await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            }
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            for (uint sequence = 4; sequence <= 6; sequence++)
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(sequence), [sequence], [])
                    .ConfigureAwait(false);
            }
            await m_completion.WaitForQueuedAckAsync(6).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(attempts, Is.EqualTo(new uint[] { 2, 2, 2, 3, 3 }));
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4, 5, 6 }));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(sut.DataSequenceNumbers));
        }

        /// <summary>
        /// Retrying a retired sequence at the start of a keep-alive also advances that keep-alive's gap cursor.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task KeepAliveRetryOfRetiredRepublishAdvancesCursorOnceAsync(CancellationToken ct)
        {
            int attempts = 0;
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (message.SequenceNumber == 2 && Interlocked.Increment(ref attempts) == 1)
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadSessionIdInvalid), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            for (int i = 0; i < 2; i++)
            {
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 3 }, [2], [])
                    .ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            }
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(2));
            Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(Volatile.Read(ref attempts), Is.EqualTo(2));
        }

        /// <summary>
        /// Only a confirmed generation retirement defers acknowledgement for transfer and republish.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task OnlyAuthenticatedRetirementDefersAcknowledgementUntilTransferAsync(
            bool retired, CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(1);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var policy = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    var cause = new ServiceResultException(retired
                        ? StatusCodes.BadInvalidState : StatusCodes.BadSessionIdInvalid);
                    throw new ServiceResultException(new NotificationConversionError(cause, [], retired));
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = _ => failed.TrySetResult(true)
            };
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                delivery: policy)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
            await failed.Task.WaitAsync(ct).ConfigureAwait(false);
            if (retired)
            {
                await sut.RecoverTransferredMessagesAsync([1], ct).ConfigureAwait(false);
            }
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(retired ? new uint[] { 1 } : Array.Empty<uint>()));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 1,
                It.IsAny<CancellationToken>()), retired ? Times.Once() : Times.Never());
        }

        /// <summary>
        /// A duplicate cannot acknowledge a retired original until recovery republishes the missing sequence once.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task RetiredOriginalCannotBeAcknowledgedByDuplicateBeforeRecoveryAsync(
            bool reactivated, bool advertised, CancellationToken ct)
        {
            NotificationMessage original = BuildDataChangeMessage(1);
            var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var policy = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = _ => reported.TrySetResult(true)
            };
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                delivery: policy)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
            await reported.Task.WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), advertised ? [1] : [], [])
                .ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 2 }, [], [])
                .ConfigureAwait(false);
            await sut.KeepAliveNotificationReceived.WaitAsync(ct).ConfigureAwait(false);
            Assert.That(m_completion.QueuedAcks, Has.Count.EqualTo(advertised ? 1 : 0));
            if (reactivated && !advertised)
            {
                sut.RecoverAfterReactivation();
            }
            else if (!advertised)
            {
                await sut.RecoverTransferredMessagesAsync([1], ct).ConfigureAwait(false);
            }
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 1,
                It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// A retired sequence holds back its buffered successor even before the transfer result arrives.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task RetiredDeliveryHoldsBackSuccessorUntilTransferIsPostedAsync(CancellationToken ct)
        {
            var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotificationMessage interrupted = BuildDataChangeMessage(2);
            var delivery = new FakeNotificationDelivery((message, _) =>
            {
                if (ReferenceEquals(message, interrupted))
                {
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return new ValueTask<NotificationMessage>(message);
            })
            {
                Failed = _ => reported.TrySetResult(true)
            };
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(interrupted, [], []).ConfigureAwait(false);
            await reported.Task.WaitAsync(ct).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(m_completion.QueuedAcks.Select(a => a.SequenceNumber), Is.EqualTo(new uint[] { 1, 2, 3 }));
        }

        /// <summary>
        /// Transfer must not replay a predecessor already delivered during first-message gap recovery.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task FirstGapRecoveryRetainsProgressAcrossInterruptedRepublishAsync(CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            var delivery = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2 && Interlocked.Increment(ref attempts) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return message;
            });
            SetupRepublish();
            var clock = new FakeTimeProvider();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                clock, delivery)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [1, 2, 3], []).ConfigureAwait(false);
            await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
            try
            {
                await AdvanceUntilAsync(clock, () => entered.Task.IsCompleted, TimeSpan.FromMilliseconds(100))
                    .ConfigureAwait(false);
                await sut.RecoverTransferredMessagesAsync([1, 2, 3], ct).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
            }
            await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 1,
                It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Reactivation and transfer recover an interrupted sequence before delivering or acknowledging newer data.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        [CancelAfter(10_000)]
        public async Task RecoveryCompletesInterruptedDeliveryBeforeDrainingNewerDataAsync(
            bool reactivated, bool viaKeepAlive, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            var policy = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2 && Interlocked.Increment(ref attempts) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    throw new ServiceResultException(new NotificationConversionError(
                        new ServiceResultException(StatusCodes.BadInvalidState), [], generationRetired: true));
                }
                return message;
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), policy)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            if (viaKeepAlive)
            {
                await sut.OnPublishReceivedAsync(new NotificationMessage { SequenceNumber = 4 }, [2, 3], [])
                    .ConfigureAwait(false);
            }
            else
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
            }
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (reactivated)
                {
                    sut.RecoverAfterReactivation();
                }
                else
                {
                    await sut.RecoverTransferredMessagesAsync([2, 3], ct).ConfigureAwait(false);
                }
            }
            finally
            {
                release.TrySetResult(true);
            }
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(m_completion.QueuedAcks.Select(ack => ack.SequenceNumber), Is.EqualTo(new uint[] { 1, 2, 3 }));
            Assert.That(Volatile.Read(ref attempts), Is.EqualTo(2));
        }

        /// <summary>
        /// Transfer republishes an original that failed while draining the queue ahead of the transfer marker.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(10_000)]
        public async Task TransferRepublishesRetiredOriginalDrainedBeforeMarkerAsync(
            bool discoveryRetired, CancellationToken ct)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NotificationMessage original = BuildDataChangeMessage(3);
            var policy = new FakeNotificationDelivery(async (message, token) =>
            {
                if (message.SequenceNumber == 2)
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                if (ReferenceEquals(message, original))
                {
                    throw new ServiceResultException(
                        discoveryRetired ? StatusCodes.BadSessionIdInvalid : StatusCodes.BadInvalidState);
                }
                return message;
            });
            SetupRepublish();
            await using var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry,
                new FakeTimeProvider(), policy)
            { Id = 50 };
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], []).ConfigureAwait(false);
            await m_completion.WaitForQueuedAckAsync(1).WaitAsync(ct).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(original, [], []).ConfigureAwait(false);
            await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
            await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], []).ConfigureAwait(false);
            await entered.Task.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await sut.RecoverTransferredMessagesAsync([3], ct).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
            }
            await m_completion.WaitForQueuedAckAsync(3).WaitAsync(ct).ConfigureAwait(false);
            Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            m_mockServices.Verify(c => c.RepublishAsync(It.IsAny<RequestHeader>(), 50, 3,
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task TransferRecoveryDeliversBufferedOriginalBeforeLaterAdvertisedMessageAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 50
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);

                // The server already evicted 3, so only 4 is advertised.
                SetupRepublish();
                await sut.RecoverTransferredMessagesAsync([4], CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(4));
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    3,
                    It.IsAny<CancellationToken>()), Times.Never);
            }
        }

        [Test]
        public async Task KeepAliveUpperBoundIsStillCountedWhenItGoesMissingAsync()
        {
            SetupRepublish();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 51
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // The keep-alive for 3 recovers 2. It names 3 as the next
                // message but does not consume it.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 3 },
                    [2],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
                Assert.That(sut.MissingMessageCount, Is.EqualTo(1));

                // Data 3 is lost, data 4 arrives.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 2).ConfigureAwait(false);

                Assert.That(sut.MissingMessageCount, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task RepublishedSkippedMessageIsTrackedOnlyOnceAsync()
        {
            SetupRepublishFailingFirst(2, 2);
            var timeProvider = new FakeTimeProvider();
            var ackQueue = new FakeMessageAckQueue { RequireTracking = true };
            var sut = new TestMessageProcessor(m_mockServices.Object,
                ackQueue, m_telemetry, timeProvider)
            {
                Id = 52
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // Republish of 2 fails during the walk and again when the
                // gap timeout skips it.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2], [])
                    .ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 3).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));

                // Transfer recovery then republishes 2, which opens its
                // acknowledgement lifetime.
                await sut.RecoverTransferredMessagesAsync([2], CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 2 }));

                // The late original 2 must not open a second lifetime.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [],
                    []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 4).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 2 }));
                Assert.That(ackQueue.TrackedSequenceNumbers.Count(s => s == 2), Is.EqualTo(1));
            }
        }

        [Test]
        public async Task GapTimeoutUsesAvailabilityEvidenceFromGapOpeningMessageAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 53
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(1).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [3, 4], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 2).ConfigureAwait(false);

                int queuedAcknowledgements = m_completion.QueuedAcks.Count;
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(queuedAcknowledgements + 1)
                    .ConfigureAwait(false);

                Assert.That(sut.AvailableInRetransmissionQueue, Is.EqualTo(new uint[] { 1 }));

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 4).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 4 }));
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    3,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        [Test]
        public async Task KeepAliveRecoveryRestartsGapDeadlineWhenItAdvancesDataGateAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 54
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [3],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                timeProvider.Advance(TimeSpan.FromMilliseconds(2400));
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 6 },
                    [2, 3, 5],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);

                timeProvider.Advance(TimeSpan.FromMilliseconds(200));
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 7 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(3));
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 5).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 5 }));
            }
        }

        [Test]
        public async Task TransferRecoveryRepublishesMessageSkippedByGapTimeoutAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var ackQueue = new FakeMessageAckQueue { RequireTracking = true };
            var sut = new TestMessageProcessor(m_mockServices.Object,
                ackQueue, m_telemetry, timeProvider)
            {
                Id = 55
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 3).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));

                await sut.RecoverTransferredMessagesAsync([2], CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3, 2 }));
                Assert.That(ackQueue.QueuedAcks,
                    Does.Contain(new SubscriptionAcknowledgement
                    {
                        SequenceNumber = 2,
                        SubscriptionId = 55
                    }));
                Assert.That(ackQueue.TrackedSequenceNumbers.Count(s => s == 2), Is.EqualTo(1));
                m_mockServices.Verify(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    2,
                    It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        /// <summary>
        /// A timeout waiting behind transfer recovery observes the restarted
        /// deadline unless completion forces recovery.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task GapRecoveryRechecksDeadlineAfterTransferUnlessForcedAsync(bool force)
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var transferStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTransfer = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 57
            };
            await using (sut.ConfigureAwait(false))
            {
                try
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                        .ConfigureAwait(false);
                    await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                    await sut.OnPublishReceivedAsync(
                        new NotificationMessage { SequenceNumber = 6 }, [2, 4], [])
                        .ConfigureAwait(false);
                    await sut.KeepAliveNotificationReceived.WaitAsync()
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                    sut.NotificationCallback = async sequenceNumber =>
                    {
                        if (sequenceNumber == 3)
                        {
                            transferStarted.TrySetResult(true);
                            await releaseTransfer.Task.WaitAsync(TimeSpan.FromSeconds(5))
                                .ConfigureAwait(false);
                        }
                    };
                    Task recovery = sut.RecoverTransferredMessagesAsync([3], CancellationToken.None).AsTask();
                    await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                    timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                    var skip = (Task)typeof(MessageProcessor).GetMethod(
                        "SkipExpiredGapAsync",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .Invoke(sut, [CancellationToken.None, force])!;
                    Assert.That(skip.IsCompleted, Is.False);
                    releaseTransfer.TrySetResult(true);
                    await recovery.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    await skip.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                    Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(force ? 5u : 3u));
                    Assert.That(sut.DataSequenceNumbers, Is.EqualTo(
                        force ? new uint[] { 1, 2, 3, 4 } : [1, 2, 3]));
                    await AdvanceUntilAsync(timeProvider,
                        () => sut.LastDataSequenceNumberProcessed == 5).ConfigureAwait(false);
                    Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3, 4 }));
                }
                finally
                {
                    releaseTransfer.TrySetResult(true);
                }
            }
        }

        /// <summary>
        /// Availability tracking drops delivered sequence numbers across overlapping
        /// gaps, including wraparound, and retains messages still eligible for recovery.
        /// </summary>
        [TestCase(1u)]
        [TestCase(uint.MaxValue - 2)]
        public async Task OverlappingGapsPruneDeliveredAvailabilityAsync(uint first)
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 58
            };
            await using (sut.ConfigureAwait(false))
            {
                uint second = first + 1;
                uint third = first + 2;
                uint fourth = third == uint.MaxValue ? 1 : third + 1;
                uint fifth = fourth + 1;
                uint sixth = fifth + 1;
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(first), [], []).ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, first).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = fourth }, [third], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(fourth), [], []).ConfigureAwait(false);
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = sixth }, [fifth], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(second), [], []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(third), [], []).ConfigureAwait(false);
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = sixth }, [], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                var remembered = (HashSet<uint>)typeof(MessageProcessor).GetField(
                    "m_gapAvailableSequenceNumbers",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(sut)!;
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(fourth));
                Assert.That(remembered, Is.EquivalentTo(new uint[] { fifth }));

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == fifth).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers,
                    Is.EqualTo(new uint[] { first, second, third, fourth, fifth }));
            }
        }

        /// <summary>
        /// Filling the pending buffer forces gap recovery without advancing the recovery clock.
        /// </summary>
        [Test]
        public async Task PendingGapCapacityForcesRecoveryBeforeDeadlineAsync()
        {
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 59
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [], []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                for (uint sequenceNumber = 3; sequenceNumber < 2051; sequenceNumber += 2)
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(sequenceNumber), [], [])
                        .ConfigureAwait(false);
                }
                await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 2051 }, [], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 3 }));
            }
        }

        [Test]
        public async Task GapTimeoutDoesNotDispatchBufferedDataAfterOwnerShutdownAsync()
        {
            using var shutdown = new CancellationTokenSource();
            var processorCompleted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var ackQueue = new FakeMessageAckQueue
            {
                ShutdownToken = shutdown.Token,
                OnCompleteAsync = (_, _) =>
                {
                    processorCompleted.TrySetResult(true);
                    return default;
                }
            };
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                ackQueue, m_telemetry, timeProvider)
            {
                Id = 56
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);

                shutdown.Cancel();
                await AdvanceUntilAsync(timeProvider,
                    () => processorCompleted.Task.IsCompleted).ConfigureAwait(false);
                await processorCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            }
        }

        /// <summary>
        /// A response can overtake an earlier one on another publish worker.
        /// The original arrives within the reorder grace, so it is delivered
        /// with its Publish metadata and nothing is fetched again.
        /// </summary>
        [Test]
        public async Task OvertakenFirstMessageIsDeliveredWithoutRepublishAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 70
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [1, 2], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 3).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 2).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2 }));
                Assert.That(sut.PublishState, Is.EqualTo(PublishState.None));
                Assert.That(sut.RepublishMessageCount, Is.Zero);
                VerifyNoRepublish();
            }
        }

        [Test]
        public async Task OvertakenMessageInsideGapIsDeliveredWithoutRepublishAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 71
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [1, 2, 3], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [1, 2], [])
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.PublishState, Is.EqualTo(PublishState.None));
                VerifyNoRepublish();
            }
        }

        /// <summary>
        /// A message that does not arrive within the grace is recovered right
        /// after it, well before the gap recovery timeout.
        /// </summary>
        [Test]
        public async Task MissingMessageIsRepublishedWhenReorderGraceEndsAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 72
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [1, 2, 3], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);

                // The stale keep-alive sorts before 3, so it is only read once
                // 3 is buffered and the gap has its start time.
                await WaitForKeepAliveBarrierAsync(sut, 1).ConfigureAwait(false);

                timeProvider.Advance(TimeSpan.FromMilliseconds(99));
                await Task.Delay(50).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
                VerifyNoRepublish();

                // The worker may read the elapsed time before the advance above
                // and arm its timer after it, so the timer can still be a full
                // grace away. Step by the grace: 1 ms steps would need ~100
                // iterations then, which outlasts the timeout on slow runners.
                // Overshooting is safe, the reorder grace is handled before
                // the gap recovery timeout.
                await AdvanceUntilAsync(timeProvider, () => sut.LastDataSequenceNumberProcessed == 3,
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.PublishState, Is.EqualTo(PublishState.Republish));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));

                // The late original is only acknowledged.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
            }
        }

        /// <summary>
        /// The first message after a transfer still recovers the older
        /// messages the server advertises (PR #3565), in sequence order.
        /// </summary>
        [Test]
        public async Task FirstMessageRecoversOlderAvailableMessagesWhenReorderGraceEndsAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 73
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(5), [4, 3, 5], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 6).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.Empty);
                VerifyNoRepublish();

                await AdvanceUntilAsync(timeProvider, () => sut.DataSequenceNumbers.Contains(5),
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 3, 4, 5 }));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(2));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(5));
            }
        }

        /// <summary>
        /// A second copy of the buffered first message that advertises less
        /// must not end the grace, or the older original would be discarded
        /// when it arrives.
        /// </summary>
        [Test]
        public async Task DuplicateFirstMessageWithReducedAvailabilityStaysBufferedAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 80
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.Empty);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [2], [])
                    .ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 3).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 2, 3 }));
                VerifyNoRepublish();
            }
        }

        /// <summary>
        /// An overtaken first message that advertises nothing still waits for
        /// the older message an earlier response advertised.
        /// </summary>
        [Test]
        public async Task OlderMessageWithoutAvailabilityKeepsAdvertisedGapOfFirstMessageAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 81
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [1, 2, 3], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.Empty);

                await AdvanceUntilAsync(timeProvider, () => sut.DataSequenceNumbers.Contains(3),
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1, 2, 3 }));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task FirstMessageRecoveryCrossesSequenceNumberWrapAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 74
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(
                    BuildDataChangeMessage(1), [uint.MaxValue, 1], [])
                    .ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider, () => sut.DataSequenceNumbers.Contains(1),
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { uint.MaxValue, 1 }));
            }
        }

        /// <summary>
        /// A later response without availability must not pass a first
        /// message that still waits for its grace: the gate would drop it.
        /// </summary>
        [Test]
        public async Task NewerMessageDoesNotPassFirstMessageInReorderGraceAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 75
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], [])
                    .ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4), [], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 5).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.Empty);

                await AdvanceUntilAsync(timeProvider, () => sut.DataSequenceNumbers.Contains(4),
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 2, 3, 4 }));
            }
        }

        [Test]
        public async Task FirstMessageIsDeliveredWhenRepublishFailsAfterReorderGraceAsync()
        {
            SetupRepublishFailingFirst(2, 1);
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 76
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], [])
                    .ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider, () => sut.DataSequenceNumbers.Contains(3),
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 3 }));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Transfer recovery delivers a first message waiting for its grace
        /// in sequence with what the server advertises.
        /// </summary>
        [Test]
        public async Task TransferRecoveryDeliversFirstMessageInReorderGraceOnceAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 77
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], [])
                    .ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 4).ConfigureAwait(false);

                await sut.RecoverTransferredMessagesAsync([2, 3], CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 2, 3 }));

                timeProvider.Advance(TimeSpan.FromMilliseconds(2500));
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 4 },
                    [],
                    []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 2, 3 }));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// A full buffer ends the grace of a first message early. Older
        /// advertised messages are still recovered and nothing is skipped.
        /// </summary>
        [Test]
        public async Task PendingCapacityEndsReorderGraceOfFirstMessageAsync()
        {
            SetupRepublish();
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 78
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2), [1, 2], [])
                    .ConfigureAwait(false);
                for (uint sequenceNumber = 3; sequenceNumber <= 1025; sequenceNumber++)
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(sequenceNumber), [], [])
                        .ConfigureAwait(false);
                }
                await WaitForDataSeqNumberAsync(sut, 1025).ConfigureAwait(false);

                Assert.That(
                    sut.DataSequenceNumbers,
                    Is.EqualTo(Enumerable.Range(1, 1025).Select(i => (uint)i).ToArray()));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Shutdown after a failed recovery attempt must not deliver the
        /// buffered message when the gap timeout fires.
        /// </summary>
        [Test]
        public async Task GapTimeoutAfterReorderGraceDoesNotDispatchAfterOwnerShutdownAsync()
        {
            SetupRepublishFailingFirst(2, 1);
            using var shutdown = new CancellationTokenSource();
            var processorCompleted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var ackQueue = new FakeMessageAckQueue
            {
                ShutdownToken = shutdown.Token,
                OnCompleteAsync = (_, _) =>
                {
                    processorCompleted.TrySetResult(true);
                    return default;
                }
            };
            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                ackQueue, m_telemetry, timeProvider)
            {
                Id = 79
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3), [2, 3], [])
                    .ConfigureAwait(false);
                await WaitForMissingCountAsync(sut, 1).ConfigureAwait(false);
                await WaitForKeepAliveBarrierAsync(sut, 1).ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider, () => sut.RepublishMessageCount == 1,
                    TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

                // Republish failed, so the keep-alive is read once the walk ended.
                await WaitForKeepAliveBarrierAsync(sut, 1).ConfigureAwait(false);
                shutdown.Cancel();
                await AdvanceUntilAsync(timeProvider,
                    () => processorCompleted.Task.IsCompleted).ConfigureAwait(false);

                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(new uint[] { 1 }));
            }
        }

        /// <summary>
        /// Wait until the worker has handled everything queued with a lower
        /// sequence number. The queue orders by sequence number, so a
        /// keep-alive is read after those messages.
        /// </summary>
        private static async Task WaitForKeepAliveBarrierAsync(
            TestMessageProcessor sut,
            uint sequenceNumber)
        {
            sut.KeepAliveNotificationReceived.Reset();
            await sut.OnPublishReceivedAsync(
                new NotificationMessage { SequenceNumber = sequenceNumber },
                [],
                []).ConfigureAwait(false);
            await sut.KeepAliveNotificationReceived.WaitAsync()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            sut.KeepAliveNotificationReceived.Reset();
            sut.PublishState = PublishState.None;
        }

        private void VerifyNoRepublish()
        {
            m_mockServices.Verify(c => c.RepublishAsync(
                It.IsAny<RequestHeader>(),
                It.IsAny<uint>(),
                It.IsAny<uint>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task SequenceNumberWraparoundAdvancesLastProcessedAsync()
        {
            // Per OPC UA Part 4 §7.30.5, sequence numbers wrap from
            // uint.MaxValue to 1 (skipping 0). The processor must accept
            // this wrap as forward progress, not silently drop the
            // post-wrap message as "old".
            var availableSequenceNumbers = new List<uint>();
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 13
            };
            await using (sut.ConfigureAwait(false))
            {
                // Republish for the first message's "missing" gap (we start
                // from LastSequenceNumberProcessed=0 so no gap is computed
                // for this first one) — but for the second message, the gap
                // is empty because we wrap directly from uint.MaxValue to 1.
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = uint.MaxValue
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.LastSequenceNumberProcessed,
                    Is.EqualTo(uint.MaxValue));

                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 1
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                Assert.That(sut.KeepAliveNotificationReceived.IsSet, Is.True,
                    "Wrapped sequence number must be accepted as forward progress, " +
                    "not dropped as duplicate/old.");
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task ReceivingTransferStatusUpdateShouldUpdatePublishStateAsync()
        {
            // Arrange
            var availableSequenceNumbers = new List<uint> { 1, 2, 3 };
            var stringTable = new List<string> { "test" };
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 3
            };
            await using (sut.ConfigureAwait(false))
            {
                // Act
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 3,
                    NotificationData =
                    [
                        new ExtensionObject(new StatusChangeNotification
                        {
                            Status = StatusCodes.GoodSubscriptionTransferred
                        })
                    ]
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.StatusChangeNotificationReceived.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                // Assert
                Assert.That(sut.StatusChangeNotificationReceived.IsSet, Is.True);
                Assert.That(sut.ReceivedSequenceNumbers, Does.Contain(3));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(3));
                Assert.That(sut.PublishState, Is.EqualTo(PublishState.Transferred));

                sut.StatusChangeNotificationReceived.Reset();

                // Act
                await sut.OnPublishReceivedAsync(new NotificationMessage
                {
                    SequenceNumber = 4,
                    NotificationData =
                    [
                        new ExtensionObject(new StatusChangeNotification
                        {
                            Status = StatusCodes.BadTimeout
                        })
                    ]
                }, availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.StatusChangeNotificationReceived.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                // Assert
                Assert.That(sut.StatusChangeNotificationReceived.IsSet, Is.True);
                Assert.That(sut.ReceivedSequenceNumbers, Does.Contain(4));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(4));
                Assert.That(sut.PublishState, Is.EqualTo(PublishState.Timeout));
            }
        }

        /// <summary>
        /// V2 equivalent of the classic-engine regression captured by
        /// <c>OldMessagesAbandonedAfterRepublishTimeoutInSequentialModeAsync</c>
        /// (currently <c>[Explicit]</c> in <c>Classic/SubscriptionUnitTests.cs</c>).
        /// </summary>
        /// <remarks>
        /// Mirrors the classic test's exact arrival order — <c>[3]</c>,
        /// <c>[2]</c>, <c>[4]</c>, <c>[1]</c>, <c>[5]</c> — but queues all five
        /// while the worker is parked inside a sentinel keep-alive dispatch.
        /// The new <see cref="MessageProcessor"/> uses a
        /// <see cref="SingleReaderPriorityQueue{T}"/> keyed by <see cref="NotificationMessage.SequenceNumber"/>, so any
        /// items present in the channel at a single read are sorted by
        /// sequence number. With the consumer held, the five data messages
        /// land together and drain as <c>[1, 2, 3, 4, 5]</c> with no
        /// republishes — the reliability guarantee the classic engine fails
        /// to provide. (Without the sentinel, a fast consumer could read the
        /// first arrival before the rest queue, which is what the priority
        /// channel cannot recover from on its own.)
        /// </remarks>
        [Test]
        public async Task OutOfOrderArrivalsReorderedByPriorityChannelAsync()
        {
            var availableSequenceNumbers = new List<uint> { 1, 2, 3, 4, 5 };
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 11
            };
            await using (sut.ConfigureAwait(false))
            {
                // Arrange: drain the gate, then park the worker inside a
                // sentinel keep-alive dispatch so all five data messages
                // queue up in the priority channel before any are read.
                // The keep-alive does not advance the data dedup gate
                // (LastDataSequenceNumberProcessed) so the burst is still
                // processed as a fresh sequence starting at 1.
                sut.Block.Wait();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 1u },
                    availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                foreach (uint seq in new uint[] { 3, 2, 4, 1, 5 })
                {
                    await sut.OnPublishReceivedAsync(BuildDataChangeMessage(seq),
                        availableSequenceNumbers, stringTable).ConfigureAwait(false);
                }
                sut.Block.Release();

                // Act
                await WaitForLastSeqNumberAsync(sut, 5).ConfigureAwait(false);

                // Assert: the first entry is the sentinel keep-alive; the
                // remaining entries must be the data burst in strict
                // sequence-number order.
                Assert.That(sut.ReceivedSequenceNumbers,
                    Has.Count.EqualTo(6));
                Assert.That(sut.ReceivedSequenceNumbers[0], Is.EqualTo(1u),
                    "first entry should be the sentinel keep-alive");
                Assert.That(sut.ReceivedSequenceNumbers.Skip(1),
                    Is.EqualTo(new uint[] { 1, 2, 3, 4, 5 }));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(5));
                Assert.That(sut.MissingMessageCount, Is.Zero);
                Assert.That(sut.RepublishMessageCount, Is.Zero);
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        /// <summary>
        /// V2 equivalent of the classic-engine regression captured by
        /// <c>OldMessagesAbandonedAfterRepublishTimeoutInSequentialModeAsync</c>,
        /// stressed in serial timing instead of as a burst.
        /// </summary>
        /// <remarks>
        /// Same arrival order — <c>[3]</c>, <c>[2]</c>, <c>[4]</c>, <c>[1]</c>,
        /// <c>[5]</c> — but each forward-progressing push waits for delivery
        /// before the next is queued. The V2 engine's monotonic dedup gate
        /// (<c>LastDataSequenceNumberProcessed</c>) silently discards the
        /// stale <c>[2]</c> and <c>[1]</c> instead of re-inserting them
        /// out of order; <c>[3, 4, 5]</c> are delivered in strict ascending
        /// order with no republishes.
        /// </remarks>
        [Test]
        public async Task LateArrivalsDiscardedAfterDedupGateAdvancedAsync()
        {
            var availableSequenceNumbers = new List<uint>();
            var stringTable = new List<string> { "test" };

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 12
            };
            await using (sut.ConfigureAwait(false))
            {
                // [3]: first data message after create. The empty
                // AvailableInRetransmissionQueue suppresses the
                // first-after-create speculative republish path, so [3]
                // goes straight to the handler.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(3),
                    availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 3).ConfigureAwait(false);

                // [2] is strictly behind LastDataSeq=3. Queue [2] then [4]
                // back-to-back; the priority channel picks [2] first
                // (lowest SequenceNumber) so the worker reads [2], discards
                // it silently, then reads [4] and delivers it. Waiting for
                // LastSeq == 4 confirms both happened in that order.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(2),
                    availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(4),
                    availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 4).ConfigureAwait(false);

                // Same shape for [1] (even staler) followed by [5].
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1),
                    availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(5),
                    availableSequenceNumbers, stringTable).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 5).ConfigureAwait(false);

                // Assert: only forward-progressing messages were delivered,
                // in strict order; the late [2] and [1] were discarded.
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 3, 4, 5 }));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(5));
                Assert.That(sut.MissingMessageCount, Is.Zero);
                Assert.That(sut.RepublishMessageCount, Is.Zero);
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        /// <summary>
        /// A transferred subscription that stays quiet must still recover the
        /// notifications the server kept in its retransmission queue: the
        /// gap-walk republish only runs when a new data message arrives, so
        /// the transfer itself has to drive the recovery.
        /// </summary>
        [Test]
        public async Task RecoverTransferredMessagesRepublishesWithoutNewNotificationsAsync()
        {
            SetupRepublish();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 21
            };
            await using (sut.ConfigureAwait(false))
            {
                // Act: transfer reports three messages still in the server
                // retransmission queue, reported out of order.
                await sut.RecoverTransferredMessagesAsync([4, 2, 3], default)
                    .ConfigureAwait(false);

                // Assert: all three are recovered, in ascending order, and
                // flagged as republished notifications.
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 2, 3, 4 }));
                Assert.That(sut.PublishState, Is.EqualTo(PublishState.Republish));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(3));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(4));
                Assert.That(sut.AvailableInRetransmissionQueue, Is.Empty,
                    "transfer recovery must not publish its local snapshot");
                await m_completion.WaitForQueuedAckAsync(3).ConfigureAwait(false);

                // The dedup gate advanced past the recovered messages, so the
                // next publish is not mistaken for a gap and nothing is
                // republished a second time.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(5),
                    [4, 2, 3], []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 5).ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 2, 3, 4, 5 }));
                Assert.That(sut.MissingMessageCount, Is.Zero);
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(3));
            }
        }

        [Test]
        public async Task RecoverTransferredMessagesPreservesNewerAvailableSetAsync()
        {
            int republishCalls = 0;
            var firstRepublishStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstRepublish = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (RequestHeader _, uint _, uint sequenceNumber,
                    CancellationToken _) =>
                {
                    if (Interlocked.Increment(ref republishCalls) == 1)
                    {
                        firstRepublishStarted.SetResult(true);
                        await releaseFirstRepublish.Task
                            .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    return new RepublishResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        NotificationMessage = BuildDataChangeMessage(sequenceNumber)
                    };
                });

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 25
            };
            await using (sut.ConfigureAwait(false))
            {
                Task recoverTask = sut.RecoverTransferredMessagesAsync([7, 8], default)
                    .AsTask();

                await firstRepublishStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                // The keep-alive names 9, the message right after the
                // recovered ones, so processing it after the recovery does
                // not start a keep-alive gap recovery that races the
                // republish count asserted below.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 9 },
                    [11, 12],
                    []).ConfigureAwait(false);

                Assert.That(sut.AvailableInRetransmissionQueue,
                    Is.EqualTo(new uint[] { 11, 12 }));

                releaseFirstRepublish.SetResult(true);
                await recoverTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                Assert.That(sut.AvailableInRetransmissionQueue,
                    Is.EqualTo(new uint[] { 11, 12 }));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task RecoverTransferredMessagesWithoutAvailableSequenceNumbersDoesNothingAsync()
        {
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 22
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.RecoverTransferredMessagesAsync([], default)
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers, Is.Empty);
                Assert.That(sut.RepublishMessageCount, Is.Zero);
                Assert.That(sut.LastSequenceNumberProcessed, Is.Zero);
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.IsAny<uint>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        /// <summary>
        /// Sequence numbers wrap from <see cref="uint.MaxValue"/> to 1
        /// (Part 4 §7.30.5), so a retransmission queue spanning the wrap must
        /// still be recovered oldest-first.
        /// </summary>
        [Test]
        public async Task RecoverTransferredMessagesOrdersAcrossSequenceNumberWrapAsync()
        {
            SetupRepublish();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 23
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.RecoverTransferredMessagesAsync(
                    [3, uint.MaxValue - 5, 5], default)
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[]
                    {
                        uint.MaxValue - 5, 3, 5
                    }));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(5));
            }
        }

        /// <summary>
        /// A reconnect that transfers the subscription onto the same object
        /// keeps the dedup gate. Messages that were already dispatched but
        /// not yet acknowledged are still listed as available by the server
        /// (Part 4 §5.14.7.2); they must be acknowledged, not republished and
        /// dispatched a second time.
        /// </summary>
        [Test]
        public async Task RecoverTransferredMessagesSkipsAlreadyProcessedMessagesAsync()
        {
            SetupRepublish();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 27
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(9),
                    [], []).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(10),
                    [], []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 10).ConfigureAwait(false);
                await m_completion.WaitForQueuedAckAsync(2).ConfigureAwait(false);
                List<SubscriptionAcknowledgement> beforePruning = m_completion.QueuedAcks;
                Assert.That(m_completion.ClearQueuedAcks(sut.Id), Is.EqualTo(2));
                Assert.That(m_completion.QueuedAcks, Is.Empty);
                Assert.That(beforePruning.Select(acknowledgement => acknowledgement.SequenceNumber),
                    Is.EqualTo(new uint[] { 9, 10 }),
                    "Pruning the queue must not clear an acknowledgement snapshot already held by the test.");

                await sut.RecoverTransferredMessagesAsync([9, 10, 11], default)
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 9, 10, 11 }));
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.Is<uint>(s => s == 9 || s == 10),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
                await m_completion.WaitForQueuedAckAsync(3).ConfigureAwait(false);
                Assert.That(
                    m_completion.QueuedAcks.Select(a => a.SequenceNumber),
                    Is.EquivalentTo(new uint[] { 9, 10, 11 }));
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(11));
            }
        }

        [Test]
        public async Task RecoverTransferredMessagesAdvancesGateWhenRepublishFailsAsync()
        {
            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new ServiceResultException(
                    StatusCodes.BadMessageNotAvailable));

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 24
            };
            await using (sut.ConfigureAwait(false))
            {
                // A server that dropped the messages must not fail the
                // recovery - the gate still advances past the sequence
                // numbers the server reported as sent.
                await sut.RecoverTransferredMessagesAsync([7, 8], default)
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers, Is.Empty);
                Assert.That(sut.RepublishMessageCount, Is.EqualTo(2));
                Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(8));

                // The next message is therefore delivered without a gap walk.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(9),
                    [], []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 9).ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 9 }));
                Assert.That(sut.MissingMessageCount, Is.Zero);
            }
        }

        /// <summary>
        /// Messages a transfer recovery could neither recover nor remember stay
        /// ahead of the data gate, so a later recovery republishes them instead
        /// of acknowledging them as delivered.
        /// </summary>
        [Test]
        public async Task RecoverTransferredMessagesKeepsUnrememberedMessagesAheadOfTheGateAsync()
        {
            const uint kCount = 2100;
            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new ServiceResultException(StatusCodes.BadSecureChannelClosed));

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 31
            };
            await using (sut.ConfigureAwait(false))
            {
                var available = new List<uint>();
                for (uint i = 1; i <= kCount; i++)
                {
                    available.Add(i);
                }
                await sut.RecoverTransferredMessagesAsync(available, default)
                    .ConfigureAwait(false);
                Assert.That(sut.ReceivedSequenceNumbers, Is.Empty);
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.LessThan(kCount));

                SetupRepublish();
                await sut.RecoverTransferredMessagesAsync([kCount], default)
                    .ConfigureAwait(false);
                Assert.That(sut.ReceivedSequenceNumbers, Does.Contain(kCount));
            }
        }

        /// <summary>
        /// A gap republish that failed leaves the message undelivered although
        /// the data gate moved past it. Transfer recovery must republish it
        /// instead of acknowledging it as already dispatched, while messages
        /// really dispatched are still only acknowledged.
        /// </summary>
        [Test]
        public async Task RecoverTransferredMessagesRepublishesMessageWhoseGapRepublishFailedAsync()
        {
            // Fail both the gap republish and the retry when the gap times out.
            SetupRepublishFailingFirst(11, 2);
            var timeProvider = new FakeTimeProvider();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 29
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(10),
                    [], []).ConfigureAwait(false);
                // Data 11 is lost and its republish fails. Data 12 waits
                // behind the hole until the gap timeout skips it.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(12),
                    [11, 12], []).ConfigureAwait(false);
                await AdvanceUntilAsync(timeProvider,
                    () => sut.ReceivedSequenceNumbers.Count >= 2).ConfigureAwait(false);
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 10, 12 }));

                await sut.RecoverTransferredMessagesAsync([11, 12], default)
                    .ConfigureAwait(false);

                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 10, 12, 11 }));
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.Is<uint>(s => s == 11),
                        It.IsAny<CancellationToken>()),
                    Times.Exactly(3));
                m_mockServices.Verify(
                    c => c.RepublishAsync(
                        It.IsAny<RequestHeader>(),
                        It.IsAny<uint>(),
                        It.Is<uint>(s => s == 12),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(12));
            }
        }

        /// <summary>
        /// A keep-alive recovery whose republish fails must not advance the
        /// data gate over the unrecovered message, so the gap-walk of the
        /// next data message retries it.
        /// </summary>
        [Test]
        public async Task KeepAliveRecoveryFailureLeavesGapForNextDataMessageAsync()
        {
            SetupRepublishFailingFirst(11, 1);

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 30
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(10),
                    [], []).ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 10).ConfigureAwait(false);

                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 12 },
                    [11], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                Assert.That(sut.LastDataSequenceNumberProcessed, Is.EqualTo(10));

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(12),
                    [11, 12], []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 4).ConfigureAwait(false);

                // 10, the keep-alive 12, then 11 recovered by the gap-walk
                // and data 12.
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 10, 12, 11, 12 }));
            }
        }

        /// <summary>
        /// A keep-alive that proves a gap nothing can be recovered for must
        /// not advance the data gate: the missing message may still be in
        /// flight and must be delivered when it arrives.
        /// </summary>
        [Test]
        public async Task KeepAliveWithoutRecoverableMessagesKeepsDataGateAsync()
        {
            SetupRepublish();

            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 31
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(10),
                    [], []).ConfigureAwait(false);
                await WaitForDataSeqNumberAsync(sut, 10).ConfigureAwait(false);

                // The keep-alive overtakes data 11, which the server does
                // not list (no retransmission queue).
                sut.KeepAliveNotificationReceived.Reset();
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 12 },
                    [], []).ConfigureAwait(false);
                await sut.KeepAliveNotificationReceived.WaitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(11),
                    [], []).ConfigureAwait(false);
                // Data 13 follows, so a dropped 11 shows in the content below
                // instead of as a timeout.
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(13),
                    [], []).ConfigureAwait(false);
                DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (!sut.ReceivedSequenceNumbers.ToArray().Contains(13u) &&
                    DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(10).ConfigureAwait(false);
                }

                // 10, the keep-alive 12, then the late original 11, then 13.
                Assert.That(sut.ReceivedSequenceNumbers,
                    Is.EqualTo(new uint[] { 10, 12, 11, 13 }));
                Assert.That(sut.RepublishMessageCount, Is.Zero);
            }
        }

        [Test]
        public async Task RecoverTransferredMessagesPropagatesCancellationDuringRepublishCallbackAsync()
        {
            SetupRepublish();

            using var cts = new CancellationTokenSource();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry)
            {
                Id = 26
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.Block.WaitAsync().ConfigureAwait(false);
                bool blockHeld = true;
                try
                {
                    Task recoverTask = sut.RecoverTransferredMessagesAsync([10], cts.Token)
                        .AsTask();

                    await sut.DataChangeNotificationReceived.WaitAsync()
                        .WaitAsync(TimeSpan.FromSeconds(5))
                        .ConfigureAwait(false);
                    cts.Cancel();
                    sut.Block.Release();
                    blockHeld = false;

                    await Assert.ThrowsAsync<OperationCanceledException>(
                        async () => await recoverTask.ConfigureAwait(false));
                    Assert.That(sut.LastSequenceNumberProcessed, Is.EqualTo(10));
                    Assert.That(sut.RepublishMessageCount, Is.EqualTo(1));
                }
                finally
                {
                    if (blockHeld)
                    {
                        sut.Block.Release();
                    }
                }
            }
        }

        private void SetupRepublishFailingFirst(
            uint failingSequenceNumber, int failures, bool unavailable = false, Action? onLastFailure = null)
        {
            int remaining = failures;
            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, uint _, uint sequenceNumber, CancellationToken _) =>
                {
                    if (sequenceNumber == failingSequenceNumber &&
                        Interlocked.Decrement(ref remaining) >= 0)
                    {
                        if (remaining == 0)
                        {
                            onLastFailure?.Invoke();
                        }
                        throw new ServiceResultException(unavailable
                            ? StatusCodes.BadMessageNotAvailable : StatusCodes.BadSecureChannelClosed);
                    }
                    return new ValueTask<RepublishResponse>(new RepublishResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        NotificationMessage = BuildDataChangeMessage(sequenceNumber)
                    });
                });
        }

        private void SetupRepublish()
        {
            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((RequestHeader _, uint _, uint sequenceNumber,
                    CancellationToken _) => new RepublishResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        NotificationMessage = BuildDataChangeMessage(sequenceNumber)
                    });
        }

        private static NotificationMessage BuildNotificationMessage(string kind, uint sequenceNumber)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData = kind switch
                {
                    "data" => [new ExtensionObject(new DataChangeNotification())],
                    "event" => [new ExtensionObject(new EventNotificationList())],
                    "status" => [new ExtensionObject(new StatusChangeNotification { Status = StatusCodes.Good })],
                    "keepalive" => [],
                    _ => throw new ArgumentOutOfRangeException(nameof(kind))
                }
            };
        }

        /// <summary>
        /// Keep-alives that list many sequence numbers inside an open gap are
        /// remembered only up to a limit, and the recovery at the gap timeout
        /// sends a bounded number of Republish requests before it skips the rest.
        /// </summary>
        [Test]
        [CancelAfter(60_000)]
        public async Task GapRecoveryRepublishesABoundedNumberOfListedMessagesAsync()
        {
            const uint kGapEnd = 200_000;
            var timeProvider = new FakeTimeProvider();
            int republishCalls = 0;
            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref republishCalls);
                    throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
                });
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 90
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // Message 2 is not listed, so nothing is recoverable in order and
                // the keep-alives only open the gap and list what lies inside it.
                for (uint k = 0; k < 20; k++)
                {
                    uint first = 3 + (k * 5000);
                    var listed = new List<uint>(5000);
                    for (uint i = 0; i < 5000; i++)
                    {
                        listed.Add(first + i);
                    }
                    await sut.OnPublishReceivedAsync(
                        new NotificationMessage { SequenceNumber = kGapEnd }, listed, [])
                        .ConfigureAwait(false);
                }
                await WaitForReceivedCountAsync(sut, 21).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref republishCalls), Is.Zero);

                // The last response lists no messages, so recovery only has what
                // the gap remembered.
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = kGapEnd }, [], [])
                    .ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 22).ConfigureAwait(false);

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == kGapEnd - 1,
                    timeoutSeconds: 30).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref republishCalls),
                    Is.InRange(1, MessageProcessor.kMaxGapAvailableSequenceNumbers));
            }
        }

        /// <summary>
        /// A recovery stops sending Republish requests after several in a row
        /// failed, and skips the remaining messages instead of holding delivery.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task GapRecoveryStopsAfterConsecutiveRepublishFailuresAsync()
        {
            var timeProvider = new FakeTimeProvider();
            int republishCalls = 0;
            m_mockServices
                .Setup(c => c.RepublishAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<uint>(),
                    It.IsAny<uint>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref republishCalls);
                    throw new ServiceResultException(StatusCodes.BadTimeout);
                });
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 91
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [1], [])
                    .ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);
                await sut.OnPublishReceivedAsync(
                    new NotificationMessage { SequenceNumber = 20 },
                    [.. Enumerable.Range(3, 17).Select(i => (uint)i)],
                    []).ConfigureAwait(false);
                await WaitForReceivedCountAsync(sut, 2).ConfigureAwait(false);

                await AdvanceUntilAsync(timeProvider,
                    () => sut.LastDataSequenceNumberProcessed == 19).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref republishCalls),
                    Is.EqualTo(MessageProcessor.kMaxConsecutiveRepublishFailures));
            }
        }

        /// <summary>
        /// The ingress queue holds messages up to a byte budget besides its message
        /// count. A message beyond the budget waits until the queue drains.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task IngressQueueWaitsWhenItsByteBudgetIsFullAsync()
        {
            // One large notification body shared by all messages.
            const int kItems = 100_000;
            var items = new MonitoredItemNotification[kItems];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = new MonitoredItemNotification { ClientHandle = 1 };
            }
            var body = new DataChangeNotification { MonitoredItems = items };
            NotificationMessage Large(uint sequenceNumber)
            {
                return new NotificationMessage
                {
                    SequenceNumber = sequenceNumber,
                    NotificationData = [new ExtensionObject(body)]
                };
            }
            int size = MessageProcessor.EstimateRetainedSize(Large(1));
            Assert.That(size, Is.GreaterThan(kItems * 64));
            int fits = (int)(MessageProcessor.kMaxQueuedBytes / size);
            Assert.That(fits, Is.InRange(2, 1000));

            var sut = new TestMessageProcessor(m_mockServices.Object, m_completion, m_telemetry)
            {
                Id = 92
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.Block.WaitAsync().ConfigureAwait(false);
                bool blockHeld = true;
                try
                {
                    // The first message is taken by the worker and blocks in its callback.
                    await sut.OnPublishReceivedAsync(Large(1), [], []).ConfigureAwait(false);
                    await sut.DataChangeNotificationReceived.WaitAsync()
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    for (uint i = 0; i < fits - 1; i++)
                    {
                        await sut.OnPublishReceivedAsync(Large(2 + i), [], [])
                            .AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }

                    Task overBudget = sut.OnPublishReceivedAsync(Large(1 + (uint)fits), [], []).AsTask();
                    await Task.Delay(200).ConfigureAwait(false);
                    Assert.That(overBudget.IsCompleted, Is.False,
                        "A message beyond the byte budget must wait for room.");

                    sut.Block.Release();
                    blockHeld = false;
                    await overBudget.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    await WaitForDataSeqNumberAsync(sut, 1 + (uint)fits, 10).ConfigureAwait(false);
                }
                finally
                {
                    if (blockHeld)
                    {
                        sut.Block.Release();
                    }
                }
            }
        }

        /// <summary>
        /// A large message that fills the gap buffer behind several holes is not
        /// left above the byte limit: the gaps are skipped until the buffer is
        /// below it again, without waiting for further messages or the deadline.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task GapBufferReturnsBelowItsByteLimitBehindSeveralHolesAsync()
        {
            var item = new MonitoredItemNotification { ClientHandle = 1 };
            NotificationMessage Sized(uint sequenceNumber, int items)
            {
                var notifications = new MonitoredItemNotification[items];
                for (int i = 0; i < notifications.Length; i++)
                {
                    notifications[i] = item;
                }
                return new NotificationMessage
                {
                    SequenceNumber = sequenceNumber,
                    NotificationData = [new ExtensionObject(
                        new DataChangeNotification { MonitoredItems = notifications })]
                };
            }
            const int kSmallItems = 8190;
            const int kLargeItems = 516_000;
            const int kSmallMessages = 7;
            long small = MessageProcessor.EstimateRetainedSize(Sized(1, kSmallItems));
            long large = MessageProcessor.EstimateRetainedSize(Sized(1, kLargeItems));
            Assert.That(large, Is.LessThan(MessageProcessor.kMaxPendingBytes));
            Assert.That((kSmallMessages - 1) * small + large,
                Is.GreaterThanOrEqualTo(MessageProcessor.kMaxPendingBytes),
                "Skipping only the oldest gap must leave the buffer full.");

            var timeProvider = new FakeTimeProvider();
            var sut = new TestMessageProcessor(m_mockServices.Object,
                m_completion, m_telemetry, timeProvider)
            {
                Id = 93
            };
            await using (sut.ConfigureAwait(false))
            {
                await sut.OnPublishReceivedAsync(BuildDataChangeMessage(1), [], []).ConfigureAwait(false);
                await WaitForLastSeqNumberAsync(sut, 1).ConfigureAwait(false);

                // 3, 5, ... 15 wait behind holes; 17 brings the buffer over its limit.
                uint sequenceNumber = 3;
                for (int i = 0; i < kSmallMessages; i++, sequenceNumber += 2)
                {
                    await sut.OnPublishReceivedAsync(Sized(sequenceNumber, kSmallItems), [], [])
                        .ConfigureAwait(false);
                }
                await sut.OnPublishReceivedAsync(Sized(sequenceNumber, kLargeItems), [], [])
                    .ConfigureAwait(false);

                // The oldest small messages are delivered until the rest fits.
                var expected = new List<uint> { 1 };
                int remaining = kSmallMessages;
                while (remaining * small + large >= MessageProcessor.kMaxPendingBytes)
                {
                    expected.Add(3 + (2 * (uint)(kSmallMessages - remaining)));
                    remaining--;
                }
                Assert.That(expected, Has.Count.GreaterThan(2));
                await WaitForDataSeqNumberAsync(sut, expected[expected.Count - 1], 10).ConfigureAwait(false);
                Assert.That(sut.DataSequenceNumbers, Is.EqualTo(expected));
            }
        }

        /// <summary>
        /// The retained size of a decoded body grows with its notifications.
        /// </summary>
        [Test]
        public void RetainedSizeEstimateCountsNotificationsOfDecodedBodies()
        {
            NotificationMessage keepAlive = new() { SequenceNumber = 1 };
            NotificationMessage data = BuildDataChangeMessage(2);
            var events = new NotificationMessage
            {
                SequenceNumber = 3,
                NotificationData =
                [
                    new ExtensionObject(new EventNotificationList
                    {
                        Events = [new EventFieldList(), new EventFieldList()]
                    })
                ]
            };
            int empty = MessageProcessor.EstimateRetainedSize(keepAlive);
            Assert.That(empty, Is.GreaterThan(0));
            Assert.That(MessageProcessor.EstimateRetainedSize(data), Is.GreaterThan(empty));
            Assert.That(MessageProcessor.EstimateRetainedSize(events),
                Is.GreaterThan(MessageProcessor.EstimateRetainedSize(data)));
        }

        /// <summary>
        /// A body that stays encoded because its type is unknown counts with its
        /// length.
        /// </summary>
        [Test]
        public void RetainedSizeEstimateCountsBodiesKeptEncoded()
        {
            const int kBodyLength = 1024 * 1024;
            var message = new NotificationMessage
            {
                SequenceNumber = 1,
                NotificationData =
                [
                    new ExtensionObject(
                        new ExpandedNodeId(4711u, 2),
                        ByteString.From(new byte[kBodyLength]))
                ]
            };
            Assert.That(MessageProcessor.EstimateRetainedSize(message),
                Is.GreaterThanOrEqualTo(kBodyLength));
        }

        private static NotificationMessage BuildDataChangeMessage(uint sequenceNumber)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData =
                [
                    new ExtensionObject(new DataChangeNotification
                    {
                        MonitoredItems =
                        [
                            new MonitoredItemNotification()
                        ]
                    })
                ]
            };
        }

        private static async Task WaitForLastSeqNumberAsync(
            TestMessageProcessor sut,
            uint expected,
            int timeoutSeconds = 5)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (sut.LastSequenceNumberProcessed < expected)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    Assert.Fail(
                        $"Timeout: LastSequenceNumberProcessed = {sut.LastSequenceNumberProcessed}, " +
                        $"expected = {expected}, received = " +
                        $"[{string.Join(",", sut.ReceivedSequenceNumbers)}]");
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Advance the fake clock past the gap recovery timeout until the
        /// condition holds, so the test does not depend on when the worker
        /// arms its timer.
        /// </summary>
        private static async Task AdvanceUntilAsync(
            FakeTimeProvider timeProvider,
            Func<bool> condition,
            TimeSpan? step = null,
            int timeoutSeconds = 5)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (!condition())
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    Assert.Fail("Timeout: the gap recovery timeout had no effect.");
                }
                timeProvider.Advance(step ?? TimeSpan.FromMilliseconds(2500));
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        private static async Task WaitForMissingCountAsync(
            TestMessageProcessor sut,
            long expected,
            int timeoutSeconds = 5)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (sut.MissingMessageCount < expected)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    Assert.Fail(
                        $"Timeout: MissingMessageCount = {sut.MissingMessageCount}, " +
                        $"expected = {expected}");
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        private static async Task WaitForReceivedCountAsync(
            TestMessageProcessor sut,
            int expected,
            int timeoutSeconds = 5)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (sut.ReceivedSequenceNumbers.Count < expected)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    Assert.Fail(
                        $"Timeout: received {sut.ReceivedSequenceNumbers.Count}, " +
                        $"expected = {expected}");
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        private static async Task WaitForDataSeqNumberAsync(
            TestMessageProcessor sut,
            uint expected,
            int timeoutSeconds = 5)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (sut.LastDataSequenceNumberProcessed != expected)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    Assert.Fail(
                        $"Timeout: LastDataSequenceNumberProcessed = " +
                        $"{sut.LastDataSequenceNumberProcessed}, expected = {expected}");
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        private sealed class TestMessageProcessor : MessageProcessor
        {
            public TestMessageProcessor(ISubscriptionServiceSetClientMethods session,
                IMessageAckQueue completion,
                ITelemetryContext telemetry,
                TimeProvider? timeProvider = null,
                INotificationDelivery? delivery = null)
                : base(session, completion, telemetry, timeProvider, delivery)
            {
            }

            public new IReadOnlyList<uint> AvailableInRetransmissionQueue
            {
                get => base.AvailableInRetransmissionQueue;
                set => base.AvailableInRetransmissionQueue = value;
            }

            public SemaphoreSlim Block { get; } = new(1, 1);

            public AsyncManualResetEvent DataChangeNotificationReceived { get; } = new();

            public AsyncManualResetEvent EventNotificationReceived { get; } = new();

            public AsyncManualResetEvent KeepAliveNotificationReceived { get; } = new();

            public new uint LastSequenceNumberProcessed
            {
                get => base.LastSequenceNumberProcessed;
                set => base.LastSequenceNumberProcessed = value;
            }

            public PublishState PublishState { get; set; }
            public List<uint> ReceivedSequenceNumbers { get; } = [];
            public List<uint> DataSequenceNumbers { get; } = [];
            public List<uint> RepublishedData { get; } = [];
            public AsyncManualResetEvent StatusChangeNotificationReceived { get; } = new();
            public DeferredCallbackMode DeferredCallbackMode { get; init; }

            public TaskCompletionSource<bool> CallbackReturned { get; } = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<bool>? DeferredDispatchGuard { get; private set; }
            public bool IsDispatchingForTest => IsDispatchingNotification;
            public Func<uint, ValueTask>? NotificationCallback { get; set; }

            public new ValueTask RecoverTransferredMessagesAsync(
                IReadOnlyList<uint> availableSequenceNumbers, CancellationToken ct)
            {
                return base.RecoverTransferredMessagesAsync(
                    availableSequenceNumbers, ct);
            }

            public async ValueTask WaitAsync()
            {
                await Block.WaitAsync().ConfigureAwait(false);
                Block.Release();
            }

            public ValueTask ResetGenerationAsync()
            {
                return ResetMessageGenerationAsync(_ => default, _ => default, CancellationToken.None);
            }

            protected override async ValueTask DisposeAsync(bool disposing)
            {
                CallbackReturned.TrySetResult(true);
                try
                {
                    await base.DisposeAsync(disposing).ConfigureAwait(false);
                }
                finally
                {
                    if (DeferredDispatchGuard != null)
                    {
                        await DeferredDispatchGuard.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                }
            }

            protected override ValueTask OnDataChangeNotificationAsync(uint sequenceNumber,
                DateTime publishTime, DataChangeNotification notification,
                PublishState publishStateMask, IReadOnlyList<string> stringTable)
            {
                ReceivedSequenceNumbers.Add(sequenceNumber);
                DataSequenceNumbers.Add(sequenceNumber);
                if ((publishStateMask & PublishState.Republish) != 0)
                {
                    RepublishedData.Add(sequenceNumber);
                }
                if (publishStateMask != PublishState.None)
                {
                    PublishState = publishStateMask;
                }
                DataChangeNotificationReceived.Set();
                if (DeferredCallbackMode == DeferredCallbackMode.Data)
                {
                    StartDeferredProbe();
                }
                return InvokeNotificationAsync(sequenceNumber);
            }

            protected override ValueTask OnEventDataNotificationAsync(uint sequenceNumber,
                DateTime publishTime, EventNotificationList notification,
                PublishState publishStateMask, IReadOnlyList<string> stringTable)
            {
                ReceivedSequenceNumbers.Add(sequenceNumber);
                DataSequenceNumbers.Add(sequenceNumber);
                if (publishStateMask != PublishState.None)
                {
                    PublishState = publishStateMask;
                }
                EventNotificationReceived.Set();
                if (DeferredCallbackMode == DeferredCallbackMode.Event)
                {
                    StartDeferredProbe();
                }
                return InvokeNotificationAsync(sequenceNumber);
            }

            protected override ValueTask OnKeepAliveNotificationAsync(uint sequenceNumber,
                                        DateTime publishTime, PublishState publishStateMask)
            {
                ReceivedSequenceNumbers.Add(sequenceNumber);
                if (publishStateMask != PublishState.None)
                {
                    PublishState = publishStateMask;
                }
                KeepAliveNotificationReceived.Set();
                return InvokeNotificationAsync(sequenceNumber);
            }

            protected override void OnPublishStateChanged(PublishState stateMask)
            {
                PublishState = stateMask;
                base.OnPublishStateChanged(stateMask);
            }

            protected override async ValueTask OnStatusChangeNotificationAsync(uint sequenceNumber,
                DateTime publishTime, StatusChangeNotification notification,
                PublishState publishStateMask, IReadOnlyList<string> stringTable)
            {
                ReceivedSequenceNumbers.Add(sequenceNumber);
                if (publishStateMask != PublishState.None)
                {
                    PublishState = publishStateMask;
                }
                StatusChangeNotificationReceived.Set();
                if (DeferredCallbackMode == DeferredCallbackMode.Status)
                {
                    StartDeferredProbe();
                }
                await InvokeNotificationAsync(sequenceNumber).ConfigureAwait(false);
            }

            private void StartDeferredProbe()
            {
                DeferredDispatchGuard = Task.Run(async () =>
                {
                    await CallbackReturned.Task.ConfigureAwait(false);
                    return IsDispatchingForTest;
                });
            }

            private async ValueTask InvokeNotificationAsync(uint sequenceNumber)
            {
                if (NotificationCallback != null)
                {
                    await NotificationCallback(sequenceNumber).ConfigureAwait(false);
                }
                await WaitAsync().ConfigureAwait(false);
            }
        }

        private enum DeferredCallbackMode
        {
            None,
            Data,
            Event,
            Status
        }

        private FakeMessageAckQueue m_completion;
        private ITelemetryContext m_telemetry;
        private Mock<ISubscriptionServiceSetClientMethods> m_mockServices;
    }
}
