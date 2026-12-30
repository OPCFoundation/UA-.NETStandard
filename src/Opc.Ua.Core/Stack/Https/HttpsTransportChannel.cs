// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Creates a new HttpsTransportChannel with ITransportChannel interface.
    /// </summary>
    public class HttpsTransportChannelFactory : ITransportChannelFactory
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="HttpsTransportChannelFactory"/> class.
        /// </summary>
        /// <param name="httpClientFactory">Optional HTTP client factory.</param>
        public HttpsTransportChannelFactory(IOpcUaHttpClientFactory? httpClientFactory = null)
        {
            m_httpClientFactory = httpClientFactory ?? DefaultOpcUaHttpClientFactory.Shared;
        }

        /// <summary>
        /// The protocol supported by the channel.
        /// </summary>
        public string UriScheme => Utils.UriSchemeHttps;

        /// <summary>
        /// The method creates a new instance of a Https transport channel
        /// </summary>
        /// <returns>The transport channel</returns>
        public ITransportChannel Create(ITelemetryContext telemetry)
        {
            return new HttpsTransportChannel(UriScheme, telemetry, httpClientFactory: m_httpClientFactory);
        }

        private readonly IOpcUaHttpClientFactory? m_httpClientFactory;
    }

    /// <summary>
    /// Creates a new HttpsTransportChannel with ITransportChannel interface.
    /// The uri scheme opc.https is used.
    /// </summary>
    public class OpcHttpsTransportChannelFactory : ITransportChannelFactory
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="OpcHttpsTransportChannelFactory"/> class.
        /// </summary>
        /// <param name="httpClientFactory">Optional HTTP client factory.</param>
        public OpcHttpsTransportChannelFactory(IOpcUaHttpClientFactory? httpClientFactory = null)
        {
            m_httpClientFactory = httpClientFactory ?? DefaultOpcUaHttpClientFactory.Shared;
        }

        /// <summary>
        /// The protocol supported by the channel.
        /// </summary>
        public string UriScheme => Utils.UriSchemeOpcHttps;

        /// <summary>
        /// The method creates a new instance of a Https transport channel
        /// </summary>
        /// <returns>The transport channel</returns>
        public ITransportChannel Create(ITelemetryContext telemetry)
        {
            return new HttpsTransportChannel(UriScheme, telemetry, httpClientFactory: m_httpClientFactory);
        }

        private readonly IOpcUaHttpClientFactory? m_httpClientFactory;
    }

    /// <summary>
    /// Wraps the HttpsTransportChannel and provides an ITransportChannel implementation.
    /// </summary>
    public class HttpsTransportChannel :
        ITransportChannel,
        ISecureChannel,
        IHttpsServerCertificateValidation,
        IResponsePolicyChannel,
        IServerAuthentication
    {
        /// <summary>
        /// limit the number of concurrent service requests on the server
        /// </summary>
        private const int kMaxConnectionsPerServer = 64;

        /// <summary>
        /// Create a transport channel based on the uri scheme.
        /// </summary>
        /// <param name="uriScheme">The uri scheme.</param>
        /// <param name="telemetry">The telemetry context.</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/>
        /// used for timeout scheduling. Defaults to
        /// <see cref="TimeProvider.System"/> when <c>null</c>.</param>
        /// <param name="httpClientFactory">Optional HTTP client factory.</param>
        public HttpsTransportChannel(
            string uriScheme,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider = null,
            IOpcUaHttpClientFactory? httpClientFactory = null)
        {
            UriScheme = uriScheme;
            m_telemetry = telemetry;
            m_logger = telemetry.CreateLogger<HttpsTransportChannel>();
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_httpClientFactory = httpClientFactory ?? DefaultOpcUaHttpClientFactory.Shared;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        public string UriScheme { get; }

        /// <inheritdoc/>
        public TransportChannelFeatures SupportedFeatures =>
            TransportChannelFeatures.None;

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
        public byte[] ClientChannelCertificate { get; private set; } = [];

        /// <inheritdoc/>
        public byte[] ServerChannelCertificate { get; private set; } = [];

        /// <inheritdoc/>
        public void RequireServerCertificateValidation(ByteString serverCertificate)
        {
            lock (m_certificatePolicyLock)
            {
                if (m_requestStarted || m_requireServerCertificateValidation)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        "The HTTPS certificate policy must be selected once, before the first request.");
                }
                if (m_disposed || m_client == null)
                {
                    throw BadNotConnected();
                }

                m_httpsServerCertificate = ByteString.From(serverCertificate.Span);
                m_requireServerCertificateValidation = true;
                if (m_disposeClient)
                {
                    m_client.Dispose();
                }
                m_client = null;
                m_client = CreateDirectHttpClient();
                m_disposeClient = true;
            }
        }

        /// <inheritdoc/>
        public event ChannelTokenActivatedEventHandler OnTokenActivated
        {
            add { }
            remove { }
        }

        /// <inheritdoc/>
        public int OperationTimeout { get; set; }

        /// <inheritdoc/>
        bool IServerAuthentication.AuthenticatesServer => !m_isCertificateCheckUnsupported;

        /// <inheritdoc/>
        public ValueTask OpenAsync(
            Uri url,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            SaveSettings(url, settings);
            CreateHttpClient();
            return default;
        }

        /// <inheritdoc/>
        public ValueTask OpenAsync(
            ITransportWaitingConnection connection,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            SaveSettings(connection.EndpointUrl, settings);
            CreateHttpClient();
            return default;
        }

        /// <inheritdoc/>
        public ValueTask CloseAsync(CancellationToken ct)
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(HttpsTransportChannel));
            }

            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.HttpsChannelLog0(nameof(HttpsTransportChannel), m_url);
            }

            if (m_disposeClient)
            {
                m_client?.Dispose();
            }
            m_client = null;
            m_disposeClient = false;

            return default;
        }

        /// <inheritdoc/>
        public ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection,
            CancellationToken ct)
        {
            throw ServiceResultException.Create(
                StatusCodes.BadNotSupported,
                "{ChannelType} does not support reconnect.",
                nameof(HttpsTransportChannel));
        }

        /// <inheritdoc/>
        public ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            CancellationToken ct)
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

        /// <summary>
        /// Builds a <c>BadServerTooBusy</c> exception from an HTTP 429/503
        /// response, carrying the standard HTTP <c>Retry-After</c> hint (when
        /// present) as a machine-readable token the adaptive reconnect policy can
        /// honor without requesting OPC UA diagnostics.
        /// </summary>
        /// <param name="response">
        /// The throttled HTTP response.
        /// </param>
        /// <returns>
        /// The exception to throw.
        /// </returns>
        internal static ServiceResultException CreateServerTooBusyException(
            HttpResponseMessage response)
        {
            TimeSpan? retryAfter = GetRetryAfter(response);
            if (retryAfter.HasValue)
            {
                long retryAfterMs = (long)Math.Ceiling(retryAfter.Value.TotalMilliseconds);
                return new ServiceResultException(
                    new ServiceResult(
                        null,
                        StatusCodes.BadServerTooBusy,
                        new LocalizedText(
                            Utils.Format(
                                "The server is too busy (HTTP {0}). Retry after {1} ms.",
                                (int)response.StatusCode,
                                retryAfterMs)),
                        Utils.Format("RetryAfterMs={0}", retryAfterMs)));
            }

            return ServiceResultException.Create(
                StatusCodes.BadServerTooBusy,
                "The server is too busy (HTTP {0}).",
                (int)response.StatusCode);
        }

        /// <summary>
        /// Reads the standard HTTP <c>Retry-After</c> header (delay seconds or an
        /// HTTP date) from a response, if present.
        /// </summary>
        /// <param name="response">
        /// The HTTP response.
        /// </param>
        /// <returns>
        /// The retry-after delay, or <c>null</c> when absent.
        /// </returns>
        internal static TimeSpan? GetRetryAfter(HttpResponseMessage response)
        {
            RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
            if (retryAfter == null)
            {
                return null;
            }

            if (retryAfter.Delta.HasValue)
            {
                return retryAfter.Delta.Value;
            }

            if (retryAfter.Date.HasValue)
            {
                TimeSpan delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
            }

            return null;
        }

        /// <summary>
        /// Override this method if you need to release resources.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing && !m_disposed)
            {
                m_disposed = true;
                if (m_disposeClient)
                {
                    m_client?.Dispose();
                }
                m_client = null;
                m_disposeClient = false;
                m_pinnedClientCertX509?.Dispose();
                m_pinnedClientCertX509 = null;
                m_pinnedClientCert?.Dispose();
                m_pinnedClientCert = null;
                m_settings?.ServerCertificate?.Dispose();
                m_settings?.ClientCertificate?.Dispose();
                m_settings?.ClientCertificateChain?.Dispose();
            }
        }

        /// <summary>
        /// Save the settings for a connection.
        /// </summary>
        /// <param name="url">The server url.</param>
        /// <param name="settings">The settings for the transport channel.</param>
        /// <exception cref="ObjectDisposedException"></exception>
        private void SaveSettings(Uri url, TransportChannelSettings settings)
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(HttpsTransportChannel));
            }
            if (!url.IsAbsoluteUri ||
                (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Utils.UriSchemeOpcHttps) ||
                (!string.IsNullOrEmpty(settings.Description?.TransportProfileUri) &&
                    settings.Description.TransportProfileUri != Profiles.HttpsBinaryTransport &&
                    settings.Description.TransportProfileUri != Profiles.HttpsJsonTransport))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityPolicyRejected,
                    "The HTTPS transport requires an absolute HTTPS endpoint and a compatible transport profile.");
            }
            m_url = new Uri(url.ToString());
            // remove the opc. prefix, the https client can not handle it
            if (m_url.Scheme == Utils.UriSchemeOpcHttps)
            {
                m_url = new Uri(url.ToString()[4..]);
            }
            m_settings = settings;
            OperationTimeout = settings.Configuration!.OperationTimeout;

            // initialize the quotas.
            m_quotas = new ChannelQuotas(new ServiceMessageContext(m_telemetry, m_settings.Factory!)
            {
                MaxArrayLength = m_settings.Configuration!.MaxArrayLength,
                MaxByteStringLength = m_settings.Configuration.MaxByteStringLength,
                MaxMessageSize = m_settings.Configuration.MaxMessageSize,
                MaxStringLength = m_settings.Configuration.MaxStringLength,
                MaxEncodingNestingLevels = m_settings.Configuration.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = m_settings.Configuration.MaxDecoderRecoveries,
                NamespaceUris = m_settings.NamespaceUris!,
                ServerUris = m_settings.ServerUris ?? new StringTable()
            })
            {
                MaxBufferSize = m_settings.Configuration.MaxBufferSize,
                MaxMessageSize = m_settings.Configuration.MaxMessageSize,
                ChannelLifetime = m_settings.Configuration.ChannelLifetime,
                SecurityTokenLifetime = m_settings.Configuration.SecurityTokenLifetime,
                CertificateValidator = settings.CertificateValidator,
                SecurityPolicyRegistry = settings.SecurityPolicyRegistry
            };
        }

        /// <summary>
        /// Creates the HTTP client used by the channel.
        /// </summary>
        private void CreateHttpClient()
        {
            Debug.Assert(m_quotas != null);
            Debug.Assert(m_settings != null);
            try
            {
                if (m_logger.IsEnabled(LogLevel.Information))
                {
                    m_logger.HttpsChannelLog5(nameof(HttpsTransportChannel), m_url);
                }

                if (CanUseHttpClientFactory())
                {
                    string clientName = ReferenceEquals(m_httpClientFactory, DefaultOpcUaHttpClientFactory.Shared)
                        ? m_url!.AbsoluteUri
                        : OpcUaHttpClientDefaults.ClientName;
                    m_client = m_httpClientFactory!.CreateClient(clientName);
                    m_disposeClient = false;
                    return;
                }

                if (m_httpClientFactory != null &&
                    !ReferenceEquals(m_httpClientFactory, DefaultOpcUaHttpClientFactory.Shared) &&
                    m_quotas?.CertificateValidator != null)
                {
                    // Tell operators that the DI-registered HttpClient pipeline
                    // (e.g. AddStandardResilienceHandler) is intentionally NOT
                    // applied to this channel — see CanUseHttpClientFactory.
                    if (m_logger.IsEnabled(LogLevel.Warning))
                    {
                        m_logger.HttpsChannelLog6(nameof(HttpsTransportChannel));
                    }
                }

                m_client = CreateDirectHttpClient();
                m_disposeClient = true;
            }
            catch (Exception ex)
            {
                m_logger.HttpsChannelLog7(ex);
                throw;
            }
        }

        /// <summary>
        /// Determines whether the configured HTTP pipeline can enforce this channel's certificate policy.
        /// </summary>
        private bool CanUseHttpClientFactory()
        {
            if (m_requireServerCertificateValidation)
            {
                return false;
            }
            // SECURITY: The factory path returns a named HttpClient configured
            // purely with standard HTTP middleware (e.g. Polly resilience). Its
            // underlying HttpClientHandler is NOT exposed for us to attach the
            // OPC UA ServerCertificateCustomValidationCallback or the OPC UA
            // client application instance certificate to. Consequently a
            // channel that needs OPC UA-specific server-certificate validation
            // (validation against the OPC UA trust list / ICertificateValidatorEx)
            // and OPC UA mutual TLS MUST go through CreateDirectHttpClient.
            // Bypassing the factory in that case is REQUIRED for security:
            // otherwise the channel would silently fall back to the OS trust
            // chain only — dropping the OPC UA trust list — and would never
            // send the OPC UA client cert for mTLS.
            //
            // The DefaultOpcUaHttpClientFactory.Shared instance is the
            // well-known sentinel used by direct (non-DI) consumers. It
            // ALWAYS triggers the CreateDirectHttpClient path so the OPC UA
            // security wiring runs.
            if (ReferenceEquals(m_httpClientFactory, DefaultOpcUaHttpClientFactory.Shared))
            {
                return false;
            }
            if (m_quotas?.CertificateValidator != null)
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// Creates an HTTP client with transport quotas, certificate validation, and automatic redirects disabled.
        /// </summary>
        private HttpClient CreateDirectHttpClient()
        {
            // auto validate server cert, if supported
            // if unsupported, the TLS server cert must be trusted by a root CA
            HttpMessageHandler? handler = null;
            try
            {
                var clientHandler = new HttpClientHandler
                {
                    ClientCertificateOptions = ClientCertificateOption.Manual,
                    AllowAutoRedirect = false,
                    CheckCertificateRevocationList =
                        m_requireServerCertificateValidation && m_httpsServerCertificate.IsEmpty,
                    // limit the number of concurrent connections, if supported
                    MaxConnectionsPerServer = kMaxConnectionsPerServer,
                    MaxRequestContentBufferSize = m_quotas!.MaxMessageSize
                };
                handler = clientHandler;

                // send client certificate for servers that require TLS client authentication
                if (m_settings!.ClientCertificate != null)
                {
                    // prepare the client TLS certificate. AddRef so the
                    // channel owns the cert independent of the source
                    // (m_settings.ClientCertificate is a borrowed reference
                    // owned by the application configuration).
                    Certificate clientCertificate = m_settings.ClientCertificate.AddRef();
                    try
                    {
                        // Create a copy of the certificate with the private key on platforms
                        // which default to the ephemeral KeySet. Also a new certificate must be reloaded.
                        // If the key fails to copy, its probably a non exportable key from the X509Store.
                        // Then we can use the original certificate, the private key is already in the key store.
                        using Certificate copy = X509Utils.CreateCopyWithPrivateKey(clientCertificate, false);
                        if (!ReferenceEquals(copy, clientCertificate))
                        {
                            clientCertificate.Dispose();
                            // Take an owned handle over the copy's core; the
                            // 'using copy' handle is released at block end, so
                            // capturing AddRef()'s result (rather than aliasing
                            // 'copy' and discarding the AddRef) keeps the core
                            // alive without leaking a handle.
                            clientCertificate = copy.AddRef();
                        }
                    }
                    catch (CryptographicException ce)
                    {
                        m_logger.HttpsChannelLog8(ce);
                    }
                    // pin the cert for the lifetime of the channel so the
                    // OS-level private key handle backing the X509Certificate2
                    // we hand to HttpClientHandler cannot be invalidated by a
                    // concurrent cert reload elsewhere in the process.
                    m_pinnedClientCert?.Dispose();
                    m_pinnedClientCert = clientCertificate;
                    m_pinnedClientCertX509?.Dispose();
                    m_pinnedClientCertX509 = clientCertificate.AsX509Certificate2();

                    clientHandler.ClientCertificates.Add(m_pinnedClientCertX509);
                    ClientChannelCertificate = clientCertificate.RawData;
                }

                Func<
                    HttpRequestMessage,
                    X509Certificate2,
                    X509Chain,
                    SslPolicyErrors,
                    bool
                >? serverCertificateCustomValidationCallback;

                try
                {
                    serverCertificateCustomValidationCallback = (_, cert, chain, sslPolicyErrors) =>
                    {
                        try
                        {
                            if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                            {
                                throw new ServiceResultException(
                                    StatusCodes.BadCertificateHostNameInvalid,
                                    "The HTTPS certificate host name does not match the endpoint.");
                            }

                            if (m_requireServerCertificateValidation)
                            {
                                if (cert == null ||
                                    (sslPolicyErrors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
                                {
                                    return false;
                                }
                                if (m_httpsServerCertificate.IsEmpty)
                                {
                                    if (sslPolicyErrors != SslPolicyErrors.None)
                                    {
                                        return false;
                                    }
                                }
                                else
                                {
                                    DateTime utcNow = m_timeProvider.GetUtcNow().UtcDateTime;
                                    if (!cert.RawData.AsSpan().SequenceEqual(m_httpsServerCertificate.Span) ||
                                        utcNow < cert.NotBefore.ToUniversalTime() ||
                                        utcNow > cert.NotAfter.ToUniversalTime())
                                    {
                                        return false;
                                    }
                                }
                                ServerChannelCertificate = cert.RawData;
                                return true;
                            }

                            if (chain != null && chain.ChainElements != null)
                            {
                                int i = 0;
                                if (m_logger.IsEnabled(LogLevel.Information))
                                {
                                    m_logger.HttpsChannelLog9(
                                        nameof(HttpsTransportChannel));
                                }
                                foreach (X509ChainElement element in chain.ChainElements)
                                {
                                    m_logger
                                        .HttpsChannelLog10(
                                            i,
                                            element.Certificate.Subject);
                                    i++;
                                }
                            }
                            else
                            {
                                m_logger
                                    .HttpsChannelLog11(
                                        nameof(HttpsTransportChannel),
                                        cert.Subject);
                            }

                            // Preserve the master branch behavior for a non-null empty chain:
                            // validate an empty collection rather than falling back to the leaf.
                            using CertificateCollection validationCollection = CertificateValidationHelpers
                                .BuildValidationCertificateCollection(
                                    cert,
                                    chain,
                                    CertificateValidationHelpers.EmptyChainHandling.PreserveEmptyChain);

                            if (m_quotas.CertificateValidator != null)
                            {
                                // CA2025: task awaited via GetAwaiter().GetResult(); the disposable's
                                // using scope extends past the await.
#pragma warning disable CA2025
                                CertificateValidationResult validationResult = m_quotas.CertificateValidator
                                    .ValidateAsync(validationCollection, ct: default)
                                    .GetAwaiter()
                                    .GetResult();
#pragma warning restore CA2025
                                if (!validationResult.IsValid)
                                {
                                    throw new ServiceResultException(validationResult.StatusCode);
                                }
                            }

                            // When no OPC UA certificate validator is configured on this
                            // channel (the pre-trust HTTPS discovery / GetEndpoints flow),
                            // the TLS certificate is accepted here and validated at the UA
                            // layer once a concrete endpoint is selected for a session.
                            ServerChannelCertificate = cert.RawData;
                            return true;
                        }
                        catch (Exception ex)
                        {
                            if (m_logger.IsEnabled(LogLevel.Error))
                            {
                                m_logger.HttpsChannelLog12(
                                    ex,
                                    nameof(HttpsTransportChannel));
                            }
                        }
                        return false;
                    };

                    clientHandler.ServerCertificateCustomValidationCallback = serverCertificateCustomValidationCallback!;
#if NET
                    // Without a pinned certificate the platform decides about the
                    // server certificate and may complete its chain.
                    if (!m_requireServerCertificateValidation || !m_httpsServerCertificate.IsEmpty)
                    {
                        SocketsHttpHandler offlineHandler = OfflineTls.CreateHttpHandler(
                            (_, cert, chain, errors) => serverCertificateCustomValidationCallback(
                                null!, (cert as X509Certificate2)!, chain!, errors),
                            m_settings.ClientCertificate != null ? m_pinnedClientCertX509 : null);
                        offlineHandler.MaxConnectionsPerServer = kMaxConnectionsPerServer;
                        handler = offlineHandler;
                        clientHandler.Dispose();
                    }
#endif

                    if (m_logger.IsEnabled(LogLevel.Information))
                    {
                        m_logger.HttpsChannelLog13(nameof(HttpsTransportChannel));
                    }
                }
                catch (PlatformNotSupportedException)
                {
                    if (m_requireServerCertificateValidation)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadNotSupported,
                            "This platform cannot enforce the selected HTTPS certificate policy.");
                    }
                    // client may throw if not supported (e.g. UWP)
                    serverCertificateCustomValidationCallback = null;
                    m_isCertificateCheckUnsupported = true;
                }

                // CA5400: revocation (CRL) is enforced by the UA CertificateValidator
                // in the server-certificate callback above, consistent with the rest
                // of the stack, so TLS-layer revocation on the HttpClient handler is
                // intentionally left disabled to avoid duplicate / inconsistent checks.
#pragma warning disable CA5400 // HttpClient is created without enabling CheckCertificateRevocationList
                var client = new HttpClient(handler)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
#pragma warning restore CA5400 // HttpClient is created without enabling CheckCertificateRevocationList
                handler = null; // ownership transferred to HttpClient

                // No MaxResponseContentBufferSize here: it only bounds buffering
                // HttpClient does itself, and every response is read with
                // HttpCompletionOption.ResponseHeadersRead and bounded by
                // HttpResponseBodyReader. Setting it would read as a limit that is
                // in force on the factory-supplied client too, and it is not.
                return client;
            }
            finally
            {
                handler?.Dispose();
            }
        }

        private ServiceResultException BadNotConnected()
        {
            return ServiceResultException.Create(
                StatusCodes.BadNotConnected,
                "{0} not open.",
                nameof(HttpsTransportChannel));
        }

        private Uri? m_url;
        private TransportChannelSettings? m_settings;
        private ChannelQuotas? m_quotas;
        private HttpClient? m_client;

        /// <summary>Serializes selection of the immutable TLS policy with the first request.</summary>
        private readonly System.Threading.Lock m_certificatePolicyLock = new();

        /// <summary>Whether a request has started using the selected HTTP pipeline.</summary>
        private bool m_requestStarted;

        /// <summary>Whether independent per-handshake TLS authentication is required.</summary>
        private bool m_requireServerCertificateValidation;

        /// <summary>The independent TLS leaf pin, or empty for OS trust.</summary>
        private ByteString m_httpsServerCertificate;

        /// <summary>
        /// Whether the platform has no callback for the TLS certificate, so that it decides alone.
        /// </summary>
        private bool m_isCertificateCheckUnsupported;

        /// <summary>
        /// Media type written to the HTTP <c>Content-Type</c> header on
        /// outbound requests. Defaults to <c>application/octet-stream</c>
        /// for the binary profile (Part 6 §7.4.4); switches to
        /// <c>application/opcua+uajson</c> when the endpoint advertises
        /// the JSON profile (§7.4.5).
        /// </summary>
        protected virtual MediaTypeHeaderValue MediaType =>
            IsJsonProfile ? s_jsonMediaTypeHeaderValue : s_binaryMediaTypeHeaderValue;

        /// <summary>
        /// Encodes a service request to the wire bytes posted in the HTTP
        /// body. Binary (default) uses <see cref="BinaryEncoder"/>; the
        /// JSON profile uses <see cref="JsonEncoder"/> with
        /// <see cref="JsonEncoderOptions.Compact"/> (Part 6 §5.4.9).
        /// </summary>
        protected virtual byte[] EncodeRequest(
            IServiceRequest request,
            IServiceMessageContext context)
        {
            if (IsJsonProfile)
            {
                using var memory = new MemoryStream();
                using (var encoder = new JsonEncoder(memory, context, JsonEncoderOptions.Compact))
                {
                    encoder.EncodeMessage(request, request.TypeId);
                }
                return memory.ToArray();
            }
            return BinaryEncoder.EncodeMessage(request, context);
        }

        /// <summary>
        /// Decodes a service response from the HTTP body stream. Binary
        /// (default) uses <see cref="BinaryDecoder"/>; the JSON profile
        /// uses <see cref="JsonDecoder"/>.
        /// </summary>
        protected virtual IServiceResponse DecodeResponse(
            Stream stream,
            IServiceMessageContext context)
        {
            if (IsJsonProfile)
            {
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                return ServiceResponseDecoder.FromJson(memory.ToArray(), context);
            }
            return ServiceResponseDecoder.FromBinary(stream, context);
        }

        /// <summary>
        /// Maps a failed HTTP request onto the status code the stack reports for
        /// it, distinguishing a transport failure worth retrying from a delivered
        /// HTTP error or a rejected TLS handshake.
        /// </summary>
        internal static StatusCode MapRequestFailure(HttpRequestException exception)
        {
            if (exception.InnerException is WebException webException)
            {
                return webException.Status switch
                {
                    WebExceptionStatus.Timeout => StatusCodes.BadRequestTimeout,
                    WebExceptionStatus.ConnectionClosed or WebExceptionStatus.ConnectFailure
                        => StatusCodes.BadNotConnected,
                    _ => StatusCodes.BadUnknownResponse
                };
            }
            if (exception.InnerException is SocketException socketException)
            {
                return MapSocketError(socketException.SocketErrorCode);
            }

            // A TLS failure - including a server certificate the UA validator
            // rejected in the handler callback - is permanent for this endpoint.
            if (exception.InnerException is AuthenticationException)
            {
                return StatusCodes.BadSecurityChecksFailed;
            }

            // Anything else reached the server or failed for a reason the
            // transport cannot fix by trying again: EnsureSuccessStatusCode
            // throws with no inner exception at all.
            return StatusCodes.BadUnknownResponse;
        }

        private async ValueTask<IServiceResponse> SendRequestCoreAsync(
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            lock (m_certificatePolicyLock)
            {
                m_requestStarted = true;
            }
            if (m_disposed)
            {
                // right now this can happen if Dispose is called
                // Before channel users (e.g. keep alive requests)
                // are cancelled and stopped.
                // TODO: Areas like this should be fixed eventually.
                throw BadNotConnected();
                // throw new ObjectDisposedException(nameof(HttpsTransportChannel));
            }
            IServiceMessageContext context = m_quotas?.MessageContext ?? throw BadNotConnected();
            HttpClient client = m_client ?? throw BadNotConnected();
            using Activity? activity = CachedActivitySource.StartRequestActivity(request, nameof(SendRequestAsync));
            using CancellationTokenSource cts = m_timeProvider.CreateCancellationTokenSource(
                TimeSpan.FromMilliseconds(OperationTimeout));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, ct);
            try
            {
                using var requestMessage = new HttpRequestMessage(HttpMethod.Post, m_url)
                {
                    Content = new ByteArrayContent(EncodeRequest(request, context))
                };
                HttpContent content = requestMessage.Content;
                content.Headers.ContentType = MediaType;
                if (EndpointDescription?.SecurityPolicyUri != null &&
                    !string.Equals(
                        EndpointDescription.SecurityPolicyUri,
                        SecurityPolicies.None,
                        StringComparison.Ordinal))
                {
                    content.Headers.Add(
                        Profiles.HttpsSecurityPolicyHeader,
                        EndpointDescription.SecurityPolicyUri);
                }

                using HttpResponseMessage response = await client.SendAsync(
                    requestMessage,
                    HttpCompletionOption.ResponseHeadersRead,
                    linkedCts.Token).ConfigureAwait(false);

                // Translate an HTTP 429/503 (e.g. from an AddHttpsRateLimiter
                // gate) into BadServerTooBusy, honoring the standard HTTP
                // Retry-After header so the adaptive reconnect policy can back
                // off without requesting OPC UA diagnostics.
                if ((int)response.StatusCode == 429 ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    throw CreateServerTooBusyException(response);
                }

                response.EnsureSuccessStatusCode();

                byte[] responseBytes = await HttpResponseBodyReader.ReadAsync(
                    response.Content, context.MaxMessageSize, linkedCts.Token).ConfigureAwait(false);
                using var responseContent = new MemoryStream(responseBytes, writable: false);
                IServiceResponse serviceResponse = DecodeResponse(
                    responseContent, responseContextFactory?.Create(context) ?? context);
                if (serviceResponse != null)
                {
                    return serviceResponse;
                }
                throw ServiceResultException.Create(
                    StatusCodes.BadUnknownResponse,
                    "Response failed to decode");
            }
            catch (HttpRequestException hre)
            {
                if (hre.InnerException is WebException webex)
                {
                    m_logger.HttpsChannelLog1(webex);
                }
                else
                {
                    m_logger.HttpsChannelLog2(hre);
                }
                throw ServiceResultException.Create(
                    MapRequestFailure(hre),
                    hre,
                    "Error sending request: {0}",
                    hre.InnerException?.Message ?? hre.Message);
            }
            catch (OperationCanceledException e)
            {
                if (cts.IsCancellationRequested || !ct.IsCancellationRequested)
                {
                    m_logger.HttpsChannelLog3(e, OperationTimeout);
                    throw ServiceResultException.Create(
                        StatusCodes.BadRequestTimeout,
                        "Https request timed out after {0}.",
                        OperationTimeout);
                }
                throw;
            }
            catch (Exception ex) when (ex is not ServiceResultException)
            {
                m_logger.HttpsChannelLog4(ex);
                throw ServiceResultException.Create(
                    StatusCodes.BadUnknownResponse,
                    ex,
                    "Error sending request: {0}",
                    ex.Message);
            }
        }

        /// <summary>
        /// Maps the socket error behind a failed HTTP request onto the status
        /// code the stack reports for it.
        /// </summary>
        private static StatusCode MapSocketError(SocketError error)
        {
            switch (error)
            {
                case SocketError.TimedOut:
                    return StatusCodes.BadRequestTimeout;
                case SocketError.ConnectionAborted:
                case SocketError.ConnectionRefused:
                case SocketError.ConnectionReset:
                case SocketError.HostDown:
                case SocketError.HostNotFound:
                case SocketError.HostUnreachable:
                case SocketError.NetworkDown:
                case SocketError.NetworkUnreachable:
                    return StatusCodes.BadNotConnected;
                default:
                    return StatusCodes.BadUnknownResponse;
            }
        }

        /// <summary>
        /// True when the endpoint advertises <see cref="Profiles.HttpsJsonTransport"/>.
        /// </summary>
        private bool IsJsonProfile =>
            string.Equals(
                m_settings?.Description?.TransportProfileUri,
                Profiles.HttpsJsonTransport,
                StringComparison.Ordinal);

        private Certificate? m_pinnedClientCert;
        private X509Certificate2? m_pinnedClientCertX509;
        private bool m_disposeClient;
        private bool m_disposed;

        /// <summary>
        /// The activity source for service calls, resolved once: the
        /// GetActivitySource extension walks the stack to find the calling
        /// assembly, which is too expensive to repeat for every call.
        /// </summary>
        private ActivitySource CachedActivitySource => m_activitySource ??= m_telemetry.GetActivitySource();

        private ActivitySource? m_activitySource;
        private readonly ITelemetryContext m_telemetry;
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
        private readonly IOpcUaHttpClientFactory? m_httpClientFactory;

        private static readonly MediaTypeHeaderValue s_binaryMediaTypeHeaderValue = new(
            "application/octet-stream");

        private static readonly MediaTypeHeaderValue s_jsonMediaTypeHeaderValue = new(
            Profiles.OpcUaJsonContentType);
    }

    /// <summary>
    /// Source-generated log messages for HttpsTransportChannel.
    /// </summary>
    internal static partial class HttpsTransportChannelLog
    {
        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 0, Level = LogLevel.Information,
            Message = "{ChannelType} Closing http channel with {Url}.")]
        public static partial void HttpsChannelLog0(
            this ILogger logger,
            string? channelType,
            [NetworkAddress] Uri? url);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 1, Level = LogLevel.Error,
            Message = "Exception sending HTTPS request.")]
        public static partial void HttpsChannelLog1(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 2, Level = LogLevel.Error,
            Message = "Exception sending HTTPS request.")]
        public static partial void HttpsChannelLog2(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 3, Level = LogLevel.Error,
            Message = "Send request timed out after {OperationTimeout}ms.")]
        public static partial void HttpsChannelLog3(
            this ILogger logger,
            Exception? exception,
            int operationTimeout);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 4, Level = LogLevel.Error,
            Message = "Exception sending HTTPS request.")]
        public static partial void HttpsChannelLog4(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 5, Level = LogLevel.Information,
            Message = "{ChannelType} Open {Url}.")]
        public static partial void HttpsChannelLog5(
            this ILogger logger,
            string? channelType,
            [NetworkAddress] Uri? url);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 6, Level = LogLevel.Warning,
            Message = "{ChannelType}: Bypassing IOpcUaHttpClientFactory because an OPC UA " +
                "CertificateValidator is configured for this channel; using a direct HttpClient " +
                "with OPC UA TLS server-cert validation and the OPC UA client instance " +
                "certificate for mTLS. The named HttpClient pipeline is NOT applied to this OPC " +
                "UA HTTPS channel.")]
        public static partial void HttpsChannelLog6(this ILogger logger, string? channelType);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 7, Level = LogLevel.Error,
            Message = "Exception creating HTTPS Client.")]
        public static partial void HttpsChannelLog7(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 8, Level = LogLevel.Error,
            Message = "Copy of the private key for https was denied")]
        public static partial void HttpsChannelLog8(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 9, Level = LogLevel.Information,
            Message = "{ChannelType} Validate server chain:")]
        public static partial void HttpsChannelLog9(this ILogger logger, string? channelType);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 10, Level = LogLevel.Information,
            Message = "{Index}: {Certificate}")]
        public static partial void HttpsChannelLog10(
            this ILogger logger,
            int index,
            [ApplicationIdentity] string certificate);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 11, Level = LogLevel.Information,
            Message = "{ChannelType} Validate Server Certificate: {Certificate}")]
        public static partial void HttpsChannelLog11(
            this ILogger logger,
            string? channelType,
            [ApplicationIdentity] string certificate);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 12, Level = LogLevel.Error,
            Message = "{ChannelType} Failed to validate certificate.")]
        public static partial void HttpsChannelLog12(
            this ILogger logger,
            Exception? exception,
            string? channelType);

        [LoggerMessage(EventId = CoreEventIds.HttpsTransportChannel + 13, Level = LogLevel.Information,
            Message = "{ChannelType} ServerCertificate callback enabled.")]
        public static partial void HttpsChannelLog13(this ILogger logger, string? channelType);
    }
}
