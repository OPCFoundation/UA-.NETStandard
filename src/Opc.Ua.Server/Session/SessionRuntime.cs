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
    /// <item>an epoch that changes when <see cref="Session"/>'s would (a new principal, an activation
    /// with other grants, or a role invalidation through the runtime), and also when the principal or
    /// the grants change in place;</item>
    /// <item>credential expiry from <see cref="Opc.Ua.Identity.IIdentityExpiration"/> of the current identity,
    /// checked when a request is admitted and again before a waiting Publish delivers;</item>
    /// <item>rejected-request counters through <see cref="ISession.UpdateDiagnostics"/>;</item>
    /// <item>a close claim on the adapter;</item>
    /// <item>role-generation checks around <see cref="ISession.Activate"/>.</item>
    /// </list>
    /// What the public contract cannot express stays weaker, and is the reason the stock
    /// <see cref="SessionManager"/> creates <see cref="Session"/> objects: an identity commit
    /// of a custom session is not excluded from notification operations (its activation does
    /// not take the runtime's lock; a notification check that runs during the commit sees
    /// either the old or the new identity), and EphemeralKey use is not tracked, so every
    /// response carries a new key.
    /// </remarks>
    internal sealed class ForeignSessionRuntime : ISessionRuntime
    {
        public ForeignSessionRuntime(ISession session)
        {
            m_session = session;
        }

        /// <inheritdoc/>
        public NotificationAuthorization? NotificationAuthorization => Sample().Authorization;

        /// <summary>
        /// Samples the identity of the session once and returns it with its epoch.
        /// </summary>
        /// <remarks>
        /// A custom session can change its identity, its principal or its grants in place, so
        /// every sample builds the full principal-and-grants snapshot (as the runtime did before
        /// the epoch was cached) and keeps the current epoch only when the snapshot is
        /// equivalent for this session: same principal, exactly the same grants, same
        /// application. A role invalidation advances <see cref="m_invalidation"/> when it
        /// starts, and an epoch of an older invalidation is never reused. While any
        /// invalidation runs (<see cref="m_activeInvalidations"/>), also several overlapping
        /// ones, a sample is neither cached nor current. The generation is read before the
        /// count, so a sample that finds no invalidation running either follows every stale
        /// mark up to that generation or carries a generation that is already retired. The
        /// cache is read before the session, so a reader that sampled an older identity loses
        /// the compare-exchange and samples again.
        /// </remarks>
        private IdentitySample Sample()
        {
            while (true)
            {
                Epoch? current = Volatile.Read(ref m_epoch);
                long invalidation = Volatile.Read(ref m_invalidation);
                bool invalidating = Volatile.Read(ref m_activeInvalidations) != 0;
                IUserIdentityTokenHandler? identityToken = m_session.IdentityToken;
                IUserIdentity? identity = m_session.Identity;
                IUserIdentity? sessionEffectiveIdentity = m_session.EffectiveIdentity;
                if (identityToken == null || identity == null)
                {
                    return new IdentitySample(sessionEffectiveIdentity!, null, null, null);
                }
                IUserIdentity effectiveIdentity = sessionEffectiveIdentity ?? identity;
                string? clientApplicationUri = m_session.ClientApplicationUri;
                var authorization = new NotificationAuthorization(
                    identityToken, identity, effectiveIdentity, clientApplicationUri);
                if (invalidating)
                {
                    // An invalidation is in progress: the sample may still show the old roles,
                    // so it is not cached and its epoch is never current.
                    return new IdentitySample(effectiveIdentity, authorization, identityToken, identity);
                }
                if (current != null &&
                    current.Invalidation == invalidation &&
                    string.Equals(current.ClientApplicationUri, clientApplicationUri, StringComparison.Ordinal) &&
                    current.Authorization.IsEquivalentTo(authorization, sameSession: true))
                {
                    return new IdentitySample(effectiveIdentity, current.Authorization, identityToken, identity);
                }
                var next = new Epoch(invalidation, clientApplicationUri, authorization);
                if (ReferenceEquals(Interlocked.CompareExchange(ref m_epoch, next, current), current))
                {
                    return new IdentitySample(effectiveIdentity, authorization, identityToken, identity);
                }
            }
        }

        /// <inheritdoc/>
        public (IUserIdentity Identity, NotificationAuthorization? Authorization, string? ClientUserId)
            CaptureNotificationContext()
        {
            // One sample, so the identity, its epoch and its ClientUserId belong together.
            IdentitySample sample = Sample();
            string? clientUserId = null;
            if (sample.IdentityToken != null && sample.Identity != null)
            {
                ClientUserIdResolver.TryResolve(sample.IdentityToken, sample.Identity, out clientUserId);
            }
            return (sample.EffectiveIdentity, sample.Authorization, clientUserId);
        }

        /// <inheritdoc/>
        public bool IsNotificationAuthorizationCurrent(NotificationAuthorization? authorization)
        {
            // A session without an identity token has no grants a later activation could revoke.
            // Fails closed while a stale mark after a committed activation could not be applied.
            return Volatile.Read(ref m_staleMarkFailed) == 0 &&
                ReferenceEquals(authorization, NotificationAuthorization);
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
            if (!Session.IsCredentialCheckExempt(requestType) && HaveCredentialsExpired(timeProvider))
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
            long invalidation = Volatile.Read(ref m_invalidation);
            bool overlapping = Volatile.Read(ref m_activeInvalidations) != 0;
            bool rolesChanged = expectedIdentityGeneration != m_session.CaptureIdentityRefreshSnapshot().Generation;
            bool contextChanged = m_session.Activate(
                context, identityToken, identity, effectiveIdentity, localeIds, serverNonce);
            // A role invalidation that ran during the activation, or had started before it and
            // was still running, may have been cleared by its commit: invalidate again, so the
            // identity is re-evaluated under the new roles.
            if (rolesChanged ||
                overlapping ||
                Volatile.Read(ref m_activeInvalidations) != 0 ||
                Volatile.Read(ref m_invalidation) != invalidation)
            {
                try
                {
                    InvalidateIdentity();
                }
                catch (Exception)
                {
                    // The activation has committed and owns the new nonce, so it must not fail;
                    // notifications fail closed until a later invalidation succeeds.
                }
            }
            else
            {
                // Advance the epoch now: a later activation that restores the previous grants
                // must not bring back the epoch from before this one.
                try
                {
                    _ = Sample();
                }
                catch (Exception)
                {
                    // The activation has committed and owns the new nonce, so it must not fail
                    // here. Retire the old epoch instead; the next sample builds a new one.
                    Interlocked.Increment(ref m_invalidation);
                }
            }
            return contextChanged;
        }

        /// <inheritdoc/>
        public void InvalidateIdentity()
        {
            // Counted as running before the generation advances: from then on no reader reuses
            // an epoch of the old roles or caches one it sampled before every running
            // invalidation has marked the identity stale (role events can overlap, since the
            // role manager raises them outside its lock), also when the identity is refreshed
            // with the same grants before the next check.
            Interlocked.Increment(ref m_activeInvalidations);
            Interlocked.Increment(ref m_invalidation);
            try
            {
                m_session.MarkIdentityStale();
                Volatile.Write(ref m_staleMarkFailed, 0);
            }
            catch
            {
                Volatile.Write(ref m_staleMarkFailed, 1);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref m_activeInvalidations);
            }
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
            long Invalidation,
            string? ClientApplicationUri,
            NotificationAuthorization Authorization);

        private readonly record struct IdentitySample(
            IUserIdentity EffectiveIdentity,
            NotificationAuthorization? Authorization,
            IUserIdentityTokenHandler? IdentityToken,
            IUserIdentity? Identity);

        private readonly ISession m_session;
        private Epoch? m_epoch;
        private long m_invalidation;
        private int m_activeInvalidations;
        private int m_staleMarkFailed;
        private int m_closeClaim;
    }
}
