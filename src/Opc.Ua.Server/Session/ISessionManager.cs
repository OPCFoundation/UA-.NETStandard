// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The view of the server's sessions that node managers and hosts use: the sessions it
    /// holds and notifications when they change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SessionManager"/> is the only implementation the server runs; the
    /// session services (create, activate, close and request validation) are members of
    /// <see cref="SessionManager"/> itself.
    /// </para>
    /// <para>
    /// Sinks that receive these events must not block the thread.
    /// </para>
    /// </remarks>
    public interface ISessionManager
    {
        /// <summary>
        /// Raised after a new session is created.
        /// </summary>
        event SessionEventHandler SessionCreated;

        /// <summary>
        /// Raised whenever a session is activated and the user identity or preferred locales changed.
        /// </summary>
        event SessionEventHandler SessionActivated;

        /// <summary>
        /// Raised before a session is closed.
        /// </summary>
        event SessionEventHandler SessionClosing;

        /// <summary>
        /// Raised after diagnostics of an existing session were changed.
        /// </summary>
        event SessionEventHandler SessionDiagnosticsChanged;

        /// <summary>
        /// Raised to signal a channel that the session is still alive.
        /// </summary>
        event SessionEventHandler SessionChannelKeepAlive;

        /// <summary>
        /// Returns all of the sessions known to the session manager.
        /// </summary>
        /// <returns>A list of the sessions.</returns>
        IList<ISession> GetSessions();

        /// <summary>
        /// Find and return a session specified by authentication token
        /// </summary>
        /// <returns>The requested session.</returns>
        ISession? GetSession(NodeId authenticationToken);

        /// <summary>
        /// Triggers the <see cref="SessionDiagnosticsChanged"/> event so subscribers can react.
        /// </summary>
        void RaiseSessionDiagnosticsChangedEvent(ISession session);
    }

    /// <summary>
    /// The result of a call to <see cref="SessionManager.CreateSessionAsync"/>.
    /// </summary>
    public class CreateSessionResult
    {
        /// <summary>
        /// The created Session.
        /// </summary>
        public required Session Session { get; init; }

        /// <summary>
        /// The SessionID assigned to the session.
        /// </summary>
        public required NodeId SessionId { get; init; }

        /// <summary>
        /// The authentication token used to identify and authorize the client.
        /// </summary>
        public required NodeId AuthenticationToken { get; init; }

        /// <summary>
        /// The server nonce of the session.
        /// </summary>
        public required ByteString ServerNonce { get; init; }

        /// <summary>
        /// The revised session timeout.
        /// </summary>
        public required double RevisedSessionTimeout { get; init; }
    }

    /// <summary>
    /// The possible reasons for a session related event.
    /// </summary>
    public enum SessionEventReason
    {
        /// <summary>
        /// A new session was created.
        /// </summary>
        Created,

        /// <summary>
        /// A session is being activated with a new user identity.
        /// </summary>
        Impersonating,

        /// <summary>
        /// A session was activated and the user identity or preferred locales changed.
        /// </summary>
        Activated,

        /// <summary>
        /// The diagnostics of an existing session were changed.
        /// </summary>
        DiagnosticsChanged,

        /// <summary>
        /// A session is about to be closed.
        /// </summary>
        Closing,

        /// <summary>
        /// A keep alive to signal a channel that the session is still active.
        /// Triggered by the session manager based on <see cref="ServerConfiguration.MinSessionTimeout"/>.
        /// </summary>
        ChannelKeepAlive
    }

    /// <summary>
    /// The delegate for functions used to receive session related events.
    /// </summary>
    public delegate void SessionEventHandler(ISession session, SessionEventReason reason);
}
