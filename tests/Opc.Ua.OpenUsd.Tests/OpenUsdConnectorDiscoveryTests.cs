// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Drives <see cref="OpenUsdConnector"/> discovery and §5.7 binding-source
    /// resolution against an in-memory address space.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    public sealed class OpenUsdConnectorDiscoveryTests
    {
        private FakeAddressSpace m_space = null!;
        private Mock<ISession> m_session = null!;
        private MockUsdSink m_sink = null!;

        [SetUp]
        public void SetUp()
        {
            m_space = new FakeAddressSpace();
            m_session = FakeSession.Create(m_space);
            m_sink = new MockUsdSink();
        }

        private OpenUsdConnector Connector()
        {
            return new OpenUsdConnector(m_session.Object, m_sink);
        }

        private NodeId AddFacility()
        {
            return m_space.AddObject(Opc.Ua.ObjectIds.Server, "OpenUSD",
                browseNameNamespace: m_space.OpenUsdNamespaceIndex);
        }

        private NodeId AddRegistry()
        {
            return m_space.AddObject(AddFacility(), "Representations");
        }

        private NodeId RepresentationTypeId
            => new(OpenUsdModel.RepresentationTypeId, m_space.OpenUsdNamespaceIndex);

        private NodeId ValueChangeBindingTypeId
            => new(OpenUsdModel.ValueChangeBindingTypeId, m_space.OpenUsdNamespaceIndex);

        private NodeId ComponentBindingTypeId
            => new(OpenUsdModel.ComponentBindingTypeId, m_space.OpenUsdNamespaceIndex);

        [Test]
        public async Task DiscoverRepresentationReturnsNullWhenTheFacilityHasNoRegistryAsync()
        {
            AddFacility();
            OpenUsdConnector connector = Connector();

            OpenUsdConnector.RepresentationInfo? info =
                await connector.DiscoverRepresentationAsync(CancellationToken.None);

            Assert.That(info, Is.Null);
        }

        [Test]
        public async Task DiscoverAllRepresentationsReturnsEmptyWhenTheFacilityHasNoRegistryAsync()
        {
            AddFacility();
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps, Is.Empty);
        }

        [Test]
        public async Task DiscoverRepresentationFallsBackToTheConventionalRootWhenNotOrganizedAsync()
        {
            OpenUsdConnector connector = Connector();

            OpenUsdConnector.RepresentationInfo? info =
                await connector.DiscoverRepresentationAsync(CancellationToken.None);

            Assert.That(info, Is.Null);
            Assert.That(m_space.BrowseCount, Is.GreaterThan(0));
        }

        [Test]
        public async Task DiscoverRepresentationIgnoresRegistryChildrenOfAForeignTypeAsync()
        {
            NodeId registry = AddRegistry();
            m_space.AddObject(registry, "NotARepresentation", new NodeId(9999));
            OpenUsdConnector connector = Connector();

            OpenUsdConnector.RepresentationInfo? info =
                await connector.DiscoverRepresentationAsync(CancellationToken.None);

            Assert.That(info, Is.Null);
        }

        [Test]
        public async Task DiscoverAllRepresentationsReadsStageMetadataAsync()
        {
            NodeId registry = AddRegistry();
            NodeId rep = m_space.AddObject(registry, "Robot", RepresentationTypeId);
            NodeId stage = m_space.AddObject(rep, "Stage-Object");
            m_space.AddVariable(rep, "PrimPath", new Variant("/World/Robot"));
            m_space.AddVariable(rep, "Stage", new Variant(stage));
            m_space.AddVariable(stage, "RootLayerIdentifier", new Variant("robot.usda"));
            m_space.AddVariable(stage, "RootLayerDigest", new Variant(new ByteString(new byte[] { 1, 2, 3 })));
            m_space.AddVariable(stage, "RootLayerDigestAlgorithm", new Variant(1));
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps, Has.Count.EqualTo(1));
            Assert.That(reps[0].PrimPath, Is.EqualTo("/World/Robot"));
            Assert.That(reps[0].StageNodeId, Is.EqualTo(stage));
            Assert.That(reps[0].RootLayerIdentifier, Is.EqualTo("robot.usda"));
            Assert.That(reps[0].RootLayerDigest.Length, Is.EqualTo(3));
            Assert.That(reps[0].DigestAlgorithm, Is.EqualTo(OpenUsdDigestAlgorithm.Sha256));
        }

        [Test]
        public async Task DiscoverAllRepresentationsReadsComponentBindingsAsync()
        {
            NodeId registry = AddRegistry();
            NodeId rep = m_space.AddObject(registry, "Line", RepresentationTypeId);
            m_space.AddVariable(rep, "PrimPath", new Variant("/World/Line"));
            NodeId component = m_space.AddObject(rep, "Cells", ComponentBindingTypeId);
            m_space.AddVariable(component, "Cardinality", new Variant(1),
                ReferenceTypeIds.HasProperty, m_space.OpenUsdNamespaceIndex);
            m_space.AddVariable(component, "CompositionArc", new Variant(2));
            m_space.AddVariable(component, "TargetPrimPath", new Variant("/World/Line/Cells"));
            m_space.AddVariable(component, "ComponentAssetReference", new Variant("cell.usda"));
            m_space.AddVariable(component, "Dynamic", new Variant(true));
            m_space.AddVariable(component, "Enabled", new Variant(false));
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps, Has.Count.EqualTo(1));
            Assert.That(reps[0].Components, Has.Count.EqualTo(1));
            OpenUsdConnector.ComponentInfo c = reps[0].Components[0];
            Assert.That(c.Cardinality, Is.EqualTo(OpenUsdCardinality.Many));
            Assert.That(c.Arc, Is.EqualTo(OpenUsdCompositionArc.Payload));
            Assert.That(c.TargetPrimPath, Is.EqualTo("/World/Line/Cells"));
            Assert.That(c.ComponentAssetReference, Is.EqualTo("cell.usda"));
            Assert.That(c.Dynamic, Is.True);
            Assert.That(c.Enabled, Is.False);
        }

        [Test]
        public async Task DiscoverAllRepresentationsResolvesTheBindingSourceBySemanticIdAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId speed = m_space.AddVariable(machine, "Speed", new Variant(1.0));
            m_space.AddReference(speed, ReferenceTypeIds.HasDictionaryEntry, m_space.NewNodeId(), "SEM-SPEED");
            NodeId rep = AddRepresentationWithBinding(machine, out NodeId binding);
            AddTelemetryProperty(binding, "SourceSemanticId", Variant.From("SEM-SPEED"));
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(rep.IsNull, Is.False);
            Assert.That(reps, Has.Count.EqualTo(1));
            Assert.That(reps[0].Bindings, Has.Count.EqualTo(1));
            Assert.That(reps[0].Bindings[0].SourceNodeId, Is.EqualTo(speed));
        }

        [Test]
        public async Task DiscoverAllRepresentationsLeavesTheBindingUnresolvedWhenNoSemanticIdMatchesAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId speed = m_space.AddVariable(machine, "Speed", new Variant(1.0));
            m_space.AddReference(speed, ReferenceTypeIds.HasDictionaryEntry, m_space.NewNodeId(), "SEM-OTHER");
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddTelemetryProperty(binding, "SourceSemanticId", Variant.From("SEM-SPEED"));
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task DiscoverAllRepresentationsThrowsWhenTheSemanticIdMatchesMoreThanOneVariable()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId first = m_space.AddVariable(machine, "SpeedA", new Variant(1.0));
            NodeId second = m_space.AddVariable(machine, "SpeedB", new Variant(2.0));
            m_space.AddReference(first, ReferenceTypeIds.HasDictionaryEntry, m_space.NewNodeId(), "SEM-SPEED");
            m_space.AddReference(second, ReferenceTypeIds.HasDictionaryEntry, m_space.NewNodeId(), "SEM-SPEED");
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddTelemetryProperty(binding, "SourceSemanticId", Variant.From("SEM-SPEED"));
            OpenUsdConnector connector = Connector();

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                () => connector.DiscoverAllRepresentationsAsync(CancellationToken.None));

            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyMatches));
        }

        [Test]
        public async Task DiscoverAllRepresentationsSkipsResolutionWhenTheRepresentationHasNoAggregatingParentAsync()
        {
            NodeId registry = AddRegistry();
            NodeId rep = m_space.AddObject(registry, "Robot", RepresentationTypeId);
            m_space.AddVariable(rep, "PrimPath", new Variant("/World/Robot"));
            NodeId binding = m_space.AddObject(rep, "Speed", ValueChangeBindingTypeId);
            AddTelemetryProperty(binding, "Enabled", Variant.From(true));
            AddTelemetryTargets(binding);
            AddTelemetryProperty(binding, "SourceSemanticId", Variant.From("SEM-SPEED"));
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task DiscoverAllRepresentationsResolvesTheBindingSourceByBrowsePathAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId speed = m_space.AddVariable(machine, "Speed", new Variant(1.0));
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddSourceBrowsePath(binding);
            SetupTranslate(StatusCodes.Good, new BrowsePathTarget
            {
                TargetId = new ExpandedNodeId(speed),
                RemainingPathIndex = uint.MaxValue
            });
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId, Is.EqualTo(speed));
        }

        [Test]
        public async Task DiscoverAllRepresentationsIgnoresBrowsePathTargetsWithARemainingPathIndexAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId speed = m_space.AddVariable(machine, "Speed", new Variant(1.0));
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddSourceBrowsePath(binding);
            SetupTranslate(StatusCodes.Good, new BrowsePathTarget
            {
                TargetId = new ExpandedNodeId(speed),
                RemainingPathIndex = 0
            });
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task DiscoverAllRepresentationsIgnoresBrowsePathTargetsThatAreNotVariablesAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId folder = m_space.AddObject(machine, "Folder");
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddSourceBrowsePath(binding);
            SetupTranslate(StatusCodes.Good, new BrowsePathTarget
            {
                TargetId = new ExpandedNodeId(folder),
                RemainingPathIndex = uint.MaxValue
            });
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task DiscoverAllRepresentationsIgnoresATargetThatIsUnknownToTheServerAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddSourceBrowsePath(binding);
            SetupTranslate(StatusCodes.Good, new BrowsePathTarget
            {
                TargetId = new ExpandedNodeId(new NodeId(424242u)),
                RemainingPathIndex = uint.MaxValue
            });
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task DiscoverAllRepresentationsIgnoresABadBrowsePathTranslationAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddSourceBrowsePath(binding);
            SetupTranslate(StatusCodes.BadNoMatch);
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task DiscoverAllRepresentationsIgnoresAFailedBrowsePathTranslationAsync()
        {
            NodeId machine = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            AddRepresentationWithBinding(machine, out NodeId binding);
            AddSourceBrowsePath(binding);
            m_session
                .Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Throws(new ServiceResultException(StatusCodes.BadServiceUnsupported));
            OpenUsdConnector connector = Connector();

            List<OpenUsdConnector.RepresentationInfo> reps =
                await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);

            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        [Test]
        public async Task StartThrowsWhenNoRepresentationIsDiscovered()
        {
            OpenUsdConnector connector = Connector();

            await Assert.ThrowsAsync<System.InvalidOperationException>(
                () => connector.StartAsync(CancellationToken.None));
        }

        /// <summary>
        /// A qualified scalar unit conversion is applied before the declared Scale and Offset.
        /// </summary>
        [TestCase("CEL", "KEL", 0.0, 546.8)]
        [TestCase("KEL", "CEL", 273.15, 0.5)]
        [TestCase("C81", "DD", 3.141592653589793, 360.5)]
        public async Task PlainScaleUsesQualifiedAffineUnitsAsync(
            string sourceCode, string targetCode, double input, double expected)
        {
            NodeId owner = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId source = m_space.AddVariable(owner, "Reading", Variant.From(input));
            AddRepresentationWithBinding(owner, out NodeId binding);
            AddTelemetryProperty(binding, "SourceNodeId", Variant.From(source));
            AddTelemetryProperty(binding, "RenderTargetKind", Variant.From((int)OpenUsdRenderTargetKind.Scale));
            AddTelemetryProperty(binding, "Scale", Variant.From(2.0));
            AddTelemetryProperty(binding, "Offset", Variant.From(0.5));
            m_space.AddVariable(binding, "SourceEngineeringUnits", Unit("DD"), ReferenceTypeIds.HasProperty, 0);
            AddTelemetryProperty(binding, "SourceEngineeringUnits", Unit(sourceCode));
            AddTelemetryProperty(binding, "TargetEngineeringUnits", Unit(targetCode));
            await using OpenUsdConnector connector = Connector();

            var reps = await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);
            OpenUsdConnector.BindingInfo result = reps[0].Bindings[0];
            Assert.That(result.SourceNodeId, Is.EqualTo(source));
            Assert.That(OpenUsdConnector.Convert(result, Variant.From(input)).TryGetValue(out double sample), Is.True);
            Assert.That(sample, Is.EqualTo(expected).Within(1e-10));
        }

        /// <summary>
        /// A partial or invalid pair must not silently take the absent-unit default.
        /// </summary>
        [TestCase("missing")]
        [TestCase("wrong namespace")]
        [TestCase("wrong type")]
        [TestCase("unmapped")]
        [TestCase("non-Good")]
        [TestCase("null")]
        public async Task ScalarTelemetryRefusesInvalidUnitPairsAsync(string defect)
        {
            NodeId owner = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId source = m_space.AddVariable(owner, "Reading", Variant.From(42.0));
            AddRepresentationWithBinding(owner, out NodeId binding);
            AddTelemetryProperty(binding, "SourceNodeId", Variant.From(source));
            AddTelemetryProperty(binding, "RenderTargetKind", Variant.From((int)OpenUsdRenderTargetKind.Custom));
            AddTelemetryProperty(binding, "SourceEngineeringUnits", Unit("CEL"));
            if (defect != "missing")
            {
                Variant value = defect switch
                {
                    "wrong namespace" => Unit("KEL", "urn:fixture:units"),
                    "wrong type" => Variant.From("KEL"),
                    "unmapped" => Unit("C81"),
                    "null" => default,
                    _ => Unit("KEL")
                };
                NodeId unit = AddTelemetryProperty(binding, "TargetEngineeringUnits", value);
                if (defect == "non-Good")
                {
                    m_space.SetValue(unit, new DataValue(value, StatusCodes.Uncertain));
                }
            }
            await using OpenUsdConnector connector = Connector();

            var reps = await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);
            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        /// <summary>
        /// Color projections also require a complete pair when their input is scalar.
        /// </summary>
        [TestCase(OpenUsdRenderTargetKind.DisplayColor)]
        [TestCase(OpenUsdRenderTargetKind.EmissiveColor)]
        public async Task ColorTelemetryRefusesOneSidedScalarUnitsAsync(OpenUsdRenderTargetKind kind)
        {
            NodeId owner = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId source = m_space.AddVariable(owner, "Reading", Variant.From(42.0));
            AddRepresentationWithBinding(owner, out NodeId binding);
            AddTelemetryProperty(binding, "SourceNodeId", Variant.From(source));
            AddTelemetryProperty(binding, "RenderTargetKind", Variant.From((int)kind));
            AddTelemetryProperty(binding, "SourceEngineeringUnits", Unit("CEL"));
            await using OpenUsdConnector connector = Connector();

            var reps = await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);
            Assert.That(reps[0].Bindings[0].SourceNodeId.IsNull, Is.True);
        }

        /// <summary>
        /// Relative and explicit-empty targets must never fall back to the layer root or an aliased base.
        /// </summary>
        [TestCase("/Absolute", null, "/Absolute")]
        [TestCase("Child", null, null)]
        [TestCase("", null, null)]
        [TestCase("Child", "/World//Robot", null)]
        [TestCase("", "/World/Robot/", null)]
        public async Task TelemetryTargetsRequireCanonicalBaseOnlyForRelativeOrEmptyPathsAsync(
            string path, string? representationPath, string? expected)
        {
            NodeId owner = m_space.AddObject(Opc.Ua.ObjectIds.Server, "Machine");
            NodeId source = m_space.AddVariable(owner, "Reading", Variant.From(42.0));
            AddRepresentationWithBinding(owner, out NodeId binding, representationPath, path);
            AddTelemetryProperty(binding, "SourceNodeId", Variant.From(source));
            await using OpenUsdConnector connector = Connector();

            var reps = await connector.DiscoverAllRepresentationsAsync(CancellationToken.None);
            OpenUsdConnector.BindingInfo result = reps[0].Bindings[0];
            Assert.That(result.PrimPath, Is.EqualTo(expected));
            Assert.That(result.SourceNodeId, Is.EqualTo(expected is null ? NodeId.Null : source));
        }

        private static Variant Unit(string code, string uri = "http://www.opcfoundation.org/UA/units/un/cefact")
        {
            int packed = 0;
            foreach (char character in code)
            {
                packed = (packed << 8) | character;
            }
            return Variant.FromStructure(new EUInformation { NamespaceUri = uri, UnitId = packed });
        }

        private NodeId AddRepresentationWithBinding(
            NodeId representedObject, out NodeId binding, string? representationPath = "/World/Robot",
            string targetPath = "")
        {
            NodeId registry = AddRegistry();
            NodeId rep = m_space.AddObject(registry, "Robot", RepresentationTypeId);
            m_space.AddObject(representedObject, "Robot", RepresentationTypeId,
                ReferenceTypeIds.HasAddIn, 0, rep);
            if (representationPath is not null)
            {
                m_space.AddVariable(rep, "PrimPath", Variant.From(representationPath));
            }
            binding = m_space.AddObject(rep, "SpeedBinding", ValueChangeBindingTypeId);
            AddTelemetryProperty(binding, "Enabled", Variant.From(true));
            AddTelemetryTargets(binding, targetPath);
            return rep;
        }

        private void AddSourceBrowsePath(NodeId binding)
        {
            var path = new RelativePath
            {
                Elements =
                [
                    new RelativePathElement
                    {
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IsInverse = false,
                        IncludeSubtypes = true,
                        TargetName = new QualifiedName("Speed")
                    }
                ]
            };
            AddTelemetryProperty(binding, "SourceBrowsePath", Variant.FromStructure(path));
        }

        private NodeId AddTelemetryProperty(NodeId binding, string name, Variant value)
        {
            return m_space.AddVariable(
                binding, name, value, ReferenceTypeIds.HasProperty, m_space.OpenUsdNamespaceIndex);
        }

        private void AddTelemetryTargets(NodeId binding, string path = "")
        {
            AddTelemetryProperty(binding, "TargetPrimPath", Variant.From(path));
            AddTelemetryProperty(binding, "TargetPropertyName", Variant.From("speed"));
        }

        private void SetupTranslate(StatusCode statusCode, params BrowsePathTarget[] targets)
        {
            m_session
                .Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(),
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                    FakeSession.TranslateResponse(statusCode, targets)));
        }
    }
}
