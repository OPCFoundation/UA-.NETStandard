// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Buffers response effects from isolated WSS validation attempts.
    /// </summary>
    internal sealed class WssValidationResponses(HttpContext tokenContext)
    {
        /// <summary>
        /// Installs the final credential on each originating callback context.
        /// </summary>
        internal Action<IFeatureCollection>? PrepareReplay { get; set; }

        /// <summary>
        /// Enters the originating request for nested callbacks with a separate HTTP context.
        /// </summary>
        internal Func<HttpContext, IDisposable>? EnterContext { get; set; }

        /// <summary>
        /// Whether a challenge or forbid is currently writing the final policy denial.
        /// </summary>
        internal static bool IsDenialResponse(HttpContext context)
        {
            return context.Features.Get<IHttpResponseFeature>() is DenialResponse;
        }

        /// <summary>
        /// Identifies header authentication on a companion upgrade, including startup filters
        /// that run before WebSocket middleware. Nested calls already share the discarded response.
        /// </summary>
        internal static bool ShouldDiscardHeaderResponse(HttpContext context)
        {
            return context.Features.Get<IHttpResponseFeature>() is not (ScratchResponse or DenialResponse) &&
            (context.Features.Get<WssRequestItemsSnapshot>() != null ||
                HttpsTransportListener.IsWssBearerUpgrade(context));
        }

        /// <summary>
        /// Keeps authentication side effects off the wire until the actual companion denial.
        /// </summary>
        internal static IDisposable? BeginHeaderOperation(HttpContext context, bool validating, bool denial)
        {
            if (IsDenialResponse(context))
            {
                return null;
            }
            if (validating)
            {
                throw new InvalidOperationException(
                    "Nested authentication side effects are not supported during WSS bearer validation.");
            }
            if (!ShouldDiscardHeaderResponse(context))
            {
                return null;
            }
            if (denial && context.Features.Get<StartupBoundary>() is { } boundary)
            {
                boundary.BeginDenial();
                return null;
            }
            return new BufferedResponse(context);
        }

        /// <summary>
        /// Keeps the header authentication result for selectors but never publishes its response.
        /// Cleanup remains tied to completion of the original request.
        /// </summary>
        internal static async Task<AuthenticateResult> AuthenticateHeaderAsync(
            HttpContext context,
            Func<Task<AuthenticateResult>> authenticate)
        {
            using var discarded = new BufferedResponse(context);
            return await authenticate().ConfigureAwait(false);
        }

        /// <summary>
        /// Lets middleware short-circuit an upgrade without leaking output from a handler that continues.
        /// </summary>
        internal static async Task<bool> HandleRequestAsync(
            HttpContext context, IAuthenticationHandlerProvider provider, string scheme)
        {
            using var response = new BufferedResponse(context, retainBody: true);
            IAuthenticationHandler? handler = await provider.GetHandlerAsync(context, scheme).ConfigureAwait(false);
            if (handler is not IAuthenticationRequestHandler requestHandler)
            {
                throw new InvalidOperationException("The registered request handler is unavailable.");
            }
            if (!await requestHandler.HandleRequestAsync().ConfigureAwait(false))
            {
                return false;
            }
            await response.PublishAsync().ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Isolates startup filters, including direct calls that bypass the authentication services.
        /// </summary>
        internal static async Task RunStartupAsync(HttpContext context, RequestDelegate next)
        {
            using var boundary = new StartupBoundary(context, context.RequestServices);
            context.Features.Set(boundary);
            context.RequestServices = boundary;
            try
            {
                await next(context).ConfigureAwait(false);
                await boundary.PublishDenialAsync().ConfigureAwait(false);
            }
            finally
            {
                context.Features.Set<StartupBoundary>(null);
            }
        }

        /// <summary>
        /// Discards preliminary authentication output if middleware continued instead of terminating.
        /// </summary>
        internal static void ContinuePipeline(HttpContext context)
        {
            context.Features.Get<StartupBoundary>()?.Continue();
        }

        /// <summary>
        /// Restores the original service provider once startup filters have run.
        /// </summary>
        internal static void EnterListener(HttpContext context)
        {
            context.Features.Get<StartupBoundary>()?.RestoreServices();
        }

        /// <summary>
        /// Host filters can rewrite the request or install cookie policy before authenticating.
        /// Keep their normal features until a concrete handler is resolved outside the decorators.
        /// </summary>
        private sealed class StartupBoundary(HttpContext context, IServiceProvider services) :
            IKeyedServiceProvider, IDisposable
        {
            public object? GetService(Type serviceType)
            {
                BeginDirectHandler(serviceType);
                return services.GetService(serviceType);
            }

            public object? GetKeyedService(Type serviceType, object? serviceKey)
            {
                BeginDirectHandler(serviceType);
                return services.GetKeyedService(serviceType, serviceKey);
            }

            public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
            {
                BeginDirectHandler(serviceType);
                return services.GetRequiredKeyedService(serviceType, serviceKey);
            }

            public void BeginDenial()
            {
                m_handler ??= new BufferedResponse(context, retainBody: true);
            }

            public Task PublishDenialAsync()
            {
                return m_handler?.PublishAsync() ?? Task.CompletedTask;
            }

            public void Continue()
            {
                m_handler?.Dispose();
                m_handler = null;
            }

            public void RestoreServices()
            {
                Continue();
                if (ReferenceEquals(context.RequestServices, this))
                {
                    context.RequestServices = services;
                }
            }

            public void Dispose()
            {
                RestoreServices();
            }

            private void BeginDirectHandler(Type serviceType)
            {
                if (ReferenceEquals(context.RequestServices, this) &&
                    typeof(IAuthenticationHandler).IsAssignableFrom(serviceType) &&
                    m_handler == null &&
                    ShouldDiscardHeaderResponse(context))
                {
                    WssRequestItemsSnapshot.MarkAuthenticationAttempt(context);
                    BeginDenial();
                }
            }

            private BufferedResponse? m_handler;
        }

        /// <summary>
        /// Starts a fresh scratch response without losing cleanup from earlier attempts.
        /// </summary>
        internal ScratchResponse Begin(Stream? body = null, HttpContext? current = null)
        {
            var response = new ScratchResponse(this, current ?? tokenContext, body ?? Stream.Null);
            Select(response);
            return response;
        }

        /// <summary>
        /// Selects the isolated response that current callbacks should see.
        /// </summary>
        internal void Select(ScratchResponse response)
        {
            SelectFeatures(response.Context, response.Features);
            SelectResponse(response.Context, response, response.BodyFeature, response);
        }

        /// <summary>
        /// Switches the isolated request as a unit, including cached wrappers retained by handlers.
        /// The real request used for discarded header effects never changes feature collections.
        /// </summary>
        internal static void SelectFeatures(HttpContext context, IFeatureCollection features)
        {
            if (!ReferenceEquals(context.Features, features))
            {
                var isolated = (DefaultHttpContext)context;
                isolated.Uninitialize();
                isolated.Initialize(features);
            }
        }

        /// <summary>
        /// Routes a denial through the real response, including any configured cookie middleware.
        /// </summary>
        internal void SelectDenialResponse(HttpContext request, Func<IDisposable> enterIsolation)
        {
            SelectResponse(
                tokenContext,
                new DenialResponse(
                    this, tokenContext, request.Features.GetRequiredFeature<IHttpResponseFeature>(), enterIsolation),
                request.Features.Get<IHttpResponseBodyFeature>(),
                request.Features.Get<IResponseCookiesFeature>());
        }

        /// <summary>
        /// Routes a forwarded denial's callbacks through the context that owns its handler.
        /// </summary>
        internal void BindDenialContext(HttpContext current)
        {
            if (current.Features.Get<IHttpResponseFeature>() is DenialResponse denial)
            {
                current.Features.Set<IHttpResponseFeature>(denial.ForContext(current));
            }
        }

        private static void SelectResponse(
            HttpContext context,
            IHttpResponseFeature? response,
            IHttpResponseBodyFeature? body,
            IResponseCookiesFeature? cookies)
        {
            context.Features.Set(response);
            context.Features.Set(body);
            // The cached cookie writer retains the header dictionary it was created for.
            context.Features.Set(cookies);
        }

        private async Task RunStartingAsync(HashSet<ScratchResponse> selected)
        {
            using var restore = new ResponseScope(tokenContext);
            foreach (ScratchResponse scratch in selected)
            {
                PrepareReplay?.Invoke(scratch.Features);
            }
            // A forwarding caller may register callbacks both before and after the target.
            while (m_starting.TryPop(out (ScratchResponse Response, Func<object, Task> Callback, object State) entry))
            {
                if (selected.Contains(entry.Response))
                {
                    using IDisposable? ambient = EnterNested(entry.Response.Context);
                    Select(entry.Response);
                    await entry.Callback(entry.State).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Prepares and publishes headers from accepted attempts, leaving the upgrade framing to Kestrel.
        /// </summary>
        internal async Task<bool> PublishHeadersAsync(
            HttpResponse response,
            IEnumerable<ScratchResponse> accepted,
            Func<IDisposable>? enterIsolation = null,
            Func<bool>? isCurrent = null)
        {
            var seen = new HashSet<ScratchResponse>();
            ScratchResponse[] selected = accepted.Where(seen.Add).ToArray();
            using (enterIsolation?.Invoke())
            {
                await RunStartingAsync(seen).ConfigureAwait(false);
            }

            // The cookie policy and other host response features must see the real ambient request.
            var headers = new List<KeyValuePair<string, StringValues>>();
            var cookies = new List<Action<HttpResponse>>();
            foreach (ScratchResponse scratch in selected)
            {
                scratch.CollectCookies(cookies);
                foreach (KeyValuePair<string, StringValues> header in scratch.Headers)
                {
                    if (IsUpgradeHeader(header.Key) ||
                        string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    headers.Add(header);
                }
            }
            // OnStarting may have awaited work across the credential deadline.
            if (isCurrent?.Invoke() == false)
            {
                return false;
            }
            if (headers.Count == 0 && cookies.Count == 0)
            {
                return true;
            }

            KeyValuePair<string, StringValues>[] original = [.. response.Headers];
            bool published = false;
            try
            {
                foreach (KeyValuePair<string, StringValues> header in headers)
                {
                    if (s_singleValueHeaders.Contains(header.Key))
                    {
                        response.Headers[header.Key] = header.Value;
                    }
                    else
                    {
                        response.Headers.Append(header.Key, header.Value);
                    }
                }
                // Only the original response has the listener's cookie policy and consent state.
                foreach (Action<HttpResponse> write in cookies)
                {
                    write(response);
                }
                published = isCurrent?.Invoke() != false;
                return published;
            }
            finally
            {
                // A cookie policy can fail or cross the deadline after appending earlier cookies.
                if (!published && !response.HasStarted && !response.Headers.IsReadOnly)
                {
                    response.Headers.Clear();
                    foreach (KeyValuePair<string, StringValues> header in original)
                    {
                        response.Headers[header.Key] = header.Value;
                    }
                }
            }
        }

        /// <summary>
        /// Runs cleanup for every scratch response, including rejected attempts.
        /// </summary>
        internal async Task CompleteAsync()
        {
            List<Exception>? errors = null;
            // Late challenge authentication and denial callbacks share the same LIFO stack.
            while (m_completions.TryPop(out var entry))
            {
                try
                {
                    using var restore = new ResponseScope(entry.Context);
                    using IDisposable? ambient = EnterNested(entry.Context);
                    if (entry.Response != null)
                    {
                        Select(entry.Response);
                        PrepareReplay?.Invoke(entry.Context.Features);
                    }
                    else
                    {
                        SelectFeatures(entry.Context, entry.Features);
                    }
                    await entry.Callback(entry.State).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (errors ??= []).Add(ex);
                }
            }
            if (errors != null)
            {
                throw new AggregateException("WSS validation response cleanup failed.", errors);
            }
        }

        private IDisposable? EnterNested(HttpContext context)
        {
            return ReferenceEquals(context, tokenContext) ? null : EnterContext!(context);
        }

        private static bool IsUpgradeHeader(string name)
        {
            return string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Upgrade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase);
        }

        private readonly ConcurrentStack<(ScratchResponse Response, Func<object, Task> Callback, object State)>
            m_starting = new();

        private readonly ConcurrentStack<(HttpContext Context, IFeatureCollection Features,
            ScratchResponse? Response, Func<object, Task> Callback, object State)> m_completions = new();

        /// <summary>
        /// Scratch dictionaries already coalesce writes within a scheme. Preserve list-valued
        /// fields across schemes and middleware without duplicating singleton fields.
        /// </summary>
        private static readonly HashSet<string> s_singleValueHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Access-Control-Allow-Credentials", "Access-Control-Allow-Origin", "Access-Control-Max-Age",
            "Age", "Content-Disposition", "Content-Location", "Content-Range", "Content-Type",
            "Date", "ETag", "Expires", "Last-Modified", "Location", "Retry-After", "Server",
            "Strict-Transport-Security", "X-Content-Type-Options", "X-Frame-Options"
        };

        private sealed class BufferedResponse : IDisposable
        {
            public BufferedResponse(HttpContext context, bool retainBody = false)
            {
                m_context = context;
                m_original = new ResponseScope(context);
                m_request = WebApiHttpsStartupContributor.IsolateHeaderRequest(context);
                m_responses = new WssValidationResponses(context);
                m_body = retainBody ? new MemoryStream() : null;
                m_scratch = m_responses.Begin(m_body);
            }

            public async Task PublishAsync()
            {
                await m_scratch.BodyFeature.CompleteAsync().ConfigureAwait(false);
                Restore();
                await m_responses.PublishHeadersAsync(m_context.Response, [m_scratch]).ConfigureAwait(false);
                m_context.Response.StatusCode = m_scratch.StatusCode;
                if (m_body is { Length: > 0 })
                {
                    m_body.Position = 0;
                    await m_body.CopyToAsync(m_context.Response.Body, m_context.RequestAborted).ConfigureAwait(false);
                }
            }

            public void Dispose()
            {
                Restore();
                if (!m_responses.m_completions.IsEmpty)
                {
                    m_context.Response.OnCompleted(async () =>
                    {
                        using (m_body)
                        {
                            await m_responses.CompleteAsync().ConfigureAwait(false);
                        }
                    });
                }
                else
                {
                    m_body?.Dispose();
                }
            }

            private void Restore()
            {
                if (m_request != null)
                {
                    m_original.Dispose();
                    m_request.Dispose();
                    m_request = null;
                }
            }

            private readonly HttpContext m_context;
            private IDisposable? m_request;
            private readonly ResponseScope m_original;
            private readonly WssValidationResponses m_responses;
            private readonly MemoryStream? m_body;
            private readonly ScratchResponse m_scratch;
        }

        private readonly struct ResponseScope(HttpContext context) : IDisposable
        {
            private readonly IFeatureCollection m_features = context.Features;
            private readonly IHttpResponseFeature? m_response = context.Features.Get<IHttpResponseFeature>();
            private readonly IHttpResponseBodyFeature? m_body = context.Features.Get<IHttpResponseBodyFeature>();
            private readonly IResponseCookiesFeature? m_cookies = context.Features.Get<IResponseCookiesFeature>();
            private readonly IServiceProvidersFeature? m_services = context.Features.Get<IServiceProvidersFeature>();

            public void Dispose()
            {
                SelectFeatures(context, m_features);
                context.Features.Set(m_services);
                SelectResponse(context, m_response, m_body, m_cookies);
            }
        }

        private sealed class DenialResponse(
            WssValidationResponses owner,
            HttpContext context,
            IHttpResponseFeature response,
            Func<IDisposable> enterIsolation) : IHttpResponseFeature
        {
            public int StatusCode
            {
                get => response.StatusCode;
                set => response.StatusCode = value;
            }

            public string? ReasonPhrase
            {
                get => response.ReasonPhrase;
                set => response.ReasonPhrase = value;
            }

            public IHeaderDictionary Headers
            {
                get => response.Headers;
                set => response.Headers = value;
            }

            public bool HasStarted => response.HasStarted;

            public DenialResponse ForContext(HttpContext current)
            {
                return ReferenceEquals(current, context)
                ? this
                : new DenialResponse(owner, current, response, () => owner.EnterContext!(current));
            }

            [Obsolete("Use IHttpResponseBodyFeature.Stream instead.")]
            public Stream Body
            {
                get => context.Response.Body;
                set => context.Response.Body = value;
            }

            public void OnStarting(Func<object, Task> callback, object state)
            {
                IFeatureCollection features = context.Features;
                response.OnStarting(async value =>
                {
                    using IDisposable isolation = enterIsolation();
                    using var restore = new ResponseScope(context);
                    SelectFeatures(context, features);
                    await callback(value).ConfigureAwait(false);
                }, state);
            }

            public void OnCompleted(Func<object, Task> callback, object state)
            {
                owner.m_completions.Push((context, context.Features, null, callback, state));
            }
        }

        /// <summary>
        /// A scratch response with real callback registration and isolated headers.
        /// </summary>
        internal sealed class ScratchResponse(WssValidationResponses owner, HttpContext context, Stream body) :
            HttpResponseFeature, IResponseCookiesFeature, IResponseCookies
        {
            /// <summary>
            /// The body sink for this attempt. Only terminal request handlers retain a body.
            /// </summary>
            internal IHttpResponseBodyFeature BodyFeature { get; } = new StreamResponseBodyFeature(body);

            /// <summary>
            /// The request state of the attempt that registered the response callbacks.
            /// </summary>
            internal IFeatureCollection Features { get; } = context.Features;

            /// <summary>
            /// The context to which the originating callback is bound.
            /// </summary>
            internal HttpContext Context { get; } = context;

            private Dictionary<string, Action<IResponseCookies>>? m_cookies;
            private IResponseCookies? m_writer;

            IResponseCookies IResponseCookiesFeature.Cookies => this;

            void IResponseCookies.Append(string key, string value)
            {
                RecordCookie(writer => writer.Append(key, value));
            }

            void IResponseCookies.Append(string key, string value, CookieOptions options)
            {
                var snapshot = new CookieOptions(options);
                RecordCookie(writer => writer.Append(key, value, snapshot));
            }

            void IResponseCookies.Delete(string key)
            {
                RecordCookie(writer => writer.Delete(key));
            }

            void IResponseCookies.Delete(string key, CookieOptions options)
            {
                var snapshot = new CookieOptions(options);
                RecordCookie(writer => writer.Delete(key, snapshot));
            }

            /// <summary>
            /// Replays surviving cookie operations in the final header order after OnStarting edits.
            /// </summary>
            internal void CollectCookies(List<Action<HttpResponse>> operations)
            {
                foreach (string? value in Headers.SetCookie)
                {
                    if (value != null &&
                        m_cookies != null &&
                        m_cookies.TryGetValue(value, out Action<IResponseCookies>? write))
                    {
                        operations.Add(response => write(response.Cookies));
                    }
                    else
                    {
                        operations.Add(response => response.Headers.Append("Set-Cookie", value));
                    }
                }
            }

            private void RecordCookie(Action<IResponseCookies> write)
            {
                // Render into the same headers callbacks edit. The framework appends one string
                // for both Append and Delete. Track that instance, not an equal raw header.
                if (m_writer == null)
                {
                    var features = new FeatureCollection();
                    features.Set<IHttpResponseFeature>(this);
                    m_writer = new ResponseCookiesFeature(features).Cookies;
                }
                write(m_writer);
                m_cookies ??= new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
                m_cookies.Add(Headers.SetCookie[^1]!, write);
            }

            /// <inheritdoc/>
            public override void OnStarting(Func<object, Task> callback, object state)
            {
                owner.m_starting.Push((this, callback, state));
            }

            /// <inheritdoc/>
            public override void OnCompleted(Func<object, Task> callback, object state)
            {
                owner.m_completions.Push((Context, Features, this, callback, state));
            }
        }
    }
}
#endif
