// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Scene;
using Opc.Ua.OpenUsd.Scene.Conversion;
using Opc.Ua.OpenUsd.Server.Scene;

namespace Opc.Ua.OpenUsd.Tests
{
    [TestFixture]
    public sealed class SceneResourceLimitTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void AtHierarchyDepthLimitAuthorsWholeSceneAndOneMoreLevelIsRejected(bool inVariant)
        {
            (UsdStage stage, _, UsdPrim leaf) = CreateScene(inVariant);
            var options = new UsdMaterializationOptions { MaxHierarchyDepth = 3 };
            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));

            leaf.Children.Add(new UsdPrim("OneMoreLevel", "Xform"));
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxHierarchyDepth (3).");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AtRetainedSampleLimitAuthorsAllSamplesAndOneMoreIsRejected(bool inVariant)
        {
            (UsdStage stage, UsdPrim root, UsdPrim leaf) = CreateScene(inVariant);
            root.Attributes.Add(CreateSampledAttribute());
            UsdAttribute leafAttribute = CreateSampledAttribute();
            leaf.Attributes.Add(leafAttribute);
            var options = new UsdMaterializationOptions { MaxRetainedTimeSamples = 2 };
            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));

            leafAttribute.TimeSamples[1] = UsdValue.From(2.0);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxRetainedTimeSamples (2).");
        }

        [Test]
        public void HostedOptionsExcludeUnmaterializedVariantsFromBothLimits()
        {
            (UsdStage stage, _, UsdPrim leaf) = CreateScene(inVariant: true);
            leaf.Attributes.Add(CreateSampledAttribute());
            var services = new ServiceCollection();
            services.Configure<UsdMaterializationOptions>(options =>
            {
                options.MaterializeComposition = false;
                options.MaxHierarchyDepth = 1;
                options.MaxRetainedTimeSamples = 0;
            });
            using ServiceProvider provider = services.BuildServiceProvider();
            UsdMaterializationOptions options =
                provider.GetRequiredService<IOptions<UsdMaterializationOptions>>().Value;

            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            Assert.That(accepted.Result.PrimsByPath.Keys.Single(), Is.EqualTo("/Root"));
            Assert.That(
                accepted.Context.ExportUsdStage(accepted.Result).RootPrims.Single().VariantSets,
                Is.Empty);
        }

        [Test]
        public void ArrayBudgetTotalsDefaultsAcrossPrimsAndRejectsOneOver()
        {
            (UsdStage stage, UsdPrim root, UsdPrim leaf) = CreateScene(inVariant: false);
            root.Attributes.Add(new UsdAttribute("indices", "int[]") { Value = IntArray(1, 2) });
            var weights = new UsdAttribute("weights", "int[]") { Value = IntArray(3) };
            leaf.Attributes.Add(weights);
            var options = new UsdMaterializationOptions { MaxArrayElements = 3 };

            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));

            weights.Value = IntArray(3, 4);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxArrayElements (3).");
        }

        [Test]
        public void ArrayBudgetCountsGroupedComponentsButNotStandaloneTuple()
        {
            UsdStage stage = UsdaReader.Parse(
                """
                #usda 1.0
                def Xform "Root"
                {
                    float3 offset = (1.0, 2.0, 3.0)
                    color3f[] colors = [(0.25, 0.5, 0.75)]
                    int[] indices = []
                }
                """, "Scene");
            var options = new UsdMaterializationOptions { MaxArrayElements = 3 };

            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));
            Variant colors = accepted.Result.AttributesByPath["/Root.colors"].Value;
            Assert.That(colors.TryGetValue(out MatrixOf<float> matrix), Is.True);
            Assert.That(matrix.Dimensions, Has.Length.EqualTo(2));
            Assert.That(matrix.Dimensions[0], Is.EqualTo(1));
            Assert.That(matrix.Dimensions[1], Is.EqualTo(3));

            stage.RootPrims[0].Attributes.Single(attribute => attribute.Name == "indices").Value = IntArray(1);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxArrayElements (3).");
        }

        [Test]
        public void ArrayBudgetCountsRetainedVariantSamplesOnlyWhenCompositionIsEnabled()
        {
            (UsdStage stage, UsdPrim root, UsdPrim leaf) = CreateScene(inVariant: true);
            UsdValue values = IntArray(1, 2);
            root.Attributes.Add(new UsdAttribute("ids", "int[]") { Value = values });
            var sampled = new UsdAttribute("sampled", "int[]") { Value = values };
            sampled.TimeSamples[0] = values;
            leaf.Attributes.Add(sampled);
            var options = new UsdMaterializationOptions { MaxArrayElements = 6, HistorizeLiveAttributes = false };

            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));
            Assert.That(accepted.Result.HistoricalAccessByPath, Is.Empty);

            sampled.TimeSamples[0] = IntArray(1, 2, 3);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxArrayElements (6).");

            options.MaterializeComposition = false;
            options.MaxArrayElements = 2;
            MaterializedScene withoutVariants = MaterializationHarness.Materialize(stage, options);
            UsdPrim exported = withoutVariants.Context.ExportUsdStage(withoutVariants.Result).RootPrims.Single();
            Assert.That(exported.VariantSets, Is.Empty);
            Assert.That(exported.Attributes.Single().Value, Is.EqualTo(values));
        }

        [Test]
        public void ArrayBudgetCountsOnlyRepresentedMetadataEntries()
        {
            (UsdStage stage, UsdPrim root, _) = CreateScene(inVariant: false);
            root.Attributes.Add(new UsdAttribute("indices", "int[]") { Value = IntArray(1) });
            var entries = new Dictionary<string, UsdValue>(StringComparer.Ordinal)
            {
                ["indices"] = IntArray(2),
                [string.Empty] = IntArray(3, 4, 5)
            };
            root.Metadata["customData"] = UsdValue.FromDictionary(entries);
            var options = new UsdMaterializationOptions { MaxArrayElements = 2 };

            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            UsdPrim exported = accepted.Context.ExportUsdStage(accepted.Result).RootPrims.Single();
            Assert.That(
                exported.Metadata["customData"].TryGetDictionary(out IReadOnlyDictionary<string, UsdValue> metadata),
                Is.True);
            Assert.That(metadata.Keys.Single(), Is.EqualTo("indices"));
            Assert.That(metadata["indices"], Is.EqualTo(IntArray(2)));

            entries["indices"] = IntArray(2, 3);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxArrayElements (2).");
            options.MaterializeMetadata = false;
            options.MaxArrayElements = 1;
            MaterializedScene withoutMetadata = MaterializationHarness.Materialize(stage, options);
            Assert.That(
                withoutMetadata.Context.ExportUsdStage(withoutMetadata.Result).RootPrims.Single().Metadata,
                Is.Empty);
        }

        [Test]
        public void ZeroArrayBudgetAllowsEmptyArraysButRejectsFirstElement()
        {
            (UsdStage stage, UsdPrim root, _) = CreateScene(inVariant: false);
            var attribute = new UsdAttribute("indices", "int[]") { Value = IntArray() };
            root.Attributes.Add(attribute);
            var options = new UsdMaterializationOptions { MaxArrayElements = 0 };
            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));

            attribute.Value = IntArray(1);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxArrayElements (0).");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ValueNestingLimitBoundsGroupedDefaultsAndRetainedSamples(bool sample)
        {
            (UsdStage stage, UsdPrim root, _) = CreateScene(inVariant: false);
            var attribute = new UsdAttribute("colors", "color3f[]");
            root.Attributes.Add(attribute);
            var components = UsdValue.FromTuple(
                new[] { UsdValue.From(0.25), UsdValue.From(0.5), UsdValue.From(0.75) });
            SetValue(UsdValue.FromArray(new[] { components }));
            var options = new UsdMaterializationOptions { MaxValueNestingDepth = 2, MaxArrayElements = 3 };

            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));

            SetValue(UsdValue.FromArray(new[] { UsdValue.FromTuple(new[] { components }) }));
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxValueNestingDepth (2).");

            void SetValue(UsdValue value)
            {
                if (sample)
                {
                    attribute.TimeSamples[0] = value;
                }
                else
                {
                    attribute.Value = value;
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ValueNestingLimitSharesDepthBetweenMetadataDictionariesAndArrays(bool arrayLeaf)
        {
            (UsdStage stage, UsdPrim root, _) = CreateScene(inVariant: false);
            var entries = new Dictionary<string, UsdValue>(StringComparer.Ordinal)
            {
                ["entry"] = arrayLeaf ? IntArray(1) : DictionaryWith(UsdValue.From(1L))
            };
            root.Metadata["customData"] = UsdValue.FromDictionary(entries);
            var options = new UsdMaterializationOptions { MaxValueNestingDepth = 2, MaxArrayElements = 1 };
            MaterializedScene accepted = MaterializationHarness.Materialize(stage, options);
            string snapshot = Export(accepted);
            Assert.That(snapshot, Is.EqualTo(UsdaWriter.Write(stage)));

            entries["entry"] = DictionaryWith(entries["entry"]);
            AssertRejectedWithoutChangingStage(
                accepted, stage, options, snapshot, "Scene exceeds MaxValueNestingDepth (2).");

            options.MaterializeMetadata = false;
            MaterializedScene withoutMetadata = MaterializationHarness.Materialize(stage, options);
            Assert.That(
                withoutMetadata.Context.ExportUsdStage(withoutMetadata.Result).RootPrims.Single().Metadata,
                Is.Empty);
        }

        [TestCase(-1, 0, 0, 1, "MaxHierarchyDepth")]
        [TestCase(257, 0, 0, 1, "MaxHierarchyDepth")]
        [TestCase(1, -1, 0, 1, "MaxRetainedTimeSamples")]
        [TestCase(1, 0, -1, 1, "MaxArrayElements")]
        [TestCase(1, 0, 0, 0, "MaxValueNestingDepth")]
        [TestCase(1, 0, 0, 257, "MaxValueNestingDepth")]
        public void InvalidLimitConfigurationIsRejectedBeforeAttachment(
            int maxDepth,
            int maxSamples,
            int maxArrayElements,
            int maxValueDepth,
            string optionName)
        {
            (SystemContext context, ushort ns, BaseObjectState root) = MaterializationHarness.NewContext();
            var options = new UsdMaterializationOptions
            {
                MaxHierarchyDepth = maxDepth,
                MaxRetainedTimeSamples = maxSamples,
                MaxArrayElements = maxArrayElements,
                MaxValueNestingDepth = maxValueDepth
            };

            ArgumentOutOfRangeException? error = Assert.Throws<ArgumentOutOfRangeException>(
                () => context.MaterializeUsdStage(root, new UsdStage("Empty"), ns, options));
            Assert.That(error!.Message, Does.Contain(optionName));
            Assert.That(MaterializationHarness.ChildrenOfType<BaseInstanceState>(context, root), Is.Empty);
        }

        private static (UsdStage Stage, UsdPrim Root, UsdPrim Leaf) CreateScene(bool inVariant)
        {
            var stage = new UsdStage("Scene");
            var root = new UsdPrim("Root", "Xform");
            stage.AddRootPrim(root);
            var body = new UsdPrim("Body", inVariant ? string.Empty : "Xform");
            if (inVariant)
            {
                var variants = new UsdVariantSet("detail", "Chosen");
                variants.Variants.Add(new UsdPrim("Chosen", string.Empty));
                variants.Variants.Add(body);
                root.VariantSets.Add(variants);
            }
            else
            {
                root.Children.Add(body);
            }
            var leaf = new UsdPrim("Leaf", "Xform");
            body.Children.Add(leaf);
            return (stage, root, leaf);
        }

        private static UsdAttribute CreateSampledAttribute()
        {
            var attribute = new UsdAttribute("angle", "double");
            attribute.TimeSamples[0] = UsdValue.From(1.0);
            return attribute;
        }

        private static UsdValue IntArray(params int[] values)
        {
            return UsdValue.FromArray(Array.ConvertAll(values, value => UsdValue.From((long)value)));
        }

        private static UsdValue DictionaryWith(UsdValue value)
        {
            return UsdValue.FromDictionary(
                new Dictionary<string, UsdValue>(StringComparer.Ordinal) { ["leaf"] = value });
        }

        private static string Export(MaterializedScene scene)
        {
            return UsdaWriter.Write(scene.Context.ExportUsdStage(scene.Result));
        }

        private static void AssertRejectedWithoutChangingStage(
            MaterializedScene accepted,
            UsdStage overLimit,
            UsdMaterializationOptions options,
            string snapshot,
            string diagnostic)
        {
            Assert.That(
                MaterializationHarness.ChildrenOfType<BaseInstanceState>(accepted.Context, accepted.Root).Single(),
                Is.SameAs(accepted.Stage));
            NodeId stageId = accepted.Stage.NodeId;
            accepted.Root.ClearChangeMasks(accepted.Context, includeChildren: true);
            var nodeIdFactory = new Mock<INodeIdFactory>(MockBehavior.Strict);
            accepted.Context.NodeIdFactory = nodeIdFactory.Object;

            ServiceResultException? error = Assert.Throws<ServiceResultException>(() =>
                accepted.Context.MaterializeUsdStage(accepted.Root, overLimit, accepted.Namespace, options));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(error.Message, Does.Contain(diagnostic));
            nodeIdFactory.VerifyNoOtherCalls();
            Assert.That(
                MaterializationHarness.ChildrenOfType<BaseInstanceState>(accepted.Context, accepted.Root).Single(),
                Is.SameAs(accepted.Stage));
            Assert.That(accepted.Root.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
            Assert.That(accepted.Stage.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
            Assert.That(accepted.Stage.NodeId, Is.EqualTo(stageId));
            Assert.That(Export(accepted), Is.EqualTo(snapshot));
        }
    }
}
