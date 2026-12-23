// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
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
        /// Starts a fresh scratch response without losing cleanup from earlier attempts.
        /// </summary>
        internal ScratchResponse Begin()
        {
            var response = new ScratchResponse(this);
            Select(response);
            return response;
        }

        /// <summary>
        /// Selects the isolated response that current callbacks should see.
        /// </summary>
        internal void Select(ScratchResponse response)
        {
            SelectResponse(tokenContext, response, new StreamResponseBodyFeature(Stream.Null), response);
        }

        /// <summary>
        /// Routes a denial through the real response, including any configured cookie middleware.
        /// </summary>
        internal static void SelectDenialResponse(HttpContext tokenContext, HttpContext request)
        {
            SelectResponse(
                tokenContext,
                request.Features.Get<IHttpResponseFeature>(),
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
            var seen = new HashSet<ScratchResponse>();
            var headers = new HeaderDictionary();
            var cookies = new List<Action<IResponseCookies>>();
            foreach (ScratchResponse scratch in accepted)
            {
                if (!seen.Add(scratch))
                {
                    continue;
                }
                Select(scratch);
                await scratch.StartAsync().ConfigureAwait(false);
                scratch.CopyCookiesTo(cookies);
                foreach (KeyValuePair<string, StringValues> header in scratch.Headers)
                {
                    if (IsUpgradeHeader(header.Key))
                    {
                        continue;
                    }
                    if (string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.Append(header.Key, header.Value);
                    }
                    else
                    {
                        headers[header.Key] = header.Value;
                    }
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
                    if (string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        response.Headers.Append(header.Key, header.Value);
                    }
                    else
                    {
                        response.Headers[header.Key] = header.Value;
                    }
                }
                // Only the original response has the listener's cookie policy and consent state.
                foreach (Action<IResponseCookies> write in cookies)
                {
                    write(response.Cookies);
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
            List<Exception>? errors = null;
            // Forwarding can return to an earlier response and register more callbacks.
            while (m_completions.TryPop(out var entry))
            {
                Select(entry.Response);
                try
                {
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

        /// <summary>
        /// A scratch response with real callback registration and isolated headers.
        /// </summary>
        internal sealed class ScratchResponse(WssValidationResponses owner) :
            HttpResponseFeature, IResponseCookiesFeature, IResponseCookies
        {
            private readonly Stack<(Func<object, Task> Callback, object State)> m_starting = new();
            private readonly List<Action<IResponseCookies>> m_cookies = [];

            IResponseCookies IResponseCookiesFeature.Cookies => this;

            void IResponseCookies.Append(string key, string value) =>
                m_cookies.Add(writer => writer.Append(key, value));

            void IResponseCookies.Append(string key, string value, CookieOptions options)
            {
                var snapshot = new CookieOptions(options);
                m_cookies.Add(writer => writer.Append(key, value, snapshot));
            }

            void IResponseCookies.Delete(string key) => m_cookies.Add(writer => writer.Delete(key));

            void IResponseCookies.Delete(string key, CookieOptions options)
            {
                var snapshot = new CookieOptions(options);
                m_cookies.Add(writer => writer.Delete(key, snapshot));
            }

            /// <summary>
            /// Collects cookie operations for replay once all accepted responses have started.
            /// </summary>
            internal void CopyCookiesTo(List<Action<IResponseCookies>> operations) => operations.AddRange(m_cookies);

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
