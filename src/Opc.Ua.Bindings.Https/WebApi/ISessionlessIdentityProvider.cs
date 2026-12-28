// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Opc.Ua;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Maps the ASP.NET Core authentication result on the inbound
    /// <see cref="HttpContext"/> to an OPC UA <see cref="IUserIdentity"/>
    /// that flows into the dispatcher through
    /// <see cref="WebApiInvocationContext.Identity"/>. Sessionless REST
    /// services use this identity for role-based access; session
    /// services attach it to the
    /// <see cref="RequestHeader.AuthenticationToken"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implementations are pure mappings — they do not perform
    /// authentication themselves. The ASP.NET Core authentication
    /// middleware (JwtBearer / Basic / mutual-TLS / etc.) populates
    /// <see cref="HttpContext.User"/> upstream; this provider's job is
    /// to translate the resulting <see cref="ClaimsPrincipal"/> into
    /// the OPC UA identity model. Returning <c>null</c> from
    /// <see cref="Resolve(HttpContext)"/> is equivalent to
    /// <see cref="UserIdentity()"/> (anonymous) — callers may either
    /// route on that distinction or treat <c>null</c> identities as
    /// anonymous.
    /// </para>
    /// </remarks>
    public interface ISessionlessIdentityProvider
    {
        /// <summary>
        /// Returns the OPC UA identity for the supplied
        /// <paramref name="context"/>, or <c>null</c> to fall back to
        /// the controller's <see cref="UserIdentity()"/> default.
        /// </summary>
        /// <param name="context">The inbound HTTP context.</param>
        /// <returns>The mapped identity, or <c>null</c> for anonymous.</returns>
        IUserIdentity? Resolve(HttpContext context);
    }

    /// <summary>
    /// Maps a validated WSS companion token to its default OPC UA identity.
    /// Other requests remain anonymous unless an identity provider is configured.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Earlier versions of this provider materialized a
    /// <see cref="UserNameIdentityToken"/> with an empty password when
    /// <see cref="HttpContext.User"/> was authenticated. If the server's
    /// <c>IUserTokenAuthenticator</c> trusted the username without
    /// re-verifying the password (the documented expectation for
    /// upstream-authenticated bindings), any authenticated principal
    /// could impersonate any user. The fallback is removed; callers
    /// that need richer mappings for other transports must register a
    /// provider, such as <see cref="JwtClaimSessionlessIdentityProvider"/>
    /// for HTTPS bearer authentication.
    /// </para>
    /// </remarks>
    public sealed class DefaultSessionlessIdentityProvider : ISessionlessIdentityProvider
    {
        private static readonly JwtClaimSessionlessIdentityProvider s_wssBearerMapper = new();

        /// <summary>
        /// The default stateless mapper.
        /// </summary>
        internal static DefaultSessionlessIdentityProvider Instance { get; } = new();

        /// <inheritdoc/>
        public IUserIdentity? Resolve(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            return context.Features.Get<ValidatedWssBearerToken>() != null
                ? s_wssBearerMapper.Resolve(context)
                : null;
        }
    }

    /// <summary>
    /// Marks a request whose published bearer identity came from a validated WSS offer.
    /// </summary>
    /// <param name="ExpiresAt">The earliest verified credential expiry, when known.</param>
    internal sealed record ValidatedWssBearerToken(DateTimeOffset? ExpiresAt)
    {
        /// <summary>
        /// Runs accepted callbacks and publishes their headers only while the credential is valid.
        /// </summary>
        internal Func<Func<bool>, Task<bool>>? TryPublishHeadersAsync { get; init; }

        /// <summary>
        /// Runs at the end of the host's OnStarting callbacks, just before committing the upgrade.
        /// </summary>
        internal Action? BeforeCommit { get; set; }

        /// <summary>
        /// Restores the original middleware state on rejection or after the WebSocket closes.
        /// </summary>
        internal Action? RestoreRequest { get; set; }
    }
}
#endif
