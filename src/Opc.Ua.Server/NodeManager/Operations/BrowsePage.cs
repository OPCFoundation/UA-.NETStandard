// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The page of references one node of a Browse or BrowseNext request returns: the
    /// storage behind a <see cref="BrowseOperation"/>.
    /// </summary>
    /// <remarks>
    /// The dispatcher owns the page and its continuation point. It calls the owner of the
    /// node in rounds until the page is full or the node has no more references, and filters
    /// the references of a round before the next one. Node managers that run concurrently
    /// fill distinct pages; only the <see cref="Budget"/> is shared.
    /// </remarks>
    internal sealed class BrowsePage
    {
        /// <summary>
        /// Creates the page of a node.
        /// </summary>
        /// <param name="index">The index of the node in the request.</param>
        public BrowsePage(int index)
        {
            Index = index;
        }

        /// <summary>
        /// The index of the node in the request.
        /// </summary>
        public int Index { get; }

        /// <summary>
        /// The node manager that owns the node; <c>null</c> when the node was not routed.
        /// </summary>
        public IAsyncNodeManager? Owner { get; set; }

        /// <summary>
        /// The browse parameters and the position of the browse; <c>null</c> once released.
        /// </summary>
        public ContinuationPoint? Point { get; set; }

        /// <summary>
        /// Keeps the generation that issued a restored continuation point until the page is
        /// complete; <c>null</c> for the first page.
        /// </summary>
        public GenerationGate.Lease? Lease { get; set; }

        /// <summary>
        /// The references the response can still hold, shared by the pages of a request;
        /// <c>null</c> when the response size is not limited.
        /// </summary>
        public BrowseReferenceBudget? Budget { get; set; }

        /// <summary>
        /// The references of the page.
        /// </summary>
        public List<ReferenceDescription>? References { get; private set; }

        /// <summary>
        /// The number of references of the page.
        /// </summary>
        public int ReferenceCount => References?.Count ?? 0;

        /// <summary>
        /// The number of references the dispatcher has filtered.
        /// </summary>
        public int FilteredCount { get; private set; }

        /// <summary>
        /// The operation result.
        /// </summary>
        public ServiceResult Error { get; private set; } = ServiceResult.Good;

        /// <summary>
        /// What the owner reported for the node.
        /// </summary>
        public BrowsePageState State { get; private set; }

        /// <summary>
        /// Whether the page holds the number of references the client asked for.
        /// </summary>
        public bool IsLimitReached
            => Point is { MaxResultsToReturn: not 0 } point && ReferenceCount >= point.MaxResultsToReturn;

        /// <summary>
        /// Whether the owner has to stop adding references.
        /// </summary>
        public bool IsFull => IsLimitReached || Budget is { IsExhausted: true };

        /// <summary>
        /// Whether the owner has to be called for the page: the owner has not been called yet, or
        /// it has more references and the dispatcher dropped some of those it returned.
        /// </summary>
        public bool NeedsReferences
            => Point is { } point &&
                (State == BrowsePageState.Untouched ||
                    (State == BrowsePageState.Suspended && ReferenceCount < point.MaxResultsToReturn));

        /// <summary>
        /// The identifier of the continuation point saved for the rest of the references; empty
        /// when there are none.
        /// </summary>
        public ByteString ContinuationPointId { get; set; }

        /// <summary>
        /// Prepares the page for the next call of the owner.
        /// </summary>
        public void BeginRound()
        {
            State = BrowsePageState.Untouched;
        }

        /// <summary>
        /// The references of the result: null for a node that was not browsed.
        /// </summary>
        public ArrayOf<ReferenceDescription> GetResultReferences()
        {
            if (References != null)
            {
                return References;
            }
            return Owner != null && State == BrowsePageState.Completed
                ? ArrayOf<ReferenceDescription>.Empty
                : default;
        }

        /// <summary>
        /// Makes room for the references of the page before they are added.
        /// </summary>
        public void Reserve(int capacity)
        {
            if (References == null)
            {
                if (capacity > 0)
                {
                    References = new List<ReferenceDescription>(capacity);
                }
            }
            else if (References.Capacity < capacity)
            {
                References.Capacity = capacity;
            }
        }

        /// <summary>
        /// Adds a reference.
        /// </summary>
        public void Add(ReferenceDescription reference)
        {
            (References ??= []).Add(reference);
            Budget?.Take();
        }

        /// <summary>
        /// Records that the node has no more references.
        /// </summary>
        public void Complete()
        {
            State = BrowsePageState.Completed;
        }

        /// <summary>
        /// Records that the node has more references than the page can hold.
        /// </summary>
        public void Suspend()
        {
            State = BrowsePageState.Suspended;
        }

        /// <summary>
        /// Records the failure of the node, which returns no references.
        /// </summary>
        public void Fail(ServiceResult error)
        {
            State = BrowsePageState.Failed;
            Error = error;
            Budget?.Release(ReferenceCount);
            References = null;
            FilteredCount = 0;
        }

        /// <summary>
        /// Keeps the references of the page, but reports that the rest of them is lost.
        /// </summary>
        public void Truncate(ServiceResult error)
        {
            State = BrowsePageState.Completed;
            Error = error;
        }

        /// <summary>
        /// Records the exception that failed the node.
        /// </summary>
        public void Fail(Exception exception)
        {
            Fail(ServiceResult.Create(
                exception, StatusCodes.BadUnexpectedError, "Unexpected error browsing node."));
        }

        /// <summary>
        /// Drops the references that were filtered out: the kept references were moved to
        /// the front of the list.
        /// </summary>
        /// <param name="count">The number of references kept.</param>
        public void KeepFirst(int count)
        {
            int dropped = ReferenceCount - count;
            if (dropped > 0)
            {
                References!.RemoveRange(count, dropped);
                Budget?.Release(dropped);
            }
            FilteredCount = count;
        }
    }

    /// <summary>
    /// The outcome of a call of the owner for one <see cref="BrowsePage"/>.
    /// </summary>
    internal enum BrowsePageState
    {
        /// <summary>
        /// The owner has not reported an outcome.
        /// </summary>
        Untouched,

        /// <summary>
        /// The owner returned every reference.
        /// </summary>
        Completed,

        /// <summary>
        /// The owner has more references.
        /// </summary>
        Suspended,

        /// <summary>
        /// The node failed.
        /// </summary>
        Failed
    }

    /// <summary>
    /// Counts the references the response of a Browse can still hold, over all nodes of the
    /// request: a response with more references is refused, so they are not collected first.
    /// </summary>
    internal sealed class BrowseReferenceBudget
    {
        /// <summary>
        /// Creates the budget: one more reference than the response can hold.
        /// </summary>
        /// <param name="count">The number of references.</param>
        public BrowseReferenceBudget(long count)
        {
            m_remaining = count;
        }

        /// <summary>
        /// Whether no more references can be added.
        /// </summary>
        public bool IsExhausted => Interlocked.Read(ref m_remaining) <= 0;

        /// <summary>
        /// Counts an added reference.
        /// </summary>
        public void Take()
        {
            Interlocked.Decrement(ref m_remaining);
        }

        /// <summary>
        /// Counts dropped references.
        /// </summary>
        public void Release(int count)
        {
            Interlocked.Add(ref m_remaining, count);
        }

        private long m_remaining;
    }
}
