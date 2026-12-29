// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// Compliance tests for the "Auditing Base" test cases of the OPC Foundation
    /// server test suite (AANET, AARET, ADNET, ADRET, AWUET, AHUET, AUMET, AASET,
    /// ACSET, AOSCET, ASET, ACDM, ACExp, ACI, RMRC). The CTT has no scripts for
    /// them (its Auditing CUs are placeholders), so each case triggers the audited
    /// action and checks the audit event a SecurityAdmin subscription receives.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Auditing")]
    [Category("AuditingBase")]
    [NonParallelizable]
    public class AuditingBaseComplianceTests : TestFixture
    {
        private const string Cu = "Auditing Base | ";
        private static readonly uint[] s_displayNameAndDescription = [Attributes.DisplayName, Attributes.Description];
        private static readonly uint[] s_unknownSubscription = [0x7fff_0001u];

        private static readonly string[] s_commentDisableEnable =
            [BrowseNames.TimedShelve, BrowseNames.Unshelve, BrowseNames.Disable, BrowseNames.Enable];

        private static readonly string[] s_bothUsers = ["user1", "user2"];

        [Test]
        [Property("Compliance", Cu + "AANET-001")]
        public async Task AddSingleNodeRaisesAuditAddNodesEventAsync()
        {
            await AssertAddNodesAuditedAsync(1).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AANET-002")]
        public async Task AddMultipleNodesRaisesOneAuditAddNodesEventAsync()
        {
            await AssertAddNodesAuditedAsync(3).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AARET-001")]
        public async Task AddSingleReferenceRaisesAuditAddReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 1, referencesPerSource: 1, delete: false)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AARET-002")]
        public async Task AddMultipleReferencesOfOneNodeRaisesAuditAddReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 1, referencesPerSource: 3, delete: false)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AARET-003")]
        public async Task AddOneReferenceOfMultipleNodesRaisesAuditAddReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 3, referencesPerSource: 1, delete: false)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AARET-004")]
        public async Task AddMultipleReferencesOfMultipleNodesRaisesAuditAddReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 2, referencesPerSource: 2, delete: false)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "ADNET-001")]
        public async Task DeleteSingleNodeRaisesAuditDeleteNodesEventAsync()
        {
            await AssertDeleteNodesAuditedAsync(1).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "ADNET-002")]
        public async Task DeleteMultipleNodesRaisesOneAuditDeleteNodesEventAsync()
        {
            await AssertDeleteNodesAuditedAsync(3).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "ADRET-001")]
        public async Task DeleteSingleReferenceRaisesAuditDeleteReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 1, referencesPerSource: 1, delete: true)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "ADRET-002")]
        public async Task DeleteMultipleReferencesOfOneNodeRaisesAuditDeleteReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 1, referencesPerSource: 3, delete: true)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "ADRET-003")]
        public async Task DeleteOneReferenceOfMultipleNodesRaisesAuditDeleteReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 3, referencesPerSource: 1, delete: true)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "ADRET-004")]
        public async Task DeleteMultipleReferencesOfMultipleNodesRaisesAuditDeleteReferencesEventAsync()
        {
            await AssertReferencesAuditedAsync(sources: 2, referencesPerSource: 2, delete: true)
                .ConfigureAwait(false);
        }

        private async Task AssertAddNodesAuditedAsync(int count)
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(
                (ObjectTypeIds.AuditAddNodesEventType, BrowseNames.NodesToAdd)).ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            List<NodeId> added = await AddVariablesAsync(count, header).ConfigureAwait(false);
            try
            {
                List<AuditEventRecord> events = await recorder.WaitForAsync(
                    e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);

                Assert.That(events, Has.Count.EqualTo(1), "One AuditAddNodesEvent per AddNodes call.");
                AuditEventRecord ev = events[0];
                Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditAddNodesEventType));
                Assert.That(ev.Status, Is.True);
                Assert.That(ev.SourceName, Is.EqualTo("NodeManagement/AddNodes"));
                Assert.That(
                    ev.Field(BrowseNames.NodesToAdd).TryGetValue(out ArrayOf<ExtensionObject> items),
                    Is.True,
                    "NodesToAdd must hold the requested AddNodesItems.");
                Assert.That(items.Count, Is.EqualTo(count));
            }
            finally
            {
                await DeleteNodesAsync(added, null).ConfigureAwait(false);
            }
        }

        private async Task AssertDeleteNodesAuditedAsync(int count)
        {
            List<NodeId> added = await AddVariablesAsync(count, null).ConfigureAwait(false);

            await using AuditEventRecorder recorder = await StartRecorderAsync(
                (ObjectTypeIds.AuditDeleteNodesEventType, BrowseNames.NodesToDelete)).ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            await DeleteNodesAsync(added, header).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);

            Assert.That(events, Has.Count.EqualTo(1), "One AuditDeleteNodesEvent per DeleteNodes call.");
            AuditEventRecord ev = events[0];
            Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditDeleteNodesEventType));
            Assert.That(ev.Status, Is.True);
            Assert.That(ev.SourceName, Is.EqualTo("NodeManagement/DeleteNodes"));
            Assert.That(
                ev.Field(BrowseNames.NodesToDelete).TryGetValue(out ArrayOf<ExtensionObject> items),
                Is.True);
            Assert.That(items.Count, Is.EqualTo(count));
        }

        private async Task AssertReferencesAuditedAsync(int sources, int referencesPerSource, bool delete)
        {
            List<NodeId> nodes = await AddVariablesAsync(sources + referencesPerSource, null)
                .ConfigureAwait(false);
            try
            {
                var references = new List<(NodeId Source, NodeId Target)>();
                for (int s = 0; s < sources; s++)
                {
                    for (int t = 0; t < referencesPerSource; t++)
                    {
                        references.Add((nodes[s], nodes[sources + t]));
                    }
                }

                if (delete)
                {
                    await AddReferencesAsync(references, null).ConfigureAwait(false);
                }

                NodeId eventType = delete
                    ? ObjectTypeIds.AuditDeleteReferencesEventType
                    : ObjectTypeIds.AuditAddReferencesEventType;
                string field = delete ? BrowseNames.ReferencesToDelete : BrowseNames.ReferencesToAdd;

                await using AuditEventRecorder recorder = await StartRecorderAsync((eventType, field))
                    .ConfigureAwait(false);

                RequestHeader header = NewHeader(out string entryId);
                if (delete)
                {
                    DeleteReferencesResponse response = await Session.DeleteReferencesAsync(
                        header,
                        references.Select(r => new DeleteReferencesItem
                        {
                            SourceNodeId = r.Source,
                            ReferenceTypeId = ReferenceTypeIds.HasComponent,
                            IsForward = true,
                            TargetNodeId = r.Target,
                            DeleteBidirectional = true
                        }).ToArray().ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false);
                    Assert.That(response.Results.ToArray()!.All(StatusCode.IsGood), Is.True);
                }
                else
                {
                    await AddReferencesAsync(references, header).ConfigureAwait(false);
                }

                List<AuditEventRecord> events = await recorder.WaitForAsync(
                    e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);

                Assert.That(events, Has.Count.EqualTo(1), "One audit event per service call.");
                AuditEventRecord ev = events[0];
                Assert.That(ev.EventType, Is.EqualTo(eventType));
                Assert.That(ev.Status, Is.True);
                Assert.That(
                    ev.SourceName,
                    Is.EqualTo(delete ? "NodeManagement/DeleteReferences" : "NodeManagement/AddReferences"));
                Assert.That(ev.Field(field).TryGetValue(out ArrayOf<ExtensionObject> items), Is.True);
                Assert.That(items.Count, Is.EqualTo(references.Count));
            }
            finally
            {
                await DeleteNodesAsync(nodes, null).ConfigureAwait(false);
            }
        }

        private async Task<List<NodeId>> AddVariablesAsync(int count, RequestHeader? header)
        {
            var items = new AddNodesItem[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = new AddNodesItem
                {
                    ParentNodeId = new ExpandedNodeId(ObjectIds.ObjectsFolder),
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    RequestedNewNodeId = ExpandedNodeId.Null,
                    BrowseName = new QualifiedName("AuditBase_" + Guid.NewGuid().ToString("N"), 2),
                    NodeClass = NodeClass.Variable,
                    NodeAttributes = new ExtensionObject(new VariableAttributes
                    {
                        DisplayName = (LocalizedText)"Audit test variable",
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar,
                        AccessLevel = AccessLevels.CurrentReadOrWrite,
                        UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                        Value = new Variant(0)
                    }),
                    TypeDefinition = new ExpandedNodeId(VariableTypeIds.BaseDataVariableType)
                };
            }
            AddNodesResponse response = await Session.AddNodesAsync(
                header, items.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(count));
            var added = new List<NodeId>();
            foreach (AddNodesResult result in response.Results)
            {
                Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, $"AddNodes: {result.StatusCode}");
                added.Add(result.AddedNodeId);
            }
            return added;
        }

        private async Task AddReferencesAsync(
            List<(NodeId Source, NodeId Target)> references,
            RequestHeader? header)
        {
            AddReferencesResponse response = await Session.AddReferencesAsync(
                header,
                references.Select(r => new AddReferencesItem
                {
                    SourceNodeId = r.Source,
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    IsForward = true,
                    TargetNodeId = new ExpandedNodeId(r.Target),
                    TargetNodeClass = NodeClass.Variable
                }).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(
                response.Results.ToArray()!.All(StatusCode.IsGood),
                Is.True,
                "AddReferences: " + string.Join(", ", response.Results.ToArray()!));
        }

        private async Task DeleteNodesAsync(List<NodeId> nodes, RequestHeader? header)
        {
            DeleteNodesResponse response = await Session.DeleteNodesAsync(
                header,
                nodes.Select(n => new DeleteNodesItem
                {
                    NodeId = n,
                    DeleteTargetReferences = true
                }).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            if (header != null)
            {
                Assert.That(response.Results.ToArray()!.All(StatusCode.IsGood), Is.True);
            }
        }

        [Test]
        [Property("Compliance", Cu + "AWUET-001")]
        public async Task WriteValueOfSingleNodeRaisesAuditWriteUpdateEventAsync()
        {
            await AssertWritesAuditedAsync([Constants.ScalarStaticInt32]).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AWUET-002")]
        public async Task WriteValueOfMultipleNodesRaisesAuditWriteUpdateEventPerNodeAsync()
        {
            await AssertWritesAuditedAsync(
                [Constants.ScalarStaticInt32, Constants.ScalarStaticDouble, Constants.ScalarStaticString])
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Five writes, two to unknown nodes: the three valid writes are audited
        /// with Status TRUE; an unknown node has no node to audit, so no
        /// successful event may name it.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AWUET-003")]
        public async Task WriteValueOfValidAndUnknownNodesAuditsTheValidWritesAsync()
        {
            ExpandedNodeId[] valid =
                [Constants.ScalarStaticInt32, Constants.ScalarStaticDouble, Constants.ScalarStaticString];
            NodeId unknown1 = new NodeId("AuditBase_Unknown_" + Guid.NewGuid().ToString("N"), 2);
            NodeId unknown2 = new NodeId(Guid.NewGuid(), 2);

            await using AuditEventRecorder recorder = await StartRecorderAsync(WriteFields).ConfigureAwait(false);

            List<WriteValue> writes = await CurrentValueWritesAsync(valid).ConfigureAwait(false);
            writes.Insert(1, new WriteValue
            {
                NodeId = unknown1,
                AttributeId = Attributes.Value,
                Value = new DataValue(new Variant(1))
            });
            writes.Add(new WriteValue
            {
                NodeId = unknown2,
                AttributeId = Attributes.Value,
                Value = new DataValue(new Variant(1))
            });

            RequestHeader header = NewHeader(out string entryId);
            WriteResponse response = await Session.WriteAsync(
                header, writes.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[1], Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));
            Assert.That(response.Results[4], Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId, writes.Count).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(writes.Count), "One audit event per write operation.");
            Assert.That(
                events.Where(e => e.Status == true)
                    .Select(e => e.Field(BrowseNames.SourceNode).TryGetValue(out NodeId n) ? n : NodeId.Null),
                Is.EquivalentTo(valid.Select(ToNodeId)));
            Assert.That(
                events.Where(e => e.Status == false)
                    .Select(e => e.Field(BrowseNames.SourceNode).TryGetValue(out NodeId n) ? n : NodeId.Null),
                Is.EquivalentTo(new[] { unknown1, unknown2 }));
        }

        /// <summary>
        /// Writes the DisplayName and Description attributes of a static scalar
        /// of the reference server (its WriteMask allows them; the current values
        /// are written back): one audit event per written attribute with the
        /// AttributeId of the attribute.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AWUET-004")]
        public async Task WriteWritableAttributesRaisesAuditWriteUpdateEventPerAttributeAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticInt32);
            ReadResponse current = await Session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                new[]
                {
                    new ReadValueId { NodeId = node, AttributeId = Attributes.DisplayName },
                    new ReadValueId { NodeId = node, AttributeId = Attributes.Description }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);

            await using AuditEventRecorder recorder = await StartRecorderAsync(WriteFields).ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            WriteResponse response = await Session.WriteAsync(
                header,
                new[]
                {
                    new WriteValue
                    {
                        NodeId = node,
                        AttributeId = Attributes.DisplayName,
                        Value = new DataValue(current.Results[0].WrappedValue)
                    },
                    new WriteValue
                    {
                        NodeId = node,
                        AttributeId = Attributes.Description,
                        Value = new DataValue(current.Results[1].WrappedValue)
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.ToArray()!.All(StatusCode.IsGood), Is.True,
                "Write: " + string.Join(", ", response.Results.ToArray()!));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId, 2).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events.All(e => e.EventType == ObjectTypeIds.AuditWriteUpdateEventType), Is.True);
            Assert.That(events.All(e => e.Status == true), Is.True);
            Assert.That(
                events.Select(e => e.Field(BrowseNames.AttributeId).TryGetValue(out uint a) ? a : 0u),
                Is.EquivalentTo(s_displayNameAndDescription));
        }

        [Test]
        [Property("Compliance", Cu + "AWUET-005")]
        public async Task WriteWholeArrayRaisesAuditWriteUpdateEventAsync()
        {
            await AssertArrayWriteAuditedAsync(ArrayPart.All).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AWUET-006")]
        public async Task WriteFirstHalfOfArrayRaisesAuditWriteUpdateEventWithIndexRangeAsync()
        {
            await AssertArrayWriteAuditedAsync(ArrayPart.FirstHalf).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "AWUET-007")]
        public async Task WriteLastHalfOfArrayRaisesAuditWriteUpdateEventWithIndexRangeAsync()
        {
            await AssertArrayWriteAuditedAsync(ArrayPart.LastHalf).ConfigureAwait(false);
        }

        private enum ArrayPart
        {
            All,
            FirstHalf,
            LastHalf
        }

        private static readonly (NodeId Type, string Name)[] WriteFields =
        [
            (ObjectTypeIds.BaseEventType, BrowseNames.SourceNode),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.AttributeId),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.IndexRange),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.OldValue),
            (ObjectTypeIds.AuditWriteUpdateEventType, BrowseNames.NewValue)
        ];

        private async Task AssertWritesAuditedAsync(ExpandedNodeId[] nodes)
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(WriteFields).ConfigureAwait(false);

            List<WriteValue> writes = await CurrentValueWritesAsync(nodes).ConfigureAwait(false);
            RequestHeader header = NewHeader(out string entryId);
            WriteResponse response = await Session.WriteAsync(
                header, writes.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.ToArray()!.All(StatusCode.IsGood), Is.True);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId, nodes.Length).ConfigureAwait(false);

            Assert.That(events, Has.Count.EqualTo(nodes.Length), "One AuditWriteUpdateEvent per written node.");
            foreach (AuditEventRecord ev in events)
            {
                Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditWriteUpdateEventType));
                Assert.That(ev.Status, Is.True);
                Assert.That(ev.SourceName, Is.EqualTo("Attribute/Write"));
                Assert.That(ev.Field(BrowseNames.AttributeId).TryGetValue(out uint attributeId), Is.True);
                Assert.That(attributeId, Is.EqualTo(Attributes.Value));
                Assert.That(ev.Field(BrowseNames.NewValue).IsNull, Is.False, "NewValue");
            }
            Assert.That(
                events.Select(e => e.Field(BrowseNames.SourceNode).TryGetValue(out NodeId n) ? n : NodeId.Null),
                Is.EquivalentTo(nodes.Select(ToNodeId)));
        }

        private async Task AssertArrayWriteAuditedAsync(ArrayPart part)
        {
            NodeId node = ToNodeId(Constants.ScalarStaticArrayInt32);
            DataValue current = await Session.ReadValueAsync(node, CancellationToken.None).ConfigureAwait(false);
            int[] values = current.WrappedValue.TryGetValue(out ArrayOf<int> a) && a.Count >= 2
                ? a.ToArray()!
                : [1, 2, 3, 4];
            int half = values.Length / 2;
            string? indexRange = part switch
            {
                ArrayPart.FirstHalf => half == 1 ? "0" : $"0:{half - 1}",
                ArrayPart.LastHalf => values.Length - half == 1
                    ? $"{half}"
                    : $"{half}:{values.Length - 1}",
                _ => null
            };
            int[] written = part switch
            {
                ArrayPart.FirstHalf => values.Take(half).ToArray(),
                ArrayPart.LastHalf => values.Skip(half).ToArray(),
                _ => values
            };

            await using AuditEventRecorder recorder = await StartRecorderAsync(WriteFields).ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            WriteResponse response = await Session.WriteAsync(
                header,
                new[]
                {
                    new WriteValue
                    {
                        NodeId = node,
                        AttributeId = Attributes.Value,
                        IndexRange = indexRange,
                        Value = new DataValue(new Variant(written.ToArrayOf()))
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True, $"Write: {response.Results[0]}");

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            AuditEventRecord ev = events[0];
            Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditWriteUpdateEventType));
            Assert.That(ev.Status, Is.True);
            ev.Field(BrowseNames.IndexRange).TryGetValue(out string? auditedRange);
            Assert.That(
                string.IsNullOrEmpty(auditedRange) ? null : auditedRange,
                Is.EqualTo(indexRange),
                "IndexRange of the audit event.");
            Assert.That(ev.Field(BrowseNames.NewValue).IsNull, Is.False, "NewValue");
        }

        private async Task<List<WriteValue>> CurrentValueWritesAsync(ExpandedNodeId[] nodes)
        {
            var writes = new List<WriteValue>();
            foreach (ExpandedNodeId expanded in nodes)
            {
                NodeId node = ToNodeId(expanded);
                DataValue current = await Session.ReadValueAsync(node, CancellationToken.None)
                    .ConfigureAwait(false);
                writes.Add(new WriteValue
                {
                    NodeId = node,
                    AttributeId = Attributes.Value,
                    Value = new DataValue(current.WrappedValue)
                });
            }
            return writes;
        }

        private static readonly (NodeId Type, string Name)[] HistoryFields =
        [
            (ObjectTypeIds.AuditHistoryUpdateEventType, BrowseNames.ParameterDataTypeId),
            (ObjectTypeIds.AuditHistoryValueUpdateEventType, BrowseNames.UpdatedNode),
            (ObjectTypeIds.AuditHistoryValueUpdateEventType, BrowseNames.PerformInsertReplace),
            (ObjectTypeIds.AuditHistoryValueUpdateEventType, BrowseNames.NewValues)
        ];

        [Test]
        [Property("Compliance", Cu + "AHUET-001")]
        public async Task HistoryUpdateOfOneRecordRaisesAuditHistoryValueUpdateEventAsync()
        {
            NodeId node = ToNodeId(Constants.ScalarStaticDouble);
            await using AuditEventRecorder recorder = await StartRecorderAsync(HistoryFields).ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            HistoryUpdateResponse response = await Session.HistoryUpdateAsync(
                header,
                new[]
                {
                    new ExtensionObject(new UpdateDataDetails
                    {
                        NodeId = node,
                        PerformInsertReplace = PerformUpdateType.Insert,
                        UpdateValues = new[]
                        {
                            new DataValue(new Variant(42.0), StatusCodes.Good, DateTime.UtcNow.AddMinutes(-5))
                        }.ToArrayOf()
                    })
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            if (!StatusCode.IsGood(response.Results[0].StatusCode))
            {
                Assert.Fail($"HistoryUpdate on {node} failed: {response.Results[0].StatusCode}");
            }

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            AuditEventRecord ev = events[0];
            Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditHistoryValueUpdateEventType));
            Assert.That(ev.Status, Is.True);
            Assert.That(ev.Field(BrowseNames.UpdatedNode).TryGetValue(out NodeId updated), Is.True);
            Assert.That(updated, Is.EqualTo(node));
        }

        [Test]
        [Property("Compliance", Cu + "AHUET-002")]
        public async Task FailedHistoryUpdateRaisesAuditEventWithStatusFalseAsync()
        {
            // an unknown node: the update fails and is still audited (Part 4 §6.5.8).
            var node = new NodeId("AuditBase_NoHistory_" + Guid.NewGuid().ToString("N"), 2);
            await using AuditEventRecorder recorder = await StartRecorderAsync(HistoryFields).ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            HistoryUpdateResponse response = await Session.HistoryUpdateAsync(
                header,
                new[]
                {
                    new ExtensionObject(new UpdateDataDetails
                    {
                        NodeId = node,
                        PerformInsertReplace = PerformUpdateType.Insert,
                        UpdateValues = new[]
                        {
                            new DataValue(new Variant("x"), StatusCodes.Good, DateTime.UtcNow)
                        }.ToArrayOf()
                    })
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(response.Results[0].StatusCode), Is.True);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(1), "A failed HistoryUpdate is audited.");
            Assert.That(events.All(e => e.Status == false), Is.True);
        }

        private static readonly (NodeId Type, string Name)[] MethodFields =
        [
            (ObjectTypeIds.AuditUpdateMethodEventType, BrowseNames.MethodId),
            (ObjectTypeIds.AuditUpdateMethodEventType, BrowseNames.InputArguments),
            (ObjectTypeIds.AuditUpdateMethodEventType, BrowseNames.OutputArguments)
        ];

        /// <summary>
        /// Disable and Enable have no input arguments; the Condition audits them
        /// with AuditConditionEnableEventType, a subtype of
        /// AuditUpdateMethodEventType (Part 9 §5.10.4).
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AUMET-001")]
        public async Task MethodWithoutInputArgumentsRaisesAuditUpdateMethodEventAsync()
        {
            NodeId condition = await FindConditionAsync().ConfigureAwait(false);
            await using AuditEventRecorder recorder = await StartRecorderAsync(MethodFields).ConfigureAwait(false);

            string entryId = await CallAsync(
                (condition, MethodIds.ConditionType_Disable, []),
                (condition, MethodIds.ConditionType_Enable, [])).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId, 2).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(2));
            foreach (AuditEventRecord ev in events)
            {
                Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditConditionEnableEventType));
                Assert.That(ev.Status, Is.True);
                Assert.That(ev.Field(BrowseNames.MethodId).TryGetValue(out NodeId methodId), Is.True);
                Assert.That(
                    await MethodNameAsync(methodId).ConfigureAwait(false),
                    Is.AnyOf(BrowseNames.Disable, BrowseNames.Enable),
                    "MethodId names the called method (the instance method of the Condition).");
            }
        }

        /// <summary>
        /// TimedShelve has only an input argument (ShelvingTime) and is audited
        /// with AuditConditionShelvingEventType (Part 9 §5.10.7). AddComment would
        /// also do, but its EventId races with the alarm simulation.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AUMET-002")]
        public async Task MethodWithInputArgumentsRaisesAuditUpdateMethodEventWithArgumentsAsync()
        {
            NodeId condition = await FindConditionAsync().ConfigureAwait(false);
            await using AuditEventRecorder recorder = await StartRecorderAsync(MethodFields).ConfigureAwait(false);

            string entryId;
            try
            {
                entryId = await CallAsync(
                    (condition, MethodIds.ShelvedStateMachineType_TimedShelve, [new Variant(10000.0)]))
                    .ConfigureAwait(false);
            }
            finally
            {
                await Session.CallAsync(
                    null,
                    new[]
                    {
                        new CallMethodRequest { ObjectId = condition, MethodId = MethodIds.ShelvedStateMachineType_Unshelve }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            AuditEventRecord ev = events[0];
            Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.AuditConditionShelvingEventType));
            Assert.That(ev.Status, Is.True);
            Assert.That(ev.Field(BrowseNames.InputArguments).TryGetValue(out ArrayOf<Variant> inputs), Is.True);
            Assert.That(inputs.Count, Is.EqualTo(1));
            Assert.That(inputs[0].TryGetValue(out double shelvingTime) && shelvingTime == 10000.0, Is.True,
                "InputArguments carry the ShelvingTime.");
        }

        /// <summary>
        /// UpdateCertificate has input arguments and an output argument
        /// (applyChangesRequired). The push model audits every call with
        /// CertificateUpdateRequestedAuditEventType, a subtype of
        /// AuditUpdateMethodEventType (Part 12 §7.10.26), whether the update
        /// succeeds or not; here it fails because the certificate is no
        /// certificate, so nothing changes.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AUMET-004")]
        public async Task MethodWithInputAndOutputArgumentsRaisesAuditUpdateMethodEventAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(MethodFields).ConfigureAwait(false);
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            try
            {
                RequestHeader header = NewHeader(out string entryId);
                CallResponse response = await admin.CallAsync(
                    header,
                    new[]
                    {
                        new CallMethodRequest
                        {
                            ObjectId = ObjectIds.ServerConfiguration,
                            MethodId = MethodIds.ServerConfiguration_UpdateCertificate,
                            InputArguments = new[]
                            {
                                new Variant(ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup),
                                new Variant(ObjectTypeIds.RsaSha256ApplicationCertificateType),
                                new Variant(ByteString.From(new byte[16])),
                                new Variant(ArrayOf<ByteString>.Empty),
                                new Variant(string.Empty),
                                new Variant(ByteString.Empty)
                            }.ToArrayOf()
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsBad(response.Results[0].StatusCode), Is.True,
                    $"UpdateCertificate with no certificate: {response.Results[0].StatusCode}");

                List<AuditEventRecord> events = await recorder.WaitForAsync(
                    e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
                Assert.That(events, Has.Count.GreaterThanOrEqualTo(1));
                AuditEventRecord ev = events[0];
                Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.CertificateUpdateRequestedAuditEventType));
                Assert.That(ev.Status, Is.Not.Null, "Status tells success or failure.");
                Assert.That(ev.Field(BrowseNames.MethodId).TryGetValue(out NodeId methodId), Is.True);
                Assert.That(methodId, Is.EqualTo(MethodIds.ServerConfiguration_UpdateCertificate));
                Assert.That(ev.Field(BrowseNames.InputArguments).TryGetValue(out ArrayOf<Variant> inputs), Is.True);
                Assert.That(inputs.Count, Is.EqualTo(6));
            }
            finally
            {
                await admin.CloseAsync(2000, true, CancellationToken.None).ConfigureAwait(false);
                admin.Dispose();
            }
        }

        [Test]
        [Property("Compliance", Cu + "AUMET-005")]
        public async Task CallWithSeveralMethodsRaisesOneAuditEventPerMethodAsync()
        {
            NodeId condition = await FindConditionAsync().ConfigureAwait(false);
            await using AuditEventRecorder recorder = await StartRecorderAsync(MethodFields).ConfigureAwait(false);

            string entryId = await CallAsync(
                (condition, MethodIds.ShelvedStateMachineType_TimedShelve, [new Variant(10000.0)]),
                (condition, MethodIds.ShelvedStateMachineType_Unshelve, []),
                (condition, MethodIds.ConditionType_Disable, []),
                (condition, MethodIds.ConditionType_Enable, [])).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId, 4).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(4));
            var names = new List<string?>();
            foreach (AuditEventRecord ev in events)
            {
                Assert.That(ev.Field(BrowseNames.MethodId).TryGetValue(out NodeId m), Is.True);
                names.Add(await MethodNameAsync(m).ConfigureAwait(false));
            }
            Assert.That(names, Is.EquivalentTo(s_commentDisableEnable));
        }

        private async Task<string> CallAsync(params (NodeId Object, NodeId Method, Variant[] Args)[] calls)
        {
            RequestHeader header = NewHeader(out string entryId);
            CallResponse response = await Session.CallAsync(
                header,
                calls.Select(c => new CallMethodRequest
                {
                    ObjectId = c.Object,
                    MethodId = c.Method,
                    InputArguments = c.Args.ToArrayOf()
                }).ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            for (int i = 0; i < calls.Length; i++)
            {
                Assert.That(
                    StatusCode.IsGood(response.Results[i].StatusCode),
                    Is.True,
                    $"{calls[i].Method} on {calls[i].Object}: {response.Results[i].StatusCode}");
            }
            return entryId;
        }

        private async Task<string?> MethodNameAsync(NodeId method)
        {
            ReadResponse response = await Session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                new[] { new ReadValueId { NodeId = method, AttributeId = Attributes.BrowseName } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0].WrappedValue.TryGetValue(out QualifiedName name) ? name.Name : null;
        }

        private async Task<ByteString> ReadEventIdAsync(NodeId condition)
        {
            NodeId eventIdNode = await TranslateAsync(condition, BrowseNames.EventId).ConfigureAwait(false);
            DataValue value = await Session.ReadValueAsync(eventIdNode, CancellationToken.None).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out ByteString eventId), Is.True, "EventId");
            return eventId;
        }

        private async Task<NodeId> TranslateAsync(NodeId start, string browseName)
        {
            TranslateBrowsePathsToNodeIdsResponse response = await Session.TranslateBrowsePathsToNodeIdsAsync(
                null,
                new[]
                {
                    new BrowsePath
                    {
                        StartingNode = start,
                        RelativePath = new RelativePath
                        {
                            Elements = new[]
                            {
                                new RelativePathElement
                                {
                                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                                    IncludeSubtypes = true,
                                    TargetName = new QualifiedName(browseName)
                                }
                            }.ToArrayOf()
                        }
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0].Targets.Count, Is.GreaterThan(0), $"{start}/{browseName}");
            return ToNodeId(response.Results[0].Targets[0].TargetId);
        }

        /// <summary>
        /// Finds an alarm of the CTT mode alarm simulation (the AlarmNodeManager
        /// "Alarms" folder): an Object below a source variable whose type
        /// definition is not a folder.
        /// </summary>
        private async Task<NodeId> FindConditionAsync()
        {
            if (!m_condition.IsNull)
            {
                return m_condition;
            }
            NodeId alarms = NodeId.Null;
            foreach (ReferenceDescription r in await BrowseAsync(ObjectIds.ObjectsFolder).ConfigureAwait(false))
            {
                if (r.BrowseName.Name == "Alarms")
                {
                    alarms = ToNodeId(r.NodeId);
                }
            }
            Assert.That(alarms.IsNull, Is.False, "The CTT mode Alarms folder is missing.");

            var queue = new Queue<(NodeId Node, int Depth)>();
            queue.Enqueue((alarms, 0));
            while (queue.Count > 0)
            {
                (NodeId node, int depth) = queue.Dequeue();
                foreach (ReferenceDescription r in await BrowseAsync(node).ConfigureAwait(false))
                {
                    NodeId child = ToNodeId(r.NodeId);
                    if (r.NodeClass == NodeClass.Object &&
                        ToNodeId(r.TypeDefinition) == ObjectTypeIds.ExclusiveLevelAlarmType)
                    {
                        m_condition = child;
                        return child;
                    }
                    if (depth < 3 && r.NodeClass is NodeClass.Object or NodeClass.Variable)
                    {
                        queue.Enqueue((child, depth + 1));
                    }
                }
            }
            Assert.Fail("No ExclusiveLevelAlarm below the Alarms folder.");
            return NodeId.Null;
        }

        private async Task<List<ReferenceDescription>> BrowseAsync(NodeId node)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null,
                null,
                0,
                new[]
                {
                    new BrowseDescription
                    {
                        NodeId = node,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable),
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return [.. response.Results[0].References.ToArray()!];
        }

        private NodeId m_condition;

        private static readonly (NodeId Type, string Name)[] SessionFields =
        [
            (ObjectTypeIds.AuditCreateSessionEventType, BrowseNames.SecureChannelId),
            (ObjectTypeIds.AuditCreateSessionEventType, BrowseNames.ClientCertificateThumbprint),
            (ObjectTypeIds.AuditActivateSessionEventType, BrowseNames.UserIdentityToken)
        ];

        [Test]
        [Property("Compliance", Cu + "AASET-001")]
        public async Task ActivateSessionRaisesAuditActivateSessionEventAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(SessionFields).ConfigureAwait(false);
            ISession s = await OpenAuxSessionAsync().ConfigureAwait(false);
            NodeId sessionId = s.SessionId;
            await CloseAsync(s).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.SessionId == sessionId && e.EventType == ObjectTypeIds.AuditActivateSessionEventType)
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Status, Is.True);
            Assert.That(events[0].SourceName, Is.EqualTo("Session/ActivateSession"));
        }

        /// <summary>
        /// Two Sessions activated on one SecureChannel (a shared channel lease of
        /// the ClientChannelManager): both ActivateSession calls are audited and
        /// both events name the same SecureChannelId.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AASET-002")]
        public async Task ActivateSeveralSessionsOnOneChannelRaisesAuditEventPerSessionAsync()
        {
            ConfiguredEndpoint endpoint = await ClientFixture.GetEndpointAsync(ServerUrl, SecurityPolicies.None)
                .ConfigureAwait(false);
            await using var manager = new ClientChannelManager(ClientFixture.Config, Telemetry);
            await using AuditEventRecorder recorder = await StartRecorderAsync(
                (ObjectTypeIds.AuditActivateSessionEventType, BrowseNames.SecureChannelId)).ConfigureAwait(false);

            using Client.Session first = await Client.Session.CreateAsync(
                manager, ClientFixture.Config, endpoint, ct: CancellationToken.None).ConfigureAwait(false);
            using Client.Session second = await Client.Session.CreateAsync(
                manager, ClientFixture.Config, endpoint, ct: CancellationToken.None).ConfigureAwait(false);
            Assert.That(
                manager.GetChannelDiagnostics(),
                Has.Count.EqualTo(1),
                "Both sessions must share one SecureChannel.");
            NodeId[] ids = [first.SessionId, second.SessionId];

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => ids.Contains(e.SessionId) && e.EventType == ObjectTypeIds.AuditActivateSessionEventType, 2)
                .ConfigureAwait(false);
            await first.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await second.CloseAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events.All(e => e.Status == true), Is.True);
            Assert.That(events.Select(e => e.SessionId), Is.EquivalentTo(ids));
            var channelIds = new List<string>();
            foreach (AuditEventRecord e in events)
            {
                Assert.That(
                    e.Field(BrowseNames.SecureChannelId).TryGetValue(out string? channelId) &&
                    !string.IsNullOrEmpty(channelId),
                    Is.True,
                    "Every ActivateSession event names its SecureChannel.");
                channelIds.Add(channelId!);
            }
            Assert.That(
                channelIds.Distinct().Count(),
                Is.EqualTo(1),
                "Both ActivateSession events name the same SecureChannel.");
        }

        /// <summary>
        /// The Session is activated again with another user (Part 4 §5.7.3):
        /// the second ActivateSession is audited with the new user, then
        /// CloseSession raises an AuditSessionEvent.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "AASET-003")]
        public async Task ActivateSessionWithAnotherUserRaisesAuditEventForTheNewUserAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(SessionFields).ConfigureAwait(false);
            ISession s = await OpenAuxSessionAsync(
                SecurityPolicies.Basic256Sha256, new UserIdentity("user1", "password"u8)).ConfigureAwait(false);
            NodeId sessionId = s.SessionId;
            await s.UpdateSessionAsync(new UserIdentity("user2", "password1"u8), default, CancellationToken.None)
                .ConfigureAwait(false);
            await CloseAsync(s).ConfigureAwait(false);

            List<AuditEventRecord> activations = await recorder.WaitForAsync(
                e => e.SessionId == sessionId && e.EventType == ObjectTypeIds.AuditActivateSessionEventType, 2)
                .ConfigureAwait(false);
            Assert.That(activations, Has.Count.EqualTo(2));
            Assert.That(activations.All(e => e.Status == true), Is.True);
            Assert.That(activations.Select(e => e.ClientUserId), Is.EquivalentTo(s_bothUsers));

            List<AuditEventRecord> closes = await recorder.WaitForAsync(
                e => e.SessionId == sessionId && e.EventType == ObjectTypeIds.AuditSessionEventType)
                .ConfigureAwait(false);
            Assert.That(closes, Has.Count.EqualTo(1));
            Assert.That(closes[0].SourceName, Is.EqualTo("Session/CloseSession"));
        }

        [Test]
        [Property("Compliance", Cu + "AASET-004")]
        public async Task ActivateSessionWithInvalidCredentialsRaisesFailedAuditEventAsync()
        {
            string user = $"audit-bad-{Guid.NewGuid():N}";
            await using AuditEventRecorder recorder = await StartRecorderAsync(SessionFields).ConfigureAwait(false);

            ServiceResultException? error = null;
            try
            {
                ISession s = await OpenAuxSessionAsync(
                    SecurityPolicies.Basic256Sha256, new UserIdentity(user, "wrong"u8)).ConfigureAwait(false);
                await CloseAsync(s).ConfigureAwait(false);
            }
            catch (ServiceResultException e)
            {
                error = e;
            }
            Assert.That(error, Is.Not.Null, "Invalid credentials must be rejected.");

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditActivateSessionEventType && e.ClientUserId == user)
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(events.All(e => e.Status == false), Is.True);
        }

        [Test]
        [Property("Compliance", Cu + "ACSET-001")]
        [Property("Compliance", Cu + "ASET-003")]
        public async Task CreateAndCloseSessionRaiseAuditCreateSessionAndAuditSessionEventsAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(SessionFields).ConfigureAwait(false);
            ISession s = await OpenAuxSessionAsync(SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
            NodeId sessionId = s.SessionId;
            await CloseAsync(s).ConfigureAwait(false);

            List<AuditEventRecord> created = await recorder.WaitForAsync(
                e => e.SessionId == sessionId && e.EventType == ObjectTypeIds.AuditCreateSessionEventType)
                .ConfigureAwait(false);
            Assert.That(created, Has.Count.EqualTo(1));
            Assert.That(created[0].Status, Is.True);
            Assert.That(created[0].SourceName, Is.EqualTo("Session/CreateSession"));
            Assert.That(created[0].Field(BrowseNames.SecureChannelId).IsNull, Is.False, "SecureChannelId");
            Assert.That(
                created[0].Field(BrowseNames.ClientCertificateThumbprint).TryGetValue(out string? thumbprint) &&
                !string.IsNullOrEmpty(thumbprint),
                Is.True,
                "ClientCertificateThumbprint");

            List<AuditEventRecord> closed = await recorder.WaitForAsync(
                e => e.SessionId == sessionId && e.EventType == ObjectTypeIds.AuditSessionEventType)
                .ConfigureAwait(false);
            Assert.That(closed, Has.Count.EqualTo(1));
            Assert.That(closed[0].Status, Is.True);
            Assert.That(closed[0].SourceName, Is.EqualTo("Session/CloseSession"));
        }

        /// <summary>
        /// CreateSession over a secure channel without a client certificate:
        /// Bad_CertificateInvalid (Part 4 §5.7.2) and a failure audit.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACSET-002")]
        public async Task CreateSessionWithoutClientCertificateRaisesFailureAuditAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(CertificateFields).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false);
            RequestHeader header = NewHeader(out string entryId);
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(
                    header, ByteString.Empty, raw.ApplicationUri, nonceLength: 32).ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(
                error.StatusCode,
                Is.AnyOf((StatusCode)StatusCodes.BadCertificateInvalid, (StatusCode)StatusCodes.BadSecurityChecksFailed));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.Status == false && e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(1), "The rejected CreateSession is audited.");
        }

        /// <summary>
        /// CreateSession with a valid certificate that is not the SecureChannel
        /// certificate: Bad_SecurityChecksFailed (Part 4 §5.7.2), audited.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACSET-003")]
        public async Task CreateSessionWithCertificateOtherThanTheChannelsRaisesFailedAuditAsync()
        {
            string otherUri = NewApplicationUri("other");
            using Certificate other = TestCertificateFactory.CreateValidAppInstanceCert(
                "CN=AuditBaseOther, O=OPC Foundation", otherUri);
            await using AuditEventRecorder recorder = await StartRecorderAsync(CertificateFields).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(
                    header, ByteString.From(other.RawData), otherUri, 32).ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(error.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadSecurityChecksFailed));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.Status == false &&
                    (e.ClientAuditEntryId == entryId ||
                        Thumbprint(e) == other.Thumbprint)).ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(1), "The rejected CreateSession is audited.");
        }

        [Test]
        [Property("Compliance", Cu + "ACSET-004")]
        public async Task CreateSessionWithInvalidArgumentsRaisesFailedAuditCreateSessionEventAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(SessionFields).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(
                    header, ByteString.From(raw.Certificate.RawData), raw.ApplicationUri, nonceLength: 8)
                    .ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(error.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNonceInvalid));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].EventType, Is.EqualTo(ObjectTypeIds.AuditCreateSessionEventType));
            Assert.That(events[0].Status, Is.False);
        }

        private static readonly (NodeId Type, string Name)[] ChannelFields =
        [
            (ObjectTypeIds.AuditOpenSecureChannelEventType, BrowseNames.ClientCertificateThumbprint),
            (ObjectTypeIds.AuditOpenSecureChannelEventType, BrowseNames.SecurityPolicyUri),
            (ObjectTypeIds.AuditOpenSecureChannelEventType, BrowseNames.SecurityMode),
            (ObjectTypeIds.AuditOpenSecureChannelEventType, BrowseNames.RequestType)
        ];

        [Test]
        [Property("Compliance", Cu + "AOSCET-001")]
        [Property("Compliance", Cu + "ASET-004")]
        public async Task OpenSecureChannelWithoutSessionRaisesAuditOpenSecureChannelEventAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(ChannelFields).ConfigureAwait(false);
            string thumbprint;
            await using (RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false))
            {
                thumbprint = raw.Certificate.Thumbprint;
            }

            List<AuditEventRecord> opened = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditOpenSecureChannelEventType &&
                    Thumbprint(e) == thumbprint).ConfigureAwait(false);
            Assert.That(opened, Has.Count.GreaterThanOrEqualTo(1));
            AuditEventRecord ev = opened[0];
            Assert.That(ev.Status, Is.True);
            Assert.That(ev.SourceName, Is.EqualTo("SecureChannel/OpenSecureChannel"));
            Assert.That(ev.SecureChannelId, Is.Not.Null.And.Not.Empty);
            Assert.That(ev.Field(BrowseNames.SecurityPolicyUri).TryGetValue(out string? policy), Is.True);
            Assert.That(policy, Is.EqualTo(SecurityPolicies.Basic256Sha256));
            AssertStatusCodeIdGoodIfPresent(ev);

            List<AuditEventRecord> closed = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditChannelEventType &&
                    e.SecureChannelId == ev.SecureChannelId).ConfigureAwait(false);
            Assert.That(closed, Has.Count.EqualTo(1), "CloseSecureChannel is audited.");
            Assert.That(closed[0].SourceName, Is.EqualTo("SecureChannel/CloseSecureChannel"));
        }

        [Test]
        [Property("Compliance", Cu + "ASET-005")]
        public async Task NewSessionAuditEventsHaveValidStatusCodeIdAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(SessionFields).ConfigureAwait(false);
            ISession s = await OpenAuxSessionAsync(SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
            NodeId sessionId = s.SessionId;
            await CloseAsync(s).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.SessionId == sessionId, 3).ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(3), string.Join("\n", events));
            foreach (AuditEventRecord ev in events)
            {
                AssertStatusCodeIdGoodIfPresent(ev);
            }
        }

        private static readonly (NodeId Type, string Name)[] CertificateFields =
        [
            (ObjectTypeIds.AuditCertificateEventType, BrowseNames.Certificate),
            (ObjectTypeIds.AuditCertificateDataMismatchEventType, BrowseNames.InvalidUri),
            (ObjectTypeIds.AuditCertificateDataMismatchEventType, BrowseNames.InvalidHostname),
            (ObjectTypeIds.AuditCreateSessionEventType, BrowseNames.ClientCertificateThumbprint)
        ];

        [Test]
        [Property("Compliance", Cu + "ACExp-001")]
        [Property("Compliance", Cu + "ASET-006")]
        [Property("Compliance", Cu + "AOSCET-005")]
        public async Task OpenSecureChannelWithExpiredCertificateRaisesAuditCertificateExpiredEventAsync()
        {
            string uri = NewApplicationUri("expired");
#pragma warning disable CA2000 // ownership moves to the RawClient
            Certificate expired = TestCertificateFactory.CreateExpiredAppInstanceCert(
                "CN=AuditBaseExpired, O=OPC Foundation", uri);
#pragma warning restore CA2000
            string thumbprint = expired.Thumbprint;
            await using AuditEventRecorder recorder = await StartRecorderAsync(CertificateFields).ConfigureAwait(false);

            Exception? error = null;
            try
            {
                await using RawClient raw = await RawClient.OpenAsync(
                    this, MessageSecurityMode.SignAndEncrypt, (expired, uri)).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                error = e;
            }
            Assert.That(error, Is.Not.Null, "An expired certificate must be rejected.");

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditCertificateExpiredEventType).ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(events[0].Status, Is.False);
            Assert.That(CertificateThumbprint(events[0]), Is.EqualTo(thumbprint).IgnoreCase);
            if (!events[0].StatusCodeId.IsNull)
            {
                Assert.That(events[0].StatusCodeId.TryGetValue(out StatusCode code), Is.True);
                Assert.That(code.Code, Is.EqualTo(StatusCodes.BadCertificateTimeInvalid));
            }
        }

        /// <summary>
        /// CreateSession validates the certificate in the request (Part 4
        /// §5.7.2) even if it is not the channel certificate; the expiry is
        /// audited before the channel mismatch is detected.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACExp-002")]
        public async Task CreateSessionWithExpiredCertificateRaisesAuditCertificateExpiredEventAsync()
        {
            string uri = NewApplicationUri("expired-cs");
            using Certificate expired = TestCertificateFactory.CreateExpiredAppInstanceCert(
                "CN=AuditBaseExpiredCs, O=OPC Foundation", uri);
            await using AuditEventRecorder recorder = await StartRecorderAsync(CertificateFields).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false);

            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(
                    NewHeader(out _), ByteString.From(expired.RawData), uri, 32).ConfigureAwait(false)).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditCertificateExpiredEventType &&
                    string.Equals(CertificateThumbprint(e), expired.Thumbprint, StringComparison.OrdinalIgnoreCase))
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Status, Is.False);
        }

        /// <summary>
        /// The ClientCertificate of CreateSession holds bytes that are no
        /// certificate: Bad_CertificateInvalid, audited as a failed
        /// CreateSession / AuditCertificateInvalidEvent.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACI-001")]
        public async Task CreateSessionWithEmptyCertificateContentIsAuditedAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(CertificateFields).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false);

            RequestHeader header = NewHeader(out string entryId);
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(
                    header, ByteString.From(new byte[64]), raw.ApplicationUri, 32).ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(
                error.StatusCode,
                Is.AnyOf((StatusCode)StatusCodes.BadCertificateInvalid, (StatusCode)StatusCodes.BadSecurityChecksFailed));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.Status == false &&
                    (e.ClientAuditEntryId == entryId || e.EventType == ObjectTypeIds.AuditCertificateInvalidEventType))
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.GreaterThanOrEqualTo(1), "The rejected CreateSession is audited.");
        }

        /// <summary>
        /// The certificate belongs to another application: the ApplicationUri
        /// of the request is not in the certificate, Bad_CertificateUriInvalid
        /// and AuditCertificateDataMismatchEventType with InvalidUri (Part 4
        /// §5.7.2, Part 5 §6.4.13).
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACI-003")]
        public async Task CreateSessionWithCertificateOfAnotherApplicationRaisesDataMismatchAuditAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(CertificateFields).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.SignAndEncrypt, null)
                .ConfigureAwait(false);

            string wrongUri = "urn:audit:another-application:" + Guid.NewGuid().ToString("N");
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await raw.CreateSessionAsync(
                    NewHeader(out _), ByteString.From(raw.Certificate.RawData), wrongUri, 32).ConfigureAwait(false)).ConfigureAwait(false))!;
            Assert.That(error.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadCertificateUriInvalid));

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditCertificateDataMismatchEventType &&
                    e.Field(BrowseNames.InvalidUri).TryGetValue(out string? u) &&
                    u == wrongUri)
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Status, Is.False);
        }

        /// <summary>
        /// CreateSession whose endpointUrl host is not in the Server certificate:
        /// the Session is created and AuditUrlMismatchEventType is raised
        /// (Part 4 §5.7.2).
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACDM-004")]
        [Property("Compliance", Cu + "AUMET-001")]
        public async Task CreateSessionWithUnknownEndpointHostRaisesAuditUrlMismatchEventAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(
                (ObjectTypeIds.AuditUrlMismatchEventType, BrowseNames.EndpointUrl)).ConfigureAwait(false);
            await using RawClient raw = await RawClient.OpenAsync(this, MessageSecurityMode.None, null)
                .ConfigureAwait(false);

            string url = $"opc.tcp://audit-host-{Guid.NewGuid():N}.invalid:{ServerUrl.Port}";
            CreateSessionResponse response = await raw.CreateSessionAsync(
                NewHeader(out _), ByteString.Empty, raw.ApplicationUri, 32, url).ConfigureAwait(false);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditUrlMismatchEventType &&
                    e.SessionId == response.SessionId).ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Field(BrowseNames.EndpointUrl).TryGetValue(out string? audited), Is.True);
            Assert.That(audited, Is.EqualTo(url));
        }

        private static string? Thumbprint(AuditEventRecord e)
        {
            return e.Field(BrowseNames.ClientCertificateThumbprint).TryGetValue(out string? t) ? t : null;
        }

        private static string? CertificateThumbprint(AuditEventRecord e)
        {
            if (!e.Field(BrowseNames.Certificate).TryGetValue(out ByteString der) || der.IsEmpty)
            {
                return null;
            }
            using var cert = Certificate.FromRawData(der.ToArray());
            return cert.Thumbprint;
        }

        private static void AssertStatusCodeIdGoodIfPresent(AuditEventRecord ev)
        {
            if (ev.StatusCodeId.IsNull)
            {
                return;
            }
            Assert.That(ev.StatusCodeId.TryGetValue(out StatusCode code), Is.True, $"StatusCodeId of {ev}");
            if (ev.Status == true)
            {
                Assert.That(StatusCode.IsGood(code), Is.True, $"StatusCodeId of {ev}: {code}");
            }
        }

        /// <summary>
        /// Cancel raises AuditCancelEventType with the RequestHandle of the
        /// request to cancel (Part 4 §5.6.5, Part 5 §6.4.10).
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACE-001")]
        public async Task CancelRaisesAuditCancelEventAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(
                (ObjectTypeIds.AuditCancelEventType, BrowseNames.RequestHandle)).ConfigureAwait(false);
            const uint requestHandle = 0x0AC0_0001;
            RequestHeader header = NewHeader(out string entryId);
            CancelResponse response = await Session.CancelAsync(header, requestHandle, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);

            List<AuditEventRecord> events = await recorder.WaitForAsync(
                e => e.EventType == ObjectTypeIds.AuditCancelEventType &&
                    e.Field(BrowseNames.RequestHandle).TryGetValue(out uint h) &&
                    h == requestHandle)
                .ConfigureAwait(false);
            Assert.That(events, Has.Count.EqualTo(1), "Received: " + string.Join("\n", recorder.Received));
            Assert.That(events[0].Status, Is.True);
            Assert.That(events[0].ClientAuditEntryId, Is.EqualTo(entryId));
        }

        /// <summary>
        /// A Cancel for two pending requests with the same RequestHandle cancels both and raises
        /// one AuditCancelEventType: the event reports the Cancel call, not each request.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "ACE-002")]
        public async Task CancelOfRequestsWithTheSameHandleRaisesOneAuditCancelEventAsync()
        {
            const uint sharedHandle = 0x0AC0_0002;
            const uint otherHandle = 0x0AC0_0003;
            await using AuditEventRecorder recorder = await StartRecorderAsync(
                (ObjectTypeIds.AuditCancelEventType, BrowseNames.RequestHandle)).ConfigureAwait(false);
            ISession session = await OpenAuxSessionAsync().ConfigureAwait(false);
            try
            {
                await session.CreateSubscriptionAsync(
                    null, 1000, 6000, 1000, 0, true, 0, CancellationToken.None).ConfigureAwait(false);

                // takes the first keep-alive, the next one is far away.
                await session.PublishAsync(null, [], CancellationToken.None).ConfigureAwait(false);

                Task<PublishResponse>[] batch =
                    [HoldPublishAsync(session, sharedHandle), HoldPublishAsync(session, sharedHandle)];
                Task<PublishResponse> other = HoldPublishAsync(session, otherHandle);
                await WaitForHeldPublishRequestsAsync(session, 3).ConfigureAwait(false);

                await CancelAsync(sharedHandle, 2, batch).ConfigureAwait(false);
                Assert.That(other.IsCompleted, Is.False, "A request with another handle is not cancelled.");

                // Events arrive in order: with the event of the second Cancel, all of the first are here.
                await CancelAsync(otherHandle, 1, other).ConfigureAwait(false);
                Assert.That(recorder.Received.Count(e => HandleOf(e) == sharedHandle), Is.EqualTo(1),
                    "One event per Cancel. Received: " + string.Join("\n", recorder.Received));
            }
            finally
            {
                await CloseAsync(session).ConfigureAwait(false);
            }

            async Task CancelAsync(uint requestHandle, uint count, params Task<PublishResponse>[] requests)
            {
                RequestHeader header = NewHeader(out string entryId);
                CancelResponse response = await session.CancelAsync(header, requestHandle, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(response.CancelCount, Is.EqualTo(count));
                foreach (Task<PublishResponse> request in requests)
                {
                    ServiceResultException cancelled = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await request.ConfigureAwait(false));
                    Assert.That(cancelled.StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
                }

                List<AuditEventRecord> events = await recorder.WaitForAsync(e => HandleOf(e) == requestHandle)
                    .ConfigureAwait(false);
                Assert.That(events, Has.Count.EqualTo(1), "Received: " + string.Join("\n", recorder.Received));
                Assert.That(events[0].EventType, Is.EqualTo(ObjectTypeIds.AuditCancelEventType));
                Assert.That(events[0].SourceName, Is.EqualTo("Session/Cancel"));
                Assert.That(events[0].Status, Is.True);
                Assert.That(events[0].ClientAuditEntryId, Is.EqualTo(entryId));
                Assert.That(events[0].SessionId, Is.EqualTo(session.SessionId));
            }

            static uint? HandleOf(AuditEventRecord e)
            {
                return e.EventType == ObjectTypeIds.AuditCancelEventType &&
                    e.Field(BrowseNames.RequestHandle).TryGetValue(out uint handle)
                    ? handle
                    : null;
            }
        }

        private static Task<PublishResponse> HoldPublishAsync(ISession session, uint requestHandle)
        {
            return session.PublishAsync(
                new RequestHeader { RequestHandle = requestHandle, TimeoutHint = 60000 },
                [],
                CancellationToken.None).AsTask();
        }

        /// <summary>
        /// Waits until the server holds the Publish requests of the session.
        /// </summary>
        private async Task WaitForHeldPublishRequestsAsync(ISession session, uint count)
        {
            Server.ISession serverSession = ReferenceServer.CurrentInstance.SessionManager.GetSessions()
                .Single(s => s.Id == session.SessionId);
            var watch = Stopwatch.StartNew();
            while (serverSession.ReadDiagnostics(d => d.CurrentPublishRequestsInQueue) < count)
            {
                Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "Publish requests not held.");
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", Cu + "ASET-001")]
        public async Task TransferSubscriptionIsAuditedAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync().ConfigureAwait(false);
            // Part 4 §5.13.7: the Subscription moves between Sessions of the same
            // user; Anonymous Sessions cannot prove that, so use a named user.
            ISession source = await OpenAuxSessionAsync(
                SecurityPolicies.Basic256Sha256, new UserIdentity("user1", "password"u8)).ConfigureAwait(false);
            ISession target = await OpenAuxSessionAsync(
                SecurityPolicies.Basic256Sha256, new UserIdentity("user1", "password"u8)).ConfigureAwait(false);
            try
            {
                CreateSubscriptionResponse sub = await source.CreateSubscriptionAsync(
                    null, 1000, 60, 10, 0, true, 0, CancellationToken.None).ConfigureAwait(false);

                RequestHeader header = NewHeader(out string entryId);
                TransferSubscriptionsResponse response = await target.TransferSubscriptionsAsync(
                    header, new[] { sub.SubscriptionId }.ToArrayOf(), false, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                    $"Transfer: {response.Results[0].StatusCode}");

                List<AuditEventRecord> events = await recorder.WaitForAsync(
                    e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
                Assert.That(events, Has.Count.EqualTo(1));
                Assert.That(events[0].EventType, Is.EqualTo(ObjectTypeIds.AuditSessionEventType));
                Assert.That(events[0].SourceName, Is.EqualTo("Session/TransferSubscriptions"));
                Assert.That(events[0].Status, Is.True);
                Assert.That(events[0].SessionId, Is.EqualTo(target.SessionId));
            }
            finally
            {
                await CloseAsync(source).ConfigureAwait(false);
                await CloseAsync(target).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", Cu + "ASET-002")]
        public async Task FailedTransferSubscriptionIsAuditedWithStatusFalseAsync()
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync().ConfigureAwait(false);
            ISession target = await OpenAuxSessionAsync().ConfigureAwait(false);
            try
            {
                RequestHeader header = NewHeader(out string entryId);
                TransferSubscriptionsResponse response = await target.TransferSubscriptionsAsync(
                    header, s_unknownSubscription.ToArrayOf(), false, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(
                    response.Results[0].StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadSubscriptionIdInvalid));

                List<AuditEventRecord> events = await recorder.WaitForAsync(
                    e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
                Assert.That(events, Has.Count.EqualTo(1), "Received: " + string.Join("\n", recorder.Received));
                Assert.That(events[0].SourceName, Is.EqualTo("Session/TransferSubscriptions"));
                Assert.That(events[0].Status, Is.False);
            }
            finally
            {
                await CloseAsync(target).ConfigureAwait(false);
            }
        }

        private static readonly (NodeId Type, string Name)[] RoleFields =
        [
            (ObjectTypeIds.AuditUpdateMethodEventType, BrowseNames.MethodId),
            (ObjectTypeIds.AuditUpdateMethodEventType, BrowseNames.InputArguments)
        ];

        [Test]
        [Property("Compliance", Cu + "RMRC-001")]
        [Property("Compliance", Cu + "RMRC-002")]
        public async Task AddAndRemoveIdentityRaiseAuditRoleMappingRuleChangedEventsAsync()
        {
            var rule = new IdentityMappingRuleType
            {
                CriteriaType = IdentityCriteriaType.UserName,
                Criteria = $"audit-rmrc-{Guid.NewGuid():N}"
            };
            await AssertRoleMethodsAuditedAsync(
                MethodIds.WellKnownRole_Observer_AddIdentity,
                MethodIds.WellKnownRole_Observer_RemoveIdentity,
                new Variant(new ExtensionObject(rule))).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "RMRC-003")]
        [Property("Compliance", Cu + "RMRC-004")]
        public async Task AddAndRemoveApplicationRaiseAuditRoleMappingRuleChangedEventsAsync()
        {
            await AssertRoleMethodsAuditedAsync(
                MethodIds.WellKnownRole_Observer_AddApplication,
                MethodIds.WellKnownRole_Observer_RemoveApplication,
                new Variant("urn:audit:rmrc:" + Guid.NewGuid().ToString("N"))).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Cu + "RMRC-005")]
        [Property("Compliance", Cu + "RMRC-006")]
        public async Task AddAndRemoveEndpointRaiseAuditRoleMappingRuleChangedEventsAsync()
        {
            var endpoint = new EndpointType
            {
                EndpointUrl = $"opc.tcp://audit-rmrc-{Guid.NewGuid():N}:4840",
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = SecurityPolicies.Basic256Sha256,
                TransportProfileUri = Profiles.UaTcpTransport
            };
            await AssertRoleMethodsAuditedAsync(
                MethodIds.WellKnownRole_Observer_AddEndpoint,
                MethodIds.WellKnownRole_Observer_RemoveEndpoint,
                new Variant(new ExtensionObject(endpoint))).ConfigureAwait(false);
        }

        private async Task AssertRoleMethodsAuditedAsync(NodeId add, NodeId remove, Variant argument)
        {
            await using AuditEventRecorder recorder = await StartRecorderAsync(RoleFields).ConfigureAwait(false);
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            try
            {
                var entryIds = new List<string>();
                foreach (NodeId method in new[] { add, remove })
                {
                    RequestHeader header = NewHeader(out string entryId);
                    entryIds.Add(entryId);
                    CallResponse response = await admin.CallAsync(
                        header,
                        new[]
                        {
                            new CallMethodRequest
                            {
                                ObjectId = ObjectIds.WellKnownRole_Observer,
                                MethodId = method,
                                InputArguments = new[] { argument }.ToArrayOf()
                            }
                        }.ToArrayOf(),
                        CancellationToken.None).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True,
                        $"{method}: {response.Results[0].StatusCode}");
                }

                foreach ((string entryId, NodeId method) in entryIds.Zip(new[] { add, remove }, (e, m) => (e, m)))
                {
                    List<AuditEventRecord> events = await recorder.WaitForAsync(
                        e => e.ClientAuditEntryId == entryId).ConfigureAwait(false);
                    Assert.That(events, Has.Count.EqualTo(1), $"Audit event of {method}");
                    AuditEventRecord ev = events[0];
                    Assert.That(ev.EventType, Is.EqualTo(ObjectTypeIds.RoleMappingRuleChangedAuditEventType));
                    Assert.That(ev.Status, Is.True);
                    Assert.That(ev.Field(BrowseNames.MethodId).TryGetValue(out NodeId methodId), Is.True);
                    Assert.That(methodId, Is.EqualTo(method));
                }
            }
            finally
            {
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        private async Task<AuditEventRecorder> StartRecorderAsync(params (NodeId Type, string Name)[] fields)
        {
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            return await AuditEventRecorder.StartAsync(admin, true, fields).ConfigureAwait(false);
        }

        private static RequestHeader NewHeader(out string entryId)
        {
            entryId = "audit-base-" + Guid.NewGuid().ToString("N");
            return new RequestHeader { AuditEntryId = entryId };
        }

        private static string NewApplicationUri(string slug)
        {
            return $"urn:localhost:opcfoundation.org:AuditBase:{slug}:{Guid.NewGuid():N}";
        }

        private static async Task CloseAsync(ISession session)
        {
            try
            {
                await session.CloseAsync(2000, true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best effort
            }
            session.Dispose();
        }

        /// <summary>
        /// A SecureChannel without a Session, for the CreateSession and
        /// OpenSecureChannel cases the Session class does not let a client
        /// send. The channel uses either the fixture's client certificate or a
        /// certificate of the test (kept in a <see cref="CertSessionContext"/>).
        /// </summary>
        private sealed class RawClient : IAsyncDisposable
        {
            private readonly CertSessionContext m_context;
            private readonly SessionClient m_client;
            private readonly EndpointDescription m_endpoint;

            private RawClient(CertSessionContext context, SessionClient client, EndpointDescription endpoint, string uri)
            {
                m_context = context;
                m_client = client;
                m_endpoint = endpoint;
                ApplicationUri = uri;
            }

            public Certificate Certificate => m_context.ClientCertificate;

            public string ApplicationUri { get; }

            public static async Task<RawClient> OpenAsync(
                AuditingBaseComplianceTests fixture,
                MessageSecurityMode mode,
                (Certificate Certificate, string Uri)? certificate)
            {
                string uri;
                Certificate cert;
                if (certificate is { } c)
                {
                    (cert, uri) = c;
                }
                else
                {
                    uri = NewApplicationUri("raw");
                    cert = TestCertificateFactory.CreateValidAppInstanceCert(
                        "CN=AuditBaseRaw, O=OPC Foundation", uri);
                }

                CertSessionContext context = await CertSessionContext.CreateAsync(cert, uri, fixture.Telemetry)
                    .ConfigureAwait(false);
                try
                {
                    ArrayOf<EndpointDescription> endpoints = await fixture.ClientFixture
                        .GetEndpointsAsync(fixture.ServerUrl).ConfigureAwait(false);
                    EndpointDescription endpoint = endpoints.ToArray()!.First(e =>
                        e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal) &&
                        e.SecurityMode == mode &&
                        (mode == MessageSecurityMode.None ||
                            e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
                    var configuration = EndpointConfiguration.Create(context.ClientConfig);
                    configuration.OperationTimeout = 10000;
                    var factory = new DefaultSessionFactory(fixture.Telemetry);
                    ITransportChannel channel = await factory.CreateChannelAsync(
                        context.ClientConfig,
                        null,
                        new ConfiguredEndpoint(null, endpoint, configuration),
                        false,
                        false,
                        CancellationToken.None).ConfigureAwait(false);
                    return new RawClient(context, new SessionClient(channel, fixture.Telemetry), endpoint, uri);
                }
                catch
                {
                    await context.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            public async Task<CreateSessionResponse> CreateSessionAsync(
                RequestHeader header,
                ByteString clientCertificate,
                string applicationUri,
                int nonceLength,
                string? endpointUrl = null)
            {
                byte[] nonce = new byte[nonceLength];
                using (var random = RandomNumberGenerator.Create())
                {
                    random.GetBytes(nonce);
                }
                return await m_client.CreateSessionAsync(
                    header,
                    new ApplicationDescription
                    {
                        ApplicationUri = applicationUri,
                        ApplicationName = new LocalizedText("AuditBaseRaw"),
                        ApplicationType = ApplicationType.Client
                    },
                    null,
                    endpointUrl ?? m_endpoint.EndpointUrl,
                    "AuditBaseRaw",
                    ByteString.From(nonce),
                    clientCertificate,
                    10000,
                    0,
                    CancellationToken.None).ConfigureAwait(false);
            }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await m_client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // best effort
                }
                m_client.Dispose();
                await m_context.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
