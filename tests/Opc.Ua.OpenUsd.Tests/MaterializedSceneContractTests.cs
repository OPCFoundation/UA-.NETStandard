// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Scene;
using Opc.Ua.OpenUsd.Scene.Conversion;
using Opc.Ua.OpenUsd.Server.Scene;
using Ua = Opc.Ua;
#if NET10_0_OR_GREATER
using Native = global::OpenUsd;
#endif

namespace Opc.Ua.OpenUsd.Tests
{
    [TestFixture]
    [Category("OpenUsd")]
    public sealed class MaterializedSceneContractTests
    {
        [Test]
        public void AppliedSchemasRetainTheirTokensApartFromCompositionAndCanonicalAttributes()
        {
            var stage = new UsdStage("Survey");
            UsdPrim root = stage.AddRootPrim(new UsdPrim("Frame", "Xform")
            {
                Specifier = UsdSpecifierEnum.Over,
                Kind = UsdPrimKindEnum.Assembly,
                Instanceable = true,
                Documentation = "Survey reference frame"
            });
            UsdPrim instrument = root.AddChild(new UsdPrim("Probe", "OpticalProbe"));
            instrument.ApiSchemas.Add(new UsdApiSchema("CalibrationAPI"));
            instrument.ApiSchemas.Add(new UsdApiSchema("CesiumGlobeAnchorSchemaAPI"));
            instrument.ApiSchemas.Add(new UsdApiSchema("CollectionAPI:components") { ExpansionRule = "explicitOnly" });
            instrument.Attributes.Add(new UsdAttribute("calibration:bias", "double") { Value = UsdValue.From(-0.125) });
            instrument.Attributes.Add(new UsdAttribute("cesium:anchor:height", "double")
            {
                Value = UsdValue.From(62.75)
            });
            instrument.Attributes.Add(new UsdAttribute("collection:components:expansionRule", "token")
            {
                Value = UsdValue.FromToken("explicitOnly")
            });
            instrument.Composition.Add(new UsdCompositionArc(UsdArcKindEnum.Payload)
            {
                AssetPath = "instruments/probe.usda",
                PrimPath = "/Calibration",
                ListPosition = UsdListOpTypeEnum.Prepend
            });

            MaterializedScene scene = MaterializationHarness.Materialize(stage);
            UsdPrimState frame =
                MaterializationHarness.ChildrenOfType<UsdPrimState>(scene.Context, scene.Stage).Single();
            Assert.That(
                frame.TypeDefinitionId,
                Is.EqualTo(new NodeId(Scene.ObjectTypes.UsdGeomXformType, scene.Namespace)));
            Assert.That(frame.TypeName!.Value, Is.EqualTo("Xform"));
            Assert.That(frame.Specifier!.Value, Is.EqualTo(UsdSpecifierEnum.Over));
            Assert.That(frame.Kind!.Value, Is.EqualTo(UsdPrimKindEnum.Assembly));
            Assert.That(frame.Active!.Value, Is.True);
            Assert.That(frame.Instanceable!.Value, Is.True);
            Assert.That(frame.Documentation!.Value, Is.EqualTo("Survey reference frame"));
            UsdPrimState probe = MaterializationHarness.ChildrenOfType<UsdPrimState>(scene.Context, frame).Single();
            Assert.That(probe.BrowseName, Is.EqualTo(new QualifiedName("Probe", scene.Namespace)));
            Assert.That(probe.ReferenceTypeId, Is.EqualTo(Ua.ReferenceTypeIds.HasComponent));
            Assert.That(probe.TypeDefinitionId, Is.EqualTo(new NodeId(Scene.ObjectTypes.UsdPrimType, scene.Namespace)));
            Assert.That(probe.TypeName!.Value, Is.EqualTo("OpticalProbe"));

            var values = MaterializationHarness.ChildrenOfType<UsdAttributeState>(scene.Context, probe);
            Assert.That(values, Has.Count.EqualTo(3));
            foreach (UsdAttributeState value in values)
            {
                Assert.That(value.ReferenceTypeId, Is.EqualTo(Ua.ReferenceTypeIds.HasComponent));
                Assert.That(
                    value.TypeDefinitionId,
                    Is.EqualTo(new NodeId(Scene.VariableTypes.UsdAttributeType, scene.Namespace)));
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            Assert.That(scene.Attr("/Frame/Probe.calibration:bias").Value, Is.EqualTo(Variant.From(-0.125)));
            Assert.That(scene.Attr("/Frame/Probe.cesium:anchor:height").Value, Is.EqualTo(Variant.From(62.75)));
            List<UsdApiSchemaState> schemas = scene.AppliedSchemas<UsdApiSchemaState>("/Frame/Probe");
            string[] tokens = ["CalibrationAPI", "CesiumGlobeAnchorSchemaAPI", "CollectionAPI:components"];
            Assert.That(schemas.Select(s => s.SchemaName!.Value), Is.EquivalentTo(tokens));
            foreach (UsdApiSchemaState schema in schemas)
            {
                Assert.That(schema.ReferenceTypeId, Is.EqualTo(Ua.ReferenceTypeIds.HasAddIn));
                uint type = schema.SchemaName!.Value == "CollectionAPI:components"
                    ? Scene.ObjectTypes.UsdCollectionApiType : Scene.ObjectTypes.UsdApiSchemaType;
                Assert.That(schema.TypeDefinitionId, Is.EqualTo(new NodeId(type, scene.Namespace)));
            }
            UsdCollectionApiState collection = schemas.OfType<UsdCollectionApiState>().Single();
            Assert.That(collection.ExpansionRule!.Value, Is.EqualTo("explicitOnly"));
            Assert.That(scene.Attr("/Frame/Probe.collection:components:expansionRule").Value,
                Is.EqualTo(Variant.From(collection.ExpansionRule.Value)));
            UsdCompositionArcState payload = scene.CompositionArcs("/Frame/Probe").Single();
            Assert.That(
                payload.TypeDefinitionId,
                Is.EqualTo(new NodeId(Scene.ObjectTypes.UsdCompositionArcType, scene.Namespace)));
            Assert.That(payload.ArcKind!.Value, Is.EqualTo(UsdArcKindEnum.Payload));
            Assert.That(payload.ListPosition!.Value, Is.EqualTo(UsdListOpTypeEnum.Prepend));
            Assert.That(payload.AssetPath!.Value, Is.EqualTo("instruments/probe.usda"));
            Assert.That(payload.PrimPath!.Value, Is.EqualTo("/Calibration"));
            UsdPrim exported = scene.Context.ExportUsdStage(scene.Result).Find("/Frame/Probe")!;
            Assert.That(exported.ApiSchemas.Select(s => s.SchemaName), Is.EquivalentTo(tokens));
            Assert.That(exported.Composition.Single().AssetPath, Is.EqualTo("instruments/probe.usda"));
        }

#if NET10_0_OR_GREATER
        [Test]
        [Platform("Win,Linux")]
        [NonParallelizable]
        public void NativeStagesAgreeOnMeshTopologyDefaultsAndOrderedPathsAfterExport()
        {
            const string input = "#usda 1.0\n" +
                """
                (
                    defaultPrim = "Bench"
                    upAxis = "Z"
                    metersPerUnit = 0.125
                )
                def Xform "Bench"
                {
                    double drive = 11.5
                    def Mesh "Blade"
                    {
                        point3f[] points = [(0, 0, 0), (2, 0, 0), (0, 3, 1)]
                        int[] faceVertexCounts = [3]
                        int[] faceVertexIndices = [2, 0, 1]
                        double bias = 0.625
                        double bias.connect = [</Unloaded.output>, </Bench.drive>]
                        rel inputs = [</Bench.drive>, </Unloaded>, </Bench>]
                    }
                }
                """;
            string[] connections = ["/Unloaded.output", "/Bench.drive"];
            string[] targets = ["/Bench.drive", "/Unloaded", "/Bench"];
            MaterializedScene scene = MaterializationHarness.Materialize(UsdaReader.Parse(input, "CuttingTable"));
            UsdPrimState mesh = scene.Prim("/Bench/Blade");
            Assert.That(
                mesh.TypeDefinitionId,
                Is.EqualTo(new NodeId(Scene.ObjectTypes.UsdGeomMeshType, scene.Namespace)));
            UsdAttributeState points = scene.Attr("/Bench/Blade.points");
            Assert.That(points.UsdTypeName!.Value, Is.EqualTo("point3f[]"));
            Assert.That(points.ValueRank, Is.EqualTo(ValueRanks.TwoDimensions));
            Assert.That(points.Dims(), Is.EqualTo(new uint[] { 0, 3 }));
            Assert.That(points.Value.TryGetValue(out MatrixOf<float> vertices), Is.True);
            Assert.That(vertices.Dimensions, Has.Length.EqualTo(2).And.All.EqualTo(3));
            Assert.That(vertices.Span.ToArray(), Is.EqualTo(new float[] { 0, 0, 0, 2, 0, 0, 0, 3, 1 }));
            Assert.That(scene.Attr("/Bench/Blade.faceVertexCounts").Value, Is.EqualTo(Variant.From((ArrayOf<int>)[3])));
            Assert.That(
                scene.Attr("/Bench/Blade.faceVertexIndices").Value,
                Is.EqualTo(Variant.From((ArrayOf<int>)[2, 0, 1])));
            UsdAttributeState bias = scene.Attr("/Bench/Blade.bias");
            Assert.That(bias.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(bias.Value, Is.EqualTo(Variant.From(0.625)));
            Assert.That(bias.ConnectionPaths!.Value.ToArray(), Is.EqualTo(connections));
            NodeId drive = scene.Attr("/Bench.drive").NodeId;
            Assert.That(Edges(bias, Scene.ReferenceTypeIds.HasUsdConnection), Is.EqualTo(new[] { drive }));
            UsdRelationshipState relation = MaterializationHarness.ChildrenOfType<UsdRelationshipState>(
                scene.Context, mesh).Single();
            Assert.That(relation.TargetPaths!.Value.ToArray(), Is.EqualTo(targets));
            NodeId bench = scene.Prim("/Bench").NodeId;
            Assert.That(relation.Targets!.Value.ToArray(), Is.EqualTo(new[] { drive, NodeId.Null, bench }));
            Assert.That(
                Edges(relation, Scene.ReferenceTypeIds.HasUsdRelationshipTarget),
                Is.EquivalentTo(new[] { drive, bench }));
            Assert.That(Edges(mesh, Scene.ReferenceTypeIds.HasUsdRelationshipTarget), Is.Empty);

            string directory = Directory.CreateTempSubdirectory("usd-mesh-").FullName;
            try
            {
                string original = Path.Combine(directory, "original.usda");
                string output = Path.Combine(directory, "converted.usda");
                File.WriteAllText(original, input);
                UsdaWriter.WriteToFile(scene.Context.ExportUsdStage(scene.Result), output);
                _ = Native.UsdPluginRegistry.Register(Path.Combine(AppContext.BaseDirectory, "usd", "plugInfo.json"));
                Assert.That(Native.OpenUsdInfo.Version, Is.Not.Empty);
                TestContext.Out.WriteLine("OpenUSD SDK: " + Native.OpenUsdInfo.Version);
                using var source = Native.UsdStage.Open(original);
                using var destination = Native.UsdStage.Open(output);
                Dictionary<string, Native.UsdAttributePropertySnapshot> before = Inspect(source);
                Dictionary<string, Native.UsdAttributePropertySnapshot> after = Inspect(destination);
                Assert.That(after.Keys, Is.EquivalentTo(before.Keys));
                foreach ((string name, Native.UsdAttributePropertySnapshot expected) in before)
                {
                    Native.UsdAttributePropertySnapshot actual = after[name];
                    Assert.That(actual.TypeName, Is.EqualTo(expected.TypeName), name);
                    Assert.That(actual.Value.IsArray, Is.EqualTo(expected.Value.IsArray), name);
                    Assert.That(actual.Value.ElementCount, Is.EqualTo(expected.Value.ElementCount), name);
                    Assert.That(actual.Value.Elements, Is.EqualTo(expected.Value.Elements), name);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }

            NodeId[] Edges(NodeState owner, ExpandedNodeId type)
            {
                var edges = new List<IReference>();
                owner.GetReferences(
                    scene.Context, edges, ExpandedNodeId.ToNodeId(type, scene.Context.NamespaceUris), false);
                return edges.Select(e => ExpandedNodeId.ToNodeId(e.TargetId, scene.Context.NamespaceUris)).ToArray();
            }

            Dictionary<string, Native.UsdAttributePropertySnapshot> Inspect(Native.UsdStage stage)
            {
                Assert.That(stage.GetDefaultPrim().Path, Is.EqualTo("/Bench"));
                Assert.That(stage.Traverse().Select(p => p.Path), Is.EqualTo(scene.Result.PrimsByPath.Keys));
                Assert.That(stage.GetPrim("/Bench").TypeName, Is.EqualTo("Xform"));
                Assert.That(stage.GetPrim("/Bench/Blade").TypeName, Is.EqualTo("Mesh"));
                Assert.That(stage.GetPrim("/Bench/Blade").GetSpecifier(), Is.EqualTo(Native.UsdPrimSpecifier.Def));
                Native.UsdStageLinearUnits units = stage.GetLinearUnits();
                Assert.That(units.IsUpAxisAuthored, Is.True);
                Assert.That(units.UpAxis, Is.EqualTo(Native.UsdStageUpAxis.Z));
                Assert.That(units.IsMetersPerUnitAuthored, Is.True);
                Assert.That(units.MetersPerUnit, Is.EqualTo(0.125));
                var snapshot = stage
                    .GetPrimPropertySnapshot("/Bench/Blade", null, Native.UsdPropertyInspectionLimits.Default);
                Assert.That(snapshot.IsComplete, Is.True);
                Native.UsdPropertySnapshot[] authored = snapshot.Properties.Where(p => p.IsAuthored).ToArray();
                var attrs = authored.OfType<Native.UsdAttributePropertySnapshot>().ToDictionary(a => a.Name);
                string[] names = ["points", "faceVertexCounts", "faceVertexIndices", "bias"];
                Assert.That(attrs.Keys, Is.EquivalentTo(names));
                foreach (Native.UsdAttributePropertySnapshot attr in attrs.Values)
                {
                    Assert.That(attr.ValueState, Is.EqualTo(Native.UsdPropertyValueState.Value), attr.Name);
                    Assert.That(attr.Value.Status, Is.EqualTo(Native.UsdPropertyPreviewStatus.Complete), attr.Name);
                }
                Assert.That(attrs["bias"].Value.Elements.Single(), Is.EqualTo("0.625"));
                Assert.That(attrs["bias"].Connections.Status, Is.EqualTo(Native.UsdPropertyPreviewStatus.Complete));
                Assert.That(attrs["bias"].Connections.Paths, Is.EqualTo(connections));
                var rel = authored.OfType<Native.UsdRelationshipPropertySnapshot>().Single();
                Assert.That(rel.Name, Is.EqualTo("inputs"));
                Assert.That(rel.Targets.Status, Is.EqualTo(Native.UsdPropertyPreviewStatus.Complete));
                Assert.That(rel.Targets.Paths, Is.EqualTo(targets));
                return attrs;
            }
        }
#endif
    }
}
