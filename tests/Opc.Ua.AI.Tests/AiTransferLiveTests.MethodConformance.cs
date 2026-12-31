// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Verifies the declarations and Method argument lists over the same Session as the type hierarchy.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AiModelManagement-02")]
        [Category("CTT-AiModelManagement-03")]
        [Category("CTT-AI-Learning-Capture-01")]
        public Task HostedAiDeclarationsAndMethodArgumentsMatchTheNodeSetAsync()
        {
            return WithReadOnlyAiSessionAsync(async (session, ct) =>
            {
                await VerifyRcAiTypesAsync(session, ct).ConfigureAwait(false);
                var model = XElement.Load(AiStructureConformanceTests.FrozenNodeSetPath);
                await new DeclarationCheck(session, model).VerifyAsync(ct).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// Verifies native enum definitions independently of generated C# enum labels and ordinals.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AiModelManagement-DataTypes-01")]
        public Task HostedAiEnumerationsMatchTheModelAsync()
        {
            return WithReadOnlyAiSessionAsync((session, ct) => CompanionEnumContract.VerifyAsync(
                session, XElement.Load(AiStructureConformanceTests.FrozenNodeSetPath), 16, ct));
        }

        /// <summary>
        /// Reads the six non-hierarchical references and compares their direction and inverse names.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AiModelManagement-ReferenceTypes-01")]
        public Task HostedReferenceTypesAreConcreteAndDirectionalAsync()
        {
            return WithReadOnlyAiSessionAsync(async (session, ct) =>
            {
                var model = XElement.Load(AiStructureConformanceTests.FrozenNodeSetPath);
                XNamespace nodes = model.Name.Namespace;
                ushort ns = checked((ushort)session.NamespaceUris.GetIndex(Namespaces.AI));
                var references = new List<ReferenceDescription>();
                await foreach (ReferenceDescription reference in session.EnumerateReferencesAsync(
                    Ua.ReferenceTypeIds.NonHierarchicalReferences, Ua.ReferenceTypeIds.HasSubtype,
                    includeSubtypes: false, ct: ct).ConfigureAwait(false))
                {
                    if (reference.BrowseName.NamespaceIndex == ns)
                    {
                        references.Add(reference);
                    }
                }
                Assert.That(references, Has.Count.EqualTo(6));
                XElement[] definitions = model.Elements(nodes + "UAReferenceType").ToArray();
                Assert.That(definitions, Has.Length.EqualTo(6));
                foreach (XElement definition in definitions)
                {
                    string name = QualifiedName.Parse(definition.Attribute("BrowseName")!.Value).Name!;
                    ReferenceDescription reference = references.Single(r => r.BrowseName.Name == name);
                    Assert.That(reference.NodeClass, Is.EqualTo(NodeClass.ReferenceType));
                    NodeId id = LocalDiscoveryTarget(reference.NodeId, session);
                    Assert.That(id, Is.EqualTo(NodeId.Parse(definition.Attribute("NodeId")!.Value)
                        .WithNamespaceIndex(ns)));
                    ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                        [
                            new ReadValueId { NodeId = id, AttributeId = Attributes.IsAbstract },
                            new ReadValueId { NodeId = id, AttributeId = Attributes.Symmetric },
                            new ReadValueId { NodeId = id, AttributeId = Attributes.InverseName }
                        ], ct).ConfigureAwait(false);
                    Assert.That(read.Results.Count, Is.EqualTo(3));
                    Assert.That(read.Results.ToList().All(v => v.StatusCode == StatusCodes.Good), Is.True, name);
                    Assert.That(read.Results[0].WrappedValue, Is.EqualTo(Variant.From(false)), name);
                    Assert.That(read.Results[1].WrappedValue, Is.EqualTo(Variant.From(false)), name);
                    Assert.That(read.Results[2].WrappedValue.TryGetValue(out LocalizedText inverse), Is.True, name);
                    Assert.That(inverse.Text, Is.EqualTo(definition.Element(nodes + "InverseName")!.Value), name);
                }
            });
        }

        private sealed class DeclarationCheck
        {
            public DeclarationCheck(ISession session, XElement model)
            {
                m_session = session;
                m_nodes = model.Name.Namespace;
                m_model = model;
                m_index = [0, .. model.Element(m_nodes + "NamespaceUris")!.Elements()
                    .Select(uri => checked((ushort)session.NamespaceUris.GetIndex(uri.Value)))];
                m_aliases = model.Element(m_nodes + "Aliases")!.Elements().ToDictionary(
                    alias => alias.Attribute("Alias")!.Value, alias => alias.Value, StringComparer.Ordinal);
                m_members = model.Elements().ToLookup(n => (string?)n.Attribute("ParentNodeId"));
            }

            public async Task VerifyAsync(CancellationToken ct)
            {
                var parents = new Queue<XElement>(m_model.Elements(m_nodes + "UAObjectType")
                    .Where(type => (string?)type.Attribute("BrowseName") != "2:ModelPromotedEventType"));
                Assert.That(parents, Has.Count.EqualTo(23));
                var seen = new HashSet<NodeId>();
                int methods = 0;
                int stateMachines = 0;
                while (parents.TryDequeue(out XElement? parent))
                {
                    string sourceId = parent.Attribute("NodeId")!.Value;
                    bool method = parent.Name == m_nodes + "UAMethod";
                    if (!method && !m_members.Contains(sourceId))
                    {
                        continue;
                    }
                    var members = new List<ReferenceDescription>();
                    await foreach (ReferenceDescription child in m_session.EnumerateReferencesAsync(
                        Resolve(sourceId), Ua.ReferenceTypeIds.HierarchicalReferences, ct: ct).ConfigureAwait(false))
                    {
                        members.Add(child);
                    }
                    if (parent.Name == m_nodes + "UAObjectType" &&
                        parent.Element(m_nodes + "References")!.Elements()
                            .Any(r => (string?)r.Attribute("ReferenceType") == "i=41"))
                    {
                        stateMachines++;
                        await VerifyTargetsAsync(parent, "i=41", ct).ConfigureAwait(false);
                        Assert.That(members.Where(m => m.NodeClass == NodeClass.Method)
                            .Select(m => m.BrowseName.Name).Intersect(s_programControls, StringComparer.Ordinal),
                            Is.Empty, sourceId);
                    }
                    if (method)
                    {
                        methods++;
                        foreach (string direction in s_directions)
                        {
                            int count = m_members[sourceId].Count(m => (string?)m.Attribute("BrowseName") == direction);
                            Assert.That(members.Count(m => m.BrowseName == new QualifiedName(direction)),
                                Is.EqualTo(count), $"{sourceId}/{direction}");
                        }
                    }
                    foreach (XElement member in m_members[sourceId])
                    {
                        NodeId id = Resolve(member.Attribute("NodeId")!.Value);
                        Assert.That(seen.Add(id), Is.True, id.ToString());
                        var local = QualifiedName.Parse(member.Attribute("BrowseName")!.Value);
                        var name = new QualifiedName(local.Name, m_index[local.NamespaceIndex]);
                        string label = $"{sourceId}/{name}";
                        XElement references = member.Element(m_nodes + "References")!;
                        XElement parentEdge = references.Elements().Single(r => r.Value == sourceId &&
                            (bool?)r.Attribute("IsForward") == false &&
                            (string?)r.Attribute("ReferenceType") is "HasProperty" or "HasComponent" or "Organizes");
                        NodeId edge = Resolve(parentEdge.Attribute("ReferenceType")!.Value);
                        ReferenceDescription[] matching = [.. members.Where(m => m.ReferenceTypeId == edge &&
                            m.BrowseName == name &&
                            m.IsForward)];
                        Assert.That(matching, Has.Length.EqualTo(1), label);
                        Assert.That(LocalDiscoveryTarget(matching[0].NodeId, m_session), Is.EqualTo(id), label);
                        await VerifyMemberAsync(member, id, name, method, ct).ConfigureAwait(false);
                        parents.Enqueue(member);
                    }
                }
                Assert.That(methods, Is.EqualTo(15));
                Assert.That(stateMachines, Is.EqualTo(5));
                Assert.That(seen, Has.Count.EqualTo(379));
            }

            private async Task VerifyMemberAsync(
                XElement member, NodeId id, QualifiedName name, bool argumentProperty, CancellationToken ct)
            {
                string label = $"{id}/{name}";
                bool variable = member.Name == m_nodes + "UAVariable";
                var attributes = new List<uint> { Attributes.BrowseName, Attributes.NodeClass };
                if (variable)
                {
                    attributes.AddRange([Attributes.DataType, Attributes.ValueRank, Attributes.ArrayDimensions]);
                }
                bool number = name.NamespaceIndex == 0 &&
                    name.Name is "StateNumber" or "TransitionNumber" or "MaxRecycleCount" or "Creatable";
                if (argumentProperty || number)
                {
                    attributes.Add(Attributes.Value);
                }
                ReadResponse read = await m_session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    attributes.Select(a => new ReadValueId { NodeId = id, AttributeId = a }).ToArrayOf(), ct)
                    .ConfigureAwait(false);
                Assert.That(read.Results.Count, Is.EqualTo(attributes.Count), label);
                foreach (DataValue result in read.Results)
                {
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), label);
                }
                Assert.That(read.Results[0].WrappedValue, Is.EqualTo(Variant.From(name)), label);
                Assert.That(read.Results[1].WrappedValue.TryGetValue(out int nodeClass), Is.True, label);
                Assert.That("UA" + (NodeClass)nodeClass, Is.EqualTo(member.Name.LocalName), label);
                if (variable)
                {
                    NodeId dataType = Resolve(member.Attribute("DataType")!.Value);
                    int rank = (int?)member.Attribute("ValueRank") ?? ValueRanks.Scalar;
                    Assert.That(read.Results[2].WrappedValue, Is.EqualTo(Variant.From(dataType)), label);
                    Assert.That(read.Results[3].WrappedValue, Is.EqualTo(Variant.From(rank)), label);
                    // A positive rank requires one entry per dimension; zero means the maximum is unknown.
                    uint[] dimensions = member.Attribute("ArrayDimensions")?.Value.Split(',')
                        .Select(v => uint.Parse(v, CultureInfo.InvariantCulture)).ToArray() ??
                        new uint[Math.Max(rank, 0)];
                    Variant actual = read.Results[4].WrappedValue;
                    if (actual.IsNull)
                    {
                        Assert.That(dimensions, Is.Empty, label);
                    }
                    else
                    {
                        Assert.That(actual.TryGetValue(out ArrayOf<uint> sizes), Is.True, label);
                        Assert.That(sizes.ToArray() ?? [], Is.EqualTo(dimensions), label);
                    }
                    if (argumentProperty)
                    {
                        VerifyArguments(member, read.Results[5].WrappedValue, label);
                    }
                    else if (number)
                    {
                        XElement scalar = member.Element(m_nodes + "Value")!.Elements().Single();
                        Variant expectedValue = name.Name == "Creatable"
                            ? Variant.From(false)
                            : Variant.From((uint)scalar);
                        Assert.That(read.Results[5].WrappedValue, Is.EqualTo(expectedValue), label);
                    }
                }
                await VerifyTargetsAsync(member, "HasModellingRule", ct).ConfigureAwait(false);
                if (member.Name != m_nodes + "UAMethod")
                {
                    await VerifyTargetsAsync(member, "HasTypeDefinition", ct).ConfigureAwait(false);
                }
                foreach (string relation in s_stateReferences)
                {
                    if (member.Element(m_nodes + "References")!.Elements().Any(r =>
                        (string?)r.Attribute("ReferenceType") == relation && (bool?)r.Attribute("IsForward") != false))
                    {
                        await VerifyTargetsAsync(member, relation, ct).ConfigureAwait(false);
                    }
                }
            }

            private async Task VerifyTargetsAsync(XElement member, string relation, CancellationToken ct)
            {
                NodeId id = Resolve(member.Attribute("NodeId")!.Value);
                NodeId[] expected = [.. member.Element(m_nodes + "References")!.Elements()
                    .Where(r => (string?)r.Attribute("ReferenceType") == relation &&
                        (bool?)r.Attribute("IsForward") != false).Select(r => Resolve(r.Value))];
                var targets = new List<NodeId>();
                await foreach (ReferenceDescription reference in m_session.EnumerateReferencesAsync(
                    id, Resolve(relation), includeSubtypes: false, ct: ct).ConfigureAwait(false))
                {
                    targets.Add(LocalDiscoveryTarget(reference.NodeId, m_session));
                }
                Assert.That(targets, Is.EquivalentTo(expected), $"{id}/{relation}");
            }

            private void VerifyArguments(XElement property, Variant value, string label)
            {
                XNamespace ua = "http://opcfoundation.org/UA/2008/02/Types.xsd";
                XElement[] expected = property.Descendants(ua + "Argument").ToArray();
                Assert.That(value.TryGetStructure(m_session.MessageContext, out ArrayOf<Argument> arguments),
                    Is.True, label);
                Assert.That(arguments.Count, Is.EqualTo(expected.Length), label);
                for (int i = 0; i < expected.Length; i++)
                {
                    XElement declaration = expected[i];
                    Argument actual = arguments[i];
                    NodeId dataType = Resolve(declaration.Element(ua + "DataType")!.Element(ua + "Identifier")!.Value);
                    Assert.That(actual.Name, Is.EqualTo(declaration.Element(ua + "Name")!.Value), label);
                    Assert.That(actual.DataType, Is.EqualTo(dataType), label);
                    Assert.That(actual.ValueRank, Is.EqualTo((int)declaration.Element(ua + "ValueRank")!), label);
                    Assert.That(actual.ArrayDimensions.Span.ToArray(),
                        Is.EqualTo(declaration.Element(ua + "ArrayDimensions")!.Elements().Select(n => (uint)n)),
                        label);
                }
            }

            private NodeId Resolve(string text)
            {
                var local = NodeId.Parse(m_aliases.TryGetValue(text, out string? id) ? id : text);
                return local.WithNamespaceIndex(m_index[local.NamespaceIndex]);
            }

            private static readonly string[] s_directions = ["InputArguments", "OutputArguments"];
            private static readonly string[] s_programControls = ["Start", "Suspend", "Resume", "Halt", "Reset"];

            private static readonly string[] s_stateReferences =
                ["HasSubStateMachine", "FromState", "ToState", "HasEffect", "HasCause"];

            private readonly ISession m_session;
            private readonly XNamespace m_nodes;
            private readonly XElement m_model;
            private readonly ushort[] m_index;
            private readonly Dictionary<string, string> m_aliases;
            private readonly ILookup<string?, XElement> m_members;
        }
    }
}
