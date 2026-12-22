// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.XRegistry;
using Ua = Opc.Ua;

namespace Opc.Ua.WotCon.ModelHandoff
{
    /// <summary>
    /// Exercises the SDK generated from the isolated Connectivity target.
    /// </summary>
    [TestFixture]
    public sealed class GeneratedWotConContractTests
    {
        /// <summary>
        /// Checks the complete allocation and the published identifier subset.
        /// </summary>
        [Test]
        public void TargetAllocationRetainsEveryPublishedIdentifier()
        {
            XElement model = XElement.Load(Input("Opc.Ua.WoTCon.NodeSet2.xml"));
            var allocation = ReadAllocation("Opc.Ua.WoTCon.NodeIds.csv").ToDictionary(row => row.Id);
            Dictionary<uint, string> declarations = model.Elements().Where(e => e.Attribute("NodeId") != null)
                .ToDictionary(e => ModelId(Attr(e, "NodeId")), e => e.Name.LocalName[2..]);
            var published = ReadAllocation("published-identifiers.csv").Where(row => row.Id is >= 1 and <= 172);

            Assert.That(model.Element(s_nodes + "NamespaceUris")!.Elements().Select(e => e.Value),
                Is.EqualTo(new[] { k_cloud, k_wot }));
            Assert.That(declarations, Has.Count.EqualTo(392));
            Assert.That(allocation, Has.Count.EqualTo(431));
            uint[] reserved =
            [
                .. Enumerable.Range(90, 9).Select(id => (uint)id),
                .. Enumerable.Range(102, 3).Select(id => (uint)id),
                .. Enumerable.Range(115, 6).Select(id => (uint)id),
                .. Enumerable.Range(123, 19).Select(id => (uint)id),
                143u, 172u
            ];
            Assert.That(allocation.Keys.Except(declarations.Keys), Is.EquivalentTo(reserved));
            foreach ((uint id, string nodeClass) in declarations)
            {
                Assert.That(allocation[id].Class, Is.EqualTo(nodeClass), SourceId(id));
            }
            Assert.That(published.Select(row => row.Id), Is.EquivalentTo(Enumerable.Range(1, 172).Select(n => (uint)n)));
            foreach (var row in published)
            {
                Assert.That(allocation[row.Id], Is.EqualTo(row));
            }
        }

        /// <summary>
        /// Checks generated owner-to-collection declarations and source placeholder ownership.
        /// </summary>
        [TestCase(173u, 412u, 408u, 247u, "ThingDescriptionGroups", "<Group>",
            typeof(ThingDescriptionGroupsState),
            typeof(GroupCollectionState))]
        [TestCase(173u, 413u, 409u, 248u, "ThingModelGroups", "<Group>", typeof(ThingModelGroupsState),
            typeof(GroupCollectionState))]
        [TestCase(174u, 414u, 410u, 255u, "ThingDescriptions", "<Resource>", typeof(ThingDescriptionsState),
            typeof(ResourceCollectionState))]
        [TestCase(175u, 415u, 411u, 259u, "ThingModels", "<Resource>", typeof(ThingModelsState),
            typeof(ResourceCollectionState))]
        [Category("CTT-WOTC-MODEL-004")]
        public void CollectionsOwnQualifiedEntryDeclarations(
            uint ownerId, uint memberId, uint typeId, uint entryId, string name, string entryName, Type type,
            Type baseType)
        {
            var (context, wot, _, nodes) = LoadGeneratedModel();
            NodeState owner = nodes[new NodeId(ownerId, wot)];
            var children = new List<BaseInstanceState>();
            owner.GetChildren(context, children);
            BaseInstanceState collection = children.Single(child => child.NodeId == new NodeId(memberId, wot));

            Assert.That(collection.GetType(), Is.EqualTo(type));
            Assert.That(type.BaseType, Is.EqualTo(baseType));
            Assert.That(collection.BrowseName, Is.EqualTo(new QualifiedName(name, wot)));
            Assert.That(collection.TypeDefinitionId, Is.EqualTo(new NodeId(typeId, wot)));
            Assert.That(collection.ReferenceTypeId, Is.EqualTo(Ua.ReferenceTypeIds.Organizes));
            Assert.That(collection.ModellingRuleId, Is.EqualTo(Ua.ObjectIds.ModellingRule_Mandatory));
            Assert.That(children.Any(child => child.BrowseName.Name == entryName), Is.False);

            Dictionary<uint, XElement> source = SourceNodes();
            Assert.That(Attr(source[entryId], "BrowseName"), Is.EqualTo("1:" + entryName));
            Assert.That(Attr(source[entryId], "ParentNodeId"), Is.EqualTo(SourceId(typeId)));
            Assert.That(Refs(source[entryId], "HasModellingRule").Single(), Is.EqualTo("i=11508"));
            Assert.That(Refs(source[typeId], "Organizes"), Does.Contain(SourceId(entryId)));
            Assert.That(Refs(source[ownerId], "Organizes"), Does.Not.Contain(SourceId(entryId)));
        }

        /// <summary>
        /// Checks the exported root instance's collection keys before runtime provisioning can add entries.
        /// </summary>
        [TestCase(416u, 417u, "thingdescriptiongroups")]
        [TestCase(418u, 419u, "thingmodelgroups")]
        [Category("CTT-WOTC-MODEL-004")]
        public void RegistryCollectionKeysUseTheCloudBrowseNamespace(uint collection, uint property, string key)
        {
            var (context, wot, cloud, nodes) = LoadGeneratedModel();
            var children = new List<BaseInstanceState>();
            nodes[new NodeId(210, wot)].GetChildren(context, children);
            BaseInstanceState owner = children.Single(child => child.NodeId == new NodeId(collection, wot));
            children.Clear();
            owner.GetChildren(context, children);
            var name = (PropertyState<string>)children.Single(child => child.NodeId == new NodeId(property, wot));

            Assert.That(name.BrowseName, Is.EqualTo(new QualifiedName("CollectionName", cloud)));
            Assert.That(name.Value, Is.EqualTo(key));
        }

        /// <summary>
        /// Checks successor interface and concrete declarations without instantiating legacy templates.
        /// </summary>
        [TestCase(420u, 423u, 426u, "IWoTAsset2Type", "WoTAsset2Type", "ns=2;i=142")]
        [TestCase(427u, 429u, 431u, "IWoTAssetConfiguration2Type", "WoTAssetConfiguration2Type", "HasProperty")]
        public void SuccessorPlaceholdersBelongOnlyToConcreteTypes(
            uint interfaceId, uint concreteId, uint placeholderId, string interfaceName, string concreteName,
            string reference)
        {
            var (_, wot, _, nodes) = LoadGeneratedModel();
            var interfaceType = (BaseObjectTypeState)nodes[new NodeId(interfaceId, wot)];
            var concreteType = (BaseObjectTypeState)nodes[new NodeId(concreteId, wot)];
            Assert.That(interfaceType.BrowseName, Is.EqualTo(new QualifiedName(interfaceName, wot)));
            Assert.That(interfaceType.IsAbstract, Is.True);
            Assert.That(interfaceType.SuperTypeId, Is.EqualTo(Ua.ObjectTypeIds.BaseInterfaceType));
            Assert.That(concreteType.BrowseName, Is.EqualTo(new QualifiedName(concreteName, wot)));
            Assert.That(concreteType.IsAbstract, Is.False);
            Assert.That(concreteType.SuperTypeId, Is.EqualTo(Ua.ObjectTypeIds.BaseObjectType));

            Dictionary<uint, XElement> source = SourceNodes();
            Assert.That(Refs(source[concreteId], "HasInterface"), Is.EqualTo(new[] { SourceId(interfaceId) }));
            Assert.That(Refs(source[concreteId], reference), Does.Contain(SourceId(placeholderId)));
            Assert.That(Refs(source[placeholderId], "HasModellingRule").Single(), Is.EqualTo("i=11508"));
            Assert.That(source.Values.Where(e => (string?)e.Attribute("ParentNodeId") == SourceId(interfaceId))
                .SelectMany(e => Refs(e, "HasModellingRule")), Does.Not.Contain("i=11508"));
        }

        /// <summary>
        /// Checks generated field order, types, ranks, optionality and encoding identities against the exact model.
        /// </summary>
        [Test]
        [Category("CTT-WOTC-MODEL-003")]
        public void GeneratedStructureDefinitionsMatchTarget()
        {
            var (context, wot, cloud, nodes) = LoadGeneratedModel();
            Dictionary<uint, XElement> source = SourceNodes();
            XElement[] structures = [.. source.Values.Where(e => e.Name == s_nodes + "UADataType" &&
                e.Element(s_nodes + "Definition")!.Elements().Any(f => f.Attribute("DataType") != null))];
            Assert.That(structures, Has.Length.EqualTo(12));
            foreach (XElement structure in structures)
            {
                string name = Attr(structure, "BrowseName")[2..];
                uint id = ModelId(Attr(structure, "NodeId"));
                NodeState type = nodes[new NodeId(id, wot)];
                var attribute = new DataValue();
                ServiceResult result = type.ReadAttribute(context, Attributes.DataTypeDefinition, default, default,
                    ref attribute);
                Assert.That(ServiceResult.IsGood(result), Is.True, $"{name}: {result}");
                Assert.That(attribute.WrappedValue.TryGetValue(out ExtensionObject body), Is.True, name);
                Assert.That(body.TryGetValue(out StructureDefinition? definition), Is.True, name);
                var expected = structure.Element(s_nodes + "Definition")!.Elements().Select(f =>
                    (Attr(f, "Name"), RemapId(Attr(f, "DataType"), wot, cloud),
                        (int?)f.Attribute("ValueRank") ?? -1, (bool?)f.Attribute("IsOptional") ?? false));
                Assert.That(definition!.Fields.ToList().Select(f => (f.Name, f.DataType, f.ValueRank, f.IsOptional)),
                    Is.EqualTo(expected), name);

                var encodings = Refs(structure, "HasEncoding").Select(ModelId)
                    .ToDictionary(encoding => Attr(source[encoding], "BrowseName"));
                Assert.That(definition.DefaultEncodingId, Is.EqualTo(new NodeId(encodings["Default Binary"], wot)),
                    name);
                var references = new List<IReference>();
                type.GetReferences(context, references);
                Assert.That(references.Where(r => !r.IsInverse && r.ReferenceTypeId == Ua.ReferenceTypeIds.HasEncoding)
                    .Select(r => ExpandedNodeId.ToNodeId(r.TargetId, context.NamespaceUris)),
                    Is.EquivalentTo(encodings.Values.Select(encoding => new NodeId(encoding, wot))), name);
            }
            Assert.That((int)WoTDocumentKindEnum.ThingDescription, Is.Zero);
            Assert.That((int)WoTDocumentKindEnum.ThingModel, Is.EqualTo(1));
            Assert.That((int)WoTDocumentKindEnum.All, Is.EqualTo(2));
        }

        /// <summary>
        /// Checks generated scalar properties that changed from String to LocalizedText.
        /// </summary>
        [TestCase(177u, 283u, "ThingTitle")]
        [TestCase(178u, 286u, "ModelTitle")]
        [TestCase(179u, 290u, "Title")]
        [TestCase(182u, 306u, "Reason")]
        [TestCase(183u, 308u, "Reason")]
        public void ChangedPropertiesHaveLocalizedTextDataType(uint owner, uint id, string name)
        {
            var (context, wot, _, nodes) = LoadGeneratedModel();
            var children = new List<BaseInstanceState>();
            nodes[new NodeId(owner, wot)].GetChildren(context, children);
            var property = (BaseVariableState)children.Single(child => child.NodeId == new NodeId(id, wot));
            Assert.That(property.BrowseName, Is.EqualTo(new QualifiedName(name, wot)));
            Assert.That(property.DataType, Is.EqualTo(Ua.DataTypeIds.LocalizedText));
            Assert.That(property.ValueRank, Is.EqualTo(ValueRanks.Scalar));
        }

        /// <summary>
        /// Checks both validation reasons against independently serialized Binary and Compact JSON.
        /// </summary>
        [Test]
        public void ValidationReasonsUseLocalizedTextWireEncoding()
        {
            var time = new DateTime(2026, 9, 21, 1, 2, 3, DateTimeKind.Utc);
            var value = new WoTValidationOutcomeDataType
            {
                FormatValidated = true,
                FormatOutcome = WoTOutcomeEnum.Warning,
                FormatReason = new LocalizedText("fr", "format"),
                CompatibilityValidated = true,
                CompatibilityOutcome = WoTOutcomeEnum.Rejected,
                CompatibilityReason = LocalizedText.From("profile"),
                CompatibilityPolicy = "strict",
                ValidatedAt = new DateTimeUtc(time),
                VocabularyVersion = "1.1"
            };
            const string json = """
                {"FormatValidated":true,"FormatOutcome":2,"FormatReason":{"Locale":"fr","Text":"format"},
                 "CompatibilityValidated":true,"CompatibilityOutcome":4,"CompatibilityReason":{"Text":"profile"},
                 "CompatibilityPolicy":"strict","ValidatedAt":"2026-09-21T01:02:03Z","VocabularyVersion":"1.1"}
                """;
            CheckWire(value, 195, 219, json, writer =>
            {
                writer.Write(true);
                writer.Write(2);
                writer.Write((byte)3);
                WriteString(writer, "fr");
                WriteString(writer, "format");
                writer.Write(true);
                writer.Write(4);
                writer.Write((byte)2);
                WriteString(writer, "profile");
                WriteString(writer, "strict");
                writer.Write(time.ToFileTimeUtc());
                WriteString(writer, "1.1");
            }, decoded =>
            {
                Assert.That(decoded.FormatReason, Is.EqualTo(new LocalizedText("fr", "format")));
                Assert.That(decoded.CompatibilityReason, Is.EqualTo(LocalizedText.From("profile")));
            });
        }

        /// <summary>
        /// Checks the binding title's Binary, Compact JSON and XML body, including a null title.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void BindingTitleUsesLocalizedTextWireEncoding(bool hasTitle)
        {
            LocalizedText title = hasTitle ? new LocalizedText("en-US", "binding") : LocalizedText.Null;
            var value = new WoTBindingCapabilityDataType
            {
                BindingUri = "urn:fixture:binding",
                Title = title,
                ProfileVersion = "1.1",
                DraftMaturity = "RC2",
                Capabilities = [WoTBindingCapabilityEnum.ObserveProperty],
                ContentTypes = ["application/json"]
            };
            const string tail = """
                "ProfileVersion":"1.1","DraftMaturity":"RC2","Capabilities":[2],"ContentTypes":["application/json"]}
                """;
            string json = """{"BindingUri":"urn:fixture:binding",""" +
                (hasTitle ? """
                "Title":{"Locale":"en-US","Text":"binding"},
                """ : string.Empty) + tail;
            CheckWire(value, 196, 221, json, writer =>
            {
                WriteString(writer, "urn:fixture:binding");
                writer.Write(hasTitle ? (byte)3 : (byte)0);
                if (hasTitle)
                {
                    WriteString(writer, "en-US");
                    WriteString(writer, "binding");
                }
                WriteString(writer, "1.1");
                WriteString(writer, "RC2");
                writer.Write(1);
                writer.Write(2);
                writer.Write(1);
                WriteString(writer, "application/json");
            }, decoded => Assert.That(decoded.Title, Is.EqualTo(title)));
            if (hasTitle)
            {
                CheckBindingXml(value);
            }
        }

        /// <summary>
        /// Checks the terminal result Message, including UTF-8 bytes after preceding nondefault fields.
        /// </summary>
        [Test]
        public void LoadResultMessageUsesLocalizedTextWireEncoding()
        {
            const string message = "Charg\u00e9";
            var value = new WoTResourceLoadResultDataType
            {
                Xid = "/fixture",
                GroupId = "g",
                ResourceId = "r",
                VersionId = "v",
                Kind = WoTDocumentKindEnum.ThingModel,
                Outcome = WoTOutcomeEnum.Warning,
                Phase = WoTPhaseEnum.Projection,
                LoadState = WoTLoadStateEnum.Active,
                Generation = 17,
                MaterializedNodeCount = 23,
                RootNodeId = new NodeId(42),
                ContentDigest = ByteString.From(new byte[] { 0x81, 0x02 }),
                Message = new LocalizedText("fr", message)
            };
            const string json = """
                {"Xid":"/fixture","GroupId":"g","ResourceId":"r","VersionId":"v","Kind":1,"Outcome":2,"Phase":5,
                 "LoadState":3,"Generation":17,"MaterializedNodeCount":23,"RootNodeId":"i=42","ContentDigest":"gQI=",
                 "Message":{"Locale":"fr","Text":"Charg\u00e9"}}
                """;
            CheckWire(value, 199, 227, json, writer =>
            {
                WriteString(writer, "/fixture");
                WriteString(writer, "g");
                WriteString(writer, "r");
                WriteString(writer, "v");
                writer.Write(1);
                writer.Write(2);
                writer.Write(5);
                writer.Write(3);
                writer.Write(17u);
                writer.Write(23u);
                writer.Write((byte)0);
                writer.Write((byte)42);
                writer.Write(2);
                writer.Write((byte)0x81);
                writer.Write((byte)0x02);
                writer.Write((byte)3);
                WriteString(writer, "fr");
                WriteString(writer, message);
            }, decoded => Assert.That(decoded.Message, Is.EqualTo(new LocalizedText("fr", message))));
        }

        private static (SystemContext Context, ushort WotIndex, ushort CloudIndex, Dictionary<NodeId, NodeState> Nodes)
            LoadGeneratedModel()
        {
            var factory = EncodeableFactory.Create();
            factory.Builder.AddOpcUaWotCon().Commit();
            var context = new SystemContext(new ProbeTelemetry())
            {
                NamespaceUris = new NamespaceTable(),
                EncodeableFactory = factory
            };
            context.NamespaceUris.Append("urn:fixture:padding");
            ushort wot = context.NamespaceUris.GetIndexOrAppend(k_wot);
            ushort cloud = context.NamespaceUris.GetIndexOrAppend(k_cloud);
            return (context, wot, cloud, new NodeStateCollection().AddOpcUaWotCon(context).ToDictionary(n => n.NodeId));
        }

        private static Dictionary<uint, XElement> SourceNodes()
        {
            return XElement.Load(Input("Opc.Ua.WoTCon.NodeSet2.xml")).Elements()
                .Where(e => e.Attribute("NodeId") != null).ToDictionary(e => ModelId(Attr(e, "NodeId")));
        }

        private static IEnumerable<(string Symbol, uint Id, string Class)> ReadAllocation(string file)
        {
            return File.ReadLines(Input(file)).Select(line => line.Split(','))
                .Select(row => (row[0], uint.Parse(row[1], CultureInfo.InvariantCulture), row[2]));
        }

        private static IEnumerable<string> Refs(XElement node, string referenceType)
        {
            return node.Element(s_nodes + "References")!.Elements()
                .Where(r => Attr(r, "ReferenceType") == referenceType && (bool?)r.Attribute("IsForward") != false)
                .Select(r => r.Value);
        }

        private static string Attr(XElement node, string name)
        {
            return (string?)node.Attribute(name) ?? throw new InvalidDataException($"Missing {name} on {node.Name}.");
        }

        private static string Input(string file)
        {
            return Path.Combine(TestContext.CurrentContext.TestDirectory, file);
        }

        private static NodeId RemapId(string id, ushort wot, ushort cloud)
        {
            NodeId parsed = NodeId.Parse(id);
            return parsed.NamespaceIndex switch
            {
                1 => parsed.WithNamespaceIndex(cloud),
                2 => parsed.WithNamespaceIndex(wot),
                _ => parsed
            };
        }

        private static string SourceId(uint id)
        {
            return "ns=2;i=" + id.ToString(CultureInfo.InvariantCulture);
        }

        private static uint ModelId(string id)
        {
            Assert.That(id, Does.StartWith("ns=2;i="));
            return uint.Parse(id[7..], CultureInfo.InvariantCulture);
        }

        private static void CheckWire<T>(
            T value, uint dataType, uint binaryId, string json, Action<BinaryWriter> write,
            Action<T> check) where T : IEncodeable, new()
        {
            var factory = EncodeableFactory.Create();
            factory.Builder.AddOpcUaWotCon().Commit();
            var context = new ServiceMessageContext(new ProbeTelemetry(), factory);
            context.NamespaceUris.Append("urn:fixture:one");
            context.NamespaceUris.Append("urn:fixture:two");
            ushort index = context.NamespaceUris.GetIndexOrAppend(k_wot);
            Assert.That(value.TypeId, Is.EqualTo(new ExpandedNodeId(dataType, k_wot)));
            Assert.That(value.BinaryEncodingId, Is.EqualTo(new ExpandedNodeId(binaryId, k_wot)));
            Assert.That(value.XmlEncodingId.IsNull, Is.True);

            byte[] binary = Body(write);
            byte[] envelope = Body(writer =>
            {
                writer.Write((byte)1);
                writer.Write((byte)index);
                writer.Write((ushort)binaryId);
                writer.Write((byte)1);
                writer.Write(binary.Length);
                writer.Write(binary);
            });
            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteExtensionObject(null, new ExtensionObject(value));
                Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(envelope));
            }
            using (var decoder = new BinaryDecoder(envelope, context))
            {
                Assert.That(decoder.ReadExtensionObject(null).TryGetValue(out T? decoded), Is.True);
                Assert.That(value.IsEqual(decoded!), Is.True);
                check(decoded!);
                Assert.That(decoder.Position, Is.EqualTo(envelope.Length));
            }
            using (var encoder = new JsonEncoder(context, JsonEncoderOptions.Compact))
            {
                value.Encode(encoder);
                string encoded = encoder.CloseAndReturnText();
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(encoded), JsonNode.Parse(json)), Is.True, encoded);
            }
            using (var decoder = new JsonDecoder(json, context))
            {
                var decoded = new T();
                decoded.Decode(decoder);
                Assert.That(value.IsEqual(decoded), Is.True);
                check(decoded);
            }
        }

        private static byte[] Body(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            write(writer);
            writer.Flush();
            return stream.ToArray();
        }

        private static void WriteString(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static void CheckBindingXml(WoTBindingCapabilityDataType value)
        {
            XElement expected = XElement.Parse("""
                <WoTBindingCapabilityDataType xmlns="http://opcfoundation.org/UA/WoT-Con/"
                    xmlns:ua="http://opcfoundation.org/UA/2008/02/Types.xsd">
                  <BindingUri>urn:fixture:binding</BindingUri>
                  <Title><ua:Locale>en-US</ua:Locale><ua:Text>binding</ua:Text></Title>
                  <ProfileVersion>1.1</ProfileVersion>
                  <DraftMaturity>RC2</DraftMaturity>
                  <Capabilities><WoTBindingCapabilityEnum>ObserveProperty_2</WoTBindingCapabilityEnum></Capabilities>
                  <ContentTypes><ua:String>application/json</ua:String></ContentTypes>
                </WoTBindingCapabilityDataType>
                """);
            IServiceMessageContext context = ServiceMessageContext.Create(new ProbeTelemetry());
            var buffer = new StringBuilder();
            using (var writer = XmlWriter.Create(buffer))
            using (var encoder = new XmlEncoder(new XmlQualifiedName(expected.Name.LocalName, k_wot), writer, context))
            {
                value.Encode(encoder);
                encoder.Close();
            }
            XElement actual = XElement.Parse(buffer.ToString());
            Assert.That(ElementsAndLeaves(actual), Is.EqualTo(ElementsAndLeaves(expected)));

            using XmlReader reader = expected.CreateReader();
            using var decoder = new XmlDecoder(null, reader, context);
            var decoded = new WoTBindingCapabilityDataType();
            decoded.Decode(decoder);
            Assert.That(decoded.Title, Is.EqualTo(new LocalizedText("en-US", "binding")));
            Assert.That(value.IsEqual(decoded), Is.True);
        }

        private static IEnumerable<(XName Name, string? Leaf)> ElementsAndLeaves(XElement root)
        {
            return root.DescendantsAndSelf().Select(e => (e.Name, e.HasElements ? null : e.Value));
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);

        private const string k_wot = "http://opcfoundation.org/UA/WoT-Con/";
        private const string k_cloud = "http://opcfoundation.org/UA/xRegistry/";
        private static readonly XNamespace s_nodes = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
    }
}
