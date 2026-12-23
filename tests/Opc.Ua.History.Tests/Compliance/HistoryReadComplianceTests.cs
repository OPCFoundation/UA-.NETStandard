// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.History.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335: the HistoryRead test cases of Historical Access Modified Values,
    /// Time Instance and Data Max Nodes Read, and the Read Raw test cases that the weekly CTT run
    /// reports as not implemented. The CTT (scripts 1.05.513) ships Modified Values and Time
    /// Instance only as manual.js, and no conformance unit for Data Max Nodes Read.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("HistoricalAccess")]
    public class HistoryReadComplianceTests : HistoryComplianceFixture
    {
        // ---------------------------------------------------------------- Modified Values

        // The reference server's historian keeps a modification log per node (Part 11 §6.4.3.3):
        // every value that was inserted (including the seeded samples, which the server inserts
        // with HistoryUpdate Insert at startup) and every version that a later update replaced,
        // each with its ModificationInfo. Within a timestamp the newest modification comes first.

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 002")]
        [Property("Compliance", "Historical Access Modified Values | 011")]
        public async Task ReadModifiedReturnsEveryReplacedVersionAsync()
        {
            NodeId node = Node("Double");
            await ModifyAsync(node, 20, 3).ConfigureAwait(false);

            HistoryReadResponse read = await ReadRawAsync(Sample(20), Sample(21), modified: true, nodes: node).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            Assert.That(Values(result).Select(v => (DateTime)v.SourceTimestamp), Is.All.EqualTo(Sample(20)));
            Assert.That(Log(result), Is.EqualTo(new[]
            {
                (1001.0, HistoryUpdateType.Replace),
                (1000.0, HistoryUpdateType.Replace),
                (20.0, HistoryUpdateType.Replace),
                (20.0, HistoryUpdateType.Insert)
            }));

            // the current version (1002) is not modified data.
            Assert.That(Modifications(result).Select(i => (DateTime)i.ModificationTime), Is.Ordered.Descending);
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 001")]
        public async Task ReadRawReturnsTheMostRecentVersionAsync()
        {
            NodeId node = Node("Int32");
            await ModifyAsync(node, 30, 3).ConfigureAwait(false);
            HistoryReadResponse read = await ReadRawAsync(Sample(30), Sample(31), timestamps: TimestampsToReturn.Source, nodes: node).ConfigureAwait(false);
            List<DataValue> values = Values(read.Results[0]);
            Assert.That(values.Select(ToDouble), Is.EqualTo(new double[] { 1002 }));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 003")]
        public async Task ReadModifiedWithBoundsIsRejectedAsync()
        {
            NodeId node = Node("Double");
            HistoryReadResponse read = await ReadRawAsync(Sample(0), Sample(50), returnBounds: true, modified: true,
                timestamps: TimestampsToReturn.Source, nodes: node).ConfigureAwait(false);
            Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 004")]
        public async Task ReadModifiedOverRangeReportsTheReplacedVersionAsync()
        {
            NodeId node = Node("Float");
            await ModifyAsync(node, 45, 1).ConfigureAwait(false);
            HistoryReadResponse read = await ReadRawAsync(Sample(40), Sample(50), modified: true,
                timestamps: TimestampsToReturn.Source, nodes: node).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True);
            List<DataValue> values = Values(result);
            List<ModificationInfo> infos = Modifications(result);
            int[] replaced = [.. Enumerable.Range(0, values.Count).Where(i => infos[i].UpdateType != HistoryUpdateType.Insert)];
            Assert.That(replaced, Has.Length.EqualTo(1), "one replaced version in the range");
            Assert.That((DateTime)values[replaced[0]].SourceTimestamp, Is.EqualTo(Sample(45)));
            Assert.That(ToDouble(values[replaced[0]]), Is.EqualTo(45));
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.Ordered);
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.All.InRange(Sample(40), Sample(50)));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 005")]
        public async Task ReadModifiedWithoutUpdatesReturnsOnlyTheInsertsAsync()
        {
            // the test case expects GoodNoData; here the range holds the seeded inserts, which the
            // modification log reports (test case 008 expects inserted versions), and nothing else.
            HistoryReadResponse read = await ReadRawAsync(Sample(100), Sample(140), modified: true,
                timestamps: TimestampsToReturn.Source, nodes: Node("Int16")).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            Assert.That(Log(result).Select(e => e.Type), Is.All.EqualTo(HistoryUpdateType.Insert));

            // a range without any history has no modified data.
            HistoryReadResponse empty = await ReadRawAsync(FixedStart.AddDays(-400), FixedStart.AddDays(-399), modified: true,
                timestamps: TimestampsToReturn.Source, nodes: Node("Int16")).ConfigureAwait(false);
            Assert.That(empty.Results[0].StatusCode.Code,
                Is.AnyOf(StatusCodes.GoodNoData.Code, StatusCodes.Good.Code), empty.Results[0].StatusCode.ToString());
            Assert.That(Values(empty.Results[0]), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 006")]
        public async Task ExtraDataBitPointsToModifiedValuesAsync()
        {
            NodeId node = Node("Int64");
            await ModifyAsync(node, 60, 2).ConfigureAwait(false);

            // Part 4 §7.39.2: the ExtraData bit marks raw values with modified versions; it is
            // optional, so only a value that carries it is checked.
            HistoryReadResponse raw = await ReadRawAsync(Sample(55), Sample(65), timestamps: TimestampsToReturn.Source, nodes: node).ConfigureAwait(false);
            List<DataValue> rawValues = Values(raw.Results[0]);
            DataValue current = rawValues.Single(v => (DateTime)v.SourceTimestamp == Sample(60));
            DateTime at = (DateTime)current.SourceTimestamp;
            if (current.StatusCode.AggregateBits.HasFlag(AggregateBits.ExtraData))
            {
                Assert.That(rawValues.Where(v => v.StatusCode.AggregateBits.HasFlag(AggregateBits.ExtraData)).Select(v => (DateTime)v.SourceTimestamp),
                    Is.All.EqualTo(at));
            }

            HistoryReadResponse modified = await ReadRawAsync(at, at.AddMilliseconds(1), modified: true,
                timestamps: TimestampsToReturn.Source, nodes: node).ConfigureAwait(false);
            Assert.That(Log(modified.Results[0]), Is.EqualTo(new[]
            {
                (1000.0, HistoryUpdateType.Replace),
                (60.0, HistoryUpdateType.Replace),
                (60.0, HistoryUpdateType.Insert)
            }));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 007")]
        [Property("Compliance", "Historical Access Modified Values | 013")]
        public async Task ReadModifiedOnArrayNodeHonoursIndexRangeAsync()
        {
            NodeId node = ToNodeId(new ExpandedNodeId("Scalar_Static_Arrays_Double", Constants.ReferenceServerNamespaceUri));
            DateTime at = FixedStart.AddDays(-20);
            double[] first = [1, 2, 3, 4, 5];
            double[] second = [10, 20, 30, 40, 50];
            ArrayOf<HistoryUpdateResult> inserted = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert,
                new DataValue(new Variant(first.ToArrayOf()), StatusCodes.Good, at))).ConfigureAwait(false);
            AssertOperationResults(inserted[0], StatusCodes.GoodEntryInserted);
            ArrayOf<HistoryUpdateResult> replaced = await UpdateAsync(UpdateData(node, PerformUpdateType.Replace,
                new DataValue(new Variant(second.ToArrayOf()), StatusCodes.Good, at))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(replaced[0].OperationResults[0]), Is.True);

            // the first version twice: replaced, and its insert.
            HistoryReadResponse all = await ReadRawAsync(at, at.AddMilliseconds(1), modified: true, nodes: node).ConfigureAwait(false);
            List<DataValue> values = Values(all.Results[0]);
            Assert.That(Modifications(all.Results[0]).Select(i => i.UpdateType),
                Is.EqualTo(new[] { HistoryUpdateType.Replace, HistoryUpdateType.Insert }));
            foreach (DataValue value in values)
            {
                Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<double> whole), Is.True);
                Assert.That(whole.ToArray(), Is.EqualTo(first));
            }

            HistoryReadResponse ranged = await ReadRawAsync(at, at.AddMilliseconds(1), modified: true,
                timestamps: TimestampsToReturn.Source, indexRange: "1:2", nodes: node).ConfigureAwait(false);
            values = Values(ranged.Results[0]);
            Assert.That(values, Has.Count.EqualTo(2));
            foreach (DataValue value in values)
            {
                Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<double> slice), Is.True);
                Assert.That(slice.ToArray(), Is.EqualTo(new double[] { 2, 3 }));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 008")]
        public async Task ReadModifiedReportsTheInsertOfTheFirstVersionAsync()
        {
            NodeId node = Node("UInt32");
            DateTime at = Gap(70);
            AssertOperationResults((await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, Value(7, at))).ConfigureAwait(false))[0],
                StatusCodes.GoodEntryInserted);
            ArrayOf<HistoryUpdateResult> replaced = await UpdateAsync(UpdateData(node, PerformUpdateType.Replace, Value(8, at))).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(replaced[0].OperationResults[0]), Is.True);

            HistoryReadResponse read = await ReadRawAsync(at, at, modified: true, timestamps: TimestampsToReturn.Both, nodes: node).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
            Assert.That(Log(result), Is.EqualTo(new[] { (7.0, HistoryUpdateType.Replace), (7.0, HistoryUpdateType.Insert) }));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 009")]
        [Property("Compliance", "Historical Access Modified Values | 012")]
        public async Task ReadModifiedPagesThroughContinuationPointsAsync()
        {
            NodeId node = Node("Byte");
            await ModifyAsync(node, 80, 3).ConfigureAwait(false);
            var details = new ReadRawModifiedDetails
            {
                StartTime = Sample(80),
                EndTime = Sample(80),
                NumValuesPerNode = 1,
                IsReadModified = true
            };

            var collected = new List<double>();
            HistoryReadResponse page = await ReadAsync(details, TimestampsToReturn.Both, [new() { NodeId = node }]).ConfigureAwait(false);
            int pages = 0;
            while (true)
            {
                HistoryReadResult result = page.Results[0];
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                List<DataValue> values = Values(result);
                Assert.That(values, Has.Count.LessThanOrEqualTo(1));
                collected.AddRange(values.Select(ToDouble));
                if (result.ContinuationPoint.IsEmpty)
                {
                    break;
                }

                Assert.That(++pages, Is.LessThan(10));

                // Part 11 §6.3: with a continuation point the server ignores the details and
                // TimestampsToReturn of the request; change both to prove it.
                var other = new ReadRawModifiedDetails
                {
                    StartTime = Sample(0),
                    EndTime = Sample(399),
                    NumValuesPerNode = 100,
                    IsReadModified = true
                };
                page = await ReadAsync(other, TimestampsToReturn.Source,
                    [new() { NodeId = node, ContinuationPoint = result.ContinuationPoint }]).ConfigureAwait(false);
            }

            Assert.That(collected, Is.EqualTo(new double[] { 1001, 1000, 80, 80 }));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 010")]
        public async Task ReadModifiedInReverseOrderAsync()
        {
            NodeId node = Node("SByte");
            await ModifyAsync(node, 90, 2).ConfigureAwait(false);
            await ModifyAsync(node, 92, 1).ConfigureAwait(false);
            HistoryReadResponse read = await ReadRawAsync(Sample(95), Sample(85), modified: true, nodes: node).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            List<DataValue> values = Values(result);
            List<ModificationInfo> infos = Modifications(result);
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.Ordered.Descending);
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.All.InRange(Sample(85), Sample(95)));
            Assert.That(
                Enumerable.Range(0, values.Count).Where(i => infos[i].UpdateType == HistoryUpdateType.Replace)
                    .Select(i => (DateTime)values[i].SourceTimestamp),
                Is.EqualTo(new[] { Sample(92), Sample(90), Sample(90) }));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | Err-001")]
        public async Task ModificationWithoutValuesIsInvalidAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Replace)).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationInvalid));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | Err-002")]
        [Property("Compliance", "Historical Access Modified Values | Err-003")]
        public async Task ReadModifiedOnUnknownAndInvalidNodesAsync()
        {
            HistoryReadResponse read = await ReadRawAsync(Sample(0), Sample(50), modified: true,
                nodes: [UnknownNode, NodeId.Null]).ConfigureAwait(false);
            Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(read.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | Err-004")]
        public async Task ReadModifiedWithInvalidIndexRangeAsync()
        {
            NodeId node = ToNodeId(new ExpandedNodeId("Scalar_Static_Arrays_Double", Constants.ReferenceServerNamespaceUri));
            HistoryReadResponse read = await ReadRawAsync(Sample(0), DateTime.UtcNow, modified: true,
                indexRange: "5:2", nodes: node).ConfigureAwait(false);
            Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadIndexRangeInvalid));
        }

        // ---------------------------------------------------------------- Time Instance

        [Test]
        [Property("Compliance", "Historical Access Time Instance | 001")]
        public async Task ReadAtTimeOneExistingTimestampAsync()
        {
            List<DataValue> values = await ReadAtTimeAsync(Node("Double"), false, Sample(12)).ConfigureAwait(false);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That(ToDouble(values[0]), Is.EqualTo(12));
            Assert.That((DateTime)values[0].SourceTimestamp, Is.EqualTo(Sample(12)));
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        [Property("Compliance", "Historical Access Time Instance | 002")]
        public async Task ReadAtTimeUnorderedTimestampsAsync()
        {
            // Part 11 §6.4.5.2: one value per requested time, in the order of the request.
            List<DataValue> values = await ReadAtTimeAsync(Node("Double"), false, Sample(15), Sample(2), Sample(11)).ConfigureAwait(false);
            Assert.That(values.Select(ToDouble), Is.EqualTo(new double[] { 15, 2, 11 }));
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.EqualTo(new[] { Sample(15), Sample(2), Sample(11) }));
        }

        [Test]
        [Property("Compliance", "Historical Access Time Instance | 003")]
        public async Task ReadAtTimeUnorderedTimestampsOnThreeNodesAsync()
        {
            DateTime[] times = [Sample(15), Sample(2), Sample(11)];
            HistoryReadResponse read = await ReadAsync(
                new ReadAtTimeDetails { ReqTimes = times.Select(t => (DateTimeUtc)t).ToArrayOf(), UseSimpleBounds = false },
                TimestampsToReturn.Source,
                [new() { NodeId = Node("Double") }, new() { NodeId = Node("Float") }, new() { NodeId = Node("Int32") }]).ConfigureAwait(false);
            foreach (HistoryReadResult result in read.Results)
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                Assert.That(Values(result).Select(ToDouble), Is.EqualTo(new double[] { 15, 2, 11 }));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Property("Compliance", "Historical Access Time Instance | 004")]
        [Property("Compliance", "Historical Access Time Instance | 006")]
        public async Task ReadAtTimeBetweenSamplesInterpolatesAsync(bool simpleBounds)
        {
            // sample 10 = 10 and sample 11 = 11 are Good; halfway lies 10.5 (Part 11 §6.4.5.2,
            // Part 13 §3.1.8: interpolated, StatusCode with the Interpolated bit). UseSimpleBounds
            // changes only how Bad and Uncertain neighbours are treated.
            List<DataValue> values = await ReadAtTimeAsync(Node("Double"), simpleBounds, Gap(10)).ConfigureAwait(false);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That(ToDouble(values[0]), Is.EqualTo(10.5).Within(1e-9));
            Assert.That((DateTime)values[0].SourceTimestamp, Is.EqualTo(Gap(10)));
            Assert.That(values[0].StatusCode.AggregateBits.HasFlag(AggregateBits.Interpolated), Is.True,
                values[0].StatusCode.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        [Property("Compliance", "Historical Access Time Instance | 005")]
        [Property("Compliance", "Historical Access Time Instance | 007")]
        public async Task ReadAtTimeOnThreeNodesAsync(bool simpleBounds)
        {
            HistoryReadResponse read = await ReadAsync(
                new ReadAtTimeDetails { ReqTimes = new[] { (DateTimeUtc)Sample(14), (DateTimeUtc)Gap(20) }.ToArrayOf(), UseSimpleBounds = simpleBounds },
                TimestampsToReturn.Source,
                [new() { NodeId = Node("Double") }, new() { NodeId = Node("Float") }, new() { NodeId = Node("Int64") }]).ConfigureAwait(false);
            foreach (HistoryReadResult result in read.Results)
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                List<DataValue> values = Values(result);
                Assert.That(values, Has.Count.EqualTo(2));
                Assert.That(ToDouble(values[0]), Is.EqualTo(14));
                Assert.That(values[1].StatusCode.AggregateBits.HasFlag(AggregateBits.Interpolated), Is.True);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Time Instance | 008")]
        public async Task ReadAtTimeExistingAndMissingTimestampsWithSimpleBoundsAsync()
        {
            DateTime[] times = [Sample(12), Sample(13), Gap(14), Gap(15), Gap(20)];
            List<DataValue> values = await ReadAtTimeAsync(Node("Double"), true, times).ConfigureAwait(false);
            Assert.That(values, Has.Count.EqualTo(times.Length));
            Assert.That(values.Select(v => (DateTime)v.SourceTimestamp), Is.EqualTo(times));
            for (int i = 0; i < values.Count; i++)
            {
                bool interpolated = values[i].StatusCode.AggregateBits.HasFlag(AggregateBits.Interpolated);
                Assert.That(interpolated, Is.EqualTo(i >= 2), $"Interpolated bit of value {i}: {values[i].StatusCode}");
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Time Instance | Err-001")]
        public async Task ReadAtTimeWithoutTimestampsIsRejectedAsync()
        {
            StatusCode status;
            try
            {
                HistoryReadResponse read = await Session.HistoryReadAsync(
                    null,
                    new ExtensionObject(new ReadAtTimeDetails { ReqTimes = [], UseSimpleBounds = false }),
                    TimestampsToReturn.Source,
                    false,
                    new HistoryReadValueId[] { new() { NodeId = Node("Double") } }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                status = StatusCode.IsBad(read.ResponseHeader.ServiceResult) ? read.ResponseHeader.ServiceResult : read.Results[0].StatusCode;
            }
            catch (ServiceResultException e)
            {
                status = e.StatusCode;
            }

            Assert.That(status.Code, Is.AnyOf(StatusCodes.BadNothingToDo.Code, StatusCodes.BadHistoryOperationInvalid.Code), status.ToString());
        }

        [Test]
        [Property("Compliance", "Historical Access Time Instance | Err-002")]
        public async Task ReadAtTimeReturningSourceTimestampOnlyAsync()
        {
            HistoryReadResponse read = await ReadAsync(
                new ReadAtTimeDetails { ReqTimes = new[] { (DateTimeUtc)Sample(16) }.ToArrayOf() },
                TimestampsToReturn.Source,
                [new() { NodeId = Node("Double") }]).ConfigureAwait(false);
            List<DataValue> values = Values(read.Results[0]);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That((DateTime)values[0].SourceTimestamp, Is.EqualTo(Sample(16)));
            Assert.That(values[0].ServerTimestamp, Is.EqualTo(DateTimeUtc.MinValue));
        }

        // ---------------------------------------------------------------- Data Max Nodes Read

        [Test]
        [Property("Compliance", "Historical Access Data Max Nodes Read | 000")]
        public async Task MaxNodesPerHistoryReadDataIsReadableAsync()
        {
            DataValue value = await ReadValueAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadData).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, value.StatusCode.ToString());
            Assert.That(value.WrappedValue.TryGetValue(out uint _), Is.True);
        }

        [Test]
        [Property("Compliance", "Historical Access Data Max Nodes Read | 001")]
        [Property("Compliance", "Historical Access Data Max Nodes Read | 002")]
        public async Task ReadMaxNodesWithOneValuePerNodeAsync()
        {
            DataValue limit = await ReadValueAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadData).ConfigureAwait(false);
            limit.WrappedValue.TryGetValue(out uint max);
            string[] types = ["Double", "Float", "Int16", "Int32", "Int64", "UInt16", "UInt32", "UInt64", "Byte", "SByte"];

            // the full advertised limit, each node returning exactly one value and no
            // continuation point.
            int full = max == 0 ? 1000 : (int)max;
            HistoryReadValueId[] allNodes = Enumerable.Range(0, full)
                .Select(i => new HistoryReadValueId { NodeId = Node(types[i % types.Length]) })
                .ToArray();
            HistoryReadResponse fullRead = await ReadAsync(
                new ReadRawModifiedDetails { StartTime = Sample(0), EndTime = Sample(0).AddSeconds(1) },
                TimestampsToReturn.Source,
                allNodes).ConfigureAwait(false);
            foreach (HistoryReadResult result in fullRead.Results)
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                Assert.That(Values(result), Has.Count.EqualTo(1));
                Assert.That(result.ContinuationPoint.IsEmpty, Is.True);
            }

            // one value per node with more data left: as many nodes as the session has
            // history continuation points.
            DataValue cpLimit = await ReadValueAsync(VariableIds.Server_ServerCapabilities_MaxHistoryContinuationPoints).ConfigureAwait(false);
            cpLimit.WrappedValue.TryGetValue(out ushort maxContinuationPoints);
            int count = maxContinuationPoints == 0 ? Math.Min(full, 100) : Math.Min(full, (int)maxContinuationPoints);
            HistoryReadValueId[] nodes = [.. allNodes.Take(count)];

            HistoryReadResponse read = await ReadAsync(
                new ReadRawModifiedDetails { StartTime = Sample(0), EndTime = DateTime.UtcNow, NumValuesPerNode = 1 },
                TimestampsToReturn.Source,
                nodes).ConfigureAwait(false);
            foreach (HistoryReadResult result in read.Results)
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                Assert.That(Values(result), Has.Count.EqualTo(1));
                Assert.That(result.ContinuationPoint.IsEmpty, Is.False);
            }

            // release every continuation point (002 repeats the read).
            HistoryReadResponse released = await ReadAsync(
                new ReadRawModifiedDetails { StartTime = Sample(0), EndTime = DateTime.UtcNow, NumValuesPerNode = 1 },
                TimestampsToReturn.Source,
                [.. read.Results.ToArray()!.Select((r, i) => new HistoryReadValueId { NodeId = nodes[i].NodeId, ContinuationPoint = r.ContinuationPoint })],
                release: true).ConfigureAwait(false);
            Assert.That(released.Results.ToArray()!.Select(r => r.StatusCode), Is.All.Matches<StatusCode>(StatusCode.IsGood));
        }

        // ---------------------------------------------------------------- Read Raw (CTT: not implemented)

        [Test]
        [Property("Compliance", "Historical Access Read Raw | Err-006")]
        public async Task ReadRawWithEmptyDetailsIsInvalidAsync()
        {
            ServiceResultException? e = await Assert.ThrowsAsync<ServiceResultException>(async () => await Session.HistoryReadAsync(
                null,
                new ExtensionObject(new ReadRawModifiedDetails()),
                TimestampsToReturn.Both,
                false,
                new HistoryReadValueId[] { new() { NodeId = Node("Double") } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false));
            Assert.That(e!.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationInvalid));
        }

        [Test]
        [Property("Compliance", "Historical Access Read Raw | Err-018")]
        public async Task ReadRawOverTimespanWithoutRecordsAsync()
        {
            // Part 11 1.05 §6.4.3.2 / Table 17: no data in the range is GoodNoData (the test case
            // still names the 1.03 code BadNoData).
            HistoryReadResponse read = await ReadRawAsync(FixedStart.AddDays(-400), FixedStart.AddDays(-399), nodes: Node("Double")).ConfigureAwait(false);
            Assert.That(read.Results[0].StatusCode.Code,
                Is.AnyOf(StatusCodes.GoodNoData.Code, StatusCodes.BadNoData.Code), read.Results[0].StatusCode.ToString());
            Assert.That(Values(read.Results[0]), Is.Empty);
        }

        [Test]
        [Property("Compliance", "Historical Access Read Raw | Err-023")]
        public async Task ReadRawWithIndexRangeOnScalarAsync()
        {
            HistoryReadResponse read = await ReadRawAsync(Sample(0), Sample(20), timestamps: TimestampsToReturn.Source,
                indexRange: "1", nodes: Node("UInt16")).ConfigureAwait(false);
            HistoryReadResult result = read.Results[0];
            if (StatusCode.IsBad(result.StatusCode))
            {
                Assert.That(result.StatusCode.Code,
                    Is.AnyOf(StatusCodes.BadIndexRangeNoData.Code, StatusCodes.BadIndexRangeInvalid.Code), result.StatusCode.ToString());
                return;
            }

            // otherwise each value reports the IndexRange error (Part 4 §7.27).
            List<DataValue> values = Values(result);
            Assert.That(values, Is.Not.Empty);
            Assert.That(values.Select(v => v.StatusCode.Code),
                Is.All.AnyOf(StatusCodes.BadIndexRangeNoData.Code, StatusCodes.BadIndexRangeInvalid.Code));
        }

        // ---------------------------------------------------------------- Lab: many nodes, short timeout

        [Test]
        [Property("Compliance", "Historical Access Read Raw | 021")]
        [Property("Compliance", "Historical Access Modified Values | 014")]
        [Property("Compliance", "Aggregates | 001")]
        public async Task HistoryReadOfManyNodesWithShortTimeoutAsync()
        {
            // The address space part with the most history: every scalar and array history node,
            // repeated up to MaxNodesPerHistoryReadData, read raw, modified and processed with a
            // 200 ms timeout. The server answers in time or with BadTimeout, never with a broken
            // response, and keeps serving the session.
            DataValue limit = await ReadValueAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadData).ConfigureAwait(false);
            limit.WrappedValue.TryGetValue(out uint max);
            int count = max == 0 ? 500 : (int)Math.Min(max, 500);
            string[] types = ["Double", "Float", "Int16", "Int32", "Int64", "UInt16", "UInt32", "UInt64", "Byte", "SByte", "Boolean", "String", "DateTime"];
            HistoryReadValueId[] nodes = Enumerable.Range(0, count)
                .Select(i => new HistoryReadValueId { NodeId = Node(types[i % types.Length]) })
                .ToArray();

            IEncodeable[] requests =
            [
                new ReadRawModifiedDetails { StartTime = Sample(0), EndTime = DateTime.UtcNow },
                new ReadRawModifiedDetails { StartTime = Sample(0), EndTime = DateTime.UtcNow, IsReadModified = true },
                new ReadProcessedDetails
                {
                    StartTime = Sample(0),
                    EndTime = Sample(399),
                    ProcessingInterval = 60_000,
                    AggregateType = Enumerable.Repeat(ObjectIds.AggregateFunction_Average, count).ToArrayOf(),
                    AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
                }
            ];
            foreach (IEncodeable details in requests)
            {
                try
                {
                    HistoryReadResponse response = await Session.HistoryReadAsync(
                        new RequestHeader { TimeoutHint = 200 },
                        new ExtensionObject(details),
                        TimestampsToReturn.Source,
                        false,
                        nodes.ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false);
                    Assert.That(response.Results, Has.Count.EqualTo(count));
                    foreach (HistoryReadResult result in response.Results)
                    {
                        // a node may run out of time or of continuation points, but not fail.
                        Assert.That(
                            StatusCode.IsNotBad(result.StatusCode) ||
                                result.StatusCode.CodeBits == StatusCodes.BadTimeout.CodeBits ||
                                result.StatusCode.CodeBits == StatusCodes.BadNoContinuationPoints.CodeBits,
                            Is.True,
                            $"{details.GetType().Name}: {result.StatusCode}");
                    }
                    HistoryReadValueId[] pending = [.. response.Results.ToArray()!
                        .Select((r, i) => new HistoryReadValueId { NodeId = nodes[i].NodeId, ContinuationPoint = r.ContinuationPoint })
                        .Where(n => !n.ContinuationPoint.IsEmpty)];
                    if (pending.Length > 0)
                    {
                        await ReadAsync(details, TimestampsToReturn.Source, pending, release: true).ConfigureAwait(false);
                    }
                }
                catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadTimeout ||
                    e.StatusCode == StatusCodes.BadRequestTimeout)
                {
                    // timing out is the other correct answer
                }
            }

            DataValue alive = await ReadValueAsync(VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(alive.StatusCode), Is.True);
        }

        [Test]
        [Property("Compliance", "Historical Access Modified Values | 014")]
        public async Task ReadModifiedOfManyNodesIsPagedToTheMessageSizeLimitAsync()
        {
            // The modification logs of 500 nodes do not fit one response. The server returns the
            // values that fit, and continuation points for the others.
            string[] types = ["Double", "Float", "Int16", "Int32", "Int64", "UInt16", "UInt32", "UInt64"];
            HistoryReadValueId[] nodes = Enumerable.Range(0, 500)
                .Select(i => new HistoryReadValueId { NodeId = Node(types[i % types.Length]) })
                .ToArray();
            var details = new ReadRawModifiedDetails { StartTime = Sample(0), EndTime = DateTime.UtcNow, IsReadModified = true };

            HistoryReadResponse response = await ReadAsync(details, TimestampsToReturn.Source, nodes).ConfigureAwait(false);

            HistoryReadResult[] results = response.Results.ToArray()!;
            Assert.That(
                results.Select(r => r.StatusCode.CodeBits),
                Is.All.AnyOf(StatusCodes.Good.CodeBits, StatusCodes.BadNoContinuationPoints.CodeBits));
            Assert.That(Values(results[0]), Is.Not.Empty);

            // the server keeps the latest continuation points of a session: the last node resumes.
            int last = Array.FindLastIndex(results, r => !r.ContinuationPoint.IsEmpty);
            Assert.That(last, Is.GreaterThanOrEqualTo(0), "the values exceed one response");
            List<(double, HistoryUpdateType)> paged = Log(results[last]);
            ByteString continuationPoint = results[last].ContinuationPoint;
            while (!continuationPoint.IsEmpty)
            {
                HistoryReadResult next = (await ReadAsync(
                    details,
                    TimestampsToReturn.Source,
                    [new() { NodeId = nodes[last].NodeId, ContinuationPoint = continuationPoint }]).ConfigureAwait(false)).Results[0];
                Assert.That(StatusCode.IsGood(next.StatusCode), Is.True, next.StatusCode.ToString());
                paged.AddRange(Log(next));
                continuationPoint = next.ContinuationPoint;
            }

            // read alone, the node fits the message size limit in pages of the server's own size.
            var expected = new List<(double, HistoryUpdateType)>();
            do
            {
                HistoryReadResult next = (await ReadAsync(
                    details,
                    TimestampsToReturn.Source,
                    [new() { NodeId = nodes[last].NodeId, ContinuationPoint = continuationPoint }]).ConfigureAwait(false)).Results[0];
                expected.AddRange(Log(next));
                continuationPoint = next.ContinuationPoint;
            }
            while (!continuationPoint.IsEmpty);
            Assert.That(paged, Is.EqualTo(expected));
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>Replaces fixed-date sample <paramref name="index"/> <paramref name="times"/> times with 1000, 1001, ...</summary>
        private async Task ModifyAsync(NodeId node, int index, int times)
        {
            for (int i = 0; i < times; i++)
            {
                ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                    UpdateData(node, PerformUpdateType.Replace, Value(1000 + i, Sample(index)))).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(results[0].OperationResults[0]), Is.True, results[0].OperationResults[0].ToString());
            }
        }

        private async Task<List<DataValue>> ReadAtTimeAsync(NodeId node, bool simpleBounds, params DateTime[] times)
        {
            HistoryReadResponse read = await ReadAsync(
                new ReadAtTimeDetails { ReqTimes = times.Select(t => (DateTimeUtc)t).ToArrayOf(), UseSimpleBounds = simpleBounds },
                TimestampsToReturn.Source,
                [new() { NodeId = node }]).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(read.Results[0].StatusCode), Is.True, read.Results[0].StatusCode.ToString());
            return Values(read.Results[0]);
        }
    }
}
