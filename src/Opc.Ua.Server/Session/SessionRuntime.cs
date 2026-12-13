// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Resolves the <see cref="ISessionRuntime"/> of a session. The one place the runtime
    /// tells a <see cref="Session"/> from another <see cref="ISession"/> implementation.
    /// </summary>
    internal static class SessionRuntime
    {
        /// <summary>
        /// The runtime state of the session: the session itself when it is a
        /// <see cref="Session"/>, otherwise the adapter the runtime keeps for it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ISessionRuntime Of(ISession session)
        {
            return session as ISessionRuntime ?? GetForeign(session);
        }

        private static ForeignSessionRuntime GetForeign(ISession session)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            return s_foreign.GetValue(session, static s => new ForeignSessionRuntime(s));
        }

        private static readonly ConditionalWeakTable<ISession, ForeignSessionRuntime> s_foreign = new();
    }

    /// <summary>
    /// The runtime state of an <see cref="ISession"/> that is not a <see cref="Session"/>,
    /// derived from the public contract and kept by the runtime for the session object.
    /// </summary>
    /// <remarks>
    /// Such sessions come from a custom <see cref="ISessionManager"/> or test doubles. They get:
    /// <list type="bullet">
    /// <item>an epoch that changes when <see cref="Session"/>'s would (a new principal, or a role
    /// invalidation through the runtime), and also when the grants change at all, in place included;</item>
    /// <item>credential expiry from <see cref="Opc.Ua.Identity.IIdentityExpiration"/> of the current identity,
    /// checked when a request is admitted and again before a waiting Publish delivers;</item>
    /// <item>rejected-request counters through <see cref="ISession.UpdateDiagnostics"/>;</item>
    /// <item>a close claim on the adapter;</item>
    /// <item>role-generation checks around <see cref="ISession.Activate"/>.</item>
    /// </list>
    /// What the public contract cannot express stays weaker, and is the reason the stock
    /// <see cref="SessionManager"/> creates <see cref="Session"/> objects: an identity commit
    /// of a custom session is not excluded from notification operations (its activation does
    /// not take the runtime's lock), and EphemeralKey use is not tracked, so every response
    /// carries a new key.
    /// </remarks>
    internal sealed class ForeignSessionRuntime : ISessionRuntime
    {
        public ForeignSessionRuntime(ISession session)
        {
            m_session = session;
        }

        /// <inheritdoc/>
        public NotificationAuthorization? NotificationAuthorization
        {
            get
            {
                while (true)
                {
                    // Read the cache before sampling the session: a reader that sampled an
                    // older identity then loses the compare-exchange and samples again.
                    Epoch? current = Volatile.Read(ref m_epoch);
                    IUserIdentityTokenHandler? identityToken = m_session.IdentityToken;
                    IUserIdentity? identity = m_session.Identity;
                    if (identityToken == null || identity == null)
                    {
                        return null;
                    }
                    IUserIdentity effectiveIdentity = m_session.EffectiveIdentity ?? identity;
                    long generation = m_session.CaptureIdentityRefreshSnapshot().Generation;
                    string? clientApplicationUri = m_session.ClientApplicationUri;
                    // A custom identity may change its grants in place, so the live roles are
                    // compared as well as the objects.
                    if (current != null &&
                        ReferenceEquals(current.IdentityToken, identityToken) &&
                        ReferenceEquals(current.Identity, identity) &&
                        ReferenceEquals(current.EffectiveIdentity, effectiveIdentity) &&
                        current.Generation == generation &&
                        string.Equals(current.ClientApplicationUri, clientApplicationUri, StringComparison.Ordinal) &&
                        current.Authorization.HasGrantsOf(effectiveIdentity))
                    {
                        return current.Authorization;
                    }
                    var authorization = new NotificationAuthorization(
                        identityToken, identity, effectiveIdentity, clientApplicationUri);
                    // The epoch survives only an equivalent reactivation of this session: same
                    // principal, exactly the same grants and application. A role invalidation
                    // has already retired it (InvalidateIdentity).
                    if (current != null &&
                        string.Equals(current.ClientApplicationUri, clientApplicationUri, StringComparison.Ordinal) &&
                        current.Authorization.IsEquivalentTo(authorization, sameSession: true))
                    {
                        authorization = current.Authorization;
                    }
                    var next = new Epoch(
                        identityToken, identity, effectiveIdentity, generation, clientApplicationUri, authorization);
                    if (ReferenceEquals(Interlocked.CompareExchange(ref m_epoch, next, current), current))
                    {
                        return authorization;
                    }
                }
            }
        }

        /// <inheritdoc/>
        public (IUserIdentity Identity, NotificationAuthorization? Authorization, string? ClientUserId)
            CaptureNotificationContext()
        {
            return (m_session.EffectiveIdentity, NotificationAuthorization, ClientUserId);
        }

        /// <inheritdoc/>
        public bool IsNotificationAuthorizationCurrent(NotificationAuthorization? authorization)
        {
            // A session without an identity token has no grants a later activation could revoke.
            return ReferenceEquals(authorization, NotificationAuthorization);
        }

        /// <inheritdoc/>
        public T ExecuteNotificationOperation<T>(Func<T> operation)
        {
            return operation();
        }

        /// <inheritdoc/>
        public EndpointDescription? BoundEndpointDescription => m_session.EndpointDescription;

        /// <inheritdoc/>
        public string? ClientUserId
        {
            get
            {
                if (m_session.IdentityToken == null || m_session.Identity == null)
                {
                    return null;
                }
                ClientUserIdResolver.TryResolve(m_session.IdentityToken, m_session.Identity, out string? clientUserId);
                return clientUserId;
            }
        }

        /// <inheritdoc/>
        public bool HaveCredentialsExpired(TimeProvider timeProvider)
        {
            IUserIdentity? identity = m_session.Identity;
            if (identity == null)
            {
                return false;
            }
            long expiryUtcTicks = Session.GetCredentialsExpiryUtcTicks(identity);
            return expiryUtcTicks != long.MaxValue &&
                timeProvider.GetUtcNow().UtcDateTime.Ticks > expiryUtcTicks;
        }

        /// <inheritdoc/>
        public void ValidateCredentials(RequestType requestType, TimeProvider timeProvider)
        {
            if (requestType != RequestType.CloseSession && HaveCredentialsExpired(timeProvider))
            {
                UpdateRejectedRequestCounters(requestType, StatusCodes.BadIdentityTokenInvalid);
                throw new ServiceResultException(
                    StatusCodes.BadIdentityTokenInvalid,
                    "The user identity token has expired. Activate the session with a new token.");
            }
        }

        /// <inheritdoc/>
        public void UpdateRejectedRequestCounters(RequestType requestType, StatusCode statusCode)
        {
            bool unauthorized = Session.IsAuthorizationError(statusCode);
            m_session.UpdateDiagnostics(diagnostics =>
            {
                ServiceCounterDataType? counter = Session.GetServiceCounter(diagnostics, requestType);
                if (counter != null)
                {
                    counter.ErrorCount++;
                }
                diagnostics.TotalRequestCount ??= new ServiceCounterDataType();
                diagnostics.TotalRequestCount.ErrorCount++;
                if (unauthorized)
                {
                    diagnostics.UnauthorizedRequestCount++;
                }
            });
        }

        /// <inheritdoc/>
        public bool TryClaimClose()
        {
            if (m_session.IsClosing)
            {
                return false;
            }
            return Interlocked.Exchange(ref m_closeClaim, 1) == 0;
        }

        /// <inheritdoc/>
        public bool IsClosingOrClaimed => m_session.IsClosing || Volatile.Read(ref m_closeClaim) != 0;

        /// <inheritdoc/>
        public bool Activate(
            OperationContext context,
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity,
            ArrayOf<string> localeIds,
            Nonce serverNonce,
            long expectedIdentityGeneration)
        {
            bool rolesChanged = expectedIdentityGeneration != m_session.CaptureIdentityRefreshSnapshot().Generation;
            bool contextChanged = m_session.Activate(
                context, identityToken, identity, effectiveIdentity, localeIds, serverNonce);
            if (rolesChanged)
            {
                InvalidateIdentity();
            }
            return contextChanged;
        }

        /// <inheritdoc/>
        public void InvalidateIdentity()
        {
            m_session.MarkIdentityStale();
            // A reader that sampled before this loses its compare-exchange and samples again.
            Volatile.Write(ref m_epoch, null);
        }

        /// <inheritdoc/>
        public EphemeralKeyType? TakeUnsentEphemeralKey()
        {
            return null;
        }

        /// <inheritdoc/>
        public EphemeralKeyType? TakeReplacementEphemeralKey()
        {
            // No key-use tracking: hand out a new key so a used one is always replaced.
            return m_session.GetNewEphemeralKey();
        }

        /// <inheritdoc/>
        public bool CanCreateEphemeralKey(string securityPolicyUri)
        {
            // No pre-check; a failing switch is reported as a rejected policy.
            return true;
        }

        /// <inheritdoc/>
        public bool TryGetRegistration(SessionManager manager, out bool registered)
        {
            registered = false;
            return false;
        }

        /// <inheritdoc/>
        public ByteString ServerNonceData => default;

        /// <inheritdoc/>
        public ValueTask LoadMirroredContinuationPointsAsync(NodeId sessionId, CancellationToken cancellationToken)
        {
            // a custom store has no mirrored continuation points to load.
            return default;
        }

        private sealed record Epoch(
            IUserIdentityTokenHandler IdentityToken,
            IUserIdentity Identity,
            IUserIdentity EffectiveIdentity,
            long Generation,
            string? ClientApplicationUri,
            NotificationAuthorization Authorization);

        private readonly ISession m_session;
        private Epoch? m_epoch;
        private int m_closeClaim;
    }
}
