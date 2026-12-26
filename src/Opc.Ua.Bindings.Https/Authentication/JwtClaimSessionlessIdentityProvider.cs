// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Opc.Ua.Identity;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Options for <see cref="JwtClaimSessionlessIdentityProvider"/>.
    /// </summary>
    /// <remarks>
    /// All claim names default to the standard OAuth 2.0 / OpenID Connect
    /// JWT claim names (RFC 7519 + RFC 8693 for <c>scope</c>). Callers
    /// that need to project non-standard claims can override the names
    /// or supply a custom <see cref="TransformIdentity"/> hook.
    /// </remarks>
    public sealed class JwtClaimSessionlessIdentityProviderOptions
    {
        /// <summary>
        /// Name of the claim that supplies the subject identifier.
        /// Defaults to <c>"sub"</c> (RFC 7519 §4.1.2). For a validated WSS
        /// bearer offer the default also accepts the mapped <see cref="ClaimTypes.NameIdentifier"/>.
        /// </summary>
        public string SubjectClaim { get; set; } = "sub";

        /// <summary>
        /// Name of the claim that carries OAuth 2.0 scopes. Defaults to
        /// <c>"scope"</c> (RFC 8693). The claim value is expected to be
        /// a space-separated list of scope tokens; the provider splits
        /// it into individual entries surfaced via
        /// <c>JwtClaimSessionlessIdentityProvider.GetScopes</c>.
        /// </summary>
        public string ScopeClaim { get; set; } = "scope";

        /// <summary>
        /// Name of the claim that carries the role memberships.
        /// Defaults to <c>"roles"</c>. Recognises both repeated claim
        /// instances and a single comma-separated value. Validated WSS
        /// offers use each claim as one exact role identifier for authorization.
        /// </summary>
        public string RolesClaim { get; set; } = "roles";

        /// <summary>
        /// When <c>true</c>, returns an explicit anonymous
        /// <see cref="UserIdentity"/> for unauthenticated requests
        /// instead of <c>null</c>. The two are equivalent at the
        /// dispatcher boundary but the explicit form helps downstream
        /// audit logging distinguish "no identity supplied" from
        /// "anonymous identity supplied".
        /// </summary>
        public bool ReturnAnonymousForUnauthenticated { get; set; }

        /// <summary>
        /// Optional transform applied to the projected
        /// <see cref="UserIdentity"/> before it is returned. Useful for
        /// callers that want to attach diagnostic <c>AdditionalParameters</c>
        /// or remap the projection without subclassing the provider.
        /// </summary>
        public Func<HttpContext, ClaimsPrincipal, IUserIdentity, IUserIdentity>? TransformIdentity { get; set; }
    }

    /// <summary>
    /// <see cref="ISessionlessIdentityProvider"/> that projects JWT
    /// principals (populated upstream by
    /// <c>Microsoft.AspNetCore.Authentication.JwtBearer</c>) into OPC UA
    /// <see cref="UserIdentity"/> objects carrying the original bearer
    /// token as an <see cref="Profiles.JwtUserToken"/> issued-token
    /// payload.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The upstream bearer middleware validates the JWT. For validated WSS
    /// offers the projected identity implements <see cref="IIdentityClaims"/>
    /// so the server's session-less role mapper can evaluate role and group criteria.
    /// </para>
    /// <para>
    /// The original raw bearer token is recovered from the inbound
    /// <c>Authorization: Bearer …</c> request header and passed to
    /// <see cref="UserIdentity(ReadOnlySpan{byte}, string, ISecurityPolicyRegistry)"/> so the
    /// server-side dispatcher can re-introduce the JWT into the
    /// <see cref="RequestHeader.AuthenticationToken"/> chain if it
    /// needs to. The <see cref="GetScopes(IUserIdentity)"/> /
    /// <see cref="GetRoles(IUserIdentity)"/> helpers parse the projected
    /// claims for downstream consumers.
    /// </para>
    /// </remarks>
    public sealed class JwtClaimSessionlessIdentityProvider : ISessionlessIdentityProvider
    {
        private const string ScopeSeparator = " ";
        private static readonly char[] s_roleSeparators = [',', ';', ' '];

        /// <summary>
        /// Diagnostic context keys used to stash the projected scopes /
        /// roles / subject on the returned UserIdentity. Surfaced via the
        /// static GetScopes/GetRoles/GetSubject helpers so downstream code
        /// doesn't need to know the storage shape.
        /// </summary>
        internal const string SubjectKey = "JwtSubject";
        internal const string ScopesKey = "JwtScopes";
        internal const string RolesKey = "JwtRoles";

        private readonly JwtClaimSessionlessIdentityProviderOptions m_options;

        /// <summary>
        /// Initializes a new provider with default claim names
        /// (<c>"sub"</c> / <c>"scope"</c> / <c>"roles"</c>).
        /// </summary>
        public JwtClaimSessionlessIdentityProvider()
            : this(new JwtClaimSessionlessIdentityProviderOptions())
        {
        }

        /// <summary>
        /// Initializes a new provider with the supplied options.
        /// </summary>
        /// <param name="options">Configuration.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="options"/> is <c>null</c>.
        /// </exception>
        public JwtClaimSessionlessIdentityProvider(JwtClaimSessionlessIdentityProviderOptions options)
        {
            m_options = options ?? throw new ArgumentNullException(nameof(options));
        }

        /// <inheritdoc/>
        public IUserIdentity? Resolve(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            ValidatedWssBearerToken? bearer = context.Features.Get<ValidatedWssBearerToken>();
            ClaimsPrincipal principal = context.User;
            ClaimsPrincipal source = bearer == null
                ? principal
                : new ClaimsPrincipal(principal.Identities.Where(static identity => identity.IsAuthenticated));
            if (source.Identity is not { IsAuthenticated: true } authenticated)
            {
                return m_options.ReturnAnonymousForUnauthenticated ? new UserIdentity() : null;
            }
            string? authority = bearer == null ? null : GetVerifiedAuthority(source);
            if (bearer != null && authority == null)
            {
                // IIdentityClaims has a single issuer. Never attribute a different identity's
                // role to that issuer when evaluating an issuer-qualified mapping.
                return null;
            }
            string subject = source.FindFirst(m_options.SubjectClaim)?.Value
                ?? (bearer != null &&
                    string.Equals(m_options.SubjectClaim, "sub", StringComparison.Ordinal)
                    ? source.FindFirst(ClaimTypes.NameIdentifier)?.Value
                    : null)
                ?? authenticated.Name
                ?? string.Empty;
            if (bearer != null && string.IsNullOrWhiteSpace(subject))
            {
                // A sessionless identity must be attributable before the server maps its roles.
                return null;
            }

            // Recover the raw JWT from the Authorization: Bearer header.
            // The bearer middleware doesn't store the token on the principal
            // by default, so we re-read it from the request.
            byte[] tokenBytes = ExtractRawBearerTokenBytes(context.Request);

            if (tokenBytes.Length == 0)
            {
                // No raw token recoverable — covers principals synthesised
                // by tests / custom middleware. We never forge a UserName
                // token with an empty password here: a server that trusts
                // the username without re-verifying the password would
                // let any authenticated principal impersonate any user.
                // Return anonymous (or null per options); the upstream
                // subject still flows through
                // SecureChannelContext.UpstreamIdentity so callers that
                // need it can recover it from there.
                return m_options.ReturnAnonymousForUnauthenticated ? new UserIdentity() : null;
            }

            IReadOnlyList<string> scopes = ExtractScopes(source, m_options.ScopeClaim).AsReadOnly();
            IReadOnlyList<string> roles = ExtractRoles(source, m_options.RolesClaim, splitValues: bearer == null)
                .AsReadOnly();
            var issued = new UserIdentity(tokenBytes, Profiles.JwtUserToken);
            IUserIdentity identity = authority == null
                ? issued
                : new WssJwtIdentity(issued, source, authority, subject, roles, bearer?.ExpiresAt);
            ProjectionContext.Attach(identity, subject, scopes, roles);

            if (m_options.TransformIdentity is { } transform)
            {
                identity = transform(context, source, identity)
                    ?? throw new InvalidOperationException(
                        "JwtClaimSessionlessIdentityProviderOptions.TransformIdentity returned null.");
            }
            return identity;
        }

        /// <summary>
        /// Returns the JWT subject claim that this provider projected
        /// onto the supplied identity, or an empty string when the
        /// identity was not produced by
        /// <see cref="JwtClaimSessionlessIdentityProvider"/>.
        /// </summary>
        /// <param name="identity">The identity to inspect.</param>
        public static string GetSubject(IUserIdentity? identity)
        {
            return ProjectionContext.GetSubject(identity);
        }

        /// <summary>
        /// Returns the JWT <c>scope</c> claim entries that this provider
        /// projected onto the supplied identity, or an empty list when
        /// the identity was not produced by
        /// <see cref="JwtClaimSessionlessIdentityProvider"/>.
        /// </summary>
        /// <param name="identity">The identity to inspect.</param>
        public static IReadOnlyList<string> GetScopes(IUserIdentity? identity)
        {
            return ProjectionContext.GetScopes(identity);
        }

        /// <summary>
        /// Returns the JWT <c>roles</c> claim entries that this provider
        /// projected onto the supplied identity, or an empty list when
        /// the identity was not produced by
        /// <see cref="JwtClaimSessionlessIdentityProvider"/>.
        /// </summary>
        /// <param name="identity">The identity to inspect.</param>
        public static IReadOnlyList<string> GetRoles(IUserIdentity? identity)
        {
            return ProjectionContext.GetRoles(identity);
        }

        private string? GetVerifiedAuthority(ClaimsPrincipal principal)
        {
            string? authority = null;
            foreach (ClaimsIdentity identity in principal.Identities)
            {
                foreach (Claim claim in identity.Claims)
                {
                    bool issuerClaim = string.Equals(claim.Type, "iss", StringComparison.OrdinalIgnoreCase);
                    if (issuerClaim && !string.Equals(claim.Value, claim.Issuer, StringComparison.Ordinal))
                    {
                        return null;
                    }
                    if (issuerClaim ||
                        string.Equals(claim.Type, m_options.SubjectClaim, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(claim.Type, ClaimTypes.NameIdentifier, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(claim.Type, identity.NameClaimType, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(claim.Type, m_options.ScopeClaim, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(claim.Type, m_options.RolesClaim, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(claim.Type, "groups", StringComparison.OrdinalIgnoreCase))
                    {
                        // A locally added grant is not an assertion by the token issuer.
                        authority ??= claim.Issuer;
                        if (!string.Equals(claim.Issuer, authority, StringComparison.Ordinal))
                        {
                            return null;
                        }
                    }
                }
            }
            return string.IsNullOrWhiteSpace(authority) || authority == ClaimsIdentity.DefaultIssuer
                ? null
                : authority;
        }

        private static byte[] ExtractRawBearerTokenBytes(HttpRequest request)
        {
            string? authHeader = request.Headers[HeaderNames.Authorization];
            if (string.IsNullOrEmpty(authHeader))
            {
                return [];
            }
            const string prefix = "Bearer ";
            if (!authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }
            string token = authHeader[prefix.Length..].Trim();
            if (token.Length == 0)
            {
                return [];
            }
            return Encoding.UTF8.GetBytes(token);
        }

        private static List<string> ExtractScopes(ClaimsPrincipal principal, string claimName)
        {
            // Scope can appear (a) as a single space-separated claim
            // value (the OAuth 2.0 / RFC 6749 wire shape) or (b) as
            // repeated claim instances (some IdPs split on issue).
            // Accept both shapes.
            var values = new List<string>();
            foreach (Claim claim in principal.FindAll(claimName))
            {
                if (string.IsNullOrEmpty(claim.Value))
                {
                    continue;
                }
                if (claim.Value.Contains(' ', StringComparison.Ordinal))
                {
                    values.AddRange(claim.Value.Split(
                        ScopeSeparator,
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                else
                {
                    values.Add(claim.Value);
                }
            }
            return values;
        }

        private static List<string> ExtractRoles(ClaimsPrincipal principal, string claimName, bool splitValues)
        {
            var values = new List<string>();
            foreach (Claim claim in principal.FindAll(claimName))
            {
                if (string.IsNullOrEmpty(claim.Value))
                {
                    continue;
                }
                if (splitValues && claim.Value.IndexOfAny(s_roleSeparators) >= 0)
                {
                    values.AddRange(claim.Value.Split(
                        s_roleSeparators,
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                else
                {
                    values.Add(claim.Value);
                }
            }
            // Also accept the standard ClaimTypes.Role projection (some
            // JWT middleware maps "roles" claims into ClaimTypes.Role).
            if (!string.Equals(claimName, ClaimTypes.Role, StringComparison.Ordinal))
            {
                foreach (Claim claim in principal.FindAll(ClaimTypes.Role))
                {
                    if (!string.IsNullOrEmpty(claim.Value) && !values.Contains(claim.Value))
                    {
                        values.Add(claim.Value);
                    }
                }
            }
            return values;
        }

        private sealed class WssJwtIdentity : IUserIdentity, IIdentityClaims, IIdentityExpiration
        {
            public WssJwtIdentity(
                UserIdentity issued,
                ClaimsPrincipal principal,
                string authority,
                string subject,
                IReadOnlyList<string> roles,
                DateTimeOffset? expiresAt)
            {
                m_issued = issued;
                Subject = subject;
                Issuer = authority;
                Roles = roles;
                Groups = Array.AsReadOnly(principal.FindAll("groups")
                    .Select(static claim => claim.Value)
                    .Where(static value => !string.IsNullOrEmpty(value))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray());
                ExpiresAt = expiresAt?.UtcDateTime;
                var claims = new Dictionary<string, object?>(StringComparer.Ordinal);
                // The raw claim dictionary cannot represent a different issuer per value.
                foreach (IGrouping<string, Claim> group in principal.Claims
                    .Where(claim => string.Equals(claim.Issuer, authority, StringComparison.Ordinal))
                    .GroupBy(static claim => claim.Type, StringComparer.Ordinal))
                {
                    string[] values = group.Select(static claim => claim.Value).ToArray();
                    claims.Add(group.Key, values.Length == 1 ? values[0] : Array.AsReadOnly(values));
                }
                claims["iss"] = authority;
                claims["sub"] = subject;
                claims["roles"] = Roles;
                claims["groups"] = Groups;
                Claims = new ReadOnlyDictionary<string, object?>(claims);
            }

            public string DisplayName => string.IsNullOrEmpty(Subject) ? m_issued.DisplayName : Subject;
            public string PolicyId => m_issued.PolicyId;
            public UserTokenType TokenType => m_issued.TokenType;
            public XmlQualifiedName IssuedTokenType => m_issued.IssuedTokenType;
            public bool SupportsSignatures => m_issued.SupportsSignatures;
            public IUserIdentityTokenHandler TokenHandler => m_issued.TokenHandler;
            public ArrayOf<NodeId> GrantedRoleIds => [];
            public IReadOnlyDictionary<string, object?> Claims { get; }
            public IReadOnlyList<string> Groups { get; }
            public IReadOnlyList<string> Roles { get; }
            public string? Issuer { get; }
            public string Subject { get; }
            public DateTime? ExpiresAt { get; }

            private readonly UserIdentity m_issued;
        }

        /// <summary>
        /// Conditionally-weak storage mapping IUserIdentity instances to
        /// their projected (subject, scopes, roles) tuples. Surfaced via
        /// the static helpers so downstream code does not need to know
        /// the underlying storage shape.
        /// </summary>
        private static class ProjectionContext
        {
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IUserIdentity, Projection> s_table
                = [];

            public static void Attach(
                IUserIdentity identity,
                string subject,
                IReadOnlyList<string> scopes,
                IReadOnlyList<string> roles)
            {
                s_table.AddOrUpdate(identity, new Projection(subject, scopes, roles));
            }

            public static string GetSubject(IUserIdentity? identity)
            {
                return Find(identity)?.Subject ?? string.Empty;
            }

            public static IReadOnlyList<string> GetScopes(IUserIdentity? identity)
            {
                return Find(identity)?.Scopes ?? [];
            }

            public static IReadOnlyList<string> GetRoles(IUserIdentity? identity)
            {
                return Find(identity)?.Roles ?? [];
            }

            private static Projection? Find(IUserIdentity? identity) =>
                identity != null && s_table.TryGetValue(ClientUserIdRules.Unwrap(identity), out Projection? projection)
                    ? projection
                    : null;

            private sealed record Projection(
                string Subject,
                IReadOnlyList<string> Scopes,
                IReadOnlyList<string> Roles);
        }
    }
}
#endif
