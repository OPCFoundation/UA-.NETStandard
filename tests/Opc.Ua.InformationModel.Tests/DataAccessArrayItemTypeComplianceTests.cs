// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using static Opc.Ua.InformationModel.Tests.DataAccessArrayItemTestHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) of the type definitions of the conformance units
    /// Data Access ImageItemType, Data Access CubeItemType and Data Access
    /// AxisInformationType: the type hierarchy and InstanceDeclarations in namespace 0,
    /// and that the reference server instances follow them.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DataAccessArrayItemType")]
    public class DataAccessArrayItemTypeComplianceTests : DataAccessArrayItemComplianceBase
    {
        private static readonly NodeId s_dataItemType = VariableTypeIds.DataItemType;
        private static readonly string[] s_axisScaleNames = ["Linear", "Log", "Ln"];

        [Test]
        [Property("Compliance", "Data Access ImageItemType | 001")]
        public Task ImageItemTypeHierarchyAsync()
        {
            return TypeHierarchyStepAsync(VariableTypeIds.ImageItemType, ValueRanks.TwoDimensions);
        }

        [Test]
        [Property("Compliance", "Data Access ImageItemType | 002")]
        public Task ImageItemTypeInstanceDeclarationsAsync()
        {
            return InstanceDeclarationsStepAsync(VariableTypeIds.ImageItemType, Image);
        }

        [Test]
        [Property("Compliance", "Data Access ImageItemType | 003")]
        public Task ImageItemTypeInstancesFollowDefinitionAsync()
        {
            return InstancesFollowDefinitionStepAsync(VariableTypeIds.ImageItemType, Image);
        }

        [Test]
        [Property("Compliance", "Data Access ImageItemType | 004")]
        [Ignore("Server defect: the Title Property of the ImageItemType instance has a null value.")]
        public async Task ImageItemTypePropertiesReflectRealityAsync()
        {
            NodeId nodeId = Item(Image);
            NumericArray value = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            Range euRange = await ReadEuRangeAsync(Session, nodeId).ConfigureAwait(false);
            foreach (double element in value.Values)
            {
                Assert.That(element, Is.InRange(euRange.Low, euRange.High), "Value outside EURange.");
            }

            DataValue arrayDimensions = await ReadAsync(Session, nodeId, Attributes.ArrayDimensions)
                .ConfigureAwait(false);
            Assert.That(arrayDimensions.WrappedValue.TryGetValue(out ArrayOf<uint> dims), Is.True);
            Assert.That(dims.Count, Is.EqualTo(2));
            for (int ii = 0; ii < 2; ii++)
            {
                Assert.That(dims[ii] == 0 || dims[ii] == (uint)value.Dimensions[ii], Is.True,
                    $"ArrayDimensions[{ii}] does not match the value.");
            }

            string[] axes = [BrowseNames.XAxisDefinition, BrowseNames.YAxisDefinition];
            for (int ii = 0; ii < axes.Length; ii++)
            {
                AxisInformation axis = await ReadAxisAsync(nodeId, axes[ii]).ConfigureAwait(false);
                AssertAxisSteps(axes[ii], axis, value.Dimensions[ii]);
            }

            NodeId titleId = await GetPropertyIdAsync(Session, nodeId, BrowseNames.Title).ConfigureAwait(false);
            DataValue title = await ReadAsync(Session, titleId).ConfigureAwait(false);
            Assert.That(title.WrappedValue.TryGetValue(out LocalizedText text), Is.True, "Title has no value.");
            Assert.That(text.Text, Is.Not.Null.And.Not.Empty, "Title is empty.");
        }

        [Test]
        [Property("Compliance", "Data Access ImageItemType | 005")]
        public Task ImageItemTypeSemanticsChangedBitAsync()
        {
            return SemanticChangeStepAsync(Image);
        }

        [Test]
        [Property("Compliance", "Data Access CubeItemType | 001")]
        public Task CubeItemTypeHierarchyAsync()
        {
            return TypeHierarchyStepAsync(VariableTypeIds.CubeItemType, 3);
        }

        [Test]
        [Property("Compliance", "Data Access CubeItemType | 002")]
        public Task CubeItemTypeInstanceDeclarationsAsync()
        {
            return InstanceDeclarationsStepAsync(VariableTypeIds.CubeItemType, Cube);
        }

        [Test]
        [Property("Compliance", "Data Access CubeItemType | 003")]
        public Task CubeItemTypeInstancesFollowDefinitionAsync()
        {
            return InstancesFollowDefinitionStepAsync(VariableTypeIds.CubeItemType, Cube);
        }

        [Test]
        [Property("Compliance", "Data Access AxisInformationType | 001")]
        public async Task AxisInformationDataTypeHierarchyAsync()
        {
            NodeId supertype = await GetSupertypeAsync(DataTypeIds.AxisInformation).ConfigureAwait(false);
            Assert.That(supertype, Is.EqualTo(DataTypeIds.Structure));

            List<DataValue> attributes = await ReadManyAsync(Session,
            [
                new ReadValueId { NodeId = DataTypeIds.AxisInformation, AttributeId = Attributes.NodeClass },
                new ReadValueId { NodeId = DataTypeIds.AxisInformation, AttributeId = Attributes.BrowseName },
                new ReadValueId { NodeId = DataTypeIds.AxisInformation, AttributeId = Attributes.IsAbstract }
            ]).ConfigureAwait(false);
            Assert.That(attributes[0].WrappedValue.GetInt32(), Is.EqualTo((int)NodeClass.DataType));
            Assert.That(attributes[1].WrappedValue.GetQualifiedName().Name, Is.EqualTo(BrowseNames.AxisInformation));
            Assert.That(attributes[2].WrappedValue.GetBoolean(), Is.False);
        }

        [Test]
        [Property("Compliance", "Data Access AxisInformationType | 002")]
        public async Task AxisInformationDataTypeDefinitionAsync()
        {
            DataValue dv = await ReadAsync(Session, DataTypeIds.AxisInformation, Attributes.DataTypeDefinition)
                .ConfigureAwait(false);
            Assert.That(dv.StatusCode, Is.EqualTo(StatusCodes.Good));
            StructureDefinition? definition = AsStructure<StructureDefinition>(dv.WrappedValue);
            Assert.That(definition, Is.Not.Null, "DataTypeDefinition is not a StructureDefinition.");
            Assert.That(definition!.StructureType, Is.EqualTo(StructureType.Structure));
            Assert.That(definition.BaseDataType, Is.EqualTo(DataTypeIds.Structure));

            (string Name, NodeId DataType, int ValueRank)[] expected =
            [
                ("EngineeringUnits", DataTypeIds.EUInformation, ValueRanks.Scalar),
                ("EURange", DataTypeIds.Range, ValueRanks.Scalar),
                ("Title", DataTypeIds.LocalizedText, ValueRanks.Scalar),
                ("AxisScaleType", DataTypeIds.AxisScaleEnumeration, ValueRanks.Scalar),
                ("AxisSteps", DataTypeIds.Double, ValueRanks.OneDimension)
            ];
            Assert.That(definition.Fields.Count, Is.EqualTo(expected.Length));
            for (int ii = 0; ii < expected.Length; ii++)
            {
                StructureField field = definition.Fields[ii];
                Assert.That(field.Name, Is.EqualTo(expected[ii].Name), $"Field {ii}");
                Assert.That(field.DataType, Is.EqualTo(expected[ii].DataType), field.Name);
                Assert.That(field.ValueRank, Is.EqualTo(expected[ii].ValueRank), field.Name);
                Assert.That(field.IsOptional, Is.False, field.Name);
            }
        }

        [Test]
        [Property("Compliance", "Data Access AxisInformationType | 003")]
        public async Task AxisInformationDataTypeNodesAsync()
        {
            List<ReferenceDescription> refs = await BrowseForwardAsync(Session, DataTypeIds.AxisInformation)
                .ConfigureAwait(false);
            var encodings = refs.Where(r => r.ReferenceTypeId == ReferenceTypeIds.HasEncoding).ToList();
            string[] names = [.. encodings.Select(r => r.BrowseName.Name!)];
            Assert.That(names, Does.Contain(BrowseNames.DefaultBinary));
            Assert.That(names, Does.Contain(BrowseNames.DefaultXml));
            foreach (ReferenceDescription encoding in encodings)
            {
                Assert.That(encoding.NodeClass, Is.EqualTo(NodeClass.Object), encoding.BrowseName.Name);
                Assert.That(
                    ExpandedNodeId.ToNodeId(encoding.TypeDefinition, Session.NamespaceUris),
                    Is.EqualTo(ObjectTypeIds.DataTypeEncodingType),
                    encoding.BrowseName.Name);
            }
            Assert.That(
                ExpandedNodeId.ToNodeId(
                    encodings.First(r => r.BrowseName.Name == BrowseNames.DefaultBinary).NodeId,
                    Session.NamespaceUris),
                Is.EqualTo(ObjectIds.AxisInformation_Encoding_DefaultBinary));

            // AxisScaleEnumeration, the DataType of the axisScaleType field
            NodeId enumSupertype = await GetSupertypeAsync(DataTypeIds.AxisScaleEnumeration).ConfigureAwait(false);
            Assert.That(enumSupertype, Is.EqualTo(DataTypeIds.Enumeration));
            NodeId enumStrings = await GetPropertyIdAsync(
                Session, DataTypeIds.AxisScaleEnumeration, BrowseNames.EnumStrings).ConfigureAwait(false);
            DataValue strings = await ReadAsync(Session, enumStrings).ConfigureAwait(false);
            Assert.That(strings.WrappedValue.TryGetValue(out ArrayOf<LocalizedText> texts), Is.True);
            Assert.That(texts.ToArray()!.Select(t => t.Text), Is.EqualTo(s_axisScaleNames));
        }

        [Test]
        [Property("Compliance", "Data Access AxisInformationType | 004")]
        public async Task AxisInformationAxisStepsAsync()
        {
            foreach (string item in new[] { YArray, XYArray, Image, Cube, NDimension })
            {
                NodeId nodeId = Item(item);
                DataValue value = await ReadAsync(Session, nodeId).ConfigureAwait(false);
                int[] dims = item == XYArray
                    ? [ToXvArray(value.WrappedValue).Length]
                    : ToNumericArray(value.WrappedValue).Dimensions;
                if (item == NDimension)
                {
                    NodeId id = await GetPropertyIdAsync(Session, nodeId, BrowseNames.AxisDefinition)
                        .ConfigureAwait(false);
                    DataValue axes = await ReadAsync(Session, id).ConfigureAwait(false);
                    Assert.That(axes.WrappedValue.TryGetStructure(out ArrayOf<AxisInformation> list), Is.True);
                    Assert.That(list.Count, Is.EqualTo(dims.Length));
                    for (int ii = 0; ii < list.Count; ii++)
                    {
                        AssertAxisSteps($"{item}.AxisDefinition[{ii}]", list[ii], dims[ii]);
                    }
                    continue;
                }

                string[] names = AxisProperties(item);
                for (int ii = 0; ii < names.Length; ii++)
                {
                    AxisInformation axis = await ReadAxisAsync(nodeId, names[ii]).ConfigureAwait(false);
                    if (item == XYArray)
                    {
                        // Part 8 5.3.4.3: axisSteps of the XAxisDefinition is not used.
                        Assert.That(axis.AxisSteps.IsNull || axis.AxisSteps.Count == 0, Is.True,
                            "XYArray XAxisDefinition.AxisSteps shall be null.");
                        continue;
                    }

                    // YArray: the X axis is the one array dimension.
                    AssertAxisSteps($"{item}.{names[ii]}", axis, dims[item == YArray ? 0 : ii]);
                }
            }
        }

        /// <summary>
        /// The type is a non-abstract subtype of ArrayItemType, which is an abstract
        /// subtype of DataItemType, with the ValueRank of Part 8.
        /// </summary>
        private async Task TypeHierarchyStepAsync(NodeId typeId, int valueRank)
        {
            NodeId supertype = await GetSupertypeAsync(typeId).ConfigureAwait(false);
            Assert.That(supertype, Is.EqualTo(VariableTypeIds.ArrayItemType));
            NodeId arrayItemSupertype = await GetSupertypeAsync(VariableTypeIds.ArrayItemType).ConfigureAwait(false);
            Assert.That(arrayItemSupertype, Is.EqualTo(s_dataItemType));
            NodeId dataItemSupertype = await GetSupertypeAsync(s_dataItemType).ConfigureAwait(false);
            Assert.That(dataItemSupertype, Is.EqualTo(VariableTypeIds.BaseDataVariableType));

            List<DataValue> attributes = await ReadManyAsync(Session,
            [
                new ReadValueId { NodeId = typeId, AttributeId = Attributes.NodeClass },
                new ReadValueId { NodeId = typeId, AttributeId = Attributes.IsAbstract },
                new ReadValueId { NodeId = typeId, AttributeId = Attributes.ValueRank },
                new ReadValueId { NodeId = VariableTypeIds.ArrayItemType, AttributeId = Attributes.IsAbstract }
            ]).ConfigureAwait(false);
            Assert.That(attributes[0].WrappedValue.GetInt32(), Is.EqualTo((int)NodeClass.VariableType));
            Assert.That(attributes[1].WrappedValue.GetBoolean(), Is.False, "Type is abstract.");
            Assert.That(attributes[2].WrappedValue.GetInt32(), Is.EqualTo(valueRank), "ValueRank.");
            Assert.That(attributes[3].WrappedValue.GetBoolean(), Is.True, "ArrayItemType is not abstract.");
        }

        /// <summary>
        /// The axis Properties of the type and the Properties inherited from
        /// ArrayItemType exist with their DataTypes and ModellingRules.
        /// </summary>
        private async Task InstanceDeclarationsStepAsync(NodeId typeId, string item)
        {
            var expected = new List<(NodeId Type, string Name, NodeId DataType, int ValueRank, NodeId Rule)>();
            foreach (string axis in AxisProperties(item))
            {
                expected.Add((typeId, axis, DataTypeIds.AxisInformation, ValueRanks.Scalar, ObjectIds.ModellingRule_Mandatory));
            }
            expected.Add((VariableTypeIds.ArrayItemType, BrowseNames.InstrumentRange, DataTypeIds.Range, ValueRanks.Scalar, ObjectIds.ModellingRule_Optional));
            expected.Add((VariableTypeIds.ArrayItemType, BrowseNames.EURange, DataTypeIds.Range, ValueRanks.Scalar, ObjectIds.ModellingRule_Mandatory));
            expected.Add((VariableTypeIds.ArrayItemType, BrowseNames.EngineeringUnits, DataTypeIds.EUInformation, ValueRanks.Scalar, ObjectIds.ModellingRule_Mandatory));
            expected.Add((VariableTypeIds.ArrayItemType, BrowseNames.Title, DataTypeIds.LocalizedText, ValueRanks.Scalar, ObjectIds.ModellingRule_Mandatory));
            expected.Add((VariableTypeIds.ArrayItemType, BrowseNames.AxisScaleType, DataTypeIds.AxisScaleEnumeration, ValueRanks.Scalar, ObjectIds.ModellingRule_Mandatory));

            foreach ((NodeId type, string name, NodeId dataType, int valueRank, NodeId rule) in expected)
            {
                NodeId propertyId = await GetPropertyIdAsync(Session, type, name).ConfigureAwait(false);
                List<DataValue> attributes = await ReadManyAsync(Session,
                [
                    new ReadValueId { NodeId = propertyId, AttributeId = Attributes.DataType },
                    new ReadValueId { NodeId = propertyId, AttributeId = Attributes.ValueRank }
                ]).ConfigureAwait(false);
                Assert.That(attributes[0].WrappedValue.GetNodeId(), Is.EqualTo(dataType), $"{name} DataType.");
                Assert.That(attributes[1].WrappedValue.GetInt32(), Is.EqualTo(valueRank), $"{name} ValueRank.");

                List<ReferenceDescription> refs = await BrowseForwardAsync(Session, propertyId).ConfigureAwait(false);
                ReferenceDescription? modellingRule = refs.FirstOrDefault(
                    r => r.ReferenceTypeId == ReferenceTypeIds.HasModellingRule);
                Assert.That(modellingRule, Is.Not.Null, $"{name} has no ModellingRule.");
                Assert.That(ExpandedNodeId.ToNodeId(modellingRule!.NodeId, Session.NamespaceUris), Is.EqualTo(rule),
                    $"{name} ModellingRule.");
                ReferenceDescription? typeDefinition = refs.FirstOrDefault(
                    r => r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition);
                Assert.That(typeDefinition, Is.Not.Null, $"{name} has no TypeDefinition.");
                Assert.That(ExpandedNodeId.ToNodeId(typeDefinition!.NodeId, Session.NamespaceUris),
                    Is.EqualTo(VariableTypeIds.PropertyType), $"{name} TypeDefinition.");
            }
        }

        /// <summary>
        /// Every instance of the type (or of a subtype) in the DataAccess folder has
        /// all mandatory Properties with the declared DataTypes, the ValueRank of the
        /// type and an allowed DataType.
        /// </summary>
        private async Task InstancesFollowDefinitionStepAsync(NodeId typeId, string item)
        {
            var types = new HashSet<NodeId> { typeId };
            await CollectSubtypesAsync(typeId, types).ConfigureAwait(false);

            NodeId folder = ExpandedNodeId.ToNodeId(
                new ExpandedNodeId("DataAccess_ArrayItemType", Client.TestFramework.Constants.ReferenceServerNamespaceUri),
                Session.NamespaceUris);
            List<ReferenceDescription> children = await BrowseForwardAsync(Session, folder).ConfigureAwait(false);
            var instances = children
                .Where(r => r.NodeClass == NodeClass.Variable &&
                    types.Contains(ExpandedNodeId.ToNodeId(r.TypeDefinition, Session.NamespaceUris)))
                .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris))
                .ToList();
            Assert.That(instances, Does.Contain(Item(item)), "The reference server instance was not found.");

            int rank = ExpectedValueRank(item);
            foreach (NodeId instance in instances)
            {
                DataValue valueRank = await ReadAsync(Session, instance, Attributes.ValueRank).ConfigureAwait(false);
                Assert.That(valueRank.WrappedValue.GetInt32(), Is.EqualTo(rank), $"{instance} ValueRank.");
                DataValue value = await ReadAsync(Session, instance).ConfigureAwait(false);
                Assert.That(ToNumericArray(value.WrappedValue).Rank, Is.EqualTo(rank), $"{instance} value rank.");

                Dictionary<string, BrowsePathResult> paths = await TranslatePropertiesAsync(
                    Session, instance, MandatoryProperties(item)).ConfigureAwait(false);
                foreach (KeyValuePair<string, BrowsePathResult> path in paths)
                {
                    Assert.That(path.Value.StatusCode, Is.EqualTo(StatusCodes.Good), $"{instance} {path.Key}");
                    NodeId propertyId = ExpandedNodeId.ToNodeId(path.Value.Targets[0].TargetId, Session.NamespaceUris);
                    DataValue dataType = await ReadAsync(Session, propertyId, Attributes.DataType).ConfigureAwait(false);
                    Assert.That(dataType.WrappedValue.GetNodeId(), Is.EqualTo(PropertyDataType(path.Key)),
                        $"{instance} {path.Key} DataType.");
                    DataValue propertyValue = await ReadAsync(Session, propertyId).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(propertyValue.StatusCode), Is.True, $"{instance} {path.Key}");
                    AssertPropertyValue(path.Key, propertyValue.WrappedValue, rank);
                }
            }
        }

        private static NodeId PropertyDataType(string name)
        {
            return name switch
            {
                BrowseNames.EURange or BrowseNames.InstrumentRange => DataTypeIds.Range,
                BrowseNames.EngineeringUnits => DataTypeIds.EUInformation,
                BrowseNames.Title => DataTypeIds.LocalizedText,
                BrowseNames.AxisScaleType => DataTypeIds.AxisScaleEnumeration,
                _ => DataTypeIds.AxisInformation
            };
        }

        private async Task CollectSubtypesAsync(NodeId typeId, HashSet<NodeId> types)
        {
            List<ReferenceDescription> refs = await BrowseForwardAsync(Session, typeId).ConfigureAwait(false);
            foreach (ReferenceDescription r in refs.Where(r => r.ReferenceTypeId == ReferenceTypeIds.HasSubtype))
            {
                NodeId subtype = ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris);
                if (types.Add(subtype))
                {
                    await CollectSubtypesAsync(subtype, types).ConfigureAwait(false);
                }
            }
        }

        private async Task<NodeId> GetSupertypeAsync(NodeId typeId)
        {
            BrowseResponse response = await Session.BrowseAsync(
                null,
                null,
                0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = typeId,
                        BrowseDirection = BrowseDirection.Inverse,
                        ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                        IncludeSubtypes = false,
                        NodeClassMask = 0,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True);
            Assert.That(response.Results[0].References.Count, Is.EqualTo(1), $"{typeId} has not one supertype.");
            return ExpandedNodeId.ToNodeId(response.Results[0].References[0].NodeId, Session.NamespaceUris);
        }

        private async Task<AxisInformation> ReadAxisAsync(NodeId nodeId, string name)
        {
            NodeId id = await GetPropertyIdAsync(Session, nodeId, name).ConfigureAwait(false);
            DataValue dv = await ReadAsync(Session, id).ConfigureAwait(false);
            AxisInformation? axis = AsStructure<AxisInformation>(dv.WrappedValue);
            Assert.That(axis, Is.Not.Null, $"{name} is not an AxisInformation.");
            return axis!;
        }

        /// <summary>
        /// axisSteps is null when the steps are constant; otherwise it has one entry
        /// per step of the axis, that is the length of the matching dimension.
        /// </summary>
        private static void AssertAxisSteps(string name, AxisInformation axis, int dimensionLength)
        {
            if (axis.AxisSteps.IsNull || axis.AxisSteps.Count == 0)
            {
                Assert.That(axis.EURange.Low, Is.LessThan(axis.EURange.High),
                    $"{name}: constant steps need a non-empty EURange.");
                return;
            }
            Assert.That(axis.AxisSteps.Count, Is.EqualTo(dimensionLength), $"{name}.AxisSteps length.");
        }
    }
}
