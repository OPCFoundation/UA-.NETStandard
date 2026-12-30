// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.ISA95.Server.Hosting;
using Opc.Ua.ISA95.Server.Wot;
using Opc.Ua.ISA95.Tests.Common;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;

namespace Opc.Ua.ISA95.Tests.Wot
{
    /// <summary>
    /// OPC 10101-6 CTT observations using the shipped Common declarations.
    /// Positive placement controls omit the incompatible EquipmentLevel and LiveFlow targets.
    /// </summary>
    [TestFixture]
    public sealed class Isa95WotMappingTests
    {
        [Test]
        [Category("CTT-WOTI-CONTEXT-001")]
        public async Task ExpandedTermsCoalesceButConflictingParentsFail()
        {
            using WotDocument line = Equipment("line2", "Line2");
            using WotDocument position = Parse("""
                {
                  "@context": [
                    "http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                    {
                      "p": "http://opcfoundation.org/UA/WoT-ISA95#",
                      "parent": { "@id": "p:partOf", "@type": "@id" },
                      "p:path": { "@id": "p:path", "@container": "@list" }
                    }
                  ],
                  "@type": "p:Equipment", "id": "urn:plant:p07", "p:mapping": "1.1",
                  "http://opcfoundation.org/UA/WoT-ISA95#id": "P-07",
                  "parent": "urn:plant:line2", "isa95:partOf": "urn:plant:line2",
                  "p:path": [{ "isa95:id": "Line\u0032" }]
                }
                """);
            Isa95WotMapping result = await MapAsync(position, line);
            Assert.That(result.References.Count, Is.EqualTo(1));
            Assert.That(result.References[0], Is.EqualTo(
                new Isa95WotReference("urn:plant:line2", ReferenceTypeIds.MadeUpOfEquipment, "urn:plant:p07")));
            using WotDocument conflicting = Parse(position.RootElement.GetRawText().Replace(
                "\"parent\": \"urn:plant:line2\"", "\"parent\": \"urn:plant:line3\"", StringComparison.Ordinal));
            Assert.That(() => m_provider.Inspect(conflicting), Throws.TypeOf<FormatException>());
        }

        [Test]
        [Category("CTT-WOTI-CONTEXT-001")]
        public void ChecksProtectedPrefixAndScopedPropertyDefinitions()
        {
            using WotDocument unrelated = Parse("""
                {"@context":{"isa95":"https://example.org/unrelated#"},"isa95:mapping":"1.1"}
                """);
            Assert.That(m_provider.Inspect(unrelated), Is.EqualTo(Isa95WotDisposition.Annotation));
            using WotDocument conflict = Parse("""
                {"@context":["http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                  {"isa95":"https://example.org/unrelated#"}],"isa95:mapping":"1.1"}
                """);
            Assert.That(() => m_provider.Inspect(conflict), Throws.TypeOf<FormatException>());
            using WotDocument scoped = Equipment("p07", "P-07", """
                "properties":{"LiveFlow":{"@context":{"kind":"https://example.org/unrelated#EquipmentClass"},
                "@type":"kind","type":"number"}}
                """);
            Assert.That(m_provider.Inspect(scoped), Is.EqualTo(Isa95WotDisposition.Instance));
            using WotDocument literal = Parse("""
                {"@context":{"p":"http://opcfoundation.org/UA/WoT-ISA95#"},"@type":"p:Equipment",
                 "id":"urn:plant:p07","p:mapping":"1.1","p:partOf":"urn:plant:line2"}
                """);
            Assert.That(() => m_provider.Inspect(literal), Throws.TypeOf<FormatException>());
        }

        [Test]
        [Category("CTT-WOTI-PROCESSING-001")]
        public async Task RevisionScopeIsPerDocumentAndPreservesOrdinaryForms()
        {
            using WotDocument pump = Parse("""
                {"@context":"http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                 "id":"urn:plant:pump:a","@type":["Thing","isa95:PhysicalAsset"],"isa95:mapping":"2.0",
                 "properties":{"LiveFlow":{"forms":[{"href":"https://example.org/pumps/a/live-flow"}]}}}
                """);
            using WotDocument annotated = Parse("""
                {"@context":"http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                 "id":"urn:plant:p08","@type":"isa95:Equipment","uav:profile":"WoT-ISA95Hierarchy"}
                """);
            using WotDocument line = Equipment("line2", "Line2");
            var known = new Isa95WotMappingProvider(knownUnsupportedRevisions: ["2.0"]);
            Assert.That(known.Inspect(pump), Is.EqualTo(Isa95WotDisposition.Unsupported));
            Assert.That(m_provider.Inspect(pump), Is.EqualTo(Isa95WotDisposition.UnknownScope));
            Assert.That(m_provider.Inspect(annotated), Is.EqualTo(Isa95WotDisposition.Annotation));
            Assert.That(() => m_provider.Inspect(pump, true), Throws.TypeOf<FormatException>());
            Isa95WotMapping model = await MapAsync(pump, annotated, line);
            Assert.That(model.Identities.Count, Is.EqualTo(1));
            Assert.That(model.Identities[0], Is.EqualTo("urn:plant:line2"));
            ArrayOf<Isa95WotSource> replay = model.Reemit();
            try
            {
                Assert.That(replay[0].Document.Utf8Json.Span.SequenceEqual(pump.Utf8Json.Span), Is.True);
            }
            finally
            {
                Dispose(replay);
            }
        }

        [TestCase("\"isa95:path\":[]")]
        [TestCase("\"isa95:partOf\":null")]
        [TestCase("\"isa95:partOf\":\"./line2\",\"base\":\"https://example.org/\"")]
        [TestCase("\"isa95:id\":\"P-08\"")]
        [TestCase("\"properties\":{\"Flow\":{\"forms\":[{\"isa95:mapping\":\"1.1\"}]}}")]
        [TestCase("\"properties\":{\"Flow\":{\"@type\":\"isa95:PhysicalAssetProperty\"}}")]
        [Category("CTT-WOTI-PROCESSING-001")]
        public void RejectsInvalidLocationsValuesAndDuplicates(string invalid)
        {
            using WotDocument document = Equipment("p07", "P-07", invalid);
            Assert.That(() => m_provider.Inspect(document, true), Throws.TypeOf<FormatException>());
        }

        [TestCase("\"isa95:mapping\":1.1,\"@type\":\"isa95:Equipment\"")]
        [TestCase("\"isa95:mapping\":\"1.1\",\"@type\":[\"isa95:Equipment\",\"isa95:Equipment\"]")]
        [TestCase("\"isa95:mapping\":\"1.1\",\"@type\":[\"isa95:Equipment\",\"isa95:PhysicalAsset\"]")]
        [TestCase("\"isa95:mapping\":\"1.1\",\"@type\":[\"isa95:Area\",\"isa95:Site\"]")]
        [TestCase("\"isa95:mapping\":\"1.1\"")]
        [TestCase("\"properties\":{\"p\":{\"isa95:mapping\":\"1.1\"}}")]
        [TestCase("\"isa95:mapping\":\"1.1\",\"@type\":[\"tm:ThingModel\",\"isa95:Other\"]")]
        [TestCase("\"isa95:mapping\":\"1.1\",\"@type\":[\"isa95:EquipmentClass\",\"isa95:Other\"]")]
        [TestCase("\"isa95:mapping\":\"1.1\",\"@type\":[\"tm:ThingModel\",\"isa95:Equipment\"]," +
            "\"isa95:roleId\":\"urn:plant:p07\"")]
        [Category("CTT-WOTI-PROCESSING-001")]
        public void AuthoringRejectsInvalidDeclarations(string members)
        {
            using WotDocument document = Parse($$"""
                {"@context":"http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                 "id":"urn:plant:p07",{{members}}}
                """);
            Assert.That(() => m_provider.Inspect(document, true), Throws.TypeOf<FormatException>());
        }

        [Test]
        [Category("CTT-WOTI-MODEL-001")]
        [Category("CTT-WOTI-IDENTITY-001")]
        public async Task TemplateBindsTypedDeviceWithoutCreatingAClass()
        {
            var fixture = new Isa95CommonTestContext();
            ushort plant = fixture.NamespaceUris.GetIndexOrAppend("https://example.org/plant/");
            using WotDocument template = Parse("""
                {"@context":["http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                  {"plant":"https://example.org/plant/"}],
                 "@type":["tm:ThingModel","uav:objectType","isa95:PhysicalAsset"],"isa95:mapping":"1.1",
                 "uav:id":"nsu=https://example.org/plant/;i=1001","uav:browseName":"plant:PumpType"}
                """);
            var model = new Isa95WotSource(template, new Uri("https://example.org/pump.tm.json"));
            Assert.That(m_provider.Inspect(template), Is.EqualTo(Isa95WotDisposition.Template));
            Isa95WotMapping empty = await m_provider.MapAsync(fixture.Context, InstanceUri, [model]);
            Assert.That(empty.Identities.IsEmpty, Is.True);
            using WotDocument device = Parse("""
                {"@context":["http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                  {"plant":"https://example.org/plant/"}],
                 "id":"urn:plant:pump:a","@type":["Thing","plant:PumpType","isa95:PhysicalAsset"],
                 "isa95:mapping":"1.1","isa95:id":"Asset-A","isa95:roleId":"urn:plant:asset:a",
                 "uav:browseName":"plant:Pump-A","links":[{"rel":"type","href":"./pump.tm.json"}]}
                """);
            var location = new Uri("https://example.org/asset-a.td.json");
            Isa95WotMapping result = await m_provider.MapAsync(
                fixture.Context, InstanceUri, [new Isa95WotSource(device, location), model]);
            BaseObjectState asset = Object(result, "asset:a");
            BaseObjectState pump = Object(result, "pump:a");
            Assert.That(asset, Is.TypeOf<PhysicalAssetState>());
            Assert.That(pump.TypeDefinitionId, Is.EqualTo(new NodeId(1001, plant)));
            Assert.That(asset.ReferenceExists(Ua.ReferenceTypeIds.Organizes, false, pump.NodeId), Is.True);
            Assert.That(result.Associations[0], Is.EqualTo(
                new Isa95WotAssociation("urn:plant:asset:a", "urn:plant:pump:a")));
            using WotDocument incompatible = Parse(device.RootElement.GetRawText()
                .Replace("isa95:PhysicalAsset", "isa95:Equipment", StringComparison.Ordinal));
            await Assert.ThatAsync(async () => await m_provider.MapAsync(
                fixture.Context, InstanceUri, [model, new Isa95WotSource(incompatible, location)]),
                Throws.TypeOf<FormatException>().With.Message.Contains("Thing Model"));
        }

        [Test]
        [Category("CTT-WOTI-LINKS-001")]
        [Category("CTT-WOTI-COMPARISON-001")]
        public async Task InverseAndForwardTypedLinksRoundTripAsOneParent()
        {
            using WotDocument line = Equipment("line2", "Line2", """
                "links":[{"rel":"isa95-ua:MadeUpOfEquipment","href":"urn:plant:p07"}]
                """);
            using WotDocument position = Equipment("p07", "P-07", """
                "links":[{"rel":"isa95-ua:ContainedByEquipment","href":"urn:plant:line2",
                          "uav:refId":"nsu=http://www.OPCFoundation.org/UA/2013/01/ISA95;i=5115"}],
                "isa95:partOf":"urn:plant:line2","isa95:path":[{"isa95:id":"Line2"}],"extra":"retain"
                """);
            Isa95WotMapping actual = await MapAsync(position, line);
            Assert.That(actual.References.Count, Is.EqualTo(1));
            var context = new Isa95CommonTestContext();
            Assert.That(Object(actual, "line2").ReferenceExists(
                context.Resolve(ReferenceTypeIds.MadeUpOfEquipment), false, Object(actual, "p07").NodeId), Is.True);
            using WotDocument plain = Equipment("p07", "P-07");
            Isa95WotMapping typed = await MapAsync(line, plain);
            Assert.That(actual.HasSameModel(typed), Is.True);
            using WotDocument bareLine = Equipment("line2", "Line2");
            Isa95WotMapping unplaced = await MapAsync(bareLine, plain);
            Assert.That(actual.HasSameModel(unplaced), Is.False);
            ArrayOf<Isa95WotSource> replay = actual.Reemit();
            try
            {
                Assert.That(replay[0].Document.RootElement.GetProperty("extra").GetString(), Is.EqualTo("retain"));
                Isa95WotMapping rebuilt = await m_provider.MapAsync(context.Context, InstanceUri, replay);
                Assert.That(actual.HasSameModel(rebuilt), Is.True);
            }
            finally
            {
                Dispose(replay);
            }
        }

        [TestCase("isa95-ua:ContainedByEquipment", "urn:plant:missing", 5115)]
        [TestCase("isa95-ua:MadeUpOfEquipment", "urn:plant:line2", 5115)]
        [TestCase("isa95-ua:ContainedByEquipment", "urn:plant:line2", 4914)]
        [TestCase("isa95-ua:ContainedByEquipment", "urn:plant:line3", 5115)]
        [Category("CTT-WOTI-LINKS-001")]
        public async Task RejectsUnresolvedReversedOrContradictoryLinks(string rel, string target, int reference)
        {
            using WotDocument line = Equipment("line2", "Line2");
            using WotDocument other = Equipment("line3", "Line3");
            using WotDocument position = Equipment("p07", "P-07", $$"""
                "isa95:partOf":"urn:plant:line2",
                "links":[{"rel":"{{rel}}","href":"{{target}}",
                "uav:refId":"nsu=http://www.OPCFoundation.org/UA/2013/01/ISA95;i={{reference}}"}]
                """);
            await Assert.ThatAsync(
                async () => await MapAsync(position, other, line), Throws.TypeOf<FormatException>());
        }

        [TestCase("Equipment", "Enterprise", "EquipmentLevel")]
        [TestCase("Equipment", "ProductionLine", "EquipmentLevel")]
        [TestCase("EquipmentClass", "ProductionUnit", "EquipmentLevel")]
        [Category("CTT-WOTI-LEVEL-001")]
        public async Task RejectsConflictingPropertyTypeTargets(string kind, string level, string cause)
        {
            using WotDocument line = Parse($$"""
                {"@context":"http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                 "id":"urn:plant:line2","@type":["isa95:{{kind}}","isa95:{{level}}"],
                 "isa95:mapping":"1.1","isa95:id":"Line2"}
                """);
            Assert.That(m_provider.Inspect(line, true), Is.EqualTo(Isa95WotDisposition.Instance));
            await Assert.ThatAsync(async () => await MapAsync(line),
                Throws.TypeOf<FormatException>().With.Message.Contains("urn:plant:line2")
                    .And.Message.Contains(cause).And.Message.Contains("PropertyType"));
        }

        [Test]
        [Category("CTT-WOTI-LIVE-001")]
        public async Task RejectsIncompatibleAssetPropertyBeforePublishingTheGroup()
        {
            var fixture = new Isa95CommonTestContext();
            var services = new ServiceCollection();
            using (WotDocument line = Equipment("line2", "Line2"))
            using (WotDocument asset = Thing("asset:a", "Asset-A", "PhysicalAsset", """
                "properties":{"LiveFlow":{"@type":"isa95:PhysicalAssetProperty","type":"number",
                "forms":[{"op":"readproperty","href":"https://example.org/pumps/a/live-flow"}]}}
                """))
            {
                services.AddOpcUa().AddServer(_ => { }).AddIsa95Server()
                    .WithWotMapping(InstanceUri, [new Isa95WotSource(line), new Isa95WotSource(asset)]);
            }
            await using ServiceProvider provider = services.BuildServiceProvider();
            IIsa95ModelConfigurator configurator = provider.GetRequiredService<IIsa95ModelConfigurator>();
            await Assert.ThatAsync(async () => await configurator.ConfigureAsync(fixture.CreateBuilder(), default),
                Throws.TypeOf<FormatException>().With.Message.Contains("urn:plant:asset:a")
                    .And.Message.Contains("ISA95PropertyType"));
            Assert.That(fixture.RegisterCount, Is.Zero);
            Assert.That(fixture.Root.FindChild(
                fixture.Context, new QualifiedName("ISA95WoT", fixture.InstanceNamespaceIndex)), Is.Null);
        }

        [Test]
        [Category("CTT-WOTI-PATH-001")]
        public async Task QualifiedPathResolvesOnlyImmediateChildren()
        {
            using WotDocument area = Equipment("area:a", "Area A");
            using WotDocument line = Equipment("line2", "Line2", "\"isa95:path\":[{\"isa95:id\":\"Area A\"}]");
            using WotDocument cell = Equipment("cell7", "Cell7", "\"isa95:partOf\":\"urn:plant:line2\"");
            using WotDocument other = Equipment("line3", "Line2", "\"uav:id\":\"nsu=urn:test:isa95:instance;i=703\"");
            using WotDocument position = Equipment("p07", "P-07", """
                "isa95:path":[{"@id":"urn:plant:area:a"},{"isa95:id":"Line2"},{"isa95:id":"Cell7"}]
                """);
            Isa95WotMapping result = await MapAsync(position, other, cell, line, area);
            Assert.That(result.References.Contains(new Isa95WotReference(
                "urn:plant:cell7", ReferenceTypeIds.MadeUpOfEquipment, "urn:plant:p07")), Is.True);
            using WotDocument ambiguous = Equipment("p07", "P-07", """
                "isa95:path":[{"isa95:id":"Line2"},{"isa95:id":"Cell7"}]
                """);
            await Assert.ThatAsync(async () => await MapAsync(ambiguous, other, cell, line, area),
                Throws.TypeOf<FormatException>().With.Message.Contains("ambiguous"));
            using WotDocument skipped = Equipment("p07", "P-07", """
                "isa95:path":[{"@id":"urn:plant:area:a"},{"isa95:id":"Cell7"}]
                """);
            await Assert.ThatAsync(async () => await MapAsync(skipped, cell, line, area),
                Throws.TypeOf<FormatException>());
        }

        [TestCase("\"isa95:path\":[{\"isa95:id\":\"line2\"}]")]
        [TestCase("\"isa95:path\":[{\"isa95:id\":\"Line%32\"}]")]
        [TestCase("\"isa95:path\":[{\"isa95:id\":\"Line2\",\"@type\":\"isa95:Enterprise\"}]")]
        [TestCase("\"isa95:path\":[{\"isa95:id\":\"Line2\"},{\"isa95:id\":\"Line2\"}]")]
        [TestCase("\"isa95:partOf\":\"urn:plant:p07\"")]
        [TestCase("\"isa95:partOf\":\"urn:plant:drive\"")]
        [Category("CTT-WOTI-PATH-001")]
        public async Task RejectsInvalidSelectorsAndContainmentCycles(string request)
        {
            using WotDocument line = Equipment("line2", "Line2");
            using WotDocument position = Equipment("p07", "P-07", request);
            using WotDocument drive = Equipment("drive", "Drive", "\"isa95:partOf\":\"urn:plant:p07\"");
            await Assert.ThatAsync(
                async () => await MapAsync(drive, position, line), Throws.TypeOf<FormatException>());
        }

        [Test]
        [Category("CTT-WOTI-ASSOCIATION-001")]
        public async Task AForwardOrganizesLinkAloneDoesNotIdentifyADevice()
        {
            using WotDocument plain = Thing("asset:a", "Asset-A", "PhysicalAsset", """
                "links":[{"rel":"ua:Organizes","href":"urn:plant:p07"}]
                """);
            using WotDocument equipment = Equipment("p07", "P-07");
            Isa95WotMapping explicitLink = await MapAsync(plain, equipment);
            Assert.That(explicitLink.Associations.IsEmpty, Is.True);
            Assert.That(explicitLink.References[0].ReferenceTypeId,
                Is.EqualTo(new ExpandedNodeId(Ua.ReferenceTypeIds.Organizes)));
            using WotDocument combined = Parse("""
                {"@context":"http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld",
                 "id":"urn:plant:pump:a","title":"Pump-A","@type":["Thing","ua:BaseObjectType","isa95:PhysicalAsset"],
                 "isa95:mapping":"1.1","isa95:roleId":"urn:plant:asset:a","isa95:id":"Asset-A"}
                """);
            Isa95WotMapping verified = await MapAsync(combined);
            BaseObjectState asset = Object(verified, "asset:a");
            BaseObjectState pump = Object(verified, "pump:a");
            Assert.That(asset.RemoveReference(Ua.ReferenceTypeIds.Organizes, false, pump.NodeId), Is.True);
            pump.AddReference(Ua.ReferenceTypeIds.Organizes, false, asset.NodeId);
            Assert.That(() => verified.Reemit(), Throws.InvalidOperationException);
        }

        [Test]
        [Category("CTT-WOTI-EXPORT-001")]
        public async Task ModelExportPreservesTypedReferencesThroughNodeSetExchange()
        {
            var fixture = new Isa95CommonTestContext();
            using WotDocument line = Equipment("line2", "Line2");
            using WotDocument position = Equipment("p07", "P-07", "\"isa95:partOf\":\"urn:plant:line2\"");
            Isa95WotMapping mapping = await m_provider.MapAsync(fixture.Context, InstanceUri,
                [new Isa95WotSource(line), new Isa95WotSource(position)]);
            WotConversionResult<WotDocumentSet> result = await mapping.ExportModelAsync("plant");
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            WotConversionResult<Ua.Export.UANodeSet> rebuilt = await WotNodeSetConverter.ToNodeSetAsync(documents);
            Assert.That(rebuilt.Success, Is.True, string.Join("; ", rebuilt.Diagnostics));
            var expected = new Ua.Export.UANodeSet();
            expected.Export(fixture.Context, mapping.Root);
            Assert.That(WotNodeSetConverter.CompareDocumentSet(expected, rebuilt.Value!).AreEquivalent, Is.True);
        }

        [Test]
        [Category("CTT-WOTI-MOVE-001")]
        public async Task ReplacementWithdrawsOnlyItsOwnContribution()
        {
            var fixture = new Isa95CommonTestContext();
            var location = new Uri("https://example.org/position.td.json");
            using WotDocument first = Equipment("line2", "Line2");
            using WotDocument second = Equipment("line3", "Line3");
            const string identity = "\"uav:id\":\"nsu=urn:test:isa95:instance;i=72\"";
            using WotDocument position = Equipment("p07", "P-07", identity + """
                ,"isa95:partOf":"urn:plant:line2","isa95:path":[{"@id":"urn:plant:line2"}]
                """);
            using WotDocument moved = Equipment("p07", "P-07", identity + """
                ,"isa95:partOf":"urn:plant:line3","isa95:path":[{"@id":"urn:plant:line3"}]
                """);
            using WotDocument unplaced = Equipment("p07", "P-07", identity);
            ArrayOf<Isa95WotSource> sources =
                [new Isa95WotSource(first), new Isa95WotSource(second), new Isa95WotSource(position, location)];
            Isa95WotMapping initial = await m_provider.MapAsync(fixture.Context, InstanceUri, sources);
            Isa95WotMapping next = await initial.ReplaceAsync(m_provider, location, moved);
            Assert.That(Object(next, "p07").NodeId, Is.EqualTo(Object(initial, "p07").NodeId));
            Assert.That(next.References[0].Source, Is.EqualTo("urn:plant:line3"));
            Assert.That(initial.References[0].Source, Is.EqualTo("urn:plant:line2"));
            Isa95WotMapping removed = await next.ReplaceAsync(m_provider, location, unplaced);
            Assert.That(removed.References.IsEmpty, Is.True);
            Assert.That(removed.Identities.Count, Is.EqualTo(3));
            Isa95WotMapping shared = await m_provider.MapAsync(
                fixture.Context, InstanceUri, sources.AddItem(new Isa95WotSource(position)));
            Isa95WotMapping retained = await shared.ReplaceAsync(m_provider, location, unplaced);
            Assert.That(initial.HasSameModel(retained), Is.True);
            await Assert.ThatAsync(async () => await shared.ReplaceAsync(m_provider, location, moved),
                Throws.TypeOf<FormatException>().With.Message.Contains("placement"));
            Assert.That(initial.HasSameModel(shared), Is.True);
        }

        [Test]
        [Category("CTT-WOTI-MOVE-001")]
        public async Task MovingPositionPreservesIndependentFactsAndRefusesIdentityReassignment()
        {
            var fixture = new Isa95CommonTestContext();
            var location = new Uri("https://example.org/position.td.json");
            const string identity = "\"uav:id\":\"nsu=urn:test:isa95:instance;i=72\"";
            using WotDocument first = Equipment("line2", "Line2");
            using WotDocument second = Equipment("line3", "Line3");
            using WotDocument maintenance = Equipment("maintenance", "Maintenance", """
                "links":[{"rel":"ua:Organizes","href":"urn:plant:p07"}]
                """);
            using WotDocument position = Equipment("p07", "P-07", identity + """
                ,"isa95:partOf":"urn:plant:line2","isa95:path":[{"isa95:id":"Line2"}]
                """);
            using WotDocument moved = Equipment("p07", "P-07", identity + """
                ,"isa95:partOf":"urn:plant:line3","isa95:path":[{"isa95:id":"Line3"}]
                """);
            using WotDocument unplaced = Equipment("p07", "P-07", identity);
            using WotDocument other = Equipment("p08", "P-08", identity);
            ArrayOf<Isa95WotSource> sources =
                [new Isa95WotSource(first), new Isa95WotSource(second), new Isa95WotSource(position, location)];
            Isa95WotMapping initial = await m_provider.MapAsync(fixture.Context, InstanceUri,
                sources.AddItem(new Isa95WotSource(maintenance)));
            Isa95WotMapping next = await initial.ReplaceAsync(m_provider, location, moved);
            Isa95WotMapping detached = await next.ReplaceAsync(m_provider, location, unplaced);
            NodeId id = Object(initial, "p07").NodeId;
            foreach (Isa95WotMapping snapshot in new[] { next, detached })
            {
                Assert.That(Object(snapshot, "p07").NodeId, Is.EqualTo(id));
                Assert.That(Object(snapshot, "line2").NodeId, Is.EqualTo(Object(initial, "line2").NodeId));
                Assert.That(Object(snapshot, "line3").NodeId, Is.EqualTo(Object(initial, "line3").NodeId));
                Assert.That(Object(snapshot, "maintenance").ReferenceExists(
                    Ua.ReferenceTypeIds.Organizes, false, id), Is.True);
            }
            Assert.That(next.References.Count, Is.EqualTo(2));
            Assert.That(next.References.Contains(new Isa95WotReference(
                "urn:plant:line3", ReferenceTypeIds.MadeUpOfEquipment, "urn:plant:p07")), Is.True);
            Assert.That(detached.References.Count, Is.EqualTo(1));
            await Assert.ThatAsync(async () => await detached.ReplaceAsync(m_provider, location, other),
                Throws.TypeOf<FormatException>().With.Message.Contains("urn:plant:p07"));
            Assert.That(Object(detached, "maintenance").ReferenceExists(
                Ua.ReferenceTypeIds.Organizes, false, id), Is.True);
            Isa95WotMapping standalone = await m_provider.MapAsync(fixture.Context, InstanceUri, sources);
            await Assert.ThatAsync(async () => await standalone.ReplaceAsync(m_provider, location, other),
                Throws.TypeOf<FormatException>().With.Message.Contains("cannot reassign"));
            Assert.That(Object(standalone, "p07").NodeId, Is.EqualTo(id));
            Assert.That((await detached.ReplaceAsync(m_provider, location, position)).HasSameModel(initial), Is.True);
        }

        [Test]
        [Category("CTT-WOTI-IDENTITY-001")]
        public async Task ExplicitPortableIdentitiesMustAgreeByNamespaceAndName()
        {
            using WotDocument first = Equipment("p07", "P-07", """
                "uav:browseName":"nsu=urn:test:isa95:instance;P-07","uav:id":"nsu=urn:test:isa95:instance;i=72"
                """);
            using WotDocument second = Equipment("p07", "P-07");
            Isa95WotMapping result = await MapAsync(second, first);
            Assert.That(Object(result, "p07").NodeId, Is.EqualTo(new NodeId(72, 1)));
            using WotDocument collision = Equipment("p08", "P-08", "\"uav:id\":\"nsu=urn:test:isa95:instance;i=72\"");
            await Assert.ThatAsync(async () => await MapAsync(first, collision),
                Throws.TypeOf<FormatException>().With.Message.Contains("collision"));
            using WotDocument changed = Equipment("p07", "P-07", "\"uav:browseName\":\"isa95-ua:P-07\"");
            await Assert.ThatAsync(async () => await MapAsync(first, changed), Throws.TypeOf<FormatException>());
        }

        [Test]
        [Category("CTT-WOTI-LINKS-001")]
        public async Task HostingRegistersOnlyTheCompleteTypedSubtree()
        {
            var services = new ServiceCollection();
            var fixture = new Isa95CommonTestContext();
            using WotDocument line = Equipment("line2", "Line2");
            using WotDocument position = Equipment("p07", "P-07", "\"isa95:partOf\":\"urn:plant:line2\"");
            services.AddOpcUa().AddServer(_ => { }).AddIsa95Server()
                .WithWotMapping(InstanceUri, [new Isa95WotSource(position), new Isa95WotSource(line)]);
            await using ServiceProvider provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IIsa95ModelConfigurator>()
                .ConfigureAsync(fixture.CreateBuilder(), default);
            Assert.That(fixture.RegisterCount, Is.EqualTo(1));
            BaseInstanceState root = fixture.Root.FindChildWithQualifiedName(
                fixture.Context, new QualifiedName("ISA95WoT", fixture.InstanceNamespaceIndex))!;
            BaseInstanceState child = root.FindChildWithQualifiedName(
                fixture.Context, new QualifiedName("P-07", fixture.InstanceNamespaceIndex))!;
            Assert.That(child.TypeDefinitionId, Is.EqualTo(fixture.Resolve(ObjectTypeIds.EquipmentType)));
        }

        [Test]
        [Category("CTT-WOTI-ASSETS-001")]
        public async Task AssignmentHasOneOwnerAndDoesNotImplyContainmentOrHistory()
        {
            using WotDocument position = Equipment("p07", "P-07", "\"isa95:implementedBy\":\"urn:plant:asset:a\"");
            using WotDocument asset = Thing("asset:a", "Asset-A", "PhysicalAsset", """
                "links":[{"rel":"isa95-ua:MadeUpOfPhysicalAsset","href":"urn:plant:component"}]
                """);
            using WotDocument part = Thing("component", "Motor", "PhysicalAsset");
            Isa95WotMapping initial = await MapAsync(position, asset, part);
            Assert.That(initial.References.Count, Is.EqualTo(2));
            Assert.That(initial.References.Contains(new Isa95WotReference(
                "urn:plant:p07", ReferenceTypeIds.ImplementedBy, "urn:plant:asset:a")), Is.True);
            Assert.That(initial.References.Contains(new Isa95WotReference(
                "urn:plant:asset:a", ReferenceTypeIds.MadeUpOfPhysicalAsset, "urn:plant:component")), Is.True);
            using WotDocument conflict = Equipment("p08", "P-08", """
                "links":[{"rel":"isa95-ua:ImplementedBy","href":"urn:plant:asset:a"}]
                """);
            await Assert.ThatAsync(async () => await MapAsync(position, asset, part, conflict),
                Throws.TypeOf<FormatException>().With.Message.Contains("assignment"));
            using WotDocument next = Equipment("p07", "P-07", "\"isa95:implementedBy\":\"urn:plant:asset:b\"");
            using WotDocument second = Thing("asset:b", "Asset-B", "PhysicalAsset");
            Isa95WotMapping updated = await MapAsync(next, asset, second, part);
            Assert.That(Object(updated, "p07").NodeId, Is.EqualTo(Object(initial, "p07").NodeId));
            Assert.That(updated.References.Contains(new Isa95WotReference(
                "urn:plant:p07", ReferenceTypeIds.ImplementedBy, "urn:plant:asset:b")), Is.True);
            Assert.That(updated.References.Contains(new Isa95WotReference(
                "urn:plant:p07", ReferenceTypeIds.ImplementedBy, "urn:plant:asset:a")), Is.False);
        }

        [Test]
        [Category("CTT-WOTI-CLASSES-001")]
        [Category("CTT-WOTI-PROPERTIES-001")]
        public async Task MembershipPropagatesTypedReadOnlyConstantsAndRejectsConflicts()
        {
            var fixture = new Isa95CommonTestContext();
            using WotDocument position = Equipment("p07", "P-07", """
                "isa95:definedBy":["urn:plant:class","urn:plant:class","urn:plant:second"]
                """);
            using WotDocument first = Rating("class", 120);
            using WotDocument second = Rating("second", 120);
            Isa95WotMapping mapping = await MapAsync(position, first, second);
            Assert.That(mapping.References.Count, Is.EqualTo(2));
            var name = new QualifiedName("RatedFlow", fixture.InstanceNamespaceIndex);
            var declaration = (BaseVariableState)Object(mapping, "class")
                .FindChildWithQualifiedName(fixture.Context, name)!;
            var occurrence = (BaseVariableState)Object(mapping, "p07")
                .FindChildWithQualifiedName(fixture.Context, name)!;
            Assert.That(declaration, Is.TypeOf<EquipmentClassPropertyState>());
            Assert.That(occurrence, Is.TypeOf<EquipmentPropertyState>());
            Assert.That(occurrence.ReferenceTypeId, Is.EqualTo(fixture.Resolve(ReferenceTypeIds.HasISA95Property)));
            Assert.That(occurrence.NodeId, Is.Not.EqualTo(declaration.NodeId));
            Assert.That(occurrence.AccessLevel, Is.EqualTo(AccessLevels.CurrentRead));
            Assert.That(occurrence.Value.TryGetValue(out double rate), Is.True);
            Assert.That(rate, Is.EqualTo(120));
            var units = (BaseVariableState)occurrence.FindChild(
                fixture.Context, new QualifiedName(Ua.BrowseNames.EngineeringUnits))!;
            Assert.That(units.Value.TryGetStructure<EUInformation>(out EUInformation? metadata), Is.True);
            Assert.That(metadata!.DisplayName.Text, Is.EqualTo("L/min"));
            using WotDocument conflict = Rating("second", 125);
            await Assert.ThatAsync(async () => await MapAsync(first, position, conflict),
                Throws.TypeOf<FormatException>().With.Message.Contains("RatedFlow"));
        }

        [TestCase("\"readOnly\":false,\"const\":120")]
        [TestCase("\"readOnly\":true")]
        [TestCase("\"readOnly\":true,\"const\":120,\"maximum\":119")]
        [Category("CTT-WOTI-CLASSES-001")]
        public void ClassConstantMustSatisfyItsDeclaredSchema(string fields)
        {
            using WotDocument invalid = Thing("class", "PumpClass", "EquipmentClass", $$$"""
                "properties":{"RatedFlow":{"@type":"isa95:EquipmentClassProperty","type":"number",{{{fields}}} }}
                """);
            Assert.That(() => m_provider.Inspect(invalid, true),
                Throws.TypeOf<FormatException>().With.Message.Contains("RatedFlow"));
        }

        private static WotDocument Rating(string iri, int value)
        {
            return Thing(iri, iri, "EquipmentClass", $$$"""
                "properties":{"RatedFlow":{"@type":"isa95:EquipmentClassProperty","type":"number",
                 "uav:dataTypeId":"i=11","unit":"L/min","readOnly":true,"const":{{{value}}} }}
                """);
        }

        private static WotDocument Equipment(string iri, string name, string? extra = null)
        {
            return Thing(iri, name, "Equipment", extra);
        }

        private static WotDocument Thing(string iri, string name, string kind, string? extra = null)
        {
            return Parse($$"""
                {
                  "@context":["https://www.w3.org/2022/wot/td/v1.1",
                    "http://opcfoundation.org/UA/WoT-Binding/v1.1/opc-ua-wot-binding.context.jsonld",
                    "http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld"],
                  "id":"urn:plant:{{iri}}","@type":["Thing","isa95:{{kind}}"],
                  "isa95:mapping":"1.1","isa95:id":"{{name}}"{{(extra == null ? string.Empty : "," + extra)}}
                }
                """);
        }

        private static WotDocument Parse(string text)
        {
            return WotDocument.Parse(Encoding.UTF8.GetBytes(text));
        }

        private static BaseObjectState Object(Isa95WotMapping mapping, string id)
        {
            Assert.That(mapping.TryGetObject("urn:plant:" + id, out BaseObjectState? node), Is.True);
            return node!;
        }

        private ValueTask<Isa95WotMapping> MapAsync(params WotDocument[] documents)
        {
            var fixture = new Isa95CommonTestContext();
            return m_provider.MapAsync(fixture.Context, InstanceUri,
                Array.ConvertAll(documents, document => new Isa95WotSource(document)));
        }

        private static void Dispose(ArrayOf<Isa95WotSource> sources)
        {
            foreach (Isa95WotSource source in sources)
            {
                source.Document.Dispose();
            }
        }

        private const string InstanceUri = "urn:test:isa95:instance";
        private readonly Isa95WotMappingProvider m_provider = new();
    }
}
