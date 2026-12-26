// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerRoutingTableTests
    {
        /// <summary>
        /// The shutdown warning counts leases, not distinct nodes, and late release cannot affect a new owner.
        /// </summary>
        [Test]
        public void ClearDropsEveryLeaseAndLateReleaseIsHarmless()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? first = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            using IDisposable? second = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(table.Clear(), Is.EqualTo(2));
            Assert.That(table, Is.Empty);
            IAsyncNodeManager next = CreateManager();
            table.Add(next, BatchNamespaceIndexes);
            using IDisposable? current = table.TryAcquireRetainedNodeDependency(next, node, () => node);
            first!.Dispose();
            second!.Dispose();
            Assert.That(() => table.Remove(next), Throws.TypeOf<ServiceResultException>());
            current!.Dispose();
            Assert.That(table.Clear(), Is.Zero);
        }

        /// <summary>
        /// Ordinary withdrawal must fail until the last independent hold is released.
        /// </summary>
        [Test]
        public void RetainedNodeProtectsItsRouteUntilTheLastRelease()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1u, 2) };
            using IDisposable? first = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            using IDisposable? second = table.TryAcquireRetainedNodeDependency(owner, node, () => node);
            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Not.Null);
            first!.Dispose();
            first.Dispose();
            Assert.That(() => table.Remove(owner), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(() => table.BeginOwnedNodeMutation(owner, [node.NodeId]),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadInvalidState));
            Assert.That(table, Has.Count.EqualTo(1));
            second!.Dispose();
            table.Remove(owner);
            Assert.That(table, Is.Empty);
        }

        /// <summary>
        /// A subtree reservation blocks first admission for every descendant and no unrelated node.
        /// </summary>
        [Test]
        public void FirstHoldCannotCrossAnActiveSubtreeMutation()
        {
            var table = new NodeManagerRoutingTable();
            IAsyncNodeManager owner = CreateManager();
            table.Add(owner, BatchNamespaceIndexes);
            var child = new BaseObjectState(null) { NodeId = new NodeId(2u, 2) };
            var other = new BaseObjectState(null) { NodeId = new NodeId(3u, 2) };
            using (IDisposable? mutation = table.BeginOwnedNodeMutation(owner, [new NodeId(1u, 2), child.NodeId]))
            {
                Assert.That(mutation, Is.Not.Null);
                Assert.That(table.TryAcquireRetainedNodeDependency(owner, child, () => child), Is.Null);
                using IDisposable? allowed = table.TryAcquireRetainedNodeDependency(owner, other, () => other);
                Assert.That(allowed, Is.Not.Null);
            }
            Assert.That(table.TryAcquireRetainedNodeDependency(owner, child, () => other), Is.Null);
            using IDisposable? admitted = table.TryAcquireRetainedNodeDependency(owner, child, () => child);
            Assert.That(admitted, Is.Not.Null);
        }
    }
}
