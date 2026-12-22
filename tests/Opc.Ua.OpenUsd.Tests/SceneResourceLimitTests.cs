// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

        [TestCase(-1, 0, "MaxHierarchyDepth")]
        [TestCase(257, 0, "MaxHierarchyDepth")]
        [TestCase(1, -1, "MaxRetainedTimeSamples")]
        public void InvalidLimitConfigurationIsRejectedBeforeAttachment(
            int maxDepth,
            int maxSamples,
            string optionName)
        {
            (SystemContext context, ushort ns, BaseObjectState root) = MaterializationHarness.NewContext();
            var options = new UsdMaterializationOptions
            {
                MaxHierarchyDepth = maxDepth,
                MaxRetainedTimeSamples = maxSamples
            };

            var error = Assert.Throws<ArgumentOutOfRangeException>(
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

            var error = Assert.Throws<ServiceResultException>(() =>
                accepted.Context.MaterializeUsdStage(accepted.Root, overLimit, accepted.Namespace, options));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(error.Message, Does.Contain(diagnostic));
            Assert.That(
                MaterializationHarness.ChildrenOfType<BaseInstanceState>(accepted.Context, accepted.Root).Single(),
                Is.SameAs(accepted.Stage));
            Assert.That(accepted.Root.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
            Assert.That(accepted.Stage.NodeId, Is.EqualTo(stageId));
            Assert.That(Export(accepted), Is.EqualTo(snapshot));
        }
    }
}
