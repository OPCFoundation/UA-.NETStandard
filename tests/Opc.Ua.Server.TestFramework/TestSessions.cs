// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.TestFramework
{
    /// <summary>
    /// Creates activated <see cref="Session"/> objects for unit tests that need a session the
    /// server runs, without a <see cref="SessionManager"/> or a client.
    /// </summary>
    /// <remarks>
    /// The server runs only sessions that a <see cref="SessionManager"/> created; a mocked
    /// <see cref="ISession"/> gets no notification authorization. Tests of subscriptions, monitored
    /// items and other runtime paths use a session from here. The session is not registered with
    /// any session manager. Change its grants with <see cref="RefreshEffectiveIdentity"/>,
    /// as role re-evaluation does.
    /// </remarks>
    public static class TestSessions
    {
        /// <summary>
        /// Refreshes the effective identity of a real fixture session without reactivating its channel.
        /// </summary>
        /// <param name="session">The runtime session or its read-only view from a fixture server.</param>
        /// <param name="effectiveIdentity">The effective identity to install for the test.</param>
        public static void RefreshEffectiveIdentity(ISession session, IUserIdentity effectiveIdentity)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            if (effectiveIdentity == null)
            {
                throw new ArgumentNullException(nameof(effectiveIdentity));
            }
            Session runtime = Session.Resolve(session) ??
                throw new ArgumentException("Expected a runtime fixture session.", nameof(session));
            runtime.RefreshEffectiveIdentity(effectiveIdentity);
        }

        /// <summary>
        /// Creates an activated session.
        /// </summary>
        /// <param name="server">
        /// The server; it must provide <see cref="IServerInternal.Telemetry"/> and
        /// <see cref="IServerInternal.NamespaceUris"/>.
        /// </param>
        /// <param name="identity">The identity the session is activated with.</param>
        /// <param name="effectiveIdentity">The effective identity, by default <paramref name="identity"/>.</param>
        /// <param name="sessionId">The SessionId, by default <c>ns=0;i=1</c>.</param>
        /// <param name="endpoint">The endpoint, by default an unsecured opc.tcp endpoint.</param>
        /// <param name="timeProvider">The clock of the session.</param>
        /// <param name="secureChannelId">The id of the secure channel the session is bound to.</param>
        /// <param name="clientApplicationUri">The client application URI.</param>
        /// <param name="serverCertificate">
        /// The server certificate, for tests that need the session to sign; the session takes its own
        /// reference. By default the session has none.
        /// </param>
        /// <param name="localeIds">The locales the session is activated with.</param>
        /// <returns>The session. A session with a server certificate must be disposed.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="server"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static Session Create(
            IServerInternal server,
            IUserIdentity? identity = null,
            IUserIdentity? effectiveIdentity = null,
            NodeId? sessionId = null,
            EndpointDescription? endpoint = null,
            TimeProvider? timeProvider = null,
            string secureChannelId = "test-channel",
            string? clientApplicationUri = null,
            Opc.Ua.Security.Certificates.Certificate? serverCertificate = null,
            ArrayOf<string> localeIds = default)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }
            identity ??= new UserIdentity();
            endpoint ??= new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840/test",
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None
            };
            // the session reports the transport of the endpoint URL in its diagnostics.
            endpoint.EndpointUrl ??= "opc.tcp://localhost:4840/test";
            var channel = new SecureChannelContext(secureChannelId, endpoint, RequestEncoding.Binary);
            using var context = new OperationContext(
                new RequestHeader(), channel, RequestType.CreateSession, RequestLifetime.None);

            // without a server certificate, a session a test does not dispose leaks none.
            var session = new Session(
                context,
                server,
                serverCertificate!,
                new NodeId(Guid.NewGuid()),
                default,
                Nonce.CreateNonce(32),
                "test session",
                new ApplicationDescription { ApplicationUri = clientApplicationUri },
                endpoint.EndpointUrl!,
                null!,
                null!,
                60_000,
                10,
                10,
                timeProvider);
            try
            {
                session.Id = sessionId ?? new NodeId(1);
                session.ActivateWithRoleGeneration(
                    context,
                    identity.TokenHandler,
                    identity,
                    effectiveIdentity ?? identity,
                    localeIds,
                    Nonce.CreateNonce(32),
                    session.CaptureIdentityRefreshSnapshot().Generation);
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Activates a session again, as an ActivateSession on a secure channel does: it binds the session
        /// to the channel and its endpoint and commits the identity.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="identity">The identity, by default the session's current one.</param>
        /// <param name="effectiveIdentity">The effective identity, by default <paramref name="identity"/>.</param>
        /// <param name="endpoint">The endpoint of the channel, by default the session's current one.</param>
        /// <param name="secureChannelId">The id of the channel, by default the session's current one.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="session"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static void Reactivate(
            Session session,
            IUserIdentity? identity = null,
            IUserIdentity? effectiveIdentity = null,
            EndpointDescription? endpoint = null,
            string? secureChannelId = null)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            identity ??= session.Identity;
            endpoint ??= session.BoundEndpointDescription ?? session.EndpointDescription;
            endpoint.EndpointUrl ??= "opc.tcp://localhost:4840/test";
            var channel = new SecureChannelContext(
                secureChannelId ?? session.SecureChannelId, endpoint, RequestEncoding.Binary);
            using var context = new OperationContext(
                new RequestHeader(), channel, RequestType.ActivateSession, RequestLifetime.None);
            session.ActivateWithRoleGeneration(
                context,
                identity.TokenHandler,
                identity,
                effectiveIdentity ?? identity,
                default,
                Nonce.CreateNonce(32),
                session.CaptureIdentityRefreshSnapshot().Generation);
        }
    }
}
