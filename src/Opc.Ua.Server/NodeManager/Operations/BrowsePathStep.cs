// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The step a browse path of a TranslateBrowsePathsToNodeIds request takes next: the
    /// storage behind a <see cref="TranslateOperation"/>, reused for every step of the path.
    /// </summary>
    internal sealed class BrowsePathStep
    {
        /// <summary>
        /// Creates the storage for the steps of a path.
        /// </summary>
        /// <param name="index">The index of the path in the request.</param>
        /// <param name="maxWork">The work the path may cost.</param>
        /// <param name="budget">The work the request may cost.</param>
        public BrowsePathStep(int index, int maxWork, TranslateBrowsePathBudget budget)
        {
            Index = index;
            m_maxWork = maxWork;
            m_budget = budget;
        }

        /// <summary>
        /// The index of the path in the request.
        /// </summary>
        public int Index { get; }

        /// <summary>
        /// The node manager that owns the source of the step.
        /// </summary>
        public IAsyncNodeManager? Owner { get; private set; }

        /// <summary>
        /// The handle of the source.
        /// </summary>
        public NodeHandle? Handle { get; private set; }

        /// <summary>
        /// The element to follow.
        /// </summary>
        public RelativePathElement? Element { get; private set; }

        /// <summary>
        /// The targets with the browse name of the element.
        /// </summary>
        public List<ExpandedNodeId> Targets { get; } = [];

        /// <summary>
        /// The targets whose browse name the owner does not know.
        /// </summary>
        public List<NodeId> UnresolvedTargets { get; } = [];

        /// <summary>
        /// The exception that failed the step.
        /// </summary>
        public Exception? Failure { get; private set; }

        /// <summary>
        /// Whether the path or the request has used up its work; further targets are not
        /// collected.
        /// </summary>
        public bool IsTooComplex { get; private set; }

        /// <summary>
        /// Starts the next step.
        /// </summary>
        public void Begin(IAsyncNodeManager owner, NodeHandle handle, RelativePathElement element)
        {
            Owner = owner;
            Handle = handle;
            Element = element;
            Targets.Clear();
            UnresolvedTargets.Clear();
            Failure = null;
        }

        /// <summary>
        /// Ends the step.
        /// </summary>
        public void End()
        {
            Owner = null;
            Handle = null;
            Element = null;
        }

        /// <summary>
        /// Adds a target with the browse name of the element, unless the step has it.
        /// </summary>
        public void AddTarget(ExpandedNodeId targetId)
        {
            if (!Targets.Contains(targetId) && Charge())
            {
                Targets.Add(targetId);
            }
        }

        /// <summary>
        /// Adds a target whose browse name has to be checked.
        /// </summary>
        public void AddUnresolvedTarget(NodeId targetId)
        {
            if (Charge())
            {
                UnresolvedTargets.Add(targetId);
            }
        }

        /// <summary>
        /// Fails the step, which has no targets.
        /// </summary>
        public void Fail(Exception failure)
        {
            Failure = failure;
        }

        /// <summary>
        /// Charges one unit of work to the path and to the request.
        /// </summary>
        /// <returns>Whether the work is within both limits.</returns>
        public bool Charge()
        {
            if (++m_work > m_maxWork || !m_budget.TryTake())
            {
                IsTooComplex = true;
            }
            return !IsTooComplex;
        }

        private readonly int m_maxWork;
        private readonly TranslateBrowsePathBudget m_budget;
        private int m_work;
    }

    /// <summary>
    /// The remaining work of one TranslateBrowsePathsToNodeIds request, which its paths
    /// share.
    /// </summary>
    internal sealed class TranslateBrowsePathBudget
    {
        /// <summary>
        /// Creates the budget.
        /// </summary>
        public TranslateBrowsePathBudget(int remaining)
        {
            m_remaining = remaining;
        }

        /// <summary>
        /// Takes one unit of work.
        /// </summary>
        /// <returns><c>false</c> when the budget is used up.</returns>
        public bool TryTake()
        {
            // once used up, the budget is not decremented further, so it cannot wrap around.
            return Volatile.Read(ref m_remaining) > 0 && Interlocked.Decrement(ref m_remaining) >= 0;
        }

        private int m_remaining;
    }
}
