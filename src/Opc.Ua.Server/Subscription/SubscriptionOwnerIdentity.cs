// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The identity of the client that owns a subscription. It outlives the session, so an
    /// abandoned or restored subscription is only transferred to the same user.
    /// </summary>
    /// <remarks>
    /// Has no lock of its own: the identity is updated under the lock of the subscription,
    /// together with the session that owns it.
    /// </remarks>
    internal sealed class SubscriptionOwnerIdentity
    {
        /// <summary>
        /// Records the identity of the session that creates a subscription.
        /// </summary>
        public SubscriptionOwnerIdentity(ISession session)
        {
            Update(session);
        }

        /// <summary>
        /// Restores the identity of the owner of a stored subscription.
        /// </summary>
        public SubscriptionOwnerIdentity(IStoredSubscription storedSubscription)
        {
            // UserIdentityToken is null for anonymous sessions; the owner is then an
            // anonymous identity, so EffectiveIdentity is never null before a Session
            // reclaims the subscription (TransferSubscriptions checks its token type).
            SavedIdentity = storedSubscription.UserIdentityToken != null
                ? new UserIdentity(storedSubscription.UserIdentityToken)
                : new UserIdentity();
            m_userTokenType = SavedIdentity.TokenType;
            ClientApplicationUri = (storedSubscription as IStoredSubscriptionState)?.OwnerClientApplicationUri;
            if (storedSubscription.UserIdentityToken != null)
            {
                ClientUserIdResolver.TryResolveContinuityKey(
                    SavedIdentity.TokenHandler,
                    SavedIdentity,
                    out m_clientUserId);
            }
        }

        /// <summary>
        /// The effective identity of the last owner while no session owns the subscription.
        /// </summary>
        public IUserIdentity? SavedIdentity { get; private set; }

        /// <summary>
        /// The ApplicationUri of the client of the last recorded owner.
        /// </summary>
        public string? ClientApplicationUri { get; private set; }

        /// <summary>
        /// Records the identity of the session that owns the subscription.
        /// </summary>
        public void Update(ISession session)
        {
            m_userTokenType = session.IdentityToken.TokenType;
            ClientUserIdResolver.TryResolveContinuityKey(
                session.IdentityToken,
                session.Identity,
                out m_clientUserId);
            ClientApplicationUri = session.ClientApplicationUri;
        }

        /// <summary>
        /// Keeps the identity of the owner whose session closes.
        /// </summary>
        public void Save(ISession closingSession)
        {
            SavedIdentity = closingSession.EffectiveIdentity;
            Update(closingSession);
        }

        /// <summary>
        /// Whether a subscription may be transferred to a session: both belong to the same
        /// user, or to the same client application when both are anonymous.
        /// </summary>
        /// <param name="ownerSession">The owner, or <c>null</c> to compare with the recorded identity.</param>
        /// <param name="targetSession">The session that asks for the subscription.</param>
        public bool IsTransferCompatible(ISession? ownerSession, ISession targetSession)
        {
            UserTokenType ownerTokenType = ownerSession?.IdentityToken.TokenType ?? m_userTokenType;
            UserTokenType targetTokenType = targetSession.IdentityToken.TokenType;
            if (ownerTokenType == UserTokenType.Anonymous ||
                targetTokenType == UserTokenType.Anonymous)
            {
                string? ownerApplicationUri = ownerSession?.ClientApplicationUri ?? ClientApplicationUri;
                return ownerTokenType == UserTokenType.Anonymous &&
                    targetTokenType == UserTokenType.Anonymous &&
                    !string.IsNullOrEmpty(ownerApplicationUri) &&
                    string.Equals(
                        ownerApplicationUri,
                        targetSession.ClientApplicationUri,
                        StringComparison.Ordinal);
            }

            string? ownerClientUserId;
            if (ownerSession == null)
            {
                ownerClientUserId = m_clientUserId;
            }
            else if (!ClientUserIdResolver.TryResolveContinuityKey(
                ownerSession.IdentityToken,
                ownerSession.Identity,
                out ownerClientUserId))
            {
                return false;
            }

            return ownerClientUserId != null &&
                ClientUserIdResolver.TryResolveContinuityKey(
                    targetSession.IdentityToken,
                    targetSession.Identity,
                    out string? targetClientUserId) &&
                targetClientUserId != null &&
                string.Equals(ownerClientUserId, targetClientUserId, StringComparison.Ordinal);
        }

        private UserTokenType m_userTokenType;
        private string? m_clientUserId;
    }
}
