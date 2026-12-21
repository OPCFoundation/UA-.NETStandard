// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.History.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335: the HistoryUpdate test cases of Historical Access Insert Value,
    /// Replace Value and Update Value, and Attribute Historical Update, that the CTT (scripts
    /// 1.05.513) ships only as manual.js. Each test uses its own fixed-date sample indexes.
    /// </summary>
    /// <remarks>
    /// Part 11 §6.8.2: a HistoryUpdateResult's StatusCode is the result of the operation on the node
    /// (unknown, invalid or non-historizing node, missing access, invalid details); its
    /// OperationResults hold one result per value.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("HistoricalAccess")]
    [Category("HistoryUpdate")]
    public class HistoryUpdateComplianceTests : HistoryComplianceFixture
    {
        // ---------------------------------------------------------------- Attribute Historical Update

        [Test]
        [Property("Compliance", "Attribute Historical Update | 000")]
        [Property("Compliance", "Historical Access Delete Value | 011")]
        public async Task DeleteAtTimeCapabilityIsTrueAsync()
        {
            DataValue value = await ReadValueAsync(VariableIds.HistoryServerCapabilities_DeleteAtTimeCapability).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, value.StatusCode.ToString());
            Assert.That(value.WrappedValue.TryGetValue(out bool supported) && supported, Is.True);
        }

        // ---------------------------------------------------------------- Insert Value

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 013")]
        public async Task InsertArrayValueIntoArrayNodeAsync()
        {
            NodeId node = ToNodeId(new ExpandedNodeId("Scalar_Static_Arrays_Double", Constants.ReferenceServerNamespaceUri));
            DateTime at = FixedStart.AddDays(-30);
            var value = new DataValue(new Variant(new double[] { 5, 6, 7, 8, 9 }.ToArrayOf()), StatusCodes.Good, at);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, value)).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.GoodEntryInserted);

            HistoryReadResponse read = await ReadRawAsync(at, at.AddMilliseconds(1), nodes: node).ConfigureAwait(false);
            List<DataValue> values = Values(read.Results[0]);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That(values[0].WrappedValue.TryGetValue(out ArrayOf<double> array), Is.True);
            Assert.That(array.ToArray(), Is.EqualTo(new double[] { 5, 6, 7, 8, 9 }));
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | 018")]
        public async Task InsertValueWithPicosecondsBeyondResolutionAsync()
        {
            NodeId node = Node("Double");
            DateTime at = Gap(100);
            DataValue value = Value(1.5, at).WithSourcePicoseconds(5000).WithServerPicoseconds(5000);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Insert, value)).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[0].OperationResults, Has.Count.EqualTo(1));
            Assert.That(StatusCode.IsGood(results[0].OperationResults[0]), Is.True,
                results[0].OperationResults[0].ToString());
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-003")]
        [Property("Compliance", "Historical Access Replace Value | Err-001")]
        [Property("Compliance", "Historical Access Update Value | Err-001")]
        public async Task UpdateOnNonHistorizingNodeIsUnsupportedAsync()
        {
            // Insert Err-003 and Replace Err-001 expect BadHistoryOperationUnsupported; Update
            // Err-001 names BadHistoryOperationInvalid for the same situation. Part 11 Table 16:
            // Unsupported = the operation is not supported for the node; Invalid = invalid details.
            var value = new DataValue(new Variant(true), StatusCodes.Good, DateTime.UtcNow);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(NonHistorizingNode, PerformUpdateType.Insert, value),
                UpdateData(NonHistorizingNode, PerformUpdateType.Replace, value),
                UpdateData(NonHistorizingNode, PerformUpdateType.Update, value)).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-004")]
        [Property("Compliance", "Historical Access Replace Value | Err-002")]
        [Property("Compliance", "Historical Access Update Value | Err-002")]
        public async Task UpdateOnNodeWithoutHistoryWriteIsNotWritableAsync()
        {
            DataValue value = Value(1, Sample(5));
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(ReadOnlyHistoryNode, PerformUpdateType.Insert, Value(1, Gap(5))),
                UpdateData(ReadOnlyHistoryNode, PerformUpdateType.Replace, value),
                UpdateData(ReadOnlyHistoryNode, PerformUpdateType.Update, value)).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotWritable));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Insert Value | Err-010")]
        [Property("Compliance", "Historical Access Replace Value | Err-007")]
        [Property("Compliance", "Historical Access Update Value | Err-006")]
        [Property("Compliance", "Historical Access Update Value | Err-008")]
        public async Task UpdateOnNodeWithoutUserHistoryWriteIsDeniedAsync()
        {
            // Insert Err-010 and Replace Err-007 expect BadUserAccessDenied; Update Err-006 expects
            // BadNotWritable for UserAccessLevel.HistoryWrite = FALSE. Part 11 Table 16 lists
            // Bad_UserAccessDenied for missing user rights; both are accepted here.
            DataValue value = Value(1, Sample(5));
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(NoUserAccessHistoryNode, PerformUpdateType.Insert, Value(1, Gap(5))),
                UpdateData(NoUserAccessHistoryNode, PerformUpdateType.Replace, value),
                UpdateData(NoUserAccessHistoryNode, PerformUpdateType.Update, value)).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode.Code,
                    Is.AnyOf(StatusCodes.BadUserAccessDenied.Code, StatusCodes.BadNotWritable.Code),
                    result.StatusCode.ToString());
            }
        }

        // ---------------------------------------------------------------- Replace Value

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 000")]
        public async Task ReplaceAndUpdateCapabilitiesAreTrueAsync()
        {
            foreach (NodeId capability in new[]
            {
                VariableIds.HistoryServerCapabilities_UpdateDataCapability,
                VariableIds.HistoryServerCapabilities_ReplaceDataCapability
            })
            {
                DataValue value = await ReadValueAsync(capability).ConfigureAwait(false);
                Assert.That(value.WrappedValue.TryGetValue(out bool supported) && supported, Is.True, capability.ToString());
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 001")]
        [Property("Compliance", "Historical Access Replace Value | 002")]
        public async Task ReplaceOneValueAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double")], [10], StatusCodes.Good).ConfigureAwait(false);
            await ReplaceAndVerifyAsync([Node("Int64")], [11], StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 003")]
        [Property("Compliance", "Historical Access Replace Value | 004")]
        public async Task ReplaceOneValueOnMultipleNodesAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double"), Node("Float"), Node("Int32")], [12], StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 005")]
        public async Task ReplaceMultipleValuesAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double")], [20, 21, 22], StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 006")]
        public async Task ReplaceMultipleValuesOnMultipleNodesAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double"), Node("Float"), Node("Int32")], [23, 24], StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 007")]
        public async Task ReplaceOneValueGoodOrBadAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double")], [30], StatusCodes.Good).ConfigureAwait(false);
            await ReplaceAndVerifyAsync([Node("Float")], [30], StatusCodes.BadSensorFailure).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 008")]
        public async Task ReplaceOneValueWithBadStatusAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double")], [31], StatusCodes.BadSensorFailure).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 009")]
        public async Task ReplaceFiveValuesWithMixedStatusAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double")], [40, 41, 42, 43, 44], null).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 010")]
        public async Task ReplaceMultipleValuesOnMultipleNodesWithMixedStatusAsync()
        {
            await ReplaceAndVerifyAsync([Node("Double"), Node("Float"), Node("Int32")], [45, 46], null).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 011")]
        public async Task ReplaceWhereSomeTimestampsDoNotExistAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Replace, Value(1000, Sample(50))),
                UpdateData(Node("Float"), PerformUpdateType.Replace, Value(1000, Gap(50))),
                UpdateData(Node("Int32"), PerformUpdateType.Replace, Value(1000, Sample(50))),
                UpdateData(Node("Int64"), PerformUpdateType.Replace, Value(1000, Gap(50)))).ConfigureAwait(false);
            AssertReplaced(results[0]);
            AssertOperationResults(results[1], StatusCodes.BadNoEntryExists);
            AssertReplaced(results[2]);
            AssertOperationResults(results[3], StatusCodes.BadNoEntryExists);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 012")]
        [Property("Compliance", "Historical Access Update Value | 007")]
        public async Task UpdateValidInvalidValidUnknownNodesAsync()
        {
            foreach ((PerformUpdateType mode, int index) in new[] { (PerformUpdateType.Replace, 51), (PerformUpdateType.Update, 74) })
            {
                ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                    UpdateData(Node("Double"), mode, Value(1000, Sample(index))),
                    UpdateData(InvalidNode, mode, Value(1000, Sample(index))),
                    UpdateData(Node("Float"), mode, Value(1000, Sample(index))),
                    UpdateData(UnknownNode, mode, Value(1000, Sample(index)))).ConfigureAwait(false);
                AssertReplaced(results[0]);
                Assert.That(results[1].StatusCode.Code,
                    Is.AnyOf(StatusCodes.BadNodeIdInvalid.Code, StatusCodes.BadNodeIdUnknown.Code), $"{mode} [1]");
                AssertReplaced(results[2]);
                Assert.That(results[3].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), $"{mode} [3]");
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 013")]
        public async Task ReplaceOneRecordChangingServerTimestampAsync()
        {
            await ReplaceWithServerTimestampAsync([Node("Double")], [52]).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 014")]
        public async Task ReplaceMultipleRecordsChangingServerTimestampAsync()
        {
            await ReplaceWithServerTimestampAsync([Node("Double")], [53, 54]).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 015")]
        public async Task ReplaceOneRecordOnMultipleNodesChangingServerTimestampAsync()
        {
            await ReplaceWithServerTimestampAsync([Node("Double"), Node("Float"), Node("Int32")], [55]).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | 016")]
        public async Task ReplaceMultipleRecordsOnMultipleNodesChangingServerTimestampAsync()
        {
            await ReplaceWithServerTimestampAsync([Node("Double"), Node("Float"), Node("Int32")], [56, 58]).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | Err-003")]
        [Property("Compliance", "Historical Access Update Value | Err-003")]
        public async Task UpdateWithEmptyUpdateValuesIsInvalidAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Replace),
                UpdateData(Node("Double"), PerformUpdateType.Update)).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationInvalid));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | Err-004")]
        [Property("Compliance", "Historical Access Update Value | Err-004")]
        public async Task UpdateOnInvalidNodeIdAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(NodeId.Null, PerformUpdateType.Replace, Value(1, Sample(5))),
                UpdateData(NodeId.Null, PerformUpdateType.Update, Value(1, DateTime.UtcNow))).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | Err-005")]
        [Property("Compliance", "Historical Access Update Value | Err-005")]
        public async Task UpdateOnUnknownNodeIdAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(UnknownNode, PerformUpdateType.Replace, Value(1, Sample(5))),
                UpdateData(UnknownNode, PerformUpdateType.Update, Value(1, DateTime.UtcNow))).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | Err-006")]
        public async Task ReplaceWhereNoEntryExistsAsync()
        {
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Replace, Value(1, Gap(60)))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.BadNoEntryExists);
        }

        [Test]
        [Property("Compliance", "Historical Access Replace Value | Err-008")]
        public async Task ReplaceWithServerTimestampOnlyIsRejectedAsync()
        {
            // the SourceTimestamp identifies the value to replace (Part 11 §6.8.2); without one no
            // value matches.
            DataValue value = new DataValue(new Variant(1.0), StatusCodes.Good).WithServerTimestamp(FixedStart.AddSeconds(610));
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(Node("Double"), PerformUpdateType.Replace, value)).ConfigureAwait(false);
            HistoryUpdateResult result = results[0];
            bool rejected = StatusCode.IsBad(result.StatusCode) ||
                (result.OperationResults.Count == 1 && StatusCode.IsBad(result.OperationResults[0]));
            Assert.That(rejected, Is.True,
                $"StatusCode {result.StatusCode}, OperationResults {string.Join(", ", result.OperationResults.ToArray()!)}");
        }

        // ---------------------------------------------------------------- Update Value

        [Test]
        [Property("Compliance", "Historical Access Update Value | 003")]
        public async Task UpdateBadValueWhereTimestampDoesNotExistInsertsAsync()
        {
            NodeId node = Node("Double");
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(node, PerformUpdateType.Update, Value(1003, Gap(70), StatusCodes.BadSensorFailure))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.GoodEntryInserted);
            await AssertStoredAsync(node, Gap(70), 1003, StatusCodes.BadSensorFailure).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Update Value | 004")]
        public async Task UpdateOneExistingValueOnMultipleNodesAsync()
        {
            NodeId[] nodes = [Node("Double"), Node("Float"), Node("Int32")];
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                nodes.Select(n => UpdateData(n, PerformUpdateType.Update, Value(1004, Sample(71)))).ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertOperationResults(result, StatusCodes.GoodEntryReplaced);
            }

            foreach (NodeId node in nodes)
            {
                await AssertStoredAsync(node, Sample(71), 1004, StatusCodes.Good).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Update Value | 005")]
        public async Task UpdateOneNewValueOnMultipleNodesInsertsAsync()
        {
            NodeId[] nodes = [Node("Double"), Node("Float"), Node("Int32")];
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                nodes.Select(n => UpdateData(n, PerformUpdateType.Update, Value(1005, Gap(72)))).ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertOperationResults(result, StatusCodes.GoodEntryInserted);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Update Value | 006")]
        public async Task UpdateNewAndExistingValuesOnMultipleNodesAsync()
        {
            NodeId[] nodes = [Node("Double"), Node("Float"), Node("Int32")];
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                nodes.Select(n => UpdateData(n, PerformUpdateType.Update,
                    Value(1006, Sample(73)), Value(1007, Gap(73)))).ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertOperationResults(result, StatusCodes.GoodEntryReplaced, StatusCodes.GoodEntryInserted);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Update Value | 008")]
        public async Task UpdateMultipleExistingValuesOnOneNodeAsync()
        {
            NodeId node = Node("Double");
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(UpdateData(node, PerformUpdateType.Update,
                Value(1075, Sample(75)), Value(1076, Sample(76)), Value(1078, Sample(78)))).ConfigureAwait(false);
            AssertOperationResults(results[0], StatusCodes.GoodEntryReplaced, StatusCodes.GoodEntryReplaced, StatusCodes.GoodEntryReplaced);
            await AssertStoredAsync(node, Sample(76), 1076, StatusCodes.Good).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Historical Access Update Value | 009")]
        public async Task UpdateMultipleExistingValuesOnMultipleNodesAsync()
        {
            NodeId[] nodes = [Node("Double"), Node("Float"), Node("Int32")];
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                nodes.Select(n => UpdateData(n, PerformUpdateType.Update,
                    Value(1080, Sample(80)), Value(1081, Sample(81)))).ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertOperationResults(result, StatusCodes.GoodEntryReplaced, StatusCodes.GoodEntryReplaced);
            }
        }

        [Test]
        [Property("Compliance", "Historical Access Update Value | Err-007")]
        public async Task UpdateValueOneYearInTheFutureAsync()
        {
            // The test case leaves the expected result open ("?"). A server either stores the value
            // (GoodEntryInserted) or rejects it per value; it must not fail the operation or the call.
            NodeId node = Node("Double");
            DateTime future = DateTime.UtcNow.AddYears(1);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                UpdateData(node, PerformUpdateType.Update, Value(1, future))).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[0].OperationResults, Has.Count.EqualTo(1));
            if (StatusCode.IsGood(results[0].OperationResults[0]))
            {
                Assert.That(results[0].OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
                await AssertStoredAsync(node, future, 1, StatusCodes.Good).ConfigureAwait(false);
            }
        }

        // ---------------------------------------------------------------- helpers

        private async Task ReplaceAndVerifyAsync(NodeId[] nodes, int[] indexes, StatusCode? status)
        {
            DataValue[] ValuesFor(NodeId node) => indexes
                .Select((index, i) => Value(2000 + index, Sample(index),
                    status ?? (i % 2 == 0 ? StatusCodes.Good : StatusCodes.BadSensorFailure)))
                .ToArray();

            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(
                nodes.Select(n => UpdateData(n, PerformUpdateType.Replace, ValuesFor(n))).ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertReplaced(result, indexes.Length);
            }

            foreach (NodeId node in nodes)
            {
                foreach (DataValue expected in ValuesFor(node))
                {
                    await AssertStoredAsync(node, (DateTime)expected.SourceTimestamp, ToDouble(expected), expected.StatusCode).ConfigureAwait(false);
                }
            }
        }

        private async Task ReplaceWithServerTimestampAsync(NodeId[] nodes, int[] indexes)
        {
            DateTime serverTimestamp = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            ArrayOf<HistoryUpdateResult> results = await UpdateAsync(nodes.Select(n => UpdateData(
                n,
                PerformUpdateType.Replace,
                indexes.Select(i => Value(3000 + i, Sample(i)).WithServerTimestamp(serverTimestamp.AddSeconds(i))).ToArray()!))
                .ToArray()!).ConfigureAwait(false);
            foreach (HistoryUpdateResult result in results)
            {
                AssertReplaced(result, indexes.Length);
            }

            foreach (NodeId node in nodes)
            {
                foreach (int index in indexes)
                {
                    await AssertStoredAsync(node, Sample(index), 3000 + index, StatusCodes.Good, serverTimestamp.AddSeconds(index)).ConfigureAwait(false);
                }
            }
        }

        private static void AssertReplaced(HistoryUpdateResult result, int count = 1)
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), "operation StatusCode");
            Assert.That(result.OperationResults, Has.Count.EqualTo(count), "OperationResults");
            foreach (StatusCode code in result.OperationResults)
            {
                // Replace Value 001-016: "Good or GoodEntryReplaced".
                Assert.That(code.Code, Is.AnyOf(StatusCodes.Good.Code, StatusCodes.GoodEntryReplaced.Code), code.ToString());
            }
        }

        private async Task AssertStoredAsync(NodeId node, DateTime at, double value, StatusCode status, DateTime? serverTimestamp = null)
        {
            HistoryReadResponse read = await ReadRawAsync(at, at.AddMilliseconds(1), nodes: node).ConfigureAwait(false);
            List<DataValue> values = Values(read.Results[0]);
            Assert.That(values, Has.Count.EqualTo(1), $"{node} at {at:O}");
            Assert.That(ToDouble(values[0]), Is.EqualTo(value), $"{node} at {at:O}");
            Assert.That(CodeBits(values[0].StatusCode), Is.EqualTo(CodeBits(status)), $"{node} at {at:O}");
            if (serverTimestamp != null)
            {
                Assert.That((DateTime)values[0].ServerTimestamp, Is.EqualTo(serverTimestamp.Value), $"{node} ServerTimestamp at {at:O}");
            }
        }
    }
}
