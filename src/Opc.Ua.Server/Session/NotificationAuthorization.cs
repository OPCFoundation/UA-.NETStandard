// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Identifies one authorization epoch for notifications, independently of Session object identity.
    /// </summary>
    internal sealed class NotificationAuthorization
    {
        /// <summary>
        /// Captures the authenticated principal and a detached set of its effective grants.
        /// </summary>
        internal NotificationAuthorization(
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity,
            string? clientApplicationUri)
        {
            m_tokenType = identityToken.TokenType;
            m_clientApplicationUri = clientApplicationUri;
            m_hasPrincipal = ClientUserIdResolver.TryResolveContinuityKey(
                identityToken, identity, out m_principal);
            m_roles = [.. effectiveIdentity.GrantedRoleIds];
            while (effectiveIdentity is RoleBasedIdentity roleBasedIdentity)
            {
                effectiveIdentity = roleBasedIdentity.InnerIdentity;
            }
            m_effectiveIdentity = effectiveIdentity;
            if (effectiveIdentity.TokenHandler != null)
            {
                m_hasEffectivePrincipal = ClientUserIdResolver.TryResolveContinuityKey(
                    effectiveIdentity.TokenHandler, effectiveIdentity, out m_effectivePrincipal);
            }
        }

        /// <summary>
        /// Whether the effective identity still has exactly the grants this epoch started with.
        /// </summary>
        internal bool HasGrantsOf(IUserIdentity effectiveIdentity)
        {
            // Allocation free: role lists are short, so the reverse check scans.
            ArrayOf<NodeId> roles = effectiveIdentity.GrantedRoleIds;
            foreach (NodeId role in roles)
            {
                if (!m_roles.Contains(role))
                {
                    return false;
                }
            }
            foreach (NodeId granted in m_roles)
            {
                bool found = false;
                foreach (NodeId role in roles)
                {
                    if (role == granted)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Determines whether reactivation or a legitimate transfer preserves the principal and grants.
        /// </summary>
        internal bool IsEquivalentTo(NotificationAuthorization other, bool sameSession = false)
        {
            bool samePrincipal = m_tokenType == UserTokenType.Anonymous
                ? sameSession ||
                    (!string.IsNullOrEmpty(m_clientApplicationUri) &&
                        string.Equals(m_clientApplicationUri, other.m_clientApplicationUri, StringComparison.Ordinal))
                : m_hasPrincipal && other.m_hasPrincipal &&
                    string.Equals(m_principal, other.m_principal, StringComparison.Ordinal);
            return m_tokenType == other.m_tokenType &&
                samePrincipal &&
                ((m_hasEffectivePrincipal && other.m_hasEffectivePrincipal &&
                    string.Equals(m_effectivePrincipal, other.m_effectivePrincipal, StringComparison.Ordinal)) ||
                    (!m_hasEffectivePrincipal && !other.m_hasEffectivePrincipal &&
                    (m_tokenType == UserTokenType.Anonymous ||
                        m_effectiveIdentity.Equals(other.m_effectiveIdentity)))) &&
                (sameSession
                    ? m_roles.SetEquals(other.m_roles)
                    : m_roles.IsSubsetOf(other.m_roles));
        }

        /// <summary>
        /// Captures the current epoch of the session.
        /// </summary>
        internal static NotificationAuthorization? Capture(ISession? session)
        {
            return session == null ? null : SessionRuntime.Of(session).NotificationAuthorization;
        }

        /// <summary>
        /// Checks provenance at the final admission boundary, failing closed while grants are stale.
        /// </summary>
        internal static bool IsCurrent(ISession? session, NotificationAuthorization? authorization)
        {
            if (session == null)
            {
                return authorization == null;
            }
            return !session.IsIdentityStale &&
                SessionRuntime.Of(session).IsNotificationAuthorizationCurrent(authorization);
        }

        /// <summary>The authenticated token type.</summary>
        private readonly UserTokenType m_tokenType;

        /// <summary>The client application identity required for anonymous transfer continuity.</summary>
        private readonly string? m_clientApplicationUri;

        /// <summary>Whether the authenticated principal has a trustworthy continuity key.</summary>
        private readonly bool m_hasPrincipal;

        /// <summary>The token-specific principal continuity key.</summary>
        private readonly string? m_principal;

        /// <summary>The unwrapped effective identity, including application-specific identity equality.</summary>
        private readonly IUserIdentity m_effectiveIdentity;

        /// <summary>Whether the application-mapped identity has a stable principal key.</summary>
        private readonly bool m_hasEffectivePrincipal;

        /// <summary>The application-mapped principal key, independent of renewed token bytes.</summary>
        private readonly string? m_effectivePrincipal;

        /// <summary>The effective grants at the start of this epoch.</summary>
        private readonly HashSet<NodeId> m_roles;
    }
}
