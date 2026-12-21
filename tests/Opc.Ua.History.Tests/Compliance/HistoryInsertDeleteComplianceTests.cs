// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335: Historical Access Insert Value, Delete Value, Update Value 001-002 and
    /// ServerTimestamp. The CTT 1.05.513 ships scripts for most of these test cases but leaves them
    /// unregistered, with initialize.js commented out behind notImplemented(); enabled, the drafts
    /// fail on their own defects and change the history the other Historical Access CUs read. Each
    /// test here uses its own node or its own fixed-date sample indexes.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("HistoricalAccess")]
    [Category("HistoryUpdate")]
    public class HistoryInsertDeleteComplianceTests : HistoryComplianceFixture
    {
        // ---------------------------------------------------------------- Insert Value

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 000")]
        public async Task InsertDataCapabilityIsTrueAsync()
        {
            DataValue value = await ReadValueAsync(VariableIds.HistoryServerCapabilities_InsertDataCapability).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out bool supported) && supported, Is.True);
        }

        [TestCase("Good")]
        [TestCase("Bad")]
        [TestCase("Uncertain")]
        [Property("Compliance", "Historical Access Insert Value | 001")]
        [Property("Compliance", "Historical Access Insert Value | 002")]
        [Property("Compliance", "Historical Access Insert Value | 003")]
        public async Task InsertOneValueAtNowAsync(string quality)
        {
            NodeId node = Node(quality switch { "Good" => "Double", "Bad" => "Float", _ => "Int32" });
            DateTime now = DateTime.UtcNow;
            StatusCode status = Quality(quality);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, Value(42, now, status))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.GoodEntryInserted);
            await AssertStoredAsync(node, now, 42, status).ConfigureAwait(false);
        }

        [TestCase("Good", 0)]
        [TestCase("Bad", 1)]
        [TestCase("Vary", 2)]
        [Property("Compliance", "Historical Access Insert Value | 004")]
        [Property("Compliance", "Historical Access Insert Value | 005")]
        [Property("Compliance", "Historical Access Insert Value | 006")]
        public async Task InsertOneValueForMultipleNodesAsync(string quality, int slot)
        {
            NodeId[] nodes = [Node("Double"), Node("Float"), Node("Int32"), Node("Int64"), Node("UInt32")];
            DateTime at = Gap(10 + slot);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(nodes.Select((n, i) => UpdateData(n, PerformUpdateType.Insert,
                Value(100 + i, at, QualityAt(quality, i)))).ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertOperationResults(result, StatusCodes.GoodEntryInserted);
            }

            for (int i = 0; i < nodes.Length; i++)
            {
                await AssertStoredAsync(nodes[i], at, 100 + i, QualityAt(quality, i)).ConfigureAwait(false);
            }
        }

        [TestCase("Good", 0)]
        [TestCase("Bad", 1)]
        [TestCase("Vary", 2)]
        [Property("Compliance", "Historical Access Insert Value | 007")]
        [Property("Compliance", "Historical Access Insert Value | 008")]
        [Property("Compliance", "Historical Access Insert Value | 009")]
        public async Task InsertFiveValuesForOneNodeAsync(string quality, int slot)
        {
            NodeId node = Node("Double");
            DataValue[] values = Enumerable.Range(0, 5)
                .Select(i => Value(200 + i, Gap(20 + (slot * 5) + i), QualityAt(quality, i))).ToArray();
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, values)).ConfigureAwait(false);
            AssertOperationResults(results[0], Enumerable.Repeat(StatusCodes.GoodEntryInserted, 5).Select(c => (StatusCode)c).ToArray()!);
            foreach (DataValue value in values)
            {
                await AssertStoredAsync(node, (DateTime)value.SourceTimestamp, ToDouble(value), value.StatusCode).ConfigureAwait(false);
            }
        }

        [TestCase("Good", 0)]
        [TestCase("Bad", 1)]
        [TestCase("Vary", 2)]
        [Property("Compliance", "Historical Access Insert Value | 010")]
        [Property("Compliance", "Historical Access Insert Value | 011")]
        [Property("Compliance", "Historical Access Insert Value | 012")]
        public async Task InsertFiveValuesForFiveNodesAsync(string quality, int slot)
        {
            NodeId[] nodes = [Node("Double"), Node("Float"), Node("Int32"), Node("Int64"), Node("UInt32")];
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(nodes.Select(n => UpdateData(n, PerformUpdateType.Insert,
                Enumerable.Range(0, 5).Select(i => Value(300 + i, Gap(40 + (slot * 5) + i), QualityAt(quality, i))).ToArray()!)).ToArray()!)
                .ConfigureAwait(false);
            Assert.That(results.ToArray()!.SelectMany(r => r.OperationResults.ToArray()!), Has.Exactly(25).Items);
            foreach (HistoryUpdateResult result in results)
            {
                AssertOperationResults(result, Enumerable.Repeat((StatusCode)StatusCodes.GoodEntryInserted, 5).ToArray()!);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 014")]
        [Property("Compliance", "Historical Access Insert Value | Err-009")]
        public async Task InsertTheSameRecordAgainReportsEntryExistsAsync()
        {
            NodeId node = Node("Int16");
            DateTime at = Gap(60);
            for (int i = 0; i < 3; i++)
            {
                ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, Value(61, at))).ConfigureAwait(false);
                AssertOperationResults(results[0], i == 0 ? StatusCodes.GoodEntryInserted : StatusCodes.BadEntryExists);
            }

            // a seeded sample exists at Sample(61): inserting there is refused too.
            ArrayOf<HistoryUpdateResult> existing = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, Value(0, Sample(61)))).ConfigureAwait(false);
            AssertOperationResults(existing[0], StatusCodes.BadEntryExists);
            await AssertStoredAsync(node, Sample(61), 61, StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 015")]
        public async Task InsertDifferentValuesAtTheSameTimestampAsync()
        {
            NodeId node = Node("UInt32");
            DateTime at = Gap(62);
            for (int i = 0; i < 3; i++)
            {
                ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, Value(500 + i, at))).ConfigureAwait(false);
                AssertOperationResults(results[0], i == 0 ? StatusCodes.GoodEntryInserted : StatusCodes.BadEntryExists);
            }

            await AssertStoredAsync(node, at, 500, StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 016")]
        public async Task InsertValuesOneTickApartAsync()
        {
            // DateTime resolution is 100 ns (Part 6 §5.2.2.5).
            NodeId node = Node("Int64");
            DateTime at = Gap(64);
            DataValue[] values = Enumerable.Range(0, 5).Select(i => Value(600 + i, at.AddTicks(i))).ToArray();
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, values)).ConfigureAwait(false);
            AssertOperationResults(results[0], Enumerable.Repeat((StatusCode)StatusCodes.GoodEntryInserted, 5).ToArray()!);
            HistoryReadResponse read = await ReadRawAsync(at, at.AddTicks(5), nodes: node).ConfigureAwait(false);
            Assert.That(Values(read.Results[0]).Select(v => ((DateTime)v.SourceTimestamp).Ticks), Is.EqualTo(values.Select(v => ((DateTime)v.SourceTimestamp).Ticks)));
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 017")]
        public async Task InsertForValidInvalidValidUnknownNodesAsync()
        {
            DateTime at = Gap(66);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Insert, Value(1, at)),
                UpdateData(InvalidNode, PerformUpdateType.Insert, Value(1, at)),
                UpdateData(Node("Float"), PerformUpdateType.Insert, Value(1, at)),
                UpdateData(UnknownNode, PerformUpdateType.Insert, Value(1, at))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.GoodEntryInserted);
            Assert.That(results[1].StatusCode.Code, Is.AnyOf(StatusCodes.BadNodeIdInvalid.Code, StatusCodes.BadNodeIdUnknown.Code));
            AssertOperationResults(results[2], StatusCodes.GoodEntryInserted);
            Assert.That(results[3].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 019")]
        [Property("Compliance", "Historical Access Insert Value | Err-002")]
        public async Task InsertUpToMaxNodesPerHistoryUpdateDataAsync()
        {
            DataValue limit = await ReadValueAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryUpdateData).ConfigureAwait(false);
            limit.WrappedValue.TryGetValue(out uint max);
            Assert.That(max, Is.GreaterThan(0u), "the test server sets the operation limits");
            string[] types = ["Double", "Float", "Int16", "Int32", "Int64", "UInt16", "UInt32", "UInt64", "Byte", "SByte"];
            ExtensionObject[] Details(int count) => Enumerable.Range(0, count)
                .Select(i => UpdateData(Node(types[i % types.Length]), PerformUpdateType.Insert,
                    Value(i % 100, FixedStart.AddDays(-5).AddSeconds(i))))
                .ToArray();

            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(Details((int)max)).ConfigureAwait(false);
            Assert.That(results.ToArray()!.Select(r => r.StatusCode), Is.All.EqualTo((StatusCode)StatusCodes.Good));

            // one more than the limit is rejected as a whole (Part 4 §5.10.5); the client would
            // otherwise split the request at the limit.
            uint clientLimit = Session.OperationLimits.MaxNodesPerHistoryUpdateData;
            Session.OperationLimits.MaxNodesPerHistoryUpdateData = 0;
            try
            {
                ServiceResultException? e = await Assert.ThrowsAsync<ServiceResultException>(async () => await Session.HistoryUpdateAsync(
                    null, Details((int)max + 1).ToArrayOf(), CancellationToken.None).ConfigureAwait(false));
                Assert.That(e!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                Session.OperationLimits.MaxNodesPerHistoryUpdateData = clientLimit;
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-001")]
        public async Task HistoryUpdateWithoutDetailsIsNothingToDoAsync()
        {
            ServiceResultException? e = await Assert.ThrowsAsync<ServiceResultException>(async () => await Session.HistoryUpdateAsync(
                null, Array.Empty<ExtensionObject>().ToArrayOf(), CancellationToken.None).ConfigureAwait(false));
            Assert.That(e!.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-005")]
        public async Task InsertWithoutValuesIsInvalidAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(Node("Double"), PerformUpdateType.Insert)).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationInvalid));
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-006")]
        [Property("Compliance", "Historical Access Insert Value | Err-007")]
        public async Task InsertOnInvalidAndUnknownNodesAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(NodeId.Null, PerformUpdateType.Insert, Value(1, Gap(68))),
                UpdateData(UnknownNode, PerformUpdateType.Insert, Value(1, Gap(68)))).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-008")]
        public async Task InsertWithInvalidPerformUpdateTypeAsync()
        {
            // Part 11 §6.9.2.1: "The Delete enumerated value is not allowed and will result in a
            // Bad_InvalidArgument error"; the test case names BadHistoryOperationInvalid. An
            // undefined enumeration value is rejected the same way.
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Remove, Value(1, Gap(69))),
                UpdateData(Node("Double"), (PerformUpdateType)99, Value(1, Gap(69)))).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode.Code,
                    Is.AnyOf(StatusCodes.BadInvalidArgument.Code, StatusCodes.BadHistoryOperationInvalid.Code), result.StatusCode.ToString());
            }

            await AssertAbsentAsync(Node("Double"), Gap(69)).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- Update Value

        [Test]
        [Property("Compliance", "Historical Access Update Value | 001")]
        [Property("Compliance", "Historical Access Update Value | 002")]
        public async Task UpdateExistingAndMissingRecordAsync()
        {
            NodeId node = Node("Double");
            ArrayOf<HistoryUpdateResult> replaced = await UpdateAsync(UpdateData(node, PerformUpdateType.Update, Value(900, Sample(0)))).ConfigureAwait(false);
            AssertOperationResults(replaced[0], StatusCodes.GoodEntryReplaced);
            await AssertStoredAsync(node, Sample(0), 900, StatusCodes.Good).ConfigureAwait(false);

            ArrayOf<HistoryUpdateResult> inserted = await UpdateAsync(UpdateData(node, PerformUpdateType.Update, Value(901, Gap(0)))).ConfigureAwait(false);
            AssertOperationResults(inserted[0], StatusCodes.GoodEntryInserted);
            await AssertStoredAsync(node, Gap(0), 901, StatusCodes.Good).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- ServerTimestamp

        [TestCase(TimestampsToReturn.Both)]
        [TestCase(TimestampsToReturn.Server)]
        [Property("Compliance", "Historical Access ServerTimestamp | 001")]
        [Property("Compliance", "Historical Access ServerTimestamp | 002")]
        public async Task ReadMostRecentValueWithServerTimestampAsync(TimestampsToReturn timestamps)
        {
            // the most recent value: StartTime unspecified reads backwards from EndTime (Part 11 §6.5.3.1).
            DataValue capability = await ReadValueAsync(VariableIds.HistoryServerCapabilities_ServerTimestampSupported).ConfigureAwait(false);
            Assert.That(capability.WrappedValue.TryGetValue(out bool supported) && supported, Is.True);
            HistoryReadResponse read = await ReadRawAsync(DateTime.MinValue, DateTime.UtcNow, numValues: 1,
                timestamps: timestamps, nodes: Node("Int16")).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            List<DataValue> values = Values(result);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That(values[0].ServerTimestamp, Is.Not.EqualTo(DateTimeUtc.MinValue));
            Assert.That(values[0].SourceTimestamp == DateTimeUtc.MinValue, Is.EqualTo(timestamps == TimestampsToReturn.Server));
        }

        // ---------------------------------------------------------------- Delete Value (raw/modified)

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 000")]
        public async Task DeleteDataCapabilityIsTrueAsync()
        {
            DataValue value = await ReadValueAsync(VariableIds.HistoryServerCapabilities_DeleteRawCapability).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out bool supported) && supported, Is.True);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 001")]
        public async Task DeleteOneKnownRecordAsync()
        {
            NodeId node = Node("Int16");
            HistoryUpdateResult result = (await UpdateAsync(DeleteRaw(node, Sample(5), Sample(5))).ConfigureAwait(false))[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            await AssertAbsentAsync(node, Sample(5)).ConfigureAwait(false);
            await AssertStoredAsync(node, Sample(6), 6, StatusCodes.Good).ConfigureAwait(false);
        }

        [TestCase("String", 1.0)]
        [TestCase("DateTime", 24.0)]
        [Property("Compliance", "Historical Access Delete Value | 002")]
        [Property("Compliance", "Historical Access Delete Value | 003")]
        public async Task DeleteHoursOfDataAsync(string type, double hours)
        {
            NodeId node = Node(type);
            DateTime start = Sample(0);
            DateTime end = start.AddHours(hours);
            HistoryUpdateResult result = (await UpdateAsync(DeleteRaw(node, start, end)).ConfigureAwait(false))[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            HistoryReadResponse read = await ReadRawAsync(start, end, nodes: node).ConfigureAwait(false);
            Assert.That(Values(read.Results[0]), Is.Empty);

            // the end time is excluded (Part 11 §6.9.5.1).
            if (hours < 24)
            {
                HistoryReadResponse after = await ReadRawAsync(end, end.AddMinutes(10), nodes: node).ConfigureAwait(false);
                Assert.That(Values(after.Results[0]), Is.Not.Empty);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 004")]
        public async Task DeleteDataUpToNowAsync()
        {
            NodeId node = Node("UInt64");
            DateTime now = DateTime.UtcNow;
            HistoryUpdateResult result = (await UpdateAsync(DeleteRaw(node, Sample(0), now)).ConfigureAwait(false))[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            HistoryReadResponse read = await ReadRawAsync(Sample(0), now, nodes: node).ConfigureAwait(false);
            Assert.That(Values(read.Results[0]), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 005")]
        public async Task DeleteDataSpanningMidnightAsync()
        {
            // the fixed-date segment starts at midnight; add a value before it.
            NodeId node = Node("Byte");
            DateTime beforeMidnight = FixedStart.AddMinutes(-20);
            AssertOperationResults((await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, Value(1, beforeMidnight))).ConfigureAwait(false))[0],
                StatusCodes.GoodEntryInserted);
            HistoryUpdateResult result = (await UpdateAsync(DeleteRaw(node, FixedStart.AddMinutes(-30), FixedStart.AddMinutes(30))).ConfigureAwait(false))[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            HistoryReadResponse read = await ReadRawAsync(FixedStart.AddMinutes(-30), FixedStart.AddMinutes(30), nodes: node).ConfigureAwait(false);
            Assert.That(Values(read.Results[0]), Is.Empty);
        }

        [TestCase("SByte", 0.0)]
        [TestCase("Int32", 1.0)]
        [TestCase("Int64", 24.0)]
        [Property("Compliance", "Historical Access Delete Value | 006")]
        [Property("Compliance", "Historical Access Delete Value | 007")]
        [Property("Compliance", "Historical Access Delete Value | 008")]
        public async Task DeleteModifiedValuesAsync(string type, double hours)
        {
            NodeId node = Node(type);
            await ReplaceAsync(node, 10, 2).ConfigureAwait(false);
            DateTime start = Sample(10);
            DateTime end = hours == 0 ? start : Sample(0).AddHours(hours);
            HistoryUpdateResult result = (await UpdateAsync(DeleteModified(node, hours == 0 ? start : Sample(0), end)).ConfigureAwait(false))[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());

            // the modified versions are gone, the current value stays.
            HistoryReadResponse modified = await ReadRawAsync(start, start.AddMilliseconds(1), modified: true, nodes: node).ConfigureAwait(false);
            Assert.That(Values(modified.Results[0]), Is.Empty);
            await AssertStoredAsync(node, start, 1001, StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 010")]
        [Property("Compliance", "Historical Access Delete Value | 017")]
        public async Task DeleteSeveralTransactionsInOneCallAsync()
        {
            await ReplaceAsync(Node("Float"), 30, 1).ConfigureAwait(false);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                DeleteRaw(Node("Double"), Sample(30), Sample(30)),
                DeleteModified(Node("Float"), Sample(30), Sample(30)),
                DeleteAtTime(Node("UInt16"), Sample(380)),
                DeleteRaw(Node("Int32"), Gap(30), Gap(30))).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[2].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[2].OperationResults.ToArray(), Is.EqualTo(new StatusCode[] { StatusCodes.Good }));
            AssertNoData(results[3]);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | Err-001")]
        public async Task DeleteRawWhereNoValueExistsAsync()
        {
            HistoryUpdateResult result = (await UpdateAsync(DeleteRaw(Node("Double"), Gap(37), Gap(37))).ConfigureAwait(false))[0];
            AssertNoData(result);
        }

        [TestCase(false)]
        [TestCase(true)]
        [Property("Compliance", "Historical Access Delete Value | Err-002")]
        [Property("Compliance", "Historical Access Delete Value | Err-003")]
        public async Task DeleteWithoutStartOrEndTimeAsync(bool modified)
        {
            // Part 11 §6.9.5.1: "Both startTime and endTime shall be defined."
            foreach ((DateTime start, DateTime end) in new[] { (Sample(32), DateTime.MinValue), (DateTime.MinValue, Sample(32)), (DateTime.MinValue, DateTime.MinValue) })
            {
                ExtensionObject details = modified ? DeleteModified(Node("Double"), start, end) : DeleteRaw(Node("Double"), start, end);
                HistoryUpdateResult result = (await UpdateAsync(details).ConfigureAwait(false))[0];
                Assert.That(result.StatusCode.Code,
                    Is.AnyOf(StatusCodes.BadInvalidArgument.Code, StatusCodes.BadInvalidTimestampArgument.Code), result.StatusCode.ToString());
            }

            await AssertStoredAsync(Node("Double"), Sample(32), 32, StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | Err-004")]
        [Property("Compliance", "Historical Access Delete Value | Err-008")]
        public async Task DeleteOnNonHistorizingNodeIsUnsupportedAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                DeleteRaw(NonHistorizingNode, Sample(0), Sample(10)),
                DeleteAtTime(NonHistorizingNode, Sample(1))).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | Err-005")]
        [Property("Compliance", "Historical Access Delete Value | Err-009")]
        public async Task DeleteWithoutWriteAccessAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                DeleteRaw(ReadOnlyHistoryNode, Sample(0), Sample(10)),
                DeleteAtTime(ReadOnlyHistoryNode, Sample(1)),
                DeleteRaw(NoUserAccessHistoryNode, Sample(0), Sample(10)),
                DeleteAtTime(NoUserAccessHistoryNode, Sample(1))).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            Assert.That(results[2].StatusCode.Code, Is.AnyOf(StatusCodes.BadUserAccessDenied.Code, StatusCodes.BadNotWritable.Code));
            Assert.That(results[3].StatusCode.Code, Is.AnyOf(StatusCodes.BadUserAccessDenied.Code, StatusCodes.BadNotWritable.Code));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Property("Compliance", "Historical Access Delete Value | Err-006")]
        [Property("Compliance", "Historical Access Delete Value | Err-007")]
        public async Task DeleteWithInvertedTimeRangeAsync(bool modified)
        {
            // Part 11 §6.9.5.1: "The startTime shall be less than the endTime"; the test case names
            // BadInvalidArgument, the server reports the more specific BadInvalidTimestampArgument.
            NodeId node = Node("Double");
            ExtensionObject details = modified ? DeleteModified(node, Sample(39), Sample(33)) : DeleteRaw(node, Sample(39), Sample(33));
            HistoryUpdateResult result = (await UpdateAsync(details).ConfigureAwait(false))[0];
            Assert.That(result.StatusCode.Code,
                Is.AnyOf(StatusCodes.BadInvalidArgument.Code, StatusCodes.BadInvalidTimestampArgument.Code), result.StatusCode.ToString());
            await AssertStoredAsync(node, Sample(35), 35, StatusCodes.Good).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- Delete Value (at time)

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 012")]
        [Property("Compliance", "Historical Access Delete Value | 013")]
        public async Task DeleteAtTimeKnownRecordsAsync()
        {
            NodeId node = Node("UInt16");
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                DeleteAtTime(node, Sample(300)),
                DeleteAtTime(node, Sample(301), Sample(302), Sample(303))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.Good);
            AssertOperationResults(results[1], StatusCodes.Good, StatusCodes.Good, StatusCodes.Good);
            foreach (int i in new[] { 300, 301, 302, 303 })
            {
                await AssertAbsentAsync(node, Sample(i)).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 014")]
        [Property("Compliance", "Historical Access Delete Value | 015")]
        public async Task DeleteAtTimeWhereSomeTimesHaveNoDataAsync()
        {
            NodeId node = Node("UInt32");
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                DeleteAtTime(node, Gap(310)),
                DeleteAtTime(node, Sample(311), Gap(311), Sample(312), Gap(312))).ConfigureAwait(false);
            AssertEachNoData(results[0].OperationResults[0]);
            Assert.That(results[0].StatusCode.Code, Is.AnyOf(StatusCodes.Good.Code, results[0].OperationResults[0].Code));
            StatusCode[] codes = results[1].OperationResults.ToArray()!;
            Assert.That(codes, Has.Length.EqualTo(4));
            Assert.That(codes[0], Is.EqualTo(StatusCodes.Good));
            AssertEachNoData(codes[1]);
            Assert.That(codes[2], Is.EqualTo(StatusCodes.Good));
            AssertEachNoData(codes[3]);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | 016")]
        public async Task DeleteAtTimeTransactionsInOneCallAsync()
        {
            NodeId node = Node("Int64");
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                DeleteAtTime(node, Sample(320)),
                DeleteAtTime(node, Sample(321), Sample(322)),
                DeleteRaw(node, Gap(323), Gap(323))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.Good);
            AssertOperationResults(results[1], StatusCodes.Good, StatusCodes.Good);
            AssertNoData(results[2]);
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | Err-010")]
        public async Task DeleteAtTimeWithEmptyReqTimesAsync()
        {
            HistoryUpdateResult result = (await UpdateAsync(DeleteAtTime(Node("Double"))).ConfigureAwait(false))[0];
            Assert.That(result.StatusCode.Code,
                Is.AnyOf(StatusCodes.BadInvalidArgument.Code, StatusCodes.BadHistoryOperationInvalid.Code), result.StatusCode.ToString());
        }

        [Test]
        [Property("Compliance", "Historical Access Delete Value | Err-011")]
        public async Task DeleteAtTimeOnUnknownNodeAsync()
        {
            HistoryUpdateResult result = (await UpdateAsync(DeleteAtTime(UnknownNode, Sample(1))).ConfigureAwait(false))[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        // ---------------------------------------------------------------- helpers

        private static ExtensionObject DeleteRaw(NodeId node, DateTime start, DateTime end)
        {
            return new ExtensionObject(new DeleteRawModifiedDetails { NodeId = node, IsDeleteModified = false, StartTime = start, EndTime = end });
        }

        private static ExtensionObject DeleteModified(NodeId node, DateTime start, DateTime end)
        {
            return new ExtensionObject(new DeleteRawModifiedDetails { NodeId = node, IsDeleteModified = true, StartTime = start, EndTime = end });
        }

        private static ExtensionObject DeleteAtTime(NodeId node, params DateTime[] times)
        {
            return new ExtensionObject(new DeleteAtTimeDetails { NodeId = node, ReqTimes = times.Select(t => (DateTimeUtc)t).ToArrayOf() });
        }

        /// <summary>
        /// Delete Value Err-001 and the "no data" parts of 010/016/017 name BadNoData; Part 11 1.05
        /// Table 16 reports an empty delete range as GoodNoData.
        /// </summary>
        private static void AssertNoData(HistoryUpdateResult result)
        {
            Assert.That(result.StatusCode.Code, Is.AnyOf(StatusCodes.BadNoData.Code, StatusCodes.GoodNoData.Code), result.StatusCode.ToString());
        }

        /// <summary>
        /// Delete Value 014/015 name BadNoData for a requested time without a value; Part 11 Table 16
        /// defines Bad_NoEntryExists for "the data or event to delete does not exist".
        /// </summary>
        private static void AssertEachNoData(StatusCode code)
        {
            Assert.That(code.Code, Is.AnyOf(StatusCodes.BadNoData.Code, StatusCodes.BadNoEntryExists.Code), code.ToString());
        }

        private static StatusCode Quality(string quality)
        {
            return quality switch
            {
                "Bad" => StatusCodes.BadSensorFailure,
                "Uncertain" => StatusCodes.UncertainSensorNotAccurate,
                _ => StatusCodes.Good
            };
        }

        private static StatusCode QualityAt(string quality, int i)
        {
            return quality == "Vary" ? (i % 2 == 0 ? StatusCodes.Good : StatusCodes.BadSensorFailure) : Quality(quality);
        }

        private async Task ReplaceAsync(NodeId node, int index, int times)
        {
            for (int i = 0; i < times; i++)
            {
                ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Replace, Value(1000 + i, Sample(index)))).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(results[0].OperationResults[0]), Is.True);
            }
        }

        private async Task AssertStoredAsync(NodeId node, DateTime at, double value, StatusCode status)
        {
            HistoryReadResponse read = await ReadRawAsync(at, at.AddTicks(1), nodes: node).ConfigureAwait(false);
            List<DataValue> values = Values(read.Results[0]);
            Assert.That(values, Has.Count.EqualTo(1), $"{node} at {at:O}");
            Assert.That(ToDouble(values[0]), Is.EqualTo(value), $"{node} at {at:O}");
            Assert.That(CodeBits(values[0].StatusCode), Is.EqualTo(CodeBits(status)), $"{node} at {at:O}");
        }

        private async Task AssertAbsentAsync(NodeId node, DateTime at)
        {
            HistoryReadResponse read = await ReadRawAsync(at, at.AddTicks(1), nodes: node).ConfigureAwait(false);
            Assert.That(Values(read.Results[0]), Is.Empty, $"{node} still has a value at {at:O}");
        }
    }
}
