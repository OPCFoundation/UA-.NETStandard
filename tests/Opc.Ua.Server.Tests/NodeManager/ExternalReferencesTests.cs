// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// The references node managers declare on nodes of other node managers.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable]
    public sealed class ExternalReferencesTests
    {
        private const string kFirstUri = "urn:test:external-references:first";
        private const string kSecondUri = "urn:test:external-references:second";

        [Test]
        public void AddGroupsReferencesBySource()
        {
            IAsyncNodeManager publisher = Mock.Of<IAsyncNodeManager>();
            var references = new ExternalReferences(publisher);
            var target = new NodeId("Root", 2);

            references.Add(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, target);
            references.Add(ObjectIds.Server, new NodeStateReference(ReferenceTypeIds.HasNotifier, false, target));
            references.Add(ObjectIds.ObjectsFolder, ReferenceTypeIds.HasComponent, true, target);

            Assert.That(references.Publisher, Is.SameAs(publisher));
            Assert.That(references.Sources, Is.EquivalentTo(new[] { ObjectIds.ObjectsFolder, ObjectIds.Server }));
            Assert.That(references.Declared, Is.EquivalentTo(new[]
            {
                new ExternalReference(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, target),
                new ExternalReference(ObjectIds.ObjectsFolder, ReferenceTypeIds.HasComponent, true, target),
                new ExternalReference(ObjectIds.Server, ReferenceTypeIds.HasNotifier, false, target)
            }));
            Assert.That(references.GetReferences(ObjectIds.ObjectsFolder).Count(), Is.EqualTo(2));
            Assert.That(references.GetReferences(ObjectIds.TypesFolder), Is.Empty);
        }

        [Test]
        public void DictionaryConversionSharesTheContent()
        {
            var dictionary = new Dictionary<NodeId, IList<IReference>>();
            ExternalReferences references = dictionary;

            references.Add(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, new NodeId(1u, 2));

            Assert.That(references.Publisher, Is.Null);
            Assert.That(dictionary[ObjectIds.ObjectsFolder], Has.Count.EqualTo(1));
            Assert.That(
                () => ExternalReferences.FromDictionary(null!),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("references"));
        }

        [Test]
        public void AddRejectsANullReference()
        {
            var references = new ExternalReferences();

            Assert.That(
                () => references.Add(ObjectIds.ObjectsFolder, (IReference)null!),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("reference"));
            Assert.That(references.Declared, Is.Empty);
        }

        /// <summary>
        /// A master with preconstructed managers hands each its own set and every one the union.
        /// </summary>
        [Test]
        public async Task StartupGivesEveryManagerItsOwnSetAndDeliversTheUnionAsync()
        {
            var fixture = new ServerFixture<StandardServer>(telemetry => new StandardServer(telemetry));
            try
            {
                StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                var declared = new List<ExternalReferences>();
                var delivered = new List<ExternalReferences>();
                IAsyncNodeManager first = CreateManager(kFirstUri, new NodeId("First", 2));
                IAsyncNodeManager second = CreateManager(kSecondUri, new NodeId("Second", 3));
                var master = new MasterNodeManager(server.CurrentInstance, fixture.Config, first, second);
                await using (master.ConfigureAwait(false))
                {
                    await master.StartupAsync().ConfigureAwait(false);

                    Assert.That(declared, Has.Count.EqualTo(2));
                    Assert.That(declared[0].Publisher, Is.SameAs(first));
                    Assert.That(declared[1].Publisher, Is.SameAs(second));
                    Assert.That(delivered, Has.Count.EqualTo(2));
                    foreach (ExternalReferences union in delivered)
                    {
                        Assert.That(union.Publisher, Is.Null);
                        Assert.That(
                            union.GetReferences(ObjectIds.ObjectsFolder).Select(reference => reference.TargetId),
                            Is.SupersetOf(new ExpandedNodeId[] { new NodeId("First", 2), new NodeId("Second", 3) }));
                    }
                    Assert.That(master.GetDeclaredReferences(first).ToArray(), Is.EqualTo(new[]
                    {
                        new ExternalReference(
                            ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, new NodeId("First", 2))
                    }));
                    Assert.That(master.GetDeclaredReferences(second).ToArray(), Is.EqualTo(new[]
                    {
                        new ExternalReference(
                            ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, new NodeId("Second", 3))
                    }));
                    Assert.That(master.GetDeclaredReferences(Mock.Of<IAsyncNodeManager>()).ToArray(), Is.Empty);
                }

                IAsyncNodeManager CreateManager(string namespaceUri, NodeId root)
                {
                    var manager = new Mock<IAsyncNodeManager>();
                    manager.SetupGet(value => value.NamespaceUris).Returns([namespaceUri]);
                    manager.Setup(value => value.CreateAddressSpaceAsync(
                            It.IsAny<ExternalReferences>(), It.IsAny<CancellationToken>()))
                        .Callback((ExternalReferences references, CancellationToken _) =>
                        {
                            Assert.That(references.Declared, Is.Empty, "a set never holds a peer's references");
                            references.Add(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, root);
                            declared.Add(references);
                        })
                        .Returns(default(ValueTask));
                    manager.Setup(value => value.AddReferencesAsync(
                            It.IsAny<ExternalReferences>(), It.IsAny<CancellationToken>()))
                        .Callback((ExternalReferences references, CancellationToken _) => delivered.Add(references))
                        .Returns(default(ValueTask));
                    return manager.Object;
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The lifecycle records what each registered manager declared and drops it, with the
        /// references on the peer's node, when the manager is removed.
        /// </summary>
        [Test]
        public async Task LifecycleRecordsDeclaredReferencesUntilTheManagerIsRemovedAsync()
        {
            var first = new RootFactory(kFirstUri);
            var second = new RootFactory(kSecondUri);
            var fixture = new ServerFixture<StandardServer>(telemetry =>
            {
                var standardServer = new StandardServer(telemetry);
                standardServer.AddNodeManager(first);
                standardServer.AddNodeManager(second);
                return standardServer;
            });
            try
            {
                StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                var master = (MasterNodeManager)server.CurrentInstance.NodeManager;
                NodeState objects = (await master.FindNodeInAddressSpaceAsync(ObjectIds.ObjectsFolder)
                    .ConfigureAwait(false))!;

                Assert.That(master.GetDeclaredReferences(first.Manager).ToArray(), Is.EqualTo(new[] { Organizes(first) }));
                Assert.That(master.GetDeclaredReferences(second.Manager).ToArray(), Is.EqualTo(new[] { Organizes(second) }));
                Assert.That(IsOrganized(first), Is.True);
                Assert.That(IsOrganized(second), Is.True);

                NodeManagerRegistration registration = server.NodeManagerLifecycle.Registrations.ToList()
                    .Single(candidate => candidate.NamespaceUris.ToList().Contains(kFirstUri));
                LifecycleResult result = await server.NodeManagerLifecycle.ApplyAsync(
                    [LifecycleChange.Remove(registration.Slot)]).ConfigureAwait(false);

                Assert.That(result.CleanupFailure, Is.Null);
                Assert.That(master.GetDeclaredReferences(first.Manager).ToArray(), Is.Empty);
                Assert.That(IsOrganized(first), Is.False);
                Assert.That(master.GetDeclaredReferences(second.Manager).ToArray(), Is.EqualTo(new[] { Organizes(second) }));
                Assert.That(IsOrganized(second), Is.True);

                bool IsOrganized(RootFactory factory)
                {
                    return objects.ReferenceExists(ReferenceTypeIds.Organizes, false, factory.Manager.RootId);
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }

            static ExternalReference Organizes(RootFactory factory)
            {
                return new ExternalReference(
                    ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, factory.Manager.RootId);
            }
        }

        /// <summary>
        /// A reference added at run time joins the startup declarations instead of hiding them.
        /// </summary>
        [Test]
        public async Task RuntimeReferenceKeepsTheStartupDeclarationsAsync()
        {
            var fixture = new ServerFixture<StandardServer>(telemetry => new StandardServer(telemetry));
            try
            {
                StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                var manager = new RootNodeManager(server.CurrentInstance.AsNodeProviderContext(), fixture.Config, kFirstUri);
                var master = new MasterNodeManager(server.CurrentInstance, fixture.Config, manager);
                await using (master.ConfigureAwait(false))
                {
                    await master.StartupAsync().ConfigureAwait(false);
                    var startup = new ExternalReference(
                        ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, manager.RootId);
                    Assert.That(master.GetDeclaredReferences(manager).ToArray(), Is.EqualTo(new[] { startup }));

                    var added = new ExternalReference(
                        ObjectIds.Server, ReferenceTypeIds.Organizes, false, manager.RootId);
                    await AddAsync(added.SourceId).ConfigureAwait(false);
                    Assert.That(
                        master.GetDeclaredReferences(manager).ToArray(), Is.EquivalentTo(new[] { startup, added }));

                    // a runtime add that repeats a startup declaration is listed once.
                    await AddAsync(startup.SourceId).ConfigureAwait(false);
                    Assert.That(
                        master.GetDeclaredReferences(manager).ToArray(), Is.EquivalentTo(new[] { startup, added }));
                }

                async Task AddAsync(NodeId sourceId)
                {
                    NodeState root = manager.Find(manager.RootId)!;
                    Assert.That(
                        await master.TryAddManagedNodeReferenceAsync(
                            manager,
                            root,
                            new LocalReference(sourceId, ReferenceTypeIds.Organizes, false, manager.RootId),
                            CancellationToken.None).ConfigureAwait(false),
                        Is.True);
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Removing a reference at run time removes it from the snapshot and from the peer's node.
        /// </summary>
        [Test]
        public async Task RemovedRuntimeReferenceLeavesTheSnapshotAsync()
        {
            var factory = new RootFactory(kFirstUri);
            var fixture = new ServerFixture<StandardServer>(telemetry =>
            {
                var standardServer = new StandardServer(telemetry);
                standardServer.AddNodeManager(factory);
                return standardServer;
            });
            try
            {
                StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
                var master = (MasterNodeManager)server.CurrentInstance.NodeManager;
                RootNodeManager manager = factory.Manager;
                NodeState serverObject = (await master.FindNodeInAddressSpaceAsync(ObjectIds.Server)
                    .ConfigureAwait(false))!;
                var registered = new ExternalReference(
                    ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, manager.RootId);
                var added = new ExternalReference(
                    ObjectIds.Server, ReferenceTypeIds.Organizes, false, manager.RootId);

                await manager.AddressSpace.AddReferenceAsync(
                    ObjectIds.Server, ReferenceTypeIds.Organizes, false, manager.RootId).ConfigureAwait(false);
                Assert.That(
                    master.GetDeclaredReferences(manager).ToArray(), Is.EquivalentTo(new[] { registered, added }));
                Assert.That(
                    serverObject.ReferenceExists(ReferenceTypeIds.Organizes, false, manager.RootId), Is.True);

                bool removed = await manager.AddressSpace.RemoveReferenceAsync(
                    ObjectIds.Server, ReferenceTypeIds.Organizes, false, manager.RootId).ConfigureAwait(false);

                Assert.That(removed, Is.True);
                Assert.That(master.GetDeclaredReferences(manager).ToArray(), Is.EqualTo(new[] { registered }));
                Assert.That(
                    serverObject.ReferenceExists(ReferenceTypeIds.Organizes, false, manager.RootId), Is.False);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private sealed class RootFactory(string namespaceUri) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [namespaceUri];

            public RootNodeManager Manager { get; private set; } = null!;

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                Manager = new RootNodeManager(server, configuration, namespaceUri);
                return new ValueTask<IAsyncNodeManager>(Manager);
            }
        }

        private sealed class RootNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string namespaceUri) : AsyncCustomNodeManager(server, configuration, namespaceUri)
        {
            public NodeId RootId => new("Root", NamespaceIndexes[0]);

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition.AddNodes(_ =>
                {
                    var root = new FolderState(null)
                    {
                        NodeId = RootId,
                        BrowseName = new QualifiedName("Root", NamespaceIndexes[0]),
                        DisplayName = new LocalizedText("Root"),
                        TypeDefinitionId = ObjectTypeIds.FolderType
                    };
                    root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                    return [root];
                });
            }
        }
    }
}
