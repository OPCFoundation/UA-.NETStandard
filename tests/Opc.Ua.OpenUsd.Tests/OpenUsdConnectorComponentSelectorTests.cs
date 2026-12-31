// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Exercises descriptor discovery and the Connector's startup composition.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    public sealed partial class OpenUsdConnectorComponentSelectorTests
    {
        /// <summary>
        /// Rejects each invalid selector shape with a configuration error and no sink edits.
        /// </summary>
        [TestCase("OneWithoutSelectors")]
        [TestCase("ManyMissingType")]
        [TestCase("ManyNullType")]
        [TestCase("ManyWithRepresentation")]
        [TestCase("ManyWithNullRepresentation")]
        [TestCase("UnknownCardinality")]
        [Category("CTT-OU-Composition-09")]
        public async Task InvalidLocalSelectorShapeDoesNotComposeAsync(string scenario)
        {
            bool one = scenario == "OneWithoutSelectors";
            await using var fixture = new Fixture(one ? OpenUsdCardinality.One : OpenUsdCardinality.Many,
                scenario == "UnknownCardinality" ? 2 : null);
            if (one)
            {
                fixture.AddProperty("ComponentBrowsePath", Variant.FromStructure(new RelativePath()));
                fixture.AddProperty("ComponentRepresentation", Variant.From(NodeId.Null));
            }
            if (scenario == "ManyNullType")
            {
                fixture.AddProperty("ComponentTypeDefinition", Variant.From(NodeId.Null));
            }
            if (scenario is "ManyWithRepresentation" or "ManyWithNullRepresentation")
            {
                fixture.AddProperty("ComponentTypeDefinition", Variant.From(Opc.Ua.ObjectTypeIds.BaseObjectType));
                fixture.AddProperty("ComponentRepresentation",
                    Variant.From(scenario == "ManyWithRepresentation" ? fixture.ChildRepresentation : NodeId.Null));
            }

            await fixture.StartAsync();

            Assert.That(fixture.Sink.ComposedPrimCount, Is.Zero);
            Assert.That(fixture.Sink.TotalWrites, Is.Zero);
            Assert.That(fixture.Sink.TimeSampleWrites, Is.Zero);
            Assert.That(fixture.Errors.Single().Properties["StatusCode"]?.ToString(),
                Does.StartWith(nameof(StatusCodes.BadConfigurationError)));
        }

        /// <summary>
        /// A qualified One representation remains usable with an explicit empty path.
        /// </summary>
        [Test]
        [Category("CTT-OU-Composition-09")]
        public async Task OneWithNamedRepresentationAndEmptyPathComposesAsync()
        {
            await using var fixture = new Fixture(OpenUsdCardinality.One);
            fixture.AddProperty("ComponentRepresentation", Variant.From(fixture.ChildRepresentation));
            fixture.AddProperty("ComponentBrowsePath", Variant.FromStructure(new RelativePath()));

            await fixture.StartAsync();

            Assert.That(fixture.Sink.ComposedPrimCount, Is.EqualTo(1));
            Assert.That(fixture.Sink.IsPrimActive("/World/Components"), Is.True);
            Assert.That(fixture.Errors, Is.Empty);
        }

        /// <summary>
        /// A populated path cannot be ignored in favor of a separately named representation.
        /// </summary>
        [Test]
        public async Task StaticOneWithUnresolvedPathDoesNotAuthorTheNamedRepresentationAsync()
        {
            await using var fixture = new Fixture(OpenUsdCardinality.One);
            fixture.AddProperty("ComponentRepresentation", Variant.From(fixture.ChildRepresentation));
            fixture.AddProperty("ComponentBrowsePath", Variant.FromStructure(new RelativePath
            {
                Elements = [new RelativePathElement { TargetName = QualifiedName.From("Other") }]
            }));

            await fixture.StartAsync();

            fixture.AssertOneUnresolved();
        }

        /// <summary>
        /// The unpopulated path selects the represented Object, with qualified type/reference filtering.
        /// </summary>
        [Test]
        [Category("CTT-OU-Composition-04")]
        public async Task StaticManyNamesOnlyDistinctEligibleMembersAsync()
        {
            await using var fixture = new Fixture(OpenUsdCardinality.Many);
            fixture.AddProperty("ComponentTypeDefinition", Variant.From(Opc.Ua.ObjectTypeIds.BaseObjectType));
            fixture.Space.AddObject(fixture.Owner, "Pump_1", Opc.Ua.ObjectTypeIds.BaseObjectType,
                ReferenceTypeIds.HasOrderedComponent, nodeId: fixture.Child);
            fixture.Space.AddObject(fixture.Owner, "WrongEdge", Opc.Ua.ObjectTypeIds.BaseObjectType,
                ReferenceTypeIds.Organizes);
            fixture.Space.AddObject(fixture.Owner, "WrongType", new NodeId(6300), ReferenceTypeIds.HasComponent);

            await fixture.StartAsync();

            Assert.That(fixture.Sink.ComposedPrimCount, Is.EqualTo(1));
            Assert.That(fixture.Sink.IsPrimActive("/World/Components/Pump_5F1"), Is.True);
            Assert.That(fixture.Sink.WasPrimComposed("/World/Components/Pump_1"), Is.False);
            Assert.That(fixture.Errors, Is.Empty);
        }

        /// <summary>
        /// A declared path selects exactly one container; absent or ambiguous targets never write.
        /// </summary>
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task StaticManyRequiresOneDistinctPathContainerAsync(int containers)
        {
            await using var fixture = new Fixture(OpenUsdCardinality.Many);
            fixture.AddProperty("ComponentTypeDefinition", Variant.From(Opc.Ua.ObjectTypeIds.BaseObjectType));
            NodeId container = fixture.Space.AddObject(fixture.Owner, "Container");
            NodeId other = fixture.Space.AddObject(fixture.Owner, "Other");
            fixture.Space.AddObject(container, "Nested",
                Opc.Ua.ObjectTypeIds.BaseObjectType, ReferenceTypeIds.HasComponent);
            fixture.SelectContainers(container, other, containers);

            await fixture.StartAsync();

            Assert.That(fixture.Sink.ComposedPrimCount, Is.EqualTo(containers == 1 ? 1 : 0));
            Assert.That(fixture.Sink.IsPrimActive("/World/Components/Nested"), Is.EqualTo(containers == 1));
            Assert.That(fixture.Sink.WasPrimComposed("/World/Components/Pump_5F1"), Is.False);
            if (containers == 2)
            {
                Assert.That(fixture.Errors.Single().Properties["StatusCode"]?.ToString(),
                    Does.StartWith(nameof(StatusCodes.BadTooManyMatches)));
            }
        }

        /// <summary>
        /// A name collision is refused before even an independent member is authored.
        /// </summary>
        [Test]
        public async Task StaticManyNameCollisionLeavesTheWholeScopeUnmodifiedAsync()
        {
            await using var fixture = new Fixture(OpenUsdCardinality.Many);
            fixture.AddProperty("ComponentTypeDefinition", Variant.From(Opc.Ua.ObjectTypeIds.BaseObjectType));
            fixture.Space.AddObject(fixture.Owner, "Independent", Opc.Ua.ObjectTypeIds.BaseObjectType,
                ReferenceTypeIds.HasComponent);
            fixture.Space.AddObject(fixture.Owner, "Pump_1", Opc.Ua.ObjectTypeIds.BaseObjectType,
                ReferenceTypeIds.HasComponent);

            await fixture.StartAsync();

            Assert.That(fixture.Sink.ComposedPrimCount, Is.Zero);
            Assert.That(fixture.Errors.Single().Properties["StatusCode"]?.ToString(),
                Does.StartWith(nameof(StatusCodes.BadTooManyMatches)));
        }

        /// <summary>
        /// Sets up a local registry, represented Object and sink without requiring a network or a native stage.
        /// </summary>
        private sealed partial class Fixture : IAsyncDisposable
        {
            public Fixture(OpenUsdCardinality cardinality, int? rawCardinality = null, string? layerPath = null,
                NodeId childType = default, Func<string, CancellationToken, Task<ISession>>? remoteFactory = null)
            {
                ushort ns = Space.OpenUsdNamespaceIndex;
                var representationType = new NodeId(OpenUsdModel.RepresentationTypeId, ns);
                NodeId facility = Space.AddObject(Opc.Ua.ObjectIds.Server, "OpenUSD",
                    referenceTypeId: ReferenceTypeIds.HasComponent, browseNameNamespace: ns);
                NodeId registry = Space.AddObject(facility, "Representations",
                    Opc.Ua.ObjectTypeIds.FolderType, ReferenceTypeIds.HasComponent, ns);
                Owner = Space.AddObject(Opc.Ua.ObjectIds.Server, "Parent", Opc.Ua.ObjectTypeIds.BaseObjectType);
                NodeId representation = Space.AddObject(Owner, "Representation", representationType,
                    ReferenceTypeIds.HasAddIn);
                m_representation = representation;
                Space.AddObject(registry, "Parent", representationType, nodeId: representation);
                NodeId type = childType.IsNull ? Opc.Ua.ObjectTypeIds.BaseObjectType : childType;
                Child = Space.AddObject(Owner, "Pump_1", type, ReferenceTypeIds.HasComponent);
                Space.SetObjectTypeDefinition(Child, type);
                ChildRepresentation = AddOneRepresentation(Child, "SecondRepresentation");
                m_descriptor = Space.AddObject(representation, "Components",
                    new NodeId(OpenUsdModel.ComponentBindingTypeId, ns), ReferenceTypeIds.HasComponent);
                AddProperty("Cardinality", Variant.From(rawCardinality ?? (int)cardinality));
                AddProperty("Enabled", Variant.From(true));
                AddProperty("TargetPrimPath", Variant.From("/World/Components"));
                AddProperty("CompositionArc", Variant.From((int)OpenUsdCompositionArc.Child));

                var loggerFactory = new Mock<ILoggerFactory>();
                loggerFactory.Setup(f => f.CreateLogger(It.IsAny<string>()))
                    .Returns((string category) => m_logs.CreateLogger(category));
                var telemetry = new Mock<ITelemetryContext>();
                telemetry.SetupGet(t => t.LoggerFactory).Returns(loggerFactory.Object);
                Mock<ISession> session = FakeSession.Create(Space);
                m_session = session;
                var cache = new Mock<INodeCache>();
                cache.Setup(c => c.IsTypeOfAsync(It.IsAny<NodeId>(), It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId actual, NodeId expected, CancellationToken _) =>
                        new ValueTask<bool>(IsFixtureSubtypeOf(actual, expected)));
                session.SetupGet(s => s.NodeCache).Returns(cache.Object);
                session.Setup(s => s.AddSubscription(It.IsAny<Subscription>()))
                    .Returns((Subscription subscription) =>
                    {
                        subscription.Session = session.Object;
                        return true;
                    });
                session.Setup(s => s.CreateSubscriptionAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<uint>(), It.IsAny<uint>(),
                    It.IsAny<uint>(), It.IsAny<bool>(), It.IsAny<byte>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new CreateSubscriptionResponse
                    {
                        SubscriptionId = 1,
                        RevisedPublishingInterval = 1000,
                        RevisedMaxKeepAliveCount = 10,
                        RevisedLifetimeCount = 100
                    });
                session.Setup(s => s.SetPublishingModeAsync(
                    It.IsAny<RequestHeader>(), true, It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new SetPublishingModeResponse { Results = [StatusCodes.Good] });
                session.Setup(s => s.DeleteSubscriptionsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new DeleteSubscriptionsResponse { Results = [StatusCodes.Good] });
                IUsdSink sink = layerPath is null ? Sink : new CompositeUsdSink(new UsdFileSink(layerPath), Sink);
                m_connector = new OpenUsdConnector(session.Object, sink,
                    new OpenUsdConnectorOptions { RemoteSessionFactory = remoteFactory }, telemetry.Object);
            }

            public FakeAddressSpace Space { get; } = new();
            public MockUsdSink Sink { get; } = new();
            public NodeId Owner { get; }
            public NodeId Child { get; }
            public NodeId ChildRepresentation { get; }
            public RecordedLogRecord[] Errors => m_logs.Records.Where(r => r.LogLevel == LogLevel.Error).ToArray();

            public void AddProperty(string name, Variant value)
            {
                Space.AddVariable(
                m_descriptor, name, value, ReferenceTypeIds.HasProperty, Space.OpenUsdNamespaceIndex);
            }

            public Task StartAsync()
            {
                return m_connector.StartAsync(CancellationToken.None);
            }

            public void SelectContainers(NodeId container, NodeId other, int count)
            {
                AddProperty("ComponentBrowsePath", Variant.FromStructure(new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            TargetName = QualifiedName.From("Container")
                        }
                    ]
                }));
                m_session.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(It.IsAny<RequestHeader>(),
                        It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RequestHeader _, ArrayOf<BrowsePath> request, CancellationToken _) =>
                    {
                        Assert.That(request[0].StartingNode, Is.EqualTo(Owner));
                        Assert.That(request[0].RelativePath.Elements[0].TargetName.Name, Is.EqualTo("Container"));
                        var targets = new List<BrowsePathTarget>();
                        if (count > 0)
                        {
                            targets.Add(new BrowsePathTarget
                            {
                                TargetId = container,
                                RemainingPathIndex = uint.MaxValue
                            });
                            targets.Add(targets[0]);
                        }
                        if (count > 1)
                        {
                            targets.Add(new BrowsePathTarget { TargetId = other, RemainingPathIndex = uint.MaxValue });
                        }
                        return FakeSession.TranslateResponse(StatusCodes.Good, targets.ToArray());
                    });
            }

            public async ValueTask DisposeAsync()
            {
                await m_connector.DisposeAsync();
                m_logs.Dispose();
            }

            private readonly RecordingLoggerProvider m_logs = new(LogLevel.Debug);
            private readonly NodeId m_representation;
            private readonly NodeId m_descriptor;
            private readonly OpenUsdConnector m_connector;
            private readonly Mock<ISession> m_session;
        }
    }
}
