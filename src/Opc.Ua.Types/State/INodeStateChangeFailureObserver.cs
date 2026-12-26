// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Is implemented by the target of a <see cref="NodeState.StateChangedAsync"/> handler that has to know when a
    /// change was not reported to all sinks. The node keeps its change masks and reports the change again.
    /// </summary>
    internal interface INodeStateChangeFailureObserver
    {
        /// <summary>
        /// Called in the execution context of the failed notification. It must not throw.
        /// </summary>
        /// <param name="node">The changed node.</param>
        /// <param name="changes">The changes that were not reported to all sinks.</param>
        void OnStateChangeFailed(NodeState node, NodeStateChangeMasks changes);
    }
}
