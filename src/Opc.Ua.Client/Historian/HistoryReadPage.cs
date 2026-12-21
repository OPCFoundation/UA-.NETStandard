// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Client.Historian
{
    /// <summary>
    /// One page of a multi-node history read: the result the server returned
    /// for one node in one HistoryRead response.
    /// </summary>
    /// <typeparam name="T">The type of the values of the page.</typeparam>
    /// <param name="NodeIndex">The index of the node in the node list of the read.</param>
    /// <param name="NodeId">The node the page belongs to.</param>
    /// <param name="StatusCode">
    /// The status the server returned for the node. A bad status ends the read
    /// of that node only; the page then has no values and no more pages follow
    /// for the node.
    /// </param>
    /// <param name="Values">The values of the page, which may be empty.</param>
    /// <param name="HasMore">
    /// Whether the server returned a continuation point for the node, so more
    /// pages follow for it.
    /// </param>
    public readonly record struct HistoryReadPage<T>(
        int NodeIndex,
        NodeId NodeId,
        StatusCode StatusCode,
        ArrayOf<T> Values,
        bool HasMore);
}
