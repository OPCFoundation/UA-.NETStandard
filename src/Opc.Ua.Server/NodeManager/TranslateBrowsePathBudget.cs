// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The work a TranslateBrowsePathsToNodeIds request may still cost, over all of its paths and for
    /// the current one.
    /// </summary>
    /// <remarks>
    /// The dispatcher charges the nodes it expands and the targets it receives. A node manager that
    /// pays for every reference it looks at, such as the host of a raw provider, charges them to
    /// <see cref="RequestExecutionState.TranslateBudget"/> before it looks them up.
    /// </remarks>
    internal sealed class TranslateBrowsePathBudget
    {
        /// <summary>
        /// Creates the budget of one request.
        /// </summary>
        /// <param name="requestWork">The work all paths together may cost.</param>
        /// <param name="pathWork">The work one path may cost.</param>
        public TranslateBrowsePathBudget(int requestWork, int pathWork)
        {
            m_requestRemaining = requestWork;
            m_pathWork = pathWork;
            m_pathRemaining = pathWork;
        }

        /// <summary>
        /// Whether the current path or the request cost more than it may.
        /// </summary>
        public bool IsExceeded => m_requestRemaining < 0 || m_pathRemaining < 0;

        /// <summary>
        /// Starts the next path of the request.
        /// </summary>
        /// <returns><c>false</c> when the request has no work left for it.</returns>
        public bool TryStartPath()
        {
            m_pathRemaining = m_pathWork;
            return m_requestRemaining > 0;
        }

        /// <summary>
        /// Charges work to the current path.
        /// </summary>
        /// <returns><c>false</c> once the path or the request costs more than it may.</returns>
        public bool TryCharge(int work)
        {
            m_requestRemaining -= work;
            m_pathRemaining -= work;
            return !IsExceeded;
        }

        private readonly int m_pathWork;
        private int m_requestRemaining;
        private int m_pathRemaining;
    }
}
