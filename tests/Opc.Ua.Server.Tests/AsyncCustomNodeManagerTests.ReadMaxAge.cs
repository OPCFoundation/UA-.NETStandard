// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies that a Read with a MaxAge answers the Value of a variable with an external
    /// source from its cache while the cache is young enough, and reads the source
    /// otherwise.
    /// </summary>
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// Verifies that a value the source accepted in a write answers a Read whose MaxAge
        /// it meets, without a read of the source, with the time the server stored it as the
        /// ServerTimestamp.
        /// </summary>
        [Test]
        public async Task ReadWithMaxAgeServesAFreshWrittenCacheAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var io = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Written", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(io, "w");

            DateTimeUtc beforeWrite = DateTimeUtc.Now;
            ServiceResult written = await WriteValueAsync(manager, variable.NodeId, new Variant(10)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(written), Is.True, written.ToString());
            DateTimeUtc afterWrite = DateTimeUtc.Now;

            DataValue value = await ReadValueWithMaxAgeAsync(manager, variable.NodeId, 60_000).ConfigureAwait(false);

            Assert.That(io.Reads, Is.Zero, "a fresh cache is not read from the source");
            Assert.That(value.WrappedValue, Is.EqualTo(new Variant(10)));
            Assert.That(value.ServerTimestamp, Is.InRange(beforeWrite, afterWrite));
        }

        /// <summary>
        /// Verifies that a reported value answers a Read whose MaxAge it meets without a
        /// read of the source.
        /// </summary>
        [Test]
        public async Task ReadWithMaxAgeServesAFreshReportedCacheAsync()
        {
            using TestableAsyncCustomNodeManager manager = CreateManager(ValueSamplingPolicy.Auto);
            var monitor = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Reported", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(monitor, 9);

            IMonitoredItem[] items = await CreateValueItemsAsync(manager, (variable.NodeId, 0)).ConfigureAwait(false);
            _ = await DrainAsync((IDataChangeMonitoredItem)items[0], _ => true).ConfigureAwait(false);
            MonitoredValue reported = manager.GetMonitoredValue(variable.NodeId)!;
            var sourceTimestamp = new DateTimeUtc(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
            await reported.ReportAsync(new DataValue(new Variant(91), StatusCodes.Good, sourceTimestamp))
                .ConfigureAwait(false);
            int readsBefore = monitor.Reads;

            DataValue value = await ReadValueWithMaxAgeAsync(manager, variable.NodeId, 60_000).ConfigureAwait(false);

            Assert.That(monitor.Reads, Is.EqualTo(readsBefore), "a fresh cache is not read from the source");
            Assert.That(value.WrappedValue, Is.EqualTo(new Variant(91)));
            // the age is the time since the server received the value, not its source timestamp.
            Assert.That(value.SourceTimestamp, Is.EqualTo(sourceTimestamp));
            Assert.That(value.ServerTimestamp, Is.GreaterThan(sourceTimestamp));

            await DeleteItemsAsync(manager, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a cache older than the MaxAge, and every cache for a MaxAge of 0,
        /// is read from the source.
        /// </summary>
        [TestCase(0d, 0)]
        [TestCase(10d, 100)]
        public async Task ReadWithMaxAgeReadsTheSourceForAnOlderCacheAsync(double maxAge, int delay)
        {
            using ITestNodeManager manager = CreateManager();
            var io = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Stale", 0).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(io, "s");
            ServiceResult written = await WriteValueAsync(manager, variable.NodeId, new Variant(10)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(written), Is.True, written.ToString());
            await Task.Delay(delay).ConfigureAwait(false);

            DateTimeUtc beforeRead = DateTimeUtc.Now;
            DataValue value = await ReadValueWithMaxAgeAsync(manager, variable.NodeId, maxAge).ConfigureAwait(false);

            Assert.That(io.Reads, Is.EqualTo(1));
            Assert.That(value.WrappedValue, Is.EqualTo(new Variant(0)), "the value of the source");
            Assert.That(value.ServerTimestamp, Is.GreaterThanOrEqualTo(beforeRead));
        }

        /// <summary>
        /// Verifies that a MaxAge of Int32.MaxValue accepts a cache of any age, but not a
        /// value that never came from the source or that was stored after it did.
        /// </summary>
        [Test]
        public async Task ReadWithMaxIntMaxAgeServesOnlyValuesOfTheSourceAsync()
        {
            using ITestNodeManager manager = CreateManager();
            var io = new RecordingValueMonitor();
            BaseDataVariableState variable = await AddVariableAsync(manager, "Any", 5).ConfigureAwait(false);
            variable.ValueSource = new ExternalValueSource(io, "m");

            // the initial value did not come from the source.
            DataValue initial = await ReadValueWithMaxAgeAsync(manager, variable.NodeId, int.MaxValue).ConfigureAwait(false);
            Assert.That(io.Reads, Is.EqualTo(1));
            Assert.That(initial.WrappedValue, Is.EqualTo(new Variant(0)));

            ServiceResult written = await WriteValueAsync(manager, variable.NodeId, new Variant(10)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(written), Is.True, written.ToString());
            await Task.Delay(50).ConfigureAwait(false);
            DataValue cached = await ReadValueWithMaxAgeAsync(manager, variable.NodeId, int.MaxValue).ConfigureAwait(false);
            Assert.That(io.Reads, Is.EqualTo(1), "any age is accepted");
            Assert.That(cached.WrappedValue, Is.EqualTo(new Variant(10)));

            // a value stored by the application is not what the source has.
            variable.Value = new Variant(42);
            DataValue overwritten = await ReadValueWithMaxAgeAsync(manager, variable.NodeId, int.MaxValue).ConfigureAwait(false);
            Assert.That(io.Reads, Is.EqualTo(2));
            Assert.That(overwritten.WrappedValue, Is.EqualTo(new Variant(0)));
        }

        private static async Task<DataValue> ReadValueWithMaxAgeAsync(ITestNodeManager manager, NodeId nodeId, double maxAge)
        {
            (DataValue[] values, ServiceResult[] errors) = await NodeManagerOperations.ReadAsync(
                manager,
                new OperationContext(new RequestHeader(), null, RequestType.Read, RequestLifetime.None),
                maxAge,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }]).ConfigureAwait(false);
            Assert.That(errors[0] == null || ServiceResult.IsGood(errors[0]), Is.True, errors[0]?.ToString());
            return values[0];
        }
    }
}
