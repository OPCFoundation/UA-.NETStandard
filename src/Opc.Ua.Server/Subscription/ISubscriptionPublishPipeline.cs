// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The publish-pipeline protocol between the subscription and the two components that
    /// drive it: <see cref="SubscriptionManager"/> and <see cref="SessionPublishQueue"/>.
    /// </summary>
    /// <remarks>
    /// Implemented only by <see cref="Subscription"/>. These members mutate the publishing
    /// state machine (timer expiry, message acknowledgement, notification consumption), so
    /// they are deliberately kept off the public <see cref="ISubscription"/> surface - a
    /// caller outside the pipeline invoking them would corrupt the publishing state.
    /// </remarks>
    internal interface ISubscriptionPublishPipeline : ISubscription, IDisposable
    {
        /// <summary>
        /// Called when a value of monitored item is discarded in the monitoring queue.
        /// </summary>
        void QueueOverflowHandler();

        /// <summary>
        /// Called when a monitored item of the subscription generates an
        /// EventQueueOverflowEventType event (OPC 10000-5 §12.15 eventQueueOverflowCount).
        /// </summary>
        void EventQueueOverflowHandler();

        /// <summary>
        /// Checks if the subscription is ready to publish. Used where no Publish request can
        /// be queued for the subscription (abandoned or restored without a session).
        /// </summary>
        PublishingState PublishTimerExpired();

        /// <summary>
        /// Checks if the subscription is ready to publish.
        /// </summary>
        /// <param name="publishRequestQueued">
        /// Whether a Publish request of the owning session is queued (PublishingReqQueued in
        /// OPC 10000-4 §5.14.1.3); the lifetime counter is reset instead of advanced then.
        /// </param>
        PublishingState PublishTimerExpired(bool publishRequestQueued);

        /// <summary>
        /// Returns the available sequence numbers for retransmission
        /// For example used in Transfer Subscription
        /// </summary>
        ArrayOf<uint> AvailableSequenceNumbersForRetransmission();

        /// <summary>
        /// Tells the subscription that a session is being closed, and releases the subscription
        /// only when that session still owns it.
        /// <para>
        /// A subscription can be transferred to another session while the old one is closing, so
        /// the closing session has to be passed in: clearing the owner unconditionally would strip
        /// a subscription that has already moved on.
        /// </para>
        /// </summary>
        /// <param name="closingSession">The session that is being closed.</param>
        /// <returns><c>true</c> when the subscription was released by this call.</returns>
        bool SessionClosed(ISession closingSession);

        /// <summary>
        /// Removes a message from the message queue.
        /// </summary>
        ServiceResult? Acknowledge(OperationContext context, uint sequenceNumber);

        /// <summary>
        /// Publishes a timeout status message.
        /// </summary>
        NotificationMessage PublishTimeout();

        /// <summary>
        /// Publishes a SubscriptionTransferred status message.
        /// </summary>
        NotificationMessage SubscriptionTransferred();

        /// <summary>
        /// Returns all available notifications.
        /// </summary>
        NotificationMessage? Publish(
            OperationContext context,
            out ArrayOf<uint> availableSequenceNumbers,
            out bool moreNotifications);

        /// <summary>
        /// Returns all available notifications together with a reference on the returned
        /// message that the caller releases once the message was sent (see
        /// <see cref="LeasedPublishResponse"/>). The message is shared with the
        /// retransmission queue and must not be modified.
        /// </summary>
        NotificationMessage? Publish(
            OperationContext context,
            out ArrayOf<uint> availableSequenceNumbers,
            out bool moreNotifications,
            out NotificationMessageLease? lease);

        /// <summary>
        /// Reserves the subscription for transfer while it is still owned by the expected source session.
        /// </summary>
        /// <param name="sourceSession">The session that currently owns the subscription.</param>
        /// <returns><c>true</c> when the transfer reservation was acquired.</returns>
        bool TryBeginTransfer(ISession? sourceSession);

        /// <summary>
        /// Claims the expiry of the subscription while it is owned by
        /// <paramref name="ownerSession"/> and no transfer is reserved. A claimed
        /// subscription can no longer be reserved for transfer, and a reserved one
        /// cannot be claimed, so a subscription is never both expired and transferred.
        /// </summary>
        /// <param name="ownerSession">The session that must currently own the
        /// subscription, or <c>null</c> for an abandoned subscription.</param>
        /// <returns><c>true</c> when this caller now owns the expiry.</returns>
        bool TryClaimExpiration(ISession? ownerSession);

        /// <summary>
        /// Releases an expiry claim whose subscription could not be taken out of its
        /// queue or the abandoned set.
        /// </summary>
        void ReleaseExpirationClaim();

        /// <summary>
        /// Whether the expiry of the subscription is claimed.
        /// </summary>
        bool IsExpirationClaimed { get; }

        /// <summary>
        /// Prepares monitored item state for a session transfer without making the new owner visible yet.
        /// </summary>
        /// <param name="context">The operation context for the destination session.</param>
        /// <param name="sourceSession">The session that currently owns the subscription.</param>
        /// <param name="sendInitialValues">Whether initial values should be sent after transfer commits.</param>
        /// <param name="cancellationToken">The token that aborts transfer preparation.</param>
        /// <returns>A prepared transfer that can be committed or rolled back by the caller.</returns>
        /// <exception cref="ServiceResultException">
        /// The subscription is no longer reserved by the source session.
        /// </exception>
        ValueTask<Subscription.PreparedSessionTransfer> PrepareSessionTransferAsync(
            OperationContext context,
            ISession? sourceSession,
            bool sendInitialValues,
            CancellationToken cancellationToken);

        /// <summary>
        /// Releases the transfer reservation after the destination session is already the owner.
        /// </summary>
        /// <param name="destinationSession">The session that must currently own the subscription.</param>
        /// <exception cref="ServiceResultException">Ownership changed before transfer completion.</exception>
        void CompleteTransfer(ISession destinationSession);

        /// <summary>
        /// Releases a transfer reservation without changing ownership when preparation cannot continue.
        /// </summary>
        /// <param name="sourceSession">The source session that still owns the subscription.</param>
        void AbortTransfer(ISession? sourceSession);

        /// <summary>
        /// Adds monitored items to the subscription and records every item that becomes
        /// part of the subscription in <paramref name="countChange"/> under the
        /// subscription lock.
        /// </summary>
        ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            MonitoredItemCountChange countChange,
            CancellationToken cancellationToken);

        /// <summary>
        /// Deletes monitored items from the subscription and records every item that is
        /// removed from the subscription in <paramref name="countChange"/>, whatever
        /// status the NodeManager reports for it.
        /// </summary>
        ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(
            OperationContext context,
            ArrayOf<uint> monitoredItemIds,
            MonitoredItemCountChange countChange,
            CancellationToken cancellationToken);

        /// <summary>
        /// Applies an update to the subscription diagnostics while holding the subscription's diagnostics lock.
        /// </summary>
        void UpdateDiagnostics(Action<SubscriptionDiagnosticsDataType> update);

        /// <summary>
        /// Deletes the subscription.
        /// </summary>
        ValueTask DeleteAsync(OperationContext context, CancellationToken cancellationToken = default);

        /// <summary>
        /// Whether the target session represents the ClientUserId that owns the subscription.
        /// </summary>
        bool IsTransferIdentityCompatible(ISession targetSession);

        /// <summary>
        /// Initiates resending of all data monitored items in the subscription.
        /// </summary>
        void ResendData(OperationContext context);

        /// <summary>
        /// Returns a cached notification message.
        /// </summary>
        NotificationMessage Republish(OperationContext context, uint retransmitSequenceNumber);

        /// <summary>
        /// Updates the publishing parameters for the subscription.
        /// </summary>
        void Modify(
            OperationContext context,
            double publishingInterval,
            uint maxLifetimeCount,
            uint maxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority);

        /// <summary>
        /// Enables or disables publishing for the subscription.
        /// </summary>
        void SetPublishingMode(OperationContext context, bool publishingEnabled);

        /// <summary>
        /// Updates the triggers for a monitored item.
        /// </summary>
        void SetTriggering(
            OperationContext context,
            uint triggeringItemId,
            ArrayOf<uint> linksToAdd,
            ArrayOf<uint> linksToRemove,
            out ArrayOf<StatusCode> addResults,
            out ArrayOf<DiagnosticInfo> addDiagnosticInfos,
            out ArrayOf<StatusCode> removeResults,
            out ArrayOf<DiagnosticInfo> removeDiagnosticInfos);

        /// <summary>
        /// Adds monitored items to the subscription.
        /// </summary>
        ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Modifies monitored items in the subscription.
        /// </summary>
        ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes monitored items from the subscription.
        /// </summary>
        ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(
            OperationContext context,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Changes the monitoring mode for a set of items.
        /// </summary>
        ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Verifies that a ConditionRefresh is permitted.
        /// </summary>
        void ValidateConditionRefresh(OperationContext context);

        /// <summary>
        /// Verifies that a ConditionRefresh2 is permitted.
        /// </summary>
        void ValidateConditionRefresh2(OperationContext context, uint monitoredItemId);

        /// <summary>
        /// Refreshes the conditions.
        /// </summary>
        ValueTask ConditionRefreshAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Refreshes the conditions for one monitored item.
        /// </summary>
        ValueTask ConditionRefresh2Async(uint monitoredItemId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sets the subscription to durable mode.
        /// </summary>
        ServiceResult SetSubscriptionDurable(uint maxLifetimeCount);

        /// <summary>
        /// Returns the stored form of the subscription, for restore after a restart.
        /// </summary>
        IStoredSubscription ToStorableSubscription();

        /// <summary>
        /// The ApplicationUri of the client that owns the subscription, also known
        /// while the subscription is abandoned or restored without a session.
        /// </summary>
        string? OwnerClientApplicationUri { get; }

        /// <summary>
        /// Completes the final-value observations whose values the sent message carries.
        /// </summary>
        void CompleteValuePublications(NotificationMessage message);

        /// <summary>
        /// Writes the queues the restore of the monitored items staged to their
        /// storage. Called once every stored subscription was restored.
        /// </summary>
        void CommitRestoredQueues();

        /// <summary>
        /// Releases a subscription whose restore was rolled back, keeping the stored
        /// contents of its monitored item queues for a retry.
        /// </summary>
        ValueTask ReleaseAbortedRestoreAsync();

        /// <summary>
        /// Restores ownership if a transfer failed after assigning its destination.
        /// </summary>
        bool TryRestoreSessionAfterFailedTransfer(
            ISession destinationSession,
            ISession? sourceSession);
    }
}
