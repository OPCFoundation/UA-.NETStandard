// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.ComplexTypes;
using Opc.Ua.Client.Subscriptions;
using Opc.Ua.Client.Subscriptions.MonitoredItems;
using Opc.Ua.Client.Tests.Stack.Client.Fakes;
using Opc.Ua.Tests;
using static Opc.Ua.Client.Tests.Stack.Client.Fakes.ManagedSessionReconnectHarness;
using static Opc.Ua.Client.Tests.Stack.Client.Fakes.ObservingSubscriptionEngineFactory;

namespace Opc.Ua.Client.Tests.ManagedSession
{
    /// <summary>
    /// Exercises bounded managed-session channel recovery with the real session and V2 publish pipeline,
    /// using gated transport scripts and fake time to observe cancellation and generation boundaries.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [NonParallelizable]
    public sealed class ManagedSessionReconnectTests
    {
        /// <summary>
        /// Recovery delivers an unchanged snapshot even if the client cannot decode the resend response.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task RecoveryDeliversUnchangedReadSnapshotForSurvivingSubscriptionAsync(
            bool transfer, bool failDelivery)
        {
            DateTimeUtc sourceTimestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var unchanged = new DataValue(new Variant(42), StatusCodes.Good, sourceTimestamp);
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = transfer ? StatusCodes.BadSessionIdInvalid : StatusCodes.Good,
                TransferStatus = StatusCodes.Good,
                ResendStatus = StatusCodes.BadMethodInvalid,
                FailResendDelivery = failDelivery,
                SnapshotRead = (_, _) => new ValueTask<ArrayOf<DataValue>>([unchanged])
            };
            await harness.ConnectAsync(transfer).ConfigureAwait(false);
            harness.ReplacementSession.Release();
            ISubscription subscription = harness.AddSubscription(refreshValues: true);
            CreateMonitoredItemsRequest items = await WaitForPhaseAsync(
                harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item").ConfigureAwait(false);
            WirePublish publish = await WaitForPhaseAsync(harness.NextWirePublishAsync().AsTask(), "initial publish")
                .ConfigureAwait(false);
            harness.FirstNotification.Release();
            uint handle = items.ItemsToCreate[0].RequestedParameters.ClientHandle;
            publish.ReplyWithValue(handle, 42, sourceTimestamp: sourceTimestamp);
            ReceivedData initial = await WaitForPhaseAsync(harness.NextNotificationAsync().AsTask(), "initial value")
                .ConfigureAwait(false);
            Assert.That(initial.Change.Value, Is.EqualTo(unchanged));
            Assert.That(initial.Change.MonitoredItem, Is.Not.Null);

            await RecoverForValueRefreshAsync(harness).ConfigureAwait(false);
            ReceivedSnapshot snapshot = await WaitForPhaseAsync(
                harness.NextSnapshotAsync().AsTask(), "fallback snapshot").ConfigureAwait(false);

            Assert.That(snapshot.Subscription, Is.SameAs(subscription));
            Assert.That(snapshot.Item, Is.SameAs(initial.Change.MonitoredItem));
            Assert.That(snapshot.Value, Is.EqualTo(unchanged));
            CallRequest resend = await WaitForPhaseAsync(harness.NextResendAsync().AsTask(), "resend call")
                .ConfigureAwait(false);
            NodeId token = new(transfer ? "token-2" : "token-1", 1);
            Assert.That(resend.RequestHeader.AuthenticationToken, Is.EqualTo(token));
            Assert.That(resend.MethodsToCall[0].InputArguments[0], Is.EqualTo(new Variant(SubscriptionId)));
            ReadRequest read = harness.Requests.ToList().OfType<ReadRequest>()
                .Single(x => x.NodesToRead[0].NodeId == new NodeId("Value", 1));
            Assert.That(read.RequestHeader.AuthenticationToken, Is.EqualTo(token));
            Assert.That(read.MaxAge, Is.Zero);
            Assert.That(read.TimestampsToReturn, Is.EqualTo(TimestampsToReturn.Both));
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RecoveryDoesNotReadWhenDisabledOrResendSucceedsAsync(bool optedIn)
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = StatusCodes.Good
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            ISubscription subscription = harness.AddSubscription(refreshValues: optedIn);
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            await WaitForPhaseAsync(harness.NextWirePublishAsync().AsTask(), "initial publish").ConfigureAwait(false);
            await RecoverForValueRefreshAsync(harness).ConfigureAwait(false);
            if (optedIn)
            {
                await WaitForPhaseAsync(harness.NextResendAsync().AsTask(), "successful resend").ConfigureAwait(false);
            }
            await subscription.DisposeAsync().ConfigureAwait(false);

            Assert.That(harness.Requests.ToList().OfType<CallRequest>().Count(
                x => x.MethodsToCall[0].MethodId == MethodIds.Server_ResendData), Is.EqualTo(optedIn ? 1 : 0));
            Assert.That(harness.Requests.ToList().OfType<ReadRequest>().Any(
                x => x.NodesToRead[0].NodeId == new NodeId("Value", 1)), Is.False);
        }

        [Test]
        public async Task RecoveryReadsOnlyThePartitionWhoseResendFailedAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = StatusCodes.Good,
                ResendResult = id => id == SubscriptionId ? StatusCodes.Good : StatusCodes.BadMethodInvalid,
                SnapshotRead = (_, _) => new ValueTask<ArrayOf<DataValue>>([new DataValue(new Variant(42))])
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            ISubscription subscription = harness.AddSubscription(refreshValues: true, maxItemsPerPartition: 1);
            var secondNode = new NodeId("Value2", 1);
            Assert.That(subscription.TryAddMonitoredItem("Second", secondNode, o => o, out IMonitoredItem? second),
                Is.True);
            for (int i = 0; i < 2; i++)
            {
                await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "partition monitored item")
                    .ConfigureAwait(false);
            }
            await WaitForPhaseAsync(harness.NextWirePublishAsync().AsTask(), "initial publish").ConfigureAwait(false);

            await RecoverForValueRefreshAsync(harness).ConfigureAwait(false);
            ReceivedSnapshot snapshot = await WaitForPhaseAsync(
                harness.NextSnapshotAsync().AsTask(), "snapshot from the failed partition").ConfigureAwait(false);
            for (int i = 0; i < 2; i++)
            {
                await WaitForPhaseAsync(harness.NextResendAsync().AsTask(), "partition resend").ConfigureAwait(false);
            }
            Assert.That(snapshot.Subscription, Is.SameAs(subscription));
            Assert.That(snapshot.Item, Is.SameAs(second));
            Assert.That(harness.Requests.ToList().OfType<ReadRequest>()
                .Where(x => x.NodesToRead[0].NodeId.NamespaceIndex == 1)
                .Select(x => x.NodesToRead[0].NodeId), Is.EqualTo(new[] { secondNode }));
        }

        [Test]
        public async Task PublishOvertakesBatchedSnapshotWithoutSyntheticAcknowledgementsAsync()
        {
            var initialSubscription = new AsyncOperationGate();
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = StatusCodes.Good,
                ResendStatus = StatusCodes.BadMethodInvalid,
                InitialSubscriptionResponse = initialSubscription
            };
            var firstRead = new TaskCompletionSource<ReadRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var badNode = new NodeId("Bad", 1);
            harness.SnapshotRead = async (read, ct) =>
            {
                if (read.NodesToRead[0].NodeId == badNode)
                {
                    return [DataValue.FromStatusCode(StatusCodes.BadNotReadable)];
                }
                if (firstRead.TrySetResult(read))
                {
                    await releaseRead.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return [new DataValue(new Variant(400))];
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            harness.Session.InnerSession.OperationLimits.MaxNodesPerRead = 1;
            ISubscription subscription = harness.AddSubscription(refreshValues: true);
            var secondNode = new NodeId("Value2", 1);
            var encoding = new QualifiedName("Default Binary");
            Assert.That(subscription.TryAddMonitoredItem("Second", secondNode,
                o => o with { IndexRange = "1:2", Encoding = encoding }, out IMonitoredItem? second), Is.True);
            Assert.That(subscription.TryAddMonitoredItem("Bad", badNode, o => o, out IMonitoredItem? bad), Is.True);
            Assert.That(subscription.TryAddMonitoredItem(
                "Third", new NodeId("Third", 1), o => o, out _), Is.True);
            initialSubscription.Release();
            CreateMonitoredItemsRequest request = await WaitForPhaseAsync(
                harness.NextMonitoredItemsAsync().AsTask(), "initial monitored-item batch").ConfigureAwait(false);
            List<MonitoredItemCreateRequest> items = request.ItemsToCreate.ToList();
            Assert.That(items, Has.Count.EqualTo(4));
            WirePublish publish = await WaitForPhaseAsync(harness.NextWirePublishAsync().AsTask(), "initial publish")
                .ConfigureAwait(false);
            harness.FirstNotification.Release();
            await RecoverForValueRefreshAsync(harness).ConfigureAwait(false);
            ReadRequest pending = await WaitForPhaseAsync(firstRead.Task, "first pending snapshot batch")
                .ConfigureAwait(false);
            MonitoredItemCreateRequest raced = items.Single(
                x => x.ItemToMonitor.NodeId == pending.NodesToRead[0].NodeId);
            publish.ReplyWithValue(raced.RequestedParameters.ClientHandle, 500);
            ReceivedData notification = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "publish during snapshot read").ConfigureAwait(false);
            Assert.That(notification.Change.Value.WrappedValue, Is.EqualTo(new Variant(500)));
            uint removed = items.First(x => x.ItemToMonitor.NodeId != raced.ItemToMonitor.NodeId &&
                x.ItemToMonitor.NodeId != badNode &&
                x.ItemToMonitor.NodeId != secondNode)
                .RequestedParameters.ClientHandle;
            Assert.That(subscription.MonitoredItems.TryRemove(removed), Is.True);
            releaseRead.TrySetResult(true);

            ReceivedSnapshot snapshot = await WaitForPhaseAsync(
                harness.NextSnapshotAsync().AsTask(), "snapshot of the unraced item").ConfigureAwait(false);
            Assert.That(snapshot.Item, Is.Not.SameAs(notification.Change.MonitoredItem));
            Assert.That(snapshot.Item, Is.Not.SameAs(bad));
            Assert.That(snapshot.Item.ClientHandle, Is.Not.EqualTo(removed));
            Assert.That(snapshot.Value.WrappedValue, Is.EqualTo(new Variant(400)));
            ReadRequest secondRead = harness.Requests.ToList().OfType<ReadRequest>()
                .Single(x => x.NodesToRead[0].NodeId == secondNode);
            Assert.That(secondRead.NodesToRead[0].IndexRange, Is.EqualTo("1:2"));
            Assert.That(secondRead.NodesToRead[0].DataEncoding, Is.EqualTo(encoding));
            Assert.That(second!.Created, Is.True);
            WirePublish acknowledgement = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "publish acknowledgement").ConfigureAwait(false);
            AssertAcknowledgement(acknowledgement.Request.SubscriptionAcknowledgements);
        }

        /// <summary>
        /// An item added while an earlier item waits out its per-item retry backoff is created at once: the
        /// new change cuts the backoff short (which, on the fake clock, would otherwise never elapse).
        /// </summary>
        [Test]
        public async Task ItemAddedDuringPendingItemBackoffIsCreatedAtOnceAsync()
        {
            var flakyNode = new NodeId("Flaky", 1);
            var lateNode = new NodeId("Late", 1);
            bool lateAdded = false;
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                MonitoredItemCreateStatus = item => item.ItemToMonitor.NodeId == flakyNode &&
                    !Volatile.Read(ref lateAdded) ? StatusCodes.BadResourceUnavailable : null
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            ISubscription subscription = harness.AddSubscription();
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            // The first retry backoff after a clean pass is the 250 ms base delay. Register before adding the item.
            Task backoffStarted = harness.Clock.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(250));
            Assert.That(subscription.TryAddMonitoredItem("Flaky", flakyNode, o => o, out IMonitoredItem? flaky),
                Is.True);
            CreateMonitoredItemsRequest rejected = await WaitForPhaseAsync(
                harness.NextMonitoredItemsAsync().AsTask(), "rejected monitored item").ConfigureAwait(false);
            Assert.That(rejected.ItemsToCreate[0].ItemToMonitor.NodeId, Is.EqualTo(flakyNode));
            // Wait until the rejecting pass has ended and its backoff started, so the late item cannot join that
            // pass and arrives during the backoff.
            await WaitForPhaseAsync(backoffStarted, "pending-item backoff started").ConfigureAwait(false);
            Assert.That(ServiceResult.IsBad(flaky!.Error), Is.True);

            Volatile.Write(ref lateAdded, true);
            Assert.That(subscription.TryAddMonitoredItem("Late", lateNode, o => o, out IMonitoredItem? late),
                Is.True);
            await WaitForPhaseAsync(WaitUntilAsync(() => late!.Created),
                "late monitored item created").ConfigureAwait(false);
            // The rejected item keeps its retry deadline: it is retried once the backoff ends. Keep advancing:
            // the state manager may register its backoff timer only after a single advance.
            await WaitForPhaseAsync(AdvanceUntilAsync(harness.Clock, () => flaky!.Created),
                "retried monitored item created").ConfigureAwait(false);
        }

        /// <summary>
        /// New items that cut the retry backoff short do not retry an item that already failed: it keeps its
        /// retry deadline, so a stream of additions cannot use up its retry budget before the server recovers.
        /// </summary>
        [Test]
        public async Task SuccessiveAdditionsDoNotSpendPendingItemRetriesAsync()
        {
            var flakyNode = new NodeId("Flaky", 1);
            int flakyAttempts = 0;
            bool recovered = false;
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                MonitoredItemCreateStatus = item =>
                {
                    if (item.ItemToMonitor.NodeId != flakyNode)
                    {
                        return null;
                    }
                    Interlocked.Increment(ref flakyAttempts);
                    return Volatile.Read(ref recovered) ? null : StatusCodes.BadResourceUnavailable;
                }
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            ISubscription subscription = harness.AddSubscription();
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            Task backoffStarted = harness.Clock.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(250));
            Assert.That(subscription.TryAddMonitoredItem("Flaky", flakyNode, o => o, out IMonitoredItem? flaky),
                Is.True);
            await WaitForPhaseAsync(backoffStarted, "pending-item backoff started").ConfigureAwait(false);

            // More additions than the item's retry budget (six attempts).
            for (int i = 0; i < 8; i++)
            {
                Assert.That(subscription.TryAddMonitoredItem("Late" + i, new NodeId("Late" + i, 1), o => o,
                    out IMonitoredItem? late), Is.True);
                await WaitForPhaseAsync(WaitUntilAsync(() => late!.Created), "late monitored item " + i + " created")
                    .ConfigureAwait(false);
            }
            Assert.That(Volatile.Read(ref flakyAttempts), Is.EqualTo(1),
                "Additions during the backoff must not retry the rejected item.");
            Assert.That(flaky!.Created, Is.False);

            // The server recovers and the backoff ends: the retry still has budget left and succeeds.
            Volatile.Write(ref recovered, true);
            await WaitForPhaseAsync(AdvanceUntilAsync(harness.Clock, () => flaky.Created),
                "retried monitored item created").ConfigureAwait(false);
            Assert.That(Volatile.Read(ref flakyAttempts), Is.EqualTo(2));
        }

        /// <summary>
        /// Removing an item while another item waits out its retry backoff deletes it on the server at once:
        /// only deletes that already failed keep the retry deadline.
        /// </summary>
        [Test]
        public async Task ItemRemovedDuringPendingItemBackoffIsDeletedAtOnceAsync()
        {
            var flakyNode = new NodeId("Flaky", 1);
            int flakyAttempts = 0;
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                MonitoredItemCreateStatus = item =>
                {
                    if (item.ItemToMonitor.NodeId != flakyNode)
                    {
                        return null;
                    }
                    Interlocked.Increment(ref flakyAttempts);
                    return StatusCodes.BadResourceUnavailable;
                }
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            ISubscription subscription = harness.AddSubscription();
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            Assert.That(subscription.TryAddMonitoredItem("Keep", new NodeId("Keep", 1), o => o,
                out IMonitoredItem? keep), Is.True);
            await WaitForPhaseAsync(WaitUntilAsync(() => keep!.Created), "monitored item created")
                .ConfigureAwait(false);
            Task backoffStarted = harness.Clock.WaitForTimerCreatedAsync(TimeSpan.FromMilliseconds(250));
            Assert.That(subscription.TryAddMonitoredItem("Flaky", flakyNode, o => o, out _), Is.True);
            await WaitForPhaseAsync(backoffStarted, "pending-item backoff started").ConfigureAwait(false);

            uint keepServerId = keep!.ServerId;
            Assert.That(subscription.MonitoredItems.TryRemove(keep.ClientHandle), Is.True);
            await WaitForPhaseAsync(WaitUntilAsync(() => harness.Requests.ToList()
                    .OfType<DeleteMonitoredItemsRequest>()
                    .Any(r => r.MonitoredItemIds.ToList().Contains(keepServerId))),
                "removed monitored item deleted").ConfigureAwait(false);
            Assert.That(Volatile.Read(ref flakyAttempts), Is.EqualTo(1),
                "The removal must not retry the rejected item before its backoff ends.");
        }

        /// <summary>
        /// Advances the fake clock in backoff-sized steps until the condition holds, so the wait does not depend
        /// on whether the state manager registered its backoff timer before an advance.
        /// </summary>
        private static async Task AdvanceUntilAsync(ObservableFakeTimeProvider clock, Func<bool> condition)
        {
            for (int i = 0; i < 4000 && !condition(); i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(250));
                await Task.Delay(5).ConfigureAwait(false);
            }
            Assert.That(condition(), Is.True);
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            for (int i = 0; i < 4000 && !condition(); i++)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }
            Assert.That(condition(), Is.True);
        }

        [Test]
        public async Task NewRecoveryInvalidatesPendingSnapshotAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = StatusCodes.Good,
                ResendStatus = StatusCodes.BadMethodInvalid
            };
            var readStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.SnapshotRead = async (_, ct) =>
            {
                if (readStarted.TrySetResult(true))
                {
                    await releaseRead.Task.WaitAsync(ct).ConfigureAwait(false);
                    return [new DataValue(new Variant(1))];
                }
                return [new DataValue(new Variant(2))];
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            harness.AddSubscription(refreshValues: true);
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            await WaitForPhaseAsync(harness.NextWirePublishAsync().AsTask(), "initial publish").ConfigureAwait(false);

            await RecoverForValueRefreshAsync(harness).ConfigureAwait(false);
            await WaitForPhaseAsync(readStarted.Task, "first snapshot read").ConfigureAwait(false);
            await RecoverForValueRefreshAsync(harness).ConfigureAwait(false);
            releaseRead.TrySetResult(true);

            ReceivedSnapshot snapshot = await WaitForPhaseAsync(
                harness.NextSnapshotAsync().AsTask(), "snapshot from the newer recovery").ConfigureAwait(false);
            Assert.That(snapshot.Value.WrappedValue, Is.EqualTo(new Variant(2)));
        }

        private static async Task RecoverForValueRefreshAsync(ManagedSessionReconnectHarness harness)
        {
            Task recovery = harness.StartRecoveryAsync();
            await WaitForPhaseAsync(harness.TransportReconnect.Entered, "held transport reconnect")
                .ConfigureAwait(false);
            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(recovery, "successful connection recovery").ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that session recreation cancels and drains a publish parked at channel readiness,
        /// drops old-generation acknowledgements, and resumes the original subscription and publish worker.
        /// </summary>
        /// <param name="transferSubscriptionsOnRecreate">
        /// Whether to attempt a scripted failing subscription transfer before recreating the subscription.
        /// </param>
        [TestCase(false, TestName = "RecreateDrainsParkedPublishWithoutTransferAsync")]
        [TestCase(true, TestName = "RecreateDrainsParkedPublishWithTransferFallbackAsync")]
        public async Task RecreateDrainsParkedPublishAsync(bool transferSubscriptionsOnRecreate)
        {
            await using var harness = new ManagedSessionReconnectHarness();
            await harness.ConnectAsync(transferSubscriptionsOnRecreate).ConfigureAwait(false);
            IManagedTransportChannel originalLease = harness.Lease;
            NodeId originalSessionId = harness.Session.SessionId;
            DefaultSubscriptionEngine originalEngine = harness.EngineFactory.Engine;
            ISubscriptionManager originalManager = originalEngine.SubscriptionManager;
            Assert.That(harness.Session.TryGetSubscriptionManager(out ISubscriptionManager? manager), Is.True);
            Assert.That(manager, Is.SameAs(originalManager));

            ISubscription subscription = harness.AddSubscription();
            CreateMonitoredItemsRequest initialItems = await WaitForPhaseAsync(
                harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item creation").ConfigureAwait(false);
            Assert.That(initialItems.ItemsToCreate, Has.Count.EqualTo(1));
            uint clientHandle = initialItems.ItemsToCreate[0].RequestedParameters.ClientHandle;
            Assert.That(subscription.MonitoredItems.TryGetMonitoredItemByClientHandle(
                clientHandle, out IMonitoredItem? monitoredItem), Is.True);

            WirePublish initialPublish = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "initial wire publish").ConfigureAwait(false);
            PublishAttempt firstAttempt = await WaitForPhaseAsync(
                harness.EngineFactory.NextAttemptAsync(harness.CancellationToken).AsTask(),
                "initial real publish attempt").ConfigureAwait(false);
            Assert.That(firstAttempt.RequestHandle, Is.EqualTo(initialPublish.Request.RequestHeader.RequestHandle));
            initialPublish.ReplyWithValue(clientHandle, 101);
            ReceivedData initial = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "initial notification").ConfigureAwait(false);
            AssertNotification(initial, subscription, monitoredItem!, 101);
            await WaitForPhaseAsync(harness.FirstNotification.Entered, "initial notification acknowledgement gate")
                .ConfigureAwait(false);

            Task backoffTimer = harness.Clock.WaitForTimerCreatedAsync(ReconnectDelay);
            Task recovery = harness.StartRecoveryAsync();
            await WaitForPhaseAsync(backoffTimer, "registered recovery backoff timer").ConfigureAwait(false);
            harness.Clock.Advance(ReconnectDelay);
            await WaitForPhaseAsync(harness.TransportReconnect.Entered, "held transport reconnect")
                .ConfigureAwait(false);
            Assert.That(originalLease.State, Is.EqualTo(ChannelState.TransportReconnecting));

            harness.FirstNotification.Release();
            PublishAttempt parked = await WaitForPhaseAsync(
                harness.EngineFactory.NextAttemptAsync(harness.CancellationToken).AsTask(),
                "publish parked in the real ready gate").ConfigureAwait(false);
            Assert.That(parked.Operation.IsCompleted, Is.False);
            Assert.That(parked.CancellationToken.IsCancellationRequested, Is.False);
            AssertAcknowledgement(parked.Acknowledgements);
            Assert.That(harness.Requests.ToList().OfType<PublishRequest>()
                .Select(request => request.RequestHeader.RequestHandle),
                Is.EqualTo([firstAttempt.RequestHandle]),
                "The second real publish must be waiting before the scripted transport.");

            harness.TransportReconnect.Release();
            await WaitForPhaseAsync(harness.RecoveryActivation.Entered, "held recovery activation")
                .ConfigureAwait(false);
            Assert.That(originalLease.State, Is.EqualTo(ChannelState.TransportConnectedSessionReactivating));
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(
                harness.ReplacementSession.Entered,
                "replacement CreateSession after parked publish cancellation and drain").ConfigureAwait(false);

            Assert.That(harness.ReplacementSession.IsReleased, Is.False);
            Assert.That(parked.CancellationToken.IsCancellationRequested, Is.True,
                "Recreate must cancel the parked publish before replacement CreateSession can finish.");
            Assert.That(parked.Operation.IsCanceled, Is.True,
                "Recreate must await the real publish unwind, not merely request cancellation.");
            Assert.That(recovery.IsCompleted, Is.False);
            Assert.That(originalLease.State, Is.EqualTo(ChannelState.TransportConnectedSessionReactivating));
            Assert.That(originalEngine.PublishWorkerCount, Is.EqualTo(1));

            Task resumedAckTimer = harness.Clock.WaitForTimerCreatedAsync(subscription.CurrentPublishingInterval);
            Task<WirePublish> resumedPublishTask = harness.NextWirePublishAsync().AsTask();
            harness.ReplacementSession.Release();
            await WaitForPhaseAsync(recovery, "completed session and subscription recreation").ConfigureAwait(false);
            Assert.That(harness.Lease, Is.SameAs(originalLease));
            Assert.That(originalLease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(harness.Session.SessionId.IsNull, Is.False);
            Assert.That(harness.Session.SessionId, Is.Not.EqualTo(originalSessionId));
            Assert.That(harness.Session.SessionId, Is.EqualTo(new NodeId("session-2", 1)));
            Assert.That(harness.EngineFactory.Engine, Is.SameAs(originalEngine));
            Assert.That(harness.EngineFactory.CreateCount, Is.EqualTo(1));
            Assert.That(harness.Session.TryGetSubscriptionManager(out ISubscriptionManager? resumedManager), Is.True);
            Assert.That(resumedManager, Is.SameAs(originalManager));
            Assert.That(resumedManager.Items.Single(), Is.SameAs(subscription));

            Assert.That(harness.Requests.ToList().OfType<CreateSessionRequest>().Count(), Is.EqualTo(2));
            Assert.That(harness.Requests.ToList().OfType<ActivateSessionRequest>().Count(), Is.EqualTo(3));
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(2));
            TransferSubscriptionsRequest[] transfers =
                [.. harness.Requests.ToList().OfType<TransferSubscriptionsRequest>()];
            Assert.That(transfers, Has.Length.EqualTo(transferSubscriptionsOnRecreate ? 1 : 0));
            if (transferSubscriptionsOnRecreate)
            {
                Assert.That(transfers[0].SubscriptionIds.ToArray(), Is.EqualTo([SubscriptionId]));
                Assert.That(transfers[0].SendInitialValues, Is.False);
            }

            CreateMonitoredItemsRequest recreatedItems = await WaitForPhaseAsync(
                harness.NextMonitoredItemsAsync().AsTask(), "recreated monitored item").ConfigureAwait(false);
            Assert.That(recreatedItems.SubscriptionId, Is.EqualTo(initialItems.SubscriptionId));
            Assert.That(recreatedItems.SubscriptionId, Is.EqualTo(SubscriptionId));
            Assert.That(recreatedItems.ItemsToCreate, Has.Count.EqualTo(1));
            Assert.That(recreatedItems.ItemsToCreate[0].RequestedParameters.ClientHandle, Is.EqualTo(clientHandle));

            Task resumedPhase = await WaitForPhaseAsync(
                Task.WhenAny(resumedAckTimer, resumedPublishTask), "resumed publish or acknowledgement timer")
                .ConfigureAwait(false);
            if (ReferenceEquals(resumedPhase, resumedAckTimer))
            {
                harness.Clock.Advance(subscription.CurrentPublishingInterval);
            }
            WirePublish resumedPublish = await WaitForPhaseAsync(
                resumedPublishTask, "resumed wire publish").ConfigureAwait(false);
            Assert.That(resumedPublish.Request.SubscriptionAcknowledgements.ToArray(), Is.Empty,
                "Rolled-back acknowledgements must be dropped before the server subscription id is reused.");
            Assert.That(resumedPublish.Request.RequestHeader.AuthenticationToken,
                Is.EqualTo(new NodeId("token-2", 1)));
            resumedPublish.ReplyWithValue(clientHandle, 202);
            ReceivedData resumed = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "notification after recreate").ConfigureAwait(false);
            AssertNotification(resumed, subscription, monitoredItem!, 202);

            WirePublish acknowledgement = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "acknowledgement of the new generation").ConfigureAwait(false);
            AssertAcknowledgement(acknowledgement.Request.SubscriptionAcknowledgements);
            Assert.That(originalEngine.PublishWorkerCount, Is.EqualTo(1));
            Assert.That(harness.Logs.Records.Count(record => record.EventId.Name == "PublishWorkerStarted"),
                Is.EqualTo(1), "Recovery must resume the original worker, not silently replace it.");
            Assert.That(harness.Logs.Records.Count(record => record.EventId.Name == "PublishWorkerStopped"), Is.Zero);
            Assert.That(harness.Channels.CreatedChannels, Has.Count.EqualTo(1));
            Assert.That(harness.Channels.CreatedChannels[0].ReconnectCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that the channel deadline cancels and unwinds the stalled inner phase before outer recovery,
        /// without waiting for another keepalive, and restores subscriptions with the original publish worker.
        /// </summary>
        /// <param name="stallActivation">
        /// Whether to stall activation and exercise endpoint failover after a replacement open fails,
        /// rather than stall transport reconnect.
        /// </param>
        [TestCase(false, TestName = "TransportDeadlineStartsOuterRecoveryAfterUnwindAsync")]
        [TestCase(true, TestName = "ActivationDeadlineStartsOuterRecoveryAfterUnwindAsync")]
        public async Task DeadlineStartsOuterRecoveryAfterUnwindAsync(bool stallActivation)
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                ChannelReconnectTimeout = s_recoveryTimeout,
                FailFirstReplacementOpen = stallActivation
            };
            ConfiguredEndpoint? alternate = stallActivation
                ? SessionChannelHarness.CreateEndpoint("opc.tcp://alternate:4841")
                : null;
            alternate?.Description.Server.ApplicationUri = "opc.tcp://localhost:4840";
            await harness.ConnectAsync(false, alternate).ConfigureAwait(false);
            LiveSubscription live = await PrepareSubscriptionAsync(harness).ConfigureAwait(false);
            IManagedTransportChannel originalLease = harness.Lease;
            int initialKeepAliveReads = harness.KeepAliveReadCount;
            (Task recovery, _) = await StartBoundedRecoveryAsync(harness, stallActivation).ConfigureAwait(false);
            AsyncOperationGate stalled = stallActivation ? harness.RecoveryActivation : harness.TransportReconnect;

            harness.Clock.Advance(s_recoveryTimeout - s_boundaryStep);
            Assert.That(stalled.Cancelled.IsCompleted, Is.False);
            Assert.That(recovery.IsCompleted, Is.False);
            AssertNoOuterRecovery(harness);
            Task publishBackoff = harness.Clock.WaitForTimerCreatedAsync(s_publishErrorBackoff);
            harness.Clock.Advance(s_boundaryStep);

            await AssertDeadlineExpiredAsync(harness, recovery).ConfigureAwait(false);
            RecoveryBoundary boundary = await WaitForPhaseAsync(
                harness.OuterRecoveryStarted, "outer policy after the channel deadline").ConfigureAwait(false);
            Assert.That(stallActivation ? boundary.ActivationExited : boundary.TransportExited, Is.True,
                "The expired inner operation must unwind before the outer policy is consulted.");
            Assert.That(stalled.Cancelled.IsCompleted, Is.True);
            Assert.That(stalled.IsReleased, Is.False, "Cancellation, not a test release, must end the stalled phase.");
            Assert.That(boundary.InnerRecoveryInProgress, Is.False);
            Assert.That(boundary.SessionReconnecting, Is.False);
            Assert.That(boundary.ChannelState, Is.EqualTo(ChannelState.Faulted));
            Assert.That(boundary.Elapsed, Is.EqualTo(s_recoveryTimeout));
            Assert.That(boundary.Elapsed, Is.LessThan(TimeSpan.FromMilliseconds(harness.Session.KeepAliveInterval)));
            Assert.That(boundary.KeepAliveReads, Is.EqualTo(initialKeepAliveReads),
                "Deadline expiry must hand off without another keepalive request.");

            await WaitForPhaseAsync(harness.ReplacementSession.Entered, "outer replacement CreateSession")
                .ConfigureAwait(false);
            Assert.That(harness.Session.StateMachine.State, Is.EqualTo(ConnectionState.Reconnecting));
            Assert.That(harness.OuterRecoveryCompleted.IsCompleted, Is.False);
            Assert.That(harness.Channels.CreatedChannels, Has.Count.EqualTo(stallActivation ? 3 : 2));
            string expectedEndpoint = alternate?.Description.EndpointUrl ?? "opc.tcp://localhost:4840";
            Assert.That(harness.Channels.CreatedChannels[^1].OpenedEndpointUrl, Is.EqualTo(expectedEndpoint));
            harness.OuterPolicy.Verify(
                policy => policy.GetNextDelay(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);

            Task<TimeSpan> ackTimer = harness.Clock.WaitForTimerCreatedAsync(
                TimeSpan.Zero, live.Subscription.CurrentPublishingInterval);
            harness.ReplacementSession.Release();
            await WaitForPhaseAsync(harness.OuterRecoveryCompleted, "outer recovery and subscription restoration")
                .ConfigureAwait(false);
            Assert.That(harness.Lease, stallActivation ? Is.Not.SameAs(originalLease) : Is.SameAs(originalLease));
            Assert.That(harness.Lease.EndpointDescription.EndpointUrl, Is.EqualTo(expectedEndpoint));
            // L2-6: ConfiguredEndpoint must follow the failover like Endpoint.
            Assert.That(harness.Session.Endpoint.EndpointUrl, Is.EqualTo(expectedEndpoint));
            Assert.That(harness.Session.ConfiguredEndpoint.Description.EndpointUrl, Is.EqualTo(expectedEndpoint));
            await AssertRecreatedSubscriptionAsync(harness, live, 2, ackTimer, publishBackoff)
                .ConfigureAwait(false);
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(2));
            AssertOriginalWorker(harness, live);
        }

        /// <summary>
        /// Verifies that recovery just below the deadline retains the session, subscription, and worker
        /// and continues publishing beyond the original deadline without invoking the outer policy.
        /// </summary>
        /// <param name="stallActivation">
        /// Whether activation, rather than transport reconnect, is held until just before the deadline.
        /// </param>
        [TestCase(false, TestName = "SlowTransportRecoveryBelowDeadlineAvoidsOuterPolicyAsync")]
        [TestCase(true, TestName = "SlowActivationRecoveryBelowDeadlineAvoidsOuterPolicyAsync")]
        public async Task SlowRecoveryBelowDeadlineAvoidsOuterPolicyAsync(bool stallActivation)
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                ChannelReconnectTimeout = s_recoveryTimeout,
                RecoveryActivationStatus = StatusCodes.Good
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            LiveSubscription live = await PrepareSubscriptionAsync(harness).ConfigureAwait(false);
            IManagedTransportChannel originalLease = harness.Lease;
            NodeId originalSessionId = harness.Session.SessionId;
            (Task recovery, _) = await StartBoundedRecoveryAsync(harness, stallActivation).ConfigureAwait(false);
            AsyncOperationGate stalled = stallActivation ? harness.RecoveryActivation : harness.TransportReconnect;

            harness.Clock.Advance(s_recoveryTimeout - s_boundaryStep);
            Assert.That(recovery.IsCompleted, Is.False);
            Assert.That(stalled.Cancelled.IsCompleted, Is.False);
            AssertNoOuterRecovery(harness);
            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(recovery, "successful recovery just below the deadline").ConfigureAwait(false);

            Assert.That(harness.Lease, Is.SameAs(originalLease));
            Assert.That(originalLease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(harness.Session.SessionId, Is.EqualTo(originalSessionId));
            Assert.That(harness.Session.InnerSession.ChannelRecoveryInProgress, Is.False);
            Assert.That(harness.Requests.ToList().OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(1));
            WirePublish publish = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "resumed publish on the original session")
                .ConfigureAwait(false);
            Assert.That(publish.Request.RequestHeader.AuthenticationToken, Is.EqualTo(new NodeId("token-1", 1)));
            publish.ReplyWithValue(live.ClientHandle, 202, 2);
            ReceivedData notification = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "data after successful bounded recovery")
                .ConfigureAwait(false);
            AssertNotification(notification, live.Subscription, live.MonitoredItem, 202, 2);

            WirePublish acknowledgement = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "fresh acknowledgement before crossing the old deadline")
                .ConfigureAwait(false);
            AssertAcknowledgement(acknowledgement.Request.SubscriptionAcknowledgements, 2);
            harness.Clock.Advance(s_boundaryStep + s_boundaryStep);
            acknowledgement.ReplyWithValue(live.ClientHandle, 303, 3);
            ReceivedData afterDeadline = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "continued delivery after the old deadline")
                .ConfigureAwait(false);
            AssertNotification(afterDeadline, live.Subscription, live.MonitoredItem, 303, 3);
            WirePublish following = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "acknowledgement after the old deadline")
                .ConfigureAwait(false);
            AssertAcknowledgement(following.Request.SubscriptionAcknowledgements, 3);
            AssertNoOuterRecovery(harness);
            Assert.That(stalled.Cancelled.IsCompleted, Is.False);
            Assert.That(harness.Channels.CreatedChannels, Has.Count.EqualTo(1));
            AssertOriginalWorker(harness, live);
        }

        /// <summary>
        /// Verifies that a late, cancellation-ignoring create-session response cannot overwrite the recovered
        /// session generation or cause stale subscription restoration.
        /// </summary>
        [Test]
        public async Task LateCreateSessionResponseCannotReplaceRecoveredGenerationAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                ChannelReconnectTimeout = s_recoveryTimeout,
                // The replacement's deadline must not satisfy the acknowledgement-timer observation.
                SubscriptionPublishingInterval = TimeSpan.FromMilliseconds(500)
            };
            harness.ReplacementSession.IgnoreCancellation = true;
            await harness.ConnectAsync(false).ConfigureAwait(false);
            LiveSubscription live = await PrepareSubscriptionAsync(harness).ConfigureAwait(false);
            (Task recovery, PublishAttempt parked) = await StartBoundedRecoveryAsync(harness, true)
                .ConfigureAwait(false);
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(harness.ReplacementSession.Entered, "old replacement CreateSession")
                .ConfigureAwait(false);
            Assert.That(parked.CancellationToken.IsCancellationRequested, Is.True);
            Assert.That(parked.Operation.IsCanceled, Is.True);
            ScriptedChannel firstChannel = harness.Channels.CreatedChannels[0];
            await WaitForPhaseAsync(
                firstChannel.NextOperationAsync<CreateSessionRequest>(harness.CancellationToken).AsTask(),
                "initial CreateSession transport operation").ConfigureAwait(false);
            ScriptedChannel.RequestOperation oldCreate = await WaitForPhaseAsync(
                firstChannel.NextOperationAsync<CreateSessionRequest>(harness.CancellationToken).AsTask(),
                "held CreateSession transport operation").ConfigureAwait(false);
            Assert.That(oldCreate.Operation.IsCompleted, Is.False);

            Task publishBackoff = harness.Clock.WaitForTimerCreatedAsync(s_publishErrorBackoff);
            harness.Clock.Advance(s_recoveryTimeout);
            await AssertDeadlineExpiredAsync(harness, recovery).ConfigureAwait(false);
            await WaitForPhaseAsync(harness.ReplacementSession.Cancelled, "cancellation of the old service token")
                .ConfigureAwait(false);
            RecoveryBoundary boundary = await WaitForPhaseAsync(
                harness.OuterRecoveryStarted, "outer recovery after fenced CreateSession").ConfigureAwait(false);
            Assert.That(boundary.ChannelState, Is.EqualTo(ChannelState.Faulted));
            Assert.That(boundary.Elapsed, Is.EqualTo(s_recoveryTimeout));
            Assert.That(boundary.InnerRecoveryInProgress, Is.False);
            Assert.That(boundary.SessionReconnecting, Is.False);
            Assert.That(boundary.SessionCreateExited, Is.False,
                "Only the low-level transport task may outlive cancellation; the Session must already have unwound.");
            Assert.That(oldCreate.CancellationToken.IsCancellationRequested, Is.True);
            await WaitForPhaseAsync(harness.SuccessorSession.Entered, "outer generation-three CreateSession")
                .ConfigureAwait(false);
            Task<TimeSpan> ackTimer = harness.Clock.WaitForTimerCreatedAsync(
                TimeSpan.Zero, live.Subscription.CurrentPublishingInterval);
            harness.SuccessorSession.Release();
            await WaitForPhaseAsync(harness.OuterRecoveryCompleted, "recovery while the old response is still pending")
                .ConfigureAwait(false);
            WirePublish acknowledgement = await AssertRecreatedSubscriptionAsync(
                harness, live, 3, ackTimer, publishBackoff).ConfigureAwait(false);
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(2));
            Assert.That(oldCreate.Operation.IsCompleted, Is.False);

            harness.ReplacementSession.Release();
            IServiceResponse response = await WaitForPhaseAsync(
                oldCreate.Operation, "late old CreateSession response").ConfigureAwait(false);
            Assert.That(response, Is.TypeOf<CreateSessionResponse>());
            Assert.That(((CreateSessionResponse)response).SessionId, Is.EqualTo(new NodeId("session-2", 1)));
            await AssertFreshGenerationAfterLateResponseAsync(harness, live, acknowledgement, 2, 2)
                .ConfigureAwait(false);
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Any(
                request => request.RequestHeader.AuthenticationToken == new NodeId("token-2", 1)), Is.False);
            AssertOriginalWorker(harness, live);
        }

        /// <summary>
        /// Cancelling recovery by releasing its lease must not suppress later keepalive recovery
        /// after the same session is recreated through the public managed-session API.
        /// </summary>
        /// <param name="supplyReplacement">
        /// Whether the caller supplies a newly acquired channel instead of asking the manager to replace it.
        /// </param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CancelledRecoveryCanBeReplacedWithoutSuppressingLaterKeepAliveAsync(bool supplyReplacement)
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero);
            await harness.ConnectAsync(false).ConfigureAwait(false);
            harness.Clock.Advance(TimeSpan.Zero);
            await WaitForPhaseAsync(harness.InitialKeepAliveRead, "initial keepalive before cancellation")
                .ConfigureAwait(false);
            Session originalSession = harness.Session.InnerSession;
            IManagedTransportChannel originalLease = harness.Lease;
            harness.TransportReconnect.Release();
            Task recovery = harness.StartRecoveryAsync();
            await WaitForPhaseAsync(harness.RecoveryActivation.Entered, "activation before releasing its lease")
                .ConfigureAwait(false);
            Assert.That(originalSession.ChannelRecoveryInProgress, Is.True);

            await originalLease.CloseAsync(harness.CancellationToken).ConfigureAwait(false);
            await WaitForPhaseAsync(harness.RecoveryActivation.Cancelled, "released lease cancels activation")
                .ConfigureAwait(false);
            await WaitForPhaseAsync(harness.RecoveryActivation.Exited, "cancelled activation unwinds")
                .ConfigureAwait(false);
            Assert.That(async () => await recovery.WaitAsync(PhaseTimeout).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(originalLease.State, Is.EqualTo(ChannelState.Closed));
            Assert.That(originalSession.Reconnecting, Is.False);

            using IManagedTransportChannel? suppliedChannel = supplyReplacement
                ? await harness.Channels.Manager.GetAsync(originalSession, harness.CancellationToken)
                    .ConfigureAwait(false)
                : null;
            if (supplyReplacement)
            {
                harness.RecoveryActivationStatus = StatusCodes.Good;
                harness.ReleaseAllGates();
                using var timeout = new CancellationTokenSource(PhaseTimeout);
                await harness.Session.ReconnectAsync(null, suppliedChannel, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                Task replacement = harness.StartOuterRecoveryAsync();
                await WaitForPhaseAsync(harness.ReplacementSession.Entered, "replacement of the cancelled channel")
                    .ConfigureAwait(false);
                harness.ReleaseAllGates();
                await replacement.WaitAsync(PhaseTimeout).ConfigureAwait(false);
            }
            await WaitForPhaseAsync(harness.OuterRecoveryCompleted, "replacement Connected event")
                .ConfigureAwait(false);
            Assert.That(harness.Session.InnerSession, Is.SameAs(originalSession));
            Assert.That(harness.Lease, Is.SameAs(suppliedChannel ?? originalLease));
            Assert.That(originalSession.ManagedChannel, Is.SameAs(harness.Lease));
            Assert.That(originalSession.ChannelManager, Is.SameAs(harness.Channels.Manager));
            Assert.That(harness.Channels.CreatedChannels, Has.Count.EqualTo(2));
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(harness.Session.SessionId,
                Is.EqualTo(new NodeId(supplyReplacement ? "session-1" : "session-2", 1)));
            DataValue value = await harness.Session.ReadValueAsync(
                VariableIds.Server_ServerStatus_State, harness.CancellationToken).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out int state), Is.True);
            Assert.That(state, Is.EqualTo((int)ServerState.Running));
            bool recoveryStillMarked = originalSession.ChannelRecoveryInProgress;

            var nextReconnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Session.ConnectionStateChanged += (_, change) =>
            {
                if (change.PreviousState == ConnectionState.Connected &&
                    change.NewState == ConnectionState.Reconnecting)
                {
                    nextReconnect.TrySetResult(true);
                }
            };

            // The recovery started by the failed keepalive restarts the keepalive with an immediate read
            // that can land while the channel entry still restores after Ready, where suppression is
            // intended. Fail only one read, so that follow-up read is Good however quickly recovery runs,
            // and observe the suppression decision synchronously: the managed session makes it before it
            // raises the event.
            int failedKeepAlives = 0;
            bool failureSuppressed = false;
            harness.Session.KeepAlive += (_, args) =>
            {
                if (args.Status != null &&
                    ServiceResult.IsBad(args.Status) &&
                    Interlocked.Increment(ref failedKeepAlives) == 1)
                {
                    failureSuppressed = harness.Logs.Records.Any(
                        record => record.EventId.Name == "ManagedSessionKeepAliveFailureSuppressedWhile");
                }
            };
            var keepAliveInterval = TimeSpan.FromMilliseconds(100);
            Task keepAliveTimer = harness.Clock.WaitForTimerChangedAsync(keepAliveInterval, keepAliveInterval);
            harness.FailNextKeepAlive(StatusCodes.BadNoCommunication);
            harness.Session.KeepAliveInterval = (int)keepAliveInterval.TotalMilliseconds;
            await WaitForPhaseAsync(keepAliveTimer, "replacement keepalive timer").ConfigureAwait(false);
            harness.Clock.Advance(keepAliveInterval);
            Assert.That(
                await WaitForPhaseAsync(harness.FailedKeepAlive, "failed keepalive on the usable replacement")
                    .ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNoCommunication));
            await Task.WhenAny(nextReconnect.Task, Task.Delay(PhaseTimeout, harness.CancellationToken))
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(recoveryStillMarked, Is.False, "The cancelled cycle must not mark the surviving session.");
                Assert.That(nextReconnect.Task.IsCompleted, Is.True,
                    "A real failed keepalive must start another outer recovery after the replacement is usable.");
                Assert.That(failureSuppressed, Is.False,
                    "The failed keepalive on the usable replacement must not be suppressed.");
            });
            await WaitForPhaseAsync(
                harness.Session.StateMachine.WaitForConnectedAsync(harness.CancellationToken).AsTask(),
                "recovery after the replacement keepalive fails").ConfigureAwait(false);
            Assert.That(harness.Session.InnerSession, Is.SameAs(originalSession));
            Assert.That(originalSession.ChannelRecoveryInProgress, Is.False);
        }

        /// <summary>
        /// The public reconnect path retains its deadline while the outer owner restores subscriptions.
        /// </summary>
        [Test]
        public async Task OuterRecoveryDeadlineCancelsDeferredSubscriptionRestorationAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                ChannelReconnectTimeout = s_recoveryTimeout,
                HoldSubscriptionRestoration = true
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            harness.AddSubscription();
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            harness.ReplacementSession.Release();

            Task recovery = harness.StartOuterRecoveryAsync();
            await WaitForPhaseAsync(
                harness.ReplacementSubscription.Entered, "outer-owned deferred subscription restoration")
                .ConfigureAwait(false);
            Assert.That(harness.Session.StateMachine.State, Is.EqualTo(ConnectionState.Reconnecting));
            harness.Clock.Advance(s_recoveryTimeout - s_boundaryStep);
            Assert.That(harness.ReplacementSubscription.Cancelled.IsCompleted, Is.False);
            harness.Clock.Advance(s_boundaryStep);

            await WaitForPhaseAsync(
                harness.ReplacementSubscription.Cancelled, "deadline cancellation of deferred restoration")
                .ConfigureAwait(false);
            await WaitForPhaseAsync(
                harness.ReplacementSubscription.Exited, "cancelled restoration unwind").ConfigureAwait(false);
            Assert.That(harness.ReplacementSubscription.IsReleased, Is.False);
            Assert.That(harness.OuterRecoveryCompleted.IsCompleted, Is.False);
            Assert.That(async () => await recovery.WaitAsync(PhaseTimeout).ConfigureAwait(false),
                Throws.InstanceOf<ServiceResultException>());
        }

        /// <summary>
        /// Full discovery on a new server session must not hold up subscription recreation or the ready signal.
        /// A failed initial load also needs another attempt after reactivation of the same server session.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task FullReloadDoesNotBlockSubscriptionRecoveryAsync(bool reactivate, bool outer)
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = reactivate ? StatusCodes.Good : StatusCodes.BadSessionIdInvalid
            };
            var reload = new AsyncOperationGate();
            int attempts = 0;
            int subscriptionsAtReload = 0;
            IEncodeableFactory? reloadTarget = null;
            var factory = new Mock<IComplexTypeSystemFactory>();
            factory.Setup(f => f.Create(It.IsAny<ISession>())).Returns((ISession owner) =>
            {
                int attempt = Interlocked.Increment(ref attempts);
                if (attempt > 1)
                {
                    subscriptionsAtReload = harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count();
                    reloadTarget = owner.Factory;
                }
                var resolver = new Mock<IComplexTypeResolver>();
                resolver.SetupGet(r => r.FactoryBuilder).Returns(owner.Factory.Builder);
                resolver.SetupGet(r => r.NamespaceUris).Returns(owner.NamespaceUris);
                resolver.Setup(r => r.LoadDataTypesAsync(It.IsAny<ExpandedNodeId>(), It.IsAny<bool>(),
                    It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns(async (ExpandedNodeId _, bool _, bool _, bool _, CancellationToken token) =>
                    {
                        if (attempt == 1 && reactivate)
                        {
                            throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                        }
                        if (attempt > 1)
                        {
                            await reload.WaitAsync(token).ConfigureAwait(false);
                        }
                        return ArrayOf<INode>.Empty;
                    });
                return new ComplexTypeSystem(resolver.Object, harness.Telemetry);
            });
            await harness.ConnectAsync(false, complexTypes: new ClientComplexTypeOptions
            {
                Mode = ComplexTypeMode.Full,
                SystemFactory = factory.Object
            }).ConfigureAwait(false);
            Assert.That(attempts, Is.EqualTo(1));
            harness.AddSubscription();
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            harness.ReplacementSession.Release();
            try
            {
                Task recovery = outer ? harness.StartOuterRecoveryAsync() : harness.StartRecoveryAsync();
                await WaitForPhaseAsync(recovery, "recovery with full reload held").ConfigureAwait(false);
                await WaitForPhaseAsync(reload.Entered, "background type reload").ConfigureAwait(false);
                Assert.That(subscriptionsAtReload, Is.EqualTo(reactivate ? 1 : 2));
                Assert.That(reloadTarget, Is.SameAs(harness.Session.Factory));
                Assert.That(attempts, Is.EqualTo(2));
                Assert.That(reload.Cancelled.IsCompleted, Is.False);
            }
            finally
            {
                reload.Release();
            }
            await WaitForPhaseAsync(reload.Exited, "background type reload released").ConfigureAwait(false);
        }

        /// <summary>
        /// L1-6: a second completion of the same pending subscription recovery (e.g. the channel manager's
        /// CompleteRecoveryAsync racing the managed session's) must wait for the running one instead of
        /// recreating the subscriptions a second time.
        /// </summary>
        [Test]
        public async Task ConcurrentRecoveryCompletionRecreatesSubscriptionsOnceAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                HoldSubscriptionRestoration = true
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            harness.AddSubscription();
            await WaitForPhaseAsync(harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item")
                .ConfigureAwait(false);
            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            harness.ReplacementSession.Release();

            Task recovery = harness.StartOuterRecoveryAsync();
            await WaitForPhaseAsync(
                harness.ReplacementSubscription.Entered, "outer-owned deferred subscription restoration")
                .ConfigureAwait(false);

            Task concurrent = harness.Session.InnerSession.CompleteSessionRecoveryAsync(harness.CancellationToken);
            await Task.Delay(100).ConfigureAwait(false);
            Assert.That(concurrent.IsCompleted, Is.False, "the second completion must wait for the running one");
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(2));

            harness.ReplacementSubscription.Release();
            await WaitForPhaseAsync(recovery, "outer recovery").ConfigureAwait(false);
            await WaitForPhaseAsync(concurrent, "concurrent completion").ConfigureAwait(false);
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(), Is.EqualTo(2));
        }

        /// <summary>
        /// L1-2: an identity update holds the session's reconnect lock while its ActivateSession waits for the
        /// shared channel to become Ready; the channel only becomes Ready after this session's reconnect callback
        /// returned, which waited for the same lock. The callback must interrupt the update instead.
        /// </summary>
        [Test]
        public async Task ChannelRecoveryInterruptsIdentityUpdateHoldingReconnectLockAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = StatusCodes.Good
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            Task recovery = harness.StartRecoveryAsync();
            await WaitForPhaseAsync(harness.TransportReconnect.Entered, "held transport reconnect")
                .ConfigureAwait(false);

            Task update = harness.Session.InnerSession
                .UpdateIdentityAsync(new Opc.Ua.Identity.AnonymousIdentityProvider(), ct: harness.CancellationToken)
                .AsTask();
            await Task.Delay(200).ConfigureAwait(false);
            Assert.That(update.IsCompleted, Is.False, "the update must wait for the recovering channel");

            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(recovery, "channel recovery while an identity update holds the lock")
                .ConfigureAwait(false);
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await update.WaitAsync(PhaseTimeout).ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecureChannelClosed));
            Assert.That(harness.Session.InnerSession.Reconnecting, Is.False);
        }

        /// <summary>
        /// G9 (review of L1-2): only the operation holding the reconnect lock was interrupted. A second identity
        /// update queued on the lock took it next, ahead of the waiting reconnect callback, and re-created the
        /// deadlock (broken only by the participant timeout, infinite here).
        /// </summary>
        [Test]
        public async Task ChannelRecoveryInterruptsIdentityUpdateQueuedOnReconnectLockAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                RecoveryActivationStatus = StatusCodes.Good
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            Task recovery = harness.StartRecoveryAsync();
            await WaitForPhaseAsync(harness.TransportReconnect.Entered, "held transport reconnect")
                .ConfigureAwait(false);

            Task holding = harness.Session.InnerSession
                .UpdateIdentityAsync(new Opc.Ua.Identity.AnonymousIdentityProvider(), ct: harness.CancellationToken)
                .AsTask();
            await Task.Delay(200).ConfigureAwait(false);
            Task queued = harness.Session.InnerSession
                .UpdateIdentityAsync(new Opc.Ua.Identity.AnonymousIdentityProvider(), ct: harness.CancellationToken)
                .AsTask();
            await Task.Delay(200).ConfigureAwait(false);
            Assert.That(holding.IsCompleted, Is.False, "the first update must wait for the recovering channel");
            Assert.That(queued.IsCompleted, Is.False, "the second update must wait for the reconnect lock");

            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(recovery, "channel recovery while identity updates hold and queue on the lock")
                .ConfigureAwait(false);
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            foreach (Task update in new[] { holding, queued })
            {
                ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await update.WaitAsync(PhaseTimeout).ConfigureAwait(false));
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecureChannelClosed));
            }
            Assert.That(harness.Session.InnerSession.Reconnecting, Is.False);

            // The interruption ends with the recovery: a later update goes through.
            await harness.Session.InnerSession
                .UpdateIdentityAsync(new Opc.Ua.Identity.AnonymousIdentityProvider(), ct: harness.CancellationToken)
                .AsTask().WaitAsync(PhaseTimeout).ConfigureAwait(false);
        }

        /// <summary>
        /// L2-4: a channel reconnect tracked on a lease that is then swapped out (in-place recreate) was never
        /// cleared, because the old lease's Ready/Faulted is no longer observed; every later bad keep-alive was
        /// suppressed. Rebinding must re-derive the tracking from the new lease.
        /// </summary>
        [Test]
        public async Task LeaseSwapClearsStaleChannelReconnectTrackingAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero);
            await harness.ConnectAsync(false).ConfigureAwait(false);
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            Type type = harness.Session.GetType();
            System.Reflection.FieldInfo counter = type.GetField(
                "m_channelReconnectInProgress",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            counter.SetValue(harness.Session, 1);

            var previousLease = new Mock<IManagedTransportChannel>();
            type.GetMethod(
                    "RebindManagedChannelEvents",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(harness.Session, [harness.Session.InnerSession, previousLease.Object]);

            Assert.That(counter.GetValue(harness.Session), Is.Zero,
                "the new lease is Ready, so keep-alive failures must no longer be suppressed");
        }

        /// <summary>
        /// A completed session cannot take over recovery while another shared-channel participant still restores.
        /// </summary>
        [Test]
        public async Task SharedRecoverySuppressesCompletedParticipantKeepAliveAsync()
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                ChannelReconnectTimeout = s_recoveryTimeout,
                RecoveryActivationStatus = StatusCodes.Good
            };
            await harness.ConnectAsync(false).ConfigureAwait(false);
            var restoration = new AsyncOperationGate();
            var participant = new Mock<IChannelRecoveryParticipant>();
            participant.SetupGet(value => value.Id).Returns("shared-restoring-participant");
            participant.SetupGet(value => value.Endpoint).Returns(harness.Session.ConfiguredEndpoint);
            participant.Setup(value => value.OnReconnectAsync(
                    It.IsAny<IManagedTransportChannel>(), It.IsAny<ITransportChannel>(),
                    It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ParticipantReconnectResult>(ParticipantReconnectResult.Reactivated));
            participant.Setup(value => value.CompleteRecoveryAsync(It.IsAny<CancellationToken>()))
                .Returns<CancellationToken>(restoration.WaitAsync);
            using IManagedTransportChannel sibling = await harness.Channels.Manager.GetAsync(
                participant.Object, harness.CancellationToken)
                .ConfigureAwait(false);
            harness.TransportReconnect.Release();
            harness.RecoveryActivation.Release();
            Task recovery = harness.StartRecoveryAsync();
            try
            {
                await WaitForPhaseAsync(restoration.Entered, "sibling restoration after the session completed")
                    .ConfigureAwait(false);
                Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
                Assert.That(recovery.IsCompleted, Is.False);
                var keepAliveInterval = TimeSpan.FromMilliseconds(100);
                Task keepAliveTimer = harness.Clock.WaitForTimerChangedAsync(keepAliveInterval, keepAliveInterval);
                harness.KeepAliveStatus = StatusCodes.BadNoCommunication;
                harness.Session.KeepAliveInterval = (int)keepAliveInterval.TotalMilliseconds;
                await WaitForPhaseAsync(keepAliveTimer, "short keepalive timer").ConfigureAwait(false);
                harness.Clock.Advance(keepAliveInterval);
                Assert.That(
                    await WaitForPhaseAsync(harness.FailedKeepAlive, "completed participant's failed keepalive")
                        .ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNoCommunication));
                AssertNoOuterRecovery(harness);
            }
            finally
            {
                harness.KeepAliveStatus = StatusCodes.Good;
                restoration.Release();
                await WaitForPhaseAsync(recovery, "shared recovery completion").ConfigureAwait(false);
            }
            AssertNoOuterRecovery(harness);
        }

        /// <summary>
        /// Verifies that keepalive failures are suppressed during bounded subscription restoration
        /// and deadline expiry hands off to outer recovery without allowing a late response to revive stale state.
        /// </summary>
        /// <param name="lateResponse">
        /// Whether the old subscription-creation script ignores cancellation and returns after the successor recovers.
        /// </param>
        [TestCase(false, TestName = "RestorationDeadlineSuppressesKeepAliveUntilOuterHandoffAsync")]
        [TestCase(true, TestName = "LateSubscriptionResponseCannotResurrectRecoveredGenerationAsync")]
        public async Task RestorationDeadlineSuppressesKeepAliveUntilOuterHandoffAsync(bool lateResponse)
        {
            await using var harness = new ManagedSessionReconnectHarness(TimeSpan.Zero)
            {
                ChannelReconnectTimeout = s_recoveryTimeout,
                HoldSubscriptionRestoration = true
            };
            harness.ReplacementSubscription.IgnoreCancellation = lateResponse;
            harness.ReplacementSession.Release();
            await harness.ConnectAsync(false).ConfigureAwait(false);
            LiveSubscription live = await PrepareSubscriptionAsync(harness).ConfigureAwait(false);
            (Task recovery, _) = await StartBoundedRecoveryAsync(harness, true).ConfigureAwait(false);
            harness.RecoveryActivation.Release();
            await WaitForPhaseAsync(harness.ReplacementSubscription.Entered, "provisional-Ready subscription restore")
                .ConfigureAwait(false);
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(harness.Session.InnerSession.Reconnecting, Is.False);
            Assert.That(harness.Session.InnerSession.ChannelRecoveryInProgress, Is.True);
            Assert.That(harness.Session.SessionId, Is.EqualTo(new NodeId("session-2", 1)));
            Assert.That(recovery.IsCompleted, Is.False);

            ScriptedChannel firstChannel = harness.Channels.CreatedChannels[0];
            await WaitForPhaseAsync(
                firstChannel.NextOperationAsync<CreateSubscriptionRequest>(harness.CancellationToken).AsTask(),
                "initial CreateSubscription transport operation").ConfigureAwait(false);
            ScriptedChannel.RequestOperation oldCreate = await WaitForPhaseAsync(
                firstChannel.NextOperationAsync<CreateSubscriptionRequest>(harness.CancellationToken).AsTask(),
                "held restoration transport operation").ConfigureAwait(false);
            var originalKeepAlive = TimeSpan.FromMilliseconds(harness.Session.KeepAliveInterval);
            var keepAliveInterval = TimeSpan.FromMilliseconds(100);
            harness.KeepAliveStatus = StatusCodes.BadNoCommunication;
            Task keepAliveTimer = harness.Clock.WaitForTimerChangedAsync(keepAliveInterval, keepAliveInterval);
            harness.Session.KeepAliveInterval = (int)keepAliveInterval.TotalMilliseconds;
            await WaitForPhaseAsync(keepAliveTimer, "registered short keepalive interval").ConfigureAwait(false);
            harness.Clock.Advance(keepAliveInterval);
            Assert.That(
                await WaitForPhaseAsync(harness.FailedKeepAlive, "real failed keepalive during restoration")
                    .ConfigureAwait(false),
                Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(harness.Logs.Records.Count(
                record => record.EventId.Name == "ManagedSessionKeepAliveFailureSuppressedWhile"), Is.GreaterThan(0));
            AssertNoOuterRecovery(harness);
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(recovery.IsCompleted, Is.False);

            harness.KeepAliveStatus = StatusCodes.Good;
            Task resetKeepAlive = harness.Clock.WaitForTimerChangedAsync(originalKeepAlive, originalKeepAlive);
            harness.Session.KeepAliveInterval = (int)originalKeepAlive.TotalMilliseconds;
            await WaitForPhaseAsync(resetKeepAlive, "restored keepalive interval").ConfigureAwait(false);
            Task publishBackoff = harness.Clock.WaitForTimerCreatedAsync(s_publishErrorBackoff);
            harness.Clock.Advance(s_recoveryTimeout - keepAliveInterval);
            await AssertDeadlineExpiredAsync(harness, recovery).ConfigureAwait(false);
            RecoveryBoundary boundary = await WaitForPhaseAsync(
                harness.OuterRecoveryStarted, "outer handoff after subscription restoration expires")
                .ConfigureAwait(false);
            Assert.That(boundary.ChannelState, Is.EqualTo(ChannelState.Faulted));
            Assert.That(boundary.Elapsed, Is.EqualTo(s_recoveryTimeout));
            Assert.That(boundary.InnerRecoveryInProgress, Is.False);
            Assert.That(boundary.SessionReconnecting, Is.False);
            Assert.That(boundary.SubscriptionCreateExited, Is.EqualTo(!lateResponse));
            Assert.That(boundary.AutomaticUpdate.IsCompleted, Is.False);
            Assert.That(oldCreate.CancellationToken.IsCancellationRequested, Is.True);
            Assert.That(harness.ReplacementSubscription.IsReleased, Is.False);
            await WaitForPhaseAsync(harness.SuccessorSession.Entered, "replacement after failed restoration")
                .ConfigureAwait(false);
            Assert.That(harness.OuterRecoveryCompleted.IsCompleted, Is.False,
                "Outer recovery cannot complete before the successor session response.");
            Task<TimeSpan> ackTimer = harness.Clock.WaitForTimerCreatedAsync(
                TimeSpan.Zero, live.Subscription.CurrentPublishingInterval);
            harness.SuccessorSession.Release();
            await WaitForPhaseAsync(harness.OuterRecoveryCompleted, "outer completion after restoration timeout")
                .ConfigureAwait(false);
            WirePublish acknowledgement = await AssertRecreatedSubscriptionAsync(
                harness, live, 3, ackTimer, publishBackoff).ConfigureAwait(false);
            await WaitForPhaseAsync(boundary.AutomaticUpdate, "automatic update after explicit restoration")
                .ConfigureAwait(false);

            if (lateResponse)
            {
                int subscriptionCreates = harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count();
                int monitoredItemCreates = harness.Requests.ToList().OfType<CreateMonitoredItemsRequest>().Count();
                Assert.That(oldCreate.Operation.IsCompleted, Is.False);
                harness.ReplacementSubscription.Release();
                IServiceResponse response = await WaitForPhaseAsync(
                    oldCreate.Operation, "late old CreateSubscription response").ConfigureAwait(false);
                Assert.That(response, Is.TypeOf<CreateSubscriptionResponse>());
                Assert.That(((CreateSubscriptionResponse)response).SubscriptionId, Is.EqualTo(SubscriptionId));
                await AssertFreshGenerationAfterLateResponseAsync(
                    harness, live, acknowledgement, subscriptionCreates, monitoredItemCreates)
                    .ConfigureAwait(false);
            }
            else
            {
                Assert.That(oldCreate.Operation.IsCanceled, Is.True);
            }
            AssertOriginalWorker(harness, live);
        }

        private static async Task<LiveSubscription> PrepareSubscriptionAsync(ManagedSessionReconnectHarness harness)
        {
            harness.Clock.Advance(TimeSpan.Zero);
            await WaitForPhaseAsync(harness.InitialKeepAliveRead, "initial real keepalive request")
                .ConfigureAwait(false);
            ISubscription subscription = harness.AddSubscription();
            CreateMonitoredItemsRequest items = await WaitForPhaseAsync(
                harness.NextMonitoredItemsAsync().AsTask(), "initial monitored item").ConfigureAwait(false);
            Assert.That(items.ItemsToCreate, Has.Count.EqualTo(1));
            uint clientHandle = items.ItemsToCreate[0].RequestedParameters.ClientHandle;
            Assert.That(subscription.MonitoredItems.TryGetMonitoredItemByClientHandle(
                clientHandle, out IMonitoredItem? monitoredItem), Is.True);
            WirePublish publish = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "initial wire publish").ConfigureAwait(false);
            PublishAttempt attempt = await WaitForPhaseAsync(
                harness.EngineFactory.NextAttemptAsync(harness.CancellationToken).AsTask(),
                "initial real publish attempt").ConfigureAwait(false);
            Assert.That(attempt.RequestHandle, Is.EqualTo(publish.Request.RequestHeader.RequestHandle));
            publish.ReplyWithValue(clientHandle, 101);
            ReceivedData notification = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "initial data").ConfigureAwait(false);
            AssertNotification(notification, subscription, monitoredItem!, 101);
            await WaitForPhaseAsync(harness.FirstNotification.Entered, "initial notification completion gate")
                .ConfigureAwait(false);
            return new LiveSubscription(subscription, monitoredItem!, clientHandle, harness.EngineFactory.Engine);
        }

        private static async Task<(Task Recovery, PublishAttempt Parked)> StartBoundedRecoveryAsync(
            ManagedSessionReconnectHarness harness,
            bool stallActivation)
        {
            Task deadlineTimer = harness.Clock.WaitForTimerCreatedAsync(s_recoveryTimeout);
            Task recovery = harness.StartRecoveryAsync();
            await WaitForPhaseAsync(deadlineTimer, "registered channel deadline").ConfigureAwait(false);
            await WaitForPhaseAsync(harness.TransportReconnect.Entered, "held transport reconnect")
                .ConfigureAwait(false);
            harness.FirstNotification.Release();
            PublishAttempt parked = await WaitForPhaseAsync(
                harness.EngineFactory.NextAttemptAsync(harness.CancellationToken).AsTask(),
                "publish parked during bounded recovery").ConfigureAwait(false);
            Assert.That(parked.Operation.IsCompleted, Is.False);
            AssertAcknowledgement(parked.Acknowledgements);
            Assert.That(harness.Requests.ToList().OfType<PublishRequest>().Count(), Is.EqualTo(1));
            if (stallActivation)
            {
                harness.TransportReconnect.Release();
                await WaitForPhaseAsync(harness.RecoveryActivation.Entered, "held recovery activation")
                    .ConfigureAwait(false);
            }
            return (recovery, parked);
        }

        private static async Task AssertDeadlineExpiredAsync(
            ManagedSessionReconnectHarness harness,
            Task recovery)
        {
            await WaitForPhaseAsync(recovery, "failed channel cycle at its deadline").ConfigureAwait(false);
            RecordedLogRecord[] expirations = [.. harness.Logs.Records
                .Where(record => record.EventId.Name == "ChannelReconnectDeadlineExpired")];
            Assert.That(expirations, Has.Length.EqualTo(1));
            Assert.That(expirations[0].Properties.TryGetValue("Duration", out object? duration), Is.True);
            // The generated log state holds the value or, on .NET Framework, its invariant text.
            Assert.That(
                Convert.ToString(duration, CultureInfo.InvariantCulture),
                Is.EqualTo(s_recoveryTimeout.ToString("c", CultureInfo.InvariantCulture)));
            Assert.That(expirations[0].Properties.TryGetValue("Elapsed", out object? elapsed), Is.True);
            Assert.That(
                Convert.ToString(elapsed, CultureInfo.InvariantCulture),
                Is.EqualTo(s_recoveryTimeout.ToString("c", CultureInfo.InvariantCulture)));
        }

        private static async Task<WirePublish> AssertRecreatedSubscriptionAsync(
            ManagedSessionReconnectHarness harness,
            LiveSubscription live,
            int sessionNumber,
            Task<TimeSpan> ackTimer,
            Task publishBackoff)
        {
            string suffix = sessionNumber.ToString(CultureInfo.InvariantCulture);
            var token = new NodeId($"token-{suffix}", 1);
            Assert.That(harness.Session.SessionId, Is.EqualTo(new NodeId($"session-{suffix}", 1)));
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(harness.Session.StateMachine.State, Is.EqualTo(ConnectionState.Connected));
            Assert.That(harness.Session.InnerSession.ChannelRecoveryInProgress, Is.False);
            harness.OuterPolicy.Verify(
                policy => policy.GetNextDelay(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(harness.Requests.ToList().OfType<CreateSessionRequest>().Count(), Is.EqualTo(sessionNumber));
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(
                request => request.RequestHeader.AuthenticationToken == token), Is.EqualTo(1));
            CreateMonitoredItemsRequest recreated = await WaitForPhaseAsync(
                NextMonitoredItemsForSessionAsync(harness, token), "restored monitored item").ConfigureAwait(false);
            Assert.That(recreated.SubscriptionId, Is.EqualTo(SubscriptionId));
            Assert.That(recreated.ItemsToCreate, Has.Count.EqualTo(1));
            Assert.That(recreated.ItemsToCreate[0].RequestedParameters.ClientHandle, Is.EqualTo(live.ClientHandle));
            Assert.That(recreated.RequestHeader.AuthenticationToken, Is.EqualTo(token));

            Task<WirePublish> nextPublish = NextPublishForSessionAsync(harness, token);
            Task resumed = await WaitForPhaseAsync(
                Task.WhenAny(nextPublish, ackTimer, publishBackoff), "resumed publish or registered worker timer")
                .ConfigureAwait(false);
            if (ReferenceEquals(resumed, publishBackoff))
            {
                harness.Clock.Advance(s_publishErrorBackoff);
                resumed = await WaitForPhaseAsync(
                    Task.WhenAny(nextPublish, ackTimer), "resumed publish after its error backoff")
                    .ConfigureAwait(false);
            }
            if (ReferenceEquals(resumed, ackTimer))
            {
                harness.Clock.Advance(await ackTimer.ConfigureAwait(false));
            }
            WirePublish publish = await WaitForPhaseAsync(nextPublish, "resumed real publish").ConfigureAwait(false);
            Assert.That(publish.Request.RequestHeader.AuthenticationToken, Is.EqualTo(token));
            Assert.That(publish.Request.SubscriptionAcknowledgements.ToArray(), Is.Empty);
            publish.ReplyWithValue(live.ClientHandle, 202);
            ReceivedData notification = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "new-generation notification").ConfigureAwait(false);
            AssertNotification(notification, live.Subscription, live.MonitoredItem, 202);
            WirePublish acknowledgement = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "new-generation acknowledgement").ConfigureAwait(false);
            AssertAcknowledgement(acknowledgement.Request.SubscriptionAcknowledgements);
            AssertSubscriptionIdentity(harness, live);
            return acknowledgement;
        }

        private static async Task<CreateMonitoredItemsRequest> NextMonitoredItemsForSessionAsync(
            ManagedSessionReconnectHarness harness,
            NodeId token)
        {
            while (true)
            {
                CreateMonitoredItemsRequest request = await harness.NextMonitoredItemsAsync().ConfigureAwait(false);
                if (request.RequestHeader.AuthenticationToken == token)
                {
                    return request;
                }
                Assert.That(request.RequestHeader.AuthenticationToken, Is.EqualTo(new NodeId("token-2", 1)));
            }
        }

        private static async Task<WirePublish> NextPublishForSessionAsync(
            ManagedSessionReconnectHarness harness,
            NodeId token)
        {
            while (true)
            {
                WirePublish publish = await harness.NextWirePublishAsync().ConfigureAwait(false);
                if (publish.Request.RequestHeader.AuthenticationToken == token)
                {
                    return publish;
                }
                Assert.That(publish.CancellationToken.IsCancellationRequested, Is.True,
                    "An earlier-generation wire request must be cancelled before replacement-session publishing.");
            }
        }

        private static void AssertNoOuterRecovery(ManagedSessionReconnectHarness harness)
        {
            harness.OuterPolicy.Verify(
                policy => policy.GetNextDelay(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.That(harness.OuterRecoveryStarted.IsCompleted, Is.False);
            Assert.That(harness.Session.StateMachine.State, Is.EqualTo(ConnectionState.Connected));
        }

        private static async Task AssertFreshGenerationAfterLateResponseAsync(
            ManagedSessionReconnectHarness harness,
            LiveSubscription live,
            WirePublish acknowledgement,
            int subscriptionCreates,
            int monitoredItemCreates)
        {
            Assert.That(acknowledgement.Request.RequestHeader.AuthenticationToken,
                Is.EqualTo(new NodeId("token-3", 1)));
            acknowledgement.ReplyWithValue(live.ClientHandle, 303, 2);
            ReceivedData notification = await WaitForPhaseAsync(
                harness.NextNotificationAsync().AsTask(), "fresh data after the stale response is released")
                .ConfigureAwait(false);
            AssertNotification(notification, live.Subscription, live.MonitoredItem, 303, 2);
            WirePublish following = await WaitForPhaseAsync(
                harness.NextWirePublishAsync().AsTask(), "current-generation publish after the late response")
                .ConfigureAwait(false);
            AssertAcknowledgement(following.Request.SubscriptionAcknowledgements, 2);
            Assert.That(following.Request.RequestHeader.AuthenticationToken, Is.EqualTo(new NodeId("token-3", 1)));
            Assert.That(harness.Session.SessionId, Is.EqualTo(new NodeId("session-3", 1)));
            Assert.That(harness.Requests.ToList().OfType<CreateSessionRequest>().Count(), Is.EqualTo(3));
            Assert.That(harness.Requests.ToList().OfType<CreateSubscriptionRequest>().Count(),
                Is.EqualTo(subscriptionCreates));
            Assert.That(harness.Requests.ToList().OfType<CreateMonitoredItemsRequest>().Count(),
                Is.EqualTo(monitoredItemCreates));
            Assert.That(harness.Lease.State, Is.EqualTo(ChannelState.Ready));
            Assert.That(harness.Session.StateMachine.State, Is.EqualTo(ConnectionState.Connected));
            harness.OuterPolicy.Verify(
                policy => policy.GetNextDelay(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
            AssertSubscriptionIdentity(harness, live);
        }

        private static void AssertSubscriptionIdentity(ManagedSessionReconnectHarness harness, LiveSubscription live)
        {
            Assert.That(harness.EngineFactory.Engine, Is.SameAs(live.Engine));
            Assert.That(harness.EngineFactory.CreateCount, Is.EqualTo(1));
            Assert.That(harness.Session.TryGetSubscriptionManager(out ISubscriptionManager? manager), Is.True);
            Assert.That(manager, Is.SameAs(live.Engine.SubscriptionManager));
            Assert.That(manager.Items.Single(), Is.SameAs(live.Subscription));
            Assert.That(live.Engine.PublishWorkerCount, Is.EqualTo(1));
        }

        private static void AssertOriginalWorker(ManagedSessionReconnectHarness harness, LiveSubscription live)
        {
            AssertSubscriptionIdentity(harness, live);
            Assert.That(harness.Logs.Records.Count(record => record.EventId.Name == "PublishWorkerStarted"),
                Is.EqualTo(1),
                "Restoration must retain the worker while server subscription ids are temporarily absent.");
            Assert.That(harness.Logs.Records.Count(record => record.EventId.Name == "PublishWorkerStopped"), Is.Zero);
        }

        private static void AssertNotification(
            ReceivedData received,
            ISubscription subscription,
            IMonitoredItem monitoredItem,
            int value,
            uint sequenceNumber = 1)
        {
            Assert.That(received.Subscription, Is.SameAs(subscription));
            Assert.That(received.SequenceNumber, Is.EqualTo(sequenceNumber));
            Assert.That(received.Change.PartitionServerId, Is.EqualTo(SubscriptionId));
            Assert.That(received.Change.MonitoredItem, Is.SameAs(monitoredItem));
            Assert.That(received.Change.Value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(received.Change.Value.WrappedValue.TryGetValue(out int actual), Is.True);
            Assert.That(actual, Is.EqualTo(value));
        }

        private static void AssertAcknowledgement(
            ArrayOf<SubscriptionAcknowledgement> acknowledgements,
            uint sequenceNumber = 1)
        {
            Assert.That(acknowledgements, Has.Count.EqualTo(1));
            Assert.That(acknowledgements[0].SubscriptionId, Is.EqualTo(SubscriptionId));
            Assert.That(acknowledgements[0].SequenceNumber, Is.EqualTo(sequenceNumber));
        }

        private static async Task WaitForPhaseAsync(Task phase, string description)
        {
            try
            {
                await phase.WaitAsync(PhaseTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                throw new AssertionException($"Timed out waiting for {description}.", exception);
            }
        }

        private static async Task<T> WaitForPhaseAsync<T>(Task<T> phase, string description)
        {
            await WaitForPhaseAsync((Task)phase, description).ConfigureAwait(false);
            return await phase.ConfigureAwait(false);
        }

        /// <summary>
        /// Retains the original subscription objects and client handle for identity checks across recovery generations.
        /// </summary>
        /// <param name="Subscription">The real subscription whose identity must survive recovery.</param>
        /// <param name="MonitoredItem">
        /// The original monitored item used to verify notification dispatch identity.
        /// </param>
        /// <param name="ClientHandle">
        /// The client handle expected in initial and recreated monitored-item requests.
        /// </param>
        /// <param name="Engine">The real engine whose instance and publish worker must be retained.</param>
        private sealed record LiveSubscription(
            ISubscription Subscription,
            IMonitoredItem MonitoredItem,
            uint ClientHandle,
            DefaultSubscriptionEngine Engine);

        private static readonly TimeSpan s_recoveryTimeout = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan s_boundaryStep = TimeSpan.FromMilliseconds(1);
        private static readonly TimeSpan s_publishErrorBackoff = TimeSpan.FromMilliseconds(200);
    }
}
