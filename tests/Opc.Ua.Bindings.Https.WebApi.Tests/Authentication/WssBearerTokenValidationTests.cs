// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
        private static readonly string[] s_readerOnlyRoles = ["reader"];
        private static readonly string[] s_nestedSchemes = ["first", "second"];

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
        public async Task ValidateWssBearerTokenAsyncFiltersInjectedAuthenticationServicesDuringAuthorizationAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                        VerifiedOnlyAuthorizationHandler.Unrelated, options => options.ReportedToken = "unrelated");
                    services.AddScoped<IAuthorizationHandler, VerifiedOnlyAuthorizationHandler>();
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(
                            WebApiAuthSchemes.Bearer, VerifiedOnlyAuthorizationHandler.Unrelated)
                            .AddRequirements(new VerifiedOnlyRequirement()).Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.That(ok, Is.True);
            Assert.That(context.User.HasClaim(ClaimTypes.NameIdentifier, "member"), Is.True);
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncNamedSelectorSeesTheOriginalUpgradePrincipalAsync()
        {
            const string tenantPolicy = "TenantPolicy";
            const string tenantJwt = "TenantJwt";
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events: new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        ClaimsPrincipal original = context.HttpContext.User;
                        var identity = (ClaimsIdentity)original.Identity!;
                        identity.RemoveClaim(identity.FindFirst("tenant")!);
                        return Task.CompletedTask;
                    }
                },
                configureServices: services =>
                {
                    services.AddAuthentication()
                        .AddPolicyScheme(tenantPolicy, null, options => options.ForwardDefaultSelector = context =>
                            context.User.HasClaim("tenant", "expected") ? tenantJwt : null)
                        .AddJwtBearer(tenantJwt, ConfigureTestJwtValidation);
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(tenantPolicy).RequireAuthenticatedUser().Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("tenant", "expected")], "mutual-tls"));

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(context.User.HasClaim(ClaimTypes.NameIdentifier, "member"), Is.True);
                Assert.That(context.User.HasClaim("tenant", "expected"), Is.False);
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncReturnsFalseWhenNoBearerSchemeRegisteredAsync()
        {
            // Anonymous-only registration → no JwtBearer scheme to delegate to.
            var services = new ServiceCollection();
            services.AddOpcUa().AddWebApiAnonymousAuth();
            services.AddAuthentication();
            services.AddAuthorization();
            WebApiHttpsStartupContributor.ConfigureIsolatedWssAuthentication(services);

            using ServiceProvider serviceProvider = services.BuildServiceProvider();
            HttpContext context = CreateContext(serviceProvider, accessToken: "any.token.value");

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, "any.token.value")
                .ConfigureAwait(false);

            Assert.That(ok, Is.False,
                "Without a registered OpcUaWebApi.Bearer scheme, the WSS bearer-prefix " +
                "upgrade must be rejected — the server has no way to validate the credential.");
        }

        private sealed class WssItemsClaimsTransformation(IHttpContextAccessor accessor) : IClaimsTransformation
        {
            private bool m_completed;

            public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
            {
                if (!m_completed && accessor.HttpContext is { } context)
                {
                    context.Items["claims-transformation"] = "completed";
                    m_completed = true;
                }
                return Task.FromResult(principal);
            }
        }

        private sealed class VerifiedOnlyRequirement : IAuthorizationRequirement;

        private sealed class VerifiedOnlyAuthorizationHandler(IAuthenticationService authentication) :
            AuthorizationHandler<VerifiedOnlyRequirement>
        {
            public const string Unrelated = "UnrelatedPolicyTicket";

            protected override async Task HandleRequirementAsync(
                AuthorizationHandlerContext context,
                VerifiedOnlyRequirement requirement)
            {
                if (context.Resource is not HttpContext request)
                {
                    return;
                }
                AuthenticateResult result = await authentication.AuthenticateAsync(request, Unrelated)
                    .ConfigureAwait(false);
                AuthenticateResult direct = await request.AuthenticateAsync(Unrelated).ConfigureAwait(false);
                if (!result.Succeeded && !direct.Succeeded)
                {
                    context.Succeed(requirement);
                }
            }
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
            AuthenticateResult published = await context.AuthenticateAsync(WebApiAuthSchemes.Bearer)
                .ConfigureAwait(false);
            string? publishedToken = await context.GetTokenAsync("access_token").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(published.Principal?.HasClaim(ClaimTypes.NameIdentifier, "bob"), Is.True);
                Assert.That(publishedToken, Is.EqualTo(subProtocolToken));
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
            AuthenticateResult published = await context.AuthenticateAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True,
                    "A valid sub-protocol token must authenticate even after UseAuthentication() cached NoResult.");
                Assert.That(published.Principal?.HasClaim(ClaimTypes.NameIdentifier, "bob"), Is.True);
                Assert.That(subClaim?.Value, Is.EqualTo("bob"));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {validToken}"),
                    "Validated Bearer header must be published for downstream identity providers.");
                Assert.That(resolvedIdentity, Is.Not.Null);
                Assert.That(resolvedIdentity!.TokenType, Is.EqualTo(UserTokenType.IssuedToken));
                Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(resolvedIdentity), Is.EqualTo("bob"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncPreservesConnectionAndHeadersForJwtEventsAsync()
        {
            using X509Certificate2 clientCert = CreateSelfSignedClientCertificate();
            string expectedThumbprint = clientCert.Thumbprint;
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");
            bool subProtocolEventInvoked = false;
            string? observedSyncThumbprint = null;
            string? observedAsyncThumbprint = null;
            IPAddress? observedLocalIp = null;
            int observedLocalPort = 0;
            IPAddress? observedRemoteIp = null;
            int observedRemotePort = 0;
            string? observedConnectionId = null;
            string? observedProtocol = null;
            HostString observedHost = default;
            string? observedTenantHeader = null;
            string? observedAuthHeader = null;
            string? observedTraceId = null;
            string? observedCorrelation = null;

            var events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    string? subject = ctx.Principal?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                        ?? ctx.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (subject != "bob")
                    {
                        return;
                    }

                    subProtocolEventInvoked = true;
                    observedSyncThumbprint = ctx.HttpContext.Connection.ClientCertificate?.Thumbprint;
                    observedAsyncThumbprint = (await ctx.HttpContext.Connection
                        .GetClientCertificateAsync()
                        .ConfigureAwait(false))?.Thumbprint;
                    observedLocalIp = ctx.HttpContext.Connection.LocalIpAddress;
                    observedLocalPort = ctx.HttpContext.Connection.LocalPort;
                    observedRemoteIp = ctx.HttpContext.Connection.RemoteIpAddress;
                    observedRemotePort = ctx.HttpContext.Connection.RemotePort;
                    observedConnectionId = ctx.HttpContext.Connection.Id;
                    observedProtocol = ctx.HttpContext.Request.Protocol;
                    observedHost = ctx.HttpContext.Request.Host;
                    observedTenantHeader = ctx.HttpContext.Request.Headers["X-Tenant-Id"].ToString();
                    observedAuthHeader = ctx.HttpContext.Request.Headers.Authorization.ToString();
                    observedTraceId = ctx.HttpContext.TraceIdentifier;
                    observedCorrelation = ctx.HttpContext.Items["correlation"] as string;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);
            context.Request.Protocol = HttpProtocol.Http11;
            context.Request.Host = new HostString("opcua.example", 4843);
            context.Request.Headers.Authorization = $"Bearer {headerToken}";
            context.Request.Headers["X-Tenant-Id"] = "tenant-a";
            context.Connection.Id = "conn-123";
            context.Connection.LocalIpAddress = IPAddress.IPv6Loopback;
            context.Connection.LocalPort = 4843;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.RemotePort = 54321;
            context.Connection.ClientCertificate = clientCert;
            context.TraceIdentifier = "trace-123";
            context.Items["correlation"] = "corr-123";
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("correlation");

            IAuthenticationService authService = requestScope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticateResult preAuth = await authService
                .AuthenticateAsync(context, WebApiAuthSchemes.Default)
                .ConfigureAwait(false);
            Assert.That(preAuth.Succeeded, Is.True);
            context.User = preAuth.Principal!;

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);
            Assert.Multiple(() =>
            {
                Assert.That(subProtocolEventInvoked, Is.True);
                Assert.That(ok, Is.True);
                Assert.That(observedSyncThumbprint, Is.EqualTo(expectedThumbprint));
                Assert.That(observedAsyncThumbprint, Is.EqualTo(expectedThumbprint));
                Assert.That(observedLocalIp, Is.EqualTo(IPAddress.IPv6Loopback));
                Assert.That(observedLocalPort, Is.EqualTo(4843));
                Assert.That(observedRemoteIp, Is.EqualTo(IPAddress.Loopback));
                Assert.That(observedRemotePort, Is.EqualTo(54321));
                Assert.That(observedConnectionId, Is.EqualTo("conn-123"));
                Assert.That(observedProtocol, Is.EqualTo(HttpProtocol.Http11));
                Assert.That(observedHost, Is.EqualTo(new HostString("opcua.example", 4843)));
                Assert.That(observedTenantHeader, Is.EqualTo("tenant-a"));
                Assert.That(observedAuthHeader, Is.EqualTo($"Bearer {subProtocolToken}"));
                Assert.That(observedTraceId, Is.EqualTo("trace-123"));
                Assert.That(observedCorrelation, Is.EqualTo("corr-123"));
                Assert.That(subClaim?.Value, Is.EqualTo("bob"));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {subProtocolToken}"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncHandlesAbsentConnectionAndTlsFeaturesAsync()
        {
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");
            bool callbackInvoked = false;
            X509Certificate2? observedSyncCert = null;
            X509Certificate2? observedAsyncCert = null;
            HostString observedHost = new("uninitialized");

            var events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    callbackInvoked = true;
                    observedSyncCert = ctx.HttpContext.Connection.ClientCertificate;
                    observedAsyncCert = await ctx.HttpContext.Connection
                        .GetClientCertificateAsync()
                        .ConfigureAwait(false);
                    observedHost = ctx.HttpContext.Request.Host;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(callbackInvoked, Is.True);
                Assert.That(ok, Is.True);
                Assert.That(observedSyncCert, Is.Null);
                Assert.That(observedAsyncCert, Is.Null);
                Assert.That(observedHost.HasValue, Is.False);
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncForwardsAsyncClientCertificateLookupAsync()
        {
            using X509Certificate2 clientCert = CreateSelfSignedClientCertificate();
            string expectedThumbprint = clientCert.Thumbprint;
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");
            bool callbackInvoked = false;

            var events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    callbackInvoked = true;
                    X509Certificate2? asyncCert = await ctx.HttpContext.Connection
                        .GetClientCertificateAsync()
                        .ConfigureAwait(false);
                    if (asyncCert?.Thumbprint != expectedThumbprint)
                    {
                        ctx.Fail("Async client certificate lookup did not return the underlying certificate.");
                    }
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);
            context.Features.Set<ITlsConnectionFeature>(new StubTlsConnectionFeature(clientCert));

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(callbackInvoked, Is.True);
                Assert.That(ok, Is.True);
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncRejectsOnEventFailureAndIsolatesMutableStateAsync()
        {
            using X509Certificate2 clientCert = CreateSelfSignedClientCertificate();
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");
            bool subProtocolEventInvoked = false;
            X509Certificate2? isolatedSyncCertAfterClear = clientCert;
            X509Certificate2? isolatedAsyncCertAfterClear = clientCert;

            var events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    string? subject = ctx.Principal?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                        ?? ctx.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (subject != "bob")
                    {
                        return;
                    }

                    subProtocolEventInvoked = true;
                    ctx.HttpContext.Response.Headers["X-Leak"] = "leaked";
                    ctx.HttpContext.Request.Headers["X-Mutated"] = "mutated";
                    ctx.HttpContext.Request.Headers["X-Single-Value"].ToArray()[0] = "mutated";
                    ctx.HttpContext.Items["correlation"] = "overwritten";
                    ctx.HttpContext.Items["extra"] = "leaked";
                    ctx.HttpContext.Items.Remove("header-only");
                    ctx.HttpContext.Connection.ClientCertificate = null;
                    isolatedSyncCertAfterClear = ctx.HttpContext.Connection.ClientCertificate;
                    isolatedAsyncCertAfterClear = await ctx.HttpContext.Connection
                        .GetClientCertificateAsync()
                        .ConfigureAwait(false);
                    ctx.Fail("Certificate binding mismatch");
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);
            string originalHeader = $"Bearer {headerToken}";
            context.Request.Headers.Authorization = originalHeader;
            string[] singleValue = ["original"];
            context.Request.Headers["X-Single-Value"] = singleValue;
            context.Connection.ClientCertificate = clientCert;
            context.Items["correlation"] = "corr-123";
            context.Items["header-only"] = "preserve on rejection";
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("correlation");

            IAuthenticationService authService = requestScope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticateResult preAuth = await authService
                .AuthenticateAsync(context, WebApiAuthSchemes.Default)
                .ConfigureAwait(false);
            Assert.That(preAuth.Succeeded, Is.True);
            context.User = preAuth.Principal!;

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);
            X509Certificate2? originalAsyncCert = await context.Connection
                .GetClientCertificateAsync()
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(subProtocolEventInvoked, Is.True);
                Assert.That(ok, Is.False);
                Assert.That(isolatedSyncCertAfterClear, Is.Null);
                Assert.That(isolatedAsyncCertAfterClear, Is.Null);
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo(originalHeader));
                Assert.That(context.Request.Headers.ContainsKey("X-Mutated"), Is.False);
                Assert.That(context.Request.Headers["X-Single-Value"].ToString(), Is.EqualTo("original"));
                Assert.That(context.Response.Headers.ContainsKey("X-Leak"), Is.False);
                Assert.That(context.Connection.ClientCertificate, Is.SameAs(clientCert));
                Assert.That(originalAsyncCert, Is.SameAs(clientCert));
                Assert.That(context.Items["correlation"], Is.EqualTo("corr-123"));
                Assert.That(context.Items.ContainsKey("extra"), Is.False);
                Assert.That(context.Items["header-only"], Is.EqualTo("preserve on rejection"));
                Assert.That(subClaim?.Value, Is.EqualTo("alice"));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncRejectsCapturedAccessorRegistrationAsync(bool registerInterface)
        {
            var accessor = new HttpContextAccessor();
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    if (registerInterface)
                    {
                        services.AddSingleton<IHttpContextAccessor>(accessor);
                    }
                    else
                    {
                        services.AddSingleton(accessor);
                    }
                    services.AddAuthorizationBuilder().SetDefaultPolicy(new AuthorizationPolicyBuilder()
                        .RequireAssertion(_ => accessor.HttpContext?.User.HasClaim("permission", "allowed") == true)
                        .Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "guest");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            var originalUser = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("permission", "allowed")], "existing"));
            context.User = originalUser;
            accessor.HttpContext = context;
            try
            {
                await Assert.ThatAsync(
                    () => WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(context, token),
                    Throws.TypeOf<InvalidOperationException>().With.Message.Contains("IWssRequestContextIsolation"))
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(context.User, Is.SameAs(originalUser));
                    Assert.That(accessor.HttpContext, Is.SameAs(context));
                });
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncRejectsAnUnregisteredFrameworkAmbientRequestAsync()
        {
            var accessor = new HttpContextAccessor();
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services => services.AddAuthorizationBuilder().SetDefaultPolicy(
                    new AuthorizationPolicyBuilder().RequireAssertion(_ =>
                        accessor.HttpContext?.User.HasClaim("permission", "allowed") == true).Build()));
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "guest");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            var originalUser = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("permission", "allowed")], "existing"));
            context.User = originalUser;
            accessor.HttpContext = context;
            try
            {
                await Assert.ThatAsync(
                    () => WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(context, token),
                    Throws.TypeOf<InvalidOperationException>().With.Message.Contains("could not isolate"))
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(context.User, Is.SameAs(originalUser));
                    Assert.That(accessor.HttpContext, Is.SameAs(context));
                });
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncRejectsWhenOnMessageReceivedRewritesAuthorizationHeaderAsync(
            bool saveToken)
        {
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string forgedSubProtocolToken = "forged.subprotocol.token";

            var events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    ctx.Request.Headers.Authorization = $"Bearer {headerToken}";
                    return Task.CompletedTask;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureOptions: o => o.SaveToken = saveToken);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: forgedSubProtocolToken);
            string originalHeader = $"Bearer {headerToken}";
            context.Request.Headers.Authorization = originalHeader;

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, forgedSubProtocolToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False);
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo(originalHeader));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncRejectsWhenOnMessageReceivedShortCircuitsSuccessAsync(
            bool saveToken)
        {
            var events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    ctx.Principal = new ClaimsPrincipal(
                        new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "bypassed")], "Custom"));
                    ctx.Success();
                    return Task.CompletedTask;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureOptions: o => o.SaveToken = saveToken);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: "forged.token");

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, "forged.token")
                .ConfigureAwait(false);

            Assert.That(ok, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncAcceptsWhenOnMessageReceivedSuppliesMatchingTokenAsync(
            bool saveToken)
        {
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");

            var events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    ctx.Token = subProtocolToken;
                    return Task.CompletedTask;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureOptions: o => o.SaveToken = saveToken);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);
            context.Request.Headers.Authorization = $"Bearer {headerToken}";

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);
            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(subClaim?.Value, Is.EqualTo("bob"));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {subProtocolToken}"));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncRejectsWhenOnMessageReceivedSwapsTokenAndOnTokenValidatedCallsSuccessAsync(
            bool saveToken)
        {
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string forgedSubProtocolToken = "forged.subprotocol.token";

            var events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    ctx.Token = headerToken;
                    return Task.CompletedTask;
                },
                OnTokenValidated = ctx =>
                {
                    ctx.Success();
                    return Task.CompletedTask;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureOptions: o => o.SaveToken = saveToken);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: forgedSubProtocolToken);
            string originalHeader = $"Bearer {headerToken}";
            context.Request.Headers.Authorization = originalHeader;

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, forgedSubProtocolToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False);
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo(originalHeader));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncAcceptsWhenOnTokenValidatedCallsSuccessAsync(
            bool saveToken)
        {
            string headerToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            string subProtocolToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");

            var events = new JwtBearerEvents
            {
                OnTokenValidated = ctx =>
                {
                    ctx.HttpContext.Items["identity"] = ctx.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    ctx.HttpContext.Items["new"] = "added";
                    ctx.HttpContext.Items.Remove("header-only");
                    ctx.Success();
                    return Task.CompletedTask;
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureOptions: o => o.SaveToken = saveToken);
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: subProtocolToken);
            context.Request.Headers.Authorization = $"Bearer {headerToken}";
            context.Items["identity"] = "alice";
            context.Items["header-only"] = "remove on success";
            context.Items["unrelated"] = "preserve";
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("unrelated");

            IAuthenticationService authService = requestScope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            AuthenticateResult preAuth = await authService
                .AuthenticateAsync(context, WebApiAuthSchemes.Default)
                .ConfigureAwait(false);
            Assert.That(preAuth.Succeeded, Is.True);
            context.User = preAuth.Principal!;

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, subProtocolToken)
                .ConfigureAwait(false);

            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);
            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(subClaim?.Value, Is.EqualTo("bob"));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {subProtocolToken}"));
                Assert.That(context.Items["identity"], Is.EqualTo("bob"));
                Assert.That(context.Items["new"], Is.EqualTo("added"));
                Assert.That(context.Items.ContainsKey("header-only"), Is.False);
                Assert.That(context.Items["unrelated"], Is.EqualTo("preserve"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncPublishesItemsOverReadOnlyMetadataAsync()
        {
            bool callbackSawMutableMetadata = false;
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    callbackSawMutableMetadata = context.HttpContext.Items.ContainsKey("mutable");
                    context.HttpContext.Items["identity"] = "validated";
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            var mutableMetadata = new List<string> { "retained" };
            var originalItems = new ReadOnlyDictionary<object, object?>(new Dictionary<object, object?>
            {
                ["correlation"] = "preserved",
                ["mutable"] = mutableMetadata
            });
            context.Items = originalItems;
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("correlation");
            Assert.Throws<InvalidOperationException>(() => context.CaptureWssPreAuthenticationItem("mutable"));
            mutableMetadata.Add("header-mutation");
            context.Items = new ReadOnlyDictionary<object, object?>(new Dictionary<object, object?>(originalItems)
            {
                ["header-added"] = new List<string> { "must not survive" }
            });

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(context.Items["identity"], Is.EqualTo("validated"));
                Assert.That(context.Items["correlation"], Is.EqualTo("preserved"));
                Assert.That(callbackSawMutableMetadata, Is.False);
                Assert.That(context.Items.ContainsKey("mutable"), Is.False);
                Assert.That(context.Items.ContainsKey("header-added"), Is.False);
                Assert.That(context.Items.IsReadOnly, Is.True);
                Assert.That(originalItems.ContainsKey("identity"), Is.False);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CompletionIsolationFailureStillDisposesValidationScopeAsync(bool throwOnReentry)
        {
            var probe = new ValidationDisposalProbe();
            bool completionInvoked = false;
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    _ = context.HttpContext.RequestServices.GetRequiredService<ValidationDisposalProbe>();
                    context.Response.OnCompleted(() =>
                    {
                        completionInvoked = true;
                        return Task.CompletedTask;
                    });
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services =>
                {
                    services.AddSingleton<IWssRequestContextIsolation>(new RefuseReentryIsolation(throwOnReentry));
                    services.AddScoped(_ => probe);
                });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            var response = new WssValidationResponses(request);
            response.Begin();

            bool accepted = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(request, token).ConfigureAwait(false);
            Assert.That(accepted, Is.True);
            Assert.That(probe.Disposed, Is.False);
            AggregateException? error = await Assert.ThrowsAsync<AggregateException>(response.CompleteAsync);

            Assert.Multiple(() =>
            {
                Assert.That(error!.InnerException, Is.TypeOf<InvalidOperationException>());
                Assert.That(completionInvoked, Is.False);
                Assert.That(probe.Disposed, Is.True);
            });
        }

        [Test]
        public async Task RejectedBearerScopeIsDisposedAfterTheChallengeCompletesAsync()
        {
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    _ = context.HttpContext.RequestServices.GetRequiredService<FailingAsyncDisposable>();
                    context.HttpContext.Items["identity"] = "validated";
                    context.Fail("Rejected by the token callback.");
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services => services.AddScoped<FailingAsyncDisposable>());
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            ClaimsPrincipal originalUser = context.User;
            context.Request.Headers.Authorization = "Bearer original";
            context.Items["identity"] = "original";
            var response = new WssValidationResponses(context);
            response.Begin();

            bool accepted = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);
            AggregateException? error = await Assert.ThrowsAsync<AggregateException>(response.CompleteAsync);

            Assert.Multiple(() =>
            {
                Assert.That(accepted, Is.False);
                Assert.That(error!.InnerException?.Message, Is.EqualTo(FailingAsyncDisposable.ErrorMessage));
                Assert.That(context.User, Is.SameAs(originalUser));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo("Bearer original"));
                Assert.That(context.Items["identity"], Is.EqualTo("original"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncIsolatesThePreviousPrincipalForJwtEventsAsync()
        {
            var originalIdentity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "client")], "mutual-tls")
            {
                Actor = new ClaimsIdentity("issuer"),
                BootstrapContext = new List<string>()
            };
            originalIdentity.FindFirst(ClaimTypes.Name)!.Properties["source"] = "original";
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    if (context.HttpContext.User.Identity is not ClaimsIdentity { IsAuthenticated: true } copy ||
                        copy.FindFirst(ClaimTypes.Name) is not { Value: "client" } claim ||
                        copy.Actor is not { } actor ||
                        copy.BootstrapContext != null)
                    {
                        context.Fail("The previous authentication context was not isolated.");
                        return Task.CompletedTask;
                    }

                    claim.Properties["source"] = "isolated";
                    actor.AddClaim(new Claim("callback", "added"));
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.User = new ClaimsPrincipal(originalIdentity);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(originalIdentity.FindFirst(ClaimTypes.Name)!.Properties["source"], Is.EqualTo("original"));
                Assert.That(originalIdentity.Actor!.HasClaim("callback", "added"), Is.False);
                Assert.That(originalIdentity.BootstrapContext, Is.InstanceOf<List<string>>());
                Assert.That(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, Is.EqualTo("alice"));
                Assert.That(context.User.Identity?.AuthenticationType, Is.Not.EqualTo("mutual-tls"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncRejectsSubstitutedJwtBearerHandlerAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services => services.AddTransient<JwtBearerHandler, RejectingJwtBearerHandler>());
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            ClaimsPrincipal originalUser = context.User;
            context.Request.Headers.Authorization = "Bearer original";

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False);
                Assert.That(context.User, Is.SameAs(originalUser));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo("Bearer original"));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncHonorsHostAuthenticationOverridesAsync(bool replaceProvider)
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    if (replaceProvider)
                    {
                        services.AddScoped<RejectingJwtBearerHandler>();
                        services.AddScoped<IAuthenticationHandlerProvider, RejectingAuthenticationHandlerProvider>();
                    }
                    else
                    {
                        services.AddScoped<IAuthenticationService, RejectingAuthenticationService>();
                    }
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            ClaimsPrincipal originalUser = context.User;
            context.Request.Headers.Authorization = "Bearer original";

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False);
                Assert.That(context.User, Is.SameAs(originalUser));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo("Bearer original"));
            });
        }

        [TestCase(WebApiAuthSchemes.Basic, false)]
        [TestCase(WebApiAuthSchemes.Bearer, true)]
        [TestCase(WebApiAuthSchemes.Default, true)]
        [TestCase("PolicyIntermediate", true)]
        public async Task ValidateWssBearerTokenAsyncResolvesPolicyAuthenticationSchemesAsync(
            string scheme,
            bool accepted)
        {
            const string intermediate = "PolicyIntermediate";
            const string leaf = "PolicyLeafJwt";
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureOptions: options => options.ForwardAuthenticate = intermediate,
                configureServices: services =>
                {
                    services.AddAuthentication()
                        .AddPolicyScheme(intermediate, null, options => options.ForwardDefault = leaf)
                        .AddJwtBearer(leaf, options =>
                        {
                            ConfigureTestJwtValidation(options);
                            options.SaveToken = false;
                        })
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            WebApiAuthSchemes.Basic, options => options.ReportedToken = "unrelated");
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser().Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.EqualTo(accepted));
                Assert.That(context.User.Identity?.IsAuthenticated, Is.EqualTo(accepted));
                Assert.That(context.Response.StatusCode, Is.EqualTo(
                    (int)(accepted ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncAcceptsATokenForTheNamedPolicySchemeAsync()
        {
            const string scheme = "NamedPolicyJwt";
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureOptions: options => options.TokenValidationParameters.ValidAudience = "different-audience",
                configureServices: services =>
                {
                    services.AddAuthentication().AddJwtBearer(scheme, ConfigureTestJwtValidation);
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser().Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.That(ok, Is.True);
            Assert.That(context.User.HasClaim(ClaimTypes.NameIdentifier, "member"), Is.True);
            AuthenticateResult named = await context.AuthenticateAsync(scheme).ConfigureAwait(false);
            AuthenticateResult bearer = await context.AuthenticateAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false);
            AuthenticateResult alias = await context.AuthenticateAsync(WebApiAuthSchemes.Default).ConfigureAwait(false);
            Assert.That(named.Succeeded, Is.True);
            Assert.That(bearer.None, Is.True);
            Assert.That(alias.None, Is.True);
            Assert.That(await context.GetTokenAsync(WebApiAuthSchemes.Bearer, "access_token").ConfigureAwait(false),
                Is.Null);
            Assert.That(await context.GetTokenAsync("access_token").ConfigureAwait(false), Is.EqualTo(token));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public async Task NestedQueriesDoNotPublishTheirItemsIntoTheOuterSchemeAsync(bool useDefault, bool succeeds)
        {
            const string nested = "NestedQuery";
            bool nestedInvoked = false;
            bool sawOuterState = false;
            bool principalRestored = false;
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    context.HttpContext.Items["outer"] = true;
                    ClaimsPrincipal caller = context.HttpContext.User;
                    caller.AddIdentity(new ClaimsIdentity([new Claim("source", "outer")], "caller"));
                    AuthenticateResult result = await context.HttpContext
                        .AuthenticateAsync(useDefault ? null : nested).ConfigureAwait(false);
                    principalRestored = ReferenceEquals(context.HttpContext.User, caller) &&
                        caller.HasClaim("source", "outer") &&
                        !caller.HasClaim("source", "nested");
                    if (result.Succeeded != succeeds)
                    {
                        context.Fail("Unexpected result from the nested authentication query.");
                    }
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services =>
                {
                    services.AddAuthentication().AddJwtBearer(nested, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.Events = new JwtBearerEvents
                        {
                            OnMessageReceived = context =>
                            {
                                nestedInvoked = true;
                                sawOuterState = context.HttpContext.Items.ContainsKey("outer") ||
                                    context.HttpContext.User.HasClaim("source", "outer");
                                context.HttpContext.User.AddIdentity(
                                    new ClaimsIdentity([new Claim("source", "nested")], "nested"));
                                context.HttpContext.User = new ClaimsPrincipal();
                                context.HttpContext.Items.Remove("original");
                                context.HttpContext.Items["nested"] = true;
                                if (!succeeds)
                                {
                                    context.NoResult();
                                }
                                return Task.CompletedTask;
                            }
                        };
                    });
                    services.PostConfigure<AuthenticationOptions>(
                        options => options.DefaultAuthenticateScheme = nested);
                    services.AddAuthorizationBuilder().SetDefaultPolicy(new AuthorizationPolicyBuilder()
                        .RequireAssertion(authorization => authorization.Resource is HttpContext request &&
                            request.Items.ContainsKey("outer") &&
                            request.Items.ContainsKey("original") &&
                            !request.Items.ContainsKey("nested")).Build());
                });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            request.Items["original"] = true;
            WssRequestItemsSnapshot.GetOrCreate(request);
            request.CaptureWssPreAuthenticationItem("original");

            bool accepted = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(request, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(nestedInvoked, Is.True);
                Assert.That(sawOuterState, Is.False);
                Assert.That(principalRestored, Is.True);
                Assert.That(accepted, Is.True);
                Assert.That(request.Items.ContainsKey("nested"), Is.False);
                Assert.That(request.Items["original"], Is.True);
                Assert.That(request.Items["outer"], Is.True);
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task NestedAuthenticationReturnsAnIndependentPrincipalAsync(bool cached)
        {
            const string supplementary = "Supplementary";
            const string named = "NamedJwt";
            string target = cached ? WebApiAuthSchemes.Bearer : named;
            bool changedNestedIdentity = false;
            var permissions = new List<string> { "reader" };
            var verifiedEvents = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    context.HttpContext.Items["roles"] = new List<string> { "reader" };
                    context.Properties.Parameters["permissions"] = permissions;
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                verifiedEvents,
                configureServices: services =>
                {
                    services.AddAuthentication()
                        .AddJwtBearer(named, options =>
                        {
                            ConfigureTestJwtValidation(options);
                            options.Events = verifiedEvents;
                        })
                        .AddJwtBearer(supplementary, options =>
                        {
                            ConfigureTestJwtValidation(options);
                            options.Events = new JwtBearerEvents
                            {
                                OnTokenValidated = async context =>
                                {
                                    AuthenticateResult nested = await context.HttpContext.AuthenticateAsync(target)
                                        .ConfigureAwait(false);
                                    var identity = (ClaimsIdentity)nested.Principal!.Identity!;
                                    identity.AddClaim(new Claim("source", "supplementary"));
                                    nested.Properties!.GetParameter<List<string>>("permissions")!.Add("writer");
                                    if (context.HttpContext.Items.TryGetValue("roles", out object? value) &&
                                        value is List<string> roles)
                                    {
                                        roles.Add("writer");
                                    }
                                    changedNestedIdentity = true;
                                    context.Fail("Supplementary scheme is not applicable.");
                                }
                            };
                        });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(supplementary, target)
                            .RequireAuthenticatedUser()
                            .RequireAssertion(authorization => !authorization.User.HasClaim("source", "supplementary"))
                            .Build());
                });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(request, token).ConfigureAwait(false);

            Assert.That(changedNestedIdentity, Is.True);
            Assert.That(ok, Is.True);
            Assert.That(request.Items["roles"], Is.EqualTo(s_readerOnlyRoles));
            Assert.That(request.User.HasClaim("source", "supplementary"), Is.False);
            AuthenticateResult first = await request.AuthenticateAsync(target).ConfigureAwait(false);
            Assert.That(first.Properties!.Parameters["permissions"], Is.EqualTo(s_readerOnlyRoles));
            first.Properties.GetParameter<List<string>>("permissions")!.Add("writer");
            ((ClaimsIdentity)first.Principal!.Identity!).AddClaim(new Claim("source", "first-query"));
            AuthenticateResult second = await request.AuthenticateAsync(target).ConfigureAwait(false);
            Assert.That(second.Properties!.Parameters["permissions"], Is.EqualTo(s_readerOnlyRoles));
            Assert.That(permissions, Is.EqualTo(s_readerOnlyRoles));
            Assert.That(second.Principal!.HasClaim("source", "first-query"), Is.False);
            Assert.That(request.User.HasClaim("source", "first-query"), Is.False);
        }

        [Test]
        public async Task NestedDenialsCannotPublishGrantsFromAnotherHandlerAsync(
            [Values] bool direct, [Values] bool challenge)
        {
            const string other = "OtherJwt";
            bool dispatched = false;
            bool refused = false;
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    HttpContext request = context.HttpContext;
                    try
                    {
                        if (direct)
                        {
                            IAuthenticationHandler? handler = await request.RequestServices
                                .GetRequiredService<IAuthenticationHandlerProvider>()
                                .GetHandlerAsync(request, other).ConfigureAwait(false);
                            await (challenge ? handler!.ChallengeAsync(null) : handler!.ForbidAsync(null))
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await (challenge ? request.ChallengeAsync(other) : request.ForbidAsync(other))
                                .ConfigureAwait(false);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        refused = true;
                    }
                }
            };
            Task Grant(HttpContext request)
            {
                dispatched = true;
                request.Items["grant"] = true;
                request.Response.Headers["X-Grant"] = "unverified";
                return Task.CompletedTask;
            }

            using ServiceProvider root = BuildServiceProviderWithBearerAuth(events, services =>
                services.AddAuthentication().AddJwtBearer(other, options =>
                {
                    ConfigureTestJwtValidation(options);
                    options.Events = new JwtBearerEvents
                    {
                        OnTokenValidated = context => Grant(context.HttpContext),
                        OnForbidden = context => Grant(context.HttpContext)
                    };
                }));
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);

            bool accepted = await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false);

            Assert.That(accepted, Is.True);
            Assert.That(refused, Is.True);
            Assert.That(dispatched, Is.False);
            Assert.That(request.Items.ContainsKey("grant"), Is.False);
            await request.Features.Get<ValidatedWssBearerToken>()!.TryPublishHeadersAsync!(static () => true)
                .ConfigureAwait(false);
            Assert.That(request.Response.Headers.ContainsKey("X-Grant"), Is.False);
        }

        [Test]
        public async Task SiblingAliasesShareOneValidationButNotTheReturnedTicketsAsync()
        {
            const string leaf = "shared";
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            AuthenticateResult[] results = [];
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    Task<AuthenticateResult> first = context.HttpContext.AuthenticateAsync("first");
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Task<AuthenticateResult> second = context.HttpContext.AuthenticateAsync("second");
                    release.SetResult();
                    results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5))
                        .ConfigureAwait(false);
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(events, services =>
            {
                AuthenticationBuilder builder = services.AddAuthentication();
                foreach (string alias in s_nestedSchemes)
                {
                    builder.AddPolicyScheme(alias, null, options => options.ForwardAuthenticate = leaf);
                }
                builder.AddJwtBearer(leaf, options =>
                {
                    ConfigureTestJwtValidation(options);
                    options.Events = new JwtBearerEvents
                    {
                        OnTokenValidated = async context =>
                        {
                            Interlocked.Increment(ref calls);
                            entered.TrySetResult();
                            await release.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
                    };
                });
            });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            Assert.That(await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false), Is.True);
            Assert.That(results, Has.Length.EqualTo(2));
            Assert.That(results.Select(result => result.Succeeded), Is.All.True);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(results[0].Principal!.Identity, Is.Not.SameAs(results[1].Principal!.Identity));
        }

        [Test]
        public async Task OverlappingNestedCallsRetainTheirOwnRequestScopeAndCallbacksAsync()
        {
            var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new List<string>();
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async outer =>
                {
                    outer.HttpContext.Items["owner"] = "outer";
                    Task<AuthenticateResult> first = outer.HttpContext.AuthenticateAsync("first");
                    await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Task<AuthenticateResult> second = outer.HttpContext.AuthenticateAsync("second");
                    await first.ConfigureAwait(false);
                    firstDone.SetResult();
                    await second.ConfigureAwait(false);
                    observed.Add((string)outer.HttpContext.Items["owner"]!);
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(events, services =>
            {
                services.AddScoped<ScopedPermission>();
                foreach (string name in s_nestedSchemes)
                {
                    services.AddAuthentication().AddJwtBearer(name, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = async context =>
                            {
                                HttpContext request = context.HttpContext;
                                var scoped = request.RequestServices.GetRequiredService<ScopedPermission>();
                                var accessor = request.RequestServices.GetRequiredService<IHttpContextAccessor>();
                                request.Items["owner"] = name;
                                request.Request.Path = $"/{name}";
                                void Record()
                                {
                                    bool same = ReferenceEquals(accessor.HttpContext, request) &&
                                        ReferenceEquals(scoped, request.RequestServices
                                            .GetRequiredService<ScopedPermission>());
                                    observed.Add($"{request.Items["owner"]}:{request.Request.Path}:{same}");
                                }
                                request.Response.OnCompleted(() =>
                                {
                                    Record();
                                    return Task.CompletedTask;
                                });
                                if (name == "first")
                                {
                                    firstReady.SetResult();
                                    await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                }
                                else
                                {
                                    secondReady.SetResult();
                                    await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                }
                                Record();
                            }
                        };
                    });
                }
            });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            var response = new WssValidationResponses(request);
            response.Begin();
            bool accepted = await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false);
            await response.CompleteAsync().ConfigureAwait(false);
            Assert.That(accepted, Is.True);
            Assert.That(observed, Is.EqualTo(new List<string>
            {
                "first:/first:True", "second:/second:True", "outer", "second:/second:True", "first:/first:True"
            }));
        }

        [Test]
        public async Task ReplayAuthenticationOnlyReturnsTheFinalVerifiedTicketsAsync()
        {
            const string unrelated = "OtherCredential";
            var checks = new List<bool>();
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    async Task QueryAsync()
                    {
                        HttpContext request = context.HttpContext;
                        AuthenticateResult selected = await request.AuthenticateAsync().ConfigureAwait(false);
                        AuthenticateResult other = await request.AuthenticateAsync(unrelated).ConfigureAwait(false);
                        IAuthenticationHandler? handler = await request.RequestServices
                            .GetRequiredService<IAuthenticationHandlerProvider>()
                            .GetHandlerAsync(request, unrelated).ConfigureAwait(false);
                        AuthenticateResult direct = await handler!.AuthenticateAsync().ConfigureAwait(false);
                        checks.Add(selected.Principal?.HasClaim(ClaimTypes.NameIdentifier, "member") == true &&
                            request.User.HasClaim(ClaimTypes.NameIdentifier, "member") &&
                            other.None &&
                            direct.None);
                    }
                    context.Response.OnStarting(QueryAsync);
                    context.Response.OnCompleted(QueryAsync);
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(events, services =>
                services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                    unrelated, options =>
                    {
                        options.ReportedToken = "unrelated";
                        options.UpdateItems = context => context.Response.Headers["X-Other"] = "discard";
                    }));
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            var response = new WssValidationResponses(request);
            response.Begin();
            Assert.That(await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false), Is.True);
            await request.Features.Get<ValidatedWssBearerToken>()!.TryPublishHeadersAsync!(static () => true)
                .ConfigureAwait(false);
            await response.CompleteAsync().ConfigureAwait(false);
            Assert.That(checks, Has.Count.EqualTo(2).And.All.True);
            Assert.That(request.Response.Headers.ContainsKey("X-Other"), Is.False);
        }

        [Test]
        public async Task LateDenialTlsCopyLivesUntilBufferedCallbacksFinishAsync()
        {
            const string challenge = "ChallengeOnly";
            using X509Certificate2 certificate = CreateSelfSignedClientCertificate();
            X509Certificate2? copy = null;
            bool alive = false;
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                configureOptions: options => options.TokenValidationParameters.ValidAudience = "other",
                configureServices: services =>
                {
                    services.PostConfigure<AuthenticationOptions>(
                        options => options.DefaultChallengeScheme = challenge);
                    services.AddAuthentication().AddJwtBearer(challenge, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = context =>
                            {
                                copy = context.HttpContext.Connection.ClientCertificate;
                                context.Response.OnCompleted(() =>
                                {
                                    alive = copy != null && copy.Handle != IntPtr.Zero;
                                    return Task.CompletedTask;
                                });
                                return Task.CompletedTask;
                            }
                        };
                    });
                });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            request.Connection.ClientCertificate = certificate;
            var response = new WssValidationResponses(request);
            response.Begin();
            Assert.That(await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false), Is.False);
            Assert.That(copy, Is.Not.Null.And.Not.SameAs(certificate));
            await response.CompleteAsync().ConfigureAwait(false);
            Assert.That(alive, Is.True);
            Assert.That(copy!.Handle, Is.EqualTo(IntPtr.Zero));
            Assert.That(certificate.Handle, Is.Not.EqualTo(IntPtr.Zero));
        }

        [Test]
        public async Task RejectedAuthenticationCannotSeedScopedAuthorizationStateAsync()
        {
            const string rejected = "OtherCredential";
            ScopedPermission? attempted = null;
            ScopedPermission? verified = null;
            ScopedPermission? authorized = null;
            ScopedPermission? completed = null;
            bool completedWithAttemptState = false;
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        verified = context.HttpContext.RequestServices.GetRequiredService<ScopedPermission>();
                        return Task.CompletedTask;
                    }
                },
                services =>
                {
                    services.AddScoped<ScopedPermission>();
                    services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                        rejected, options =>
                        {
                            options.ReportedToken = "unrelated";
                            options.UpdateItems = request =>
                            {
                                attempted = request.RequestServices.GetRequiredService<ScopedPermission>();
                                attempted.Granted = true;
                                request.Request.Path = "/other";
                                request.Items["resource"] = attempted;
                                request.Response.OnCompleted(() =>
                                {
                                    completed = request.RequestServices.GetRequiredService<ScopedPermission>();
                                    completedWithAttemptState = request.Request.Path == "/other" &&
                                        request.Items.TryGetValue("resource", out object? resource) &&
                                        ReferenceEquals(resource, attempted);
                                    return Task.CompletedTask;
                                });
                            };
                        });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(rejected, WebApiAuthSchemes.Bearer)
                            .RequireAssertion(auth =>
                            {
                                var context = (HttpContext)auth.Resource!;
                                authorized = context.RequestServices.GetRequiredService<ScopedPermission>();
                                return authorized.Granted;
                            }).Build());
                });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            var response = new WssValidationResponses(request);
            response.Begin();

            bool accepted = await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false);

            await response.CompleteAsync().ConfigureAwait(false);
            Assert.That(accepted, Is.False);
            Assert.That(attempted!.Granted, Is.True);
            Assert.That(completed, Is.SameAs(attempted));
            Assert.That(completedWithAttemptState, Is.True);
            Assert.That(verified, Is.Not.Null.And.Not.SameAs(attempted));
            Assert.That(authorized, Is.Not.Null.And.Not.SameAs(attempted).And.Not.SameAs(verified));
            Assert.That(authorized!.Granted, Is.False);
        }

        private sealed class ScopedPermission
        {
            public bool Granted { get; set; }
        }

        [Test]
        public async Task CookieTicketWithSavedExpiredAccessTokenCannotAuthenticateWssAsync()
        {
            const string cookies = "Cookies";
            const string cookieName = "session";
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    services.AddAuthentication().AddCookie(cookies, options =>
                    {
                        options.Cookie.Name = cookieName;
                        options.Events.OnRedirectToLogin = context =>
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                            return Task.CompletedTask;
                        };
                    });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(cookies).RequireAuthenticatedUser().Build());
                });
            using IServiceScope scope = root.CreateScope();
            string expired = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member",
                DateTime.UtcNow.AddMinutes(-1));
            HttpContext request = CreateContext(scope.ServiceProvider, expired);
            request.Request.Scheme = "https";
            request.Request.Host = new HostString("localhost");
            var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) };
            properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = expired }]);
            var cookieTicket = new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "cookie-user")], cookies)),
                properties, cookies);
            CookieAuthenticationOptions options = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(cookies);
            request.Request.Headers.Cookie = $"{cookieName}={options.TicketDataFormat.Protect(cookieTicket)}";
            Assert.That((await request.AuthenticateAsync(cookies).ConfigureAwait(false)).Succeeded, Is.True);

            bool accepted = await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, expired)
                .ConfigureAwait(false);
            Assert.That(accepted, Is.False);
            Assert.That(request.Features.Get<ValidatedWssBearerToken>(), Is.Null);
        }

        [Test]
        public async Task UncopyableTicketParametersAreNotPublishedAsync()
        {
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    context.Properties.Parameters["state"] = new Queue<string>();
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);

            await Assert.ThatAsync(
                () => WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("cannot be safely copied"))
                .ConfigureAwait(false);
            Assert.That(request.Features.Get<ValidatedWssBearerToken>(), Is.Null);
        }

        [Test]
        public async Task PublishedHandlerProviderOnlyReturnsCompanionTicketsUntilRestorationAsync()
        {
            const string unselected = "Unselected";
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                configureServices: services => services.AddAuthentication()
                    .AddJwtBearer(unselected, ConfigureTestJwtValidation));
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "companion");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            string header = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "header");
            request.Request.Headers.Authorization = $"Bearer {header}";
            var handlers = request.RequestServices.GetRequiredService<IAuthenticationHandlerProvider>();
            async Task<AuthenticateResult> QueryAsync(string scheme)
            {
                IAuthenticationHandler? handler = await handlers.GetHandlerAsync(request, scheme).ConfigureAwait(false);
                return handler == null ? AuthenticateResult.NoResult() :
                    await handler.AuthenticateAsync().ConfigureAwait(false);
            }

            AuthenticateResult before = await QueryAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false);
            Assert.That(before.Principal!.HasClaim(ClaimTypes.NameIdentifier, "header"), Is.True);
            Assert.That((await QueryAsync(unselected).ConfigureAwait(false)).Succeeded, Is.True);
            Assert.That(await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false), Is.True);

            AuthenticateResult selected = await QueryAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false);
            Assert.That(selected.Principal!.HasClaim(ClaimTypes.NameIdentifier, "companion"), Is.True);
            Assert.That((await QueryAsync(unselected).ConfigureAwait(false)).None, Is.True);
            request.Features.Get<ValidatedWssBearerToken>()!.RestoreRequest!();
            AuthenticateResult restored = await QueryAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false);
            Assert.That(restored.Principal!.HasClaim(ClaimTypes.NameIdentifier, "header"), Is.True);
        }

        [Test]
        public async Task AuthenticationPathsRestoreCallerHeadersAndStartFromOriginalMetadataAsync()
        {
            const string rejected = "Rejected";
            const string verified = "Verified";
            using X509Certificate2 clientCert = CreateSelfSignedClientCertificate();
            var expectedAddress = IPAddress.Parse("fe80::1%3");
            bool HasOriginalMetadata(HttpContext context) =>
                context.Request.Path == "/upgrade" &&
                context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget == "/%75pgrade?tenant=original" &&
                context.Request.Query["tenant"] == "original" &&
                context.Connection.RemoteIpAddress?.Equals(expectedAddress) == true &&
                context.Connection.ClientCertificate?.Thumbprint == clientCert.Thumbprint &&
                context.TraceIdentifier == "original";

            string? nestedTenant = null;
            string? callerTenant = null;
            string? verifiedTenant = null;
            bool nestedSawOriginal = false;
            bool callerRestored = false;
            bool verifiedSawOriginal = false;
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    context.Request.Headers["X-Tenant"] = "outer";
                    context.Request.Path = "/outer";
                    context.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
                    context.HttpContext.Connection.ClientCertificate = null;
                    IHttpRequestFeature? caller = context.HttpContext.Features.Get<IHttpRequestFeature>();
                    await context.HttpContext.AuthenticateAsync(rejected).ConfigureAwait(false);
                    callerTenant = context.Request.Headers["X-Tenant"];
                    callerRestored = ReferenceEquals(caller, context.HttpContext.Features.Get<IHttpRequestFeature>()) &&
                        context.Request.Path == "/outer" &&
                        IPAddress.Loopback.Equals(context.HttpContext.Connection.RemoteIpAddress) &&
                        context.HttpContext.Connection.ClientCertificate == null;
                    context.Fail("Only the named scheme applies.");
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(events, services =>
            {
                services.AddAuthentication()
                    .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(rejected, options =>
                    {
                        options.ReportedToken = "unrelated";
                        options.UpdateItems = context =>
                        {
                            nestedTenant = context.Request.Headers["X-Tenant"];
                            nestedSawOriginal = HasOriginalMetadata(context);
                            context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = "/changed";
                            context.Request.Path = "/rejected";
                            context.Request.QueryString = new QueryString("?tenant=rejected");
                            context.TraceIdentifier = "rejected";
                            if (context.Connection.RemoteIpAddress?.AddressFamily ==
                                System.Net.Sockets.AddressFamily.InterNetworkV6)
                            {
                                context.Connection.RemoteIpAddress.ScopeId = 7;
                            }
                            context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
                            context.Connection.ClientCertificate?.Dispose();
                            context.Connection.ClientCertificate = null;
                            context.Request.Headers["X-Tenant"] = "rejected";
                            context.Request.Headers["X-Region"].ToArray()[0] = "changed";
                        };
                    })
                    .AddJwtBearer(verified, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = context =>
                            {
                                verifiedTenant = context.Request.Headers["X-Tenant"];
                                verifiedSawOriginal = HasOriginalMetadata(context.HttpContext);
                                context.Request.Headers["X-Tenant"] = "local";
                                context.Request.Path = "/verified";
                                context.HttpContext.Items["owner"] = "scheme";
                                context.Response.OnStarting(() =>
                                {
                                    context.Response.Headers["X-Origin"] =
                                        $"{context.Request.Path}:{context.HttpContext.Items["owner"]}";
                                    return Task.CompletedTask;
                                });
                                return Task.CompletedTask;
                            }
                        };
                    });
                services.AddAuthorizationBuilder().SetDefaultPolicy(new AuthorizationPolicyBuilder(verified)
                    .RequireAssertion(auth =>
                    {
                        var request = (HttpContext)auth.Resource!;
                        request.Items["owner"] = "policy";
                        return HasOriginalMetadata(request) &&
                            request.Request.Headers["X-Tenant"] == "original" &&
                            request.Request.Headers["X-Region"][0] == "west";
                    }).Build());
            });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            request.Request.Path = "/upgrade";
            request.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = "/%75pgrade?tenant=original";
            request.Request.QueryString = new QueryString("?tenant=original");
            request.Connection.RemoteIpAddress = IPAddress.Parse("fe80::1%3");
            request.Connection.ClientCertificate = clientCert;
            request.TraceIdentifier = "original";
            request.Request.Headers["X-Tenant"] = "original";
            request.Request.Headers["X-Region"] = new[] { "west", "east" };

            bool accepted = await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(nestedTenant, Is.EqualTo("original"));
                Assert.That(callerTenant, Is.EqualTo("outer"));
                Assert.That(verifiedTenant, Is.EqualTo("original"));
                Assert.That(nestedSawOriginal, Is.True);
                Assert.That(callerRestored, Is.True);
                Assert.That(verifiedSawOriginal, Is.True);
                Assert.That(HasOriginalMetadata(request), Is.True);
                Assert.That(accepted, Is.True);
            });
            await request.Features.Get<ValidatedWssBearerToken>()!.TryPublishHeadersAsync!(static () => true)
                .ConfigureAwait(false);
            Assert.That(request.Response.Headers["X-Origin"].ToString(), Is.EqualTo("/verified:scheme"));
        }

        [Test]
        public void SnapshotDoesNotTrustItemsAfterAuthentication()
        {
            var request = new DefaultHttpContext();
            request.User.AddIdentity(new ClaimsIdentity("header"));
            request.Items["grant"] = true;
            WssRequestItemsSnapshot.GetOrCreate(request);
            Assert.That(request.Features.Get<WssRequestItemsSnapshot>()!.Items.ContainsKey("grant"), Is.False);
            Assert.Throws<InvalidOperationException>(() => request.CaptureWssPreAuthenticationItem("grant"));
        }

        [Test]
        public async Task OrdinaryRequestClearsFrameworkMirrorInTheCreatingFlowAsync()
        {
            var listener = new WssHttpContextAccessor(preserveFrameworkContext: true);
            var framework = new HttpContextAccessor();
            var request = new DefaultHttpContext();
            listener.HttpContext = request;
            ExecutionContext? captured = null;
            try
            {
                await Task.Run(() => HttpsTransportListener.RunHttpRequestAsync(request, async () =>
                {
                    await Task.Yield();
                    Assert.That(framework.HttpContext, Is.SameAs(request));
                    captured = ExecutionContext.Capture();
                })).ConfigureAwait(false);
            }
            finally
            {
                listener.HttpContext = null;
            }
            ExecutionContext.Run(captured!, _ => Assert.That(framework.HttpContext, Is.Null), null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NestedAuthenticationHidesUnverifiedSuccessOnFirstAndCachedQueriesAsync(bool direct)
        {
            const string other = "OtherCredential";
            var results = new List<AuthenticateResult>();
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    if (direct)
                    {
                        IAuthenticationHandler? handler = await context.HttpContext.RequestServices
                            .GetRequiredService<IAuthenticationHandlerProvider>()
                            .GetHandlerAsync(context.HttpContext, other).ConfigureAwait(false);
                        results.Add(await handler!.AuthenticateAsync().ConfigureAwait(false));
                        results.Add(await handler.AuthenticateAsync().ConfigureAwait(false));
                    }
                    else
                    {
                        results.Add(await context.HttpContext.AuthenticateAsync(other).ConfigureAwait(false));
                        results.Add(await context.HttpContext.AuthenticateAsync(other).ConfigureAwait(false));
                    }
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services =>
                    services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                        other, options =>
                        {
                            options.ReportedToken = "unrelated";
                            options.UpdateItems = request =>
                            {
                                request.Items["grant"] = true;
                                request.Response.Headers["X-Other"] = "unverified";
                            };
                        }));
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);

            bool accepted = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(request, token).ConfigureAwait(false);

            Assert.That(accepted, Is.True);
            await request.Features.Get<ValidatedWssBearerToken>()!.TryPublishHeadersAsync!(static () => true)
                .ConfigureAwait(false);
            Assert.That(request.Response.Headers.ContainsKey("X-Other"), Is.False);
            Assert.That(request.Items.ContainsKey("grant"), Is.False);
            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(results.Select(result => result.None), Is.All.True);
            Assert.That(results.Select(result => result.Principal), Is.All.Null);
        }

        [Test]
        public async Task ValidationCallbacksUseGlobalReverseRegistrationOrderAndTheirOwnResponseAsync()
        {
            var context = new DefaultHttpContext();
            var responses = new WssValidationResponses(context);
            var order = new List<string>();
            var starts = new List<string>();

            void Register(string name)
            {
                context.Response.OnStarting(() =>
                {
                    starts.Add($"{context.Response.Headers["X-Scheme"]}:{name}");
                    return Task.CompletedTask;
                });
                context.Response.OnCompleted(() =>
                {
                    order.Add($"{context.Response.Headers["X-Scheme"]}:{name}");
                    return Task.CompletedTask;
                });
            }

            WssValidationResponses.ScratchResponse outer = responses.Begin();
            context.Response.Headers["X-Scheme"] = "outer";
            Register("before");
            WssValidationResponses.ScratchResponse inner = responses.Begin();
            context.Response.Headers["X-Scheme"] = "inner";
            Register("during");
            responses.Select(outer);
            Register("after");

            await responses.PublishHeadersAsync(new DefaultHttpContext().Response, [inner, outer, inner])
                .ConfigureAwait(false);
            await responses.CompleteAsync().ConfigureAwait(false);

            Assert.That(order, Is.EqualTo(new List<string> { "outer:after", "inner:during", "outer:before" }));
            Assert.That(starts, Is.EqualTo(order));
        }

        [Test]
        public async Task AcceptedSchemesPreserveAppendedHeadersFromMiddlewareAndEachOtherAsync()
        {
            var context = new DefaultHttpContext();
            var responses = new WssValidationResponses(context);
            HttpResponse handshake = new DefaultHttpContext().Response;
            handshake.Headers.Append("Vary", "Origin");
            handshake.Headers.Append("X-Trace", "middleware");
            WssValidationResponses.ScratchResponse first = responses.Begin();
            context.Response.Headers.Append("Vary", "Accept");
            context.Response.Headers.Append("X-Trace", "first");
            context.Response.Headers.ContentType = "text/plain";
            responses.Begin();
            context.Response.Headers.Append("Vary", "Ignored");
            context.Response.OnStarting(() => throw new InvalidOperationException("Rejected callback ran."));
            WssValidationResponses.ScratchResponse last = responses.Begin();
            context.Response.Headers.Append("Vary", "Accept-Encoding");
            context.Response.Headers.Append("X-Trace", "last");
            context.Response.Headers.ContentType = "application/json";
            context.Response.Headers["Upgrade"] = "ignored";

            await responses.PublishHeadersAsync(handshake, [first, last, first]).ConfigureAwait(false);

            Assert.That(handshake.Headers.Vary.ToString(), Is.EqualTo("Origin,Accept,Accept-Encoding"));
            Assert.That(handshake.Headers["X-Trace"].ToString(), Is.EqualTo("middleware,first,last"));
            Assert.That(handshake.ContentType, Is.EqualTo("application/json"));
            Assert.That(handshake.Headers.ContainsKey("Upgrade"), Is.False);
        }

        [Test]
        public async Task LateChallengeAndValidationCleanupsShareOneRegistrationOrderAsync()
        {
            const string late = "LateChallenge";
            var order = new List<string>();
            void Register(HttpResponse response, string name)
            {
                response.OnCompleted(() =>
                {
                    order.Add(name);
                    return Task.CompletedTask;
                });
            }
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        Register(context.Response, "initial");
                        context.NoResult();
                        return Task.CompletedTask;
                    },
                    OnChallenge = async context =>
                    {
                        Register(context.Response, "before");
                        await context.HttpContext.ChallengeAsync(late).ConfigureAwait(false);
                        Register(context.Response, "after");
                        context.HandleResponse();
                    }
                },
                services =>
                {
                    services.PostConfigure<AuthenticationOptions>(
                        options => options.DefaultChallengeScheme = WebApiAuthSchemes.Bearer);
                    services.AddAuthentication().AddJwtBearer(late, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = context =>
                            {
                                Register(context.Response, "late-auth");
                                return Task.CompletedTask;
                            },
                            OnChallenge = context =>
                            {
                                Register(context.Response, "challenge");
                                return Task.CompletedTask;
                            }
                        };
                    });
                });
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext request = CreateContext(scope.ServiceProvider, token);
            var response = new WssValidationResponses(request);
            response.Begin();

            Assert.That(await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(request, token)
                .ConfigureAwait(false), Is.False);
            await response.CompleteAsync().ConfigureAwait(false);

            Assert.That(order, Is.EqualTo(new List<string> { "after", "challenge", "late-auth", "before", "initial" }));
        }

        [TestCase("member", true, false)]
        [TestCase("guest", false, false)]
        [TestCase("unmapped", false, false)]
        [TestCase("cloned", true, false)]
        [TestCase("changed-clone", false, false)]
        [TestCase("member", true, true)]
        [TestCase("unmapped", false, true)]
        [TestCase("cloned", true, true)]
        [TestCase("changed-clone", false, true)]
        public async Task ValidateWssBearerTokenAsyncHonorsConfiguredPolicyAuthenticationAsync(
            string subject,
            bool accepted,
            bool explicitScheme)
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    services.AddScoped<IPolicyEvaluator, HostPolicyEvaluator>();
                    services.AddKeyedSingleton("wss-policy", "approved");
                    var policy = new AuthorizationPolicyBuilder().RequireClaim("host-policy", "approved");
                    if (explicitScheme)
                    {
                        policy.AddAuthenticationSchemes(WebApiAuthSchemes.Bearer);
                    }
                    services.AddAuthorizationBuilder().SetDefaultPolicy(policy.Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, subject);
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.That(ok, Is.EqualTo(accepted));
            Assert.That(context.User.HasClaim("host-policy", "approved"), Is.EqualTo(accepted));
            if (accepted)
            {
                AuthenticateResult scheme = await context.AuthenticateAsync(WebApiAuthSchemes.Bearer)
                    .ConfigureAwait(false);
                Assert.That(scheme.Principal!.HasClaim("host-policy", "approved"), Is.False);
            }
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncSupportsAnOptedInCustomAccessorAsync()
        {
            var accessor = new TestIsolatedAccessor();
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    if (!ReferenceEquals(accessor.HttpContext, context.HttpContext))
                    {
                        context.Fail("The custom accessor did not isolate the request.");
                    }
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services =>
                {
                    services.AddSingleton<IHttpContextAccessor>(accessor);
                    services.AddSingleton<IWssRequestContextIsolation>(accessor);
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            accessor.HttpContext = context;
            try
            {
                bool ok = await WebApiHttpsStartupContributor
                    .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);
                Assert.That(ok, Is.True);
                Assert.That(accessor.HttpContext, Is.SameAs(context));
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        [TestCase(false, true, true)]
        [TestCase(true, true, false)]
        [TestCase(false, false, false)]
        public async Task ValidateWssBearerTokenAsyncMergesOnlyExactTokenIdentitiesForPolicyAsync(
            bool disallowSupplementalClaim,
            bool matchingToken,
            bool accepted)
        {
            const string supplement = "Supplement";
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureOptions: options => options.SaveToken = false,
                configureServices: services =>
                {
                    services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                        supplement, options => options.ReportedToken = matchingToken ? token : "unrelated");
                    var policy = new AuthorizationPolicyBuilder(WebApiAuthSchemes.Bearer, supplement)
                        .RequireClaim(ClaimTypes.NameIdentifier, "member");
                    if (disallowSupplementalClaim)
                    {
                        policy.RequireAssertion(context => !context.User.HasClaim(ClaimTypes.Name, "custom"));
                    }
                    else
                    {
                        policy.RequireClaim(ClaimTypes.Name, "custom");
                    }
                    services.AddAuthorizationBuilder().SetDefaultPolicy(policy.Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.EqualTo(accepted));
                Assert.That(context.Response.StatusCode, Is.EqualTo(
                    (int)(accepted ? HttpStatusCode.OK : HttpStatusCode.Forbidden)));
                Assert.That(context.User.HasClaim(ClaimTypes.NameIdentifier, "member"), Is.EqualTo(accepted));
                Assert.That(context.User.HasClaim(ClaimTypes.Name, "custom"), Is.EqualTo(accepted));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncDoesNotShareMutableItemsWithAnUnverifiedSchemeAsync()
        {
            const string rolesKey = "verified-roles";
            bool supplementSawRoles = false;
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    context.HttpContext.Items[rolesKey] = new List<string> { "reader" };
                    return Task.CompletedTask;
                }
            };
            const string supplement = "UnverifiedSupplement";
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services =>
                {
                    services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                        supplement, options =>
                        {
                            options.ReportedToken = "unrelated";
                            options.UpdateItems = context =>
                            {
                                if (context.Items.TryGetValue(rolesKey, out object? value) &&
                                    value is List<string> roles)
                                {
                                    supplementSawRoles = true;
                                    roles.Add("other");
                                }
                            };
                        });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(WebApiAuthSchemes.Bearer, supplement)
                            .RequireAssertion(context =>
                                context.Resource is HttpContext request &&
                                request.Items.TryGetValue(rolesKey, out object? value) &&
                                value is List<string> roles &&
                                roles.SequenceEqual(s_readerOnlyRoles))
                            .Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(supplementSawRoles, Is.False);
                Assert.That(context.Items[rolesKey], Is.EqualTo(s_readerOnlyRoles));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ValidateWssBearerTokenAsyncRetainsCompletedItemsThroughAForwardingAliasAsync(
            bool customScheme)
        {
            const string rolesKey = "verified-roles";
            const string custom = "CustomCompanion";
            int callbacks = 0;
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            void SetItems(HttpContext context)
            {
                callbacks++;
                context.Items[rolesKey] = new List<string> { "reader" };
                context.Items.Remove("obsolete");
            }
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    SetItems(context.HttpContext);
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureOptions: options => options.ForwardAuthenticate = customScheme ? custom : null,
                configureServices: services =>
                {
                    if (customScheme)
                    {
                        services.AddAuthentication().AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            custom,
                            options =>
                            {
                                options.ReportedToken = token;
                                options.UpdateItems = SetItems;
                            });
                    }
                    services.AddScoped<IClaimsTransformation, WssItemsClaimsTransformation>();
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(WebApiAuthSchemes.Default).RequireAuthenticatedUser().Build());
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.Items["obsolete"] = true;
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("obsolete");

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);
            AuthenticateResult aliasResult = await context.AuthenticateAsync(WebApiAuthSchemes.Default)
                .ConfigureAwait(false);
            string? aliasToken = await context.GetTokenAsync(WebApiAuthSchemes.Default, "access_token")
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(callbacks, Is.EqualTo(1));
                Assert.That(aliasResult.Succeeded, Is.True);
                Assert.That(aliasToken, Is.EqualTo(token));
                Assert.That(context.Items[rolesKey], Is.EqualTo(s_readerOnlyRoles));
                Assert.That(context.Items["claims-transformation"], Is.EqualTo("completed"));
                Assert.That(context.Items.ContainsKey("obsolete"), Is.False);
            });
        }

        [TestCase("member", true)]
        [TestCase("guest", false)]
        public async Task ValidateWssBearerTokenAsyncResolvesDefaultPolicyForTheValidatedPrincipalAsync(
            string subject,
            bool accepted)
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                    services.AddSingleton<IAuthorizationPolicyProvider, SubjectBasedAuthorizationPolicyProvider>());
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, subject);
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "member")], "existing"));

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.That(ok, Is.EqualTo(accepted));
            Assert.That(context.Response.StatusCode, Is.EqualTo(
                (int)(accepted ? HttpStatusCode.OK : HttpStatusCode.Forbidden)));
        }

        [TestCase("requirements", null)]
        [TestCase("replacement", "limited")]
        [TestCase("cycle", null)]
        public async Task ValidateWssBearerTokenAsyncStabilizesPolicyForTheMergedIdentityAsync(
            string behavior,
            string? expectedSubject)
        {
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    services.AddAuthentication()
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            SwitchingPolicyProvider.GuestScheme, options =>
                            {
                                options.ReportedToken = token;
                                options.Subject = "guest";
                            })
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            SwitchingPolicyProvider.ReplacementScheme, options =>
                            {
                                options.ReportedToken = token;
                                options.Subject = "limited";
                            });
                    services.AddSingleton<IAuthorizationPolicyProvider>(provider =>
                        new SwitchingPolicyProvider(
                            provider.GetRequiredService<IOptions<AuthorizationOptions>>(),
                            provider.GetRequiredService<IHttpContextAccessor>(),
                            behavior));
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.EqualTo(expectedSubject != null));
                Assert.That(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, Is.EqualTo(expectedSubject));
                Assert.That(context.Response.StatusCode, Is.EqualTo(
                    (int)(expectedSubject == null ? HttpStatusCode.Forbidden : HttpStatusCode.OK)));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task OnlyFinalPolicyPathsContributeToWssExpiryAsync(bool shortenTicket)
        {
            const string target = "FinalJwt";
            var jwtExpiry = DateTimeOffset.FromUnixTimeSeconds(
                DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());
            DateTimeOffset? ticketExpiry = shortenTicket ? jwtExpiry.AddMinutes(-2) : null;
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member", jwtExpiry.UtcDateTime);
            var bootstrap = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    context.Properties.ExpiresUtc = DateTimeOffset.UnixEpoch;
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                bootstrap,
                configureServices: services =>
                {
                    services.AddAuthentication()
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            SwitchingPolicyProvider.GuestScheme, options =>
                            {
                                options.ReportedToken = token;
                                options.Subject = "guest";
                                options.ExpiresUtc = DateTimeOffset.UnixEpoch.AddDays(1);
                            })
                        .AddPolicyScheme(SwitchingPolicyProvider.ReplacementScheme, null,
                            options => options.ForwardDefault = target)
                        .AddJwtBearer(target, options =>
                        {
                            ConfigureTestJwtValidation(options);
                            options.Events = new JwtBearerEvents
                            {
                                OnTokenValidated = context =>
                                {
                                    context.Properties.ExpiresUtc = ticketExpiry;
                                    context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
                                        [new Claim(ClaimTypes.NameIdentifier, "limited")], target));
                                    return Task.CompletedTask;
                                }
                            };
                        });
                    services.AddSingleton<IAuthorizationPolicyProvider>(provider =>
                        new SwitchingPolicyProvider(
                            provider.GetRequiredService<IOptions<AuthorizationOptions>>(),
                            provider.GetRequiredService<IHttpContextAccessor>(),
                            "replacement"));
                });
            using IServiceScope scope = root.CreateScope();
            HttpContext request = CreateContext(scope.ServiceProvider, token);

            bool accepted = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(request, token).ConfigureAwait(false);

            Assert.That(accepted, Is.True);
            Assert.That(request.User.HasClaim(ClaimTypes.NameIdentifier, "limited"), Is.True);
            Assert.That(request.Features.Get<ValidatedWssBearerToken>()?.ExpiresAt,
                Is.EqualTo(ticketExpiry ?? jwtExpiry));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncReplaysOnlyRetainedSchemeItemsOnPolicyRetryAsync(
            bool requireMarker)
        {
            int retainedCalls = 0;
            var permissions = new List<string> { "reader" };
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                {
                    services.AddAuthentication()
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            ItemsRetryPolicyProvider.Retained, options =>
                            {
                                options.ReportedToken = token;
                                options.Subject = "retained";
                                options.UpdateItems = context =>
                                {
                                    retainedCalls++;
                                    context.Items["marker"] = true;
                                    context.Items["permissions"] = permissions;
                                    context.Items.Remove("obsolete");
                                };
                            })
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            ItemsRetryPolicyProvider.Dropped, options =>
                            {
                                options.ReportedToken = token;
                                options.UpdateItems = context => context.Items["dropped"] = true;
                            })
                        .AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                            ItemsRetryPolicyProvider.Added, options => options.ReportedToken = token);
                    services.AddSingleton<IAuthorizationPolicyProvider>(provider =>
                        new ItemsRetryPolicyProvider(
                            provider.GetRequiredService<IOptions<AuthorizationOptions>>(),
                            provider.GetRequiredService<IHttpContextAccessor>(),
                            requireMarker));
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.Items["obsolete"] = true;
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("obsolete");

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.EqualTo(requireMarker));
                Assert.That(retainedCalls, Is.EqualTo(1));
                Assert.That(permissions, Is.EqualTo(s_readerOnlyRoles));
                if (ok)
                {
                    Assert.That(context.Items["permissions"], Is.EqualTo(s_readerOnlyRoles));
                }
                Assert.That(context.Items.ContainsKey("marker"), Is.EqualTo(requireMarker));
                Assert.That(context.Items.ContainsKey("obsolete"), Is.EqualTo(!requireMarker));
                Assert.That(context.Items.ContainsKey("dropped"), Is.False);
            });
        }

        [TestCase("member", true)]
        [TestCase("guest", false)]
        public async Task ValidateWssBearerTokenAsyncIsolatesTheAmbientContextForCallbacksAsync(
            string subject,
            bool accepted)
        {
            var events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    await Task.Yield();
                    HttpContext? current = context.HttpContext.RequestServices
                        .GetRequiredService<IHttpContextAccessor>().HttpContext;
                    if (!ReferenceEquals(current, context.HttpContext))
                    {
                        context.Fail("The callback did not receive the isolated request.");
                        return;
                    }
                    current!.Items["identity"] = "validated";
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services => services.AddAuthorizationBuilder()
                    .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAssertion(authorization =>
                        authorization.Resource is HttpContext request &&
                        request.RequestServices.GetRequiredService<IHttpContextAccessor>().HttpContext?.User
                            .HasClaim(ClaimTypes.NameIdentifier, "member") == true).Build()));
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, subject);
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "member")], "existing"));
            context.Items["identity"] = "original";
            IHttpContextAccessor accessor = requestScope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            accessor.HttpContext = context;
            try
            {
                bool ok = await WebApiHttpsStartupContributor
                    .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

                Assert.Multiple(() =>
                {
                    Assert.That(ok, Is.EqualTo(accepted));
                    Assert.That(accessor.HttpContext, Is.SameAs(context));
                    Assert.That(context.Items["identity"], Is.EqualTo(accepted ? "validated" : "original"));
                    Assert.That(context.Response.StatusCode, Is.EqualTo(
                        (int)(accepted ? HttpStatusCode.OK : HttpStatusCode.Forbidden)));
                });
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncAcceptsClonedAuthenticationTicketAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                    services.AddScoped<IAuthenticationService, CloningAuthenticationService>(),
                configureOptions: options => options.SaveToken = false);
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, Is.EqualTo("member"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncAuthorizesOnlyTheSubProtocolPrincipalAsync()
        {
            var events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    context.HttpContext.Items["identity"] = "validated";
                    return Task.CompletedTask;
                }
            };
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                events,
                configureServices: services => services.AddAuthorizationBuilder()
                    .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireClaim("permission", "allowed").Build()));
            using IServiceScope requestScope = rootProvider.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            var originalUser = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("permission", "allowed")], "Existing"));
            context.User = originalUser;
            context.Request.Headers.Authorization = "Bearer original";
            context.Items["identity"] = "original";

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.False);
                Assert.That(context.Response.StatusCode, Is.EqualTo((int)HttpStatusCode.Forbidden));
                Assert.That(context.User, Is.SameAs(originalUser));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo("Bearer original"));
                Assert.That(context.Items["identity"], Is.EqualTo("original"));
            });
        }

        [TestCase("presented", true, false)]
        [TestCase("different", false, false)]
        [TestCase(null, false, false)]
        [TestCase("presented", true, true)]
        [TestCase("different", false, true)]
        [TestCase(null, false, true)]
        public async Task ValidateWssBearerTokenAsyncRequiresExactTokenFromCustomHandlerAsync(
            string? reportedToken,
            bool accepted,
            bool forwarded)
        {
            const string token = "presented";
            const string forwardedScheme = "CustomForwardTarget";
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorization();
            AuthenticationBuilder auth = services.AddAuthentication();
            if (forwarded)
            {
                auth.AddJwtBearer(WebApiAuthSchemes.Bearer, options => options.ForwardAuthenticate = forwardedScheme);
            }
            auth.AddScheme<ReportedTokenOptions, ReportingBearerHandler>(
                forwarded ? forwardedScheme : WebApiAuthSchemes.Bearer,
                options => options.ReportedToken = reportedToken);
            WebApiHttpsStartupContributor.ConfigureIsolatedWssAuthentication(services);

            using ServiceProvider rootProvider = services.BuildServiceProvider();
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.Items["unrelated"] = "preserve";
            WssRequestItemsSnapshot.GetOrCreate(context);
            context.CaptureWssPreAuthenticationItem("unrelated");
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, "original")], "Original"));
            ClaimsPrincipal originalUser = context.User;
            context.Request.Headers.Authorization = "Bearer original";
            context.Items["identity"] = "original";
            context.Items["header-only"] = "original";

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.EqualTo(accepted));
                if (accepted)
                {
                    Assert.That(context.User.Identity?.Name, Is.EqualTo("custom"));
                    Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {token}"));
                    Assert.That(context.Items["identity"], Is.EqualTo("custom"));
                    Assert.That(context.Items["validated-authorization"], Is.EqualTo($"Bearer {token}"));
                    Assert.That(context.Items.ContainsKey("header-only"), Is.False);
                }
                else
                {
                    Assert.That(context.Response.StatusCode, Is.EqualTo((int)HttpStatusCode.Unauthorized));
                    Assert.That(context.User, Is.SameAs(originalUser));
                    Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo("Bearer original"));
                    Assert.That(context.Items["identity"], Is.EqualTo("original"));
                    Assert.That(context.Items.ContainsKey("validated-authorization"), Is.False);
                    Assert.That(context.Items["header-only"], Is.EqualTo("original"));
                }
                Assert.That(context.Items["unrelated"], Is.EqualTo("preserve"));
            });
        }

        [TestCase(nameof(JwtBearerOptions.ForwardAuthenticate), true, false)]
        [TestCase(nameof(JwtBearerOptions.ForwardDefaultSelector), true, false)]
        [TestCase(nameof(JwtBearerOptions.ForwardDefault), true, false)]
        [TestCase(nameof(JwtBearerOptions.ForwardAuthenticate), false, false)]
        [TestCase(nameof(JwtBearerOptions.ForwardAuthenticate), true, true)]
        public async Task ValidateWssBearerTokenAsyncTracksForwardedJwtWithoutSavedTokenAsync(
            string forwardingOption,
            bool matchingToken,
            bool throughPolicyScheme)
        {
            const string forwardedScheme = "ForwardedJwt";
            const string policyScheme = "ForwardedPolicy";
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "bob");
            string selectedToken = matchingToken
                ? token
                : CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services => services.AddAuthentication()
                    .AddPolicyScheme(policyScheme, null, options => options.ForwardDefault = forwardedScheme)
                    .AddJwtBearer(forwardedScheme, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.SaveToken = false;
                        options.Events = new JwtBearerEvents
                        {
                            OnMessageReceived = context =>
                            {
                                context.Token = selectedToken;
                                return Task.CompletedTask;
                            }
                        };
                    }),
                configureOptions: options =>
                {
                    // The initial scheme cannot validate this audience; the target must do the work.
                    options.TokenValidationParameters.ValidAudience = "different-audience";
                    switch (forwardingOption)
                    {
                        case nameof(JwtBearerOptions.ForwardAuthenticate):
                            options.ForwardAuthenticate = throughPolicyScheme ? policyScheme : forwardedScheme;
                            break;
                        case nameof(JwtBearerOptions.ForwardDefaultSelector):
                            options.ForwardDefaultSelector = context =>
                                context.Request.Path == "/wss" && context.User.HasClaim("tenant", "expected")
                                    ? forwardedScheme
                                    : null;
                            break;
                        case nameof(JwtBearerOptions.ForwardDefault):
                            options.ForwardDefault = forwardedScheme;
                            break;
                    }
                });
            using IServiceScope requestScope = rootProvider.CreateScope();
            HttpContext context = CreateContext(requestScope.ServiceProvider, token);
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant", "expected")], "Existing"));
            ClaimsPrincipal originalUser = context.User;
            context.Request.Path = "/wss";
            context.Request.Headers.Authorization = "Bearer original";

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, token).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.EqualTo(matchingToken));
                if (matchingToken)
                {
                    Assert.That(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, Is.EqualTo("bob"));
                    Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {token}"));
                }
                else
                {
                    Assert.That(context.User, Is.SameAs(originalUser));
                    Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo("Bearer original"));
                }
            });
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task PublishedForwardingPathPreservesHostPropertiesWithoutPrivateStateAsync(
            bool earlySuccess,
            bool saveToken)
        {
            const string alias = "ForwardingAlias";
            const string leaf = "LeafJwt";
            var items = new ReadOnlyDictionary<string, string?>(
                new Dictionary<string, string?> { ["tenant"] = "west" });
            var parameters = new ReadOnlyDictionary<string, object?>(
                new Dictionary<string, object?> { ["source"] = "application" });
            var supplied = new AuthenticationProperties(items, parameters);
            using ServiceProvider root = BuildServiceProviderWithBearerAuth(
                configureOptions: options => options.ForwardAuthenticate = alias,
                configureServices: services => services.AddAuthentication()
                    .AddPolicyScheme(alias, null, options => options.ForwardDefault = leaf)
                    .AddJwtBearer(leaf, options =>
                    {
                        ConfigureTestJwtValidation(options);
                        options.SaveToken = saveToken;
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = context =>
                            {
                                context.Properties = supplied;
                                if (earlySuccess)
                                {
                                    context.Success();
                                }
                                return Task.CompletedTask;
                            }
                        };
                    }));
            using IServiceScope scope = root.CreateScope();
            string token = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "member");
            HttpContext context = CreateContext(scope.ServiceProvider, token);

            Assert.That(await WebApiHttpsStartupContributor.ValidateWssBearerTokenAsync(context, token)
                .ConfigureAwait(false), Is.True);
            foreach (string scheme in new[] { WebApiAuthSchemes.Bearer, alias, leaf })
            {
                AuthenticateResult result = await context.AuthenticateAsync(scheme).ConfigureAwait(false);
                string? saved = await context.GetTokenAsync(scheme, "access_token").ConfigureAwait(false);
                Assert.That(result.Succeeded, Is.True, scheme);
                Assert.That(result.Principal!.HasClaim(ClaimTypes.NameIdentifier, "member"), Is.True);
                Assert.That(saved, Is.EqualTo(saveToken ? token : null));
                Assert.That(result.Properties!.Parameters, Is.EquivalentTo(parameters));
                Assert.That(result.Properties.Items["tenant"], Is.EqualTo("west"));
                if (!saveToken)
                {
                    Assert.That(result.Properties.Items, Is.EquivalentTo(items));
                }
            }
            Assert.That(supplied.Items, Has.Count.EqualTo(1));
            Assert.That(supplied.Parameters, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncAppliesClaimsTransformationAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureServices: services =>
                    services.AddSingleton<IClaimsTransformation, TestClaimsTransformation>());
            using IServiceScope requestScope = rootProvider.CreateScope();
            string validToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: validToken);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, validToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(context.User.FindFirst("transformed")?.Value, Is.EqualTo("true"));
            });
        }

        [Test]
        public async Task ValidateWssBearerTokenAsyncAuthenticatesWhenSaveTokenIsDisabledAsync()
        {
            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(
                configureOptions: o => o.SaveToken = false);
            using IServiceScope requestScope = rootProvider.CreateScope();
            string validToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: validToken);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, validToken)
                .ConfigureAwait(false);

            Claim? subClaim = context.User.FindFirst(JwtRegisteredClaimNames.Sub)
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier);
            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(subClaim?.Value, Is.EqualTo("alice"));
                Assert.That(context.Request.Headers.Authorization.ToString(), Is.EqualTo($"Bearer {validToken}"));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateWssBearerTokenAsyncPreservesWebSocketStatusWithoutAllowingAcceptAsync(
            bool isWebSocketRequest)
        {
            bool? observedIsWebSocketRequest = null;
            bool acceptThrewNotSupported = false;

            var events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    observedIsWebSocketRequest = ctx.HttpContext.WebSockets.IsWebSocketRequest;
                    try
                    {
                        _ = await ctx.HttpContext.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                    }
                    catch (NotSupportedException)
                    {
                        acceptThrewNotSupported = true;
                    }
                }
            };

            using ServiceProvider rootProvider = BuildServiceProviderWithBearerAuth(events);
            using IServiceScope requestScope = rootProvider.CreateScope();
            string validToken = CreateJwt(s_signingKeyBytes, TestIssuer, TestAudience, "alice");
            HttpContext context = CreateContext(requestScope.ServiceProvider, accessToken: validToken);
            var stubWebSocketFeature = new StubWebSocketFeature(isWebSocketRequest);
            context.Features.Set<IHttpWebSocketFeature>(stubWebSocketFeature);

            bool ok = await WebApiHttpsStartupContributor
                .ValidateWssBearerTokenAsync(context, validToken)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ok, Is.True);
                Assert.That(observedIsWebSocketRequest, Is.EqualTo(isWebSocketRequest));
                Assert.That(acceptThrewNotSupported, Is.True);
                Assert.That(stubWebSocketFeature.AcceptCalled, Is.False);
            });
        }

        private static ServiceProvider BuildServiceProviderWithBearerAuth(
            JwtBearerEvents? events = null,
            Action<IServiceCollection>? configureServices = null,
            Action<JwtBearerOptions>? configureOptions = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorization();
            services.AddOpcUa().AddWebApiBearerAuth(o =>
            {
                ConfigureTestJwtValidation(o);
                if (events != null)
                {
                    o.Events = events;
                }
                configureOptions?.Invoke(o);
            });
            configureServices?.Invoke(services);
            WebApiHttpsStartupContributor.ConfigureIsolatedWssAuthentication(services);
            return services.BuildServiceProvider();
        }

        private static void ConfigureTestJwtValidation(JwtBearerOptions options)
        {
            options.RequireHttpsMetadata = false;
            options.TokenValidationParameters = new TokenValidationParameters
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

        private static X509Certificate2 CreateSelfSignedClientCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=wss-client-test",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        }

        /// <summary>
        /// Simulates Kestrel deferred TLS client-certificate state where
        /// <see cref="ClientCertificate"/> starts <c>null</c> until
        /// <see cref="GetClientCertificateAsync"/> retrieves it.
        /// </summary>
        private sealed class StubTlsConnectionFeature : ITlsConnectionFeature
        {
            private readonly X509Certificate2 m_certificate;

            public StubTlsConnectionFeature(X509Certificate2 certificate)
            {
                m_certificate = certificate;
            }

            public X509Certificate2? ClientCertificate { get; set; }

            public Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken cancellationToken)
            {
                return Task.FromResult<X509Certificate2?>(ClientCertificate ?? m_certificate);
            }
        }

        private sealed class StubWebSocketFeature : IHttpWebSocketFeature
        {
            public StubWebSocketFeature(bool isWebSocketRequest)
            {
                IsWebSocketRequest = isWebSocketRequest;
            }

            public bool IsWebSocketRequest { get; }

            public bool AcceptCalled { get; private set; }

            public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
            {
                AcceptCalled = true;
                throw new InvalidOperationException("Underlying WebSocket feature must never be accepted.");
            }
        }

        private sealed class TestClaimsTransformation : IClaimsTransformation
        {
            public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
            {
                var identity = new ClaimsIdentity([new Claim("transformed", "true")], "Transform");
                ClaimsPrincipal clone = principal.Clone();
                clone.AddIdentity(identity);
                return Task.FromResult(clone);
            }
        }

        private sealed class RejectingJwtBearerHandler(
            IOptionsMonitor<JwtBearerOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : JwtBearerHandler(options, logger, encoder)
        {
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                return Task.FromResult(AuthenticateResult.Fail("Rejected by the registered JWT handler."));
            }
        }

        private sealed class RejectingAuthenticationService(
            IAuthenticationSchemeProvider schemes,
            IAuthenticationHandlerProvider handlers,
            IClaimsTransformation transform,
            IOptions<AuthenticationOptions> options) : AuthenticationService(schemes, handlers, transform, options)
        {
            public override Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            {
                return Task.FromResult(AuthenticateResult.Fail("Rejected by the host authentication service."));
            }
        }

        private sealed class CloningAuthenticationService(
            IAuthenticationSchemeProvider schemes,
            IAuthenticationHandlerProvider handlers,
            IClaimsTransformation transform,
            IOptions<AuthenticationOptions> options) : AuthenticationService(schemes, handlers, transform, options)
        {
            public override async Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            {
                AuthenticateResult result = await base.AuthenticateAsync(context, scheme).ConfigureAwait(false);
                return result.Clone();
            }
        }

        private sealed class SubjectBasedAuthorizationPolicyProvider(
            IOptions<AuthorizationOptions> options,
            IHttpContextAccessor accessor) : DefaultAuthorizationPolicyProvider(options), IAuthorizationPolicyProvider
        {
            Task<AuthorizationPolicy> IAuthorizationPolicyProvider.GetDefaultPolicyAsync()
            {
                AuthorizationPolicyBuilder policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser();
                if (accessor.HttpContext?.User.HasClaim(ClaimTypes.NameIdentifier, "member") != true)
                {
                    policy.RequireClaim("permission", "allowed");
                }
                return Task.FromResult(policy.Build());
            }
        }

        private sealed class HostPolicyEvaluator(IAuthorizationService authorization) : IPolicyEvaluator
        {
            private readonly PolicyEvaluator m_inner = new(authorization);

            public async Task<AuthenticateResult> AuthenticateAsync(AuthorizationPolicy policy, HttpContext context)
            {
                AuthenticateResult result = await m_inner.AuthenticateAsync(policy, context).ConfigureAwait(false);
                if (result.Principal?.Identity is not ClaimsIdentity identity)
                {
                    return result;
                }
                if (identity.HasClaim(ClaimTypes.NameIdentifier, "unmapped"))
                {
                    result.Principal.AddIdentity(
                        new ClaimsIdentity([new Claim("host-policy", "approved")], "another-source"));
                    return result;
                }
                string? subject = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (subject is not ("member" or "cloned" or "changed-clone"))
                {
                    return AuthenticateResult.Fail("The listener policy did not approve the subject.");
                }
                identity.AddClaim(new Claim("host-policy",
                    context.RequestServices.GetRequiredKeyedService<string>("wss-policy")));
                if (subject is "cloned" or "changed-clone")
                {
                    ClaimsIdentity clone = identity.Clone();
                    if (subject == "changed-clone")
                    {
                        clone.AddClaim(new Claim("unverified", "extra"));
                    }
                    return AuthenticateResult.Success(new AuthenticationTicket(
                        new ClaimsPrincipal(clone), result.Properties, result.Ticket!.AuthenticationScheme));
                }
                return result;
            }

            public Task<PolicyAuthorizationResult> AuthorizeAsync(
                AuthorizationPolicy policy, AuthenticateResult authenticationResult,
                HttpContext context, object? resource)
            {
                return m_inner.AuthorizeAsync(policy, authenticationResult, context, resource);
            }
        }

        private sealed class SwitchingPolicyProvider(
            IOptions<AuthorizationOptions> options,
            IHttpContextAccessor accessor,
            string behavior) : DefaultAuthorizationPolicyProvider(options), IAuthorizationPolicyProvider
        {
            public const string GuestScheme = "GuestPolicy";
            public const string ReplacementScheme = "ReplacementPolicy";

            Task<AuthorizationPolicy> IAuthorizationPolicyProvider.GetDefaultPolicyAsync()
            {
                string? subject = accessor.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                string scheme = subject switch
                {
                    "guest" when behavior != "requirements" => ReplacementScheme,
                    "limited" when behavior == "replacement" => ReplacementScheme,
                    _ => GuestScheme
                };
                AuthorizationPolicyBuilder policy = new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser();
                if (subject == "guest" && behavior == "requirements")
                {
                    policy.RequireClaim("permission", "allowed");
                }
                if (subject == "limited" && behavior == "replacement")
                {
                    policy.RequireClaim(ClaimTypes.NameIdentifier, "limited");
                }
                return Task.FromResult(policy.Build());
            }
        }

        private sealed class ItemsRetryPolicyProvider(
            IOptions<AuthorizationOptions> options,
            IHttpContextAccessor accessor,
            bool requireMarker) : DefaultAuthorizationPolicyProvider(options), IAuthorizationPolicyProvider
        {
            public const string Retained = "RetainedItems";
            public const string Dropped = "DroppedItems";
            public const string Added = "AddedItems";

            Task<AuthorizationPolicy> IAuthorizationPolicyProvider.GetDefaultPolicyAsync()
            {
                AuthorizationPolicyBuilder policy;
                if (accessor.HttpContext?.User.HasClaim(ClaimTypes.NameIdentifier, "retained") == true)
                {
                    if (accessor.HttpContext.Items.ContainsKey("dropped"))
                    {
                        ((List<string>)accessor.HttpContext.Items["permissions"]!).Add("writer");
                    }
                    policy = new AuthorizationPolicyBuilder(Retained, Added).RequireAssertion(context =>
                        context.Resource is HttpContext request &&
                        (requireMarker
                            ? request.Items.ContainsKey("marker") &&
                                request.Items["permissions"] is List<string> roles &&
                                roles.SequenceEqual(s_readerOnlyRoles) &&
                                !request.Items.ContainsKey("obsolete") &&
                                !request.Items.ContainsKey("dropped")
                            : !request.Items.ContainsKey("marker")));
                }
                else
                {
                    policy = new AuthorizationPolicyBuilder(Retained, Dropped).RequireAuthenticatedUser();
                }
                return Task.FromResult(policy.Build());
            }
        }

        private sealed class TestIsolatedAccessor : IHttpContextAccessor, IWssRequestContextIsolation
        {
            private readonly WssHttpContextAccessor m_inner = new();

            public HttpContext? HttpContext
            {
                get => m_inner.HttpContext;
                set => m_inner.HttpContext = value;
            }

            public IDisposable? Enter(HttpContext context)
            {
                return m_inner.Enter(context);
            }
        }

        private sealed class RejectingAuthenticationHandlerProvider(
            RejectingJwtBearerHandler handler) : IAuthenticationHandlerProvider
        {
            public async Task<IAuthenticationHandler?> GetHandlerAsync(HttpContext context, string authenticationScheme)
            {
                await handler.InitializeAsync(
                    new AuthenticationScheme(authenticationScheme, null, typeof(RejectingJwtBearerHandler)),
                    context).ConfigureAwait(false);
                return handler;
            }
        }

        private sealed class RefuseReentryIsolation(bool throwOnReentry) : IWssRequestContextIsolation
        {
            private readonly WssHttpContextAccessor m_accessor = new();
            private bool m_entered;

            public IDisposable? Enter(HttpContext context)
            {
                if (!m_entered)
                {
                    m_entered = true;
                    return m_accessor.Enter(context);
                }
                return throwOnReentry ? throw new InvalidOperationException("Re-entry unavailable.") : null;
            }
        }

        private sealed class ValidationDisposalProbe : IAsyncDisposable
        {
            public bool Disposed { get; private set; }

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }

        private sealed class FailingAsyncDisposable : IAsyncDisposable
        {
            public const string ErrorMessage = "Test scope disposal failed.";

            public ValueTask DisposeAsync()
            {
                return ValueTask.FromException(new InvalidOperationException(ErrorMessage));
            }
        }

        private sealed class ReportedTokenOptions : AuthenticationSchemeOptions
        {
            public string? ReportedToken { get; set; }

            public DateTimeOffset? ExpiresUtc { get; set; }

            public string? Subject { get; set; }

            public Action<HttpContext>? UpdateItems { get; set; }
        }

        private sealed class ReportingBearerHandler(
            IOptionsMonitor<ReportedTokenOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : AuthenticationHandler<ReportedTokenOptions>(options, logger, encoder),
            IWssBearerTokenHandler
        {
            public bool TryGetValidatedTokenExpiry(string accessToken, out DateTimeOffset expiresAt)
            {
                expiresAt = DateTimeOffset.UtcNow.AddHours(1);
                return string.Equals(Options.ReportedToken, accessToken, StringComparison.Ordinal);
            }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                Context.Items["identity"] = "custom";
                Context.Items["validated-authorization"] = Request.Headers.Authorization.ToString();
                Context.Items.Remove("header-only");
                Options.UpdateItems?.Invoke(Context);
                var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "custom")], Scheme.Name);
                if (Options.Subject is { } subject)
                {
                    identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subject));
                }
                var principal = new ClaimsPrincipal(identity);
                var properties = new AuthenticationProperties { ExpiresUtc = Options.ExpiresUtc };
                if (Options.ReportedToken is { } reportedToken)
                {
                    properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = reportedToken }]);
                }
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(principal, properties, Scheme.Name)));
            }
        }
    }
}
