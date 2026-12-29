// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Integrates client-session recovery with shared channel management.
    /// </summary>
    public partial class Session :
        IReconnectParticipant,
        IRecreateAwareReconnectParticipant,
        IChannelRecoveryParticipant
    {
        /// <summary>
        /// Stable participant identifier used by
        /// <see cref="IClientChannelManager"/> for diagnostics. Set
        /// during construction.
        /// </summary>
        /// <remarks>
        /// The <c>"Session-"</c> prefix is significant: the channel
        /// manager strips the suffix when emitting the bounded
        /// <c>participant</c> metric tag, so the metric stays at
        /// per-kind cardinality (one series per "Session", "Client",
        /// …) instead of accumulating one permanent series per session
        /// instance. The full per-instance identifier is preserved on
        /// distributed-trace Activity tags and structured channel-manager
        /// logs so individual sessions remain correlatable.
        /// </remarks>
        public string ParticipantId { get; } = "Session-" + Guid.NewGuid().ToString("N");

        /// <inheritdoc/>
        string IReconnectParticipant.Id => ParticipantId;

        /// <inheritdoc/>
        ConfiguredEndpoint IReconnectParticipant.Endpoint => ConfiguredEndpoint;

        /// <inheritdoc/>
        IRetryBudget? IReconnectParticipant.CreateReconnectBudget(TimeProvider timeProvider)
        {
            if (!Volatile.Read(ref m_boundChannelReconnect))
            {
                return null;
            }
            double sessionTimeout = SessionTimeout;
            if (sessionTimeout <= 0 || double.IsInfinity(sessionTimeout) || double.IsNaN(sessionTimeout))
            {
                sessionTimeout = m_requestedChannelSessionTimeout;
            }
            return new RetryBudget(
                ManagedSessionOptions.ResolveChannelReconnectTimeout(
                    m_channelReconnectTimeout,
                    KeepAliveInterval,
                    sessionTimeout,
                    OperationTimeout),
                timeProvider);
        }

        /// <summary>
        /// Enables the managed-session recovery bound and its requested-timeout fallback.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        internal void ConfigureChannelReconnectTimeout(TimeSpan? timeout, uint requestedSessionTimeout)
        {
            if (!ManagedSessionOptions.IsValidChannelReconnectTimeout(timeout))
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }
            m_channelReconnectTimeout = timeout;
            m_requestedChannelSessionTimeout = requestedSessionTimeout;
            Volatile.Write(ref m_boundChannelReconnect, true);
        }

        /// <summary>
        /// The managed channel currently bound to this session, or
        /// <c>null</c> if the session was constructed against a raw
        /// <see cref="ITransportChannel"/> without a channel manager.
        /// </summary>
        public IManagedTransportChannel? ManagedChannel => Volatile.Read(ref m_managedChannel);

        /// <summary>
        /// The channel manager that owns this session's managed
        /// channel, or <c>null</c> if the session was constructed
        /// against a raw channel.
        /// </summary>
        public IClientChannelManager? ChannelManager => ManagedChannel?.Manager ?? Volatile.Read(ref m_channelManager);

        /// <summary>
        /// Whether scoped channel recovery or its subscription restoration is still active.
        /// </summary>
        internal bool ChannelRecoveryInProgress
        {
            get
            {
                IManagedTransportChannel? channel = ManagedChannel;
                ChannelRecoveryOwner? recovery = Volatile.Read(ref m_channelRecoveryOwner);
                return (recovery != null &&
                    ReferenceEquals(recovery.Channel, channel) &&
                    channel?.State is not (ChannelState.Closed or ChannelState.Faulted)) ||
                    (channel is ManagedTransportChannelLease lease && lease.Entry.RecoveryInProgress);
            }
        }

        /// <summary>
        /// Internal hook used by <see cref="CreateAsync(IClientChannelManager,
        /// ApplicationConfiguration, ConfiguredEndpoint, bool, bool, string,
        /// uint, IUserIdentity, ArrayOf{string}, ISubscriptionEngineFactory,
        /// TimeProvider, ISecurityPolicyRegistry, CancellationToken)"/>
        /// to bind a freshly constructed Session to its managed channel
        /// while the channel-manager participant factory is running.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        internal void BindManagedChannel(
            IClientChannelManager manager,
            IManagedTransportChannel channel)
        {
            if (manager == null)
            {
                throw new ArgumentNullException(nameof(manager));
            }
            if (channel == null)
            {
                throw new ArgumentNullException(nameof(channel));
            }
            Volatile.Write(ref m_channelManager, manager);
            Volatile.Write(ref m_managedChannel, channel);
        }

        private void BindReconnectedChannel(ITransportChannel channel)
        {
            if (channel is IManagedTransportChannel managed)
            {
                BindManagedChannel(managed.Manager, managed);
            }
            else
            {
                Volatile.Write(ref m_channelManager, null);
                Volatile.Write(ref m_managedChannel, null);
            }
            ChannelRecoveryOwner? recovery = Volatile.Read(ref m_channelRecoveryOwner);
            if (recovery != null && !ReferenceEquals(recovery.Channel, ManagedChannel))
            {
                Interlocked.CompareExchange(ref m_channelRecoveryOwner, null, recovery);
            }
        }

        /// <inheritdoc/>
        ValueTask<ParticipantReconnectResult> IReconnectParticipant.OnReconnectAsync(
            IManagedTransportChannel channel,
            int reconnectAttempt,
            CancellationToken ct)
        {
            return ReconnectParticipantAsync(channel, reconnectAttempt, null, ct);
        }

        /// <inheritdoc/>
        async ValueTask<ParticipantReconnectResult> IChannelRecoveryParticipant.OnReconnectAsync(
            IManagedTransportChannel channel,
            ITransportChannel recoveryChannel,
            int reconnectAttempt,
            CancellationToken ct)
        {
            var recovery = new ChannelRecoveryOwner(channel);
            using var client = new RecoverySessionClient(this, recoveryChannel);
            ParticipantReconnectResult result = await ReconnectParticipantAsync(
                channel, reconnectAttempt, client, ct, recovery).ConfigureAwait(false);
            if (result == ParticipantReconnectResult.FatalForParticipant)
            {
                Interlocked.CompareExchange(ref m_channelRecoveryOwner, null, recovery);
            }
            return result;
        }

        private async ValueTask<ParticipantReconnectResult> ReconnectParticipantAsync(
            IManagedTransportChannel channel,
            int reconnectAttempt,
            SessionClient? recoveryClient,
            CancellationToken ct,
            ChannelRecoveryOwner? owner = null)
        {
            if (reconnectAttempt < 0)
            {
                ChannelRecoveryOwner? recovery = Volatile.Read(ref m_channelRecoveryOwner);
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(ManagedChannel, channel))
                {
                    return ParticipantReconnectResult.FatalForParticipant;
                }
                if (recovery != null && ReferenceEquals(recovery.Channel, channel))
                {
                    Interlocked.CompareExchange(ref m_channelRecoveryOwner, null, recovery);
                }
                // Final shutdown notification from the manager — the
                // channel is going away. Stop the keep-alive timer so
                // the session doesn't keep probing a dead transport.
                try
                {
                    await StopKeepAliveTimerAsync().ConfigureAwait(false);
                }
                catch
                {
                    // best effort
                }
                return ParticipantReconnectResult.Reactivated;
            }

            return await RunChannelRecoveryAsync(
                channel,
                token => ReactivateParticipantAsync(channel, recoveryClient, token),
                ownsLease: owner != null,
                ct,
                owner).ConfigureAwait(false);
        }

        private async ValueTask<ParticipantReconnectResult> ReactivateParticipantAsync(
            IManagedTransportChannel channel,
            SessionClient? recoveryClient,
            CancellationToken ct)
        {
            if (RequiresSessionRecreation(recoveryClient?.TransportChannel ?? channel))
            {
                return ParticipantReconnectResult.RequiresSessionRecreate;
            }

            // An identity update or subscription transfer may hold the
            // reconnect lock while its request waits for this channel to
            // become Ready, which needs this callback to return first.
            // Interrupt it (it fails with BadSecureChannelClosed and can be
            // retried) instead of deadlocking on the lock. Operations queued
            // on the lock behind it are interrupted as they take it, until the
            // reconnect below has finished with the lock.
            BeginReconnectLockInterruption();
            try
            {
                await ReconnectCoreAsync(
                    connection: null, channel, budget: null, ct, recoveryClient)
                    .ConfigureAwait(false);
                return ParticipantReconnectResult.Reactivated;
            }
            catch (ServiceResultException sre) when (
                sre.StatusCode == StatusCodes.BadApplicationSignatureInvalid ||
                sre.StatusCode == StatusCodes.BadSecurityChecksFailed ||
                sre.StatusCode == StatusCodes.BadIdentityChangeNotSupported ||
                sre.StatusCode == StatusCodes.BadSecureChannelIdInvalid ||
                sre.StatusCode == StatusCodes.BadSessionIdInvalid ||
                sre.StatusCode == StatusCodes.BadSessionClosed ||
                sre.StatusCode == StatusCodes.BadSessionNotActivated)
            {
                m_logger.SessionSessionIdServerSideSessionLost(
                    sre,
                    SessionId);
                return ParticipantReconnectResult.RequiresSessionRecreate;
            }
            catch (ServiceResultException sre) when (
                sre.StatusCode == StatusCodes.BadIdentityTokenRejected ||
                sre.StatusCode == StatusCodes.BadIdentityTokenInvalid ||
                sre.StatusCode == StatusCodes.BadUserAccessDenied ||
                sre.StatusCode == StatusCodes.BadCertificateUntrusted ||
                sre.StatusCode == StatusCodes.BadCertificateInvalid ||
                sre.StatusCode == StatusCodes.BadCertificateUriInvalid)
            {
                m_logger.SessionSessionIdFatalParticipantErrorDuring(
                    sre,
                    SessionId);
                return ParticipantReconnectResult.FatalForParticipant;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.SessionSessionIdTransientReactivationFailure(
                    ex,
                    SessionId);
                return ParticipantReconnectResult.TransientFailure;
            }
            finally
            {
                EndReconnectLockInterruption();
            }
        }

        /// <summary>
        /// Determines whether the Session must be recreated rather than
        /// reactivated on the new channel because an Anonymous identity is used
        /// with a Sign-only SecureChannel. OPC 10000-4 §5.7.3.1 states: "If an
        /// Anonymous UserIdentityToken is used, then ActivateSession over a new
        /// SecureChannel shall fail if the SecureChannel is using Sign." The
        /// Session therefore cannot be transferred to the new channel and must be
        /// recreated with a fresh CreateSession/ActivateSession exchange.
        /// </summary>
        private bool RequiresAnonymousSignSessionRecreation()
        {
            return (m_identity?.TokenType ?? UserTokenType.Anonymous) == UserTokenType.Anonymous &&
                m_endpoint.Description.SecurityMode == MessageSecurityMode.Sign;
        }

        private bool RequiresSessionRecreation(ITransportChannel channel)
        {
            return RequiresAnonymousSignSessionRecreation() ||
                HasSessionClientCertificateChanged(channel.ClientChannelCertificate);
        }

        /// <summary>
        /// Compares the exact certificate, not just its key, with the certificate bound to the session.
        /// </summary>
        private bool HasSessionClientCertificateChanged(ReadOnlySpan<byte> certificate)
        {
            ByteString sessionClientCertificate;
            lock (m_lock)
            {
                sessionClientCertificate = m_sessionClientCertificate;
            }

            // A client certificate on the new channel that differs from the one
            // bound to the Session means the ApplicationInstanceCertificate was
            // rotated. OPC 10000-4 §5.7.3.1 requires the Server to verify that the
            // Certificate used to create the new SecureChannel is the same as the
            // one used for the original SecureChannel; a rotated certificate would
            // make ActivateSession transfer fail (Bad_SecurityChecksFailed), so the
            // Session must be recreated instead of reactivated.
            return !sessionClientCertificate.IsEmpty &&
                !certificate.IsEmpty &&
                !sessionClientCertificate.Span.SequenceEqual(certificate);
        }

        async ValueTask IRecreateAwareReconnectParticipant.RecreateAsync(CancellationToken ct)
        {
            await RecreateInPlaceCoreAsync(
                endpoint: null, connection: null, ManagedChannel, budget: null, ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        async ValueTask IChannelRecoveryParticipant.RecreateAsync(
            IManagedTransportChannel channel,
            ITransportChannel recoveryChannel,
            CancellationToken ct)
        {
            using var client = new RecoverySessionClient(this, recoveryChannel);
            await RunChannelRecoveryAsync(
                channel,
                async token =>
                {
                    await RecreateInPlaceCoreAsync(
                        endpoint: null, connection: null, channel, budget: null, token, recoveryClient: client)
                        .ConfigureAwait(false);
                    return ParticipantReconnectResult.Reactivated;
                },
                ownsLease: true,
                ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the channel manager last recovered the channel without reactivating
        /// this session on it, because the session was switching to another Server.
        /// </summary>
        internal bool ChannelReactivationSkipped => Volatile.Read(ref m_channelReactivationSkipped);

        /// <summary>
        /// Runs a recovery callback of the channel manager so that a switch to another
        /// Server can abandon it with <see cref="AbandonChannelRecoveryAsync"/>.
        /// </summary>
        /// <remarks>
        /// An abandoned callback reports success: the channel is fine for the other sessions
        /// that share it, and a failure would make the manager reconnect it for them again.
        /// The same holds for a callback of a lease this session has left. Such a callback must
        /// not touch the session, which is bound to another channel by now.
        /// </remarks>
        /// <param name="channel">The channel being recovered.</param>
        /// <param name="recover">The recovery to run.</param>
        /// <param name="ownsLease">
        /// Whether <paramref name="channel"/> is the lease of this session and not a recovery view.
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <param name="owner">The recovery that owns the session once the callback is admitted.</param>
        private async ValueTask<ParticipantReconnectResult> RunChannelRecoveryAsync(
            IManagedTransportChannel channel,
            Func<CancellationToken, ValueTask<ParticipantReconnectResult>> recover,
            bool ownsLease,
            CancellationToken ct,
            ChannelRecoveryOwner? owner = null)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var callback = new ChannelRecoveryCallback(cancellation);
            lock (m_channelRecoveryLock)
            {
                if (ReferenceEquals(m_abandonedRecoveryChannel, channel))
                {
                    Volatile.Write(ref m_channelReactivationSkipped, true);
                    return ParticipantReconnectResult.Reactivated;
                }
                if (ownsLease && !ReferenceEquals(ManagedChannel, channel))
                {
                    return ParticipantReconnectResult.Reactivated;
                }
                if (owner != null)
                {
                    Volatile.Write(ref m_channelRecoveryOwner, owner);
                }
                m_channelRecoveryCallbacks.Add(callback);
            }
            ParticipantReconnectResult result = ParticipantReconnectResult.Reactivated;
            bool abandoned = false;
            try
            {
                result = await recover(cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                callback.Abandoned && !ct.IsCancellationRequested && exception is not OutOfMemoryException)
            {
                // The switch that abandoned the callback replaces its outcome.
            }
            finally
            {
                lock (m_channelRecoveryLock)
                {
                    abandoned = callback.Abandoned && !ct.IsCancellationRequested;
                    if (abandoned)
                    {
                        // Before the switch goes on, which resets this once it succeeded.
                        Volatile.Write(ref m_channelReactivationSkipped, true);
                    }
                    m_channelRecoveryCallbacks.Remove(callback);
                }
                callback.Completed.TrySetResult(true);
            }
            return abandoned ? ParticipantReconnectResult.Reactivated : result;
        }

        /// <summary>
        /// Records that the session is active on the channel it is bound to now. Callbacks of
        /// the channel it left are recognized by their lease from here on.
        /// </summary>
        /// <param name="endsAbandonment">
        /// Whether the caller abandoned the recovery of the previous channel. A recovery that is
        /// itself being abandoned must keep out the callbacks the switch waiting for it keeps out.
        /// </param>
        private void CompleteChannelSwitch(bool endsAbandonment)
        {
            lock (m_channelRecoveryLock)
            {
                if (endsAbandonment)
                {
                    m_abandonedRecoveryChannel = null;
                }
                Volatile.Write(ref m_channelReactivationSkipped, false);
            }
        }

        /// <summary>
        /// Cancels the recovery callbacks of this session, waits until they no longer change
        /// it and keeps new ones for <paramref name="channel"/>, the one being left, out until
        /// the result is disposed. The recovery of other sessions on the channel continues.
        /// </summary>
        private async Task<IDisposable> AbandonChannelRecoveryAsync(
            IManagedTransportChannel? channel,
            CancellationToken ct)
        {
            ChannelRecoveryCallback[] callbacks;
            lock (m_channelRecoveryLock)
            {
                m_abandonedRecoveryChannel = channel;
                callbacks = [.. m_channelRecoveryCallbacks];
                foreach (ChannelRecoveryCallback callback in callbacks)
                {
                    callback.Abandoned = true;
                }
            }
            var abandonment = new ChannelRecoveryAbandonment(this);
            try
            {
                foreach (ChannelRecoveryCallback callback in callbacks)
                {
                    try
                    {
                        await callback.Cancellation.CancelAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The callback finished in the meantime.
                    }
                    await callback.Completed.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return abandonment;
            }
            catch
            {
                abandonment.Dispose();
                throw;
            }
        }

        private sealed class ChannelRecoveryCallback(CancellationTokenSource cancellation)
        {
            public CancellationTokenSource Cancellation { get; } = cancellation;

            public TaskCompletionSource<bool> Completed { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public volatile bool Abandoned;
        }

        private sealed class ChannelRecoveryAbandonment(Session owner) : IDisposable
        {
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_disposed, 1) == 0)
                {
                    lock (owner.m_channelRecoveryLock)
                    {
                        owner.m_abandonedRecoveryChannel = null;
                    }
                }
            }

            private int m_disposed;
        }

        /// <inheritdoc/>
        async ValueTask IChannelRecoveryParticipant.CompleteRecoveryAsync(CancellationToken ct)
        {
            ChannelRecoveryOwner? recovery = Volatile.Read(ref m_channelRecoveryOwner);
            if (ManagedChannel is { } channel)
            {
                // A switch to another Server has to wait for this as well: a restoration still
                // running for the previous session would settle the one the switch leaves pending.
                await RunChannelRecoveryAsync(
                    channel,
                    async token =>
                    {
                        await CompleteAsync(token).ConfigureAwait(false);
                        return ParticipantReconnectResult.Reactivated;
                    },
                    ownsLease: true,
                    ct).ConfigureAwait(false);
            }
            Interlocked.CompareExchange(ref m_channelRecoveryOwner, null, recovery);

            Task CompleteAsync(CancellationToken token)
            {
                if (Volatile.Read(ref m_subscriptionRecoveryDeferrals) != 0 &&
                    m_pendingSubscriptionRecovery != null &&
                    m_managedChannel is ManagedTransportChannelLease lease)
                {
                    m_deferredRecoveryDeadline = lease.Entry.RecoveryDeadline;
                }
                return CompleteSessionRecoveryAsync(token);
            }
        }

        private sealed class RecoverySessionClient : SessionClientBatched
        {
            public RecoverySessionClient(Session owner, ITransportChannel channel)
                : base(channel, owner.m_telemetry)
            {
                m_owner = owner;
                OperationLimits.MaxNodesPerRead = owner.OperationLimits.MaxNodesPerRead;
            }

            protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults)
            {
                m_owner.UpdateRequestHeader(request, useDefaults);
            }

            protected override void Dispose(bool disposing)
            {
                ReleaseChannel();
                base.Dispose(disposing);
            }

            private readonly Session m_owner;
        }

        private sealed record PendingSubscriptionRecovery(NodeId PreviousSessionId, bool ReusedSession);

        /// <summary>
        /// A session this client replaced on another channel, still allocated on its Server.
        /// </summary>
        private sealed record RetiredServerSession(
            NodeId SessionId,
            NodeId AuthenticationToken,
            ITransportChannel Channel);

        /// <summary>
        /// Closes <paramref name="retired"/> once no subscription recovery is pending, so
        /// subscriptions can still be transferred from it.
        /// </summary>
        private async Task RetireAfterSubscriptionRecoveryAsync(
            RetiredServerSession retired,
            CancellationToken ct)
        {
            RetiredServerSession? replaced = Interlocked.Exchange(ref m_retiredSession, retired);
            if (replaced != null)
            {
                await RetireServerSessionAsync(replaced, disposeChannel: true, ct).ConfigureAwait(false);
            }
            if (m_pendingSubscriptionRecovery == null)
            {
                await RetirePendingServerSessionAsync(ct).ConfigureAwait(false);
            }
        }

        private async Task RetirePendingServerSessionAsync(CancellationToken ct = default)
        {
            RetiredServerSession? retired = Interlocked.Exchange(ref m_retiredSession, null);
            if (retired != null)
            {
                await RetireServerSessionAsync(retired, disposeChannel: true, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Closes <paramref name="retired"/>, unless the channel it is bound to is being
        /// recovered or its recovery starts before the response: the request would wait for a
        /// Server that may be gone, so the session is left to time out there. For the same
        /// reason the wait ends shortly after <paramref name="ct"/> is cancelled, before or
        /// while the request is sent.
        /// </summary>
        private async Task RetireServerSessionAsync(
            RetiredServerSession retired,
            bool disposeChannel,
            CancellationToken ct)
        {
            using var stopWaiting = new CancellationTokenSource();
            using CancellationTokenRegistration cancelled = ct.Register(
                static state => ((CancellationTokenSource)state!).CancelAfter(s_cancelledOpenCloseTimeout),
                stopWaiting);
            if (retired.Channel is not ManagedTransportChannelLease lease)
            {
                await CloseServerSessionAsync(retired, disposeChannel, stopWaiting.Token).ConfigureAwait(false);
                return;
            }

            void OnStateChanged(IManagedTransportChannel channel, ChannelStateChange change)
            {
                if (change.NewState != ChannelState.Ready)
                {
                    try
                    {
                        // Not on this thread, which belongs to the channel manager.
                        stopWaiting.CancelAfter(TimeSpan.Zero);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The request completed in the meantime.
                    }
                }
            }

            // Subscribed before the check, so a recovery that starts in between is not missed.
            lease.StateChanged += OnStateChanged;
            try
            {
                if (!lease.Entry.RecoveryInProgress)
                {
                    await CloseServerSessionAsync(retired, disposeChannel: false, stopWaiting.Token)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                lease.StateChanged -= OnStateChanged;
                if (disposeChannel)
                {
                    await CloseRetainedChannelAsync(lease).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Sends CloseSession for <paramref name="retired"/> on the channel it is bound to
        /// and deletes its subscriptions there.
        /// </summary>
        private async Task CloseServerSessionAsync(
            RetiredServerSession retired,
            bool disposeChannel,
            CancellationToken ct = default)
        {
            try
            {
                var request = new CloseSessionRequest
                {
                    RequestHeader = new RequestHeader
                    {
                        AuthenticationToken = retired.AuthenticationToken,
                        RequestHandle = NewRequestHandle(),
                        Timestamp = DateTime.UtcNow,
                        TimeoutHint = (uint)GetCloseRequestTimeout(m_keepAliveInterval)
                    },
                    DeleteSubscriptions = true
                };
                using CancellationTokenSource timeout =
                    CreateCloseRequestCancellationTokenSource(m_keepAliveInterval, ct);
                await retired.Channel.SendRequestAsync(request, timeout.Token).ConfigureAwait(false);
                m_logger.SessionRetiredPreviousSession(retired.SessionId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.CleanupCloseSessionAsyncCloseChannelAsyncRaisedException(ex);
            }
            finally
            {
                if (disposeChannel)
                {
                    await CloseRetainedChannelAsync(retired.Channel).ConfigureAwait(false);
                }
            }
        }

        private async Task CloseRetainedChannelAsync(ITransportChannel channel)
        {
            try
            {
                if (channel is not IManagedTransportChannel)
                {
                    await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.CleanupCloseSessionAsyncCloseChannelAsyncRaisedException(ex);
            }
            finally
            {
                channel.Dispose();
            }
        }

        /// <summary>
        /// Identity fences completion from an earlier recovery on the same lease.
        /// </summary>
        /// <param name="Channel"></param>
        private sealed record ChannelRecoveryOwner(IManagedTransportChannel Channel);

        /// <summary>
        /// Defers callback-dependent restoration to the outer session owner's completion phase.
        /// </summary>
        internal IDisposable DeferSubscriptionRecovery()
        {
            Interlocked.Increment(ref m_subscriptionRecoveryDeferrals);
            return new SubscriptionRecoveryDeferral(this);
        }

        private sealed class SubscriptionRecoveryDeferral(Session owner) : IDisposable
        {
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner.m_subscriptionRecoveryDeferrals);
                }
            }

            private int m_disposed;
        }

        private async ValueTask ReconnectManagedChannelAsync(
            IClientChannelManager manager,
            IManagedTransportChannel channel,
            IRetryBudget? budget,
            CancellationToken ct,
            ITransportWaitingConnection? connection = null)
        {
            await RunManagedChannelReconnectAsync(manager, channel, budget, connection, ct).ConfigureAwait(false);
            if (ChannelReactivationSkipped)
            {
                // Joined a recovery that began while a switch to another Server kept this
                // session out, so the channel is ready but the session is not active on it.
                await RunManagedChannelReconnectAsync(manager, channel, budget, connection: null, ct)
                    .ConfigureAwait(false);
            }
        }

        private static async ValueTask RunManagedChannelReconnectAsync(
            IClientChannelManager manager,
            IManagedTransportChannel channel,
            IRetryBudget? budget,
            ITransportWaitingConnection? connection,
            CancellationToken ct)
        {
            if (connection != null)
            {
                if (channel is ManagedTransportChannelLease lease)
                {
                    await lease.ReconnectAsync(connection, budget, ct).ConfigureAwait(false);
                }
                else
                {
                    await channel.ReconnectAsync(connection, ct).ConfigureAwait(false);
                }
            }
            else if (budget == null)
            {
                await manager.ReconnectAsync(channel, ct).ConfigureAwait(false);
            }
            else
            {
#if NET8_0_OR_GREATER
                await manager.ReconnectAsync(channel, budget, ct).ConfigureAwait(false);
#else
                if (manager is ClientChannelManager clientChannelManager)
                {
                    await clientChannelManager.ReconnectAsync(channel, budget, ct).ConfigureAwait(false);
                }
                else
                {
                    await manager.ReconnectAsync(channel, ct).ConfigureAwait(false);
                }
#endif
            }
            if (channel.State is ChannelState.Closed or ChannelState.Faulted)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecureChannelClosed, "Channel reconnect did not complete successfully.");
            }
        }

        private IClientChannelManager? m_channelManager;
        private IManagedTransportChannel? m_managedChannel;
        private PendingSubscriptionRecovery? m_pendingSubscriptionRecovery;
        private RetiredServerSession? m_retiredSession;

        /// <summary>
        /// Single-flight gate for <see cref="CompleteSessionRecoveryAsync"/>: the
        /// channel manager and the managed session can both complete the same
        /// pending recovery and must not recreate the subscriptions twice.
        /// </summary>
        // CA2213: never allocates a wait handle, so there is nothing to release;
        // disposing it would fault a completion racing with session teardown.
#pragma warning disable CA2213
        private readonly SemaphoreSlim m_subscriptionRecoveryGate = new(1, 1);
#pragma warning restore CA2213
        private ReconnectDeadline? m_deferredRecoveryDeadline;

        /// <summary>
        /// Cancellation of the operation that currently holds the reconnect
        /// lock across service calls; see <see cref="EnterReconnectLockHolder"/>.
        /// </summary>
        private CancellationTokenSource? m_reconnectLockHolder;

        /// <summary>
        /// Number of channel-manager reconnects of this session that wait for
        /// the reconnect lock; while non-zero, every operation that takes the
        /// lock is interrupted; see <see cref="BeginReconnectLockInterruption"/>.
        /// </summary>
        private int m_reconnectLockInterrupts;
        private int m_subscriptionRecoveryDeferrals;
        private ChannelRecoveryOwner? m_channelRecoveryOwner;
        private readonly Lock m_channelRecoveryLock = new();
        private readonly List<ChannelRecoveryCallback> m_channelRecoveryCallbacks = [];

        /// <summary>
        /// The channel a switch to another Server is leaving. Switches run one at a time.
        /// </summary>
        private IManagedTransportChannel? m_abandonedRecoveryChannel;
        private bool m_channelReactivationSkipped;
        private bool m_boundChannelReconnect;
        private TimeSpan? m_channelReconnectTimeout;
        private uint m_requestedChannelSessionTimeout;

        /// <summary>
        /// Creates a new <see cref="Session"/> bound to a centrally
        /// managed <see cref="IClientChannelManager"/>. Multiple
        /// sessions targeting the same endpoint will share the
        /// underlying transport channel; channel reconnect is
        /// coordinated centrally by the manager and is transparent to
        /// the caller.
        /// </summary>
        /// <param name="manager">The channel manager.</param>
        /// <param name="configuration">The client application configuration.</param>
        /// <param name="endpoint">The configured endpoint to connect to.</param>
        /// <param name="updateBeforeConnect">When <c>true</c>, refresh the
        /// endpoint description from the server before creating the
        /// channel.</param>
        /// <param name="checkDomain">When <c>true</c>, validate the server
        /// certificate domain matches the endpoint URL.</param>
        /// <param name="sessionName">The session name.</param>
        /// <param name="sessionTimeout">Session timeout in milliseconds.</param>
        /// <param name="identity">Optional user identity (defaults to
        /// anonymous).</param>
        /// <param name="preferredLocales">Preferred locales.</param>
        /// <param name="engineFactory">Optional subscription engine
        /// factory (defaults to the classic engine).</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/>.</param>
        /// <param name="securityPolicies">Optional security policy registry. When
        /// <c>null</c>, <see cref="SecurityPolicies.Default"/> is used.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The opened session.</returns>
        /// <exception cref="ArgumentNullException">A required argument is
        /// <c>null</c>.</exception>
        public static async Task<Session> CreateAsync(
            IClientChannelManager manager,
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect = true,
            bool checkDomain = false,
            string sessionName = "Session",
            uint sessionTimeout = 60000,
            IUserIdentity? identity = null,
            ArrayOf<string> preferredLocales = default,
            ISubscriptionEngineFactory? engineFactory = null,
            TimeProvider? timeProvider = null,
            ISecurityPolicyRegistry? securityPolicies = null,
            CancellationToken ct = default)
        {
            if (manager == null)
            {
                throw new ArgumentNullException(nameof(manager));
            }
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            // Refresh endpoint description from server if requested.
            // The channel manager does not perform discovery on its
            // own, so we do it here before key computation/channel
            // acquisition.
            ServiceMessageContext probeContext = configuration.CreateMessageContext();
            if (updateBeforeConnect)
            {
                await endpoint
                    .UpdateFromServerAsync(configuration, probeContext.Telemetry, ct)
                    .ConfigureAwait(false);
            }

            MessageSecurityRules.ThrowIfMismatch(
                endpoint.Description.SecurityMode,
                endpoint.Description.SecurityPolicyUri);

            // Load the client instance certificate up-front so the
            // manager can incorporate its thumbprint into the
            // ChannelKey and so the channel can be opened with a
            // matching cert if security is enabled.
            string secPolicy = endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
            if (secPolicy != SecurityPolicies.None)
            {
                using CertificateEntry clientEntry = await LoadInstanceCertificateEntryAsync(
                    configuration, secPolicy, probeContext.Telemetry, useCertificateRegistry: true, ct)
                    .ConfigureAwait(false);
#pragma warning disable CA2000 // ownership of the chain transfers to the channel manager, which disposes it
                manager.UpdateClientCertificate(
                    clientEntry.Certificate.AddRef(),
                    configuration.SecurityConfiguration.SendCertificateChain
                        ? BuildTransportChain(clientEntry)
                        : null);
#pragma warning restore CA2000
            }

            Session? session = null;
            IManagedTransportChannel? managedChannel = null;
            try
            {
                managedChannel = await manager.GetAsync(
                    endpoint,
                    channel =>
                    {
                        session = new Session(
                            channel,
                            configuration,
                            endpoint,
                            channel.MessageContext,
                            engineFactory,
                            timeProvider,
                            securityPolicies);
                        session.BindManagedChannel(manager, channel);
                        return session;
                    },
                    reverseConnection: null,
                    ct)
                    .ConfigureAwait(false);

                Session activeSession = session
                    ?? throw new InvalidOperationException("Participant factory did not create a session.");
                UserIdentity? tempIdentity = identity == null ? new UserIdentity() : null;
                try
                {
                    await activeSession
                        .OpenAsync(
                            sessionName,
                            sessionTimeout,
                            identity ?? tempIdentity!,
                            preferredLocales,
                            checkDomain,
                            ct)
                        .ConfigureAwait(false);
                }
                finally
                {
                    tempIdentity = null;
                }
                return activeSession;
            }
            catch
            {
                if (session != null)
                {
                    session.Dispose();
                }
                else
                {
                    managedChannel?.Dispose();
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="Session"/>.
    /// </summary>
    internal static partial class SessionLog
    {
        [LoggerMessage(EventId = ClientEventIds.Session + 0, Level = LogLevel.Information,
            Message = "Session {SessionId}: server-side session lost during reactivation; scheduling recreate.")]
        public static partial void SessionSessionIdServerSideSessionLost(
            this ILogger logger,
            Exception? exception,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 1, Level = LogLevel.Warning,
            Message = "Session {SessionId}: fatal participant error during reactivation.")]
        public static partial void SessionSessionIdFatalParticipantErrorDuring(
            this ILogger logger,
            Exception? exception,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 2, Level = LogLevel.Warning,
            Message = "Session {SessionId}: transient reactivation failure.")]
        public static partial void SessionSessionIdTransientReactivationFailure(
            this ILogger logger,
            Exception? exception,
            NodeId? sessionId);
    }
}
