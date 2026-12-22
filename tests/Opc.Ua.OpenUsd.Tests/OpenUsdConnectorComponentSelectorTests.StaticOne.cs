// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    public sealed partial class OpenUsdConnectorComponentSelectorTests
    {
        /// <summary>
        /// Runs the five frozen selector configurations in order with a fresh authored layer for each.
        /// </summary>
        [Test]
        [Category("CTT-OU-Composition-10")]
        public async Task StaticOneRequiresAgreementBetweenSelectorsAndAnyDeclaredTypeAsync()
        {
            for (int step = 1; step <= 5; step++)
            {
                string path = Path.Combine(Path.GetTempPath(), $"openusd-selector-{Guid.NewGuid():N}.usda");
                try
                {
                    var commonType = new NodeId(6300);
                    await using var fixture = new Fixture(
                        OpenUsdCardinality.One, layerPath: path, childType: commonType);
                    NodeId unrelatedType = fixture.Space.NewNodeId();
                    NodeId firstType = fixture.AddObjectSubtype(commonType);
                    NodeId container = fixture.Space.AddObject(fixture.Owner, "Container");
                    NodeId first = fixture.Space.AddObject(container, "First", firstType,
                        ReferenceTypeIds.HasComponent);
                    fixture.Space.SetObjectTypeDefinition(first, firstType);
                    NodeId unrelated = fixture.Space.AddObject(fixture.Owner, "Unrelated", unrelatedType);
                    fixture.Space.SetObjectTypeDefinition(unrelated, unrelatedType);
                    NodeId firstAddIn = fixture.AddOneRepresentation(first, "FirstRepresentation");
                    if (step is 1 or 2 or 5)
                    {
                        fixture.AddOnePath(container, QualifiedName.From("First"));
                    }
                    fixture.AddProperty("ComponentRepresentation",
                        Variant.From(step == 2 ? fixture.ChildRepresentation : firstAddIn));
                    fixture.AddProperty("ComponentReferenceType",
                        Variant.From(step is 3 or 4 ? ReferenceTypeIds.HasProperty : ReferenceTypeIds.HasComponent));
                    fixture.AddProperty("ComponentTypeDefinition", Variant.From(step switch
                    {
                        3 => NodeId.Null,
                        4 or 5 => unrelatedType,
                        _ => commonType
                    }));

                    await fixture.StartAsync();

                    if (step is 1 or 3)
                    {
                        fixture.AssertOneSelection(first, firstAddIn);
                        Assert.That(File.ReadAllText(path),
                            Does.Contain("over \"Components\"").And.Contain("active = true"));
                        TestContext.Out.WriteLine(
                            $"Step {step}: component {first}, AddIn {firstAddIn}; Child authored.");
                    }
                    else
                    {
                        string reason = step == 2
                            ? "ComponentBrowsePath and ComponentRepresentation identify different components."
                            : "The directly selected component does not match ComponentTypeDefinition.";
                        fixture.AssertOneRefusal(nameof(StatusCodes.BadConfigurationError), reason);
                        Assert.That(File.Exists(path), Is.False);
                        TestContext.Out.WriteLine($"Step {step}: BadConfigurationError; no layer authored. {reason}");
                    }
                }
                finally
                {
                    File.Delete(path);
                }
            }
        }

        /// <summary>
        /// Checks exact prefix and final filters, wildcard handling, and distinct-object counting.
        /// </summary>
        [TestCase("intersection")]
        [TestCase("exclude-subtypes")]
        [TestCase("exclude-subtypes-with-direct")]
        [TestCase("type-miss")]
        [TestCase("distinct-targets")]
        [TestCase("duplicate-edge")]
        [TestCase("wildcard-single")]
        [TestCase("wildcard-distinct-targets")]
        [TestCase("unnamed-intermediate")]
        public async Task StaticOneIntersectsTheFinalEdgeWithoutChoosingAmongMatchesAsync(string scenario)
        {
            await using var fixture = new Fixture(OpenUsdCardinality.One);
            NodeId container = fixture.Space.AddObject(fixture.Owner, "Container");
            NodeId type = Opc.Ua.ObjectTypeIds.BaseObjectType;
            NodeId unrelated = new(6300);
            bool wildcard = scenario is "wildcard-single" or "wildcard-distinct-targets";
            NodeId selected = fixture.Space.AddObject(container, "Selected",
                scenario == "type-miss" ? unrelated : type, ReferenceTypeIds.HasOrderedComponent);
            fixture.Space.SetObjectTypeDefinition(selected, scenario == "type-miss" ? unrelated : type);
            fixture.Space.AddObject(container, "Selected", type, ReferenceTypeIds.Organizes);
            fixture.Space.AddObject(container, "Selected", wildcard ? unrelated : type,
                ReferenceTypeIds.HasComponent, fixture.Space.OpenUsdNamespaceIndex);
            if (scenario is "distinct-targets" or "wildcard-distinct-targets")
            {
                fixture.Space.AddObject(container, wildcard ? "Another" : "Selected", type,
                    ReferenceTypeIds.HasComponent);
            }
            if (scenario == "duplicate-edge")
            {
                fixture.Space.AddObject(container, "Selected", type, ReferenceTypeIds.HasComponent, nodeId: selected);
            }
            if (scenario is "distinct-targets" or "exclude-subtypes-with-direct")
            {
                fixture.AddProperty("ComponentRepresentation",
                    Variant.From(fixture.AddOneRepresentation(selected, "SelectedRepresentation")));
            }
            fixture.AddProperty("ComponentTypeDefinition", Variant.From(type));
            fixture.AddProperty("ComponentReferenceType", Variant.From(ReferenceTypeIds.HasComponent));
            fixture.AddOnePath(container, wildcard ? QualifiedName.Null : QualifiedName.From("Selected"),
                excludeSubtypes: scenario is "exclude-subtypes" or "exclude-subtypes-with-direct",
                unnamedIntermediate: scenario == "unnamed-intermediate");

            await fixture.StartAsync();

            switch (scenario)
            {
                case "unnamed-intermediate":
                    fixture.AssertOneRefusal(nameof(StatusCodes.BadBrowseNameInvalid),
                        "Local One component selection could not be completed.");
                    break;
                case "distinct-targets":
                case "wildcard-distinct-targets":
                    fixture.AssertOneRefusal(nameof(StatusCodes.BadTooManyMatches),
                        "ComponentBrowsePath resolves to multiple matching components.");
                    break;
                case "exclude-subtypes":
                case "exclude-subtypes-with-direct":
                case "type-miss":
                    fixture.AssertOneUnresolved();
                    break;
                default:
                    fixture.AssertOneSelection(selected, NodeId.Null);
                    break;
            }
        }

        /// <summary>
        /// An eligible path cannot replace a missing direct owner or an ineligible AddIn.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task StaticOneDoesNotAuthorWithoutAnEligibleDirectAddInAsync(bool hasOwner)
        {
            await using var fixture = new Fixture(OpenUsdCardinality.One);
            NodeId container = fixture.Space.AddObject(fixture.Owner, "Container");
            fixture.Space.AddObject(container, "Selected",
                Opc.Ua.ObjectTypeIds.BaseObjectType, ReferenceTypeIds.HasComponent);
            fixture.AddOnePath(container, QualifiedName.From("Selected"));
            NodeId ineligible = fixture.Space.AddObject(
                fixture.Child, "Ineligible", Opc.Ua.ObjectTypeIds.BaseObjectType,
                hasOwner ? ReferenceTypeIds.HasAddIn : ReferenceTypeIds.HasComponent);
            fixture.Space.SetObjectTypeDefinition(ineligible, Opc.Ua.ObjectTypeIds.BaseObjectType);
            fixture.AddProperty("ComponentRepresentation", Variant.From(ineligible));

            await fixture.StartAsync();

            if (hasOwner)
            {
                fixture.AssertOneRefusal(nameof(StatusCodes.BadConfigurationError),
                    "ComponentRepresentation must identify an OpenUSD representation AddIn.");
            }
            else
            {
                fixture.AssertOneUnresolved();
            }
        }

        private sealed partial class Fixture
        {
            /// <summary>
            /// Adds a distinct type whose ancestry can satisfy a component type selector.
            /// </summary>
            public NodeId AddObjectSubtype(NodeId parent)
            {
                NodeId type = Space.NewNodeId();
                m_objectSupertypes.Add(type, parent);
                return type;
            }

            /// <summary>
            /// Adds a distinct, typed OpenUSD representation attached to the supplied component.
            /// </summary>
            public NodeId AddOneRepresentation(NodeId owner, string name)
            {
                var type = new NodeId(OpenUsdModel.RepresentationTypeId, Space.OpenUsdNamespaceIndex);
                NodeId addIn = Space.AddObject(owner, name, type, ReferenceTypeIds.HasAddIn);
                Space.SetObjectTypeDefinition(addIn, type);
                return addIn;
            }

            /// <summary>
            /// Exposes a two-step path and serves its first step only when the exact criteria reach Translate.
            /// </summary>
            public void AddOnePath(NodeId container, QualifiedName finalName, bool excludeSubtypes = false,
                bool unnamedIntermediate = false)
            {
                AddProperty("ComponentBrowsePath", Variant.FromStructure(new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            IncludeSubtypes = false,
                            TargetName = unnamedIntermediate ? QualifiedName.Null : QualifiedName.From("Container")
                        },
                        new RelativePathElement
                        {
                            ReferenceTypeId = excludeSubtypes
                                ? ReferenceTypeIds.HasComponent : ReferenceTypeIds.HierarchicalReferences,
                            IncludeSubtypes = !excludeSubtypes,
                            TargetName = finalName
                        }
                    ]
                }));
                m_session.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(It.IsAny<RequestHeader>(),
                        It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RequestHeader _, ArrayOf<BrowsePath> request, CancellationToken _) =>
                    {
                        Assert.That(unnamedIntermediate, Is.False, "An unnamed intermediate must not be translated.");
                        Assert.That(request.Count, Is.EqualTo(1));
                        Assert.That(request[0].StartingNode, Is.EqualTo(Owner));
                        Assert.That(request[0].RelativePath.Elements.Count, Is.EqualTo(1));
                        RelativePathElement prefix = request[0].RelativePath.Elements[0];
                        Assert.That(prefix.TargetName, Is.EqualTo(QualifiedName.From("Container")));
                        Assert.That(prefix.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
                        Assert.That(prefix.IsInverse, Is.False);
                        Assert.That(prefix.IncludeSubtypes, Is.False);
                        var target = new BrowsePathTarget { TargetId = container, RemainingPathIndex = uint.MaxValue };
                        return FakeSession.TranslateResponse(StatusCodes.Good, target, target);
                    });
            }

            /// <summary>
            /// Checks selection identities in diagnostics as well as the actual fixed-target write.
            /// </summary>
            public void AssertOneSelection(NodeId component, NodeId addIn)
            {
                Assert.That(Sink.ComposedPrimCount, Is.EqualTo(1));
                Assert.That(Sink.IsPrimActive("/World/Components"), Is.True);
                Assert.That(Errors, Is.Empty);
                RecordedLogRecord receipt = m_logs.Records.Single(
                    r => r.EventId.Name == nameof(OpenUsdConnectorLog.ComponentOneComposed));
                Assert.That(receipt.Properties["ComponentId"]?.ToString(), Is.EqualTo(component.ToString()));
                Assert.That(receipt.Properties["RepresentationId"]?.ToString(), Is.EqualTo(addIn.ToString()));
            }

            /// <summary>
            /// Checks a selector rejection with no authored component or value.
            /// </summary>
            public void AssertOneRefusal(string status, string reason)
            {
                Assert.That(Sink.ComposedPrimCount, Is.Zero);
                Assert.That(Sink.TotalWrites, Is.Zero);
                Assert.That(Sink.TimeSampleWrites, Is.Zero);
                RecordedLogRecord error = Errors.Single();
                Assert.That(error.Properties["StatusCode"]?.ToString(), Does.StartWith(status));
                Assert.That(error.Properties["Reason"], Is.EqualTo(reason));
            }

            /// <summary>
            /// Checks an unresolved selection without authoring or reporting a configuration error.
            /// </summary>
            public void AssertOneUnresolved()
            {
                Assert.That(Sink.ComposedPrimCount, Is.Zero);
                Assert.That(Errors, Is.Empty);
                Assert.That(m_logs.Records.Count(
                    r => r.EventId.Name == nameof(OpenUsdConnectorLog.ComponentOneUnresolved)), Is.EqualTo(1));
            }

            /// <summary>
            /// Resolves the fake graph's relevant ObjectType and standard ReferenceType subtypes.
            /// </summary>
            private bool IsFixtureSubtypeOf(NodeId actual, NodeId expected)
            {
                while (m_objectSupertypes.TryGetValue(actual, out NodeId parent))
                {
                    if (parent == expected)
                    {
                        return true;
                    }
                    actual = parent;
                }
                return FakeAddressSpace.IsReferenceSubtypeOf(actual, expected);
            }

            private readonly Dictionary<NodeId, NodeId> m_objectSupertypes = [];
        }
    }
}
