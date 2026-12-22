// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

// The two halves are owned by ValueMonitoringManager and disposed with it; the accessors
// that return them do not transfer ownership.
#pragma warning disable CA2000

namespace Opc.Ua.Server
{
    /// <summary>
    /// The monitoring of a node manager: push-first, with a shared sampler for the values
    /// that cannot be pushed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every event item and every data-change item whose value is pushed lives in the push
    /// half (one <see cref="MonitoredNode2"/> per node, fed by writes,
    /// <c>ClearChangeMasks</c> and <see cref="MonitoredValue.ReportAsync"/>). The items that
    /// the <see cref="ValueSamplingPolicy"/> samples live in the shared sampler (sampling
    /// groups), created on first use. The decision is made when an item is created,
    /// restored or adopted, and the item stays in its half until it is deleted or released.
    /// </para>
    /// <para>
    /// Value items of variables whose source has a <see cref="VariableValueSource.Monitor"/>
    /// are registered with <see cref="MonitoredValueRegistry"/>, which notifies the source
    /// when monitoring starts, stops or its effective sampling interval changes
    /// (<see cref="FlushAsync"/>).
    /// </para>
    /// <para>
    /// Callers serialize the management calls (the node manager's monitored-item gate), as
    /// for the two halves.
    /// </para>
    /// </remarks>
    internal sealed class ValueMonitoringManager :
        IMonitoredItemManager,
        IMonitoredItemSourceManager,
        ICustomMonitoredItemManager
    {
        /// <summary>
        /// Creates the monitoring of a node manager.
        /// </summary>
        public ValueMonitoringManager(
            IAsyncNodeManager nodeManager,
            IServerInternal server,
            ApplicationConfiguration? configuration,
            ValueSamplingPolicy policy,
            ISystemContext systemContext,
            ILogger logger)
        {
            m_nodeManager = nodeManager;
            m_server = server;
            m_configuration = configuration;
            Policy = policy;
            MonitoredItems = new ConcurrentDictionary<uint, IMonitoredItem>();
            m_push = new MonitoredNodeMonitoredItemManager(nodeManager, server, MonitoredItems);
            Registry = new MonitoredValueRegistry(m_push, systemContext, logger);
        }

        /// <summary>
        /// The sampling policy.
        /// </summary>
        public ValueSamplingPolicy Policy { get; }

        /// <summary>
        /// The registry of monitored values with a source monitor.
        /// </summary>
        public MonitoredValueRegistry Registry { get; }

        /// <inheritdoc/>
        public ConcurrentDictionary<uint, IMonitoredItem> MonitoredItems { get; }

        /// <inheritdoc/>
        public NodeIdDictionary<MonitoredNode2> MonitoredNodes => m_push.MonitoredNodes;

        /// <summary>
        /// The push half.
        /// </summary>
        internal MonitoredNodeMonitoredItemManager Push => m_push;

        /// <summary>
        /// The shared sampler, or <c>null</c> before the first sampled item.
        /// </summary>
        internal SamplingGroupMonitoredItemManager? Sampler => Volatile.Read(ref m_sampler);

        /// <summary>
        /// Whether the policy samples an item of the attribute of the node.
        /// </summary>
        public bool IsSampled(NodeState? node, uint attributeId)
        {
            return Policy switch
            {
                ValueSamplingPolicy.Always => true,
                ValueSamplingPolicy.Never => false,
                _ => attributeId == Attributes.Value &&
                    node is BaseVariableState variable &&
                    !variable.ValueSource.ReportsChanges
            };
        }

        /// <summary>
        /// Whether the item lives in the shared sampler.
        /// </summary>
        public bool IsSampledItem(IMonitoredItem? item)
        {
            return item != null &&
                m_sampledItems.TryGetValue(item.Id, out IMonitoredItem? sampled) &&
                ReferenceEquals(sampled, item);
        }

        /// <summary>
        /// Whether the item holds a reference on the node manager's component cache (items of
        /// the push half do, sampled items do not).
        /// </summary>
        public bool HoldsComponentCacheReference(IMonitoredItem? item)
        {
            return !IsSampledItem(item);
        }

        /// <summary>
        /// The sampling interval a data item with the revised sampling interval gets: a
        /// sampled item's interval is rounded to a rate of the sampling groups.
        /// </summary>
        public double GetGroupSamplingInterval(NodeState? node, uint attributeId, double samplingInterval)
        {
            return IsSampled(node, attributeId)
                ? GetOrCreateSampler().GetGroupSamplingInterval(samplingInterval)
                : samplingInterval;
        }

        /// <summary>
        /// Notifies the value sources of the monitoring changes since the last call.
        /// </summary>
        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            return Registry.FlushAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public void ApplyChanges()
        {
            m_push.ApplyChanges();
            Sampler?.ApplyChanges();
        }

        /// <inheritdoc/>
        public ISampledDataChangeMonitoredItem CreateMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            Range euRange,
            MonitoringFilter filterToUse,
            double samplingInterval,
            uint revisedQueueSize,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache)
        {
            NodeState node = handle.Node;
            bool sampled = IsSampled(node, itemToCreate.ItemToMonitor.AttributeId);
            IMonitoredItemManager half = sampled ? GetOrCreateSampler() : m_push;
            ISampledDataChangeMonitoredItem item = half.CreateMonitoredItem(
                server,
                nodeManager,
                context,
                handle,
                subscriptionId,
                publishingInterval,
                diagnosticsMasks,
                timestampsToReturn,
                itemToCreate,
                euRange,
                filterToUse,
                samplingInterval,
                revisedQueueSize,
                createDurable,
                monitoredItemIdFactory,
                addNodeToComponentCache);
            Registered(item, node, sampled);
            return item;
        }

        /// <inheritdoc/>
        ISampledDataChangeMonitoredItem ICustomMonitoredItemManager.CreateCustomMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            Range euRange,
            MonitoringFilter filterToUse,
            double samplingInterval,
            uint revisedQueueSize,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            Action<ISystemContext, NodeHandle> removeNodeFromComponentCache,
            MonitoredItemFactory factory,
            bool initialValueQueued)
        {
            NodeState node = handle.Node;
            bool sampled = IsSampled(node, itemToCreate.ItemToMonitor.AttributeId);
            ICustomMonitoredItemManager half = sampled ? GetOrCreateSampler() : m_push;
            ISampledDataChangeMonitoredItem item = half.CreateCustomMonitoredItem(
                server,
                nodeManager,
                context,
                handle,
                subscriptionId,
                publishingInterval,
                diagnosticsMasks,
                timestampsToReturn,
                itemToCreate,
                euRange,
                filterToUse,
                samplingInterval,
                revisedQueueSize,
                createDurable,
                monitoredItemIdFactory,
                addNodeToComponentCache,
                removeNodeFromComponentCache,
                factory,
                initialValueQueued);
            Registered(item, node, sampled);
            return item;
        }

        /// <inheritdoc/>
        public ServiceResult? ModifyMonitoredItem(
            ServerSystemContext context,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoringFilter filterToUse,
            Range euRange,
            double samplingInterval,
            uint revisedQueueSize,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoredItemModifyRequest itemToModify)
        {
            ServiceResult? result = HalfOf(monitoredItem).ModifyMonitoredItem(
                context,
                diagnosticsMasks,
                timestampsToReturn,
                filterToUse,
                euRange,
                samplingInterval,
                revisedQueueSize,
                monitoredItem,
                itemToModify);
            Registry.Touch(monitoredItem);
            return result;
        }

        /// <inheritdoc/>
        public StatusCode DeleteMonitoredItem(
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            NodeHandle handle)
        {
            StatusCode result = HalfOf(monitoredItem).DeleteMonitoredItem(context, monitoredItem, handle);
            if (StatusCode.IsGood(result))
            {
                Unregistered(monitoredItem);
            }
            return result;
        }

        /// <inheritdoc/>
        public async ValueTask<(ServiceResult, MonitoringMode?)> SetMonitoringModeAsync(
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode monitoringMode,
            NodeHandle handle,
            CancellationToken cancellationToken = default)
        {
            (ServiceResult, MonitoringMode?) result = await HalfOf(monitoredItem).SetMonitoringModeAsync(
                context, monitoredItem, monitoringMode, handle, cancellationToken).ConfigureAwait(false);
            Registry.Touch(monitoredItem);
            return result;
        }

        /// <inheritdoc/>
        public bool RestoreMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            IStoredMonitoredItem storedMonitoredItem,
            IUserIdentity savedOwnerIdentity,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            out ISampledDataChangeMonitoredItem monitoredItem)
        {
            NodeState node = handle.Node;
            bool sampled = IsSampled(node, storedMonitoredItem.AttributeId);
            IMonitoredItemManager half = sampled ? GetOrCreateSampler() : m_push;
            if (!half.RestoreMonitoredItem(
                server,
                nodeManager,
                context,
                handle,
                storedMonitoredItem,
                savedOwnerIdentity,
                addNodeToComponentCache,
                out monitoredItem))
            {
                return false;
            }
            Registered(monitoredItem, node, sampled);
            return true;
        }

        /// <inheritdoc/>
        public (MonitoredNode2?, ServiceResult) SubscribeToEvents(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe)
        {
            return m_push.SubscribeToEvents(context, source, monitoredItem, unsubscribe);
        }

        /// <inheritdoc/>
        (ServiceResult Result, bool Changed) IMonitoredItemSourceManager.ReleaseSource(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            long sourceRevision,
            Action<ISystemContext, NodeHandle> removeNodeFromComponentCache)
        {
            bool sampled = IsSampledItem(monitoredItem);
            IMonitoredItemSourceManager half = sampled ? GetOrCreateSampler() : m_push;
            (ServiceResult Result, bool Changed) result = half.ReleaseSource(
                context, monitoredItem, sourceRevision, removeNodeFromComponentCache);
            if (result.Changed && ServiceResult.IsGood(result.Result))
            {
                Unregistered(monitoredItem);
            }
            return result;
        }

        /// <inheritdoc/>
        (ServiceResult Result, bool Changed) IMonitoredItemSourceManager.AdoptSource(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            Action<ISystemContext, NodeHandle> removeNodeFromComponentCache,
            long sourceRevision,
            MonitoredItemAdoption? adoption)
        {
            bool sampled = monitoredItem.DataChangeItem is { } dataItem &&
                (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0 &&
                IsSampled(handle.Node, dataItem.AttributeId);
            IMonitoredItemSourceManager half = sampled ? GetOrCreateSampler() : m_push;
            (ServiceResult Result, bool Changed) result = half.AdoptSource(
                context,
                handle,
                monitoredItem,
                addNodeToComponentCache,
                removeNodeFromComponentCache,
                sourceRevision,
                adoption);
            if (result.Changed && ServiceResult.IsGood(result.Result))
            {
                Registered(monitoredItem, handle.Node, sampled);
            }
            return result;
        }

        /// <summary>
        /// Queues a semantic resample in the half that owns the item.
        /// </summary>
        internal bool TryQueueSemanticResample(NodeState source, ISampledDataChangeMonitoredItem item)
        {
            return IsSampledItem(item)
                ? GetOrCreateSampler().TryQueueSemanticResample(source, item)
                : m_push.TryQueueSemanticResample(source, item);
        }

        /// <summary>
        /// Waits for the semantic resamples both halves admitted.
        /// </summary>
        internal async ValueTask WaitForPendingSemanticResamplesAsync(CancellationToken cancellationToken)
        {
            await m_push.WaitForPendingSemanticResamplesAsync(cancellationToken).ConfigureAwait(false);
            SamplingGroupMonitoredItemManager? sampler = Sampler;
            if (sampler != null)
            {
                await sampler.WaitForPendingSemanticResamplesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Registry.Dispose();
            Sampler?.Dispose();
            m_push.Dispose();
            m_sampledItems.Clear();
        }

        private IMonitoredItemManager HalfOf(IMonitoredItem item)
        {
            return IsSampledItem(item) ? GetOrCreateSampler() : m_push;
        }

        private void Registered(IMonitoredItem item, NodeState node, bool sampled)
        {
            if (sampled)
            {
                // the sampler polls the source: its monitor is not started for the item.
                m_sampledItems[item.Id] = item;
                return;
            }
            Registry.Track(item, node);
        }

        private void Unregistered(IMonitoredItem item)
        {
            ((ICollection<KeyValuePair<uint, IMonitoredItem>>)m_sampledItems).Remove(
                new KeyValuePair<uint, IMonitoredItem>(item.Id, item));
            Registry.Untrack(item);
        }

        private SamplingGroupMonitoredItemManager GetOrCreateSampler()
        {
            SamplingGroupMonitoredItemManager? sampler = Volatile.Read(ref m_sampler);
            if (sampler != null)
            {
                return sampler;
            }
            lock (m_samplerLock)
            {
                sampler = m_sampler;
                if (sampler == null)
                {
                    ServerConfiguration? configuration = m_configuration?.ServerConfiguration;
                    var groups = new SamplingGroupManager(
                        m_server,
                        m_nodeManager,
                        (uint)(configuration?.MaxNotificationQueueSize ?? kDefaultMaxQueueSize),
                        (uint)(configuration?.MaxDurableNotificationQueueSize ?? kDefaultMaxDurableQueueSize),
                        configuration?.AvailableSamplingRates.ToArray()!);
                    sampler = new SamplingGroupMonitoredItemManager(m_nodeManager, m_server, groups, MonitoredItems);
                    Volatile.Write(ref m_sampler, sampler);
                }
                return sampler;
            }
        }

        private const int kDefaultMaxQueueSize = 1000;
        private const int kDefaultMaxDurableQueueSize = 200000;
        private readonly IAsyncNodeManager m_nodeManager;
        private readonly IServerInternal m_server;
        private readonly ApplicationConfiguration? m_configuration;
        private readonly MonitoredNodeMonitoredItemManager m_push;
        private readonly Lock m_samplerLock = new();
        private readonly ConcurrentDictionary<uint, IMonitoredItem> m_sampledItems = new();
        private SamplingGroupMonitoredItemManager? m_sampler;
    }

    /// <summary>
    /// The monitored values of a node manager whose source has a
    /// <see cref="VariableValueSource.Monitor"/>: tracks their Value items, computes the
    /// effective sampling interval and sends the start and stop notifications. It is the
    /// <see cref="IMonitoringSink"/> of the values it creates.
    /// </summary>
    internal sealed partial class MonitoredValueRegistry : IMonitoringSink, IDisposable
    {
        /// <summary>
        /// Creates the registry.
        /// </summary>
        public MonitoredValueRegistry(
            MonitoredNodeMonitoredItemManager push,
            ISystemContext systemContext,
            ILogger logger)
        {
            m_push = push;
            m_systemContext = systemContext;
            m_logger = logger;
        }

        /// <summary>
        /// The monitored value of a variable, or <c>null</c> when it is not monitored.
        /// </summary>
        public MonitoredValue? Find(NodeId variableId)
        {
            lock (m_lock)
            {
                return m_entries.TryGetValue(variableId, out Entry? entry) && entry.Started
                    ? entry.Value
                    : null;
            }
        }

        /// <summary>
        /// Adds a data-change item to the monitored value of its variable, when the variable's
        /// source has a monitor.
        /// </summary>
        public void Track(IMonitoredItem item, NodeState node)
        {
            if (item.DataChangeItem is not { AttributeId: Attributes.Value } ||
                node is not BaseVariableState variable)
            {
                return;
            }
            VariableValueSource source = variable.ValueSource;
            if (source.Monitor is not { } monitor)
            {
                return;
            }
            lock (m_lock)
            {
                if (!m_entries.TryGetValue(variable.NodeId, out Entry? entry) ||
                    !ReferenceEquals(entry.Value.Variable, variable))
                {
                    if (entry != null)
                    {
                        // the variable was replaced: the old entry stops with its items.
                        m_retired.Add(entry);
                        foreach (uint id in entry.Items.Keys)
                        {
                            m_itemEntries.Remove(id);
                        }
                        entry.Items.Clear();
                    }
                    object? address = source is ExternalValueSource external ? external.Address : null;
                    entry = new Entry(new MonitoredValue(variable, address, this), monitor);
                    m_entries[variable.NodeId] = entry;
                }
                entry.Items[item.Id] = item;
                m_itemEntries[item.Id] = entry;
                m_dirty.Add(entry);
            }
        }

        /// <summary>
        /// Marks the monitored value of the item for recalculation (sampling interval or
        /// monitoring mode changed).
        /// </summary>
        public void Touch(IMonitoredItem item)
        {
            lock (m_lock)
            {
                if (m_itemEntries.TryGetValue(item.Id, out Entry? entry))
                {
                    m_dirty.Add(entry);
                }
            }
        }

        /// <summary>
        /// Removes a data-change item from its monitored value.
        /// </summary>
        public void Untrack(IMonitoredItem item)
        {
            lock (m_lock)
            {
                if (m_itemEntries.TryGetValue(item.Id, out Entry? entry) &&
                    entry.Items.TryGetValue(item.Id, out IMonitoredItem? tracked) &&
                    ReferenceEquals(tracked, item))
                {
                    entry.Items.Remove(item.Id);
                    m_itemEntries.Remove(item.Id);
                    m_dirty.Add(entry);
                }
            }
        }

        /// <summary>
        /// Forgets every monitored value without notifying the sources (shutdown).
        /// </summary>
        public void Clear()
        {
            lock (m_lock)
            {
                foreach (Entry entry in m_entries.Values)
                {
                    entry.Value.SetMonitored(false);
                }
                m_entries.Clear();
                m_itemEntries.Clear();
                m_dirty.Clear();
                m_retired.Clear();
            }
        }

        /// <summary>
        /// Sends the start and stop notifications for the monitored values that changed
        /// since the last call: one call per monitor and direction. Notifications of the
        /// registry never overlap.
        /// </summary>
        public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            if (!HasPending())
            {
                return;
            }
            await m_flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Dictionary<IValueMonitor, List<MonitoredValue>>? starts = null;
                Dictionary<IValueMonitor, List<MonitoredValue>>? stops = null;
                lock (m_lock)
                {
                    foreach (Entry entry in m_retired)
                    {
                        if (entry.Started)
                        {
                            entry.Started = false;
                            entry.Value.SetMonitored(false);
                            Add(ref stops, entry);
                        }
                    }
                    m_retired.Clear();

                    foreach (Entry entry in m_dirty)
                    {
                        double interval = double.MaxValue;
                        bool active = false;
                        foreach (IMonitoredItem item in entry.Items.Values)
                        {
                            if (item.MonitoringMode == MonitoringMode.Disabled)
                            {
                                continue;
                            }
                            active = true;
                            interval = Math.Min(interval, Math.Max(0, item.SamplingInterval));
                        }

                        if (!active)
                        {
                            if (entry.Started)
                            {
                                entry.Started = false;
                                entry.Value.SetMonitored(false);
                                Add(ref stops, entry);
                            }
                            if (entry.Items.Count == 0 &&
                                m_entries.TryGetValue(entry.Value.Variable.NodeId, out Entry? current) &&
                                ReferenceEquals(current, entry))
                            {
                                m_entries.Remove(entry.Value.Variable.NodeId);
                            }
                            continue;
                        }

                        if (!entry.Started || entry.Value.SamplingInterval != interval)
                        {
                            entry.Value.SetSamplingInterval(interval);
                            entry.Started = true;
                            entry.Value.SetMonitored(true);
                            Add(ref starts, entry);
                        }
                    }
                    m_dirty.Clear();
                }

                await NotifyAsync(stops, starts).ConfigureAwait(false);
            }
            finally
            {
                m_flushGate.Release();
            }
        }

        /// <summary>
        /// Stops every started monitored value (shutdown): the monitors get the stop
        /// notifications they need to release device subscriptions or polling.
        /// </summary>
        public async ValueTask StopAllAsync()
        {
            await m_flushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Dictionary<IValueMonitor, List<MonitoredValue>>? stops = null;
                lock (m_lock)
                {
                    foreach (Entry entry in m_retired.Concat(m_entries.Values))
                    {
                        if (entry.Started)
                        {
                            entry.Started = false;
                            entry.Value.SetMonitored(false);
                            Add(ref stops, entry);
                        }
                    }
                    m_retired.Clear();
                    m_dirty.Clear();
                }
                await NotifyAsync(stops, null).ConfigureAwait(false);
            }
            finally
            {
                m_flushGate.Release();
            }
        }

        /// <summary>
        /// Sends committed start and stop notifications. The transitions are already
        /// recorded, so the request that caused them cannot cancel them: every monitor is
        /// notified, and a failing monitor does not keep the others from theirs.
        /// </summary>
        private async ValueTask NotifyAsync(
            Dictionary<IValueMonitor, List<MonitoredValue>>? stops,
            Dictionary<IValueMonitor, List<MonitoredValue>>? starts)
        {
            var context = new NodeCallbackContext(m_systemContext, CancellationToken.None);
            if (stops != null)
            {
                foreach (KeyValuePair<IValueMonitor, List<MonitoredValue>> stop in stops)
                {
                    try
                    {
                        await stop.Key.StopMonitoringAsync(context, stop.Value.ToArray()).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        m_logger.ValueMonitorFailed(e, "stop", stop.Value.Count);
                    }
                }
            }
            if (starts != null)
            {
                foreach (KeyValuePair<IValueMonitor, List<MonitoredValue>> start in starts)
                {
                    try
                    {
                        await start.Key.StartMonitoringAsync(context, start.Value.ToArray()).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        m_logger.ValueMonitorFailed(e, "start", start.Value.Count);
                    }
                }
            }
        }

        /// <inheritdoc/>
        public ValueTask OnValueChangedAsync(
            MonitoredValue source,
            DataValue value,
            CancellationToken cancellationToken)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            BaseVariableState variable = source.Variable;
            if (!m_push.MonitoredNodes.TryGetValue(variable.NodeId, out MonitoredNode2? monitoredNode) ||
                !ReferenceEquals(monitoredNode.Node, variable))
            {
                return default;
            }
            return monitoredNode.OnValueReportedAsync(m_systemContext, variable, value, cancellationToken);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Clear();
            m_flushGate.Dispose();
        }

        private bool HasPending()
        {
            lock (m_lock)
            {
                return m_dirty.Count != 0 || m_retired.Count != 0;
            }
        }

        private static void Add(ref Dictionary<IValueMonitor, List<MonitoredValue>>? map, Entry entry)
        {
            map ??= [];
            if (!map.TryGetValue(entry.Monitor, out List<MonitoredValue>? values))
            {
                map[entry.Monitor] = values = [];
            }
            values.Add(entry.Value);
        }

        private sealed class Entry(MonitoredValue value, IValueMonitor monitor)
        {
            public MonitoredValue Value { get; } = value;

            public IValueMonitor Monitor { get; } = monitor;

            public Dictionary<uint, IMonitoredItem> Items { get; } = [];

            public bool Started { get; set; }
        }

        private readonly MonitoredNodeMonitoredItemManager m_push;
        private readonly ISystemContext m_systemContext;
        private readonly ILogger m_logger;
        private readonly Lock m_lock = new();
        private readonly SemaphoreSlim m_flushGate = new(1, 1);
        private readonly Dictionary<NodeId, Entry> m_entries = [];
        private readonly Dictionary<uint, Entry> m_itemEntries = [];
        private readonly HashSet<Entry> m_dirty = [];
        private readonly List<Entry> m_retired = [];
    }

    /// <summary>
    /// Log messages of value monitoring.
    /// </summary>
    internal static partial class ValueMonitoringLog
    {
        [LoggerMessage(EventId = ServerEventIds.ValueMonitoring + 0, Level = LogLevel.Warning,
            Message = "A value monitor failed to {Direction} monitoring of {Count} value(s).")]
        public static partial void ValueMonitorFailed(
            this ILogger logger, Exception exception, string direction, int count);
    }
}
