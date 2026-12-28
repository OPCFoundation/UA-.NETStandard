// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Captures each published change of a node before any handler is notified of it, and learns when all handlers
    /// were. A handler that changes the node again, or another thread, cannot hide the captured change.
    /// </summary>
    internal interface INodeStateChangeObserver
    {
        /// <summary>
        /// Called before the handlers. It must not throw.
        /// </summary>
        /// <param name="node">The changed node.</param>
        /// <param name="changes">The changes the handlers will be notified of.</param>
        /// <returns>The captured change for <see cref="OnStateChanged"/>, or null to skip that call.</returns>
        object? OnStateChanging(NodeState node, NodeStateChangeMasks changes);

        /// <summary>
        /// Called after the handlers. It must not throw.
        /// </summary>
        /// <param name="change">The result of <see cref="OnStateChanging"/>.</param>
        /// <param name="failed">
        /// Whether a handler failed. Then the node keeps its change masks and publishes the change again.
        /// </param>
        void OnStateChanged(object change, bool failed);
    }
}
