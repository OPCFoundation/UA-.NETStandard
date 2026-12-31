// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies deletion of a captured node does not remove a replacement with the same identifier.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerNodeIdentityTests
    {
        /// <summary>
        /// Runtime deletion leaves a replacement indexed even when its value equals the captured node.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task AsyncRuntimeDeletionPreservesReplacement(bool replace, bool compareByNodeId)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                await using var manager = new AsyncIdentityManager(server.Object);
                NodeId id = new("runtime", 1);
                var original = new IdentityProbeNode(id, compareByNodeId);
                var replacement = new IdentityProbeNode(id, compareByNodeId);
                manager.Index(original);
                NodeState? entered = null;
                // the deletion snapshots the indexed node and walks its subtree before
                // it removes it; the replacement is indexed in that window. Model change
                // emission is off so no walk runs before the snapshot.
                original.BeforeRemoval = node =>
                {
                    entered = node;
                    if (replace)
                    {
                        Assert.That(original.Equals(replacement), Is.EqualTo(compareByNodeId));
                        manager.IndexViaBase(replacement);
                    }
                };
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await manager.AddressSpace
                    .RemoveNodeAsync(id, new RemoveNodeOptions { EmitModelChange = false }, deadline.Token)
                    .ConfigureAwait(false);
                Assert.That(entered, Is.SameAs(original));
                Assert.That(manager.Find(id), replace ? Is.SameAs(replacement) : Is.Null);
            }
        }

        /// <summary>
        /// Asynchronous address-space deletion preserves a replacement indexed after the node snapshot.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task AsyncAddressSpaceDeletionPreservesReplacement(bool replace, bool compareByNodeId)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                await using var manager = new AsyncIdentityManager(server.Object);
                NodeId id = new("teardown", 1);
                var original = new IdentityProbeNode(id, compareByNodeId);
                var replacement = new IdentityProbeNode(id, compareByNodeId);
                manager.Index(original);
                if (replace)
                {
                    Assert.That(original.Equals(replacement), Is.EqualTo(compareByNodeId));
                    original.AfterDelete = () => manager.IndexViaInterface(replacement);
                }
                await manager.DeleteAddressSpaceAsync().ConfigureAwait(false);
                Assert.That(manager.Find(id), replace ? Is.SameAs(replacement) : Is.Null);
            }
        }

        /// <summary>
        /// Exposes the existing protected node index.
        /// </summary>
        private sealed class AsyncIdentityManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates an isolated asynchronous manager.
            /// </summary>
            public AsyncIdentityManager(IServerInternal server)
                : base(server.AsNodeProviderContext(), NullLogger.Instance, DeterministicServerMock.TestNamespaceUri)
            {
            }

            /// <summary>
            /// Indexes a node using the protected dictionary.
            /// </summary>
            public void Index(NodeState node)
            {
                PredefinedNodes[node.NodeId] = node;
            }

            /// <summary>
            /// Replaces a node through the concrete dictionary.
            /// </summary>
            public void IndexViaBase(NodeState node)
            {
                PredefinedNodes[node.NodeId] = node;
            }

            /// <summary>
            /// Replaces a node through the dictionary interface.
            /// </summary>
            public void IndexViaInterface(NodeState node)
            {
                ((IDictionary<NodeId, NodeState>)PredefinedNodes)[node.NodeId] = node;
            }
        }

        /// <summary>
        /// A node whose equality can deliberately identify different same-identifier instances as equal.
        /// </summary>
        private sealed class IdentityProbeNode : BaseObjectState
        {
            /// <summary>
            /// Creates a node with the selected equality behavior.
            /// </summary>
            public IdentityProbeNode(NodeId id, bool compareByNodeId)
                : base(null)
            {
                NodeId = id;
                m_compareByNodeId = compareByNodeId;
            }

            /// <summary>
            /// Gets or sets the callback invoked after address-space deletion visits this node.
            /// </summary>
            public Action? AfterDelete { get; set; }

            /// <summary>
            /// Gets or sets the callback invoked once, the first time a deletion walks this
            /// node's children: after the deletion captured the node, before it is removed.
            /// </summary>
            public Action<NodeState>? BeforeRemoval { get; set; }

            /// <inheritdoc/>
            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                Action<NodeState>? beforeRemoval = BeforeRemoval;
                BeforeRemoval = null;
                beforeRemoval?.Invoke(this);
                base.GetChildren(context, children);
            }

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return ReferenceEquals(this, obj) ||
                    (m_compareByNodeId &&
                        obj is IdentityProbeNode other &&
                        other.m_compareByNodeId &&
                        NodeId == other.NodeId);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return m_compareByNodeId ? NodeId.GetHashCode() : RuntimeHelpers.GetHashCode(this);
            }

            /// <inheritdoc/>
            protected override void OnAfterDelete(ISystemContext context)
            {
                base.OnAfterDelete(context);
                AfterDelete?.Invoke();
            }

            /// <summary>Whether equal identifiers compare as equal node values.</summary>
            private readonly bool m_compareByNodeId;
        }
    }
}
