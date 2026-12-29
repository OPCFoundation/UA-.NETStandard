// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Moves subscriptions from the session that owns them, or from the abandoned set, to
    /// another session.
    /// </summary>
    /// <remarks>
    /// Locking: owns no lock and no state. A transfer reserves its source and commits or rolls
    /// back under the gate of the <see cref="SubscriptionRegistry"/>; the monitored items are
    /// prepared without it, while the registered transfer keeps the requests that would
    /// interfere waiting.
    /// </remarks>
    internal sealed class TransferCoordinator
    {
        /// <summary>
        /// Creates the coordinator.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="registry">The subscriptions and publish queues.</param>
        /// <param name="statusMessages">The status messages of the sessions.</param>
        /// <param name="createPublishQueue">Creates the publish queue of a session.</param>
        /// <param name="raiseTransferred">Reports a subscription that has a new owner.</param>
        /// <param name="logger">The logger.</param>
        public TransferCoordinator(
            IServerInternal server,
            SubscriptionRegistry registry,
            SessionStatusMessageQueues statusMessages,
            Func<ISession, SessionPublishQueue> createPublishQueue,
            Action<ISubscription> raiseTransferred,
            ILogger logger)
        {
            m_server = server;
            m_registry = registry;
            m_statusMessages = statusMessages;
            m_createPublishQueue = createPublishQueue;
            m_raiseTransferred = raiseTransferred;
            m_logger = logger;
        }

        /// <summary>
        /// Attaches a group of subscriptions to the session of the request.
        /// </summary>
        /// <exception cref="ServiceResultException">The session is closing.</exception>
        public async ValueTask<TransferSubscriptionsResponse> TransferAsync(
            OperationContext context,
            ArrayOf<uint> subscriptionIds,
            bool sendInitialValues,
            CancellationToken cancellationToken)
        {
            if (context.Session.IsClosing)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }

            var results = new List<TransferResult>();
            var diagnosticInfos = new List<DiagnosticInfo>();

            m_logger.TransferSubscriptionsToSessionIdSessionIdCount(
                context.Session.Id,
                subscriptionIds.Count,
                sendInitialValues);

            for (int ii = 0; ii < subscriptionIds.Count; ii++)
            {
                var result = new TransferResult();
                DiagnosticInfo? diagnosticInfo = null;
                try
                {
                    result.StatusCode = await TransferAsync(
                        context,
                        subscriptionIds[ii],
                        sendInitialValues,
                        result,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    result.StatusCode = e is ServiceResultException serviceResultException
                        ? serviceResultException.StatusCode
                        : StatusCodes.BadUnexpectedError;
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfo = new DiagnosticInfo(
                            e,
                            context.DiagnosticsMask,
                            false,
                            context.StringTable,
                            m_logger);
                    }
                }

                results.Add(result);
                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    diagnosticInfos.Add(diagnosticInfo!);
                }
            }

            for (int i = 0; i < results.Count; i++)
            {
                m_server.ReportAuditTransferSubscriptionEvent(
                    context.AuditEntryId,
                    context.Session,
                    results[i].StatusCode,
                    m_logger);
            }
            return new TransferSubscriptionsResponse
            {
                Results = results,
                DiagnosticInfos = diagnosticInfos
            };
        }

        /// <summary>
        /// Attaches one subscription to the session of the request.
        /// </summary>
        /// <returns>Good, or the status code the transfer is rejected with.</returns>
        private async ValueTask<StatusCode> TransferAsync(
            OperationContext context,
            uint subscriptionId,
            bool sendInitialValues,
            TransferResult result,
            CancellationToken cancellationToken)
        {
            if (!m_registry.TryGet(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                return StatusCodes.BadSubscriptionIdInvalid;
            }

            subscription.UpdateDiagnostics(diagnostics => diagnostics.TransferRequestCount++);

            // Phase 1, under the registry gate: validate and reserve the source. A transfer
            // of the same subscription that is still in flight completes first, so this one
            // sees its outcome.
            Reservation? reservation;
            await m_registry.EnterAfterTransfersAsync(
                (id, _) => id == subscriptionId,
                cancellationToken).ConfigureAwait(false);
            try
            {
                StatusCode rejected = ReserveNoLock(context, subscription, out reservation);
                if (reservation == null)
                {
                    return rejected;
                }
            }
            finally
            {
                m_registry.Exit();
            }

            int monitoredItemCount;
            try
            {
                Subscription.PreparedSessionTransfer? prepared = null;
                try
                {
                    // Phase 2, without the registry gate: the reservation keeps the
                    // subscription from expiring or being transferred again, and closing
                    // either session or deleting the subscription waits for the transfer to
                    // end, so the publish sweep and unrelated requests are not stalled by a
                    // slow monitored item transfer.
                    prepared = await subscription
                        .PrepareSessionTransferAsync(
                            context,
                            reservation.OwnerSession,
                            sendInitialValues,
                            cancellationToken)
                        .ConfigureAwait(false);

                    // Phase 3, under the registry gate.
                    await CommitAsync(context, reservation, prepared).ConfigureAwait(false);
                }
                catch (Exception transferError)
                {
                    await RollbackAsync(context, reservation, prepared, transferError).ConfigureAwait(false);
                    throw;
                }

                // everything that needs the subscription comes first: an observer can delete it, or
                // close one of the sessions. Requests of others wait until all observers were told.
                monitoredItemCount = CompleteTransferred(context, reservation, result);
                using (m_registry.EnterNotification(reservation.Transfer))
                {
                    // raise subscription event.
                    m_raiseTransferred(subscription);
                    await prepared.NotifyCommittedAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                m_registry.EndTransfer(reservation.Transfer);
            }

            if (reservation.OwnerSession != null)
            {
                // also when the request was cancelled meanwhile, as by an observer that closed the session.
                await NotifySourceSessionAsync(
                    reservation.OwnerSession,
                    subscription,
                    monitoredItemCount).ConfigureAwait(false);
            }

            m_logger.TransferredSubscriptionIdSubscriptionIdToSessionId(subscription.Id, context.Session.Id);
            return StatusCodes.Good;
        }

        /// <summary>
        /// Counts a committed transfer and fills in its result.
        /// </summary>
        /// <returns>The number of monitored items that moved with the subscription.</returns>
        private static int CompleteTransferred(
            OperationContext context,
            Reservation reservation,
            TransferResult result)
        {
            ISubscriptionPublishPipeline subscription = reservation.Subscription;

            // the monitored items move with the subscription (Part 5 12.13).
            int monitoredItemCount = subscription.MonitoredItemCount;
            Session.Resolve(context.Session)?.UpdateDiagnostics(
                diagnostics =>
                {
                    diagnostics.CurrentSubscriptionsCount++;
                    diagnostics.AddCurrentMonitoredItems(monitoredItemCount);
                });

            // Return the sequence numbers that are available for retransmission.
            result.AvailableSequenceNumbers = subscription.AvailableSequenceNumbersForRetransmission();

            // Part 5 12.15: a transfer to a session of another client
            // application counts as a transfer to an alternate client.
            bool sameClient = string.Equals(
                reservation.SourceApplicationUri,
                context.Session.ClientApplicationUri,
                StringComparison.Ordinal);
            subscription.UpdateDiagnostics(
                diagnostics =>
                {
                    if (sameClient)
                    {
                        diagnostics.TransferredToSameClientCount++;
                    }
                    else
                    {
                        diagnostics.TransferredToAltClientCount++;
                    }
                });
            return monitoredItemCount;
        }

        /// <summary>
        /// Validates a transfer and reserves its source. The caller holds the registry gate.
        /// </summary>
        /// <returns>
        /// Good and a reservation, or the status code the transfer is rejected with.
        /// </returns>
        /// <exception cref="ServiceResultException">The destination session is closing.</exception>
        private StatusCode ReserveNoLock(
            OperationContext context,
            ISubscriptionPublishPipeline subscription,
            out Reservation? reservation)
        {
            reservation = null;

            // An expiry-claimed subscription is gone for every caller, including its owner,
            // even before cleanup removes it.
            if (!m_registry.Contains(subscription) || subscription.IsExpirationClaimed)
            {
                return StatusCodes.BadSubscriptionIdInvalid;
            }

            // Re-check under the gate: SessionClosingAsync of the destination removes its
            // publish and status queues under the same gate, so a closing destination must
            // not get them back.
            if (context.Session.IsClosing)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }

            // check if new and old sessions are different
            ISession? ownerSession = subscription.Session;
            if (ownerSession != null &&
                !ownerSession.Id.IsNull &&
                ownerSession.Id == context.Session.Id)
            {
                return StatusCodes.BadNothingToDo;
            }

            if (!IsTransferAllowed(context, subscription))
            {
                return StatusCodes.BadUserAccessDenied;
            }

            // the owner is replaced by the transfer, so capture the source client now.
            string? sourceApplicationUri = subscription.OwnerClientApplicationUri
                ?? ownerSession?.ClientApplicationUri;

            // Claim the exact current source before any fallible monitored-item callback can
            // run. Lock order is registry gate, then queue lock, then subscription lock;
            // rollback follows the same order.
            SessionPublishQueue? sourceQueue = null;
            SessionPublishQueue.SubscriptionTransferClaim? sourceQueueClaim = null;
            bool sourceIsAbandoned = false;
            if (ownerSession != null)
            {
                if (!m_registry.TryGetPublishQueue(ownerSession.Id, out sourceQueue) ||
                    !sourceQueue.TryClaimForTransfer(subscription, ownerSession, out sourceQueueClaim))
                {
                    return StatusCodes.BadSubscriptionIdInvalid;
                }
            }
            else
            {
                sourceIsAbandoned = m_registry.ContainsAbandoned(subscription);
                if ((!sourceIsAbandoned && m_registry.ContainsAbandoned(subscription.Id)) ||
                    !subscription.TryBeginTransfer(null))
                {
                    return StatusCodes.BadSubscriptionIdInvalid;
                }
                if (sourceIsAbandoned && !m_registry.TryRemoveAbandoned(subscription))
                {
                    subscription.AbortTransfer(null);
                    return StatusCodes.BadSubscriptionIdInvalid;
                }
            }

            reservation = new Reservation(
                subscription,
                ownerSession,
                sourceApplicationUri,
                sourceQueue,
                sourceQueueClaim,
                sourceIsAbandoned,
                m_registry.BeginTransfer(
                    subscription.Id,
                    ownerSession?.Id ?? NodeId.Null,
                    context.SessionId));
            return StatusCodes.Good;
        }

        /// <summary>
        /// Checks that the session of the request may take the subscription over.
        /// </summary>
        private static bool IsTransferAllowed(
            OperationContext context,
            ISubscriptionPublishPipeline subscription)
        {
            // Validate that the old and new Sessions represent the same
            // ClientUserId. Issued tokens may be refreshed while preserving
            // the authenticated owner, so raw token equality is not sufficient.
            if (!subscription.IsTransferIdentityCompatible(context.Session))
            {
                return false;
            }

            // Test if anonymous user is using a secure session using Sign or SignAndEncrypt
            return subscription.EffectiveIdentity.TokenType != UserTokenType.Anonymous ||
                context.ChannelContext!.EndpointDescription!.SecurityMode
                    is MessageSecurityMode.Sign
                    or MessageSecurityMode.SignAndEncrypt;
        }

        /// <summary>
        /// Moves a prepared subscription to the session of the request. Not cancellable, a
        /// prepared transfer must be committed or rolled back.
        /// </summary>
        private async ValueTask CommitAsync(
            OperationContext context,
            Reservation reservation,
            Subscription.PreparedSessionTransfer prepared)
        {
            ISubscriptionPublishPipeline subscription = reservation.Subscription;
            SessionPublishQueue? destinationQueue = null;

            await m_registry.EnterAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                prepared.CommitOwnership();

                // add to queue in new session, create queue if necessary
                SessionPublishQueue queue = m_registry.GetOrAddPublishQueue(
                    context.Session,
                    m_createPublishQueue);
                queue.Add(subscription);
                destinationQueue = queue;
                prepared.CommitMonitoredItemEffects();

                // Create the destination status queue under the gate, ordered with
                // SessionClosingAsync removing it. After the last fallible commit step, so a
                // rolled-back transfer never loses filtered messages, and before
                // CompleteTransfer releases the reservation: from then on the sweep may
                // expire the subscription and queue its BadTimeout here, which this filter
                // must not drop.
                m_statusMessages.AdoptSubscription(context.SessionId, subscription.Id);

                subscription.CompleteTransfer(context.Session);
                if (reservation.SourceQueueClaim != null)
                {
                    reservation.SourceQueue!.CompleteTransferClaim(reservation.SourceQueueClaim);
                }
                prepared.Complete();
            }
            catch
            {
                destinationQueue?.TryRemoveForTransfer(subscription);
                throw;
            }
            finally
            {
                m_registry.Exit();
            }
        }

        /// <summary>
        /// Returns the subscription of a failed transfer to its source.
        /// </summary>
        /// <exception cref="AggregateException">The source could not be restored. The first
        /// inner exception is <paramref name="transferError"/>.</exception>
        private async ValueTask RollbackAsync(
            OperationContext context,
            Reservation reservation,
            Subscription.PreparedSessionTransfer? prepared,
            Exception transferError)
        {
            ISubscriptionPublishPipeline subscription = reservation.Subscription;
            ISession? ownerSession = reservation.OwnerSession;
            var errors = new List<Exception> { transferError };

            if (prepared != null)
            {
                try
                {
                    await prepared.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackError)
                {
                    errors.Add(rollbackError);
                }
            }

            await m_registry.EnterAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (prepared == null &&
                    !ReferenceEquals(subscription.Session, ownerSession) &&
                    !subscription.TryRestoreSessionAfterFailedTransfer(context.Session, ownerSession))
                {
                    errors.Add(
                        new ServiceResultException(
                            StatusCodes.BadSubscriptionIdInvalid,
                            "Subscription ownership could not be restored."));
                }

                // Release the transfer reservation before the source queue entry is restored:
                // restoring the claim can hand the subscription to a parked Publish whose
                // continuation would otherwise still see the transfer in progress and fault
                // with Bad_SubscriptionIdInvalid.
                subscription.AbortTransfer(ownerSession);

                if (reservation.SourceQueueClaim != null)
                {
                    if (!reservation.SourceQueue!.RestoreTransferClaim(reservation.SourceQueueClaim))
                    {
                        errors.Add(
                            new ServiceResultException(
                                StatusCodes.BadSubscriptionIdInvalid,
                                "Subscription source queue could not be restored."));
                    }
                }
                else if (reservation.SourceIsAbandoned && !m_registry.TryAddAbandoned(subscription))
                {
                    errors.Add(
                        new ServiceResultException(
                            StatusCodes.BadSubscriptionIdInvalid,
                            "Abandoned subscription source could not be restored."));
                }
            }
            finally
            {
                m_registry.Exit();
            }

            if (errors.Count > 1)
            {
                throw new AggregateException(errors);
            }
        }

        /// <summary>
        /// Notifies the old session with Good_SubscriptionTransferred.
        /// </summary>
        private async ValueTask NotifySourceSessionAsync(
            ISession ownerSession,
            ISubscriptionPublishPipeline subscription,
            int monitoredItemCount)
        {
            Session.Resolve(ownerSession)?.UpdateDiagnostics(
                diagnostics =>
                {
                    diagnostics.CurrentSubscriptionsCount--;
                    diagnostics.AddCurrentMonitoredItems(-monitoredItemCount);
                });

            // queue the Good_SubscriptionTransferred message
            bool statusQueued = m_statusMessages.TryQueueTransferred(ownerSession.Id, subscription);

            await m_registry.EnterAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // trigger publish response to return status immediately
                if (m_registry.TryGetPublishQueue(ownerSession.Id, out SessionPublishQueue? ownerQueue))
                {
                    if (statusQueued &&
                        !ownerQueue.TryPublishCustomStatus(StatusCodes.GoodSubscriptionTransferred))
                    {
                        m_logger.FailedToQueueGoodSubscriptionTransferredForSessionId(
                            ownerSession.Id,
                            subscription.Id);
                    }

                    // check to remove queued requests if no subscriptions are active
                    ownerQueue.RemoveQueuedRequests();
                }
            }
            finally
            {
                m_registry.Exit();
            }
        }

        /// <summary>
        /// The reserved source of a transfer, which a failed transfer restores.
        /// </summary>
        /// <param name="Subscription">The subscription.</param>
        /// <param name="OwnerSession">The session that owns it, if any.</param>
        /// <param name="SourceApplicationUri">The client application that owns it, if known.</param>
        /// <param name="SourceQueue">The publish queue of <paramref name="OwnerSession"/>.</param>
        /// <param name="SourceQueueClaim">The entry claimed from <paramref name="SourceQueue"/>.</param>
        /// <param name="SourceIsAbandoned">Whether it was removed from the abandoned set.</param>
        /// <param name="Transfer">The transfer registered as in flight.</param>
        private sealed record Reservation(
            ISubscriptionPublishPipeline Subscription,
            ISession? OwnerSession,
            string? SourceApplicationUri,
            SessionPublishQueue? SourceQueue,
            SessionPublishQueue.SubscriptionTransferClaim? SourceQueueClaim,
            bool SourceIsAbandoned,
            SubscriptionRegistry.Transfer Transfer);

        private readonly IServerInternal m_server;
        private readonly SubscriptionRegistry m_registry;
        private readonly SessionStatusMessageQueues m_statusMessages;
        private readonly Func<ISession, SessionPublishQueue> m_createPublishQueue;
        private readonly Action<ISubscription> m_raiseTransferred;
        private readonly ILogger m_logger;
    }
}
