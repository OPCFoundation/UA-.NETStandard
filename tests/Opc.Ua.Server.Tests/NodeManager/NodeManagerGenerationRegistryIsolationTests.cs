// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618, UA0031 // The standard adapters wrap the retained synchronous interface.

using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that each server's generation registry keeps its own identities for a manager shared by servers.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable]
    public sealed class NodeManagerGenerationRegistryIsolationTests
    {
        /// <summary>
        /// The same manager, and its transparent adapter alias, resolve to one generation per server. The two
        /// servers' generations, resource lifetimes and monitored-item inventories are distinct, and retiring
        /// one server's generation leaves the other server's gate live.
        /// </summary>
        [Test]
        public void SameManagerHasIndependentGenerationsPerServer()
        {
            INodeManager synchronous = new Mock<INodeManager>().Object;
            IAsyncNodeManager manager = new AsyncNodeManagerAdapter(synchronous);
            IAsyncNodeManager alias = new AsyncNodeManagerAdapter(synchronous);
            IServerInternal firstServer = new Mock<IServerInternal>().Object;
            IServerInternal secondServer = new Mock<IServerInternal>().Object;
            NodeManagerGenerationRegistry first = NodeManagerGenerationRegistry.Of(firstServer);
            NodeManagerGenerationRegistry second = NodeManagerGenerationRegistry.Of(secondServer);

            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(NodeManagerGenerationRegistry.Of(firstServer), Is.SameAs(first));

            NodeManagerGeneration firstGeneration = first.GetOrCreate(manager);
            NodeManagerGeneration secondGeneration = second.GetOrCreate(manager);

            // Within one server the alias resolves to that server's generation; across servers they differ.
            Assert.That(first.GetOrCreate(alias), Is.SameAs(firstGeneration));
            Assert.That(second.GetOrCreate(alias), Is.SameAs(secondGeneration));
            Assert.That(secondGeneration, Is.Not.SameAs(firstGeneration));
            Assert.That(secondGeneration.Slot, Is.Not.SameAs(firstGeneration.Slot));
            Assert.That(firstGeneration.Registry, Is.SameAs(first));
            Assert.That(secondGeneration.Registry, Is.SameAs(second));

            NodeManagerGenerationRegistry.ResourceLifetime firstResource = first.GetResourceOwnership(manager);
            Assert.That(first.GetResourceOwnership(alias), Is.SameAs(firstResource));
            Assert.That(second.GetResourceOwnership(manager), Is.Not.SameAs(firstResource));

            var item = new Mock<IMonitoredItem>().Object;
            Assert.That(firstGeneration.MonitoredItems.TryAdd(item, new Mock<ISubscription>().Object), Is.True);
            Assert.That(secondGeneration.MonitoredItems, Is.Empty);

            firstGeneration.Gate.Retire();

            Assert.That(firstGeneration.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
            Assert.That(firstGeneration.Gate.TryEnter(out GenerationGate.Lease? retiredLease), Is.False);
            Assert.That(retiredLease, Is.Null);
            Assert.That(secondGeneration.Gate.State, Is.Not.EqualTo(NodeManagerGenerationState.Retiring));
            Assert.That(secondGeneration.Gate.TryEnter(out GenerationGate.Lease? lease), Is.True);
            lease!.Dispose();
            Assert.That(second.TryGet(alias, out NodeManagerGeneration? resolved), Is.True);
            Assert.That(resolved, Is.SameAs(secondGeneration));
        }
    }
}
