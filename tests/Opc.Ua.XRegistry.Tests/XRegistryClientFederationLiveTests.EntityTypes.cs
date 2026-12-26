// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.XRegistry.Tests
{
    public sealed partial class XRegistryClientFederationLiveTests
    {
        /// <summary>
        /// Discovers the four entities through the standard type hierarchy and inspects the shared
        /// interface over the same secured Session, independently of generated ObjectType IDs.
        /// </summary>
        [Test]
        [Category("XREG-CTT-182")]
        public Task EntityTypesDeclareTheOptionalRegistryInterfaceAsync()
        {
            return WithRegistryAsync(async context =>
            {
                int index = context.Session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
                Assert.That(index, Is.InRange(1, ushort.MaxValue));
                ushort ns = (ushort)index;
                NodeId root = await FindAsync(Ua.ObjectIds.ObjectTypesFolder, Ua.ReferenceTypeIds.Organizes,
                    new QualifiedName("BaseObjectType"), NodeClass.ObjectType).ConfigureAwait(false);
                NodeId folder = await SubtypeAsync(root, "FolderType", 0).ConfigureAwait(false);
                NodeId file = await SubtypeAsync(root, "FileType", 0).ConfigureAwait(false);
                NodeId registry = await SubtypeAsync(folder, "RegistryType", ns).ConfigureAwait(false);
                NodeId group = await SubtypeAsync(folder, "GroupType", ns).ConfigureAwait(false);
                NodeId resource = await SubtypeAsync(file, "ResourceType", ns).ConfigureAwait(false);
                NodeId metadata = await SubtypeAsync(root, "MetadataResourceType", ns).ConfigureAwait(false);
                NodeId baseInterface = await SubtypeAsync(root, "BaseInterfaceType", 0).ConfigureAwait(false);
                NodeId entity = await SubtypeAsync(baseInterface, "IRegistryEntityType", ns).ConfigureAwait(false);

                foreach (NodeId owner in new[] { registry, group, resource, metadata })
                {
                    NodeId target = await FindAsync(owner, Ua.ReferenceTypeIds.HasInterface,
                        new QualifiedName("IRegistryEntityType", ns), NodeClass.ObjectType).ConfigureAwait(false);
                    Assert.That(target, Is.EqualTo(entity), owner.ToString());
                }
                ReadResponse response = await context.Session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [
                        new ReadValueId { NodeId = registry, AttributeId = Attributes.IsAbstract },
                        new ReadValueId { NodeId = group, AttributeId = Attributes.IsAbstract },
                        new ReadValueId { NodeId = resource, AttributeId = Attributes.IsAbstract },
                        new ReadValueId { NodeId = entity, AttributeId = Attributes.IsAbstract }
                    ], context.Token).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(4));
                foreach (DataValue value in response.Results)
                {
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(value.WrappedValue, Is.EqualTo(Variant.From(true)));
                }

                foreach (string name in s_entityMembers)
                {
                    bool labels = name == "Labels";
                    NodeId member = await FindAsync(entity,
                        labels ? Ua.ReferenceTypeIds.HasComponent : Ua.ReferenceTypeIds.HasProperty,
                        new QualifiedName(name, ns), labels ? NodeClass.Object : NodeClass.Variable)
                        .ConfigureAwait(false);
                    var rules = new List<NodeId>();
                    await foreach (ReferenceDescription rule in context.Session.EnumerateReferencesAsync(
                        member, Ua.ReferenceTypeIds.HasModellingRule, includeSubtypes: false, ct: context.Token)
                        .ConfigureAwait(false))
                    {
                        rules.Add(ExpandedNodeId.ToNodeId(rule.NodeId, context.Session.NamespaceUris));
                    }
                    Assert.That(rules, Is.EqualTo(new[] { Ua.ObjectIds.ModellingRule_Optional }), name);
                }

                Task<NodeId> SubtypeAsync(NodeId parent, string name, ushort typeNamespace)
                {
                    return FindAsync(parent, Ua.ReferenceTypeIds.HasSubtype,
                        new QualifiedName(name, typeNamespace), NodeClass.ObjectType);
                }

                async Task<NodeId> FindAsync(NodeId parent, NodeId edge, QualifiedName name, NodeClass nodeClass)
                {
                    var found = new List<NodeId>();
                    await foreach (ReferenceDescription target in context.Session.EnumerateReferencesAsync(
                        parent, edge, includeSubtypes: false, ct: context.Token).ConfigureAwait(false))
                    {
                        if (target.BrowseName == name)
                        {
                            Assert.That(target.NodeClass, Is.EqualTo(nodeClass), name.ToString());
                            Assert.That(target.NodeId.ServerIndex, Is.Zero, name.ToString());
                            NodeId id = ExpandedNodeId.ToNodeId(target.NodeId, context.Session.NamespaceUris);
                            Assert.That(id.NamespaceIndex, Is.EqualTo(name.NamespaceIndex), name.ToString());
                            found.Add(id);
                        }
                    }
                    Assert.That(found, Has.Count.EqualTo(1), $"{parent} -> {name}");
                    return found[0];
                }
            });
        }

        private static readonly string[] s_entityMembers =
        [
            "Xid", "Epoch", "Name", "Description", "Documentation", "Labels", "CreatedAt", "ModifiedAt"
        ];
    }
}
