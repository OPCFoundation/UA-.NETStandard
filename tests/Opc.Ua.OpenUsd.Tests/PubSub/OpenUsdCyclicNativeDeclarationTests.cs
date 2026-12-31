// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Server.PubSub;
using Opc.Ua.OpenUsd.Server.Tests;
using Opc.Ua.PubSub.Configuration;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.MetaData;

namespace Opc.Ua.OpenUsd.Tests.PubSub
{
    /// <summary>
    /// Exercises the native declaration prerequisite without a Descriptor service or sender.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    [Category("OpenUsd")]
    public sealed partial class OpenUsdCyclicNativeDeclarationTests
    {
        /// <summary>
        /// Preserves the one authored Variable's native identity and declaration facts, not its value.
        /// </summary>
        [Test]
        public void SelectsExactWholeValueFromThePinnedCyclicEdition()
        {
            var fixture = new DeclarationFixture();
            OpenUsdCyclicNativeDeclaration.Field result = fixture.Select();

            Assert.That(result.Writer, Is.EqualTo(s_writer));
            Assert.That(result.MinorVersion, Is.EqualTo(k_metadataVersion));
            Assert.That(result.Id, Is.EqualTo(s_fieldId));
            Assert.That(result.Name, Is.EqualTo("Angle"));
            Assert.That(result.Variable, Is.EqualTo(new ExpandedNodeId(10u, k_shaftNamespace)));
            Assert.That(result.DataType, Is.EqualTo(Opc.Ua.DataTypeIds.Double));
            Assert.That(result.BuiltInType, Is.EqualTo(BuiltInType.Double));
            Assert.That(fixture.Variable.Value, Is.EqualTo(Variant.From(45.0)));

            fixture.DataSet.DataSetMetaData.Fields[0].Name = "Changed";
            fixture.DataSet.DataSetMetaData.ConfigurationVersion.MinorVersion++;
            Assert.That(result.Name, Is.EqualTo("Angle"));
            Assert.That(result.MinorVersion, Is.EqualTo(k_metadataVersion));
        }

        /// <summary>
        /// Never substitutes a writer, field ID or metadata generation for the selected one.
        /// </summary>
        [TestCase("connection", "exact native writer")]
        [TestCase("publisherType", "exact native writer")]
        [TestCase("group", "exact native writer")]
        [TestCase("writer", "exact native writer")]
        [TestCase("class", "another metadata generation")]
        [TestCase("major", "another metadata generation")]
        [TestCase("minor", "another metadata generation")]
        [TestCase("field", "exact field")]
        public void RejectsMismatchedNativeSelection(string mismatch, string message)
        {
            var fixture = new DeclarationFixture();
            DataSetMetaDataKey requested = mismatch switch
            {
                "publisherType" => s_writer with { PublisherId = PublisherId.FromUInt32(42) },
                "group" => s_writer with { WriterGroupId = 2 },
                "writer" => s_writer with { DataSetWriterId = 1002 },
                "class" => s_writer with { DataSetClassId = s_fieldId },
                "major" => s_writer with { MajorVersion = k_metadataVersion - 1 },
                _ => s_writer
            };
            Assert.That(() => fixture.Select(
                    mismatch == "connection" ? "other" : k_connection, requested,
                    mismatch == "minor" ? k_metadataVersion - 1 : k_metadataVersion,
                    mismatch == "field" ? new Uuid("10000000-0000-0000-0000-000000000002") : s_fieldId),
                Throws.InvalidOperationException.With.Message.Contains(message));
            Assert.That(fixture.Select().Id, Is.EqualTo(s_fieldId));
        }

        /// <summary>
        /// Does not map native event, network-message or non-RawData configuration to this recipe.
        /// </summary>
        [TestCase("events")]
        [TestCase("networkMessage")]
        [TestCase("dataSetHeader")]
        [TestCase("fieldEncoding")]
        public void RejectsCrossRecipeNativeConfiguration(string mismatch)
        {
            var fixture = new DeclarationFixture();
            WriterGroupDataType group = fixture.Configuration.Connections[0].WriterGroups[0];
            DataSetWriterDataType writer = group.DataSetWriters[0];
            switch (mismatch)
            {
                case "events":
                    fixture.DataSet.DataSetSource = new ExtensionObject(new PublishedEventsDataType());
                    break;
                case "networkMessage":
                    group.MessageSettings = new ExtensionObject(new JsonWriterGroupMessageDataType
                    {
                        NetworkMessageContentMask = (uint)JsonNetworkMessageContentMask.NetworkMessageHeader
                    });
                    break;
                case "dataSetHeader":
                    writer.MessageSettings = new ExtensionObject(new JsonDataSetWriterMessageDataType
                    {
                        DataSetMessageContentMask = (uint)JsonDataSetMessageContentMask.DataSetWriterId
                    });
                    break;
                case "fieldEncoding":
                    writer.DataSetFieldContentMask = (uint)DataSetFieldContentMask.StatusCode;
                    break;
            }
            Assert.That(() => fixture.Select(),
                Throws.InvalidOperationException.With.Message.Contains("not a native JSON-Minimal cyclic writer"));
        }

        /// <summary>
        /// Rejects partial reads, ambiguous ordinal mappings and metadata that changes the native type.
        /// </summary>
        [TestCase("otherVariable", "whole Value")]
        [TestCase("attribute", "whole Value")]
        [TestCase("range", "whole Value")]
        [TestCase("substitute", "whole Value")]
        [TestCase("writable", "read-only Value")]
        [TestCase("extraItem", "native ordinal zero")]
        [TestCase("extraField", "native ordinal zero")]
        [TestCase("dataType", "scalar type")]
        [TestCase("builtInType", "scalar type")]
        [TestCase("rank", "scalar type")]
        public void RejectsInvalidNativeFieldMapping(string mismatch, string message)
        {
            var fixture = new DeclarationFixture();
            FieldMetaData field = fixture.DataSet.DataSetMetaData.Fields[0];
            PublishedVariableDataType item = fixture.Items.PublishedData[0];
            switch (mismatch)
            {
                case "otherVariable":
                    item.PublishedVariable = new NodeId(10u);
                    break;
                case "attribute":
                    item.AttributeId = Attributes.DisplayName;
                    break;
                case "range":
                    item.IndexRange = "0";
                    break;
                case "substitute":
                    item.SubstituteValue = Variant.From(0.0);
                    break;
                case "writable":
                    fixture.Variable.AccessLevel |= AccessLevels.CurrentWrite;
                    break;
                case "extraItem":
                    fixture.Items.PublishedData = [item, item];
                    break;
                case "extraField":
                    fixture.DataSet.DataSetMetaData.Fields = [field, field];
                    break;
                case "dataType":
                    field.DataType = Opc.Ua.DataTypeIds.Float;
                    break;
                case "builtInType":
                    field.BuiltInType = (byte)BuiltInType.Float;
                    break;
                case "rank":
                    field.ValueRank = ValueRanks.OneDimension;
                    break;
            }
            Assert.That(() => fixture.Select(), Throws.InvalidOperationException.With.Message.Contains(message));
            Assert.That(fixture.Variable.Value, Is.EqualTo(Variant.From(45.0)));
        }

        /// <summary>
        /// Applies the direct Binding selector, quality rule and namespace-qualified exclusion before mapping.
        /// </summary>
        [TestCase("disabled", "enabled value-change Binding")]
        [TestCase("type", "enabled value-change Binding")]
        [TestCase("source", "exact Variable")]
        [TestCase("quality", "Skip quality action")]
        [TestCase("frame", "OpenUSD frame predicates")]
        public void RejectsUnsupportedBinding(string mismatch, string message)
        {
            var fixture = new DeclarationFixture();
            OpenUsdLiveBindingState binding = fixture.Binding;
            switch (mismatch)
            {
                case "disabled":
                    binding.Enabled!.Value = false;
                    break;
                case "type":
                    binding.TypeDefinitionId = new NodeId(ObjectTypes.OpenUsdAlarmBindingType,
                        binding.TypeDefinitionId.NamespaceIndex);
                    break;
                case "source":
                    binding.SourceNodeId!.Value = new NodeId(11u, fixture.Variable.NodeId.NamespaceIndex);
                    break;
                case "quality":
                    binding.BadQualityAction!.Value = OpenUsdBadQualityActionEnum.HoldLast;
                    break;
                case "frame":
                    fixture.AddFrameNamedChild(binding.TypeDefinitionId.NamespaceIndex);
                    break;
            }
            Assert.That(() => fixture.Select(), Throws.InvalidOperationException.With.Message.Contains(message));
            Assert.That(fixture.Variable.Value, Is.EqualTo(Variant.From(45.0)));
        }

        /// <summary>
        /// Ignores a name shared with a frame predicate when the namespace does not match.
        /// </summary>
        [Test]
        public void AcceptsFrameNameInAnotherNamespace()
        {
            var fixture = new DeclarationFixture();
            fixture.AddFrameNamedChild(fixture.Variable.NodeId.NamespaceIndex);
            Assert.That(fixture.Select().Id, Is.EqualTo(s_fieldId));
        }

        private sealed class DeclarationFixture
        {
            public DeclarationFixture()
            {
                (SystemContext context, ushort companion) = OpenUsdAuthoringHarness.NewContext();
                m_context = context;
                ushort instance = (ushort)m_context.NamespaceUris.GetIndexOrAppend(k_shaftNamespace);
                OpenUsdRootState root = OpenUsdAuthoringHarness.NewFacility(m_context, companion);
                OpenUsdStageState stage = OpenUsdAuthoringHarness.NewStage(m_context, root, companion, "RendererStage");
                BaseObjectState owner = OpenUsdAuthoringHarness.NewOwner(m_context, companion, "ShaftEquipment");
                Variable = new BaseDataVariableState(owner)
                {
                    NodeId = new NodeId(10u, instance),
                    DataType = Opc.Ua.DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    Value = Variant.From(45.0)
                };
                owner.AddChild(Variable);
                OpenUsdRepresentationState representation = m_context.CreateRepresentation(
                    owner, stage.NodeId, "/Machine/Shaft", companion);
                Binding = representation.AddLiveBinding(m_context, companion, stage.NodeId,
                    "AngleBinding1", Guid.NewGuid(), Variable.NodeId, "/Machine/Shaft", "xformOp:rotateZ",
                    "double", null, 1);
                Items = new PublishedDataItemsDataType
                {
                    PublishedData =
                    [
                        new()
                        {
                            PublishedVariable = Binding.SourceNodeId!.Value,
                            AttributeId = Attributes.Value
                        }
                    ]
                };
                DataSet = new PublishedDataSetDataType
                {
                    Name = k_dataSet,
                    DataSetSource = new ExtensionObject(Items),
                    DataSetMetaData = new DataSetMetaDataType
                    {
                        DataSetClassId = s_writer.DataSetClassId,
                        ConfigurationVersion = new ConfigurationVersionDataType
                        {
                            MajorVersion = k_metadataVersion,
                            MinorVersion = k_metadataVersion
                        },
                        Fields =
                        [
                            new()
                            {
                                Name = "Angle",
                                DataSetFieldId = s_fieldId,
                                DataType = Opc.Ua.DataTypeIds.Double,
                                BuiltInType = (byte)BuiltInType.Double,
                                ValueRank = ValueRanks.Scalar
                            }
                        ]
                    }
                };
                Configuration = new PubSubConfigurationDataType
                {
                    PublishedDataSets = [DataSet],
                    Connections =
                    [
                        new()
                        {
                            Name = k_connection,
                            PublisherId = Variant.From(42ul),
                            TransportProfileUri = Profiles.PubSubMqttJsonTransport,
                            WriterGroups =
                            [
                                new()
                                {
                                    WriterGroupId = 1,
                                    MessageSettings = new ExtensionObject(new JsonWriterGroupMessageDataType
                                    {
                                        NetworkMessageContentMask =
                                            (uint)JsonNetworkMessageContentMask.SingleDataSetMessage
                                    }),
                                    DataSetWriters =
                                    [
                                        new()
                                        {
                                            DataSetName = k_dataSet,
                                            DataSetWriterId = 1001,
                                            DataSetFieldContentMask = (uint)DataSetFieldContentMask.RawData,
                                            MessageSettings = new ExtensionObject(new JsonDataSetWriterMessageDataType
                                            {
                                                DataSetMessageContentMask =
                                                    (uint)JsonDataSetMessageContentMask.FieldEncoding2
                                            })
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                };
            }

            public BaseDataVariableState Variable { get; }
            public OpenUsdLiveBindingState Binding { get; }
            public PubSubConfigurationDataType Configuration { get; }
            public PublishedDataSetDataType DataSet { get; }
            public PublishedDataItemsDataType Items { get; }

            public OpenUsdCyclicNativeDeclaration.Field Select()
            {
                return Select(k_connection, s_writer, k_metadataVersion, s_fieldId);
            }

            public OpenUsdCyclicNativeDeclaration.Field Select(
                string connection, DataSetMetaDataKey writer, uint minorVersion, Uuid fieldId)
            {
                return OpenUsdCyclicNativeDeclaration.Select(PubSubConfigurationSnapshot.Create(Configuration),
                    connection, writer, minorVersion, fieldId, Binding, Variable, m_context);
            }

            public void AddFrameNamedChild(ushort namespaceIndex)
            {
                Binding.AddChild(new PropertyState(Binding)
                {
                    BrowseName = new QualifiedName("SourceFrame", namespaceIndex)
                });
            }

            private readonly SystemContext m_context;
        }

        // Native subset of the pinned Binding archive's Shaft.Native.NodeSet2.xml, publication 1.
        private const string k_shaftNamespace = "urn:example:openusd:shaft:";
        private const string k_connection = "ShaftConnection";
        private const string k_dataSet = "AngleDataSet1";
        private const uint k_metadataVersion = 820_540_800;
        private static readonly Uuid s_fieldId = new("10000000-0000-0000-0000-000000000001");

        private static readonly DataSetMetaDataKey s_writer = new(
            PublisherId.FromUInt64(42), 1, 1001, Uuid.Empty, k_metadataVersion);
    }
}
