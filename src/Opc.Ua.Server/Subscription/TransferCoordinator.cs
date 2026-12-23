// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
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
                try
                {
                    // find subscription.
                    if (!m_registry.TryGet(subscriptionIds[ii], out ISubscriptionPublishPipeline? subscription))
                    {
                        result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                        results.Add(result);
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            diagnosticInfos.Add(null!);
                        }
                        continue;
                    }

                    subscription.UpdateDiagnostics(
                        diagnostics => diagnostics.TransferRequestCount++);

                    ISession ownerSession = null!;
                    SessionPublishQueue? sourcePublishQueue = null;
                    SessionPublishQueue.SubscriptionTransferClaim? sourceQueueClaim = null;
                    bool sourceIsAbandoned = false;
                    bool sourceRemoved = false;
                    bool transferStarted = false;
                    Subscription.PreparedSessionTransfer? preparedTransfer = null;
                    SessionPublishQueue? destinationPublishQueue = null;
                    bool destinationAdded = false;
                    string? sourceApplicationUri = null;
                    SubscriptionRegistry.Transfer? inFlight = null;

                    // Phase 1, under the registry gate: validate and reserve the
                    // source. A transfer of the same subscription that is still in
                    // flight completes first, so this one sees its outcome.
                    uint subscriptionId = subscriptionIds[ii];
                    await m_registry.EnterAfterTransfersAsync(
                        (id, _) => id == subscriptionId,
                        cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (!m_registry.TryGet(
                                subscriptionIds[ii],
                                out ISubscriptionPublishPipeline? currentSubscription) ||
                            !ReferenceEquals(currentSubscription, subscription) ||
                            subscription.IsExpirationClaimed)
                        {
                            // An expiry-claimed subscription is gone for every caller,
                            // including its owner, even before cleanup removes it.
                            result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }

                        // Re-check under the gate: SessionClosingAsync of the
                        // destination removes its publish and status queues under the
                        // same gate, so a closing destination must not get them back.
                        if (context.Session.IsClosing)
                        {
                            throw new ServiceResultException(StatusCodes.BadSessionClosed);
                        }

                        // check if new and old sessions are different
                        ownerSession = subscription.Session;
                        if (ownerSession != null &&
                            !ownerSession.Id.IsNull &&
                            ownerSession.Id == context.Session.Id)
                        {
                            result.StatusCode = StatusCodes.BadNothingToDo;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }

                        // Validate that the old and new Sessions represent the same
                        // ClientUserId. Issued tokens may be refreshed while preserving
                        // the authenticated owner, so raw token equality is not sufficient.
                        bool validIdentity = subscription.IsTransferIdentityCompatible(context.Session);

                        // Test if anonymous user is using a secure session using Sign or SignAndEncrypt
                        if (validIdentity &&
                            subscription.EffectiveIdentity.TokenType == UserTokenType.Anonymous)
                        {
                            MessageSecurityMode securityMode = context!.ChannelContext!
                                .EndpointDescription!
                                .SecurityMode;
                            validIdentity = securityMode
                                is MessageSecurityMode.Sign
                                or MessageSecurityMode.SignAndEncrypt;
                        }

                        // continue if identity check failed
                        if (!validIdentity)
                        {
                            result.StatusCode = StatusCodes.BadUserAccessDenied;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }

                        // the owner is replaced by the transfer, so capture the source client now.
                        sourceApplicationUri = subscription.OwnerClientApplicationUri
                            ?? ownerSession?.ClientApplicationUri;

                        // Claim the exact current source before any fallible monitored-item
                        // callback can run. Lock order is registry gate, then queue lock,
                        // then subscription lock; rollback follows the same order.
                        if (ownerSession != null)
                        {
                            if (!m_registry.TryGetPublishQueue(
                                    ownerSession.Id,
                                    out sourcePublishQueue) ||
                                sourcePublishQueue == null)
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }

                            if (!sourcePublishQueue.TryClaimForTransfer(
                                    subscription,
                                    ownerSession,
                                    out sourceQueueClaim))
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                            sourceRemoved = true;
                            transferStarted = true;
                        }
                        else if (m_registry.ContainsAbandoned(subscription))
                        {
                            sourceIsAbandoned = true;
                            if (!subscription.TryBeginTransfer(null))
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                            transferStarted = true;
                            sourceRemoved = m_registry.TryRemoveAbandoned(subscription);
                            if (!sourceRemoved)
                            {
                                subscription.AbortTransfer(null);
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                        }
                        else if (m_registry.ContainsAbandoned(subscription.Id))
                        {
                            result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }
                        else
                        {
                            if (!subscription.TryBeginTransfer(null))
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                            transferStarted = true;
                        }

                        inFlight = m_registry.BeginTransfer(
                            subscription.Id,
                            ownerSession?.Id ?? NodeId.Null,
                            context.SessionId);
                    }
                    finally
                    {
                        m_registry.Exit();
                    }

                    try
                    {
                        // Phase 2, without the registry gate: the reservation taken
                        // above keeps the subscription from expiring or being
                        // transferred again, and closing either session or deleting the
                        // subscription waits for the transfer to end, so the publish
                        // sweep and unrelated requests are not stalled by a slow
                        // monitored item transfer.
                        Exception? transferError = null;
                        try
                        {
                            preparedTransfer = await subscription
                                .PrepareSessionTransferAsync(
                                    context,
                                    ownerSession,
                                    sendInitialValues,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            transferError = e;
                        }

                        // Phase 3, under the registry gate: commit. Not cancellable,
                        // a prepared transfer must be committed or rolled back.
                        if (transferError == null)
                        {
                            await m_registry.EnterAsync(CancellationToken.None).ConfigureAwait(false);
                            try
                            {
                                preparedTransfer!.CommitOwnership();

                                // add to queue in new session, create queue if necessary
                                destinationPublishQueue = m_registry.GetOrAddPublishQueue(
                                    context.Session,
                                    m_createPublishQueue);
                                destinationPublishQueue.Add(subscription);
                                destinationAdded = true;
                                preparedTransfer.CommitMonitoredItemEffects();

                                // Create the destination status queue under the gate,
                                // ordered with SessionClosingAsync removing it. After the
                                // last fallible commit step, so a rolled-back transfer never
                                // loses filtered messages, and before CompleteTransfer
                                // releases the reservation: from then on the sweep may
                                // expire the subscription and queue its BadTimeout here,
                                // which this filter must not drop.
                                m_statusMessages.AdoptSubscription(context.SessionId, subscription.Id);

                                subscription.CompleteTransfer(context.Session);
                                if (sourceQueueClaim != null)
                                {
                                    sourcePublishQueue!.CompleteTransferClaim(sourceQueueClaim);
                                }
                                preparedTransfer.Complete();
                            }
                            catch (Exception e)
                            {
                                transferError = e;
                                if (destinationAdded && destinationPublishQueue != null)
                                {
                                    destinationPublishQueue.TryRemoveForTransfer(subscription);
                                }
                            }
                            finally
                            {
                                m_registry.Exit();
                            }
                        }

                        if (transferError != null)
                        {
                            var rollbackErrors = new List<Exception>();
                            if (preparedTransfer != null)
                            {
                                try
                                {
                                    await preparedTransfer.RollbackAsync(CancellationToken.None)
                                        .ConfigureAwait(false);
                                }
                                catch (Exception rollbackError)
                                {
                                    rollbackErrors.Add(rollbackError);
                                }
                            }

                            await m_registry.EnterAsync(CancellationToken.None).ConfigureAwait(false);
                            try
                            {
                                if (preparedTransfer == null &&
                                    !ReferenceEquals(subscription.Session, ownerSession) &&
                                    !subscription.TryRestoreSessionAfterFailedTransfer(
                                        context.Session,
                                        ownerSession))
                                {
                                    rollbackErrors.Add(
                                        new ServiceResultException(
                                            StatusCodes.BadSubscriptionIdInvalid,
                                            "Subscription ownership could not be restored."));
                                }

                                // Release the transfer reservation before the source queue entry
                                // is restored: restoring the claim can hand the subscription to a
                                // parked Publish whose continuation would otherwise still see the
                                // transfer in progress and fault with Bad_SubscriptionIdInvalid.
                                if (transferStarted)
                                {
                                    subscription.AbortTransfer(ownerSession);
                                }

                                if (sourceQueueClaim != null &&
                                    !sourcePublishQueue!.RestoreTransferClaim(sourceQueueClaim))
                                {
                                    rollbackErrors.Add(
                                        new ServiceResultException(
                                            StatusCodes.BadSubscriptionIdInvalid,
                                            "Subscription source queue could not be restored."));
                                }
                                else if (sourceQueueClaim == null &&
                                    sourceRemoved &&
                                    sourcePublishQueue != null)
                                {
                                    sourcePublishQueue.Add(subscription);
                                }
                                else if (sourceRemoved &&
                                    sourceIsAbandoned &&
                                    !m_registry.TryAddAbandoned(subscription))
                                {
                                    rollbackErrors.Add(
                                        new ServiceResultException(
                                            StatusCodes.BadSubscriptionIdInvalid,
                                            "Abandoned subscription source could not be restored."));
                                }
                            }
                            finally
                            {
                                m_registry.Exit();
                            }

                            if (rollbackErrors.Count > 0)
                            {
                                rollbackErrors.Insert(0, transferError);
                                throw new AggregateException(rollbackErrors);
                            }
                            ExceptionDispatchInfo.Capture(transferError).Throw();
                        }
                    }
                    finally
                    {
                        m_registry.EndTransfer(inFlight);
                    }

                    // the monitored items move with the subscription (Part 5 12.13).
                    int monitoredItemCount = subscription.MonitoredItemCount;
                    Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                        diagnostics =>
                        {
                            diagnostics.CurrentSubscriptionsCount++;
                            diagnostics.AddCurrentMonitoredItems(monitoredItemCount);
                        });

                    // raise subscription event.
                    m_raiseTransferred(subscription);
                    result.StatusCode = StatusCodes.Good;

                    // Notify old session with Good_SubscriptionTransferred.
                    if (ownerSession != null)
                    {
                        Opc.Ua.Server.Session.Resolve(ownerSession)?.UpdateDiagnostics(
                            diagnostics =>
                            {
                                diagnostics.CurrentSubscriptionsCount--;
                                diagnostics.AddCurrentMonitoredItems(-monitoredItemCount);
                            });

                        // queue the Good_SubscriptionTransferred message
                        bool statusQueued = m_statusMessages.TryQueueTransferred(
                            ownerSession.Id,
                            subscription);

                        await m_registry.EnterAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            // trigger publish response to return status immediately
                            if (m_registry.TryGetPublishQueue(
                                    ownerSession.Id,
                                    out SessionPublishQueue? ownerPublishQueue) &&
                                ownerPublishQueue != null)
                            {
                                if (statusQueued)
                                {
                                    // queue the status message
                                    bool success = ownerPublishQueue.TryPublishCustomStatus(
                                        StatusCodes.GoodSubscriptionTransferred);
                                    if (!success)
                                    {
                                        m_logger.FailedToQueueGoodSubscriptionTransferredForSessionId(
                                            ownerSession.Id,
                                            subscription.Id);
                                    }
                                }

                                // check to remove queued requests if no subscriptions are active
                                ownerPublishQueue.RemoveQueuedRequests();
                            }
                        }
                        finally
                        {
                            m_registry.Exit();
                        }
                    }

                    // Return the sequence numbers that are available for retransmission.
                    result.AvailableSequenceNumbers = subscription
                        .AvailableSequenceNumbersForRetransmission();

                    // Part 5 12.15: a transfer to a session of another client
                    // application counts as a transfer to an alternate client.
                    bool sameClient = string.Equals(
                        sourceApplicationUri,
                        context.Session!.ClientApplicationUri,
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

                    // save results.
                    results.Add(result);
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos.Add(null!);
                    }

                    m_logger.TransferredSubscriptionIdSubscriptionIdToSessionId(subscription.Id, context.Session!.Id);
                }
                catch (Exception e)
                {
                    result.StatusCode = e is ServiceResultException serviceResultException
                        ? serviceResultException.StatusCode
                        : StatusCodes.BadUnexpectedError;
                    if (results.Count == ii)
                    {
                        results.Add(result);
                    }
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0 &&
                        diagnosticInfos.Count == ii)
                    {
                        diagnosticInfos.Add(
                            new DiagnosticInfo(
                                e,
                                context.DiagnosticsMask,
                                false,
                                context.StringTable,
                                m_logger));
                    }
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

        private readonly IServerInternal m_server;
        private readonly SubscriptionRegistry m_registry;
        private readonly SessionStatusMessageQueues m_statusMessages;
        private readonly Func<ISession, SessionPublishQueue> m_createPublishQueue;
        private readonly Action<ISubscription> m_raiseTransferred;
        private readonly ILogger m_logger;
    }
}
