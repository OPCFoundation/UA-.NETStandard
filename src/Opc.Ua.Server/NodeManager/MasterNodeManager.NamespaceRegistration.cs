// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    public partial class MasterNodeManager
    {
        /// <inheritdoc/>
        public ValueTask RegisterNamespaceManagerAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            CancellationToken cancellationToken = default)
        {
            return m_namespaces.RegisterNamespaceManagerAsync(namespaceUri, nodeManager, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<bool> UnregisterNamespaceManagerAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            CancellationToken cancellationToken = default)
        {
            return m_namespaces.UnregisterNamespaceManagerAsync(namespaceUri, nodeManager, cancellationToken);
        }
    }

    /// <summary>
    /// Namespace-manager registration from a durable-decision callback, which the master rejects while
    /// the decision reserves its address space.
    /// </summary>
    internal static class MasterNodeManagerNamespaceRegistrationExtensions
    {
        /// <summary>
        /// Registers a namespace alias from a durable-decision callback.
        /// </summary>
        /// <exception cref="InvalidOperationException">The decision owns the active host reservation.</exception>
        internal static void RegisterNamespaceManager(
            this IMasterNodeManagerServices master,
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            NodeManagerDecisionContext decisionContext)
        {
            CheckDecision(master, decisionContext);
            master.RegisterNamespaceManager(namespaceUri, nodeManager);
        }

        /// <summary>
        /// Unregisters a namespace alias from a durable-decision callback.
        /// </summary>
        /// <exception cref="InvalidOperationException">The decision owns the active host reservation.</exception>
        internal static bool UnregisterNamespaceManager(
            this IMasterNodeManagerServices master,
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            NodeManagerDecisionContext decisionContext)
        {
            CheckDecision(master, decisionContext);
            return master.UnregisterNamespaceManager(namespaceUri, nodeManager);
        }

        private static void CheckDecision(IAddressSpaceDecisionGuard master, NodeManagerDecisionContext decisionContext)
        {
            master.ThrowIfDecisionReservesAddressSpace(
                decisionContext ?? throw new ArgumentNullException(nameof(decisionContext)));
        }

        /// <summary>
        /// Registers a namespace alias asynchronously from a durable-decision callback.
        /// </summary>
        internal static ValueTask RegisterNamespaceManagerAsync(
            this IMasterNodeManagerServices master,
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            NodeManagerDecisionContext decisionContext,
            CancellationToken cancellationToken)
        {
            CheckDecision(master, decisionContext);
            return master.RegisterNamespaceManagerAsync(namespaceUri, nodeManager, cancellationToken);
        }

        /// <summary>
        /// Unregisters a namespace alias asynchronously from a durable-decision callback.
        /// </summary>
        internal static ValueTask<bool> UnregisterNamespaceManagerAsync(
            this IMasterNodeManagerServices master,
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            NodeManagerDecisionContext decisionContext,
            CancellationToken cancellationToken)
        {
            CheckDecision(master, decisionContext);
            return master.UnregisterNamespaceManagerAsync(namespaceUri, nodeManager, cancellationToken);
        }
    }
}
