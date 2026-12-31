// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.CollectionHandoff.Tests
{
    /// <summary>
    /// Structural C02b checks against generated Cloud436 nodes, before native routing or wire Browse.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    public sealed class XRegistryGroupProjectionTests
    {
        /// <summary>
        /// Checks R04 sibling-name admission independently of collection name and namespace index.
        /// </summary>
        [Test]
        public void FoldedSiblingBrowseNamesRefuseDuplicateWithoutChangingCommittedCollection()
        {
            var fixture = new Fixture();
            var devices = XRegistryCollectionKey.ForGroups(fixture.Key, "devices");
            var stations = XRegistryCollectionKey.ForGroups(fixture.Key, "stations");
            var original = new QualifiedName("Stra\u00dfe", fixture.Domain);
            GroupCollectionState installed = fixture.Projection.AddCollection(devices, fixture.Id(2), original);

            Assert.That(() => fixture.Projection.AddCollection(
                stations, fixture.Id(3), new QualifiedName("STRASSE", fixture.OtherDomain)),
                Throws.InvalidOperationException);
            Assert.That(() => fixture.Projection.AddCollection(
                devices, fixture.Id(4), new QualifiedName("Different", fixture.OtherDomain)),
                Throws.InvalidOperationException);
            Assert.That(installed.BrowseName, Is.EqualTo(original));
            Assert.That(installed.CollectionName!.Value, Is.EqualTo(devices.Name));
            Assert.That(fixture.Collections(), Has.Count.EqualTo(1));

            GroupCollectionState admitted = fixture.Projection.AddCollection(
                stations, fixture.Id(3), new QualifiedName("Other", fixture.OtherDomain));
            Assert.That(admitted.CollectionName!.Value, Is.EqualTo(stations.Name));
            Assert.That(fixture.Collections(), Has.Count.EqualTo(2));
        }

        /// <summary>
        /// Checks projected collection-qualified paths from exact owner keys and concrete Group type facts.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-002, XREG-CTT-080")]
        public void ExactGroupKeysUseTheirOwnGeneratedCollectionAndConcreteType()
        {
            var fixture = new Fixture();
            var devices = XRegistryCollectionKey.ForGroups(fixture.Key, "devices");
            var stations = XRegistryCollectionKey.ForGroups(fixture.Key, "stations");
            GroupCollectionState first = fixture.Projection.AddCollection(
                devices, fixture.Id(2), new QualifiedName("First catalogue", fixture.Domain));
            GroupCollectionState second = fixture.Projection.AddCollection(
                stations, fixture.Id(3), new QualifiedName("Second catalogue", fixture.OtherDomain));
            var firstKey = XRegistryEntityKey.CreateGroup(devices, "pump");
            var secondKey = XRegistryEntityKey.CreateGroup(stations, "pump");
            GroupState firstGroup = fixture.CreateGroup(first);
            GroupState secondGroup = fixture.CreateGroup(second);

            Assert.That(() => fixture.Projection.AddGroup(secondKey, first, firstGroup, fixture.Id(4),
                new LocalizedText("Pump"), 0), Throws.ArgumentException);
            Assert.That(() => fixture.Projection.AddGroup(firstKey, first, secondGroup, fixture.Id(4),
                new LocalizedText("Pump"), 0), Throws.ArgumentException);
            Assert.That(() => fixture.Projection.AddGroup(firstKey, first,
                fixture.Context.CreateInstanceOfGroupType(first), fixture.Id(4), new LocalizedText("Abstract")),
                Throws.ArgumentException);
            var children = new List<BaseInstanceState>();
            first.GetChildren(fixture.Context, children);
            Assert.That(children.Exists(child => child is GroupState), Is.False);

            fixture.Projection.AddGroup(firstKey, first, firstGroup, fixture.Id(4), new LocalizedText("Pump"), 0);
            fixture.Projection.AddGroup(secondKey, second, secondGroup, fixture.Id(5), new LocalizedText("Pump"));
            Assert.That(first.Parent, Is.SameAs(fixture.Root));
            Assert.That(first.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(first.TypeDefinitionId, Is.EqualTo(ExpandedNodeId.ToNodeId(
                ObjectTypeIds.GroupCollectionType, fixture.Context.NamespaceUris)));
            Assert.That(firstGroup.Parent, Is.SameAs(first));
            Assert.That(secondGroup.Parent, Is.SameAs(second));
            Assert.That(firstGroup.TypeDefinitionId, Is.EqualTo(fixture.ConcreteGroupType));
            Assert.That(firstGroup.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(firstGroup.NodeId, Is.Not.EqualTo(secondGroup.NodeId));
            Assert.That(firstGroup.BrowseName, Is.EqualTo(new QualifiedName("pump", fixture.Model)));
            Assert.That(secondGroup.BrowseName, Is.EqualTo(firstGroup.BrowseName));
            Assert.That(firstGroup.Xid!.Value, Is.EqualTo("/devices/pump"));
            Assert.That(secondGroup.Xid!.Value, Is.EqualTo("/stations/pump"));
            Assert.That(firstGroup.Epoch!.Value, Is.Zero);
            Assert.That(secondGroup.Epoch, Is.Null);
        }

        private sealed class Fixture
        {
            public Fixture()
            {
                var namespaces = new NamespaceTable();
                Domain = namespaces.GetIndexOrAppend("urn:test:group-domain");
                OtherDomain = namespaces.GetIndexOrAppend("urn:test:other-group-domain");
                Model = namespaces.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
                var typeTable = new TypeTable(namespaces);
                Context = new SystemContext(s_telemetry)
                {
                    NamespaceUris = namespaces,
                    NodeIdFactory = new InstanceIds(Domain),
                    TypeTable = typeTable
                };
                NodeId groupType = ExpandedNodeId.ToNodeId(ObjectTypeIds.GroupType, namespaces);
                typeTable.AddSubtype(Opc.Ua.ObjectTypeIds.BaseObjectType, NodeId.Null);
                typeTable.AddSubtype(Opc.Ua.ObjectTypeIds.FolderType, Opc.Ua.ObjectTypeIds.BaseObjectType);
                typeTable.AddSubtype(groupType, Opc.Ua.ObjectTypeIds.FolderType);
                ConcreteGroupType = Id(101);
                typeTable.AddSubtype(ConcreteGroupType, groupType);
                Root = Context.CreateInstanceOfRegistryType();
                Root.NodeId = Id(1);
                Projection = new XRegistryGroupProjection(Context, Root, Key);
                Projection.ApplyRegistry("1.0", 1);
            }

            public ushort Domain { get; }
            public ushort OtherDomain { get; }
            public ushort Model { get; }
            public SystemContext Context { get; }
            public RegistryState Root { get; }
            public NodeId ConcreteGroupType { get; }
            public XRegistryEntityKey Key { get; } = XRegistryEntityKey.CreateRegistry("fixture");
            public XRegistryGroupProjection Projection { get; }

            public NodeId Id(uint id)
            {
                return new(id, Domain);
            }

            public GroupState CreateGroup(GroupCollectionState parent)
            {
                GroupState group = Context.CreateInstanceOfGroupType(parent);
                group.TypeDefinitionId = ConcreteGroupType;
                return group;
            }

            public List<BaseInstanceState> Collections()
            {
                var children = new List<BaseInstanceState>();
                Root.GetChildren(Context, children);
                return children.FindAll(child => child is GroupCollectionState);
            }
        }

        private sealed class InstanceIds(ushort ns) : INodeIdFactory
        {
            public NodeId New(ISystemContext context, NodeState node)
            {
                return new(m_next++, ns);
            }

            private uint m_next = 1000;
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);

        private static readonly ITelemetryContext s_telemetry = new ProbeTelemetry();
    }
}
