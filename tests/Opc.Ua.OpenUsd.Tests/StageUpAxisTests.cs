// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Scene;
using Opc.Ua.OpenUsd.Scene.Conversion;
using Opc.Ua.OpenUsd.Server.Scene;

namespace Opc.Ua.OpenUsd.Tests
{
    /// <summary>
    /// Verifies portable up-axis authorship through local materialization and export.
    /// </summary>
    [TestFixture]
    public sealed class StageUpAxisTests
    {
        /// <summary>
        /// Asset and comment delimiters are literal text inside a triple-quoted layer document.
        /// </summary>
        [TestCase("contact @studio")]
        [TestCase("assembly #42")]
        public void LayerDocumentDelimitersDoNotHideAuthoredMetadata(string doc)
        {
            UsdStage stage = UsdaReader.Parse(
                "#usda 1.0\n(\n doc = \"\"\"" +
                doc +
                "\"\"\"\n # ignored )\n" +
                " subLayers = [@sample)layer.usda@]\n upAxis = \"Z\"\n defaultPrim = \"Cell\"\n)\n" +
                "def Xform \"Cell\" {}\n", "Source");

            Assert.That(stage.Documentation, Is.EqualTo(doc));
            Assert.That(stage.UpAxis.AuthoredToken, Is.EqualTo("Z"));
            Assert.That(stage.DefaultPrim, Is.EqualTo("Cell"));
        }

        /// <summary>
        /// Distinguishes a source-site fallback from an identical authored opinion.
        /// </summary>
        [TestCase("", null, "Y")]
        [TestCase("(\n# upAxis = \"Y\"\ncustomLayerData = { string upAxis = \"Y\" }\n)\n", null, "Y")]
        [TestCase("(\nupAxis = \"Z\" # explicit\n)\n", "Z", "Z")]
        public void ExportPreservesAuthorshipAcrossSiteFallbacks(string metadata, string? authored, string expected)
        {
            UsdStage source = UsdaReader.Parse("#usda 1.0\n" + metadata + "def Xform \"Cell\" {}\n", "Source", "Z");
            MaterializedScene scene = MaterializationHarness.Materialize(source);
            Assert.That(scene.Stage.UpAxis!.Value, Is.EqualTo("Z"));
            scene.Stage.UpAxis.Value = "Y";
            UsdStage exported = scene.Context.ExportUsdStage(scene.Result);
            Assert.That(exported.UpAxis.ResolvedToken, Is.EqualTo("Z"));
            Assert.That(exported.UpAxis.AuthoredToken, Is.EqualTo(authored));
            string text = UsdaWriter.Write(exported);
            Assert.That(UsdaReader.Parse(text, "SameSite", "Z").UpAxis, Is.EqualTo(exported.UpAxis));
            UsdStage reopened = UsdaReader.Parse(text, "Reopened", "Y");
            Assert.That(reopened.UpAxis.IsAuthorshipKnown, Is.True);
            Assert.That(reopened.UpAxis.AuthoredToken, Is.EqualTo(authored));
            Assert.That(reopened.UpAxis.ResolvedToken, Is.EqualTo(expected));
        }

        /// <summary>
        /// Refuses uninspected or malformed source evidence before opening the destination.
        /// </summary>
        [TestCase(null)]
        [TestCase("upAxis = X")]
        [TestCase("string upAxis = \"Z\"")]
        [TestCase("upAxis = \"Z\"\nupAxis = \"Y\"")]
        [TestCase("subLayers = [@incomplete.usda@")]
        [TestCase("subLayers = [@unbalanced.usda@}")]
        public void UnknownAuthorshipDoesNotReplaceExistingOutput(string? invalid)
        {
            UsdStage source = UsdaReader.Parse("#usda 1.0\n(\n" + (invalid ?? "upAxis = \"Z\"") + "\n)\n", "Source");
            MaterializedScene scene = MaterializationHarness.Materialize(source);
            UsdStage observation = invalid == null
                ? scene.Context.ExportUsdStage(scene.Stage)
                : scene.Context.ExportUsdStage(scene.Result);
            Assert.That(observation.UpAxis.IsAuthorshipKnown, Is.False);
            Assert.That(observation.UpAxis.ResolvedToken, Is.EqualTo(invalid == null ? "Z" : null));
            string target = Path.GetTempFileName();
            try
            {
                File.WriteAllText(target, "previous output");
                Assert.That(() => UsdaWriter.WriteToFile(observation, target),
                    Throws.TypeOf<InvalidOperationException>().With.Message.Contains("upAxis"));
                Assert.That(File.ReadAllText(target), Is.EqualTo("previous output"));
            }
            finally
            {
                File.Delete(target);
            }
        }
    }
}
