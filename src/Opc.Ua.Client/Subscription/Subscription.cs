// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Opc.Ua.Client.Subscriptions.MonitoredItems;

namespace Opc.Ua.Client.Subscriptions
{
    /// <summary>
    /// A managed subscription inside a subscription manager. Can be
    /// extended to provide custom subscription implementations on
    /// top to route the received data appropriately per application.
    /// The subscription itself is based on top of the message processor
    /// implementation that routes messages to subscribers, but adds
    /// state management of the subscription on the server using the
    /// subscription and monitored item service set provided as context.
    /// </summary>
    internal abstract partial class Subscription : MessageProcessor, IManagedSubscription,
        IMonitoredItemManagerContext
    {
        /// <inheritdoc/>
        public byte CurrentPriority { get; private set; }

        /// <summary>
        /// Server-assigned subscription id. <c>0</c> when the
        /// subscription has not been created on the server yet.
        /// </summary>
        public uint ServerId => Id;

        /// <inheritdoc/>
        public TimeSpan CurrentPublishingInterval { get; private set; }

        /// <inheritdoc/>
        public uint CurrentKeepAliveCount { get; private set; }

        /// <inheritdoc/>
        public uint CurrentLifetimeCount { get; private set; }

        /// <inheritdoc/>
        public bool CurrentPublishingEnabled { get; private set; }

        /// <inheritdoc/>
        public uint CurrentMaxNotificationsPerPublish { get; private set; }

        /// <inheritdoc/>
        public IMonitoredItemCollection MonitoredItems => m_monitoredItems;

        /// <summary>
        /// <para>
        /// Optional callback invoked when the server rejects a
        /// monitored-item creation on this partition with
        /// <see cref="StatusCodes.BadTooManyMonitoredItems"/>. The
        /// V2 reactive fallback (see
        /// <see cref="PartitionPlacementPolicy.OnPartitionCapReached"/>)
        /// uses this hook to discover the server's effective
        /// per-subscription cap and mark the partition no-grow so
        /// subsequent placements skip it.
        /// </para>
        /// <para>
        /// Wired by <see cref="SubscriptionManager.Add"/> and
        /// <see cref="SubscriptionManager.MintPartition"/> when the
        /// owning <see cref="LogicalSubscription"/> has placement
        /// enabled. <c>null</c> otherwise; the partition then surfaces
        /// rejections through normal item-level error reporting only.
        /// </para>
        /// </summary>
        internal Action<ServiceResult>? OnPartitionCapReached { get; set; }

        /// <summary>
        /// <para>
        /// Optional callback invoked by <see cref="StateManagerAsync"/>
        /// after every successful <see cref="CreateAsync"/> and before the first
        /// <see cref="MonitoredItemManager.ApplyChangesAsync"/>
        /// in the same iteration of the state-manager loop. Used by
        /// <see cref="LogicalSubscription"/> to satisfy the OPC UA
        /// Part 4 §5.13.9 rule that
        /// <c>SetSubscriptionDurable</c> must precede any
        /// monitored-item creation: the wrapper installs a hook that
        /// awaits <see cref="SetAsDurableAsync(TimeSpan, CancellationToken)"/> here so the call
        /// is interleaved between the
        /// <c>CreateSubscription</c> response and the first
        /// <c>CreateMonitoredItems</c> request.
        /// </para>
        /// <para>
        /// Modify cycles do not run the hook because it is reached only
        /// after <see cref="CreateAsync"/>. Keeping the callback installed
        /// ensures reconnect and automatic recovery paths preserve durable
        /// intent even when they recreate a physical partition directly.
        /// </para>
        /// <para>
        /// Exceptions thrown by the hook are logged as a warning and
        /// surfaced via a <see cref="SubscriptionState.Modified"/>
        /// state change rather than tearing the partition down — a
        /// failed durable-apply is reported but does not prevent the
        /// subscription from continuing.
        /// </para>
        /// </summary>
        internal Func<CancellationToken, ValueTask>? OnAfterCreateAsync
        {
            get => m_onAfterCreateAsync;
            set => m_onAfterCreateAsync = value;
        }

        /// <inheritdoc/>
        public bool Created => Id != 0;

        /// <inheritdoc/>
        public bool IsCreationInProgress
            => Volatile.Read(ref m_creationInProgress) != 0;

        /// <inheritdoc/>
        public bool IsIntentionallyDeleted => Volatile.Read(ref m_intentionallyDeleted) != 0;

        internal bool IsDispatchingCallback => IsDispatchingNotification;

        /// <inheritdoc/>
        public IMonitoredItemServiceSetClientMethods MonitoredItemServiceSet
            => m_context.MonitoredItemServiceSet;

        /// <inheritdoc/>
        public IMethodServiceSetClientMethods MethodServiceSet
            => m_context.MethodServiceSet;

        /// <summary>
        /// Returns true if the subscription is not receiving publishes.
        /// </summary>
        internal bool PublishingStopped
        {
            get
            {
                long lastNotificationTimestamp = LastNotificationTimestamp;
                if (lastNotificationTimestamp == 0)
                {
                    return false;
                }
                TimeSpan timeSinceLastNotification = TimeProvider
                    .GetElapsedTime(lastNotificationTimestamp);
                return timeSinceLastNotification >
                    m_keepAliveInterval + s_keepAliveTimerMargin;
            }
        }

        /// <summary>
        /// Current subscription options
        /// </summary>
        protected internal SubscriptionOptions Options { get; protected set; } = new();

        /// <summary>
        /// Create subscription
        /// </summary>
        /// <param name="context"></param>
        /// <param name="handler"></param>
        /// <param name="completion"></param>
        /// <param name="options"></param>
        /// <param name="telemetry"></param>
        /// <param name="loadState">Optional snapshot of a previously
        /// active subscription. When supplied, the V2 state machine is
        /// constructed in "loaded" mode: <see cref="MessageProcessor.Id"/>
        /// is pre-set to the saved server-side subscription id, the
        /// supplied monitored items are pre-bound to their saved
        /// server/client handles, and the initial signal that would
        /// otherwise trigger <c>CreateSubscription</c> is suppressed.
        /// The owning <see cref="SubscriptionManager.RestoreAsync"/>
        /// flow then issues TransferSubscriptions and binds runtime
        /// state via <see cref="TryCompleteTransferAsync"/>.</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/>
        /// for elapsed-time and timer calculations. Defaults to
        /// <see cref="TimeProvider.System"/> when <c>null</c>.</param>
        /// <param name="initialize">Optional callback invoked with the
        /// new subscription before its state machine starts, so hooks
        /// such as <see cref="OnAfterCreateAsync"/> are in place before
        /// the first <c>CreateSubscription</c> can complete.</param>
        protected Subscription(
            ISubscriptionContext context,
            ISubscriptionNotificationHandler handler,
            IMessageAckQueue completion,
            IOptionsMonitor<SubscriptionOptions> options,
            ITelemetryContext telemetry,
            SubscriptionLoadState? loadState = null,
            TimeProvider? timeProvider = null,
            Action<IManagedSubscription>? initialize = null)
            : base(context.SubscriptionServiceSet, completion, telemetry, timeProvider, context.NotificationDelivery)
        {
            m_handler = handler;
            m_context = context;
            m_monitoredItems = new MonitoredItemManager(this, telemetry);
            m_backgroundWork = new BackgroundTaskScope(nameof(Subscription), telemetry);
            m_publishTimer = TimeProvider.CreateTimer(OnKeepAlive,
                null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (loadState != null)
            {
                // Pre-install server-assigned identifiers + items
                // before hooking change tracking, so the V2 state
                // machine sees a coherent "loaded" snapshot when it
                // first wakes.
                Id = loadState.ServerId;
                m_createdEvent.Set();
                Options = options.CurrentValue;
                foreach (MonitoredItemLoadState item in loadState.MonitoredItems)
                {
                    m_monitoredItems.AddLoaded(item);
                }
                // Hook options change tracking but do NOT signal
                // m_stateControl — the manager's RestoreAsync drives
                // transfer + completion explicitly.
                m_changeTracking = options.OnChange((o, _) => OnOptionsChanged(o));
            }
            else
            {
                // Signal the initial pass unconditionally. Routing this through
                // OnOptionsChanged would short-circuit on the record comparison
                // whenever the supplied options equal the defaults, and the
                // subscription would never be created on the server until some
                // unrelated change happened to wake the state manager.
                Options = options.CurrentValue;
                m_changeTracking = options.OnChange((o, _) => OnOptionsChanged(o));
                m_stateControl.Set();
            }
            initialize?.Invoke(this);
            m_stateManagement = StateManagerAsync(m_cts.Token);
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            return $"{m_context}:{Id}";
        }

        /// <summary>
        /// Capture an immutable snapshot of this subscription's
        /// configuration + identifiers + the per-item state.
        /// </summary>
        public SubscriptionStateSnapshot Snapshot()
        {
            var items = new List<MonitoredItemStateSnapshot>();
            foreach (IMonitoredItem item in m_monitoredItems.Items)
            {
                if (item is MonitoredItems.MonitoredItem concrete)
                {
                    items.Add(concrete.Snapshot());
                }
            }
            uint[] available = [.. AvailableInRetransmissionQueue];
            return SubscriptionStateSnapshot.AsOptions(
                Options,
                Id,
                available.ToArrayOf(),
                items.ToArrayOf()) with
            {
                HasRevisedSettings = true,
                RevisedPublishingInterval = CurrentPublishingInterval,
                RevisedKeepAliveCount = CurrentKeepAliveCount,
                RevisedLifetimeCount = CurrentLifetimeCount,
                RevisedPriority = CurrentPriority,
                RevisedMaxNotificationsPerPublish = CurrentMaxNotificationsPerPublish,
                RevisedPublishingEnabled = CurrentPublishingEnabled
            };
        }

        /// <inheritdoc/>
        public async ValueTask ConditionRefreshAsync(CancellationToken ct)
        {
            if (!Created)
            {
                throw ServiceResultException.Create(StatusCodes.BadSubscriptionIdInvalid,
                    "Subscription has not been created.");
            }
            ArrayOf<CallMethodRequest> methodsToCall =
            [
                new()
                {
                    ObjectId = ObjectTypeIds.ConditionType,
                    MethodId = MethodIds.ConditionType_ConditionRefresh,
                    InputArguments = [Variant.From(Id)]
                }
            ];
            CallResponse response = await CallControlAsync(methodsToCall, ct)
                .ConfigureAwait(false);
            ClientBase.ValidateResponse(response.Results, methodsToCall);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, methodsToCall);
            if (StatusCode.IsBad(response.Results[0].StatusCode))
            {
                throw new ServiceResultException(ClientBase.GetResult(
                    response.Results[0].StatusCode, 0, response.DiagnosticInfos, response.ResponseHeader));
            }
        }

        /// <inheritdoc/>
        public async ValueTask<SetTriggeringResult> SetTriggeringAsync(
            IMonitoredItem triggeringItem,
            IReadOnlyCollection<IMonitoredItem>? linksToAdd = null,
            IReadOnlyCollection<IMonitoredItem>? linksToRemove = null,
            CancellationToken ct = default)
        {
            if (triggeringItem == null)
            {
                throw new ArgumentNullException(nameof(triggeringItem));
            }
            IReadOnlyList<IMonitoredItem> add =
                linksToAdd is null
                    ? []
                    : linksToAdd as IReadOnlyList<IMonitoredItem>
                        ?? [.. linksToAdd];
            IReadOnlyList<IMonitoredItem> remove =
                linksToRemove is null
                    ? []
                    : linksToRemove as IReadOnlyList<IMonitoredItem>
                        ?? [.. linksToRemove];

            // Eager validation by reference identity under the manager
            // lock — rejects items from other subscriptions and items
            // that have already been removed. Per Part 4 §5.13.5.1
            // both ends of every link must belong to the same
            // subscription.
            m_monitoredItems.ValidateBelongsAndUpdateDesired(
                triggeringItem, add, remove);

            // Enqueue a single operation that the batched
            // ApplyMonitoredItemChangesAsync pass will pick up, merge with
            // other operations targeting the same triggering item, and
            // turn into one SetTriggering RPC.
            var tcs = new TaskCompletionSource<SetTriggeringResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var op = new MonitoredItemManager.TriggeringOperation(
                triggeringItem, add, remove, tcs);
            m_monitoredItems.EnqueueTriggeringOperation(op);
            // Wake the state manager so the operations queue gets
            // drained on the next ApplyChangesAsync pass.
            m_stateControl.Set();
            // Cancellation semantics (best-effort): aborting the await
            // stops the caller from observing the eventual result AND
            // marks the queued operation as cancelled so the next
            // ApplyTriggeringOperationsAsync pass will skip it (no
            // server-side SetTriggering request issued for this op).
            // Two important caveats:
            //  1. If the apply pass has already dispatched the RPC for
            //     this op's group, the server-side mutation cannot be
            //     undone — the cancel is best-effort only.
            //  2. Desired-state mutations performed synchronously by
            //     ValidateBelongsAndUpdateDesired stand regardless of
            //     cancellation; to revert local intent the caller must
            //     issue an explicit opposing SetTriggeringAsync (or
            //     change MonitoredItemOptions.TriggeredByNames).
            // The token is captured in the closure and passed to
            // TrySetCanceled for correct cancellation metadata on the
            // propagated exception (the
            // Register(Action<object?, CancellationToken>, object?)
            // overload was only added in .NET 5 and is unavailable on
            // net48, so the closure capture is
            // the only portable form).
            using CancellationTokenRegistration reg = ct.Register(() =>
            {
                op.MarkCancelled();
                tcs.TrySetCanceled(ct);
            });
            if (IsDispatchingNotification)
            {
                // A notification callback holds the dispatch gate while it
                // awaits the apply pass, and the apply pass needs the state
                // lock. A delete, recreate or dispose holds that lock while
                // waiting for the gate, so neither could progress. Such a
                // reset signals here first; the operation can then no
                // longer be applied to this generation and is abandoned.
                Task release = Volatile.Read(ref m_dispatchReleaseRequested).Task;
                Task completed = await Task.WhenAny(tcs.Task, release)
                    .ConfigureAwait(false);
                if (!ReferenceEquals(completed, tcs.Task))
                {
                    op.MarkCancelled();
                    MonitoredItemManager.AbandonTriggeringOperation(op);
                }
            }
            return await tcs.Task.ConfigureAwait(false);
        }

        /// <inheritdoc/>
        protected override void OnDispatchGateContended()
        {
            Volatile.Read(ref m_dispatchReleaseRequested).TrySetResult(true);
        }

        /// <inheritdoc/>
        protected override void OnDispatchGateAcquired()
        {
            // No callback runs while the gate is held, so a fresh signal can
            // be installed without a callback observing the old one late.
            RearmDispatchReleaseRequest();
        }

        /// <inheritdoc/>
        protected override void OnDispatchGateWaitAbandoned()
        {
            // The reset no longer waits for the running callback. Callbacks
            // that already observed the signal were released for a reset
            // that was requested; later ones must see a fresh signal, or
            // every SetTriggeringAsync from a callback would be abandoned.
            RearmDispatchReleaseRequest();
        }

        private void RearmDispatchReleaseRequest()
        {
            if (Volatile.Read(ref m_dispatchReleaseRequested).Task.IsCompleted)
            {
                Volatile.Write(ref m_dispatchReleaseRequested,
                    new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously));
            }
        }

        /// <inheritdoc/>
        public async ValueTask<TimeSpan> SetAsDurableAsync(
            TimeSpan lifetime,
            CancellationToken ct = default)
        {
            if (!Created)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSubscriptionIdInvalid,
                    "Subscription has not been created on the server.");
            }
            // SetSubscriptionDurable uses whole-hour granularity (UInt32);
            // round up so requesting 90 minutes asks the server for 2 hours.
            uint lifetimeInHours = (uint)Math.Max(
                1,
                Math.Ceiling(lifetime.TotalHours));
            ArrayOf<CallMethodRequest> methodsToCall =
            [
                new CallMethodRequest
                {
                    ObjectId = ObjectIds.Server,
                    MethodId = MethodIds.Server_SetSubscriptionDurable,
                    InputArguments =
                    [
                        new Variant(Id),
                        new Variant(lifetimeInHours)
                    ]
                }
            ];
            CallResponse response = await CallControlAsync(methodsToCall, ct).ConfigureAwait(false);
            ArrayOf<CallMethodResult> results = response.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = response.DiagnosticInfos;
            ClientBase.ValidateResponse(results, methodsToCall);
            ClientBase.ValidateDiagnosticInfos(diagnosticInfos, methodsToCall);
            if (StatusCode.IsBad(results[0].StatusCode))
            {
                throw new ServiceResultException(ClientBase.GetResult(
                    results[0].StatusCode, 0, diagnosticInfos,
                    response.ResponseHeader));
            }
            ArrayOf<Variant> outputs = results[0].OutputArguments;
            if (outputs.Count == 0 ||
                !outputs[0].TryGetValue(out uint revised))
            {
                throw ServiceResultException.Create(StatusCodes.BadUnexpectedError,
                    "Server.SetSubscriptionDurable returned no revised lifetime.");
            }
            return SaturatingTimeSpan.FromHours(revised);
        }

        private async ValueTask<CallResponse> CallControlAsync(
            ArrayOf<CallMethodRequest> requests, CancellationToken ct)
        {
            (CallResponse response, ComplexTypeDeliveryException? error) = await SubscriptionServiceDelivery
                .ReceiveAsync(() => m_context.MethodServiceSet.CallAsync(null, requests, ct)).ConfigureAwait(false);
            if (error != null)
            {
                ReportServiceDeliveryFailure(error);
            }
            return response;
        }

        /// <inheritdoc/>
        public async ValueTask<TimeSpan> SetAsDurableAsync(
            Func<TimeSpan?> lifetime,
            CancellationToken ct = default)
        {
            if (lifetime == null)
            {
                throw new ArgumentNullException(nameof(lifetime));
            }
            TimeSpan? current = lifetime();
            LogicalSubscription.InstallDurableHook(this, lifetime);
            if (current == null)
            {
                return TimeSpan.Zero;
            }
            return await SetAsDurableAsync(current.Value, ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public ValueTask RecreateAsync(CancellationToken ct)
        {
            if (IsDispatchingNotification)
            {
                throw new InvalidOperationException(
                    "A subscription cannot be recreated from one of its " +
                    "notification callbacks. Schedule the recreate after the " +
                    "callback returns.");
            }
            return RecreateWithPublishingQuiescedAsync(ct);
        }

        private async ValueTask RecreateWithPublishingQuiescedAsync(
            CancellationToken ct)
        {
            ThrowIfDisposing();
            await AckQueue.RunWithPublishingQuiescedAsync(
                RecreateCoreAsync, ct).ConfigureAwait(false);
        }

        private async ValueTask RecreateCoreAsync(CancellationToken ct)
        {
            await m_stateLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposing();
                await ResetMessageGenerationAsync(
                    async token =>
                    {
                        uint oldId = Id;
                        if (oldId != 0)
                        {
                            // Subscription ids are unique for the entire server
                            // at any instant (Part 4 §5.14.2.2), but they are
                            // freed for reuse once a subscription is gone. So
                            // this retired id may already have been handed to a
                            // sibling that recreated first, and the fact that
                            // it resolves to a different live subscription
                            // proves exactly that. Deleting it would tear down
                            // the sibling, so only delete an id that still
                            // resolves to this subscription.
                            if (AckQueue.OwnsSubscriptionId(this, oldId))
                            {
                                await DeleteForRecreateAsync(oldId, token)
                                    .ConfigureAwait(false);
                                AckQueue.DropPendingForSubscription(this, oldId);
                            }
                            else
                            {
                                // The pending acknowledgements under that id
                                // now belong to the sibling; only this owner's
                                // deferred acknowledgements are dropped.
                                Logger.SubscriptionSkippedDeleteOfReusedId(Id, oldId);
                                AckQueue.DropPendingForSubscription(this, oldId);
                                StopKeepAliveTimer();
                                OnSubscriptionDeleteCompleted();
                            }
                        }
                    },
                    async token =>
                    {
                        if (!Options.Disabled)
                        {
                            await CreateAsync(Options, token).ConfigureAwait(false);
                            await RunAfterCreateHookAsync(token).ConfigureAwait(false);
                            await m_monitoredItems.ApplyChangesAsync(true, true,
                                token).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);
            }
            finally
            {
                m_stateLock.Release();
                m_stateControl.Set();
            }
        }

        /// <inheritdoc/>
        public void NotifySubscriptionManagerPaused(bool paused)
        {
            m_monitoredItems.NotifySubscriptionManagerPaused(paused);
        }

        /// <inheritdoc/>
        public ValueTask<bool> TryCompleteTransferAsync(
            IReadOnlyList<uint> availableSequenceNumbers, CancellationToken ct)
        {
            return CompleteBindingAsync(availableSequenceNumbers, adopt: false, null, ct);
        }

        /// <summary>
        /// Binds this loaded subscription to the server subscription it was saved from, which
        /// already belongs to the current server session because that session was taken over.
        /// Unlike <see cref="TryCompleteTransferAsync"/> no TransferSubscriptions,
        /// GetMonitoredItems or ModifySubscription request is sent: the saved item handles and
        /// settings are used as they are. Messages the server still holds are republished.
        /// </summary>
        /// <param name="state">The saved subscription state, including server-revised settings.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns><c>true</c> when the subscription was bound.</returns>
        internal ValueTask<bool> TryCompleteAdoptionAsync(
            SubscriptionStateSnapshot state,
            CancellationToken ct)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }
            IReadOnlyList<uint> availableSequenceNumbers = state.AvailableSequenceNumbers.IsNull
                ? []
                : [.. state.AvailableSequenceNumbers];
            return CompleteBindingAsync(availableSequenceNumbers, adopt: true, state, ct);
        }

        private async ValueTask<bool> CompleteBindingAsync(
            IReadOnlyList<uint> availableSequenceNumbers,
            bool adopt,
            SubscriptionStateSnapshot? adoptionState,
            CancellationToken ct)
        {
            await m_stateLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                StopKeepAliveTimer();
                bool success = await m_monitoredItems.TrySynchronizeHandlesAsync(
                    adopt, ct).ConfigureAwait(false);
                if (!success)
                {
                    return false;
                }

                // save available sequence numbers
                AvailableInRetransmissionQueue = availableSequenceNumbers;

                await m_monitoredItems.ApplyChangesAsync(true, false,
                    ct).ConfigureAwait(false);
                if (adopt)
                {
                    SubscriptionOptions options = Options;
                    AdjustCounts(options, out uint keepAliveCount, out uint lifetimeCount);
                    RememberRequestedSettings(
                        options.PublishingInterval,
                        keepAliveCount,
                        lifetimeCount,
                        options.Priority,
                        options.MaxNotificationsPerPublish);
                    OnSubscriptionUpdateComplete(false, 0,
                        adoptionState is { HasRevisedSettings: true }
                            ? adoptionState.RevisedPublishingInterval
                            : options.PublishingInterval,
                        adoptionState is { HasRevisedSettings: true }
                            ? adoptionState.RevisedKeepAliveCount
                            : keepAliveCount,
                        adoptionState is { HasRevisedSettings: true }
                            ? adoptionState.RevisedLifetimeCount
                            : lifetimeCount,
                        adoptionState is { HasRevisedSettings: true }
                            ? adoptionState.RevisedPriority
                            : options.Priority,
                        adoptionState is { HasRevisedSettings: true }
                            ? adoptionState.RevisedMaxNotificationsPerPublish
                            : options.MaxNotificationsPerPublish,
                        adoptionState is { HasRevisedSettings: true }
                            ? adoptionState.RevisedPublishingEnabled
                            : options.PublishingEnabled);
                }
                else
                {
                    await ModifyAsync(Options, ct).ConfigureAwait(false);
                }
                StartKeepAliveTimer();
            }
            finally
            {
                m_stateLock.Release();
                m_stateControl.Set();
            }

            OnPublishStateChanged(PublishState.Transferred);

            // Recover the messages the server still holds for this
            // subscription. Doing this here rather than waiting for the next
            // publish response ensures the notifications are also recovered on
            // a subscription that stays quiet (or only emits keep-alives)
            // after the transfer. Runs outside the state lock so a
            // notification handler may call back into the subscription. The
            // transfer itself already succeeded at this point, so a failed
            // recovery is logged and does not fail the transfer - the
            // remaining messages are still recoverable through the normal
            // gap-walking republish.
            try
            {
                await RecoverTransferredMessagesAsync(availableSequenceNumbers, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.SubscriptionFailedToRecoverTransferredMessages(ex, Id);
            }
            return true;
        }

        /// <summary>
        /// Reset this loaded subscription back into the create-fresh
        /// pipeline. Called by
        /// <see cref="SubscriptionManager.RestoreAsync"/> when
        /// <c>TransferSubscriptions</c> rejects the saved server-side
        /// id (typically <c>BadSubscriptionIdInvalid</c>): the V2
        /// engine then drops the loaded identifiers and creates a fresh
        /// server-side subscription via the normal
        /// <see cref="StateManagerAsync"/> path.
        /// </summary>
        /// <remarks>
        /// Triggering links captured in the load state are intentionally
        /// not replayed on recreate — the saved server-side triggering
        /// relationships are tied to the (now-stale) server item ids.
        /// Callers that want triggering preserved across a fallback
        /// recreate must re-issue
        /// <see cref="SetTriggeringAsync"/> after the items finish
        /// re-creating.
        /// </remarks>
        internal async ValueTask ResetToRecreateAsync(CancellationToken ct)
        {
            await m_stateLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                uint retiredId = Id;
                await ResetMessageGenerationAsync(
                    _ =>
                    {
                        Id = 0;
                        m_createdEvent.Reset();
                        Volatile.Write(ref m_lastRequestedSettings, null);
                        CurrentPublishingInterval = TimeSpan.Zero;
                        CurrentKeepAliveCount = 0;
                        CurrentLifetimeCount = 0;
                        CurrentPublishingEnabled = false;
                        CurrentPriority = 0;
                        CurrentMaxNotificationsPerPublish = 0;

                        foreach (IMonitoredItem item in m_monitoredItems.Items)
                        {
                            if (item is MonitoredItems.MonitoredItem mi)
                            {
                                mi.Reset();
                            }
                        }
                        return default;
                    },
                    _ => default,
                    ct).ConfigureAwait(false);
                if (retiredId != 0)
                {
                    // The server-side subscription is gone; retire this owner's claim on it.
                    AckQueue.DropPendingForSubscription(this, retiredId);
                }
            }
            finally
            {
                m_stateLock.Release();
            }
            // Wake the state manager so the next pass observes
            // !Created and runs CreateAsync.
            m_stateControl.Set();
        }

        /// <summary>
        /// Wait until the subscription becomes <see cref="Created"/>
        /// (the server has assigned an Id and
        /// <see cref="OnSubscriptionUpdateComplete"/> has run).
        /// Used by <see cref="SubscriptionManager.RestoreTransferAsync"/>
        /// to await the recreate-fallback before returning to the
        /// caller of <see cref="SubscriptionManager.LoadAsync"/>.
        /// </summary>
        /// <param name="ct"></param>
        internal Task WaitForCreatedAsync(CancellationToken ct)
        {
            return m_createdEvent.WaitAsync(ct);
        }

        /// <inheritdoc/>
        protected override void OnPublishReceived()
        {
            bool publishingStopped;
            lock (m_keepAliveTimerLock)
            {
                publishingStopped = PublishingStopped;
                base.OnPublishReceived();
                if (m_keepAliveTimerActive)
                {
                    ScheduleKeepAliveTimerLocked();
                }
            }

            if (publishingStopped)
            {
                OnPublishStateChanged(PublishState.Recovered);
            }
        }

        /// <inheritdoc/>
        protected override async ValueTask DisposeAsync(bool disposing)
        {
            if (!disposing)
            {
                await base.DisposeAsync(false).ConfigureAwait(false);
                return;
            }
            if (Interlocked.Exchange(ref m_disposeStarted, 1) != 0)
            {
                await m_disposeCompletion.Task.ConfigureAwait(false);
                return;
            }
            try
            {
                try
                {
                    await m_cts.CancelAsync().ConfigureAwait(false);

                    // Before the state machine and monitored items go away: an
                    // in-flight recreate walks both of them.
                    await m_backgroundWork.DisposeAsync().ConfigureAwait(false);

                    try
                    {
                        await m_stateManagement.ConfigureAwait(false);
                    }
                    finally
                    {
                        await m_stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            await m_monitoredItems.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            m_stateLock.Release();
                        }
                    }
                }
                finally
                {
                    await base.DisposeAsync(true).ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    StopKeepAliveTimer();
                    m_publishTimer.Dispose();
                    m_changeTracking?.Dispose();
                    m_cts.Dispose();
                    m_stateLock.Dispose();
                }
                finally
                {
                    m_disposeCompletion.TrySetResult(true);
                }
            }
        }

        private void ThrowIfDisposing()
        {
            if (Volatile.Read(ref m_disposeStarted) != 0 || Disposed)
            {
                throw new ObjectDisposedException(nameof(Subscription));
            }
        }

        /// <inheritdoc/>
        public void Update()
        {
            m_stateControl.Set();
        }

        /// <inheritdoc/>
        public void RequestRecreate()
        {
            Interlocked.Exchange(ref m_recreateRequested, 1);
            m_stateControl.Set();
        }

        /// <inheritdoc/>
        public MonitoredItems.MonitoredItem CreateMonitoredItem(string name,
            IOptionsMonitor<MonitoredItems.MonitoredItemOptions> options, IMonitoredItemContext context)
        {
            return CreateMonitoredItem(name, options, context, Observability);
        }

        /// <summary>
        /// Create monitored item
        /// </summary>
        /// <param name="name"></param>
        /// <param name="options"></param>
        /// <param name="context"></param>
        /// <param name="telemetry"></param>
        /// <returns></returns>
        protected abstract MonitoredItems.MonitoredItem CreateMonitoredItem(string name,
            IOptionsMonitor<MonitoredItems.MonitoredItemOptions> options, IMonitoredItemContext context,
            ITelemetryContext telemetry);

        /// <summary>
        /// Called when the options changed
        /// </summary>
        /// <param name="options"></param>
        protected virtual void OnOptionsChanged(SubscriptionOptions options)
        {
            SubscriptionOptions currentOptions = Options;
            if (currentOptions == options)
            {
                return;
            }
            Options = options;
            m_stateControl.Set();
        }

        /// <inheritdoc/>
        protected override ValueTask OnKeepAliveNotificationAsync(uint sequenceNumber,
            DateTime publishTime, PublishState publishStateMask)
        {
            return m_handler.OnKeepAliveNotificationAsync(this, sequenceNumber,
                publishTime, publishStateMask);
        }

        /// <summary>
        /// Gets the optional complete-message handler through a partition forwarding adapter.
        /// </summary>
        private ISubscriptionNotificationMessageHandler? MessageHandler =>
            m_handler is PartitionForwardingHandler forwarding
                ? forwarding.MessageHandler
                : m_handler as ISubscriptionNotificationMessageHandler;

        /// <inheritdoc/>
        protected override bool HandlesNotificationMessages => MessageHandler != null;

        /// <inheritdoc/>
        protected override bool IsShuttingDown => m_cts.IsCancellationRequested;

        /// <inheritdoc/>
        protected override async ValueTask OnNotificationMessageAsync(
            NotificationMessage message, PublishState publishStateMask,
            IReadOnlyList<string> stringTable, CancellationToken ct)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, m_cts.Token);
            var handle = new AcknowledgementHandle(GetAcknowledgementScope(MessageGeneration), message.SequenceNumber);
            try
            {
                SubscriptionNotificationMessage projected = NotificationMessageDispatch.Create(
                    message, handle, [.. stringTable],
                    data => CreateTrackedDataChanges(data, handle),
                    events => m_monitoredItems.CreateNotification(events, handle),
                    republished: (publishStateMask & PublishState.Republish) != 0);
                for (int i = 0; i < message.NotificationData.Count; i++)
                {
                    ExtensionObject payload = message.NotificationData[i];
                    if (payload.TryGetValue(out StatusChangeNotification? status))
                    {
                        PublishState state = publishStateMask;
                        if (status.Status == StatusCodes.GoodSubscriptionTransferred)
                        {
                            state |= PublishState.Transferred;
                        }
                        else if (status.Status == StatusCodes.BadTimeout)
                        {
                            state |= PublishState.Timeout;
                        }
                        await OnStatusChangeNotificationAsync(
                            message.SequenceNumber, (DateTime)message.PublishTime, status, state, stringTable)
                            .ConfigureAwait(false);
                    }
                }
                await MessageHandler!.OnNotificationMessageAsync(projected, lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                if (PoolNotifications)
                {
                    foreach (ExtensionObject payload in message.NotificationData)
                    {
                        if (payload.TryGetValue(out DataChangeNotification? data))
                        {
                            ReuseDataChangeNotification(data);
                        }
                        else if (payload.TryGetValue(out EventNotificationList? events))
                        {
                            ReuseEventNotificationList(events);
                        }
                    }
                }
            }
        }

        /// <inheritdoc/>
        protected override async ValueTask OnDataChangeNotificationAsync(uint sequenceNumber,
            DateTime publishTime, DataChangeNotification notification,
            PublishState publishStateMask, IReadOnlyList<string> stringTable)
        {
            // read once: the projection is rented only when the payload is recycled too.
            bool pooled = PoolNotifications;
            ReadOnlyMemory<DataValueChange> changes = default;
            try
            {
                var acknowledgement = new AcknowledgementHandle(
                    GetAcknowledgementScope(MessageGeneration), sequenceNumber);
                changes = m_monitoredItems.CreateNotification(notification, acknowledgement, pooled);
                m_valueRefresh?.Observe(changes.Span);
                await m_handler.OnDataChangeNotificationAsync(this, sequenceNumber,
                    publishTime, changes,
                    publishStateMask, stringTable).ConfigureAwait(false);
            }
            finally
            {
                if (pooled)
                {
                    MonitoredItemManager.ReturnNotification(changes);
                    ReuseDataChangeNotification(notification);
                }
            }
        }

        /// <inheritdoc/>
        protected override async ValueTask OnEventDataNotificationAsync(uint sequenceNumber,
            DateTime publishTime, EventNotificationList notification,
            PublishState publishStateMask, IReadOnlyList<string> stringTable)
        {
            // read once: the projection is rented only when the payload is recycled too.
            bool pooled = PoolNotifications;
            ReadOnlyMemory<EventNotification> events = default;
            try
            {
                var acknowledgement = new AcknowledgementHandle(
                    GetAcknowledgementScope(MessageGeneration), sequenceNumber);
                events = m_monitoredItems.CreateNotification(notification, acknowledgement, pooled);
                await m_handler.OnEventDataNotificationAsync(this, sequenceNumber,
                    publishTime, events,
                    publishStateMask, stringTable).ConfigureAwait(false);
            }
            finally
            {
                if (pooled)
                {
                    MonitoredItemManager.ReturnNotification(events);
                    ReuseEventNotificationList(notification);
                }
            }
        }

        /// <summary>
        /// Release a dispatched <see cref="DataChangeNotification"/> back to
        /// its activator after the handler returns. Its
        /// <see cref="MonitoredItemNotification"/> entries are values held by
        /// the notification's array and need no release of their own.
        /// </summary>
        private static void ReuseDataChangeNotification(DataChangeNotification notification)
        {
            if (notification is IPooledEncodeable container)
            {
                container.Reuse();
            }
        }

        /// <summary>
        /// Event-side companion to <see cref="ReuseDataChangeNotification"/>. Its
        /// <see cref="EventFieldList"/> entries are values held by the list's array.
        /// </summary>
        private static void ReuseEventNotificationList(EventNotificationList notification)
        {
            if (notification is IPooledEncodeable container)
            {
                container.Reuse();
            }
        }

        /// <inheritdoc/>
        protected override ValueTask OnStatusChangeNotificationAsync(uint sequenceNumber,
            DateTime publishTime, StatusChangeNotification notification,
            PublishState publishStateMask, IReadOnlyList<string> stringTable)
        {
            // The base MessageProcessor does not automatically raise
            // OnPublishStateChanged for status notifications, so do it
            // here. This is what surfaces the Transferred / Timeout
            // flags to user-visible publish-state handlers.
            OnPublishStateChanged(publishStateMask);

            // Recovery on unsolicited Good_SubscriptionTransferred.
            // Per OPC UA Part 4 §5.14.7 this notification is sent to
            // the *old* session when its subscription was transferred
            // away — receiving it on a freshly created subscription
            // here is a server quirk (e.g. Kepware leaking
            // pre-restart state). Opt-in policy lets the caller ask
            // for an in-place recreate instead of leaving the
            // subscription dark.
            if (notification.Status == StatusCodes.GoodSubscriptionTransferred &&
                (Options.RecoveryPolicy & SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer) ==
                    SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer &&
                Created &&
                !Disposed &&
                Interlocked.CompareExchange(
                    ref m_recreateAfterTransferInProgress, 1, 0) == 0)
            {
                m_backgroundWork.Run(
                    nameof(RecoverAfterUnsolicitedTransferAsync),
                    async _ => await RecoverAfterUnsolicitedTransferAsync()
                        .ConfigureAwait(false));
            }
            else if (notification.Status == StatusCodes.BadTimeout &&
                Created &&
                !Disposed &&
                Interlocked.CompareExchange(
                    ref m_recreateAfterTimeoutInProgress, 1, 0) == 0)
            {
                m_backgroundWork.Run(
                    nameof(RecoverAfterSubscriptionTimeoutAsync),
                    RecoverAfterSubscriptionTimeoutAsync);
            }
            return default;
        }

        /// <summary>
        /// Run an in-place recreate on the same session after an
        /// unsolicited <c>Good_SubscriptionTransferred</c>. Uses
        /// <see cref="RecreateAsync"/> so deletion, acknowledgement
        /// cleanup, message-generation retirement, and monitored-item
        /// recreation complete as one operation. Idempotent: concurrent
        /// dispatches collapse through
        /// <see cref="m_recreateAfterTransferInProgress"/> for the full
        /// recreate lifetime.
        /// </summary>
        private async Task RecoverAfterUnsolicitedTransferAsync()
        {
            uint deadId = Id;
            try
            {
                Logger.SubscriptionUnsolicitedGoodSubscriptionTransferredReceivedAuto(this);

                if (Disposed)
                {
                    return;
                }

                await RecreateWithPublishingQuiescedAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Logger.SubscriptionRecreatedAfterUnsolicitedGood(
                    this,
                    deadId,
                    Id);
            }
            catch (Exception ex)
            {
                Logger.SubscriptionRecoveryAfterUnsolicitedGoodSubscriptionTransferred(
                    ex,
                    this,
                    deadId);
            }
            finally
            {
                Interlocked.Exchange(ref m_recreateAfterTransferInProgress, 0);
            }
        }

        private async ValueTask RecoverAfterSubscriptionTimeoutAsync(CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await ResetToRecreateAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            finally
            {
                Interlocked.Exchange(ref m_recreateAfterTimeoutInProgress, 0);
            }
        }

        private int m_recreateAfterTransferInProgress;
        private int m_creationInProgress;

        /// <summary>
        /// Called when the subscription state changed
        /// </summary>
        /// <param name="state"></param>
        protected virtual void OnSubscriptionStateChanged(SubscriptionState state)
        {
            Logger.SubscriptionState(
                this,
                state);
            FireStateChangedToHandler(state, default);
        }

        /// <inheritdoc/>
        protected override void OnPublishStateChanged(PublishState stateMask)
        {
            base.OnPublishStateChanged(stateMask);
            FireStateChangedToHandler(default, stateMask);
        }

        private void FireStateChangedToHandler(SubscriptionState state,
            PublishState publishStateMask)
        {
            try
            {
                // Fire-and-forget: handler is allowed to block, but we
                // intentionally don't await here because OnSubscriptionStateChanged
                // is invoked from inside StateManagerAsync (under m_stateLock)
                // and OnPublishStateChanged is invoked from the publish dispatch
                // path. Either await would risk a deadlock if the handler
                // re-enters the engine. Handlers that need backpressure
                // should buffer in OnSubscriptionStateChangedAsync and
                // process on a worker.
                Task dispatch = m_handler
                    .OnSubscriptionStateChangedAsync(this, state, publishStateMask)
                    .AsTask();
                if (!dispatch.IsCompleted)
                {
                    // Observe the fault: an unobserved exception from the
                    // fire-and-forget dispatch would otherwise surface on the
                    // finalizer thread.
                    _ = dispatch.ContinueWith(
                        static (t, s) => ((Subscription)s!).Logger
                            .SubscriptionOnSubscriptionStateChangedAsyncHandlerThrew(
                                t.Exception,
                                (Subscription)s!),
                        this,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted |
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else if (dispatch.IsFaulted)
                {
                    Logger.SubscriptionOnSubscriptionStateChangedAsyncHandlerThrew(
                        dispatch.Exception,
                        this);
                }
            }
            catch (Exception ex)
            {
                Logger.SubscriptionOnSubscriptionStateChangedAsyncHandlerThrew(
                    ex,
                    this);
            }
        }

        private async ValueTask<bool> ApplyStateChangesAsync(int consecutiveApplyFailures, bool deferRetries,
            CancellationToken ct)
        {
            await m_stateLock.WaitAsync(ct).ConfigureAwait(false);
            SubscriptionOptions options = Options;
            bool applyFailed = false;
            bool recreateRequired = false;
            try
            {
                if (Interlocked.Exchange(ref m_recreateRequested, 0) != 0)
                {
                    recreateRequired = Created;
                }
                else if (options.Disabled)
                {
                    await DeleteAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    if (!Created)
                    {
                        await CreateAsync(options, ct).ConfigureAwait(false);
                        await RunAfterCreateHookAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await ModifyAsync(options, ct).ConfigureAwait(false);
                    }

                    bool modified = await m_monitoredItems.ApplyChangesAsync(false, false, ct, deferRetries)
                        .ConfigureAwait(false);
                    if (modified)
                    {
                        OnSubscriptionStateChanged(SubscriptionState.Modified);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                applyFailed = true;
                recreateRequired = Created &&
                    ex is ServiceResultException sre &&
                    sre.StatusCode == StatusCodes.BadSubscriptionIdInvalid;
                if (consecutiveApplyFailures == 0)
                {
                    Logger.FailedApplySubscriptionChangesWillRetry(ex);
                }
                else
                {
                    Logger.RetryingSubscriptionChangesFailedAttemptAttempt(ex, consecutiveApplyFailures + 1);
                }
            }
            finally
            {
                m_stateLock.Release();
            }

            if (recreateRequired && !ct.IsCancellationRequested)
            {
                await ResetToRecreateAsync(ct).ConfigureAwait(false);
            }
            return applyFailed;
        }

        /// <summary>
        /// Waits for the retry backoff to elapse or for the state manager to be
        /// signalled, whichever happens first. A consumed signal is restored by
        /// the caller, which signals the state manager after every backoff.
        /// </summary>
        /// <returns><c>true</c> when the state manager was signalled.</returns>
        private async Task<bool> WaitForBackoffOrChangeAsync(TimeSpan backoff, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task changed = m_stateControl.WaitAsync(cts.Token);
            Task elapsed = TimeProvider.Delay(backoff, cts.Token);
            await Task.WhenAny(changed, elapsed).ConfigureAwait(false);
            // Withdraw the losing wait so it cannot consume a later signal.
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return changed.Status == TaskStatus.RanToCompletion;
        }

        /// <summary>
        /// Controls the state changes of the subscriptions and the contained monitored
        /// items.
        /// </summary>
        /// <param name="ct"></param>
        /// <returns></returns>
        private async Task StateManagerAsync(CancellationToken ct)
        {
            OnSubscriptionStateChanged(SubscriptionState.Opened);
            int consecutiveApplyFailures = 0;
            // While set, a new change cut the retry backoff short: the next pass
            // applies only fresh work, and work that already failed waits for
            // retryDue, so a stream of new changes cannot spend its retry budget.
            bool deferRetries = false;
            long retryDue = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await m_stateControl.WaitAsync(ct).ConfigureAwait(false);
                    bool applyFailed = false;
                    bool deferThisPass = deferRetries;
                    await AckQueue.RunWithSessionAvailableAsync(
                        async token => applyFailed = await ApplyStateChangesAsync(consecutiveApplyFailures,
                            deferThisPass, token).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    deferRetries = false;

                    // A per-item change can fail transiently (e.g. a bad status
                    // in a CreateMonitoredItems response while the server is
                    // saturated) without throwing; it then stays queued but is
                    // only retried on the next apply pass. Treat leftover pending
                    // changes like a failure so the retrigger below re-schedules
                    // - and, via the escalating backoff, spaces - the bounded
                    // per-item retries across the transient overload instead of
                    // exhausting them instantly and leaving the item un-created.
                    bool retryNeeded = applyFailed ||
                        (!ct.IsCancellationRequested && m_monitoredItems.HasPendingChanges);

                    if (retryNeeded && !ct.IsCancellationRequested)
                    {
                        // A transient failure (e.g. BadRequestTimeout while the
                        // server is saturated during a connect burst) would
                        // otherwise leave the subscription un-applied until an
                        // unrelated change next signals m_stateControl. Re-trigger
                        // the apply with a bounded, escalating backoff so the
                        // subscription self-heals instead of silently delivering
                        // no notifications.
                        TimeSpan backoff;
                        if (deferThisPass && !applyFailed)
                        {
                            // Only fresh work ran: keep the deadline of the
                            // retries it skipped.
                            // GetElapsedTime scales in floating point, so a
                            // long-expired deadline cannot overflow.
                            backoff = TimeProvider.GetElapsedTime(TimeProvider.GetTimestamp(), retryDue);
                            if (backoff < TimeSpan.Zero)
                            {
                                backoff = TimeSpan.Zero;
                            }
                        }
                        else
                        {
                            consecutiveApplyFailures++;
                            backoff = TimeSpan.FromMilliseconds(Math.Min(
                                kBaseApplyRetryBackoffMs << Math.Min(consecutiveApplyFailures - 1, 5),
                                kMaxApplyRetryBackoffMs));
                            retryDue = TimeProvider.GetTimestamp() +
                                (long)(backoff.TotalSeconds * TimeProvider.TimestampFrequency);
                        }
                        try
                        {
                            if (applyFailed)
                            {
                                await TimeProvider.Delay(backoff, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                // Only per-item work is left (e.g. an item the
                                // server rejected transiently, or one added after
                                // the pass took its snapshot). A new change must
                                // not queue behind that item's backoff: wake as
                                // soon as the state manager is signalled again,
                                // and apply only the new work until the backoff
                                // ends.
                                deferRetries = await WaitForBackoffOrChangeAsync(backoff, ct)
                                    .ConfigureAwait(false) && TimeProvider.GetTimestamp() < retryDue;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        m_stateControl.Set();
                    }
                    else
                    {
                        consecutiveApplyFailures = 0;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }

            // Delete subscription on server on dispose. Serialize with an
            // in-flight explicit recreate so shutdown cannot delete or reset
            // the replacement concurrently.
            await m_stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (Created)
                {
                    // Expiring the remote-delete budget must not cancel local generation
                    // retirement. Wait for the active callback before resetting its state.
                    using CancellationTokenSource cleanup = TimeProvider.CreateCancellationTokenSource(
                        TimeSpan.FromSeconds(5));
                    await ResetMessageGenerationAsync(
                        _ => DeleteCoreAsync(cleanup.Token), _ => default, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                m_stateLock.Release();
            }
        }

        private async ValueTask RunAfterCreateHookAsync(CancellationToken ct)
        {
            Func<CancellationToken, ValueTask>? hook =
                Volatile.Read(ref m_onAfterCreateAsync);
            if (hook == null)
            {
                return;
            }
            try
            {
                await hook(ct).ConfigureAwait(false);
            }
            catch (Exception hookEx)
            {
                Logger.SubscriptionOnAfterCreateAsyncHookThrewPartitionContinues(
                    hookEx,
                    this);
                OnSubscriptionStateChanged(SubscriptionState.Modified);
            }
        }

        /// <summary>
        /// Deletes a subscription on the server, but keeps the subscription in the session.
        /// </summary>
        /// <param name="ct"></param>
        ///
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask DeleteAsync(CancellationToken ct)
        {
            // nothing to do if not created.
            if (!Created)
            {
                Volatile.Write(ref m_intentionallyDeleted, 1);
                AckQueue.Update();
                return;
            }
            uint retiredId = Id;
            await ResetMessageGenerationAsync(DeleteCoreAsync, _ => default, ct).ConfigureAwait(false);

            // Publishing is not quiesced: the generation advanced, so a stale
            // acknowledgement a worker holds in flight is discarded if requeued.
            if (retiredId != 0)
            {
                AckQueue.DropPendingForSubscription(this, retiredId);
            }
        }

        private async ValueTask DeleteCoreAsync(CancellationToken ct)
        {
            try
            {
                // delete the subscription.
                ArrayOf<uint> subscriptionIds = new uint[] { Id };
                DeleteSubscriptionsResponse response = await ReceiveDeleteAsync(subscriptionIds, ct)
                    .ConfigureAwait(false);
                // validate response.
                ClientBase.ValidateResponse(response.Results, subscriptionIds);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, subscriptionIds);

                if (StatusCode.IsBad(response.Results[0]))
                {
                    throw new ServiceResultException(ClientBase.GetResult(
                        response.Results[0], 0, response.DiagnosticInfos,
                        response.ResponseHeader));
                }
            }
            // suppress exception if silent flag is set.
            catch (Exception e)
            {
                Logger.DeletingSubscriptionServerFailed(e);
            }
            Volatile.Write(ref m_intentionallyDeleted, 1);
            OnSubscriptionDeleteCompleted();
            AckQueue.Update();
        }

        private async ValueTask DeleteForRecreateAsync(uint subscriptionId,
            CancellationToken ct)
        {
            ArrayOf<uint> subscriptionIds = new uint[] { subscriptionId };
            DeleteSubscriptionsResponse response = await ReceiveDeleteAsync(subscriptionIds, ct)
                .ConfigureAwait(false);
            ClientBase.ValidateResponse(response.Results, subscriptionIds);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos,
                subscriptionIds);

            StatusCode result = response.Results[0];
            if (StatusCode.IsBad(result) &&
                result != StatusCodes.BadSubscriptionIdInvalid)
            {
                throw new ServiceResultException(ClientBase.GetResult(
                    result, 0, response.DiagnosticInfos,
                    response.ResponseHeader));
            }
            StopKeepAliveTimer();
            OnSubscriptionDeleteCompleted();
        }

        private async ValueTask<DeleteSubscriptionsResponse> ReceiveDeleteAsync(
            ArrayOf<uint> subscriptionIds, CancellationToken ct)
        {
            (DeleteSubscriptionsResponse response, ComplexTypeDeliveryException? error) =
                await SubscriptionServiceDelivery.ReceiveAsync(() =>
                    m_context.SubscriptionServiceSet.DeleteSubscriptionsAsync(null, subscriptionIds, ct))
                    .ConfigureAwait(false);
            if (error != null)
            {
                ReportServiceDeliveryFailure(error);
            }
            return response;
        }

        /// <summary>
        /// Creates a subscription on the server and adds all monitored items.
        /// </summary>
        /// <param name="options"></param>
        /// <param name="ct"></param>
        internal async ValueTask CreateAsync(SubscriptionOptions options, CancellationToken ct)
        {
            Interlocked.Exchange(ref m_creationInProgress, 1);
            try
            {
                // create the subscription.
                AdjustCounts(options, out uint revisedMaxKeepAliveCount, out uint revisedLifetimeCount);

                CreateSubscriptionResponse response;
                ComplexTypeDeliveryException? deliveryError = null;
                try
                {
                    response = await m_context.SubscriptionServiceSet.CreateSubscriptionAsync(null,
                        options.PublishingInterval.TotalMilliseconds, revisedLifetimeCount,
                        revisedMaxKeepAliveCount, options.MaxNotificationsPerPublish,
                        options.PublishingEnabled, options.Priority, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                catch (ComplexTypeDeliveryException ex) when (ex.Response is CreateSubscriptionResponse received)
                {
                    // The server has allocated the subscription. Retrying this call
                    // would orphan its ID and skip the post-create hook for that ID.
                    response = received;
                    deliveryError = ex;
                }
                RememberRequestedSettings(
                    options.PublishingInterval,
                    revisedMaxKeepAliveCount,
                    revisedLifetimeCount,
                    options.Priority,
                    options.MaxNotificationsPerPublish);
                OnSubscriptionUpdateComplete(true, response.SubscriptionId,
                    SaturatingTimeSpan.FromMilliseconds(
                        response.RevisedPublishingInterval, options.PublishingInterval),
                    response.RevisedMaxKeepAliveCount, response.RevisedLifetimeCount,
                    options.Priority, options.MaxNotificationsPerPublish,
                    options.PublishingEnabled, response.ResponseHeader.Timestamp);
                if (deliveryError != null)
                {
                    ReportServiceDeliveryFailure(deliveryError);
                }
            }
            finally
            {
                Interlocked.Exchange(ref m_creationInProgress, 0);
            }
        }

        /// <summary>
        /// Modifies a subscription on the server.
        /// </summary>
        /// <param name="options"></param>
        /// <param name="ct"></param>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask ModifyAsync(SubscriptionOptions options, CancellationToken ct)
        {
            // modify the subscription.
            AdjustCounts(options, out uint revisedMaxKeepAliveCount, out uint revisedLifetimeCount);

            ModifySubscriptionResponse? response = null;
            if (ShouldModifyRequestedSettings(
                    options.PublishingInterval,
                    revisedMaxKeepAliveCount,
                    revisedLifetimeCount,
                    options.Priority,
                    options.MaxNotificationsPerPublish))
            {
                try
                {
                    response = await m_context.SubscriptionServiceSet.ModifySubscriptionAsync(null, Id,
                        options.PublishingInterval.TotalMilliseconds, revisedLifetimeCount,
                        revisedMaxKeepAliveCount, options.MaxNotificationsPerPublish, options.Priority,
                        ct).ConfigureAwait(false);
                }
                catch (ComplexTypeDeliveryException ex) when (ex.Response is ModifySubscriptionResponse received)
                {
                    response = received;
                    ReportServiceDeliveryFailure(ex);
                }

                RememberRequestedSettings(
                    options.PublishingInterval,
                    revisedMaxKeepAliveCount,
                    revisedLifetimeCount,
                    options.Priority,
                    options.MaxNotificationsPerPublish);
            }
            try
            {
                if (options.PublishingEnabled != CurrentPublishingEnabled)
                {
                    await SetPublishingModeAsync(options, ct).ConfigureAwait(false);
                    CurrentPublishingEnabled = options.PublishingEnabled;
                    if (response == null)
                    {
                        OnSubscriptionStateChanged(SubscriptionState.Modified);
                    }
                }
            }
            finally
            {
                // ModifySubscription has already completed even if the separate mode change failed.
                if (response != null)
                {
                    OnSubscriptionUpdateComplete(false, 0,
                        SaturatingTimeSpan.FromMilliseconds(
                            response.RevisedPublishingInterval, options.PublishingInterval),
                        response.RevisedMaxKeepAliveCount, response.RevisedLifetimeCount,
                        options.Priority, options.MaxNotificationsPerPublish, CurrentPublishingEnabled);
                }
            }

            async Task SetPublishingModeAsync(SubscriptionOptions options, CancellationToken ct)
            {
                // modify the subscription.
                ArrayOf<uint> subscriptionIds = new uint[] { Id };
                SetPublishingModeResponse response;
                try
                {
                    response = await m_context.SubscriptionServiceSet.SetPublishingModeAsync(
                        null, options.PublishingEnabled, subscriptionIds, ct).ConfigureAwait(false);
                }
                catch (ComplexTypeDeliveryException ex) when (ex.Response is SetPublishingModeResponse received)
                {
                    response = received;
                    ReportServiceDeliveryFailure(ex);
                }

                // validate response.
                ClientBase.ValidateResponse(response.Results, subscriptionIds);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, subscriptionIds);

                if (StatusCode.IsBad(response.Results[0]))
                {
                    throw new ServiceResultException(
                        ClientBase.GetResult(response.Results[0], 0,
                        response.DiagnosticInfos, response.ResponseHeader));
                }

                Logger.SubscriptionModifiedPublishingNowNew(
                    this,
                    options.PublishingEnabled ? "Enabled" : "Disabled");
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemManagerContext.ReportServiceDeliveryFailure(ComplexTypeDeliveryException error)
        {
            ReportServiceDeliveryFailure(error);
        }

        private void ReportServiceDeliveryFailure(ComplexTypeDeliveryException error)
        {
            Logger.SubscriptionServiceDeliveryFailed(error, Id, error.StatusCode);
            OnSubscriptionStateChanged(SubscriptionState.Error);
        }

        /// <summary>
        /// Update the subscription with the given revised settings.
        /// </summary>
        /// <param name="created"></param>
        /// <param name="subscriptionId"></param>
        /// <param name="revisedPublishingInterval"></param>
        /// <param name="revisedKeepAliveCount"></param>
        /// <param name="revisedLifetimeCount"></param>
        /// <param name="priority"></param>
        /// <param name="maxNotificationsPerPublish"></param>
        /// <param name="publishingEnabled"></param>
        /// <param name="createdAt">The server time of the CreateSubscription
        /// response, or null if unknown.</param>
        internal void OnSubscriptionUpdateComplete(bool created,
            uint subscriptionId, TimeSpan revisedPublishingInterval,
            uint revisedKeepAliveCount, uint revisedLifetimeCount,
            byte priority, uint maxNotificationsPerPublish,
            bool publishingEnabled, DateTimeUtc createdAt = default)
        {
            bool keepAliveSettingsChanged =
                CurrentKeepAliveCount != revisedKeepAliveCount ||
                CurrentPublishingInterval != revisedPublishingInterval;

            if (CurrentPublishingEnabled != publishingEnabled)
            {
                Logger.SubscriptionCreatedPublishingNew(
                    this,
                    publishingEnabled ? "Enabled" : "Disabled");
                CurrentPublishingEnabled = publishingEnabled;
            }

            if (CurrentKeepAliveCount != revisedKeepAliveCount)
            {
                Logger.SubscriptionChangedKeepAliveCountNew(
                    this,
                    revisedKeepAliveCount);

                CurrentKeepAliveCount = revisedKeepAliveCount;
            }

            if (CurrentPublishingInterval != revisedPublishingInterval)
            {
                Logger.SubscriptionChangedPublishingIntervalNew(
                    this,
                    revisedPublishingInterval);
                CurrentPublishingInterval = revisedPublishingInterval;
            }

            if (CurrentMaxNotificationsPerPublish != maxNotificationsPerPublish)
            {
                Logger.SubscriptionChangeMaxNotificationsPerPublishNew(
                    this,
                    maxNotificationsPerPublish);
                CurrentMaxNotificationsPerPublish = maxNotificationsPerPublish;
            }

            if (CurrentLifetimeCount != revisedLifetimeCount)
            {
                Logger.SubscriptionChangedLifetimeCountNew(
                    this,
                    revisedLifetimeCount);
                CurrentLifetimeCount = revisedLifetimeCount;
            }

            if (CurrentPriority != priority)
            {
                Logger.SubscriptionChangedPriorityNew(
                    this,
                    priority);
                CurrentPriority = priority;
            }

            if (created)
            {
                Volatile.Write(ref m_intentionallyDeleted, 0);
                if (Volatile.Read(ref m_lastRequestedSettings) == null)
                {
                    RememberRequestedSettings(
                        revisedPublishingInterval,
                        revisedKeepAliveCount,
                        revisedLifetimeCount,
                        priority,
                        maxNotificationsPerPublish);
                }
                Id = subscriptionId;
                StartKeepAliveTimer();
                NotifyManagerOfCreation(createdAt);
                m_createdEvent.Set();
            }
            else if (keepAliveSettingsChanged)
            {
                StartKeepAliveTimer();
            }

            // Notify all monitored items of the changes
            SubscriptionState state = created ?
                SubscriptionState.Created : SubscriptionState.Modified;
            m_monitoredItems.OnSubscriptionStateChange(state, CurrentPublishingInterval);
            OnSubscriptionStateChanged(state);
        }

        /// <summary>
        /// Delete the subscription.
        /// Ignore errors, always reset all parameter.
        /// </summary>
        private void OnSubscriptionDeleteCompleted()
        {
            Id = 0;
            m_createdEvent.Reset();
            Volatile.Write(ref m_lastRequestedSettings, null);
            CurrentPublishingInterval = TimeSpan.Zero;
            CurrentKeepAliveCount = 0;
            CurrentPublishingEnabled = false;
            CurrentPriority = 0;

            m_deletedItems.Clear();

            // Notify all monitored items of the changes
            foreach (IMonitoredItem item in m_monitoredItems.Items)
            {
                if (item is MonitoredItems.MonitoredItem monitoredItem)
                {
                    monitoredItem.Reset();
                }
            }
            m_monitoredItems.OnSubscriptionStateChange(SubscriptionState.Deleted,
                CurrentPublishingInterval);
            OnSubscriptionStateChanged(SubscriptionState.Deleted);
        }

        /// <summary>
        /// Stop the keep alive timer for the subscription.
        /// </summary>
        private void StopKeepAliveTimer()
        {
            lock (m_keepAliveTimerLock)
            {
                m_keepAliveTimerActive = false;
                m_publishTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Starts a timer to ensure publish requests are sent frequently
        /// enough to detect network interruptions.
        /// </summary>
        private void StartKeepAliveTimer()
        {
            lock (m_keepAliveTimerLock)
            {
                SubscriptionOptions options = Options;
                LastNotificationTimestamp = TimeProvider.GetTimestamp();
                m_keepAliveInterval = SaturatingTimeSpan.Multiply(
                    CurrentPublishingInterval, (double)CurrentKeepAliveCount + 1);
                if (m_keepAliveInterval < s_minKeepAliveTimerInterval)
                {
                    AdjustCounts(options, out uint adjustedKeepAliveCount, out _);
                    m_keepAliveInterval = SaturatingTimeSpan.Multiply(
                        options.PublishingInterval, (double)adjustedKeepAliveCount + 1);
                }
                if (m_keepAliveInterval > s_maxKeepAliveTimerInterval)
                {
                    m_keepAliveInterval = s_maxKeepAliveTimerInterval;
                }
                if (m_keepAliveInterval < s_minKeepAliveTimerInterval)
                {
                    m_keepAliveInterval = s_minKeepAliveTimerInterval;
                }
                m_keepAliveTimerActive = true;
                ScheduleKeepAliveTimerLocked();
            }
        }

        /// <summary>
        /// Schedules the next watchdog check for the remaining threshold time.
        /// </summary>
        private void ScheduleKeepAliveTimerLocked()
        {
            long lastNotificationTimestamp = LastNotificationTimestamp;
            if (lastNotificationTimestamp == 0)
            {
                return;
            }
            TimeSpan threshold = m_keepAliveInterval + s_keepAliveTimerMargin;
            TimeSpan elapsed = TimeProvider.GetElapsedTime(lastNotificationTimestamp);
            TimeSpan dueTime = threshold - elapsed;
            if (dueTime < s_minTimerRecheckInterval)
            {
                dueTime = s_minTimerRecheckInterval;
            }
            if (dueTime > s_maxKeepAliveTimerInterval)
            {
                dueTime = s_maxKeepAliveTimerInterval;
            }
            m_publishTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Checks if a notification has arrived in time.
        /// </summary>
        /// <param name="state"></param>
        private void OnKeepAlive(object? state)
        {
            bool publishingStopped;
            lock (m_keepAliveTimerLock)
            {
                if (!m_keepAliveTimerActive)
                {
                    return;
                }

                publishingStopped = PublishingStopped;
                if (publishingStopped)
                {
                    Interlocked.Increment(ref m_publishLateCount);
                    m_publishTimer.Change(m_keepAliveInterval, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    ScheduleKeepAliveTimerLocked();
                }
            }

            if (publishingStopped)
            {
                OnPublishStateChanged(PublishState.Stopped);
            }
        }

        /// <summary>
        /// Ensures sensible values for the counts.
        /// </summary>
        /// <param name="options"></param>
        /// <param name="keepAliveCount"></param>
        /// <param name="lifetimeCount"></param>
        private void AdjustCounts(SubscriptionOptions options, out uint keepAliveCount,
            out uint lifetimeCount)
        {
            const uint kDefaultKeepAlive = 10;
            const uint kDefaultLifeTime = 1000;

            keepAliveCount = options.KeepAliveCount;
            lifetimeCount = options.LifetimeCount;
            // keep alive count must be at least 1, 10 is a good default.
            if (keepAliveCount == 0)
            {
                Logger.SubscriptionAdjustedKeepAliveCountOldNew(
                    this,
                    keepAliveCount,
                    kDefaultKeepAlive);
                keepAliveCount = kDefaultKeepAlive;
            }

            // ensure the lifetime is sensible given the sampling interval.
            if (options.PublishingInterval > TimeSpan.Zero)
            {
                if (options.MinLifetimeInterval > TimeSpan.Zero &&
                    options.MinLifetimeInterval < m_context.SessionTimeout)
                {
                    Logger.SubscriptionSmallerMinimumLifetimeIntervalCounterMs(
                        this,
                        options.MinLifetimeInterval,
                        m_context.SessionTimeout);
                }

                uint minLifetimeInterval = (uint)options.MinLifetimeInterval.TotalMilliseconds;
                // Only the local lifetime-count divisor is clamped: a
                // sub-millisecond interval truncates to zero here and would
                // divide by zero. The requested interval is sent unchanged, so
                // 0 still asks the server for its fastest supported interval
                // (Part 4 §5.14.3.2).
                uint publishingInterval = Math.Max(
                    1u,
                    (uint)options.PublishingInterval.TotalMilliseconds);
                uint minLifetimeCount = minLifetimeInterval / publishingInterval;
                if (lifetimeCount < minLifetimeCount)
                {
                    lifetimeCount = minLifetimeCount;

                    if (minLifetimeInterval % publishingInterval != 0)
                    {
                        lifetimeCount++;
                    }
                    Logger.SubscriptionAdjustedLifetimeCountValueNew(
                        this,
                        lifetimeCount);
                }

                if (options.PublishingInterval.Multiply(lifetimeCount) < m_context.SessionTimeout)
                {
                    Logger.SubscriptionLifetimeLifeTimeMsConfiguredLess(
                        this,
                        options.PublishingInterval.Multiply(lifetimeCount),
                        m_context.SessionTimeout);
                }
            }
            else if (lifetimeCount == 0)
            {
                // don't know what the sampling interval will be - use something large
                // enough to ensure the user does not experience unexpected drop outs.
                Logger.SubscriptionAdjustedLifetimeCountOldNew(
                    this,
                    lifetimeCount,
                    kDefaultLifeTime);
                lifetimeCount = kDefaultLifeTime;
            }

            // validate spec: lifetimecount shall be at least 3*keepAliveCount
            uint minLifeTimeCount = 3 * keepAliveCount;
            if (lifetimeCount < minLifeTimeCount)
            {
                Logger.SubscriptionAdjustedLifetimeCountOldNew2(
                    this,
                    lifetimeCount,
                    minLifeTimeCount);
                lifetimeCount = minLifeTimeCount;
            }
        }

        private void RememberRequestedSettings(
            TimeSpan publishingInterval,
            uint keepAliveCount,
            uint lifetimeCount,
            byte priority,
            uint maxNotificationsPerPublish)
        {
            Volatile.Write(ref m_lastRequestedSettings, new RequestedSubscriptionSettings(
                publishingInterval,
                keepAliveCount,
                lifetimeCount,
                priority,
                maxNotificationsPerPublish));
        }

        private bool ShouldModifyRequestedSettings(
            TimeSpan publishingInterval,
            uint keepAliveCount,
            uint lifetimeCount,
            byte priority,
            uint maxNotificationsPerPublish)
        {
            return Volatile.Read(ref m_lastRequestedSettings) != new RequestedSubscriptionSettings(
                publishingInterval,
                keepAliveCount,
                lifetimeCount,
                priority,
                maxNotificationsPerPublish);
        }

        private sealed record RequestedSubscriptionSettings(
            TimeSpan PublishingInterval,
            uint KeepAliveCount,
            uint LifetimeCount,
            byte Priority,
            uint MaxNotificationsPerPublish);

        private static readonly TimeSpan s_minKeepAliveTimerInterval = TimeSpan.FromSeconds(1);

        private static readonly TimeSpan s_maxKeepAliveTimerInterval =
            TimeSpan.FromMilliseconds(uint.MaxValue - 1u);

        private static readonly TimeSpan s_keepAliveTimerMargin = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Minimum delay used to recheck a timer callback that ran at or before the threshold.
        /// </summary>
        private static readonly TimeSpan s_minTimerRecheckInterval = TimeSpan.FromMilliseconds(1);
        private const int kBaseApplyRetryBackoffMs = 250;
        private const int kMaxApplyRetryBackoffMs = 5000;
        private TimeSpan m_keepAliveInterval;
        private readonly Lock m_keepAliveTimerLock = new();
        private int m_publishLateCount;
        private int m_recreateRequested;
        private int m_recreateAfterTimeoutInProgress;
        private RequestedSubscriptionSettings? m_lastRequestedSettings;
        private Func<CancellationToken, ValueTask>? m_onAfterCreateAsync;
        private readonly AsyncAutoResetEvent m_stateControl = new();
        private readonly AsyncManualResetEvent m_createdEvent = new();

        private readonly TaskCompletionSource<bool> m_disposeCompletion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        private TaskCompletionSource<bool> m_dispatchReleaseRequested = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly CancellationTokenSource m_cts = new();
        private readonly Task m_stateManagement;
        private readonly SemaphoreSlim m_stateLock = new(1, 1);
        private int m_disposeStarted;
        private readonly List<uint> m_deletedItems = [];
        private readonly ITimer m_publishTimer;
        private bool m_keepAliveTimerActive;
        private readonly IDisposable? m_changeTracking;
        private readonly ISubscriptionNotificationHandler m_handler;
        private readonly ISubscriptionContext m_context;
        private int m_intentionallyDeleted;
        private readonly MonitoredItemManager m_monitoredItems;
        private readonly BackgroundTaskScope m_backgroundWork;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="Subscription"/>.
    /// </summary>
    internal static partial class SubscriptionLog
    {
        [LoggerMessage(EventId = ClientEventIds.Subscription + 43, Level = LogLevel.Warning,
            Message = "{Subscription}: unsolicited Good_SubscriptionTransferred received — auto-recreating on the" +
                " same session (RecoveryPolicy=RecreateOnUnsolicitedTransfer).")]
        public static partial void SubscriptionUnsolicitedGoodSubscriptionTransferredReceivedAuto(
            this ILogger logger,
            Subscription subscription);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 44, Level = LogLevel.Information,
            Message = "{Subscription}: dropped {Count} stale acknowledgement(s) before recovery recreate.")]
        public static partial void SubscriptionDroppedCountStaleAcknowledgementS(
            this ILogger logger,
            Subscription subscription,
            int count);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 45, Level = LogLevel.Information,
            Message = "{Subscription}: recreated after unsolicited Good_SubscriptionTransferred (old" +
                " SubscriptionId={OldId}, new SubscriptionId={NewId}).")]
        public static partial void SubscriptionRecreatedAfterUnsolicitedGood(
            this ILogger logger,
            Subscription subscription,
            uint oldId,
            uint newId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 46, Level = LogLevel.Warning,
            Message = "{Subscription}: recovery after unsolicited Good_SubscriptionTransferred failed (old" +
                " SubscriptionId={OldId}); the subscription stays dark until the next reconnect or manual" +
                " recreate.")]
        public static partial void SubscriptionRecoveryAfterUnsolicitedGoodSubscriptionTransferred(
            this ILogger logger,
            Exception? exception,
            Subscription subscription,
            uint oldId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 47, Level = LogLevel.Information,
            Message = "{Subscription}: {State}.")]
        public static partial void SubscriptionState(
            this ILogger logger,
            Subscription subscription,
            SubscriptionState state);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 48, Level = LogLevel.Warning,
            Message = "{Subscription}: OnSubscriptionStateChangedAsync handler threw.")]
        public static partial void SubscriptionOnSubscriptionStateChangedAsyncHandlerThrew(
            this ILogger logger,
            Exception? exception,
            Subscription subscription);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 49, Level = LogLevel.Warning,
            Message = "{Subscription}: OnAfterCreateAsync hook threw; partition continues but the post-create" +
                " operation did not complete.")]
        public static partial void SubscriptionOnAfterCreateAsyncHookThrewPartitionContinues(
            this ILogger logger,
            Exception? exception,
            Subscription subscription);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 50, Level = LogLevel.Error,
            Message = "Failed to apply subscription changes; will retry.")]
        public static partial void FailedApplySubscriptionChangesWillRetry(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 51, Level = LogLevel.Debug,
            Message = "Retrying subscription changes failed (attempt {Attempt}).")]
        public static partial void RetryingSubscriptionChangesFailedAttemptAttempt(
            this ILogger logger,
            Exception? exception,
            int attempt);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 52, Level = LogLevel.Information,
            Message = "Deleting subscription on server failed.")]
        public static partial void DeletingSubscriptionServerFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 53, Level = LogLevel.Information,
            Message = "{Subscription}: Modified - Publishing is now {New}.")]
        public static partial void SubscriptionModifiedPublishingNowNew(
            this ILogger logger,
            Subscription subscription,
            string @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 54, Level = LogLevel.Information,
            Message = "{Subscription}: Created - Publishing is {New}.")]
        public static partial void SubscriptionCreatedPublishingNew(
            this ILogger logger,
            Subscription subscription,
            string @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 55, Level = LogLevel.Information,
            Message = "{Subscription}: Changed KeepAliveCount to {New}.")]
        public static partial void SubscriptionChangedKeepAliveCountNew(
            this ILogger logger,
            Subscription subscription,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 56, Level = LogLevel.Information,
            Message = "{Subscription}: Changed PublishingInterval to {New}.")]
        public static partial void SubscriptionChangedPublishingIntervalNew(
            this ILogger logger,
            Subscription subscription,
            TimeSpan @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 57, Level = LogLevel.Information,
            Message = "{Subscription}: Change MaxNotificationsPerPublish to {New}.")]
        public static partial void SubscriptionChangeMaxNotificationsPerPublishNew(
            this ILogger logger,
            Subscription subscription,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 58, Level = LogLevel.Information,
            Message = "{Subscription}: Changed LifetimeCount to {New}.")]
        public static partial void SubscriptionChangedLifetimeCountNew(
            this ILogger logger,
            Subscription subscription,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 59, Level = LogLevel.Information,
            Message = "{Subscription}: Changed Priority to {New}.")]
        public static partial void SubscriptionChangedPriorityNew(
            this ILogger logger,
            Subscription subscription,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 60, Level = LogLevel.Information,
            Message = "{Subscription}: Adjusted KeepAliveCount from {Old} to {New}.")]
        public static partial void SubscriptionAdjustedKeepAliveCountOldNew(
            this ILogger logger,
            Subscription subscription,
            uint old,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 61, Level = LogLevel.Warning,
            Message = "{Subscription}: A smaller minimum LifetimeInterval {Counter}ms than session timeout" +
                " {Timeout}ms configured.")]
        public static partial void SubscriptionSmallerMinimumLifetimeIntervalCounterMs(
            this ILogger logger,
            Subscription subscription,
            TimeSpan counter,
            TimeSpan timeout);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 62, Level = LogLevel.Information,
            Message = "{Subscription}: Adjusted LifetimeCount to value={New}.")]
        public static partial void SubscriptionAdjustedLifetimeCountValueNew(
            this ILogger logger,
            Subscription subscription,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 63, Level = LogLevel.Warning,
            Message = "{Subscription}: Lifetime {LifeTime}ms configured is less than session timeout {Timeout}ms.")]
        public static partial void SubscriptionLifetimeLifeTimeMsConfiguredLess(
            this ILogger logger,
            Subscription subscription,
            TimeSpan lifeTime,
            TimeSpan timeout);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 64, Level = LogLevel.Information,
            Message = "{Subscription}: Adjusted LifetimeCount from {Old} to {New}. ")]
        public static partial void SubscriptionAdjustedLifetimeCountOldNew(
            this ILogger logger,
            Subscription subscription,
            uint old,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 65, Level = LogLevel.Information,
            Message = "{Subscription}: Adjusted LifetimeCount from {Old} to {New}.")]
        public static partial void SubscriptionAdjustedLifetimeCountOldNew2(
            this ILogger logger,
            Subscription subscription,
            uint old,
            uint @new);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 66, Level = LogLevel.Information,
            Message = "Subscription {SubscriptionId}: skipped deleting stale id {StaleId} " +
                "because it now belongs to another subscription.")]
        public static partial void SubscriptionSkippedDeleteOfReusedId(
            this ILogger logger,
            uint subscriptionId,
            uint staleId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 67, Level = LogLevel.Error,
            Message = "Subscription {SubscriptionId}: failed to recover the messages the server " +
                "still held after the transfer completed.")]
        public static partial void SubscriptionFailedToRecoverTransferredMessages(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId);

        /// <summary>
        /// Distinguishes a local delivery failure from a failed wire operation.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.ComplexTypeDelivery + 2, Level = LogLevel.Error,
            Message = "Subscription {SubscriptionId}: server responded but local delivery failed: {StatusCode}.")]
        internal static partial void SubscriptionServiceDeliveryFailed(
            this ILogger logger,
            Exception exception,
            uint subscriptionId,
            StatusCode statusCode);
    }
}
