// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Follows each published change of a node: it learns of it before any handler is notified, when the monitored
    /// items are, and when all handlers were.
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
        /// Called after the synchronous handlers and before the asynchronous ones, to which the monitored items
        /// belong. They read the node now: a handler can have changed it again. It must not throw.
        /// </summary>
        /// <param name="change">The result of <see cref="OnStateChanging"/>.</param>
        void OnStatePublishing(object change);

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
