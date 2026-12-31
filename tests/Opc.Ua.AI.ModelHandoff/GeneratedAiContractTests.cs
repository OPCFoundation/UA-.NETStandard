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

namespace Opc.Ua.AI.ModelHandoff
{
    /// <summary>
    /// Checks the SDK's generated declarations and independent wire encodings.
    /// </summary>
    [TestFixture]
    public sealed partial class GeneratedAiContractTests
    {
        /// <summary>
        /// Checks the generated hierarchy where AI directly extends Cloud declarations.
        /// </summary>
        [TestCase(typeof(ModelRegistryState), typeof(RegistryState), false)]
        [TestCase(typeof(ModelPublisherState), typeof(GroupState), false)]
        [TestCase(typeof(AiResourceState), typeof(ResourceState), true)]
        [TestCase(typeof(ModelVersionsState), typeof(ResourceVersionsState), false)]
        [TestCase(typeof(DatasetVersionsState), typeof(ResourceVersionsState), false)]
        [TestCase(typeof(ModelPublisherCollectionState), typeof(GroupCollectionState), false)]
        [TestCase(typeof(AiResourceCollectionState), typeof(ResourceCollectionState), false)]
        [Category("CTT-AiModelManagement-01")]
        public void GeneratedTypesUseExactCloudBaseTypes(Type type, Type baseType, bool abstractInNodeSet)
        {
            string browseName = type.Name[..^"State".Length] + "Type";
            XElement node = ReadNodeSet().Elements(s_nodes + "UAObjectType")
                .Single(x => Attr(x, "BrowseName") == "2:" + browseName);
            Assert.That(type.BaseType, Is.EqualTo(baseType));
            Assert.That((bool?)node.Attribute("IsAbstract") ?? false, Is.EqualTo(abstractInNodeSet));
        }

        /// <summary>
        /// Verifies the input and output metadata of every generated AI method declaration.
        /// </summary>
        [Test]
        [Category("CTT-AiModelManagement-03")]
        public void GeneratedMethodArgumentsMatchTheSourceDeclarations()
        {
            XElement model = ReadNodeSet();
            var namespaceUris = new NamespaceTable();
            namespaceUris.GetIndexOrAppend("urn:probe:padding");
            ushort aiIndex = namespaceUris.GetIndexOrAppend(k_aiUri);
            namespaceUris.GetIndexOrAppend(k_cloudUri);
            var context = new SystemContext(new ProbeTelemetry()) { NamespaceUris = namespaceUris };
            var ownerNodes = new NodeStateCollection().AddOpcUaAI(context)
                .OfType<BaseObjectTypeState>().ToDictionary(n => n.NodeId);
            ILookup<string?, XElement> properties = model.Elements(s_nodes + "UAVariable")
                .ToLookup(n => (string?)n.Attribute("ParentNodeId"));
            foreach (IGrouping<string, XElement> methods in model.Elements(s_nodes + "UAMethod")
                .GroupBy(n => Attr(n, "ParentNodeId")))
            {
                BaseObjectTypeState owner = ownerNodes[new NodeId(AiId(methods.Key), aiIndex)];
                var children = new List<BaseInstanceState>();
                owner.GetChildren(context, children);
                foreach (XElement method in methods)
                {
                    string name = Attr(method, "BrowseName")[2..];
                    MethodState state = children.OfType<MethodState>().Single(m => m.BrowseName.Name == name);
                    string label = $"{owner.BrowseName.Name}.{name}";
                    Assert.That(state.NodeId, Is.EqualTo(new NodeId(AiId(Attr(method, "NodeId")), aiIndex)), label);
                    Assert.That(state.BrowseName.NamespaceIndex, Is.EqualTo(aiIndex), label);
                    var declarations = properties[Attr(method, "NodeId")].ToDictionary(n => Attr(n, "BrowseName"));
                    CheckArguments(declarations, "InputArguments", state.InputArguments, aiIndex, label);
                    CheckArguments(declarations, "OutputArguments", state.OutputArguments, aiIndex, label);
                }
            }
        }

        /// <summary>
        /// Checks the snapshot against independent Binary, Compact JSON and XML body vectors.
        /// </summary>
        [TestCase(2, false)]
        [TestCase(3, true)]
        [Category("CTT-AiModelManagement-DataTypes-03")]
        public void IdentitySnapshotMatchesIndependentWireVectors(int aiIndex, bool hasDigest)
        {
            ByteString digest = hasDigest ? ByteString.From(new byte[] { 0x81, 0x02 }) : ByteString.Empty;
            var value = new ModelIdentitySnapshotDataType
            {
                ModelId = "example",
                Version = "001a",
                Digest = digest,
                DigestAlgorithm = hasDigest ? "sha-256" : string.Empty,
                DigestProvenance = hasDigest ? DigestProvenanceEnum.VerifiedOnStage : DigestProvenanceEnum.NotAvailable
            };
            byte[] binary = Body(writer =>
            {
                WriteString(writer, "example");
                WriteString(writer, "001a");
                writer.Write(hasDigest ? 2 : 0);
                if (hasDigest)
                {
                    writer.Write((byte)0x81);
                    writer.Write((byte)0x02);
                }
                WriteString(writer, hasDigest ? "sha-256" : string.Empty);
                writer.Write(hasDigest ? 3 : 0);
            });
            string json = hasDigest
                ? """
                  {"ModelId":"example","Version":"001a","Digest":"gQI=",
                   "DigestAlgorithm":"sha-256","DigestProvenance":3}
                  """
                : """{"ModelId":"example","Version":"001a","Digest":"","DigestAlgorithm":"","DigestProvenance":0}""";
            IEncodeableFactory factory = EncodeableFactory.Create();
            factory.Builder.AddEncodeableType(ModelIdentitySnapshotDataTypeActivator.Instance).Commit();
            var context = new ServiceMessageContext(new ProbeTelemetry(), factory);
            while (context.NamespaceUris.Count < aiIndex)
            {
                context.NamespaceUris.Append("urn:probe:" + context.NamespaceUris.Count);
            }
            Assert.That(context.NamespaceUris.Append(k_aiUri), Is.EqualTo(aiIndex));

            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteExtensionObject(null, new ExtensionObject(value));
                byte[] expected = Body(writer =>
                {
                    writer.Write((byte)1);
                    writer.Write((byte)aiIndex);
                    writer.Write((ushort)48);
                    writer.Write((byte)1);
                    writer.Write(binary.Length);
                    writer.Write(binary);
                });
                Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(expected));
                using var decoder = new BinaryDecoder(expected, context);
                bool decodedBody = decoder.ReadExtensionObject(null)
                    .TryGetValue(out ModelIdentitySnapshotDataType? decoded);
                Assert.That(decodedBody, Is.True);
                CheckIdentity(decoded!, value);
                Assert.That(decoder.Position, Is.EqualTo(expected.Length));
            }

            using (var encoder = new JsonEncoder(context, JsonEncoderOptions.Compact))
            {
                value.Encode(encoder);
                string encoded = encoder.CloseAndReturnText();
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(encoded), JsonNode.Parse(json)), Is.True, encoded);
            }
            using (var decoder = new JsonDecoder(json, context))
            {
                var decoded = new ModelIdentitySnapshotDataType();
                decoded.Decode(decoder);
                CheckIdentity(decoded, value);
            }
            if (hasDigest)
            {
                CheckXmlIdentity(value, context);
            }
        }

        private static XElement ReadNodeSet()
        {
            return XElement.Load(
                Path.Combine(TestContext.CurrentContext.TestDirectory, "Models", "Opc.Ua.AI.NodeSet2.xml"));
        }

        private static string Attr(XElement node, XName name)
        {
            return (string?)node.Attribute(name) ?? throw new InvalidDataException($"Missing {name} on {node.Name}.");
        }

        private static uint AiId(string text)
        {
            Assert.That(text, Does.StartWith("ns=2;i="));
            return uint.Parse(text[7..], CultureInfo.InvariantCulture);
        }

        private static void CheckArguments(
            Dictionary<string, XElement> declarations,
            string direction,
            PropertyState<ArrayOf<Argument>>? actual,
            ushort aiIndex,
            string method)
        {
            string label = $"{method}.{direction}";
            if (!declarations.TryGetValue(direction, out XElement? declaration))
            {
                Assert.That(actual, Is.Null, label);
                return;
            }

            (string Value, NodeId, int, uint[])[] expected = declaration.Descendants(s_uaTypes + "Argument").Select(a =>
            {
                string dataType = a.Element(s_uaTypes + "DataType")!.Element(s_uaTypes + "Identifier")!.Value;
                return (a.Element(s_uaTypes + "Name")!.Value, ParseModelNodeId(dataType, aiIndex),
                    (int)a.Element(s_uaTypes + "ValueRank")!,
                    a.Element(s_uaTypes + "ArrayDimensions")!.Elements().Select(n => (uint)n).ToArray());
            }).ToArray();

            Assert.That(actual, Is.Not.Null, label);
            Argument[] arguments = actual!.Value.ToArray() ?? throw new InvalidDataException(label);
            Assert.That(arguments, Has.Length.EqualTo(expected.Length), label);
            for (int i = 0; i < arguments.Length; i++)
            {
                Argument argument = arguments[i];
                (string name, NodeId dataType, int rank, uint[] dimensions) = expected[i];
                Assert.That((argument.Name, argument.DataType, argument.ValueRank),
                    Is.EqualTo((name, dataType, rank)), label);
                Assert.That(argument.ArrayDimensions.Span.ToArray(), Is.EqualTo(dimensions), label);
            }
        }

        private static NodeId ParseModelNodeId(string text, ushort aiIndex)
        {
            return text.StartsWith("ns=2;", StringComparison.Ordinal)
                ? new NodeId(AiId(text), aiIndex)
                : NodeId.Parse(text);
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

        private static void CheckIdentity(ModelIdentitySnapshotDataType decoded, ModelIdentitySnapshotDataType expected)
        {
            Assert.That(decoded.ModelId, Is.EqualTo(expected.ModelId));
            Assert.That(decoded.Version, Is.EqualTo(expected.Version));
            Assert.That(decoded.Digest, Is.EqualTo(expected.Digest));
            Assert.That(decoded.DigestAlgorithm, Is.EqualTo(expected.DigestAlgorithm));
            Assert.That(decoded.DigestProvenance, Is.EqualTo(expected.DigestProvenance));
        }

        private static void CheckXmlIdentity(ModelIdentitySnapshotDataType value, IServiceMessageContext context)
        {
            XNamespace ns = k_aiUri;
            var expected = new XElement(ns + "ModelIdentitySnapshotDataType",
                new XElement(ns + "ModelId", "example"),
                new XElement(ns + "Version", "001a"),
                new XElement(ns + "Digest", "gQI="),
                new XElement(ns + "DigestAlgorithm", "sha-256"),
                new XElement(ns + "DigestProvenance", "VerifiedOnStage_3"));
            var text = new StringBuilder();
            using (var writer = XmlWriter.Create(text))
            using (var encoder = new XmlEncoder(
                new XmlQualifiedName(expected.Name.LocalName, k_aiUri), writer, context))
            {
                value.Encode(encoder);
                encoder.Close();
            }

            var result = XElement.Parse(text.ToString());
            Assert.That(result.Name, Is.EqualTo(expected.Name));
            Assert.That(result.Elements().Select(e => (e.Name, e.Value)),
                Is.EqualTo(expected.Elements().Select(e => (e.Name, e.Value))));

            using XmlReader reader = expected.CreateReader();
            using var decoder = new XmlDecoder(null, reader, context);
            var decoded = new ModelIdentitySnapshotDataType();
            decoded.Decode(decoder);
            CheckIdentity(decoded, value);
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);

        private const string k_aiUri = "http://opcfoundation.org/UA/AI/";
        private const string k_cloudUri = "http://opcfoundation.org/UA/xRegistry/";
        private static readonly XNamespace s_nodes = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
        private static readonly XNamespace s_uaTypes = "http://opcfoundation.org/UA/2008/02/Types.xsd";
    }
}
