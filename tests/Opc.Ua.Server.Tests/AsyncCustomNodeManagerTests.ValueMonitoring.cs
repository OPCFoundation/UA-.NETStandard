// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies push-first value monitoring, the sampling policy and the per-node write
    /// serialization of asynchronous node managers.
    /// </summary>
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// Verifies that the Auto policy pushes the items of a stored variable and of an
        /// external source that monitors its values, and samples the item of an external
        /// source that cannot report its changes.
        /// </summary>
        [Test]
        public async Task AutoPolicyPushesReportingSourcesAndSamplesTheRestAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState stored = await AddVariableAsync(manager, "Stored", 1).ConfigureAwait(false);
            BaseDataVariableState polled = await AddVariableAsync(manager, "Polled", 0).ConfigureAwait(false);
            BaseDataVariableState pushed = await AddVariableAsync(manager, "Pushed", 0).ConfigureAwait(false);
            polled.ValueSource = new ExternalValueSource(new BatchRecordingProvider(), 2);
            pushed.ValueSource = new ExternalValueSource(monitor, 3);

            Assert.That(stored.ValueSource.ReportsChanges, Is.True);
            Assert.That(polled.ValueSource.ReportsChanges, Is.False);
            Assert.That(pushed.ValueSource.ReportsChanges, Is.True);

            IMonitoredItem[] items = await CreateValueItemsAsync(
                manager, (stored.NodeId, 100), (polled.NodeId, 100), (pushed.NodeId, 100)).ConfigureAwait(false);

            Assert.That(manager.SamplingPolicy, Is.EqualTo(ValueSamplingPolicy.Auto));
            Assert.That(manager.MonitoredNodes.ContainsKey(stored.NodeId), Is.True, "stored values are pushed");
            Assert.That(manager.MonitoredNodes.ContainsKey(polled.NodeId), Is.False, "polled values are sampled");
            Assert.That(manager.MonitoredNodes.ContainsKey(pushed.NodeId), Is.True, "monitored values are pushed");
            Assert.That(items.All(item => manager.MonitoredItems.ContainsKey(item.Id)), Is.True);
            Assert.That(manager.GetMonitoredValue(stored.NodeId), Is.Null, "a stored source has no monitor");
            Assert.That(manager.GetMonitoredValue(polled.NodeId), Is.Null);
            Assert.That(manager.GetMonitoredValue(pushed.NodeId), Is.Not.Null);
            Assert.That(monitor.Log, Is.EqualTo(s_startedAt100));
        }

        private static readonly string[] s_startedAt100 = ["start 3@100"];

        private static readonly int[] s_reportedOnce = [91];

        private static readonly string[] s_effectiveIntervalLog =
        [
            "start plc:1@500",
            "start plc:1@100",
            "start plc:1@500",
            "start plc:1@1000",
            "stop plc:1",
            "start plc:1@500",
            "stop plc:1"
        ];

        /// <summary>
        /// Verifies that the Always policy samples every data-change item and never starts
        /// the monitor of a source, and that the Never policy pushes even the items of a
        /// source that cannot report its changes.
        /// </summary>
        [TestCase(ValueSamplingPolicy.Always)]
        [TestCase(ValueSamplingPolicy.Never)]
        public async Task ExplicitPoliciesOverrideTheSourceAsync(ValueSamplingPolicy policy)
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(policy);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState polled = await AddVariableAsync(manager, "Polled", 0).ConfigureAwait(false);
            BaseDataVariableState pushed = await AddVariableAsync(manager, "Pushed", 0).ConfigureAwait(false);
            polled.ValueSource = new ExternalValueSource(new BatchRecordingProvider(), 2);
            pushed.ValueSource = new ExternalValueSource(monitor, 3);

            await CreateValueItemsAsync(manager, (polled.NodeId, 100), (pushed.NodeId, 100)).ConfigureAwait(false);

            bool pushedByPolicy = policy == ValueSamplingPolicy.Never;
            Assert.That(manager.MonitoredNodes.ContainsKey(polled.NodeId), Is.EqualTo(pushedByPolicy));
            Assert.That(manager.MonitoredNodes.ContainsKey(pushed.NodeId), Is.EqualTo(pushedByPolicy));
            Assert.That(monitor.Log, Is.EqualTo(pushedByPolicy ? s_startedAt100 : Array.Empty<string>()));
        }

        /// <summary>
        /// Verifies that the monitor of a source is started with the fastest sampling
        /// interval of the enabled items of its variable, restarted when that interval
        /// changes, and stopped when no enabled item is left.
        /// </summary>
        [Test]
        public async Task ValueMonitorFollowsTheEffectiveSamplingIntervalAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Pushed", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, "plc:1");

            IMonitoredItem[] slow = await CreateValueItemsAsync(manager, (variable.NodeId, 500)).ConfigureAwait(false);
            MonitoredValue? value = manager.GetMonitoredValue(variable.NodeId);
            Assert.That(value, Is.Not.Null);
            Assert.That(value!.IsMonitored, Is.True);
            Assert.That(value.SamplingInterval, Is.EqualTo(500));
            Assert.That(value.Address, Is.EqualTo("plc:1"));
            Assert.That(value.Variable, Is.SameAs(variable));

            IMonitoredItem[] fast = await CreateValueItemsAsync(manager, (variable.NodeId, 100)).ConfigureAwait(false);
            Assert.That(value.SamplingInterval, Is.EqualTo(100));

            await ModifyIntervalAsync(manager, fast[0], 1000).ConfigureAwait(false);
            Assert.That(value.SamplingInterval, Is.EqualTo(500), "the slow item is now the fastest");

            await SetModeAsync(manager, slow[0], MonitoringMode.Disabled).ConfigureAwait(false);
            Assert.That(value.SamplingInterval, Is.EqualTo(1000), "disabled items do not count");

            await DeleteItemsAsync(manager, fast[0]).ConfigureAwait(false);
            Assert.That(value.IsMonitored, Is.False, "only a disabled item is left");
            Assert.That(manager.GetMonitoredValue(variable.NodeId), Is.Null);

            await SetModeAsync(manager, slow[0], MonitoringMode.Reporting).ConfigureAwait(false);
            Assert.That(value.IsMonitored, Is.True);

            await DeleteItemsAsync(manager, slow[0]).ConfigureAwait(false);
            Assert.That(value.IsMonitored, Is.False);

            Assert.That(monitor.Log, Is.EqualTo(s_effectiveIntervalLog));
        }

        /// <summary>
        /// Verifies that the values a monitored source reports reach the pushed items of its
        /// variable without a read, and that a stopped value no longer reports.
        /// </summary>
        [Test]
        public async Task ReportedValuesReachPushedItemsAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Pushed", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, 7);

            IMonitoredItem[] items = await CreateValueItemsAsync(manager, (variable.NodeId, 0)).ConfigureAwait(false);
            var item = (IDataChangeMonitoredItem)items[0];
            _ = await DrainAsync(item, _ => true).ConfigureAwait(false);
            int readsAfterCreate = monitor.Reads;

            MonitoredValue value = manager.GetMonitoredValue(variable.NodeId)!;
            await value.ReportAsync(new DataValue(new Variant(77)))
                .ConfigureAwait(false);

            List<int> reported = await DrainAsync(item, values => values.Contains(77)).ConfigureAwait(false);
            Assert.That(reported, Does.Contain(77));
            Assert.That(monitor.Reads, Is.EqualTo(readsAfterCreate), "a reported value is not read again");

            await DeleteItemsAsync(manager, item).ConfigureAwait(false);
            Assert.That(value.IsMonitored, Is.False);
            // a stopped value ignores reports.
            await value.ReportAsync(new DataValue(new Variant(78))).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a reported value becomes the cached value, status code and
        /// timestamp of the variable, without a second delivery on a later
        /// <c>ClearChangeMasks</c>, and that a report while not monitored still updates the
        /// cache.
        /// </summary>
        [Test]
        public async Task ReportedValuesUpdateTheVariableCacheAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Cached", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, 8);
            // the setup changes leave no pending change behind.
            variable.ClearChangeMasks(manager.SystemContext, false);

            IMonitoredItem[] items = await CreateValueItemsAsync(manager, (variable.NodeId, 0)).ConfigureAwait(false);
            var item = (IDataChangeMonitoredItem)items[0];
            _ = await DrainAsync(item, _ => true).ConfigureAwait(false);

            MonitoredValue value = manager.GetMonitoredValue(variable.NodeId)!;
            var sourceTimestamp = new DateTimeUtc(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
            await value.ReportAsync(new DataValue(
                new Variant(91), StatusCodes.UncertainLastUsableValue, sourceTimestamp)).ConfigureAwait(false);

            Assert.That(variable.Value.GetInt32(), Is.EqualTo(91));
            Assert.That(variable.StatusCode, Is.EqualTo((StatusCode)StatusCodes.UncertainLastUsableValue));
            Assert.That(variable.Timestamp, Is.EqualTo(sourceTimestamp));
            List<int> reported = await DrainAsync(item, values => values.Contains(91)).ConfigureAwait(false);
            Assert.That(reported, Is.EqualTo(s_reportedOnce));

            // the cache update does not set the change mask, so nothing is delivered twice.
            variable.ClearChangeMasks(manager.SystemContext, false);
            List<int> again = await DrainAsync(item, _ => true).ConfigureAwait(false);
            Assert.That(again, Is.Empty);

            await DeleteItemsAsync(manager, item).ConfigureAwait(false);
            await value.ReportAsync(new DataValue(new Variant(92))).ConfigureAwait(false);
            Assert.That(variable.Value.GetInt32(), Is.EqualTo(92));
        }

        /// <summary>
        /// Verifies that a pushed value is delivered with the source and server timestamps
        /// stored in the cache: a value without timestamps gets both, and a source timestamp
        /// is kept.
        /// </summary>
        [Test]
        public async Task ReportedValuesAreDeliveredWithTimestampsAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Stamped", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, 9);
            variable.ClearChangeMasks(manager.SystemContext, false);

            IMonitoredItem[] items = await CreateValueItemsAsync(manager, (variable.NodeId, 0)).ConfigureAwait(false);
            var item = (IDataChangeMonitoredItem)items[0];
            _ = await DrainAsync(item, _ => true).ConfigureAwait(false);

            MonitoredValue value = manager.GetMonitoredValue(variable.NodeId)!;
            DateTimeUtc before = DateTimeUtc.Now;
            await value.ReportAsync(new DataValue(new Variant(93))).ConfigureAwait(false);
            DataValue unstamped = (await DrainNotificationAsync(item, 93).ConfigureAwait(false)).Value;

            Assert.That(unstamped.SourceTimestamp, Is.GreaterThanOrEqualTo(before));
            Assert.That(unstamped.ServerTimestamp, Is.GreaterThanOrEqualTo(before));
            Assert.That(unstamped.SourceTimestamp, Is.EqualTo(variable.Timestamp));

            var sourceTimestamp = new DateTimeUtc(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
            before = DateTimeUtc.Now;
            await value.ReportAsync(new DataValue(new Variant(94), StatusCodes.Good, sourceTimestamp))
                .ConfigureAwait(false);
            DataValue sourced = (await DrainNotificationAsync(item, 94).ConfigureAwait(false)).Value;

            Assert.That(sourced.SourceTimestamp, Is.EqualTo(sourceTimestamp));
            Assert.That(sourced.ServerTimestamp, Is.GreaterThanOrEqualTo(before));

            await DeleteItemsAsync(manager, item).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a write blocked in the source of one node does not hold back a write
        /// to another node of the same manager, while a second write to the blocked node waits
        /// for the first.
        /// </summary>
        [Test]
        public async Task WritesToDifferentNodesDoNotSerializeAsync()
        {
            using ITestNodeManager manager = CreateManager();
            BaseDataVariableState slow = await AddVariableAsync(manager, "Slow", 0).ConfigureAwait(false);
            BaseDataVariableState fast = await AddVariableAsync(manager, "Fast", 0).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int slowWriters = 0;
            int maxSlowWriters = 0;
            int slowWrites = 0;
            slow.ValueSource = new CallbackValueSource(
                (_, _, request) => new ValueTask<ValueReadResult>(request.CachedValue),
                async (_, _, _) =>
                {
                    int writers = Interlocked.Increment(ref slowWriters);
                    maxSlowWriters = Math.Max(maxSlowWriters, writers);
                    if (Interlocked.Increment(ref slowWrites) == 1)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                    Interlocked.Decrement(ref slowWriters);
                    return new AttributeWriteResult(ServiceResult.Good);
                });

            Task<ServiceResult> blocked = WriteValueAsync(manager, slow.NodeId, new Variant(1));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            ServiceResult other = await WriteValueAsync(manager, fast.NodeId, new Variant(2))
                .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(other), Is.True, other.ToString());
            Assert.That(fast.Value, Is.EqualTo(new Variant(2)));

            Task<ServiceResult> queued = WriteValueAsync(manager, slow.NodeId, new Variant(3));
            await Task.Delay(50).ConfigureAwait(false);
            Assert.That(queued.IsCompleted, Is.False, "the second write to the node waits for the first");
            Assert.That(Volatile.Read(ref slowWrites), Is.EqualTo(1));

            release.TrySetResult(true);
            ServiceResult[] results = await Task.WhenAll(blocked, queued)
                .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(results.All(ServiceResult.IsGood), Is.True);
            Assert.That(slowWrites, Is.EqualTo(2));
            Assert.That(maxSlowWriters, Is.EqualTo(1), "writes to one node never overlap");
            Assert.That(slow.Value, Is.EqualTo(new Variant(3)));
        }

        /// <summary>
        /// Verifies that the Value writes of one Write request to variables of one value I/O
        /// reach it in one batch, in request order, and that each variable stores its value.
        /// </summary>
        [Test]
        public async Task ExternalValueWritesAreBatchedPerValueIoAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var io = new RecordingValueMonitor();
            BaseDataVariableState first = await AddVariableAsync(manager, "First", 0).ConfigureAwait(false);
            BaseDataVariableState stored = await AddVariableAsync(manager, "Stored", 0).ConfigureAwait(false);
            BaseDataVariableState second = await AddVariableAsync(manager, "Second", 0).ConfigureAwait(false);
            first.ValueSource = new ExternalValueSource(io, "a");
            second.ValueSource = new ExternalValueSource(io, "b");

            ServiceResult[] errors = await NodeManagerOperations.WriteAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Write, RequestLifetime.None),
                [
                new WriteValue { NodeId = second.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(20)) },
                new WriteValue { NodeId = stored.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(5)) },
                new WriteValue { NodeId = first.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(10)) }
                ]).ConfigureAwait(false);

            Assert.That(errors.All(ServiceResult.IsGood), Is.True, string.Join(", ", errors.Select(e => e.ToString())));
            Assert.That(io.WriteBatches, Is.EqualTo(new[] { new object[] { "b", "a" } }));
            Assert.That(first.Value, Is.EqualTo(new Variant(10)));
            Assert.That(second.Value, Is.EqualTo(new Variant(20)));
            Assert.That(stored.Value, Is.EqualTo(new Variant(5)));
        }

        /// <summary>
        /// Verifies that a Write request cancelled while a value I/O writes still completes
        /// the writes that value I/O accepted, cancels the rest, and starts no further value
        /// I/O.
        /// </summary>
        [Test]
        public async Task CancelledExternalWritesCompleteWhatWasWrittenAsync()
        {
            using ITestNodeManager manager = CreateManager();
            using var cts = new CancellationTokenSource();
            var cancelling = new CancellingValueIo(cts);
            var later = new RecordingValueMonitor();
            BaseDataVariableState written = await AddVariableAsync(manager, "Written", 0).ConfigureAwait(false);
            BaseDataVariableState interrupted = await AddVariableAsync(manager, "Interrupted", 0).ConfigureAwait(false);
            BaseDataVariableState skipped = await AddVariableAsync(manager, "Skipped", 0).ConfigureAwait(false);
            written.ValueSource = new ExternalValueSource(cancelling, "w");
            interrupted.ValueSource = new ExternalValueSource(cancelling, "i");
            skipped.ValueSource = new ExternalValueSource(later, "s");

            ServiceResult[] errors = await NodeManagerOperations.WriteAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Write, RequestLifetime.None),
                [
                new WriteValue { NodeId = written.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(10)) },
                new WriteValue { NodeId = interrupted.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(11)) },
                new WriteValue { NodeId = skipped.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(12)) }
                ],
                cts.Token).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True, errors[0]?.ToString());
            Assert.That(written.Value, Is.EqualTo(new Variant(10)));
            Assert.That(errors[1].StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadRequestCancelledByClient));
            Assert.That(interrupted.Value, Is.EqualTo(new Variant(0)));
            Assert.That(errors[2].StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadRequestCancelledByClient));
            Assert.That(skipped.Value, Is.EqualTo(new Variant(0)));
            Assert.That(later.WriteBatches, Is.Empty, "a cancelled request starts no further value I/O");
        }

        /// <summary>
        /// Verifies that the node middleware runs around a reported value: what it returns
        /// from OnRead is delivered, not the raw value of the source.
        /// </summary>
        [Test]
        public async Task ReportedValuesRunThroughTheNodeMiddlewareAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Doubled", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, 10);
            variable.UseMiddleware(new DoublingMiddleware());
            variable.ClearChangeMasks(manager.SystemContext, false);

            IMonitoredItem[] items = await CreateValueItemsAsync(manager, (variable.NodeId, 0)).ConfigureAwait(false);
            var item = (IDataChangeMonitoredItem)items[0];
            _ = await DrainAsync(item, _ => true).ConfigureAwait(false);

            MonitoredValue value = manager.GetMonitoredValue(variable.NodeId)!;
            await value.ReportAsync(new DataValue(new Variant(21))).ConfigureAwait(false);

            MonitoredItemNotification notification = await DrainNotificationAsync(item, 42).ConfigureAwait(false);
            Assert.That(notification.Value.WrappedValue, Is.EqualTo(new Variant(42)));

            await DeleteItemsAsync(manager, item).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a write whose request still waits for another value I/O does not
        /// replace, when it commits, a value the source accepted later from another request.
        /// </summary>
        [Test]
        public async Task OlderExternalWritesDoNotReplaceNewerCommitsAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var fast = new RecordingValueMonitor();
            var slow = new BlockingValueIo();
            BaseDataVariableState shared = await AddVariableAsync(manager, "Shared", 0).ConfigureAwait(false);
            BaseDataVariableState other = await AddVariableAsync(manager, "Other", 0).ConfigureAwait(false);
            shared.ValueSource = new ExternalValueSource(fast, "x");
            other.ValueSource = new ExternalValueSource(slow, "y");

            Task<ServiceResult[]> older = NodeManagerOperations.WriteAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Write, RequestLifetime.None),
                [
                new WriteValue { NodeId = shared.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(1)) },
                new WriteValue { NodeId = other.NodeId, AttributeId = Attributes.Value, Value = new DataValue(new Variant(5)) }
                ]).AsTask();
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            ServiceResult newer = await WriteValueAsync(manager, shared.NodeId, new Variant(2))
                .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(newer), Is.True, newer.ToString());
            Assert.That(shared.Value, Is.EqualTo(new Variant(2)));

            slow.Release.TrySetResult(true);
            ServiceResult[] errors = await older.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            Assert.That(errors.All(ServiceResult.IsGood), Is.True);
            Assert.That(shared.Value, Is.EqualTo(new Variant(2)), "the older commit keeps the newer value");
            Assert.That(other.Value, Is.EqualTo(new Variant(5)));
        }

        /// <summary>
        /// Verifies that disposing a node manager stops the monitors it started, so they can
        /// release what they opened for the monitored values.
        /// </summary>
        [Test]
        public async Task DisposeStopsStartedMonitorsAsync()
        {
            TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Disposed", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, 11);
            _ = await CreateValueItemsAsync(manager, (variable.NodeId, 100)).ConfigureAwait(false);
            Assert.That(monitor.Log, Is.EqualTo(s_startedEleven));

            await manager.DisposeAsync().ConfigureAwait(false);

            Assert.That(monitor.Log, Is.EqualTo(s_startedAndStoppedEleven));
        }

        private static readonly string[] s_startedEleven = ["start 11@100"];

        private static readonly string[] s_startedAndStoppedEleven = ["start 11@100", "stop 11"];

        private TestableAsyncCustomNodeManager CreateManager(ValueSamplingPolicy policy)
        {
            var manager = new TestableAsyncCustomNodeManager(
                m_mockServer.Object,
                m_configuration,
                policy,
                m_mockLogger.Object,
                m_testNamespaceUri);
            SetupMasterNodeManager(manager);
            return manager;
        }

        private async Task<IMonitoredItem[]> CreateValueItemsAsync(
            ITestNodeManager manager,
            params (NodeId NodeId, double SamplingInterval)[] requests)
        {
            var itemsToCreate = new List<MonitoredItemCreateRequest>();
            var errors = new List<ServiceResult>();
            var filterErrors = new List<MonitoringFilterResult>();
            var monitoredItems = new List<IMonitoredItem>();
            uint handle = 1;
            foreach ((NodeId nodeId, double samplingInterval) in requests)
            {
                itemsToCreate.Add(new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = handle++,
                        SamplingInterval = samplingInterval,
                        QueueSize = 10
                    }
                });
                errors.Add(null!);
                filterErrors.Add(null!);
                monitoredItems.Add(null!);
            }

            await manager.CreateMonitoredItemsAsync(
                CreateMonitoredItemsContext(),
                1,
                1000,
                TimestampsToReturn.Both,
                itemsToCreate,
                errors,
                filterErrors,
                monitoredItems,
                false,
                m_valueItemIds).ConfigureAwait(false);

            for (int ii = 0; ii < errors.Count; ii++)
            {
                Assert.That(ServiceResult.IsGood(errors[ii]), Is.True, $"{ii}: {errors[ii]}");
            }
            return [.. monitoredItems];
        }

        private async Task ModifyIntervalAsync(ITestNodeManager manager, IMonitoredItem item, double samplingInterval)
        {
            var errors = new List<ServiceResult> { null! };
            await manager.ModifyMonitoredItemsAsync(
                new OperationContext(
                    new RequestHeader(), null!, RequestType.ModifyMonitoredItems, RequestLifetime.None, m_mockSession.Object),
                TimestampsToReturn.Both,
                [item],
                [
                new MonitoredItemModifyRequest
                {
                    MonitoredItemId = item.Id,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = item.ClientHandle,
                        SamplingInterval = samplingInterval,
                        QueueSize = 10
                    }
                }
                ],
                errors,
                [null!]).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True, errors[0]?.ToString());
        }

        private async Task SetModeAsync(ITestNodeManager manager, IMonitoredItem item, MonitoringMode mode)
        {
            var errors = new List<ServiceResult> { null! };
            await manager.SetMonitoringModeAsync(
                new OperationContext(
                    new RequestHeader(), null!, RequestType.SetMonitoringMode, RequestLifetime.None, m_mockSession.Object),
                mode,
                [item],
                [false],
                errors).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True, errors[0]?.ToString());
        }

        private static async Task DeleteItemsAsync(ITestNodeManager manager, IMonitoredItem item)
        {
            var errors = new List<ServiceResult> { null! };
            await manager.DeleteMonitoredItemsAsync(
                new OperationContext(new RequestHeader(), null, RequestType.DeleteMonitoredItems, RequestLifetime.None),
                [item],
                [false],
                errors).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True, errors[0]?.ToString());
        }

        private async Task<List<int>> DrainAsync(IDataChangeMonitoredItem item, Func<List<int>, bool> done)
        {
            var values = new List<int>();
            for (int attempt = 0; attempt < 100; attempt++)
            {
                var notifications = new Queue<MonitoredItemNotification>();
                _ = item.Publish(
                    new OperationContext(new RequestHeader(), null, RequestType.Publish, RequestLifetime.None),
                    notifications,
                    new Queue<DiagnosticInfo>(),
                    10,
                    m_mockLogger.Object);
                values.AddRange(notifications.Select(n => n.Value.WrappedValue.GetInt32()));
                if (values.Count > 0 && done(values))
                {
                    return values;
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
            return values;
        }

        private async Task<MonitoredItemNotification> DrainNotificationAsync(
            IDataChangeMonitoredItem item,
            int expected)
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                var notifications = new Queue<MonitoredItemNotification>();
                _ = item.Publish(
                    new OperationContext(new RequestHeader(), null, RequestType.Publish, RequestLifetime.None),
                    notifications,
                    new Queue<DiagnosticInfo>(),
                    10,
                    m_mockLogger.Object);
                foreach (MonitoredItemNotification notification in notifications)
                {
                    if (notification.Value.WrappedValue.GetInt32() == expected)
                    {
                        return notification;
                    }
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
            Assert.Fail($"no notification with value {expected}");
            return default;
        }

        private readonly MonitoredItemIdFactory m_valueItemIds = new();

        /// <summary>
        /// Doubles every Int32 value a read returns.
        /// </summary>
        private sealed class DoublingMiddleware : AttributeMiddleware
        {
            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                if (value.WrappedValue.TryGetValue(out int number))
                {
                    value = value.WithWrappedValue(new Variant(number * 2));
                }
            }
        }

        /// <summary>
        /// A value I/O whose writes wait until they are released.
        /// </summary>
        private sealed class BlockingValueIo : IValueIo
        {
            public TaskCompletionSource<bool> Entered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads)
            {
                Span<ValueIoRead> span = reads.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    span[ii].Result = new ValueReadResult(new Variant(0));
                }
                return default;
            }

            public async ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes)
            {
                Entered.TrySetResult(true);
                await Release.Task.ConfigureAwait(false);
                for (int ii = 0; ii < writes.Length; ii++)
                {
                    writes.Span[ii].Result = new AttributeWriteResult(ServiceResult.Good);
                }
            }
        }

        /// <summary>
        /// A value I/O that writes the first value of a batch, then cancels the request and
        /// throws before it writes the others.
        /// </summary>
        private sealed class CancellingValueIo : IValueIo
        {
            public CancellingValueIo(CancellationTokenSource cancellation)
            {
                m_cancellation = cancellation;
            }

            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads)
            {
                Span<ValueIoRead> span = reads.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    span[ii].Result = new ValueReadResult(new Variant(0));
                }
                return default;
            }

            public ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes)
            {
                writes.Span[0].Result = new AttributeWriteResult(ServiceResult.Good);
                m_cancellation.Cancel();
                context.CancellationToken.ThrowIfCancellationRequested();
                return default;
            }

            private readonly CancellationTokenSource m_cancellation;
        }

        /// <summary>
        /// A value I/O that monitors its values: records start and stop notifications and
        /// the addresses of each write batch, and answers reads with zero.
        /// </summary>
        private sealed class RecordingValueMonitor : IValueIo, IValueMonitor
        {
            public List<string> Log { get; } = [];

            public List<object[]> WriteBatches { get; } = [];

            public int Reads { get; private set; }

            public ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads)
            {
                Span<ValueIoRead> span = reads.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    Reads++;
                    span[ii].Result = new ValueReadResult(new Variant(0));
                }
                return default;
            }

            public ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes)
            {
                var addresses = new object[writes.Length];
                Span<ValueIoWrite> span = writes.Span;
                for (int ii = 0; ii < span.Length; ii++)
                {
                    addresses[ii] = span[ii].Address!;
                    span[ii].Result = new AttributeWriteResult(ServiceResult.Good);
                }
                WriteBatches.Add(addresses);
                return default;
            }

            public ValueTask StartMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values)
            {
                foreach (MonitoredValue value in values.Span)
                {
                    Assert.That(value.IsMonitored, Is.True);
                    Log.Add($"start {value.Address}@{value.SamplingInterval}");
                }
                return default;
            }

            public ValueTask StopMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values)
            {
                foreach (MonitoredValue value in values.Span)
                {
                    Assert.That(value.IsMonitored, Is.False);
                    Log.Add($"stop {value.Address}");
                }
                return default;
            }
        }
    }
}
