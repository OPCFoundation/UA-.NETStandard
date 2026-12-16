// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Opc.Ua.Bindings.WebApi;
using Opc.Ua.Bindings.WebApi.Authentication;

namespace Opc.Ua.Bindings.Https.WebApi.Tests.Authentication
{
    /// <summary>
    /// Regression tests for the WSS
    /// <c>opcua+openapi+&lt;accesstoken&gt;</c> bearer-token validation
    /// helper installed by
    /// <see cref="WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync"/>.
    /// The server must validate the bearer token presented in the
    /// sub-protocol name (JWT signature / issuer / audience / expiry
    /// checks) before accepting the WebSocket upgrade. Accepting
    /// without validation would be a silent auth bypass (CWE-287).
    /// </summary>
    [TestFixture]
    [Category("WebApiAuthentication")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class WssBearerTokenValidationTests
    {
        private const string TestIssuer = "https://test-issuer.example";
        private const string TestAudience = "test-audience";

        /// <summary>
        /// 64-byte (512-bit) HMAC key — well above the minimum 256-bit
        /// requirement that recent Microsoft.IdentityModel releases enforce
        /// for HmacSha256-signed JWTs.
        /// </summary>
        private static readonly byte[] s_signingKeyBytes = GenerateKey(64);

        private static byte[] GenerateKey(int size)
        {
            byte[] bytes = new byte[size];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            return bytes;
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsFalseWhenNoBearerSchemeRegisteredAsync()
        {
            // Anonymous-only registration → no JwtBearer scheme to delegate to.
            var services = new ServiceCollection();
            services.AddOpcUa().AddWebApiAnonymousAuth();
            services.AddAuthentication();

            using ServiceProvider serviceProvider = services.BuildServiceProvider();
            HttpContext context = CreateContext(serviceProvider, accessToken: "any.token.value");

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, "any.token.value")
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "Without a registered OpcUaWebApi.Bearer scheme, the WSS bearer-prefix " +
                "upgrade must be rejected — the server has no way to validate the credential.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsFalseForEmptyTokenAsync()
        {
            using ServiceProvider serviceProvider = BuildServiceProviderWithBearerAuth();
            HttpContext context = CreateContext(serviceProvider, accessToken: string.Empty);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, string.Empty)
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "An empty access-token must never authenticate.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsFalseForBogusTokenAsync()
        {
            using ServiceProvider serviceProvider = BuildServiceProviderWithBearerAuth();
            HttpContext context = CreateContext(serviceProvider, accessToken: "not.a.jwt");

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, "not.a.jwt")
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "A malformed bearer token must be rejected — silent acceptance " +
                "was the original vulnerability.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsFalseForWrongSigningKeyAsync()
        {
            using ServiceProvider serviceProvider = BuildServiceProviderWithBearerAuth();
            // Token signed with a different key (same length, different bytes) — must be rejected.
            byte[] attackerKey = GenerateKey(64);
            string forgedToken = CreateJwt(attackerKey, TestIssuer, TestAudience, "alice");

            HttpContext context = CreateContext(serviceProvider, accessToken: forgedToken);
            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, forgedToken)
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "JWT signed with a wrong key must fail signature validation.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsFalseForExpiredTokenAsync()
        {
            using ServiceProvider serviceProvider = BuildServiceProviderWithBearerAuth();
            string expiredToken = CreateJwt(
                s_signingKeyBytes,
                TestIssuer,
                TestAudience,
                "alice",
                expiresAt: DateTime.UtcNow.AddHours(-1));

            HttpContext context = CreateContext(serviceProvider, accessToken: expiredToken);
            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, expiredToken)
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "Expired JWTs must fail expiry validation.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsTrueAndPublishesPrincipalForValidTokenAsync()
        {
            using ServiceProvider serviceProvider = BuildServiceProviderWithBearerAuth();
            string validToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");

            HttpContext context = CreateContext(serviceProvider, accessToken: validToken);
            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, validToken)
                .ConfigureAwait(false);

            Assert.That(ok, Is.True,
                "A well-formed, signed, non-expired JWT issued by the configured " +
                "issuer/audience must authenticate.");
            Assert.That(context.User.Identity?.IsAuthenticated, Is.True,
                "On success the resolved ClaimsPrincipal must be published on " +
                "HttpContext.User so the upstream-identity plumbing can route it.");
            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);
            Assert.That(subClaim?.Value, Is.EqualTo("alice"),
                "The sub claim from the validated JWT must appear on the principal.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncRejectsWrongIssuerAsync()
        {
            using ServiceProvider serviceProvider = BuildServiceProviderWithBearerAuth();
            // Token issued by a different IdP — must be rejected even if signed correctly.
            string wrongIssuerToken = CreateJwt(
                s_signingKeyBytes,
                issuer: "https://attacker.example",
                TestAudience,
                "alice");

            HttpContext context = CreateContext(serviceProvider, accessToken: wrongIssuerToken);
            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, wrongIssuerToken)
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "A JWT with an issuer the server does not trust must be rejected.");
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncRejectsForgedSubProtocolTokenWhenAuthorizationHeaderWasCachedAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth();
            using IServiceScope requestScope = rootProvider.CreateScope();
            string validHeaderToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            const string forgedSubProtocolToken = "forged.or.expired.token";

            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: forgedSubProtocolToken);
            string originalHeader = $"Bearer {validHeaderToken}";
            context.Request.Headers.Authorization = originalHeader;

            // Simulate UseAuthentication() caching AuthenticateResult.Success for the header token.
            IAuthenticationService authService = requestScope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticateResult preAuth = await authService
                .AuthenticateAsync(context, WebApiAuthSchemes.Default)
                .ConfigureAwait(false);
            Assert.That(preAuth.Succeeded, Is.True);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, forgedSubProtocolToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False,
                    "A forged sub-protocol token must not be accepted via a cached Authorization header result.");
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo(originalHeader),
                    "Failed validation must not overwrite the original Authorization header.");
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncAuthenticatesSubProtocolTokenWhenDifferentHeaderTokenWasCachedAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth();
            using IServiceScope requestScope = rootProvider.CreateScope();
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");

            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);
            context.Request.Headers.Authorization = $"Bearer {headerToken}";

            // Simulate UseAuthentication() caching alice's principal on the request.
            IAuthenticationService authService = requestScope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticateResult preAuth = await authService
                .AuthenticateAsync(context, WebApiAuthSchemes.Default)
                .ConfigureAwait(false);
            Assert.That(preAuth.Succeeded, Is.True);
            context.User = preAuth.Principal!;

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            var identityProvider = new JwtClaimSessionlessIdentityProvider(
                new JwtClaimSessionlessIdentityProviderOptions
                {
                    SubjectClaim = ClaimTypes.NameIdentifier
                });
            IUserIdentity? resolvedIdentity = identityProvider.Resolve(context);
            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(subClaim?.Value, Is.EqualTo("bob"),
                    "Validated sub-protocol principal must replace the previously cached header principal.");
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {subProtocolToken}"));
                Assert.That(resolvedIdentity, Is.Not.Null);
                Assert.That(resolvedIdentity!.TokenType, Is.EqualTo(UserTokenType.IssuedToken));
                Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(resolvedIdentity), Is.EqualTo("bob"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncSucceedsAndPopulatesIdentityAfterPriorBearerNoResultWasCachedAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth();
            using IServiceScope requestScope = rootProvider.CreateScope();
            string validToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");

            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: validToken);

            // Simulate UseAuthentication() running Bearer before the sub-protocol validator.
            IAuthenticationService authService = requestScope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticateResult preAuth = await authService
                .AuthenticateAsync(context, WebApiAuthSchemes.Bearer)
                .ConfigureAwait(false);
            Assert.That(preAuth.None, Is.True);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, validToken)
                .ConfigureAwait(false);

            var identityProvider = new JwtClaimSessionlessIdentityProvider(
                new JwtClaimSessionlessIdentityProviderOptions
                {
                    SubjectClaim = ClaimTypes.NameIdentifier
                });
            IUserIdentity? resolvedIdentity = identityProvider.Resolve(context);
            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True,
                    "A valid sub-protocol token must authenticate even after UseAuthentication() cached NoResult.");
                Assert.That(subClaim?.Value, Is.EqualTo("bob"));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {validToken}"),
                    "Validated Bearer header must be published for downstream identity providers.");
                Assert.That(resolvedIdentity, Is.Not.Null);
                Assert.That(resolvedIdentity!.TokenType, Is.EqualTo(UserTokenType.IssuedToken));
                Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(resolvedIdentity), Is.EqualTo("bob"));
            });
        }

        private static ServiceProvider BuildServiceProviderWithBearerAuth()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOpcUa().AddWebApiBearerAuth(o =>
            {
                o.RequireHttpsMetadata = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = TestIssuer,
                    ValidateAudience = true,
                    ValidAudience = TestAudience,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(s_signingKeyBytes)
                };
            });
            return services.BuildServiceProvider();
        }

        private static HttpContext CreateContext(IServiceProvider services, string accessToken)
        {
            HttpContext context = new DefaultHttpContext
            {
                RequestServices = services
            };
            // The validator sets the Authorization header itself; here
            // we only seed RequestServices for ASP.NET Core auth resolution.
            _ = accessToken; // signature parity with caller
            return context;
        }

        private static string CreateJwt(
            byte[] signingKey,
            string issuer,
            string audience,
            string subject,
            DateTime? expiresAt = null)
        {
            var securityKey = new SymmetricSecurityKey(signingKey);
            // Use the JWT-style algorithm identifier "HS256" rather than the
            // XML-signature URI that the legacy System.IdentityModel.Tokens
            // SecurityAlgorithms constants resolve to.
            var credentials = new SigningCredentials(
                securityKey,
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
            DateTime now = DateTime.UtcNow;
            DateTime expires = expiresAt ?? now.AddMinutes(5);
            // notBefore must precede expires; anchor it 1 minute before
            // expires (for expired-token tests) or 1 minute before now
            // (whichever is earlier) so the lifetime spans the present.
            DateTime notBefore = expires < now ? expires.AddMinutes(-1) : now.AddMinutes(-1);
            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims:
                [
                    new Claim(JwtRegisteredClaimNames.Sub, subject),
                    new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
                ],
                notBefore: notBefore,
                expires: expires,
                signingCredentials: credentials);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
