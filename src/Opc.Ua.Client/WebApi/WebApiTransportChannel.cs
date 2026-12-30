// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client.WebApi
{
    /// <summary>
    /// Adapter that surfaces the HTTPS Web API binding
    /// (OPC UA Part 6 §G.3 "OpenAPI Mapping") through the standard
    /// <see cref="ITransportChannel"/> contract so the existing
    /// <c>Session</c> / <c>ManagedSession</c> / V2 subscription engine
    /// dispatch through Web API endpoints unchanged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SendRequestAsync(IServiceRequest, CancellationToken)"/>
    /// dispatches on the runtime CLR type of the request:
    /// <see cref="WebApiServiceRoutes.TryGetByRequestType"/> resolves
    /// the HTTP path + response type, the body is encoded with
    /// <see cref="WebApiBodyCodec"/>, POSTed via the inner
    /// <see cref="WebApiClient"/>, and the response is decoded via
    /// the statically paired <c>WebApiBodyCodec.DecodeBody&lt;TResponse&gt;</c> overload.
    /// </para>
    /// <para>
    /// The channel is stateless on the OPC UA layer: there is no secure
    /// channel handshake (TLS handles transport security), no channel
    /// token, no reverse connect.
    /// <see cref="ReconnectAsync(ITransportWaitingConnection?, CancellationToken)"/>
    /// is a no-op because <see cref="HttpClient"/> reconnects underneath
    /// transparently. Session-layer authentication
    /// (<c>AuthenticationToken</c> on the request header) is set by
    /// <see cref="Session"/> the same way it is for any other channel.
    /// </para>
    /// <para>
    /// Web API transport authentication (Bearer / Basic / mTLS) is
    /// configured on the supplied <see cref="WebApiClientOptions"/>
    /// or auto-derived from
    /// <see cref="TransportChannelSettings.ClientCertificate"/> when
    /// the channel is opened.
    /// </para>
    /// </remarks>
    public sealed class WebApiTransportChannel : ITransportChannel, ISecureChannel, IResponsePolicyChannel
    {
        private readonly ITelemetryContext m_telemetry;
        private readonly ILogger m_logger;
        private readonly WebApiClientOptions m_userOptions;
        private readonly IOpcUaHttpClientFactory? m_httpClientFactory;
        private readonly TimeProvider m_timeProvider;
        private WebApiClient? m_client;
        private TransportChannelSettings? m_settings;
        private ChannelQuotas? m_quotas;
        private Uri? m_url;
        private bool m_disposed;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="telemetry">
        /// Telemetry context propagated into the channel's
        /// <see cref="MessageContext"/>.
        /// </param>
        /// <param name="options">
        /// Default Web API client options applied to the inner
        /// <see cref="WebApiClient"/>. Encoding, auth tokens, request
        /// timeout, and <see cref="HttpMessageHandler"/> are taken from
        /// here. May be <c>null</c> to accept defaults.
        /// </param>
        /// <param name="httpClientFactory">
        /// Optional OPC UA HTTP client factory used when the supplied
        /// <see cref="WebApiClientOptions"/> does not carry an explicit
        /// <see cref="HttpMessageHandler"/>.
        /// </param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> reserved for future use
        /// (timeout scheduling, retry pacing). Defaults to
        /// <see cref="TimeProvider.System"/>.
        /// </param>
        public WebApiTransportChannel(
            ITelemetryContext telemetry,
            WebApiClientOptions? options = null,
            IOpcUaHttpClientFactory? httpClientFactory = null,
            TimeProvider? timeProvider = null)
        {
            m_telemetry = telemetry
                ?? throw new ArgumentNullException(nameof(telemetry));
            m_logger = m_telemetry.CreateLogger<WebApiTransportChannel>();
            m_userOptions = options ?? new WebApiClientOptions();
            m_httpClientFactory = httpClientFactory;
            m_timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <inheritdoc/>
        public string UriScheme => Utils.UriSchemeOpcHttpsWebApi;

        /// <inheritdoc/>
        public TransportChannelFeatures SupportedFeatures => TransportChannelFeatures.None;

        /// <inheritdoc/>
        public EndpointDescription EndpointDescription
            => m_settings?.Description ?? throw BadNotConnected();

        /// <inheritdoc/>
        public EndpointConfiguration EndpointConfiguration
            => m_settings?.Configuration ?? throw BadNotConnected();

        /// <inheritdoc/>
        public IServiceMessageContext MessageContext
            => m_quotas?.MessageContext ?? throw BadNotConnected();

        /// <inheritdoc/>
        public ChannelToken CurrentToken => new();

        /// <inheritdoc/>
        public byte[] ChannelThumbprint => [];

        /// <inheritdoc/>
        public byte[] ClientChannelCertificate { get; } = [];

        /// <inheritdoc/>
        public byte[] ServerChannelCertificate { get; } = [];

        /// <inheritdoc/>
        public event ChannelTokenActivatedEventHandler OnTokenActivated
        {
            add { }
            remove { }
        }

        /// <inheritdoc/>
        public int OperationTimeout { get; set; }

        /// <inheritdoc/>
        public async ValueTask OpenAsync(
            Uri url,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            if (url == null)
            {
                throw new ArgumentNullException(nameof(url));
            }

            ThrowIfDisposed();

            m_url = NormalizeUrl(url);
            m_settings = settings ?? throw new ArgumentNullException(nameof(settings));
            OperationTimeout = settings.Configuration?.OperationTimeout ?? 60000;

            m_quotas = new ChannelQuotas(new ServiceMessageContext(m_telemetry, settings.Factory!)
            {
                JsonEncodingProfile = WebApiMediaType.ToEncoderOptions(m_userOptions.Encoding),
                MaxArrayLength = settings.Configuration!.MaxArrayLength,
                MaxByteStringLength = settings.Configuration.MaxByteStringLength,
                MaxMessageSize = settings.Configuration.MaxMessageSize,
                MaxStringLength = settings.Configuration.MaxStringLength,
                MaxEncodingNestingLevels = settings.Configuration.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = settings.Configuration.MaxDecoderRecoveries,
                NamespaceUris = settings.NamespaceUris!,
                ServerUris = settings.ServerUris ?? new StringTable()
            })
            {
                MaxBufferSize = settings.Configuration.MaxBufferSize,
                MaxMessageSize = settings.Configuration.MaxMessageSize,
                ChannelLifetime = settings.Configuration.ChannelLifetime,
                SecurityTokenLifetime = settings.Configuration.SecurityTokenLifetime,
                CertificateValidator = settings.CertificateValidator,
                SecurityPolicyRegistry = settings.SecurityPolicyRegistry
            };

            WebApiClientOptions clientOptions = BuildClientOptions(settings);
            m_client = CreateClient(m_url, clientOptions, settings);

            // The Web API binding is selected by transport profile URI on a
            // caller-supplied EndpointDescription that typically lacks
            // ServerCertificate, ApplicationUri, and UserIdentityTokens
            // (the caller knows the URL but not the server's certificate /
            // identity model). Standard Session.OpenAsync needs the server
            // certificate to encrypt non-anonymous user tokens
            // (e.g. UserName under Basic256Sha256). Issue a sessionless
            // GetEndpoints over the freshly-opened Web API channel so we
            // can hydrate those fields from the matching SM=None
            // server-side description before Session.OpenAsync runs.
            await HydrateEndpointFromServerAsync(settings, ct).ConfigureAwait(false);
        }

        private async Task HydrateEndpointFromServerAsync(
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            if (settings.Description == null || m_client == null || m_url == null)
            {
                return;
            }
            // Skip when the caller already supplied the cert (e.g. when the
            // standard discovery-then-open path was used and updated the
            // description from a prior GetEndpoints).
            if (settings.Description.ServerCertificate.Length > 0)
            {
                return;
            }

            var request = new GetEndpointsRequest
            {
                RequestHeader = new RequestHeader
                {
                    Timestamp = m_timeProvider.GetUtcNow().UtcDateTime,
                    RequestHandle = 1,
                    TimeoutHint = (uint)OperationTimeout
                },
                EndpointUrl = settings.Description.EndpointUrl,
                LocaleIds = default,
                ProfileUris = default
            };

            // The HttpClient timeout is infinite because OperationTimeout
            // governs each request, so bound this call by OperationTimeout
            // too - otherwise a server that accepts TLS but never answers
            // hangs OpenAsync forever.
            int operationTimeout = OperationTimeout;
            using CancellationTokenSource? timeoutCts = operationTimeout > 0
                ? m_timeProvider.CreateCancellationTokenSource(
                    TimeSpan.FromMilliseconds(operationTimeout))
                : null;
            using CancellationTokenSource? linkedCts = timeoutCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token)
                : null;

            GetEndpointsResponse response;
            try
            {
                response = await m_client
                    .GetEndpointsAsync(request, linkedCts?.Token ?? ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The caller cancelled the open - do not report success.
                throw;
            }
            catch
            {
                // Best-effort: if the server doesn't respond to sessionless
                // GetEndpoints over Web API, leave the description as-is.
                // Session.OpenAsync will still fail later if non-anonymous
                // user tokens require encryption, but at least the channel
                // is open and Anonymous + sessionless flows work.
                return;
            }

            EndpointDescription? match = SelectMatchingEndpoint(
                response.Endpoints,
                settings.Description);
            if (match == null)
            {
                return;
            }
            // In-place update on the shared EndpointDescription so the
            // Session sees the populated cert / app description / tokens.
            settings.Description.ServerCertificate = match.ServerCertificate;
            if (match.Server != null)
            {
                settings.Description.Server = match.Server;
            }
            if (match.UserIdentityTokens.Count > 0)
            {
                settings.Description.UserIdentityTokens = match.UserIdentityTokens;
            }
        }

        private static EndpointDescription? SelectMatchingEndpoint(
            ArrayOf<EndpointDescription> endpoints,
            EndpointDescription expected)
        {
            // First pass: exact transport profile match (when the server
            // explicitly advertises the OpenAPI endpoint).
            EndpointDescription? webApiMatch = null;
            EndpointDescription? smNoneMatch = null;
            for (int i = 0; i < endpoints.Count; i++)
            {
                EndpointDescription candidate = endpoints[i];
                if (candidate.SecurityMode != MessageSecurityMode.None)
                {
                    continue;
                }
                if (Profiles.IsHttpsOpenApi(candidate.TransportProfileUri))
                {
                    webApiMatch = candidate;
                    break;
                }
                smNoneMatch ??= candidate;
            }
            // If the server doesn't advertise the OpenAPI profile,
            // fall back to any SM=None endpoint — that's the same TLS
            // endpoint we're talking to, just under a different OPC
            // UA transport profile, so its ServerCertificate / Server
            // / UserIdentityTokens are applicable.
            return webApiMatch ?? smNoneMatch;
        }

        /// <inheritdoc/>
        public ValueTask OpenAsync(
            ITransportWaitingConnection connection,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            if (connection == null)
            {
                throw new ArgumentNullException(nameof(connection));
            }
            return OpenAsync(connection.EndpointUrl, settings, ct);
        }

        /// <inheritdoc/>
        public ValueTask CloseAsync(CancellationToken ct)
        {
            if (m_disposed)
            {
                return default;
            }

            m_client?.Dispose();
            m_client = null;
            return default;
        }

        /// <inheritdoc/>
        public ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection = null,
            CancellationToken ct = default)
        {
            // HTTPS is connectionless from the OPC UA layer perspective —
            // HttpClient transparently reopens TCP/TLS as needed, so the
            // channel does not have to do anything here. Re-bind the URL
            // when a new waiting connection is supplied.
            if (connection != null)
            {
                m_url = NormalizeUrl(connection.EndpointUrl);
                if (m_client != null && m_url != null)
                {
                    m_client.Dispose();
                    WebApiClientOptions clientOptions = BuildClientOptions(m_settings!);
                    m_client = CreateClient(m_url, clientOptions, m_settings!);
                }
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            CancellationToken ct = default)
        {
            return SendRequestCoreAsync(request, null, ct);
        }

        /// <inheritdoc/>
        ValueTask<IServiceResponse> IResponsePolicyChannel.SendRequestAsync(
            IServiceRequest request,
            IResponseContextFactory responseContextFactory,
            CancellationToken ct)
        {
            return SendRequestCoreAsync(request, responseContextFactory, ct);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            m_client?.Dispose();
            m_client = null;
            m_settings?.ServerCertificate?.Dispose();
            m_settings?.ClientCertificate?.Dispose();
            m_settings?.ClientCertificateChain?.Dispose();
        }

        private static StatusCode MapRequestFailure(HttpRequestException exception)
        {
            // Throttling (HTTP 429/503) never gets here: WebApiClient already
            // turned it into BadServerTooBusy before EnsureSuccessStatusCode.
            return HttpsTransportChannel.MapRequestFailure(exception);
        }

        private static ValueTask<IServiceResponse> DispatchAsync(
            WebApiClient client,
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            // Keep each concrete decoder visible to the trimmer.
            return request switch
            {
                ReadRequest => InvokeAsync<ReadRequest, ReadResponse>(),
                WriteRequest => InvokeAsync<WriteRequest, WriteResponse>(),
                HistoryReadRequest => InvokeAsync<HistoryReadRequest, HistoryReadResponse>(),
                HistoryUpdateRequest => InvokeAsync<HistoryUpdateRequest, HistoryUpdateResponse>(),
                CallRequest => InvokeAsync<CallRequest, CallResponse>(),
                BrowseRequest => InvokeAsync<BrowseRequest, BrowseResponse>(),
                BrowseNextRequest => InvokeAsync<BrowseNextRequest, BrowseNextResponse>(),
                TranslateBrowsePathsToNodeIdsRequest =>
                    InvokeAsync<TranslateBrowsePathsToNodeIdsRequest, TranslateBrowsePathsToNodeIdsResponse>(),
                RegisterNodesRequest => InvokeAsync<RegisterNodesRequest, RegisterNodesResponse>(),
                UnregisterNodesRequest => InvokeAsync<UnregisterNodesRequest, UnregisterNodesResponse>(),
                FindServersRequest => InvokeAsync<FindServersRequest, FindServersResponse>(),
                GetEndpointsRequest => InvokeAsync<GetEndpointsRequest, GetEndpointsResponse>(),
                CreateSessionRequest => InvokeAsync<CreateSessionRequest, CreateSessionResponse>(),
                ActivateSessionRequest => InvokeAsync<ActivateSessionRequest, ActivateSessionResponse>(),
                CloseSessionRequest => InvokeAsync<CloseSessionRequest, CloseSessionResponse>(),
                CancelRequest => InvokeAsync<CancelRequest, CancelResponse>(),
                CreateMonitoredItemsRequest => InvokeAsync<CreateMonitoredItemsRequest, CreateMonitoredItemsResponse>(),
                ModifyMonitoredItemsRequest => InvokeAsync<ModifyMonitoredItemsRequest, ModifyMonitoredItemsResponse>(),
                SetMonitoringModeRequest => InvokeAsync<SetMonitoringModeRequest, SetMonitoringModeResponse>(),
                SetTriggeringRequest => InvokeAsync<SetTriggeringRequest, SetTriggeringResponse>(),
                DeleteMonitoredItemsRequest => InvokeAsync<DeleteMonitoredItemsRequest, DeleteMonitoredItemsResponse>(),
                CreateSubscriptionRequest => InvokeAsync<CreateSubscriptionRequest, CreateSubscriptionResponse>(),
                ModifySubscriptionRequest => InvokeAsync<ModifySubscriptionRequest, ModifySubscriptionResponse>(),
                SetPublishingModeRequest => InvokeAsync<SetPublishingModeRequest, SetPublishingModeResponse>(),
                PublishRequest => InvokeAsync<PublishRequest, PublishResponse>(),
                RepublishRequest => InvokeAsync<RepublishRequest, RepublishResponse>(),
                TransferSubscriptionsRequest =>
                    InvokeAsync<TransferSubscriptionsRequest, TransferSubscriptionsResponse>(),
                DeleteSubscriptionsRequest => InvokeAsync<DeleteSubscriptionsRequest, DeleteSubscriptionsResponse>(),
                _ => throw ServiceResultException.Create(
                    StatusCodes.BadServiceUnsupported,
                    "No Web API route registered for request type '{0}'.",
                    request.GetType().FullName ?? request.GetType().Name)
            };

            ValueTask<IServiceResponse> InvokeAsync<TRequest, TResponse>()
                where TRequest : IServiceRequest
                where TResponse : IServiceResponse, new()
            {
                return client.InvokeServiceAsync<TRequest, TResponse>((TRequest)request, responseContextFactory, ct);
            }
        }

        private async ValueTask<IServiceResponse> SendRequestCoreAsync(
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            ThrowIfDisposed();
            WebApiClient client = m_client ?? throw BadNotConnected();

            // Apply the OperationTimeout like every other channel does and map
            // HTTP transport failures onto ServiceResultExceptions (mirrors
            // HttpsTransportChannel): the session keep-alive, the managed
            // channel lease and the publish worker only recognise those.
            int operationTimeout = OperationTimeout;
            using CancellationTokenSource? timeoutCts = operationTimeout > 0
                ? m_timeProvider.CreateCancellationTokenSource(
                    TimeSpan.FromMilliseconds(operationTimeout))
                : null;
            using CancellationTokenSource? linkedCts = timeoutCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token)
                : null;
            try
            {
                return await DispatchAsync(client, request, responseContextFactory, linkedCts?.Token ?? ct)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException hre)
            {
                m_logger.WebApiRequestFailed(hre, nameof(WebApiTransportChannel));
                throw ServiceResultException.Create(
                    MapRequestFailure(hre),
                    hre,
                    "Error sending Web API request: {0}",
                    hre.InnerException?.Message ?? hre.Message);
            }
            catch (OperationCanceledException oce) when (!ct.IsCancellationRequested)
            {
                // Either the OperationTimeout or the HttpClient/RequestTimeout
                // fired - the caller did not cancel.
                m_logger.WebApiRequestTimedOut(oce, nameof(WebApiTransportChannel), operationTimeout);
                throw ServiceResultException.Create(
                    StatusCodes.BadRequestTimeout,
                    "Web API request timed out (OperationTimeout {0} ms).",
                    operationTimeout);
            }
            catch (IOException ioe)
            {
                m_logger.WebApiRequestFailed(ioe, nameof(WebApiTransportChannel));
                throw ServiceResultException.Create(
                    StatusCodes.BadNotConnected,
                    ioe,
                    "Error reading Web API response: {0}",
                    ioe.Message);
            }
        }

        private WebApiClientOptions BuildClientOptions(TransportChannelSettings settings)
        {
            // Compose: caller-supplied defaults + auto-derived TLS handler
            // (server-cert validation when CertificateValidator is set, plus
            // mutual TLS when ClientCertificate is set). The caller can
            // opt out entirely by supplying a custom HttpMessageHandler.
            HttpMessageHandler? handler = m_userOptions.HttpMessageHandler;
            bool disposeHandler = m_userOptions.DisposeHandler;
            if (handler == null &&
                (settings.ClientCertificate != null || settings.CertificateValidator != null))
            {
                handler = CreateTlsHandler(settings);
                disposeHandler = true;
            }

            return new WebApiClientOptions
            {
                Encoding = m_quotas?.MessageContext is ServiceMessageContext { JsonEncodingProfile: { } profile }
                    ? profile == JsonEncoderOptions.Verbose ? WebApiEncoding.Verbose : WebApiEncoding.Compact
                    : m_userOptions.Encoding,
                MessageContext = m_quotas?.MessageContext ?? m_userOptions.MessageContext,
                HttpMessageHandler = handler,
                DisposeHandler = disposeHandler,
                BearerToken = m_userOptions.BearerToken,
                BasicCredentials = m_userOptions.BasicCredentials,
                // Without an explicit RequestTimeout the channel's own
                // OperationTimeout governs each request; the HttpClient's
                // 100 s default would otherwise cut long-poll Publish short.
                RequestTimeout = m_userOptions.RequestTimeout ??
                    (OperationTimeout > 0 ? Timeout.InfiniteTimeSpan : null),
                AcceptCompressedResponses = m_userOptions.AcceptCompressedResponses
            };
        }

        private WebApiClient CreateClient(
            Uri baseAddress,
            WebApiClientOptions options,
            TransportChannelSettings settings)
        {
            if (CanUseHttpClientFactory(options, settings))
            {
                string clientName = ReferenceEquals(m_httpClientFactory, DefaultOpcUaHttpClientFactory.Shared)
                    ? baseAddress.AbsoluteUri
                    : OpcUaHttpClientDefaults.ClientName;
                HttpClient httpClient = m_httpClientFactory!.CreateClient(clientName);
                // Do not write onto the factory's client: it is pooled and
                // shared, and BaseAddress/Timeout/DefaultRequestHeaders all
                // throw once it has sent its first request. The client applies
                // the base address per request instead.
                return new WebApiClient(httpClient, NormalizeHttpUrl(baseAddress), options);
            }

            try
            {
                return WebApiClient.Create(baseAddress, options);
            }
            catch
            {
                if (!ReferenceEquals(options.HttpMessageHandler, m_userOptions.HttpMessageHandler))
                {
                    options.HttpMessageHandler?.Dispose();
                }
                throw;
            }
        }

        private bool CanUseHttpClientFactory(
            WebApiClientOptions options,
            TransportChannelSettings settings)
        {
            if (m_httpClientFactory == null || options.HttpMessageHandler != null)
            {
                return false;
            }

            if (settings.ClientCertificate != null || settings.CertificateValidator != null)
            {
                m_logger.ChannelTypeBypassingIOpcUaHttpClientFactoryOPCUACertificateValidator(
                    nameof(WebApiTransportChannel));
                return false;
            }

            return true;
        }

        private static Uri NormalizeHttpUrl(Uri url)
        {
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcHttpsWebApi, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(url.Scheme, Utils.UriSchemeOpcHttps, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeHttps };
                return builder.Uri;
            }

            return url;
        }

        /// <summary>
        /// Creates the handler for the TLS connections. Disposing it also
        /// disposes its copy of the client certificate.
        /// </summary>
        internal HttpMessageHandler CreateTlsHandler(TransportChannelSettings settings)
        {
            X509Certificate2? clientCertificate = settings.ClientCertificate?.AsX509Certificate2();
            if (clientCertificate == null)
            {
                return CreateTlsHandler(settings, null);
            }
            var handler = new ClientCertificateHandler(clientCertificate);
            try
            {
                handler.InnerHandler = CreateTlsHandler(settings, clientCertificate);
                return handler;
            }
            catch
            {
                handler.Dispose();
                throw;
            }
        }

#pragma warning disable CA1859 // the handler type depends on the target framework
        private HttpMessageHandler CreateTlsHandler(
            TransportChannelSettings settings,
            X509Certificate2? clientCertificate)
#pragma warning restore CA1859
        {
#if NET
            if (settings.CertificateValidator != null)
            {
                return OfflineTls.CreateHttpHandler(
                    (_, certificate, chain, errors) => ValidateServerCertificate(
                        null, certificate as X509Certificate2, chain, errors),
                    clientCertificate);
            }
#endif
            var handler = new HttpClientHandler
            {
                ClientCertificateOptions = ClientCertificateOption.Manual,
                AllowAutoRedirect = false
            };

            if (clientCertificate != null)
            {
                handler.ClientCertificates.Add(clientCertificate);
            }

            // Install a server-cert validation callback so the OPC UA
            // CertificateValidator (TrustedPeers store, application-URI
            // rule, rejected list) is consulted. Mirrors
            // HttpsTransportChannel.ServerCertificateCustomValidationCallback.
            // Without this, the WebApi client only ran the default TLS
            // chain checks — OPC UA-specific trust state was bypassed.
            if (settings.CertificateValidator != null)
            {
                handler.ServerCertificateCustomValidationCallback = ValidateServerCertificate;
            }

            return handler;
        }

        private bool ValidateServerCertificate(
            HttpRequestMessage? request,
            X509Certificate2? certificate,
            X509Chain? chain,
            SslPolicyErrors sslPolicyErrors)
        {
            try
            {
                if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadCertificateHostNameInvalid,
                        "The TLS certificate host name does not match the endpoint.");
                }
                using CertificateCollection validationCollection = CertificateValidationHelpers
                    .BuildValidationCertificateCollection(certificate, chain);
                ICertificateValidatorEx? validator = m_quotas?.CertificateValidator;
                if (validator != null)
                {
                    // CA2025: task awaited via GetAwaiter().GetResult(); the
                    // disposable's using scope extends past the await. Mirrors
                    // HttpsTransportChannel.
#pragma warning disable CA2025
                    CertificateValidationResult validationResult = validator
                        .ValidateAsync(validationCollection, ct: default)
                        .GetAwaiter()
                        .GetResult();
#pragma warning restore CA2025
                    if (!validationResult.IsValid)
                    {
                        // Log a stable, non-tainted message and return false
                        // directly. Do NOT propagate validationResult.StatusCode
                        // into a thrown exception that the outer catch will
                        // log — CodeQL (CS346 "Clear text storage of sensitive
                        // information") tracks the StatusCode field as
                        // certificate-derived data and would flag the log
                        // entry. Mirrors WebApiWssTransportChannel.
                        m_logger.ChannelTypeOPCUACertificateValidatorRejected(nameof(WebApiTransportChannel));
                        return false;
                    }
                    return true;
                }

                if (sslPolicyErrors != SslPolicyErrors.None)
                {
                    m_logger.ChannelTypeNoCertificateValidatorConfiguredTLS(
                        nameof(WebApiTransportChannel),
                        sslPolicyErrors);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                m_logger.ChannelTypeFailedValidateServerCertificate(
                    ex,
                    nameof(WebApiTransportChannel));
                return false;
            }
        }

        private static Uri NormalizeUrl(Uri url)
        {
            // The synthetic registry-key scheme "opc.https+webapi" must
            // become an addressable "https://..." URL before being passed
            // to HttpClient.
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcHttpsWebApi, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeHttps };
                return builder.Uri;
            }
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcHttps, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeHttps };
                return builder.Uri;
            }
            return url;
        }

        /// <summary>
        /// Disposes the client certificate after the handler that uses it.
        /// </summary>
        internal sealed class ClientCertificateHandler : DelegatingHandler
        {
            public ClientCertificateHandler(X509Certificate2 certificate)
            {
                Certificate = certificate;
            }

            public X509Certificate2 Certificate { get; }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing)
                {
                    Certificate.Dispose();
                }
            }
        }

        private void ThrowIfDisposed()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(WebApiTransportChannel));
            }
        }

        private static ServiceResultException BadNotConnected()
        {
            return ServiceResultException.Create(
                StatusCodes.BadNotConnected,
                "The Web API channel is not open.");
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="WebApiTransportChannel"/>.
    /// </summary>
    internal static partial class WebApiTransportChannelLog
    {
        [LoggerMessage(EventId = ClientEventIds.WebApiTransportChannel + 0, Level = LogLevel.Warning,
            Message = "{ChannelType}: Bypassing IOpcUaHttpClientFactory because an OPC UA CertificateValidator or" +
                " client certificate is configured; using a direct HttpClient so OPC UA TLS validation and" +
                " mTLS are applied.")]
        public static partial void ChannelTypeBypassingIOpcUaHttpClientFactoryOPCUACertificateValidator(
            this ILogger logger,
            string channelType);

        [LoggerMessage(EventId = ClientEventIds.WebApiTransportChannel + 1, Level = LogLevel.Warning,
            Message = "{ChannelType}: Web API request failed.")]
        public static partial void WebApiRequestFailed(
            this ILogger logger,
            Exception exception,
            string channelType);

        [LoggerMessage(EventId = ClientEventIds.WebApiTransportChannel + 2, Level = LogLevel.Warning,
            Message = "{ChannelType}: Web API request timed out (OperationTimeout {OperationTimeout} ms).")]
        public static partial void WebApiRequestTimedOut(
            this ILogger logger,
            Exception exception,
            string channelType,
            int operationTimeout);
    }
}
