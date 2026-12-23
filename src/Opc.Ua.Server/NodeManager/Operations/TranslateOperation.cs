// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One step of a browse path of a TranslateBrowsePathsToNodeIds request: the references
    /// of one source node that match one element of the path, routed to the node manager
    /// that owns the source node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dispatcher walks the paths of a request in step: it routes the next step of every
    /// path, passes each node manager the steps of its own nodes in one call, and continues
    /// with the targets. It checks the Browse permission of the source node before, and of
    /// the targets after the call.
    /// </para>
    /// <para>
    /// An operation without targets has no match. The node manager does not fail an
    /// operation because its source node does not exist any more.
    /// </para>
    /// </remarks>
    public readonly struct TranslateOperation
    {
        /// <summary>
        /// Creates the view of one step.
        /// </summary>
        /// <param name="step">The storage of the step.</param>
        internal TranslateOperation(BrowsePathStep step)
        {
            m_step = step;
        }

        /// <summary>
        /// The index of the browse path in the request.
        /// </summary>
        public int Index => m_step.Index;

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the source node.
        /// </summary>
        public NodeHandle Handle => m_step.Handle!;

        /// <summary>
        /// The element of the path to follow from the source node.
        /// </summary>
        public RelativePathElement Element => m_step.Element!;

        /// <summary>
        /// Adds a target with the browse name of the element. Add the target that matches the
        /// instance declaration first; a target that was added before is ignored.
        /// </summary>
        /// <param name="targetId">The target.</param>
        public void AddTarget(ExpandedNodeId targetId)
        {
            m_step.AddTarget(targetId);
        }

        /// <summary>
        /// Adds the target of a matching reference whose browse name the node manager does not
        /// know, because the node belongs to another node manager. The dispatcher checks its
        /// browse name.
        /// </summary>
        /// <param name="targetId">The target.</param>
        public void AddUnresolvedTarget(NodeId targetId)
        {
            m_step.AddUnresolvedTarget(targetId);
        }

        /// <summary>
        /// Fails the operation; its targets are dropped. A failure of the first step fails the
        /// browse path, a failure of a later one ends the branch it is on.
        /// </summary>
        /// <param name="error">The operation result, which is not Good.</param>
        public void SetError(ServiceResult error)
        {
            m_step.Fail(new ServiceResultException(error));
        }

        /// <summary>
        /// Fails the operation with an exception.
        /// </summary>
        internal void SetException(Exception exception)
        {
            m_step.Fail(exception);
        }

        private readonly BrowsePathStep m_step;
    }
}
