// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerRoutingTableTests
    {
        /// <summary>
        /// An earlier default lookup can miss, but none of its dictionary views may turn that miss
        /// into a hit while a later owner retains the route.
        /// </summary>
        [Test]
        public async Task DirectPredefinedNodeWritesCannotShadowRetainedNodeAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                TestableAsyncCustomNodeManager earlier = CreateIndexedOwner(server.Object);
                TestableAsyncCustomNodeManager owner = CreateIndexedOwner(server.Object);
                var id = new NodeId(1u, owner.NamespaceIndex);
                var node = new BaseObjectState(null) { NodeId = id };
                var shadow = new BaseObjectState(null) { NodeId = id };
                var other = new BaseObjectState(null) { NodeId = new NodeId(2u, owner.NamespaceIndex) };
                owner.PredefinedNodes[id] = node;
                PredefinedNodeDictionary nodes = earlier.PredefinedNodes;
                await using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [earlier, owner]);

                using (IDisposable? hold = master.TryAcquireRetainedNodeDependency(owner, node))
                {
                    Assert.That(hold, Is.Not.Null);
                    nodes[other.NodeId] = other;
                    Assert.That(nodes.TryRemove(id, out NodeState? missing), Is.False);
                    Assert.That(missing, Is.Null);
                    Assert.That(nodes.TryRemove(id, shadow), Is.False);
                    Assert.That(master.TryRemoveManagedNode(earlier, nodes, shadow), Is.False);
                    AssertRetainedWriteRejected(() => nodes[id] = shadow);
                    AssertRetainedWriteRejected(() => nodes.TryAdd(id, shadow));
                    AssertRetainedWriteRejected(() => nodes.GetOrAdd(id, shadow));
                    AssertRetainedWriteRejected(() => nodes.AddOrUpdate(id, shadow, (_, _) => shadow));
                    AssertInterfaceAddsRejected(nodes);
                    Assert.That(nodes.ContainsKey(id), Is.False);
                    Assert.That(nodes[other.NodeId], Is.SameAs(other));
                    nodes.Clear();
                    Assert.That(nodes, Is.Empty);
                    Assert.That((await master.ResolveManagerHandleAsync(null, id).ConfigureAwait(false))
                        .handle?.Node, Is.SameAs(node));
                }

                nodes[id] = shadow;
                Assert.That((await master.ResolveManagerHandleAsync(null, id).ConfigureAwait(false))
                    .handle?.Node, Is.SameAs(shadow));
                Assert.That(master.TryAcquireRetainedNodeDependency(owner, node), Is.Null);

                void AssertInterfaceAddsRejected(IDictionary<NodeId, NodeState> index)
                {
                    ICollection<KeyValuePair<NodeId, NodeState>> entries = index;
                    AssertRetainedWriteRejected(() => index[id] = other);
                    AssertRetainedWriteRejected(() => index.Add(id, shadow));
                    AssertRetainedWriteRejected(() => entries.Add(new KeyValuePair<NodeId, NodeState>(id, shadow)));
                }
            }
        }

        /// <summary>
        /// Owner writes and bulk removal must preserve the exact instance without freezing other keys.
        /// </summary>
        [Test]
        public async Task DirectPredefinedNodeWritesCannotDisplaceRetainedOwnerAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                TestableAsyncCustomNodeManager owner = CreateIndexedOwner(server.Object);
                await using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, [owner]);
                var id = new NodeId(1u, owner.NamespaceIndex);
                var node = new BaseObjectState(null) { NodeId = id };
                var replacement = new BaseObjectState(null) { NodeId = id };
                var other = new BaseObjectState(null) { NodeId = new NodeId(2u, owner.NamespaceIndex) };
                PredefinedNodeDictionary nodes = owner.PredefinedNodes;
                nodes[id] = node;

                using (IDisposable? hold = master.TryAcquireRetainedNodeDependency(owner, node))
                {
                    Assert.That(hold, Is.Not.Null);
                    Assert.That(nodes.GetOrAdd(id, replacement), Is.SameAs(node));
                    Assert.That(nodes.GetOrAdd(id, _ => throw new InvalidOperationException()), Is.SameAs(node));
                    Assert.That(nodes.TryAdd(id, replacement), Is.False);
                    Assert.That(nodes.TryRemove(id, replacement), Is.False);
                    Assert.That(nodes.TryUpdate(id, other, replacement), Is.False);
                    Assert.That(master.TryRemoveManagedNode(owner, nodes, replacement), Is.False);
                    Assert.That(nodes.TryUpdate(id, node, node), Is.True);
                    Assert.That(nodes.AddOrUpdate(id, replacement, (_, current) => current), Is.SameAs(node));
                    Assert.That(nodes.TryAdd(other.NodeId, other), Is.True);
                    AssertRetainedWriteRejected(() => nodes[id] = replacement);
                    AssertRetainedWriteRejected(() => nodes.TryUpdate(id, replacement, node));
                    AssertRetainedWriteRejected(() => nodes.TryRemove(id, out _));
                    AssertRetainedWriteRejected(() => nodes.TryRemove(id, node));
                    AssertInterfaceRemovalsRejected(nodes);
                    Assert.That(nodes[id], Is.SameAs(node));
                    Assert.That(nodes.TryRemove(other.NodeId, other), Is.True);
                }

                Assert.That(nodes.TryUpdate(id, replacement, node), Is.True);
                Assert.That(nodes.TryRemove(id, out NodeState? removed), Is.True);
                Assert.That(removed, Is.SameAs(replacement));

                void AssertInterfaceRemovalsRejected(IDictionary<NodeId, NodeState> index)
                {
                    ICollection<KeyValuePair<NodeId, NodeState>> entries = index;
                    AssertRetainedWriteRejected(() => index.Remove(id));
                    AssertRetainedWriteRejected(() => entries.Remove(new KeyValuePair<NodeId, NodeState>(id, node)));
                    AssertRetainedWriteRejected(entries.Clear);
                }
            }
        }

        /// <summary>
        /// A first hold acquired inside an application factory must be checked at publication.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PredefinedNodeFactoryCannotPublishAcrossFirstHoldAsync(bool update)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                TestableAsyncCustomNodeManager earlier = CreateIndexedOwner(server.Object);
                TestableAsyncCustomNodeManager owner = CreateIndexedOwner(server.Object);
                await using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [earlier, owner]);
                var id = new NodeId(1u, owner.NamespaceIndex);
                var node = new BaseObjectState(null) { NodeId = id };
                var replacement = new BaseObjectState(null) { NodeId = id };
                owner.PredefinedNodes[id] = node;
                IDisposable? hold = null;
                NodeState RetainAndReplace()
                {
                    hold = master.TryAcquireRetainedNodeDependency(owner, node);
                    return replacement;
                }

                try
                {
                    if (update)
                    {
                        AssertRetainedWriteRejected(() =>
                            owner.PredefinedNodes.AddOrUpdate(id, replacement, (_, _) => RetainAndReplace()));
                    }
                    else
                    {
                        AssertRetainedWriteRejected(() =>
                            earlier.PredefinedNodes.GetOrAdd(id, _ => RetainAndReplace()));
                    }
                    Assert.That(hold, Is.Not.Null);
                    Assert.That(earlier.PredefinedNodes.ContainsKey(id), Is.False);
                    Assert.That(owner.PredefinedNodes[id], Is.SameAs(node));
                }
                finally
                {
                    hold?.Dispose();
                }
            }
        }

        private static void AssertRetainedWriteRejected(Action write)
        {
            Assert.That(write, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
        }
    }
}
