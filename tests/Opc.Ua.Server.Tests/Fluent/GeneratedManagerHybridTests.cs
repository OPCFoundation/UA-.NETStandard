// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server.Tests.Fluent
{
    /// <summary>
    /// Hybrid integration tests for the source-generated NodeManager
    /// extensibility surface. These tests use hand-written stand-ins that
    /// are structurally identical to what
    /// <c>NodeManagerGenerator</c> emits, plus a Boiler-style subclass +
    /// custom factory, to prove the extension story works end-to-end
    /// against the real <c>Opc.Ua.Server</c> types.
    /// </summary>
    /// <remarks>
    /// Spinning up a real <c>StandardServer</c> from a unit test is too
    /// heavy. Instead we exercise the two extension seams the generator
    /// design depends on:
    /// <list type="number">
    ///   <item>A subclass of the (un-sealed, virtual-member) factory
    ///   adds a second namespace and returns a manager subclass.</item>
    ///   <item>The runtime fluent <see cref="NodeManagerBuilder"/> wires
    ///   per-node callbacks against nodes resolved from a
    ///   subclass-supplied predefined-node table — mirroring what the
    ///   generated <c>CreateAddressSpace</c> does after
    ///   <c>base.CreateAddressSpace</c>.</item>
    /// </list>
    /// </remarks>
    [TestFixture]
    [Category("Fluent")]
    public class GeneratedManagerHybridTests
    {
        private const string kPrimaryUri = "http://example.org/UA/Primary/";
        private const string kInstanceUri = "http://example.org/UA/Primary/Instance";

        /// <summary>
        /// Stand-in for a generated factory: matches the template
        /// output (public partial, virtual members, single namespace).
        /// </summary>
        private class FakeGeneratedFactory : IAsyncNodeManagerFactory
        {
            public virtual ArrayOf<string> NamespacesUris => [kPrimaryUri];

            public virtual ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(Mock.Of<IAsyncNodeManager>());
            }
        }

        /// <summary>
        /// A Boiler-style customization: adds a second namespace and
        /// returns a custom manager. The fact this compiles is itself part
        /// of the contract — generated factory must NOT be sealed.
        /// </summary>
        private sealed class CustomFactory : FakeGeneratedFactory
        {
            public IAsyncNodeManager LastCreated { get; private set; } = null!;

            public override ArrayOf<string> NamespacesUris => [kPrimaryUri, kInstanceUri];

            public override ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                IAsyncNodeManager mgr = Mock.Of<IAsyncNodeManager>();
                LastCreated = mgr;
                return new ValueTask<IAsyncNodeManager>(mgr);
            }
        }

        [Test]
        public void SubclassCanAddSecondNamespace()
        {
            var factory = new CustomFactory();

            string[] uris = factory.NamespacesUris.ToArray()!;

            Assert.That(uris, Is.EqualTo([kPrimaryUri, kInstanceUri]));
        }

        [Test]
        public async Task SubclassCanSwapManagerInstanceAsync()
        {
            var factory = new CustomFactory();

            IAsyncNodeManager created = await factory.CreateAsync(
                Mock.Of<IServerInternal>().AsNodeProviderContext(),
                new ApplicationConfiguration()).ConfigureAwait(false);

            Assert.That(created, Is.Not.Null);
            Assert.That(created, Is.SameAs(factory.LastCreated));
        }

        [Test]
        public async Task SubclassPreservesIAsyncNodeManagerFactoryContractAsync()
        {
            IAsyncNodeManagerFactory asInterface = new CustomFactory();

            // Must round-trip through the framework interface.
            Assert.That(asInterface.NamespacesUris.Count, Is.EqualTo(2));
            Assert.That(
                await asInterface.CreateAsync(Mock.Of<IServerInternal>().AsNodeProviderContext(), new ApplicationConfiguration())
                    .ConfigureAwait(false),
                Is.Not.Null);
        }

        /// <summary>
        /// Stand-in for the generated CreateAddressSpace post-base
        /// wiring: build a fluent builder against a subclass-supplied
        /// predefined-node graph and replay NotifyNodeAdded for each
        /// existing node. This mirrors the template at
        /// NodeManagerTemplates.cs (CreateAddressSpace section).
        /// </summary>
        [Test]
        public async Task GeneratedManagerWiringSequence_FiresOnNodeAddedAfterSealAsync()
        {
            const ushort kNs = 2;
            var ctx = new SystemContext(telemetry: null!);

            var root = new BaseObjectState(parent: null)
            {
                NodeId = new NodeId("Root", kNs),
                BrowseName = new QualifiedName("Root", kNs)
            };
            var var1 = new BaseDataVariableState(root)
            {
                NodeId = new NodeId("Root.Var1", kNs),
                BrowseName = new QualifiedName("Var1", kNs),
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar
            };
            root.AddChild(var1);

            var roots = new Dictionary<QualifiedName, NodeState>
            {
                [root.BrowseName] = root
            };
            var byId = new Dictionary<NodeId, NodeState>
            {
                [root.NodeId] = root,
                [var1.NodeId] = var1
            };

            var builder = new NodeManagerBuilder(
                ctx,
                FluentTestNodeManager.Create(kNs),
                kNs,
                q => (roots.TryGetValue(q, out NodeState? n) ? n : null)!,
                id => (byId.TryGetValue(id, out NodeState? n) ? n : null)!,
                _ => []);

            int nodeAddedCount = 0;
            builder.Node("Root/Var1").OnNodeAdded((_, _) => nodeAddedCount++);

            // The contract: Configure registers callbacks, Seal closes the
            // builder, then NotifyNodeAdded replays for predefined nodes.
            await builder.SealAsync();
            foreach (NodeState n in byId.Values)
            {
                builder.Dispatcher.NotifyNodeAdded(ctx, n);
            }

            Assert.That(nodeAddedCount, Is.EqualTo(1),
                "OnNodeAdded must fire exactly once for the wired predefined node");
        }
    }
}
