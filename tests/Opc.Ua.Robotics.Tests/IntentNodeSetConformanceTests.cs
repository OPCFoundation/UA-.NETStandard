// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.RobotIntent;
using Opc.Ua.Tests;
using RiDataTypeIds = Opc.Ua.RobotIntent.DataTypeIds;
using RiMethodIds = Opc.Ua.RobotIntent.MethodIds;
using RiObjectIds = Opc.Ua.RobotIntent.ObjectIds;
using RiObjectTypeIds = Opc.Ua.RobotIntent.ObjectTypeIds;
using RiVariableIds = Opc.Ua.RobotIntent.VariableIds;

namespace Opc.Ua.Robotics.Server.Tests
{
    /// <summary>
    /// Verifies that the Robot Intent NodeSet keeps the draft specification's structural contract.
    /// </summary>
    [TestFixture]
    [Category("Robotics")]
    public sealed class IntentNodeSetConformanceTests
    {
        [Test]
        public void VendoredNodeSetMatchesPinnedDraft()
        {
            string xml = File.ReadAllText(NodeSetPath()).Replace("\r\n", "\n", StringComparison.Ordinal);
#if NET6_0_OR_GREATER
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(xml));
#else
            using SHA256 sha256 = SHA256.Create();
            byte[] digest = sha256.ComputeHash(Encoding.UTF8.GetBytes(xml));
#endif
            Assert.That(
                CoreUtils.ToHexString(digest),
                Is.EqualTo("7F65B49C895651C2C445A949240D1CBD41AC8EC24898C5D88D6A99C4B7D4510B"));
        }

        [Test]
        public void NodeSetContainsTheExactServerConformanceCategories()
        {
            (string Name, int Count)[] expected =
            [
                ("RobotIntent", 15), ("RobotIntent DataTypes", 58), ("RobotIntent ReferenceTypes", 2),
                ("RobotIntent Events", 3), ("RI-Base", 57), ("RI-Safety", 17), ("RI-Events", 14),
                ("RI-Mission", 12), ("RI-Description", 11), ("RI-Interop-Vision", 8),
                ("RI-Mission-Branching", 8), ("RI-RealTimeChannel", 8), ("RI-Blending", 7),
                ("RI-Motion-Joint", 6), ("RI-Mission-Horizon", 6), ("RI-Trajectory", 6), ("RI-Retry", 5),
                ("RI-Interop-40010", 5), ("RI-Process-Palletise", 5), ("RI-Process-ArcWeld", 5),
                ("RI-Grasp", 4), ("RI-Process-SpotWeld", 4), ("RI-Process-Dispense", 4),
                ("RI-Process-Fasten", 4), ("RI-Process-SurfaceFinish", 4), ("RI-Path", 4), ("RI-Pause", 3),
                ("RI-Queue", 3), ("RI-PickPlace", 3), ("RI-ToolChange", 3), ("RI-Output", 3), ("RI-Program", 3),
                ("RI-Force", 3), ("RI-Motion-Linear", 2), ("RI-Motion-Circular", 2), ("RI-Wait", 1)
            ];
            XDocument nodeSet = LoadNodeSet();

            Assert.That(
                nodeSet.Descendants(s_ua + "Category")
                    .GroupBy(category => category.Value)
                    .Select(group => (group.Key, group.Count())),
                Is.EquivalentTo(expected));
        }

        [TestCaseSource(nameof(EnumerationCases))]
        public void EnumerationValuesMatchClauseFiveEight(EnumerationCase testCase)
        {
            Assert.Multiple(() =>
            {
                foreach (ExpectedMember member in testCase.Members)
                {
                    FieldInfo? field = testCase.EnumType.GetField(member.Name);
                    Assert.That(field, Is.Not.Null, $"{testCase.EnumType.Name}.{member.Name} exists.");
                    Assert.That(
                        Convert.ToInt32(field!.GetValue(null), System.Globalization.CultureInfo.InvariantCulture),
                        Is.EqualTo(member.Value),
                        $"{testCase.EnumType.Name}.{member.Name} has the normative value.");
                }

                string[] actualNames = Enum.GetNames(testCase.EnumType);
                Assert.That(
                    actualNames,
                    Is.EquivalentTo(testCase.Members.Select(member => member.Name)),
                    $"{testCase.EnumType.Name} declares only the clause 5.8 literals.");
            });
        }

        [Test]
        public void GeneratedRobotIntentPredefinedNodesContainNormativeIds()
        {
            SystemContext context = CreateSystemContext();
            var nodes = new NodeStateCollection();
            nodes.AddOpcUaRobotIntent(context);

            NodeId[] expectedIds =
            [
                ExpandedNodeId.ToNodeId(RiObjectTypeIds.RobotIntentRootType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiObjectTypeIds.IntentControllerType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiObjectTypeIds.IntentOperationType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiObjectTypeIds.MissionType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiDataTypeIds.IntentDataType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiDataTypeIds.MotionIntentDataType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiDataTypeIds.ProcessIntentDataType, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiMethodIds.IntentControllerType_SubmitIntent, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(
                    RiVariableIds.IntentControllerType_SubmitIntent_OutputArguments,
                    context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiObjectIds.RobotIntent, context.NamespaceUris),
                ExpandedNodeId.ToNodeId(RiObjectIds.RobotIntent_Controllers, context.NamespaceUris)
            ];
            NodeId[] recursiveIds = [.. nodes.SelectMany(node => FlattenNodeIds(context, node))];

            Assert.Multiple(() =>
            {
                foreach (NodeId expectedId in expectedIds)
                {
                    Assert.That(
                        recursiveIds.Any(nodeId => nodeId == expectedId),
                        Is.True,
                        $"Generated AddOpcUaRobotIntent() emits predefined node {expectedId} in the type tree.");
                }
            });
        }

        [Test]
        public void GeneratedDataTypeAndEncodingIdsMatchThePinnedNodeSet()
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create(true));
            context.Factory.Builder.AddOpcUaRobotIntent().Commit();
            XElement[] dataTypes = [.. LoadNodeSet().Descendants(s_ua + "UADataType")];
            Assert.That(dataTypes, Has.Length.EqualTo(58));

            Assert.Multiple(() =>
            {
                foreach (XElement dataType in dataTypes)
                {
                    string name = BrowseName(dataType);
                    ExpandedNodeId typeId = ModelIdentifier(dataType.Attribute("NodeId")!.Value);
                    Assert.That(RiDataTypeIds.GetIdentifier(name), Is.EqualTo(typeId), name);

                    XElement[] encodings = [.. dataType.Descendants(s_ua + "Reference")
                        .Where(reference => reference.Attribute("ReferenceType")?.Value == "HasEncoding")];
                    if (encodings.Length == 0 || dataType.Attribute("IsAbstract")?.Value == "true")
                    {
                        continue;
                    }

                    Assert.That(encodings, Has.Length.EqualTo(1), name);
                    ExpandedNodeId encodingId = ModelIdentifier(encodings[0].Value);
                    Assert.That(context.Factory.TryGetEncodeableType(typeId, out IEncodeableType? type), Is.True, name);
                    Assert.That(
                        context.Factory.TryGetEncodeableType(encodingId, out IEncodeableType? encoding), Is.True, name);
                    if (type != null && encoding != null)
                    {
                        IEncodeable instance = type.CreateInstance();
                        Assert.That(instance.TypeId, Is.EqualTo(typeId), name);
                        Assert.That(instance.BinaryEncodingId, Is.EqualTo(encodingId), name);
                        Assert.That(encoding.Type, Is.EqualTo(type.Type), name);
                    }
                }
            });
        }

        [TestCase(63u, "HasIntentController", "IntentControllerOf")]
        [TestCase(64u, "HasFrameParent", "FrameParentOf")]
        public void GeneratedReferenceTypesHaveExactDirectionAndSupertype(uint id, string name, string inverse)
        {
            SystemContext context = CreateSystemContext();
            var nodes = new NodeStateCollection();
            nodes.AddOpcUaRobotIntent(context);
            NodeId nodeId = ExpandedNodeId.ToNodeId(new ExpandedNodeId(id, RobotIntentNamespace), context.NamespaceUris);
            ReferenceTypeState declaration = nodes.OfType<ReferenceTypeState>().Single(node => node.NodeId == nodeId);

            Assert.Multiple(() =>
            {
                Assert.That(declaration.BrowseName.Name, Is.EqualTo(name));
                Assert.That(declaration.InverseName.Text, Is.EqualTo(inverse));
                Assert.That(declaration.IsAbstract, Is.False);
                Assert.That(declaration.Symmetric, Is.False);
                Assert.That(declaration.SuperTypeId, Is.EqualTo(new NodeId(32)));
            });
        }

        [TestCase("IntentEventType", "i=2041", true, "IntentId,Operation,IntentTypeId", "MissionId")]
        [TestCase("IntentCompletedEventType", "ns=1;i=260", false, "State,Failure,Result", "DecidedBy")]
        [TestCase("MissionCompletedEventType", "i=2041", false,
            "MissionId,MissionOperation,State,CompletedSteps,Result", "FailedStepId")]
        public void EventTypeDeclarationsHaveExactModelRules(
            string typeName, string supertype, bool isAbstract, string mandatory, string optional)
        {
            XDocument nodeSet = LoadNodeSet();
            XElement owner = RequiredNode(nodeSet, "UAObjectType", typeName);
            Assert.Multiple(() =>
            {
                AssertHasReference(owner, "HasSubtype", supertype, false, $"{typeName} supertype");
                Assert.That(owner.Attribute("IsAbstract")?.Value == "true", Is.EqualTo(isAbstract));
                foreach (string field in mandatory.Split(','))
                {
                    AssertHasReference(
                        RequiredChild(nodeSet, owner, field), "HasModellingRule", "i=78", true, field);
                }
                AssertHasReference(
                    RequiredChild(nodeSet, owner, optional), "HasModellingRule", "i=80", true, optional);
            });
        }

        [Test]
        public void PalletCellBinaryFieldsUseTheDeclaredOrderAndWidths()
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create(true));
            using var encoded = new MemoryStream();
            using (var encoder = new BinaryEncoder(encoded, context, leaveOpen: true))
            {
                CreatePalletCell().Encode(encoder);
            }

            encoded.Position = 0;
            using var reader = new BinaryReader(encoded);
            Assert.Multiple(() =>
            {
                Assert.That(reader.ReadUInt32(), Is.EqualTo(17u));
                Assert.That(reader.ReadUInt32(), Is.EqualTo(33u));
                Assert.That(reader.ReadUInt32(), Is.EqualTo(71u));
                Assert.That(reader.ReadInt32(), Is.EqualTo(3));
                Assert.That(new[] { reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble() },
                    Is.EqualTo(s_palletCellPosition));
                Assert.That(reader.ReadInt32(), Is.EqualTo(4));
                Assert.That(new[] { reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble() },
                    Is.EqualTo(s_palletCellOrientation));
                Assert.That(encoded.Position, Is.EqualTo(encoded.Length));
            });
        }

        [Test]
        public void PalletCellJsonAndXmlFieldsMatchThePublishedLayout()
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create(true));
            PalletCellDataType cell = CreatePalletCell();
            using var jsonEncoder = new JsonEncoder(context, JsonEncoderOptions.Verbose);
            using var xmlEncoder = new XmlEncoder(context);
            jsonEncoder.WriteEncodeable("Cell", cell);
            xmlEncoder.PushNamespace(OpcUaNamespace);
            xmlEncoder.WriteEncodeable("Cell", cell);
            xmlEncoder.PopNamespace();

            using JsonDocument json = JsonDocument.Parse(jsonEncoder.CloseAndReturnText());
            JsonElement jsonCell = json.RootElement.GetProperty("Cell");
            XElement xmlCell = XDocument.Parse(xmlEncoder.CloseAndReturnText()!)
                .Descendants().Single(element => element.Name.LocalName == "Cell");

            Assert.Multiple(() =>
            {
                Assert.That(jsonCell.EnumerateObject().Select(field => field.Name),
                    Is.EquivalentTo(s_palletCellFields));
                Assert.That(jsonCell.GetProperty("Layer").GetUInt32(), Is.EqualTo(17u));
                Assert.That(jsonCell.GetProperty("Row").GetUInt32(), Is.EqualTo(33u));
                Assert.That(jsonCell.GetProperty("Column").GetUInt32(), Is.EqualTo(71u));
                Assert.That(jsonCell.GetProperty("Position").EnumerateArray().Select(value => value.GetDouble()),
                    Is.EqualTo(s_palletCellPosition));
                Assert.That(jsonCell.GetProperty("Orientation").EnumerateArray().Select(value => value.GetDouble()),
                    Is.EqualTo(s_palletCellOrientation));
                Assert.That(xmlCell.Elements().Select(element => element.Name.LocalName),
                    Is.EqualTo(s_palletCellFields));
                Assert.That(xmlCell.Elements().Take(3).Select(element => (uint)element),
                    Is.EqualTo(s_palletCellIndices));
                Assert.That(xmlCell.Elements().ElementAt(3).Elements().Select(element => (double)element),
                    Is.EqualTo(s_palletCellPosition));
                Assert.That(xmlCell.Elements().ElementAt(4).Elements().Select(element => (double)element),
                    Is.EqualTo(s_palletCellOrientation));
            });
        }

        [Test]
        public void IntentOperationPromotesPartTenMembersExactly()
        {
            XDocument nodeSet = LoadNodeSet();
            XElement intentOperationType = RequiredNode(nodeSet, "UAObjectType", "IntentOperationType");
            XElement finalResultData = RequiredChild(nodeSet, intentOperationType, "FinalResultData");
            XElement programDiagnostic = RequiredChild(nodeSet, intentOperationType, "ProgramDiagnostic");
            XElement missionType = RequiredNode(nodeSet, "UAObjectType", "MissionType");

            Assert.Multiple(() =>
            {
                AssertHasReference(intentOperationType, "HasSubtype", "i=2391", false, "IntentOperationType base type");
                AssertHasReference(missionType, "HasSubtype", "i=2391", false, "MissionType base type");
                Assert.That(finalResultData.Name.LocalName, Is.EqualTo("UAObject"));
                Assert.That(finalResultData.Attribute("BrowseName")?.Value, Is.EqualTo("FinalResultData"));
                AssertHasReference(finalResultData, "HasComponent", "ns=1;i=112", false, "FinalResultData parent");
                AssertHasReference(finalResultData, "HasTypeDefinition", "i=58", true, "FinalResultData type");
                AssertHasReference(finalResultData, "HasModellingRule", "i=78", true, "FinalResultData rule");
                Assert.That(programDiagnostic.Name.LocalName, Is.EqualTo("UAVariable"));
                Assert.That(programDiagnostic.Attribute("BrowseName")?.Value, Is.EqualTo("ProgramDiagnostic"));
                Assert.That(NormalizeNodeId(programDiagnostic.Attribute("DataType")?.Value), Is.EqualTo("i=24033"));
                AssertHasReference(programDiagnostic, "HasComponent", "ns=1;i=112", false, "ProgramDiagnostic parent");
                AssertHasReference(programDiagnostic, "HasTypeDefinition", "i=15383", true, "ProgramDiagnostic type");
                AssertHasReference(programDiagnostic, "HasModellingRule", "i=78", true, "ProgramDiagnostic rule");
            });
        }

        [TestCase("IntentOperationType", 310u)]
        [TestCase("MissionType", 338u)]
        public void PartTenStateMachineDeclarationsUseStandardBrowseNamesAndPinnedIds(string typeName, uint firstId)
        {
            XDocument nodeSet = LoadNodeSet();
            XElement owner = RequiredNode(nodeSet, "UAObjectType", typeName);
            string[] declarations =
            [
                "Halted", "Ready", "Running", "Suspended", "HaltedToReady", "ReadyToRunning",
                "RunningToHalted", "RunningToReady", "RunningToSuspended", "SuspendedToRunning",
                "SuspendedToHalted", "SuspendedToReady", "ReadyToHalted"
            ];
            Assert.Multiple(() =>
            {
                for (int ii = 0; ii < declarations.Length; ii++)
                {
                    string name = declarations[ii];
                    XElement declaration = RequiredChild(nodeSet, owner, name);
                    string id = declaration.Attribute("NodeId")!.Value;
                    Assert.That(id, Is.EqualTo(FormattableString.Invariant($"ns=1;i={firstId + (2 * ii)}")), name);
                    Assert.That(declaration.Attribute("BrowseName")?.Value, Is.EqualTo(name));
                    Assert.That(
                        declaration.Descendants(s_ua + "Reference").Any(reference =>
                            reference.Attribute("ReferenceType")?.Value == "HasModellingRule"),
                        Is.False,
                        $"{name} is a declaration on the type only.");
                    XElement number = RequiredChild(nodeSet, declaration, ii < 4 ? "StateNumber" : "TransitionNumber");
                    Assert.That((uint)number.Descendants(s_uax + "UInt32").Single(),
                        Is.EqualTo(ii < 4 ? 11u + (uint)ii : (uint)ii - 3u), name);
                }

                XElement creatable = RequiredChild(nodeSet, owner, "Creatable");
                XElement maxRecycleCount = RequiredChild(nodeSet, owner, "MaxRecycleCount");
                Assert.That((bool)creatable.Descendants(s_uax + "Boolean").Single(), Is.False);
                Assert.That((uint)maxRecycleCount.Descendants(s_uax + "UInt32").Single(), Is.Zero);

                Assert.That(
                    nodeSet.Descendants(s_ua + "UAMethod").Where(method =>
                        method.Attribute("ParentNodeId")?.Value == owner.Attribute("NodeId")?.Value),
                    Is.Empty);
            });
        }

        [Test]
        public void IntentControllerDeclaresTheNormativeMethodSurface()
        {
            XDocument nodeSet = LoadNodeSet();
            XElement controller = RequiredNode(nodeSet, "UAObjectType", "IntentControllerType");
            string[] expectedMethods =
            [
                "RequestControl",
                "ReleaseControl",
                "SubmitIntent",
                "CancelIntent",
                "CancelAll",
                "Pause",
                "Resume",
                "Retry",
                "SubmitMission",
                "UpdateMission",
                "CancelMission",
                "OpenRealTimeChannel",
                "CloseRealTimeChannel"
            ];

            string[] actualMethods = [.. nodeSet.Descendants(s_ua + "UAMethod")
                .Where(node => node.Attribute("ParentNodeId")?.Value == controller.Attribute("NodeId")?.Value)
                .Select(BrowseName)
                .OrderBy(name => Array.IndexOf(expectedMethods, name))];

            Assert.That(actualMethods, Is.EqualTo(expectedMethods));
        }

        [TestCaseSource(nameof(MethodArgumentCases))]
        public void IntentControllerMethodArgumentsMatchAnnexA(MethodArgumentsCase methodCase)
        {
            XDocument nodeSet = LoadNodeSet();
            XElement method = RequiredChild(
                nodeSet,
                RequiredNode(nodeSet, "UAObjectType", "IntentControllerType"),
                methodCase.Name);

            Assert.Multiple(() =>
            {
                AssertArguments(nodeSet, method, "InputArguments", methodCase.InputArguments);
                AssertArguments(nodeSet, method, "OutputArguments", methodCase.OutputArguments);
            });
        }

        [Test]
        public void WellKnownRobotIntentInstanceIsExposedUnderServer()
        {
            XDocument nodeSet = LoadNodeSet();
            XElement robotIntent = RequiredNode(nodeSet, "UAObject", "RobotIntent");
            XElement controllers = RequiredChild(nodeSet, robotIntent, "Controllers");
            XElement specificationVersion = RequiredChild(nodeSet, robotIntent, "SpecificationVersion");

            Assert.Multiple(() =>
            {
                Assert.That(robotIntent.Attribute("NodeId")?.Value, Is.EqualTo("ns=1;i=173"));
                Assert.That(robotIntent.Attribute("BrowseName")?.Value, Is.EqualTo("1:RobotIntent"));
                Assert.That(robotIntent.Attribute("ParentNodeId")?.Value, Is.EqualTo("i=2253"));
                AssertHasReference(robotIntent, "HasComponent", "i=2253", false, "RobotIntent parent");
                AssertHasReference(robotIntent, "HasNotifier", "i=2253", false, "RobotIntent notifier");
                AssertHasReference(robotIntent, "HasTypeDefinition", "ns=1;i=65", true, "RobotIntent type");
                Assert.That(RiObjectIds.GetIdentifier("RobotIntent"), Is.EqualTo(RiObjectIds.RobotIntent));
                Assert.That(controllers.Name.LocalName, Is.EqualTo("UAObject"));
                Assert.That(controllers.Attribute("NodeId")?.Value, Is.EqualTo("ns=1;i=286"));
                AssertHasReference(controllers, "HasComponent", "ns=1;i=173", false, "Controllers parent");
                AssertHasReference(controllers, "HasTypeDefinition", "i=61", true, "Controllers folder type");
                Assert.That(specificationVersion.Name.LocalName, Is.EqualTo("UAVariable"));
                Assert.That(specificationVersion.Attribute("NodeId")?.Value, Is.EqualTo("ns=1;i=287"));
                Assert.That(
                    NormalizeNodeId(specificationVersion.Attribute("DataType")?.Value),
                    Is.EqualTo("i=12"));
                AssertHasReference(
                    specificationVersion,
                    "HasProperty",
                    "ns=1;i=173",
                    false,
                    "SpecificationVersion parent");
                Assert.That(specificationVersion.Descendants(s_uax + "String").Single().Value, Is.EqualTo("0.4.0"));
            });
        }

        [TestCaseSource(nameof(ObjectTypeHierarchyCases))]
        public void ObjectTypeHierarchyMatchesClauseFiveOne(SubtypeCase subtypeCase)
        {
            XDocument nodeSet = LoadNodeSet();
            XElement node = RequiredNode(nodeSet, "UAObjectType", subtypeCase.Name);

            AssertHasReference(node, "HasSubtype", subtypeCase.BaseTypeId, false, $"{subtypeCase.Name} base type");
        }

        [Test]
        public void IntentDataTypeHierarchyAndAbstractnessMatchClauseFiveThree()
        {
            XDocument nodeSet = LoadNodeSet();
            Assert.Multiple(() =>
            {
                AssertDataTypeSubtype(nodeSet, "IntentDataType", "i=22");
                AssertDataTypeSubtype(nodeSet, "MotionIntentDataType", "ns=1;i=31");
                AssertDataTypeSubtype(nodeSet, "ProcessIntentDataType", "ns=1;i=32");
                Assert.That(
                    RequiredNode(nodeSet, "UADataType", "IntentDataType").Attribute("IsAbstract")?.Value,
                    Is.EqualTo("true"));
                Assert.That(
                    RequiredNode(nodeSet, "UADataType", "MotionIntentDataType").Attribute("IsAbstract")?.Value,
                    Is.EqualTo("true"));
                Assert.That(
                    RequiredNode(nodeSet, "UADataType", "ProcessIntentDataType").Attribute("IsAbstract")?.Value,
                    Is.EqualTo("true"));

                foreach (string name in MotionIntentNames)
                {
                    AssertDataTypeSubtype(nodeSet, name, "ns=1;i=32");
                }

                foreach (string name in ProcessIntentNames)
                {
                    AssertDataTypeSubtype(nodeSet, name, "ns=1;i=198");
                }

                foreach (string name in DirectIntentNames)
                {
                    AssertDataTypeSubtype(nodeSet, name, "ns=1;i=31");
                }
            });
        }

        [Test]
        public void AbstractIntentFieldsAllowSubtypes()
        {
            XDocument nodeSet = LoadNodeSet();
            XElement missionStep = RequiredNode(nodeSet, "UADataType", "MissionStepDataType");
            XElement intentField = RequiredField(missionStep, "Intent");

            Assert.Multiple(() =>
            {
                Assert.That(NormalizeNodeId(intentField.Attribute("DataType")?.Value), Is.EqualTo("ns=1;i=31"));
                Assert.That(intentField.Attribute("AllowSubTypes")?.Value, Is.EqualTo("true"));
            });
        }

        [Test]
        public void GeneratedMissionStepDefinitionAllowsSubtypedIntentValuesWithoutOmission()
        {
            SystemContext context = CreateSystemContext();
            var nodes = new NodeStateCollection();
            nodes.AddOpcUaRobotIntent(context);
            NodeId typeId = ExpandedNodeId.ToNodeId(RiDataTypeIds.MissionStepDataType, context.NamespaceUris);
            DataTypeState node = nodes.OfType<DataTypeState>().Single(candidate => candidate.NodeId == typeId);
            Assert.That(node.DataTypeDefinition.TryGetValue(out StructureDefinition? definition), Is.True);
            StructureField intent = definition!.Fields.ToList().Single(field => field.Name == "Intent");

            Assert.Multiple(() =>
            {
                Assert.That(definition.StructureType, Is.EqualTo(StructureType.StructureWithSubtypedValues));
                Assert.That(intent.DataType,
                    Is.EqualTo(ExpandedNodeId.ToNodeId(RiDataTypeIds.IntentDataType, context.NamespaceUris)));
                Assert.That(intent.IsOptional, Is.True);
            });
        }

        [Test]
        public void NodeSetDeclaresOnlyTheBaseOpcUaRequiredModel()
        {
            XDocument nodeSet = LoadNodeSet();
            XElement[] requiredModels = [.. nodeSet.Descendants(s_ua + "RequiredModel")];
            XElement model = nodeSet.Descendants(s_ua + "Model").Single();

            Assert.Multiple(() =>
            {
                Assert.That(requiredModels, Has.Length.EqualTo(1));
                Assert.That(requiredModels[0].Attribute("ModelUri")?.Value, Is.EqualTo(OpcUaNamespace));
                Assert.That(requiredModels[0].Attribute("Version")?.Value, Is.EqualTo("1.05.04"));
                Assert.That(requiredModels[0].Attribute("PublicationDate")?.Value, Is.EqualTo("2024-12-01T00:00:00Z"));
                Assert.That(model.Attribute("ModelUri")?.Value, Is.EqualTo(RobotIntentNamespace));
                Assert.That(model.Attribute("ModelVersion")?.Value, Is.EqualTo("0.4.0"));
                Assert.That(model.Attribute("PublicationDate")?.Value, Is.EqualTo("2026-08-31T00:00:00Z"));
            });
        }

        [Test]
        public void StructureFieldShapesMatchNormativePins()
        {
            XDocument nodeSet = LoadNodeSet();
            XElement pose = RequiredNode(nodeSet, "UADataType", "Pose3DDataType");
            XElement jointMove = RequiredNode(nodeSet, "UADataType", "JointMoveIntentDataType");

            Assert.Multiple(() =>
            {
                AssertField(pose, "FrameId", "i=12", null, null, null);
                AssertField(pose, "Position", "i=11", "1", "3", null);
                AssertField(pose, "Orientation", "i=11", "1", "4", null);
                AssertField(jointMove, "HasJointTargets", "i=1", null, null, null);
                AssertField(jointMove, "JointTargets", "i=11", "1", null, null);
                AssertField(jointMove, "TargetPose", "ns=1;i=25", null, null, null);
            });
        }

        private static IEnumerable<TestCaseData> EnumerationCases()
        {
            yield return EnumCase<ExecutionStateEnum>(
                ("Accepted", 0),
                ("Queued", 1),
                ("Executing", 2),
                ("Suspended", 3),
                ("Cancelling", 4),
                ("Succeeded", 5),
                ("Failed", 6),
                ("Cancelled", 7),
                ("Retriable", 8),
                ("WaitingForRelease", 9));
            yield return EnumCase<BufferModeEnum>(
                ("Aborting", 0),
                ("Buffered", 1),
                ("BlendingLow", 2),
                ("BlendingPrevious", 3),
                ("BlendingNext", 4),
                ("BlendingHigh", 5));
            yield return EnumCase<BlockingModeEnum>(("None", 0), ("Soft", 1), ("Single", 2), ("Hard", 3));
            yield return EnumCase<TerminationModeEnum>(("Exact", 0), ("Blend", 1));
            yield return EnumCase<ReleaseModeEnum>(("Drop", 0), ("Place", 1), ("Handover", 2));
            yield return EnumCase<ApproachModeEnum>(("Default", 0), ("ToolZ", 1), ("Top", 2), ("Side", 3));
            yield return EnumCase<FrameRoleEnum>(
                ("World", 0),
                ("Base", 1),
                ("MechanicalInterface", 2),
                ("Tool", 3),
                ("Object", 4),
                ("Other", 5));
            yield return EnumCase<OperationalModeEnum>(
                ("Other", 0),
                ("ManualReducedSpeed", 1),
                ("ManualHighSpeed", 2),
                ("Automatic", 3),
                ("AutomaticExternal", 4));
            yield return EnumCase<IntentFailureEnum>(
                ("None", 0),
                ("Unreachable", 1),
                ("Kinematics", 2),
                ("Collision", 3),
                ("JointLimit", 4),
                ("SpeedLimit", 5),
                ("ToolMissing", 6),
                ("ObjectNotFound", 7),
                ("GraspFailed", 8),
                ("Timeout", 9),
                ("NotPermittedInMode", 10),
                ("ControlNotOwned", 11),
                ("CapabilityNotSupported", 12),
                ("ParameterInvalid", 13),
                ("QueueFull", 14),
                ("Superseded", 15),
                ("HardwareFault", 16),
                ("SafetyStop", 17),
                ("Other", 18),
                ("SafetyLimitExceeded", 19),
                ("NoTransition", 20),
                ("PredecessorNotSucceeded", 21),
                ("ConditionEvaluationFailed", 22),
                ("ControllerPaused", 23),
                ("ControllerStateUnavailable", 24),
                ("ChannelFenceUnconfirmed", 25));
            yield return EnumCase<StopModeEnum>(
                ("OnPath", 1),
                ("EndOfCycle", 2),
                ("ProcessStop", 3),
                ("QuickStop", 4),
                ("EndOfInstruction", 5));
            yield return EnumCase<AxisKindEnum>(("Revolute", 0), ("Prismatic", 1));
            yield return EnumCase<MissionUpdateResultEnum>(
                ("Accepted", 0),
                ("Outdated", 1),
                ("BaseConflict", 2),
                ("UnknownMission", 3),
                ("Rejected", 4));
            yield return EnumCase<SafeMotionFunctionEnum>(
                ("None", 0),
                ("Sto", 1),
                ("Ss1", 2),
                ("Ss2", 3),
                ("Sos", 4),
                ("Sls", 5),
                ("Slp", 6),
                ("Sdi", 7),
                ("Sbc", 8));
            yield return EnumCase<RealTimeTransportEnum>(
                ("Rtde", 0),
                ("Egm", 1),
                ("Fri", 2),
                ("Rsi", 3),
                ("MotoRos2", 4),
                ("OpcUaFx", 5),
                ("Other", 6));
            yield return EnumCase<ChannelInitiatorEnum>(("Server", 0), ("Client", 1));
            yield return EnumCase<ErrorPolicyEnum>(
                ("Abort", 0),
                ("Retry", 1),
                ("Skip", 2),
                ("Fallback", 3),
                ("Compensate", 4));
            yield return EnumCase<DivergenceKindEnum>(("Alternative", 0), ("Parallel", 1));
            yield return EnumCase<WeaveShapeEnum>(("None", 0), ("Sine", 1), ("Zigzag", 2), ("Trapezoid", 3));
            yield return EnumCase<CompensationOutcomeEnum>(
                ("NotRequested", 0), ("Succeeded", 1), ("Failed", 2), ("Cancelled", 3), ("NotStarted", 4));
        }

        private static IEnumerable<TestCaseData> MethodArgumentCases()
        {
            yield return MethodCase("RequestControl", [], [Arg("Granted", "i=1"), Arg("CurrentOwner", "i=17")]);
            yield return MethodCase("ReleaseControl", [], []);
            yield return MethodCase(
                "SubmitIntent",
                [Arg("Intent", "ns=1;i=31")],
                [
                    Arg("Accepted", "i=1"),
                    Arg("IntentId", "i=12"),
                    Arg("Operation", "i=17"),
                    Arg("Failure", "ns=1;i=17"),
                    Arg("Message", "i=21")
                ]);
            yield return MethodCase(
                "CancelIntent",
                [Arg("IntentId", "i=12"), Arg("StopMode", "ns=1;i=19")],
                [Arg("Accepted", "i=1")]);
            yield return MethodCase("CancelAll", [Arg("StopMode", "ns=1;i=19")], [Arg("Cancelled", "i=7")]);
            yield return MethodCase("Pause", [], [Arg("Accepted", "i=1")]);
            yield return MethodCase("Resume", [], [Arg("Accepted", "i=1")]);
            yield return MethodCase(
                "Retry",
                [Arg("IntentId", "i=12")],
                [
                    Arg("Accepted", "i=1"),
                    Arg("NewIntentId", "i=12"),
                    Arg("Operation", "i=17"),
                    Arg("Failure", "ns=1;i=17"),
                    Arg("Message", "i=21")
                ]);
            yield return MethodCase(
                "SubmitMission",
                [Arg("Mission", "ns=1;i=59")],
                [
                    Arg("Accepted", "i=1"),
                    Arg("MissionId", "i=12"),
                    Arg("Operation", "i=17"),
                    Arg("Failure", "ns=1;i=17"),
                    Arg("Message", "i=21")
                ]);
            yield return MethodCase(
                "UpdateMission",
                [
                    Arg("MissionId", "i=12"),
                    Arg("MissionUpdateId", "i=7"),
                    Arg("Steps", "ns=1;i=57", 1),
                    Arg("Transitions", "ns=1;i=211", 1)
                ],
                [Arg("Result", "ns=1;i=23"), Arg("Message", "i=21")]);
            yield return MethodCase(
                "CancelMission",
                [Arg("MissionId", "i=12"), Arg("StopMode", "ns=1;i=19")],
                [Arg("Accepted", "i=1")]);
            yield return MethodCase(
                "OpenRealTimeChannel",
                [Arg("ChannelId", "i=12"), Arg("RequestedLease", "i=290")],
                [
                    Arg("Granted", "i=1"),
                    Arg("EndpointUrl", "i=12"),
                    Arg("PayloadDescriptor", "i=12"),
                    Arg("LeaseExpiry", "i=294"),
                    Arg("Message", "i=21")
                ]);
            yield return MethodCase("CloseRealTimeChannel", [Arg("ChannelId", "i=12")], [Arg("Released", "i=1")]);
        }

        private static IEnumerable<TestCaseData> ObjectTypeHierarchyCases()
        {
            yield return TypeCase("RobotIntentRootType", "i=58");
            yield return TypeCase("IntentControllerType", "i=58");
            yield return TypeCase("IntentOperationType", "i=2391");
            yield return TypeCase("MissionType", "i=2391");
            yield return TypeCase("IntentCapabilitiesType", "i=58");
            yield return TypeCase("CoordinateFrameType", "i=58");
            yield return TypeCase("ToolType", "i=58");
            yield return TypeCase("LocationType", "i=58");
            yield return TypeCase("AxisType", "i=58");
            yield return TypeCase("OutputSignalType", "i=58");
            yield return TypeCase("ProgramType", "i=58");
            yield return TypeCase("SafetyStateType", "i=58");
            yield return TypeCase("RealTimeChannelType", "i=58");
            yield return TypeCase("RobotDescriptionType", "i=58");
        }

        private static TestCaseData EnumCase<TEnum>(params (string Name, int Value)[] members)
            where TEnum : struct, Enum
        {
            var testCase = new EnumerationCase(
                typeof(TEnum),
                [.. members.Select(member => new ExpectedMember(member.Name, member.Value))]);
            return new TestCaseData(testCase).SetName($"{typeof(TEnum).Name}ValuesMatchClauseFiveEight");
        }

        private static TestCaseData MethodCase(
            string name,
            ExpectedArgument[] inputArguments,
            ExpectedArgument[] outputArguments)
        {
            var testCase = new MethodArgumentsCase(
                name,
                inputArguments,
                outputArguments);
            return new TestCaseData(testCase).SetName($"{name}ArgumentsMatchAnnexA");
        }

        private static ExpectedArgument Arg(string name, string dataType, int valueRank = -1)
        {
            return new ExpectedArgument(name, dataType, valueRank);
        }

        private static PalletCellDataType CreatePalletCell()
        {
            return new PalletCellDataType
            {
                Layer = 17,
                Row = 33,
                Column = 71,
                Position = [1.0, -2.0, 3.0],
                Orientation = [0.0, 0.0, 1.0, 0.0]
            };
        }

        private static ExpandedNodeId ModelIdentifier(string identifier)
        {
            NodeId local = NodeId.Parse(identifier);
            Assert.That(local.NamespaceIndex, Is.EqualTo(1));
            Assert.That(local.TryGetValue(out uint numericId), Is.True);
            return new ExpandedNodeId(numericId, RobotIntentNamespace);
        }

        private static TestCaseData TypeCase(string name, string baseTypeId)
        {
            return new TestCaseData(new SubtypeCase(name, baseTypeId)).SetName($"{name}BaseTypeMatchesClauseFiveOne");
        }

        private static SystemContext CreateSystemContext()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(true);
            var messageContext = ServiceMessageContext.Create(telemetry);
            messageContext.NamespaceUris.GetIndexOrAppend(RobotIntentNamespace);

            return new SystemContext(telemetry)
            {
                NamespaceUris = messageContext.NamespaceUris,
                EncodeableFactory = messageContext.Factory
            };
        }

        private static XDocument LoadNodeSet()
        {
            return XDocument.Load(NodeSetPath());
        }

        private static IEnumerable<NodeId> FlattenNodeIds(ISystemContext context, NodeState node)
        {
            yield return node.NodeId;

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                foreach (NodeId nodeId in FlattenNodeIds(context, child))
                {
                    yield return nodeId;
                }
            }
        }

        /// <summary>
        /// Resolves the model from the configured checkout or the test assembly's ancestry.
        /// </summary>
        /// <exception cref="FileNotFoundException">The selected checkout does not contain the model.</exception>
        private static string NodeSetPath()
        {
            string? configured = Environment.GetEnvironmentVariable("OPCUA_TEST_REPOSITORY_ROOT");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string path = Path.Combine(
                    Path.GetFullPath(configured),
                    "src",
                    "Opc.Ua.Robotics",
                    "Model",
                    "Opc.Ua.RobotIntent.NodeSet2.xml");
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException("The configured checkout has no RobotIntent NodeSet.", path);
                }

                return path;
            }

            DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory);
            while (directory != null)
            {
                string candidate = Path.Combine(
                    directory.FullName,
                    "src",
                    "Opc.Ua.Robotics",
                    "Model",
                    "Opc.Ua.RobotIntent.NodeSet2.xml");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new FileNotFoundException(
                "Could not locate Opc.Ua.RobotIntent.NodeSet2.xml from the test directory.");
        }

        private static XElement RequiredNode(XDocument nodeSet, string nodeClass, string browseName)
        {
            XElement? node = nodeSet.Descendants(s_ua + nodeClass).SingleOrDefault(
                candidate => BrowseName(candidate) == browseName);
            Assert.That(node, Is.Not.Null, $"{nodeClass} {browseName} exists.");
            return node!;
        }

        private static XElement RequiredChild(XDocument nodeSet, XElement parent, string browseName)
        {
            string? parentNodeId = parent.Attribute("NodeId")?.Value;
            XElement? child = nodeSet.Descendants()
                .Where(candidate => candidate.Name.Namespace == s_ua)
                .SingleOrDefault(candidate =>
                    candidate.Attribute("ParentNodeId")?.Value == parentNodeId &&
                    BrowseName(candidate) == browseName);
            Assert.That(child, Is.Not.Null, $"{browseName} is declared below {BrowseName(parent)}.");
            return child!;
        }

        private static void AssertArguments(
            XDocument nodeSet,
            XElement method,
            string browseName,
            IReadOnlyList<ExpectedArgument> expectedArguments)
        {
            XElement? variable = nodeSet.Descendants(s_ua + "UAVariable").SingleOrDefault(candidate =>
                candidate.Attribute("ParentNodeId")?.Value == method.Attribute("NodeId")?.Value &&
                BrowseName(candidate) == browseName);
            if (expectedArguments.Count == 0)
            {
                Assert.That(variable, Is.Null, $"{BrowseName(method)} has no {browseName} node.");
                return;
            }

            Assert.That(variable, Is.Not.Null, $"{BrowseName(method)} declares {browseName}.");
            Assert.That(variable!.Attribute("BrowseName")?.Value, Is.EqualTo(browseName));
            ExpectedArgument[] actualArguments = [.. variable.Descendants(s_uax + "Argument")
                .Select(argument => new ExpectedArgument(
                    RequiredElementValue(argument, "Name"),
                    NormalizeNodeId(RequiredElementValue(argument.Element(s_uax + "DataType")!, "Identifier")),
                    int.Parse(
                        RequiredElementValue(argument, "ValueRank"),
                        System.Globalization.CultureInfo.InvariantCulture)))];

            Assert.That(
                actualArguments,
                Is.EqualTo(expectedArguments),
                $"{BrowseName(method)} {browseName} names, order, DataTypes and ValueRanks match Annex A.");
        }

        private static string RequiredElementValue(XElement element, string localName)
        {
            XElement? child = element.Element(s_uax + localName);
            Assert.That(child, Is.Not.Null, $"{element.Name.LocalName} contains {localName}.");
            return child!.Value;
        }

        private static void AssertDataTypeSubtype(XDocument nodeSet, string name, string baseTypeId)
        {
            XElement node = RequiredNode(nodeSet, "UADataType", name);
            AssertHasReference(node, "HasSubtype", baseTypeId, false, $"{name} base type");
        }

        private static void AssertField(
            XElement dataType,
            string name,
            string dataTypeId,
            string? valueRank,
            string? arrayDimensions,
            string? allowSubTypes)
        {
            XElement field = RequiredField(dataType, name);

            Assert.Multiple(() =>
            {
                Assert.That(
                    NormalizeNodeId(field.Attribute("DataType")?.Value),
                    Is.EqualTo(dataTypeId),
                    $"{name} DataType");
                Assert.That(field.Attribute("ValueRank")?.Value, Is.EqualTo(valueRank), $"{name} ValueRank");
                Assert.That(
                    field.Attribute("ArrayDimensions")?.Value,
                    Is.EqualTo(arrayDimensions),
                    $"{name} ArrayDimensions");
                Assert.That(
                    field.Attribute("AllowSubTypes")?.Value,
                    Is.EqualTo(allowSubTypes),
                    $"{name} AllowSubTypes");
            });
        }

        private static XElement RequiredField(XElement dataType, string name)
        {
            XElement? field = dataType.Element(s_ua + "Definition")?
                .Elements(s_ua + "Field")
                .SingleOrDefault(candidate => candidate.Attribute("Name")?.Value == name);
            Assert.That(field, Is.Not.Null, $"{BrowseName(dataType)} field {name} exists.");
            return field!;
        }

        private static void AssertHasReference(
            XElement node,
            string referenceType,
            string targetId,
            bool isForward,
            string because)
        {
            XElement? reference = node.Element(s_ua + "References")?
                .Elements(s_ua + "Reference")
                .SingleOrDefault(candidate =>
                    candidate.Attribute("ReferenceType")?.Value == referenceType &&
                    IsForward(candidate) == isForward &&
                    NormalizeNodeId(candidate.Value) == targetId);
            Assert.That(reference, Is.Not.Null, $"{because} uses {referenceType} to {targetId}.");
        }

        private static bool IsForward(XElement reference)
        {
            string? value = reference.Attribute("IsForward")?.Value;
            return value == null || bool.Parse(value);
        }

        private static string BrowseName(XElement node)
        {
            string value = node.Attribute("BrowseName")?.Value ?? string.Empty;
            int separator = value.IndexOf(':', StringComparison.Ordinal);
            return separator < 0 ? value : value[(separator + 1)..];
        }

        private static string NormalizeNodeId(string? value)
        {
            return value switch
            {
                "Boolean" => "i=1",
                "Double" => "i=11",
                "String" => "i=12",
                "NodeId" => "i=17",
                "LocalizedText" => "i=21",
                "Structure" => "i=22",
                "Argument" => "i=296",
                "Duration" => "i=290",
                "UtcTime" => "i=294",
                "UInt32" => "i=7",
                null => string.Empty,
                _ => value
            };
        }

        private const string RobotIntentNamespace = "http://opcfoundation.org/UA/RobotIntent/";
        private const string OpcUaNamespace = "http://opcfoundation.org/UA/";
        private const string UaNodeSetNamespace = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
        private const string UaTypesNamespace = "http://opcfoundation.org/UA/2008/02/Types.xsd";

        private static readonly XNamespace s_ua = UaNodeSetNamespace;
        private static readonly XNamespace s_uax = UaTypesNamespace;

        private static readonly string[] s_palletCellFields = ["Layer", "Row", "Column", "Position", "Orientation"];
        private static readonly uint[] s_palletCellIndices = [17, 33, 71];
        private static readonly double[] s_palletCellPosition = [1.0, -2.0, 3.0];
        private static readonly double[] s_palletCellOrientation = [0.0, 0.0, 1.0, 0.0];

        private static readonly string[] MotionIntentNames =
        [
            "JointMoveIntentDataType",
            "LinearMoveIntentDataType",
            "CircularMoveIntentDataType",
            "TrajectoryIntentDataType",
            "CartesianPathIntentDataType",
            "ForceIntentDataType"
        ];

        private static readonly string[] ProcessIntentNames =
        [
            "ArcWeldIntentDataType",
            "SpotWeldIntentDataType",
            "DispenseIntentDataType",
            "FastenIntentDataType",
            "PalletiseIntentDataType",
            "SurfaceFinishIntentDataType"
        ];

        private static readonly string[] DirectIntentNames =
        [
            "GraspIntentDataType",
            "ReleaseIntentDataType",
            "PickIntentDataType",
            "PlaceIntentDataType",
            "ToolChangeIntentDataType",
            "SetOutputIntentDataType",
            "CallProgramIntentDataType",
            "WaitIntentDataType"
        ];

        public sealed record ExpectedMember(string Name, int Value);

        public sealed record EnumerationCase(Type EnumType, IReadOnlyList<ExpectedMember> Members);

        public sealed record ExpectedArgument(string Name, string DataType, int ValueRank = -1);

        public sealed record MethodArgumentsCase(
            string Name,
            IReadOnlyList<ExpectedArgument> InputArguments,
            IReadOnlyList<ExpectedArgument> OutputArguments);

        public sealed record SubtypeCase(string Name, string BaseTypeId);
    }
}
