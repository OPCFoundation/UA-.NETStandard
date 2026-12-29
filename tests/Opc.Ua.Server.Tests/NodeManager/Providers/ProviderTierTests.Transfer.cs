// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What the observers of an in-memory manager can do while they hear that monitored items moved
    /// to another session.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        private const string TransferApplicationUri = "urn:localhost:opcfoundation.org:ProviderTierTests";

        /// <summary>
        /// An observer can delete the subscription it hears of, or close one of its sessions, and wait
        /// for that. The next observer does not hear of items that are gone, and the old session is
        /// told about the transfer.
        /// </summary>
        [TestCase("subscription")]
        [TestCase("source")]
        [TestCase("destination")]
        public async Task ObserverCanEndWhatWasTransferredAsync(string ended)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var acting = new ActingObserver();
            var next = new SessionObserver();
            NodeManagerSlot slot = await AddObservedAsync([acting, next], timeout.Token).ConfigureAwait(false);
            Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri).ConfigureAwait(false);
            Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            try
            {
                await source.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
                NodeId sourceSession = SubscriptionOf(source)!.Session.Id;
                NodeId destinationSession = SubscriptionOf(destination)!.Session.Id;
                acting.Transferred = () => ended == "subscription"
                    ? DeleteSubscriptionAsync(source, timeout.Token)
                    : m_server.CurrentInstance.CloseSessionAsync(
                        null!, ended == "source" ? sourceSession : destinationSession, true, timeout.Token);

                Task transfer = destination.TransferAsync(source);

                await acting.Completed.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                if (ended != "destination")
                {
                    await transfer.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                if (ended != "source")
                {
                    Assert.That(
                        await source.NextStatusAsync().ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.GoodSubscriptionTransferred));
                }
                NodeId[] expected = ended == "source" ? [destinationSession] : [];
                Assert.That(next.Sessions, Is.EqualTo(expected));
                Assert.That(SubscriptionOf(source), ended == "source" ? Is.Not.Null : Is.Null);
                if (ended == "destination")
                {
                    // the request ends with its session.
                    await Task.WhenAny(transfer).WaitAsync(timeout.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                if (ended != "source")
                {
                    await source.DisposeAsync().ConfigureAwait(false);
                }
                if (ended != "destination")
                {
                    await destination.DisposeAsync().ConfigureAwait(false);
                }
                await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The deletion another request asks for waits until all observers have heard of the transfer.
        /// </summary>
        [Test]
        public async Task OtherRequestsWaitForTheObserversOfATransferAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acting = new ActingObserver { Transferred = async () => await release.Task.ConfigureAwait(false) };
            var next = new SessionObserver();
            NodeManagerSlot slot = await AddObservedAsync([acting, next], timeout.Token).ConfigureAwait(false);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            Task transfer = destination.TransferAsync(source);
            Task deletion;
            try
            {
                await acting.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                deletion = DeleteSubscriptionAsync(source, timeout.Token).AsTask();
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);

                Assert.That(deletion.IsCompleted, Is.False);
                Assert.That(SubscriptionOf(source), Is.Not.Null);
            }
            finally
            {
                release.SetResult(true);
            }
            await Task.WhenAll(transfer, deletion).WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(next.Sessions, Has.Count.EqualTo(1));
            Assert.That(SubscriptionOf(source), Is.Null);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        private async Task<NodeManagerSlot> AddObservedAsync(
            NodeManagerObserver[] observers,
            CancellationToken cancellationToken)
        {
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(CreateObservedFactory(observers))], cancellationToken)
                .ConfigureAwait(false);
            return added.Registrations[0].Slot;
        }

        private NodeId ReloadVariable()
        {
            return NodeId.Create("Variable", ReloadNamespaceUri, m_server.CurrentInstance.NamespaceUris);
        }

        private ISubscription? SubscriptionOf(Subscriber subscriber)
        {
            return m_server.CurrentInstance.SubscriptionManager.GetSubscriptions()
                .SingleOrDefault(subscription => subscription.Id == subscriber.SubscriptionId);
        }

        private async ValueTask DeleteSubscriptionAsync(Subscriber subscriber, CancellationToken cancellationToken)
        {
            using var context = OperationContext.CreateServerInitiated();
            StatusCode deleted = await ((SubscriptionManager)m_server.CurrentInstance.SubscriptionManager)
                .DeleteSubscriptionAsync(context, subscriber.SubscriptionId, cancellationToken)
                .ConfigureAwait(false);
            Assert.That(deleted, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Runs an action when it hears of a transfer.
        /// </summary>
        private sealed class ActingObserver : NodeManagerObserver
        {
            public Func<ValueTask> Transferred { get; set; } = static () => default;

            /// <summary>Completes when the action begins.</summary>
            public Task Entered => m_entered.Task;

            /// <summary>Completes with the action.</summary>
            public Task Completed => m_completed.Task;

            public override async ValueTask OnMonitoredItemsTransferredAsync(
                ServerSystemContext context,
                ArrayOf<IMonitoredItem> monitoredItems,
                CancellationToken cancellationToken)
            {
                m_entered.TrySetResult(true);
                try
                {
                    await Transferred().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    m_completed.TrySetException(exception);
                    throw;
                }
                m_completed.TrySetResult(true);
            }

            private readonly TaskCompletionSource<bool> m_entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> m_completed =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
