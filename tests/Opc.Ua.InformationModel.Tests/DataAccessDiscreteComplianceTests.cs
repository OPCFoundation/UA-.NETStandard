// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Data Access
    /// MultiStateValueDiscrete, DiscreteItemType and
    /// MultiStateDictionaryEntryDBT conformance units.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    [Category("Conformance")]
    [Category("DataAccessDiscreteCompliance")]
    public class DataAccessDiscreteComplianceTests : DataAccessComplianceTestBase
    {
        private const string MsvdPrefix =
            "DataAccess_MultiStateValueDiscreteType_DataAccess_MultiStateValueDiscreteType_";

        private static readonly (string Suffix, BuiltInType Type)[] MsvdNodes =
        [
            ("001", BuiltInType.UInt32),
            ("002", BuiltInType.UInt32),
            ("003", BuiltInType.UInt32),
            ("004", BuiltInType.UInt32),
            ("005", BuiltInType.UInt32),
            ("Byte", BuiltInType.Byte),
            ("Int16", BuiltInType.Int16),
            ("Int32", BuiltInType.Int32),
            ("Int64", BuiltInType.Int64),
            ("SByte", BuiltInType.SByte),
            ("UInt16", BuiltInType.UInt16),
            ("UInt32", BuiltInType.UInt32),
            ("UInt64", BuiltInType.UInt64)
        ];

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 001")]
        public async Task ReadMultiStateValueDiscreteNodesAsync()
        {
            IList<DataValue> values = await ReadManyAsync(
                [.. MsvdNodes.Select(n => (Msvd(n.Suffix), Attributes.Value))]).ConfigureAwait(false);
            for (int i = 0; i < MsvdNodes.Length; i++)
            {
                Assert.That(StatusCode.IsGood(values[i].StatusCode), Is.True, MsvdNodes[i].Suffix);
                Assert.That(values[i].WrappedValue.TypeInfo.BuiltInType,
                    Is.EqualTo(MsvdNodes[i].Type), MsvdNodes[i].Suffix);
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 002")]
        public async Task ReadValueWithEnumValuesAndValueAsTextAsync()
        {
            foreach ((string suffix, _) in MsvdNodes)
            {
                NodeId nodeId = Msvd(suffix);
                IList<NodeId> props = await TranslateChildrenAsync(
                    [(nodeId, BrowseNames.EnumValues), (nodeId, BrowseNames.ValueAsText)])
                    .ConfigureAwait(false);
                IList<DataValue> values = await ReadManyAsync(
                    [(nodeId, Attributes.Value), (props[0], Attributes.Value), (props[1], Attributes.Value)])
                    .ConfigureAwait(false);
                Assert.That(values.All(v => StatusCode.IsGood(v.StatusCode)), Is.True, suffix);
                ArrayOf<EnumValueType> enumValues = ToEnumValues(values[1].WrappedValue);
                Assert.That(enumValues.Count, Is.GreaterThan(0), suffix);
                EnumValueType? current = Find(enumValues, ToInt64(values[0].WrappedValue));
                Assert.That(current, Is.Not.Null,
                    $"Value of {suffix} must match an EnumValues entry.");
                Assert.That(values[2].WrappedValue.GetLocalizedText().Text,
                    Is.EqualTo(current!.DisplayName.Text),
                    $"ValueAsText of {suffix} must be the DisplayName of the current entry.");
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 003")]
        public async Task WriteNextEnumValueInLoopAsync()
        {
            foreach ((string suffix, BuiltInType type) in MsvdNodes)
            {
                NodeId nodeId = Msvd(suffix);
                (ArrayOf<EnumValueType> enumValues, NodeId valueAsTextId) =
                    await GetEnumInfoAsync(nodeId).ConfigureAwait(false);
                Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                try
                {
                    int start = IndexOf(enumValues, ToInt64(original));
                    for (int step = 1; step <= enumValues.Count; step++)
                    {
                        EnumValueType next = enumValues[(start + step) % enumValues.Count];
                        Variant value = MakeNumber(type, next.Value);
                        StatusCode sc = await WriteAsync(nodeId, value).ConfigureAwait(false);
                        Assert.That(StatusCode.IsGood(sc), Is.True, $"{suffix} write {next.Value}: {sc}");
                        Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false), Is.EqualTo(value));
                        Variant text = await ReadGoodValueAsync(valueAsTextId).ConfigureAwait(false);
                        Assert.That(text.GetLocalizedText().Text, Is.EqualTo(next.DisplayName.Text),
                            $"ValueAsText of {suffix} must follow the value.");
                    }
                }
                finally
                {
                    await WriteAsync(nodeId, original).ConfigureAwait(false);
                }
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 004")]
        public async Task WriteEnumValuesAndValueAsTextPropertiesAsync()
        {
            NodeId nodeId = Msvd("002");
            IList<NodeId> props = await TranslateChildrenAsync(
                [(nodeId, BrowseNames.EnumValues), (nodeId, BrowseNames.ValueAsText)])
                .ConfigureAwait(false);
            Variant originalEnumValues = await ReadGoodValueAsync(props[0]).ConfigureAwait(false);
            Variant originalText = await ReadGoodValueAsync(props[1]).ConfigureAwait(false);
            try
            {
                ArrayOf<EnumValueType> enumValues = ToEnumValues(originalEnumValues);
                EnumValueType[] changed = enumValues.ToArray()!
                    .Select(e => new EnumValueType
                    {
                        Value = e.Value,
                        DisplayName = LocalizedText.From(e.DisplayName.Text + "_changed"),
                        Description = e.Description
                    })
                    .ToArray();
                StatusCode enumResult = await WriteAsync(
                    props[0], Variant.FromStructure(changed.ToArrayOf())).ConfigureAwait(false);
                AssertPropertyWriteResult(enumResult);
                ArrayOf<EnumValueType> readBack = ToEnumValues(
                    await ReadGoodValueAsync(props[0]).ConfigureAwait(false));
                string? expectedFirst = StatusCode.IsGood(enumResult)
                    ? changed[0].DisplayName.Text
                    : enumValues[0].DisplayName.Text;
                Assert.That(readBack[0].DisplayName.Text, Is.EqualTo(expectedFirst));

                StatusCode textResult = await WriteAsync(
                    props[1], new Variant(LocalizedText.From("changed"))).ConfigureAwait(false);
                AssertPropertyWriteResult(textResult);
                Variant text = await ReadGoodValueAsync(props[1]).ConfigureAwait(false);
                if (StatusCode.IsGood(textResult))
                {
                    Assert.That(text.GetLocalizedText().Text, Is.EqualTo("changed"));
                }
                else
                {
                    Assert.That(text.GetLocalizedText().Text,
                        Is.Not.EqualTo("changed"), "A rejected write must not change ValueAsText.");
                }
            }
            finally
            {
                await WriteAsync(props[0], originalEnumValues).ConfigureAwait(false);
                await WriteAsync(props[1], originalText).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 005")]
        public async Task SubscribeAndWriteNextEnumValueAsync()
        {
            var nodeIds = MsvdNodes.Select(n => Msvd(n.Suffix)).ToList();
            var originals = new List<Variant>();
            foreach (NodeId nodeId in nodeIds)
            {
                originals.Add(await ReadGoodValueAsync(nodeId).ConfigureAwait(false));
            }
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            try
            {
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, nodeIds).ConfigureAwait(false);
                Assert.That(created.All(c => StatusCode.IsGood(c.StatusCode)), Is.True);
                List<MonitoredItemNotification> initial = await PublishUntilAsync(
                    subscriptionId,
                    c => c.Select(n => n.ClientHandle).Distinct().Count() >= nodeIds.Count)
                    .ConfigureAwait(false);
                Assert.That(initial.Select(n => n.ClientHandle).Distinct().Count(),
                    Is.EqualTo(nodeIds.Count), "Publish #1 must return all initial values.");

                for (int i = 0; i < nodeIds.Count; i++)
                {
                    (ArrayOf<EnumValueType> enumValues, _) = await GetEnumInfoAsync(nodeIds[i])
                        .ConfigureAwait(false);
                    int index = IndexOf(enumValues, ToInt64(originals[i]));
                    Variant next = MakeNumber(MsvdNodes[i].Type,
                        enumValues[(index + 1) % enumValues.Count].Value);
                    Assert.That(StatusCode.IsGood(await WriteAsync(nodeIds[i], next).ConfigureAwait(false)),
                        Is.True, MsvdNodes[i].Suffix);
                    uint handle = (uint)(i + 1);
                    List<MonitoredItemNotification> changes = await PublishUntilAsync(
                        subscriptionId,
                        c => c.Any(n => n.ClientHandle == handle && n.Value.WrappedValue == next))
                        .ConfigureAwait(false);
                    Assert.That(changes.Any(n => n.ClientHandle == handle && n.Value.WrappedValue == next),
                        Is.True, $"Publish #2 must report the new value of {MsvdNodes[i].Suffix}.");
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    await WriteAsync(nodeIds[i], originals[i]).ConfigureAwait(false);
                }
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 006")]
        public async Task TranslateRequiredPropertiesAsync()
        {
            var paths = new List<(NodeId, string)>();
            foreach ((string suffix, _) in MsvdNodes)
            {
                paths.Add((Msvd(suffix), BrowseNames.EnumValues));
                paths.Add((Msvd(suffix), BrowseNames.ValueAsText));
            }
            IList<NodeId> targets = await TranslateChildrenAsync(paths).ConfigureAwait(false);
            Assert.That(targets.All(t => !t.IsNull), Is.True,
                "EnumValues and ValueAsText are mandatory.");
            IList<DataValue> values = await ReadManyAsync(
                [.. targets.Select(t => (t, Attributes.Value))]).ConfigureAwait(false);
            Assert.That(values.All(v => StatusCode.IsGood(v.StatusCode)), Is.True);
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | 007")]
        public async Task BrowseForwardReferencesAsync()
        {
            foreach ((string suffix, _) in MsvdNodes)
            {
                List<ReferenceDescription> refs = await BrowseAllAsync(
                    Msvd(suffix), BrowseDirection.Forward).ConfigureAwait(false);
                Assert.That(refs.All(r => r.IsForward), Is.True);
                ReferenceDescription? typeDefinition = refs.Find(
                    r => r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition);
                Assert.That(typeDefinition, Is.Not.Null, suffix);
                Assert.That(ExpandedNodeId.ToNodeId(typeDefinition!.NodeId, Session.NamespaceUris),
                    Is.EqualTo(VariableTypeIds.MultiStateValueDiscreteType), suffix);
                var properties = refs.Where(r => r.ReferenceTypeId == ReferenceTypeIds.HasProperty)
                    .Select(r => r.BrowseName.Name).ToList();
                Assert.That(properties, Does.Contain(BrowseNames.EnumValues), suffix);
                Assert.That(properties, Does.Contain(BrowseNames.ValueAsText), suffix);
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | Err-001")]
        public async Task WriteValueNotInEnumValuesFailsAsync()
        {
            foreach ((string suffix, BuiltInType type) in MsvdNodes)
            {
                NodeId nodeId = Msvd(suffix);
                (ArrayOf<EnumValueType> enumValues, _) = await GetEnumInfoAsync(nodeId).ConfigureAwait(false);
                long invalid = enumValues.ToArray()!.Max(e => e.Value) + 1;
                Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                StatusCode sc = await WriteAsync(nodeId, MakeNumber(type, invalid)).ConfigureAwait(false);
                if (StatusCode.IsGood(sc))
                {
                    await WriteAsync(nodeId, original).ConfigureAwait(false);
                }
                Assert.That(sc, Is.EqualTo(StatusCodes.BadOutOfRange),
                    $"Writing {invalid} (not in EnumValues) to {suffix}.");
                Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false), Is.EqualTo(original));
            }
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateValueDiscrete | Err-002")]
        public async Task WriteEnumStringInsteadOfNumberFailsAsync()
        {
            NodeId nodeId = Msvd("001");
            (ArrayOf<EnumValueType> enumValues, _) = await GetEnumInfoAsync(nodeId).ConfigureAwait(false);
            Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
            StatusCode sc = await WriteAsync(nodeId, new Variant(enumValues[0].DisplayName.Text ?? "open"))
                .ConfigureAwait(false);
            Assert.That(sc, Is.EqualTo(StatusCodes.BadTypeMismatch));
            Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false), Is.EqualTo(original));
        }

        [Test]
        [Property("Compliance", "Data Access DiscreteItemType | 001")]
        public async Task DiscreteItemTypeHierarchyAsync()
        {
            await AssertTypeHierarchyAsync(
                VariableTypeIds.DiscreteItemType,
                VariableTypeIds.DataItemType,
                VariableTypeIds.BaseDataVariableType).ConfigureAwait(false);
            DataValue isAbstract = await ReadAsync(VariableTypeIds.DiscreteItemType, Attributes.IsAbstract)
                .ConfigureAwait(false);
            Assert.That(isAbstract.WrappedValue.GetBoolean(), Is.True, "DiscreteItemType is abstract.");
            List<NodeId> subtypes = await GetSubtypesAsync(VariableTypeIds.DiscreteItemType).ConfigureAwait(false);
            Assert.That(subtypes, Does.Contain(VariableTypeIds.TwoStateDiscreteType));
            Assert.That(subtypes, Does.Contain(VariableTypeIds.MultiStateDiscreteType));
            Assert.That(subtypes, Does.Contain(VariableTypeIds.MultiStateValueDiscreteType));
        }

        [Test]
        [Property("Compliance", "Data Access DiscreteItemType | 002")]
        public async Task DiscreteItemTypeHasNoDirectInstancesAsync()
        {
            Dictionary<NodeId, NodeId> nodes = await ScanTypeDefinitionsAsync(Ref("DataAccess"))
                .ConfigureAwait(false);
            Assert.That(nodes.Values, Does.Contain(VariableTypeIds.TwoStateDiscreteType),
                "Instances of DiscreteItemType subtypes are expected.");
            var direct = nodes.Where(n => n.Value == VariableTypeIds.DiscreteItemType)
                .Select(n => n.Key).ToList();
            Assert.That(direct, Is.Empty, "The abstract DiscreteItemType must not be instantiated.");
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateDictionaryEntryDBT | 001")]
        public async Task MultiStateDictionaryEntryDiscreteBaseTypeHierarchyAsync()
        {
            await AssertTypeHierarchyAsync(
                VariableTypeIds.MultiStateDictionaryEntryDiscreteBaseType,
                VariableTypeIds.MultiStateValueDiscreteType,
                VariableTypeIds.DiscreteItemType,
                VariableTypeIds.DataItemType,
                VariableTypeIds.BaseDataVariableType).ConfigureAwait(false);
            List<NodeId> subtypes = await GetSubtypesAsync(
                VariableTypeIds.MultiStateDictionaryEntryDiscreteBaseType).ConfigureAwait(false);
            Assert.That(subtypes, Does.Contain(VariableTypeIds.MultiStateDictionaryEntryDiscreteType));
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateDictionaryEntryDBT | 002")]
        public async Task MultiStateDictionaryEntryDiscreteBaseTypeElementsAsync()
        {
            NodeId typeId = VariableTypeIds.MultiStateDictionaryEntryDiscreteBaseType;
            await AssertTypePropertyAsync(typeId, BrowseNames.EnumDictionaryEntries,
                ObjectIds.ModellingRule_Mandatory, DataTypeIds.NodeId, ValueRanks.TwoDimensions)
                .ConfigureAwait(false);
            await AssertTypePropertyAsync(typeId, BrowseNames.ValueAsDictionaryEntries,
                ObjectIds.ModellingRule_Optional, DataTypeIds.NodeId, ValueRanks.OneDimension)
                .ConfigureAwait(false);
            await AssertTypePropertyAsync(VariableTypeIds.MultiStateValueDiscreteType, BrowseNames.EnumValues,
                ObjectIds.ModellingRule_Mandatory, DataTypeIds.EnumValueType, ValueRanks.OneDimension)
                .ConfigureAwait(false);
            await AssertTypePropertyAsync(VariableTypeIds.MultiStateValueDiscreteType, BrowseNames.ValueAsText,
                ObjectIds.ModellingRule_Mandatory, DataTypeIds.LocalizedText).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access MultiStateDictionaryEntryDBT | 003")]
        public async Task MultiStateDictionaryEntryDiscreteBaseTypeHasNoInstancesAsync()
        {
            await AssertNoInstancesInDataAccessTreeAsync(
                VariableTypeIds.MultiStateDictionaryEntryDiscreteBaseType).ConfigureAwait(false);
        }

        private NodeId Msvd(string suffix)
        {
            return Ref(MsvdPrefix + suffix);
        }

        private async Task<(ArrayOf<EnumValueType> EnumValues, NodeId ValueAsText)> GetEnumInfoAsync(NodeId nodeId)
        {
            IList<NodeId> props = await TranslateChildrenAsync(
                [(nodeId, BrowseNames.EnumValues), (nodeId, BrowseNames.ValueAsText)])
                .ConfigureAwait(false);
            Assert.That(props.All(p => !p.IsNull), Is.True);
            ArrayOf<EnumValueType> enumValues = ToEnumValues(
                await ReadGoodValueAsync(props[0]).ConfigureAwait(false));
            Assert.That(enumValues.Count, Is.GreaterThan(1), $"{nodeId} needs at least two states.");
            return (enumValues, props[1]);
        }

        private static ArrayOf<EnumValueType> ToEnumValues(Variant value)
        {
            Assert.That(value.TryGetStructure(out ArrayOf<EnumValueType> enumValues), Is.True,
                "EnumValues must be an array of EnumValueType.");
            return enumValues;
        }

        private static EnumValueType? Find(ArrayOf<EnumValueType> enumValues, long value)
        {
            int index = IndexOf(enumValues, value);
            return index < 0 ? null : enumValues[index];
        }

        private static int IndexOf(ArrayOf<EnumValueType> enumValues, long value)
        {
            for (int i = 0; i < enumValues.Count; i++)
            {
                if (enumValues[i].Value == value)
                {
                    return i;
                }
            }
            return -1;
        }

        private static long ToInt64(Variant value)
        {
            return Convert.ToInt64(value.AsBoxedObject(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private static void AssertPropertyWriteResult(StatusCode sc)
        {
            Assert.That(
                StatusCode.IsGood(sc) ||
                sc == StatusCodes.BadNotWritable ||
                sc == StatusCodes.BadUserAccessDenied ||
                sc == StatusCodes.BadNotSupported,
                Is.True, $"Property write returned {sc}.");
        }
    }
}
