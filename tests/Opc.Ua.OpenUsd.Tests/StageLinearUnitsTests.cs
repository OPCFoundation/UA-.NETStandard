// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Scene;
using Opc.Ua.OpenUsd.Scene.Conversion;
using Opc.Ua.OpenUsd.Server.Scene;

namespace Opc.Ua.OpenUsd.Tests
{
    /// <summary>
    /// Verifies portable Stage scale authorship through local materialization and export.
    /// </summary>
    [TestFixture]
    public sealed class StageLinearUnitsTests
    {
        /// <summary>
        /// Exposes the resolved scale without turning the fallback into an authored opinion.
        /// </summary>
        [TestCase("# metersPerUnit = 8\ncustomLayerData = { double metersPerUnit = 4 }", 0.01, false)]
        [TestCase("metersPerUnit = 1e-2", 0.01, true)]
        [TestCase("metersPerUnit = 0.125", 0.125, true)]
        public void ExportPreservesExplicitAndAbsentScale(string metadata, double resolved, bool authored)
        {
            MaterializedScene scene = MaterializationHarness.Materialize(
                UsdaReader.Parse("#usda 1.0\n(\n" + metadata + "\n)\ndef Xform \"Cell\" {}\n", "Source"));
            Assert.That(scene.Stage.MetersPerUnit!.Value, Is.EqualTo(resolved));
            scene.Stage.MetersPerUnit.Value = 2.0;
            string text = UsdaWriter.Write(scene.Context.ExportUsdStage(scene.Result));
            Assert.That(text.Contains("metersPerUnit =", StringComparison.Ordinal), Is.EqualTo(authored));
            UsdStage reopened = UsdaReader.Parse(text, "Reopened");
            Assert.That(reopened.MetersPerUnit.ResolvedValue, Is.EqualTo(resolved));
            Assert.That(reopened.MetersPerUnit.AuthoredValue, Is.EqualTo(authored ? resolved : null));
        }

        /// <summary>
        /// Refuses uninspected or unsupported scale opinions without applying the fallback.
        /// </summary>
        [TestCase(null)]
        [TestCase("metersPerUnit = 0")]
        [TestCase("metersPerUnit = -2")]
        [TestCase("metersPerUnit = 1e500")]
        [TestCase("metersPerUnit = \"1\"")]
        [TestCase("metersPerUnit = 1\nmetersPerUnit = 1")]
        public void ExportRefusesUnknownScaleAuthorship(string? invalid)
        {
            MaterializedScene scene = MaterializationHarness.Materialize(
                UsdaReader.Parse("#usda 1.0\n(\n" + (invalid ?? "metersPerUnit = 0.125") + "\n)\n", "Source"));
            UsdStage exported = invalid == null
                ? scene.Context.ExportUsdStage(scene.Stage)
                : scene.Context.ExportUsdStage(scene.Result);
            Assert.That(exported.MetersPerUnit.IsAuthorshipKnown, Is.False);
            Assert.That(exported.MetersPerUnit.ResolvedValue, Is.EqualTo(invalid == null ? 0.125 : null));
            if (invalid == null)
            {
                exported.UpAxis = UsdaReader.Parse("#usda 1.0\n", "AxisSource").UpAxis;
            }
            Assert.That(() => UsdaWriter.Write(exported),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("metersPerUnit"));
        }
    }
}
