// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Commit/rollback component of the push surface: <c>ApplyChanges</c> and
    /// <c>CancelChanges</c> (OPC 10000-12 §7.10.9), the deferred grace-period apply and channel cut,
    /// and <c>ResetToServerDefaults</c> (§7.10.13). It owns the pending apply and reset tasks and the
    /// rotation collector, schedules work through <see cref="IServerPushContext.RunBackground"/>,
    /// and disposes <see cref="PendingCertificateRotation"/> payloads.
    /// </summary>
    internal sealed class PushConfigurationApplyChanges
    {
        /// <summary>
        /// Creates the commit component over <paramref name="context"/>.
        /// </summary>
        /// <param name="context">The shared push state.</param>
        /// <param name="trustMaterial">Builds and applies the §7.10.9 TrustList effects.</param>
        /// <param name="applications">
        /// The managed application's effects, or <see langword="null"/> for the hosting server.
        /// </param>
        public PushConfigurationApplyChanges(
            IServerPushContext context,
            PushConfigurationTrustMaterial trustMaterial,
            ManagedApplicationPush? applications)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_trustMaterial = trustMaterial ?? throw new ArgumentNullException(nameof(trustMaterial));
            m_applications = applications;
        }

        /// <summary>
        /// The delay between the ApplyChanges response and its channel and session effects.
        /// </summary>
        public TimeSpan GracePeriod { get; set; } = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// The deferred apply chain, completed when the last scheduled apply has run.
        /// </summary>
        /// <remarks>
        /// It does not wait for cuts that were left to an apply still running, so that
        /// shutdown never waits for a Method call. <see cref="DrainPendingApplyChangesAsync"/> does.
        /// </remarks>
        internal Task PendingApplyChangesTask
        {
            get
            {
                lock (m_context.PendingApplyChangesLock)
                {
                    return m_pendingApplyChangesTask;
                }
            }
            set
            {
                // Settable for tests that inject a completed or faulted chain.
                lock (m_context.PendingApplyChangesLock)
                {
                    m_pendingApplyChangesTask = value;
                    m_pendingEffectsTask = value;
                }
            }
        }

        /// <summary>
        /// Waits for the deferred effects of previously committed changes.
        /// </summary>
        public Task DrainPendingApplyChangesAsync(CancellationToken cancellationToken = default)
        {
            Task pending;
            lock (m_context.PendingApplyChangesLock)
            {
                pending = m_pendingEffectsTask;
            }
            return pending.WaitAsync(cancellationToken);
        }

        /// <summary>
        /// Drops the cuts that were left to an apply still running, once the shutdown is
        /// signalled. Shutdown does not wait for that apply, and no channel is cut anymore.
        /// </summary>
        internal void ReleaseDeferredWork()
        {
            var rotations = new List<PendingCertificateRotation>();
            var owned = new List<PendingEffects>();
            lock (m_context.PendingApplyChangesLock)
            {
                TakeDeferredRotations(rotations, owned);
            }
            DisposeRotations(rotations);
            CompleteEffects(owned, null);
        }

        /// <summary>
        /// Awaits completion of any pending deferred <c>ResetToServerDefaults</c>
        /// work scheduled by a recent Method call. Returns immediately when no
        /// reset is in flight. Used by tests and tightly-coupled hosts to
        /// deterministically wait for the reset to run.
        /// </summary>
        internal Task DrainPendingResetAsync(CancellationToken cancellationToken = default)
        {
            Task pending;
            lock (m_context.PendingApplyChangesLock)
            {
                pending = m_pendingResetTask;
            }

            return cancellationToken.CanBeCanceled ? pending.WaitAsync(cancellationToken) : pending;
        }

        /// <summary>
        /// Implements the Optional OPC 10000-12 §7.10.13
        /// <c>ResetToServerDefaults</c> Method: it resets the application
        /// security configuration to its default state. The Method requires an
        /// authenticated SecureChannel and the SecurityAdmin Role, is rejected
        /// while another Session owns an active PushManagement transaction, and
        /// returns its response before the actual reset runs. After the
        /// response, the server advertises the pending shutdown
        /// (<c>ServerState</c> = Shutdown, <c>ShutdownReason</c>,
        /// <c>SecondsTillShutdown</c>), waits the configured grace period so the
        /// Client can receive this response, and then invokes the injected
        /// <see cref="IServerConfigurationResetProvider"/>.
        /// </summary>
        internal async ValueTask<ServiceResult> ResetToServerDefaultsAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            CancellationToken cancellationToken)
        {
            // §7.10.13: authenticated SecureChannel + SecurityAdmin Role.
            await m_context.AuthorizePushMutationAsync(context, requireEncryptedChannel: false, cancellationToken)
                .ConfigureAwait(false);

            if (m_context.Options.ResetProvider == null)
            {
                return StatusCodes.BadNotSupported;
            }

            // A reset invalidates the whole configuration, so it must not race
            // an in-flight PushManagement transaction owned by another Session.
            NodeId sessionId = ServerPushConfiguration.GetSessionId(context);
            try
            {
                m_context.Coordinator.ValidateSessionCanParticipate(sessionId);
            }
            catch (ServiceResultException ex)
            {
                return ex.StatusCode;
            }

            m_context.Logger.ResetToServerDefaultsRequested(sessionId);

            ScheduleDeferredReset();

            // §7.10.13: the response is returned before the reset/shutdown runs.
            return ServiceResult.Good;
        }

        /// <summary>
        /// Advertises the pending shutdown and, after the configured grace
        /// period has elapsed so the <c>ResetToServerDefaults</c> response can
        /// be received, invokes the reset provider. Honors the shutdown
        /// cancellation token so a server shutdown that races the reset
        /// abandons it cleanly. The completion is exposed via
        /// <see cref="DrainPendingResetAsync"/> for deterministic testing.
        /// </summary>
        private void ScheduleDeferredReset()
        {
            IServerConfigurationResetProvider? resetProvider = m_context.Options.ResetProvider;
            if (resetProvider == null)
            {
                return;
            }

            if (!m_context.TryGetShutdownToken(out CancellationToken shutdownToken))
            {
                return;
            }

            TimeSpan delay = m_context.Options.ResetShutdownDelay;
            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            var completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m_context.PendingApplyChangesLock)
            {
                if (!m_pendingResetTask.IsCompleted)
                {
                    return;
                }
                m_pendingResetTask = completion.Task;
            }

            m_context.RunBackground("DeferredResetToServerDefaults", async _ =>
            {
                ServerStatusDataType? previousStatus = null;
                Exception? failure = null;
                var reason = new LocalizedText(
                    "en-US",
                    "The server is resetting to its default configuration. " +
                    "Existing credentials may no longer be valid after the restart.");
                try
                {
                    shutdownToken.ThrowIfCancellationRequested();
                    previousStatus = AdvertisePendingShutdown(delay, reason);
                    await m_context.TimeProvider.Delay(delay, shutdownToken).ConfigureAwait(false);
                    shutdownToken.ThrowIfCancellationRequested();
                    await resetProvider.ResetToServerDefaultsAsync(shutdownToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    if (!shutdownToken.IsCancellationRequested)
                    {
                        m_context.Logger.ResetToServerDefaultsFailed(ex);
                    }
                }
                catch (Exception ex)
                {
                    m_context.Logger.ResetToServerDefaultsFailed(ex);
                    failure = ex;
                }
                finally
                {
                    try
                    {
                        if (previousStatus != null)
                        {
                            m_context.Server.UpdateServerStatus(status =>
                            {
                                if (!shutdownToken.IsCancellationRequested &&
                                    status.Value.State == ServerState.Shutdown &&
                                    status.Value.ShutdownReason == reason)
                                {
                                    UpdateResetStatus(status, previousStatus.State,
                                        previousStatus.SecondsTillShutdown, previousStatus.ShutdownReason);
                                }
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        m_context.Logger.ResetToServerDefaultsFailed(ex);
                        failure = failure == null ? ex : new AggregateException(failure, ex);
                    }

                    if (failure == null)
                    {
                        completion.TrySetResult(null);
                    }
                    else
                    {
                        completion.TrySetException(failure);
                    }
                }
            });
        }

        /// <summary>
        /// Sets <c>ServerState</c> to <see cref="ServerState.Shutdown"/> and
        /// advertises the <c>ShutdownReason</c> and <c>SecondsTillShutdown</c>
        /// per OPC 10000-12 §7.10.13, tolerating a server whose status object is
        /// not available.
        /// </summary>
        private ServerStatusDataType? AdvertisePendingShutdown(TimeSpan delay, LocalizedText reason)
        {
            ServerStatusDataType? previousStatus = null;
            try
            {
                uint secondsTillShutdown = (uint)Math.Ceiling(Math.Max(0, delay.TotalSeconds));

                m_context.Server.UpdateServerStatus(status =>
                {
                    previousStatus = new ServerStatusDataType
                    {
                        State = status.Value.State,
                        ShutdownReason = status.Value.ShutdownReason,
                        SecondsTillShutdown = status.Value.SecondsTillShutdown
                    };
                    UpdateResetStatus(status, ServerState.Shutdown, secondsTillShutdown, reason);
                });
            }
            catch (Exception ex)
            {
                m_context.Logger.FailedToAdvertisePendingShutdown(ex);
            }
            return previousStatus;
        }

        private void UpdateResetStatus(
            ServerStatusValue status,
            ServerState state,
            uint secondsTillShutdown,
            LocalizedText reason)
        {
            status.Value.State = state;
            status.Value.ShutdownReason = reason;
            status.Value.SecondsTillShutdown = secondsTillShutdown;

            ServerStatusState? variable = status.Variable;
            if (variable != null)
            {
                variable.State?.Value = state;
                variable.ShutdownReason?.Value = reason;
                variable.SecondsTillShutdown?.Value = secondsTillShutdown;
                variable.ClearChangeMasks(m_context.Server.DefaultSystemContext, true);
            }
        }

        /// <summary>
        /// Commits the active PushManagement transaction (OPC UA Part 12
        /// §7.10.2). Runs every staged certificate/TrustList operation's
        /// commit in request order (reverse-compensating on failure),
        /// updates <c>TransactionDiagnostics</c>, and — once the commit
        /// succeeds — schedules the post-response SecureChannel
        /// renegotiation for every rotated certificate (§7.10.9).
        /// </summary>
        internal async ValueTask<ServiceResult> ApplyChangesAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            CancellationToken cancellationToken)
        {
            // §7.10.9: ApplyChanges requires an authenticated SecureChannel.
            await m_context.AuthorizePushMutationAsync(context, requireEncryptedChannel: false, cancellationToken)
                .ConfigureAwait(false);

            NodeId sessionId = ServerPushConfiguration.GetSessionId(context);

            // A fresh collector for this call alone, flowed to
            // RegisterPendingRotation via the ambient async call chain
            // (see m_activeRotationCollector) rather than a shared field:
            // a concurrent/duplicate ApplyChanges call that finds no
            // active transaction owned by its Session short-circuits
            // through the coordinator without ever running a commit, so
            // it always observes its OWN empty collector and can never
            // drain or dispose the rotations produced by this call.
            var rotations = new List<PendingCertificateRotation>();

            // An apply-local collector for the exact certificate groups and
            // TrustLists this call commits, filled by the coordinator while
            // this Session still owns the transaction. This is the §7.10.9
            // counterpart of the rotation collector above: it must never be
            // re-derived from a fresh coordinator snapshot after ApplyChanges
            // returns, because ownership is released before the coordinator
            // returns and another Session may already have staged a new
            // transaction whose (uncommitted) targets a snapshot would report.
            var committedEffects = new PushConfigurationApplyEffects();
            ServiceResult result;
            bool keepRotations = false;
            bool scheduled = false;
            BeginApply();
            using var applyScope = new ApplyScope(() =>
            {
                if (!scheduled)
                {
                    EndApply();
                }
            });
            using var rotationScope = new NodeManagerAmbientScope<RotationCollector>(
                m_activeRotationCollector, new RotationCollector(rotations));
            try
            {
                if (m_context.Options.PushAuthorization is IPushConfigurationCompletion completion)
                {
                    if (m_context.Coordinator is not IPushConfigurationTransactionCompletion transactionalCompletion)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadNotSupported,
                            "The selected push coordinator cannot serialize device security completion.");
                    }
                    result = await transactionalCompletion.ApplyChangesAsync(
                        sessionId,
                        committedEffects,
                        new PushConfigurationOperation
                        {
                            CommitAsync = ct => completion.CompleteAsync(context, ct).AsTask()
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    result = await m_context.Coordinator
                        .ApplyChangesAsync(sessionId, committedEffects, cancellationToken)
                        .ConfigureAwait(false);
                }
                keepRotations = ServiceResult.IsGood(result);
            }
            finally
            {
                lock (m_context.PendingApplyChangesLock)
                {
                    rotationScope.Dispose();
                }
                if (!keepRotations)
                {
                    DisposeRotations(rotations);
                }
            }

            m_context.UpdateTransactionDiagnostics(context);

            if (!keepRotations)
            {
                return result;
            }

            // §7.10.9: identify the TrustLists whose committed changes must
            // force affected SecureChannels to renegotiate (application/HTTPS
            // groups) or invalidate certificate-based user identities (user
            // token group). Only TrustLists actually committed by THIS
            // transaction are considered - taken from the apply-local
            // collector, not a fresh coordinator snapshot that may already
            // represent another Session's active transaction - so unaffected
            // channels/Sessions are never disturbed.
            List<TrustListChangeEffect> trustListEffects =
                m_trustMaterial.BuildTrustListEffects(committedEffects.TrustLists);

            if (rotations.Count > 0 ||
                trustListEffects.Count > 0 ||
                (m_applications != null && committedEffects.CertificateGroups.Count > 0))
            {
                // Schedule the deferred apply: wait a short grace period for
                // the method response to be flushed, then re-sync the
                // certificate manager from disk (for rotations), force-close
                // every SecureChannel that was negotiated against the rotated
                // certificate(s), force channels with a now-untrusted peer
                // certificate to renegotiate, and close Sessions whose
                // certificate user identity is no longer valid. The
                // completion handle is exposed via DrainPendingApplyChangesAsync
                // so tests and hosts can deterministically await the effects
                // rather than racing the delay.
                scheduled = true;
                ScheduleDeferredApplyChanges(
                    rotations, trustListEffects, committedEffects.CertificateGroups);
            }

            // OPC 10000-12 §7.8.3: a committed TrustList change updates the
            // TrustList's LastUpdateTime synchronously here (even when no
            // deferred §7.10.9 effects are scheduled), so refresh the alarm
            // values now. A certificate rotation additionally re-evaluates
            // once the deferred reload has completed.
            try
            {
                CertificateAlarmScheduler alarms = m_context.AlarmScheduler;
                alarms.UpdateAndEvaluate(context, emitEvents: alarms.IsActive);
            }
            catch (Exception alarmEx)
            {
                m_context.Logger.CertificateAlarmReevaluationAfterCommitFailed(alarmEx);
            }

            return StatusCodes.Good;
        }

        /// <summary>
        /// Cancels (discards, without applying) the active PushManagement
        /// transaction owned by the calling Session (OPC UA Part 12
        /// §7.10.2/§7.10.11).
        /// </summary>
        internal async ValueTask<ServiceResult> CancelChangesAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            CancellationToken cancellationToken)
        {
            // §7.10.2/§7.10.11: CancelChanges requires an authenticated
            // SecureChannel.
            await m_context.AuthorizePushMutationAsync(context, requireEncryptedChannel: false, cancellationToken)
                .ConfigureAwait(false);

            NodeId sessionId = ServerPushConfiguration.GetSessionId(context);
            ServiceResult result = m_context.Coordinator.CancelChanges(sessionId);
            m_context.UpdateTransactionDiagnostics(context);
            return result;
        }

        /// <summary>
        /// Records that <paramref name="oldCertificateWithKey"/> was replaced or removed by a
        /// just-committed operation, in the collector flowed by the running ApplyChanges call.
        /// </summary>
        /// <remarks>
        /// This is deliberately NOT a single shared/global collection: a
        /// concurrent or duplicate <c>ApplyChanges</c> call that finds no
        /// active transaction (and so short-circuits with
        /// <see cref="StatusCodes.BadNothingToDo"/> without running any
        /// commit) never sees, and can therefore never drain or dispose,
        /// the rotations produced by another call's still-running
        /// successful commit.
        /// </remarks>
        internal void RegisterPendingRotation(NodeId certificateType, Certificate oldCertificateWithKey)
        {
            lock (m_context.PendingApplyChangesLock)
            {
                List<PendingCertificateRotation>? collector =
                    NodeManagerAmbientScope<RotationCollector>.GetValue(m_activeRotationCollector).Rotations;
                if (collector == null)
                {
                    return;
                }

                using var rotationCopy = Certificate.FromRawData(oldCertificateWithKey.RawData);
                collector.Add(new PendingCertificateRotation
                {
                    OldCertificate = rotationCopy.AddRef(),
                    CertificateType = certificateType
                });
            }
        }

        /// <summary>
        /// Schedules the post-response fan-out for both the server
        /// certificate rotation channel-cuts and the §7.10.9 TrustList
        /// effects, and ends the ApplyChanges call. Chains onto any
        /// already-running deferred apply so concurrent calls to
        /// <see cref="ApplyChangesAsync"/> run sequentially.
        /// </summary>
        private void ScheduleDeferredApplyChanges(
            List<PendingCertificateRotation> rotations,
            List<TrustListChangeEffect> trustListEffects,
            ArrayOf<NodeId> certificateGroups)
        {
            var effects = new PendingEffects();
            // This apply and the earlier ones whose cuts it takes over.
            var owned = new List<PendingEffects> { effects };
            if (!m_context.TryGetShutdownToken(out CancellationToken shutdownToken))
            {
                lock (m_context.PendingApplyChangesLock)
                {
                    m_runningApplies--;
                    TakeDeferredRotations(rotations, owned);
                }
                // Shutdown already signalled or the surface is being disposed:
                // skip the post-response effects entirely (they would only run
                // against listeners/managers being torn down) and release the
                // captured rotations so nothing leaks.
                DisposeRotations(rotations);
                CompleteEffects(owned, null);
                return;
            }

            var completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            Task previous;
            lock (m_context.PendingApplyChangesLock)
            {
                previous = m_pendingApplyChangesTask;
                m_pendingApplyChangesTask = completion.Task;
                // The effects can complete first, when a shutdown drops the cuts
                // this apply left to a later one while it still runs itself.
                m_pendingEffectsTask = Task.WhenAll(completion.Task, effects.Completion.Task);
                // In the same step, so that an earlier cut always sees this
                // apply either as running or as scheduled.
                m_runningApplies--;
            }

            bool accepted = m_context.RunBackground("DeferredApplyChanges", async _ =>
            {
                Exception? failure = null;
                try
                {
                    // Wait for any earlier deferred apply to finish to
                    // preserve ordering.
                    if (previous != null)
                    {
                        try
                        {
                            await previous.ConfigureAwait(false);
                        }
                        catch
                        {
                            // Errors on the previous task are already
                            // logged; do not propagate to the new one.
                        }
                    }

                    lock (m_context.PendingApplyChangesLock)
                    {
                        TakeDeferredRotations(rotations, owned);
                    }

                    TimeSpan gracePeriod = GracePeriod;
                    if (gracePeriod < TimeSpan.Zero)
                    {
                        gracePeriod = TimeSpan.Zero;
                    }

                    m_context.Logger.ApplyChangesScheduled(gracePeriod.TotalMilliseconds);

                    // Give the client a chance to receive the
                    // ApplyChanges response before cutting its channel.
                    // OPC UA Part 12 §7.10.9 requires the response is
                    // returned first; without a transport-level
                    // "response flushed" hook this grace period is the
                    // pragmatic compromise. The grace period itself is
                    // configurable via ApplyChangesGracePeriod so hosts
                    // running over high-latency links can tune it.
                    // TODO: implement a transport-level
                    // "response-flushed" callback so this can be
                    // deterministic without relying on a fixed delay.
                    try
                    {
                        await m_context.TimeProvider.Delay(gracePeriod, shutdownToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Server shutting down during the grace period: skip
                        // the post-response effects entirely so they never run
                        // against listeners/managers that are about to be
                        // disposed. The finally below releases the rotations.
                        return;
                    }

                    if (shutdownToken.IsCancellationRequested)
                    {
                        return;
                    }

                    m_context.Logger.ApplyChangesRunning();

                    if (m_applications != null)
                    {
                        await m_applications.ApplyChangesAsync(rotations, certificateGroups, trustListEffects)
                            .ConfigureAwait(false);
                        m_context.Logger.ApplyChangesCompleted(0);
                        return;
                    }

                    IReadOnlyList<ITransportListener> listeners =
                        (m_context.Server as ITransportListenerRegistryProvider)?.TransportListeners ?? [];

                    int totalCut = await CutChannelsOfReplacedCertificatesAsync(
                        rotations, owned, listeners, completion.Task).ConfigureAwait(false);

                    m_context.Logger.ApplyChangesCompleted(totalCut);

                    // §7.10.9 TrustList effects: force channels whose peer
                    // certificate is no longer trusted to renegotiate and
                    // close Sessions (plus Subscriptions) whose certificate
                    // user identity is no longer valid. Unaffected channels
                    // and Sessions are left untouched.
                    if (trustListEffects.Count > 0)
                    {
                        // The push TrustList writes certificates and CRLs
                        // directly to the stores, so the certificate manager
                        // must be told the trust material changed: dropping
                        // its cached validation cores (including the
                        // validated-certificate fast path) BEFORE the effect
                        // re-validation below guarantees the sweep observes
                        // the committed stores rather than a stale snapshot.
                        // The staged operations do not record whether
                        // certificates or CRLs changed, so both flags are
                        // raised conservatively.
                        m_trustMaterial.NotifyTrustMaterialChanged(trustListEffects);

                        // Deliberately not cancellable: the committed change's
                        // post-response effects must run to completion once
                        // started (shutdown is handled by the checks above).
                        await m_trustMaterial.ApplyTrustListEffectsAsync(
                                trustListEffects,
                                listeners,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    // OPC 10000-12 §7.8.3: the committed certificate/TrustList
                    // change may clear (or raise) the CertificateExpired /
                    // TrustListOutOfDate alarms, so re-evaluate now that the new
                    // certificate has been reloaded from disk.
                    ReevaluateCertificateAlarms();
                }
                catch (Exception ex)
                {
                    m_context.Logger.ApplyChangesUpdateFailed(ex);
                    failure = ex;
                }
                finally
                {
                    DisposeRotations(rotations);
                    // Set before the chain continues: the apply that took over
                    // the cuts reports it.
                    effects.Failure = failure;
                    if (failure == null)
                    {
                        completion.TrySetResult(null);
                    }
                    else
                    {
                        completion.TrySetException(failure);
                    }
                    CompleteEffects(owned, failure);
                }
            });
            if (!accepted)
            {
                // Disposed since the token was read.
                _ = ReleaseRejectedApplyAsync(previous, completion, rotations, owned);
            }
        }

        /// <summary>
        /// Completes a scheduled apply that never runs because the push surface was disposed.
        /// Like a worker it waits for the earlier applies, which can still leave cuts to it.
        /// </summary>
        private async Task ReleaseRejectedApplyAsync(
            Task previous,
            TaskCompletionSource<object?> completion,
            List<PendingCertificateRotation> rotations,
            List<PendingEffects> owned)
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch
            {
                // The earlier apply logged and reported its error.
            }

            lock (m_context.PendingApplyChangesLock)
            {
                TakeDeferredRotations(rotations, owned);
            }
            DisposeRotations(rotations);
            completion.TrySetResult(null);
            CompleteEffects(owned, null);
        }

        /// <summary>
        /// Updates certificate and trust alarms after the managed registry and runtime effects complete.
        /// </summary>
        internal void ReevaluateCertificateAlarms()
        {
            try
            {
                CertificateAlarmScheduler alarms = m_context.AlarmScheduler;
                alarms.UpdateAndEvaluate(m_context.SystemContext, emitEvents: alarms.IsActive);
            }
            catch (Exception alarmEx)
            {
                m_context.Logger.CertificateAlarmReevaluationFailed(alarmEx);
            }
        }

        /// <summary>
        /// Reloads the application certificates and closes the SecureChannels that were
        /// negotiated against a replaced one. Returns the number of closed channels.
        /// </summary>
        /// <remarks>
        /// While a later apply is running, the registry may show certificates that the apply
        /// rolls back, and the client still needs its channel to receive the response. The
        /// cut is therefore left to that apply, and is evaluated again when one started
        /// in the meantime. It does not lock out an apply: the restart of an HTTPS host
        /// waits for the requests in flight, which may include that ApplyChanges call.
        /// </remarks>
        private async Task<int> CutChannelsOfReplacedCertificatesAsync(
            List<PendingCertificateRotation> rotations,
            List<PendingEffects> owned,
            IReadOnlyList<ITransportListener> listeners,
            Task ownTask)
        {
            int totalCut = 0;
            while (rotations.Count > 0 && !TryDeferToLaterApply(rotations, owned, ownTask, out long generation))
            {
                ApplicationConfiguration configuration = m_context.Configuration;
                if (configuration.CertificateManager != null)
                {
                    // Deliberately not cancellable: a rotation that has begun
                    // must finish updating the configuration, otherwise the
                    // server is left advertising a certificate it no longer has.
                    await configuration.CertificateManager.UpdateAsync(
                            configuration.SecurityConfiguration,
                            configuration.ApplicationUri,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }

                // The listeners select the channels by certificate and decide
                // which of them are affected, so one call per certificate is enough.
                var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (PendingCertificateRotation rotation in rotations)
                {
                    if (rotation.OldCertificate == null || !handled.Add(rotation.OldCertificate.Thumbprint))
                    {
                        continue;
                    }

                    foreach (ITransportListener listener in listeners)
                    {
                        if (listener is not ITransportListenerCertificateRotation rotator)
                        {
                            continue;
                        }
                        if (HasApplyStartedSince(generation))
                        {
                            break;
                        }

                        try
                        {
                            IReadOnlyList<string> closed = await rotator
                                .CloseChannelsForCertificateAsync(rotation.OldCertificate, CancellationToken.None)
                                .ConfigureAwait(false);
                            totalCut += closed.Count;
                        }
                        catch (Exception ex)
                        {
                            m_context.Logger.ListenerFailedToCloseChannels(
                                ex, listener.ListenerId, rotation.CertificateType);
                        }
                    }
                }

                if (!HasApplyStartedSince(generation))
                {
                    break;
                }
            }
            return totalCut;
        }

        /// <summary>
        /// Leaves the rotations to a later apply that is running or scheduled, if there is one.
        /// Otherwise returns the generation to detect an apply that starts during the cut.
        /// During a shutdown the caller keeps and releases them: no later apply cuts channels.
        /// </summary>
        private bool TryDeferToLaterApply(
            List<PendingCertificateRotation> rotations,
            List<PendingEffects> owned,
            Task ownTask,
            out long generation)
        {
            lock (m_context.PendingApplyChangesLock)
            {
                generation = m_applyGeneration;
                if (m_runningApplies == 0 && ReferenceEquals(m_pendingApplyChangesTask, ownTask))
                {
                    return false;
                }
                // Checked under the lock: a shutdown signalled after this finds the
                // rotations in the deferred list.
                if (!m_context.TryGetShutdownToken(out _))
                {
                    return true;
                }
                m_deferredRotations.AddRange(rotations);
                rotations.Clear();
                m_deferredEffects.AddRange(owned);
                owned.Clear();
                return true;
            }
        }

        private bool HasApplyStartedSince(long generation)
        {
            lock (m_context.PendingApplyChangesLock)
            {
                return m_applyGeneration != generation;
            }
        }

        /// <summary>
        /// Marks an ApplyChanges call as running, before it commits anything.
        /// </summary>
        private void BeginApply()
        {
            lock (m_context.PendingApplyChangesLock)
            {
                m_runningApplies++;
                m_applyGeneration++;
            }
        }

        /// <summary>
        /// Ends an ApplyChanges call that scheduled no effects of its own.
        /// </summary>
        /// <remarks>
        /// Its response needs a grace period too when an earlier apply can still close
        /// channels. An empty apply is then scheduled, which the pending cuts are left to.
        /// </remarks>
        private void EndApply()
        {
            lock (m_context.PendingApplyChangesLock)
            {
                bool cutsPending = m_applications == null &&
                    (m_deferredRotations.Count > 0 || !m_pendingApplyChangesTask.IsCompleted);
                if (m_runningApplies > 1 || !cutsPending)
                {
                    m_runningApplies--;
                    return;
                }
            }
            // Counts as running until the empty apply is scheduled.
            ScheduleDeferredApplyChanges([], [], []);
        }

        /// <summary>
        /// Moves the rotations that an earlier cut left behind to <paramref name="rotations"/>,
        /// and the applies waiting for them to <paramref name="owned"/>.
        /// Called with the pending-apply lock held.
        /// </summary>
        private void TakeDeferredRotations(
            List<PendingCertificateRotation> rotations,
            List<PendingEffects> owned)
        {
            rotations.InsertRange(0, m_deferredRotations);
            m_deferredRotations.Clear();
            owned.AddRange(m_deferredEffects);
            m_deferredEffects.Clear();
        }

        /// <summary>
        /// Reports the effects of the applies as complete. An apply that failed itself
        /// reports its own error rather than that of the apply that took over its cuts.
        /// </summary>
        private static void CompleteEffects(List<PendingEffects> owned, Exception? failure)
        {
            foreach (PendingEffects effects in owned)
            {
                Exception? error = effects.Failure ?? failure;
                if (error == null)
                {
                    effects.Completion.TrySetResult(null);
                }
                else
                {
                    effects.Completion.TrySetException(error);
                }
            }
            owned.Clear();
        }

        /// <summary>
        /// Disposes the captured old-certificate references of every pending
        /// rotation, tolerating a <see langword="null"/> reference.
        /// </summary>
        private static void DisposeRotations(List<PendingCertificateRotation> rotations)
        {
            foreach (PendingCertificateRotation rotation in rotations)
            {
                rotation.OldCertificate?.Dispose();
            }
            rotations.Clear();
        }

        private readonly IServerPushContext m_context;
        private readonly PushConfigurationTrustMaterial m_trustMaterial;
        private readonly ManagedApplicationPush? m_applications;

        /// <summary>
        /// The rotations whose channel cut was left to a later apply. Like the
        /// fields below, guarded by <see cref="IServerPushContext.PendingApplyChangesLock"/>.
        /// </summary>
        private readonly List<PendingCertificateRotation> m_deferredRotations = [];
        private readonly List<PendingEffects> m_deferredEffects = [];
        private int m_runningApplies;
        private long m_applyGeneration;
        private Task m_pendingApplyChangesTask = Task.CompletedTask;
        private Task m_pendingEffectsTask = Task.CompletedTask;
        private Task m_pendingResetTask = Task.CompletedTask;

        /// <summary>The revocable rotation collector for the current apply callback.</summary>
        // Ambient (keep): staged push commit closures run inside ApplyChanges through the public, pluggable
        // IPushConfigurationTransactionCoordinator, whose commit delegate takes no collector.
        private readonly AsyncLocal<NodeManagerAmbientScope<RotationCollector>?> m_activeRotationCollector = new();

        /// <summary>
        /// Carries the certificate references collected by an active apply callback.
        /// </summary>
        /// <param name="Rotations">The callback's collection, or null when no scope is active.</param>
        private readonly record struct RotationCollector(List<PendingCertificateRotation>? Rotations);

        /// <summary>
        /// Completes when all effects of a deferred apply have run, also those
        /// that were left to a later apply.
        /// </summary>
        private sealed class PendingEffects
        {
            public TaskCompletionSource<object?> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Exception? Failure { get; set; }
        }

        /// <summary>
        /// Runs an action when an ApplyChanges call ends.
        /// </summary>
        private sealed class ApplyScope(Action end) : IDisposable
        {
            public void Dispose()
            {
                end();
            }
        }
    }

    /// <summary>
    /// Captured payload for a single certificate-group rotation
    /// scheduled by <see cref="PushConfigurationApplyChanges.ApplyChangesAsync"/>. The deferred apply
    /// task owns the contained <see cref="Certificate"/> reference
    /// and disposes it once the channel-cut completes.
    /// </summary>
    internal sealed class PendingCertificateRotation
    {
        public Certificate? OldCertificate { get; set; }
        public NodeId CertificateType { get; set; }
    }
}
