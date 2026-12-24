// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Scene;

namespace Opc.Ua.OpenUsd.Tests
{
    /// <summary>
    /// Unit tests for the numeric coercion the portable georeference dual-authoring applies to
    /// a Cesium anchor (§5.8). A vendor stage may author latitude, longitude and height in any
    /// numeric spelling — or as text — and every one of those must yield the same portable
    /// anchor, while a value of a kind that carries no number must fail closed and publish no
    /// anchor at all.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    public sealed class GeoreferenceAnchorCoercionTests
    {
        private const double Latitude = 47.6062;
        private const double Longitude = -122.3321;

        [Test]
        public void MixedNumericCoordinatesRespectTheModelGeoreferenceContract()
        {
            UsdPrim world = TypedGeoreference(
                latitude: UsdValue.From(47.0),
                longitude: UsdValue.From(-122L),
                height: UsdValue.From(56L));

            MaterializedScene scene = MaterializeGeoreference(world);
            List<UsdGeoreferenceApiState> portable = scene.AppliedSchemas<UsdGeoreferenceApiState>("/World");

#if OPENUSD_SCENE_RC2
            Assert.That(portable, Is.Empty);
            GeoreferenceTests.AssertVendorCoordinates(scene, "/World", 47.0, -122.0, 56.0);
#else
            Assert.That(portable, Has.Count.EqualTo(1));
            Assert.That(portable[0].Latitude!.Value, Is.EqualTo(47.0).Within(1e-5));
            Assert.That(portable[0].Longitude!.Value, Is.EqualTo(-122.0).Within(1e-12));
            Assert.That(portable[0].Height!.Value, Is.EqualTo(56.0).Within(1e-12));
#endif
        }

        [Test]
        public void TextCoordinatesRespectTheModelGeoreferenceContract()
        {
#if OPENUSD_SCENE_RC2
            const string authoredType = "string";
#else
            const string authoredType = "double";
#endif
            UsdPrim world = TypedGeoreference(
                latitude: UsdValue.FromString("47.6062"),
                longitude: UsdValue.FromString("-122.3321"),
                height: UsdValue.FromString("56.0"),
                authoredType);

            MaterializedScene scene = MaterializeGeoreference(world);
            List<UsdGeoreferenceApiState> portable = scene.AppliedSchemas<UsdGeoreferenceApiState>("/World");

#if OPENUSD_SCENE_RC2
            Assert.That(portable, Is.Empty);
            Assert.That(scene.Attr("/World.cesium:anchor:latitude").Value, Is.EqualTo(Variant.From("47.6062")));
            Assert.That(scene.Attr("/World.cesium:anchor:longitude").Value, Is.EqualTo(Variant.From("-122.3321")));
            Assert.That(scene.Attr("/World.cesium:anchor:height").Value, Is.EqualTo(Variant.From("56.0")));
#else
            Assert.That(portable, Has.Count.EqualTo(1));
            Assert.That(portable[0].Latitude!.Value, Is.EqualTo(Latitude).Within(1e-12));
            Assert.That(portable[0].Longitude!.Value, Is.EqualTo(Longitude).Within(1e-12));
#endif
        }

        [Test]
        public void AnAnchorWithAnUnparsableComponentPublishesNoPortableAnchor()
        {
            UsdPrim world = TypedGeoreference(
                latitude: UsdValue.FromString("north"),
                longitude: UsdValue.From(Longitude),
                height: UsdValue.From(56.0));

            Assert.That(MaterializeGeoreference(world).AppliedSchemas<UsdGeoreferenceApiState>("/World"), Is.Empty);
        }

        [Test]
        public void AGlobeAnchorMissingItsHeightPublishesNoPortableAnchor()
        {
            var anchor = new UsdPrim("Anchor", "CesiumGlobeAnchorAPI");
            anchor.Attributes.Add(
                new UsdAttribute("cesium:anchor:latitude", "double") { Value = UsdValue.From(Latitude) });
            anchor.Attributes.Add(
                new UsdAttribute("cesium:anchor:longitude", "double") { Value = UsdValue.From(Longitude) });

            var stage = new UsdStage("Test");
            stage.AddRootPrim(anchor);
            MaterializedScene scene = MaterializationHarness.Materialize(stage);

            Assert.That(scene.AppliedSchemas<UsdGlobeAnchorApiState>("/Anchor"), Is.Empty);
        }

        [Test]
        public void GlobeAnchorCoordinatesRespectTheStageGeoreferenceContract()
        {
            var anchor = new UsdPrim("Anchor", "CesiumGlobeAnchorAPI");
            anchor.Attributes.Add(
                new UsdAttribute("cesium:anchor:latitude", "double") { Value = UsdValue.From(Latitude) });
            anchor.Attributes.Add(
                new UsdAttribute("cesium:anchor:longitude", "double") { Value = UsdValue.From(Longitude) });
            anchor.Attributes.Add(
                new UsdAttribute("cesium:anchor:height", "double") { Value = UsdValue.From(56.0) });

            var stage = new UsdStage("Test");
            stage.AddRootPrim(anchor);
            MaterializedScene scene = MaterializationHarness.Materialize(stage);

            List<UsdGlobeAnchorApiState> portable =
                scene.AppliedSchemas<UsdGlobeAnchorApiState>("/Anchor");
#if OPENUSD_SCENE_RC2
            Assert.That(portable, Is.Empty);
            GeoreferenceTests.AssertVendorCoordinates(scene, "/Anchor", Latitude, Longitude, 56.0);
#else
            Assert.That(portable, Has.Count.EqualTo(1));
            Assert.That(portable[0].Height!.Value, Is.EqualTo(56.0).Within(1e-12));
#endif
        }

        private static UsdPrim TypedGeoreference(
            UsdValue latitude, UsdValue longitude, UsdValue height, string type = "double")
        {
            var world = new UsdPrim("World", "CesiumGeoreferencePrim");
            world.Attributes.Add(
                new UsdAttribute("cesium:anchor:latitude", type) { Value = latitude });
            world.Attributes.Add(
                new UsdAttribute("cesium:anchor:longitude", type) { Value = longitude });
            world.Attributes.Add(
                new UsdAttribute("cesium:anchor:height", type) { Value = height });
            return world;
        }

        private static MaterializedScene MaterializeGeoreference(UsdPrim world)
        {
            var stage = new UsdStage("Test");
            stage.AddRootPrim(world);
            return MaterializationHarness.Materialize(stage);
        }
    }
}
