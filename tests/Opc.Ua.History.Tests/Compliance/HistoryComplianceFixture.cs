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
    /// Helpers for the Historical Access test cases of server test suite 3335 that the CTT ships only
    /// as manual.js. The reference server seeds every scalar history node with a fixed-date segment:
    /// sample i (0-399) has SourceTimestamp 2026-01-01T00:00:00Z + i * 10 s + 1.234 s, ServerTimestamp
    /// without the 1.234 s, value i, and the status Bad for i mod 10 = 7, Uncertain for i mod 10 = 9
    /// and Good otherwise (150-267 Good, 268 and 275-279 Bad). Tests that change history use their own
    /// node or their own sample indexes, so the tests of one fixture do not see each other's changes.
    /// </summary>
    public abstract class HistoryComplianceFixture : TestFixture
    {
        /// <summary>Start of the fixed-date history segment.</summary>
        protected static readonly DateTime FixedStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>A Variable that does not historize (Historizing = false, no HistoryRead).</summary>
        protected NodeId NonHistorizingNode =>
            ToNodeId(new ExpandedNodeId("Scalar_Static_NonHistorizing_Boolean", Constants.ReferenceServerNamespaceUri));

        /// <summary>A historizing Variable whose AccessLevel has HistoryRead but not HistoryWrite.</summary>
        protected NodeId ReadOnlyHistoryNode =>
            ToNodeId(new ExpandedNodeId("AccessRights_AccessAll_RO", Constants.ReferenceServerNamespaceUri));

        /// <summary>
        /// A historizing Variable whose AccessLevel has HistoryWrite but whose UserAccessLevel
        /// does not, so only the user-access check can reject a history update.
        /// </summary>
        protected NodeId NoUserAccessHistoryNode =>
            ToNodeId(new ExpandedNodeId("AccessRights_AccessAll_RW_NotUser", Constants.ReferenceServerNamespaceUri));

        /// <summary>A NodeId in the server's namespace that does not exist.</summary>
        protected NodeId UnknownNode =>
            ToNodeId(new ExpandedNodeId("Compliance3335_DoesNotExist", Constants.ReferenceServerNamespaceUri));

        /// <summary>A syntactically invalid NodeId (namespace index that the server does not have).</summary>
        protected static NodeId InvalidNode => new("x", 9999);

        /// <summary>The historizing scalar Variable Scalar_Static_&lt;type&gt;.</summary>
        protected NodeId Node(string type)
        {
            return ToNodeId(new ExpandedNodeId("Scalar_Static_" + type, Constants.ReferenceServerNamespaceUri));
        }

        /// <summary>SourceTimestamp of fixed-date sample <paramref name="index"/>.</summary>
        protected static DateTime Sample(int index)
        {
            return FixedStart.AddSeconds(index * 10).AddMilliseconds(1234);
        }

        /// <summary>A timestamp between fixed-date samples <paramref name="index"/> and index + 1.</summary>
        protected static DateTime Gap(int index)
        {
            return Sample(index).AddSeconds(5);
        }

        protected static ExtensionObject UpdateData(
            NodeId nodeId,
            PerformUpdateType mode,
            params DataValue[] values)
        {
            return new ExtensionObject(new UpdateDataDetails
            {
                NodeId = nodeId,
                PerformInsertReplace = mode,
                UpdateValues = values.ToArrayOf()
            });
        }

        protected static DataValue Value(double value, DateTime sourceTimestamp, StatusCode? status = null)
        {
            return new DataValue(new Variant(value), status ?? StatusCodes.Good, sourceTimestamp);
        }

        /// <summary>Calls HistoryUpdate and checks the service result and the result count.</summary>
        protected async Task<ArrayOf<HistoryUpdateResult>> UpdateAsync(params ExtensionObject[] details)
        {
            HistoryUpdateResponse response = await Session.HistoryUpdateAsync(
                null, details.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "ServiceResult");
            Assert.That(response.Results, Has.Count.EqualTo(details.Length), "Results");
            return response.Results;
        }

        /// <summary>Asserts the operation results of each HistoryUpdate result.</summary>
        protected static void AssertOperationResults(HistoryUpdateResult result, params StatusCode[] expected)
        {
            Assert.That(result.OperationResults.ToArray(), Is.EqualTo(expected), "OperationResults");

            // the server reports the common failure as the operation result when no value succeeded.
            if (expected.Any(StatusCode.IsGood))
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), "operation StatusCode");
            }
            else
            {
                Assert.That(result.StatusCode.Code, Is.AnyOf(StatusCodes.Good.Code, expected[0].Code), "operation StatusCode");
            }
        }

        /// <summary>
        /// The StatusCode of a stored value without the info bits that HistoryRead adds
        /// (HistorianBits, ExtraData; Part 4 §7.39.2).
        /// </summary>
        protected static uint CodeBits(StatusCode code)
        {
            return code.Code & 0xFFFF0000;
        }

        /// <summary>The value and UpdateType of every modification log entry, in response order.</summary>
        protected static List<(double Value, HistoryUpdateType Type)> Log(HistoryReadResult result)
        {
            List<DataValue> values = Values(result);
            List<ModificationInfo> infos = Modifications(result);
            Assert.That(infos, Has.Count.EqualTo(values.Count), "one ModificationInfo per value");
            return [.. values.Select((v, i) => (ToDouble(v), infos[i].UpdateType))];
        }

        /// <summary>HistoryRead with ReadRawModifiedDetails for one or more nodes.</summary>
        protected async Task<HistoryReadResponse> ReadRawAsync(
            DateTime start,
            DateTime end,
            uint numValues = 0,
            bool returnBounds = false,
            bool modified = false,
            TimestampsToReturn timestamps = TimestampsToReturn.Both,
            string? indexRange = null,
            params NodeId[] nodes)
        {
            return await ReadAsync(
                new ReadRawModifiedDetails
                {
                    StartTime = start,
                    EndTime = end,
                    NumValuesPerNode = numValues,
                    ReturnBounds = returnBounds,
                    IsReadModified = modified
                },
                timestamps,
                nodes.Select(n => new HistoryReadValueId { NodeId = n, IndexRange = indexRange }).ToArray()!)
                .ConfigureAwait(false);
        }

        protected async Task<HistoryReadResponse> ReadAsync(
            IEncodeable details,
            TimestampsToReturn timestamps,
            HistoryReadValueId[] nodes,
            bool release = false)
        {
            HistoryReadResponse response = await Session.HistoryReadAsync(
                null,
                new ExtensionObject(details),
                timestamps,
                release,
                nodes.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "ServiceResult");
            Assert.That(response.Results, Has.Count.EqualTo(nodes.Length), "Results");
            return response;
        }

        /// <summary>The data values of a HistoryRead result (HistoryData or HistoryModifiedData).</summary>
        protected static List<DataValue> Values(HistoryReadResult result)
        {
            if (result.HistoryData.TryGetValue(out HistoryModifiedData? modified))
            {
                return [.. modified!.DataValues];
            }

            if (result.HistoryData.TryGetValue(out HistoryData? data))
            {
                return [.. data!.DataValues];
            }

            // no history data: only a successful read or an explicit no-data status means the
            // history is empty; any other Bad status is a failed read.
            Assert.That(
                StatusCode.IsNotBad(result.StatusCode) ||
                    result.StatusCode.Code == StatusCodes.BadNoData.Code ||
                    result.StatusCode.Code == StatusCodes.BadBoundNotFound.Code,
                Is.True,
                $"history read failed: {result.StatusCode}");
            return [];
        }

        /// <summary>The modification infos of a ReadModified result.</summary>
        protected static List<ModificationInfo> Modifications(HistoryReadResult result)
        {
            return result.HistoryData.TryGetValue(out HistoryModifiedData? modified)
                ? [.. modified!.ModificationInfos]
                : [];
        }

        protected static double ToDouble(DataValue value)
        {
            return Convert.ToDouble(value.WrappedValue.AsBoxedObject(), System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Reads one value of the server's address space.</summary>
        protected async Task<DataValue> ReadValueAsync(NodeId nodeId)
        {
            ReadResponse response = await Session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                new ReadValueId[] { new() { NodeId = nodeId, AttributeId = Attributes.Value } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }
    }
}
