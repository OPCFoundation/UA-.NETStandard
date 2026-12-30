// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.CookiePolicy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Opc.Ua.Bindings.WebApi;
using Opc.Ua.Bindings.WebApi.Authentication;
using Opc.Ua.Identity;

namespace Opc.Ua.Bindings.Https.WebApi.Tests
{
    /// <summary>
    /// The <c>AddWebApi*Auth()</c> opt-ins register their schemes on the
    /// application container while the listener serves the REST routes
    /// from its own Kestrel host and container. These tests drive the
    /// opt-ins through a real <see cref="HttpsTransportListener"/> so a
    /// listener that does not enforce the configured credential fails.
    /// </summary>
    public sealed partial class RealHttpsListenerIntegrationTests
    {
        private const string kJwtIssuer = "https://issuer.example";
        private const string kJwtAudience = "opcua-rest";
        private static readonly byte[] s_jwtSigningKey = RandomNumberGenerator.GetBytes(64);
        private static readonly string[] s_expectedUsers = ["alice", "alice"];

        [TestCase("basic", "none", HttpStatusCode.Unauthorized)]
        [TestCase("basic", "basic-wrong", HttpStatusCode.Unauthorized)]
        [TestCase("basic", "bearer-valid", HttpStatusCode.Unauthorized)]
        [TestCase("basic", "basic-valid", HttpStatusCode.OK)]
        [TestCase("bearer", "none", HttpStatusCode.Unauthorized)]
        [TestCase("bearer", "bearer-bogus", HttpStatusCode.Unauthorized)]
        [TestCase("bearer", "bearer-forged", HttpStatusCode.Unauthorized)]
        [TestCase("bearer", "basic-valid", HttpStatusCode.Unauthorized)]
        [TestCase("bearer", "bearer-valid", HttpStatusCode.OK)]
        [TestCase("mtls", "none", HttpStatusCode.Unauthorized)]
        [TestCase("mtls", "basic-valid", HttpStatusCode.Unauthorized)]
        [TestCase("mtls", "client-cert", HttpStatusCode.OK)]
        public async Task AuthOptInIsEnforcedByRealHttpsListenerAsync(
            string authMode,
            string credential,
            HttpStatusCode expectedStatus)
        {
            using X509Certificate2? clientCertificate = credential == "client-cert"
                ? CreateClientCertificate()
                : null;
            await using AuthListener listener = await OpenAuthListenerAsync(authMode, clientCertificate)
                .ConfigureAwait(false);

            using HttpResponseMessage response = await listener
                .PostReadAsync(CreateAuthorizationHeader(credential))
                .ConfigureAwait(false);

            Assert.That(response.StatusCode, Is.EqualTo(expectedStatus));
            if (expectedStatus == HttpStatusCode.OK)
            {
                Assert.That(listener.Callback.LastRequest, Is.InstanceOf<ReadRequest>());
                return;
            }

            Assert.That(listener.Callback.LastRequest, Is.Null,
                "A request without a valid credential must not reach the server.");
            string[] challenges = [.. response.Headers.WwwAuthenticate.Select(h => h.Scheme)];
            switch (authMode)
            {
                case "basic":
                    Assert.That(challenges, Does.Contain("Basic"));
                    break;
                case "bearer":
                    Assert.That(challenges, Does.Contain("Bearer"));
                    break;
            }
        }

        [TestCase("basic", "none", HttpStatusCode.Unauthorized)]
        [TestCase("basic", "basic-wrong", HttpStatusCode.Unauthorized)]
        [TestCase("basic", "basic-valid", HttpStatusCode.OK)]
        [TestCase("bearer", "none", HttpStatusCode.Unauthorized)]
        [TestCase("bearer", "bearer-valid", HttpStatusCode.OK)]
        public async Task OpenApiDocumentIsEnforcedLikeTheServiceRoutesOnRealHttpsListenerAsync(
            string authMode,
            string credential,
            HttpStatusCode expectedStatus)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                authMode,
                configureWebApi: options => options.OpenApiDocumentPath = "/openapi.json")
                .ConfigureAwait(false);

            using HttpResponseMessage response = await listener
                .GetAsync("/openapi.json", CreateAuthorizationHeader(credential))
                .ConfigureAwait(false);

            Assert.That(response.StatusCode, Is.EqualTo(expectedStatus));
            if (expectedStatus == HttpStatusCode.OK)
            {
                string document = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(document, Does.Contain("\"operationId\":\"Read\""));
                return;
            }

            string[] challenges = [.. response.Headers.WwwAuthenticate.Select(h => h.Scheme)];
            Assert.That(challenges, Does.Contain(authMode == "basic" ? "Basic" : "Bearer"));
        }

        [Test]
        public async Task OpenApiDocumentIsNotServedUnlessConfiguredOnRealHttpsListenerAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync("basic").ConfigureAwait(false);

            using HttpResponseMessage response = await listener
                .GetAsync("/openapi.json", CreateAuthorizationHeader("basic-valid"))
                .ConfigureAwait(false);

            Assert.That(response.StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
        }

        [Test]
        public async Task CustomBearerChallengeIsNotOverwrittenOnRealHttpsListenerAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync("bearer-custom-challenge")
                .ConfigureAwait(false);

            using HttpResponseMessage response = await listener
                .PostReadAsync(authorization: null)
                .ConfigureAwait(false);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(body, Is.EqualTo("custom challenge"));
            Assert.That(listener.Callback.LastRequest, Is.Null);
        }

        [Test]
        public async Task ListenerHostWithoutReplayedSchemeFailsClosedAsync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(m_telemetry!);
            services.AddOpcUa()
                .AddWebApiTransport()
                .AddWebApiBasicAuth((_, _) => Task.FromResult<ClaimsPrincipal?>(null));
            await using ServiceProvider provider = services.BuildServiceProvider();
            WebApiHttpsStartupContributor contributor =
                provider.GetRequiredService<WebApiHttpsStartupContributor>();

            // A listener host whose services never went through the
            // contributor's ConfigureServices (no replayed scheme).
            await using ServiceProvider listenerServices = new ServiceCollection()
                .AddLogging()
                .AddRouting()
                .BuildServiceProvider();
            var factory = new HttpsTransportListenerFactory();
            factory.StartupContributors.Add(contributor);
            await using var listener = (HttpsTransportListener)factory.Create(m_telemetry!);

            InvalidOperationException? ex = Assert.Throws<InvalidOperationException>(
                () => contributor.Configure(new ApplicationBuilder(listenerServices), listener));
            Assert.That(ex!.Message, Does.Contain(Opc.Ua.Bindings.WebApi.Authentication.WebApiAuthSchemes.Basic));
        }

        [Test]
        public async Task SharedHostSettingsDistinguishContributorInstancesAsync()
        {
            IServiceMessageContext messageContext = ServiceMessageContext.CreateEmpty(m_telemetry!);
            var first = new WebApiHttpsStartupContributor(new WebApiServer(messageContext, "first"));
            var second = new WebApiHttpsStartupContributor(new WebApiServer(messageContext, "second"));

            await using HttpsTransportListener firstListener = CreateListener(first);
            await using HttpsTransportListener sameListener = CreateListener(first);
            await using HttpsTransportListener otherListener = CreateListener(second);

            Assert.That(
                sameListener.GetSharedHostSettings(),
                Is.EqualTo(firstListener.GetSharedHostSettings()),
                "Listeners wired with the same contributor instance may share a host.");
            Assert.That(
                otherListener.GetSharedHostSettings(),
                Is.Not.EqualTo(firstListener.GetSharedHostSettings()),
                "A shared host only registers the first listener's contributor services, so " +
                "a listener with another contributor instance (e.g. other REST auth) must not share it.");

            HttpsTransportListener CreateListener(WebApiHttpsStartupContributor contributor)
            {
                var factory = new HttpsTransportListenerFactory();
                factory.StartupContributors.Add(contributor);
                return (HttpsTransportListener)factory.Create(m_telemetry!);
            }
        }

        [Test]
        public async Task ScopedIdentityProviderResolvesPerRequestOnRealHttpsListenerAsync()
        {
            var recorder = new IdentityProviderRecorder();
            await using AuthListener listener = await OpenAuthListenerAsync(
                "basic",
                configureServices: services =>
                {
                    services.AddSingleton(recorder);
                    services.AddScoped<ScopedDependency>();
                    services.AddScoped<ISessionlessIdentityProvider, RecordingIdentityProvider>();
                }).ConfigureAwait(false);
            AuthenticationHeaderValue? credential = CreateAuthorizationHeader("basic-valid");

            for (int ii = 0; ii < 2; ii++)
            {
                using HttpResponseMessage response = await listener
                    .PostReadAsync(credential)
                    .ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            Assert.That(recorder.Users, Is.EqualTo(s_expectedUsers),
                "The application's provider must see the principal authenticated on the listener.");
            Assert.That(recorder.Dependencies.Distinct().Count(), Is.EqualTo(2),
                "A scoped provider must get a fresh scope per request.");
            // The request scope is disposed after the response is sent.
            Assert.That(() => recorder.Dependencies.All(d => d.Disposed), Is.True.After(5000, 50),
                "The per-request application scope must be disposed with the request.");
        }

        [Test]
        public async Task DiscoveryStaysAnonymousWhenAuthIsEnabledOnRealHttpsListenerAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync("basic").ConfigureAwait(false);

            using HttpResponseMessage response = await listener
                .PostAsync(
                    "/findservers",
                    new FindServersRequest
                    {
                        RequestHeader = new RequestHeader { RequestHandle = 1, Timestamp = DateTime.UtcNow }
                    },
                    authorization: null)
                .ConfigureAwait(false);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(listener.Callback.LastRequest, Is.InstanceOf<FindServersRequest>());
        }

        [TestCase("basic", "none", false)]
        [TestCase("basic", "basic-wrong", false)]
        [TestCase("basic", "bearer-valid", false)]
        [TestCase("basic", "basic-valid", true)]
        [TestCase("bearer", "none", false)]
        [TestCase("bearer", "bearer-bogus", false)]
        [TestCase("bearer", "bearer-forged", false)]
        [TestCase("bearer", "basic-valid", false)]
        [TestCase("bearer", "bearer-valid", true)]
        [TestCase("mtls", "none", false)]
        [TestCase("mtls", "basic-valid", false)]
        [TestCase("mtls", "client-cert", true)]
        public async Task PlainOpenApiWebSocketUpgradeIsEnforcedLikeTheRestRoutesAsync(
            string authMode,
            string credential,
            bool expectOpen)
        {
            var identities = new UpstreamIdentityProvider();
            using X509Certificate2? clientCertificate = credential == "client-cert"
                ? CreateClientCertificate()
                : null;
            await using AuthListener listener = await OpenAuthListenerAsync(
                authMode,
                clientCertificate,
                configureServices: services => services.AddSingleton<ISessionlessIdentityProvider>(identities))
                .ConfigureAwait(false);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApi, CreateAuthorizationHeader(credential))
                .ConfigureAwait(false);

            Assert.That(listener.Upgrade.HasAuthorizationHeader,
                Is.EqualTo(credential is not ("none" or "client-cert")));
            Assert.That(listener.Upgrade.HasClientCertificate, Is.EqualTo(credential == "client-cert"));

            if (!expectOpen)
            {
                Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
                Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(listener.Callback.LastRequest, Is.Null,
                    "An upgrade without a valid credential must not reach the server.");
                string[] challenges = [.. socket.HttpResponseHeaders?
                    .Where(h => string.Equals(h.Key, "WWW-Authenticate", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(h => h.Value)
                    .Select(v => v.Split(' ')[0]) ??
                    []];
                switch (authMode)
                {
                    case "basic":
                        Assert.That(challenges, Does.Contain("Basic"));
                        break;
                    case "bearer":
                        Assert.That(challenges, Does.Contain("Bearer"));
                        break;
                }
                return;
            }

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open));
            Assert.That(socket.SubProtocol, Is.EqualTo(Profiles.OpcUaWsSubProtocolOpenApi));
            IServiceResponse response = await listener
                .SendWebSocketRequestAsync(
                    socket,
                    new ReadRequest
                    {
                        RequestHeader = new RequestHeader { RequestHandle = 7, Timestamp = DateTime.UtcNow }
                    })
                .ConfigureAwait(false);

            Assert.That(response, Is.InstanceOf<ReadResponse>());
            Assert.That(listener.Callback.LastRequest, Is.InstanceOf<ReadRequest>());
            Assert.That(identities.LastAuthenticated, Is.True,
                "The identity provider must see the principal authenticated on the upgrade.");
            Assert.That(listener.Callback.LastChannelContext!.UpstreamIdentity, Is.Not.Null);
            Assert.That(
                listener.Callback.LastChannelContext!.UpstreamIdentity,
                Is.SameAs(identities.LastIdentity),
                "The channel must carry the identity mapped from the upgrade's principal.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TokenOpenApiWebSocketUpgradeWithoutAuthorizationHeaderCarriesUpstreamIdentityAsync(
            bool offerBaseProtocol)
        {
            var identities = new UpstreamIdentityProvider();
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureServices: services => services.AddSingleton<ISessionlessIdentityProvider>(identities))
                .ConfigureAwait(false);

            string subProtocol = Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey);
            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(
                    subProtocol,
                    authorization: null,
                    firstSubProtocol: offerBaseProtocol ? Profiles.OpcUaWsSubProtocolOpenApi : null)
                .ConfigureAwait(false);
            Assert.That(listener.Upgrade.HasAuthorizationHeader, Is.False);
            Assert.That(listener.Upgrade.HasClientCertificate, Is.False);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open));
            Assert.That(socket.SubProtocol, Is.EqualTo(offerBaseProtocol
                ? Profiles.OpcUaWsSubProtocolOpenApi
                : subProtocol));
            IServiceResponse response = await listener
                .SendWebSocketRequestAsync(
                    socket,
                    new ReadRequest
                    {
                        RequestHeader = new RequestHeader { RequestHandle = 8, Timestamp = DateTime.UtcNow }
                    })
                .ConfigureAwait(false);

            Assert.That(response, Is.InstanceOf<ReadResponse>());
            Assert.That(identities.LastAuthenticated, Is.True);
            Assert.That(
                listener.Callback.LastChannelContext!.UpstreamIdentity,
                Is.SameAs(identities.LastIdentity));
        }

        [Test]
        public async Task TokenOpenApiWebSocketUpgradeKeepsValidationScopeAliveForIdentityResolutionAsync()
        {
            var identities = new ValidationScopeIdentityProvider();
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureServices: services => services.AddSingleton<ISessionlessIdentityProvider>(identities),
                configureListenerServices: services => services.AddScoped<ValidationScopeProbe>(),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        context.HttpContext.Items[typeof(ValidationScopeProbe)] =
                            context.HttpContext.RequestServices.GetRequiredService<ValidationScopeProbe>();
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);

            string subProtocol = Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey);
            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(subProtocol, authorization: null).ConfigureAwait(false);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ValidationScopeProbe probe = await identities.Probe.WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(probe.Disposal.IsCompleted, Is.False);

            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            await probe.Disposal.WaitAsync(timeout.Token).ConfigureAwait(false);
        }

        [TestCase("bearer", "bearer-bogus")]
        [TestCase("bearer", "bearer-forged")]
        [TestCase("basic", "bearer-valid")]
        [TestCase("mtls", "bearer-valid")]
        public async Task TokenOpenApiWebSocketUpgradeWithoutAuthorizationHeaderRejectsUnvalidatedTokenAsync(
            string authMode,
            string credential)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(authMode).ConfigureAwait(false);
            string token = CreateAuthorizationHeader(credential)!.Parameter!;

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(
                    Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token,
                    authorization: null)
                .ConfigureAwait(false);

            Assert.That(listener.Upgrade.HasAuthorizationHeader, Is.False);
            Assert.That(listener.Upgrade.HasClientCertificate, Is.False);
            Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(listener.Callback.LastRequest, Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task EmptyCompanionNeverFallsBackToPlainOpenApiAsync(bool baseFirst)
        {
            int authenticationCalls = 0;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        Interlocked.Increment(ref authenticationCalls);
                        return Task.CompletedTask;
                    },
                    OnChallenge = context =>
                    {
                        context.Response.Headers["X-Challenge"] = "empty";
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            const string plain = Profiles.OpcUaWsSubProtocolOpenApi;
            const string empty = Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix;

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                baseFirst ? empty : plain,
                CreateAuthorizationHeader("bearer-valid"),
                firstSubProtocol: baseFirst ? plain : empty).ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("WWW-Authenticate"), Is.True);
            Assert.That(socket.HttpResponseHeaders["X-Challenge"], Does.Contain("empty"));
            Assert.That(Volatile.Read(ref authenticationCalls), Is.EqualTo(1), "Only the original header is read.");
        }

        [Test]
        public async Task MissingBearerUsesTheHostsDefaultChallengeAsync()
        {
            const string scheme = "HostChallenge";
            await using AuthListener listener = await OpenAuthListenerAsync(
                "listener-bearer",
                configureListenerServices: services => services.AddAuthentication(
                    options => options.DefaultChallengeScheme = scheme)
                    .AddJwtBearer(scheme, options =>
                    {
                        options.Events = new JwtBearerEvents
                        {
                            OnChallenge = context =>
                            {
                                context.Response.Headers["X-Host-Challenge"] = "denied";
                                return Task.CompletedTask;
                            }
                        };
                    })).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("WWW-Authenticate"), Is.True);
            Assert.That(socket.HttpResponseHeaders["X-Host-Challenge"], Does.Contain("denied"));
        }

        [TestCase("bearer-forged")]
        [TestCase("bearer-bogus")]
        public async Task TokenOpenApiWebSocketUpgradeWithValidAuthorizationHeaderRejectsForgedSubProtocolTokenAsync(
            string subProtocolCredential)
        {
            await using AuthListener listener = await OpenAuthListenerAsync("bearer").ConfigureAwait(false);
            string forgedSubProtocolToken = CreateAuthorizationHeader(subProtocolCredential)!.Parameter!;

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(
                    Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + forgedSubProtocolToken,
                    CreateAuthorizationHeader("bearer-valid"))
                .ConfigureAwait(false);

            Assert.That(listener.Upgrade.HasAuthorizationHeader, Is.True);
            Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(listener.Callback.LastRequest, Is.Null);
        }

        [Test]
        public async Task TokenOpenApiWebSocketUpgradeWithValidAuthorizationHeaderUsesSubProtocolIdentityAsync()
        {
            const string rolesKey = "header-roles";
            int headerRolesPublished = 0;
            bool? mapperSawHeaderRoles = null;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureServices: services => services.AddSingleton<ISessionlessIdentityProvider>(
                    new JwtClaimSessionlessIdentityProvider(
                        new JwtClaimSessionlessIdentityProviderOptions
                        {
                            SubjectClaim = ClaimTypes.NameIdentifier,
                            TransformIdentity = (context, _, identity) =>
                            {
                                mapperSawHeaderRoles = context.Items.ContainsKey(rolesKey);
                                return identity;
                            }
                        })),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (context.Principal?.HasClaim(ClaimTypes.NameIdentifier, "alice") == true)
                        {
                            context.HttpContext.Items[rolesKey] = new List<string> { "header-role" };
                            Interlocked.Exchange(ref headerRolesPublished, 1);
                        }
                        return Task.CompletedTask;
                    }
                })
                .ConfigureAwait(false);

            string aliceHeaderToken = CreateJwt(s_jwtSigningKey, subject: "alice");
            string bobSubProtocolToken = CreateJwt(s_jwtSigningKey, subject: "bob");

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(
                    Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + bobSubProtocolToken,
                    new AuthenticationHeaderValue("Bearer", aliceHeaderToken))
                .ConfigureAwait(false);

            Assert.That(listener.Upgrade.HasAuthorizationHeader, Is.True);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open));

            IServiceResponse response = await listener
                .SendWebSocketRequestAsync(
                    socket,
                    new ReadRequest
                    {
                        RequestHeader = new RequestHeader { RequestHandle = 8, Timestamp = DateTime.UtcNow }
                    })
                .ConfigureAwait(false);

            Assert.That(response, Is.InstanceOf<ReadResponse>());
            Assert.That(Volatile.Read(ref headerRolesPublished), Is.EqualTo(1));
            Assert.That(mapperSawHeaderRoles, Is.False);
            IUserIdentity? channelIdentity = listener.Callback.LastChannelContext?.UpstreamIdentity;
            Assert.That(channelIdentity, Is.Not.Null);
            Assert.That(channelIdentity!.TokenType, Is.EqualTo(UserTokenType.IssuedToken));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(channelIdentity), Is.EqualTo("bob"));
            Assert.That(channelIdentity.TokenHandler, Is.InstanceOf<IssuedIdentityTokenHandler>());
            var issuedTokenHandler = (IssuedIdentityTokenHandler)channelIdentity.TokenHandler;
            Assert.That(issuedTokenHandler.DecryptedTokenData, Is.Not.Null);
            Assert.That(Encoding.UTF8.GetString(issuedTokenHandler.DecryptedTokenData!), Is.EqualTo(bobSubProtocolToken));
        }

        [TestCase("member", HttpStatusCode.SwitchingProtocols, false)]
        [TestCase("guest", HttpStatusCode.Forbidden, false)]
        [TestCase("guest", HttpStatusCode.Forbidden, true)]
        public async Task TokenOpenApiWebSocketUpgradeEnforcesDefaultPolicyAsync(
            string subject,
            HttpStatusCode status,
            bool useExplicitSchemes)
        {
            const string defaultForbid = "ListenerDefaultForbid";
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.AddSingleton<IAuthorizationMiddlewareResultHandler, RecordingAuthorizationResultHandler>();
                    services.AddAuthentication().AddJwtBearer(
                        defaultForbid,
                        options => options.Events = new JwtBearerEvents
                        {
                            OnForbidden = context =>
                            {
                                context.Response.Headers["X-Test-Jwt-Forbid"] =
                                    $"default:{context.HttpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value}";
                                return Task.CompletedTask;
                            }
                        });
                    services.PostConfigure<AuthenticationOptions>(
                        options => options.DefaultForbidScheme = defaultForbid);
                    AuthorizationPolicyBuilder policy = useExplicitSchemes
                        ? new AuthorizationPolicyBuilder(WebApiAuthSchemes.Bearer, WebApiAuthSchemes.Default)
                        : new AuthorizationPolicyBuilder();
                    services.AddAuthorizationBuilder().SetDefaultPolicy(policy
                        .RequireAuthenticatedUser()
                        .RequireClaim(ClaimTypes.NameIdentifier, "member")
                        .Build());
                },
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnForbidden = context =>
                    {
                        context.Response.Headers.Append("X-Test-Jwt-Forbid",
                            context.HttpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value);
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            string token = CreateJwt(s_jwtSigningKey, subject: subject);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(status));
            Assert.That(socket.State == WebSocketState.Open, Is.EqualTo(status == HttpStatusCode.SwitchingProtocols));
            if (status == HttpStatusCode.Forbidden)
            {
                Assert.That(socket.HttpResponseHeaders?["X-Test-Policy-Forbid"], Does.Contain(subject));
                string[]? forbidValues = socket.HttpResponseHeaders?["X-Test-Jwt-Forbid"]
                    .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)).ToArray();
                Assert.That(forbidValues, Is.EqualTo(useExplicitSchemes
                    ? new[] { subject, subject }
                    : new[] { $"default:{subject}" }));
            }
        }

        [Test]
        public async Task PreliminaryAuthenticationCannotSupplyCompanionTenantAsync()
        {
            bool headerRan = false;
            bool isolated = false;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.Use((request, next) =>
                {
                    request.Request.Headers["X-Tenant"] = "original";
                    return next(request);
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (context.Principal!.HasClaim(ClaimTypes.NameIdentifier, "header"))
                        {
                            headerRan = true;
                            context.Request.Headers["X-Tenant"] = "header";
                            context.Request.Path = "/header";
                        }
                        else
                        {
                            isolated = context.Request.Headers["X-Tenant"] == "original" &&
                                context.Request.Path == "/";
                        }
                        return Task.CompletedTask;
                    }
                },
                configureListenerServices: services => services.AddAuthorizationBuilder().SetDefaultPolicy(
                    new AuthorizationPolicyBuilder().RequireAssertion(auth => auth.Resource is HttpContext request &&
                        request.Request.Headers["X-Tenant"] == "header").Build())).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey, subject: "companion"),
                new AuthenticationHeaderValue("Bearer", CreateJwt(s_jwtSigningKey, subject: "header")))
                .ConfigureAwait(false);

            Assert.That(headerRan, Is.True);
            Assert.That(isolated, Is.True);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }

        [Test]
        public async Task TokenOpenApiWebSocketUpgradeDoesNotInheritItemsFromHeaderAuthenticationAsync()
        {
            const string grant = "wss-policy-grant";
            int headerGrantPublished = 0;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.UseAuthentication(),
                configureListenerServices: services => services.AddAuthorizationBuilder()
                    .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAssertion(authorization =>
                        authorization.Resource is HttpContext request &&
                        request.Items.TryGetValue(grant, out object? value) &&
                        value is true).Build()),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (context.Principal?.HasClaim(ClaimTypes.NameIdentifier, "member") == true)
                        {
                            context.HttpContext.Items[grant] = true;
                            Interlocked.Exchange(ref headerGrantPublished, 1);
                        }

                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            string headerToken = CreateJwt(s_jwtSigningKey, subject: "member");
            string companionToken = CreateJwt(s_jwtSigningKey, subject: "guest");

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + companionToken,
                new AuthenticationHeaderValue("Bearer", headerToken)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Volatile.Read(ref headerGrantPublished), Is.EqualTo(1));
                Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TokenOpenApiWebSocketUpgradeAcceptsExplicitPreAuthenticationMetadataAsync(bool early)
        {
            const string tenant = "tenant";
            static void CaptureTenant(IApplicationBuilder app)
            {
                app.Use((request, next) =>
                {
                    request.Items[tenant] = "west";
                    request.CaptureWssPreAuthenticationItem(tenant);
                    return next(request);
                });
            }
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: early ? null : CaptureTenant,
                configureListenerServices: services =>
                {
                    if (early)
                    {
                        services.AddSingleton<IStartupFilter>(new CaptureBeforeAuthentication(CaptureTenant));
                    }
                    services.AddAuthorizationBuilder()
                        .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAssertion(authorization =>
                            authorization.Resource is HttpContext request &&
                            request.Items.TryGetValue(tenant, out object? value) &&
                            value is "west").Build());
                })
                .ConfigureAwait(false);
            string token = CreateJwt(s_jwtSigningKey);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
        }

        private sealed class CaptureBeforeAuthentication(Action<IApplicationBuilder> capture) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            {
                return app =>
            {
                capture(app);
                app.UseAuthentication();
                next(app);
            };
            }
        }

        [TestCase(false, HttpStatusCode.Unauthorized)]
        [TestCase(true, HttpStatusCode.Forbidden)]
        public async Task TerminalMiddlewareDenialKeepsStatusAndHeadersAsync(bool forbid, HttpStatusCode expected)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.Run(request => forbid
                    ? request.ForbidAsync(WebApiAuthSchemes.Bearer)
                    : request.ChallengeAsync(WebApiAuthSchemes.Bearer)),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnChallenge = context =>
                    {
                        context.Response.Headers["X-Terminal"] = "challenge";
                        return Task.CompletedTask;
                    },
                    OnForbidden = context =>
                    {
                        context.Response.OnStarting(() =>
                        {
                            context.Response.Headers["X-Terminal"] = "forbid";
                            return Task.CompletedTask;
                        });
                        return context.Response.WriteAsync("Forbidden");
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(expected));
            Assert.That(socket.HttpResponseHeaders!["X-Terminal"], Does.Contain(forbid ? "forbid" : "challenge"));
            if (!forbid)
            {
                Assert.That(socket.HttpResponseHeaders.ContainsKey("WWW-Authenticate"), Is.True);
            }
        }

        [Test]
        public async Task StartupDenialAfterConcreteHandlerKeepsOnlyTerminalOutputAsync()
        {
            string header = CreateJwt(s_jwtSigningKey, subject: "header");
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.AddAuthentication().AddScheme<SameTokenPolicyOptions, SameTokenPolicyHandler>(
                        "untracked", options => options.Token = header);
                    services.AddSingleton<IStartupFilter>(new AuthenticateHeaderFirst("untracked"));
                    services.AddSingleton<IStartupFilter>(new CaptureBeforeAuthentication(app =>
                        app.Run(request =>
                        {
                            request.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                            request.Response.Headers["X-Terminal"] = "denied";
                            return request.Response.WriteAsync("Denied");
                        })));
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey),
                new AuthenticationHeaderValue("Bearer", header)).ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(socket.HttpResponseHeaders!["X-Terminal"], Does.Contain("denied"));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Header-Grant"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Header-Starting"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False);
        }

        [TestCase(false, HttpStatusCode.Unauthorized)]
        [TestCase(true, HttpStatusCode.Forbidden)]
        public async Task TerminalFallbackDenialKeepsTheRealResponseAsync(bool header, HttpStatusCode expected)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services => services.AddAuthorizationBuilder().SetFallbackPolicy(
                    new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
                        .RequireClaim("permission", "required").Build()),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnChallenge = context =>
                    {
                        context.Response.Headers["X-Terminal"] = "challenge";
                        return Task.CompletedTask;
                    },
                    OnForbidden = context =>
                    {
                        context.Response.OnStarting(() =>
                        {
                            context.Response.Headers["X-Terminal"] = "forbid";
                            return Task.CompletedTask;
                        });
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey),
                header ? CreateAuthorizationHeader("bearer-valid") : null).ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(expected));
            Assert.That(socket.HttpResponseHeaders!["X-Terminal"], Does.Contain(header ? "forbid" : "challenge"));
            if (!header)
            {
                Assert.That(socket.HttpResponseHeaders["WWW-Authenticate"], Has.Some.StartsWith("Bearer"));
            }
        }

        [TestCase(true, HttpStatusCode.Unauthorized)]
        [TestCase(false, HttpStatusCode.SwitchingProtocols)]
        public async Task RequestHandlerCanStopOrContinueACompanionUpgradeAsync(bool stop, HttpStatusCode expected)
        {
            var probe = new RequestHandlerProbe(stop);
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.AddSingleton(probe);
                    services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, UpgradeRequestHandler>(
                        "request-handler", _ => { });
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(probe.Invoked, Is.True);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(expected));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("X-Handled"), Is.EqualTo(stop));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Handler-Starting"), Is.EqualTo(stop));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.EqualTo(stop));
        }

        private sealed class RequestHandlerProbe(bool stop)
        {
            public bool Stop { get; } = stop;
            public bool Invoked { get; set; }
        }

        private sealed class UpgradeRequestHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            RequestHandlerProbe probe) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder),
            IAuthenticationRequestHandler
        {
            public async Task<bool> HandleRequestAsync()
            {
                probe.Invoked = true;
                Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                Response.Headers["X-Handled"] = "yes";
                Response.Cookies.Append("handled", "yes");
                Response.OnStarting(() =>
                {
                    Response.Headers["X-Handler-Starting"] = "yes";
                    return Task.CompletedTask;
                });
                await Response.WriteAsync("Authentication required.").ConfigureAwait(false);
                return probe.Stop;
            }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
        }

        [TestCase("accepted", HttpStatusCode.SwitchingProtocols)]
        [TestCase("rejected", HttpStatusCode.Unauthorized)]
        [TestCase("plain", HttpStatusCode.SwitchingProtocols)]
        public async Task OnlySelectedCredentialPublishesAuthenticationResponseAsync(
            string mode, HttpStatusCode expected)
        {
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.Use((request, next) =>
                {
                    request.Response.Headers["X-Host"] = "preserved";
                    return next(request);
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        string name = context.Principal!.FindFirst(ClaimTypes.NameIdentifier)!.Value;
                        HttpResponse response = context.Response;
                        response.Headers.Append("X-User", name);
                        response.Cookies.Append("user", name);
                        response.OnStarting(() =>
                        {
                            response.Headers.Append("X-Starting", name);
                            return Task.CompletedTask;
                        });
                        if (name == "header")
                        {
                            response.OnCompleted(() =>
                            {
                                completed.TrySetResult(true);
                                return Task.CompletedTask;
                            });
                        }
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            string companion = mode == "rejected" ? "invalid" : CreateJwt(s_jwtSigningKey, subject: "companion");
            string protocol = mode == "plain" ? Profiles.OpcUaWsSubProtocolOpenApi :
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + companion;
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                protocol, new AuthenticationHeaderValue("Bearer", CreateJwt(s_jwtSigningKey, subject: "header")))
                .ConfigureAwait(false);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(expected));
            Assert.That(socket.HttpResponseHeaders!["X-Host"], Does.Contain("preserved"));
            if (mode == "rejected")
            {
                Assert.That(socket.HttpResponseHeaders.ContainsKey("X-User"), Is.False);
                Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Starting"), Is.False);
                Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False);
            }
            else
            {
                string selected = mode == "plain" ? "header" : "companion";
                Assert.That(socket.HttpResponseHeaders["X-User"].Single(), Is.EqualTo(selected));
                Assert.That(socket.HttpResponseHeaders["X-Starting"].Single(), Is.EqualTo(selected));
                Assert.That(socket.HttpResponseHeaders["Set-Cookie"].Single(), Does.StartWith($"user={selected};"));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
            Assert.That(await completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false), Is.True);
        }

        [TestCase("middleware")]
        [TestCase("direct")]
        [TestCase("challenge")]
        [TestCase("forbid")]
        [TestCase("bound-challenge")]
        [TestCase("bound-forbid")]
        [TestCase("handler")]
        [TestCase("custom-handler")]
        [TestCase("untracked")]
        [TestCase("untracked-rejected")]
        [TestCase("default")]
        public async Task EarlierHeaderAuthenticationCannotSupplyWssPolicyItemsAsync(string mode)
        {
            bool captureRefused = false;
            bool untracked = mode.StartsWith("untracked", StringComparison.Ordinal);
            bool explicitCapture = !untracked && mode is not ("middleware" or "default");
            string header = CreateJwt(s_jwtSigningKey, subject: "header");
            static void WriteDenial(HttpResponse response)
            {
                response.Headers["X-Header-Denial"] = "discard";
                response.Cookies.Append("denial", "discard");
                response.OnStarting(() =>
                {
                    response.Headers["X-Header-Starting"] = "discard";
                    return Task.CompletedTask;
                });
            }

            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    if (mode != "default")
                    {
                        services.AddSingleton<IStartupFilter>(new AuthenticateHeaderFirst(mode));
                    }
                    if (mode == "custom-handler" || untracked)
                    {
                        services.AddAuthentication().AddScheme<SameTokenPolicyOptions, SameTokenPolicyHandler>(
                            mode, options => options.Token = header);
                    }
                    services.AddAuthorizationBuilder().SetDefaultPolicy(new AuthorizationPolicyBuilder()
                        .RequireAssertion(auth => auth.Resource is HttpContext request &&
                            !request.Items.ContainsKey("header-grant")).Build());
                },
                configureBeforeWebApi: app => app.Use((request, next) =>
                {
                    if (explicitCapture && request.Items.ContainsKey("header-grant"))
                    {
                        try
                        {
                            request.CaptureWssPreAuthenticationItem("header-grant");
                        }
                        catch (InvalidOperationException)
                        {
                            captureRefused = true;
                        }
                    }
                    return next(request);
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnChallenge = context =>
                    {
                        if (untracked)
                        {
                            context.Response.Headers["X-Companion-Challenge"] = "denied";
                        }
                        else
                        {
                            WriteDenial(context.Response);
                        }
                        context.HandleResponse();
                        return Task.CompletedTask;
                    },
                    OnForbidden = context =>
                    {
                        WriteDenial(context.Response);
                        context.HttpContext.Items["header-grant"] = true;
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = context =>
                    {
                        if (context.Principal!.HasClaim(ClaimTypes.NameIdentifier, "header"))
                        {
                            context.HttpContext.Items["header-grant"] = true;
                        }
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);

            bool reject = mode == "untracked-rejected";
            string offer = reject ? "invalid" : CreateJwt(s_jwtSigningKey, subject: "member");
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + offer,
                new AuthenticationHeaderValue("Bearer", header))
                .ConfigureAwait(false);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(
                reject ? HttpStatusCode.Unauthorized : HttpStatusCode.SwitchingProtocols));
            Assert.That(captureRefused, Is.EqualTo(explicitCapture));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("X-Companion-Challenge"), Is.EqualTo(reject));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("X-Header-Grant"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Header-Denial"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Header-Starting"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False);
        }

        private sealed class AuthenticateHeaderFirst(string mode) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            {
                return app =>
            {
                if (mode == "middleware")
                {
                    app.UseAuthentication();
                }
                else
                {
                    app.Use(async (request, invoke) =>
                    {
                        switch (mode)
                        {
                            case "challenge":
                                await request.ChallengeAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false);
                                break;
                            case "forbid":
                                await request.ForbidAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false);
                                request.Response.StatusCode = (int)HttpStatusCode.OK;
                                break;
                            case "untracked":
                            case "untracked-rejected":
                                var direct = request.RequestServices.GetRequiredService<SameTokenPolicyHandler>();
                                await direct.InitializeAsync(
                                    new AuthenticationScheme(mode, null, typeof(SameTokenPolicyHandler)), request)
                                    .ConfigureAwait(false);
                                await direct.AuthenticateAsync().ConfigureAwait(false);
                                break;
                            case "handler":
                            case "custom-handler":
                            case "bound-challenge":
                            case "bound-forbid":
                                IAuthenticationHandler? handler = await request.RequestServices
                                    .GetRequiredService<IAuthenticationHandlerProvider>()
                                    .GetHandlerAsync(
                                        request, mode == "custom-handler" ? mode : WebApiAuthSchemes.Bearer)
                                    .ConfigureAwait(false);
                                if (mode == "bound-challenge")
                                {
                                    await handler!.ChallengeAsync(null).ConfigureAwait(false);
                                }
                                else if (mode == "bound-forbid")
                                {
                                    await handler!.ForbidAsync(null).ConfigureAwait(false);
                                    request.Response.StatusCode = (int)HttpStatusCode.OK;
                                }
                                else
                                {
                                    await handler!.AuthenticateAsync().ConfigureAwait(false);
                                }
                                break;
                            default:
                                await request.AuthenticateAsync().ConfigureAwait(false);
                                break;
                        }
                        await invoke(request).ConfigureAwait(false);
                    });
                }
                next(app);
            };
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task TokenOpenApiWebSocketUpgradeRoutesCookiesToTheSelectedResponseAsync(bool accepted)
        {
            const string scheme = "CookiePolicy";
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.UseCookiePolicy(new CookiePolicyOptions
                {
                    CheckConsentNeeded = _ => true,
                    Secure = CookieSecurePolicy.Always,
                    HttpOnly = HttpOnlyPolicy.Always,
                    MinimumSameSitePolicy = SameSiteMode.Strict
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        context.Response.Cookies.Append(
                            "bootstrap", "discard", new CookieOptions { IsEssential = true });
                        return Task.CompletedTask;
                    }
                },
                configureListenerServices: services =>
                {
                    services.AddAuthentication().AddJwtBearer(scheme, options =>
                    {
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidIssuer = kJwtIssuer,
                            ValidAudience = kJwtAudience,
                            IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                        };
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = context =>
                            {
                                context.Response.Cookies.Append("optional", "needs-consent");
                                var essential = new CookieOptions { IsEssential = true };
                                context.Response.Cookies.Append("verified", "accepted", essential);
                                essential.IsEssential = false;
                                return Task.CompletedTask;
                            },
                            OnForbidden = context =>
                            {
                                context.Response.Cookies.Append("policy", "denied", new CookieOptions
                                {
                                    IsEssential = true
                                });
                                return Task.CompletedTask;
                            }
                        };
                    });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(scheme).RequireAssertion(_ => accepted).Build());
                }).ConfigureAwait(false);

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(
                accepted ? HttpStatusCode.SwitchingProtocols : HttpStatusCode.Forbidden));
            string[] cookies = [.. socket.HttpResponseHeaders!["Set-Cookie"]];
            Assert.That(cookies, Has.Length.EqualTo(1));
            Assert.That(cookies[0], Does.StartWith(accepted ? "verified=accepted" : "policy=denied"));
            Assert.That(cookies[0], Does.Contain("; secure").IgnoreCase);
            Assert.That(cookies[0], Does.Contain("; httponly").IgnoreCase);
            Assert.That(cookies[0], Does.Contain("; samesite=strict").IgnoreCase);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task TrustedStartupEffectsSurviveCompanionValidationAsync(bool accepted)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.AddSingleton<IStartupFilter>(new CaptureBeforeAuthentication(app =>
                    {
                        app.UseCookiePolicy(new CookiePolicyOptions
                        {
                            CheckConsentNeeded = _ => true,
                            Secure = CookieSecurePolicy.Always,
                            HttpOnly = HttpOnlyPolicy.Always,
                            MinimumSameSitePolicy = SameSiteMode.Strict
                        });
                        app.Use((request, next) =>
                        {
                            request.Request.PathBase = "/proxy";
                            request.Request.Headers["X-Forwarded-Host"] = "gateway.example";
                            request.Response.Headers["X-Correlation"] = "original";
                            request.Response.OnStarting(() =>
                            {
                                request.Response.Headers["X-Host-Starting"] = "original";
                                return Task.CompletedTask;
                            });
                            return next(request);
                        });
                    }));
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(WebApiAuthSchemes.Bearer).RequireAssertion(auth =>
                            auth.Resource is HttpContext request &&
                            request.Request.PathBase == "/proxy" &&
                            request.Request.Headers["X-Forwarded-Host"] == "gateway.example" &&
                            accepted).Build());
                },
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        context.Response.Cookies.Append("consent", "optional");
                        context.Response.Cookies.Append("accepted", "yes", new CookieOptions { IsEssential = true });
                        return Task.CompletedTask;
                    },
                    OnForbidden = context =>
                    {
                        context.Response.Cookies.Append("consent", "optional");
                        context.Response.Cookies.Append("denied", "yes", new CookieOptions { IsEssential = true });
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(
                accepted ? HttpStatusCode.SwitchingProtocols : HttpStatusCode.Forbidden));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("X-Correlation"), Is.True);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Host-Starting"), Is.True);
            string cookie = socket.HttpResponseHeaders["Set-Cookie"].Single();
            Assert.That(cookie, Does.StartWith(accepted ? "accepted=" : "denied="));
            Assert.That(cookie, Does.Contain("secure").IgnoreCase);
            Assert.That(cookie, Does.Contain("httponly").IgnoreCase);
            Assert.That(cookie, Does.Contain("samesite=strict").IgnoreCase);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task DenialAllowsCookieSignInAndSignOutAsync(bool signIn)
        {
            const string cookies = "Cookies";
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services => services.AddAuthentication()
                    .AddCookie(cookies, options => options.Cookie.Name = "session"),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnChallenge = async context =>
                    {
                        if (signIn)
                        {
                            var user = new ClaimsPrincipal(new ClaimsIdentity(
                                [new Claim(ClaimTypes.Name, "guest")], cookies));
                            await context.HttpContext.SignInAsync(cookies, user).ConfigureAwait(false);
                        }
                        else
                        {
                            await context.HttpContext.SignOutAsync(cookies).ConfigureAwait(false);
                        }
                        context.Response.Headers["X-Challenge"] = "complete";
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + "invalid", authorization: null)
                .ConfigureAwait(false);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("X-Challenge"), Is.True);
            string cookie = socket.HttpResponseHeaders["Set-Cookie"].Single();
            Assert.That(cookie, Does.StartWith("session="));
            Assert.That(cookie.Contains("expires=", StringComparison.OrdinalIgnoreCase), Is.EqualTo(!signIn));
        }

        [TestCase("remove")]
        [TestCase("replace")]
        [TestCase("append")]
        [TestCase("delete")]
        public async Task AcceptedCookieOperationsFollowOnStartingHeaderEditsAsync(string edit)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.UseCookiePolicy(new CookiePolicyOptions
                {
                    HttpOnly = HttpOnlyPolicy.Always
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        HttpResponse response = context.Response;
                        response.Cookies.Append("state", "first");
                        response.OnStarting(() =>
                        {
                            switch (edit)
                            {
                                case "remove":
                                    response.Headers.Remove("Set-Cookie");
                                    break;
                                case "replace":
                                    response.Headers.SetCookie = "state=last; path=/";
                                    break;
                                case "append":
                                    response.Headers.Append("Set-Cookie", "state=last; path=/");
                                    break;
                                case "delete":
                                    response.Cookies.Delete("state");
                                    response.Headers.Append("Set-Cookie", "state=last; path=/");
                                    break;
                            }
                            return Task.CompletedTask;
                        });
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            if (edit == "remove")
            {
                Assert.That(socket.HttpResponseHeaders!.ContainsKey("Set-Cookie"), Is.False);
                return;
            }
            string[] cookies = [.. socket.HttpResponseHeaders!["Set-Cookie"]];
            Assert.That(cookies, Has.Length.EqualTo(edit == "replace" ? 1 : 2));
            Assert.That(cookies[^1], Does.StartWith("state=last"));
            if (edit is "append" or "delete")
            {
                Assert.That(cookies[0], Does.Contain("httponly").IgnoreCase);
                Assert.That(cookies[0], Does.Contain(edit == "append" ? "state=first" : "expires=").IgnoreCase);
            }
        }

        [Test]
        public async Task CookiePolicySeesTheRealRequestAfterIsolatedStartingCallbacksAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.UseCookiePolicy(new CookiePolicyOptions
                {
                    OnAppendCookie = cookie =>
                    {
                        HttpContext request = cookie.Context;
                        HttpContext? current = request.RequestServices.GetRequiredService<IHttpContextAccessor>()
                            .HttpContext;
                        if (ReferenceEquals(request, current))
                        {
                            current.Response.Headers["X-Policy"] = "real";
                        }
                    }
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        context.Response.OnStarting(() =>
                        {
                            HttpContext? current = context.HttpContext.RequestServices
                                .GetRequiredService<IHttpContextAccessor>().HttpContext;
                            if (ReferenceEquals(current, context.HttpContext))
                            {
                                current.Response.Cookies.Append("validated", "yes");
                            }
                            return Task.CompletedTask;
                        });
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            Assert.That(socket.HttpResponseHeaders!["Set-Cookie"], Has.Some.StartsWith("validated=yes"));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Policy"), Is.True);
        }

        [TestCase("accepted", HttpStatusCode.SwitchingProtocols)]
        [TestCase("callback", HttpStatusCode.Unauthorized)]
        [TestCase("cookie-policy", HttpStatusCode.InternalServerError)]
        [TestCase("expired", HttpStatusCode.Unauthorized)]
        [TestCase("unmapped", HttpStatusCode.Forbidden)]
        public async Task TokenOpenApiWebSocketUpgradePublishesOnlyAcceptedResponseEffectsAsync(
            string outcome,
            HttpStatusCode expected)
        {
            bool accepted = expected == HttpStatusCode.SwitchingProtocols;
            var cleanup = new ValidationScopeProbe();
            int starts = 0;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureServices: outcome == "unmapped"
                    ? services => services.AddSingleton<ISessionlessIdentityProvider, NullIdentityProvider>()
                    : null,
                configureBeforeWebApi: outcome == "cookie-policy"
                    ? app => app.UseCookiePolicy(new CookiePolicyOptions
                    {
                        OnAppendCookie = cookie =>
                        {
                            if (cookie.CookieName == "second")
                            {
                                throw new InvalidOperationException("Cookie policy failed.");
                            }
                        }
                    })
                    : null,
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        HttpResponse response = context.HttpContext.Response;
                        response.Headers.Append("Set-Cookie", "validation=completed; Secure");
                        if (outcome == "cookie-policy")
                        {
                            response.Cookies.Append("first", "discard");
                            response.Cookies.Append("second", "discard");
                        }
                        response.OnStarting(() =>
                        {
                            Interlocked.Increment(ref starts);
                            response.Headers["X-Test-Validation"] = "completed";
                            return Task.CompletedTask;
                        });
                        response.RegisterForDisposeAsync(cleanup);
                        if (outcome == "callback")
                        {
                            context.Fail("Rejected by the token callback.");
                        }
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            DateTime now = DateTime.UtcNow;
            string token = outcome == "expired"
                ? CreateJwt(s_jwtSigningKey, notBefore: now.AddMinutes(-2), expires: now.AddSeconds(-30))
                : CreateJwt(s_jwtSigningKey);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(socket.HttpStatusCode, Is.EqualTo(expected));
                Assert.That(Volatile.Read(ref starts), Is.EqualTo(accepted || outcome == "cookie-policy" ? 1 : 0));
                Assert.That(socket.HttpResponseHeaders?.ContainsKey("Set-Cookie"), Is.EqualTo(accepted));
                Assert.That(socket.HttpResponseHeaders?.ContainsKey("X-Test-Validation"), Is.EqualTo(accepted));
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (accepted)
            {
                Assert.That(cleanup.Disposal.IsCompleted, Is.False);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
            await cleanup.Disposal.WaitAsync(timeout.Token).ConfigureAwait(false);
        }

        [Test]
        public async Task AcceptedUpgradeRestoresMiddlewareItemsAfterSocketCloseAsync()
        {
            var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBeforeWebApi: app => app.Use(async (request, next) =>
                {
                    IDictionary<object, object?> original = request.Items;
                    var state = new List<string> { "middleware" };
                    original["state"] = state;
                    await next(request).ConfigureAwait(false);
                    if (request.WebSockets.IsWebSocketRequest)
                    {
                        observed.TrySetResult(ReferenceEquals(request.Items, original) &&
                            request.Items.TryGetValue("state", out object? value) &&
                            ReferenceEquals(state, value) &&
                            !request.Items.ContainsKey("verified") &&
                            !request.Request.Headers.ContainsKey("Authorization"));
                    }
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (context.HttpContext.Items.ContainsKey("state"))
                        {
                            context.Fail("The isolated request saw the outer middleware's state.");
                        }
                        context.HttpContext.Items["verified"] = true;
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            Assert.That(await observed.Task.WaitAsync(timeout.Token).ConfigureAwait(false), Is.True);
        }

        [Test]
        public async Task CompanionCallbacksSeeOnlyTheTlsHandshakeInterfaceAsync()
        {
            ITlsHandshakeFeature? handshake = null;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        handshake = context.HttpContext.Features.Get<ITlsHandshakeFeature>();
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            Assert.That(handshake, Is.Not.Null);
            Assert.That(handshake!.Protocol, Is.Not.EqualTo(System.Security.Authentication.SslProtocols.None));
            Assert.That(handshake.NegotiatedCipherSuite, Is.Not.Null);
            Assert.That(handshake, Is.Not.InstanceOf<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>());
            Assert.That(handshake, Is.Not.InstanceOf<ISslStreamFeature>());
        }

        [Test]
        public async Task ImplicitBearerRejectionRunsTheConfiguredChallengeAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnChallenge = context =>
                    {
                        context.Response.Headers["X-Test-Challenge"] = "implicit";
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + "not.a.jwt",
                authorization: null).ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(socket.HttpResponseHeaders?["X-Test-Challenge"], Does.Contain("implicit"));
            Assert.That(socket.HttpResponseHeaders?["WWW-Authenticate"], Has.Some.StartsWith("Bearer"));
        }

        [TestCase(true, HttpStatusCode.Unauthorized)]
        [TestCase(false, HttpStatusCode.Forbidden)]
        public async Task LateUpgradeRejectionRestoresTheHeaderRequestAsync(bool expired, HttpStatusCode status)
        {
            string header = CreateJwt(s_jwtSigningKey, subject: "original");
            DateTime now = DateTime.UtcNow;
            string companion = CreateJwt(
                s_jwtSigningKey,
                notBefore: now.AddMinutes(-2),
                expires: expired ? now.AddSeconds(-30) : now.AddMinutes(2),
                subject: "companion");
            var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool IsOriginal(HttpContext request)
            {
                return request.User.HasClaim(ClaimTypes.NameIdentifier, "original") &&
                    request.Request.Headers.Authorization.ToString() == $"Bearer {header}" &&
                    request.Items["identity"] is "original" &&
                    request.Features.Get<ValidatedWssBearerToken>() == null &&
                    request.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Principal?
                        .HasClaim(ClaimTypes.NameIdentifier, "original") == true;
            }

            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureServices: services =>
                    services.AddSingleton<ISessionlessIdentityProvider, NullIdentityProvider>(),
                configureBeforeWebApi: app => app.Use(async (request, next) =>
                {
                    bool originalAtStart = false;
                    request.Response.OnStarting(() =>
                    {
                        originalAtStart = IsOriginal(request);
                        return Task.CompletedTask;
                    });
                    await next(request).ConfigureAwait(false);
                    if (request.WebSockets.IsWebSocketRequest)
                    {
                        string? saved = await request.GetTokenAsync(WebApiAuthSchemes.Bearer, "access_token")
                            .ConfigureAwait(false);
                        observed.TrySetResult(originalAtStart && IsOriginal(request) && saved == header);
                    }
                }),
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        context.HttpContext.Items["identity"] =
                            context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + companion,
                new AuthenticationHeaderValue("Bearer", header)).ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(status));
            Assert.That(await observed.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false), Is.True);
        }

        [TestCase(true, HttpStatusCode.Unauthorized)]
        [TestCase(false, HttpStatusCode.Forbidden)]
        public async Task NamedPolicyDenialCompletesBeforeValidationScopeDisposalAsync(
            bool rejectAuthentication,
            HttpStatusCode expected)
        {
            const string scheme = "NamedPolicy";
            ValidationScopeProbe? authenticating = null;
            var completed = new TaskCompletionSource<(ValidationScopeProbe Probe, bool Disposed, bool Isolated)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            void RegisterCompletion(HttpContext request, string action)
            {
                ValidationScopeProbe probe = request.RequestServices.GetRequiredService<ValidationScopeProbe>();
                IHttpContextAccessor accessor = request.RequestServices.GetRequiredService<IHttpContextAccessor>();
                bool originalScope = ReferenceEquals(probe, authenticating);
                request.Response.Headers["X-Test-Denial"] = action;
                request.Response.OnCompleted(async () =>
                {
                    await Task.Yield();
                    completed.TrySetResult((probe, probe.Disposal.IsCompleted,
                        ReferenceEquals(accessor.HttpContext, request) &&
                        originalScope &&
                        ReferenceEquals(request.RequestServices.GetRequiredService<ValidationScopeProbe>(), probe)));
                });
            }

            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.AddScoped<ValidationScopeProbe>();
                    services.AddAuthentication().AddJwtBearer(scheme, options =>
                    {
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidIssuer = kJwtIssuer,
                            ValidAudience = rejectAuthentication ? "other-audience" : kJwtAudience,
                            IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                        };
                        options.Events = new JwtBearerEvents
                        {
                            OnMessageReceived = context =>
                            {
                                authenticating = context.HttpContext.RequestServices
                                    .GetRequiredService<ValidationScopeProbe>();
                                return Task.CompletedTask;
                            },
                            OnChallenge = context =>
                            {
                                RegisterCompletion(context.HttpContext, "challenge");
                                return Task.CompletedTask;
                            },
                            OnForbidden = context =>
                            {
                                RegisterCompletion(context.HttpContext, "forbid");
                                return Task.CompletedTask;
                            }
                        };
                    });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser()
                            .RequireClaim("permission", "granted").Build());
                }).ConfigureAwait(false);

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(expected));
            Assert.That(socket.HttpResponseHeaders?["X-Test-Denial"],
                Does.Contain(rejectAuthentication ? "challenge" : "forbid"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            (ValidationScopeProbe probe, bool disposed, bool isolated) = await completed.Task.WaitAsync(timeout.Token)
                .ConfigureAwait(false);
            Assert.That(disposed, Is.False);
            Assert.That(isolated, Is.True);
            await probe.Disposal.WaitAsync(timeout.Token).ConfigureAwait(false);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ChallengeOnlySchemePublishesDenialButNotAuthenticationEffectsAsync(bool forwarded)
        {
            const string scheme = "ChallengeOnly";
            bool validated = false;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureBearer: options =>
                {
                    options.TokenValidationParameters.ValidAudience = "other";
                    if (forwarded)
                    {
                        options.ForwardChallenge = scheme;
                    }
                },
                configureListenerServices: services =>
                {
                    services.PostConfigure<AuthenticationOptions>(options =>
                        options.DefaultChallengeScheme = forwarded ? WebApiAuthSchemes.Bearer : scheme);
                    services.AddAuthentication().AddJwtBearer(scheme, options =>
                    {
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidIssuer = kJwtIssuer,
                            ValidAudience = kJwtAudience,
                            IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                        };
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = context =>
                            {
                                validated = true;
                                context.Response.Cookies.Append("grant", "discard");
                                context.Response.Headers["X-Validated"] = "discard";
                                context.Response.OnStarting(() =>
                                {
                                    context.Response.Headers["X-Starting"] = "discard";
                                    return Task.CompletedTask;
                                });
                                return Task.CompletedTask;
                            },
                            OnChallenge = context =>
                            {
                                context.Response.Headers["X-Challenge"] = "denied";
                                return Task.CompletedTask;
                            }
                        };
                    });
                }).ConfigureAwait(false);

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(validated, Is.True);
            Assert.That(socket.HttpResponseHeaders!["X-Challenge"], Does.Contain("denied"));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Validated"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Starting"), Is.False);
        }

        [Test]
        public async Task LocalChallengeAfterForwardedAuthenticationDiscardsLocalTokenEffectsAsync()
        {
            const string target = "RejectingTarget";
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.PostConfigure<AuthenticationOptions>(
                        options => options.DefaultChallengeScheme = WebApiAuthSchemes.Bearer);
                    services.AddAuthentication().AddJwtBearer(target, options =>
                    {
                        options.Events = new JwtBearerEvents
                        {
                            OnMessageReceived = context =>
                            {
                                context.NoResult();
                                return Task.CompletedTask;
                            }
                        };
                    });
                },
                configureBearer: options =>
                {
                    options.ForwardAuthenticate = target;
                    options.Events = new JwtBearerEvents
                    {
                        OnTokenValidated = context =>
                        {
                            context.Response.Cookies.Append("unexpected", "discard");
                            context.Response.Headers["X-Validated"] = "discard";
                            context.Response.OnStarting(() =>
                            {
                                context.Response.Headers["X-Starting"] = "discard";
                                return Task.CompletedTask;
                            });
                            return Task.CompletedTask;
                        },
                        OnChallenge = context =>
                        {
                            context.Response.Headers["X-Challenge"] = "local";
                            return Task.CompletedTask;
                        }
                    };
                }).ConfigureAwait(false);
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(socket.HttpResponseHeaders!["X-Challenge"], Does.Contain("local"));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Validated"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Starting"), Is.False);
        }

        [Test]
        public async Task ImplicitPolicyUsesBearerForbidWhenNoDefaultIsConfiguredAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "listener-bearer",
                configureListenerServices: services =>
                {
                    services.AddAuthentication()
                        .AddJwtBearer("Other", _ => { })
                        .AddJwtBearer(WebApiAuthSchemes.Bearer, options =>
                        {
                            options.TokenValidationParameters = new TokenValidationParameters
                            {
                                ValidIssuer = kJwtIssuer,
                                ValidAudience = kJwtAudience,
                                IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                            };
                            options.Events = new JwtBearerEvents
                            {
                                OnForbidden = context =>
                                {
                                    context.Response.Headers["X-Forbid"] = context.Scheme.Name;
                                    return Task.CompletedTask;
                                }
                            };
                        });
                    services.AddAuthorizationBuilder().SetDefaultPolicy(
                        new AuthorizationPolicyBuilder().RequireClaim("permission").Build());
                }).ConfigureAwait(false);

            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + CreateJwt(s_jwtSigningKey), authorization: null)
                .ConfigureAwait(false);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(socket.HttpResponseHeaders!["X-Forbid"], Does.Contain(WebApiAuthSchemes.Bearer));
        }

        [TestCase(null, "opcua+openapi+ignored")]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi, null)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi, "vendor.opcua+openapi+v1")]
        [TestCase(Profiles.OpcUaWsSubProtocolUacp, "opcua+openapi+ignored")]
        public async Task OrdinaryAuthenticationCallbacksKeepTheFrameworkAmbientRequestAsync(
            string? selected, string? extraOffer)
        {
            var applicationAccessor = new HttpContextAccessor();
            var lifetime = new AmbientRequestProbe(applicationAccessor);
            bool observed = false;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: services =>
                {
                    services.AddHttpContextAccessor();
                    services.AddSingleton<IStartupFilter>(lifetime);
                },
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        observed = ReferenceEquals(applicationAccessor.HttpContext, context.HttpContext);
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);

            if (selected != null)
            {
                using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                    selected, CreateAuthorizationHeader("bearer-valid"), firstSubProtocol: extraOffer)
                    .ConfigureAwait(false);
                Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
                Assert.That(socket.SubProtocol, Is.EqualTo(selected));
                socket.Abort();
            }
            else
            {
                using HttpResponseMessage response = await listener
                    .PostReadAsync(CreateAuthorizationHeader("bearer-valid"), extraOffer).ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
            Assert.That(observed, Is.True);
            Assert.That(await lifetime.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false),
                Is.True);
        }

        private sealed class AmbientRequestProbe(HttpContextAccessor accessor) : IStartupFilter
        {
            public TaskCompletionSource<bool> Completed { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            {
                return app =>
            {
                app.Use(async (request, invoke) =>
                {
                    await Task.Yield();
                    bool before = ReferenceEquals(accessor.HttpContext, request);
                    bool after = false;
                    request.Response.OnCompleted(() =>
                    {
                        Completed.TrySetResult(before && after && ReferenceEquals(accessor.HttpContext, request));
                        return Task.CompletedTask;
                    });
                    await invoke(request).ConfigureAwait(false);
                    after = ReferenceEquals(accessor.HttpContext, request);
                });
                next(app);
            };
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ApplicationIdentityMapperCanReadFrameworkAmbientRequestAsync(bool webSocket)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "basic",
                configureServices: services =>
                {
                    services.AddHttpContextAccessor();
                    services.AddSingleton<ISessionlessIdentityProvider, AmbientIdentityProvider>();
                },
                configureListenerServices: services => services.AddHttpContextAccessor()).ConfigureAwait(false);

            if (webSocket)
            {
                using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                    Profiles.OpcUaWsSubProtocolOpenApi, CreateAuthorizationHeader("basic-valid")).ConfigureAwait(false);
                Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            }
            else
            {
                await WarmUpPipelineAsync(listener).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TokenOpenApiWebSocketUpgradeTracksJwtRegisteredByTheLastContributorAsync(bool decorate)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "listener-bearer",
                configureListenerServices: services => services.AddAuthentication(WebApiAuthSchemes.Bearer)
                    .AddJwtBearer(WebApiAuthSchemes.Bearer, options =>
                    {
                        options.SaveToken = false;
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidIssuer = kJwtIssuer,
                            ValidAudience = kJwtAudience,
                            IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                        };
                    }),
                decorateWebApi: decorate).ConfigureAwait(false);
            string token = CreateJwt(s_jwtSigningKey);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open));
        }

        [TestCase(false, true)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public async Task TokenOpenApiWebSocketUpgradeRequiresDefaultUaIdentityAsync(
            bool useNullMapper,
            bool mapInboundClaims)
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureServices: useNullMapper
                    ? services => services.AddSingleton<ISessionlessIdentityProvider, NullIdentityProvider>()
                    : null,
                configureListenerServices: services => services.AddHttpContextAccessor(),
                configureBearer: options => options.MapInboundClaims = mapInboundClaims).ConfigureAwait(false);
            string token = CreateJwt(s_jwtSigningKey, subject: "member",
                additionalClaims: [new Claim("roles", "Engineer"), new Claim("groups", "plant")]);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null)
                .ConfigureAwait(false);

            Assert.That(socket.HttpStatusCode,
                Is.EqualTo(useNullMapper ? HttpStatusCode.Forbidden : HttpStatusCode.SwitchingProtocols));
            if (!useNullMapper)
            {
                await listener.SendWebSocketRequestAsync(
                    socket, new ReadRequest { RequestHeader = new RequestHeader { RequestHandle = 73 } })
                    .ConfigureAwait(false);
                IUserIdentity? identity = listener.Callback.LastChannelContext?.UpstreamIdentity;
                Assert.That(identity?.TokenType, Is.EqualTo(UserTokenType.IssuedToken));
                Assert.That(listener.Callback.LastChannelContext?.WssBearerIdentity, Is.SameAs(identity));
                Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(identity), Is.EqualTo("member"));
                Assert.That(identity, Is.InstanceOf<IIdentityClaims>());
                var claims = (IIdentityClaims)identity!;
                Assert.That(claims.Issuer, Is.EqualTo(kJwtIssuer));
                Assert.That(claims.Roles, Does.Contain("Engineer"));
                Assert.That(claims.Groups, Does.Contain("plant"));
                Assert.That(identity?.TokenHandler, Is.InstanceOf<IssuedIdentityTokenHandler>());
                var handler = (IssuedIdentityTokenHandler)identity!.TokenHandler;
                Assert.That(handler.DecryptedTokenData, Is.EqualTo(Encoding.UTF8.GetBytes(token)));
            }
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public async Task OpenApiWebSocketUpgradeWithExpiredTokenIsRejectedAsync(
            bool tokenInSubProtocol,
            bool useSameTokenPolicy)
        {
            // Expired, but within the JwtBearer default clock skew of five
            // minutes, so the scheme alone still accepts it.
            DateTime now = DateTime.UtcNow;
            string token = CreateJwt(s_jwtSigningKey, notBefore: now.AddMinutes(-2), expires: now.AddSeconds(-30));
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                configureListenerServices: useSameTokenPolicy
                    ? services => ConfigureSameTokenPolicy(services, token)
                    : null)
                .ConfigureAwait(false);

            using ClientWebSocket socket = tokenInSubProtocol
                ? await listener.ConnectWebSocketAsync(
                    Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token,
                    authorization: null).ConfigureAwait(false)
                : await listener.ConnectWebSocketAsync(
                    Profiles.OpcUaWsSubProtocolOpenApi,
                    new AuthenticationHeaderValue("Bearer", token)).ConfigureAwait(false);

            Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(listener.Upgrade.HasAuthorizationHeader, Is.EqualTo(!tokenInSubProtocol));
            Assert.That(listener.Callback.LastRequest, Is.Null);
        }

        [TestCase("validation", false)]
        [TestCase("cookie", false)]
        [TestCase("middleware", false)]
        [TestCase("startup", false)]
        [TestCase("startup", true)]
        public async Task UpgradeRejectsCredentialsExpiringDuringResponseCallbacksAsync(string phase, bool http2)
        {
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            bool started = false;
            void ExpireOnStarting(IApplicationBuilder app)
            {
                app.Use((request, next) =>
                {
                    request.Response.OnStarting(async () =>
                    {
                        await Task.Yield();
                        clock.Advance(TimeSpan.FromMinutes(2));
                    });
                    return next(request);
                });
            }
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                timeProvider: clock,
                configureListenerServices: phase == "startup"
                    ? services => services.AddSingleton<IStartupFilter>(
                        new CaptureBeforeAuthentication(ExpireOnStarting))
                    : null,
                configureBeforeWebApi: phase switch
                {
                    "middleware" => ExpireOnStarting,
                    "cookie" => app => app.UseCookiePolicy(new CookiePolicyOptions
                    {
                        OnAppendCookie = _ => clock.Advance(TimeSpan.FromMinutes(2))
                    }),
                    _ => null
                },
                configureBearer: options => options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        context.Response.Cookies.Append("verified", "discard");
                        context.Response.OnStarting(async () =>
                        {
                            await Task.Yield();
                            context.Response.Headers["X-Verified"] = "discard";
                            started = true;
                            if (phase == "validation")
                            {
                                clock.Advance(TimeSpan.FromMinutes(2));
                            }
                        });
                        return Task.CompletedTask;
                    }
                }).ConfigureAwait(false);
            string token = CreateJwt(s_jwtSigningKey, expires: clock.GetUtcNow().UtcDateTime.AddMinutes(1));
            using HttpMessageInvoker? connection = http2 ? AuthListener.CreateHttp2Connection() : null;
            using ClientWebSocket socket = await listener.ConnectWebSocketAsync(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null, connection)
                .ConfigureAwait(false);

            Assert.That(started, Is.True);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(socket.HttpResponseHeaders!.ContainsKey("Set-Cookie"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("X-Verified"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Sec-WebSocket-Protocol"), Is.False);
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Sec-WebSocket-Accept"), Is.False);
        }

        /// <summary>
        /// 40 days exceeds a single timer wait, so the expiry wait re-arms.
        /// </summary>
        [TestCase(5.0, false, false)]
        [TestCase(40 * 24 * 60.0, false, false)]
        [TestCase(5.0, true, false)]
        [TestCase(5.0, true, true)]
        public async Task OpenApiWebSocketIsClosedWhenTheTokenExpiresAsync(
            double lifetimeMinutes,
            bool useSameTokenPolicy,
            bool customOnly)
        {
            var lifetime = TimeSpan.FromMinutes(lifetimeMinutes);
            // The listener enforces the expiry on its own clock, so the
            // handshake is not raced against a short real-time token.
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string token = customOnly
                ? Guid.NewGuid().ToString("N")
                : CreateJwt(s_jwtSigningKey, notBefore: now.AddMinutes(-1), expires: now + lifetime);
            // Advance the credential clock independently of the connection's idle deadline.
            await using AuthListener listener = await OpenAuthListenerAsync(
                "bearer",
                timeProvider: clock,
                configureSettings: settings => settings.Configuration!.ChannelLifetime = 0,
                configureListenerServices: useSameTokenPolicy
                    ? services => ConfigureSameTokenPolicy(services, token, customOnly ? now + lifetime : null)
                    : null)
                .ConfigureAwait(false);

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token, authorization: null)
                .ConfigureAwait(false);
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open));

            // A served request proves the server's receive loop, and with it
            // the expiry wait armed before it, is running.
            Assert.That(
                await listener.SendWebSocketRequestAsync(socket, CreateReadRequest(9)).ConfigureAwait(false),
                Is.InstanceOf<ReadResponse>());

            // Shortly before the expiry the channel still serves requests.
            clock.Advance(lifetime - TimeSpan.FromMinutes(1));
            Assert.That(
                await listener.SendWebSocketRequestAsync(socket, CreateReadRequest(10)).ConfigureAwait(false),
                Is.InstanceOf<ReadResponse>());

            // Step past the expiry. The server re-arms its wait on a pool
            // thread, possibly from a time read before the last step, so
            // keep stepping by a whole lifetime (the longest wait it can
            // arm) until the channel is dropped.
            byte[] buffer = new byte[1024];
            Task<WebSocketReceiveResult> receive = socket.ReceiveAsync(new ArraySegment<byte>(buffer), default);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (!receive.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(30))
            {
                clock.Advance(lifetime);
                await Task.WhenAny(receive, Task.Delay(100)).ConfigureAwait(false);
            }
            Assert.That(receive.IsCompleted, Is.True,
                "The server must drop the channel when the token of its upgrade expires.");
            try
            {
                WebSocketReceiveResult result = await receive.ConfigureAwait(false);
                Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));
            }
            catch (WebSocketException)
            {
                // Aborted by the server.
            }
        }

        private static ReadRequest CreateReadRequest(uint requestHandle)
        {
            return new ReadRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = requestHandle, Timestamp = DateTime.UtcNow }
            };
        }

        private static void ConfigureSameTokenPolicy(
            IServiceCollection services, string token, DateTimeOffset? validatedExpiry = null)
        {
            const string scheme = "SameTokenPolicy";
            services.AddAuthentication().AddScheme<SameTokenPolicyOptions, SameTokenPolicyHandler>(
                scheme, options =>
                {
                    options.Token = token;
                    options.ValidatedExpiry = validatedExpiry;
                });
            services.AddAuthorizationBuilder().SetDefaultPolicy(
                new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser().Build());
        }

        [Test]
        public async Task OpenApiWebSocketUpgradeIsRefusedWhenTheAuthenticatorThrowsAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync("basic").ConfigureAwait(false);
            IServiceRequest warmUp = await WarmUpPipelineAsync(listener).ConfigureAwait(false);
            listener.Listener.WssOpenApiUpgradeAuthenticator =
                _ => throw new InvalidOperationException("authenticator failure");

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApi, CreateAuthorizationHeader("basic-valid"))
                .ConfigureAwait(false);

            Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(listener.Callback.LastRequest, Is.SameAs(warmUp));
        }

        [Test]
        public async Task OpenApiWebSocketUpgradeIsRefusedWhenTheIdentityCannotBeResolvedAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync("basic").ConfigureAwait(false);
            IServiceRequest warmUp = await WarmUpPipelineAsync(listener).ConfigureAwait(false);
            listener.Listener.WssOpenApiIdentityResolver =
                _ => throw new InvalidOperationException("identity failure");

            using ClientWebSocket socket = await listener
                .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApi, CreateAuthorizationHeader("basic-valid"))
                .ConfigureAwait(false);

            Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(listener.Callback.LastRequest, Is.SameAs(warmUp));
        }

        [Test]
        public async Task RefusedUpgradeOverHttp2KeepsItsConnectionCountedAsync()
        {
            await using AuthListener listener = await OpenAuthListenerAsync(
                "basic",
                configureSettings: settings => settings.MaxChannelCount = 2).ConfigureAwait(false);
            int firstConnects = 0;
            using HttpMessageInvoker first = AuthListener.CreateHttp2Connection(
                () => Interlocked.Increment(ref firstConnects));

            // Refuse an upgrade on an HTTP/2 connection. The upgrade is admitted
            // on a slot of its own next to its connection, and the readiness
            // probe may still hold one for a moment.
            HttpStatusCode refusal = default;
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (refusal != HttpStatusCode.Unauthorized && DateTime.UtcNow < deadline)
            {
                using ClientWebSocket socket = await listener
                    .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolOpenApi, authorization: null, first)
                    .ConfigureAwait(false);
                Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open));
                refusal = socket.HttpStatusCode;
                if (refusal != HttpStatusCode.Unauthorized)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }
            Assert.That(refusal, Is.EqualTo(HttpStatusCode.Unauthorized));

            // The refused stream returned its own slot, which a second
            // connection takes.
            using HttpMessageInvoker second = AuthListener.CreateHttp2Connection();
            using (HttpResponseMessage admitted = await listener
                .PostAsync("/read", CreateReadRequest(1), CreateAuthorizationHeader("basic-valid"), second)
                .ConfigureAwait(false))
            {
                Assert.That(admitted.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // The HTTP/2 connection outlives the refused stream, so it keeps
            // its connection slot: a third connection is admitted only by
            // reclaiming the connection idle longest, which is the first ...
            int connectsBefore = Volatile.Read(ref firstConnects);
            using (HttpMessageInvoker third = AuthListener.CreateHttp2Connection())
            using (HttpResponseMessage admitted = await listener
                .PostAsync("/read", CreateReadRequest(1), CreateAuthorizationHeader("basic-valid"), third)
                .ConfigureAwait(false))
            {
                Assert.That(admitted.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // ... whose client then needs a new connection for its next request.
            // The client may still send that request on the reclaimed connection
            // before it sees the reset; it then fails once and is sent again.
            HttpResponseMessage response;
            try
            {
                response = await listener
                    .PostAsync("/read", CreateReadRequest(2), CreateAuthorizationHeader("basic-valid"), first)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                response = await listener
                    .PostAsync("/read", CreateReadRequest(2), CreateAuthorizationHeader("basic-valid"), first)
                    .ConfigureAwait(false);
            }
            using (response)
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(response.Version, Is.EqualTo(HttpVersion.Version20));
            }
            Assert.That(Volatile.Read(ref firstConnects), Is.EqualTo(connectsBefore + 1));
        }

        /// <summary>
        /// Every WebSocket of an HTTP/2 connection takes a channel slot of its
        /// own, so the streams of one connection cannot exceed the channel
        /// limit, and reclaiming a slot closes the socket that held it.
        /// </summary>
        [Test]
        public async Task WebSocketsOfOneHttp2ConnectionAreCountedAndReclaimedOneByOneAsync()
        {
            const int kMaxChannelCount = 3;
            const int kSockets = 6;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "basic",
                configureSettings: settings => settings.MaxChannelCount = kMaxChannelCount).ConfigureAwait(false);
            using HttpMessageInvoker connection = AuthListener.CreateHttp2Connection();
            var sockets = new List<ClientWebSocket>();
            var receives = new List<Task>();
            using var stop = new CancellationTokenSource();
            try
            {
                for (int i = 0; i < kSockets; i++)
                {
                    ClientWebSocket socket = await listener
                        .ConnectWebSocketAsync(Profiles.OpcUaWsSubProtocolUaJson, authorization: null, connection)
                        .ConfigureAwait(false);
                    sockets.Add(socket);
                    if (socket.State == WebSocketState.Open)
                    {
                        // completes once the server ends the stream.
                        receives.Add(socket.ReceiveAsync(new ArraySegment<byte>(new byte[16]), stop.Token));
                    }
                }
                Assert.That(receives, Is.Not.Empty, "No WebSocket was accepted over HTTP/2.");

                // Once the slots are taken a further socket is admitted only
                // by closing an idle one, so no more sockets than slots stay
                // open however many streams the one connection carries.
                Assert.That(receives, Has.Count.GreaterThan(kMaxChannelCount));
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                int open = int.MaxValue;
                while (DateTime.UtcNow < deadline)
                {
                    open = receives.Count(receive => !receive.IsCompleted);
                    if (open <= kMaxChannelCount)
                    {
                        break;
                    }
                    await Task.Delay(50).ConfigureAwait(false);
                }
                Assert.That(open, Is.LessThanOrEqualTo(kMaxChannelCount));
            }
            finally
            {
                stop.Cancel();
                foreach (ClientWebSocket socket in sockets)
                {
                    socket.Dispose();
                }
                try
                {
                    await Task.WhenAll(receives).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // aborted or cancelled receives.
                }
            }
        }

        [Test]
        public async Task WebSocketsOverHttp1AndHttp2ShareOneChannelLimitAsync()
        {
            const int kMaxChannelCount = 3;
            await using AuthListener listener = await OpenAuthListenerAsync(
                "basic",
                configureSettings: settings => settings.MaxChannelCount = kMaxChannelCount).ConfigureAwait(false);
            using HttpMessageInvoker connection = AuthListener.CreateHttp2Connection();
            var sockets = new List<ClientWebSocket>();
            var receives = new List<Task>();
            using var stop = new CancellationTokenSource();
            try
            {
                // two sockets on connections of their own, then three on one
                // HTTP/2 connection.
                for (int i = 0; i < 5; i++)
                {
                    ClientWebSocket socket = await listener
                        .ConnectWebSocketAsync(
                            Profiles.OpcUaWsSubProtocolUaJson,
                            authorization: null,
                            i < 2 ? null : connection)
                        .ConfigureAwait(false);
                    sockets.Add(socket);
                    if (socket.State == WebSocketState.Open)
                    {
                        receives.Add(socket.ReceiveAsync(new ArraySegment<byte>(new byte[16]), stop.Token));
                    }
                }

                // A socket over HTTP/2 is admitted only by closing an idle
                // one, whichever protocol that one was opened with.
                Assert.That(receives, Has.Count.GreaterThan(2), "No WebSocket was accepted over HTTP/2.");
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                int open = int.MaxValue;
                while (DateTime.UtcNow < deadline)
                {
                    open = receives.Count(receive => !receive.IsCompleted);
                    if (open <= kMaxChannelCount)
                    {
                        break;
                    }
                    await Task.Delay(50).ConfigureAwait(false);
                }
                Assert.That(open, Is.LessThanOrEqualTo(kMaxChannelCount));
            }
            finally
            {
                stop.Cancel();
                foreach (ClientWebSocket socket in sockets)
                {
                    socket.Dispose();
                }
                try
                {
                    await Task.WhenAll(receives).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // aborted or cancelled receives.
                }
            }
        }

        [TestCase("1700000000", 1_700_000_000_000L)]
        [TestCase("1700000000.25", 1_700_000_000_250L)]
        public void CredentialExpiryIsReadFromTheExpClaim(string exp, long expectedUnixMilliseconds)
        {
            DateTimeOffset? expiry = HttpsTransportListener.GetCredentialExpiry(CreatePrincipal(exp));

            Assert.That(expiry, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(expectedUnixMilliseconds)));
        }

        [Test]
        public void CredentialExpiryOutOfRangeIsClamped()
        {
            Assert.That(
                HttpsTransportListener.GetCredentialExpiry(CreatePrincipal("-1e300")),
                Is.EqualTo(DateTimeOffset.MinValue),
                "An exp before the representable range must count as expired.");
            Assert.That(
                HttpsTransportListener.GetCredentialExpiry(CreatePrincipal("1e300")),
                Is.EqualTo(DateTimeOffset.MaxValue));
        }

        [TestCase(null)]
        [TestCase("not-a-number")]
        [TestCase("NaN")]
        public void CredentialWithoutUsableExpClaimHasNoExpiry(string? exp)
        {
            Assert.That(HttpsTransportListener.GetCredentialExpiry(CreatePrincipal(exp)), Is.Null);
        }

        [Test]
        public void OnlyAuthenticatedIdentitiesConstrainTheSocketExpiry()
        {
            var ignored = new ClaimsIdentity([new Claim("exp", "0")]);
            var principal = new ClaimsPrincipal(
            [
                ignored,
                new ClaimsIdentity([new Claim("exp", "20")], "Bearer"),
                new ClaimsIdentity([new Claim("exp", "10")], "other"),
                ignored
            ]);

            Assert.That(HttpsTransportListener.GetCredentialExpiry(principal),
                Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(10)));
        }

        [Test]
        public void UnauthenticatedPrincipalHasNoCredentialExpiry()
        {
            var anonymous = new ClaimsPrincipal(new ClaimsIdentity([new Claim("exp", "1")]));

            Assert.That(HttpsTransportListener.GetCredentialExpiry(anonymous), Is.Null);
            Assert.That(HttpsTransportListener.GetCredentialExpiry(null), Is.Null);
        }

        /// <summary>
        /// The listener builds its pipeline, and with it the contributor's
        /// WebSocket hooks, on the first request; send one so a test can
        /// replace a hook afterwards. Returns the request the server saw.
        /// </summary>
        private static async Task<IServiceRequest> WarmUpPipelineAsync(AuthListener listener)
        {
            using HttpResponseMessage response = await listener
                .PostReadAsync(CreateAuthorizationHeader("basic-valid"))
                .ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            return listener.Callback.LastRequest!;
        }

        private static ClaimsPrincipal CreatePrincipal(string? exp)
        {
            Claim[] claims = exp == null
                ? [new Claim(ClaimTypes.Name, "alice")]
                : [new Claim(ClaimTypes.Name, "alice"), new Claim("exp", exp)];
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        }

        private async Task<AuthListener> OpenAuthListenerAsync(
            string authMode,
            X509Certificate2? clientCertificate = null,
            Action<IServiceCollection>? configureServices = null,
            Action<WebApiTransportOptions>? configureWebApi = null,
            TimeProvider? timeProvider = null,
            Action<TransportListenerSettings>? configureSettings = null,
            Action<IServiceCollection>? configureListenerServices = null,
            Action<JwtBearerOptions>? configureBearer = null,
            bool decorateWebApi = false,
            Action<IApplicationBuilder>? configureBeforeWebApi = null)
        {
            var services = new ServiceCollection();
            configureServices?.Invoke(services);
            services.AddLogging();
            services.AddSingleton(m_telemetry!);
            IOpcUaBuilder builder = services.AddOpcUa();
            builder.AddWebApiTransport(configureWebApi);
            switch (authMode)
            {
                case "basic":
                    builder.AddWebApiBasicAuth((user, password) => Task.FromResult(
                        user == "alice" && password == "secret"
                            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "Basic"))
                            : null));
                    break;
                case "bearer":
                    builder.AddWebApiBearerAuth(o =>
                    {
                        o.RequireHttpsMetadata = false;
                        o.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidIssuer = kJwtIssuer,
                            ValidAudience = kJwtAudience,
                            IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                        };
                        configureBearer?.Invoke(o);
                    });
                    break;
                case "bearer-custom-challenge":
                    builder.AddWebApiBearerAuth(o =>
                    {
                        o.RequireHttpsMetadata = false;
                        o.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidIssuer = kJwtIssuer,
                            ValidAudience = kJwtAudience,
                            IssuerSigningKey = new SymmetricSecurityKey(s_jwtSigningKey)
                        };
                        // A handler that writes the challenge response
                        // itself, after which the status is read-only.
                        o.Events = new JwtBearerEvents
                        {
                            OnChallenge = async context =>
                            {
                                context.HandleResponse();
                                await context.Response.WriteAsync("custom challenge").ConfigureAwait(false);
                                await context.Response.Body.FlushAsync().ConfigureAwait(false);
                            }
                        };
                    });
                    break;
                case "mtls":
                    builder.AddWebApiMutualTlsAuth(o =>
                    {
                        o.AllowedCertificateTypes = CertificateTypes.SelfSigned;
                        o.RevocationMode = X509RevocationMode.NoCheck;
                    });
                    break;
                case "listener-bearer":
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(authMode));
            }

            // Wire the listener from the application container exactly as
            // AddWebApiTransport() does for the registered HTTPS factories.
            ServiceProvider provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true });
            var callback = new StubTransportListenerCallback();
            var factory = new HttpsTransportListenerFactory();
            var upgrade = new WebSocketUpgradeRecorder(configureListenerServices, configureBeforeWebApi);
            WebApiHttpsStartupContributor webApiContributor =
                provider.GetRequiredService<WebApiHttpsStartupContributor>();
            IHttpsListenerStartupContributor webApi = decorateWebApi
                ? new WebApiContributorDecorator(webApiContributor)
                : webApiContributor;
            if (authMode == "listener-bearer")
            {
                factory.StartupContributors.Add(webApi);
                factory.StartupContributors.Add(upgrade);
            }
            else
            {
                factory.StartupContributors.Add(upgrade);
                factory.StartupContributors.Add(webApi);
            }
            HttpsTransportListener listener;
            int port;
            try
            {
                (listener, port) = await OpenListenerOnFreePortAsync(
                    () =>
                    {
                        var created = (HttpsTransportListener)factory.Create(m_telemetry!);
                        created.TimeProvider = timeProvider ?? TimeProvider.System;
                        return created;
                    },
                    p =>
                    {
                        TransportListenerSettings settings =
                            CreateListenerSettings(m_certificateRegistry!, p, mutualTls: authMode == "mtls");
                        configureSettings?.Invoke(settings);
                        return settings;
                    },
                    callback).ConfigureAwait(false);
            }
            catch
            {
                await provider.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var result = new AuthListener(
                provider,
                provider.GetRequiredService<WebApiServer>(),
                listener,
                callback,
                upgrade);
            try
            {
                await WaitForListenerReadyAsync(port).ConfigureAwait(false);
                result.Connect(port, clientCertificate);
                return result;
            }
            catch
            {
                await result.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static AuthenticationHeaderValue? CreateAuthorizationHeader(string credential)
        {
            return credential switch
            {
                "none" or "client-cert" => null,
                "basic-valid" => new AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret"))),
                "basic-wrong" => new AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:wrong"))),
                "bearer-valid" => new AuthenticationHeaderValue("Bearer", CreateJwt(s_jwtSigningKey)),
                "bearer-forged" => new AuthenticationHeaderValue(
                    "Bearer", CreateJwt(RandomNumberGenerator.GetBytes(64))),
                "bearer-bogus" => new AuthenticationHeaderValue("Bearer", "not.a.jwt"),
                _ => throw new ArgumentOutOfRangeException(nameof(credential))
            };
        }

        private static string CreateJwt(
            byte[] signingKey,
            DateTime? notBefore = null,
            DateTime? expires = null,
            string subject = "alice",
            Claim[]? additionalClaims = null)
        {
            DateTime now = DateTime.UtcNow;
            var token = new JwtSecurityToken(
                issuer: kJwtIssuer,
                audience: kJwtAudience,
                claims: [new Claim(JwtRegisteredClaimNames.Sub, subject), .. additionalClaims ?? []],
                notBefore: notBefore ?? now.AddMinutes(-1),
                expires: expires ?? now.AddMinutes(5),
                signingCredentials: new SigningCredentials(
                    new SymmetricSecurityKey(signingKey),
                    Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private static X509Certificate2 CreateClientCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=webapi-mtls-client",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: false));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
            using X509Certificate2 certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-5),
                DateTimeOffset.UtcNow.AddHours(1));
            // Reload from PFX so SChannel can use the private key for client auth.
            return X509CertificateLoader.LoadPkcs12(
                certificate.Export(X509ContentType.Pfx),
                password: null,
                keyStorageFlags: X509KeyStorageFlags.Exportable);
        }

        /// <summary>
        /// Maps every principal to a fresh identity and records the last
        /// mapping, so a test can tell which identity a channel carries.
        /// </summary>
        private sealed class UpstreamIdentityProvider : ISessionlessIdentityProvider
        {
            public IUserIdentity? LastIdentity { get; private set; }
            public bool LastAuthenticated { get; private set; }

            public IUserIdentity? Resolve(HttpContext context)
            {
                LastAuthenticated = context.User.Identity?.IsAuthenticated == true;
                LastIdentity = new UserIdentity("upstream", Encoding.UTF8.GetBytes("unused"));
                return LastIdentity;
            }
        }

        private sealed class ValidationScopeIdentityProvider : ISessionlessIdentityProvider
        {
            private readonly TaskCompletionSource<ValidationScopeProbe> m_probe =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<ValidationScopeProbe> Probe => m_probe.Task;

            public IUserIdentity? Resolve(HttpContext context)
            {
                if (context.Items.TryGetValue(typeof(ValidationScopeProbe), out object? value) &&
                    value is ValidationScopeProbe probe)
                {
                    m_probe.TrySetResult(probe);
                }
                else
                {
                    m_probe.TrySetException(
                        new InvalidOperationException("The validated request is missing its probe."));
                }
                return DefaultSessionlessIdentityProvider.Instance.Resolve(context);
            }
        }

        private sealed class NullIdentityProvider : ISessionlessIdentityProvider
        {
            public IUserIdentity? Resolve(HttpContext context)
            {
                return null;
            }
        }

        private sealed class AmbientIdentityProvider(IHttpContextAccessor accessor) : ISessionlessIdentityProvider
        {
            public IUserIdentity Resolve(HttpContext context)
            {
                if (!ReferenceEquals(context, accessor.HttpContext))
                {
                    throw new InvalidOperationException("The application mapper needs the real request context.");
                }
                return new UserIdentity("ambient", Encoding.UTF8.GetBytes("unused"));
            }
        }

        private sealed class SameTokenPolicyOptions : AuthenticationSchemeOptions
        {
            public string? Token { get; set; }
            public DateTimeOffset? ValidatedExpiry { get; set; }
        }

        private sealed class SameTokenPolicyHandler(
            IOptionsMonitor<SameTokenPolicyOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : AuthenticationHandler<SameTokenPolicyOptions>(options, logger, encoder),
            IWssBearerTokenHandler
        {
            public bool TryGetValidatedTokenExpiry(string accessToken, out DateTimeOffset expiresAt)
            {
                expiresAt = Options.ValidatedExpiry ?? DateTimeOffset.UtcNow.AddDays(1);
                return string.Equals(Options.Token, accessToken, StringComparison.Ordinal);
            }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Options.Token is not { } token ||
                    !string.Equals(
                        Request.Headers.Authorization.ToString(), $"Bearer {token}", StringComparison.Ordinal))
                {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }

                if (Scheme.Name is "custom-handler" or "untracked" or "untracked-rejected")
                {
                    Context.Items["header-grant"] = true;
                    Response.Headers["X-Header-Grant"] = "header";
                    Response.Cookies.Append("grant", "header");
                    Response.OnStarting(() =>
                    {
                        Response.Headers["X-Header-Starting"] = "header";
                        return Task.CompletedTask;
                    });
                }
                var principal = new ClaimsPrincipal(
                    new ClaimsIdentity(
                        [new Claim(ClaimTypes.Name, "policy-user", ClaimValueTypes.String, kJwtIssuer)], Scheme.Name));
                var properties = new AuthenticationProperties
                {
                    ExpiresUtc = Options.ValidatedExpiry == null ? DateTimeOffset.UtcNow.AddDays(1) : null
                };
                properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = token }]);
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(principal, properties, Scheme.Name)));
            }
        }

        private sealed class WebApiContributorDecorator(WebApiHttpsStartupContributor inner) :
            IHttpsListenerStartupContributor,
            IHttpsListenerServiceContributor
        {
            public void Configure(IApplicationBuilder appBuilder, HttpsTransportListener listener)
            {
                inner.Configure(appBuilder, listener);
            }

            public void ConfigureServices(IServiceCollection services, HttpsTransportListener listener)
            {
                inner.ConfigureServices(services, listener);
            }
        }

        private sealed class ValidationScopeProbe : IAsyncDisposable
        {
            private readonly TaskCompletionSource m_disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Disposal => m_disposal.Task;

            public ValueTask DisposeAsync()
            {
                m_disposal.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }

        private sealed class RecordingAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
        {
            private readonly AuthorizationMiddlewareResultHandler m_inner = new();

            public async Task HandleAsync(
                RequestDelegate next,
                HttpContext context,
                AuthorizationPolicy policy,
                PolicyAuthorizationResult authorizeResult)
            {
                if (authorizeResult.Forbidden)
                {
                    context.Response.Headers["X-Test-Policy-Forbid"] =
                        context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                }
                await m_inner.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
                if (authorizeResult.Forbidden && !context.Response.HasStarted)
                {
                    await context.Response.WriteAsync("Denied by the listener policy.").ConfigureAwait(false);
                }
            }
        }

        private sealed class IdentityProviderRecorder
        {
            public ConcurrentQueue<string?> Users { get; } = new();
            public ConcurrentQueue<ScopedDependency> Dependencies { get; } = new();
        }

        // Instantiated by the DI container through AddScoped registrations.
        // TODO: Remove the pragma when CA1812 tracks DI registrations.
#pragma warning disable CA1812
        private sealed class ScopedDependency : IDisposable
        {
            public bool Disposed { get; private set; }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        private sealed class RecordingIdentityProvider : ISessionlessIdentityProvider
        {
            private readonly IdentityProviderRecorder m_recorder;
            private readonly ScopedDependency m_dependency;

            public RecordingIdentityProvider(IdentityProviderRecorder recorder, ScopedDependency dependency)
            {
                m_recorder = recorder;
                m_dependency = dependency;
            }

            public IUserIdentity? Resolve(HttpContext context)
            {
                m_recorder.Users.Enqueue(context.User.Identity?.Name);
                m_recorder.Dependencies.Enqueue(m_dependency);
                return null;
            }
        }
#pragma warning restore CA1812

        /// <summary>
        /// Records incoming upgrade credentials before authentication can modify the headers.
        /// </summary>
        private sealed class WebSocketUpgradeRecorder(
            Action<IServiceCollection>? configureServices,
            Action<IApplicationBuilder>? configure) :
            IHttpsListenerStartupContributor,
            IHttpsListenerServiceContributor
        {
            /// <summary>
            /// Whether the client supplied an Authorization header on the last upgrade.
            /// </summary>
            public bool? HasAuthorizationHeader { get; private set; }

            /// <summary>
            /// Whether the client supplied a TLS certificate on the last upgrade.
            /// </summary>
            public bool? HasClientCertificate { get; private set; }

            /// <inheritdoc/>
            public void ConfigureServices(IServiceCollection services, HttpsTransportListener listener)
            {
                configureServices?.Invoke(services);
            }

            /// <inheritdoc/>
            public void Configure(IApplicationBuilder appBuilder, HttpsTransportListener listener)
            {
                configure?.Invoke(appBuilder);
                appBuilder.Use(async (context, next) =>
                {
                    if (context.WebSockets.IsWebSocketRequest)
                    {
                        HasAuthorizationHeader = context.Request.Headers.ContainsKey("Authorization");
                        HasClientCertificate = context.Connection.ClientCertificate != null;
                    }
                    await next(context).ConfigureAwait(false);
                });
            }
        }

        /// <summary>
        /// A listener whose REST authentication comes from an application
        /// container configured the way an operator would.
        /// </summary>
        private sealed class AuthListener : IAsyncDisposable
        {
            private readonly ServiceProvider m_provider;
            private readonly WebApiServer m_server;
            private readonly HttpsTransportListener m_listener;
            private HttpClientHandler? m_handler;
            private HttpClient? m_client;
            private int m_port;

            public AuthListener(
                ServiceProvider provider,
                WebApiServer server,
                HttpsTransportListener listener,
                StubTransportListenerCallback callback,
                WebSocketUpgradeRecorder upgrade)
            {
                m_provider = provider;
                m_server = server;
                m_listener = listener;
                Callback = callback;
                Upgrade = upgrade;
            }

            public StubTransportListenerCallback Callback { get; }

            public HttpsTransportListener Listener => m_listener;

            /// <summary>
            /// The incoming upgrade credentials observed before authentication.
            /// </summary>
            public WebSocketUpgradeRecorder Upgrade { get; }

            public void Connect(int port, X509Certificate2? clientCertificate)
            {
                m_port = port;
                m_handler = new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = static (_, _, _, _) => true
                };
                if (clientCertificate != null)
                {
                    m_handler.ClientCertificateOptions = ClientCertificateOption.Manual;
                    m_handler.ClientCertificates.Add(clientCertificate);
                }
                m_client = new HttpClient(m_handler)
                {
                    BaseAddress = new Uri($"https://localhost:{port}/")
                };
            }

            public Task<HttpResponseMessage> PostReadAsync(
                AuthenticationHeaderValue? authorization,
                string? protocolHeader = null)
            {
                return PostAsync(
                    "/read",
                    new ReadRequest
                    {
                        RequestHeader = new RequestHeader { RequestHandle = 1, Timestamp = DateTime.UtcNow }
                    },
                    authorization,
                    protocolHeader: protocolHeader);
            }

            public async Task<HttpResponseMessage> GetAsync(
                string path,
                AuthenticationHeaderValue? authorization)
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, path);
                message.Headers.Authorization = authorization;
                return await m_client!.SendAsync(message, HttpCompletionOption.ResponseContentRead)
                    .ConfigureAwait(false);
            }

            public async Task<HttpResponseMessage> PostAsync(
                string path,
                IServiceRequest request,
                AuthenticationHeaderValue? authorization,
                HttpMessageInvoker? http2Connection = null,
                string? protocolHeader = null)
            {
                byte[] body = WebApiBodyCodec.EncodeBody(
                    (IEncodeable)request,
                    m_server.MessageContext,
                    WebApiMediaType.ToEncoderOptions(WebApiEncoding.Compact));
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                    WebApiMediaType.FormatContentType(WebApiEncoding.Compact));
                if (http2Connection != null)
                {
                    using var http2Message = new HttpRequestMessage(
                        HttpMethod.Post,
                        new Uri(new Uri($"https://localhost:{m_port}/"), path))
                    {
                        Content = content,
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionExact
                    };
                    http2Message.Headers.Authorization = authorization;
                    return await http2Connection.SendAsync(http2Message, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                using var message = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = content
                };
                if (protocolHeader != null)
                {
                    message.Headers.Add("Sec-WebSocket-Protocol", protocolHeader);
                }
                message.Headers.Authorization = authorization;
                return await m_client!.SendAsync(message, HttpCompletionOption.ResponseContentRead)
                    .ConfigureAwait(false);
            }

            /// <summary>
            /// A client that keeps one HTTP/2 connection to the listener.
            /// </summary>
            public static HttpMessageInvoker CreateHttp2Connection(Action? onConnect = null)
            {
                var handler = new SocketsHttpHandler
                {
                    // The listener presents the test's self-signed certificate.
                    SslOptions =
                    {
                        RemoteCertificateValidationCallback = static (_, certificate, _, _) => certificate != null
                    }
                };
                if (onConnect != null)
                {
                    handler.ConnectCallback = async (context, ct) =>
                    {
                        onConnect();
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                        try
                        {
                            await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    };
                }
                return new HttpMessageInvoker(handler);
            }

            /// <summary>
            /// Upgrades to a WebSocket with the given sub-protocol. A
            /// refused upgrade returns the socket with the HTTP status of
            /// the refusal instead of throwing.
            /// </summary>
            public async Task<ClientWebSocket> ConnectWebSocketAsync(
                string subProtocol,
                AuthenticationHeaderValue? authorization,
                HttpMessageInvoker? http2Connection = null,
                string? firstSubProtocol = null)
            {
                var socket = new ClientWebSocket();
                if (firstSubProtocol != null)
                {
                    socket.Options.AddSubProtocol(firstSubProtocol);
                }
                socket.Options.AddSubProtocol(subProtocol);
                socket.Options.CollectHttpResponseDetails = true;
                if (authorization != null)
                {
                    socket.Options.SetRequestHeader("Authorization", authorization.ToString());
                }
                if (http2Connection != null)
                {
                    socket.Options.HttpVersion = HttpVersion.Version20;
                    socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                }
                // The REST client's handler carries the server certificate
                // validation and the client certificate.
                using var restConnection = new HttpMessageInvoker(m_handler!, disposeHandler: false);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await socket.ConnectAsync(
                        new Uri($"wss://localhost:{m_port}/"),
                        http2Connection ?? restConnection,
                        timeout.Token).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                    // Refused upgrade: HttpStatusCode carries the reason.
                }
                return socket;
            }

            public async Task<IServiceResponse> SendWebSocketRequestAsync(
                ClientWebSocket socket,
                ReadRequest request)
            {
                byte[] payload;
                using (var stream = new MemoryStream())
                {
                    using (var encoder = new JsonEncoder(stream, m_server.MessageContext, JsonEncoderOptions.Compact))
                    {
                        encoder.EncodeMessage(request, request.TypeId);
                    }
                    payload = stream.ToArray();
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await socket.SendAsync(
                    new ArraySegment<byte>(payload),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    timeout.Token).ConfigureAwait(false);

                using var received = new MemoryStream();
                byte[] buffer = new byte[8192];
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token)
                        .ConfigureAwait(false);
                    received.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                return JsonDecoder.DecodeMessage<IServiceResponse>(received.ToArray(), m_server.MessageContext);
            }

            public async ValueTask DisposeAsync()
            {
                m_client?.Dispose();
                m_handler?.Dispose();
                await m_listener.CloseAsync().ConfigureAwait(false);
                await m_listener.DisposeAsync().ConfigureAwait(false);
                await m_provider.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
