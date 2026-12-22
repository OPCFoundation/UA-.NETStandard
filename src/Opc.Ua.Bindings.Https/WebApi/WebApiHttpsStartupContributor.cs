// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Opc.Ua;
using Opc.Ua.Bindings;
using Opc.Ua.Bindings.WebApi.Authentication;
using Opc.Ua.Schema.OpenApi;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Bridges the OPC UA REST Minimal-API endpoints to the
    /// <see cref="HttpsTransportListener"/> Kestrel host. Installed on
    /// every HTTPS / WSS listener factory by
    /// <c>AddWebApiTransport()</c>; ASP.NET Core invokes
    /// <see cref="Configure(IApplicationBuilder, HttpsTransportListener)"/>
    /// once per listener instance, between
    /// <c>UseWebSockets()</c> and the terminal binary / JSON dispatcher.
    /// </summary>
    /// <remarks>
    /// The contributor registers Minimal-API routing services and
    /// the OPC UA REST endpoints (see
    /// <c>MapWebApiEndpoints</c>) — no MVC reflection-based
    /// controller discovery — so the binding is fully
    /// NativeAOT-compatible.
    /// </remarks>
    internal sealed class WebApiHttpsStartupContributor :
        IHttpsListenerStartupContributor,
        IHttpsListenerServiceContributor
    {
        private readonly WebApiServer m_server;
        private readonly IServiceProvider? m_applicationServices;
        private readonly WebApiTransportOptions m_options;
        private readonly WebApiOpenApiGenerator? m_openApiGenerator;

        /// <summary>
        /// Creates a contributor that replays the REST authentication
        /// set up on the application container into each listener host.
        /// </summary>
        /// <param name="server">The REST dispatcher.</param>
        /// <param name="applicationServices">
        /// The application container holding the <c>AddWebApi*Auth()</c>
        /// registrations and the <see cref="ISessionlessIdentityProvider"/>.
        /// </param>
        /// <param name="options">
        /// The options that select the service set and the OpenAPI
        /// document; the defaults when <c>null</c>.
        /// </param>
        /// <param name="openApiGenerator">
        /// The generator of the OpenAPI document; the endpoint creates a
        /// default one when <c>null</c>.
        /// </param>
        public WebApiHttpsStartupContributor(
            WebApiServer server,
            IServiceProvider? applicationServices = null,
            WebApiTransportOptions? options = null,
            WebApiOpenApiGenerator? openApiGenerator = null)
        {
            ArgumentNullException.ThrowIfNull(server);
            m_server = server;
            m_applicationServices = applicationServices;
            m_options = options ?? new WebApiTransportOptions();
            m_openApiGenerator = openApiGenerator;
        }

        /// <inheritdoc/>
        public void ConfigureServices(IServiceCollection services, HttpsTransportListener listener)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(listener);

            services.TryAddSingleton(m_server);
            services.TryAddSingleton<IWebApiServer>(m_server);
            if (m_openApiGenerator != null)
            {
                services.TryAddSingleton(m_openApiGenerator);
            }
            // Minimal-API endpoint mapping needs routing services; no
            // MVC controllers / AddApplicationPart reflection scan.
            services.AddRouting();
            // RequireAuthorization() metadata is enforced by the
            // UseAuthorization() middleware (added conditionally below)
            // which depends on AuthorizationPolicy services. Register
            // them unconditionally so the contributor's no-op pipeline
            // remains valid even before an auth opt-in lands; this is
            // a cheap registration (no runtime cost when no policies).
            services.AddAuthorization();

            AddApplicationAuthentication(services);
        }

        /// <summary>
        /// The listener host has its own service container, so the
        /// authentication schemes and identity provider registered on the
        /// application container by the <c>AddWebApi*Auth()</c> opt-ins
        /// are replayed into it. Without this the listener sees no
        /// scheme, skips <c>UseAuthentication()</c> /
        /// <c>RequireAuthorization()</c> and serves the REST routes
        /// unauthenticated.
        /// </summary>
        /// <remarks>
        /// The identity provider is resolved per request from an
        /// application-container scope that lives as long as the
        /// listener's request scope, so scoped providers (and their
        /// request-scoped dependencies) keep their lifetime; singleton
        /// providers resolve to the application's instance.
        /// </remarks>
        private void AddApplicationAuthentication(IServiceCollection services)
        {
            if (m_applicationServices == null)
            {
                return;
            }

            IServiceProvider applicationServices = m_applicationServices;
            if (applicationServices.GetService<IServiceProviderIsService>()?
                .IsService(typeof(ISessionlessIdentityProvider)) != false)
            {
                services.TryAddScoped<ISessionlessIdentityProvider>(
                    _ => new ApplicationIdentityProvider(applicationServices));
            }

            foreach (WebApiListenerAuthRegistration registration in m_applicationServices
                .GetServices<WebApiListenerAuthRegistration>())
            {
                OpcUaWebApiAuthenticationBuilderExtensions.EnsureWebApiPolicyScheme(services);
                registration.Register(services.AddAuthentication());
            }
        }

        /// <summary>
        /// Verifies that every scheme recorded by an
        /// <c>AddWebApi*Auth()</c> opt-in on the application container is
        /// registered on the listener host's container.
        /// </summary>
        /// <param name="listenerServices">The listener host's services.</param>
        /// <returns><c>true</c> when the application opted into authentication.</returns>
        /// <exception cref="InvalidOperationException">
        /// An opted-in scheme is missing on the listener host.
        /// </exception>
        private bool EnsureApplicationAuthSchemes(IServiceProvider listenerServices)
        {
            if (m_applicationServices == null)
            {
                return false;
            }

            bool authRequired = false;
            AuthenticationOptions? options = null;
            foreach (WebApiListenerAuthRegistration registration in m_applicationServices
                .GetServices<WebApiListenerAuthRegistration>())
            {
                authRequired = true;
                options ??= listenerServices.GetService<IOptions<AuthenticationOptions>>()?.Value;
                if (options?.SchemeMap.ContainsKey(registration.SchemeName) != true)
                {
                    throw new InvalidOperationException(
                        $"The OPC UA REST authentication scheme '{registration.SchemeName}' is not " +
                        "registered on the HTTPS listener host; refusing to serve the REST routes " +
                        "without the configured authentication.");
                }
            }
            return authRequired;
        }

        /// <summary>
        /// Listener-scoped forwarder to the application's
        /// <see cref="ISessionlessIdentityProvider"/>, resolved from an
        /// application-container scope that the listener container
        /// disposes with the request. Forwarding (instead of handing out
        /// the application's instance) keeps the listener container from
        /// disposing an application-owned provider.
        /// </summary>
        private sealed class ApplicationIdentityProvider : ISessionlessIdentityProvider, IDisposable
        {
            private readonly IServiceProvider m_applicationServices;
            private IServiceScope? m_scope;

            public ApplicationIdentityProvider(IServiceProvider applicationServices)
            {
                m_applicationServices = applicationServices;
            }

            public IUserIdentity? Resolve(HttpContext context)
            {
                m_scope ??= m_applicationServices.CreateScope();
                return m_scope.ServiceProvider
                    .GetService<ISessionlessIdentityProvider>()?
                    .Resolve(context);
            }

            public void Dispose()
            {
                m_scope?.Dispose();
            }
        }

        /// <inheritdoc/>
        public void Configure(IApplicationBuilder appBuilder, HttpsTransportListener listener)
        {
            ArgumentNullException.ThrowIfNull(appBuilder);
            ArgumentNullException.ThrowIfNull(listener);

            // Fail closed: every scheme the application opted into must
            // be registered on the host that serves the routes.
            // Otherwise the auth middleware would be skipped silently
            // and the REST routes served without the credential.
            bool authRequired = EnsureApplicationAuthSchemes(appBuilder.ApplicationServices);

            // Late-bind the dispatcher to the listener's transport
            // callback. By the time Configure runs Kestrel has been
            // built but not started, and listener.Callback has already
            // been wired by HttpsTransportListener.Open(...).
            // A shared Kestrel host also shares its DI root. Keep remote authority
            // in the listener branch, never in the application's mutable dispatcher.
            WebApiServer server = listener.MessageContext == null
                ? m_server
                : new WebApiServer(listener);
            appBuilder.Use((context, next) =>
            {
                context.Features.Set(server);
                return next();
            });

            // Mount routing + Minimal-API endpoints. Unmatched paths
            // fall through to the listener's terminal binary / JSON
            // dispatcher below, so the REST surface is additive —
            // existing routes and sub-protocols are unaffected.
            appBuilder.UseRouting();

            // app.UseAuthentication() must run after UseRouting() and
            // before UseEndpoints() for the auth handler resolved per
            // request to populate HttpContext.User in time for the
            // ISessionlessIdentityProvider hook. Only insert it when
            // at least one non-Anonymous auth scheme is registered;
            // bare AddWebApiTransport() (no auth) skips the
            // middleware entirely to preserve the historical anonymous
            // request flow.
            bool hasAuth = authRequired || HasNonAnonymousAuthScheme(appBuilder.ApplicationServices);
            if (hasAuth)
            {
                appBuilder.UseAuthentication();
                // UseAuthorization() enforces metadata produced by
                // RequireAuthorization() on the route group. Without
                // this middleware the authorization policy is silently
                // ignored.
                appBuilder.UseAuthorization();
            }
            appBuilder.UseEndpoints(endpoints =>
            {
                IEndpointConventionBuilder group = endpoints.MapWebApiEndpoints(m_options);
                if (hasAuth)
                {
                    // Require any successful authentication on every
                    // route, the OpenAPI document included; the discovery
                    // routes (FindServers / GetEndpoints) carry
                    // AllowAnonymous metadata so they remain reachable
                    // without a credential.
                    group.RequireAuthorization();
                }
            });

            // Wire WSS bearer-token validation so the
            // opcua+openapi+<accesstoken> sub-protocol no longer
            // accepts arbitrary tokens. The listener fail-closed
            // rejects when no validator is registered.
            listener.WssBearerTokenValidator = ValidateWssBearerTokenAsync;

            // The plain opcua+openapi upgrade is handled by the listener's
            // terminal dispatcher, not by a route, so RequireAuthorization()
            // never applies to it. Hold it to the same credential as the
            // REST routes.
            listener.WssOpenApiUpgradeAuthenticator = hasAuth ? AuthenticateWssOpenApiUpgradeAsync : null;
            listener.WssOpenApiIdentityResolver = ResolveWssOpenApiIdentity;
        }

        /// <summary>
        /// Authenticates and authorizes the plain <c>opcua+openapi</c>
        /// WebSocket upgrade with the default authorization policy, the
        /// one <c>RequireAuthorization()</c> applies to the REST routes, so
        /// Basic, Bearer (<c>Authorization</c> header) and the client
        /// certificate are honoured. On failure the request is answered
        /// by the authorization middleware result handler, with the
        /// challenge (401 and <c>WWW-Authenticate</c>) or forbid (403) of
        /// the policy's schemes.
        /// </summary>
        /// <param name="context">The upgrade request.</param>
        /// <returns><c>true</c> when the upgrade may be accepted.</returns>
        internal static async Task<bool> AuthenticateWssOpenApiUpgradeAsync(HttpContext context)
        {
            IServiceProvider services = context.RequestServices;
            AuthorizationPolicy policy = await services
                .GetRequiredService<IAuthorizationPolicyProvider>()
                .GetDefaultPolicyAsync()
                .ConfigureAwait(false);
            IPolicyEvaluator evaluator = services.GetRequiredService<IPolicyEvaluator>();
            AuthenticateResult authentication = await evaluator
                .AuthenticateAsync(policy, context)
                .ConfigureAwait(false);
            // The authorization middleware passes the HttpContext as the
            // resource; requirements of the default policy see the same.
            PolicyAuthorizationResult authorization = await evaluator
                .AuthorizeAsync(policy, authentication, context, resource: context)
                .ConfigureAwait(false);
            if (authorization.Succeeded)
            {
                return true;
            }
            // Challenge or forbid with the policy's schemes exactly as the
            // authorization middleware does for the REST routes.
            await services.GetRequiredService<IAuthorizationMiddlewareResultHandler>()
                .HandleAsync(static _ => Task.CompletedTask, context, policy, authorization)
                .ConfigureAwait(false);
            return false;
        }

        /// <summary>
        /// Maps the principal of an <c>opcua+openapi</c> upgrade through
        /// the <see cref="ISessionlessIdentityProvider"/> the REST routes
        /// use.
        /// </summary>
        /// <param name="context">The upgrade request.</param>
        /// <returns>The mapped identity, or <c>null</c>.</returns>
        private static IUserIdentity? ResolveWssOpenApiIdentity(HttpContext context)
        {
            return context.RequestServices
                .GetService<ISessionlessIdentityProvider>()?
                .Resolve(context);
        }

        /// <summary>
        /// Validates the bearer token presented in the WSS
        /// opcua+openapi+{accesstoken} sub-protocol using the registered
        /// JwtBearer authentication scheme options and events (via a
        /// per-call tracking <see cref="JwtBearerHandler"/> wrapper so
        /// the exact validated token is verified independently of
        /// <see cref="JwtBearerOptions.SaveToken"/>). Returns true only
        /// when the token authenticates; on success the resolved
        /// ClaimsPrincipal is published on HttpContext.User so downstream
        /// code (upstream-identity plumbing) can route it through the
        /// ISessionlessIdentityProvider hook.
        /// </summary>
        /// <param name="context"></param>
        /// <param name="accessToken"></param>
        /// <returns></returns>
        internal static async Task<bool> ValidateWssBearerTokenAsync(
            HttpContext context,
            string accessToken)
        {
            if (string.IsNullOrEmpty(accessToken))
            {
                return false;
            }
            IAuthenticationSchemeProvider schemes = context.RequestServices
                .GetRequiredService<IAuthenticationSchemeProvider>();
            AuthenticationScheme? bearerScheme = await schemes
                .GetSchemeAsync(WebApiAuthSchemes.Bearer)
                .ConfigureAwait(false);
            if (bearerScheme == null)
            {
                return false;
            }
            string bearerAuthorization = $"Bearer {accessToken}";
            // Authenticate in a fresh DI scope and HttpContext so a result cached
            // earlier by UseAuthentication() on the request's scoped
            // IAuthenticationHandlerProvider cannot mask or override accessToken.
            AsyncServiceScope scope = context.RequestServices.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                DefaultHttpContext tokenContext = CreateIsolatedTokenContext(
                    context,
                    scope.ServiceProvider,
                    bearerAuthorization);

                if (bearerScheme.HandlerType != typeof(JwtBearerHandler))
                {
                    // Non-standard handler: delegate through IAuthenticationService and
                    // fail closed unless the handler explicitly recorded the matching token.
                    IAuthenticationService authService = scope.ServiceProvider
                        .GetRequiredService<IAuthenticationService>();
                    AuthenticateResult fallbackResult = await authService
                        .AuthenticateAsync(tokenContext, WebApiAuthSchemes.Bearer)
                        .ConfigureAwait(false);
                    if (fallbackResult.Succeeded &&
                        fallbackResult.Principal != null &&
                        string.Equals(
                            fallbackResult.Properties?.GetTokenValue("access_token"),
                            accessToken,
                            StringComparison.Ordinal))
                    {
                        context.User = fallbackResult.Principal;
                        context.Request.Headers.Authorization = bearerAuthorization;
                        return true;
                    }
                    return false;
                }

                // Track the exact token passed into JwtBearer validation independently of
                // SaveToken and early ctx.Success() returns from OnTokenValidated.
                // Note: calling the handler directly also ensures a forwarded scheme cannot
                // bypass per-call event tracking.
                var tracker = new WssBearerValidationTracker(accessToken);
                var handler = new TrackingJwtBearerHandler(
                    scope.ServiceProvider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>(),
                    scope.ServiceProvider.GetRequiredService<ILoggerFactory>(),
                    scope.ServiceProvider.GetRequiredService<UrlEncoder>(),
                    tracker);
                await handler.InitializeAsync(bearerScheme, tokenContext).ConfigureAwait(false);
                AuthenticateResult result = await handler.AuthenticateAsync().ConfigureAwait(false);
                if (result.Succeeded && result.Principal != null && tracker.IsMatch)
                {
                    IClaimsTransformation? claimsTransformation =
                        scope.ServiceProvider.GetService<IClaimsTransformation>();
                    ClaimsPrincipal principal = claimsTransformation != null
                        ? await claimsTransformation.TransformAsync(result.Principal).ConfigureAwait(false)
                        : result.Principal;
                    // Publish both the validated principal and the validated Bearer header
                    // so downstream ISessionlessIdentityProvider (such as
                    // JwtClaimSessionlessIdentityProvider) recovers the same raw JWT.
                    context.User = principal;
                    context.Request.Headers.Authorization = bearerAuthorization;
                    return true;
                }
                return false;
            }
        }

        private sealed class WssBearerValidationTracker
        {
            private readonly string m_expectedToken;
            private string? m_selectedToken;
            private bool m_shortCircuited;
            private bool m_tokenValidated;

            public WssBearerValidationTracker(string expectedToken)
            {
                m_expectedToken = expectedToken;
            }

            public bool IsMatch =>
                !m_shortCircuited &&
                m_tokenValidated &&
                string.Equals(m_selectedToken, m_expectedToken, StringComparison.Ordinal);

            public void RecordShortCircuit()
            {
                m_shortCircuited = true;
            }

            public void RecordSelectedToken(MessageReceivedContext context)
            {
                // Mirrors JwtBearerHandler.HandleAuthenticateAsync token selection.
                string? token = context.Token;
                if (string.IsNullOrEmpty(token))
                {
                    string authorization = context.Request.Headers.Authorization.ToString();
                    if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        token = authorization["Bearer ".Length..].Trim();
                    }
                }
                m_selectedToken = token;
            }

            public void RecordTokenValidated()
            {
                m_tokenValidated = true;
            }
        }

        /// <summary>
        /// Wraps <see cref="JwtBearerHandler"/> events for a single isolated validation
        /// call without cloning or mutating shared <see cref="JwtBearerOptions"/>.
        /// </summary>
        private sealed class TrackingJwtBearerHandler : JwtBearerHandler
        {
            private readonly WssBearerValidationTracker m_tracker;

            public TrackingJwtBearerHandler(
                IOptionsMonitor<JwtBearerOptions> options,
                ILoggerFactory logger,
                UrlEncoder encoder,
                WssBearerValidationTracker tracker)
                : base(options, logger, encoder)
            {
                m_tracker = tracker;
            }

            protected override async Task InitializeEventsAsync()
            {
                await base.InitializeEventsAsync().ConfigureAwait(false);
                Events = new TrackingJwtBearerEvents(Events, m_tracker);
            }
        }

        private sealed class TrackingJwtBearerEvents : JwtBearerEvents
        {
            private readonly JwtBearerEvents m_inner;
            private readonly WssBearerValidationTracker m_tracker;

            public TrackingJwtBearerEvents(JwtBearerEvents inner, WssBearerValidationTracker tracker)
            {
                m_inner = inner;
                m_tracker = tracker;
            }

            public override Task AuthenticationFailed(AuthenticationFailedContext context) =>
                m_inner.AuthenticationFailed(context);

            public override Task Forbidden(ForbiddenContext context) =>
                m_inner.Forbidden(context);

            public override Task Challenge(JwtBearerChallengeContext context) =>
                m_inner.Challenge(context);

            public override async Task MessageReceived(MessageReceivedContext context)
            {
                await m_inner.MessageReceived(context).ConfigureAwait(false);
                if (context.Result != null)
                {
                    m_tracker.RecordShortCircuit();
                    return;
                }
                m_tracker.RecordSelectedToken(context);
            }

            public override Task TokenValidated(TokenValidatedContext context)
            {
                m_tracker.RecordTokenValidated();
                return m_inner.TokenValidated(context);
            }
        }

        private static DefaultHttpContext CreateIsolatedTokenContext(
            HttpContext context,
            IServiceProvider requestServices,
            string bearerAuthorization)
        {
            var tokenContext = new DefaultHttpContext
            {
                RequestServices = requestServices,
                RequestAborted = context.RequestAborted
            };
            tokenContext.Request.Method = context.Request.Method;
            tokenContext.Request.Scheme = context.Request.Scheme;
            tokenContext.Request.Protocol = context.Request.Protocol;
            tokenContext.Request.PathBase = context.Request.PathBase;
            tokenContext.Request.Path = context.Request.Path;
            tokenContext.Request.QueryString = context.Request.QueryString;

            foreach (KeyValuePair<string, StringValues> header in context.Request.Headers)
            {
                if (!string.Equals(header.Key, HeaderNames.Authorization, StringComparison.OrdinalIgnoreCase))
                {
                    tokenContext.Request.Headers[header.Key] = header.Value;
                }
            }
            tokenContext.Request.Headers.Authorization = bearerAuthorization;

            IHttpRequestIdentifierFeature? requestIdentifierFeature =
                context.Features.Get<IHttpRequestIdentifierFeature>();
            if (requestIdentifierFeature != null)
            {
                tokenContext.TraceIdentifier = requestIdentifierFeature.TraceIdentifier;
            }

            IHttpConnectionFeature? connectionFeature = context.Features.Get<IHttpConnectionFeature>();
            if (connectionFeature != null)
            {
                tokenContext.Connection.Id = connectionFeature.ConnectionId;
                tokenContext.Connection.LocalIpAddress = connectionFeature.LocalIpAddress;
                tokenContext.Connection.LocalPort = connectionFeature.LocalPort;
                tokenContext.Connection.RemoteIpAddress = connectionFeature.RemoteIpAddress;
                tokenContext.Connection.RemotePort = connectionFeature.RemotePort;
            }

            ITlsConnectionFeature? tlsConnectionFeature = context.Features.Get<ITlsConnectionFeature>();
            if (tlsConnectionFeature != null)
            {
                tokenContext.Features.Set<ITlsConnectionFeature>(
                    new IsolatedTlsConnectionFeature(tlsConnectionFeature));
            }

            ITlsHandshakeFeature? tlsHandshakeFeature = context.Features.Get<ITlsHandshakeFeature>();
            if (tlsHandshakeFeature != null)
            {
                tokenContext.Features.Set(tlsHandshakeFeature);
            }

            IHttpWebSocketFeature? webSocketFeature = context.Features.Get<IHttpWebSocketFeature>();
            if (webSocketFeature != null)
            {
                tokenContext.Features.Set<IHttpWebSocketFeature>(
                    new ReadOnlyWebSocketFeature(webSocketFeature.IsWebSocketRequest));
            }

            if (context.Features.Get<IItemsFeature>()?.Items is { Count: > 0 } items)
            {
                // Shallow-copy Items so prior middleware metadata is visible without leaking dictionary mutations.
                foreach (KeyValuePair<object, object?> item in items)
                {
                    tokenContext.Items[item.Key] = item.Value;
                }
            }

            return tokenContext;
        }

        /// <summary>
        /// Exposes the underlying connection's TLS client certificate (both
        /// <see cref="ClientCertificate"/> and <see cref="GetClientCertificateAsync"/>)
        /// to isolated token-validation callbacks while absorbing any local
        /// <see cref="ClientCertificate"/> mutations on the scratch context.
        /// </summary>
        private sealed class IsolatedTlsConnectionFeature : ITlsConnectionFeature
        {
            private readonly ITlsConnectionFeature m_inner;
            private X509Certificate2? m_clientCertificate;
            private bool m_hasOverride;

            public IsolatedTlsConnectionFeature(ITlsConnectionFeature inner)
            {
                m_inner = inner;
            }

            public X509Certificate2? ClientCertificate
            {
                get => m_hasOverride ? m_clientCertificate : m_inner.ClientCertificate;
                set
                {
                    m_clientCertificate = value;
                    m_hasOverride = true;
                }
            }

            public Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken cancellationToken)
            {
                return m_hasOverride
                    ? Task.FromResult(m_clientCertificate)
                    : m_inner.GetClientCertificateAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Exposes the upgrade request's <see cref="IHttpWebSocketFeature.IsWebSocketRequest"/>
        /// status to isolated token-validation callbacks without allowing a callback to
        /// accept the underlying WebSocket connection.
        /// </summary>
        private sealed class ReadOnlyWebSocketFeature : IHttpWebSocketFeature
        {
            public ReadOnlyWebSocketFeature(bool isWebSocketRequest)
            {
                IsWebSocketRequest = isWebSocketRequest;
            }

            public bool IsWebSocketRequest { get; }

            public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
            {
                return Task.FromException<WebSocket>(
                    new NotSupportedException(
                        "Cannot accept a WebSocket from the isolated token-validation context."));
            }
        }

        /// <summary>
        /// Resolves the AuthenticationOptions snapshot so that bindings
        /// composed without any AddWebApi*Auth() call don't pay the
        /// UseAuthentication() middleware cost (and don't change
        /// HttpContext.User semantics for the anonymous path). The
        /// options-based path keeps this purely synchronous — no
        /// sync-over-async on IAuthenticationSchemeProvider.
        /// </summary>
        /// <param name="services"></param>
        /// <returns></returns>
        private static bool HasNonAnonymousAuthScheme(IServiceProvider services)
        {
            IOptions<AuthenticationOptions>? options = services
                .GetService<IOptions<AuthenticationOptions>>();
            return options?.Value.Schemes.Any() == true;
        }
    }
}
#endif
