// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Forwards a refresh callback's item operations while carrying its revocable source admission.
    /// </summary>
    /// <param name="item">The original subscription-owned item.</param>
    /// <param name="origin">The exact source admitted for this refresh callback.</param>
    /// <param name="session">The session that authorized the refresh.</param>
    /// <param name="authorization">The identity revision that authorized the refresh.</param>
    internal sealed class ConditionRefreshTarget(
        IEventMonitoredItem item,
        NodeManagerEventSources.SourceEmissionOrigin origin,
        ISession? session,
        NotificationAuthorization? authorization) : IEventMonitoredItem
    {
        /// <inheritdoc/>
        public IAsyncNodeManager? NodeManager => item.NodeManager;

        /// <inheritdoc/>
        public ISession Session => item.Session;

        /// <inheritdoc/>
        public IUserIdentity EffectiveIdentity => item.EffectiveIdentity;

        /// <inheritdoc/>
        public uint Id => item.Id;

        /// <inheritdoc/>
        public uint SubscriptionId => item.SubscriptionId;

        /// <inheritdoc/>
        public bool IsDurable => item.IsDurable;

        /// <inheritdoc/>
        public uint ClientHandle => item.ClientHandle;

        /// <inheritdoc/>
        public ISubscription SubscriptionCallback
        {
            get => item.SubscriptionCallback;
            set => item.SubscriptionCallback = value;
        }

        /// <inheritdoc/>
        public NodeHandle? ManagerHandle => item.ManagerHandle;

        /// <inheritdoc/>
        public int MonitoredItemType => item.MonitoredItemType;

        /// <inheritdoc/>
        public bool IsReadyToPublish => item.IsReadyToPublish;

        /// <inheritdoc/>
        public bool IsReadyToTrigger
        {
            get => item.IsReadyToTrigger;
            set => item.IsReadyToTrigger = value;
        }

        /// <inheritdoc/>
        public bool IsResendData => item.IsResendData;

        /// <inheritdoc/>
        public NodeId NodeId => item.NodeId;

        /// <inheritdoc/>
        public MonitoringMode MonitoringMode => item.MonitoringMode;

        /// <inheritdoc/>
        public double SamplingInterval => item.SamplingInterval;

        /// <inheritdoc/>
        public bool MonitoringAllEvents => item.MonitoringAllEvents;

        /// <inheritdoc/>
        public EventFilter? EventFilter => item.EventFilter;

        /// <inheritdoc/>
        public IEventMonitoredItem? EventItem => this;

        /// <inheritdoc/>
        public ISampledDataChangeMonitoredItem? DataChangeItem => null;

        /// <inheritdoc/>
        public bool IsSourceUnavailable => item.IsSourceUnavailable;

        /// <inheritdoc/>
        public bool IsDeleted => item.IsDeleted;

        /// <inheritdoc/>
        public bool IsTerminal => item.IsTerminal;

        /// <inheritdoc/>
        public bool IsRemoved => item.IsRemoved;

        /// <inheritdoc/>
        public bool IsDisposed => item.IsDisposed;

        /// <inheritdoc/>
        public bool IsReadySignaling => item.IsReadySignaling;

        /// <inheritdoc/>
        public bool HasPendingNotifications => item.HasPendingNotifications;

        /// <inheritdoc/>
        public bool TryAcquireReadySignal()
        {
            return item.TryAcquireReadySignal();
        }

        /// <inheritdoc/>
        public void ReleaseReadySignal()
        {
            item.ReleaseReadySignal();
        }

        /// <inheritdoc/>
        public bool SetTriggered()
        {
            return item.SetTriggered();
        }

        /// <inheritdoc/>
        public bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> dataChanges,
            Queue<DiagnosticInfo> dataChangeDiagnostics,
            Queue<QueuedEvent> events,
            uint maxNotificationsPerPublish,
            ILogger logger)
        {
            return item.Publish(context, events, maxNotificationsPerPublish);
        }

        /// <inheritdoc/>
        public void SetupResendDataTrigger()
        {
            item.SetupResendDataTrigger();
        }

        /// <inheritdoc/>
        public ServiceResult GetCreateResult(out MonitoredItemCreateResult result)
        {
            return item.GetCreateResult(out result);
        }

        /// <inheritdoc/>
        public ServiceResult GetModifyResult(out MonitoredItemModifyResult result)
        {
            return item.GetModifyResult(out result);
        }

        /// <inheritdoc/>
        public IStoredMonitoredItem ToStorableMonitoredItem()
        {
            return item.ToStorableMonitoredItem();
        }

        /// <inheritdoc/>
        public MonitoringMode SetMonitoringMode(MonitoringMode monitoringMode)
        {
            return item.SetMonitoringMode(monitoringMode);
        }

        /// <inheritdoc/>
        public void QueueEvent(IFilterTarget instance)
        {
            QueueEventCore(instance, null);
        }

        /// <inheritdoc/>
        public void QueueEvent(IFilterTarget instance, bool bypassFilter)
        {
            QueueEventCore(instance, bypassFilter);
        }

        /// <inheritdoc/>
        public bool Publish(OperationContext context, Queue<QueuedEvent> notifications, uint maxNotificationsPerPublish)
        {
            return item.Publish(context, notifications, maxNotificationsPerPublish);
        }

        /// <inheritdoc/>
        public ServiceResult? ModifyAttributes(
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            uint clientHandle,
            MonitoringFilter originalFilter,
            MonitoringFilter filterToUse,
            Range range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest)
        {
            return item.ModifyAttributes(
                diagnosticsMasks, timestampsToReturn, clientHandle, originalFilter,
                filterToUse, range, samplingInterval, queueSize, discardOldest);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            item.Dispose();
        }

        /// <summary>
        /// Borrows the refresh source through the original virtual queue entry point.
        /// </summary>
        private void QueueEventCore(IFilterTarget instance, bool? bypassFilter)
        {
            if (!origin.TryCaptureForItem(item, out NodeManagerEventSources.SourceEmissionAdmission? emission))
            {
                return;
            }
            using NodeManagerEventSources.SourceEmissionAdmission? admission = emission;
            if (MonitoredItemFastPath.TryGetNative(item, out EventMonitoredItem? concrete))
            {
                concrete.QueueEventIfCurrent(
                    session, authorization, instance, null, null, emission?.Generation, bypassFilter);
            }
            else if (bypassFilter is { } bypass)
            {
                item.QueueEvent(instance, bypass);
            }
            else
            {
                item.QueueEvent(instance);
            }
        }
    }
}
