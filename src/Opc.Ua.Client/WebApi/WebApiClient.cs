// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Opc.Ua.Bindings;

namespace Opc.Ua.Client.WebApi
{
    /// <summary>
    /// <c>HttpClient</c>-based implementation of
    /// <see cref="IWebApiClient"/>. Round-trips envelope-less
    /// <c>&lt;Service&gt;Request</c> / <c>&lt;Service&gt;Response</c>
    /// bodies via <see cref="WebApiBodyCodec"/> against an OPC UA
    /// server that exposes the REST binding (Part 6 §G.3
    /// "OpenAPI Mapping").
    /// </summary>
    public sealed class WebApiClient : IWebApiClient, IDisposable
    {
        private readonly HttpClient m_httpClient;
        private readonly bool m_ownsHttpClient;

        /// <summary>
        /// Whether the HttpClient may be configured in the constructor. False
        /// for a factory pooled instance, which is shared and may already have
        /// sent a request.
        /// </summary>
        private readonly bool m_configureHttpClient;
        private readonly WebApiClientOptions m_options;
        private readonly IServiceMessageContext m_messageContext;
        private readonly string m_contentType;

        /// <summary>
        /// Authorization header applied to every request. Kept here rather than
        /// on the HttpClient so a shared client is never mutated.
        /// </summary>
        private readonly AuthenticationHeaderValue? m_authorization;

        /// <summary>
        /// Parsed once: the content type never changes after construction and
        /// SendAsync is the per-service-call path of this transport.
        /// </summary>
        private readonly MediaTypeHeaderValue m_contentTypeHeader;
        private readonly MediaTypeWithQualityHeaderValue m_acceptHeader;

        /// <summary>
        /// <c>Accept-Encoding: gzip</c> when
        /// <see cref="WebApiClientOptions.AcceptCompressedResponses"/> is set.
        /// </summary>
        private static readonly StringWithQualityHeaderValue s_gzipEncoding = new("gzip");

        /// <summary>
        /// Base address applied per request when this instance does not own
        /// the HttpClient; <see langword="null"/> when the client carries it.
        /// </summary>
        private readonly Uri? m_baseAddress;
        private bool m_disposed;

        /// <summary>
        /// Initializes a new REST client with an explicit
        /// <c>HttpClient</c>. The client does not dispose
        /// <paramref name="httpClient"/>; the caller owns it.
        /// </summary>
        /// <param name="httpClient">The HTTP client to use.</param>
        /// <param name="options">Configuration options.</param>
        /// <exception cref="ServiceResultException">
        /// <c>BadSecurityChecksFailed</c> when credentials are configured and the
        /// client's base address is not <c>https://</c>.</exception>
        public WebApiClient(HttpClient httpClient, WebApiClientOptions? options = null)
            : this(
                ThrowIfCredentialsOverPlainHttp(httpClient, options),
                ownsHttpClient: false,
                configureHttpClient: true,
                options)
        {
        }

        /// <summary>
        /// Initializes a new REST client over an <c>HttpClient</c> the caller
        /// owns - typically one handed out by an <c>IHttpClientFactory</c> and
        /// therefore shared and possibly already used. The base address is kept
        /// here and applied per request instead of being written onto the
        /// shared client, whose BaseAddress, Timeout and DefaultRequestHeaders
        /// throw once it has sent its first request.
        /// </summary>
        /// <param name="httpClient">The HTTP client to use.</param>
        /// <param name="baseAddress">The server's base URI.</param>
        /// <param name="options">Configuration options.</param>
        internal WebApiClient(
            HttpClient httpClient,
            Uri baseAddress,
            WebApiClientOptions? options)
            : this(httpClient, ownsHttpClient: false, configureHttpClient: false, options)
        {
            ThrowIfCredentialsOverPlainHttp(baseAddress, m_options);
            m_baseAddress = baseAddress;
        }

        private WebApiClient(
            HttpClient httpClient,
            bool ownsHttpClient,
            bool configureHttpClient,
            WebApiClientOptions? options)
        {
            m_httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            m_ownsHttpClient = ownsHttpClient;
            m_configureHttpClient = configureHttpClient;
            m_options = options ?? new WebApiClientOptions();
            m_messageContext = m_options.MessageContext
                ?? ServiceMessageContext.CreateEmpty(new ClientTelemetryContext());
            m_contentType = WebApiMediaType.FormatContentType(m_options.Encoding);
            m_contentTypeHeader = MediaTypeHeaderValue.Parse(m_contentType);
            m_acceptHeader = MediaTypeWithQualityHeaderValue.Parse(m_contentType);

            if (m_options.BearerToken != null && m_options.BasicCredentials.HasValue)
            {
                throw new InvalidOperationException(
                    "Set either WebApiClientOptions.BearerToken or BasicCredentials, not both.");
            }

            if (m_options.BearerToken is not null)
            {
                m_authorization = new AuthenticationHeaderValue("Bearer", m_options.BearerToken);
            }
            else if (m_options.BasicCredentials is var basic && basic.HasValue)
            {
                string parameter = Convert.ToBase64String(
                    System.Text.Encoding.UTF8.GetBytes(basic.Value.Username + ":" + basic.Value.Password));
                m_authorization = new AuthenticationHeaderValue("Basic", parameter);
            }

            // A factory pooled HttpClient is shared and already in use: writing
            // BaseAddress, Timeout or DefaultRequestHeaders on it throws
            // InvalidOperationException. Those instances are configured per
            // request instead - see SendAsync.
            if (m_configureHttpClient)
            {
                if (m_authorization != null)
                {
                    m_httpClient.DefaultRequestHeaders.Authorization = m_authorization;
                }
                m_httpClient.DefaultRequestHeaders.Accept.Clear();
                m_httpClient.DefaultRequestHeaders.Accept.Add(m_acceptHeader);
                if (m_options.AcceptCompressedResponses &&
                    !m_httpClient.DefaultRequestHeaders.AcceptEncoding.Contains(s_gzipEncoding))
                {
                    m_httpClient.DefaultRequestHeaders.AcceptEncoding.Add(s_gzipEncoding);
                }

                if (m_options.RequestTimeout.HasValue)
                {
                    m_httpClient.Timeout = m_options.RequestTimeout.Value;
                }
            }
        }

        /// <summary>
        /// Constructs a new REST client targeting
        /// <paramref name="baseAddress"/>. A new <c>HttpClient</c> is
        /// created and disposed by the returned client.
        /// </summary>
        /// <param name="baseAddress">
        /// The server's base URI (e.g. <c>https://server:4843/</c>).
        /// </param>
        /// <param name="options">Configuration options.</param>
        /// <returns>The new client.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="baseAddress"/> is <c>null</c>.</exception>
        public static WebApiClient Create(Uri baseAddress, WebApiClientOptions? options = null)
        {
            if (baseAddress == null)
            {
                throw new ArgumentNullException(nameof(baseAddress));
            }

            // OPC UA-style schemes (opc.https://, opc.https+webapi://)
            // must be translated to plain https:// before the URL is
            // handed to HttpClient — HttpClient only understands the
            // registered transport schemes.
            Uri normalizedAddress = NormalizeOpcUaUrl(baseAddress);
            ThrowIfCredentialsOverPlainHttp(normalizedAddress, options);
            HttpClient httpClient = options?.HttpMessageHandler != null
                ? new HttpClient(options.HttpMessageHandler, disposeHandler: options.DisposeHandler)
                : new HttpClient();
            httpClient.BaseAddress = normalizedAddress;
            return new WebApiClient(httpClient, ownsHttpClient: true, configureHttpClient: true, options);
        }

        /// <summary>
        /// Checks a caller-supplied client before its default headers are
        /// written, so credentials are never installed on a non-TLS client.
        /// </summary>
        private static HttpClient ThrowIfCredentialsOverPlainHttp(
            HttpClient httpClient,
            WebApiClientOptions? options)
        {
            if (httpClient?.BaseAddress != null)
            {
                ThrowIfCredentialsOverPlainHttp(httpClient.BaseAddress, options);
            }
            // A null client is rejected by the constructor it is passed to.
            return httpClient!;
        }

        /// <summary>
        /// Refuses to send Bearer / Basic credentials in cleartext: the
        /// Authorization header would otherwise go out over a plain
        /// <c>http://</c> address (the WSS channel rejects the same case).
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// <c>BadSecurityChecksFailed</c> when credentials are configured and
        /// <paramref name="address"/> is not <c>https://</c>.</exception>
        private static void ThrowIfCredentialsOverPlainHttp(
            Uri address,
            WebApiClientOptions? options)
        {
            if (options == null ||
                (options.BearerToken == null && !options.BasicCredentials.HasValue))
            {
                return;
            }
            if (!address.IsAbsoluteUri ||
                !string.Equals(address.Scheme, Utils.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "Web API credentials must not be sent over a non-TLS address. " +
                    "Use an https:// endpoint or omit BearerToken/BasicCredentials.");
            }
        }

        private static Uri NormalizeOpcUaUrl(Uri url)
        {
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcHttpsWebApi, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(url.Scheme, Utils.UriSchemeOpcHttps, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeHttps };
                return builder.Uri;
            }
            return url;
        }

        /// <inheritdoc/>
        public Uri BaseAddress
            => m_httpClient.BaseAddress ??
                throw new InvalidOperationException(
                    "WebApiClient requires HttpClient.BaseAddress to be set.");

        /// <inheritdoc/>
        public WebApiEncoding Encoding => m_options.Encoding;

        /// <inheritdoc/>
        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            CancellationToken ct = default)
            where TRequest : IServiceRequest, new()
            where TResponse : IServiceResponse, new()
        {
            if (System.Collections.Generic.EqualityComparer<TRequest>.Default.Equals(request, default))
            {
                throw new ArgumentNullException(nameof(request));
            }
            ThrowIfDisposed();

            if (!WebApiServiceRoutes.TryGetByRequestType(typeof(TRequest), out WebApiServiceRoute route))
            {
                throw new InvalidOperationException(
                    $"No REST route is registered for request type '{typeof(TRequest).FullName}'.");
            }

            object response = await InvokeRouteUnsafeAsync(route, request, ct).ConfigureAwait(false);
            return (TResponse)response;
        }

        /// <inheritdoc/>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(
            "Routes to WebApiBodyCodec.DecodeBodyAsync(Type, ...) which constructs an " +
            "instance of route.ResponseType via Activator.CreateInstance. Callers that need " +
            "AOT should use the generic InvokeAsync<TRequest, TResponse> overload instead.")]
        public ValueTask<IServiceResponse> InvokeRouteAsync(
            WebApiServiceRoute route,
            IServiceRequest request,
            CancellationToken ct = default)
        {
            return InvokeRouteUnsafeAsync(route, request, ct);
        }

        /// <summary>
        /// Invokes a statically paired transport route, deriving the response decoder
        /// from the same namespace tables and quotas used by this client.
        /// </summary>
        /// <typeparam name="TRequest">The route's request type.</typeparam>
        /// <typeparam name="TResponse">The route's response type.</typeparam>
        internal async ValueTask<IServiceResponse> InvokeServiceAsync<TRequest, TResponse>(
            TRequest request,
            Func<IServiceMessageContext, IServiceMessageContext>? responseContext,
            CancellationToken ct)
            where TRequest : IServiceRequest
            where TResponse : IServiceResponse, new()
        {
            if (!WebApiServiceRoutes.TryGetByRequestType(typeof(TRequest), out WebApiServiceRoute route) ||
                route.ResponseType != typeof(TResponse))
            {
                throw new ServiceResultException(StatusCodes.BadServiceUnsupported);
            }
            byte[] payload = await SendRouteAsync(route, request, ct).ConfigureAwait(false);
            return WebApiBodyCodec.DecodeBody<TResponse>(
                payload,
                responseContext == null ? m_messageContext : responseContext(m_messageContext),
                s_clientDecoderOptions);
        }

        /// <summary>
        /// Trim-unsafe core used by both InvokeAsync{,} and InvokeRouteAsync.
        /// Suppressed: the generic InvokeAsync{,} is trim-safe because TResponse
        /// is statically rooted by the caller. The InvokeRouteAsync entry point
        /// forwards the RequiresUnreferencedCode warning to its own callers.
        /// </summary>
        /// <param name="route"></param>
        /// <param name="request"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="request"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
            "Trimming",
            "IL2026:RequiresUnreferencedCode",
            Justification = "Generic InvokeAsync<,> roots TResponse statically; non-generic " +
                "InvokeRouteAsync propagates the RequiresUnreferencedCode attribute to its callers.")]
        private async ValueTask<IServiceResponse> InvokeRouteUnsafeAsync(
            WebApiServiceRoute route,
            IServiceRequest request,
            CancellationToken ct)
        {
            byte[] payload = await SendRouteAsync(route, request, ct).ConfigureAwait(false);
            return (IServiceResponse)WebApiBodyCodec.DecodeBody(
                route.ResponseType, payload, m_messageContext, s_clientDecoderOptions);
        }

        private async ValueTask<byte[]> SendRouteAsync(
            WebApiServiceRoute route,
            IServiceRequest request,
            CancellationToken ct)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (!route.RequestType.IsInstanceOfType(request))
            {
                throw new ArgumentException(
                    $"Request of type '{request.GetType().FullName}' does not match the " +
                    $"route's RequestType '{route.RequestType.FullName}'.",
                    nameof(request));
            }
            ThrowIfDisposed();

            // The caller may set BaseAddress after construction (or not at
            // all), so check the address this request is actually sent to.
            if (m_authorization != null)
            {
                Uri? effectiveBase = m_baseAddress ?? m_httpClient.BaseAddress;
                if (effectiveBase == null)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityChecksFailed,
                        "Web API credentials require an https:// base address.");
                }
                ThrowIfCredentialsOverPlainHttp(effectiveBase, m_options);
            }

            byte[] body = WebApiBodyCodec.EncodeBody(
                request,
                m_messageContext,
                WebApiMediaType.ToEncoderOptions(m_options.Encoding));

            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = m_contentTypeHeader;

            using var requestMessage = new HttpRequestMessage(
                HttpMethod.Post,
                m_baseAddress != null
                    ? new Uri(m_baseAddress, route.Path)
                    : new Uri(route.Path, UriKind.Relative))
            {
                Content = content
            };

            if (!m_configureHttpClient)
            {
                // The client is shared, so the per-client defaults were not
                // applied in the constructor. Carry them on the request.
                if (m_authorization != null)
                {
                    requestMessage.Headers.Authorization = m_authorization;
                }
                requestMessage.Headers.Accept.Add(m_acceptHeader);
                if (m_options.AcceptCompressedResponses)
                {
                    requestMessage.Headers.AcceptEncoding.Add(s_gzipEncoding);
                }
            }

            TimeSpan requestTimeout = m_httpClient.Timeout;
            if (m_options.RequestTimeout is TimeSpan configuredTimeout &&
                (requestTimeout == Timeout.InfiniteTimeSpan ||
                    (configuredTimeout != Timeout.InfiniteTimeSpan && configuredTimeout < requestTimeout)))
            {
                requestTimeout = configuredTimeout;
            }
            using CancellationTokenSource timeout = TimeProvider.System.CreateCancellationTokenSource(requestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

            // HTTP failures surface as a ServiceResultException with a
            // StatusCode, like in the transport channels. A cancellation the
            // caller requested stays an OperationCanceledException.
            try
            {
                using HttpResponseMessage response = await m_httpClient
                    .SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                    .ConfigureAwait(false);

                // Translate throttling (HTTP 429/503, e.g. a rate limiter gate) into
                // BadServerTooBusy with the Retry-After hint, like HttpsTransportChannel.
                if ((int)response.StatusCode == 429 ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    throw HttpsTransportChannel.CreateServerTooBusyException(response);
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw WebApiHttpErrors.FromResponse(
                        response,
                        route.Path,
                        credentialsSent: m_authorization != null ||
                            m_httpClient.DefaultRequestHeaders.Authorization != null);
                }

                // A gzip body (Part 6 §7.4.5) is inflated by the reader
                // within the MaxMessageSize budget.
                return await HttpResponseBodyReader.ReadAsync(
                    response.Content, m_messageContext.MaxMessageSize, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw WebApiHttpErrors.FromTimeout(ex, route.Path, requestTimeout);
            }
            catch (HttpRequestException ex)
            {
                throw WebApiHttpErrors.FromRequestFailure(ex, route.Path);
            }
        }

        /// <summary>
        /// Decoder options applied to every inbound response. Clients
        /// typically don't know all server namespace URIs up front, so
        /// UpdateNamespaceTable=true lets the codec append unknown URIs
        /// to the message context's NamespaceTable on the fly (otherwise
        /// NodeIds whose namespace URI isn't already registered would
        /// decode as NodeId.Null).
        /// </summary>
        private static readonly JsonDecoderOptions s_clientDecoderOptions = new()
        {
            UpdateNamespaceTable = true
        };

        /// <inheritdoc/>
        public ValueTask<ReadResponse> ReadAsync(
            ReadRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<ReadRequest, ReadResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<WriteResponse> WriteAsync(
            WriteRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<WriteRequest, WriteResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<HistoryReadResponse> HistoryReadAsync(
            HistoryReadRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<HistoryReadRequest, HistoryReadResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<HistoryUpdateResponse> HistoryUpdateAsync(
            HistoryUpdateRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<HistoryUpdateRequest, HistoryUpdateResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<CallResponse> CallAsync(
            CallRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<CallRequest, CallResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<BrowseResponse> BrowseAsync(
            BrowseRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<BrowseRequest, BrowseResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<BrowseNextResponse> BrowseNextAsync(
            BrowseNextRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<BrowseNextRequest, BrowseNextResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<TranslateBrowsePathsToNodeIdsResponse> TranslateBrowsePathsToNodeIdsAsync(
            TranslateBrowsePathsToNodeIdsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<TranslateBrowsePathsToNodeIdsRequest, TranslateBrowsePathsToNodeIdsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<RegisterNodesResponse> RegisterNodesAsync(
            RegisterNodesRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<RegisterNodesRequest, RegisterNodesResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<UnregisterNodesResponse> UnregisterNodesAsync(
            UnregisterNodesRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<UnregisterNodesRequest, UnregisterNodesResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<FindServersResponse> FindServersAsync(
            FindServersRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<FindServersRequest, FindServersResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<GetEndpointsResponse> GetEndpointsAsync(
            GetEndpointsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<GetEndpointsRequest, GetEndpointsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<CreateSessionResponse> CreateSessionAsync(
            CreateSessionRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<CreateSessionRequest, CreateSessionResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<ActivateSessionResponse> ActivateSessionAsync(
            ActivateSessionRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<ActivateSessionRequest, ActivateSessionResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<CloseSessionResponse> CloseSessionAsync(
            CloseSessionRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<CloseSessionRequest, CloseSessionResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<CancelResponse> CancelAsync(
            CancelRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<CancelRequest, CancelResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            CreateMonitoredItemsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<CreateMonitoredItemsRequest, CreateMonitoredItemsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(
            ModifyMonitoredItemsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<ModifyMonitoredItemsRequest, ModifyMonitoredItemsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<SetMonitoringModeResponse> SetMonitoringModeAsync(
            SetMonitoringModeRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<SetMonitoringModeRequest, SetMonitoringModeResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<SetTriggeringResponse> SetTriggeringAsync(
            SetTriggeringRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<SetTriggeringRequest, SetTriggeringResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(
            DeleteMonitoredItemsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<DeleteMonitoredItemsRequest, DeleteMonitoredItemsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<CreateSubscriptionResponse> CreateSubscriptionAsync(
            CreateSubscriptionRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<CreateSubscriptionRequest, CreateSubscriptionResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<ModifySubscriptionResponse> ModifySubscriptionAsync(
            ModifySubscriptionRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<ModifySubscriptionRequest, ModifySubscriptionResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<SetPublishingModeResponse> SetPublishingModeAsync(
            SetPublishingModeRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<SetPublishingModeRequest, SetPublishingModeResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<PublishResponse> PublishAsync(
            PublishRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<PublishRequest, PublishResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<RepublishResponse> RepublishAsync(
            RepublishRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<RepublishRequest, RepublishResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<TransferSubscriptionsResponse> TransferSubscriptionsAsync(
            TransferSubscriptionsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<TransferSubscriptionsRequest, TransferSubscriptionsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(
            DeleteSubscriptionsRequest request,
            CancellationToken ct = default)
        {
            return InvokeAsync<DeleteSubscriptionsRequest, DeleteSubscriptionsResponse>(request, ct);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            if (m_ownsHttpClient)
            {
                m_httpClient.Dispose();
            }
        }

        private void ThrowIfDisposed()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(WebApiClient));
            }
        }

        /// <summary>
        /// Minimal <see cref="ITelemetryContext"/> for the client-side
        /// codec when callers don't supply one. Avoids forcing a
        /// dependency on the host's telemetry infrastructure.
        /// </summary>
        private sealed class ClientTelemetryContext : TelemetryContextBase
        {
            public ClientTelemetryContext()
                : base(NullLoggerFactory.Instance)
            {
            }
        }
    }
}
