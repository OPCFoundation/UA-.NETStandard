// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One node of a Browse or BrowseNext request, routed to the node manager that owns it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dispatcher routes every node to exactly one node manager before any node manager
    /// is called, checks its Browse permission, and passes each node manager only its own
    /// nodes. The node manager adds references until <see cref="IsPageFull"/> and then
    /// reports the outcome: <see cref="Complete"/> when the node has no more references,
    /// <see cref="Suspend"/> when it has, or <see cref="SetError"/>.
    /// </para>
    /// <para>
    /// The dispatcher fills in the attributes of <see cref="ReferenceDescription.Unfiltered"/>
    /// references and drops those the client does not ask for. A suspended node whose page is
    /// not full after that is passed to the node manager again, with the references kept so
    /// far counted in <see cref="ReferenceCount"/>.
    /// </para>
    /// <para>
    /// The operation result starts as <see cref="StatusCodes.BadNodeIdUnknown"/>: an
    /// operation the node manager reports no outcome for is answered with it.
    /// </para>
    /// </remarks>
    public readonly struct BrowseOperation
    {
        /// <summary>
        /// Creates the view of one page.
        /// </summary>
        /// <param name="page">The page to fill.</param>
        internal BrowseOperation(BrowsePage page)
        {
            m_page = page;
        }

        /// <summary>
        /// The index of the node in the request.
        /// </summary>
        public int Index => m_page.Index;

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the node to browse.
        /// </summary>
        public NodeHandle Handle => m_page.Point!.NodeToBrowse;

        /// <summary>
        /// The parameters of the browse, and the state the node manager keeps between two
        /// calls in <see cref="Opc.Ua.Server.ContinuationPoint.Data"/> and
        /// <see cref="Opc.Ua.Server.ContinuationPoint.Index"/>. The dispatcher owns the continuation
        /// point: it disposes it, and the data with it, when the browse ends.
        /// </summary>
        public ContinuationPoint ContinuationPoint => m_page.Point!;

        /// <summary>
        /// The number of references on the page, including those of earlier calls.
        /// </summary>
        public int ReferenceCount => m_page.ReferenceCount;

        /// <summary>
        /// Whether the page holds as many references as the client asked for, or the
        /// response as many as it can carry: a node manager with another reference has to
        /// <see cref="Suspend"/> instead of adding it.
        /// </summary>
        public bool IsPageFull => m_page.IsFull;

        /// <summary>
        /// Whether an outcome was reported for the operation.
        /// </summary>
        internal bool HasOutcome => m_page.State != BrowsePageState.Untouched;

        /// <summary>
        /// Adds a reference to the page.
        /// </summary>
        /// <param name="reference">
        /// The reference. Set <see cref="ReferenceDescription.Unfiltered"/> when the node
        /// manager did not fill in the attributes of the target and did not apply the node
        /// class filter, as for the nodes of other node managers.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="reference"/> is <c>null</c>.</exception>
        public void AddReference(ReferenceDescription reference)
        {
            m_page.Add(reference ?? throw new ArgumentNullException(nameof(reference)));
        }

        /// <summary>
        /// Reports that every reference of the node was added.
        /// </summary>
        public void Complete()
        {
            m_page.Complete();
        }

        /// <summary>
        /// Reports that the node has more references. The
        /// <see cref="ContinuationPoint"/> has the state to continue with.
        /// </summary>
        public void Suspend()
        {
            m_page.Suspend();
        }

        /// <summary>
        /// Fails the operation; the references of the page are dropped.
        /// </summary>
        /// <param name="error">The operation result, which is not Good.</param>
        public void SetError(ServiceResult error)
        {
            m_page.Fail(error);
        }

        /// <summary>
        /// Makes room for the references of the page before they are added.
        /// </summary>
        internal void Reserve(int capacity)
        {
            m_page.Reserve(capacity);
        }

        /// <summary>
        /// Fails the operation with an exception.
        /// </summary>
        internal void SetException(Exception exception)
        {
            m_page.Fail(exception);
        }

        private readonly BrowsePage m_page;
    }
}
