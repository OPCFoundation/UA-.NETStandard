// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// Compliance tests of Monitor Events that filter the AuditWriteUpdateEvents of the Server
    /// object by the written Attribute, Node and IndexRange. The event item belongs to a
    /// SecurityAdmin Session on an encrypted channel: only that Session may receive audit
    /// events. A write that matches the filter follows the writes that do not, so a missing
    /// event proves the filter and not a subscription that delivers nothing.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Auditing")]
    [NonParallelizable]
    public class MonitorEventsComplianceTests : TestFixture
    {
        private const string FilterRange = "2:3";
        private static readonly int[] s_array = [10, 11, 12, 13, 14];
        private static readonly int[] s_pair = [1, 2];
        private static readonly int[] s_single = [3];
        private static readonly double[] s_doubles = [10, 11, 12, 13, 14];
        private static readonly double[] s_doublePair = [1, 2];

        private static readonly (NodeId Type, string Name)[] s_writeFields =
        [
            (ObjectTypeIds.BaseEventType, BrowseNames.SourceNode),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.AttributeId),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.IndexRange),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.NewValue)
        ];

        /// <summary>
        /// Writes outside the filter (other elements, the whole array, the same elements of another
        /// array) raise no notification.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Events | 002")]
        public async Task WritesOutsideTheIndexRangeFilterAreNotReportedAsync()
        {
            NodeId array = ToNodeId(Constants.ScalarStaticArrayInt32);
            DataValue original = await Session.ReadValueAsync(array, CancellationToken.None).ConfigureAwait(false);
            NodeId otherArray = ToNodeId(Constants.ScalarStaticArrayDouble);
            DataValue otherOriginal = await Session.ReadValueAsync(otherArray, CancellationToken.None)
                .ConfigureAwait(false);
            await WriteAsync(array, new Variant(s_array.ToArrayOf()), null).ConfigureAwait(false);
            await WriteAsync(otherArray, new Variant(s_doubles.ToArrayOf()), null).ConfigureAwait(false);
            try
            {
                await using AuditEventRecorder recorder = await StartAsync(ArrayFilter(array)).ConfigureAwait(false);

                await WriteAsync(array, new Variant(s_pair.ToArrayOf()), "0:1").ConfigureAwait(false);
                await WriteAsync(array, new Variant(s_single.ToArrayOf()), "4").ConfigureAwait(false);
                await WriteAsync(array, new Variant(s_array.ToArrayOf()), null).ConfigureAwait(false);
                // differs from the filter in the SourceNode only.
                await WriteAsync(otherArray, new Variant(s_doublePair.ToArrayOf()), FilterRange)
                    .ConfigureAwait(false);
                string matching = await WriteAsync(array, new Variant(s_pair.ToArrayOf()), FilterRange)
                    .ConfigureAwait(false);

                List<AuditEventRecord> events = await recorder.WaitForAsync(e => e.ClientAuditEntryId == matching)
                    .ConfigureAwait(false);
                Assert.That(events, Has.Count.EqualTo(1), "The write inside the filter must be reported.");
                Assert.That(
                    recorder.Received.Select(e => e.ClientAuditEntryId),
                    Is.EqualTo(new[] { matching }),
                    "Only the write inside the filter may be reported.");
            }
            finally
            {
                await WriteAsync(array, original.WrappedValue, null).ConfigureAwait(false);
                await WriteAsync(otherArray, otherOriginal.WrappedValue, null).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Writes of the DisplayName of three nodes are reported, a Value write is not.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Events | 003")]
        public async Task DisplayNameWritesOfThreeNodesAreReportedAsync()
        {
            NodeId[] nodes =
            [
                ToNodeId(Constants.ScalarStaticInt32),
                ToNodeId(Constants.ScalarStaticDouble),
                ToNodeId(Constants.ScalarStaticString)
            ];
            await using AuditEventRecorder recorder = await StartAsync(
                Filter((WriteField(BrowseNames.AttributeId), new Variant(Attributes.DisplayName))))
                .ConfigureAwait(false);

            await WriteAsync(nodes[0], new Variant(1), null).ConfigureAwait(false);
            var written = new List<string>();
            foreach (NodeId node in nodes)
            {
                // the current name is written back, so no other test sees a change.
                ReadResponse current = await Session.ReadAsync(
                    null,
                    0,
                    TimestampsToReturn.Neither,
                    new[] { new ReadValueId { NodeId = node, AttributeId = Attributes.DisplayName } }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                written.Add(await WriteAsync(
                    node, current.Results[0].WrappedValue, null, Attributes.DisplayName).ConfigureAwait(false));
            }

            await recorder.WaitForAsync(e => written.Contains(e.ClientAuditEntryId!), nodes.Length)
                .ConfigureAwait(false);
            Assert.That(recorder.Received.Select(e => e.ClientAuditEntryId), Is.EquivalentTo(written));
            Assert.That(recorder.Received.Select(SourceNode), Is.EquivalentTo(nodes));
            foreach (AuditEventRecord e in recorder.Received)
            {
                Assert.That(e.EventType, Is.EqualTo(ObjectTypeIds.AuditWriteUpdateEventType));
                Assert.That(e.Field(BrowseNames.AttributeId).TryGetValue(out uint attributeId), Is.True);
                Assert.That(attributeId, Is.EqualTo(Attributes.DisplayName));
            }
        }

        /// <summary>
        /// Writes inside the filter are reported with the written IndexRange and values.
        /// </summary>
        [Test]
        [Property("Compliance", "Monitor Events | 004")]
        public async Task WritesInsideTheIndexRangeFilterAreReportedAsync()
        {
            NodeId array = ToNodeId(Constants.ScalarStaticArrayInt32);
            DataValue original = await Session.ReadValueAsync(array, CancellationToken.None).ConfigureAwait(false);
            await WriteAsync(array, new Variant(s_array.ToArrayOf()), null).ConfigureAwait(false);
            try
            {
                await using AuditEventRecorder recorder = await StartAsync(ArrayFilter(array)).ConfigureAwait(false);

                string first = await WriteAsync(array, new Variant(s_pair.ToArrayOf()), FilterRange)
                    .ConfigureAwait(false);
                string second = await WriteAsync(array, new Variant(s_pair.ToArrayOf()), FilterRange)
                    .ConfigureAwait(false);

                await recorder.WaitForAsync(
                    e => e.ClientAuditEntryId == first || e.ClientAuditEntryId == second, 2).ConfigureAwait(false);
                Assert.That(
                    recorder.Received.Select(e => e.ClientAuditEntryId),
                    Is.EqualTo(new[] { first, second }));
                foreach (AuditEventRecord e in recorder.Received)
                {
                    Assert.That(e.EventType, Is.EqualTo(ObjectTypeIds.AuditWriteUpdateEventType));
                    Assert.That(e.Status, Is.True);
                    Assert.That(SourceNode(e), Is.EqualTo(array));
                    Assert.That(e.Field(BrowseNames.IndexRange).TryGetValue(out string? range), Is.True);
                    Assert.That(range, Is.EqualTo(FilterRange));
                    Assert.That(e.Field(BrowseNames.NewValue).TryGetValue(out ArrayOf<int> newValue), Is.True);
                    Assert.That(newValue.ToArray(), Is.EqualTo(s_pair));
                }
            }
            finally
            {
                await WriteAsync(array, original.WrappedValue, null).ConfigureAwait(false);
            }
        }

        private async Task<AuditEventRecorder> StartAsync(ContentFilter where)
        {
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            Assert.That(admin, Is.Not.Null, "SecurityAdmin session");
            Assert.That(
                admin.ConfiguredEndpoint.Description.SecurityMode,
                Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            return await AuditEventRecorder.StartAsync(admin, true, where, s_writeFields).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes one attribute on the anonymous session of the fixture.
        /// </summary>
        /// <returns>The AuditEntryId that identifies the audit event of the write.</returns>
        private async Task<string> WriteAsync(
            NodeId node,
            Variant value,
            string? indexRange,
            uint attributeId = Attributes.Value)
        {
            string entryId = "monitor-events-" + Guid.NewGuid().ToString("N");
            WriteResponse response = await Session.WriteAsync(
                new RequestHeader { AuditEntryId = entryId },
                new[]
                {
                    new WriteValue
                    {
                        NodeId = node,
                        AttributeId = attributeId,
                        IndexRange = indexRange,
                        Value = new DataValue(value)
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0], Is.EqualTo((StatusCode)StatusCodes.Good), $"Write {node} {indexRange}");
            return entryId;
        }

        private static NodeId SourceNode(AuditEventRecord e)
        {
            return e.Field(BrowseNames.SourceNode).TryGetValue(out NodeId node) ? node : NodeId.Null;
        }

        private static ContentFilter ArrayFilter(NodeId array)
        {
            return Filter(
                (WriteField(BrowseNames.AttributeId), new Variant(Attributes.Value)),
                (new SimpleAttributeOperand(
                    ObjectTypeIds.BaseEventType,
                    new QualifiedName(BrowseNames.SourceNode)), new Variant(array)),
                (WriteField(BrowseNames.IndexRange), new Variant(FilterRange)));
        }

        private static SimpleAttributeOperand WriteField(string name)
        {
            return new SimpleAttributeOperand(ObjectTypeIds.AuditWriteUpdateEventType, new QualifiedName(name));
        }

        /// <summary>
        /// A where clause that requires every field to equal its value.
        /// </summary>
        private static ContentFilter Filter(params (SimpleAttributeOperand Field, Variant Value)[] conditions)
        {
            var filter = new ContentFilter();
            ContentFilterElement? all = null;
            foreach ((SimpleAttributeOperand field, Variant value) in conditions)
            {
                ContentFilterElement equals = filter.Push(
                    FilterOperator.Equals, Variant.FromStructure(field), value);
                all = all == null
                    ? equals
                    : filter.Push(FilterOperator.And, Variant.FromStructure(all), Variant.FromStructure(equals));
            }
            return filter;
        }
    }
}
