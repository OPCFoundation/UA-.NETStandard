// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A read-only view of a server session, for node managers, event handlers and
    /// diagnostics.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Session"/> is the only implementation the server runs. Sessions are created
    /// by <see cref="SessionManager"/>; everything that changes a session or takes part in
    /// authorizing it is internal to <see cref="Session"/> and <see cref="SessionManager"/>.
    /// </para>
    /// <para>
    /// The interface is not sealed, so another type can still implement it. The server treats
    /// such an object like an unknown session: it is not registered, it receives no
    /// notifications and its requests are rejected.
    /// </para>
    /// </remarks>
    public interface ISession
    {
        /// <summary>
        /// Gets the identifier assigned to the session when it was created.
        /// </summary>
        NodeId Id { get; }

        /// <summary>
        /// The name the client gave this session when it created it.
        /// </summary>
        string SessionName { get; }

        /// <summary>
        /// Returns the session's endpoint
        /// </summary>
        EndpointDescription EndpointDescription { get; }

        /// <summary>
        /// Returns the session's SecureChannelId
        /// </summary>
        string SecureChannelId { get; }

        /// <summary>
        /// The application URI of the client that owns this session, or <c>null</c> when the
        /// client did not supply an application description.
        /// </summary>
        string? ClientApplicationUri { get; }

        /// <summary>
        /// The application instance certificate associated with the client.
        /// </summary>
        Certificate ClientCertificate { get; }

        /// <summary>
        /// The server application instance certificate used by this session.
        /// </summary>
        Certificate ServerCertificate { get; }

        /// <summary>
        /// The user identity provided by the client.
        /// </summary>
        IUserIdentity Identity { get; }

        /// <summary>
        /// The application defined mapping for user identity provided by the client.
        /// </summary>
        IUserIdentity EffectiveIdentity { get; }

        /// <summary>
        /// The user identity token provided by the client wrapped into a handler.
        /// </summary>
        IUserIdentityTokenHandler IdentityToken { get; }

        /// <summary>
        /// Whether the session has been activated.
        /// </summary>
        bool Activated { get; }

        /// <summary>
        /// Whether the session is being closed. Requests that would create new server state for
        /// the session are rejected once this is set, because that state would be torn down again
        /// immediately. Closing is entered once and never left.
        /// </summary>
        bool IsClosing { get; }

        /// <summary>
        /// Whether the session timeout has elapsed since the last communication from the client.
        /// </summary>
        bool HasExpired { get; }

        /// <summary>
        /// The last time the session was contacted by the client.
        /// </summary>
        DateTime ClientLastContactTime { get; }

        /// <summary>
        /// The locales requested when the session was created.
        /// </summary>
        string[] PreferredLocales { get; }

        /// <summary>
        /// Reads a value derived from the session diagnostics while holding the session's
        /// diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Do not let the diagnostics object escape the callback: once the lock is released,
        /// any field read from it is unsynchronized.
        /// </remarks>
        /// <typeparam name="TResult">The type of the value produced.</typeparam>
        /// <param name="read">The projection applied to the diagnostics.</param>
        /// <returns>The value produced by the projection.</returns>
        TResult ReadDiagnostics<TResult>(Func<SessionDiagnosticsDataType, TResult> read);

        /// <summary>
        /// The continuation points this session is holding for its client, for browses and
        /// for historical reads.
        /// </summary>
        ISessionContinuationPoints ContinuationPoints { get; }
    }

    /// <summary>
    /// An atomic snapshot of the identity state used for lazy role re-evaluation.
    /// </summary>
    internal readonly record struct IdentityRefreshSnapshot(
        IUserIdentity Identity,
        long Generation);
}
