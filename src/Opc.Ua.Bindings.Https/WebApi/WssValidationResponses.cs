// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Opc.Ua.Bindings.WebApi
{
    /// <summary>
    /// Buffers response effects from isolated WSS validation attempts.
    /// </summary>
    internal sealed class WssValidationResponses(HttpContext tokenContext)
    {
        private readonly Stack<(ScratchResponse Response, Func<object, Task> Callback, object State)> m_completions =
            new();

        /// <summary>
        /// Installs the final credential on each originating callback context.
        /// </summary>
        internal Action<IFeatureCollection>? PrepareReplay { get; set; }

        /// <summary>
        /// Identifies header authentication on a companion upgrade, including startup filters
        /// that run before WebSocket middleware. Nested calls already share the discarded response.
        /// </summary>
        internal static bool ShouldDiscardHeaderResponse(HttpContext context) =>
            context.Features.Get<IHttpResponseFeature>() is not (ScratchResponse or DenialResponse) &&
            (context.Features.Get<WssRequestItemsSnapshot>() != null ||
                HttpsTransportListener.IsWssBearerUpgrade(context));

        /// <summary>
        /// Keeps authentication side effects off the wire until the actual companion denial.
        /// </summary>
        internal static IDisposable? BeginHeaderOperation(HttpContext context, bool validating)
        {
            if (context.Features.Get<IHttpResponseFeature>() is DenialResponse)
            {
                return null;
            }
            if (validating)
            {
                throw new InvalidOperationException(
                    "Nested authentication side effects are not supported during WSS bearer validation.");
            }
            return ShouldDiscardHeaderResponse(context) ? new DiscardedResponse(context) : null;
        }

        /// <summary>
        /// Keeps the header authentication result for selectors but never publishes its response.
        /// Cleanup remains tied to completion of the original request.
        /// </summary>
        internal static async Task<AuthenticateResult> AuthenticateHeaderAsync(
            HttpContext context,
            Func<Task<AuthenticateResult>> authenticate)
        {
            using var discarded = new DiscardedResponse(context);
            return await authenticate().ConfigureAwait(false);
        }

        /// <summary>
        /// Starts a fresh scratch response without losing cleanup from earlier attempts.
        /// </summary>
        internal ScratchResponse Begin()
        {
            var response = new ScratchResponse(this, tokenContext.Features);
            Select(response);
            return response;
        }

        /// <summary>
        /// Selects the isolated response that current callbacks should see.
        /// </summary>
        internal void Select(ScratchResponse response)
        {
            SelectFeatures(tokenContext, response.Features);
            SelectResponse(tokenContext, response, new StreamResponseBodyFeature(Stream.Null), response);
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
        internal static void SelectDenialResponse(
            HttpContext tokenContext,
            HttpContext request,
            Func<IDisposable> enterIsolation)
        {
            SelectResponse(
                tokenContext,
                new DenialResponse(
                    tokenContext, request.Features.GetRequiredFeature<IHttpResponseFeature>(), enterIsolation),
                request.Features.Get<IHttpResponseBodyFeature>(),
                request.Features.Get<IResponseCookiesFeature>());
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

        /// <summary>
        /// Prepares and publishes headers from accepted attempts, leaving the upgrade framing to Kestrel.
        /// </summary>
        internal async Task PublishHeadersAsync(HttpResponse response, IEnumerable<ScratchResponse> accepted)
        {
            using var restore = new ResponseScope(tokenContext);
            var seen = new HashSet<ScratchResponse>();
            var headers = new HeaderDictionary();
            var cookies = new List<Action<HttpResponse>>();
            foreach (ScratchResponse scratch in accepted)
            {
                if (!seen.Add(scratch))
                {
                    continue;
                }
                Select(scratch);
                PrepareReplay?.Invoke(tokenContext.Features);
                await scratch.StartAsync().ConfigureAwait(false);
                scratch.CollectCookies(cookies);
                foreach (KeyValuePair<string, StringValues> header in scratch.Headers)
                {
                    if (IsUpgradeHeader(header.Key) ||
                        string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    headers[header.Key] = header.Value;
                }
            }
            if (headers.Count == 0 && cookies.Count == 0)
            {
                return;
            }

            KeyValuePair<string, StringValues>[] original = [.. response.Headers];
            try
            {
                foreach (KeyValuePair<string, StringValues> header in headers)
                {
                    response.Headers[header.Key] = header.Value;
                }
                // Only the original response has the listener's cookie policy and consent state.
                foreach (Action<HttpResponse> write in cookies)
                {
                    write(response);
                }
            }
            catch (Exception) when (!response.HasStarted && !response.Headers.IsReadOnly)
            {
                // A policy callback may fail after earlier cookies have already been appended.
                response.Headers.Clear();
                foreach (KeyValuePair<string, StringValues> header in original)
                {
                    response.Headers[header.Key] = header.Value;
                }
                throw;
            }
        }

        /// <summary>
        /// Runs cleanup for every scratch response, including rejected attempts.
        /// </summary>
        internal async Task CompleteAsync()
        {
            using var restore = new ResponseScope(tokenContext);
            List<Exception>? errors = null;
            // Forwarding can return to an earlier response and register more callbacks.
            while (m_completions.TryPop(out var entry))
            {
                Select(entry.Response);
                try
                {
                    PrepareReplay?.Invoke(tokenContext.Features);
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

        private static bool IsUpgradeHeader(string name)
        {
            return string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Upgrade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class DiscardedResponse : IDisposable
        {
            public DiscardedResponse(HttpContext context)
            {
                m_context = context;
                m_original = new ResponseScope(context);
                m_discarded = new WssValidationResponses(context);
                m_discarded.Begin();
            }

            public void Dispose()
            {
                m_original.Dispose();
                if (m_discarded.m_completions.Count != 0)
                {
                    m_context.Response.OnCompleted(m_discarded.CompleteAsync);
                }
            }

            private readonly HttpContext m_context;
            private readonly ResponseScope m_original;
            private readonly WssValidationResponses m_discarded;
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

            [Obsolete("Use IHttpResponseBodyFeature.Stream instead.")]
            public Stream Body
            {
                get => response.Body;
                set => response.Body = value;
            }

            public void OnStarting(Func<object, Task> callback, object state) =>
                response.OnStarting(BindCallback(callback), state);

            public void OnCompleted(Func<object, Task> callback, object state) =>
                response.OnCompleted(BindCallback(callback), state);

            private Func<object, Task> BindCallback(Func<object, Task> callback)
            {
                IFeatureCollection features = context.Features;
                return async value =>
                {
                    using IDisposable isolation = enterIsolation();
                    using var restore = new ResponseScope(context);
                    SelectFeatures(context, features);
                    await callback(value).ConfigureAwait(false);
                };
            }
        }

        /// <summary>
        /// A scratch response with real callback registration and isolated headers.
        /// </summary>
        internal sealed class ScratchResponse(WssValidationResponses owner, IFeatureCollection features) :
            HttpResponseFeature, IResponseCookiesFeature, IResponseCookies
        {
            /// <summary>
            /// The request state of the attempt that registered the response callbacks.
            /// </summary>
            internal IFeatureCollection Features { get; } = features;

            private readonly Stack<(Func<object, Task> Callback, object State)> m_starting = new();
            private Dictionary<string, Action<IResponseCookies>>? m_cookies;
            private IResponseCookies? m_writer;

            IResponseCookies IResponseCookiesFeature.Cookies => this;

            void IResponseCookies.Append(string key, string value) =>
                RecordCookie(writer => writer.Append(key, value));

            void IResponseCookies.Append(string key, string value, CookieOptions options)
            {
                var snapshot = new CookieOptions(options);
                RecordCookie(writer => writer.Append(key, value, snapshot));
            }

            void IResponseCookies.Delete(string key) => RecordCookie(writer => writer.Delete(key));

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
                    if (value != null && m_cookies != null &&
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
            public override void OnStarting(Func<object, Task> callback, object state) =>
                m_starting.Push((callback, state));

            /// <inheritdoc/>
            public override void OnCompleted(Func<object, Task> callback, object state) =>
                owner.m_completions.Push((this, callback, state));

            /// <summary>
            /// Runs the callbacks registered before the accepted handshake starts.
            /// </summary>
            internal async Task StartAsync()
            {
                while (m_starting.TryPop(out (Func<object, Task> Callback, object State) entry))
                {
                    await entry.Callback(entry.State).ConfigureAwait(false);
                }
            }
        }
    }
}
#endif
