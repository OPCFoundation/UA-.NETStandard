// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CA2007

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    [TestFixture]
    [Category("Subscription")]
    [Parallelizable]
    public class SentMessageQueueTests
    {
        /// <summary>
        /// A bad hint is not a reason to discard the original payload or block a newer message.
        /// </summary>
        [TestCase("missing")]
        [TestCase("negative")]
        [TestCase("pastEnd")]
        [TestCase("duplicate")]
        [TestCase("unordered")]
        [TestCase("badCandidate")]
        [TestCase("badRequired")]
        public void UnusableOmissionHintsDoNotBlockLaterPublish(string scenario)
        {
            var large = new DataValue(Variant.From(ByteString.From(new byte[4096])));
            var invalid = new DataValue(Variant.From(new ExtensionObject(new ExpandedNodeId(1u), "{}")));
            DataValue first = scenario == "badCandidate" ? invalid : large;
            DataValue second = scenario == "badRequired" ? invalid : new DataValue(42);
            NotificationMessage original = CreateMessage(1);
            if (scenario != "missing")
            {
                original.NotificationData = [new ExtensionObject(new DataChangeNotification
                {
                    MonitoredItems =
                    [
                        new MonitoredItemNotification { ClientHandle = 1, Value = first },
                        new MonitoredItemNotification { ClientHandle = 2, Value = second }
                    ]
                })];
            }
            ArrayOf<int> indices = scenario switch
            {
                "negative" => [-1],
                "pastEnd" => [0, 2],
                "duplicate" => [0, 0],
                "unordered" => [1, 0],
                _ => [0]
            };
            var queue = SentMessageQueue.CreateRestored(
                () => 1, 2, null, Mock.Of<ILogger>(), [original, CreateMessage(2)], 3, 0,
                new Dictionary<uint, ArrayOf<int>> { [1] = indices });
            var server = new Mock<IServerContext>();
            server.SetupGet(s => s.MessageContext)
                .Returns(ServiceMessageContext.Create(NUnitTelemetryContext.Create()));
            using var context = new OperationContext(Mock.Of<ISession>(), DiagnosticsMasks.None);
            context.Execution.StartResponseBudget(256);
            var budget = new NotificationBudget(context, server.Object);
            NotificationMessage? selected = queue.TryDequeueQueued([], false, out bool more, out var lease, budget);
            try
            {
                Assert.That(more, Is.True);
                Assert.That(selected!.IsEqual(original), Is.True);
                Assert.That(lease!.OptionalIndices, Is.Null);
                Assert.That(queue.FindForRepublish(1)!.IsEqual(original), Is.True);
                NotificationMessage? next = queue.TryDequeueQueued([], false, out more, out var nextLease, budget);
                nextLease?.Release();
                Assert.That(next!.SequenceNumber, Is.EqualTo(2u));
                Assert.That(more, Is.False);
            }
            finally
            {
                lease?.Release();
                queue.Clear();
            }
        }

        /// <summary>
        /// The queue submits the payloads and the post-selection boundary in one operation
        /// before the selected message becomes visible to Republish.
        /// </summary>
        [Test]
        public void CommitStoreReceivesPayloadAndSendBoundaryTogether()
        {
            var store = new Mock<ISubscriptionRetransmissionCommitStore>(MockBehavior.Strict);
            var queue = new SentMessageQueue(() => 41, 2, store.Object, Mock.Of<ILogger>());
            var first = CreateMessage(queue.AssignSequenceNumber());
            var second = CreateMessage(queue.AssignSequenceNumber());
            store.Setup(s => s.CommitRetransmissionState(
                    41, 3, It.Is<ArrayOf<NotificationMessage>>(messages =>
                        messages.Count == 2 && messages[0].SequenceNumber == 1 && messages[1].SequenceNumber == 2),
                    It.Is<ArrayOf<uint>>(removed => removed.Count == 0), 2, null))
                .Callback(() => Assert.That(queue.FindForRepublish(1), Is.Null));
            store.Setup(s => s.CommitRetransmissionState(
                    41, 3, It.Is<ArrayOf<NotificationMessage>>(messages => messages.Count == 0),
                    It.Is<ArrayOf<uint>>(removed => removed.Count == 0), 0, null))
                .Callback(() => Assert.That(queue.FindForRepublish(2), Is.Null));
            queue.Enqueue([first, second], [], out _, out _, out NotificationMessageLease firstLease);
            firstLease.Release();
            Assert.That(queue.FindForRepublish(1), Is.Not.Null);
            queue.TryDequeueQueued([], false, out _, out NotificationMessageLease? secondLease);
            secondLease!.Release();
            Assert.That(queue.FindForRepublish(2), Is.Not.Null);
            store.VerifyAll();
            queue.Clear();
        }

        /// <summary>
        /// Verifies that restoration preserves sequence state and dequeues an independent copy of the queued message.
        /// </summary>
        [Test]
        public void CreateRestoredPreservesQueueStateAndDequeuesExistingMessages()
        {
            List<NotificationMessage> messages =
            [
                CreateMessage(10),
                CreateMessage(11)
            ];
            var queue = SentMessageQueue.CreateRestored(
                () => 7,
                maxMessageCount: 5,
                retransmissionStore: null,
                Mock.Of<ILogger>(),
                messages,
                nextSequenceNumber: 42,
                lastSentMessage: 1);
            var availableSequenceNumbers = new List<uint>();

            NotificationMessage? result = queue.TryDequeueQueued(
                availableSequenceNumbers,
                hasItemsToPublish: false,
                out bool moreNotifications);

            Assert.Multiple(() =>
            {
                Assert.That(queue.NextSequenceNumber, Is.EqualTo(42u));
                Assert.That(queue.LastSentMessage, Is.EqualTo(2));
                Assert.That(result, Is.Not.SameAs(messages[1]));
                Assert.That(result!.IsEqual(messages[1]), Is.True);
                Assert.That(availableSequenceNumbers, Has.Count.EqualTo(2));
                Assert.That(moreNotifications, Is.False);
            });
        }

        [Test]
        public void EnqueueUsesDeltaStoreWhenAvailableAndReportsRemovedSequenceNumbers()
        {
            var deltaStore = new Mock<ISubscriptionRetransmissionDeltaStore>();
            var queue = SentMessageQueue.CreateRestored(
                () => 9,
                maxMessageCount: 2,
                deltaStore.Object,
                Mock.Of<ILogger>(),
                [CreateMessage(1), CreateMessage(2)],
                nextSequenceNumber: 3,
                lastSentMessage: 2);
            var availableSequenceNumbers = new List<uint>();

            NotificationMessage published = queue.Enqueue(
                [CreateMessage(3)],
                availableSequenceNumbers,
                out bool moreNotifications,
                out uint newlyUnacknowledgedCount);

            Assert.Multiple(() =>
            {
                Assert.That(published.SequenceNumber, Is.EqualTo(3u));
                Assert.That(queue.SentCount, Is.EqualTo(2));
                Assert.That(newlyUnacknowledgedCount, Is.EqualTo(1u));
                Assert.That(moreNotifications, Is.False);
                Assert.That(availableSequenceNumbers, Has.Count.EqualTo(2));
            });
            deltaStore.Verify(s => s.StoreRetransmissionStateDelta(
                9,
                3,
                It.Is<ArrayOf<NotificationMessage>>(m => m.Count == 1 && m[0].SequenceNumber == 3),
                It.Is<ArrayOf<uint>>(r => r.Count == 1 && r[0] == 1)),
                Times.Once);
        }

        [Test]
        public void EnqueueTrimsOversizedBatchBeforeStoringSnapshot()
        {
            var store = new Mock<ISubscriptionRetransmissionStore>();
            var logger = new Mock<ILogger>();
            var queue = new SentMessageQueue(
                () => 11,
                maxMessageCount: 2,
                store.Object,
                logger.Object);
            var availableSequenceNumbers = new List<uint>();

            NotificationMessage published = queue.Enqueue(
                [CreateMessage(1), CreateMessage(2), CreateMessage(3)],
                availableSequenceNumbers,
                out bool moreNotifications,
                out uint newlyUnacknowledgedCount);

            Assert.Multiple(() =>
            {
                Assert.That(published.SequenceNumber, Is.EqualTo(2u));
                Assert.That(queue.SentCount, Is.EqualTo(2));
                // the trimmed unsent message counts as discarded before acknowledgement.
                Assert.That(newlyUnacknowledgedCount, Is.EqualTo(1u));
                Assert.That(moreNotifications, Is.True);
                Assert.That(availableSequenceNumbers, Has.Count.EqualTo(1));
            });
            store.Verify(s => s.StoreRetransmissionState(
                11,
                1,
                It.Is<ArrayOf<NotificationMessage>>(m => m.Count == 2 && m[0].SequenceNumber == 2)),
                Times.Once);
        }

        [Test]
        public async Task LoadRetransmissionStateAsyncRestoresStateFromStoreAsync()
        {
            var state = new SubscriptionRetransmissionState
            {
                NextSequenceNumber = 100,
                SentMessages = [CreateMessage(20), CreateMessage(21)]
            };
            var store = new Mock<ISubscriptionRetransmissionStore>();
            store.Setup(s => s.LoadRetransmissionStateAsync(12, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<SubscriptionRetransmissionState?>(state));
            var queue = new SentMessageQueue(
                () => 12,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>());

            await queue.LoadRetransmissionStateAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(queue.NextSequenceNumber, Is.EqualTo(100u));
                Assert.That(queue.LastSentMessage, Is.EqualTo(2));
                Assert.That(queue.AvailableSequenceNumbersForRetransmission(), Has.Count.EqualTo(2));
            });
        }

        [Test]
        public void EnqueueWithZeroCapacityStillReturnsNotification()
        {
            var queue = new SentMessageQueue(
                () => 14,
                maxMessageCount: 0,
                retransmissionStore: null,
                Mock.Of<ILogger>());
            var availableSequenceNumbers = new List<uint>();

            NotificationMessage published = queue.Enqueue(
                [CreateMessage(1)],
                availableSequenceNumbers,
                out bool moreNotifications,
                out uint newlyUnacknowledgedCount);

            Assert.Multiple(() =>
            {
                Assert.That(published.SequenceNumber, Is.EqualTo(1u));
                Assert.That(queue.SentCount, Is.EqualTo(1));
                Assert.That(moreNotifications, Is.False);
                Assert.That(newlyUnacknowledgedCount, Is.Zero);
                Assert.That(availableSequenceNumbers, Has.Count.EqualTo(1));
            });
        }

        [Test]
        public void TryAcknowledgeRemovesMessageAndMirrorsAcknowledgement()
        {
            var store = new Mock<ISubscriptionRetransmissionStore>();
            var queue = SentMessageQueue.CreateRestored(
                () => 13,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>(),
                [CreateMessage(31), CreateMessage(32)],
                nextSequenceNumber: 33,
                lastSentMessage: 2);

            bool removed = queue.TryAcknowledge(31);
            bool missing = queue.TryAcknowledge(99);

            Assert.Multiple(() =>
            {
                Assert.That(removed, Is.True);
                Assert.That(missing, Is.False);
                Assert.That(queue.SentCount, Is.EqualTo(1));
            });
            store.Verify(s => s.AcknowledgeNotification(13, 31), Times.Once);
        }

        [Test]
        public void CreateRestoredWithNullEntryKeepsUnsentMessageQueued()
        {
            var queue = SentMessageQueue.CreateRestored(
                () => 15,
                maxMessageCount: 5,
                null,
                Mock.Of<ILogger>(),
                [CreateMessage(7), null!, CreateMessage(8)],
                nextSequenceNumber: 9,
                lastSentMessage: 2);

            // 7 and the null entry were in front of the cursor; 8 was not sent yet.
            NotificationMessage? next = queue.TryDequeueQueued([], hasItemsToPublish: false, out _);

            Assert.Multiple(() =>
            {
                Assert.That(next!.SequenceNumber, Is.EqualTo(8u));
                Assert.That(queue.FindForRepublish(7), Is.Not.Null);
            });
        }

        [TestCase(13u, 11u, new uint[] { 10, 12 }, 12u)]
        [TestCase(3u, uint.MaxValue, new uint[] { uint.MaxValue - 1, 1, 2 }, 1u)]
        public async Task LoadRetransmissionStateAsyncFindsBoundaryWhenFirstUnsentMessageIsMissingAsync(
            uint nextSequenceNumber,
            uint firstUnsentSequenceNumber,
            uint[] retained,
            uint expectedFirstUnsent)
        {
            var state = new SubscriptionRetransmissionState
            {
                NextSequenceNumber = nextSequenceNumber,
                SentMessages = [.. retained.Select(CreateMessage)],
                FirstUnsentSequenceNumber = firstUnsentSequenceNumber
            };
            var store = new Mock<ISubscriptionRetransmissionSendStateStore>();
            store.Setup(s => s.LoadRetransmissionStateAsync(21, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<SubscriptionRetransmissionState?>(state));
            var queue = new SentMessageQueue(
                () => 21,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>());

            await queue.LoadRetransmissionStateAsync(CancellationToken.None).ConfigureAwait(false);

            NotificationMessage? first = queue.TryDequeueQueued([], hasItemsToPublish: false, out _);
            Assert.That(first!.SequenceNumber, Is.EqualTo(expectedFirstUnsent));
        }

        [Test]
        public void TryAcknowledgeRejectsMessageNotSentYet()
        {
            var store = new Mock<ISubscriptionRetransmissionStore>();
            var queue = SentMessageQueue.CreateRestored(
                () => 14,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>(),
                [CreateMessage(31), CreateMessage(32)],
                nextSequenceNumber: 33,
                lastSentMessage: 1);

            // 32 is still queued for Publish: the client cannot know it, so acknowledging it
            // fails (Bad_SequenceNumberUnknown) and it is still delivered.
            bool acknowledged = queue.TryAcknowledge(32);
            NotificationMessage? next = queue.TryDequeueQueued([], hasItemsToPublish: false, out _);

            Assert.Multiple(() =>
            {
                Assert.That(acknowledged, Is.False);
                Assert.That(next!.SequenceNumber, Is.EqualTo(32u));
            });
            store.Verify(s => s.AcknowledgeNotification(14, 32), Times.Never);
        }

        [Test]
        public void CreateRestoredWithMissingStateStartsEmptyAtSequenceNumberOne()
        {
            var queue = SentMessageQueue.CreateRestored(
                () => 15,
                maxMessageCount: 5,
                retransmissionStore: null,
                Mock.Of<ILogger>(),
                sentMessages: null,
                nextSequenceNumber: 0,
                lastSentMessage: -3);

            Assert.Multiple(() =>
            {
                Assert.That(queue.SentCount, Is.Zero);
                Assert.That(queue.LastSentMessage, Is.Zero);
                // OPC 10000-4, 5.14.1.1: sequence number 0 is never used.
                Assert.That(queue.NextSequenceNumber, Is.EqualTo(1u));
                Assert.That(queue.AssignSequenceNumber(), Is.EqualTo(1u));
            });
        }

        [Test]
        public void CreateRestoredClampsSentIndexAndContinuesAfterNewestMessage()
        {
            var tooLarge = SentMessageQueue.CreateRestored(
                () => 16,
                maxMessageCount: 5,
                retransmissionStore: null,
                Mock.Of<ILogger>(),
                [CreateMessage(5), CreateMessage(6)],
                nextSequenceNumber: 0,
                lastSentMessage: 10);
            var negative = SentMessageQueue.CreateRestored(
                () => 17,
                maxMessageCount: 5,
                retransmissionStore: null,
                Mock.Of<ILogger>(),
                [CreateMessage(5), CreateMessage(6)],
                nextSequenceNumber: 7,
                lastSentMessage: -1);

            NotificationMessage? queued = negative.TryDequeueQueued(
                [],
                hasItemsToPublish: false,
                out bool moreNotifications);

            Assert.Multiple(() =>
            {
                Assert.That(tooLarge.LastSentMessage, Is.EqualTo(2));
                Assert.That(tooLarge.NextSequenceNumber, Is.EqualTo(7u));
                Assert.That(queued!.SequenceNumber, Is.EqualTo(5u));
                Assert.That(moreNotifications, Is.True);
            });
        }

        [Test]
        public async Task LoadRetransmissionStateAsyncMapsSequenceNumberZeroAsync()
        {
            var state = new SubscriptionRetransmissionState
            {
                NextSequenceNumber = 0,
                SentMessages = [CreateMessage(20), CreateMessage(21)]
            };
            var store = new Mock<ISubscriptionRetransmissionStore>();
            store.Setup(s => s.LoadRetransmissionStateAsync(18, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<SubscriptionRetransmissionState?>(state));
            var queue = new SentMessageQueue(
                () => 18,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>());

            await queue.LoadRetransmissionStateAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(queue.NextSequenceNumber, Is.EqualTo(22u));
        }

        [Test]
        public void SendStateStoreMirrorsFirstUnsentSequenceNumber()
        {
            var store = new Mock<ISubscriptionRetransmissionSendStateStore>();
            var queue = new SentMessageQueue(
                () => 19,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>());

            queue.Enqueue(
                [CreateMessage(10), CreateMessage(11), CreateMessage(12)],
                [],
                out bool moreNotifications,
                out _);
            Assert.That(moreNotifications, Is.True);
            store.Verify(s => s.StoreFirstUnsentSequenceNumber(19, It.IsAny<uint>(), 11), Times.Once);

            queue.TryDequeueQueued([], hasItemsToPublish: false, out _);
            store.Verify(s => s.StoreFirstUnsentSequenceNumber(19, It.IsAny<uint>(), 12), Times.Once);

            queue.TryDequeueQueued([], hasItemsToPublish: false, out _);
            store.Verify(s => s.StoreFirstUnsentSequenceNumber(19, It.IsAny<uint>(), 0), Times.Once);

            // Nothing changes: no further mirror writes.
            queue.TryAcknowledge(10);
            queue.Enqueue([CreateMessage(13)], [], out _, out _);
            store.Verify(
                s => s.StoreFirstUnsentSequenceNumber(It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<uint>()),
                Times.Exactly(3));
        }

        [Test]
        public async Task LoadRetransmissionStateAsyncKeepsUnsentMessagesQueuedForPublishAsync()
        {
            var state = new SubscriptionRetransmissionState
            {
                NextSequenceNumber = 13,
                SentMessages = [CreateMessage(10), CreateMessage(11), CreateMessage(12)],
                FirstUnsentSequenceNumber = 11
            };
            var store = new Mock<ISubscriptionRetransmissionSendStateStore>();
            store.Setup(s => s.LoadRetransmissionStateAsync(20, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<SubscriptionRetransmissionState?>(state));
            var queue = new SentMessageQueue(
                () => 20,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>());

            await queue.LoadRetransmissionStateAsync(CancellationToken.None).ConfigureAwait(false);

            // OPC 10000-4, 5.14.1.1: the backlog is delivered by Publish, not only by Republish.
            NotificationMessage? first = queue.TryDequeueQueued([], hasItemsToPublish: false, out bool more);
            NotificationMessage? second = queue.TryDequeueQueued([], hasItemsToPublish: false, out _);
            NotificationMessage? none = queue.TryDequeueQueued([], hasItemsToPublish: false, out _);

            Assert.Multiple(() =>
            {
                Assert.That(first!.SequenceNumber, Is.EqualTo(11u));
                Assert.That(more, Is.True);
                Assert.That(second!.SequenceNumber, Is.EqualTo(12u));
                Assert.That(none, Is.Null);
            });
        }

        [Test]
        public async Task SendStateAfterRestoreCarriesNextSequenceNumberAsync()
        {
            var state = new SubscriptionRetransmissionState
            {
                NextSequenceNumber = 13,
                SentMessages = [CreateMessage(10), CreateMessage(11), CreateMessage(12)],
                FirstUnsentSequenceNumber = 11
            };
            var store = new Mock<ISubscriptionRetransmissionSendStateStore>();
            store.Setup(s => s.LoadRetransmissionStateAsync(21, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<SubscriptionRetransmissionState?>(state));
            var queue = new SentMessageQueue(
                () => 21,
                maxMessageCount: 5,
                store.Object,
                Mock.Of<ILogger>());

            await queue.LoadRetransmissionStateAsync(CancellationToken.None).ConfigureAwait(false);

            // The first send-state write after a restore is not preceded by a retransmission
            // state write, so it must carry the restored next sequence number itself.
            queue.TryDequeueQueued([], hasItemsToPublish: false, out _);
            store.Verify(s => s.StoreFirstUnsentSequenceNumber(21, 13, 12), Times.Once);
        }

        /// <summary>
        /// A missing key must not shift eligibility, and a projected replacement must reach
        /// a remove-then-add mirror before its sequence number becomes available to Republish.
        /// </summary>
        [Test]
        public async Task RestoredProjectionReplacesPayloadBeforeSendStateAsync()
        {
            var changes = new DataChangeNotification
            {
                MonitoredItems =
                [
                    new MonitoredItemNotification { Value = new DataValue(42) },
                    new MonitoredItemNotification
                    {
                        Value = new DataValue(Variant.From(ByteString.From(new byte[4096])))
                    }
                ]
            };
            NotificationMessage queued = CreateMessage(12);
            queued.NotificationData = [new ExtensionObject(changes)];
            NotificationMessage next = CreateMessage(13);
            next.NotificationData = [new ExtensionObject(changes)];
            var state = new SubscriptionRetransmissionState
            {
                NextSequenceNumber = 14,
                SentMessages = [CreateMessage(10), queued, next],
                FirstUnsentSequenceNumber = 11,
                OptionalNotificationIndices = new Dictionary<uint, ArrayOf<int>> { [11] = [0], [12] = [1], [13] = [0] }
            };
            var store = new Mock<ISubscriptionRetransmissionDeltaStore>();
            Mock<ISubscriptionRetransmissionOmissionStore> sendState =
                store.As<ISubscriptionRetransmissionOmissionStore>();
            store.Setup(s => s.LoadRetransmissionStateAsync(22, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<SubscriptionRetransmissionState?>(state));
            var mirror = new Dictionary<uint, NotificationMessage> { [12] = queued };
            store.Setup(s => s.StoreRetransmissionStateDelta(
                    22, 14, It.IsAny<ArrayOf<NotificationMessage>>(), It.IsAny<ArrayOf<uint>>()))
                .Callback<uint, uint, ArrayOf<NotificationMessage>, ArrayOf<uint>>((_, _, added, removed) =>
                {
                    foreach (uint sequence in removed)
                    {
                        mirror.Remove(sequence);
                    }
                    foreach (NotificationMessage message in added)
                    {
                        mirror.Add(message.SequenceNumber, message);
                    }
                });
            NotificationMessage? visibleAtSend = null;
            IReadOnlyDictionary<uint, ArrayOf<int>>? remaining = null;
            sendState.Setup(s => s.StoreSendState(22, 14, 13, It.IsAny<IReadOnlyDictionary<uint, ArrayOf<int>>?>()))
                .Callback<uint, uint, uint, IReadOnlyDictionary<uint, ArrayOf<int>>?>((_, _, _, indices) =>
                {
                    visibleAtSend = mirror[12];
                    remaining = indices;
                });
            var queue = new SentMessageQueue(() => 22, 5, store.Object, Mock.Of<ILogger>());
            await queue.LoadRetransmissionStateAsync(CancellationToken.None).ConfigureAwait(false);
            var server = new Mock<IServerContext>();
            server.SetupGet(s => s.MessageContext)
                .Returns(ServiceMessageContext.Create(NUnitTelemetryContext.Create()));
            using var context = new OperationContext(Mock.Of<ISession>(), DiagnosticsMasks.None);
            context.Execution.StartResponseBudget(256);
            NotificationMessage? selected = queue.TryDequeueQueued(
                [], false, out _, out NotificationMessageLease? lease, new NotificationBudget(context, server.Object));
            try
            {
                Assert.That(selected, Is.Not.Null);
                Assert.That(selected.NotificationData[0].TryGetValue(out DataChangeNotification? projected), Is.True);
                Assert.That(projected!.MonitoredItems[0].Value, Is.EqualTo(new DataValue(42)));
                Assert.That(projected.MonitoredItems[1].Value.StatusCode,
                    Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(changes.MonitoredItems[1].Value.WrappedValue.IsNull, Is.False);
                Assert.That(visibleAtSend, Is.Not.Null);
                Assert.That(visibleAtSend.IsEqual(selected), Is.True);
                Assert.That(queue.FindForRepublish(12)!.IsEqual(selected), Is.True);
                Assert.That(remaining, Is.Not.Null);
                Assert.That(remaining, Has.Count.EqualTo(1));
                Assert.That(remaining[13], Has.Count.EqualTo(1));
                Assert.That(remaining[13][0], Is.Zero);
            }
            finally
            {
                lease?.Release();
                queue.Clear();
            }
        }

        private static NotificationMessage CreateMessage(uint sequenceNumber)
        {
            return new NotificationMessage
            {
                SequenceNumber = sequenceNumber,
                NotificationData = []
            };
        }
    }
}
