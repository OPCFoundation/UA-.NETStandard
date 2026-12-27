// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
#if NET10_0_OR_GREATER
using OpenUsd;
#endif

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Unit tests for <see cref="UsdFileSink"/>: USD text authoring, identifier
    /// validation, value formatting, composition metadata and batching.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    public sealed class UsdFileSinkTests
    {
        private string m_path = string.Empty;

        [SetUp]
        public void SetUp()
        {
            m_path = Path.Combine(Path.GetTempPath(), "usdfilesink-" + Guid.NewGuid().ToString("N") + ".usda");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(m_path))
            {
                File.Delete(m_path);
            }
        }

        private string ReadLayer()
        {
            return File.ReadAllText(m_path);
        }

        [Test]
        public void SetAttributeAuthorsTypedScalarProperty()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "radius", new Variant(2.5));

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("over \"Pump\""));
            Assert.That(layer, Does.Contain("double radius = 2.5000"));
        }

        [TestCase(3e10, int.MaxValue)]
        [TestCase(-3e10, int.MinValue)]
        [TestCase(42.75, 42)]
        [TestCase(-42.75, -42)]
        public void ConvertedUsdIntAuthorsSignedInteger(double converted, int expected)
        {
            Assert.That(VariantConversions.TryCreateUsdInt(converted, out Variant value), Is.True);
            Assert.That(value.TryGetValue(out int integer), Is.True);
            Assert.That(integer, Is.EqualTo(expected));

            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "setpoint", value);

            Assert.That(ReadLayer(), Does.Contain(FormattableString.Invariant($"int setpoint = {expected}\n")));
        }

        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(double.NegativeInfinity)]
        public void NonFiniteConversionDoesNotProduceAUsdInt(double converted)
        {
            Assert.That(VariantConversions.TryCreateUsdInt(converted, out Variant value), Is.False);
            Assert.That(value.IsNull, Is.True);
        }

#if NET10_0_OR_GREATER
        [TestCase(3e10, int.MaxValue)]
        [TestCase(-3e10, int.MinValue)]
        [TestCase(42.75, 42)]
        [Platform("Win,Linux")]
        public void NativeStageReadsConvertedIntFromEmittedLayer(double converted, int expected)
        {
            Assert.That(VariantConversions.TryCreateUsdInt(converted, out Variant value), Is.True);
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "setpoint", value);

            string manifest = Path.Combine(AppContext.BaseDirectory, "usd", "plugInfo.json");
            Assert.That(File.Exists(manifest), Is.True, "The bundled OpenUSD core manifest is required.");
            _ = UsdPluginRegistry.Register(manifest);
            using UsdStage stage = UsdStage.Open(m_path);
            UsdPrimPropertySnapshot snapshot =
                stage.GetPrimPropertySnapshot("/Pump", null, UsdPropertyInspectionLimits.Default);
            Assert.That(snapshot.Properties.Single(), Is.TypeOf<UsdAttributePropertySnapshot>());
            var attribute = (UsdAttributePropertySnapshot)snapshot.Properties.Single();
            Assert.That(attribute.Name, Is.EqualTo("setpoint"));
            Assert.That(attribute.TypeName, Is.EqualTo("int"));
            Assert.That(attribute.ValueState, Is.EqualTo(UsdPropertyValueState.Value));
            Assert.That(attribute.Value.Status, Is.EqualTo(UsdPropertyPreviewStatus.Complete));
            Assert.That(attribute.Value.Elements.Single(), Is.EqualTo(FormattableString.Invariant($"{expected}")));
        }
#endif

        [Test]
        public void SetAttributeDisplayColorAuthorsColor3fArray()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "primvars:displayColor",
                new Variant((ArrayOf<float>)[1f, 0f, 0f]));

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("color3f[] primvars:displayColor = [(1.0000, 0.0000, 0.0000)]"));
        }

        [Test]
        public void SetAttributeNonDisplayColorAuthorsColor3fScalar()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "inputs:emissiveColor",
                new Variant((ArrayOf<float>)[0.1f, 1f, 0.2f]));

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("color3f inputs:emissiveColor = (0.1000, 1.0000, 0.2000)"));
        }

        [Test]
        public void SetAttributeTokenEscapesControlCharacters()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "visibility", new Variant("line1\nline2"));

            string layer = ReadLayer();
            // The newline is escaped so the token value never breaks out of its line.
            Assert.That(layer, Does.Contain("token visibility = \"line1\\nline2\""));
            Assert.That(layer, Does.Not.Contain("line1\nline2"));
        }

        [Test]
        public void NestedPrimPathBuildsHierarchy()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Plant/Line1/Pump", "radius", new Variant(1.0));

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("over \"Plant\""));
            Assert.That(layer, Does.Contain("over \"Line1\""));
            Assert.That(layer, Does.Contain("over \"Pump\""));
        }

        [Test]
        public void InvalidPrimPathIsRejectedAndNothingIsWritten()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("1bad/Pump", "radius", new Variant(1.0));

            Assert.That(File.Exists(m_path), Is.False, "An invalid prim path must not author a layer.");
        }

        [Test]
        public void PrimPathTraversalSegmentIsRejected()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump/../Root", "radius", new Variant(1.0));

            Assert.That(File.Exists(m_path), Is.False, "A '..' path segment must be rejected.");
        }

        [Test]
        public void InvalidPropertyNameIsRejected()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "bad prop", new Variant(1.0));

            Assert.That(File.Exists(m_path), Is.False, "An invalid property name must be rejected.");
        }

        [Test]
        public void ComposePrimReferenceAuthorsPrependReferences()
        {
            var sink = new UsdFileSink(m_path);
            sink.ComposePrim("/Pump", OpenUsdCompositionArc.Reference, "@pump.usda@", active: true);

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("prepend references = @pump.usda@"));
            Assert.That(layer, Does.Contain("active = true"));
        }

        [Test]
        public void ComposePrimPayloadAuthorsPrependPayload()
        {
            var sink = new UsdFileSink(m_path);
            sink.ComposePrim("/Pump", OpenUsdCompositionArc.Payload, "@pump.usda@", active: true);

            Assert.That(ReadLayer(), Does.Contain("prepend payload = @pump.usda@"));
        }

        [Test]
        public void ComposePrimInstanceAuthorsInstanceable()
        {
            var sink = new UsdFileSink(m_path);
            sink.ComposePrim("/Pump", OpenUsdCompositionArc.Instance, "@pump.usda@", active: true);

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("instanceable = true"));
            Assert.That(layer, Does.Contain("prepend references = @pump.usda@"));
        }

        [Test]
        public void ComposePrimInactiveAuthorsActiveFalse()
        {
            var sink = new UsdFileSink(m_path);
            sink.ComposePrim("/Pump", OpenUsdCompositionArc.Child, assetReference: null, active: false);

            Assert.That(ReadLayer(), Does.Contain("active = false"));
        }

        [Test]
        public void UnsafeAssetReferenceIsNotAuthored()
        {
            var sink = new UsdFileSink(m_path);
            sink.ComposePrim("/Pump", OpenUsdCompositionArc.Reference, "bad\"ref", active: true);

            string layer = ReadLayer();
            Assert.That(layer, Does.Not.Contain("references"));
            // The prim itself is still authored (active state), only the unsafe ref is dropped.
            Assert.That(layer, Does.Contain("over \"Pump\""));
        }

        [Test]
        public void TimeSamplesAuthorFrameBlock()
        {
            var sink = new UsdFileSink(m_path);
            var t0 = new DateTime(1970, 1, 1, 0, 0, 1, DateTimeKind.Utc);
            var t1 = new DateTime(1970, 1, 1, 0, 0, 2, DateTimeKind.Utc);
            using (sink.BeginBatch())
            {
                sink.SetTimeSample("/Pump", "radius", t0, new Variant(1.0));
                sink.SetTimeSample("/Pump", "radius", t1, new Variant(2.0));
            }

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("double radius.timeSamples = {"));
            Assert.That(layer, Does.Contain("1.000: 1.0000"));
            Assert.That(layer, Does.Contain("2.000: 2.0000"));
        }

        [Test]
        public void SetAttributeStructuredTransformAuthorsMatrixProperty()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "xformOp:translate",
                new Variant((ArrayOf<double>)[1.0, 2.0, 3.0]));

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("matrix4d xformOp:transform ="));
            Assert.That(layer, Does.Contain("(1.0000, 2.0000, 3.0000, 1.0000)"));
            Assert.That(layer, Does.Not.Contain("double3 xformOp:translate"));
        }

        [Test]
        public void SetAttributeVectorWithMoreThanThreeElementsUsesFirstThree()
        {
            var sink = new UsdFileSink(m_path);
            sink.SetAttribute("/Pump", "xformOp:translate",
                new Variant((ArrayOf<double>)[1.0, 2.0, 3.0, 4.0]));

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("double3 xformOp:translate = (1.0000, 2.0000, 3.0000)"));
        }

        [Test]
        public void TimeSamplesAuthorMatrixTransformFrameBlock()
        {
            var sink = new UsdFileSink(m_path);
            var t0 = new DateTime(1970, 1, 1, 0, 0, 1, DateTimeKind.Utc);
            var t1 = new DateTime(1970, 1, 1, 0, 0, 2, DateTimeKind.Utc);
            using (sink.BeginBatch())
            {
                sink.SetTimeSample("/Pump", "xformOp:translate", t0,
                    new Variant((ArrayOf<double>)[1.0, 2.0, 3.0]));
                sink.SetTimeSample("/Pump", "xformOp:translate", t1,
                    new Variant((ArrayOf<double>)[4.0, 5.0, 6.0]));
            }

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("matrix4d xformOp:transform.timeSamples = {"));
            Assert.That(layer, Does.Contain("1.000:"));
            Assert.That(layer, Does.Contain("(1.0000, 2.0000, 3.0000, 1.0000)"));
            Assert.That(layer, Does.Contain("2.000:"));
            Assert.That(layer, Does.Contain("(4.0000, 5.0000, 6.0000, 1.0000)"));
            Assert.That(layer, Does.Not.Contain("double3 xformOp:translate.timeSamples"));
        }

        [Test]
        public void TimeSampleTransformUsesLatestPriorComponents()
        {
            var sink = new UsdFileSink(m_path);
            var translationTime = new DateTime(1970, 1, 1, 0, 0, 1, DateTimeKind.Utc);
            var rotationTime = new DateTime(1970, 1, 1, 0, 0, 2, DateTimeKind.Utc);
            using (sink.BeginBatch())
            {
                sink.SetTimeSample(
                    "/Pump",
                    "xformOp:translate",
                    translationTime,
                    new Variant((ArrayOf<double>)[1.0, 2.0, 3.0]));
                sink.SetTimeSample(
                    "/Pump",
                    "xformOp:rotateXYZ",
                    rotationTime,
                    new Variant((ArrayOf<double>)[0.0, 0.0, 90.0]));
            }

            string rotationSample = Array.Find(
                ReadLayer().Split('\n'),
                line => line.Contains("2.000:", StringComparison.Ordinal))!;

            Assert.That(rotationSample, Does.Contain("(-1.0000, 0.0000, 0.0000, 0.0000)"));
            Assert.That(rotationSample, Does.Contain("(1.0000, 2.0000, 3.0000, 1.0000)"));
        }

        [Test]
        public void IntegerDefaultsAndTimeSamplesRetainTheirTypeAndValue()
        {
            var sink = new UsdFileSink(m_path);
            var start = new DateTime(1970, 1, 1, 0, 0, 1, DateTimeKind.Utc);
            using (sink.BeginBatch())
            {
                sink.SetAttribute("/Pump", "setpoint", Variant.From(42));
                sink.SetTimeSample("/Pump", "setpoint", start, Variant.From(42));
                sink.SetTimeSample("/Pump", "setpoint", start.AddSeconds(1), Variant.From(int.MinValue));
            }

            string layer = ReadLayer();
            Assert.That(layer, Does.Contain("int setpoint = 42\n"));
            Assert.That(layer, Does.Contain("int setpoint.timeSamples = {"));
            Assert.That(layer, Does.Contain("1.000: 42,\n"));
            Assert.That(layer, Does.Contain("2.000: -2147483648,\n"));
        }

        [Test]
        public void BatchDefersWriteUntilScopeDisposed()
        {
            var sink = new UsdFileSink(m_path);
            IDisposable batch = sink.BeginBatch();
            sink.SetAttribute("/Pump", "radius", new Variant(1.0));

            Assert.That(File.Exists(m_path), Is.False, "Writes must be deferred while a batch is open.");
            batch.Dispose();
            Assert.That(File.Exists(m_path), Is.True, "Closing the batch must flush the layer once.");
            Assert.That(ReadLayer(), Does.Contain("double radius = 1.0000"));
        }

        /// <summary>
        /// Prim paths come from the server. One segment is one nesting level
        /// of the layer, so a path deeper than the limit is not authored.
        /// </summary>
        [Test]
        public void PrimPathDeeperThanTheLimitIsNotAuthored()
        {
            var sink = new UsdFileSink(m_path);
            string tooDeep = PrimPath(UsdFileSink.MaxPrimPathDepth + 1);

            sink.ComposePrim(tooDeep, OpenUsdCompositionArc.Child, null, active: true);
            sink.SetAttribute(tooDeep, "radius", new Variant(1.0));
            sink.SetTimeSample(tooDeep, "radius", DateTime.UtcNow, new Variant(1.0));
            sink.ComposePrim(PrimPath(20000), OpenUsdCompositionArc.Child, null, active: true);

            Assert.That(File.Exists(m_path), Is.False);
        }

        [Test]
        public void PrimPathLongerThanTheLimitIsNotAuthored()
        {
            var sink = new UsdFileSink(m_path);
            string tooLong = "/" + new string('a', UsdFileSink.MaxPrimPathLength);

            sink.ComposePrim(tooLong, OpenUsdCompositionArc.Child, null, active: true);

            Assert.That(File.Exists(m_path), Is.False);
        }

        [Test]
        public void PrimPathAtTheDepthLimitIsAuthoredWithBalancedBlocks()
        {
            var sink = new UsdFileSink(m_path);
            string deepest = PrimPath(UsdFileSink.MaxPrimPathDepth);

            sink.SetAttribute(deepest, "radius", new Variant(2.5));
            sink.SetAttribute("/a/Sibling", "radius", new Variant(1.0));

            string layer = ReadLayer();
            string[] lines = layer.Split('\n');
            Assert.Multiple(() =>
            {
                Assert.That(lines.Count(l => l.TrimStart().StartsWith("over \"", StringComparison.Ordinal)),
                    Is.EqualTo(UsdFileSink.MaxPrimPathDepth + 1));
                Assert.That(lines.Count(l => l.Trim() == "{"), Is.EqualTo(UsdFileSink.MaxPrimPathDepth + 1));
                Assert.That(lines.Count(l => l.Trim() == "}"), Is.EqualTo(UsdFileSink.MaxPrimPathDepth + 1));
                Assert.That(layer, Does.Contain(
                    new string(' ', 4 * UsdFileSink.MaxPrimPathDepth) + "double radius = 2.5000\n"));
                // the sibling is written after the whole subtree of the first child
                Assert.That(layer, Does.Contain("    }\n    over \"Sibling\"\n    {\n        double radius = 1.0000\n    }\n}\n"));
            });
        }

        private static string PrimPath(int depth)
        {
            return "/" + string.Join("/", Enumerable.Repeat("a", depth));
        }
    }
}
