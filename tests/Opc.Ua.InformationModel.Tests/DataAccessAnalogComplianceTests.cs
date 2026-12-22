// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Data Access BaseAnalogType,
    /// AnalogUnitType, AnalogUnitRangeType, PercentDeadBand, Complex Number
    /// and DoubleComplex Number conformance units. The reference server has
    /// no instance of BaseAnalogType itself; the BaseAnalogType cases run
    /// against its subtype AnalogItemType (DataAccess_AnalogType_*).
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    [Category("Conformance")]
    [Category("DataAccessAnalogCompliance")]
    public class DataAccessAnalogComplianceTests : DataAccessComplianceTestBase
    {

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 000")]
        public async Task BaseAnalogTypeDefinitionAsync()
        {
            NodeId typeId = VariableTypeIds.BaseAnalogType;
            IList<DataValue> attrs = await ReadManyAsync(
            [
                (typeId, Attributes.NodeClass),
                (typeId, Attributes.BrowseName),
                (typeId, Attributes.IsAbstract),
                (typeId, Attributes.DataType)
            ]).ConfigureAwait(false);
            Assert.That(attrs.All(a => StatusCode.IsGood(a.StatusCode)), Is.True);
            Assert.That(attrs[0].WrappedValue.GetInt32(), Is.EqualTo((int)NodeClass.VariableType));
            Assert.That(attrs[1].WrappedValue.GetQualifiedName().Name, Is.EqualTo("BaseAnalogType"));
            Assert.That(attrs[2].WrappedValue.GetBoolean(), Is.False);
            Assert.That(attrs[3].WrappedValue.GetNodeId(), Is.EqualTo(DataTypeIds.Number));

            await AssertTypeHierarchyAsync(
                typeId, VariableTypeIds.DataItemType, VariableTypeIds.BaseDataVariableType)
                .ConfigureAwait(false);
            await AssertTypePropertyAsync(typeId, BrowseNames.InstrumentRange,
                ObjectIds.ModellingRule_Optional, DataTypeIds.Range).ConfigureAwait(false);
            await AssertTypePropertyAsync(typeId, BrowseNames.EURange,
                ObjectIds.ModellingRule_Optional, DataTypeIds.Range).ConfigureAwait(false);
            await AssertTypePropertyAsync(typeId, BrowseNames.EngineeringUnits,
                ObjectIds.ModellingRule_Optional, DataTypeIds.EUInformation).ConfigureAwait(false);

            List<NodeId> subtypes = await GetSubtypesAsync(typeId).ConfigureAwait(false);
            Assert.That(subtypes, Does.Contain(VariableTypeIds.AnalogItemType));
            Assert.That(subtypes, Does.Contain(VariableTypeIds.AnalogUnitType));
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 001")]
        public async Task ReadValueOfEachAnalogTypeAsync()
        {
            foreach ((string id, BuiltInType type) in AnalogScalarNodes)
            {
                Variant value = await ReadGoodValueAsync(Ref(id)).ConfigureAwait(false);
                Assert.That(value.TypeInfo.BuiltInType, Is.EqualTo(type), id);
                Assert.That(value.TypeInfo.IsScalar, Is.True, id);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 002")]
        public async Task ReadMultipleAnalogNodesInOneCallAsync()
        {
            IList<DataValue> results = await ReadManyAsync(
                [.. AnalogScalarNodes.Select(n => (Ref(n.Id), Attributes.Value))])
                .ConfigureAwait(false);
            for (int i = 0; i < AnalogScalarNodes.Length; i++)
            {
                Assert.That(StatusCode.IsGood(results[i].StatusCode), Is.True, AnalogScalarNodes[i].Id);
                Assert.That(results[i].WrappedValue.TypeInfo.BuiltInType,
                    Is.EqualTo(AnalogScalarNodes[i].Type), AnalogScalarNodes[i].Id);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 003")]
        public async Task ReadEURangeOfAnalogNodeAsync()
        {
            NodeId euRangeId = await RequireChildAsync(
                Ref("DataAccess_AnalogType_Double"), BrowseNames.EURange).ConfigureAwait(false);
            Range range = await ReadRangeAsync(euRangeId).ConfigureAwait(false);
            Assert.That(range.High, Is.GreaterThanOrEqualTo(range.Low));
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 004")]
        public async Task ReadEURangeOfMultipleAnalogNodesAsync()
        {
            var nodes = AnalogScalarNodes.Select(n => n.Id).Concat(AnalogArrayNodes).ToList();
            IList<NodeId> euRanges = await TranslateChildrenAsync(
                [.. nodes.Select(n => (Ref(n), BrowseNames.EURange))]).ConfigureAwait(false);
            Assert.That(euRanges.All(e => !e.IsNull), Is.True,
                "EURange is mandatory on AnalogItemType.");
            IList<DataValue> values = await ReadManyAsync(
                [.. euRanges.Select(e => (e, Attributes.Value))]).ConfigureAwait(false);
            for (int i = 0; i < nodes.Count; i++)
            {
                Assert.That(StatusCode.IsGood(values[i].StatusCode), Is.True, nodes[i]);
                Assert.That(values[i].WrappedValue.TryGetStructure<Range>(out Range? range), Is.True, nodes[i]);
                TestContext.Out.WriteLine($"{nodes[i]} EURange [{range!.Low}, {range.High}]");
                Assert.That(range.High, Is.GreaterThanOrEqualTo(range.Low), nodes[i]);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 005")]
        public async Task WriteTypeLimitsWithoutInstrumentRangeAsync()
        {
            int tested = await WriteTypeLimitsAsync(withInstrumentRange: false).ConfigureAwait(false);
            Assert.That(tested, Is.GreaterThan(0),
                "Int64 and UInt64 analog items have no InstrumentRange.");
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 006")]
        public async Task WriteEURangeLimitsAndMiddleAsync()
        {
            foreach ((string id, BuiltInType type) in AnalogScalarNodes)
            {
                NodeId nodeId = Ref(id);
                Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                Range range = await ReadRangeAsync(
                    await RequireChildAsync(nodeId, BrowseNames.EURange).ConfigureAwait(false))
                    .ConfigureAwait(false);
                try
                {
                    foreach (double v in new[] { range.Low, range.High, (range.Low + range.High) / 2 })
                    {
                        Variant value = MakeNumber(type, v);
                        StatusCode sc = await WriteAsync(nodeId, value).ConfigureAwait(false);
                        Assert.That(StatusCode.IsGood(sc), Is.True,
                            $"Writing {value} (within EURange) to {id} returned {sc}.");
                        Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false),
                            Is.EqualTo(value), id);
                    }
                }
                finally
                {
                    await WriteAsync(nodeId, original).ConfigureAwait(false);
                }
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 007")]
        public async Task WriteTypeLimitsWithInstrumentRangeAsync()
        {
            int tested = await WriteTypeLimitsAsync(withInstrumentRange: true).ConfigureAwait(false);
            Assert.That(tested, Is.GreaterThan(0));
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 008")]
        public async Task EURangeChangeSetsSemanticsChangedBitAsync()
        {
            NodeId nodeId = Ref("DataAccess_AnalogType_Double");
            NodeId euRangeId = await RequireChildAsync(nodeId, BrowseNames.EURange).ConfigureAwait(false);
            Range original = await ReadRangeAsync(euRangeId).ConfigureAwait(false);
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            try
            {
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, [nodeId], new DataChangeFilter
                    {
                        Trigger = DataChangeTrigger.StatusValue,
                        DeadbandType = (uint)DeadbandType.Absolute,
                        DeadbandValue = 10
                    }).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(created[0].StatusCode), Is.True,
                    created[0].StatusCode.ToString());

                List<MonitoredItemNotification> initial = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(initial, Is.Not.Empty, "Publish #1 must return the initial value.");

                var changed = new Range { Low = original.Low - 1, High = original.High + 1 };
                StatusCode sc = await WriteAsync(euRangeId, Variant.FromStructure(changed))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(sc), Is.True, $"EURange write returned {sc}.");

                List<MonitoredItemNotification> afterChange = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(afterChange, Is.Not.Empty,
                    "Publish #2 must return a data change after the EURange change.");
                Assert.That(afterChange[0].Value.StatusCode.SemanticsChanged, Is.True,
                    "The SemanticsChanged bit must be set after an EURange change.");
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
                await WriteAsync(euRangeId, Variant.FromStructure(original)).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 009")]
        public async Task WriteEURangeAsync()
        {
            NodeId euRangeId = await RequireChildAsync(
                Ref("DataAccess_AnalogType_Float"), BrowseNames.EURange).ConfigureAwait(false);
            await WriteAndVerifyRangeAsync(euRangeId, new Range { Low = -20, High = 80 }).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 010")]
        public async Task MonitorEachAnalogTypeAsync()
        {
            var nodeIds = AnalogScalarNodes.Select(n => Ref(n.Id)).ToList();
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            try
            {
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, nodeIds).ConfigureAwait(false);
                Assert.That(created.All(c => StatusCode.IsGood(c.StatusCode)), Is.True);

                List<MonitoredItemNotification> notifications = await PublishUntilAsync(
                    subscriptionId, c => DistinctHandles(c) >= nodeIds.Count).ConfigureAwait(false);
                Assert.That(DistinctHandles(notifications), Is.EqualTo(nodeIds.Count),
                    "Every analog item must report its initial value.");
                foreach (MonitoredItemNotification n in notifications)
                {
                    (string id, BuiltInType type) = AnalogScalarNodes[(int)n.ClientHandle - 1];
                    Assert.That(StatusCode.IsGood(n.Value.StatusCode), Is.True, id);
                    Assert.That(n.Value.WrappedValue.TypeInfo.BuiltInType, Is.EqualTo(type), id);
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 011")]
        public async Task MonitorAnalogTwoStateAndMultiStateItemsAsync()
        {
            var nodeIds = new List<NodeId>
            {
                Ref("DataAccess_AnalogType_Double"),
                Ref("DataAccess_AnalogType_Int32"),
                Ref("DataAccess_TwoStateDiscreteType_DataAccess_TwoStateDiscreteType_001"),
                Ref("DataAccess_TwoStateDiscreteType_DataAccess_TwoStateDiscreteType_002"),
                Ref("DataAccess_MultiStateDiscreteType_DataAccess_MultiStateDiscreteType_001"),
                Ref("DataAccess_MultiStateDiscreteType_DataAccess_MultiStateDiscreteType_002")
            };
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            try
            {
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, nodeIds).ConfigureAwait(false);
                for (int i = 0; i < created.Count; i++)
                {
                    Assert.That(StatusCode.IsGood(created[i].StatusCode), Is.True,
                        $"{nodeIds[i]}: {created[i].StatusCode}");
                }

                List<MonitoredItemNotification> notifications = await PublishUntilAsync(
                    subscriptionId, c => DistinctHandles(c) >= nodeIds.Count).ConfigureAwait(false);
                Assert.That(DistinctHandles(notifications), Is.EqualTo(nodeIds.Count),
                    "Every item must report its initial value.");
                Assert.That(notifications.All(n => StatusCode.IsGood(n.Value.StatusCode)), Is.True);
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 012")]
        public async Task WriteInstrumentRangeAsync()
        {
            NodeId instrumentRangeId = await RequireChildAsync(
                Ref("DataAccess_AnalogType_Int32"), BrowseNames.InstrumentRange).ConfigureAwait(false);
            await WriteAndVerifyRangeAsync(instrumentRangeId, new Range { Low = 10, High = 50 })
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 013")]
        public async Task TranslateInstrumentRangeAndEngineeringUnitsAsync()
        {
            NodeId nodeId = Ref("DataAccess_AnalogType_Double");
            await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
            await AssertInstrumentRangeAndEngineeringUnitsAsync([nodeId]).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 014")]
        public async Task TranslateInstrumentRangeAndEngineeringUnitsOfMultipleNodesAsync()
        {
            var nodeIds = AnalogScalarNodes
                .Where(n => n.Type is not BuiltInType.Int64 and not BuiltInType.UInt64)
                .Select(n => Ref(n.Id))
                .ToList();
            await ReadManyAsync([.. nodeIds.Select(n => (n, Attributes.Value))]).ConfigureAwait(false);
            await AssertInstrumentRangeAndEngineeringUnitsAsync(nodeIds).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 015")]
        public async Task BrowseForwardReferencesOfAnalogItemAsync()
        {
            List<ReferenceDescription> refs = await BrowseAllAsync(
                Ref("DataAccess_AnalogType_Double"), BrowseDirection.Forward).ConfigureAwait(false);
            Assert.That(refs.All(r => r.IsForward), Is.True);
            AssertForwardAnalogReferences(refs);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 016")]
        public async Task BrowseInverseReferencesOfAnalogItemAsync()
        {
            List<ReferenceDescription> refs = await BrowseAllAsync(
                Ref("DataAccess_AnalogType_Double"), BrowseDirection.Inverse).ConfigureAwait(false);
            Assert.That(refs, Is.Not.Empty);
            Assert.That(refs.All(r => !r.IsForward), Is.True);
            AssertInverseAnalogReferences(refs);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 017")]
        public async Task BrowseAllReferencesOfAnalogItemAsync()
        {
            List<ReferenceDescription> refs = await BrowseAllAsync(
                Ref("DataAccess_AnalogType_Double"), BrowseDirection.Both).ConfigureAwait(false);
            AssertForwardAnalogReferences([.. refs.Where(r => r.IsForward)]);
            AssertInverseAnalogReferences([.. refs.Where(r => !r.IsForward)]);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 018")]
        public async Task WriteEngineeringUnitsAsync()
        {
            NodeId euId = await RequireChildAsync(
                Ref("DataAccess_AnalogType_Float"), BrowseNames.EngineeringUnits).ConfigureAwait(false);
            Variant original = await ReadGoodValueAsync(euId).ConfigureAwait(false);
            try
            {
                // FAH = degree Fahrenheit (UNECE code, UnitId 4604232).
                EUInformation fahrenheit = Fahrenheit();
                StatusCode sc = await WriteAsync(euId, Variant.FromStructure(fahrenheit))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(sc), Is.True, $"EngineeringUnits write returned {sc}.");
                AssertEUInformation(await ReadGoodValueAsync(euId).ConfigureAwait(false), fahrenheit);
            }
            finally
            {
                await WriteAsync(euId, original).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 019")]
        public async Task WriteInstrumentRangeLowAndHighAsync()
        {
            int tested = 0;
            foreach ((string id, BuiltInType type) in AnalogScalarNodes)
            {
                NodeId nodeId = Ref(id);
                NodeId instrumentRangeId = await TranslateChildAsync(nodeId, BrowseNames.InstrumentRange)
                    .ConfigureAwait(false);
                if (instrumentRangeId.IsNull)
                {
                    continue;
                }
                tested++;
                Range range = await ReadRangeAsync(instrumentRangeId).ConfigureAwait(false);
                Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                try
                {
                    foreach (double v in new[] { range.Low, range.High })
                    {
                        Variant value = MakeNumber(type, v);
                        StatusCode sc = await WriteAsync(nodeId, value).ConfigureAwait(false);
                        Assert.That(StatusCode.IsGood(sc), Is.True,
                            $"Writing InstrumentRange limit {value} to {id} returned {sc}.");
                        Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false), Is.EqualTo(value), id);
                    }
                }
                finally
                {
                    await WriteAsync(nodeId, original).ConfigureAwait(false);
                }
            }
            Assert.That(tested, Is.GreaterThan(0));
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 021")]
        public async Task TranslateAllAnalogPropertiesOfAllNodesAsync()
        {
            var nodes = AnalogScalarNodes.Select(n => n.Id).Concat(AnalogArrayNodes).ToList();
            var paths = new List<(NodeId, string)>();
            foreach (string id in nodes)
            {
                paths.Add((Ref(id), BrowseNames.InstrumentRange));
                paths.Add((Ref(id), BrowseNames.EURange));
                paths.Add((Ref(id), BrowseNames.EngineeringUnits));
            }
            IList<NodeId> targets = await TranslateChildrenAsync(paths).ConfigureAwait(false);
            for (int i = 0; i < nodes.Count; i++)
            {
                Assert.That(targets[(i * 3) + 1].IsNull, Is.False,
                    $"EURange is mandatory on AnalogItemType ({nodes[i]}).");
            }
            var found = targets.Where(t => !t.IsNull).ToList();
            IList<DataValue> values = await ReadManyAsync(
                [.. found.Select(t => (t, Attributes.Value))]).ConfigureAwait(false);
            Assert.That(values.All(v => StatusCode.IsGood(v.StatusCode)), Is.True);
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 022")]
        public async Task WriteNaNToFloatingPointNodesAsync()
        {
            var nodes = new (NodeId NodeId, Variant NaN)[]
            {
                (Ref("DataAccess_AnalogType_Float"), new Variant(float.NaN)),
                (Ref("DataAccess_AnalogType_Double"), new Variant(double.NaN))
            };
            foreach ((NodeId nodeId, Variant nan) in nodes)
            {
                Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                try
                {
                    StatusCode sc = await WriteAsync(nodeId, nan).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(sc), Is.True, $"Writing NaN to {nodeId} returned {sc}.");
                    Variant read = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                    Assert.That(IsNaN(read), Is.True, $"{nodeId} must read back NaN.");
                }
                finally
                {
                    await WriteAsync(nodeId, original).ConfigureAwait(false);
                }
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | 023")]
        public async Task ValueAttributeWithNaNAsync()
        {
            NodeId nodeId = Ref("DataAccess_AnalogType_Double");
            Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
            await WriteAsync(nodeId, new Variant(1.0)).ConfigureAwait(false);
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            try
            {
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, [nodeId]).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(created[0].StatusCode), Is.True);
                await PublishUntilAsync(subscriptionId, c => c.Count > 0).ConfigureAwait(false);

                StatusCode sc = await WriteAsync(nodeId, new Variant(double.NaN)).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(sc), Is.True, $"Writing NaN returned {sc}.");

                Assert.That(IsNaN(await ReadGoodValueAsync(nodeId).ConfigureAwait(false)), Is.True,
                    "Read must return NaN.");
                List<MonitoredItemNotification> notifications = await PublishUntilAsync(
                    subscriptionId, c => c.Any(n => IsNaN(n.Value.WrappedValue))).ConfigureAwait(false);
                Assert.That(notifications.Any(n => IsNaN(n.Value.WrappedValue)), Is.True,
                    "A data change with the NaN value must be reported.");
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
                await WriteAsync(nodeId, original).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | Err-001")]
        public async Task WriteXmlElementToAnalogItemFailsAsync()
        {
            NodeId nodeId = Ref("DataAccess_AnalogType_Double");
            Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
            var doc = new System.Xml.XmlDocument();
            System.Xml.XmlElement element = doc.CreateElement("xml1");
            element.InnerText = "Err-001";
            StatusCode sc = await WriteAsync(nodeId, Variant.From(Opc.Ua.XmlElement.From(element)))
                .ConfigureAwait(false);
            Assert.That(sc, Is.EqualTo(StatusCodes.BadTypeMismatch));
            Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false), Is.EqualTo(original));
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | Err-002")]
        public async Task WriteEngineeringUnitsPropertyAsync()
        {
            NodeId euId = await RequireChildAsync(
                Ref("DataAccess_AnalogType_Int16"), BrowseNames.EngineeringUnits).ConfigureAwait(false);
            Variant original = await ReadGoodValueAsync(euId).ConfigureAwait(false);
            try
            {
                EUInformation fahrenheit = Fahrenheit();
                StatusCode sc = await WriteAsync(euId, Variant.FromStructure(fahrenheit))
                    .ConfigureAwait(false);
                AssertPropertyWriteResult(sc);
                AssertEUInformation(await ReadGoodValueAsync(euId).ConfigureAwait(false),
                    StatusCode.IsGood(sc) ? fahrenheit : OriginalEU(original));
            }
            finally
            {
                await WriteAsync(euId, original).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access BaseAnalogType | Err-003")]
        public async Task WriteInstrumentRangePropertyAsync()
        {
            NodeId instrumentRangeId = await RequireChildAsync(
                Ref("DataAccess_AnalogType_Int16"), BrowseNames.InstrumentRange).ConfigureAwait(false);
            Range original = await ReadRangeAsync(instrumentRangeId).ConfigureAwait(false);
            try
            {
                var changed = new Range { Low = original.Low + 1, High = original.High - 1 };
                StatusCode sc = await WriteAsync(instrumentRangeId, Variant.FromStructure(changed))
                    .ConfigureAwait(false);
                AssertPropertyWriteResult(sc);
                Range read = await ReadRangeAsync(instrumentRangeId).ConfigureAwait(false);
                Range expected = StatusCode.IsGood(sc) ? changed : original;
                Assert.That(read.Low, Is.EqualTo(expected.Low));
                Assert.That(read.High, Is.EqualTo(expected.High));
            }
            finally
            {
                await WriteAsync(instrumentRangeId, Variant.FromStructure(original))
                    .ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Data Access AnalogUnitType | 001")]
        public async Task AnalogUnitTypeHierarchyAsync()
        {
            await AssertTypeHierarchyAsync(
                VariableTypeIds.AnalogUnitType,
                VariableTypeIds.BaseAnalogType,
                VariableTypeIds.DataItemType,
                VariableTypeIds.BaseDataVariableType).ConfigureAwait(false);
            DataValue isAbstract = await ReadAsync(VariableTypeIds.AnalogUnitType, Attributes.IsAbstract)
                .ConfigureAwait(false);
            Assert.That(isAbstract.WrappedValue.GetBoolean(), Is.False);
        }

        [Test]
        [Property("Compliance", "Data Access AnalogUnitType | 002")]
        public async Task AnalogUnitTypeElementsAsync()
        {
            await AssertTypePropertyAsync(VariableTypeIds.AnalogUnitType, BrowseNames.EngineeringUnits,
                ObjectIds.ModellingRule_Mandatory, DataTypeIds.EUInformation).ConfigureAwait(false);
            await AssertTypePropertyAsync(VariableTypeIds.BaseAnalogType, BrowseNames.InstrumentRange,
                ObjectIds.ModellingRule_Optional, DataTypeIds.Range).ConfigureAwait(false);
            await AssertTypePropertyAsync(VariableTypeIds.BaseAnalogType, BrowseNames.EURange,
                ObjectIds.ModellingRule_Optional, DataTypeIds.Range).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access AnalogUnitType | 003")]
        public async Task AnalogUnitTypeHasNoInstancesAsync()
        {
            await AssertNoInstancesInDataAccessTreeAsync(VariableTypeIds.AnalogUnitType).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access AnalogUnitRangeType | 001")]
        public async Task AnalogUnitRangeTypeHierarchyAsync()
        {
            await AssertTypeHierarchyAsync(
                VariableTypeIds.AnalogUnitRangeType,
                VariableTypeIds.AnalogItemType,
                VariableTypeIds.BaseAnalogType,
                VariableTypeIds.DataItemType,
                VariableTypeIds.BaseDataVariableType).ConfigureAwait(false);
            DataValue isAbstract = await ReadAsync(VariableTypeIds.AnalogUnitRangeType, Attributes.IsAbstract)
                .ConfigureAwait(false);
            Assert.That(isAbstract.WrappedValue.GetBoolean(), Is.False);
        }

        [Test]
        [Property("Compliance", "Data Access AnalogUnitRangeType | 002")]
        public async Task AnalogUnitRangeTypeElementsAsync()
        {
            await AssertTypePropertyAsync(VariableTypeIds.AnalogUnitRangeType, BrowseNames.EngineeringUnits,
                ObjectIds.ModellingRule_Mandatory, DataTypeIds.EUInformation).ConfigureAwait(false);
            await AssertTypePropertyAsync(VariableTypeIds.AnalogItemType, BrowseNames.EURange,
                ObjectIds.ModellingRule_Mandatory, DataTypeIds.Range).ConfigureAwait(false);
            await AssertTypePropertyAsync(VariableTypeIds.BaseAnalogType, BrowseNames.InstrumentRange,
                ObjectIds.ModellingRule_Optional, DataTypeIds.Range).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access AnalogUnitRangeType | 003")]
        public async Task AnalogUnitRangeTypeHasNoInstancesAsync()
        {
            await AssertNoInstancesInDataAccessTreeAsync(VariableTypeIds.AnalogUnitRangeType)
                .ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access PercentDeadBand | 012")]
        public async Task PercentDeadbandWithZeroWidthEURangeAsync()
        {
            await PercentDeadbandWithEURangeAsync(new Range { Low = 0, High = 0 }).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access PercentDeadBand | 013")]
        public async Task PercentDeadbandWithInvertedEURangeAsync()
        {
            await PercentDeadbandWithEURangeAsync(new Range { Low = 100, High = 0 }).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access Complex Number | 000")]
        public async Task ComplexNumberTypeDefinitionAsync()
        {
            await AssertComplexNumberTypeAsync(
                DataTypeIds.ComplexNumberType, "ComplexNumberType", DataTypeIds.Float).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Data Access DoubleComplex Number | 000")]
        public async Task DoubleComplexNumberTypeDefinitionAsync()
        {
            await AssertComplexNumberTypeAsync(
                DataTypeIds.DoubleComplexNumberType, "DoubleComplexNumberType", DataTypeIds.Double)
                .ConfigureAwait(false);
        }

        private async Task AssertComplexNumberTypeAsync(NodeId typeId, string name, NodeId fieldType)
        {
            IList<DataValue> attrs = await ReadManyAsync(
            [
                (typeId, Attributes.NodeClass),
                (typeId, Attributes.BrowseName),
                (typeId, Attributes.DataTypeDefinition)
            ]).ConfigureAwait(false);
            Assert.That(attrs.All(a => StatusCode.IsGood(a.StatusCode)), Is.True,
                $"{name} must exist in the address space.");
            Assert.That(attrs[0].WrappedValue.GetInt32(), Is.EqualTo((int)NodeClass.DataType));
            Assert.That(attrs[1].WrappedValue.GetQualifiedName().Name, Is.EqualTo(name));
            Assert.That(attrs[2].WrappedValue.TryGetStructure<StructureDefinition>(out StructureDefinition? definition), Is.True,
                "DataTypeDefinition must be a StructureDefinition.");
            Assert.That(definition!.Fields.Count, Is.EqualTo(2));
            Assert.That(definition.Fields[0].Name, Is.EqualTo("Real"));
            Assert.That(definition.Fields[1].Name, Is.EqualTo("Imaginary"));
            Assert.That(definition.Fields[0].DataType, Is.EqualTo(fieldType));
            Assert.That(definition.Fields[1].DataType, Is.EqualTo(fieldType));

            List<ReferenceDescription> super = await BrowseAllAsync(
                typeId, BrowseDirection.Inverse, ReferenceTypeIds.HasSubtype, false).ConfigureAwait(false);
            Assert.That(super, Has.Count.EqualTo(1));
            Assert.That(ExpandedNodeId.ToNodeId(super[0].NodeId, Session.NamespaceUris),
                Is.EqualTo(DataTypeIds.Structure));

            List<ReferenceDescription> encodings = await BrowseAllAsync(
                typeId, BrowseDirection.Forward, ReferenceTypeIds.HasEncoding, false).ConfigureAwait(false);
            Assert.That(encodings.Any(e => e.BrowseName.Name == BrowseNames.DefaultBinary), Is.True,
                "A Default Binary encoding must exist.");
        }

        private async Task PercentDeadbandWithEURangeAsync(Range euRange)
        {
            NodeId nodeId = Ref("DataAccess_AnalogType_Double");
            NodeId euRangeId = await RequireChildAsync(nodeId, BrowseNames.EURange).ConfigureAwait(false);
            Range original = await ReadRangeAsync(euRangeId).ConfigureAwait(false);
            Variant originalValue = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                StatusCode sc = await WriteAsync(euRangeId, Variant.FromStructure(euRange))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(sc), Is.True, $"EURange write returned {sc}.");
                await WriteAsync(nodeId, new Variant(0.0)).ConfigureAwait(false);

                subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
                IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                    subscriptionId, [nodeId], new DataChangeFilter
                    {
                        Trigger = DataChangeTrigger.StatusValue,
                        DeadbandType = (uint)DeadbandType.Percent,
                        DeadbandValue = 10
                    }).ConfigureAwait(false);
                if (created[0].StatusCode == StatusCodes.BadDeadbandFilterInvalid)
                {
                    // The server may reject a PercentDeadband on an unusable
                    // EURange (Part 8 7.3.2); that is a valid outcome.
                    return;
                }
                Assert.That(StatusCode.IsGood(created[0].StatusCode), Is.True,
                    $"CreateMonitoredItems returned {created[0].StatusCode}.");
                List<MonitoredItemNotification> initial = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(initial, Is.Not.Empty, "The initial value must be reported.");

                // With an EURange of zero or negative width the deadband
                // cannot be computed: the server must not suppress changes.
                foreach (double v in new[] { 1.0, 2.0, 3.0 })
                {
                    Assert.That(StatusCode.IsGood(await WriteAsync(nodeId, new Variant(v)).ConfigureAwait(false)),
                        Is.True);
                    List<MonitoredItemNotification> changes = await PublishUntilAsync(
                        subscriptionId, c => c.Any(n => IsValue(n, v))).ConfigureAwait(false);
                    Assert.That(changes.Any(n => IsValue(n, v)), Is.True,
                        $"The change to {v} must be reported.");
                    Assert.That(changes.All(n => StatusCode.IsGood(n.Value.StatusCode)), Is.True);
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
                await WriteAsync(euRangeId, Variant.FromStructure(original)).ConfigureAwait(false);
                await WriteAsync(nodeId, originalValue).ConfigureAwait(false);
            }
        }

        private async Task<int> WriteTypeLimitsAsync(bool withInstrumentRange)
        {
            int tested = 0;
            foreach ((string id, BuiltInType type) in AnalogScalarNodes)
            {
                NodeId nodeId = Ref(id);
                NodeId instrumentRangeId = await TranslateChildAsync(nodeId, BrowseNames.InstrumentRange)
                    .ConfigureAwait(false);
                if (instrumentRangeId.IsNull == withInstrumentRange)
                {
                    continue;
                }
                tested++;
                Variant original = await ReadGoodValueAsync(nodeId).ConfigureAwait(false);
                try
                {
                    foreach (Variant value in MinMaxMid(type))
                    {
                        StatusCode sc = await WriteAsync(nodeId, value).ConfigureAwait(false);
                        if (withInstrumentRange)
                        {
                            // A value outside the InstrumentRange may be rejected; the value then stays.
                            Assert.That(StatusCode.IsGood(sc) || sc == StatusCodes.BadOutOfRange, Is.True,
                                $"Writing {value} to {id} returned {sc}.");
                        }
                        else
                        {
                            Assert.That(StatusCode.IsGood(sc), Is.True,
                                $"Without an InstrumentRange writing {value} to {id} must succeed, returned {sc}.");
                        }
                        if (StatusCode.IsGood(sc))
                        {
                            Assert.That(await ReadGoodValueAsync(nodeId).ConfigureAwait(false),
                                Is.EqualTo(value), id);
                        }
                    }
                }
                finally
                {
                    await WriteAsync(nodeId, original).ConfigureAwait(false);
                }
            }
            return tested;
        }

        private async Task AssertInstrumentRangeAndEngineeringUnitsAsync(List<NodeId> nodeIds)
        {
            var paths = new List<(NodeId, string)>();
            foreach (NodeId nodeId in nodeIds)
            {
                paths.Add((nodeId, BrowseNames.InstrumentRange));
                paths.Add((nodeId, BrowseNames.EngineeringUnits));
            }
            IList<NodeId> targets = await TranslateChildrenAsync(paths).ConfigureAwait(false);
            Assert.That(targets.All(t => !t.IsNull), Is.True,
                "InstrumentRange and EngineeringUnits must resolve on the selected nodes.");
            IList<DataValue> values = await ReadManyAsync(
                [.. targets.Select(t => (t, Attributes.Value))]).ConfigureAwait(false);
            for (int i = 0; i < nodeIds.Count; i++)
            {
                Assert.That(values[i * 2].WrappedValue.TryGetStructure<Range>(out Range? _), Is.True,
                    $"InstrumentRange of {nodeIds[i]}.");
                Assert.That(values[(i * 2) + 1].WrappedValue.TryGetStructure<EUInformation>(out EUInformation? _), Is.True,
                    $"EngineeringUnits of {nodeIds[i]}.");
            }
        }

        private void AssertForwardAnalogReferences(List<ReferenceDescription> refs)
        {
            ReferenceDescription? typeDefinition = refs.Find(
                r => r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition);
            Assert.That(typeDefinition, Is.Not.Null, "HasTypeDefinition must be returned.");
            Assert.That(ExpandedNodeId.ToNodeId(typeDefinition!.NodeId, Session.NamespaceUris),
                Is.EqualTo(VariableTypeIds.AnalogItemType));
            var properties = refs.Where(r => r.ReferenceTypeId == ReferenceTypeIds.HasProperty)
                .Select(r => r.BrowseName.Name)
                .ToList();
            Assert.That(properties, Does.Contain(BrowseNames.EURange));
            Assert.That(properties, Does.Contain(BrowseNames.InstrumentRange));
            Assert.That(properties, Does.Contain(BrowseNames.EngineeringUnits));
        }

        private void AssertInverseAnalogReferences(List<ReferenceDescription> refs)
        {
            Assert.That(refs.Any(r =>
                ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris) == Ref("DataAccess_AnalogType")),
                Is.True, "The parent folder must be returned as inverse reference.");
        }

        private async Task WriteAndVerifyRangeAsync(NodeId rangeId, Range newRange)
        {
            Range original = await ReadRangeAsync(rangeId).ConfigureAwait(false);
            try
            {
                StatusCode sc = await WriteAsync(rangeId, Variant.FromStructure(newRange))
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(sc), Is.True, $"Range write returned {sc}.");
                Range read = await ReadRangeAsync(rangeId).ConfigureAwait(false);
                Assert.That(read.Low, Is.EqualTo(newRange.Low));
                Assert.That(read.High, Is.EqualTo(newRange.High));
            }
            finally
            {
                await WriteAsync(rangeId, Variant.FromStructure(original)).ConfigureAwait(false);
            }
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

        private static EUInformation Fahrenheit()
        {
            return new EUInformation
            {
                NamespaceUri = "http://www.opcfoundation.org/UA/units/un/cefact",
                UnitId = 4604232,
                DisplayName = LocalizedText.From("\u00B0F"),
                Description = LocalizedText.From("degree Fahrenheit")
            };
        }

        private static EUInformation OriginalEU(Variant original)
        {
            Assert.That(original.TryGetStructure<EUInformation>(out EUInformation? eu), Is.True);
            return eu!;
        }

        private static void AssertEUInformation(Variant value, EUInformation expected)
        {
            Assert.That(value.TryGetStructure<EUInformation>(out EUInformation? eu), Is.True,
                "EngineeringUnits must hold an EUInformation.");
            Assert.That(eu!.NamespaceUri, Is.EqualTo(expected.NamespaceUri));
            Assert.That(eu.UnitId, Is.EqualTo(expected.UnitId));
            Assert.That(eu.DisplayName.Text, Is.EqualTo(expected.DisplayName.Text));
        }

        private static bool IsNaN(Variant value)
        {
            if (value.TryGetValue(out double d))
            {
                return double.IsNaN(d);
            }
            return value.TryGetValue(out float f) && float.IsNaN(f);
        }

        private static bool IsValue(MonitoredItemNotification n, double expected)
        {
            return n.Value.WrappedValue.TryGetValue(out double d) && d == expected;
        }

        private static int DistinctHandles(List<MonitoredItemNotification> notifications)
        {
            return notifications.Select(n => n.ClientHandle).Distinct().Count();
        }
    }
}
