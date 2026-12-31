// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;
using UaDataTypeIds = Opc.Ua.DataTypeIds;
using UaObjectTypeIds = Opc.Ua.ObjectTypeIds;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Observes static Many naming through ordinary connector startup and authored USDA.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    public sealed class OpenUsdStaticManyNameTests
    {
        /// <summary>
        /// Observes exact unchanged Unicode bytes, escaped path steps and normalized local identity.
        /// </summary>
        [Test]
        public async Task PropertyNameUsesQualifiedRelativePathAndExactStringBytesAsync()
        {
            using var fixture = new Fixture();
            ushort ns = fixture.Space.OpenUsdNamespaceIndex;
            NodeId member = fixture.AddMember("NotTheName");
            NodeId emptyMember = fixture.AddMember("Empty");
            NodeId label = fixture.AddProperty(member, Variant.From(" e\u0301_\u00e9 "), UaDataTypeIds.String);
            NodeId emptyLabel = fixture.AddProperty(emptyMember, Variant.From(string.Empty), UaDataTypeIds.String);
            var reference = new NodeId(602u, ns);
            fixture.Cache.Setup(c => c.FindReferenceTypeAsync(new QualifiedName("NamedBy", ns),
                It.IsAny<CancellationToken>())).ReturnsAsync(reference);
            fixture.SetNameSource($"path:/{ns}:Meta&.Data<#!{ns}:NamedBy>{ns}:Label&/Text");
            fixture.Translate(path =>
            {
                Assert.That(path.StartingNode, Is.EqualTo(member).Or.EqualTo(emptyMember));
                Assert.That(path.RelativePath.Elements.Count, Is.EqualTo(2));
                Assert.That(path.RelativePath.Elements[0].ReferenceTypeId,
                    Is.EqualTo(ReferenceTypeIds.HierarchicalReferences));
                Assert.That(path.RelativePath.Elements[0].TargetName, Is.EqualTo(new QualifiedName("Meta.Data", ns)));
                RelativePathElement second = path.RelativePath.Elements[1];
                Assert.That(second.ReferenceTypeId, Is.EqualTo(reference));
                Assert.That(second.TargetName, Is.EqualTo(new QualifiedName("Label/Text", ns)));
                Assert.That(second.IsInverse, Is.True);
                Assert.That(second.IncludeSubtypes, Is.False);
                NodeId id = path.StartingNode == member ? label : emptyLabel;
                return FakeSession.TranslateResponse(StatusCodes.Good, Complete(id), new BrowsePathTarget
                {
                    TargetId = new ExpandedNodeId(id, Opc.Ua.Namespaces.OpcUa),
                    RemainingPathIndex = uint.MaxValue
                });
            });

            await fixture.RunAsync();

            fixture.AssertAuthored("_20e_CC_81_5F_C3_A9_20", "_");
        }

        /// <summary>
        /// Verifies signed zero, a negative, and the complete signed minimum under a non-ASCII minus culture.
        /// </summary>
        [Test]
        public async Task PropertyNameFormatsSignedZeroNegativeAndMinimumExactlyAsync()
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:.Label");
            fixture.AddProperty(fixture.AddMember("Zero"), Variant.From(0L), UaDataTypeIds.Int64);
            fixture.AddProperty(fixture.AddMember("Negative"), Variant.From(-42L), UaDataTypeIds.Int64);
            fixture.AddProperty(fixture.AddMember("Minimum"), Variant.From(long.MinValue), UaDataTypeIds.Int64);
            CultureInfo previous = CultureInfo.CurrentCulture;
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "not-ascii-minus";
            try
            {
                CultureInfo.CurrentCulture = culture;
                await fixture.RunAsync();
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
            fixture.AssertAuthored("_30", "_2D42", "_2D9223372036854775808");
        }

        /// <summary>
        /// Verifies that the unsigned maximum is neither narrowed to a signed value nor rounded.
        /// </summary>
        [Test]
        public async Task PropertyNameFormatsUnsignedZeroAndMaximumExactlyAsync()
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:.Label");
            fixture.AddProperty(fixture.AddMember("Zero"), Variant.From(0UL), UaDataTypeIds.UInt64);
            fixture.AddProperty(fixture.AddMember("Maximum"), Variant.From(ulong.MaxValue), UaDataTypeIds.UInt64);
            await fixture.RunAsync();

            fixture.AssertAuthored("_30", "_318446744073709551615");
        }

        /// <summary>
        /// Verifies that the default and explicit BrowseName use the same reversible spelling.
        /// </summary>
        [TestCase(null)]
        [TestCase("BrowseName")]
        public async Task BrowseNameUsesSameBytewiseEncodingWithoutNamespacePrefixAsync(string? source)
        {
            using var fixture = new Fixture();
            if (source != null)
            {
                fixture.SetNameSource(source);
            }
            fixture.AddMember("A-B");
            fixture.AddMember("A_B");
            fixture.AddMember("9\u00e9", fixture.Space.OpenUsdNamespaceIndex);
            await fixture.RunAsync();

            fixture.AssertAuthored("A_2DB", "A_5FB", "_39_C3_A9");
        }

        /// <summary>
        /// Template identities are namespace portable, preserve literal braces and keep exact identifier encodings.
        /// </summary>
        [Test]
        public async Task TemplateNameUsesEscapesAndPortableNodeIdsAsync()
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("template:{{{BrowseName}}}:{NodeId}");
            ushort ns = (ushort)fixture.Space.NamespaceUris.GetIndexOrAppend("urn:probe:mix%up;site");
            fixture.AddMember("Pump", ns, id: new NodeId(7001u));
            fixture.AddMember("Valve", id: new NodeId("A/B_9", ns));
            fixture.AddMember("Blob", ns, id: new NodeId(ByteString.From(255), ns));
            fixture.AddMember("Guid", id: new NodeId(Guid.Parse("ABCDEF01-1234-4321-8000-0123456789AB")));

            await fixture.RunAsync();

            fixture.AssertAuthored(
                "_7BPump_7D_3Ai_3D7001",
                "_7BValve_7D_3Ansu_3Durn_3Aprobe_3Amix_2525up_253Bsite_3Bs_3DA_2FB_5F9",
                "_7BBlob_7D_3Ansu_3Durn_3Aprobe_3Amix_2525up_253Bsite_3Bb_3D_2Fw_3D_3D",
                "_7BGuid_7D_3Ag_3Dabcdef01_2D1234_2D4321_2D8000_2D0123456789ab");
        }

        /// <summary>
        /// Verifies path names are relative to the selected member and independent of the container traversal.
        /// </summary>
        [Test]
        public async Task PropertyPathUsesMemberInsideExplicitContainerAsync()
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:/Label");
            NodeId container = fixture.Space.AddObject(fixture.Owner, "Rack", UaObjectTypeIds.BaseObjectType);
            fixture.SetContainerPath();
            fixture.AddProperty(fixture.AddMember("Inside", parent: container),
                Variant.From("Exact"), UaDataTypeIds.String);
            fixture.AddMember("Outside");

            await fixture.RunAsync();

            fixture.AssertAuthored("Exact");
        }

        /// <summary>
        /// A terminal wildcard uses checked Browse rather than issuing an invalid Translate request.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task WildcardNamePathRequiresOneDistinctTargetAsync(bool ambiguous)
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:/Metadata<#HasProperty>");
            NodeId member = fixture.AddMember("Member");
            NodeId metadata = fixture.Space.AddObject(
                member, "Metadata", UaObjectTypeIds.BaseObjectType, ReferenceTypeIds.HasComponent);
            fixture.AddProperty(metadata, Variant.From("Exact"), UaDataTypeIds.String);
            if (ambiguous)
            {
                fixture.AddProperty(metadata, Variant.From(42.0), UaDataTypeIds.Double);
            }
            await fixture.RunAsync();
            if (ambiguous)
            {
                fixture.AssertRefused("BadTooManyMatches");
            }
            else
            {
                fixture.AssertAuthored("Exact");
            }
        }

        /// <summary>
        /// The unnamed terminal step cannot ignore a foreign hit even when exactly one local Property matches.
        /// </summary>
        [Test]
        public async Task WildcardNamePathRefusesMixedLocalAndRemoteBrowseTargetsAsync()
        {
            using var fixture = new Fixture();
            NodeId member = fixture.AddMember("Member");
            NodeId local = fixture.AddProperty(member, Variant.From("WouldOtherwiseCompose"), UaDataTypeIds.String);
            fixture.SetNameSource("path:<HasProperty>");
            fixture.AppendForeignBrowseHit(member, local);

            await fixture.RunAsync();

            fixture.AssertRefused("BadNotSupported");
        }

        /// <summary>
        /// A stale, incomplete or foreign result cannot be dropped to make a local match appear unique.
        /// </summary>
        [TestCase("partial", "BadNotSupported")]
        [TestCase("foreign", "BadNotSupported")]
        [TestCase("ambiguous", "BadTooManyMatches")]
        [TestCase("missing", "BadNotFound")]
        public async Task NamePathRefusesUnverifiableOrNonuniqueTargetsAsync(string fault, string status)
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:/Label");
            NodeId member = fixture.AddMember("Member");
            NodeId id = fixture.AddProperty(member, Variant.From("WouldOtherwiseCompose"), UaDataTypeIds.String);
            NodeId other = fixture.AddProperty(member, Variant.From("Other"), UaDataTypeIds.String);
            fixture.Translate(_ => fault switch
            {
                "partial" => FakeSession.TranslateResponse(StatusCodes.Good, Complete(id),
                    new BrowsePathTarget { TargetId = new ExpandedNodeId(id), RemainingPathIndex = 0 }),
                "foreign" => FakeSession.TranslateResponse(StatusCodes.Good, Complete(id), new BrowsePathTarget
                {
                    TargetId = new ExpandedNodeId(other, Opc.Ua.Namespaces.OpcUa, serverIndex: 1),
                    RemainingPathIndex = uint.MaxValue
                }),
                "ambiguous" => FakeSession.TranslateResponse(StatusCodes.Good, Complete(id), Complete(other)),
                _ => FakeSession.TranslateResponse(StatusCodes.BadNoMatch)
            });

            await fixture.RunAsync();

            fixture.AssertRefused(status);
        }

        /// <summary>
        /// A missing, non-scalar or incompatible observation rejects an otherwise valid descriptor.
        /// </summary>
        [TestCase("type-definition", "BadTypeMismatch")]
        [TestCase("node-class", "BadTypeMismatch")]
        [TestCase("value-rank", "BadTypeMismatch")]
        [TestCase("array", "BadTypeMismatch")]
        [TestCase("float", "BadTypeMismatch")]
        [TestCase("mismatch", "BadTypeMismatch")]
        [TestCase("null", "BadTypeMismatch")]
        [TestCase("uncertain", "Uncertain")]
        [TestCase("bad", "BadNotReadable")]
        public async Task NamePathRefusesIncompatiblePropertyBeforeAnyEditAsync(string fault, string status)
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:/Label");
            NodeId first = fixture.AddMember("First");
            fixture.AddProperty(first, Variant.From("WouldOtherwiseCompose"), UaDataTypeIds.String);
            NodeId late = fixture.AddMember("Late");
            if (fault == "node-class")
            {
                fixture.Space.AddObject(late, "Label", UaObjectTypeIds.BaseObjectType, ReferenceTypeIds.HasComponent);
            }
            else
            {
                (Variant value, NodeId type) = fault switch
                {
                    "array" => (Variant.From(ArrayOf.Wrapped("value")), UaDataTypeIds.String),
                    "float" => (Variant.From(42.0), UaDataTypeIds.Double),
                    "mismatch" => (Variant.From(ulong.MaxValue), UaDataTypeIds.Int64),
                    "null" => (Variant.Null, UaDataTypeIds.String),
                    _ => (Variant.From("value"), UaDataTypeIds.String)
                };
                NodeId id = fixture.AddProperty(late, value, type,
                    fault == "value-rank" ? ValueRanks.Any : ValueRanks.Scalar,
                    fault == "type-definition" ? VariableTypeIds.BaseDataVariableType : VariableTypeIds.PropertyType);
                if (fault is "uncertain" or "bad")
                {
                    StatusCode quality = fault == "uncertain" ? StatusCodes.Uncertain : StatusCodes.BadNotReadable;
                    fixture.Space.SetValue(id, new DataValue(value, quality));
                }
            }
            await fixture.RunAsync();

            fixture.AssertRefused(status);
        }

        /// <summary>
        /// Malformed path text and bad source reads cannot trigger the BrowseName default.
        /// </summary>
        [TestCase("path:", "BadSyntaxError")]
        [TestCase("path:Label", "BadSyntaxError")]
        [TestCase("path:/0:", "BadSyntaxError")]
        [TestCase("path:/Label&", "BadIndexRangeInvalid")]
        [TestCase("path:<Unknown>Label", "BadReferenceTypeIdInvalid")]
        [TestCase("path:/65535:Label", "BadBrowseNameInvalid")]
        [TestCase("template:{Unknown}", "BadSyntaxError")]
        [TestCase("template:{BrowseName", "BadSyntaxError")]
        [TestCase("template:bad}", "BadSyntaxError")]
        [TestCase("BrowseName", "BadNotReadable")]
        public async Task InvalidNameSourceDoesNotFallBackToBrowseNameAsync(string source, string status)
        {
            using var fixture = new Fixture();
            NodeId property = fixture.SetNameSource(source);
            fixture.AddMember("WouldOtherwiseCompose");
            if (status == "BadNotReadable")
            {
                fixture.Space.SetValue(property, new DataValue(Variant.From(source), StatusCodes.BadNotReadable));
            }
            await fixture.RunAsync();

            fixture.AssertRefused(status);
            fixture.Session.Verify(s => s.TranslateBrowsePathsToNodeIdsAsync(
                It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// A later colliding name does not author an earlier candidate or overwrite prior opinions.
        /// </summary>
        [Test]
        public async Task PropertyNameCollisionPreservesEarlierLayerWithoutAnyNewEditsAsync()
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:/Label");
            fixture.AddProperty(fixture.AddMember("First"), Variant.From("42"), UaDataTypeIds.String);
            await fixture.RunAsync();
            fixture.AssertAuthored("_342");
            byte[] baseline = File.ReadAllBytes(fixture.Layer);
            fixture.AddProperty(fixture.AddMember("NewBeforeCollision"), Variant.From("Other"), UaDataTypeIds.String);
            fixture.AddProperty(fixture.AddMember("Duplicate"), Variant.From(42u), UaDataTypeIds.UInt32);

            await fixture.RunAsync();

            fixture.AssertRefused("BadBrowseNameDuplicated", priorEdits: 1);
            Assert.That(File.ReadAllBytes(fixture.Layer), Is.EqualTo(baseline));
        }

        /// <summary>
        /// Verifies exact admission at the path limit and refusal of raw, UTF-8 and escaped overflows.
        /// </summary>
        [TestCase("exact")]
        [TestCase("raw")]
        [TestCase("utf8")]
        [TestCase("escaped")]
        public async Task PropertyNameGuardsFullEncodedPathBudgetAsync(string shape)
        {
            using var fixture = new Fixture();
            fixture.SetNameSource("path:/Label");
            int budget = UsdFileSink.MaxPrimPathLength - "/World/Components/".Length;
            string value = shape switch
            {
                "raw" => new string('A', budget + 1),
                "utf8" => new string('\u00e9', (budget / 2) + 1),
                "escaped" => new string('_', (budget / 3) + 1),
                _ => new string('A', budget)
            };
            fixture.AddProperty(fixture.AddMember("Member"), Variant.From(value), UaDataTypeIds.String);
            await fixture.RunAsync();
            if (shape == "exact")
            {
                fixture.AssertAuthored(value);
            }
            else
            {
                fixture.AssertRefused("BadEncodingLimitsExceeded");
            }
        }

        /// <summary>
        /// Builds one completely translated local match for the fixture.
        /// </summary>
        private static BrowsePathTarget Complete(NodeId id)
        {
            return new() { TargetId = new ExpandedNodeId(id), RemainingPathIndex = uint.MaxValue };
        }

        /// <summary>
        /// Runs the real connector against a controlled UA service backed by an address space and records sink edits.
        /// </summary>
        private sealed class Fixture : IDisposable
        {
            /// <summary>
            /// Creates an ordinary registered representation, its owned component descriptor and a recording sink.
            /// </summary>
            public Fixture()
            {
                ushort ns = Space.OpenUsdNamespaceIndex;
                var representationType = new NodeId(OpenUsdModel.RepresentationTypeId, ns);
                NodeId facility = Space.AddObject(Opc.Ua.ObjectIds.Server, "OpenUSD", browseNameNamespace: ns);
                NodeId registry = Space.AddObject(facility, "Representations");
                NodeId rep = Space.AddObject(registry, "Machine", representationType);
                Owner = Space.AddObject(Opc.Ua.ObjectIds.Server, "Machine", UaObjectTypeIds.BaseObjectType);
                Space.AddObject(Owner, "Representation", representationType, ReferenceTypeIds.HasAddIn, nodeId: rep);
                m_descriptor = Space.AddObject(rep, "Components", new NodeId(OpenUsdModel.ComponentBindingTypeId, ns));
                AddDescriptorProperty("Cardinality", Variant.From((int)OpenUsdCardinality.Many));
                AddDescriptorProperty("ComponentTypeDefinition", Variant.From(UaObjectTypeIds.BaseObjectType));
                AddDescriptorProperty("TargetPrimPath", Variant.From("/World/Components"));
                Session = FakeSession.Create(Space);
                Session.SetupGet(s => s.NodeCache).Returns(Cache.Object);
                Cache.Setup(c => c.FindReferenceTypeAsync(
                        new QualifiedName("HasProperty"), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ReferenceTypeIds.HasProperty);
                Session.Setup(s => s.AddSubscription(It.IsAny<Subscription>())).Returns((Subscription sub) =>
                {
                    sub.Session = Session.Object;
                    return true;
                });
                Session.Setup(s => s.CreateSubscriptionAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<uint>(),
                    It.IsAny<bool>(), It.IsAny<byte>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new CreateSubscriptionResponse
                    {
                        SubscriptionId = 1,
                        RevisedPublishingInterval = 1000,
                        RevisedMaxKeepAliveCount = 10,
                        RevisedLifetimeCount = 100
                    });
                Session.Setup(s => s.DeleteSubscriptionsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new DeleteSubscriptionsResponse { Results = [StatusCodes.Good] });
                Session.Setup(s => s.SetPublishingModeAsync(
                    It.IsAny<RequestHeader>(), true, It.IsAny<ArrayOf<uint>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new SetPublishingModeResponse { Results = [StatusCodes.Good] });

                Translate(TranslateNamedStep);
                var loggerFactory = new Mock<ILoggerFactory>();
                loggerFactory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(m_logs.CreateLogger);
                m_telemetry.SetupGet(t => t.LoggerFactory).Returns(loggerFactory.Object);
                var file = new UsdFileSink(Layer);
                m_sink.Setup(s => s.ComposePrim(It.IsAny<string>(), It.IsAny<OpenUsdCompositionArc>(),
                    It.IsAny<string?>(), It.IsAny<bool>())).Callback<string, OpenUsdCompositionArc, string?, bool>(
                        (path, arc, asset, active) =>
                        {
                            m_authored.Add(path);
                            file.ComposePrim(path, arc, asset, active);
                        });
            }

            /// <summary>
            /// Gets the fixture's address space.
            /// </summary>
            public FakeAddressSpace Space { get; } = new();

            /// <summary>
            /// Gets the mocked session.
            /// </summary>
            public Mock<ISession> Session { get; }

            /// <summary>
            /// Gets the SDK's mocked asynchronous reference-type lookup.
            /// </summary>
            public Mock<INodeCache> Cache { get; } = new();

            /// <summary>
            /// Gets the represented Object.
            /// </summary>
            public NodeId Owner { get; }

            /// <summary>
            /// Gets the test layer path.
            /// </summary>
            public string Layer { get; } =
                Path.Combine(Path.GetTempPath(), "usd-many-names-" + Guid.NewGuid() + ".usda");

            /// <summary>
            /// Adds a selectable Object to the represented Object or the named container.
            /// </summary>
            public NodeId AddMember(string name, ushort ns = 0, NodeId parent = default, NodeId id = default)
            {
                return Space.AddObject(parent.IsNull ? Owner : parent, name, UaObjectTypeIds.BaseObjectType,
                    ReferenceTypeIds.HasComponent, ns, id);
            }

            /// <summary>
            /// Adds a target with explicit independent wire metadata.
            /// </summary>
            public NodeId AddProperty(NodeId parent, Variant value, NodeId type, int rank = ValueRanks.Scalar,
                NodeId typeDefinition = default)
            {
                NodeId id = Space.AddVariable(parent, "Label", value, ReferenceTypeIds.HasProperty);
                Space.SetVariableShape(id, typeDefinition.IsNull ? VariableTypeIds.PropertyType : typeDefinition,
                    type, rank);
                return id;
            }

            /// <summary>
            /// Declares the naming mode on the descriptor.
            /// </summary>
            public NodeId SetNameSource(string source)
            {
                return AddDescriptorProperty("TargetPrimNameSource",
                Variant.From(source));
            }

            /// <summary>
            /// Selects the Rack using Organizes, independently of the member filter.
            /// </summary>
            public void SetContainerPath()
            {
                AddDescriptorProperty("ComponentBrowsePath",
                Variant.FromStructure(new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            TargetName = new QualifiedName("Rack")
                        }
                    ]
                }));
            }

            /// <summary>
            /// Controls the Translate response without changing Browse or Read behavior.
            /// </summary>
            public void Translate(Func<BrowsePath, TranslateBrowsePathsToNodeIdsResponse> translate)
            {
                Session.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RequestHeader _, ArrayOf<BrowsePath> paths, CancellationToken _) =>
                    {
                        Assert.That(paths.Count, Is.EqualTo(1));
                        return translate(paths[0]);
                    });
            }

            /// <summary>
            /// Adds a foreign result to only the terminal HasProperty Browse, retaining the local result.
            /// </summary>
            public void AppendForeignBrowseHit(NodeId member, NodeId property)
            {
                Session.Setup(s => s.BrowseAsync(It.IsAny<RequestHeader>(), It.IsAny<ViewDescription>(),
                    It.IsAny<uint>(), It.IsAny<ArrayOf<BrowseDescription>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RequestHeader _, ViewDescription _, uint _,
                        ArrayOf<BrowseDescription> nodes, CancellationToken _) =>
                    {
                        BrowseResponse response = Space.Browse(nodes);
                        for (int i = 0; i < nodes.Count; i++)
                        {
                            if (nodes[i].NodeId != member || nodes[i].ReferenceTypeId != ReferenceTypeIds.HasProperty)
                            {
                                continue;
                            }
                            var references = response.Results[i].References.ToList();
                            references.Add(new ReferenceDescription
                            {
                                NodeId = new ExpandedNodeId(property, Opc.Ua.Namespaces.OpcUa, serverIndex: 1),
                                NodeClass = NodeClass.Variable,
                                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                                BrowseName = new QualifiedName("Foreign"),
                                IsForward = true
                            });
                            response.Results[i].References = references.ToArrayOf();
                        }
                        return response;
                    });
            }

            /// <summary>
            /// Exercises the ordinary connector entry point.
            /// </summary>
            public async Task RunAsync()
            {
                await using var connector = new OpenUsdConnector(
                    Session.Object, m_sink.Object, new OpenUsdConnectorOptions(), m_telemetry.Object);
                await connector.StartAsync(CancellationToken.None);
            }

            /// <summary>
            /// Checks exact sink paths and actual USD layer declarations.
            /// </summary>
            public void AssertAuthored(params string[] names)
            {
                Assert.That(m_authored, Has.Count.EqualTo(names.Length));
                string text = File.ReadAllText(Layer);
                foreach (string name in names)
                {
                    Assert.That(m_authored, Does.Contain("/World/Components/" + name));
                    Assert.That(text, Does.Contain($"over \"{name}\""));
                }
                TestContext.Out.WriteLine(text);
            }

            /// <summary>
            /// Checks diagnostic status and proves the rejected preflight issued no edit.
            /// </summary>
            public void AssertRefused(string status, int priorEdits = 0)
            {
                Assert.That(m_authored, Has.Count.EqualTo(priorEdits));
                if (priorEdits == 0)
                {
                    Assert.That(File.Exists(Layer), Is.False);
                }
                Assert.That(m_logs.Records, Has.Count.EqualTo(1));
                Assert.That(m_logs.Records[0].Properties["StatusCode"]?.ToString(), Does.StartWith(status));
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                m_logs.Dispose();
                File.Delete(Layer);
            }

            /// <summary>
            /// Supplies a real declaration property in the binding namespace.
            /// </summary>
            private NodeId AddDescriptorProperty(string name, Variant value)
            {
                return Space.AddVariable(
                    m_descriptor, name, value, ReferenceTypeIds.HasProperty, Space.OpenUsdNamespaceIndex);
            }

            /// <summary>
            /// Resolves one named path step against the fixture's actual references.
            /// </summary>
            private TranslateBrowsePathsToNodeIdsResponse TranslateNamedStep(BrowsePath path)
            {
                Assert.That(path.RelativePath.Elements.Count, Is.EqualTo(1));
                RelativePathElement step = path.RelativePath.Elements[0];
                ArrayOf<ReferenceDescription> edges = Space.Browse(
                [
                    new BrowseDescription
                    {
                        NodeId = path.StartingNode,
                        BrowseDirection = step.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward,
                        ReferenceTypeId = step.ReferenceTypeId,
                        IncludeSubtypes = step.IncludeSubtypes
                    }
                ]).Results[0].References;
                var targets = new List<BrowsePathTarget>();
                foreach (ReferenceDescription edge in edges)
                {
                    if (edge.BrowseName == step.TargetName)
                    {
                        targets.Add(new BrowsePathTarget
                        {
                            TargetId = edge.NodeId,
                            RemainingPathIndex = uint.MaxValue
                        });
                    }
                }
                return FakeSession.TranslateResponse(
                    targets.Count > 0 ? StatusCodes.Good : StatusCodes.BadNoMatch, targets.ToArray());
            }

            private readonly NodeId m_descriptor;
            private readonly Mock<IUsdSink> m_sink = new();
            private readonly Mock<ITelemetryContext> m_telemetry = new();
            private readonly RecordingLoggerProvider m_logs = new(LogLevel.Error);
            private readonly List<string> m_authored = [];
        }
    }
}
