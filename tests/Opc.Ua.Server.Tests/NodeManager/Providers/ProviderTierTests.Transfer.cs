// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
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
        /// A caller of the node manager that does not tell when it commits the transfer moves the items to
        /// the other session later. The observers hear of the items nevertheless.
        /// </summary>
        [Test]
        public async Task ObserverHearsOfATransferWithoutACommitAsync([Values] bool sendsInitialValues)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var observer = new SessionObserver();
            NodeManagerSlot slot = await AddObservedAsync([observer], timeout.Token).ConfigureAwait(false);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            IMonitoredItem item = observer.Items.Single();
            ServiceResult[] errors = [null!];
            using var context = new OperationContext(
                new RequestHeader(),
                null!,
                RequestType.TransferSubscriptions,
                RequestLifetime.None,
                SubscriptionOf(destination)!.Session);

            await m_server.CurrentInstance.NodeManager.TransferMonitoredItemsAsync(
                context, sendsInitialValues, [item], errors, new MonitoredItemTransferOptions(), timeout.Token)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(observer.Sessions, Is.EqualTo(new[] { SubscriptionOf(source)!.Session.Id }));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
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

        /// <summary>
        /// Two sessions take over a subscription of each other. The observers of one transfer close one
        /// session while those of the other close the other session, so neither may wait for the other.
        /// </summary>
        [Test]
        public async Task ObserversOfTwoTransfersCanCloseBothSessionsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var acting = new ActingObserver();
            NodeManagerSlot slot = await AddObservedAsync([acting], timeout.Token).ConfigureAwait(false);
            Subscriber first = await Subscriber.CreateAsync(m_server, TransferApplicationUri).ConfigureAwait(false);
            Subscriber second = await Subscriber.CreateAsync(m_server, TransferApplicationUri).ConfigureAwait(false);
            await first.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            await second.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            NodeId[] sessions = [SubscriptionOf(first)!.Session.Id, SubscriptionOf(second)!.Session.Id];
            var bothNotify = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bothClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int entered = 0;
            int closed = 0;
            acting.Transferred = async () =>
            {
                int index = Interlocked.Increment(ref entered) - 1;
                if (index == 1)
                {
                    bothNotify.SetResult(true);
                }
                await bothNotify.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                await m_server.CurrentInstance
                    .CloseSessionAsync(null!, sessions[index], true, timeout.Token).ConfigureAwait(false);
                if (Interlocked.Increment(ref closed) == 2)
                {
                    bothClosed.SetResult(true);
                }
            };

            Task[] transfers = [second.TransferAsync(first), first.TransferAsync(second)];

            await bothClosed.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            // the requests end with their sessions, whatever they return.
            await Task.WhenAny(Task.WhenAll(transfers)).WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(SubscriptionOf(first), Is.Null);
            Assert.That(SubscriptionOf(second), Is.Null);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The observers of a transfer close a session of another one that is still prepared, and the
        /// observers of that one wait for them. They wait until the other transfer is committed, not until its
        /// observers have returned.
        /// </summary>
        [Test]
        public async Task ObserverWaitsForAnotherTransferUntilItIsCommittedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var acting = new ActingObserver();
            NodeManagerSlot slot = await AddObservedAsync([acting], timeout.Token).ConfigureAwait(false);
            var held = new HeldManagerFactory();
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(held)], timeout.Token).ConfigureAwait(false);
            NodeId heldVariable = NodeId.Create(
                "Variable", HeldManagerFactory.NamespaceUri, m_server.CurrentInstance.NamespaceUris);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber otherDestination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            // the observer closes the session of this one.
            Subscriber otherSource = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            await otherSource.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            MonitoredItemCreateResult item = await otherSource.MonitorAsync(heldVariable).ConfigureAwait(false);
            Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId otherSession = SubscriptionOf(otherSource)!.Session.Id;
            NodeId expectedSession = SubscriptionOf(otherDestination)!.Session.Id;
            var preparing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prepare = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool? closedEarly = null;
            int transfers = 0;
            acting.Transferred = async () =>
            {
                if (Interlocked.Increment(ref transfers) != 1)
                {
                    await closed.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    return;
                }
                Task closing = m_server.CurrentInstance
                    .CloseSessionAsync(null!, otherSession, true, timeout.Token).AsTask();
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                closedEarly = closing.IsCompleted;
                prepare.SetResult(true);
                await closing.ConfigureAwait(false);
                closed.SetResult(true);
            };
            held.BeforeTransfer = async () =>
            {
                preparing.TrySetResult(true);
                await prepare.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            };
            try
            {
                Task other = otherDestination.TransferAsync(otherSource);
                await preparing.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                Task transfer = destination.TransferAsync(source);

                await closed.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await Task.WhenAll(transfer, other).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                prepare.TrySetResult(true);
                held.BeforeTransfer = null;
            }
            Assert.That(closedEarly, Is.False);
            Assert.That(transfers, Is.EqualTo(2));
            Assert.That(SubscriptionOf(otherSource)!.Session.Id, Is.EqualTo(expectedSession));
            await RemoveStepsAsync(added.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The old session hears of the transfer before the observers do, which can give the subscription
        /// back. The next observer then hears only of that.
        /// </summary>
        [Test]
        public async Task ObserverCanGiveTheSubscriptionBackAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var acting = new ActingObserver();
            var next = new SessionObserver();
            NodeManagerSlot slot = await AddObservedAsync([acting, next], timeout.Token).ConfigureAwait(false);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(ReloadVariable()).ConfigureAwait(false);
            NodeId sourceSession = SubscriptionOf(source)!.Session.Id;
            StatusCode heard = StatusCodes.Good;
            int calls = 0;
            acting.Transferred = async () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    heard = await source.NextStatusAsync().ConfigureAwait(false);
                    await source.TransferAsync(source).ConfigureAwait(false);
                }
            };

            await destination.TransferAsync(source).WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(calls, Is.EqualTo(2));
            Assert.That(heard, Is.EqualTo(StatusCodes.GoodSubscriptionTransferred));
            Assert.That(next.Sessions, Is.EqualTo(new[] { sourceSession }));
            Assert.That(SubscriptionOf(source)!.Session.Id, Is.EqualTo(sourceSession));
            Assert.That(
                await destination.NextStatusAsync().ConfigureAwait(false),
                Is.EqualTo(StatusCodes.GoodSubscriptionTransferred));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// What did not fit for one subscriber ends no item of the next one. The subscription does not change
        /// hands between the check of that and the end of the item.
        /// </summary>
        [Test]
        public async Task RefusalDoesNotEndTheItemOfTheNextSubscriberAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            var host = (INodeManagerMonitoredItemSource)HostOf(ProviderTierTestServer.RawNamespaceUri);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await source.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            Subscription subscription = Subscription.Resolve(SubscriptionOf(source))!;
            IMonitoredItem item = NodeManagerGenerationRegistry.Of(m_server.CurrentInstance)
                .GetRegistered(HostOf(ProviderTierTestServer.RawNamespaceUri))
                .MonitoredItems.Keys.Single(candidate => candidate.SubscriptionId == subscription.Id);
            IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(item);
            // CA2000: the session owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
            OperationContext refused = MonitoredReadAuthorization.GetSubscriberContext(item);
            Task transfer = Task.CompletedTask;

            bool isHeld = subscription.TryRunFor(
                refused,
                () =>
                {
                    transfer = Task.Run(() => destination.TransferAsync(source));
                    return !transfer.Wait(300);
                });

            Assert.That(isHeld, Is.True);
            await transfer.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            long revision = binding.SourceRevision;
            Assert.That(
                ServiceResult.IsGood(
                    await host.ReleaseSourceAsync(item, revision, CancellationToken.None).ConfigureAwait(false)),
                Is.True);
            Assert.That(
                binding.TryInvalidateRejectedSource(revision, binding.SettingsRevision, refused), Is.False);
            Assert.That(
                binding.TryInvalidateRejectedSource(
                    revision, binding.SettingsRevision, MonitoredReadAuthorization.GetSubscriberContext(item)),
                Is.True);
#pragma warning restore CA2000
            DataValue last = await destination.NextAsync().ConfigureAwait(false);
            Assert.That(last.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        /// <summary>
        /// A deadband in percent reveals the EURange. The host reads it again for another session that takes over
        /// an item, or when the rights of the subscriber have changed. The item reports only that the filter does
        /// not fit as long as the subscriber may not read the EURange.
        /// </summary>
        [Test]
        public async Task EuRangeIsReadAgainForANewSubscriberAsync([Values] bool isTransferred, [Values] bool isDenied)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(raw.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(await source.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            try
            {
                SetHigh(2000);
                if (isDenied)
                {
                    raw.Overlays[LevelRangePath] = DenyNode;
                }
                if (isTransferred)
                {
                    await destination.TransferAsync(source).ConfigureAwait(false);
                }
                else
                {
                    ChangeRoles();
                }
                Subscriber owner = isTransferred ? destination : source;
                if (isDenied)
                {
                    DataValue refused = await owner.NextAsync().ConfigureAwait(false);
                    Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadDeadbandFilterInvalid));
                    Assert.That(refused.WrappedValue.IsNull, Is.True);
                    raw.Overlays.Clear();
                    Assert.That(await owner.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
                }

                // 10 % are 200 now, and were 20 before.
                raw.SetValue(LevelPath, Variant.From(150.0));
                await SampledAsync(raw).ConfigureAwait(false);
                raw.SetValue(LevelPath, Variant.From(350.0));
                Assert.That(await owner.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(350.0));
            }
            finally
            {
                raw.Overlays.Clear();
                raw.SetValue(LevelPath, Variant.From(100.0));
                SetHigh(200);
            }

            void SetHigh(double high)
            {
                raw.SetValue(LevelRangePath, Variant.FromStructure(new Range { Low = 0, High = high }));
            }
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
        /// Creates a node manager with one variable whose transfers can be held back while they are prepared.
        /// </summary>
        private sealed class HeldManagerFactory : IAsyncNodeManagerFactory
        {
            public const string NamespaceUri = "urn:opcfoundation.org:tests:held";

            public ArrayOf<string> NamespacesUris => [NamespaceUri];

            /// <summary>Runs before the manager prepares the transfer of items to another session.</summary>
            public Func<ValueTask>? BeforeTransfer { get; set; }

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext context,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(new HeldManager(context, configuration, this));
            }

            private sealed class HeldManager : FluentNodeManagerBase
            {
                public HeldManager(
                    INodeProviderContext context,
                    ApplicationConfiguration configuration,
                    HeldManagerFactory owner)
                    : base(context, configuration, NamespaceUri)
                {
                    m_owner = owner;
                }

                public override async ValueTask TransferMonitoredItemsAsync(
                    OperationContext context,
                    bool sendInitialValues,
                    ReadOnlyMemory<MonitoredItemOperation> operations,
                    MonitoredItemTransferOptions transferOptions,
                    CancellationToken cancellationToken = default)
                {
                    if (m_owner.BeforeTransfer is { } before)
                    {
                        await before().ConfigureAwait(false);
                    }
                    await base.TransferMonitoredItemsAsync(
                        context, sendInitialValues, operations, transferOptions, cancellationToken)
                        .ConfigureAwait(false);
                }

                protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
                {
                    base.DefineAddressSpace(definition);
                    definition.AddNodes(context => [CreateVariable(context, NamespaceUri, 1.0)]);
                }

                private readonly HeldManagerFactory m_owner;
            }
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
