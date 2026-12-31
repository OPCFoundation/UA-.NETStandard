// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Tests;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Verifies the pinned Perception model and generated declarations.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class PerceptionModelTests
    {
        /// <summary>
        /// Ensures all four model inputs retain the bytes from the approved revision.
        /// </summary>
        [TestCase("NodeSet2.xml", "D35D111DF42896FF6C23E7B11BADAEF3058C8A755985FAF750422D18202DF69D")]
        [TestCase("NodeIds.csv", "066A4E3B2C48253B040E89F7E4937B26001B7EC7554D57CBA766DBA26AEE49C6")]
        [TestCase("Types.bsd", "1353D8893BC2D6B20C513F01DC8DBBDBCE9840E4B11D9CB252415B50F286C091")]
        [TestCase("Types.xsd", "55D09E9FD6A92D65383469E0E8FD0B1277FCCBD6E810D7F4023F365ABBC81A32")]
        public void ModelArtifactsMatchPinnedBytes(string suffix, string expectedHash)
        {
            using var sha256 = SHA256.Create();
            using FileStream stream = File.OpenRead(ArtifactPath(suffix));
            Assert.That(CoreUtils.ToHexString(sha256.ComputeHash(stream)), Is.EqualTo(expectedHash));
        }

        /// <summary>
        /// CTT-Vision-01: loads the exact allocations, classes and qualified names at different namespace indexes.
        /// </summary>
        [TestCase(1)]
        [TestCase(8)]
        public void GeneratedAddressSpaceMatchesPinnedAllocations(int precedingNamespaces)
        {
            SystemContext context = LoadModel(precedingNamespaces, out Dictionary<NodeId, NodeState> nodes);
            XElement model = ReadNodeSet();
            XElement[] declarations = [.. model.Elements().Where(node => node.Attribute("NodeId") != null)];
            string[][] allocations = [.. File.ReadLines(ArtifactPath("NodeIds.csv")).Select(line => line.Split(','))];
            Assert.That(allocations, Has.Length.EqualTo(272));
            Assert.That(nodes.Keys.Where(id => id.TryGetValue(out uint _)), Is.EquivalentTo(declarations.Select(node =>
                Resolve(context, (string)node.Attribute("NodeId")!))));
            foreach (string[] allocation in allocations)
            {
                var id = new ExpandedNodeId(uint.Parse(allocation[1], CultureInfo.InvariantCulture), k_modelUri);
                NodeState node = nodes[ExpandedNodeId.ToNodeId(id, context.NamespaceUris)];
                Assert.That(node.NodeClass.ToString(), Is.EqualTo(allocation[2]), allocation[0]);
            }
            XNamespace ns = model.Name.Namespace;
            var aliases = model.Element(ns + "Aliases")!.Elements()
                .ToDictionary(alias => (string)alias.Attribute("Alias")!, alias => alias.Value, StringComparer.Ordinal);
            foreach (XElement declaration in declarations)
            {
                string identifier = (string)declaration.Attribute("NodeId")!;
                string browseName = (string)declaration.Attribute("BrowseName")!;
                QualifiedName qualified = browseName.StartsWith("1:", StringComparison.Ordinal)
                    ? new QualifiedName(browseName[2..], (ushort)context.NamespaceUris.GetIndex(k_modelUri))
                    : new QualifiedName(browseName);
                NodeState node = nodes[Resolve(context, identifier)];
                Assert.That(node.BrowseName, Is.EqualTo(qualified), identifier);
                string[] categories = [.. declaration.Elements(ns + "Category").Select(element => element.Value)];
                if (categories.Length != 0)
                {
                    Assert.That(node.Categories, Is.EquivalentTo(categories), identifier);
                }

                if (node is BaseTypeState type)
                {
                    Assert.That(type.IsAbstract, Is.EqualTo((bool?)declaration.Attribute("IsAbstract") ?? false));
                    Assert.That(type.SuperTypeId, Is.EqualTo(ReferenceTarget(declaration, "HasSubtype")), identifier);
                }
                if (node is ReferenceTypeState reference)
                {
                    Assert.That(
                        reference.InverseName.Text,
                        Is.EqualTo((string?)declaration.Element(ns + "InverseName")));
                    Assert.That(reference.Symmetric, Is.EqualTo((bool?)declaration.Attribute("Symmetric") ?? false));
                }
                if (node is BaseInstanceState instance)
                {
                    Assert.That(instance.ModellingRuleId, Is.EqualTo(ReferenceTarget(declaration, "HasModellingRule")),
                        identifier);
                }
                if (node is BaseVariableState variable && (string?)declaration.Attribute("DataType") is string dataType)
                {
                    Assert.That(variable.DataType, Is.EqualTo(ResolveAlias(dataType)), identifier);
                    Assert.That(variable.ValueRank,
                        Is.EqualTo((int?)declaration.Attribute("ValueRank") ?? ValueRanks.Scalar), identifier);
                }
            }

            XElement entry = model.Element(model.Name.Namespace + "Models")!.Elements().Single();
            Assert.That((string?)entry.Attribute("ModelVersion"), Is.EqualTo("0.5.0"));
            XElement requiredModel = entry.Elements().Single();
            Assert.That((string?)requiredModel.Attribute("ModelUri"), Is.EqualTo(Opc.Ua.Namespaces.OpcUa));
            Assert.That((string?)requiredModel.Attribute("Version"), Is.EqualTo("1.05.04"));

            NodeId ReferenceTarget(XElement node, string referenceType)
            {
                string? value = (string?)node.Element(ns + "References")?.Elements(ns + "Reference")
                    .SingleOrDefault(reference => (string?)reference.Attribute("ReferenceType") == referenceType);
                return value == null ? NodeId.Null : ResolveAlias(value);
            }

            NodeId ResolveAlias(string value) =>
                Resolve(context, aliases.TryGetValue(value, out string? id) ? id : value);
        }

        /// <summary>
        /// CTT-Vision-DataTypes-01: verifies every generated structure field against the NodeSet definition.
        /// </summary>
        [Test]
        public void GeneratedStructureDefinitionsMatchPinnedFieldOrderAndTypes()
        {
            SystemContext context = LoadModel(3, out Dictionary<NodeId, NodeState> nodes);
            XElement model = ReadNodeSet();
            XNamespace ns = model.Name.Namespace;
            foreach (XElement declaration in model.Elements(ns + "UADataType")
                .Where(declaration =>
                    declaration.Element(ns + "Definition")?.Element(ns + "Field")?.Attribute("DataType") != null))
            {
                string id = (string)declaration.Attribute("NodeId")!;
                var state = (DataTypeState)nodes[Resolve(context, id)];
                var value = new DataValue();
                ServiceResult read = state.ReadAttribute(
                    context, Attributes.DataTypeDefinition, default, default, ref value);
                Assert.That(ServiceResult.IsGood(read), Is.True, id);
                Assert.That(value.WrappedValue.TryGetValue(out ExtensionObject body), Is.True, id);
                Assert.That(body.TryGetValue(out StructureDefinition? definition), Is.True, id);
                XElement[] fields = [.. declaration.Element(ns + "Definition")!.Elements(ns + "Field")];
                StructureDefinition structure = definition!;
                XElement encodingReference = declaration.Element(ns + "References")!.Elements(ns + "Reference")
                    .Single(reference => (string?)reference.Attribute("ReferenceType") == "HasEncoding");
                NodeId encodingId = Resolve(context, encodingReference.Value);
                Assert.That(state.SuperTypeId, Is.EqualTo(DataTypeIds.Structure), id);
                Assert.That(structure.BaseDataType, Is.EqualTo(DataTypeIds.Structure), id);
                Assert.That(structure.DefaultEncodingId, Is.EqualTo(encodingId), id);
                Assert.That(nodes[encodingId].BrowseName, Is.EqualTo(new QualifiedName("Default Binary")), id);
                Assert.That(structure.Fields.Count, Is.EqualTo(fields.Length), id);
                for (int i = 0; i < fields.Length; i++)
                {
                    StructureField field = structure.Fields[i];
                    Assert.Multiple(() =>
                    {
                        Assert.That(field.Name, Is.EqualTo((string?)fields[i].Attribute("Name")), id);
                        Assert.That(field.DataType,
                            Is.EqualTo(Resolve(context, (string)fields[i].Attribute("DataType")!)), field.Name);
                        Assert.That(field.ValueRank,
                            Is.EqualTo((int?)fields[i].Attribute("ValueRank") ?? ValueRanks.Scalar), field.Name);
                    });
                }
            }
        }

        /// <summary>
        /// CTT-Vision-DataTypes-02: the generated model keeps each enumeration literal and numeric value.
        /// </summary>
        [Test]
        public void GeneratedEnumerationDefinitionsMatchPinnedLiterals()
        {
            SystemContext context = LoadModel(2, out Dictionary<NodeId, NodeState> nodes);
            XElement model = ReadNodeSet();
            XNamespace ns = model.Name.Namespace;
            foreach (XElement declaration in model.Elements(ns + "UADataType"))
            {
                XElement[] fields = [.. declaration.Element(ns + "Definition")!.Elements(ns + "Field")];
                if (fields[0].Attribute("Value") == null)
                {
                    continue;
                }
                string id = (string)declaration.Attribute("NodeId")!;
                var state = (DataTypeState)nodes[Resolve(context, id)];
                Assert.That(state.DataTypeDefinition.TryGetValue(out EnumDefinition? definition), Is.True, id);
                Assert.That(definition!.Fields.Count, Is.EqualTo(fields.Length), id);
                for (int i = 0; i < fields.Length; i++)
                {
                    Assert.That(definition.Fields[i].Name, Is.EqualTo((string?)fields[i].Attribute("Name")), id);
                    Assert.That(definition.Fields[i].Value, Is.EqualTo((long)fields[i].Attribute("Value")!), id);
                }
            }
        }

        /// <summary>
        /// Verifies the published positional signatures, including the typed reconciliation output.
        /// </summary>
        [Test]
        public void GeneratedMethodsMatchPinnedArgumentTables()
        {
            SystemContext context = LoadModel(5, out Dictionary<NodeId, NodeState> nodes);
            XElement model = ReadNodeSet();
            XNamespace ns = model.Name.Namespace;
            XNamespace types = Opc.Ua.Namespaces.OpcUaXsd;
            int signatures = 0;
            foreach (XElement declaration in model.Elements(ns + "UAVariable"))
            {
                string? name = (string?)declaration.Attribute("BrowseName");
                if (name is not ("InputArguments" or "OutputArguments"))
                {
                    continue;
                }
                signatures++;
                var method = (MethodState)nodes[Resolve(context, (string)declaration.Attribute("ParentNodeId")!)];
                ArrayOf<Argument> generated = (name == "InputArguments"
                    ? method.InputArguments
                    : method.OutputArguments)!.Value;
                XElement[] table = [.. declaration.Descendants(types + "Argument")];
                Assert.That(generated.Count, Is.EqualTo(table.Length), method.BrowseName.ToString());
                for (int i = 0; i < table.Length; i++)
                {
                    Argument argument = generated[i];
                    XElement row = table[i];
                    Assert.Multiple(() =>
                    {
                        Assert.That(argument.Name, Is.EqualTo((string?)row.Element(types + "Name")));
                        Assert.That(argument.ValueRank, Is.EqualTo((int)row.Element(types + "ValueRank")!));
                        Assert.That(argument.DataType, Is.EqualTo(Resolve(context,
                            (string)row.Element(types + "DataType")!.Element(types + "Identifier")!)));
                    });
                }
            }
            Assert.That(signatures, Is.EqualTo(14));
        }

        /// <summary>
        /// CTT-Vision-Events-01: verifies both generated concrete event states inherit the acquisition clock.
        /// </summary>
        [Test]
        public void ConcreteEventsInheritMandatoryAcquisitionClock()
        {
            SystemContext context = LoadModel(4, out Dictionary<NodeId, NodeState> nodes);
            NodeId visionEventId =
                ExpandedNodeId.ToNodeId(Perception.ObjectTypeIds.VisionEventType, context.NamespaceUris);
            var vision = (BaseTypeState)nodes[visionEventId];
            Assert.That(vision.IsAbstract, Is.True);
            Assert.That(vision.SuperTypeId, Is.EqualTo(ObjectTypeIds.BaseEventType));
            NodeId acquisitionId = ExpandedNodeId.ToNodeId(
                Perception.VariableIds.VisionEventType_AcquisitionTime, context.NamespaceUris);
            var acquisition = (BaseVariableState)nodes[acquisitionId];
            Assert.That(acquisition.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasProperty));
            Assert.That(acquisition.ModellingRuleId, Is.EqualTo(ObjectIds.ModellingRule_Mandatory));
            Assert.That(acquisition.DataType, Is.EqualTo(DataTypeIds.UtcTime));
            Assert.That(acquisition.ValueRank, Is.EqualTo(ValueRanks.Scalar));

            ObjectDetectedEventState detection = context.CreateInstanceOfObjectDetectedEventType();
            InspectionCompletedEventState inspection = context.CreateInstanceOfInspectionCompletedEventType();
            VisionEventState[] events = [detection, inspection];
            foreach (VisionEventState instance in events)
            {
                Assert.That(((BaseTypeState)nodes[instance.TypeDefinitionId]).SuperTypeId, Is.EqualTo(visionEventId));
                Assert.That(instance.ResultId, Is.Not.Null);
                Assert.That(instance.Sensor, Is.Not.Null);
                Assert.That(instance.GroundTruth, Is.Not.Null);
                Assert.That(instance.AcquisitionTime, Is.Not.Null);
                Assert.That(instance.Time, Is.Not.SameAs(instance.AcquisitionTime));
            }
            Assert.That(detection.Detection, Is.Not.Null);
            Assert.That(detection.ClassLabel, Is.Not.Null);
            Assert.That(detection.DetectionConfidence, Is.Not.Null);
            Assert.That(inspection.Evaluation, Is.Not.Null);
        }

        /// <summary>
        /// CTT-VIS-Feedback-16 declaration shape: the reconciliation type carries typed downstream measurements.
        /// </summary>
        [Test]
        public void ReconciliationFactoryCreatesTypedMandatoryMembers()
        {
            SystemContext context = LoadModel(6, out _);
            VisionReconciliationState reconciliation = context.CreateInstanceOfVisionReconciliationType();
            Assert.That(reconciliation.ResultId!.DataType, Is.EqualTo(DataTypeIds.String));
            Assert.That(reconciliation.SubmissionTime!.DataType, Is.EqualTo(DataTypeIds.UtcTime));
            Assert.That(reconciliation.Evaluation!.DataType, Is.EqualTo(ExpandedNodeId.ToNodeId(
                Perception.DataTypeIds.VisionResultEvaluationEnum, context.NamespaceUris)));
            Assert.That(reconciliation.Characteristics!.DataType, Is.EqualTo(ExpandedNodeId.ToNodeId(
                Perception.DataTypeIds.VisionCharacteristicDataType, context.NamespaceUris)));
            Assert.That(reconciliation.Characteristics.ValueRank, Is.EqualTo(ValueRanks.OneDimension));
        }

        private static string ArtifactPath(string suffix)
        {
            return Path.Combine(TestContext.CurrentContext.TestDirectory, "Model", "Opc.Ua.Vision." + suffix);
        }

        private static XElement ReadNodeSet()
        {
            return XElement.Load(ArtifactPath("NodeSet2.xml"));
        }

        private static SystemContext LoadModel(int precedingNamespaces, out Dictionary<NodeId, NodeState> nodes)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var message = ServiceMessageContext.Create(telemetry);
            message.Factory.Builder.AddOpcUaVisionPerception().Commit();
            for (int i = 0; i < precedingNamespaces; i++)
            {
                message.NamespaceUris.GetIndexOrAppend("urn:vision-test:" + i.ToString(CultureInfo.InvariantCulture));
            }
            message.NamespaceUris.GetIndexOrAppend(k_modelUri);
            var context = new SystemContext(telemetry)
            {
                NamespaceUris = message.NamespaceUris,
                EncodeableFactory = message.Factory
            };
            var roots = new NodeStateCollection();
            roots.AddOpcUaVisionPerception(context);
            var index = new Dictionary<NodeId, NodeState>();
            foreach (NodeState root in roots)
            {
                Index(root);
            }
            nodes = index;
            return context;

            void Index(NodeState node)
            {
                if (!node.NodeId.IsNull && !index.TryAdd(node.NodeId, node))
                {
                    return;
                }
                var children = new List<BaseInstanceState>();
                node.GetChildren(context, children);
                foreach (BaseInstanceState child in children)
                {
                    Index(child);
                }
            }
        }

        private static NodeId Resolve(SystemContext context, string id)
        {
            if (id.StartsWith("ns=1;i=", StringComparison.Ordinal))
            {
                return new NodeId(uint.Parse(id[7..], CultureInfo.InvariantCulture),
                    (ushort)context.NamespaceUris.GetIndex(k_modelUri));
            }
            return NodeId.Parse(id);
        }

        private const string k_modelUri = "http://opcfoundation.org/UA/Vision/";
    }
}
