// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Features.Authentication;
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
            services.AddSingleton(new HttpsListenerServiceFinalizer(ConfigureIsolatedWssAuthentication));
        }

        /// <summary>
        /// Wraps the listener's ambient context and adds tracking to its framework JWT handlers.
        /// Runs after all listener service contributors have registered their services.
        /// </summary>
        internal static void ConfigureIsolatedWssAuthentication(IServiceCollection services)
        {
            WssHttpContextAccessor.Configure(services);
            services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, WssHandshakeFilter>());
            // Each preliminary operation needs a distinct view, disposed with its owning request scope.
            services.AddTransient<IsolatedTlsConnectionFeature>();
            DecorateAuthenticationService<IAuthenticationService>(
                services, static inner => new WssAuthenticationService(inner));
            DecorateAuthenticationService<IAuthenticationHandlerProvider>(
                services, static inner => new WssAuthenticationHandlerProvider(inner));
            DecorateAuthenticationService<IAuthorizationMiddlewareResultHandler>(
                services, static inner => new WssAuthorizationResultHandler(inner));
            for (int i = 0; i < services.Count; i++)
            {
                ServiceDescriptor descriptor = services[i];
                if (!descriptor.IsKeyedService &&
                    descriptor.ServiceType == typeof(JwtBearerHandler) &&
                    descriptor.ImplementationType == typeof(JwtBearerHandler))
                {
                    services[i] = ServiceDescriptor.Describe(
                        typeof(JwtBearerHandler),
                        typeof(TrackingJwtBearerHandler),
                        descriptor.Lifetime);
                }
            }
        }

        /// <summary>
        /// OnStarting runs in reverse order. Register before host startup filters so their
        /// callbacks cannot run after the final credential check.
        /// </summary>
        private sealed class WssHandshakeFilter : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            {
                return app =>
            {
                app.Use((context, invoke) =>
                {
                    if (HttpsTransportListener.IsWssBearerUpgrade(context))
                    {
                        context.Response.OnStarting(static state =>
                        {
                            var request = (HttpContext)state;
                            request.Features.Get<ValidatedWssBearerToken>()?.BeforeCommit?.Invoke();
                            return Task.CompletedTask;
                        }, context);
                        return WssValidationResponses.RunStartupAsync(context, invoke);
                    }
                    return invoke(context);
                });
                next(new WssMiddlewareBuilder(app));
            };
            }
        }

        /// <summary>
        /// The outcome of a middleware challenge is not known until it invokes next or
        /// returns. Restore the host response before the next middleware can write to it.
        /// </summary>
        private sealed class WssMiddlewareBuilder(IApplicationBuilder inner) : IApplicationBuilder
        {
            public IServiceProvider ApplicationServices
            {
                get => inner.ApplicationServices;
                set => inner.ApplicationServices = value;
            }

            public IFeatureCollection ServerFeatures => inner.ServerFeatures;
            public IDictionary<string, object?> Properties => inner.Properties;

            public IApplicationBuilder Use(Func<RequestDelegate, RequestDelegate> middleware)
            {
                inner.Use(next => middleware(context =>
                {
                    WssValidationResponses.ContinuePipeline(context);
                    return next(context);
                }));
                return this;
            }

            public IApplicationBuilder New()
            {
                return new WssMiddlewareBuilder(inner.New());
            }

            public RequestDelegate Build()
            {
                return inner.Build();
            }
        }

        private static void DecorateAuthenticationService<TService>(
            IServiceCollection services,
            Func<TService, TService> decorate) where TService : class
        {
            for (int i = 0, count = services.Count; i < count; i++)
            {
                ServiceDescriptor descriptor = services[i];
                if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(TService))
                {
                    continue;
                }

                object key = new();
                services.Add(descriptor.ImplementationInstance is TService instance
                    ? ServiceDescriptor.KeyedSingleton(typeof(TService), key, instance)
                    : descriptor.ImplementationFactory is { } factory
                        ? ServiceDescriptor.DescribeKeyed(
                            typeof(TService), key, (provider, _) => factory(provider),
                            descriptor.Lifetime)
                        : ServiceDescriptor.DescribeKeyed(
                            typeof(TService), key, descriptor.ImplementationType!,
                            descriptor.Lifetime));
                services[i] = ServiceDescriptor.Describe(
                    typeof(TService),
                    provider => decorate(provider.GetRequiredKeyedService<TService>(key)),
                    descriptor.Lifetime);
            }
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
                IServiceProvider services = m_scope.ServiceProvider;
                IHttpContextAccessor? accessor = services.GetService<IHttpContextAccessor>();
                if (accessor is not HttpContextAccessor { HttpContext: null })
                {
                    return services.GetService<ISessionlessIdentityProvider>()?.Resolve(context);
                }

                // The application container may still use the framework accessor. Bridge only the real
                // mapping call, after validation has ended, without replacing an existing ambient request.
                accessor.HttpContext = context;
                try
                {
                    return services.GetService<ISessionlessIdentityProvider>()?.Resolve(context);
                }
                finally
                {
                    accessor.HttpContext = null;
                }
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
            return (context.RequestServices.GetService<ISessionlessIdentityProvider>() ??
                DefaultSessionlessIdentityProvider.Instance).Resolve(context);
        }

        /// <summary>
        /// Validates the bearer token presented in the WSS
        /// opcua+openapi+{accesstoken} sub-protocol in an isolated request.
        /// Publishes the original request's authentication state only after the
        /// exact token authenticates and satisfies the default authorization policy.
        /// </summary>
        /// <param name="context"></param>
        /// <param name="accessToken"></param>
        /// <returns></returns>
        internal static async Task<bool> ValidateWssBearerTokenAsync(
            HttpContext context,
            string accessToken)
        {
            string bearerAuthorization = $"Bearer {accessToken}";
            // Authenticate in a fresh DI scope and HttpContext so a result cached
            // earlier by UseAuthentication() on the request's scoped
            // IAuthenticationHandlerProvider cannot mask or override accessToken.
            var scopes = new ConcurrentStack<AsyncServiceScope>();
            IServiceScopeFactory scopeFactory = context.RequestServices.GetRequiredService<IServiceScopeFactory>();
            IServiceProvider CreateScope()
            {
                AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                scopes.Push(scope);
                return scope.ServiceProvider;
            }

            bool requestOwnsScope = false;
            WssValidationResponses? responses = null;
            IDisposable? ambient = null;
            try
            {
                IServiceProvider services = CreateScope();
                DefaultHttpContext baseline = CreateIsolatedTokenContext(context, services, baseline: true);
                baseline.Request.Headers.Authorization = bearerAuthorization;
                if (context.Features.Get<WssRequestItemsSnapshot>() is { } snapshot)
                {
                    baseline.Items = new Dictionary<object, object?>(snapshot.Items);
                }
                DefaultHttpContext CreateAttempt() =>
                    CreateIsolatedTokenContext(baseline, CreateScope());
                DefaultHttpContext tokenContext = CreateIsolatedTokenContext(baseline, services);
                tokenContext.Items = new Dictionary<object, object?>(baseline.Items);
                var validationResponses = new WssValidationResponses(tokenContext)
                {
                    PrepareReplay = static features =>
                    {
                        features.Set(new WssAuthenticationResults([], null));
                        features.Set<IAuthenticateResultFeature>(null);
                    }
                };
                responses = validationResponses;
                IWssRequestContextIsolation? isolation = services.GetService<IWssRequestContextIsolation>() ??
                    services.GetService<IHttpContextAccessor>() as IWssRequestContextIsolation;
                if (isolation == null)
                {
                    throw new InvalidOperationException(
                        "WSS bearer authentication requires an isolated HTTP context accessor. " +
                        "Use the listener-managed accessor or register IWssRequestContextIsolation.");
                }
                IDisposable EnterContext(HttpContext current) =>
                    isolation.Enter(current) ??
                    throw new InvalidOperationException(
                        "WSS bearer authentication could not isolate the ambient HTTP context. " +
                        "Use the listener-managed accessor for authentication and authorization callbacks.");

                IDisposable EnterIsolation() => EnterContext(tokenContext);
                validationResponses.EnterContext = EnterContext;
                var tracker = new WssBearerValidationTracker(
                    accessToken, baseline.Items, tokenContext, CreateAttempt, validationResponses);
                tokenContext.Features.Set(tracker);
                ambient = EnterIsolation();

                IAuthenticationSchemeProvider? schemes = services.GetService<IAuthenticationSchemeProvider>();
                if (schemes == null)
                {
                    return false;
                }

                void RetainValidationScope()
                {
                    // Register before any real denial callbacks so their scoped services are still alive.
                    context.Response.OnCompleted(() =>
                        CompleteWssValidationAsync(validationResponses, scopes, EnterIsolation));
                    requestOwnsScope = true;
                }

                void PrepareDenial()
                {
                    RetainValidationScope();
                    validationResponses.SelectDenialResponse(context, EnterIsolation);
                }

                AuthorizedWssAuthentication? authorized = await AuthorizeWssBearerTokenAsync(
                    context, tokenContext, bearerAuthorization, tracker, schemes, PrepareDenial)
                    .ConfigureAwait(false);
                if (authorized == null)
                {
                    return false;
                }

                AuthenticationTicket published = CreatePublishedTicket(authorized, accessToken);
                var results = new WssAuthenticationResults(authorized.Tickets, published, published: true);
                validationResponses.PrepareReplay = features =>
                    PublishAuthentication(features, results, CopyTicket(published));
                var validation = new ValidatedWssBearerToken(authorized.ExpiresAt)
                {
                    TryPublishHeadersAsync = isCurrent => validationResponses.PublishHeadersAsync(
                        context.Response, authorized.Responses, EnterIsolation, isCurrent)
                };
                RetainValidationScope();
                PublishWssRequest(
                    context, tokenContext, results, CopyTicket(published), bearerAuthorization, validation);
                return true;
            }
            finally
            {
                try
                {
                    if (!requestOwnsScope)
                    {
                        await CompleteWssValidationAsync(responses, scopes).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ambient?.Dispose();
                }
            }
        }

        private static async Task CompleteWssValidationAsync(
            WssValidationResponses? responses,
            ConcurrentStack<AsyncServiceScope> scopes,
            Func<IDisposable>? enterIsolation = null)
        {
            IDisposable? ambient = null;
            try
            {
                ambient = enterIsolation?.Invoke();
                if (responses != null)
                {
                    await responses.CompleteAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                using (ambient)
                {
                    List<Exception>? errors = null;
                    while (scopes.TryPop(out AsyncServiceScope scope))
                    {
                        try
                        {
                            await scope.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            (errors ??= []).Add(ex);
                        }
                    }
                    if (errors is { Count: 1 })
                    {
                        ExceptionDispatchInfo.Throw(errors[0]);
                    }
                    if (errors != null)
                    {
                        throw new AggregateException("WSS validation scope disposal failed.", errors);
                    }
                }
            }
        }

        private static AuthenticationTicket CreatePublishedTicket(AuthorizedWssAuthentication authorized, string token)
        {
            AuthenticationProperties properties = CopyProperties(authorized.Ticket.Properties);
            if (authorized.Tickets.Values.Any(ticket =>
                string.Equals(ticket.Properties.GetTokenValue("access_token"), token, StringComparison.Ordinal)))
            {
                properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = token }]);
            }
            else
            {
                properties.StoreTokens([]);
            }
            return new AuthenticationTicket(
                authorized.Ticket.Principal, properties, authorized.Ticket.AuthenticationScheme);
        }

        private static AuthenticationProperties CopyProperties(AuthenticationProperties original)
        {
            // AuthenticationProperties.Clone copies the dictionary, not its parameter values.
            AuthenticationProperties copy = original.Clone();
            foreach (KeyValuePair<string, object?> entry in original.Parameters)
            {
                copy.Parameters[entry.Key] = CopyAuthorizationValue(entry.Value);
            }
            return copy;
        }

        private static object? CopyAuthorizationValue(object? value)
        {
            return value switch
            {
                JwtProof proof => proof,
                List<string> values => new List<string>(values),
                HashSet<string> values => new HashSet<string>(values, values.Comparer),
                Dictionary<string, string> values => new Dictionary<string, string>(values, values.Comparer),
                string[] values => (string[])values.Clone(),
                byte[] bytes => (byte[])bytes.Clone(),
                StringValues values => new StringValues([.. values]),
                _ when WssRequestItemsSnapshot.IsImmutable(value) => value,
                _ => throw new InvalidOperationException(
                    "A WSS authentication value cannot be safely copied.")
            };
        }

        private static AuthenticationTicket CopyTicket(AuthenticationTicket ticket)
        {
            return new(new ClaimsPrincipal(ticket.Principal.Identities.Select(CloneIdentity)),
                CopyProperties(ticket.Properties), ticket.AuthenticationScheme);
        }

        private sealed record JwtProof(string? Scheme);

        private sealed record AuthorizedWssAuthentication(
            AuthenticationTicket Ticket,
            Dictionary<string, AuthenticationTicket> Tickets,
            DateTimeOffset? ExpiresAt,
            WssValidationResponses.ScratchResponse[] Responses);

        private static async Task<AuthorizedWssAuthentication?> AuthorizeWssBearerTokenAsync(
            HttpContext context,
            HttpContext tokenContext,
            string bearerAuthorization,
            WssBearerValidationTracker tracker,
            IAuthenticationSchemeProvider schemes,
            Action prepareDenial)
        {
            IServiceProvider services = tokenContext.RequestServices;
            bool hasBearer = await schemes.GetSchemeAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false) != null;
            VerifiedWssAuthentication? bearer = hasBearer && tracker.HasToken
                ? await tracker.AuthenticateAsync(tokenContext, WebApiAuthSchemes.Bearer).ConfigureAwait(false)
                : null;
            tokenContext.Items = tracker.CreateIsolatedItems();
            bearer?.Items.Apply(tokenContext.Items);
            tokenContext.User = bearer == null
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(bearer.Ticket.Principal.Identities.Select(CloneIdentity));
            var bootstrapTickets = new Dictionary<string, AuthenticationTicket>(StringComparer.Ordinal);
            if (bearer != null)
            {
                bootstrapTickets.Add(WebApiAuthSchemes.Bearer, bearer.Ticket);
            }
            tokenContext.Features.Set(new WssAuthenticationResults(bootstrapTickets, bearer?.Ticket));
            tracker.BeginResponse();
            tokenContext.Request.Headers.Authorization = bearerAuthorization;
            IAuthorizationPolicyProvider provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
            IPolicyEvaluator? evaluator = null;
            AuthorizationPolicy policy = await provider.GetDefaultPolicyAsync().ConfigureAwait(false);
            var authorization = PolicyAuthorizationResult.Forbid();
            // A custom provider may change schemes based on the verified identity. Never authorize an unstable cycle.
            const int maxPolicyPasses = 8;
            for (int pass = 0; pass < maxPolicyPasses; pass++)
            {
                if (!tracker.HasToken || (!hasBearer && policy.AuthenticationSchemes.Count == 0))
                {
                    // No credential can satisfy the policy. Still invoke the configured result
                    // handler with an isolated anonymous request and no usable authentication tickets.
                    tokenContext.User = new ClaimsPrincipal(new ClaimsIdentity());
                    tokenContext.Features.Set(new WssAuthenticationResults([], null));
                    tokenContext.Features.Set<IAuthenticateResultFeature>(null);
                    authorization = PolicyAuthorizationResult.Challenge();
                    break;
                }
                tokenContext.Features.Set<WssAuthenticationResults>(null);
                tokenContext.Features.Set<IAuthenticateResultFeature>(null);
                Dictionary<string, AuthenticationTicket> verified = await AuthenticateWssPolicySchemesAsync(
                    tokenContext, policy, tracker, bearer)
                    .ConfigureAwait(false);
                tokenContext.Request.Headers.Authorization = bearerAuthorization;
                WssValidationResponses.ScratchResponse policyResponse = tracker.BeginResponse();
                evaluator ??= services.GetRequiredService<IPolicyEvaluator>();
                AuthenticateResult authentication = await EvaluateWssPolicyAuthenticationAsync(
                    tokenContext, policy, evaluator, verified, bearer?.Ticket).ConfigureAwait(false);
                if (!authentication.Succeeded || authentication.Principal is not { } principal)
                {
                    authorization = await evaluator
                        .AuthorizeAsync(policy, authentication, tokenContext, resource: tokenContext)
                        .ConfigureAwait(false);
                    if (authorization.Succeeded)
                    {
                        // A permissive policy cannot stand in for a verified companion token.
                        authorization = PolicyAuthorizationResult.Challenge();
                    }
                    break;
                }

                tokenContext.User = principal;
                tokenContext.Request.Headers.Authorization = bearerAuthorization;
                tokenContext.Features.Set<IAuthenticateResultFeature>(new WssAuthenticationResultFeature
                {
                    AuthenticateResult = authentication
                });
                AuthorizationPolicy finalPolicy = await provider.GetDefaultPolicyAsync().ConfigureAwait(false);
                bool sameSchemes = policy.AuthenticationSchemes.SequenceEqual(
                    finalPolicy.AuthenticationSchemes, StringComparer.Ordinal);
                policy = finalPolicy;
                if (!sameSchemes)
                {
                    continue;
                }

                authorization = await evaluator
                    .AuthorizeAsync(policy, authentication, tokenContext, resource: tokenContext)
                    .ConfigureAwait(false);
                if (authorization.Succeeded)
                {
                    tracker.PublishResources(verified.Keys, tokenContext.Items);
                    return new AuthorizedWssAuthentication(
                        authentication.Ticket!,
                        tracker.GetPublishedTickets(verified),
                        tracker.GetVerifiedExpiry(verified.Keys, authentication.Properties?.ExpiresUtc),
                        [.. tracker.GetVerifiedResponses(verified.Keys), policyResponse]);
                }
                break;
            }

            // Write the denial to the real response without changing the real request's identity.
            prepareDenial();
            tokenContext.Response.StatusCode = (int)(authorization.Challenged
                ? HttpStatusCode.Unauthorized
                : HttpStatusCode.Forbidden);
            await services.GetRequiredService<IAuthorizationMiddlewareResultHandler>()
                .HandleAsync(static _ => Task.CompletedTask, tokenContext, policy, authorization)
                .ConfigureAwait(false);
            await context.Response.CompleteAsync().ConfigureAwait(false);
            return null;
        }

        private static async Task<AuthenticateResult> EvaluateWssPolicyAuthenticationAsync(
            HttpContext tokenContext,
            AuthorizationPolicy policy,
            IPolicyEvaluator evaluator,
            Dictionary<string, AuthenticationTicket> verified,
            AuthenticationTicket? bearerTicket)
        {
            var issued = new HashSet<ClaimsIdentity>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            var results = new WssAuthenticationResults(verified, bearerTicket, issued: issued);
            tokenContext.Features.Set(results);
            var verifiedPrincipal = new ClaimsPrincipal(
                verified.Values.SelectMany(ticket => ticket.Principal.Identities).Select(CloneIdentity));
            issued.UnionWith(verifiedPrincipal.Identities);
            tokenContext.User = verifiedPrincipal;
            if (policy.AuthenticationSchemes.Count == 0 && bearerTicket != null)
            {
                tokenContext.Features.Set<IAuthenticateResultFeature>(new WssAuthenticationResultFeature(results)
                {
                    AuthenticateResult = AuthenticateResult.Success(bearerTicket)
                });
            }

            AuthenticateResult authentication;
            try
            {
                authentication = await evaluator.AuthenticateAsync(policy, tokenContext).ConfigureAwait(false);
            }
            finally
            {
                results.StopTracking();
            }
            if (authentication.Succeeded &&
                authentication.Principal is { } principal &&
                WssAuthenticationResults.ContainsOnlyVerifiedIdentities(principal, issued))
            {
                return authentication;
            }
            tokenContext.User = new ClaimsPrincipal(new ClaimsIdentity());
            return authentication.Succeeded ? AuthenticateResult.NoResult() : authentication;
        }

        private static async Task<Dictionary<string, AuthenticationTicket>> AuthenticateWssPolicySchemesAsync(
            HttpContext tokenContext,
            AuthorizationPolicy policy,
            WssBearerValidationTracker tracker,
            VerifiedWssAuthentication? bearer)
        {
            var verified = new Dictionary<string, AuthenticationTicket>(StringComparer.Ordinal);
            Dictionary<object, object?> items = tracker.CreateIsolatedItems();
            if (policy.AuthenticationSchemes.Count == 0)
            {
                if (bearer != null)
                {
                    verified.Add(WebApiAuthSchemes.Bearer, bearer.Ticket);
                    bearer.Items.Apply(items);
                }
                tokenContext.Items = items;
                return verified;
            }

            IAuthenticationSchemeProvider schemes = tokenContext.RequestServices
                .GetRequiredService<IAuthenticationSchemeProvider>();
            foreach (string scheme in policy.AuthenticationSchemes)
            {
                VerifiedWssAuthentication? candidate;
                if (string.Equals(scheme, WebApiAuthSchemes.Bearer, StringComparison.Ordinal))
                {
                    candidate = bearer;
                }
                else
                {
                    if (await schemes.GetSchemeAsync(scheme).ConfigureAwait(false) == null)
                    {
                        continue;
                    }
                    candidate = await tracker.AuthenticateAsync(tokenContext, scheme).ConfigureAwait(false);
                }

                if (candidate != null && verified.TryAdd(scheme, candidate.Ticket))
                {
                    candidate.Items.Apply(items);
                }
            }
            tokenContext.Items = items;
            return verified;
        }

        private sealed class WssAuthenticationResultFeature(WssAuthenticationResults? policyResults = null) :
            IAuthenticateResultFeature
        {
            public AuthenticateResult? AuthenticateResult
            {
                get
                {
                    if (field?.Ticket is not { } ticket)
                    {
                        return field;
                    }
                    return policyResults?.Authenticate(null) ?? AuthenticateResult.Success(CopyTicket(ticket));
                }
                set;
            }
        }

        /// <summary>
        /// Lets the configured policy evaluator authenticate only from tickets verified for this offer.
        /// Other services still come from the listener's isolated scope.
        /// </summary>
        private sealed class WssAuthenticationResults(
            Dictionary<string, AuthenticationTicket> tickets,
            AuthenticationTicket? defaultTicket,
            bool published = false,
            HashSet<ClaimsIdentity>? issued = null)
        {
            public AuthenticateResult Authenticate(string? scheme)
            {
                AuthenticationTicket? ticket = published && scheme == null
                    ? defaultTicket
                    : tickets.GetValueOrDefault(scheme ?? WebApiAuthSchemes.Bearer);
                if (ticket == null)
                {
                    return AuthenticateResult.NoResult();
                }
                AuthenticationTicket copy = CopyTicket(ticket);
                // Policy evaluators can enrich the copies they receive without changing cached tickets.
                issued?.UnionWith(copy.Principal.Identities);
                return AuthenticateResult.Success(copy);
            }

            public void StopTracking()
            {
                issued = null;
            }

            public static bool ContainsOnlyVerifiedIdentities(
                ClaimsPrincipal principal,
                HashSet<ClaimsIdentity> verifiedIdentities)
            {
                return principal.Identities.Any() &&
                    principal.Identities.All(identity =>
                        verifiedIdentities.Contains(identity) ||
                        verifiedIdentities.Any(verified => IsEquivalentIdentity(identity, verified)));
            }

            private static bool IsEquivalentIdentity(ClaimsIdentity candidate, ClaimsIdentity verified)
            {
                if (candidate.GetType() != verified.GetType() ||
                    candidate.IsAuthenticated != verified.IsAuthenticated ||
                    !string.Equals(
                        candidate.AuthenticationType, verified.AuthenticationType, StringComparison.Ordinal) ||
                    !string.Equals(candidate.Name, verified.Name, StringComparison.Ordinal) ||
                    !string.Equals(candidate.NameClaimType, verified.NameClaimType, StringComparison.Ordinal) ||
                    !string.Equals(candidate.RoleClaimType, verified.RoleClaimType, StringComparison.Ordinal) ||
                    !string.Equals(candidate.Label, verified.Label, StringComparison.Ordinal) ||
                    (!ReferenceEquals(candidate.BootstrapContext, verified.BootstrapContext) &&
                        !(candidate.BootstrapContext is string text &&
                            verified.BootstrapContext is string original &&
                            string.Equals(text, original, StringComparison.Ordinal))))
                {
                    return false;
                }
                if (candidate.Actor is { } actor)
                {
                    if (verified.Actor is not { } verifiedActor || !IsEquivalentIdentity(actor, verifiedActor))
                    {
                        return false;
                    }
                }
                else if (verified.Actor != null)
                {
                    return false;
                }

                Claim[] candidateClaims = candidate.Claims.ToArray();
                Claim[] verifiedClaims = verified.Claims.ToArray();
                return candidateClaims.Length == verifiedClaims.Length &&
                    candidateClaims.Zip(verifiedClaims, IsEquivalentClaim).All(static equal => equal);
            }

            private static bool IsEquivalentClaim(Claim candidate, Claim verified)
            {
                return candidate.GetType() == verified.GetType() &&
                    string.Equals(candidate.Type, verified.Type, StringComparison.Ordinal) &&
                    string.Equals(candidate.Value, verified.Value, StringComparison.Ordinal) &&
                    string.Equals(candidate.ValueType, verified.ValueType, StringComparison.Ordinal) &&
                    string.Equals(candidate.Issuer, verified.Issuer, StringComparison.Ordinal) &&
                    string.Equals(candidate.OriginalIssuer, verified.OriginalIssuer, StringComparison.Ordinal) &&
                    candidate.Properties.Count == verified.Properties.Count &&
                    candidate.Properties.All(property =>
                        verified.Properties.TryGetValue(property.Key, out string? value) &&
                        string.Equals(property.Value, value, StringComparison.Ordinal));
            }
        }

        private sealed class WssAuthenticationHandlerProvider(IAuthenticationHandlerProvider inner) :
            IAuthenticationHandlerProvider
        {
            public Task<IAuthenticationHandler?> GetHandlerAsync(HttpContext context, string authenticationScheme)
            {
                WssRequestItemsSnapshot.MarkAuthenticationAttempt(context);
                // Only the active service dispatch needs the underlying handler. Direct callers
                // must use the same verified results or isolated authentication path as the service.
                WssBearerValidationTracker? tracker = context.Features.Get<WssBearerValidationTracker>();
                if (tracker is { IsAuthenticating: true } &&
                    context.Features.Get<AuthenticationPath>()?.TakeHandlerDispatch(authenticationScheme) == true)
                {
                    return tracker.GetAttemptHandlerAsync(context, inner, authenticationScheme);
                }
                if (context.Features.Get<WssAuthenticationResults>() != null ||
                    tracker is { IsAuthenticating: true } ||
                    (tracker == null && WssValidationResponses.ShouldDiscardHeaderResponse(context)))
                {
                    return GetBoundHandlerAsync(context, authenticationScheme);
                }
                return inner.GetHandlerAsync(context, authenticationScheme);
            }

            private async Task<IAuthenticationHandler?> GetBoundHandlerAsync(HttpContext context, string scheme)
            {
                var schemes = context.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>();
                AuthenticationScheme? registration = await schemes.GetSchemeAsync(scheme).ConfigureAwait(false);
                if (registration == null)
                {
                    return null;
                }
                bool requestHandler =
                    typeof(IAuthenticationRequestHandler).IsAssignableFrom(registration.HandlerType) &&
                    context.Features.Get<WssBearerValidationTracker>() == null &&
                    context.Features.Get<WssAuthenticationResults>() == null;
                if (typeof(IAuthenticationSignInHandler).IsAssignableFrom(registration.HandlerType))
                {
                    return requestHandler
                        ? new WssSignInRequestHandler(scheme, context, inner)
                        : new WssSignInHandler(scheme, context, inner);
                }
                if (typeof(IAuthenticationSignOutHandler).IsAssignableFrom(registration.HandlerType))
                {
                    return requestHandler
                        ? new WssSignOutRequestHandler(scheme, context, inner)
                        : new WssSignOutHandler(scheme, context, inner);
                }
                return requestHandler
                    ? new WssBoundRequestHandler(scheme, context, inner)
                    : new WssBoundHandler(scheme, context, inner);
            }
        }

        /// <summary>
        /// A failed middleware policy can terminate the request before the listener is reached.
        /// Its challenge or forbid is the response, not a preliminary header authentication effect.
        /// </summary>
        private sealed class WssAuthorizationResultHandler(IAuthorizationMiddlewareResultHandler inner) :
            IAuthorizationMiddlewareResultHandler
        {
            public Task HandleAsync(
                RequestDelegate next,
                HttpContext context,
                AuthorizationPolicy policy,
                PolicyAuthorizationResult authorizeResult)
            {
                if (authorizeResult.Succeeded || !WssValidationResponses.ShouldDiscardHeaderResponse(context))
                {
                    return inner.HandleAsync(next, context, policy, authorizeResult);
                }
                return HandleDenialAsync(next, context, policy, authorizeResult);
            }

            private async Task HandleDenialAsync(
                RequestDelegate next,
                HttpContext context,
                AuthorizationPolicy policy,
                PolicyAuthorizationResult authorizeResult)
            {
                WssAuthorizationResultHandler? previous = context.Features.Get<WssAuthorizationResultHandler>();
                context.Features.Set(this);
                try
                {
                    await inner.HandleAsync(request =>
                    {
                        context.Features.Set(previous);
                        return next(request);
                    }, context, policy, authorizeResult).ConfigureAwait(false);
                }
                finally
                {
                    context.Features.Set(previous);
                }
            }
        }

        private static IDisposable? BeginAuthenticationOperation(HttpContext context, bool denial = false)
        {
            WssRequestItemsSnapshot.MarkAuthenticationAttempt(context);
            if (context.Features.Get<WssAuthorizationResultHandler>() != null)
            {
                return null;
            }
            return WssValidationResponses.BeginHeaderOperation(
                context, context.Features.Get<WssBearerValidationTracker>() != null, denial);
        }

        private sealed class WssBoundRequestHandler(
            string scheme,
            HttpContext request,
            IAuthenticationHandlerProvider provider) :
            WssBoundHandler(scheme, request, provider), IAuthenticationRequestHandler
        {
            public Task<bool> HandleRequestAsync()
            {
                return HandleRequestCoreAsync();
            }
        }

        private sealed class WssSignInRequestHandler(
            string scheme, HttpContext request, IAuthenticationHandlerProvider provider) :
            WssSignInHandler(scheme, request, provider), IAuthenticationRequestHandler
        {
            public Task<bool> HandleRequestAsync()
            {
                return HandleRequestCoreAsync();
            }
        }

        private sealed class WssSignOutRequestHandler(
            string scheme, HttpContext request, IAuthenticationHandlerProvider provider) :
            WssSignOutHandler(scheme, request, provider), IAuthenticationRequestHandler
        {
            public Task<bool> HandleRequestAsync()
            {
                return HandleRequestCoreAsync();
            }
        }

        private class WssSignInHandler(string scheme, HttpContext request, IAuthenticationHandlerProvider provider) :
            WssSignOutHandler(scheme, request, provider), IAuthenticationSignInHandler
        {
            public Task SignInAsync(ClaimsPrincipal user, AuthenticationProperties? properties)
            {
                return DispatchAsync(handler => ((IAuthenticationSignInHandler)handler).SignInAsync(user, properties));
            }
        }

        private class WssSignOutHandler(string scheme, HttpContext request, IAuthenticationHandlerProvider provider) :
            WssBoundHandler(scheme, request, provider), IAuthenticationSignOutHandler
        {
            public Task SignOutAsync(AuthenticationProperties? properties)
            {
                return DispatchAsync(handler => ((IAuthenticationSignOutHandler)handler).SignOutAsync(properties));
            }
        }

        private class WssBoundHandler(
            string scheme,
            HttpContext request,
            IAuthenticationHandlerProvider inner) : IAuthenticationHandler
        {
            public Task InitializeAsync(AuthenticationScheme scheme, HttpContext context)
            {
                return Task.CompletedTask;
            }

            public Task<AuthenticateResult> AuthenticateAsync()
            {
                return request.AuthenticateAsync(scheme);
            }

            public Task ChallengeAsync(AuthenticationProperties? properties)
            {
                return DispatchAsync(handler => handler.ChallengeAsync(properties), denial: true);
            }

            public Task ForbidAsync(AuthenticationProperties? properties)
            {
                return DispatchAsync(handler => handler.ForbidAsync(properties), denial: true);
            }

            protected Task<bool> HandleRequestCoreAsync()
            {
                return WssValidationResponses.HandleRequestAsync(request, inner, scheme);
            }

            protected async Task DispatchAsync(Func<IAuthenticationHandler, Task> dispatch, bool denial = false)
            {
                using IDisposable? operation = BeginAuthenticationOperation(request, denial);
                HttpContext current = request;
                IFeatureCollection previous = current.Features;
                IDisposable? ambient = null;
                try
                {
                    IAuthenticationHandler handler;
                    if (denial && previous.Get<WssBearerValidationTracker>() is { } tracker)
                    {
                        (handler, current) = await tracker.GetDenialHandlerAsync(scheme).ConfigureAwait(false);
                        previous = current.Features;
                        ambient = tracker.SelectDenialContext(request, current, scheme);
                    }
                    else
                    {
                        handler = await inner.GetHandlerAsync(request, scheme).ConfigureAwait(false) ??
                            throw new InvalidOperationException("The WSS authentication handler is not registered.");
                    }
                    await dispatch(handler).ConfigureAwait(false);
                }
                finally
                {
                    WssValidationResponses.SelectFeatures(current, previous);
                    ambient?.Dispose();
                }
            }
        }

        private sealed class WssAuthenticationService(IAuthenticationService inner) : IAuthenticationService
        {
            public Task<AuthenticateResult> AuthenticateAttemptAsync(HttpContext context, string scheme)
            {
                return inner.AuthenticateAsync(context, scheme);
            }

            public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            {
                if (context.Features.Get<WssAuthenticationResults>() is { } results)
                {
                    return Task.FromResult(results.Authenticate(scheme));
                }
                if (context.Features.Get<WssBearerValidationTracker>() is { IsAuthenticating: true } tracker)
                {
                    return tracker.AuthenticatePathAsync(context, scheme);
                }
                WssRequestItemsSnapshot.MarkAuthenticationAttempt(context);
                return WssValidationResponses.ShouldDiscardHeaderResponse(context)
                    ? WssValidationResponses.AuthenticateHeaderAsync(
                        context, () => inner.AuthenticateAsync(context, scheme))
                    : inner.AuthenticateAsync(context, scheme);
            }

            public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            {
                return DenyAsync(context, scheme, properties, challenge: true);
            }

            public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            {
                return DenyAsync(context, scheme, properties, challenge: false);
            }

            public async Task SignInAsync(
                HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
            {
                using IDisposable? operation = BeginAuthenticationOperation(context);
                await inner.SignInAsync(context, scheme, principal, properties).ConfigureAwait(false);
            }

            public async Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            {
                using IDisposable? operation = BeginAuthenticationOperation(context);
                await inner.SignOutAsync(context, scheme, properties).ConfigureAwait(false);
            }

            private async Task DenyAsync(
                HttpContext context, string? scheme, AuthenticationProperties? properties, bool challenge)
            {
                using IDisposable? operation = BeginAuthenticationOperation(context, denial: true);
                // The implicit WSS policy still has a concrete scheme when the host has no default.
                if (scheme == null && context.Features.Get<WssBearerValidationTracker>() != null)
                {
                    var schemes = context.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>();
                    AuthenticationScheme? configured = await (challenge
                        ? schemes.GetDefaultChallengeSchemeAsync()
                        : schemes.GetDefaultForbidSchemeAsync()).ConfigureAwait(false);
                    if (configured == null)
                    {
                        if (await schemes.GetSchemeAsync(WebApiAuthSchemes.Bearer).ConfigureAwait(false) == null)
                        {
                            // The result handler already set the denial status; there is no scheme to invoke.
                            return;
                        }
                        scheme = WebApiAuthSchemes.Bearer;
                    }
                }
                await (challenge
                    ? inner.ChallengeAsync(context, scheme, properties)
                    : inner.ForbidAsync(context, scheme, properties)).ConfigureAwait(false);
            }
        }

        private static void PublishWssRequest(
            HttpContext context,
            HttpContext tokenContext,
            WssAuthenticationResults results,
            AuthenticationTicket ticket,
            string bearerAuthorization,
            ValidatedWssBearerToken validation)
        {
            // The identity mapper must see the verified request, but the listener may still refuse
            // the upgrade. Replace the features, not their contents, to preserve the original auth cache.
            IFeatureCollection features = context.Features;
            IHttpAuthenticationFeature? originalUser = features.Get<IHttpAuthenticationFeature>();
            IAuthenticateResultFeature? originalResult = features.Get<IAuthenticateResultFeature>();
            WssAuthenticationResults? originalTickets = features.Get<WssAuthenticationResults>();
            IItemsFeature? originalItems = features.Get<IItemsFeature>();
            ValidatedWssBearerToken? originalValidation = features.Get<ValidatedWssBearerToken>();
            IHeaderDictionary headers = context.Request.Headers;
            bool hadHeader = headers.TryGetValue(HeaderNames.Authorization, out StringValues originalHeader);

            var items = new Dictionary<object, object?>(tokenContext.Items);
            validation.RestoreRequest = () =>
            {
                features.Set(originalUser);
                features.Set(originalResult);
                features.Set(originalTickets);
                features.Set(originalItems);
                features.Set(originalValidation);
                if (hadHeader)
                {
                    headers.Authorization = originalHeader;
                }
                else
                {
                    headers.Remove(HeaderNames.Authorization);
                }
            };
            context.Response.OnStarting(() =>
            {
                // Rejection headers can be observed by upstream middleware before the pipeline unwinds.
                if (context.Response.StatusCode >= (int)HttpStatusCode.BadRequest)
                {
                    validation.RestoreRequest?.Invoke();
                }
                return Task.CompletedTask;
            });
            features.Set(validation);
            features.Set<IItemsFeature>(new ItemsFeature
            {
                Items = originalItems?.Items.IsReadOnly == true
                    ? new ReadOnlyDictionary<object, object?>(items)
                    : items
            });
            PublishAuthentication(features, results, ticket);
            headers.Authorization = bearerAuthorization;
        }

        private static void PublishAuthentication(
            IFeatureCollection features,
            WssAuthenticationResults results,
            AuthenticationTicket ticket)
        {
            features.Set<IHttpAuthenticationFeature>(new HttpAuthenticationFeature { User = ticket.Principal });
            features.Set<IAuthenticateResultFeature>(new WssAuthenticationResultFeature
            {
                AuthenticateResult = AuthenticateResult.Success(ticket)
            });
            features.Set(results);
        }

        private sealed record VerifiedWssAuthentication(
            AuthenticationTicket Ticket,
            AuthenticationTicket TrackedTicket,
            string? ForwardedScheme,
            DateTimeOffset? ExpiresAt,
            WssItemChanges Items,
            WssValidationResponses.ScratchResponse[] Responses);

        private sealed class WssItemChanges
        {
            private readonly Dictionary<object, object?> m_updates = [];
            private readonly Dictionary<Type, object>? m_resources;
            private readonly object[] m_removals;

            public WssItemChanges(
                IDictionary<object, object?> before,
                IDictionary<object, object?> after)
            {
                foreach (KeyValuePair<object, object?> item in after)
                {
                    if (before.TryGetValue(item.Key, out object? value) && ReferenceEquals(value, item.Value))
                    {
                        continue;
                    }
                    // Scoped services cannot be copied. Keep them out of speculative policy
                    // passes and release them to the identity mapper only after authorization.
                    if (item.Key is Type type &&
                        item.Value is IDisposable or IAsyncDisposable &&
                        type.IsInstanceOfType(item.Value))
                    {
                        (m_resources ??= [])[type] = item.Value;
                        continue;
                    }
                    m_updates.Add(item.Key, CopyAuthorizationValue(item.Value));
                }
                m_removals = before.Keys.Where(key => !after.ContainsKey(key)).ToArray();
            }

            public void Apply(IDictionary<object, object?> items)
            {
                foreach (object key in m_removals)
                {
                    items.Remove(key);
                }
                foreach (KeyValuePair<object, object?> item in m_updates)
                {
                    items[item.Key] = CopyAuthorizationValue(item.Value);
                }
            }

            public void PublishResources(IDictionary<object, object?> items)
            {
                if (m_resources != null)
                {
                    foreach (KeyValuePair<Type, object> resource in m_resources)
                    {
                        items[resource.Key] = resource.Value;
                    }
                }
            }
        }

        private sealed class AuthenticationPath(string scheme)
        {
            public bool ObservedJwtHandler { get; set; }
            public List<AuthenticationPath> Dependencies { get; } = [];
            public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool DependsOn(AuthenticationPath caller)
            {
                return ReferenceEquals(this, caller) || Dependencies.Exists(path => path.DependsOn(caller));
            }

            public bool TakeHandlerDispatch(string requested)
            {
                if (!string.Equals(scheme, requested, StringComparison.Ordinal) || m_dispatched)
                {
                    return false;
                }
                m_dispatched = true;
                return true;
            }

            private bool m_dispatched;
        }

        private sealed class WssBearerValidationTracker(
            string expectedToken,
            IDictionary<object, object?> initialItems,
            DefaultHttpContext tokenContext,
            Func<DefaultHttpContext> createAttempt,
            WssValidationResponses responses)
        {
            private readonly string m_proofKey = Guid.NewGuid().ToString("N");
            private readonly System.Threading.Lock m_pathLock = new();
            private readonly Dictionary<string, AuthenticationPath> m_activePaths = new(StringComparer.Ordinal);

            private readonly ConcurrentDictionary<string, VerifiedWssAuthentication?> m_attempts =
                new(StringComparer.Ordinal);

            private readonly ConcurrentDictionary<string,
                (IAuthenticationHandler Handler, HttpContext Context, IFeatureCollection Features)>
                m_handlers = new(StringComparer.Ordinal);

            private long m_validatedJwtExpiry = long.MaxValue;

            public bool IsAuthenticating { get; private set; }

            public bool HasToken => !string.IsNullOrEmpty(expectedToken);

            public async Task<AuthenticateResult> AuthenticateLocalChallengeAsync(
                HttpContext current, string scheme, Func<Task<AuthenticateResult>> authenticate)
            {
                // ForwardAuthenticate does not prime the JWT handler's own cached authentication.
                // A local challenge can trigger it later. Use that scheme's scratch request, not
                // the denial response, and retain cleanup in the validation callback stack.
                IFeatureCollection denial = current.Features;
                var attempt = new FeatureCollection(m_handlers[scheme].Features);
                try
                {
                    WssValidationResponses.SelectFeatures(current, attempt);
                    attempt.Set(denial.Get<WssAuthenticationResults>());
                    responses.Begin(current: current);
                    return await authenticate().ConfigureAwait(false);
                }
                finally
                {
                    WssValidationResponses.SelectFeatures(current, denial);
                }
            }

            public async Task<IAuthenticationHandler?> GetAttemptHandlerAsync(
                HttpContext current, IAuthenticationHandlerProvider provider, string scheme)
            {
                IAuthenticationHandler? handler = await provider.GetHandlerAsync(current, scheme)
                    .ConfigureAwait(false);
                if (handler != null)
                {
                    m_handlers[scheme] = (handler, current, current.Features);
                }
                return handler;
            }

            public async Task<(IAuthenticationHandler Handler, HttpContext Context)> GetDenialHandlerAsync(
                string scheme)
            {
                if (!m_handlers.TryGetValue(scheme, out var attempt))
                {
                    // Challenge targets can differ from the policy schemes. Prime their handlers
                    // with a scratch response before letting the denial callback write to Kestrel.
                    IsAuthenticating = true;
                    try
                    {
                        await AuthenticatePathAsync(tokenContext, scheme, prepareDenial: true).ConfigureAwait(false);
                    }
                    finally
                    {
                        IsAuthenticating = false;
                    }
                    if (!m_handlers.TryGetValue(scheme, out attempt))
                    {
                        throw new InvalidOperationException("The WSS denial handler is not registered.");
                    }
                }

                return (attempt.Handler, attempt.Context);
            }

            public IDisposable? SelectDenialContext(HttpContext caller, HttpContext current, string scheme)
            {
                var denial = new FeatureCollection(caller.Features);
                denial.Set(m_handlers[scheme].Features.GetRequiredFeature<IServiceProvidersFeature>());
                WssValidationResponses.SelectFeatures(current, denial);
                responses.BindDenialContext(current);
                return ReferenceEquals(caller, current) ? null : responses.EnterContext!(current);
            }

            public Dictionary<object, object?> CreateIsolatedItems()
            {
                return new(initialItems);
            }

            public WssValidationResponses.ScratchResponse BeginResponse()
            {
                return responses.Begin();
            }

            public void PublishResources(IEnumerable<string> schemes, IDictionary<object, object?> items)
            {
                foreach (string scheme in schemes)
                {
                    m_attempts[scheme]?.Items.PublishResources(items);
                }
            }

            public DateTimeOffset? GetVerifiedExpiry(IEnumerable<string> schemes, DateTimeOffset? policyExpiry)
            {
                long ticks = Volatile.Read(ref m_validatedJwtExpiry);
                return schemes.Select(scheme => m_attempts[scheme]?.ExpiresAt)
                    .Append(policyExpiry)
                    .Append(ticks == long.MaxValue ? null : new DateTimeOffset(ticks, TimeSpan.Zero))
                    .Min();
            }

            public IEnumerable<WssValidationResponses.ScratchResponse> GetVerifiedResponses(IEnumerable<string> schemes)
            {
                return schemes.SelectMany(scheme => m_attempts.GetValueOrDefault(scheme)?.Responses ?? []);
            }

            public Dictionary<string, AuthenticationTicket> GetPublishedTickets(
                Dictionary<string, AuthenticationTicket> verified)
            {
                // Only follow tickets actually returned by accepted paths, not all attempted schemes.
                var published = new Dictionary<string, AuthenticationTicket>(verified, StringComparer.Ordinal);
                foreach (string root in verified.Keys)
                {
                    string? target = m_attempts[root]?.ForwardedScheme;
                    while (target != null &&
                        m_attempts.GetValueOrDefault(target) is { } forwarded &&
                        published.TryAdd(target, forwarded.Ticket))
                    {
                        target = forwarded.ForwardedScheme;
                    }
                }
                return published;
            }

            public void RecordValidatedToken(
                string? token,
                AuthenticationProperties properties,
                DateTimeOffset? jwtExpiry)
            {
                if (string.Equals(token, expectedToken, StringComparison.Ordinal))
                {
                    // Parameters survive Clone() but are not persisted with a serialized ticket.
                    properties.Parameters[m_proofKey] = new JwtProof(null);
                    // The exact JWT's own exp binds every use of that token, including a custom
                    // policy ticket that omits exp. Scheme-specific ticket deadlines do not.
                    if (jwtExpiry is { } expiry)
                    {
                        Interlocked.CompareExchange(ref m_validatedJwtExpiry, expiry.UtcTicks, long.MaxValue);
                    }
                }
            }

            public async Task<VerifiedWssAuthentication?> AuthenticateAsync(HttpContext context, string scheme)
            {
                if (m_attempts.TryGetValue(scheme, out VerifiedWssAuthentication? cached))
                {
                    return cached;
                }

                IsAuthenticating = true;
                try
                {
                    await context.AuthenticateAsync(scheme).ConfigureAwait(false);
                    return m_attempts.GetValueOrDefault(scheme);
                }
                finally
                {
                    IsAuthenticating = false;
                }
            }

            public async Task<AuthenticateResult> AuthenticatePathAsync(
                HttpContext caller, string? scheme, bool prepareDenial = false)
            {
                if (scheme == null)
                {
                    AuthenticationScheme? defaultScheme = await caller.RequestServices
                        .GetRequiredService<IAuthenticationSchemeProvider>()
                        .GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false);
                    scheme = defaultScheme?.Name ??
                        throw new InvalidOperationException("No default WSS authentication scheme is configured.");
                }

                IFeatureCollection previous = caller.Features;
                AuthenticationPath? parent = previous.Get<AuthenticationPath>();
                AuthenticationPath path;
                bool owner;
                lock (m_pathLock)
                {
                    if (!prepareDenial && m_attempts.TryGetValue(scheme, out VerifiedWssAuthentication? cached))
                    {
                        return CopyResult(cached);
                    }
                    // Sibling forwards share the in-flight handler. Reject only a dependency
                    // that would close a cycle, including two siblings waiting on each other.
                    if (m_activePaths.TryGetValue(scheme, out AuthenticationPath? existing))
                    {
                        if (parent != null && existing.DependsOn(parent))
                        {
                            return AuthenticateResult.Fail(
                                "Circular authentication forwarding for a WSS bearer token.");
                        }
                        owner = false;
                        path = existing;
                    }
                    else
                    {
                        owner = true;
                        path = new AuthenticationPath(scheme);
                        m_activePaths.Add(scheme, path);
                    }
                    parent?.Dependencies.Add(path);
                }

                try
                {
                    if (!owner)
                    {
                        await path.Finished.Task.ConfigureAwait(false);
                        return CopyResult(m_attempts.GetValueOrDefault(scheme));
                    }
                    DefaultHttpContext attempt = createAttempt();
                    attempt.Items = CreateIsolatedItems();
                    attempt.Features.Set(this);
                    attempt.Features.Set(path);
                    // Only root policy dispatches are sequential. A nested caller can start
                    // several operations before awaiting any of them, so never swap its features.
                    HttpContext current = parent != null ? attempt : caller;
                    WssValidationResponses.SelectFeatures(current, attempt.Features);
                    using IDisposable? ambient = parent != null ? responses.EnterContext!(current) : null;
                    responses.Begin(current: current);
                    if (prepareDenial)
                    {
                        // A custom authentication service may reject without ever resolving a
                        // handler. Warm only the denial target; its result cannot be authorized.
                        IAuthenticationHandler? handler = await current.RequestServices
                            .GetRequiredService<IAuthenticationHandlerProvider>()
                            .GetHandlerAsync(current, scheme).ConfigureAwait(false);
                        if (HasToken && handler != null && handler is not PolicySchemeHandler)
                        {
                            await handler.AuthenticateAsync().ConfigureAwait(false);
                        }
                        return AuthenticateResult.NoResult();
                    }
                    return await CompleteAuthenticationPathAsync(current, scheme).ConfigureAwait(false);
                }
                finally
                {
                    if (parent == null && owner)
                    {
                        WssValidationResponses.SelectFeatures(caller, previous);
                    }
                    lock (m_pathLock)
                    {
                        parent?.Dependencies.Remove(path);
                        if (owner)
                        {
                            m_activePaths.Remove(scheme);
                            path.Finished.SetResult();
                        }
                    }
                }
            }

            private static AuthenticateResult CopyResult(VerifiedWssAuthentication? authentication)
            {
                return authentication == null
                    ? AuthenticateResult.NoResult()
                    : AuthenticateResult.Success(CopyTicket(authentication.TrackedTicket));
            }

            private async Task<AuthenticateResult> CompleteAuthenticationPathAsync(
                HttpContext context,
                string scheme)
            {
                // Resolve handlers and transformations from this attempt, never the caller's
                // or the authorization scope. Only verified ticket and item changes cross back.
                if (context.RequestServices.GetRequiredService<IAuthenticationService>()
                    is not WssAuthenticationService authentication)
                {
                    throw new InvalidOperationException("The WSS authentication service is not configured.");
                }
                AuthenticateResult result = await authentication.AuthenticateAttemptAsync(context, scheme)
                    .ConfigureAwait(false);
                VerifiedWssAuthentication? verified = null;
                if (result.Succeeded && result.Ticket is { } ticket)
                {
                    AuthenticationProperties properties = ticket.Properties;
                    JwtProof? proof = properties.GetParameter<JwtProof>(m_proofKey);
                    DateTimeOffset customExpiry = default;
                    // Cookies and other tickets can carry saved tokens that were not validated on this request.
                    AuthenticationPath path = context.Features.GetRequiredFeature<AuthenticationPath>();
                    if (proof != null ||
                        (!path.ObservedJwtHandler &&
                            m_handlers.GetValueOrDefault(scheme).Handler is IWssBearerTokenHandler handler &&
                            string.Equals(
                                properties.GetTokenValue("access_token"), expectedToken, StringComparison.Ordinal) &&
                            handler.TryGetValidatedTokenExpiry(expectedToken, out customExpiry)))
                    {
                        VerifiedWssAuthentication? forwarded = proof?.Scheme is { } target
                            ? m_attempts.GetValueOrDefault(target)
                            : null;
                        DateTimeOffset? expiresAt = new[]
                        {
                            proof == null ? (DateTimeOffset?)customExpiry : null,
                            forwarded?.ExpiresAt,
                            properties.ExpiresUtc,
                            HttpsTransportListener.GetCredentialExpiry(ticket.Principal)
                        }.Min();
                        WssItemChanges changes = GetVerifiedItemChanges(context.Items, forwarded);
                        WssValidationResponses.ScratchResponse[] acceptedResponses = GetResponses(context, forwarded);
                        AuthenticationProperties clean = CopyProperties(properties);
                        clean.Parameters.Remove(m_proofKey);
                        var visibleTicket = new AuthenticationTicket(
                            new ClaimsPrincipal(ticket.Principal.Identities.Select(CloneIdentity)),
                            clean,
                            ticket.AuthenticationScheme);
                        AuthenticationProperties tracked = CopyProperties(clean);
                        tracked.Parameters[m_proofKey] = new JwtProof(scheme);
                        var trackedTicket = new AuthenticationTicket(
                            new ClaimsPrincipal(ticket.Principal.Identities.Select(CloneIdentity)),
                            tracked,
                            ticket.AuthenticationScheme);
                        verified = new VerifiedWssAuthentication(
                            visibleTicket, trackedTicket, proof?.Scheme, expiresAt, changes, acceptedResponses);
                        result = AuthenticateResult.Success(CopyTicket(trackedTicket));
                    }
                    else
                    {
                        result = AuthenticateResult.NoResult();
                    }
                }
                m_attempts[scheme] = verified;
                return result;
            }

            private WssItemChanges GetVerifiedItemChanges(
                IDictionary<object, object?> after,
                VerifiedWssAuthentication? forwarded)
            {
                var changes = new WssItemChanges(initialItems, after);
                if (forwarded == null)
                {
                    return changes;
                }

                // Only the ticket actually returned through this path can contribute nested state.
                Dictionary<object, object?> items = CreateIsolatedItems();
                forwarded.Items.Apply(items);
                forwarded.Items.PublishResources(items);
                changes.Apply(items);
                changes.PublishResources(items);
                return new WssItemChanges(initialItems, items);
            }

            private static WssValidationResponses.ScratchResponse[] GetResponses(
                HttpContext context,
                VerifiedWssAuthentication? forwarded)
            {
                if (context.Features.Get<IHttpResponseFeature>() is not WssValidationResponses.ScratchResponse current)
                {
                    return forwarded?.Responses ?? [];
                }
                return forwarded == null ? [current] : [.. forwarded.Responses, current];
            }
        }

        /// <summary>
        /// Wraps <see cref="JwtBearerHandler"/> events for a single isolated validation
        /// call without cloning or mutating shared <see cref="JwtBearerOptions"/>.
        /// </summary>
        private sealed class TrackingJwtBearerHandler(
            IOptionsMonitor<JwtBearerOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : JwtBearerHandler(options, logger, encoder), IAuthenticationHandler
        {
            private bool m_authenticating;

            async Task<AuthenticateResult> IAuthenticationHandler.AuthenticateAsync()
            {
                if (Context.Features.Get<WssBearerValidationTracker>() == null)
                {
                    return await AuthenticateAsync().ConfigureAwait(false);
                }

                if (m_authenticating)
                {
                    return AuthenticateResult.Fail("Circular authentication forwarding for a WSS bearer token.");
                }
                try
                {
                    m_authenticating = true;
                    return await AuthenticateAsync().ConfigureAwait(false);
                }
                finally
                {
                    m_authenticating = false;
                }
            }

            protected override string? ResolveTarget(string? scheme)
            {
                // A startup filter can invoke the handler directly. Mark the request before
                // even the forwarding selector has a chance to publish credential-specific items.
                if (Context.Features.Get<WssBearerValidationTracker>() == null)
                {
                    WssRequestItemsSnapshot.MarkAuthenticationAttempt(Context);
                }
                string? target = base.ResolveTarget(scheme);
                if (m_authenticating && target == null && Context.Features.Get<AuthenticationPath>() is { } path)
                {
                    path.ObservedJwtHandler = true;
                }
                return target;
            }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (WssValidationResponses.IsDenialResponse(Context) &&
                    Context.Features.Get<WssBearerValidationTracker>() is { } tracker)
                {
                    if (!tracker.HasToken)
                    {
                        return Task.FromResult(AuthenticateResult.NoResult());
                    }
                    return tracker.AuthenticateLocalChallengeAsync(Context, Scheme.Name, base.HandleAuthenticateAsync);
                }
                // A direct handler call or challenge can skip IAuthenticationService.AuthenticateAsync.
                return WssValidationResponses.ShouldDiscardHeaderResponse(Context)
                    ? WssValidationResponses.AuthenticateHeaderAsync(Context, base.HandleAuthenticateAsync)
                    : base.HandleAuthenticateAsync();
            }

            protected override async Task InitializeEventsAsync()
            {
                await base.InitializeEventsAsync().ConfigureAwait(false);
                if (Context.Features.Get<WssBearerValidationTracker>() is { } tracker)
                {
                    Events = new TrackingJwtBearerEvents(Events, tracker);
                }
            }
        }

        private sealed class TrackingJwtBearerEvents : JwtBearerEvents
        {
            private readonly JwtBearerEvents m_inner;
            private readonly WssBearerValidationTracker m_tracker;
            private string? m_selectedToken;

            public TrackingJwtBearerEvents(JwtBearerEvents inner, WssBearerValidationTracker tracker)
            {
                m_inner = inner;
                m_tracker = tracker;
            }

            public override Task AuthenticationFailed(AuthenticationFailedContext context)
            {
                return m_inner.AuthenticationFailed(context);
            }

            public override Task Forbidden(ForbiddenContext context)
            {
                return m_inner.Forbidden(context);
            }

            public override Task Challenge(JwtBearerChallengeContext context)
            {
                return m_inner.Challenge(context);
            }

            public override async Task MessageReceived(MessageReceivedContext context)
            {
                context.HttpContext.Features.GetRequiredFeature<AuthenticationPath>().ObservedJwtHandler = true;
                await m_inner.MessageReceived(context).ConfigureAwait(false);
                if (context.Result != null)
                {
                    return;
                }
                // Mirrors JwtBearerHandler.HandleAuthenticateAsync token selection.
                m_selectedToken = context.Token;
                if (string.IsNullOrEmpty(m_selectedToken))
                {
                    string authorization = context.Request.Headers.Authorization.ToString();
                    if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        m_selectedToken = authorization["Bearer ".Length..].Trim();
                    }
                }
            }

            public override async Task TokenValidated(TokenValidatedContext context)
            {
                DateTime validTo = context.SecurityToken.ValidTo;
                DateTimeOffset? jwtExpiry = validTo == DateTime.MinValue ? null : new DateTimeOffset(validTo);
                await m_inner.TokenValidated(context).ConfigureAwait(false);
                if (context.Result == null || context.Result.Succeeded)
                {
                    // A callback can supply shared or read-only properties, including on early Success().
                    AuthenticateResult? earlyResult = context.Result;
                    context.Properties = CopyProperties(earlyResult?.Properties ?? context.Properties);
                    m_tracker.RecordValidatedToken(m_selectedToken, context.Properties, jwtExpiry);
                    if (earlyResult != null)
                    {
                        context.Principal = earlyResult.Principal;
                        context.Success();
                    }
                }
            }
        }

        /// <summary>
        /// Isolates request metadata while retaining middleware's own principal, items and services.
        /// </summary>
        internal static IDisposable IsolateHeaderRequest(HttpContext context)
        {
            return new HeaderRequestScope(context);
        }

        private sealed class HeaderRequestScope : IDisposable
        {
            public HeaderRequestScope(HttpContext context)
            {
                m_features = context.Features;
                m_request = m_features.GetRequiredFeature<IHttpRequestFeature>();
                m_query = m_features.Get<IQueryFeature>();
                m_cookies = m_features.Get<IRequestCookiesFeature>();
                m_connection = m_features.Get<IHttpConnectionFeature>();
                m_identifier = m_features.Get<IHttpRequestIdentifierFeature>();
                m_tls = m_features.Get<ITlsConnectionFeature>();
                m_handshake = m_features.Get<ITlsHandshakeFeature>();

                DefaultHttpContext isolated = CreateIsolatedTokenContext(context, context.RequestServices);
                IHttpRequestFeature request = isolated.Features.GetRequiredFeature<IHttpRequestFeature>();
                request.Body = m_request.Body;
                m_features.Set(request);
                m_features.Set<IQueryFeature>(null);
                m_features.Set<IRequestCookiesFeature>(null);
                m_features.Set(isolated.Features.Get<IHttpConnectionFeature>());
                m_features.Set(isolated.Features.Get<IHttpRequestIdentifierFeature>());
                m_features.Set(isolated.Features.Get<ITlsConnectionFeature>());
                m_features.Set(isolated.Features.Get<ITlsHandshakeFeature>());
            }

            public void Dispose()
            {
                m_features.Set(m_request);
                m_features.Set(m_query);
                m_features.Set(m_cookies);
                m_features.Set(m_connection);
                m_features.Set(m_identifier);
                m_features.Set(m_tls);
                m_features.Set(m_handshake);
            }

            private readonly IFeatureCollection m_features;
            private readonly IHttpRequestFeature m_request;
            private readonly IQueryFeature? m_query;
            private readonly IRequestCookiesFeature? m_cookies;
            private readonly IHttpConnectionFeature? m_connection;
            private readonly IHttpRequestIdentifierFeature? m_identifier;
            private readonly ITlsConnectionFeature? m_tls;
            private readonly ITlsHandshakeFeature? m_handshake;
        }

        private static DefaultHttpContext CreateIsolatedTokenContext(
            HttpContext context,
            IServiceProvider requestServices,
            bool baseline = false)
        {
            var tokenContext = new DefaultHttpContext
            {
                RequestServices = requestServices,
                RequestAborted = context.RequestAborted,
                User = new ClaimsPrincipal(context.User.Identities.Select(CloneIdentity))
            };
            tokenContext.Request.Method = context.Request.Method;
            tokenContext.Request.Scheme = context.Request.Scheme;
            tokenContext.Request.Protocol = context.Request.Protocol;
            tokenContext.Request.PathBase = context.Request.PathBase;
            tokenContext.Request.Path = context.Request.Path;
            tokenContext.Request.QueryString = context.Request.QueryString;

            IHttpRequestFeature request = tokenContext.Features.GetRequiredFeature<IHttpRequestFeature>();
            request.RawTarget = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
            request.Headers = CopyHeaders(context.Request.Headers);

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
                tokenContext.Connection.LocalIpAddress = CopyAddress(connectionFeature.LocalIpAddress);
                tokenContext.Connection.LocalPort = connectionFeature.LocalPort;
                tokenContext.Connection.RemoteIpAddress = CopyAddress(connectionFeature.RemoteIpAddress);
                tokenContext.Connection.RemotePort = connectionFeature.RemotePort;
            }

            ITlsConnectionFeature? tlsConnectionFeature = context.Features.Get<ITlsConnectionFeature>();
            if (tlsConnectionFeature != null)
            {
                // Only the private baseline holds the original feature. Every exposed context
                // gets an independent TLS view that owns any certificate it copies.
                if (!baseline)
                {
                    var isolated = requestServices.GetRequiredService<IsolatedTlsConnectionFeature>();
                    isolated.Initialize(tlsConnectionFeature);
                    tlsConnectionFeature = isolated;
                }
                tokenContext.Features.Set(tlsConnectionFeature);
            }

            ITlsHandshakeFeature? tlsHandshakeFeature = context.Features.Get<ITlsHandshakeFeature>();
            if (tlsHandshakeFeature != null)
            {
                tokenContext.Features.Set<ITlsHandshakeFeature>(new HandshakeView(tlsHandshakeFeature));
            }

            IHttpWebSocketFeature? webSocketFeature = context.Features.Get<IHttpWebSocketFeature>();
            if (webSocketFeature != null)
            {
                tokenContext.Features.Set<IHttpWebSocketFeature>(
                    new ReadOnlyWebSocketFeature(webSocketFeature.IsWebSocketRequest));
            }

            return tokenContext;
        }

        private static IPAddress? CopyAddress(IPAddress? address)
        {
            if (address == null)
            {
                return null;
            }
            return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? new IPAddress(address.GetAddressBytes(), address.ScopeId)
                : new IPAddress(address.GetAddressBytes());
        }

        /// <summary>
        /// Copies header storage, including the backing arrays for multi-valued headers.
        /// </summary>
        internal static HeaderDictionary CopyHeaders(IHeaderDictionary source)
        {
            var copy = new HeaderDictionary();
            foreach (KeyValuePair<string, StringValues> header in source)
            {
                copy[header.Key] = header.Value.Count switch
                {
                    0 => StringValues.Empty,
                    1 => new StringValues(header.Value[0]),
                    _ => new StringValues([.. header.Value])
                };
            }
            return copy;
        }

        private static ClaimsIdentity CloneIdentity(ClaimsIdentity originalIdentity)
        {
            ClaimsIdentity clone = originalIdentity.Clone();
            // ClaimsIdentity.Clone copies bootstrap objects by reference; retain only immutable token text.
            for (ClaimsIdentity? identity = clone; identity != null; identity = identity.Actor)
            {
                identity.BootstrapContext = identity.BootstrapContext as string;
            }
            return clone;
        }

        /// <summary>
        /// Kestrel implements handshake, certificate and stream access on a single object.
        /// </summary>
        private sealed class HandshakeView(ITlsHandshakeFeature handshake) : ITlsHandshakeFeature
        {
            public SslProtocols Protocol => handshake.Protocol;
            public TlsCipherSuite? NegotiatedCipherSuite => handshake.NegotiatedCipherSuite;
            public string HostName => handshake.HostName;

            [Obsolete("Use NegotiatedCipherSuite instead.")]
            public CipherAlgorithmType CipherAlgorithm => throw LegacyAlgorithmNotSupported();

            [Obsolete("Use NegotiatedCipherSuite instead.")]
            public int CipherStrength => throw LegacyAlgorithmNotSupported();

            [Obsolete("Use NegotiatedCipherSuite instead.")]
            public HashAlgorithmType HashAlgorithm => throw LegacyAlgorithmNotSupported();

            [Obsolete("Use NegotiatedCipherSuite instead.")]
            public int HashStrength => throw LegacyAlgorithmNotSupported();

            [Obsolete("Use NegotiatedCipherSuite instead.")]
            public ExchangeAlgorithmType KeyExchangeAlgorithm => throw LegacyAlgorithmNotSupported();

            [Obsolete("Use NegotiatedCipherSuite instead.")]
            public int KeyExchangeStrength => throw LegacyAlgorithmNotSupported();

            private static NotSupportedException LegacyAlgorithmNotSupported()
            {
                return new("Use ITlsHandshakeFeature.NegotiatedCipherSuite for the negotiated TLS algorithms.");
            }
        }

        /// <summary>
        /// Exposes the underlying connection's TLS client certificate (both
        /// <see cref="ClientCertificate"/> and <see cref="GetClientCertificateAsync"/>)
        /// to isolated token-validation callbacks while absorbing any local
        /// <see cref="ClientCertificate"/> mutations on the scratch context.
        /// </summary>
        private sealed class IsolatedTlsConnectionFeature : ITlsConnectionFeature, IDisposable
        {
            private ITlsConnectionFeature m_inner = null!;
            private X509Certificate2? m_copy;
            private X509Certificate2? m_clientCertificate;
            private bool m_hasOverride;

            public void Initialize(ITlsConnectionFeature inner)
            {
                m_inner = inner;
            }

            public X509Certificate2? ClientCertificate
            {
                get => m_hasOverride ? m_clientCertificate : CopyCertificate(m_inner.ClientCertificate);
                set
                {
                    m_clientCertificate = value;
                    m_hasOverride = true;
                }
            }

            public async Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken cancellationToken)
            {
                return m_hasOverride
                    ? m_clientCertificate
                    : CopyCertificate(await m_inner.GetClientCertificateAsync(cancellationToken).ConfigureAwait(false));
            }

            public void Dispose()
            {
                m_copy?.Dispose();
            }

            private X509Certificate2? CopyCertificate(X509Certificate2? certificate)
            {
                return certificate == null ? null : m_copy ??= new X509Certificate2(certificate);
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
