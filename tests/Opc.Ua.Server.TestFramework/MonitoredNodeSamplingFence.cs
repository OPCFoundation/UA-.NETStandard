// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.TestFramework
{
    /// <summary>
    /// Provides a test-only fence for a node's report-by-exception consumer.
    /// </summary>
    public static class MonitoredNodeSamplingFence
    {
        /// <summary>
        /// Waits for admitted notifications without inserting or publishing another sample.
        /// Producers must remain quiescent until the wait completes.
        /// </summary>
        /// <param name="node">The monitored node with its server-installed asynchronous callback.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns>Completion after notifications preceding the fence have been processed.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="node"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static ValueTask WaitAsync(NodeState node, CancellationToken cancellationToken = default)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }
            if (node.OnStateChangedAsync?.Target is not MonitoredNode2 monitored ||
                !ReferenceEquals(monitored.Node, node))
            {
                throw new InvalidOperationException("The node has no report-by-exception consumer callback.");
            }
            return monitored.WaitForPendingNotificationsAsync(cancellationToken);
        }
    }
}
