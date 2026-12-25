// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.Tests
{
    /// <summary>
    /// Compares a hosted companion's consecutive enumerations to their independent NodeSet definitions.
    /// </summary>
    internal static class CompanionEnumContract
    {
        /// <summary>
        /// Browses the direct Enumeration subtypes and verifies the definition and EnumStrings of each type.
        /// </summary>
        internal static async Task VerifyAsync(
            ISession session, XElement model, int expectedCount, CancellationToken ct)
        {
            XNamespace nodes = model.Name.Namespace;
            string[] uris =
                [Namespaces.OpcUa, .. model.Element(nodes + "NamespaceUris")!.Elements().Select(n => n.Value)];
            var subtypes = new List<ReferenceDescription>();
            await foreach (ReferenceDescription type in session.EnumerateReferencesAsync(
                DataTypeIds.Enumeration, ReferenceTypeIds.HasSubtype, includeSubtypes: false, ct: ct)
                .ConfigureAwait(false))
            {
                subtypes.Add(type);
            }
            XElement[] types = [.. model.Elements(nodes + "UADataType").Where(n =>
                n.Element(nodes + "Definition")?.Element(nodes + "Field")?.Attribute("Value") != null)];
            Assert.That(types, Has.Length.EqualTo(expectedCount));
            foreach (XElement type in types)
            {
                NodeId source = NodeId.Parse(type.Attribute("NodeId")!.Value);
                ushort ns = checked((ushort)session.NamespaceUris.GetIndex(uris[source.NamespaceIndex]));
                NodeId id = source.WithNamespaceIndex(ns);
                QualifiedName name = QualifiedName.Parse(type.Attribute("BrowseName")!.Value);
                ReferenceDescription target = subtypes.Single(t =>
                    t.BrowseName == new QualifiedName(name.Name, ns));
                Assert.That(target.NodeClass, Is.EqualTo(NodeClass.DataType));
                Assert.That(target.NodeId.ServerIndex, Is.Zero);
                Assert.That(ExpandedNodeId.ToNodeId(target.NodeId, session.NamespaceUris), Is.EqualTo(id));

                var strings = new List<NodeId>();
                await foreach (ReferenceDescription reference in session.EnumerateReferencesAsync(
                    id, ReferenceTypeIds.HasProperty, includeSubtypes: false, ct: ct).ConfigureAwait(false))
                {
                    if (reference.BrowseName == new QualifiedName("EnumStrings"))
                    {
                        Assert.That(reference.NodeId.ServerIndex, Is.Zero);
                        strings.Add(ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris));
                    }
                }
                Assert.That(strings, Has.Count.EqualTo(1), id.ToString());
                ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [
                        new ReadValueId { NodeId = id, AttributeId = Attributes.DataTypeDefinition },
                        new ReadValueId { NodeId = strings[0], AttributeId = Attributes.Value }
                    ], ct).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(2));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].WrappedValue.TryGetStructure<EnumDefinition>(
                    out EnumDefinition? definition), Is.True);
                Assert.That(response.Results[1].WrappedValue.TryGetValue(out ArrayOf<LocalizedText> labels), Is.True);
                XElement[] fields = type.Element(nodes + "Definition")!.Elements(nodes + "Field").ToArray();
                Assert.That(definition!.Fields.Count, Is.EqualTo(fields.Length));
                Assert.That(labels.Count, Is.EqualTo(fields.Length));
                for (int i = 0; i < fields.Length; i++)
                {
                    string fieldName = fields[i].Attribute("Name")!.Value;
                    int number = (int)fields[i].Attribute("Value")!;
                    Assert.That(definition.Fields[i].Name, Is.EqualTo(fieldName));
                    Assert.That(definition.Fields[i].Value, Is.EqualTo(number), fieldName);
                    Assert.That(labels[number].Text, Is.EqualTo(fieldName));
                }
            }
        }
    }
}
