// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Reports that NodeManager cleanup remains owned after a caller's wait has ended.
    /// </summary>
    /// <remarks>
    /// The owner retains the NodeManager and its dependencies until <see cref="Completion"/> finishes.
    /// The task reports physical cleanup or its failure, not merely the transfer of ownership.
    /// For an explicitly registered contributor, unregistering it permits its reads to drain.
    /// </remarks>
    // TODO: Revisit standard exception constructors if they can represent a missing cleanup owner safely.
    [SuppressMessage(
        "Design",
        "CA1032:Implement standard exception constructors",
        Justification = "A deferred-cleanup exception must carry the actual cleanup completion task.")]
    [SuppressMessage(
        "Roslynator",
        "RCS1194:Implement exception constructors",
        Justification = "A deferred-cleanup exception must carry the actual cleanup completion task.")]
    internal sealed class NodeManagerCleanupDeferredException : InvalidOperationException
    {
        /// <summary>
        /// Creates an exception carrying the physical cleanup completion task.
        /// </summary>
        /// <param name="completion">The task owned by the lifecycle until cleanup finishes.</param>
        /// <param name="innerException">An immediate cleanup failure, if one was also encountered.</param>
        internal NodeManagerCleanupDeferredException(Task completion, Exception? innerException = null)
            : base("NodeManager cleanup remains pending; observe Completion for its outcome.", innerException)
        {
            Completion = completion ?? throw new ArgumentNullException(nameof(completion));
        }

        /// <summary>
        /// Gets the task that completes after physical cleanup, or faults if cleanup fails.
        /// </summary>
        public Task Completion { get; }
    }
}
