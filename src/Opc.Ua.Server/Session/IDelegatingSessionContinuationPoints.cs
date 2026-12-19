// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// A session continuation point store that wraps another store and passes its calls on to it,
    /// for example to add logging, auditing or metrics around the built-in store of a
    /// <see cref="Session"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The HistoryRead dispatcher follows <see cref="InnerContinuationPoints"/> until it reaches
    /// the built-in store. It opens the request and slot-reservation scopes of Part 4 §7.9 on that
    /// store and binds them to the <see cref="OperationContext"/> it passes to the node managers,
    /// so the points saved and restored through the wrapper with that context are pinned to their
    /// HistoryRead request, and a resumed read keeps its slot reserved. The dispatcher still makes
    /// every <see cref="ISessionContinuationPoints"/> call through the wrapper, which must pass
    /// the context on unchanged.
    /// </para>
    /// <para>
    /// A resumed HistoryRead claims the client's point from the built-in store before the node
    /// manager is called, so a wrapper that exposes an inner store must keep every history point
    /// it accepts in that store. A store that keeps points of its own does not implement this
    /// interface; it gets no request pinning or slot reservation.
    /// </para>
    /// </remarks>
    public interface IDelegatingSessionContinuationPoints : ISessionContinuationPoints
    {
        /// <summary>
        /// The store this store passes its calls on to: the session's built-in store, or another
        /// <see cref="IDelegatingSessionContinuationPoints"/> that leads to it. The value must not
        /// change while the session is open, and reading it must not throw.
        /// </summary>
        ISessionContinuationPoints InnerContinuationPoints { get; }
    }
}
