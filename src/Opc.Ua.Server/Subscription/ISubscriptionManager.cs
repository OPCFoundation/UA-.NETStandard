// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Provides access to the subscription manager within the server.
    /// </summary>
    /// <remarks>
    /// Sinks that receive these events must not block the thread.
    /// </remarks>
    public interface ISubscriptionManager : IDisposable
    {
        /// <summary>
        /// Raised after a new subscription is created.
        /// </summary>
        event SubscriptionEventHandler SubscriptionCreated;

        /// <summary>
        /// Raised before a subscription is deleted.
        /// </summary>
        event SubscriptionEventHandler SubscriptionDeleted;

        /// <summary>
        /// Returns all of the subscriptions known to the subscription manager.
        /// </summary>
        /// <returns>A list of the subscriptions.</returns>
        IList<ISubscription> GetSubscriptions();

        /// <summary>
        /// Get the subscription with the specified id
        /// </summary>
        /// <param name="id">The id of the subscription</param>
        /// <param name="subscription">The subscription if found else null</param>
        /// <returns>True if found</returns>
        bool TryGetSubscription(uint id, [NotNullWhen(true)] out ISubscription? subscription);

        /// <summary>
        /// Set a subscription into durable mode
        /// </summary>
        ServiceResult SetSubscriptionDurable(
            ISystemContext context,
            uint subscriptionId,
            uint lifetimeInHours,
            out uint revisedLifetimeInHours);

        /// <summary>
        /// Creates a new subscription.
        /// </summary>
        ValueTask<CreateSubscriptionResponse> CreateSubscriptionAsync(
            OperationContext context,
            double requestedPublishingInterval,
            uint requestedLifetimeCount,
            uint requestedMaxKeepAliveCount,
            uint maxNotificationsPerPublish,
            bool publishingEnabled,
            byte priority,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Starts up the manager makes it ready to create subscriptions.
        /// </summary>
        /// <remarks>
        /// When it throws, the manager must leave no work running: the server does not
        /// shut down a registered subscription manager whose startup failed, because
        /// <see cref="ShutdownAsync"/> would store an incomplete restore. The server
        /// disposes a manager it created.
        /// </remarks>
        ValueTask StartupAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Closes all subscriptions and rejects any new requests.
        /// </summary>
        ValueTask ShutdownAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Stores durable subscriptions to  be able to restore them after a restart
        /// </summary>
        ValueTask StoreSubscriptionsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Restore durable subscriptions after a server restart
        /// </summary>
        ValueTask RestoreSubscriptionsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes group of subscriptions.
        /// </summary>
        ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(
            OperationContext context,
            ArrayOf<uint> subscriptionIds,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes a subscription. When the request parks (waits for the next
        /// notification), the supplied park sink is notified so the request-processing
        /// worker can be released for the duration of the wait.
        /// </summary>
        Task<PublishResponse> PublishAsync(
            OperationContext context,
            ArrayOf<SubscriptionAcknowledgement> subscriptionAcknowledgements,
            IRequestParkSink? parkSink,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Modifies an existing subscription.
        /// </summary>
        void ModifySubscription(
            OperationContext context,
            uint subscriptionId,
            double requestedPublishingInterval,
            uint requestedLifetimeCount,
            uint requestedMaxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority,
            out double revisedPublishingInterval,
            out uint revisedLifetimeCount,
            out uint revisedMaxKeepAliveCount);

        /// <summary>
        /// Sets the publishing mode for a set of subscriptions.
        /// </summary>
        void SetPublishingMode(
            OperationContext context,
            bool publishingEnabled,
            ArrayOf<uint> subscriptionIds,
            out ArrayOf<StatusCode> results,
            out ArrayOf<DiagnosticInfo> diagnosticInfos);

        /// <summary>
        /// Attaches a groups of subscriptions to a different session.
        /// </summary>
        ValueTask<TransferSubscriptionsResponse> TransferSubscriptionsAsync(
            OperationContext context,
            ArrayOf<uint> subscriptionIds,
            bool sendInitialValues,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Republishes a previously published notification message.
        /// </summary>
        NotificationMessage Republish(
            OperationContext context,
            uint subscriptionId,
            uint retransmitSequenceNumber);

        /// <summary>
        /// Updates the triggers for the monitored item.
        /// </summary>
        void SetTriggering(
            OperationContext context,
            uint subscriptionId,
            uint triggeringItemId,
            ArrayOf<uint> linksToAdd,
            ArrayOf<uint> linksToRemove,
            out ArrayOf<StatusCode> addResults,
            out ArrayOf<DiagnosticInfo> addDiagnosticInfos,
            out ArrayOf<StatusCode> removeResults,
            out ArrayOf<DiagnosticInfo> removeDiagnosticInfos);

        /// <summary>
        /// Adds monitored items to a subscription.
        /// </summary>
        ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Modifies monitored items in a subscription.
        /// </summary>
        ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes the monitored items in a subscription.
        /// </summary>
        ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Changes the monitoring mode for a set of items.
        /// </summary>
        ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> SetMonitoringModeAsync(
            OperationContext context,
            uint subscriptionId,
            MonitoringMode monitoringMode,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Signals that a session is closing.
        /// </summary>
        ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken);

        /// <summary>
        /// Deletes the specified subscription.
        /// </summary>
        ValueTask<StatusCode> DeleteSubscriptionAsync(OperationContext context, uint subscriptionId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Refreshes the conditions for the specified subscription.
        /// </summary>
        void ConditionRefresh(OperationContext context, uint subscriptionId);

        /// <summary>
        /// Refreshes the conditions for the specified subscription and monitored item.
        /// </summary>
        void ConditionRefresh2(OperationContext context, uint subscriptionId, uint monitoredItemId);
    }

    /// <summary>
    /// The delegate for functions used to receive subscription related events.
    /// </summary>
    /// <param name="subscription">The subscription that was affected.</param>
    /// <param name="deleted">True if the subscription was deleted.</param>
    public delegate void SubscriptionEventHandler(ISubscription subscription, bool deleted);
}
