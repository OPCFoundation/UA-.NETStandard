// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// An object which periodically reads the items and updates the cache.
    /// </summary>
    public class SamplingGroup : IDisposable
    {
        /// <summary>
        /// Creates a new instance of a sampling group.
        /// </summary>
        public SamplingGroup(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            List<SamplingRateGroup> samplingRates,
            OperationContext context,
            double samplingInterval,
            IUserIdentity? savedOwnerIdentity = null)
            : this(
                server,
                nodeManager,
                samplingRates,
                context,
                samplingInterval,
                savedOwnerIdentity,
                timeProvider: null)
        {
        }

        /// <summary>
        /// Creates a new instance of a sampling group with an explicit
        /// <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="nodeManager">The owning node manager.</param>
        /// <param name="samplingRates">The supported sampling-rate groups.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="samplingInterval">The requested sampling interval.</param>
        /// <param name="savedOwnerIdentity">Owner identity for sessionless groups.</param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used for the sampling-loop pacing
        /// and for the wall-clock fallback timestamp emitted when a sampled
        /// read returns no value. When <c>null</c>, the time provider exposed
        /// by the server (via <see cref="ITimeProviderProvider"/>) is used,
        /// falling back to <see cref="TimeProvider.System"/>.
        /// </param>
        public SamplingGroup(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            List<SamplingRateGroup> samplingRates,
            OperationContext context,
            double samplingInterval,
            IUserIdentity? savedOwnerIdentity,
            TimeProvider? timeProvider)
        {
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_metrics = NodeManagerMetrics.Of(server);
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            m_logger = server.Telemetry.CreateLogger<SamplingGroup>();
            // whoever waits for the work decides how long.
            m_backgroundWork = new BackgroundTaskScope(
                nameof(SamplingGroup), server.Telemetry, drainTimeout: Timeout.InfiniteTimeSpan);
            m_nodeManager = nodeManager ?? throw new ArgumentNullException(nameof(nodeManager));
            m_providerHost = nodeManager as NodeProviderNodeManager;
            m_systemContextTemplate = new ServerSystemContext(server);
            m_samplingRates = samplingRates ??
                throw new ArgumentNullException(nameof(samplingRates));
            m_session = context.Session;
            if (m_session == null)
            {
                m_effectiveIdentity =
                    savedOwnerIdentity
                    ?? throw new ArgumentNullException(
                        nameof(savedOwnerIdentity),
                        "Either a context with a Session or an owner identity need to be provided");
            }
            m_diagnosticsMask = context.DiagnosticsMask & DiagnosticsMasks.OperationAll;
            m_samplingInterval = AdjustSamplingInterval(samplingInterval);

            m_itemsToAdd = [];
            m_itemsToRemove = [];
            m_items = [];
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Signal only: Dispose is synchronous. An in-flight sample
                // stops at its next await once the token trips.
                m_backgroundWork.Dispose();

                // cancel outside the lock: cancellation runs the callbacks registered
                // on the token, which may belong to node-manager read hooks.
                CancellationTokenSource? samplingCts;
                Task? samplingTask;
                lock (m_lock)
                {
                    (samplingCts, samplingTask) = DetachSamplingLoop();
                }

                CancelSamplingLoop(samplingCts, samplingTask);
                TrackWork?.Invoke(m_backgroundWork.DisposeAsync().AsTask());
            }
        }

        /// <summary>
        /// Receives the work of the group that may still call the node manager after the group
        /// stopped, so that the owner can wait for it. May be called while holding the lock.
        /// </summary>
        internal Action<Task>? TrackWork { get; init; }

        /// <summary>
        /// Starts the sampling loop which periodically reads the items in the group.
        /// </summary>
        /// <remarks>
        /// The loop waits asynchronously between samples, so an idle group does not
        /// hold a thread.
        /// </remarks>
        public void Startup()
        {
            lock (m_lock)
            {
                StopSamplingLoop();

                var samplingCts = new CancellationTokenSource();
                m_samplingCts = samplingCts;
                CancellationToken token = samplingCts.Token;
                double samplingInterval = m_samplingInterval;
                Task samplingTask = Task.Run(
                    () => SampleMonitoredItemsAsync(samplingInterval, samplingCts, token).AsTask(),
                    CancellationToken.None);
                m_samplingTask = samplingTask;
                TrackWork?.Invoke(samplingTask);
            }
        }

        /// <summary>
        /// Stops the sampling loop.
        /// </summary>
        public void Shutdown()
        {
            lock (m_lock)
            {
                StopSamplingLoop();
                m_items.Clear();
                m_firstSamples.Clear();
                m_itemSnapshot = null;
            }
        }

        /// <summary>
        /// Changes whenever a cached role permission verdict of an item may be stale: the role
        /// permissions of a node or the default permissions of a namespace changed. The defaults
        /// are observed through the server-wide <see cref="DefaultPermissionsVersion"/>, not a
        /// subscription per group.
        /// </summary>
        private long PermissionEpoch =>
            (DefaultPermissionsVersion.Get(m_server, ref m_defaultPermissionsVersion)?.Value ?? 0) +
            NodeState.RolePermissionsVersion;

        /// <summary>
        /// Stops the running sampling loop. Must be called while holding the lock.
        /// </summary>
        /// <remarks>
        /// The loop is detached at once, so it stops sampling at its next cycle, but its
        /// token is cancelled on the thread pool: cancellation runs the callbacks that
        /// node-manager read hooks registered on the token, which must not run under the
        /// group lock or the lock of a <see cref="SamplingGroupManager"/> applying changes.
        /// </remarks>
        private void StopSamplingLoop()
        {
            (CancellationTokenSource? samplingCts, Task? samplingTask) = DetachSamplingLoop();
            if (samplingCts != null)
            {
                _ = Task.Run(() => CancelSamplingLoop(samplingCts, samplingTask), CancellationToken.None);
            }
        }

        /// <summary>
        /// Detaches the running sampling loop from the group. Must be called while
        /// holding the lock.
        /// </summary>
        private (CancellationTokenSource?, Task?) DetachSamplingLoop()
        {
            CancellationTokenSource? samplingCts = m_samplingCts;
            Task? samplingTask = m_samplingTask;
            m_samplingCts = null;
            m_samplingTask = null;
            return (samplingCts, samplingTask);
        }

        /// <summary>
        /// Cancels a detached sampling loop and releases its token source once the
        /// loop has observed the cancellation.
        /// </summary>
        private void CancelSamplingLoop(CancellationTokenSource? samplingCts, Task? samplingTask)
        {
            if (samplingCts == null)
            {
                return;
            }

            try
            {
                samplingCts.Cancel();
            }
            catch (AggregateException ex)
            {
                // a callback registered on the token by a read hook threw. It must not
                // abort applying the changes of this or other groups, nor leak the source.
                m_logger.SamplingLoopCancellationFailed(ex);
            }

            if (samplingTask == null || samplingTask.IsCompleted)
            {
                samplingCts.Dispose();
                return;
            }

            _ = samplingTask.ContinueWith(
                (_, state) => ((CancellationTokenSource)state!).Dispose(),
                samplingCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Checks if the monitored item can be handled by the group.
        /// </summary>
        /// <returns>
        /// True if the item was added to the group.
        /// </returns>
        /// <remarks>
        /// The ApplyChanges() method must be called to actually start sampling the item.
        /// </remarks>
        public bool StartMonitoring(
            OperationContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            IUserIdentity? savedOwnerIdentity = null)
        {
            return StartMonitoring(context, monitoredItem, savedOwnerIdentity, initialValueQueued: false);
        }

        /// <summary>
        /// Checks if the monitored item can be handled by the group.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="savedOwnerIdentity">Owner identity for sessionless groups.</param>
        /// <param name="initialValueQueued">
        /// True when the caller already queued the initial value of the item, so the
        /// immediate sample taken by <see cref="ApplyChanges"/> is skipped.
        /// </param>
        internal bool StartMonitoring(
            OperationContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            IUserIdentity? savedOwnerIdentity,
            bool initialValueQueued)
        {
            lock (m_lock)
            {
                if (MeetsGroupCriteria(context, monitoredItem, savedOwnerIdentity))
                {
                    // an item that is still sampled by this group but was marked for
                    // removal by an earlier modification simply stays in the group.
                    if (m_itemsToRemove.Remove(monitoredItem) &&
                        m_items.ContainsKey(monitoredItem.Id))
                    {
                        monitoredItem.SetSamplingInterval(m_samplingInterval);
                        return true;
                    }

                    if (!m_itemsToAdd.Contains(monitoredItem))
                    {
                        m_itemsToAdd.Add(monitoredItem);
                    }

                    if (initialValueQueued)
                    {
                        m_itemsWithInitialValue.Add(monitoredItem.Id);
                    }

                    monitoredItem.SetSamplingInterval(m_samplingInterval);
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Checks if the monitored item can still be handled by the group.
        /// </summary>
        /// <returns>
        /// False if the item has be marked for removal from the group.
        /// </returns>
        /// <remarks>
        /// The ApplyChanges() method must be called to actually stop sampling the item.
        /// </remarks>
        public bool ModifyMonitoring(
            OperationContext context,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            lock (m_lock)
            {
                // an item added by StartMonitoring but not yet applied is still owned by
                // this group; it must leave the pending additions when it moves to another
                // group, otherwise both groups end up sampling it.
                if (m_itemsToAdd.Contains(monitoredItem))
                {
                    if (MeetsGroupCriteria(context, monitoredItem))
                    {
                        monitoredItem.SetSamplingInterval(m_samplingInterval);
                        return true;
                    }

                    m_itemsToAdd.Remove(monitoredItem);
                    m_itemsWithInitialValue.Remove(monitoredItem.Id);
                    return false;
                }

                if (m_items.ContainsKey(monitoredItem.Id))
                {
                    if (MeetsGroupCriteria(context, monitoredItem))
                    {
                        m_itemsToRemove.Remove(monitoredItem);
                        monitoredItem.SetSamplingInterval(m_samplingInterval);
                        return true;
                    }

                    if (!m_itemsToRemove.Contains(monitoredItem))
                    {
                        m_itemsToRemove.Add(monitoredItem);
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Stops monitoring the item.
        /// </summary>
        /// <returns>
        /// Returns true if the items was marked for removal from the group.
        /// </returns>
        public bool StopMonitoring(ISampledDataChangeMonitoredItem monitoredItem)
        {
            lock (m_lock)
            {
                if (m_itemsToAdd.Remove(monitoredItem))
                {
                    m_itemsWithInitialValue.Remove(monitoredItem.Id);
                    return true;
                }

                if (m_items.ContainsKey(monitoredItem.Id))
                {
                    m_itemsToRemove.Add(monitoredItem);
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Updates the group by apply any pending changes.
        /// </summary>
        /// <returns>
        /// Returns true if the group has no more items and can be dropped.
        /// </returns>
        public bool ApplyChanges()
        {
            lock (m_lock)
            {
                // add items.
                var itemsToSample = new List<ISampledDataChangeMonitoredItem>();
                List<ISampledDataChangeMonitoredItem>? itemsToSampleLater = null;
                FirstSample? firstSample = m_providerHost == null ? null : new FirstSample();
                FirstSample? laterSample = null;
                FirstSample? initialValue = null;
                long now = m_timeProvider.GetTimestamp();

                for (int ii = 0; ii < m_itemsToAdd.Count; ii++)
                {
                    ISampledDataChangeMonitoredItem monitoredItem = m_itemsToAdd[ii];
                    if (!m_items.TryAdd(monitoredItem.Id, monitoredItem))
                    {
                        continue;
                    }

                    // an item whose initial value the caller already queued is not
                    // sampled again right away (Part 4 5.13.2.1: queued once).
                    bool isSampledNow = monitoredItem.MonitoringMode != MonitoringMode.Disabled &&
                        !m_itemsWithInitialValue.Contains(monitoredItem.Id);
                    if (isSampledNow && GetEarliestRead(monitoredItem) > now)
                    {
                        // the group it has left has just read it.
                        (itemsToSampleLater ??= []).Add(monitoredItem);
                        m_firstSamples[monitoredItem.Id] = laterSample ??= new FirstSample();
                        continue;
                    }
                    if (isSampledNow)
                    {
                        itemsToSample.Add(monitoredItem);
                    }
                    if (firstSample != null)
                    {
                        m_firstSamples[monitoredItem.Id] = isSampledNow
                            ? firstSample
                            : initialValue ??= new FirstSample
                            {
                                NextSample = GetNextSample(now)
                            };
                    }
                }

                if (m_itemsToAdd.Count > 0 || m_itemsToRemove.Count > 0)
                {
                    m_itemSnapshot = null;
                }

                m_itemsToAdd.Clear();
                m_itemsWithInitialValue.Clear();

                // collect first sample.
                if (itemsToSample.Count > 0)
                {
                    TakeFirstSample(itemsToSample, firstSample);
                }
                if (itemsToSampleLater != null)
                {
                    m_backgroundWork.Run(
                        nameof(TakeFirstSamplesWhenDueAsync),
                        ct => TakeFirstSamplesWhenDueAsync(itemsToSampleLater, laterSample!, ct));
                }

                // remove items.
                for (int ii = 0; ii < m_itemsToRemove.Count; ii++)
                {
                    m_items.Remove(m_itemsToRemove[ii].Id);
                    m_firstSamples.Remove(m_itemsToRemove[ii].Id);
                }

                m_itemsToRemove.Clear();

                // start the group if it is not running.
                if (m_samplingTask == null && m_items.Count > 0)
                {
                    Startup();
                }
                // stop the group if it is running.
                else if (m_items.Count == 0)
                {
                    Shutdown();
                }

                // can be shutdown if no items left.
                return m_items.Count == 0;
            }
        }

        /// <summary>
        /// Waits until the server runs. The items of stored subscriptions are restored before that, when the
        /// node managers may not be ready to be read yet.
        /// </summary>
        internal static async ValueTask WaitUntilRunningAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            while (!server.IsRunning)
            {
                await Task.Delay(kServerPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Samples items that joined the group in the background, without waiting for its next cycle, or as
        /// soon as the server runs.
        /// </summary>
        /// <param name="items">The items.</param>
        /// <param name="firstSample">The first sample of the items of a raw provider.</param>
        private void TakeFirstSample(List<ISampledDataChangeMonitoredItem> items, FirstSample? firstSample)
        {
            m_backgroundWork.Run(
                nameof(DoSampleAsync),
                async ct =>
                {
                    if (!m_server.IsRunning)
                    {
                        await WaitUntilRunningAsync(m_server, ct).ConfigureAwait(false);
                        lock (m_lock)
                        {
                            items = items.FindAll(item =>
                                m_items.TryGetValue(item.Id, out ISampledDataChangeMonitoredItem? current) &&
                                ReferenceEquals(current, item));
                        }
                    }
                    long started = m_timeProvider.GetTimestamp();
                    try
                    {
                        await DoSampleAsync(items, loopCts: null, firstSample, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (m_lock)
                        {
                            firstSample?.NextSample = GetNextSample(
                                Math.Max(started, Volatile.Read(ref m_lastProviderRead)));
                        }
                    }
                });
        }

        /// <summary>
        /// Takes the first sample of items that another group has just sampled, as soon as their variables
        /// may be read again. The items that are due together are sampled together.
        /// </summary>
        /// <param name="items">The items.</param>
        /// <param name="waiting">Marks the items as long as they wait.</param>
        /// <param name="cancellationToken">Ends the wait.</param>
        private async ValueTask TakeFirstSamplesWhenDueAsync(
            List<ISampledDataChangeMonitoredItem> items,
            FirstSample waiting,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                var due = new List<ISampledDataChangeMonitoredItem>();
                var later = new List<ISampledDataChangeMonitoredItem>();
                var firstSample = new FirstSample();
                long now = m_timeProvider.GetTimestamp();
                long next = long.MaxValue;
                lock (m_lock)
                {
                    foreach (ISampledDataChangeMonitoredItem item in items)
                    {
                        // an item that has left the group, and maybe joined it again, is not this one's any more.
                        if (!m_firstSamples.TryGetValue(item.Id, out FirstSample? current) ||
                            !ReferenceEquals(current, waiting))
                        {
                            continue;
                        }
                        // a cycle of the other group that had begun before can have read the item since.
                        long earliest = GetEarliestRead(item);
                        if (earliest > now)
                        {
                            later.Add(item);
                            next = Math.Min(next, earliest);
                            continue;
                        }
                        due.Add(item);
                        m_firstSamples[item.Id] = firstSample;
                    }
                }
                if (due.Count > 0)
                {
                    TakeFirstSample(due, firstSample);
                }
                if (later.Count == 0)
                {
                    return;
                }
                items = later;
                // the delay counts in whole milliseconds.
                TimeSpan delay = SamplingSchedule.ToTimeSpan(next - now, m_timeProvider.TimestampFrequency) +
                    TimeSpan.FromMilliseconds(1);
                await Task.Delay(delay < s_longestDelay ? delay : s_longestDelay, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// When an item may be read again at the earliest: the provider can tell how fast it may be sampled,
        /// and that also counts for an item that is sampled at another rate from now on.
        /// </summary>
        /// <returns>A timestamp, or 0 when nothing limits the next read.</returns>
        private long GetEarliestRead(ISampledDataChangeMonitoredItem item)
        {
            if (m_providerHost == null ||
                !MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
            {
                return 0;
            }
            double minimumInterval = native.DeclaredMinimumInterval;
            long lastRead = native.LastSourceRead;
            return minimumInterval > 0 && lastRead > 0 ? lastRead + ToTicks(minimumInterval) : 0;
        }

        /// <summary>
        /// Decides right before a raw provider is asked which items it is asked for, and remembers when that
        /// was. The checks before the read can take long, and meanwhile the loop can have been stopped, or an
        /// item can have left the group, maybe to join it again. At any time one pass of one group may read an
        /// item: the pass for its first sample, and after that the loop. The next one counts from the last read,
        /// so the variable is never read sooner than its provider allows.
        /// </summary>
        /// <typeparam name="TItems">The list or the array the pass has.</typeparam>
        /// <param name="items">The items of the pass, by the index of their operation.</param>
        /// <param name="enabled">Cleared for the items that are left out.</param>
        /// <param name="operations">The operations the provider would be asked for.</param>
        /// <param name="loopCts">The token source of the loop that takes the sample, or null.</param>
        /// <param name="firstSample">The first sample the pass takes, or null for a pass of the loop.</param>
        /// <param name="cancellationToken">The token of the pass.</param>
        /// <returns>The operations to ask the provider for.</returns>
        private ReadOnlyMemory<ReadOperation> AdmitProviderReads<TItems>(
            TItems items,
            bool[] enabled,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationTokenSource? loopCts,
            FirstSample? firstSample,
            CancellationToken cancellationToken)
            where TItems : IReadOnlyList<ISampledDataChangeMonitoredItem>
        {
            lock (m_lock)
            {
                long now = m_timeProvider.GetTimestamp();
                bool isStopped = IsSamplingStopped(loopCts, cancellationToken);
                HashSet<uint>? leaving = m_itemsToRemove.Count == 0
                    ? null
                    : [.. m_itemsToRemove.Select(item => item.Id)];
                List<ReadOperation>? admitted = null;
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    ReadOperation operation = operations.Span[ii];
                    ISampledDataChangeMonitoredItem item = items[operation.Index];
                    m_firstSamples.TryGetValue(item.Id, out FirstSample? owner);
                    if (!isStopped &&
                        m_items.TryGetValue(item.Id, out ISampledDataChangeMonitoredItem? current) &&
                        ReferenceEquals(current, item) &&
                        leaving?.Contains(item.Id) != true &&
                        ReferenceEquals(owner, firstSample))
                    {
                        if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
                        {
                            native.MarkSourceRead(now);
                        }
                        admitted?.Add(operation);
                        continue;
                    }
                    if (admitted == null)
                    {
                        admitted = new List<ReadOperation>(operations.Length);
                        for (int jj = 0; jj < ii; jj++)
                        {
                            admitted.Add(operations.Span[jj]);
                        }
                    }
                    enabled[operation.Index] = false;
                    operation.SetError(StatusCodes.BadNothingToDo);
                }
                if (admitted is not { Count: 0 })
                {
                    Volatile.Write(ref m_lastProviderRead, now);
                }
                return admitted?.ToArray() ?? operations;
            }
        }

        /// <summary>
        /// The items of the next cycle, in an array that stays the same until they change. The caller
        /// holds the lock.
        /// </summary>
        private ISampledDataChangeMonitoredItem[] GetItemsToSample()
        {
            if (m_firstSamples.Count > 0)
            {
                long now = m_timeProvider.GetTimestamp();
                foreach (uint id in m_firstSamples
                    .Where(entry => entry.Value.NextSample <= now)
                    .Select(entry => entry.Key)
                    .ToArray())
                {
                    m_firstSamples.Remove(id);
                    m_itemSnapshot = null;
                }
            }
            return m_itemSnapshot ??= m_firstSamples.Count == 0
                ? [.. m_items.Values]
                : [.. m_items.Values.Where(item => !m_firstSamples.ContainsKey(item.Id))];
        }

        /// <summary>
        /// When the loop may sample an item whose first value is read at the timestamp: an interval later.
        /// An earlier cycle leaves the item out.
        /// </summary>
        private long GetNextSample(long read)
        {
            return read + ToTicks(m_samplingInterval);
        }

        /// <summary>
        /// The shortest time between two reads of the items, in ticks, or <c>null</c> when a cycle that is
        /// late is made up for. A raw provider can tell how fast a node may be sampled: its host then never
        /// reads the node sooner, however late the last cycle was.
        /// </summary>
        private long? GetMinimumReadInterval(ISampledDataChangeMonitoredItem[] items)
        {
            if (m_providerHost == null)
            {
                return null;
            }
            double minimumInterval = 0;
            foreach (ISampledDataChangeMonitoredItem item in items)
            {
                if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
                {
                    minimumInterval = Math.Max(minimumInterval, native.DeclaredMinimumInterval);
                }
            }
            // the delay counts in whole milliseconds, so it can end up to one early.
            return minimumInterval > 0 ? ToTicks(minimumInterval + 1) : null;
        }

        private long ToTicks(double milliseconds)
        {
            return (long)Math.Ceiling(milliseconds * m_timeProvider.TimestampFrequency / 1000.0);
        }

        /// <summary>
        /// When the first item of a group is due whose items all have their first value only, or
        /// <c>null</c> while that value is still read. The cycles of such a group follow that item, so
        /// it does not lose one because its timer was a little early. The caller holds the lock.
        /// </summary>
        private long? GetFirstDeadline()
        {
            if (m_firstSamples.Count == 0)
            {
                return null;
            }
            long nextSample = m_firstSamples.Values.Min(firstSample => firstSample.NextSample);
            return nextSample == long.MaxValue ? null : nextSample;
        }

        /// <summary>
        /// The first value of items that joined the group of a raw provider. Reading a provider can
        /// take long, so the loop leaves the items out until the value is queued: it could overtake an
        /// older one otherwise. It then samples them no earlier than their interval allows.
        /// </summary>
        private sealed class FirstSample
        {
            /// <summary>
            /// When the loop may sample the items; not before the first value was read.
            /// </summary>
            public long NextSample { get; set; } = long.MaxValue;
        }

        /// <summary>
        /// Checks if the item meets the group's criteria.
        /// </summary>
        private bool MeetsGroupCriteria(
            OperationContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            IUserIdentity? savedOwnerIdentity = null)
        {
            // can only sample variables.
            if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.DataChange) == 0)
            {
                return false;
            }

            // can't sample disabled items.
            if (monitoredItem.MonitoringMode == MonitoringMode.Disabled)
            {
                return false;
            }

            // check sampling interval.
            if (AdjustSamplingInterval(monitoredItem.SamplingInterval) != m_samplingInterval)
            {
                return false;
            }

            if (m_session == null)
            {
                // fallback to compare user Identity if session is not set.
                if (!m_effectiveIdentity!.Equals(savedOwnerIdentity))
                {
                    return false;
                }
            }
            // compare session
            else if (context?.SessionId != m_session.Id)
            {
                return false;
            }

            // check the diagnostics marks.
            return context != null &&
                m_diagnosticsMask == (context.DiagnosticsMask & DiagnosticsMasks.OperationAll);
        }

        /// <summary>
        /// Ensures the requested sampling interval lines up with one of the supported sampling rates.
        /// </summary>
        private double AdjustSamplingInterval(double samplingInterval)
        {
            return AdjustSamplingInterval(m_samplingRates, samplingInterval);
        }

        /// <summary>
        /// Lines the requested sampling interval up with one of the supported sampling rates,
        /// which is the sampling interval an item gets in the group.
        /// </summary>
        internal static double AdjustSamplingInterval(
            List<SamplingRateGroup> samplingRates,
            double samplingInterval)
        {
            samplingInterval = SubscriptionManager.CalculateRevisedSamplingInterval(
                samplingInterval, 0, MinimumSamplingIntervals.Continuous, 0);
            foreach (SamplingRateGroup samplingRate in samplingRates)
            {
                if (double.IsNaN(samplingRate.Start) || double.IsInfinity(samplingRate.Start) || samplingRate.Start < 0)
                {
                    continue;
                }
                // groups are ordered by start rate.
                if (samplingInterval <= samplingRate.Start)
                {
                    return Math.Min(samplingRate.Start, int.MaxValue);
                }

                if (!(samplingRate.Increment > 0) ||
                    double.IsInfinity(samplingRate.Increment) ||
                    samplingRate.Count < 0)
                {
                    continue;
                }

                // a count of 0 means the group has no limit: every interval beyond the
                // start is rounded up to a multiple of the increment, so client chosen
                // intervals cannot create an unbounded number of groups.
                double maxSamplingRate = samplingRate.Count == 0
                    ? int.MaxValue
                    : samplingRate.Start + (samplingRate.Increment * samplingRate.Count);
                if (samplingInterval > maxSamplingRate)
                {
                    continue;
                }

                // find sampling rate within rate group.
                if (samplingInterval == maxSamplingRate)
                {
                    return Math.Min(maxSamplingRate, int.MaxValue);
                }

                double steps = Math.Ceiling((samplingInterval - samplingRate.Start) / samplingRate.Increment);
                double revised = samplingRate.Start + (steps * samplingRate.Increment);
                return Math.Min(Math.Max(samplingInterval, revised), int.MaxValue);
            }

            return samplingInterval;
        }

        /// <summary>
        /// Periodically checks if the sessions have timed out.
        /// </summary>
        private async ValueTask SampleMonitoredItemsAsync(
            double samplingInterval,
            CancellationTokenSource samplingCts,
            CancellationToken cancellationToken)
        {
            try
            {
                m_logger.ServerNameThreadStarted(Thread.CurrentThread.Name);

                int sleepCycle = Convert.ToInt32(samplingInterval, CultureInfo.InvariantCulture);
                var loop = new SamplingLoop(this, samplingCts);

                // the group begins with the server, and ends once the server does not run any more.
                await WaitUntilRunningAsync(m_server, cancellationToken).ConfigureAwait(false);
                long frequency = m_timeProvider.TimestampFrequency;
                var schedule = SamplingSchedule.Create(samplingInterval, frequency, m_timeProvider.GetTimestamp());

                while (m_server.IsRunning && !cancellationToken.IsCancellationRequested)
                {
                    long startTimestamp = m_timeProvider.GetTimestamp();

                    // wait till next sample without holding a thread.
                    try
                    {
                        long remaining = schedule.GetWait(startTimestamp);
                        if (remaining > 0)
                        {
                            await Task.Delay(
                                SamplingSchedule.ToTimeSpan(remaining, frequency),
                                cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            // catching up: let other work run between back-to-back samples.
                            await Task.Yield();
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    // get current items to sample; the snapshot is rebuilt only when items
                    // were added or removed.
                    ISampledDataChangeMonitoredItem[] items;
                    long? firstDeadline = null;

                    lock (m_lock)
                    {
                        // a detached loop stops even before its token is cancelled.
                        if (!ReferenceEquals(m_samplingCts, samplingCts))
                        {
                            break;
                        }

                        items = GetItemsToSample();
                        if (items.Length == 0)
                        {
                            firstDeadline = GetFirstDeadline();
                        }
                    }

                    if (firstDeadline is { } deadline)
                    {
                        // the delay counts in whole milliseconds.
                        schedule.Restart(deadline + (frequency / 1000));
                        continue;
                    }

                    // sample the values.
                    long? minimumReadInterval = GetMinimumReadInterval(items);
                    if (items.Length > 0)
                    {
                        await loop.SampleAsync(items, cancellationToken).ConfigureAwait(false);
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (schedule.Advance(m_timeProvider.GetTimestamp()))
                    {
                        // the samples take longer than the interval, or the process stalled
                        int delay = (int)m_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
                        m_logger.WARNINGSamplingGroupCannotSampleFastEnoughTimeToSample(delay, sleepCycle);
                    }
                    if (minimumReadInterval is { } interval)
                    {
                        schedule.PutOff(Volatile.Read(ref m_lastProviderRead) + interval);
                    }
                }

                m_logger.ServerNameThreadExitedNormally(Thread.CurrentThread.Name);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // stopped before the server ran.
            }
            catch (Exception e)
            {
                m_logger.ServerSampleMonitoredItemsThreadExitedUnexpectedly(e);
            }
        }

        /// <summary>
        /// Samples the values of the items.
        /// </summary>
        /// <param name="items">The items to sample.</param>
        /// <param name="loopCts">
        /// The token source of the sampling loop that takes the sample, or null for a sample
        /// outside the loop; a loop sample stops as soon as that loop is detached from the group.
        /// </param>
        /// <param name="firstSample">
        /// The first sample of items of a raw provider, or null for a sample of the loop.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask DoSampleAsync(
            List<ISampledDataChangeMonitoredItem> items,
            CancellationTokenSource? loopCts,
            FirstSample? firstSample,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // read values for all enabled items.
                if (items != null && items.Count > 0)
                {
                    bool admitted = TryAdmitSample(out var emission);
                    using var emissionLease = emission;
                    if (!admitted)
                    {
                        return;
                    }
                    if (m_session == null)
                    {
                        // if session of the Sampling group is not set yet, adopt the session of the first monitored item.
                        m_session = items[0].Session;
                    }

                    // TransferSubscriptions moves items to another session without regrouping them,
                    // so every item is read and permission-checked as its current owner.
                    foreach (IGrouping<object?, ISampledDataChangeMonitoredItem> owned in items
                        .GroupBy(item => (object?)item.Session ?? item.EffectiveIdentity))
                    {
                        List<ISampledDataChangeMonitoredItem> ownedItems = [.. owned];
                        await SampleItemsAsync(ownedItems, loopCts, firstSample, emission, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // the group was stopped while sampling.
            }
            catch (Exception e)
            {
                m_logger.ServerUnexpectedErrorSamplingValues(e);
            }
        }

        /// <summary>
        /// Admits a sampling pass, unless the node manager was replaced or removed.
        /// </summary>
        /// <param name="emission">
        /// The admission the pass holds. The retirement of the node manager waits for it without a
        /// limit. The host of a raw provider waits for the reads itself, up to a limit, so its samples
        /// are admitted only when they are queued, see <see cref="QueueSample"/>.
        /// </param>
        private bool TryAdmitSample(out NodeManagerEventSources.SourceEmissionAdmission? emission)
        {
            bool admitted = NodeManagerEventSources.TryCaptureItemEmission(
                m_server, m_nodeManager, null, out emission);
            if (m_providerHost != null)
            {
                emission?.Dispose();
                emission = null;
            }
            return admitted;
        }

        /// <summary>
        /// Reads and queues the values of items owned by the session of the context.
        /// </summary>
        private async ValueTask SampleItemsAsync(
            List<ISampledDataChangeMonitoredItem> items,
            CancellationTokenSource? loopCts,
            FirstSample? firstSample,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission,
            CancellationToken cancellationToken)
        {
            long sampleTime = GetSampleTime();
            _ = MonitoredReadAuthorization.TryRefreshIdentity(m_server, items[0].Session);
            // The weak subscriber entry owns this context; callers must not dispose it.
            // TODO: Remove suppression when CA2000 recognizes shared context ownership.
#pragma warning disable CA2000
            OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(items[0], m_diagnosticsMask);
#pragma warning restore CA2000
            if (m_providerHost != null)
            {
                var readable = new List<ISampledDataChangeMonitoredItem>(items.Count);
                foreach (ISampledDataChangeMonitoredItem item in items)
                {
                    if (!await DenyBeforeReadAsync(
                        item, context, loopCts, sampleTime, sourceEmission, cancellationToken).ConfigureAwait(false))
                    {
                        readable.Add(item);
                    }
                }
                items = readable;
                if (items.Count == 0)
                {
                    return;
                }
            }
            int count = items.Count;
            var itemsToRead = new ReadValueId[count];
            var handles = new NodeHandle?[count];
            var indexRanges = new NumericRange[count];
            var values = new DataValue[count];
            var errors = new ServiceResult[count];

            // each item is read through the handle its node manager returned for it.
            for (int ii = 0; ii < count; ii++)
            {
                itemsToRead[ii] = items[ii].GetReadValueId();
                handles[ii] = items[ii].ManagerHandle;
                indexRanges[ii] = items[ii].IndexRange;
            }

            var batch = new OperationBatch<ReadValueId, DataValue>(itemsToRead, handles, null, values, errors)
            {
                IndexRanges = indexRanges
            };
            var operations = new ReadOperation[count];
            for (int ii = 0; ii < count; ii++)
            {
                operations[ii] = new ReadOperation(batch, ii);
            }

            // read values.
            bool[]? enabled = null;
            if (m_providerHost != null)
            {
                bool[] admitted = enabled = new bool[count];
                admitted.AsSpan().Fill(true);
                await m_providerHost.ReadAsync(
                    context,
                    0,
                    operations,
                    reads => AdmitProviderReads(items, admitted, reads, loopCts, firstSample, cancellationToken),
                    reportsFailures: true,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await m_nodeManager.ReadAsync(context, 0, operations, cancellationToken).ConfigureAwait(false);
            }
            for (int ii = 0; ii < count; ii++)
            {
                if (enabled?[ii] == false)
                {
                    continue;
                }
                if (itemsToRead[ii].AttributeId == Attributes.UserWriteMask)
                {
                    (values[ii], errors[ii]) = await RestrictUserWriteMaskAsync(
                        context, itemsToRead[ii].NodeId, values[ii], errors[ii], cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            ServerSystemContext systemContext = GetSampleSystemContext(context);
            // update monitored items, unless the group stopped while reading: its items
            // may already be deleted.
            for (int ii = 0; ii < items.Count; ii++)
            {
                if (enabled?[ii] == false)
                {
                    continue;
                }
                if (IsSamplingStopped(loopCts, cancellationToken))
                {
                    return;
                }

                ServiceResult permissionResult = await ValidatePermissionAsync(
                    context, itemsToRead[ii].NodeId, itemsToRead[ii].AttributeId, cancellationToken)
                    .ConfigureAwait(false);

                (permissionResult, _, _) = await ValidateSampleReadAccessAsync(
                    items[ii], ResolveSampledNode(items[ii]), context, systemContext, permissionResult, cancellationToken)
                    .ConfigureAwait(false);

                // the group may have stopped while the permission check was suspended.
                if (IsSamplingStopped(loopCts, cancellationToken))
                {
                    return;
                }

                QueueSample(
                    items[ii], context, values[ii], errors[ii], permissionResult, sampleTime, sourceEmission);
            }
        }

        /// <summary>
        /// When a pass over items of a raw provider begins, or 0 for another node manager. The provider can
        /// answer a pass late. Meanwhile an item can have left the group, maybe to join it again, and have
        /// been sampled anew: what this pass has for it is out of date then, see <see cref="QueueSample"/>.
        /// </summary>
        private long GetSampleTime()
        {
            return m_providerHost == null ? 0 : m_timeProvider.GetTimestamp();
        }

        /// <summary>
        /// Gets the stable system-context copy for this sampling group and subscriber.
        /// </summary>
        private ServerSystemContext GetSampleSystemContext(OperationContext context)
        {
            return context.Execution.GetSystemContext(context,
                (m_nodeManager as AsyncCustomNodeManager)?.SystemContext ?? m_systemContextTemplate);
        }

        /// <summary>
        /// Queues the denial of an item whose subscriber may not read it, so that a raw provider is
        /// not read on behalf of that user. It can also change the access while it reads the value,
        /// so the items it was read for are checked once more after that.
        /// </summary>
        /// <returns>Whether the item is not read in this cycle.</returns>
        private async ValueTask<bool> DenyBeforeReadAsync(
            ISampledDataChangeMonitoredItem item,
            OperationContext context,
            CancellationTokenSource? loopCts,
            long sampleTime,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission,
            CancellationToken cancellationToken)
        {
            ServiceResult permission = await ValidatePermissionAsync(
                context, item.NodeId, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (!ServiceResult.IsBad(permission))
            {
                return false;
            }
            if (!IsSamplingStopped(loopCts, cancellationToken))
            {
                QueueSample(item, context, default, permission, permission, sampleTime, sourceEmission);
            }
            return true;
        }

        /// <summary>
        /// Checks the permission a sample of an attribute needs. When a raw provider throws instead of telling
        /// it, only the item it was asked for fails. For the Value its host checks the permission together with
        /// the AccessLevel, right before the read and once more after it, so the provider is not asked here.
        /// </summary>
        private ValueTask<ServiceResult> ValidatePermissionAsync(
            OperationContext context,
            NodeId nodeId,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            if (m_providerHost != null && attributeId == Attributes.Value)
            {
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            }
            ValueTask<ServiceResult> validation = m_nodeManager.ValidateRolePermissionsAsync(
                context, nodeId, MonitoredReadAuthorization.PermissionFor(attributeId), cancellationToken);
            return m_providerHost == null || validation.IsCompletedSuccessfully
                ? validation
                : ReportFailureAsync(m_providerHost, validation, cancellationToken);

            static async ValueTask<ServiceResult> ReportFailureAsync(
                NodeProviderNodeManager host,
                ValueTask<ServiceResult> validation,
                CancellationToken cancellationToken)
            {
                try
                {
                    return await validation.ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    NodeProviderNodeManager.IsProviderFailure(exception, cancellationToken))
                {
                    return host.ReportSampleFailure(exception);
                }
            }
        }

        /// <summary>
        /// Restricts a UserWriteMask to what the permissions of the user allow. When a raw provider throws
        /// instead of telling them, only the item it was asked for fails.
        /// </summary>
        private async ValueTask<(DataValue Value, ServiceResult Error)> RestrictUserWriteMaskAsync(
            OperationContext context,
            NodeId nodeId,
            DataValue value,
            ServiceResult error,
            CancellationToken cancellationToken)
        {
            try
            {
                value = await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                    m_nodeManager, context, nodeId, Attributes.UserWriteMask, value, cancellationToken)
                    .ConfigureAwait(false);
                return (value, error);
            }
            catch (Exception exception) when (
                m_providerHost != null && NodeProviderNodeManager.IsProviderFailure(exception, cancellationToken))
            {
                return (default, m_providerHost.ReportSampleFailure(exception));
            }
        }

        /// <summary>
        /// Resolves the exact sampled source, leaving provider-specific handles to their existing
        /// contracts. The host of a raw provider checks the access with the metadata of the provider,
        /// also when the provider keeps a node in its handle.
        /// </summary>
        private NodeState? ResolveSampledNode(ISampledDataChangeMonitoredItem item)
        {
            if (m_providerHost != null)
            {
                return null;
            }
            return item.ManagerHandle is { } handle
                ? handle.Node
                : (m_nodeManager as AsyncCustomNodeManager)?.Find(item.NodeId);
        }

        /// <summary>
        /// Checks that a sampling pass still belongs to the current item owner. A session that no
        /// <see cref="SessionManager"/> created never owns a pass.
        /// </summary>
        private static bool IsCurrentOwner(ISampledDataChangeMonitoredItem item, OperationContext context)
        {
            ISession? session = item.Session;
            return ReferenceEquals(context.Session, session) &&
                ReferenceEquals(context.UserIdentity, session?.EffectiveIdentity ?? item.EffectiveIdentity) &&
                (session is null ||
                (context.ChannelContext?.SecureChannelId ?? string.Empty) ==
                    (session.SecureChannelId ?? string.Empty)) &&
                (session is null ||
                    (Session.Resolve(session) is { } runtime &&
                        ReferenceEquals(context.NotificationAuthorization, runtime.NotificationAuthorization)));
        }

        /// <summary>
        /// Reuses only an exact-source grant for the current owner and permission epoch.
        /// </summary>
        private bool TryReuseSampleReadAccess(
            ISampledDataChangeMonitoredItem item,
            NodeState node,
            OperationContext context,
            in PermissionVerdict verdict,
            [NotNullWhen(true)] out ServiceResult? result)
        {
            result = null;
            bool reused = verdict.Read != null &&
                ReferenceEquals(verdict.ReadNode, node) &&
                verdict.Epoch == PermissionEpoch &&
                IsCurrentOwner(item, context) &&
                MonitoredReadVerdict.TryReuse(
                    verdict.Read, m_server, m_nodeManager, node, item.AttributeId,
                    MonitoredReadInputs.Capture(item.Session, node), out result);
            if (reused)
            {
                m_metrics?.VerdictReused(NodeManagerMetrics.SampledPath);
            }
            return reused;
        }

        /// <summary>
        /// Rechecks a sampled source and retains a grant only while all captured inputs remain current.
        /// </summary>
        private async ValueTask<(ServiceResult Result, MonitoredReadVerdict? Verdict, long Epoch)>
            ValidateSampleReadAccessAsync(
            ISampledDataChangeMonitoredItem item,
            NodeState? node,
            OperationContext readContext,
            ServerSystemContext systemContext,
            ServiceResult permission,
            CancellationToken cancellationToken)
        {
            if (ServiceResult.IsBad(permission))
            {
                return (permission, null, 0);
            }
            // A session that no SessionManager created is an unknown session: no grants,
            // also for a provider-specific handle.
            if (item.Session is not null && Session.Resolve(item.Session) is null)
            {
                return (StatusCodes.BadUserAccessDenied, null, 0);
            }
            if (node == null)
            {
                // Provider-specific non-NodeState handles retain their existing Read and role validation contracts.
                // A raw provider can change the access to the node while it reads the value.
                if (m_providerHost == null)
                {
                    return (permission, null, 0);
                }
                try
                {
                    permission = await m_providerHost.ValidateReadAccessAsync(
                        readContext, item.ManagerHandle, item.AttributeId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    NodeProviderNodeManager.IsProviderFailure(exception, cancellationToken))
                {
                    permission = m_providerHost.ReportSampleFailure(exception);
                }
                return (permission, null, 0);
            }
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A session that no SessionManager created is an unknown session: no grants.
                    if (!IsCurrentOwner(item, readContext) ||
                        item.Session?.HasStaleIdentity() == true ||
                        (item.Session is not null && Session.Resolve(item.Session) is null))
                    {
                        return (StatusCodes.BadUserAccessDenied, null, 0);
                    }
                    MonitoredReadInputs inputs = MonitoredReadInputs.Capture(item.Session, node);
                    long epoch = PermissionEpoch;
                    m_metrics?.VerdictValidated(NodeManagerMetrics.SampledPath);
                    (ServiceResult result, MonitoredReadVerdict? verdict) = await MonitoredReadVerdict.ValidateAsync(
                        m_server, m_nodeManager, node, systemContext, item.AttributeId, inputs, cancellationToken)
                        .ConfigureAwait(false);
                    if (IsCurrentOwner(item, readContext) &&
                        inputs.IsCurrent(item.Session, node) &&
                        epoch == PermissionEpoch)
                    {
                        return (result, verdict, epoch);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                return (StatusCodes.BadShutdown, null, 0);
            }
            catch (ServiceResultException error)
            {
                return (error.Result, null, 0);
            }
            catch (Exception error) when (
                error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                return (ServiceResult.Create(
                    error, StatusCodes.BadUnexpectedError, "A sampled Value read authorization failed."), null, 0);
            }
        }

        /// <summary>
        /// Queues a sampled value, or the error of a failed permission check, on an item. A sample of a
        /// raw provider is not queued when the provider was replaced or removed while it was read, or when
        /// the item already has a sample that was taken after it.
        /// </summary>
        private void QueueSample(
            ISampledDataChangeMonitoredItem item,
            OperationContext context,
            DataValue value,
            ServiceResult error,
            ServiceResult permissionResult,
            long sampleTime,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission)
        {
            NodeManagerEventSources.SourceEmissionAdmission? sampleEmission = null;
            if (m_providerHost != null &&
                !NodeManagerEventSources.TryCaptureItemEmission(m_server, m_nodeManager, null, out sampleEmission))
            {
                return;
            }
            using var emissionLease = sampleEmission;
            if (ServiceResult.IsBad(permissionResult))
            {
                value = DataValue.FromStatusCode(
                    permissionResult.StatusCode,
                    m_timeProvider.GetUtcNow().UtcDateTime);
                error = permissionResult;
            }
            else if (value.IsNull)
            {
                value = DataValue.FromStatusCode(
                    StatusCodes.BadInternalError,
                    m_timeProvider.GetUtcNow().UtcDateTime);
            }

            if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? concreteItem))
            {
                concreteItem.QueueValueIfCurrent(
                    context,
                    value,
                    error,
                    sourceEmission: sourceEmission ?? sampleEmission,
                    sampleTime: sampleTime);
            }
            else
            {
                item.QueueValue(value, error);
            }
        }

        /// <summary>
        /// True when the sample must not be queued: its token is cancelled, or it belongs to a
        /// sampling loop that was detached from the group and whose cancellation is still
        /// pending on the thread pool.
        /// </summary>
        private bool IsSamplingStopped(CancellationTokenSource? loopCts, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            // the loop is detached under the lock; a stale read only delays the stop by one item.
            return loopCts != null && !ReferenceEquals(Volatile.Read(ref m_samplingCts), loopCts);
        }

        /// <summary>
        /// The state that one sampling loop keeps between its cycles: the partitions of its
        /// items, each with the read requests and results of its items and the role permission
        /// verdicts of their last validation.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Each loop owns its state, so a detached loop that still finishes a cycle cannot
        /// interfere with its successor.
        /// </para>
        /// <para>
        /// A group whose cycle does not fit comfortably into its sampling interval on one worker
        /// is sampled in up to <see cref="MaxPartitions"/> partitions in parallel, so its sampling
        /// capacity scales with the cores of the server instead of being bound to one. The loop
        /// measures how long its partitions take and adapts their number about once per second;
        /// a group that one worker samples in time stays in one partition, which is the cheapest
        /// way to sample it.
        /// </para>
        /// <para>
        /// The Read permission of an item is validated when the item joins the loop and again
        /// whenever its Session, effective identity or node handle changed, the RolePermissions or
        /// UserRolePermissions of a node changed, or the default permissions of a namespace changed.
        /// Independently of these signals, every item is revalidated about once per
        /// <see cref="kPermissionRevalidationPeriod"/>, spread over the cycles, which bounds
        /// the delay for permissions that a node manager computes without a change signal. The
        /// items of a raw provider are validated for every sample.
        /// </para>
        /// </remarks>
        private sealed class SamplingLoop
        {
            public SamplingLoop(SamplingGroup group, CancellationTokenSource loopCts)
            {
                m_group = group;
                m_loopCts = loopCts;
                // round down, so that no verdict is used for longer than the period.
                double cycles = Math.Floor(kPermissionRevalidationPeriod / Math.Max(group.m_samplingInterval, 1));
                m_revalidationStride = (int)Math.Min(Math.Max(cycles, 1), int.MaxValue);
                m_intervalTicks = group.m_samplingInterval * group.m_timeProvider.TimestampFrequency / 1000.0;
                // evaluate about once per second, but at least every cycle of a slow group.
                m_window = (int)Math.Min(Math.Max(Math.Round(kPartitionWindow / Math.Max(group.m_samplingInterval, 1)), 1), 1000);
                // an overloaded group whose cycles take longer than their interval ends its window
                // after the same wall time, so it is split as early as a group that keeps up.
                m_windowTicks = (long)(kPartitionWindow * group.m_timeProvider.TimestampFrequency / 1000.0);
                m_partitionCount = Math.Max(group.FixedPartitions ?? 1, 1);
            }

            /// <summary>
            /// Reads and queues the values of the enabled items.
            /// </summary>
            /// <remarks>
            /// The items are split into contiguous partitions that are sampled in parallel, each
            /// on its own worker, with the same deadline. Every item belongs to exactly one
            /// partition and the next cycle starts only after all partitions finished, so the
            /// samples of an item stay in order.
            /// </remarks>
            public async ValueTask SampleAsync(
                ISampledDataChangeMonitoredItem[] items,
                CancellationToken cancellationToken)
            {
                if (!ReferenceEquals(items, m_items))
                {
                    try
                    {
                        Reset(items);
                    }
                    catch (Exception e)
                    {
                        // an item failed to provide its read request: retry in the next cycle.
                        m_items = null;
                        m_partitions = [];
                        m_group.m_logger.ServerUnexpectedErrorSamplingValues(e);
                        return;
                    }
                }

                long cycle = m_cycle++;
                long start = m_group.m_timeProvider.GetTimestamp();
                SamplingPartition[] partitions = m_partitions;
                if (partitions.Length == 1)
                {
                    await partitions[0].SampleAsync(cycle, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // start the other partitions on the thread pool and sample the first one on
                    // this thread; a partition never throws, so all of them are awaited.
                    Task[] others = m_others;
                    for (int ii = 1; ii < partitions.Length; ii++)
                    {
                        others[ii - 1] = partitions[ii].Start(cycle, cancellationToken);
                    }

                    await partitions[0].SampleAsync(cycle, cancellationToken).ConfigureAwait(false);
                    await Task.WhenAll(others).ConfigureAwait(false);
                    Array.Clear(others, 0, others.Length);
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    long work = 0;
                    for (int ii = 0; ii < partitions.Length; ii++)
                    {
                        work += partitions[ii].Elapsed;
                    }

                    Adapt(m_group.m_timeProvider.GetTimestamp() - start, work);
                }
            }

            /// <summary>
            /// Accumulates the duration of a cycle and, once per evaluation window, changes the
            /// number of partitions when the cycles need more workers or fewer would do.
            /// </summary>
            /// <param name="wall">The ticks from the start to the end of the cycle.</param>
            /// <param name="work">The ticks the partitions of the cycle took, summed up.</param>
            private void Adapt(long wall, long work)
            {
                m_windowWall += wall;
                m_windowWork += work;
                if (++m_windowCycles < m_window && m_windowWall < m_windowTicks)
                {
                    return;
                }

                double averageWall = (double)m_windowWall / m_windowCycles;
                double averageWork = (double)m_windowWork / m_windowCycles;
                m_windowCycles = 0;
                m_windowWall = 0;
                m_windowWork = 0;

                if (m_group.FixedPartitions != null || m_items == null)
                {
                    return;
                }

                int count = m_adapter.Next(
                    m_partitionCount,
                    averageWall,
                    averageWork,
                    m_intervalTicks,
                    GetMaxPartitions(m_items.Length, m_group.MinPartitionSize, m_group.MaxPartitions));
                if (count != m_partitionCount)
                {
                    m_group.m_logger.SamplingGroupPartitionsChanged(
                        m_group.m_samplingInterval, m_items.Length, m_partitionCount, count);
                    m_partitionCount = count;
                    Split(m_items, m_partitions, count);
                }
            }

            /// <summary>
            /// Splits the items into partitions after items were added to or removed from the group.
            /// </summary>
            private void Reset(ISampledDataChangeMonitoredItem[] items)
            {
                m_items = items;
                int count = m_group.FixedPartitions ??
                    Math.Min(m_partitionCount, GetMaxPartitions(items.Length, m_group.MinPartitionSize, m_group.MaxPartitions));
                m_partitionCount = Math.Max(Math.Min(count, Math.Max(items.Length, 1)), 1);
                m_adapter.Reset();
                Split(items, previous: null, m_partitionCount);
            }

            /// <summary>
            /// Splits the items into <paramref name="count"/> contiguous partitions. When the
            /// items did not change, the read requests and permission verdicts of the previous
            /// partitions are carried over, so a new split does not revalidate every item.
            /// </summary>
            private void Split(ISampledDataChangeMonitoredItem[] items, SamplingPartition[]? previous, int count)
            {
                ReadValueId[]? readValueIds = null;
                PermissionVerdict[]? verdicts = null;
                if (previous != null)
                {
                    readValueIds = new ReadValueId[items.Length];
                    verdicts = new PermissionVerdict[items.Length];
                    int offset = 0;
                    foreach (SamplingPartition partition in previous)
                    {
                        offset = partition.CopyStateTo(readValueIds, verdicts, offset);
                    }
                }

                var partitions = new SamplingPartition[count];
                for (int ii = 0; ii < count; ii++)
                {
                    int start = (int)((long)items.Length * ii / count);
                    int end = (int)((long)items.Length * (ii + 1) / count);
                    partitions[ii] = new SamplingPartition(
                        m_group,
                        m_loopCts,
                        m_revalidationStride,
                        start,
                        count == 1 ? items : items.AsSpan(start, end - start).ToArray(),
                        readValueIds?.AsSpan(start, end - start).ToArray(),
                        verdicts?.AsSpan(start, end - start).ToArray());
                }

                m_partitions = partitions;
                m_others = count > 1 ? new Task[count - 1] : [];
            }

            private readonly SamplingGroup m_group;
            private readonly CancellationTokenSource m_loopCts;
            private readonly int m_revalidationStride;
            private readonly double m_intervalTicks;
            private readonly int m_window;
            private readonly long m_windowTicks;
            private long m_cycle;
            private readonly PartitionCountAdapter m_adapter = new();
            private int m_partitionCount;
            private int m_windowCycles;
            private long m_windowWall;
            private long m_windowWork;
            private ISampledDataChangeMonitoredItem[]? m_items;
            private SamplingPartition[] m_partitions = [];
            private Task[] m_others = [];
        }

        /// <summary>
        /// The most partitions a group of <paramref name="itemCount"/> items is sampled in: no
        /// partition has fewer than <paramref name="minPartitionSize"/> items, and there are at
        /// most <paramref name="maxPartitions"/>.
        /// </summary>
        internal static int GetMaxPartitions(int itemCount, int minPartitionSize, int maxPartitions)
        {
            int bySize = minPartitionSize <= 1 ? itemCount : itemCount / minPartitionSize;
            return Math.Max(Math.Min(bySize, maxPartitions), 1);
        }

        /// <summary>
        /// Decides the number of partitions for the next cycles from the measured ones.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A cycle that takes more than <see cref="kSplitUtilization"/> of the interval is split
        /// further, into as many partitions as its work needs to take
        /// <see cref="kTargetUtilization"/> of the interval per partition. The work of a cycle
        /// is the time all its partitions took, summed up; it includes the overhead of running
        /// in parallel, so a split is only undone when fewer partitions fit again with that
        /// overhead. A shrink also keeps the slowest partition, scaled to the new count, at the
        /// target, so a group whose cost is uneven over its items does not flap.
        /// </para>
        /// <para>
        /// Between the two thresholds the count stays, which keeps a group from flapping
        /// between counts. A group that one worker samples in time stays in one partition.
        /// </para>
        /// </remarks>
        /// <param name="current">The current number of partitions.</param>
        /// <param name="averageWall">The average ticks from start to end of a cycle.</param>
        /// <param name="averageWork">The average ticks of all partitions of a cycle, summed up.</param>
        /// <param name="intervalTicks">The sampling interval in ticks.</param>
        /// <param name="maxPartitions">The most partitions the group may have.</param>
        internal static int GetAdaptedPartitionCount(
            int current,
            double averageWall,
            double averageWork,
            double intervalTicks,
            int maxPartitions)
        {
            if (!(intervalTicks > 0) || maxPartitions <= 1)
            {
                return 1;
            }

            double needed = Math.Ceiling(averageWork / (intervalTicks * kTargetUtilization));
            int desired = (int)Math.Min(Math.Max(needed, 1), maxPartitions);
            if (averageWall > intervalTicks * kSplitUtilization)
            {
                // too slow: at least one more partition, even when the work underestimates it.
                return Math.Min(Math.Max(desired, current + 1), maxPartitions);
            }

            if (desired < current)
            {
                // the summed work hides an uneven split: the slowest partition sets the wall
                // time. Merging n into m partitions gives each about n / m of the old ones, so
                // shrink only as far as the slowest one is predicted to stay at the target.
                double predicted = Math.Ceiling(averageWall * current / (intervalTicks * kTargetUtilization));
                desired = (int)Math.Min(Math.Max(predicted, desired), current);
            }

            return Math.Min(desired, Math.Min(current, maxPartitions));
        }

        /// <summary>
        /// Adapts the number of partitions of a sampling loop window by window and remembers a
        /// shrink that had to be undone.
        /// </summary>
        /// <remarks>
        /// <see cref="GetAdaptedPartitionCount"/> predicts the slowest partition after a shrink,
        /// but the cost of the items can concentrate where the new boundaries cut it badly. A
        /// shrink that the next window splits again therefore sets a floor: the group is not
        /// shrunk below the count it shrank from until its work drops by
        /// <see cref="kShrinkRetryWorkDrop"/>, so an uneven load settles after one attempt.
        /// </remarks>
        internal sealed class PartitionCountAdapter
        {
            /// <summary>
            /// Decides the number of partitions for the next window.
            /// </summary>
            /// <param name="current">The current number of partitions.</param>
            /// <param name="averageWall">The average ticks from start to end of a cycle.</param>
            /// <param name="averageWork">The average ticks of all partitions of a cycle, summed up.</param>
            /// <param name="intervalTicks">The sampling interval in ticks.</param>
            /// <param name="maxPartitions">The most partitions the group may have.</param>
            public int Next(int current, double averageWall, double averageWork, double intervalTicks, int maxPartitions)
            {
                if (m_floor > 0 && averageWork < m_floorWork * (1 - kShrinkRetryWorkDrop))
                {
                    // the load dropped: a shrink may fit now.
                    m_floor = 0;
                }

                int count = GetAdaptedPartitionCount(current, averageWall, averageWork, intervalTicks, maxPartitions);
                if (m_shrunkFrom > 0 && count > current)
                {
                    // the last shrink overran: do not try it again at this load.
                    m_floor = Math.Min(m_shrunkFrom, maxPartitions);
                    m_floorWork = m_shrunkWork;
                }

                m_shrunkFrom = 0;
                if (count < current && m_floor > 0)
                {
                    count = Math.Min(Math.Max(count, m_floor), current);
                }

                if (count < current)
                {
                    m_shrunkFrom = current;
                    m_shrunkWork = averageWork;
                }

                return count;
            }

            /// <summary>
            /// Forgets the history after the items of the group changed.
            /// </summary>
            public void Reset()
            {
                m_floor = 0;
                m_shrunkFrom = 0;
            }

            private int m_floor;
            private double m_floorWork;
            private int m_shrunkFrom;
            private double m_shrunkWork;
        }

        /// <summary>
        /// The share by which the work of a group must drop before a shrink that overran is
        /// tried again.
        /// </summary>
        private const double kShrinkRetryWorkDrop = 0.25;

        /// <summary>
        /// A contiguous slice of the items of a sampling loop with the state it keeps between
        /// cycles: the read requests and results of its items, and the role permission verdicts
        /// of their last validation.
        /// </summary>
        private sealed class SamplingPartition
        {
            public SamplingPartition(
                SamplingGroup group,
                CancellationTokenSource loopCts,
                int revalidationStride,
                int offset,
                ISampledDataChangeMonitoredItem[] items,
                ReadValueId[]? readValueIds = null,
                PermissionVerdict[]? verdicts = null)
            {
                m_group = group;
                m_loopCts = loopCts;
                m_revalidationStride = revalidationStride;
                // revalidation slots follow the group-wide index of an item, so that a split
                // or merge does not move an item to a later slot.
                m_slotOffset = offset % revalidationStride;
                m_items = items;
                if (readValueIds == null)
                {
                    readValueIds = new ReadValueId[items.Length];
                    for (int ii = 0; ii < items.Length; ii++)
                    {
                        readValueIds[ii] = items[ii].GetReadValueId();
                    }
                }

                m_readValueIds = readValueIds;
                m_samplesUserWriteMask = Array.Exists(
                    readValueIds, static read => read.AttributeId == Attributes.UserWriteMask);
                m_values = new DataValue[items.Length];
                m_errors = new ServiceResult[items.Length];
                m_handles = new NodeHandle?[items.Length];
                var indexRanges = new NumericRange[items.Length];
                for (int ii = 0; ii < items.Length; ii++)
                {
                    indexRanges[ii] = items[ii].IndexRange;
                }
                m_batch = new OperationBatch<ReadValueId, DataValue>(m_readValueIds, m_handles, null, m_values, m_errors)
                {
                    IndexRanges = indexRanges
                };
                m_operations = new ReadOperation[items.Length];
                m_enabled = new bool[items.Length];
                m_verdicts = verdicts ?? new PermissionVerdict[items.Length];
                m_run = RunAsync;
                m_admitReads = reads => m_group.AdmitProviderReads(
                    m_items, m_enabled, reads, m_loopCts, firstSample: null, m_pendingToken);
            }

            /// <summary>
            /// The ticks the last cycle of the partition took.
            /// </summary>
            public long Elapsed { get; private set; }

            /// <summary>
            /// Copies the read requests and permission verdicts of the items to the given
            /// position of a whole-group copy.
            /// </summary>
            /// <returns>The position after the items of this partition.</returns>
            public int CopyStateTo(ReadValueId[] readValueIds, PermissionVerdict[] verdicts, int offset)
            {
                Array.Copy(m_readValueIds, 0, readValueIds, offset, m_readValueIds.Length);
                Array.Copy(m_verdicts, 0, verdicts, offset, m_verdicts.Length);
                return offset + m_readValueIds.Length;
            }

            /// <summary>
            /// Samples the partition on the thread pool.
            /// </summary>
            public Task Start(long cycle, CancellationToken cancellationToken)
            {
                m_pendingCycle = cycle;
                m_pendingToken = cancellationToken;
                return Task.Run(m_run, CancellationToken.None);
            }

            private Task RunAsync()
            {
                return SampleAsync(m_pendingCycle, m_pendingToken).AsTask();
            }

            /// <summary>
            /// Reads and queues the values of the enabled items.
            /// </summary>
            public async ValueTask SampleAsync(long cycle, CancellationToken cancellationToken)
            {
                long start = m_group.m_timeProvider.GetTimestamp();
                m_pendingToken = cancellationToken;
                try
                {
                    await SampleItemsAsync(cycle, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // the group was stopped while sampling.
                }
                catch (Exception e)
                {
                    m_group.m_logger.ServerUnexpectedErrorSamplingValues(e);

                    // a failed cycle may have skipped the scheduled revalidation of its items:
                    // validate all of them again in the next cycle, so that repeated failures
                    // cannot keep a cached verdict alive past its revalidation period.
                    Array.Clear(m_verdicts, 0, m_verdicts.Length);
                }
                finally
                {
                    Elapsed = m_group.m_timeProvider.GetTimestamp() - start;
                }
            }

            private async ValueTask SampleItemsAsync(long cycle, CancellationToken cancellationToken)
            {
                ISampledDataChangeMonitoredItem[] items = m_items;

                // prepare the reads; disabled items are not passed to the node manager.
                ISampledDataChangeMonitoredItem? first = null;
                object? owner = null;
                bool singleOwner = true;
                int operationCount = 0;
                for (int ii = 0; ii < items.Length; ii++)
                {
                    ISampledDataChangeMonitoredItem item = items[ii];
                    m_values[ii] = default;
                    m_errors[ii] = null!;
                    m_enabled[ii] = item.MonitoringMode != MonitoringMode.Disabled;
                    if (!m_enabled[ii])
                    {
                        continue;
                    }

                    if (item.ManagerHandle is not { } handle)
                    {
                        m_enabled[ii] = false;
                        continue;
                    }
                    m_handles[ii] = handle;
                    m_operations[operationCount++] = new ReadOperation(m_batch, ii);
                    object? itemOwner = (object?)item.Session ?? item.EffectiveIdentity;
                    if (first == null)
                    {
                        first = item;
                        owner = itemOwner;
                    }
                    else if (!Equals(owner, itemOwner))
                    {
                        singleOwner = false;
                    }
                }

                if (first == null)
                {
                    return;
                }

                if (!singleOwner)
                {
                    // TransferSubscriptions moved items to another owner without regrouping them:
                    // read and validate each owner's items with its own context. That path keeps
                    // no verdicts and may fail, so the cached ones can be older than their
                    // revalidation period once one owner remains: validate them all again then.
                    Array.Clear(m_verdicts, 0, m_verdicts.Length);
                    var enabled = new List<ISampledDataChangeMonitoredItem>(items.Length);
                    for (int ii = 0; ii < items.Length; ii++)
                    {
                        if (m_enabled[ii])
                        {
                            enabled.Add(items[ii]);
                        }
                    }

                    await m_group.DoSampleAsync(enabled, m_loopCts, firstSample: null, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                // if session of the Sampling group is not set yet, adopt the session of the first
                // monitored item; partitions may race here, the first one wins.
                if (Volatile.Read(ref m_group.m_session) == null)
                {
                    Interlocked.CompareExchange(ref m_group.m_session, first.Session, null);
                }

                bool admitted = m_group.TryAdmitSample(out var emission);
                using var emissionLease = emission;
                if (!admitted)
                {
                    return;
                }

                long sampleTime = m_group.GetSampleTime();
                _ = MonitoredReadAuthorization.TryRefreshIdentity(m_group.m_server, first.Session);
                // The weak subscriber entry owns this context; callers must not dispose it.
                // TODO: Remove suppression when CA2000 recognizes shared context ownership.
#pragma warning disable CA2000
                OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(
                    first, m_group.m_diagnosticsMask);
#pragma warning restore CA2000

                NodeProviderNodeManager? providerHost = m_group.m_providerHost;
                if (providerHost != null)
                {
                    operationCount = 0;
                    for (int ii = 0; ii < items.Length; ii++)
                    {
                        if (!m_enabled[ii])
                        {
                            continue;
                        }
                        if (await m_group.DenyBeforeReadAsync(
                            items[ii], context, m_loopCts, sampleTime, emission, cancellationToken)
                            .ConfigureAwait(false))
                        {
                            m_enabled[ii] = false;
                            continue;
                        }
                        m_operations[operationCount++] = new ReadOperation(m_batch, ii);
                    }
                    if (operationCount == 0)
                    {
                        return;
                    }
                }

                var operations = new ReadOnlyMemory<ReadOperation>(m_operations, 0, operationCount);
                if (providerHost != null)
                {
                    await providerHost
                        .ReadAsync(context, 0, operations, m_admitReads, reportsFailures: true, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await m_group.m_nodeManager.ReadAsync(context, 0, operations, cancellationToken)
                        .ConfigureAwait(false);
                }

                for (int ii = 0; m_samplesUserWriteMask && ii < items.Length; ii++)
                {
                    if (m_enabled[ii] && m_readValueIds[ii].AttributeId == Attributes.UserWriteMask)
                    {
                        (m_values[ii], m_errors[ii]) = await m_group.RestrictUserWriteMaskAsync(
                            context, m_readValueIds[ii].NodeId, m_values[ii], m_errors[ii], cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                long epoch = m_group.PermissionEpoch;
                // local index ii is due when (offset + ii) % stride == cycle % stride.
                int slice = (int)(((cycle % m_revalidationStride) - m_slotOffset + m_revalidationStride) % m_revalidationStride);
                long identityGeneration = context.Session?.GetIdentityGeneration() ?? 0;
                ServerSystemContext? systemContext = null;

                // update monitored items, unless the group stopped while reading: its items
                // may already be deleted.
                for (int ii = 0; ii < items.Length; ii++)
                {
                    if (!m_enabled[ii])
                    {
                        continue;
                    }

                    if (m_group.IsSamplingStopped(m_loopCts, cancellationToken))
                    {
                        return;
                    }

                    if (TryQueueCachedSample(ii, items[ii], context, epoch, slice, identityGeneration, emission, cancellationToken))
                    {
                        continue;
                    }

                    ReadValueId readValueId = m_readValueIds[ii];
                    PermissionVerdict verdict = m_verdicts[ii];
                    NodeState? node = m_group.ResolveSampledNode(items[ii]);
                    long nodeVersion = node?.PermissionVersion ?? 0;
                    ServiceResult? permissionResult = verdict.Result;
                    if (permissionResult == null ||
                        m_group.m_providerHost != null ||
                        ii % m_revalidationStride == slice ||
                        verdict.Epoch != epoch ||
                        verdict.NodeVersion != nodeVersion ||
                        verdict.IdentityGeneration != identityGeneration ||
                        !ReferenceEquals(verdict.Context, context) ||
                        !ReferenceEquals(verdict.Session, context.Session) ||
                        !ReferenceEquals(verdict.Identity, context.UserIdentity) ||
                        !ReferenceEquals(verdict.Handle, m_handles[ii]))
                    {
                        permissionResult = await m_group.ValidatePermissionAsync(
                            context, readValueId.NodeId, readValueId.AttributeId, cancellationToken)
                            .ConfigureAwait(false);

                        // the group may have stopped while the permission check was suspended.
                        if (m_group.IsSamplingStopped(m_loopCts, cancellationToken))
                        {
                            return;
                        }

                        // the sampled instance may have been removed while the check was
                        // suspended: the verdict and this cycle's value describe a node that is
                        // gone, so neither is used and the next cycle validates again.
                        if (node != null && node.PermissionVersion != nodeVersion)
                        {
                            m_verdicts[ii] = default;
                            continue;
                        }

                        verdict = new PermissionVerdict(
                            permissionResult, epoch, context.Session, context.UserIdentity, m_handles[ii],
                            identityGeneration, context, nodeVersion);
                        m_verdicts[ii] = verdict;
                    }

                    if (node != null &&
                        ServiceResult.IsGood(permissionResult) &&
                        context.Session?.HasStaleIdentity() != true &&
                        m_group.TryReuseSampleReadAccess(items[ii], node, context, verdict, out ServiceResult? reused))
                    {
                        permissionResult = reused;
                    }
                    else
                    {
                        systemContext ??= m_group.GetSampleSystemContext(context);
                        (permissionResult, MonitoredReadVerdict? read, long readEpoch) =
                            await m_group.ValidateSampleReadAccessAsync(
                                items[ii], node, context, systemContext, permissionResult, cancellationToken)
                                .ConfigureAwait(false);
                        // the exact-source check validates the instance it was given again when
                        // that instance is removed meanwhile, at its settled version, so the
                        // removal is only seen against the version this cycle started with.
                        if (node != null && node.PermissionVersion != nodeVersion)
                        {
                            m_verdicts[ii] = default;
                            continue;
                        }
                        if (read != null && readEpoch == verdict.Epoch)
                        {
                            m_verdicts[ii] = verdict with { Read = read, ReadNode = node };
                        }
                    }
                    if (m_group.IsSamplingStopped(m_loopCts, cancellationToken))
                    {
                        return;
                    }
                    m_group.QueueSample(
                        items[ii], context, m_values[ii], m_errors[ii], permissionResult, sampleTime, emission);
                }
            }

            /// <summary>
            /// Queues the sample of an item whose cached verdict and exact-source grant are still
            /// valid, without suspending. Reads the verdict in place: a copy hoisted into the
            /// async state machine costs a write-barrier copy of every verdict per cycle.
            /// </summary>
            /// <returns>False when the item needs the full (async) check.</returns>
            private bool TryQueueCachedSample(
                int index,
                ISampledDataChangeMonitoredItem item,
                OperationContext context,
                long epoch,
                int slice,
                long identityGeneration,
                NodeManagerEventSources.SourceEmissionAdmission? emission,
                CancellationToken cancellationToken)
            {
                ref readonly PermissionVerdict verdict = ref m_verdicts[index];
                ServiceResult? permissionResult = verdict.Result;
                if (permissionResult == null ||
                    index % m_revalidationStride == slice ||
                    verdict.Epoch != epoch ||
                    verdict.IdentityGeneration != identityGeneration ||
                    !ReferenceEquals(verdict.Context, context) ||
                    !ReferenceEquals(verdict.Session, context.Session) ||
                    !ReferenceEquals(verdict.Identity, context.UserIdentity) ||
                    !ReferenceEquals(verdict.Handle, m_handles[index]) ||
                    !ServiceResult.IsGood(permissionResult) ||
                    context.Session?.HasStaleIdentity() == true)
                {
                    return false;
                }

                NodeState? node = m_group.ResolveSampledNode(item);
                if (node == null ||
                    verdict.NodeVersion != node.PermissionVersion ||
                    !m_group.TryReuseSampleReadAccess(item, node, context, in verdict, out ServiceResult? reused))
                {
                    return false;
                }

                // as on the full path: the group may have stopped while the grant was checked,
                // and its items may already be deleted. The loop returns on its next check.
                if (!m_group.IsSamplingStopped(m_loopCts, cancellationToken))
                {
                    // no item of a raw provider, whose access is checked for every sample.
                    m_group.QueueSample(
                        item, context, m_values[index], m_errors[index], reused, sampleTime: 0, emission);
                }
                return true;
            }

            private readonly SamplingGroup m_group;
            private readonly CancellationTokenSource m_loopCts;
            private readonly int m_revalidationStride;
            private readonly int m_slotOffset;
            private readonly Func<Task> m_run;
            private readonly Func<ReadOnlyMemory<ReadOperation>, ReadOnlyMemory<ReadOperation>> m_admitReads;
            private readonly ISampledDataChangeMonitoredItem[] m_items;
            private readonly ReadValueId[] m_readValueIds;
            private readonly bool m_samplesUserWriteMask;
            private readonly DataValue[] m_values;
            private readonly ServiceResult[] m_errors;
            private readonly NodeHandle?[] m_handles;
            private readonly OperationBatch<ReadValueId, DataValue> m_batch;
            private readonly ReadOperation[] m_operations;
            private readonly bool[] m_enabled;
            private readonly PermissionVerdict[] m_verdicts;
            private long m_pendingCycle;
            private CancellationToken m_pendingToken;
        }

        /// <summary>
        /// The cached result of a role permission validation and the inputs it is valid for.
        /// </summary>
        /// <param name="Result">The role permission result.</param>
        /// <param name="Epoch">The group permission epoch.</param>
        /// <param name="Session">The owning session.</param>
        /// <param name="Identity">The effective subscriber identity.</param>
        /// <param name="Handle">The current sampled handle.</param>
        /// <param name="IdentityGeneration">The session activation or role refresh generation.</param>
        /// <param name="Context">The shared authorization context captured for the sample.</param>
        /// <param name="NodeVersion">The <see cref="NodeState.PermissionVersion"/> of the sampled node.</param>
        /// <param name="Read">An optional reusable exact-source grant.</param>
        /// <param name="ReadNode">The exact node authorized by the grant.</param>
        private readonly record struct PermissionVerdict(
            ServiceResult? Result,
            long Epoch,
            ISession? Session,
            IUserIdentity? Identity,
            NodeHandle? Handle,
            long IdentityGeneration,
            OperationContext Context,
            long NodeVersion,
            MonitoredReadVerdict? Read = null,
            NodeState? ReadNode = null);

        /// <summary>
        /// The least number of items per partition when a group is sampled in parallel.
        /// </summary>
        internal int MinPartitionSize { get; set; } = kDefaultMinPartitionSize;

        /// <summary>
        /// The most partitions a group is sampled in per cycle.
        /// </summary>
        internal int MaxPartitions { get; set; } = Environment.ProcessorCount;

        /// <summary>
        /// A fixed number of partitions instead of the measured one, for tests; read when a
        /// sampling loop starts and when the items of the group change.
        /// </summary>
        internal int? FixedPartitions { get; set; }

        /// <summary>
        /// The default <see cref="MinPartitionSize"/>: below it, handing a partition to another
        /// worker costs more than it saves.
        /// </summary>
        internal const int kDefaultMinPartitionSize = 256;

        /// <summary>
        /// How often restored items check whether the server runs, in milliseconds.
        /// </summary>
        private const int kServerPollInterval = 50;

        /// <summary>
        /// The share of the sampling interval a cycle may take before it is split further.
        /// </summary>
        internal const double kSplitUtilization = 0.7;

        /// <summary>
        /// The share of the sampling interval each partition should take after a split.
        /// </summary>
        internal const double kTargetUtilization = 0.5;

        /// <summary>
        /// The time over which the cycles are measured before the number of partitions is
        /// reconsidered, in milliseconds.
        /// </summary>
        private const double kPartitionWindow = 1000;

        /// <summary>
        /// The longest time a cached role permission verdict of a sampled item is used
        /// without revalidation, in milliseconds.
        /// </summary>
        private const double kPermissionRevalidationPeriod = 1000;

        /// <summary>
        /// The longest time items wait for their first sample before the group looks at them again.
        /// </summary>
        private static readonly TimeSpan s_longestDelay = TimeSpan.FromHours(1);

        private readonly Lock m_lock = new();
        private readonly ILogger m_logger;
        private readonly BackgroundTaskScope m_backgroundWork;
        private readonly IServerInternal m_server;
        private readonly NodeManagerMetrics? m_metrics;
        private readonly TimeProvider m_timeProvider;
        private readonly IAsyncNodeManager m_nodeManager;

        /// <summary>
        /// The host of a raw provider, or null for any other node manager. No verdict is reused for a
        /// raw provider: nothing tells the server that it changed the access to a node.
        /// </summary>
        private readonly NodeProviderNodeManager? m_providerHost;

        /// <summary>
        /// The timestamp at which the last read of a raw provider began.
        /// </summary>
        private long m_lastProviderRead;

        /// <summary>Stable fallback template for provider-specific sampling managers.</summary>
        private readonly ServerSystemContext m_systemContextTemplate;

        private ISession? m_session;
        private readonly IUserIdentity? m_effectiveIdentity;
        private readonly DiagnosticsMasks m_diagnosticsMask;
        private readonly double m_samplingInterval;
        private readonly List<ISampledDataChangeMonitoredItem> m_itemsToAdd;
        private readonly List<ISampledDataChangeMonitoredItem> m_itemsToRemove;
        private readonly HashSet<uint> m_itemsWithInitialValue = [];
        private readonly Dictionary<uint, ISampledDataChangeMonitoredItem> m_items;
        private readonly List<SamplingRateGroup> m_samplingRates;
        private ISampledDataChangeMonitoredItem[]? m_itemSnapshot;

        /// <summary>The items of a raw provider that the loop does not sample yet.</summary>
        private readonly Dictionary<uint, FirstSample> m_firstSamples = [];
        private DefaultPermissionsVersion? m_defaultPermissionsVersion;
        private Task? m_samplingTask;
        // Dispose detaches the source and CancelSamplingLoop disposes it once the loop completes.
        // TODO: Remove the pragma when CA2213 recognizes deferred ownership transfer.
#pragma warning disable CA2213
        private CancellationTokenSource? m_samplingCts;
#pragma warning restore CA2213
    }

    /// <summary>
    /// Source-generated log messages for SamplingGroup.
    /// </summary>
    internal static partial class SamplingGroupLog
    {
        /// <summary>
        /// Logs the start of the named sampling worker.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 0, Level = LogLevel.Trace,
            Message = "Server: {Name} Thread Started.")]
        public static partial void ServerNameThreadStarted(this ILogger logger, string? name);

        /// <summary>
        /// Logs a sampling pass that cannot keep up with the configured sampling interval.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 1, Level = LogLevel.Warning,
            Message = "SamplingGroup cannot sample fast enough. TimeToSample={Delay}ms, " +
                "SamplingInterval={SleepCycle}ms")]
        public static partial void WARNINGSamplingGroupCannotSampleFastEnoughTimeToSample(
            this ILogger logger,
            double delay,
            double sleepCycle);

        /// <summary>
        /// Logs normal completion of the named sampling worker.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 2, Level = LogLevel.Trace,
            Message = "Server: {Name} Thread Exited Normally.")]
        public static partial void ServerNameThreadExitedNormally(this ILogger logger, string? name);

        /// <summary>
        /// Logs an exception that unexpectedly terminated the monitored-item sampling worker.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 3, Level = LogLevel.Error,
            Message = "Server: SampleMonitoredItems Thread Exited Unexpectedly.")]
        public static partial void ServerSampleMonitoredItemsThreadExitedUnexpectedly(
            this ILogger logger,
            Exception ex);

        /// <summary>
        /// Logs an unexpected failure while sampling monitored values.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 4, Level = LogLevel.Error,
            Message = "Server: Unexpected error sampling values.")]
        public static partial void ServerUnexpectedErrorSamplingValues(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs a cancellation callback that threw while the sampling loop was stopped.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 5, Level = LogLevel.Warning,
            Message = "Server: A cancellation callback threw while stopping the sampling loop.")]
        public static partial void SamplingLoopCancellationFailed(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs a change of the number of partitions a sampling group is sampled in.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SamplingGroup + 6, Level = LogLevel.Debug,
            Message = "SamplingGroup {SamplingInterval}ms with {Items} items: partitions {Previous} -> {Partitions}.")]
        public static partial void SamplingGroupPartitionsChanged(
            this ILogger logger,
            double samplingInterval,
            int items,
            int previous,
            int partitions);
    }
}
