// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Creates a new <see cref="HttpsTransportListener"/> with
    /// <see cref="ITransportListener"/> interface.
    /// </summary>
    public class HttpsTransportListenerFactory : HttpsServiceHost
    {
        /// <summary>
        /// The protocol supported by the listener.
        /// </summary>
        public override string UriScheme => Utils.UriSchemeHttps;

        /// <inheritdoc/>
        protected override string? JsonTransportProfileUri => Profiles.HttpsJsonTransport;

        /// <inheritdoc/>
        protected override string? OpenApiTransportProfileUri => Profiles.HttpsOpenApiTransport;

        /// <summary>
        /// The method creates a new instance of a <see cref="HttpsTransportListener"/>.
        /// </summary>
        /// <returns>The transport listener.</returns>
        public override ITransportListener Create(ITelemetryContext telemetry)
        {
            return new HttpsTransportListener(
                Utils.UriSchemeHttps,
                telemetry,
                [.. StartupContributors],
                BufferManagerFactory);
        }
    }

    /// <summary>
    /// Creates a new <see cref="HttpsTransportListener"/> with
    /// <see cref="ITransportListener"/> interface.
    /// </summary>
    public class OpcHttpsTransportListenerFactory : HttpsServiceHost
    {
        /// <summary>
        /// The protocol supported by the listener.
        /// </summary>
        public override string UriScheme => Utils.UriSchemeOpcHttps;

        /// <inheritdoc/>
        protected override string? JsonTransportProfileUri => Profiles.HttpsJsonTransport;

        /// <inheritdoc/>
        protected override string? OpenApiTransportProfileUri => Profiles.HttpsOpenApiTransport;

        /// <summary>
        /// The method creates a new instance of a <see cref="HttpsTransportListener"/>.
        /// </summary>
        /// <returns>The transport listener.</returns>
        public override ITransportListener Create(ITelemetryContext telemetry)
        {
            return new HttpsTransportListener(
                Utils.UriSchemeOpcHttps,
                telemetry,
                [.. StartupContributors],
                BufferManagerFactory);
        }
    }

    /// <summary>
    /// Creates a new <see cref="HttpsTransportListener"/> bound to the
    /// standard <c>wss://</c> URL scheme for the
    /// <see cref="Profiles.UaWssTransport"/> profile.
    /// </summary>
    public class WssTransportListenerFactory : HttpsServiceHost
    {
        /// <inheritdoc/>
        public override string UriScheme => Utils.UriSchemeWss;

        /// <inheritdoc/>
        protected override string TransportProfileUri => Profiles.UaWssTransport;

        /// <inheritdoc/>
        protected override string? JsonTransportProfileUri => Profiles.UaWssJsonTransport;

        /// <inheritdoc/>
        protected override string? OpenApiTransportProfileUri => Profiles.WssOpenApiTransport;

        /// <inheritdoc/>
        public override ITransportListener Create(ITelemetryContext telemetry)
        {
            return new HttpsTransportListener(
                Utils.UriSchemeWss,
                telemetry,
                [.. StartupContributors],
                BufferManagerFactory);
        }
    }

    /// <summary>
    /// Creates a new <see cref="HttpsTransportListener"/> bound to the
    /// OPC UA <c>opc.wss://</c> URL scheme alias for the
    /// <see cref="Profiles.UaWssTransport"/> profile.
    /// </summary>
    public class OpcWssTransportListenerFactory : HttpsServiceHost
    {
        /// <inheritdoc/>
        public override string UriScheme => Utils.UriSchemeOpcWss;

        /// <inheritdoc/>
        protected override string TransportProfileUri => Profiles.UaWssTransport;

        /// <inheritdoc/>
        protected override string? JsonTransportProfileUri => Profiles.UaWssJsonTransport;

        /// <inheritdoc/>
        protected override string? OpenApiTransportProfileUri => Profiles.WssOpenApiTransport;

        /// <inheritdoc/>
        public override ITransportListener Create(ITelemetryContext telemetry)
        {
            return new HttpsTransportListener(
                Utils.UriSchemeOpcWss,
                telemetry,
                [.. StartupContributors],
                BufferManagerFactory);
        }
    }

    /// <summary>
    /// Implements the kestrel startup of the Https listener.
    /// </summary>
    public class Startup
    {
        /// <summary>
        /// Configure the request pipeline for the listener.
        /// The <paramref name="listener"/> is resolved from the web host's DI container,
        /// which is populated via <c>IWebHostBuilder.ConfigureServices</c> in
        /// <see cref="HttpsTransportListener.ConfigureWebHost"/>.
        /// Using method injection here (rather than constructor injection) ensures the
        /// instance is resolved from the web-host app container on all target frameworks,
        /// including .NET 8+ where <c>HostBuilder</c> activates <c>Startup</c> from a
        /// separate host-level container that does not include web-host app services.
        /// </summary>
        /// <param name="appBuilder">The application builder.</param>
        /// <param name="listener">The transport listener that handles OPC UA requests.</param>
        public void Configure(IApplicationBuilder appBuilder, HttpsTransportListener listener)
        {
            // Enable WebSocket upgrades so the WSS handler added in p2-wss-listener-handler
            // can accept opcua+uacp / opcua+uajson sub-protocols.
            appBuilder.UseWebSockets();
            appBuilder.Use(HttpsTransportListener.RunHttpRequestAsync);
            UseAcceptGate(appBuilder, listener);

            // Invoke companion-binding startup contributors (e.g. the
            // REST MVC pipeline from Opc.Ua.Bindings.WebApi) so their
            // middleware mounts inside this Kestrel host. Unmatched
            // requests fall through to the terminal binary / JSON
            // dispatcher.
            foreach (IHttpsListenerStartupContributor contributor in listener.StartupContributors)
            {
                contributor.Configure(appBuilder, listener);
            }

            appBuilder.Run(context => DispatchListenerRequestAsync(listener, context));
        }

        /// <summary>
        /// Dispatch logic shared between the single-listener
        /// <see cref="Configure"/> pipeline and the shared-host
        /// <see cref="SharedHostStartup"/> path-router. Routes the
        /// <paramref name="context"/> to the right listener handler based
        /// on whether it is a WebSocket upgrade, HTTP POST with
        /// <c>application/opcua+uajson</c>, or HTTP POST with the binary
        /// content-type.
        /// </summary>
        /// <param name="listener">The listener that owns the endpoint path.</param>
        /// <param name="context">The current HTTP context.</param>
        internal static Task DispatchListenerRequestAsync(
            HttpsTransportListener listener,
            HttpContext context)
        {
            // 1) WSS opcua+uacp / opcua+uajson upgrade (Part 6 §7.5.2)
            if (context.WebSockets.IsWebSocketRequest)
            {
                return listener.AcceptWebSocketAsync(context);
            }

            // 2) HTTP POST is the only verb defined for HTTPS binary / JSON
            //    (Part 6 §7.4.2 + §7.4.5).
            if (context.Request.Method != "POST")
            {
                context.Response.ContentLength = 0;
                context.Response.ContentType = kHttpsContentType;
                context.Response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                return context.Response.WriteAsync(string.Empty);
            }

            // 3) Dispatch on Content-Type: 'application/opcua+uajson' is the
            //    HTTPS-JSON sub-protocol (Part 6 §7.4.5); anything else is
            //    treated as binary by SendBinaryAsync (which itself enforces
            //    the 'application/octet-stream' contract per Part 6 §7.4.4).
            string? contentType = context.Request.ContentType;
            if (!string.IsNullOrEmpty(contentType) &&
                contentType!.StartsWith(
                    Profiles.OpcUaJsonContentType,
                    StringComparison.OrdinalIgnoreCase))
            {
                return listener.SendJsonAsync(context);
            }

            return listener.SendBinaryAsync(context);
        }

        /// <summary>
        /// Holds requests that arrive while the server is still starting
        /// until the listener serves connections.
        /// </summary>
        internal static void UseAcceptGate(IApplicationBuilder appBuilder, HttpsTransportListener listener)
        {
            appBuilder.Use(async (context, next) =>
            {
                if (!await listener.WaitUntilAcceptingAsync(context.RequestAborted).ConfigureAwait(false))
                {
                    context.Abort();
                    return;
                }
                await next().ConfigureAwait(false);
            });
        }

        private const string kHttpsContentType = "text/plain";
    }

    /// <summary>
    /// Startup type used by <see cref="SharedKestrelHost"/>. Routes
    /// incoming requests to the listener whose
    /// <see cref="HttpsTransportListener.EndpointUrl"/> absolute path is
    /// the longest prefix of <see cref="HttpRequest.Path"/> and then
    /// hands off to <see cref="Startup.DispatchListenerRequestAsync"/>.
    /// </summary>
    internal class SharedHostStartup
    {
        /// <summary>
        /// Configures the shared host's request pipeline.
        /// </summary>
        /// <param name="appBuilder">The application builder.</param>
        /// <param name="accessor">
        /// Late-bound accessor that resolves to the
        /// <see cref="SharedKestrelHost"/> serving this Kestrel host.
        /// Set by <see cref="SharedKestrelHostRegistry.AcquireAsync(SharedHostKey, HttpsTransportListener, string, Func{SharedHostAccessor, IHost}, string, string, CancellationToken)"/> before
        /// the host is started.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="accessor"/> is <c>null</c>.</exception>
        public void Configure(IApplicationBuilder appBuilder, SharedHostAccessor accessor)
        {
            if (accessor == null)
            {
                throw new ArgumentNullException(nameof(accessor));
            }
            appBuilder.UseWebSockets();
            appBuilder.Use(HttpsTransportListener.RunHttpRequestAsync);
            appBuilder.Run(context =>
            {
                SharedKestrelHost? sharedHost = accessor.Instance;
                HttpsTransportListener? listener = sharedHost?.RouteByPath(context.Request.Path);
                if (listener == null)
                {
                    context.Response.ContentLength = 0;
                    context.Response.ContentType = "text/plain";
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    return context.Response.WriteAsync(string.Empty);
                }
                // The listener branch is built on the listener's first
                // request. The shared host builds it once, never while
                // another branch is built or the host is disposed: the
                // contributors add endpoint data sources to the host's DI
                // root, a collection that is not thread-safe.
                RequestDelegate? pipeline = sharedHost!.GetOrBuildListenerPipeline(
                    listener,
                    value => BuildListenerPipeline(appBuilder, value));
                if (pipeline == null)
                {
                    // The host is stopping.
                    context.Response.ContentLength = 0;
                    context.Response.ContentType = "text/plain";
                    context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                    return context.Response.WriteAsync(string.Empty);
                }
                return pipeline(context);
            });
        }

        /// <summary>
        /// Builds a listener-specific branch so shared-host routing preserves that listener's middleware.
        /// </summary>
        private static RequestDelegate BuildListenerPipeline(
            IApplicationBuilder appBuilder,
            HttpsTransportListener listener)
        {
            IApplicationBuilder branch = appBuilder.New();
            Startup.UseAcceptGate(branch, listener);
            foreach (IHttpsListenerStartupContributor contributor in listener.StartupContributors)
            {
                contributor.Configure(branch, listener);
            }
            branch.Run(context => Startup.DispatchListenerRequestAsync(listener, context));
            return branch.Build();
        }
    }

    /// <summary>
    /// Manages the connections for a UA HTTPS server.
    /// </summary>
    public class HttpsTransportListener :
        ITransportListener,
        ITransportListenerAcceptControl,
        ITransportListenerCertificateRotation,
        ITransportListenerPeerCertificateChainRotation
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="HttpsTransportListener"/> class.
        /// </summary>
        public HttpsTransportListener(string uriScheme, ITelemetryContext telemetry)
            : this(
                uriScheme,
                telemetry,
                startupContributors: [],
                DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="HttpsTransportListener"/>
        /// class with the supplied startup contributors already applied, so the
        /// owning factory can construct and return the listener in a single
        /// expression (transferring ownership to the caller without an
        /// intermediate, undisposed local).
        /// </summary>
        internal HttpsTransportListener(
            string uriScheme,
            ITelemetryContext telemetry,
            IReadOnlyList<IHttpsListenerStartupContributor> startupContributors)
            : this(
                uriScheme,
                telemetry,
                startupContributors,
                DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Initializes a listener with startup contributors and a buffer-manager factory.
        /// </summary>
        internal HttpsTransportListener(
            string uriScheme,
            ITelemetryContext telemetry,
            IReadOnlyList<IHttpsListenerStartupContributor> startupContributors,
            IBufferManagerFactory bufferManagerFactory)
        {
            UriScheme = uriScheme;
            m_telemetry = telemetry;
            m_logger = telemetry.CreateLogger<HttpsTransportListener>();
            StartupContributors = startupContributors;
            m_bufferManagerFactory = bufferManagerFactory ??
                throw new ArgumentNullException(nameof(bufferManagerFactory));
        }

        /// <inheritdoc/>
        public string UriScheme { get; }

        /// <inheritdoc/>
        public string ListenerId { get; private set; } = default!;

        /// <summary>
        /// Gets a value indicating whether this listener requires mutual TLS for application authentication.
        /// </summary>
        internal bool MutualTlsEnabled => m_mutualTlsEnabled;

        /// <inheritdoc/>
        public TrustListIdentifier PeerCertificateTrustListScope => TrustListIdentifier.Peers;

        /// <summary>
        /// Raised when a new connection is waiting for a client. Fired by
        /// the WSS reverse-connect handoff in
        /// <see cref="HttpsTransportListener"/> when
        /// <c>settings.ReverseConnectListener</c> is set.
        /// </summary>
        public event ConnectionWaitingHandlerAsync? ConnectionWaiting;

        /// <summary>
        /// Raised when a monitored connection's status changed.
        /// </summary>
#pragma warning disable CS0067 // forward-mode listener does not currently report channel-status events.
        public event EventHandler<ConnectionStatusEventArgs>? ConnectionStatusChanged;
#pragma warning restore CS0067

        /// <summary>
        /// Gets the URL for the listener's endpoint.
        /// </summary>
        /// <value>The URL for the listener's endpoint.</value>
        public Uri EndpointUrl { get; private set; } = null!;

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                await DisposeAsyncCore().ConfigureAwait(false);
            }
            finally
            {
                // Release the pinned TLS certificate even when shutting
                // down the host or the shared-host lease failed.
                Dispose(true);
                GC.SuppressFinalize(this);
            }
        }

        /// <summary>
        /// Opens the listener and starts accepting connection.
        /// </summary>
        /// <param name="baseAddress">The base address.</param>
        /// <param name="settings">The settings to use when creating the listener.</param>
        /// <param name="callback">The callback to use when requests arrive via the channel.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ArgumentNullException">Thrown if any parameter is null.</exception>
        /// <exception cref="ServiceResultException">Thrown if any communication error occurs.</exception>
        public async ValueTask OpenAsync(
            Uri baseAddress,
            TransportListenerSettings settings,
            ITransportListenerCallback callback,
            CancellationToken ct = default)
        {
            Initialize(baseAddress, settings, callback);
            await StartAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Initializes listener-bound dispatch resources before the host starts accepting requests.
        /// </summary>
        internal void Initialize(
            Uri baseAddress,
            TransportListenerSettings settings,
            ITransportListenerCallback callback)
        {
            // assign a unique guid to the listener.
            ListenerId = Guid.NewGuid().ToString();

            EndpointUrl = baseAddress;
            m_descriptions = settings.Descriptions ?? [];
            EndpointConfiguration configuration = settings.Configuration ?? EndpointConfiguration.Create();
            IEncodeableFactory factory = settings.Factory ?? ServiceMessageContext.Create(m_telemetry).Factory;
            NamespaceTable namespaceUris = settings.NamespaceUris ?? new NamespaceTable();

            // initialize the quotas.
            m_quotas = new ChannelQuotas(new ServiceMessageContext(m_telemetry, factory)
            {
                MaxArrayLength = configuration.MaxArrayLength,
                MaxByteStringLength = configuration.MaxByteStringLength,
                MaxMessageSize = configuration.MaxMessageSize,
                MaxStringLength = configuration.MaxStringLength,
                MaxEncodingNestingLevels = configuration.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = configuration.MaxDecoderRecoveries,
                NamespaceUris = namespaceUris,
                ServerUris = settings.ServerUris ?? new StringTable()
            })
            {
                MaxBufferSize = configuration.MaxBufferSize,
                MaxMessageSize = configuration.MaxMessageSize,
                ChannelLifetime = configuration.ChannelLifetime,
                SecurityTokenLifetime = configuration.SecurityTokenLifetime,
                CertificateValidator = settings.CertificateValidator,
                SecurityPolicyRegistry = settings.SecurityPolicyRegistry,
                SessionBindingProvider = settings.SessionBindingProvider,
                ResourceIsolationProvider = settings.ResourceIsolationProvider,
                HandshakeTimeout = settings.HandshakeTimeout,
                // The opc.wss channels assemble chunked messages like opc.tcp
                // ones, so they are bounded by the same kind of budget.
                ChunkReassemblyBudget = settings.ChunkReassemblyBudget ??
                    ChunkReassemblyBudget.CreateDefault(configuration)
            };

            // save the callback to the server.
            m_callback = callback!;

            m_serverCertProvider = settings.ServerCertificates!;

            m_mutualTlsEnabled = settings.HttpsMutualTls;

            // Kestrel accepts as soon as it is bound, so a deferred listener
            // holds the requests at the gate until it is opened.
            lock (m_acceptLock)
            {
                m_acceptRequested = !settings.DeferAccept;
                m_acceptGate = CreateAcceptGate(m_acceptRequested);
            }

            // reverse-connect listener mode dispatches accepted WSS
            // upgrades to TcpReverseConnectChannels and fires the
            // listener's ConnectionWaiting event when the server's
            // ReverseHello arrives.
            m_reverseConnectListener = settings.ReverseConnectListener;
            // A reverse connection handed off to the client keeps its physical
            // lease until it closes, but like on the opc.tcp listeners it no
            // longer counts against MaxChannelCount, which bounds only the
            // connections still waiting for their ReverseHello hand-off.
            m_admission = new UaScConnectionAdmission(
                settings.MaxChannelCount,
                settings.ConnectionRateLimiter,
                settings.ResourceIsolationProvider,
                m_quotas.HandshakeTimeout,
                telemetry: m_telemetry,
                limitPendingHandshakesOnly: m_reverseConnectListener);
            if (!m_reverseConnectListener)
            {
                // The connection capacity of the resource isolation provider is
                // shared with the other listeners of the server, which may need
                // to reclaim an idle connection of this one.
                m_admission.SetSharedCapacityReclaimer(TryReclaimConnectionCapacity);
            }

            // The settings a shared Kestrel host takes from the listener that
            // builds it; listeners that differ in them must not share a host.
            m_sharedHostSettings = string.Join(
                ";",
                "mtls=" + (m_mutualTlsEnabled ? "1" : "0"),
                "reverse=" + (m_reverseConnectListener ? "1" : "0"),
                "maxChannels=" + settings.MaxChannelCount.ToString(CultureInfo.InvariantCulture),
                "handshakeTimeout=" + m_quotas.HandshakeTimeout.ToString("c", CultureInfo.InvariantCulture),
                "rateLimiter=" + (settings.ConnectionRateLimiter?.GetType().FullName ?? "none"),
                "isolation=" + (settings.ResourceIsolationProvider?.GetType().FullName ?? "none"));

            // buffer manager used by the WSS path to rent send / receive chunks.
            m_bufferManager = new BufferManager(
                m_bufferManagerFactory.Create(
                    "HttpsListener",
                    m_quotas.MaxBufferSize,
                    m_telemetry));

        }

        /// <inheritdoc/>
        public bool IsAccepting => Volatile.Read(ref m_admissionStopped) == 0 &&
            m_acceptGate.Task.Status == TaskStatus.RanToCompletion &&
            m_acceptGate.Task.Result;

        /// <inheritdoc/>
        public ValueTask StartAcceptingAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            // synchronized with the gate replacement of a restart, so the
            // activation always opens the gate that requests wait on.
            lock (m_acceptLock)
            {
                m_acceptRequested = true;
                m_acceptGate.TrySetResult(true);
            }
            return default;
        }

        /// <summary>
        /// Waits until the listener serves requests. Returns <c>false</c>
        /// when the listener stops first or the request is aborted.
        /// </summary>
        internal async ValueTask<bool> WaitUntilAcceptingAsync(CancellationToken ct)
        {
            Task<bool> gate = m_acceptGate.Task;
            if (gate.Status == TaskStatus.RanToCompletion)
            {
                return gate.Result;
            }
            try
            {
                return await gate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
        }

        private static TaskCompletionSource<bool> CreateAcceptGate(bool accepting)
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (accepting)
            {
                gate.TrySetResult(true);
            }
            return gate;
        }

        /// <summary>
        /// Closes the listener and stops accepting connection.
        /// </summary>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ServiceResultException">Thrown if any communication error occurs.</exception>
        public async ValueTask CloseAsync(CancellationToken ct = default)
        {
            await StopAsync(ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Reverse connect is supported for the WSS scheme variants
        /// (<c>opc.wss://</c>, <c>wss://</c>) only. Outbound HTTPS-binary
        /// reverse-connect is not defined by Part 6.
        /// </remarks>
        public void CreateReverseConnection(Uri url, int timeout)
        {
            if (url == null)
            {
                throw new ArgumentNullException(nameof(url));
            }
            if (!Utils.IsUriWssScheme(url.AbsoluteUri))
            {
                throw new NotImplementedException(
                    "Reverse connect is only implemented for the WSS transport variants.");
            }
            if (m_bufferManager == null || m_quotas == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "HttpsTransportListener must be opened before initiating a reverse connection.");
            }

#pragma warning disable CA2000 // Ownership of channel + transport transfers to async callback via BeginReverseConnect
            TcpServerChannel? channel = null;
            WebSocketClientByteTransport? transport = null;
            try
            {
                channel = new TcpServerChannel(
                    ListenerId,
                    new ReverseConnectChannelOwner(this),
                    m_bufferManager,
                    m_quotas,
                    m_serverCertProvider,
                    m_descriptions,
                    m_telemetry);

                transport = new WebSocketClientByteTransport(
                    m_bufferManager,
                    m_quotas.MaxBufferSize,
                    m_telemetry)
                {
                    CertificateValidator = m_quotas.CertificateValidator,
                    ClientTlsCertificate = m_pinnedServerCert
                };

                uint channelId = (uint)Interlocked.Increment(ref m_nextChannelId);
                channel.StatusChanged += OnReverseConnectChannelStatusChanged;
                m_reverseConnectChannels.TryAdd(channel, 0);
                channel.UseServerCertificates(m_serverCertProvider);
                channel.BeginReverseConnect(
                    channelId,
                    url,
                    transport,
                    OnHttpsReverseHelloComplete,
                    channel,
                    Math.Min(timeout, m_quotas.ChannelLifetime));
                channel = null; // ownership transferred to async operation
                transport = null; // owned by the channel now
            }
            finally
            {
                channel?.Dispose();
                transport?.Close();
            }
#pragma warning restore CA2000
        }

        /// <inheritdoc/>
        public void UpdateChannelLastActiveTime(string globalChannelId)
        {
            if (globalChannelId == null)
            {
                return;
            }
            foreach (TcpListenerChannel channel in m_wssChannels.Values)
            {
                if (channel.GlobalChannelId == globalChannelId)
                {
                    channel.UpdateLastActiveTime();
                    return;
                }
            }
            if (m_jsonWebSocketActivity.TryGetValue(globalChannelId, out WebSocketActivity? activity))
            {
                activity.Touch();
            }
        }

        /// <summary>
        /// Starts listening at the specified port.
        /// </summary>
        /// <remarks>
        /// A start that fails, for example because another process holds the
        /// port, stops the listener again: it releases the pinned TLS
        /// certificate and the host it built, so a caller that drops a
        /// listener which failed to open leaks nothing.
        /// </remarks>
        public async ValueTask StartAsync(CancellationToken ct = default)
        {
            try
            {
                await StartCoreAsync(ct).ConfigureAwait(false);
            }
            catch (Exception startError)
            {
                try
                {
                    await StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException(
                        "Starting the HTTPS listener and the cleanup after the failed start both failed.",
                        startError,
                        cleanupError);
                }
                throw;
            }
        }

        private async ValueTask StartCoreAsync(CancellationToken ct)
        {
            // a stop released the gate with false; a restart (for example
            // after a certificate update) needs a new one in the same state.
            lock (m_acceptLock)
            {
                if (m_acceptGate.Task.IsCompleted && !m_acceptGate.Task.Result)
                {
                    m_acceptGate = CreateAcceptGate(m_acceptRequested);
                }
            }
            Volatile.Write(ref m_admissionStopped, 0);
            m_admission?.Start();
            // 1) Prepare the TLS certificate up front so the registry can
            //    key on its thumbprint when matching shared hosts.
            PrepareTlsCertificate();

            // 2) Try to share a Kestrel host with any other listener bound
            //    to the same (host, port). Random-port listeners (Port == 0)
            //    cannot meaningfully share - the OS allocates the port at
            //    bind time so the key would change every Start.
            if (EndpointUrl.Port != 0 && m_pinnedServerCertX509 != null)
            {
                var key = new SharedHostKey(EndpointUrl.Host, EndpointUrl.Port);
                string thumbprint = m_pinnedServerCertX509.Thumbprint;
                try
                {
                    m_sharedHostLease = await SharedKestrelHostRegistry.Instance.AcquireAsync(
                        key,
                        this,
                        EndpointUrl.AbsolutePath,
                        BuildSharedHostInstance,
                        thumbprint,
                        GetSharedHostSettings(),
                        ct).ConfigureAwait(false);
                    return;
                }
                catch (InvalidOperationException ex)
                {
                    m_logger.CannotShareKestrelHost(ex, key);
                    // fall through to legacy own-host path below
                }
            }

            await StartOwnHostAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Stops listening.
        /// </summary>
        public ValueTask StopAsync(CancellationToken ct = default)
        {
            return DisposeAsync();
        }

        /// <summary>
        /// Handles HTTPS POST requests carrying an OPC UA binary message
        /// (Part 6 §7.4.4 — <c>application/octet-stream</c>). Public for
        /// backwards compatibility with the previous <c>SendAsync</c> name;
        /// <see cref="SendAsync"/> remains as a thin synonym.
        /// </summary>
        public async Task SendBinaryAsync(HttpContext context)
        {
            context.Features.Get<IHttpsTransportAdmissionFeature>()?.Lease.CompleteHandshake();
            using HttpBodyAdmission? admission = TryAdmitHttpBody(context);
            if (admission == null)
            {
                await WriteAdmissionRejectedAsync(context).ConfigureAwait(false);
                return;
            }
            string message = string.Empty;
            CancellationToken ct = context.RequestAborted;
            try
            {
                if (m_callback == null)
                {
                    await WriteResponseAsync(
                        context.Response,
                        message,
                        HttpStatusCode.NotImplemented)
                        .ConfigureAwait(false);
                    return;
                }

                if (context.Request.ContentType != kApplicationContentType)
                {
                    message = "HTTPSLISTENER - Unsupported content type.";
                    await WriteResponseAsync(context.Response, message, HttpStatusCode.BadRequest)
                        .ConfigureAwait(false);
                    return;
                }

                // A chunked body (Part 6 7.4.1 requires HTTP chunking) carries no
                // Content-Length; the bounded reader enforces MaxMessageSize while
                // it reads.
                long? contentLength = context.Request.ContentLength;
                int maxMessageSize = m_quotas.MessageContext.MaxMessageSize;
                byte[] buffer;
                try
                {
                    buffer = await ReadAdmittedBodyAsync(context.Request, maxMessageSize, admission, ct)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException sre) when (GetBodyReadFailureStatus(sre) is HttpStatusCode status)
                {
                    await WriteBodyReadFailureAsync(context, status).ConfigureAwait(false);
                    return;
                }

                int length = buffer.Length;
                if (contentLength.HasValue && length != contentLength.Value)
                {
                    message = "HTTPSLISTENER - Invalid buffer.";
                    await WriteResponseAsync(context.Response, message, HttpStatusCode.BadRequest)
                        .ConfigureAwait(false);
                    return;
                }

                IServiceRequest input;
                try
                {
                    input = ServiceRequestDecoder.FromBinary(buffer, m_quotas.MessageContext);
                }
                catch (ServiceResultException sre)
                {
                    // Report a request the decoder rejected (for example a string
                    // above MaxStringLength) as a ServiceFault that echoes its
                    // RequestHandle (OPC 10000-4 §7.33).
                    IServiceResponse decodeFault = EndpointBase.CreateFault(
                        m_logger,
                        null,
                        sre,
                        RequestHandleReader.FromBinary(buffer));
                    await WriteServiceResponseAsync(context, decodeFault, ct).ConfigureAwait(false);
                    return;
                }

                // The body is decoded: its buffers no longer hold reassembly capacity
                // while the request is processed.
                admission.Release();

                // extract the JWT token from the HTTP headers.
                input.RequestHeader ??= new RequestHeader();

                if (input.RequestHeader.AuthenticationToken.IsNull &&
                    input.TypeId != DataTypeIds.CreateSessionRequest &&
                    context.Request.Headers.TryGetValue(
                        kAuthorizationKey,
                        out Microsoft.Extensions.Primitives.StringValues keys))
                {
                    foreach (string? value in keys)
                    {
                        if (value != null && value.StartsWith(kBearerKey, StringComparison.OrdinalIgnoreCase))
                        {
                            // note: use NodeId(string, uint) to avoid the NodeId.Parse call.
                            input.RequestHeader.AuthenticationToken = new NodeId(
                                value[(kBearerKey.Length + 1)..].Trim(),
                                0);
                        }
                    }
                }

                if (!context.Request.Headers.TryGetValue(
                        Profiles.HttpsSecurityPolicyHeader,
                        out Microsoft.Extensions.Primitives.StringValues header))
                {
                    header = SecurityPolicies.None;
                }

                if (input is CreateSessionRequest &&
                    GetClientCertificateAdmissionFault(context, input) is { } createSessionAdmissionFault)
                {
                    await WriteServiceResponseAsync(context, createSessionAdmissionFault, ct).ConfigureAwait(false);
                    return;
                }

                EndpointDescription? endpoint = null;
                foreach (EndpointDescription ep in m_descriptions)
                {
                    if (Utils.IsUriHttpsScheme(ep.EndpointUrl!))
                    {
                        if (!string.IsNullOrEmpty(header) &&
                            !string.Equals(ep.SecurityPolicyUri, header, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        endpoint = ep;
                        break;
                    }
                }

                if (endpoint == null)
                {
                    ServiceResultException? serviceResultException = null;
                    if (input.TypeId != DataTypeIds.GetEndpointsRequest &&
                        input.TypeId != DataTypeIds.FindServersRequest &&
                        input.TypeId != DataTypeIds.FindServersOnNetworkRequest)
                    {
                        serviceResultException = new ServiceResultException(
                            StatusCodes.BadSecurityPolicyRejected,
                            "Channel can only be used for discovery.");
                    }
                    else if (length > TcpMessageLimits.DefaultDiscoveryMaxMessageSize)
                    {
                        serviceResultException = new ServiceResultException(
                            StatusCodes.BadSecurityPolicyRejected,
                            "Discovery Channel message size exceeded.");
                    }

                    if (serviceResultException != null)
                    {
                        IServiceResponse serviceResponse = EndpointBase.CreateFault(
                            m_logger,
                            input,
                            serviceResultException);
                        await WriteServiceResponseAsync(context, serviceResponse, ct)
                            .ConfigureAwait(false);
                        return;
                    }
                }

                if (input is not CreateSessionRequest &&
                    GetClientCertificateAdmissionFault(context, input) is { } requestAdmissionFault)
                {
                    await WriteServiceResponseAsync(context, requestAdmissionFault, ct).ConfigureAwait(false);
                    return;
                }

                var secureChannelContext = new SecureChannelContext(
                    ListenerId,
                    endpoint,
                    RequestEncoding.Binary,
                    context.Connection.ClientCertificate?.RawData,
                    GetTlsServerCertificate(context),
                    peerAddress: context.Connection.RemoteIpAddress)
                {
                    LocaleIds = HttpsRequestHeaders.GetLocaleIds(context.Request),
                    BasicCredentials = GetBasicCredentials(context, input)
                };

                IServiceResponse output =
                    await m_callback.ProcessRequestAsync(
                        secureChannelContext,
                        input,
                        ct).ConfigureAwait(false);

                if (!ct.IsCancellationRequested)
                {
                    await WriteServiceResponseAsync(context, output, ct).ConfigureAwait(false);
                }

                return;
            }
            catch (Exception e)
            {
                message = "HTTPSLISTENER - Unexpected error processing request.";
                m_logger.UnexpectedErrorProcessingRequest(e, message);
            }

            await WriteResponseAsync(context.Response, message, HttpStatusCode.InternalServerError)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Backward-compatible alias for <see cref="SendBinaryAsync"/>.
        /// </summary>
        public Task SendAsync(HttpContext context)
        {
            return SendBinaryAsync(context);
        }

        /// <summary>
        /// Handles HTTPS POST requests carrying an OPC UA JSON message
        /// (Part 6 §7.4.5 — <c>application/opcua+uajson</c>). JSON over
        /// HTTPS does not use the UA SecureChannel layer, so only the
        /// <see cref="MessageSecurityMode.None"/> policy is accepted;
        /// transport security is provided by TLS at the HTTPS layer.
        /// </summary>
        public async Task SendJsonAsync(HttpContext context)
        {
            context.Features.Get<IHttpsTransportAdmissionFeature>()?.Lease.CompleteHandshake();
            using HttpBodyAdmission? admission = TryAdmitHttpBody(context);
            if (admission == null)
            {
                await WriteAdmissionRejectedAsync(context).ConfigureAwait(false);
                return;
            }
            string message = string.Empty;
            CancellationToken ct = context.RequestAborted;
            try
            {
                if (m_callback == null)
                {
                    await WriteResponseAsync(
                        context.Response,
                        message,
                        HttpStatusCode.NotImplemented).ConfigureAwait(false);
                    return;
                }

                // Optional JWT extraction (same as the binary path).
                NodeId authenticationToken = NodeId.Null;
                if (context.Request.Headers.TryGetValue(
                        kAuthorizationKey,
                        out Microsoft.Extensions.Primitives.StringValues keys))
                {
                    foreach (string? value in keys)
                    {
                        if (value != null &&
                            value.StartsWith(kBearerKey, StringComparison.OrdinalIgnoreCase))
                        {
                            authenticationToken = new NodeId(
                                value[(kBearerKey.Length + 1)..].Trim(),
                                0);
                        }
                    }
                }

                IServiceRequest input;
                byte[]? payload = null;
                try
                {
                    payload = await ReadAdmittedBodyAsync(
                        context.Request,
                        m_quotas.MessageContext.MaxMessageSize,
                        admission,
                        ct).ConfigureAwait(false);
                    input = JsonRequestMapper.DecodeRequest(payload, m_quotas.MessageContext);
                }
                catch (ServiceResultException sre) when (
                    payload == null &&
                    sre.StatusCode != StatusCodes.BadRequestTooLarge &&
                    GetBodyReadFailureStatus(sre) is HttpStatusCode status)
                {
                    // An oversized body keeps its JSON fault; capacity and deadline
                    // failures are transport failures.
                    await WriteBodyReadFailureAsync(context, status).ConfigureAwait(false);
                    return;
                }
                catch (ServiceResultException sre)
                {
                    IServiceResponse fault = JsonRequestMapper.CreateFault(
                        m_logger, payload, sre, m_quotas.MessageContext);
                    await WriteJsonResponseAsync(context, fault, ct).ConfigureAwait(false);
                    return;
                }

                // The body is decoded: its buffers no longer hold reassembly capacity
                // while the request is processed.
                admission.Release();

                input.RequestHeader ??= new RequestHeader();
                if (input.RequestHeader.AuthenticationToken.IsNull &&
                    !authenticationToken.IsNull &&
                    input.TypeId != DataTypeIds.CreateSessionRequest)
                {
                    input.RequestHeader.AuthenticationToken = authenticationToken;
                }

                if (input is CreateSessionRequest &&
                    GetClientCertificateAdmissionFault(context, input) is { } createSessionAdmissionFault)
                {
                    await WriteJsonResponseAsync(context, createSessionAdmissionFault, ct).ConfigureAwait(false);
                    return;
                }

                // The JSON sub-protocol is restricted to SecurityPolicy = None
                // (Part 6 §7.4.5); pick the matching endpoint up front.
                EndpointDescription? endpoint = null;
                foreach (EndpointDescription ep in m_descriptions)
                {
                    if (ep.TransportProfileUri == Profiles.HttpsJsonTransport &&
                        ep.SecurityMode == MessageSecurityMode.None)
                    {
                        endpoint = ep;
                        break;
                    }
                }

                if (endpoint == null && !IsDiscoveryRequest(input.TypeId))
                {
                    // Fail closed (mirror the binary path): a JSON channel with no
                    // matching MessageSecurityMode.None endpoint may only be used
                    // for discovery services (Part 4 §5.4 / §5.5).
                    IServiceResponse discoveryFault = EndpointBase.CreateFault(
                        m_logger,
                        input,
                        new ServiceResultException(
                            StatusCodes.BadSecurityPolicyRejected,
                            "Channel can only be used for discovery."));
                    await WriteJsonResponseAsync(context, discoveryFault, ct).ConfigureAwait(false);
                    return;
                }

                if (input is not CreateSessionRequest &&
                    GetClientCertificateAdmissionFault(context, input) is { } requestAdmissionFault)
                {
                    await WriteJsonResponseAsync(context, requestAdmissionFault, ct).ConfigureAwait(false);
                    return;
                }

                var secureChannelContext = new SecureChannelContext(
                    ListenerId,
                    endpoint,
                    RequestEncoding.Json,
                    context.Connection.ClientCertificate?.RawData,
                    GetTlsServerCertificate(context),
                    peerAddress: context.Connection.RemoteIpAddress)
                {
                    LocaleIds = HttpsRequestHeaders.GetLocaleIds(context.Request),
                    BasicCredentials = GetBasicCredentials(context, input)
                };

                IServiceResponse output = await m_callback
                    .ProcessRequestAsync(secureChannelContext, input, ct)
                    .ConfigureAwait(false);

                if (!ct.IsCancellationRequested)
                {
                    await WriteJsonResponseAsync(context, output, ct).ConfigureAwait(false);
                }
                return;
            }
            catch (Exception e)
            {
                message = "HTTPSLISTENER - Unexpected error processing JSON request.";
                m_logger.UnexpectedErrorProcessingRequest(e, message);
            }

            await WriteResponseAsync(context.Response, message, HttpStatusCode.InternalServerError)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The Basic credentials of a request that names no Session and has no Access Token.
        /// Like the Bearer token, they are not used to create a Session.
        /// </summary>
        private static UserNameIdentityTokenHandler? GetBasicCredentials(
            HttpContext context,
            IServiceRequest request)
        {
            return request.RequestHeader.AuthenticationToken.IsNull &&
                request.TypeId != DataTypeIds.CreateSessionRequest
                ? HttpsRequestHeaders.GetBasicCredentials(context.Request)
                : null;
        }

        /// <summary>
        /// Applies the same mutual-TLS admission to binary and JSON service requests.
        /// The TLS handshake validates a presented leaf; discovery may omit it.
        /// </summary>
        private ServiceFault? GetClientCertificateAdmissionFault(HttpContext context, IServiceRequest request)
        {
            if (!m_mutualTlsEnabled || IsDiscoveryRequest(request.TypeId))
            {
                return null;
            }

            NodeId authenticationToken = NodeId.Null;
            if (request.RequestHeader != null)
            {
                authenticationToken = request.RequestHeader.AuthenticationToken;
            }

            if (request is not CreateSessionRequest &&
                (authenticationToken.IsNull || authenticationToken.TryGetValue(out string _)))
            {
                // Session-less calls authenticate anonymous identities and access tokens in SessionManager.
                return null;
            }

            byte[]? tlsCertificate = context.Connection.ClientCertificate?.RawData;
            if (tlsCertificate != null &&
                (request is not CreateSessionRequest create ||
                    IsLeafOfCertificateChain(tlsCertificate, create.ClientCertificate)))
            {
                return null;
            }

            return EndpointBase.CreateFault(
                m_logger,
                request,
                new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "A TLS client certificate matching the application certificate is required."));
        }

        /// <summary>
        /// Handles WebSocket upgrade requests for the WSS transport
        /// (Part 6 §7.5). Negotiates the <c>opcua+uacp</c> sub-protocol
        /// (binary + UASC SecureChannel), JSON, or OpenAPI. Physical upgrades
        /// reserve admission capacity before upgrade or bearer validation.
        /// </summary>
        public async Task AcceptWebSocketAsync(HttpContext context)
        {
            // m_callback is null when this listener was opened in
            // reverse-connect mode (the listener side does not service
            // inbound UASC requests; it just hands off the established
            // WebSocket to the awaiting client via ConnectionWaiting).
            if (m_callback == null && !m_reverseConnectListener)
            {
                await WriteResponseAsync(
                    context.Response,
                    "HTTPSLISTENER - listener is not open.",
                    HttpStatusCode.NotImplemented).ConfigureAwait(false);
                return;
            }

            string? selected = SelectWebSocketSubProtocol(context);
            if (selected == null)
            {
                await WriteResponseAsync(
                    context.Response,
                    "HTTPSLISTENER - no supported WebSocket sub-protocol requested. " +
                    "Use 'opcua+uacp', 'opcua+uajson', 'opcua+openapi', or 'opcua+openapi+<accesstoken>'.",
                    HttpStatusCode.BadRequest).ConfigureAwait(false);
                return;
            }
            EndPoint? remoteEndpoint = MakeEndpoint(
                context.Connection.RemoteIpAddress,
                context.Connection.RemotePort);
            IHttpsTransportAdmissionFeature? physical = context.Features.Get<IHttpsTransportAdmissionFeature>();
            if (physical != null)
            {
                if (context.Request.Protocol.StartsWith("HTTP/1.", StringComparison.Ordinal))
                {
                    // The upgrade takes over the connection, so the socket is
                    // what the connection's lease accounts for.
                    await AcceptAdmittedWebSocketAsync(context, selected, physical.Lease).ConfigureAwait(false);
                    return;
                }
                // An HTTP/2 connection carries many streams. Each WebSocket is
                // admitted, counted, reclaimed and aborted on its own lease:
                // sharing the connection's lease would count a hundred sockets
                // as one and let its close end only the last of them.
                physical.Lease.CompleteHandshake();
            }
            // The stream is counted in the scope that counts its connection.
            // On a shared host that is the scope of the host, where the
            // HTTP/1.1 WebSockets of all its listeners are counted too: a
            // scope of its own would admit MaxChannelCount sockets a second time.
            UaScConnectionAdmission? admission = physical?.Lease.Owner ?? m_admission;
            Func<bool>? reclaim = physical?.SharedReclaimCapacity ?? GetReclaimCallback();
            Func<bool, bool>? reclaimIdle = GetIdleConnectionReclaimer(
                physical != null ? physical.Connections : m_reverseConnectListener ? null : m_httpConnections);
            if (admission == null ||
                !admission.TryAcquire(
                    remoteEndpoint, out UaScConnectionAdmission.Lease? lease, reclaim, reclaimIdle))
            {
                await WriteAdmissionRejectedAsync(context).ConfigureAwait(false);
                return;
            }
            using (lease)
            {
                lease.SetAbortAction(context.Abort);
                context.RequestAborted.ThrowIfCancellationRequested();
                await AcceptAdmittedWebSocketAsync(context, selected, lease).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Called when an UpdateCertificate event occurred. Performs the
        /// soft fan-out (refresh validator, registry, and per-endpoint
        /// blobs); see <see cref="CloseChannelsForCertificateAsync"/> for the
        /// post-ApplyChanges connection teardown that actually rebinds
        /// the Kestrel TLS certificate.
        /// </summary>
        public void CertificateUpdate(
            ICertificateValidatorEx validator,
            ICertificateRegistry serverCertificates)
        {
            m_quotas.CertificateValidator = validator;
            m_serverCertProvider = serverCertificates;

            foreach (EndpointDescription description in m_descriptions)
            {
                ServerBase.SetServerCertificateInEndpointDescription(
                    description,
                    serverCertificates,
                    false,
                    m_quotas.SecurityPolicyRegistry);
            }
        }

        /// <inheritdoc/>
        public async ValueTask<IReadOnlyList<string>> CloseChannelsForCertificateAsync(
            Certificate oldCertificate,
            CancellationToken ct = default)
        {
            if (oldCertificate == null)
            {
                throw new ArgumentNullException(nameof(oldCertificate));
            }

            // Nothing to do if the listener was never opened. This keeps
            // the call safe to invoke unconditionally from the
            // ServerConfigurationService fan-out.
            if (m_descriptions == null)
            {
                return [];
            }

            // The TLS certificate did not change: another certificate slot was
            // rotated, or the certificate was restored before this cut ran.
            // Only the SecureChannels that use the old certificate are affected.
            if (IsTlsCertificateCurrent())
            {
                return CloseSecureChannelsForCertificate(oldCertificate.Thumbprint);
            }

            // HTTPS owns the server certificate at the Kestrel / HTTP.sys
            // listener level, so we can't surgically close individual TLS
            // connections without restarting the host. Per OPC UA Part 12
            // §7.10.9 a StopAsync()/StartAsync() cycle satisfies the
            // "force renegotiate" requirement; existing Sessions remain
            // valid and the client's reconnect logic re-binds them over
            // the freshly-issued TLS endpoint.
            //
            // A shared host serves one TLS certificate for every listener on
            // its (host, port): rotate it at host level. A stop / start of
            // only this listener would leave the host on the old certificate
            // for the other listeners and could not rebind the port.
            if (m_sharedHostLease != null && m_pinnedServerCert != null && EndpointUrl != null)
            {
                var hostKey = new SharedHostKey(EndpointUrl.Host, EndpointUrl.Port);
                using (CertificateEntry? current = m_serverCertProvider
                    .AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Https))
                {
                    if (current != null &&
                        await SharedKestrelHostRegistry.Instance.IsServingCertificateAsync(
                            hostKey, this, current.Certificate.Thumbprint, ct).ConfigureAwait(false))
                    {
                        // Another listener rotated the host already, and clients may
                        // have connected to it since. Only follow with the pinned
                        // certificate. The outbound connections still present the
                        // previous one and are closed before it is released.
                        CloseReverseConnections();
                        PrepareTlsCertificate();
                        m_tlsRotationIncomplete = false;
                        return CloseSecureChannelsForCertificate(oldCertificate.Thumbprint);
                    }
                }

                // Closed before PrepareTlsCertificate releases the pinned
                // certificate the reverse transports present.
                CloseActiveConnections();

                // Keep the previous TLS certificate so the registry can restart
                // the shared host with it when the new host fails to start.
                using Certificate previousCertificate = m_pinnedServerCert.AddRef();
                m_tlsRotationIncomplete = true;
                PrepareTlsCertificate();
                bool rotated = await SharedKestrelHostRegistry.Instance.RotateCertificateAsync(
                    hostKey,
                    this,
                    BuildSharedHostInstance,
                    m_pinnedServerCertX509!.Thumbprint,
                    accessor => BuildSharedHostInstance(accessor, previousCertificate),
                    ct).ConfigureAwait(false);
                m_tlsRotationIncomplete = false;
                if (rotated)
                {
                    return [];
                }
            }

            await StopAsync(ct).ConfigureAwait(false);
            await StartAsync(ct).ConfigureAwait(false);

            // The HTTPS listener does not track per-channel ids that map
            // to OPC UA SecureChannels (the binding is request-scoped via
            // HTTP), so there is nothing meaningful to return for
            // diagnostics here.
            return [];
        }

        /// <summary>
        /// Whether the TLS certificate the host serves is the one a restart would use.
        /// </summary>
        private bool IsTlsCertificateCurrent()
        {
            if (m_pinnedServerCert == null || m_tlsRotationIncomplete)
            {
                return false;
            }
            using CertificateEntry? current = m_serverCertProvider
                .AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Https);
            return string.Equals(
                current?.Certificate.Thumbprint,
                m_pinnedServerCert.Thumbprint,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Closes the accepted and outbound WebSocket SecureChannels that use the
        /// replaced server certificate and returns their global channel ids.
        /// </summary>
        private List<string> CloseSecureChannelsForCertificate(string oldThumbprint)
        {
            TcpListenerChannel[] channels = [.. m_wssChannels.Values, .. m_reverseConnectChannels.Keys];
            var closed = new List<string>(channels.Length);
            foreach (TcpListenerChannel channel in channels)
            {
                try
                {
                    if (channel.TryCloseForCertificateRotation(
                            oldThumbprint, m_serverCertProvider, out string? globalChannelId) &&
                        !string.IsNullOrEmpty(globalChannelId))
                    {
                        closed.Add(globalChannelId!);
                    }
                }
                catch (Exception ex)
                {
                    // Failure to close one channel must not keep the others open.
                    m_logger.WssCertificateRotationCloseFailed(ex, channel.GlobalChannelId);
                }
            }
            return closed;
        }

        /// <inheritdoc/>
        async ValueTask<IReadOnlyList<string>>
            ITransportListenerPeerCertificateRotation.CloseChannelsForUntrustedPeersAsync(
                Func<Certificate, CancellationToken, ValueTask<bool>> isPeerTrustedAsync,
                CancellationToken ct)
        {
            if (isPeerTrustedAsync == null)
            {
                throw new ArgumentNullException(nameof(isPeerTrustedAsync));
            }
            ArrayOf<string> closed = await CloseChannelsForUntrustedPeerChainsAsync(
                (chain, token) => isPeerTrustedAsync(chain[0], token), ct).ConfigureAwait(false);
            return closed.ToArray() ?? [];
        }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<string>> CloseChannelsForUntrustedPeerChainsAsync(
            Func<CertificateCollection, CancellationToken, ValueTask<bool>> isPeerTrustedAsync,
            CancellationToken ct = default)
        {
            if (isPeerTrustedAsync == null)
            {
                throw new ArgumentNullException(nameof(isPeerTrustedAsync));
            }
            TcpListenerChannel[] channels = [.. m_wssChannels.Values, .. m_reverseConnectChannels.Keys];
            var closed = new List<string>(channels.Length);
            foreach (TcpListenerChannel channel in channels)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using CertificateCollection? chain = channel.SnapshotClientCertificateChainForRevalidation();
                    if (chain == null || await isPeerTrustedAsync(chain, ct).ConfigureAwait(false))
                    {
                        continue;
                    }
                    if (channel.CloseForUntrustedPeerCertificate(out string? globalChannelId) &&
                        !string.IsNullOrEmpty(globalChannelId))
                    {
                        closed.Add(globalChannelId);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    m_logger.WssPeerTrustRevalidationFailed(ex, channel.GlobalChannelId);
                }
            }
            return closed.ToArrayOf();
        }

        /// <summary>
        /// Asynchronously releases the shared-host lease and shuts down the
        /// owned Kestrel host before the synchronous cleanup runs.
        /// </summary>
        protected virtual async ValueTask DisposeAsyncCore()
        {
            // release requests held at the gate of a listener that never opened.
            lock (m_acceptLock)
            {
                m_acceptGate.TrySetResult(false);
            }
            Volatile.Write(ref m_admissionStopped, 1);
            try
            {
                m_admission?.Stop();
            }
            catch (AggregateException ex)
            {
                m_logger.WssAdmissionStopFailed(ex);
            }
            ConnectionStatusChanged = null;
            ConnectionWaiting = null;

            // Drain outbound reverse-connect channels first so the
            // ServerCertificateChain handles loaded during the asymmetric
            // ChannelOpen handshake are released before m_pinnedServerCert.
            CloseActiveConnections();

            SharedHostLease? lease = m_sharedHostLease;
            m_sharedHostLease = null;
            if (lease != null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }

#if NET8_0_OR_GREATER
            IHost? host = m_host;
#else
            IWebHost? host = m_host;
#endif
            m_host = null;
            if (host != null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await host.StopAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort shutdown.
                }
                host.Dispose();
            }
        }

        /// <summary>
        /// Closes this listener's admitted WebSocket upgrades and disposes its
        /// outbound reverse-connect channels. Used by teardown and by
        /// certificate rotation (Part 12 7.10.9), which must cut the channels
        /// even when the shared host keeps serving the same TLS certificate.
        /// </summary>
        private void CloseActiveConnections()
        {
            foreach (UaScConnectionAdmission.Lease upgrade in m_activeUpgrades.Keys)
            {
                try
                {
                    upgrade.Close();
                }
                catch (Exception ex)
                {
                    m_logger.WssAdmissionStopFailed(ex);
                }
            }
            CloseReverseConnections();
        }

        /// <summary>
        /// Disposes the outbound reverse-connect channels of this listener.
        /// </summary>
        private void CloseReverseConnections()
        {
            // Snapshot the set under the concurrent dictionary's enumerator
            // contract; status callbacks of the disposed channels no longer
            // find them in the set and so do not dispose them twice.
            TcpServerChannel[] reverseChannels = [.. m_reverseConnectChannels.Keys];
            foreach (TcpServerChannel channel in reverseChannels)
            {
                if (!m_reverseConnectChannels.TryRemove(channel, out _))
                {
                    continue;
                }
                try
                {
                    channel.Dispose();
                }
                catch
                {
                    // best-effort; teardown must continue regardless.
                }
            }
        }

        /// <summary>
        /// An overrideable version of the Dispose. Unmanaged-resource
        /// cleanup only; the async path (<see cref="DisposeAsyncCore"/>)
        /// handles the shared-host lease and the owned Kestrel host.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_pinnedServerCertX509?.Dispose();
                m_pinnedServerCertX509 = null;
                m_pinnedServerCert?.Dispose();
                m_pinnedServerCert = null;
            }
        }

        internal byte[] ServerChannelCertificate { get; set; } = [];

        /// <summary>
        /// The certificate the TLS connection of the request was accepted with. On a
        /// shared host that another listener rotated, it can be newer than
        /// <see cref="ServerChannelCertificate"/>, which follows at the next cut.
        /// </summary>
        private byte[] GetTlsServerCertificate(HttpContext context)
        {
            return context.Features.Get<IHttpsTransportAdmissionFeature>()?.ServerCertificate ??
                ServerChannelCertificate;
        }

        /// <summary>
        /// Per-listener collection of startup contributors propagated from
        /// the originating <see cref="HttpsServiceHost"/>. Invoked by
        /// <see cref="Startup.Configure(IApplicationBuilder, HttpsTransportListener)"/>
        /// between <c>UseWebSockets()</c> and the terminal binary / JSON
        /// dispatcher so additional middleware (e.g. REST MVC) can mount
        /// into the same Kestrel host.
        /// </summary>
        internal IReadOnlyList<IHttpsListenerStartupContributor> StartupContributors { get; set; }
            = [];

        /// <summary>
        /// The transport callback wired in by
        /// <see cref="OpenAsync(Uri, TransportListenerSettings, ITransportListenerCallback, CancellationToken)"/>.
        /// Exposed to <see cref="IHttpsListenerStartupContributor"/>
        /// implementations so they can forward requests through the same
        /// dispatcher used by the binary / JSON paths.
        /// </summary>
        internal ITransportListenerCallback? Callback => m_callback;

        /// <summary>
        /// The encoding context (namespace / server tables, quotas,
        /// telemetry) populated by
        /// <see cref="OpenAsync(Uri, TransportListenerSettings, ITransportListenerCallback, CancellationToken)"/>.
        /// Available to <see cref="IHttpsListenerStartupContributor"/>
        /// implementations after the listener is opened.
        /// </summary>
        internal IServiceMessageContext? MessageContext => m_quotas?.MessageContext;

        /// <summary>
        /// The endpoint descriptions advertised by this listener,
        /// populated by
        /// <see cref="OpenAsync(Uri, TransportListenerSettings, ITransportListenerCallback, CancellationToken)"/>.
        /// Available to <see cref="IHttpsListenerStartupContributor"/>
        /// implementations so they can pick a default endpoint
        /// (typically the first <see cref="MessageSecurityMode.None"/>
        /// HTTPS entry) for context construction.
        /// </summary>
        internal IReadOnlyList<EndpointDescription>? Descriptions => m_descriptions;

        /// <summary>
        /// Optional WSS <c>opcua+openapi+&lt;accesstoken&gt;</c> bearer-
        /// token validator. Registered by
        /// <see cref="IHttpsListenerStartupContributor"/> implementations
        /// (e.g. the WebApi contributor) so the listener can validate
        /// the bearer token presented in the WebSocket sub-protocol name
        /// against the application's auth scheme (JwtBearer) before
        /// accepting the upgrade. The callback receives the
        /// <see cref="HttpContext"/> and the raw access token; it must
        /// return <c>true</c> if the token authenticates and is authorized,
        /// <c>false</c> otherwise. It may complete the response on authorization failure.
        /// When no validator is registered the listener
        /// fail-closed rejects every bearer-prefix sub-protocol upgrade
        /// (so unconfigured deployments cannot silently accept tokens).
        /// </summary>
        internal Func<HttpContext, string, Task<bool>>? WssBearerTokenValidator { get; set; }

        /// <summary>
        /// Optional authenticator of the plain <c>opcua+openapi</c>
        /// WebSocket upgrade. Registered by the WebApi contributor when
        /// the application opted into REST authentication, so the upgrade
        /// is held to the same credential as the REST routes (the route
        /// authorization never sees the upgrade, which the terminal
        /// dispatcher handles). It returns <c>true</c> when the request
        /// authenticated and is authorized; otherwise it has answered the
        /// request (401 with the scheme challenges, or 403) and returns
        /// <c>false</c>. When it is not registered no HTTP-level
        /// authentication is configured and the upgrade is accepted.
        /// </summary>
        internal Func<HttpContext, Task<bool>>? WssOpenApiUpgradeAuthenticator { get; set; }

        /// <summary>
        /// Optional mapping of the principal authenticated on an
        /// <c>opcua+openapi</c> WebSocket upgrade to the OPC UA identity
        /// published on <see cref="SecureChannelContext.UpstreamIdentity"/>
        /// of the channel, the same hook the REST routes use.
        /// </summary>
        internal Func<HttpContext, IUserIdentity?>? WssOpenApiIdentityResolver { get; set; }

        /// <summary>
        /// The clock against which the credential expiry of an
        /// <c>opcua+openapi</c> WebSocket is checked and enforced.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>
        /// Holds physical connection admission through the host pipeline and releases it after transport closure.
        /// </summary>
        internal static async Task RunHttpsConnectionAsync(
            ConnectionContext connection,
            ConnectionDelegate next,
            UaScConnectionAdmission? admission,
            Func<bool>? tryReclaimCapacity = null,
            Func<bool>? sharedReclaimCapacity = null,
            HttpConnectionActivityRegistry? httpConnections = null,
            byte[]? serverCertificate = null)
        {
            if (connection == null)
            {
                throw new ArgumentNullException(nameof(connection));
            }
            if (next == null)
            {
                throw new ArgumentNullException(nameof(next));
            }
#if NET8_0_OR_GREATER
            EndPoint? remote = connection.RemoteEndPoint;
#else
            Microsoft.AspNetCore.Http.Features.IHttpConnectionFeature? endpoints =
                connection.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpConnectionFeature>();
            EndPoint? remote = MakeEndpoint(endpoints?.RemoteIpAddress, endpoints?.RemotePort ?? 0);
#endif
            if (admission == null)
            {
                connection.Abort();
                return;
            }
            bool admitted = admission.TryAcquire(
                remote,
                out UaScConnectionAdmission.Lease? lease,
                tryReclaimCapacity,
                GetIdleConnectionReclaimer(httpConnections));
            using UaScConnectionAdmission.Lease? retainedConnection = lease;
            if (!admitted || lease == null)
            {
                connection.Abort();
                return;
            }
            HttpConnectionActivity? activity = null;
            try
            {
                lease.SetAbortAction(connection.Abort);
                // Tracked so that the connection can be reclaimed while it has
                // no request in flight, including the TLS handshake and the
                // keep-alive time between requests.
                activity = httpConnections?.Register(lease);
                connection.Features.Set<IHttpsTransportAdmissionFeature>(
                    new HttpsTransportAdmissionFeature(
                        lease, sharedReclaimCapacity, activity, httpConnections, serverCertificate));
                await next(connection).ConfigureAwait(false);
            }
            finally
            {
                if (activity != null)
                {
                    httpConnections!.Unregister(activity);
                }
                lease.ReleaseAfterTransportClosed();
                await lease.WaitForCloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Releases startup capacity for ordinary HTTP requests; WebSockets complete their own handshake.
        /// </summary>
        internal static void CompleteHttpHandshake(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Features.Get<IHttpsTransportAdmissionFeature>()?.Lease.CompleteHandshake();
            }
        }

        /// <summary>
        /// First middleware of every request: completes the HTTP startup
        /// handshake and keeps the connection from being reclaimed while the
        /// request, or the WebSocket it upgrades to, is in flight.
        /// </summary>
        internal static Task RunHttpRequestAsync(HttpContext context, Func<Task> next)
        {
#if NET8_0_OR_GREATER
            WebApi.WssValidationResponses.EnterListener(context);
            if (context.WebSockets.IsWebSocketRequest &&
                IsOpenApiBearerProtocol(SelectWebSocketSubProtocol(context)))
            {
                // Items of unknown origin may already include grants from a startup filter.
                WssRequestItemsSnapshot.GetOrCreate(context);
            }
#endif
            CompleteHttpHandshake(context);
            HttpConnectionActivity? activity = context.Features.Get<IHttpsTransportAdmissionFeature>()?.Activity;
            if (activity == null)
            {
                return next();
            }
            if (!activity.TryBeginRequest())
            {
                // The connection was reclaimed while the request headers arrived.
                context.Abort();
                return Task.CompletedTask;
            }
            return RunTrackedHttpRequestAsync(context, activity, next);
        }

        /// <summary>
        /// Runs a request counted as in flight on its connection until its
        /// response is complete.
        /// </summary>
        /// <remarks>
        /// The pipeline returning does not complete the response: the host
        /// still writes its end (the HTTP/1.1 chunk terminator, the HTTP/2
        /// END_STREAM). Reclaiming the connection before that would truncate
        /// the response of a request that was executed.
        /// </remarks>
        private static async Task RunTrackedHttpRequestAsync(
            HttpContext context,
            HttpConnectionActivity activity,
            Func<Task> next)
        {
            var request = new TrackedHttpRequest(activity);
            IHttpResponseFeature? response = context.Features.Get<IHttpResponseFeature>();
            response?.OnCompleted(TrackedHttpRequest.EndAsync, request);
            try
            {
                await next().ConfigureAwait(false);
            }
            finally
            {
                // Without a response feature nothing reports completion, and an
                // aborted request may not complete its response.
                if (response == null || context.RequestAborted.IsCancellationRequested)
                {
                    request.End();
                }
            }
        }

        /// <summary>
        /// Ends a tracked request exactly once, from the response completion
        /// or from an aborted pipeline.
        /// </summary>
        private sealed class TrackedHttpRequest(HttpConnectionActivity activity)
        {
            /// <summary>
            /// Response completion callback.
            /// </summary>
            public static Task EndAsync(object state)
            {
                ((TrackedHttpRequest)state).End();
                return Task.CompletedTask;
            }

            /// <summary>
            /// Marks the request ended on its connection once.
            /// </summary>
            public void End()
            {
                if (Interlocked.Exchange(ref m_ended, 1) == 0)
                {
                    activity.EndRequest();
                }
            }

            private int m_ended;
        }

        internal static bool ValidateClientCertificateWithUaValidator(
            ICertificateValidatorEx? certificateValidator,
            X509Certificate2? clientCertificate,
            X509Chain? chain,
            SslPolicyErrors sslPolicyErrors)
        {
            if (clientCertificate == null)
            {
                return sslPolicyErrors == SslPolicyErrors.None;
            }

            if (certificateValidator == null)
            {
                return false;
            }

            try
            {
                using CertificateCollection validationChain = CertificateValidationHelpers
                    .BuildValidationCertificateCollection(clientCertificate, chain);
                // CA2025: the TLS ClientCertificateValidation callback is
                // synchronous by contract on every supported TFM, so the async UA
                // validator is bridged with GetAwaiter().GetResult(); the validation
                // chain remains alive across the wait. The call is a single bounded
                // chain validation but blocks a handshake thread.
                // TODO: replace with a non-blocking validation bridge to remove the
                // thread-pool-starvation risk under connection floods.
#pragma warning disable CA2025
                CertificateValidationResult result = certificateValidator
                    .ValidateAsync(
                        validationChain,
                        TrustListIdentifier.Https,
                        ct: default)
                    .GetAwaiter()
                    .GetResult();
#pragma warning restore CA2025
                return result.IsValid;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Disposes naturally closed reverse channels and forwards their status to listener subscribers.
        /// </summary>
        private void OnReverseConnectChannelStatusChanged(
            TcpServerChannel channel,
            ServiceResult status,
            bool closed)
        {
            if (closed && m_reverseConnectChannels.TryRemove(channel, out _))
            {
                // The natural-close path (transport tore down independent
                // of listener teardown) is the only opportunity to dispose
                // the channel because there's no other owner: the listener
                // doesn't hold a strong reference outside the tracking set,
                // and SetRequestReceivedCallback wires the channel into the
                // request pipeline but never disposes it. Releases the
                // ServerCertificateChain handles loaded during the
                // asymmetric ChannelOpen.
                try
                {
                    channel.Dispose();
                }
                catch
                {
                    // best-effort.
                }
            }
            ConnectionStatusChanged?.Invoke(
                this,
                new ConnectionStatusEventArgs(channel.ReverseConnectionUrl!, status, closed));
        }

        /// <summary>
        /// Completion callback for the WSS reverse-hello handshake.
        /// </summary>
        private void OnHttpsReverseHelloComplete(IAsyncResult result)
        {
            var channel = (TcpServerChannel?)result.AsyncState;
            try
            {
                channel!.EndReverseConnect(result);
                if (m_callback != null)
                {
                    channel.SetRequestReceivedCallback(
                        new TcpChannelRequestEventHandler(OnRequestReceivedAsync));
                    channel.SetReportOpenSecureChannelAuditCallback(
                        new ReportAuditOpenSecureChannelEventHandler(
                            OnReportAuditOpenSecureChannelEvent));
                    channel.SetReportCloseSecureChannelAuditCallback(
                        new ReportAuditCloseSecureChannelEventHandler(
                            OnReportAuditCloseSecureChannelEvent));
                    channel.SetReportCertificateAuditCallback(
                        new ReportAuditCertificateEventHandler(OnReportAuditCertificateEvent));
                }
                channel = null; // ownership transferred to the channel registry
            }
            catch (Exception e)
            {
                m_logger.ReverseConnectHandshakeFailed(e);
                ConnectionStatusChanged?.Invoke(
                    this,
                    new ConnectionStatusEventArgs(
                        channel!.ReverseConnectionUrl!,
                        new ServiceResult(e),
                        true));
            }
            finally
            {
                if (channel != null)
                {
                    m_reverseConnectChannels.TryRemove(channel, out _);
                }
                channel?.Dispose();
            }
        }

        /// <summary>
        /// Builds a Kestrel <see cref="IHost"/> configured as the
        /// SHARED host for the (host, port) the listener is bound to.
        /// Used by <see cref="SharedKestrelHostRegistry"/> via the
        /// <c>hostFactory</c> callback when no existing host is found
        /// for the key.
        /// </summary>
        private IHost BuildSharedHostInstance(SharedHostAccessor accessor)
        {
            return BuildSharedHostInstance(accessor, m_pinnedServerCert!);
        }

        /// <summary>
        /// Builds the shared host serving <paramref name="tlsCertificate"/>,
        /// e.g. the previous certificate when a rotation is rolled back.
        /// </summary>
#pragma warning disable CA1859 // the registry takes an IHost factory on every target
        private IHost BuildSharedHostInstance(SharedHostAccessor accessor, Certificate tlsCertificate)
#pragma warning restore CA1859
        {
#if NET8_0_OR_GREATER
            return new HostBuilder()
                .ConfigureWebHostDefaults(builder => ConfigureSharedWebHost(builder, accessor, tlsCertificate))
                .Build();
#else
            // Legacy WebHostBuilder.Start() can't be split into Build+Start; use
            // Build() on the IWebHost equivalent and start in AttachAndStart.
            var sharedHostBuilder = new WebHostBuilder();
            ConfigureSharedWebHost(sharedHostBuilder, accessor, tlsCertificate);
            IWebHost webHost = sharedHostBuilder.UseUrls(Utils.ReplaceLocalhost(EndpointUrl.ToString())).Build();
            return new WebHostAsIHost(webHost);
#endif
        }

        /// <summary>
        /// Configures the underlying <see cref="IWebHostBuilder"/> for a
        /// SHARED host (uses <see cref="SharedHostStartup"/> + path-prefix
        /// routing). The TLS cert + Kestrel listen-options are taken from
        /// this listener's pinned state, established by
        /// <see cref="PrepareTlsCertificate"/>.
        /// </summary>
#pragma warning disable CA1859 // see ConfigureWebHost rationale
        private void ConfigureSharedWebHost(
            IWebHostBuilder webHostBuilder,
            SharedHostAccessor accessor,
            Certificate tlsCertificate)
#pragma warning restore CA1859
        {
            UaScConnectionAdmission physicalAdmission = m_admission!.CreateIndependentScope();
            // The host's connections share the server's connection capacity with
            // the other listeners, which may need to reclaim one of them. The
            // reclaimer is registered when the host starts, so that a host whose
            // construction fails leaves no registration behind.
            Func<bool>? sharedCapacityReclaimer = m_reverseConnectListener
                ? null
                : () => TryReclaimSharedCapacity(accessor);

            // The shared host owns its own copy of the TLS certificate: it can
            // outlive this listener (other listeners keep it alive), so it must
            // not serve the listener's pinned instance that Dispose releases.
            X509Certificate2 hostCertificate = tlsCertificate.AsX509Certificate2();
            accessor.Instance!.OwnCertificate(hostCertificate);
            var httpsOptions = new HttpsConnectionAdapterOptions
            {
                // TLS-layer revocation is intentionally disabled: certificate
                // revocation (CRL) is enforced by the UA CertificateValidator in
                // ValidateClientCertificate, consistent with the raw-TCP UA
                // transport, to avoid duplicate / inconsistent checks.
                CheckCertificateRevocation = false,
                // HttpsMutualTls=true enables mTLS — Kestrel REQUESTS but does
                // not REQUIRE a client cert at the TLS handshake. Requiring the
                // cert at TLS time would block the discovery client (which
                // legitimately has no cert until after discovery) and the binary
                // UASC HTTPS path (which authenticates at the UA SecureChannel
                // layer, not at TLS). REST / WebApi clients that opt into
                // AddWebApiMutualTlsAuth() are enforced at the authorization
                // layer (RequireAuthorization) instead.
                ClientCertificateMode = m_mutualTlsEnabled
                    ? ClientCertificateMode.AllowCertificate
                    : ClientCertificateMode.NoCertificate,
                ServerCertificate = hostCertificate,
                ClientCertificateValidation = ValidateClientCertificate,
                SslProtocols = SslProtocols.None
            };

            UriHostNameType hostType = Uri.CheckHostName(EndpointUrl.Host);
            if (hostType is UriHostNameType.Dns or UriHostNameType.Unknown or UriHostNameType.Basic)
            {
                webHostBuilder.UseKestrel(options =>
                    options.ListenAnyIP(
                        EndpointUrl.Port,
                        listenOptions => ConfigureHttpsAdmission(
                            listenOptions,
                            httpsOptions,
                            physicalAdmission,
                            () => TryReclaimSharedWebSocket(accessor),
                            accessor.Instance!.HttpConnections)));
            }
            else
            {
                var ipAddress = IPAddress.Parse(EndpointUrl.Host);
                webHostBuilder.UseKestrel(options =>
                    options.Listen(
                        ipAddress,
                        EndpointUrl.Port,
                        listenOptions => ConfigureHttpsAdmission(
                            listenOptions,
                            httpsOptions,
                            physicalAdmission,
                            () => TryReclaimSharedWebSocket(accessor),
                            accessor.Instance!.HttpConnections)));
            }

            webHostBuilder.UseContentRoot(Directory.GetCurrentDirectory())
                .ConfigureServices(services =>
            {
                services.AddSingleton(accessor);
                services.AddSingleton<IHostedService>(
                    new AdmissionHostLifetime(physicalAdmission, m_logger, sharedCapacityReclaimer));
                ConfigureContributorServices(services);
            });
            webHostBuilder.UseStartup<SharedHostStartup>();
        }

        /// <summary>
        /// Describes the settings a shared Kestrel host takes from this
        /// listener, including the middleware contributors, which may be
        /// assigned after the listener was opened.
        /// </summary>
        /// <remarks>
        /// Contributors are identified by instance, not only by type: the
        /// shared host registers services from the first listener's
        /// contributors only, so a listener whose contributor instance
        /// carries different services (for example the REST
        /// authentication of another application container) must not
        /// reuse that host.
        /// </remarks>
        internal string GetSharedHostSettings()
        {
            var contributors = new List<string>(StartupContributors.Count);
            foreach (IHttpsListenerStartupContributor contributor in StartupContributors)
            {
                string id = s_contributorIds.GetValue(
                    contributor,
                    static _ => Interlocked.Increment(ref s_nextContributorId)
                        .ToString(CultureInfo.InvariantCulture));
                contributors.Add((contributor.GetType().FullName ?? contributor.GetType().Name) + "#" + id);
            }
            return m_sharedHostSettings + ";contributors=" + string.Join(",", contributors);
        }

        private static readonly ConditionalWeakTable<IHttpsListenerStartupContributor, string> s_contributorIds =
#if NET8_0_OR_GREATER
            [];
#else
            new();
#endif
        private static long s_nextContributorId;

        /// <summary>
        /// Starts a dedicated host when no compatible shared host can serve the listener.
        /// </summary>
        private async ValueTask StartOwnHostAsync(CancellationToken ct)
        {
#if NET8_0_OR_GREATER
            m_host = new HostBuilder()
                .ConfigureWebHostDefaults(ConfigureWebHost)
                .Build();
            await m_host.StartAsync(ct).ConfigureAwait(false);
#else
            var hostBuilder = new WebHostBuilder();
            ConfigureWebHost(hostBuilder);
            m_host = hostBuilder.Start(Utils.ReplaceLocalhost(EndpointUrl.ToString()));
            await Task.CompletedTask.ConfigureAwait(false);
#endif
        }

        /// <summary>
        /// Resolves and pins the TLS certificate the listener will use.
        /// Sets <c>m_pinnedServerCert</c>, <c>m_pinnedServerCertX509</c>
        /// and <see cref="ServerChannelCertificate"/>; safe to call
        /// before either the shared-host or own-host path runs.
        /// </summary>
        private void PrepareTlsCertificate()
        {
            // prepare the server TLS certificate. AcquireApplicationCertificateBySecurityPolicy
            // returns a caller-owned entry; take an independent handle on the
            // certificate so this listener owns it for its full lifetime,
            // independent of the entry (disposed below) and of any concurrent
            // registry hot-update that would otherwise free the OS handle
            // Kestrel still holds.
            using CertificateEntry? instanceEntry = m_serverCertProvider
                .AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Https);
            Certificate? serverCertificate = instanceEntry?.Certificate?.AddRef();
            try
            {
                // Create a copy of the certificate with the private key on platforms
                // which default to the ephemeral KeySet. Also a new certificate must be reloaded.
                // If the key fails to copy, its probably a non exportable key from the X509Store.
                // Then we can use the original certificate, the private key is already in the key store.
                using Certificate copy = X509Utils.CreateCopyWithPrivateKey(serverCertificate!, false);
                if (!ReferenceEquals(copy, serverCertificate))
                {
                    serverCertificate!.Dispose();
                    // Take an owned handle over the copy's core; the 'using
                    // copy' handle is released at block end, so capturing
                    // AddRef()'s result (rather than aliasing 'copy' and
                    // discarding the AddRef) keeps the core alive without
                    // leaking a handle.
                    serverCertificate = copy.AddRef();
                }
            }
            catch (CryptographicException ce)
            {
                m_logger.PrivateKeyCopyDenied(ce.Message);
            }
            // pin the cert for the lifetime of the listener so that the
            // OS-level private key handle backing the Kestrel-held
            // X509Certificate2 cannot be invalidated by a concurrent cert
            // reload elsewhere in the process.
            m_pinnedServerCert?.Dispose();
            m_pinnedServerCert = serverCertificate;
            m_pinnedServerCertX509?.Dispose();
            m_pinnedServerCertX509 = serverCertificate!.AsX509Certificate2();

            // save the server certificate so it can be used in the secure channel context.
            ServerChannelCertificate = serverCertificate!.RawData;
        }

        /// <summary>
        /// Configures a dedicated host with the listener's pinned TLS certificate and admission policies.
        /// </summary>
        /// <remarks>
        /// CA1859: The IWebHostBuilder interface cannot be narrowed to WebHostBuilder here because
        /// on NET8_0_OR_GREATER this method is called from HostBuilder.ConfigureWebHostDefaults()
        /// which passes an IWebHostBuilder, not WebHostBuilder.
        /// </remarks>
        /// <param name="webHostBuilder">Host builder supplied by the active hosting implementation.</param>
#pragma warning disable CA1859
        private void ConfigureWebHost(IWebHostBuilder webHostBuilder)
#pragma warning restore CA1859
        {
            // TLS cert was already pinned by PrepareTlsCertificate() at the
            // top of Start(); use the pinned cert directly.
            var httpsOptions = new HttpsConnectionAdapterOptions
            {
                // TLS-layer revocation is intentionally disabled: certificate
                // revocation (CRL) is enforced by the UA CertificateValidator in
                // ValidateClientCertificate, consistent with the raw-TCP UA
                // transport, to avoid duplicate / inconsistent checks.
                CheckCertificateRevocation = false,
                // HttpsMutualTls=true enables mTLS — Kestrel REQUESTS but does
                // not REQUIRE a client cert at the TLS handshake. Requiring the
                // cert at TLS time would block the discovery client (which
                // legitimately has no cert until after discovery) and the binary
                // UASC HTTPS path (which authenticates at the UA SecureChannel
                // layer, not at TLS). REST / WebApi clients that opt into
                // AddWebApiMutualTlsAuth() are enforced at the authorization
                // layer (RequireAuthorization) instead.
                ClientCertificateMode = m_mutualTlsEnabled
                    ? ClientCertificateMode.AllowCertificate
                    : ClientCertificateMode.NoCertificate,
                // note: this is the TLS certificate!
                ServerCertificate = m_pinnedServerCertX509,
                ClientCertificateValidation = ValidateClientCertificate,
                SslProtocols = SslProtocols.None
            };

            UriHostNameType hostType = Uri.CheckHostName(EndpointUrl.Host);
            if (hostType is UriHostNameType.Dns or UriHostNameType.Unknown or UriHostNameType.Basic)
            {
                // bind to any address
                webHostBuilder.UseKestrel(options =>
                    options.ListenAnyIP(
                        EndpointUrl.Port,
                        listenOptions => ConfigureHttpsAdmission(listenOptions, httpsOptions)));
            }
            else
            {
                // bind to specific address
                var ipAddress = IPAddress.Parse(EndpointUrl.Host);
                webHostBuilder.UseKestrel(options =>
                    options.Listen(
                        ipAddress,
                        EndpointUrl.Port,
                        listenOptions => ConfigureHttpsAdmission(listenOptions, httpsOptions)));
            }

            webHostBuilder.UseContentRoot(Directory.GetCurrentDirectory());
            // Register this listener instance in the web host DI container so it can be
            // injected into Startup.Configure as a method parameter — no static state needed.
            webHostBuilder.ConfigureServices(services =>
            {
                services.AddSingleton(this);
                ConfigureContributorServices(services);
            });
            webHostBuilder.UseStartup<Startup>();
        }

        /// <summary>
        /// Installs physical connection admission before TLS so incomplete handshakes also consume capacity.
        /// </summary>
        private void ConfigureHttpsAdmission(
            ListenOptions options,
            HttpsConnectionAdapterOptions httpsOptions,
            UaScConnectionAdmission? physicalAdmission = null,
            Func<bool>? sharedReclaimCapacity = null,
            HttpConnectionActivityRegistry? httpConnections = null)
        {
            UaScConnectionAdmission? admission = physicalAdmission ?? m_admission;
            HttpConnectionActivityRegistry? connections =
                m_reverseConnectListener ? null : httpConnections ?? m_httpConnections;
            byte[]? serverCertificate = httpsOptions.ServerCertificate?.RawData;
            options.Use(next => connection =>
                RunHttpsConnectionAsync(
                    connection,
                    next,
                    admission,
                    sharedReclaimCapacity ?? GetReclaimCallback(),
                    sharedReclaimCapacity,
                    connections,
                    serverCertificate));
#if NET
            // The chain is validated by ValidateClientCertificate.
            httpsOptions.OnAuthenticate =
                (_, sslOptions) => sslOptions.CertificateChainPolicy = OfflineTls.CreateChainPolicy();
#endif
            options.UseHttps(httpsOptions);
        }

        /// <summary>
        /// Reclaims an idle WebSocket from any listener currently registered on the shared host,
        /// or else the host's HTTP connection that has been idle longest.
        /// </summary>
        internal static bool TryReclaimSharedCapacity(SharedHostAccessor accessor)
        {
            return TryReclaimSharedWebSocket(accessor, sharedCapacityOnly: true) ||
                accessor.Instance?.HttpConnections.TryReclaimIdle() == true;
        }

        /// <summary>
        /// Reclaims an idle WebSocket from any listener currently registered on the shared host,
        /// when <paramref name="sharedCapacityOnly"/> only one that holds shared capacity.
        /// </summary>
        internal static bool TryReclaimSharedWebSocket(SharedHostAccessor accessor, bool sharedCapacityOnly = false)
        {
            SharedKestrelHost? sharedHost = accessor.Instance;
            if (sharedHost == null)
            {
                return false;
            }
            foreach (KeyValuePair<string, HttpsTransportListener> entry in sharedHost.GetListeners())
            {
                if (sharedCapacityOnly
                    ? entry.Value.TryReclaimWebSocketForSharedCapacity()
                    : entry.Value.GetReclaimCallback()?.Invoke() == true)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The callback that closes the tracked HTTP connection idle longest,
        /// or null when none is tracked, so that admission then refuses
        /// without consuming a rate limiter token.
        /// </summary>
        private static Func<bool, bool>? GetIdleConnectionReclaimer(HttpConnectionActivityRegistry? connections)
        {
            return connections is { Count: > 0 } ? connections.TryReclaimIdle : null;
        }

        /// <summary>
        /// Reclaims connection capacity of a listener that owns its host for
        /// another listener: an unused WebSocket first, else the HTTP
        /// connection idle longest, each only when it holds shared capacity.
        /// </summary>
        /// <remarks>
        /// Not used for request body memory: closing an idle connection frees
        /// no body bytes.
        /// </remarks>
        private bool TryReclaimConnectionCapacity()
        {
            if (m_reverseConnectListener)
            {
                return false;
            }
            return TryReclaimWebSocketForSharedCapacity() || m_httpConnections.TryReclaimIdle();
        }

        /// <summary>
        /// Registers listener contributors' services in the host that will run their middleware.
        /// </summary>
        private void ConfigureContributorServices(IServiceCollection services)
        {
            foreach (IHttpsListenerStartupContributor contributor in StartupContributors)
            {
                if (contributor is IHttpsListenerServiceContributor serviceContributor)
                {
                    serviceContributor.ConfigureServices(services, this);
                }
            }
            foreach (HttpsListenerServiceFinalizer finalizer in services
                .Where(static descriptor => !descriptor.IsKeyedService)
                .Select(static descriptor => descriptor.ImplementationInstance)
                .OfType<HttpsListenerServiceFinalizer>()
                .ToArray())
            {
                finalizer.Configure(services);
            }
        }

        /// <summary>
        /// Encodes a service response in the shared JSON envelope and writes the matching HTTP content type.
        /// </summary>
        private async Task WriteJsonResponseAsync(
            HttpContext context,
            IServiceResponse response,
            CancellationToken ct)
        {
            byte[] payload = JsonRequestMapper.EncodeResponse(response, m_quotas.MessageContext);

            // encoded: the response is no longer read (releases pooled and leased payloads).
            (response as IPooledEncodeable)?.Reuse();
            context.Response.ContentLength = payload.Length;
            context.Response.ContentType = Profiles.OpcUaJsonContentType;
            context.Response.StatusCode = (int)HttpStatusCode.OK;
#if NET5_0_OR_GREATER
            await context.Response.Body
                .WriteAsync(payload.AsMemory(0, payload.Length), ct)
                .ConfigureAwait(false);
#else
            await context.Response.Body
                .WriteAsync(payload, 0, payload.Length, ct)
                .ConfigureAwait(false);
#endif
        }

        /// <summary>
        /// Tracks an admitted upgrade across listener shutdown and closes its lease when processing ends.
        /// </summary>
        private async Task AcceptAdmittedWebSocketAsync(
            HttpContext context,
            string selected,
            UaScConnectionAdmission.Lease lease)
        {
            m_activeUpgrades.TryAdd(lease, 0);
            // A refused upgrade ends the connection. The accepted upgrade
            // replaces this header with "Connection: Upgrade"; HTTP/2
            // forbids connection-specific headers.
            if (context.Request.Protocol.StartsWith("HTTP/1.", StringComparison.Ordinal))
            {
                context.Response.Headers["Connection"] = "close";
            }
            try
            {
                if (Volatile.Read(ref m_admissionStopped) != 0)
                {
                    await WriteAdmissionRejectedAsync(context).ConfigureAwait(false);
                    return;
                }
                await AcceptAdmittedWebSocketCoreAsync(context, selected, lease).ConfigureAwait(false);
            }
            finally
            {
                m_activeUpgrades.TryRemove(lease, out _);
                ReleaseUpgradeLease(context, lease);
#if NET8_0_OR_GREATER
                // The verified state belongs to the socket, not to middleware resuming after it closes.
                context.Features.Get<WebApi.ValidatedWssBearerToken>()?.RestoreRequest?.Invoke();
#endif
            }
        }

        /// <summary>
        /// Ends the admission of an upgrade request once it is processed.
        /// </summary>
        /// <remarks>
        /// An accepted upgrade has run to completion and its lease is
        /// closed with the connection. A refused upgrade (401, 403, 503,
        /// ...) must not abort the connection, which would reset it before
        /// Kestrel has sent the response. When the lease is the physical
        /// connection's own, the connection outlives the request: on
        /// HTTP/1.x Kestrel closes it after the response
        /// (<c>Connection: close</c>), while an HTTP/2 connection stays
        /// usable for other streams. The lease is then left to
        /// <see cref="RunHttpsConnectionAsync"/>, which keeps the connection
        /// counted until it really closes; the handshake is complete since
        /// the connection served a response. A lease taken for this
        /// request alone is released now.
        /// </remarks>
        private static void ReleaseUpgradeLease(HttpContext context, UaScConnectionAdmission.Lease lease)
        {
            bool refused = context.Response.HasStarted &&
                context.Response.StatusCode != (int)HttpStatusCode.SwitchingProtocols &&
                !context.RequestAborted.IsCancellationRequested;
            if (!refused)
            {
                lease.Close();
                return;
            }
            if (ReferenceEquals(context.Features.Get<IHttpsTransportAdmissionFeature>()?.Lease, lease))
            {
                lease.CompleteHandshake();
                return;
            }
            lease.SetAbortAction(static () => { });
            lease.Close();
        }

        /// <summary>
        /// Dispatches the admitted subprotocol, validating bearer credentials before accepting an upgrade.
        /// </summary>
        private async Task AcceptAdmittedWebSocketCoreAsync(
            HttpContext context,
            string selected,
            UaScConnectionAdmission.Lease lease)
        {
            if (string.Equals(selected, Profiles.OpcUaWsSubProtocolUaJson, StringComparison.Ordinal))
            {
                await AcceptWebSocketJsonAsync(context, lease).ConfigureAwait(false);
                return;
            }
            if (string.Equals(selected, Profiles.OpcUaWsSubProtocolOpenApi, StringComparison.Ordinal))
            {
                // The REST route authorization does not cover the upgrade,
                // so hold it to the configured credential here.
                Func<HttpContext, Task<bool>>? authenticator = WssOpenApiUpgradeAuthenticator;
                if (authenticator != null)
                {
                    bool authenticated;
                    try
                    {
                        authenticated = await authenticator(context).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        m_logger.OpenApiUpgradeAuthenticatorThrew(ex);
                        if (!context.Response.HasStarted)
                        {
                            await WriteResponseAsync(
                                context.Response,
                                "HTTPSLISTENER - opcua+openapi upgrade authentication failed.",
                                HttpStatusCode.Unauthorized).ConfigureAwait(false);
                        }
                        return;
                    }
                    if (!authenticated)
                    {
                        // The challenge sets the status and the
                        // WWW-Authenticate header but leaves the response
                        // unsent; complete it before the lease closes the
                        // connection, or the client sees a reset instead
                        // of the 401.
                        if (!context.Response.HasStarted)
                        {
                            await WriteResponseAsync(
                                context.Response,
                                "HTTPSLISTENER - opcua+openapi upgrade not authorized.",
                                (HttpStatusCode)context.Response.StatusCode).ConfigureAwait(false);
                        }
                        return;
                    }
                }
                await AcceptWebSocketOpenApiAsync(context, lease, selected).ConfigureAwait(false);
                return;
            }
            if (IsOpenApiBearerProtocol(selected))
            {
                // Refuse to accept a bearer access token in the WSS
                // sub-protocol offer over plain HTTP. When the client also
                // offers the base OpenAPI protocol, negotiate it so the
                // credential is not reflected in the response.
                if (!context.Request.IsHttps)
                {
                    m_logger.OpenApiTokenRejectedPlainHttp();
                    await WriteResponseAsync(
                        context.Response,
                        "HTTPSLISTENER - opcua+openapi+<accesstoken> requires HTTPS — bearer " +
                        "credentials must not flow over plain HTTP.",
                        HttpStatusCode.UpgradeRequired).ConfigureAwait(false);
                    return;
                }
                string accessToken = selected[Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix.Length..];
                Func<HttpContext, string, Task<bool>>? bearerValidator = WssBearerTokenValidator;
                if (bearerValidator == null)
                {
                    // Fail-closed: no bearer validator registered (no
                    // AddWebApiBearerAuth() or similar). Refuse the
                    // upgrade rather than echo the token back.
                    m_logger.OpenApiTokenValidatorMissing();
                    await WriteResponseAsync(
                        context.Response,
                        "HTTPSLISTENER - opcua+openapi+<accesstoken> requires a bearer auth scheme " +
                        "(call AddWebApiBearerAuth on the server builder).",
                        HttpStatusCode.Unauthorized).ConfigureAwait(false);
                    return;
                }
                bool validated;
                try
                {
                    validated = await bearerValidator(context, accessToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.OpenApiTokenValidatorThrew(ex);
                    validated = false;
                }
                if (!validated)
                {
                    if (!context.Response.HasStarted)
                    {
                        await WriteResponseAsync(
                            context.Response,
                            "HTTPSLISTENER - bearer access token validation failed.",
                            HttpStatusCode.Unauthorized).ConfigureAwait(false);
                    }
                    return;
                }
                string responseProtocol = context.WebSockets.WebSocketRequestedProtocols
                    .Contains(Profiles.OpcUaWsSubProtocolOpenApi, StringComparer.Ordinal)
                    ? Profiles.OpcUaWsSubProtocolOpenApi
                    : selected;
                await AcceptWebSocketOpenApiAsync(context, lease, responseProtocol, requiresIdentity: true)
                    .ConfigureAwait(false);
                return;
            }

            EndPoint? localEndpoint = MakeEndpoint(
                context.Connection.LocalIpAddress,
                context.Connection.LocalPort);
            EndPoint? remoteEndpoint = MakeEndpoint(
                context.Connection.RemoteIpAddress,
                context.Connection.RemotePort);

            {
                context.RequestAborted.ThrowIfCancellationRequested();
                using WebSocket ws = await context.WebSockets
                    .AcceptWebSocketAsync(selected)
                    .ConfigureAwait(false);

                TcpListenerChannel? channel = null;
                uint channelId = (uint)Interlocked.Increment(ref m_nextChannelId);
                try
                {
                    using var transport = new WebSocketServerByteTransport(
                        ws,
                        localEndpoint,
                        remoteEndpoint,
                        m_bufferManager,
                        m_quotas.MaxBufferSize,
                        m_telemetry);
                    lease.Attach(transport);
                    var perWsListener = new WssChannelListener(this);
                    channel = m_reverseConnectListener
                        ? new TcpReverseConnectChannel(
                            ListenerId,
                            perWsListener,
                            m_bufferManager,
                            m_quotas,
                            m_descriptions,
                            m_telemetry,
                            TimeProvider)
                        : new TcpServerChannel(
                            ListenerId,
                            perWsListener,
                            m_bufferManager,
                            m_quotas,
                            m_serverCertProvider,
                            m_descriptions,
                            m_telemetry,
                            TimeProvider);

                    if (channel is TcpServerChannel forwardChannel)
                    {
                        forwardChannel.SetRequestReceivedCallback(
                            new TcpChannelRequestEventHandler(OnRequestReceivedAsync));
                        forwardChannel.SetReportOpenSecureChannelAuditCallback(
                            new ReportAuditOpenSecureChannelEventHandler(OnReportAuditOpenSecureChannelEvent));
                        forwardChannel.SetReportCloseSecureChannelAuditCallback(
                            new ReportAuditCloseSecureChannelEventHandler(OnReportAuditCloseSecureChannelEvent));
                        forwardChannel.SetReportCertificateAuditCallback(
                            new ReportAuditCertificateEventHandler(OnReportAuditCertificateEvent));
                    }

                    perWsListener.AttachChannel(channelId, channel);
                    // The registry may have been replaced before the channel was registered.
                    channel.UseServerCertificates(m_serverCertProvider);
                    channel.Attach(channelId, lease);

                    await WaitForCloseOrInactivityAsync(lease, channel, context.RequestAborted)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    // Request cancellation is normal shutdown.
                }
                catch (Exception ex)
                {
                    m_logger.UnexpectedWebSocketSessionError(ex);
                }
                finally
                {
                    if (channel != null)
                    {
                        m_wssChannels.TryRemove(channelId, out _);
                        channel.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// Waits until the binary WebSocket channel closes. Every half channel lifetime it also
        /// checks inactivity and stalled sends, as the TCP listeners do. Session keepalives update
        /// channel activity but do not protect a stalled writer.
        /// </summary>
        private async Task WaitForCloseOrInactivityAsync(
            UaScConnectionAdmission.Lease lease,
            TcpListenerChannel channel,
            CancellationToken ct)
        {
            Task closed = lease.WaitForCloseAsync(ct);
            int lifetime = m_quotas.ChannelLifetime;
            if (lifetime <= 0 || closed.IsCompleted)
            {
                await closed.ConfigureAwait(false);
                return;
            }
            TimeSpan period = TimeSpan.FromMilliseconds(Math.Max(1, lifetime / 2));
            // Not linked to ct: closed already completes on it. A cancelled delay could continue
            // this loop inside ct's Cancel(), before the callback that completes closed. Every
            // further delay would then complete at once and the loop would spin on that thread.
            using var stop = new CancellationTokenSource();
            try
            {
                while (!closed.IsCompleted)
                {
#if NET8_0_OR_GREATER
                    Task check = Task.Delay(period, TimeProvider, stop.Token);
#else
                    Task check = TimeProvider.Delay(period, stop.Token);
#endif
                    if (await Task.WhenAny(closed, check).ConfigureAwait(false) == closed)
                    {
                        break;
                    }
                    TimeSpan stalled = channel.GetWriteStallTime();
                    if (stalled.TotalMilliseconds > lifetime)
                    {
                        m_logger.WssChannelWriteStalled(
                            channel.Id,
                            (long)stalled.TotalMilliseconds,
                            channel.QueuedWriteBytes);
                        channel.IdleCleanup();
                        break;
                    }
                    if (!m_reverseConnectListener &&
                        channel.ElapsedSinceLastActiveTime > lifetime &&
                        channel.TryIdleCleanupForInactivity(lifetime))
                    {
                        m_logger.WssChannelInactive(channel.Id);
                        break;
                    }
                }
            }
            finally
            {
                stop.Cancel();
            }
            await closed.ConfigureAwait(false);
        }

        /// <summary>
        /// Preserves pending reverse handoffs and skips reclamation policy work when no forward WebSocket exists.
        /// </summary>
        private Func<bool>? GetReclaimCallback()
        {
            return m_reverseConnectListener || (m_wssChannels.IsEmpty && m_jsonWebSocketActivity.IsEmpty)
                ? null
                : TryReclaimUnusedChannel;
        }

        /// <summary>
        /// Reclaims an unused binary or JSON WebSocket outside admission locks. The channel's
        /// cleanup gate rechecks session bindings, partial messages and pending requests.
        /// </summary>
        private bool TryReclaimUnusedChannel()
        {
            return TryReclaimUnusedChannel(sharedCapacityOnly: false);
        }

        /// <summary>
        /// Reclaims an unused WebSocket for another listener whose new connection
        /// found the shared connection capacity exhausted.
        /// </summary>
        internal bool TryReclaimWebSocketForSharedCapacity()
        {
            return GetReclaimCallback() != null && TryReclaimUnusedChannel(sharedCapacityOnly: true);
        }

        /// <summary>
        /// Reclaims an unused binary or JSON WebSocket, when
        /// <paramref name="sharedCapacityOnly"/> only one whose connection holds
        /// shared capacity, which a connection of a protected floor does not.
        /// </summary>
        private bool TryReclaimUnusedChannel(bool sharedCapacityOnly)
        {
            foreach (TcpListenerChannel channel in m_wssChannels.Values
                .OrderBy(channel => channel.HoldsPartialMessage)
                .ThenByDescending(channel => channel.ElapsedSinceLastActiveTime))
            {
                if (sharedCapacityOnly && !UaScConnectionAdmission.Lease.CanRelieveSharedCapacity(channel.Transport))
                {
                    continue;
                }
                if (channel.TryIdleCleanupForAdmission())
                {
                    m_logger.WssChannelReclaimed();
                    return true;
                }
            }
            foreach (WebSocketActivity activity in m_jsonWebSocketActivity.Values.OrderByDescending(
                activity => activity.Elapsed))
            {
                if (sharedCapacityOnly && !activity.UsesSharedCapacity)
                {
                    continue;
                }
                if (activity.TryReclaim())
                {
                    m_logger.WssChannelReclaimed();
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Creates the admission that charges a request body or WebSocket message to the
        /// reassembly pool and the peer's ceiling as its bytes arrive, charging
        /// <paramref name="initialCharge"/> straight away. Returns null when that charge is
        /// refused, or when the pool is finite and the message size unlimited, since an
        /// unlimited body cannot be charged safely.
        /// </summary>
        /// <param name="context">The request or upgrade.</param>
        /// <param name="initialCharge">The bytes charged straight away.</param>
        /// <param name="peerCeiling">
        /// Whether the charge counts against the peer's ceiling. A WebSocket's receive
        /// buffer does not: it is bounded by connection admission and reclaimed when the
        /// pool refuses a charge, and peers behind one proxy address would otherwise be
        /// limited to a few hundred sockets.
        /// </param>
        internal HttpBodyAdmission? TryAdmitHttpBody(
            HttpContext context,
            long initialCharge = 0,
            bool peerCeiling = true)
        {
            IServerResourceIsolationProvider? provider = m_quotas?.ResourceIsolationProvider;
            int maximum = m_quotas?.MessageContext.MaxMessageSize ?? 0;
            if (provider != null && maximum <= 0)
            {
                return null;
            }
            IPAddress? peer = context.Connection.RemoteIpAddress;
            ResourceIsolationOwner? owner = provider?.ClassifyConnection(
                MakeEndpoint(peer, context.Connection.RemotePort));
            var admission = new HttpBodyAdmission(
                provider,
                owner,
                peerCeiling ? GetPeerBodyLedger() : null,
                peer,
                GetReclaimCallback());
            if (!admission.TryCharge(initialCharge))
            {
                admission.Dispose();
                return null;
            }
            return admission;
        }

        /// <summary>
        /// Reads a request body, charging what it buffers to <paramref name="admission"/>
        /// and ending the read after the message assembly lifetime, as opc.tcp ends an
        /// unfinished message.
        /// </summary>
        internal ValueTask<byte[]> ReadAdmittedBodyAsync(
            HttpRequest request,
            int maxLength,
            HttpBodyAdmission admission,
            CancellationToken ct)
        {
            return HttpBodyAdmission.ReadBodyAsync(
                request.Body,
                request.ContentLength,
                maxLength,
                admission,
                TimeSpan.FromMilliseconds(m_quotas.MessageAssemblyLifetime),
                TimeProvider,
                HttpBodyAdmission.CancelPendingBodyRead,
                request.HttpContext,
                ct);
        }

        /// <summary>
        /// Maps a failed body read to the HTTP status it is answered with, or null when
        /// the failure is not a body admission failure.
        /// </summary>
        internal static HttpStatusCode? GetBodyReadFailureStatus(ServiceResultException sre)
        {
            StatusCode code = sre.StatusCode;
            if (code == StatusCodes.BadServerTooBusy)
            {
                return HttpStatusCode.ServiceUnavailable;
            }
            if (code == StatusCodes.BadRequestTooLarge)
            {
                return HttpStatusCode.RequestEntityTooLarge;
            }
            if (code == StatusCodes.BadTimeout)
            {
                return HttpStatusCode.RequestTimeout;
            }
            return null;
        }

        /// <summary>
        /// The per-peer body ceiling for the current message size: twice the largest
        /// reservation a single body used to take before any byte arrived.
        /// </summary>
        private PeerBodyLedger? GetPeerBodyLedger()
        {
            int maximum = m_quotas?.MessageContext.MaxMessageSize ?? 0;
            if (maximum <= 0)
            {
                return null;
            }
            long ceiling = kPeerBodyCeilingMultiplicity *
                ((kRetainedBodyBufferMultiplicity * maximum) + m_quotas!.MaxBufferSize);
            PeerBodyLedger? ledger = Volatile.Read(ref m_peerBodyLedger);
            if (ledger?.Ceiling == ceiling)
            {
                return ledger;
            }
            var created = new PeerBodyLedger(ceiling);
            PeerBodyLedger? raced = Interlocked.CompareExchange(ref m_peerBodyLedger, created, ledger);
            return ReferenceEquals(raced, ledger) ? created : raced;
        }

        /// <summary>
        /// Answers a body that could not be admitted, was too large or did not arrive in time.
        /// </summary>
        private static Task WriteBodyReadFailureAsync(HttpContext context, HttpStatusCode status)
        {
            return status switch
            {
                HttpStatusCode.ServiceUnavailable => WriteAdmissionRejectedAsync(context),
                HttpStatusCode.RequestEntityTooLarge => WriteResponseAsync(
                    context.Response,
                    "HTTPSLISTENER - Request body exceeds MaxMessageSize.",
                    HttpStatusCode.RequestEntityTooLarge),
                _ => WriteResponseAsync(
                    context.Response,
                    "HTTPSLISTENER - The request body did not arrive in time.",
                    status)
            };
        }

        /// <summary>
        /// Rejects resource admission with HTTP 503 without entering the UA request pipeline.
        /// </summary>
        private static Task WriteAdmissionRejectedAsync(HttpContext context)
        {
            return WriteResponseAsync(
                context.Response,
                "HTTPSLISTENER - transport resource admission rejected.",
                HttpStatusCode.ServiceUnavailable);
        }

        /// <summary>
        /// Adapts the configured callback to alternate listeners that consume a task-returning request handler.
        /// </summary>
#pragma warning disable IDE0051, RCS1213 // Kept for the Task-returning request callback path used by alternate listeners.
        private async Task<IServiceResponse> OnRequestReceivedAsyncShim(
            SecureChannelContext channelContext,
            IServiceRequest request)
        {
            return await m_callback!.ProcessRequestAsync(channelContext, request).ConfigureAwait(false);
        }
#pragma warning restore IDE0051, RCS1213

        /// <summary>
        /// Dispatches a binary channel request and reports failures at the event-callback boundary.
        /// </summary>
        private async void OnRequestReceivedAsync(
            TcpListenerChannel channel,
            uint requestId,
            IServiceRequest request)
        {
            try
            {
                if (m_callback == null)
                {
                    return;
                }
                if (channel is not TcpServerChannel serverChannel)
                {
                    return;
                }

                using TcpListenerChannel.PendingRequestScope usage = channel.TrackPendingRequest();
                var context = new SecureChannelContext(
                    channel.GlobalChannelId,
                    channel.EndpointDescription,
                    RequestEncoding.Binary,
                    channel.ClientCertificateRawData,
                    channel.ServerCertificateRawData,
                    channel.ChannelThumbprint,
                    peerAddress: (channel.Transport?.RemoteEndpoint as IPEndPoint)?.Address);

                IServiceResponse response = await m_callback
                    .ProcessRequestAsync(context, request)
                    .ConfigureAwait(false);

                if (!await serverChannel.SendResponseAsync(requestId, response).ConfigureAwait(false))
                {
                    // encoded and not retained for a reconnect: the response is no longer read.
                    (response as IPooledEncodeable)?.Reuse();
                }
            }
            catch (Exception ex)
            {
                m_logger.ErrorProcessingRequest(ex, requestId);
            }
        }

        /// <summary>
        /// Forwards secure-channel opening audit data through the listener's configured callback.
        /// </summary>
        private void OnReportAuditOpenSecureChannelEvent(
            TcpServerChannel channel,
            OpenSecureChannelRequest request,
            Certificate? clientCertificate,
            Exception? exception)
        {
            if (m_callback == null)
            {
                return;
            }
            m_callback.ReportAuditOpenSecureChannelEvent(
                channel.GlobalChannelId,
                channel.EndpointDescription!,
                request,
                clientCertificate!,
                exception!);
        }

        /// <summary>
        /// Forwards secure-channel closure audit data when a server callback is available.
        /// </summary>
        private void OnReportAuditCloseSecureChannelEvent(
            TcpServerChannel channel,
            Exception? exception)
        {
            m_callback?.ReportAuditCloseSecureChannelEvent(
                channel.GlobalChannelId,
                exception!);
        }

        /// <summary>
        /// Forwards certificate audit data without taking ownership of the certificate.
        /// </summary>
        private void OnReportAuditCertificateEvent(
            Certificate? clientCertificate,
            Exception? exception)
        {
            m_callback?.ReportAuditCertificateEvent(clientCertificate!, exception!);
        }

        /// <summary>
        /// Preserves an unavailable transport address instead of inventing an endpoint for classification.
        /// </summary>
        private static IPEndPoint? MakeEndpoint(IPAddress? address, int port)
        {
            return address == null ? null : new IPEndPoint(address, port);
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Identifies a potential bearer upgrade at request creation, before UseWebSockets
        /// installs the handshake feature. The middleware makes the final upgrade decision.
        /// </summary>
        internal static bool IsWssBearerUpgrade(HttpContext context)
        {
            if (context.Request.Headers.SecWebSocketProtocol.Count == 0)
            {
                return false;
            }
            bool upgrade = context.WebSockets.IsWebSocketRequest ||
                (context.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true &&
                    HttpMethods.IsGet(context.Request.Method) &&
                    context.Request.Headers.GetCommaSeparatedValues("Upgrade")
                        .Contains("websocket", StringComparer.OrdinalIgnoreCase)) ||
                (context.Features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true } connect &&
                    string.Equals(connect.Protocol, "websocket", StringComparison.OrdinalIgnoreCase));
            return upgrade && IsOpenApiBearerProtocol(SelectWebSocketSubProtocol(context));
        }
#endif

        /// <summary>
        /// Checks a single WebSocket protocol token, including an empty bearer offer.
        /// </summary>
        private static bool IsOpenApiBearerProtocol(string? protocol)
        {
            return protocol?.StartsWith(
                Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix, StringComparison.Ordinal) == true;
        }

        /// <summary>
        /// Selects a supported subprotocol, using the companion bearer token when OpenAPI is selected.
        /// </summary>
        private static string? SelectWebSocketSubProtocol(HttpContext context)
        {
            IList<string> requestedProtocols = context.WebSockets.WebSocketRequestedProtocols;
            // An empty companion must take the validation path, not fall back to a plain offer.
            string? openApiBearer = null;
            foreach (string requested in requestedProtocols)
            {
                if (IsOpenApiBearerProtocol(requested))
                {
                    openApiBearer ??= requested;
                    if (requested.Length == Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix.Length)
                    {
                        openApiBearer = requested;
                        break;
                    }
                }
            }
            foreach (string requested in requestedProtocols)
            {
                if (string.Equals(requested, Profiles.OpcUaWsSubProtocolUacp, StringComparison.Ordinal))
                {
                    return Profiles.OpcUaWsSubProtocolUacp;
                }
                if (string.Equals(requested, Profiles.OpcUaWsSubProtocolUaJson, StringComparison.Ordinal))
                {
                    return Profiles.OpcUaWsSubProtocolUaJson;
                }
                if (string.Equals(requested, Profiles.OpcUaWsSubProtocolOpenApi, StringComparison.Ordinal))
                {
                    return openApiBearer ?? Profiles.OpcUaWsSubProtocolOpenApi;
                }
            }
            return openApiBearer;
        }

        /// <summary>
        /// Handles a WebSocket upgrade for the <c>opcua+uajson</c>
        /// sub-protocol (Part 6 §7.5.2). Each WS message carries one
        /// JSON-encoded OPC UA request; the JSON sub-protocol does not
        /// use the UA Secure Conversation layer so only Security Mode
        /// None is supported (transport security is TLS).
        /// </summary>
        private async Task AcceptWebSocketJsonAsync(
            HttpContext context,
            UaScConnectionAdmission.Lease lease)
        {
            // The socket holds its receive buffer for its life; each message copy is
            // charged separately until it is decoded.
            using HttpBodyAdmission? admission = TryAdmitHttpBody(context, m_quotas.MaxBufferSize, peerCeiling: false);
            if (admission == null)
            {
                await WriteAdmissionRejectedAsync(context).ConfigureAwait(false);
                return;
            }
            WebSocket ws = await context.WebSockets
                .AcceptWebSocketAsync(Profiles.OpcUaWsSubProtocolUaJson)
                .ConfigureAwait(false);
            lease.SetAbortAction(ws.Abort);
            lease.CompleteHandshake();
            using var activity = new WebSocketActivity(this, lease);
            m_jsonWebSocketActivity.TryAdd(activity.ChannelId, activity);

            CancellationToken ct = context.RequestAborted;

            // Pick the JSON endpoint description for the active scheme.
            EndpointDescription? endpoint = null;
            foreach (EndpointDescription ep in m_descriptions)
            {
                if (ep.TransportProfileUri == Profiles.UaWssJsonTransport &&
                    ep.SecurityMode == MessageSecurityMode.None)
                {
                    endpoint = ep;
                    break;
                }
            }

            var channelContext = new SecureChannelContext(
                activity.ChannelId,
                endpoint,
                RequestEncoding.Json,
                context.Connection.ClientCertificate?.RawData,
                GetTlsServerCertificate(context),
                peerAddress: context.Connection.RemoteIpAddress);

            byte[]? receiveBuffer = null;
            try
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    receiveBuffer ??= m_bufferManager.TakeBuffer(
                        m_quotas.MaxBufferSize,
                        nameof(AcceptWebSocketJsonAsync),
                        ct);

                    int totalRead = 0;
                    bool completed;
                    do
                    {
                        WebSocketReceiveResult result = await ws
                            .ReceiveAsync(
                                new ArraySegment<byte>(
                                    receiveBuffer,
                                    totalRead,
                                    receiveBuffer.Length - totalRead),
                                ct)
                            .ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "Client requested close.",
                                ct).ConfigureAwait(false);
                            return;
                        }
                        totalRead += result.Count;
                        if (totalRead > m_quotas.MaxBufferSize)
                        {
                            await ws.CloseAsync(
                                WebSocketCloseStatus.MessageTooBig,
                                "Message exceeded configured limit.",
                                ct).ConfigureAwait(false);
                            return;
                        }
                        completed = result.EndOfMessage;
                        activity.BeginMessage();

                        // Guard against zero-progress / buffer-filling continuation
                        // frames that never terminate the message (CPU DoS); the
                        // cap check above uses '>'.
                        if (!completed &&
                            (result.Count == 0 || totalRead >= m_quotas.MaxBufferSize))
                        {
                            await ws.CloseAsync(
                                WebSocketCloseStatus.MessageTooBig,
                                "Continuation frame made no progress or exceeded the configured limit.",
                                ct).ConfigureAwait(false);
                            return;
                        }
                    }
                    while (!completed);

                    if (!activity.TryTrackRequest(out WebSocketActivity.RequestActivity requestActivity))
                    {
                        return;
                    }
                    using var usage = requestActivity;
                    using HttpBodyAdmission? messageAdmission = TryAdmitHttpBody(context, Math.Max(1, totalRead));
                    if (messageAdmission == null)
                    {
                        await ws.CloseAsync(
                            kWebSocketTryAgainLater,
                            "Server request capacity is exhausted.",
                            ct).ConfigureAwait(false);
                        return;
                    }
                    IServiceResponse responseToSend;
                    byte[] messageBytes = new byte[totalRead];
                    Buffer.BlockCopy(receiveBuffer, 0, messageBytes, 0, totalRead);
                    try
                    {
                        IServiceRequest request;
                        try
                        {
                            request = ServiceRequestDecoder.FromJson(
                                messageBytes,
                                m_quotas.MessageContext);
                        }
                        finally
                        {
                            messageAdmission.Release();
                        }
                        request.RequestHeader ??= new RequestHeader();

                        if (endpoint == null && !IsDiscoveryRequest(request.TypeId))
                        {
                            // Fail closed (mirror the binary path): discovery-only
                            // when no MessageSecurityMode.None JSON endpoint matches.
                            responseToSend = EndpointBase.CreateFault(
                                m_logger,
                                request,
                                new ServiceResultException(
                                    StatusCodes.BadSecurityPolicyRejected,
                                    "Channel can only be used for discovery."));
                        }
                        else
                        {
                            responseToSend = await m_callback!
                                .ProcessRequestAsync(channelContext, request, ct)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (ServiceResultException sre)
                    {
                        responseToSend = JsonRequestMapper.CreateFault(
                            m_logger, messageBytes, sre, m_quotas.MessageContext);
                    }
                    catch (Exception ex)
                    {
                        m_logger.ErrorProcessingJsonRequest(ex);
                        responseToSend = JsonRequestMapper.CreateFault(
                            m_logger, messageBytes, ex, m_quotas.MessageContext);
                    }

                    byte[] responseBytes = JsonRequestMapper.EncodeResponse(
                        responseToSend,
                        m_quotas.MessageContext);

                    // encoded: the response is no longer read (releases pooled and leased payloads).
                    (responseToSend as IPooledEncodeable)?.Reuse();
                    // From here on the peer decides how long the request stays pending.
                    using WebSocketActivity.SendActivity sending = activity.TrackSend();
#if NET5_0_OR_GREATER
                    await ws.SendAsync(
                        new ReadOnlyMemory<byte>(responseBytes, 0, responseBytes.Length),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        ct).ConfigureAwait(false);
#else
                    await ws.SendAsync(
                        new ArraySegment<byte>(responseBytes, 0, responseBytes.Length),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        ct).ConfigureAwait(false);
#endif
                }
            }
            catch (OperationCanceledException)
            {
                // Request aborted; normal shutdown.
            }
            catch (Exception ex)
            {
                m_logger.UnexpectedJsonWebSocketError(ex);
            }
            finally
            {
                m_jsonWebSocketActivity.TryRemove(activity.ChannelId, out _);
                if (receiveBuffer != null)
                {
                    m_bufferManager.ReturnBuffer(receiveBuffer, nameof(AcceptWebSocketJsonAsync));
                }
                try
                {
                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        await ws.CloseAsync(
                            WebSocketCloseStatus.NormalClosure,
                            string.Empty,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best-effort.
                }
                ws.Dispose();
            }
        }

        /// <summary>
        /// Handles a WebSocket upgrade for the <c>opcua+openapi</c> /
        /// <c>opcua+openapi+&lt;accesstoken&gt;</c> sub-protocols (OPC UA
        /// OpenAPI mapping over WSS; Part 6 §7.5.2 + §G.3). The wire
        /// format reuses the standard <c>{TypeId, Body}</c> OPC UA JSON
        /// envelope (same as <see cref="AcceptWebSocketJsonAsync"/>); the
        /// OpenAPI sub-protocol distinguishes itself from
        /// <c>opcua+uajson</c> by the advertised
        /// <see cref="Profiles.WssOpenApiTransport"/> profile URI on the
        /// discovery endpoint description and by the per-request encoder
        /// flavor (Compact / Verbose per the Web API codec defaults).
        /// </summary>
        /// <param name="context">The HTTP context carrying the WebSocket upgrade.</param>
        /// <param name="lease">The admission lease owned by the physical upgraded connection.</param>
        /// <param name="selectedSubProtocol">The offered OpenAPI protocol to negotiate.
        /// Any companion token has already been validated before this method is reached.</param>
        /// <param name="requiresIdentity">Whether the companion token must supply the default OPC UA identity.</param>
        private async Task AcceptWebSocketOpenApiAsync(
            HttpContext context,
            UaScConnectionAdmission.Lease lease,
            string selectedSubProtocol,
            bool requiresIdentity = false)
        {
            // The socket holds its receive buffer for its life; each message is charged
            // to the request queue stages when it is admitted.
            using HttpBodyAdmission? admission = TryAdmitHttpBody(context, m_quotas.MaxBufferSize, peerCeiling: false);
            if (admission == null)
            {
                await WriteAdmissionRejectedAsync(context).ConfigureAwait(false);
                return;
            }
            // A scheme may skip lifetime validation or allow clock skew;
            // the channel outlives the upgrade, so a credential that has
            // already expired is refused and the channel closes when it
            // expires.
            DateTimeOffset? credentialExpiry = GetCredentialExpiry(context.User);
#if NET8_0_OR_GREATER
            if (context.Features.Get<WebApi.ValidatedWssBearerToken>()?.ExpiresAt is { } validatedExpiry &&
                (credentialExpiry == null || validatedExpiry < credentialExpiry.Value))
            {
                credentialExpiry = validatedExpiry;
            }
#endif
            bool IsCurrent() => credentialExpiry == null || credentialExpiry.Value > TimeProvider.GetUtcNow();
            Task RejectExpiredAsync()
            {
                m_logger.OpenApiCredentialExpired(credentialExpiry!.Value);
                return WriteResponseAsync(
                    context.Response,
                    "HTTPSLISTENER - the credential of the opcua+openapi upgrade has expired.",
                    HttpStatusCode.Unauthorized);
            }
            if (!IsCurrent())
            {
                await RejectExpiredAsync().ConfigureAwait(false);
                return;
            }

            IUserIdentity? upstreamIdentity = null;
            Func<HttpContext, IUserIdentity?>? identityResolver = WssOpenApiIdentityResolver;
            if (identityResolver != null)
            {
                try
                {
                    upstreamIdentity = identityResolver(context);
                }
                catch (Exception ex)
                {
                    m_logger.OpenApiIdentityResolverThrew(ex);
                    await WriteResponseAsync(
                        context.Response,
                        "HTTPSLISTENER - the identity of the opcua+openapi upgrade could not be resolved.",
                        HttpStatusCode.InternalServerError).ConfigureAwait(false);
                    return;
                }
            }

            if (requiresIdentity && (upstreamIdentity == null || upstreamIdentity.TokenType == UserTokenType.Anonymous))
            {
                await WriteResponseAsync(
                    context.Response,
                    "HTTPSLISTENER - the bearer token did not map to an OPC UA user identity.",
                    HttpStatusCode.Forbidden).ConfigureAwait(false);
                return;
            }

#if NET8_0_OR_GREATER
            bool expiredAtCommit = false;
            if (context.Features.Get<WebApi.ValidatedWssBearerToken>() is { TryPublishHeadersAsync: { } publishHeaders }
                validation)
            {
                if (credentialExpiry is { } deadline)
                {
                    HeaderDictionary original = WebApi.WebApiHttpsStartupContributor.CopyHeaders(
                        context.Response.Headers);
                    validation.BeforeCommit = () =>
                    {
                        validation.BeforeCommit = null;
                        if (IsCurrent())
                        {
                            return;
                        }
                        expiredAtCommit = true;
                        m_logger.OpenApiCredentialExpired(deadline);
                        context.Response.Headers.Clear();
                        foreach (var header in original)
                        {
                            context.Response.Headers[header.Key] = header.Value;
                        }
                        context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                        context.Features.GetRequiredFeature<IHttpResponseFeature>().ReasonPhrase = null;
                        context.Response.ContentLength = 0;
                        validation.RestoreRequest?.Invoke();
                    };
                }
                bool published;
                try
                {
                    published = await publishHeaders(IsCurrent).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.OpenApiTokenValidatorThrew(ex);
                    await WriteResponseAsync(
                        context.Response,
                        "HTTPSLISTENER - could not prepare the OpenAPI upgrade response.",
                        HttpStatusCode.InternalServerError).ConfigureAwait(false);
                    return;
                }
                if (!published)
                {
                    await RejectExpiredAsync().ConfigureAwait(false);
                    return;
                }
            }
#endif
            WebSocket ws = await context.WebSockets
                .AcceptWebSocketAsync(selectedSubProtocol)
                .ConfigureAwait(false);
#if NET8_0_OR_GREATER
            if (expiredAtCommit)
            {
                ws.Dispose();
                return;
            }
#endif
            lease.SetAbortAction(ws.Abort);
            lease.CompleteHandshake();
            using var activity = new WebSocketActivity(this, lease);
            m_jsonWebSocketActivity.TryAdd(activity.ChannelId, activity);

            CancellationToken ct = context.RequestAborted;

            // Pick the OpenAPI endpoint description for the active scheme,
            // falling back to the JSON / SM=None description so the
            // SecureChannelContext.EndpointDescription is never null
            // (SessionManager.CreateSession dereferences SecurityMode).
            EndpointDescription? endpoint = null;
            foreach (EndpointDescription ep in m_descriptions)
            {
                if (Profiles.IsWssOpenApi(ep.TransportProfileUri) &&
                    ep.SecurityMode == MessageSecurityMode.None)
                {
                    endpoint = ep;
                    break;
                }
            }
            if (endpoint == null)
            {
                foreach (EndpointDescription ep in m_descriptions)
                {
                    if (ep.SecurityMode == MessageSecurityMode.None)
                    {
                        endpoint = ep;
                        break;
                    }
                }
            }

            var channelContext = new SecureChannelContext(
                activity.ChannelId,
                endpoint,
                RequestEncoding.Json,
                context.Connection.ClientCertificate?.RawData,
                GetTlsServerCertificate(context),
                peerAddress: context.Connection.RemoteIpAddress)
            {
                // Publish the principal authenticated on the upgrade like
                // the REST routes do for each request.
                UpstreamIdentity = upstreamIdentity,
                WssBearerIdentity = requiresIdentity ? upstreamIdentity : null
            };

            var expiryWatch = new CancellationTokenSource();
            Task expiryWatcher = Task.CompletedTask;
            try
            {
                if (credentialExpiry is DateTimeOffset expiresAt)
                {
#pragma warning disable CA2025 // The watcher is awaited in the finally below before the source is disposed.
                    expiryWatcher = WatchCredentialExpiryAsync(expiresAt, ws, expiryWatch.Token);
#pragma warning restore CA2025
                }
                await ReceiveOpenApiWebSocketMessagesAsync(
                    ws,
                    channelContext,
                    MakeEndpoint(context.Connection.RemoteIpAddress, context.Connection.RemotePort),
                    activity,
                    ct).ConfigureAwait(false);
            }
            finally
            {
                m_jsonWebSocketActivity.TryRemove(activity.ChannelId, out _);
                try
                {
                    expiryWatch.Cancel();
                    await expiryWatcher.ConfigureAwait(false);
                }
                finally
                {
                    // Only after the watcher has completed.
                    expiryWatch.Dispose();
                }
            }
        }

        /// <summary>
        /// Returns the earliest expiry (<c>exp</c> claims, RFC 7519 NumericDate) of
        /// the credential the request authenticated with, or <c>null</c>
        /// when the principal carries none (Basic, mutual TLS).
        /// </summary>
        internal static DateTimeOffset? GetCredentialExpiry(ClaimsPrincipal? user)
        {
            if (user == null)
            {
                return null;
            }
            DateTimeOffset? earliest = null;
            foreach (Claim exp in user.Identities
                .Where(static identity => identity.IsAuthenticated)
                .SelectMany(static identity => identity.FindAll("exp")))
            {
                if (!double.TryParse(exp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
                    double.IsNaN(seconds))
                {
                    continue;
                }
                // Clamp out-of-range values without overlooking an earlier expiry from another identity.
                DateTimeOffset expiry = seconds <= DateTimeOffset.MinValue.ToUnixTimeSeconds()
                    ? DateTimeOffset.MinValue
                    : seconds >= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                        ? DateTimeOffset.MaxValue
                        : DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
                if (earliest == null || expiry < earliest.Value)
                {
                    earliest = expiry;
                }
            }
            return earliest;
        }

        /// <summary>
        /// Aborts the OpenAPI WebSocket when the credential of its upgrade
        /// expires, unless <paramref name="ct"/> is cancelled first. A
        /// single timer wait is capped, so the wait is re-armed until the
        /// expiry however far away it lies.
        /// </summary>
        private async Task WatchCredentialExpiryAsync(
            DateTimeOffset expiresAt,
            WebSocket ws,
            CancellationToken ct)
        {
            try
            {
                TimeSpan remaining;
                while ((remaining = expiresAt - TimeProvider.GetUtcNow()) > TimeSpan.Zero)
                {
                    TimeSpan delay = remaining < s_maxTimerDelay ? remaining : s_maxTimerDelay;
#if NET8_0_OR_GREATER
                    await Task.Delay(delay, TimeProvider, ct).ConfigureAwait(false);
#else
                    await TimeProvider.Delay(delay, ct).ConfigureAwait(false);
#endif
                }
                m_logger.OpenApiWebSocketCredentialExpired(expiresAt);
                ws.Abort();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The WebSocket ended before its credential expired.
            }
        }

        private static readonly TimeSpan s_maxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue);

        /// <summary>
        /// Receives concurrent OpenAPI requests with admission before copying or scheduling.
        /// Each outstanding request, including a response waiting to send, occupies one
        /// maximum-frame slot within the connection's message-size quota. Unlimited message
        /// sizes use the transport default. The default chunk-count quota also caps tiny frames.
        /// </summary>
        internal Task ReceiveOpenApiWebSocketMessagesAsync(
            WebSocket ws,
            SecureChannelContext channelContext,
            IPEndPoint? remoteEndpoint,
            CancellationToken ct)
        {
            return ReceiveOpenApiWebSocketMessagesAsync(ws, channelContext, remoteEndpoint, null, ct);
        }

        /// <summary>
        /// Receives OpenAPI messages while tracking partial messages and in-flight requests for idle cleanup.
        /// </summary>
        private async Task ReceiveOpenApiWebSocketMessagesAsync(
            WebSocket ws,
            SecureChannelContext channelContext,
            IPEndPoint? remoteEndpoint,
            WebSocketActivity? activity,
            CancellationToken ct)
        {
            int retainedLimit = m_quotas.MaxMessageSize > 0
                ? m_quotas.MaxMessageSize
                : TcpMessageLimits.DefaultMaxMessageSize;
            int requestLimit = Math.Max(1, Math.Min(
                TcpMessageLimits.DefaultMaxChunkCount, retainedLimit / Math.Max(1, m_quotas.MaxBufferSize)));
            var requests = new List<Task>();
            var sendGate = new SemaphoreSlim(1, 1);
            var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken requestCancellation = shutdown.Token;
            WebSocketCloseStatus closeStatus = WebSocketCloseStatus.NormalClosure;
            string closeDescription = string.Empty;
            byte[]? receiveBuffer = null;
            try
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    receiveBuffer ??= m_bufferManager.TakeBuffer(
                        m_quotas.MaxBufferSize,
                        nameof(AcceptWebSocketOpenApiAsync),
                        ct);

                    int totalRead = 0;
                    bool completed;
                    do
                    {
                        WebSocketReceiveResult result = await ws
                            .ReceiveAsync(
                                new ArraySegment<byte>(
                                    receiveBuffer,
                                    totalRead,
                                    receiveBuffer.Length - totalRead),
                                ct)
                            .ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            return;
                        }
                        totalRead += result.Count;
                        if (totalRead > m_quotas.MaxBufferSize)
                        {
                            closeStatus = WebSocketCloseStatus.MessageTooBig;
                            closeDescription = "Message exceeded configured limit.";
                            return;
                        }
                        completed = result.EndOfMessage;
                        activity?.BeginMessage();
                        if (!completed && result.Count == 0)
                        {
                            // Zero-progress continuation-frame guard. A peer
                            // that streams empty continuation frames without
                            // ever terminating the message would spin this
                            // loop (CPU DoS). Mirrors the
                            // WebSocketByteTransport guard for opcua+uacp.
                            closeStatus = WebSocketCloseStatus.MessageTooBig;
                            closeDescription = "WebSocket continuation frame made no progress.";
                            return;
                        }
                    }
                    while (!completed);

                    for (int index = requests.Count - 1; index >= 0; index--)
                    {
                        Task completedRequest = requests[index];
                        if (completedRequest.IsCompleted)
                        {
                            await completedRequest.ConfigureAwait(false);
                            requests.RemoveAt(index);
                        }
                    }
                    if (requests.Count >= requestLimit)
                    {
                        closeStatus = kWebSocketTryAgainLater;
                        closeDescription = "Server request capacity is exhausted.";
                        return;
                    }

                    using var admission = new OpenApiWebSocketAdmission();
                    IServerResourceIsolationProvider? isolation = m_quotas.ResourceIsolationProvider;
                    if (isolation != null && !admission.TryAcquire(isolation, remoteEndpoint, totalRead))
                    {
                        closeStatus = kWebSocketTryAgainLater;
                        closeDescription = "Server request capacity is exhausted.";
                        return;
                    }
                    requestCancellation.ThrowIfCancellationRequested();
                    // Charge the exact retained frame copy (at least one byte for an empty frame).
                    // The connection's existing body lease continues to cover its receive buffer.
                    byte[] messageBytes = new byte[totalRead];
                    Buffer.BlockCopy(receiveBuffer, 0, messageBytes, 0, totalRead);
                    IDisposable? requestActivity = null;
                    if (activity != null)
                    {
                        if (!activity.TryTrackRequest(out WebSocketActivity.RequestActivity trackedActivity))
                        {
                            return;
                        }
                        requestActivity = trackedActivity;
                    }
                    Task request = admission.RunAsync(async () => await ProcessAdmittedOpenApiWebSocketRequestAsync(
                            ws, sendGate, activity, channelContext, messageBytes, requestCancellation)
                            .ConfigureAwait(false),
                        requestActivity);
                    requests.Add(request);
                }
            }
            catch (OperationCanceledException)
            {
                // Request aborted; normal shutdown.
            }
            catch (Exception ex)
            {
                m_logger.UnexpectedOpenApiWebSocketError(ex);
            }
            finally
            {
                await StopOpenApiWebSocketRequestsAsync(
                    requests, sendGate, shutdown, ws, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                if (receiveBuffer != null)
                {
                    m_bufferManager.ReturnBuffer(receiveBuffer, nameof(AcceptWebSocketOpenApiAsync));
                }
                try
                {
                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        await ws.CloseOutputAsync(
                            closeStatus,
                            closeDescription,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (WebSocketException exception)
                {
                    m_logger.UnexpectedOpenApiWebSocketError(exception);
                }
                finally
                {
                    ws.Dispose();
                }
            }
        }

        /// <summary>
        /// Owns request admission until copying succeeds and the processing task takes over.
        /// Rejection, cancellation or preparation failure returns every acquired lease.
        /// </summary>
        internal sealed class OpenApiWebSocketAdmission : IDisposable
        {
            /// <summary>
            /// Acquires both stages using only the observed source before decoding or allocating a copy.
            /// The core scheduler independently classifies, validates and leases the decoded request.
            /// </summary>
            public bool TryAcquire(
                IServerResourceIsolationProvider provider,
                IPEndPoint? remoteEndpoint,
                int messageSize)
            {
                ResourceIsolationOwner owner = provider.ClassifyConnection(remoteEndpoint);
                return provider.TryAcquire(
                    ResourceIsolationStage.RequestQueue, owner, 1, out m_requestLease, out _) &&
                    provider.TryAcquire(
                        ResourceIsolationStage.RequestQueueBytes, owner,
                        Math.Max(1, messageSize), out m_bodyLease, out _);
            }

            /// <summary>
            /// Transfers leases synchronously into the task's scopes before scheduling any work.
            /// Scheduling is not cancellable, so even a late worker enters and releases its leases.
            /// </summary>
            public async Task RunAsync(Func<Task> process, IDisposable? activity = null)
            {
                using IDisposable? retainedActivity = activity;
                using IDisposable? requestLease = Interlocked.Exchange(ref m_requestLease, null);
                using IDisposable? bodyLease = Interlocked.Exchange(ref m_bodyLease, null);
                await Task.Run(process, CancellationToken.None).ConfigureAwait(false);
            }

            /// <summary>
            /// Returns untransferred admission even if returning one lease fails.
            /// </summary>
            public void Dispose()
            {
                try
                {
                    Interlocked.Exchange(ref m_bodyLease, null)?.Dispose();
                }
                finally
                {
                    Interlocked.Exchange(ref m_requestLease, null)?.Dispose();
                }
            }

            private IDisposable? m_requestLease;
            private IDisposable? m_bodyLease;
        }

        /// <summary>
        /// Tracks complete-message activity independently of WebSocket control frames. Active
        /// requests cannot be reclaimed; partial messages do not extend the inactivity deadline.
        /// </summary>
        private sealed class WebSocketActivity : IDisposable
        {
            /// <summary>
            /// Starts a per-connection sweep using the listener's monotonic clock.
            /// </summary>
            public WebSocketActivity(HttpsTransportListener owner, UaScConnectionAdmission.Lease lease)
            {
                m_owner = owner;
                m_lease = lease;
                ChannelId = Utils.Format("{0}-{1}", owner.ListenerId, Interlocked.Increment(ref owner.m_nextChannelId));
                Touch();
                if (owner.m_quotas.ChannelLifetime > 0)
                {
                    TimeSpan period = TimeSpan.FromMilliseconds(Math.Max(1, owner.m_quotas.ChannelLifetime / 2));
                    m_timer = owner.TimeProvider.CreateTimer(CheckInactive, null, period, period);
                }
            }

            /// <summary>
            /// Gets the physical connection's unique session-binding identity.
            /// </summary>
            public string ChannelId { get; }

            /// <summary>
            /// Gets elapsed milliseconds since complete-message or session activity.
            /// </summary>
            public double Elapsed =>
                m_owner.TimeProvider.GetElapsedTime(Volatile.Read(ref m_lastActive)).TotalMilliseconds;

            /// <summary>
            /// Keeps a decoded request and its response protected until processing finishes.
            /// </summary>
            public bool TryTrackRequest(out RequestActivity requestActivity)
            {
                lock (m_lock)
                {
                    if (m_closed)
                    {
                        requestActivity = default;
                        return false;
                    }
                    m_pendingRequests++;
                    m_partialMessage = false;
                    Touch();
                    requestActivity = new RequestActivity(this);
                    return true;
                }
            }

            /// <summary>
            /// Protects a received message until it is complete and its request is tracked.
            /// </summary>
            public void BeginMessage()
            {
                lock (m_lock)
                {
                    m_partialMessage = true;
                }
            }

            /// <summary>
            /// Records complete-message or server-session activity.
            /// </summary>
            public void Touch()
            {
                Volatile.Write(ref m_lastActive, m_owner.TimeProvider.GetTimestamp());
            }

            /// <summary>
            /// Whether closing the WebSocket frees shared connection capacity.
            /// </summary>
            public bool UsesSharedCapacity => m_lease.UsesSharedConnectionCapacity;

            /// <summary>
            /// Marks a pending request as waiting only for the peer to read its response.
            /// </summary>
            public SendActivity TrackSend()
            {
                lock (m_lock)
                {
                    if (m_pendingSends++ == 0)
                    {
                        m_sendWaitStarted = m_owner.TimeProvider.GetTimestamp();
                    }
                }
                return new SendActivity(this);
            }

            /// <summary>
            /// Closes a connection with no committed session, partial message or pending request.
            /// </summary>
            /// <remarks>
            /// A response still being written protects the connection only for
            /// <see cref="TcpListenerChannel.SessionlessWriteGrace"/>, as on an opc.tcp
            /// channel. The peer decides how fast it reads, so it could otherwise keep
            /// one response outstanding on every socket by reading slowly, and hold every
            /// connection slot without a credential. Once that grace is over, a further
            /// message the peer has begun does not protect the connection either.
            /// </remarks>
            public bool TryReclaim()
            {
                lock (m_lock)
                {
                    if (m_closed ||
                        ((m_partialMessage || m_pendingRequests != 0) &&
                            !IsWaitingForPeerToRead(TcpListenerChannel.SessionlessWriteGrace)) ||
                        m_owner.m_quotas.SessionBindingProvider?.HasSession(ChannelId) == true)
                    {
                        return false;
                    }
                    m_closed = true;
                }
                m_lease.Close();
                return true;
            }

            /// <summary>
            /// Whether every pending request has its response ready and the peer has
            /// accepted none of them for longer than <paramref name="grace"/>. A request
            /// that is still being processed is never such a wait. Evaluated under the lock.
            /// </summary>
            private bool IsWaitingForPeerToRead(TimeSpan grace)
            {
                return m_pendingSends != 0 &&
                    m_pendingSends == m_pendingRequests &&
                    m_owner.TimeProvider.GetElapsedTime(m_sendWaitStarted) > grace;
            }

            /// <summary>
            /// Ends the wait of one response; the next one starts a fresh interval.
            /// </summary>
            private void CompleteSend()
            {
                lock (m_lock)
                {
                    m_pendingSends--;
                    m_sendWaitStarted = m_owner.TimeProvider.GetTimestamp();
                }
            }

            /// <summary>
            /// Stops monitoring after the receive loop ends.
            /// </summary>
            public void Dispose()
            {
                lock (m_lock)
                {
                    m_closed = true;
                }
                m_timer?.Dispose();
            }

            /// <summary>
            /// Closes silent peers even if they send only fragments or WebSocket control
            /// frames, and peers that have not read a response for the channel lifetime.
            /// A request that is still being processed keeps the connection.
            /// </summary>
            private void CheckInactive(object? state)
            {
                try
                {
                    lock (m_lock)
                    {
                        TimeSpan lifetime = TimeSpan.FromMilliseconds(m_owner.m_quotas.ChannelLifetime);
                        if (m_closed ||
                            (m_pendingRequests != 0
                                ? !IsWaitingForPeerToRead(lifetime)
                                : Elapsed <= m_owner.m_quotas.ChannelLifetime))
                        {
                            return;
                        }
                        m_closed = true;
                    }
                    m_owner.m_logger.WssJsonChannelInactive();
                    m_lease.Close();
                }
                catch (Exception exception)
                {
                    m_owner.m_logger.UnexpectedJsonWebSocketError(exception);
                }
            }

            /// <summary>
            /// Releases in-flight protection and starts a fresh idle interval after the response.
            /// </summary>
            private void CompleteRequest()
            {
                lock (m_lock)
                {
                    m_pendingRequests--;
                    Touch();
                }
            }

            /// <summary>
            /// Owns in-flight protection for one admitted request.
            /// </summary>
            public readonly struct RequestActivity(WebSocketActivity owner) : IDisposable
            {
                /// <inheritdoc/>
                public void Dispose()
                {
                    owner.CompleteRequest();
                }
            }

            /// <summary>
            /// Marks one response as being written until disposed. The default value tracks nothing.
            /// </summary>
            public readonly struct SendActivity(WebSocketActivity? owner) : IDisposable
            {
                /// <inheritdoc/>
                public void Dispose()
                {
                    owner?.CompleteSend();
                }
            }

            /// <summary>
            /// Listener providing quotas, logging and the monotonic clock.
            /// </summary>
            private readonly HttpsTransportListener m_owner;

            /// <summary>Physical reservation released on idle closure.</summary>
            private readonly UaScConnectionAdmission.Lease m_lease;

            /// <summary>Periodic idle sweep, absent when the lifetime is disabled.</summary>
            private readonly ITimer? m_timer;

            /// <summary>Serializes activity claims against reclamation.</summary>
            private readonly Lock m_lock = new();

            /// <summary>Last complete-message or session activity timestamp.</summary>
            private long m_lastActive;

            /// <summary>Requests still processing or sending a response.</summary>
            private int m_pendingRequests;

            /// <summary>Pending requests whose response is ready and waits for the peer to read.</summary>
            private int m_pendingSends;

            /// <summary>When the oldest response still being written started to wait.</summary>
            private long m_sendWaitStarted;

            /// <summary>Whether a fragmented message is being assembled.</summary>
            private bool m_partialMessage;

            /// <summary>Whether cleanup has claimed this connection.</summary>
            private bool m_closed;
        }

        /// <summary>
        /// Observes processing failures and checks cancellation before decoding an admitted frame.
        /// The admission task retains ownership until this operation, including its send, exits.
        /// </summary>
        private async Task ProcessAdmittedOpenApiWebSocketRequestAsync(
            WebSocket socket,
            SemaphoreSlim sendGate,
            WebSocketActivity? activity,
            SecureChannelContext channelContext,
            byte[] messageBytes,
            CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await ProcessOpenApiWebSocketRequestAsync(
                    socket, sendGate, activity, channelContext, messageBytes, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The task still owns and releases admission even if cancelled before dispatch.
            }
            catch (Exception exception)
            {
                m_logger.UnexpectedOpenApiWebSocketError(exception);
                socket.Abort();
            }
        }

        /// <summary>
        /// Cancels admitted requests and bounds connection shutdown without releasing the
        /// resources of a worker that has not actually finished.
        /// </summary>
        private async Task StopOpenApiWebSocketRequestsAsync(
            List<Task> requests,
            SemaphoreSlim sendGate,
            CancellationTokenSource shutdown,
            WebSocket socket,
            TimeSpan timeout)
        {
            try
            {
                shutdown.Cancel();
            }
            catch (AggregateException exception)
            {
                m_logger.UnexpectedOpenApiWebSocketError(exception);
            }
            Task drained = CompleteOpenApiWebSocketRequestsAsync(requests, sendGate, shutdown);
            try
            {
                await drained.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                m_logger.UnexpectedOpenApiWebSocketError(exception);
                socket.Abort();
            }
        }

        /// <summary>
        /// Keeps send synchronization and cancellation alive until every admitted task exits,
        /// even if the connection's bounded shutdown wait expires first.
        /// </summary>
        private async Task CompleteOpenApiWebSocketRequestsAsync(
            List<Task> requests,
            SemaphoreSlim sendGate,
            CancellationTokenSource shutdown)
        {
            using (sendGate)
            using (shutdown)
            {
                try
                {
                    await Task.WhenAll(requests).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    m_logger.UnexpectedOpenApiWebSocketError(exception);
                }
            }
        }

        /// <summary>
        /// Processes concurrent OpenAPI messages while serializing response frames on their WebSocket.
        /// </summary>
        private async ValueTask ProcessOpenApiWebSocketRequestAsync(
            WebSocket socket,
            SemaphoreSlim sendGate,
            WebSocketActivity? activity,
            SecureChannelContext channelContext,
            byte[] messageBytes,
            CancellationToken ct)
        {
            // OPC 10000-6 §7.5.2 and G.3 name the Service in the envelope of the message;
            // a message with a UaTypeId, as in opcua+uajson, is accepted as well. The
            // response has the form of the request.
            bool hasEnvelope = OpenApiMessageEnvelope.IsEnvelope(messageBytes, m_quotas.MessageContext);
            IServiceResponse response;
            try
            {
                IServiceRequest request;
                if (hasEnvelope)
                {
                    request = OpenApiMessageEnvelope.Decode<IServiceRequest>(
                        messageBytes, m_quotas.MessageContext, out ArrayOf<string?> localeIds);
                    if (localeIds.Count > 0)
                    {
                        channelContext = channelContext.ForRequest(localeIds);
                    }
                }
                else
                {
                    request = ServiceRequestDecoder.FromJson(messageBytes, m_quotas.MessageContext);
                }
                request.RequestHeader ??= new RequestHeader();
                if (channelContext.EndpointDescription == null && !IsDiscoveryRequest(request.TypeId))
                {
                    // Fail closed like the binary and JSON paths: without a matching
                    // SecurityMode.None endpoint the channel is discovery-only.
                    response = EndpointBase.CreateFault(
                        m_logger,
                        request,
                        new ServiceResultException(
                            StatusCodes.BadSecurityPolicyRejected,
                            "Channel can only be used for discovery."));
                }
                else
                {
                    response = await m_callback!.ProcessRequestAsync(channelContext, request, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ServiceResultException exception)
            {
                response = JsonRequestMapper.CreateOpenApiFault(
                    m_logger, messageBytes, hasEnvelope, exception, m_quotas.MessageContext);
            }
            catch (Exception exception)
            {
                m_logger.ErrorProcessingOpenApiRequest(exception);
                response = JsonRequestMapper.CreateOpenApiFault(
                    m_logger, messageBytes, hasEnvelope, exception, m_quotas.MessageContext);
            }
            ct.ThrowIfCancellationRequested();
            byte[] payload = JsonRequestMapper.EncodeResponse(response, m_quotas.MessageContext, hasEnvelope);

            // encoded: the response is no longer read (releases pooled and leased payloads).
            (response as IPooledEncodeable)?.Reuse();

            // From here on the peer decides how long the request stays pending: the
            // responses of one socket are written one after the other.
            using WebSocketActivity.SendActivity sending = activity?.TrackSend() ?? default;
            await sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text,
                    endOfMessage: true, ct).ConfigureAwait(false);
            }
            catch (WebSocketException exception)
            {
                m_logger.UnexpectedOpenApiWebSocketError(exception);
                socket.Abort();
            }
            finally
            {
                sendGate.Release();
            }
        }

        /// <summary>
        /// Encodes a service response and writes it back.
        /// </summary>
        private async Task WriteServiceResponseAsync(
            HttpContext context,
            IServiceResponse response,
            CancellationToken ct)
        {
            byte[] encodedResponse = BinaryEncoder.EncodeMessage(response, m_quotas.MessageContext);

            // encoded: the response is no longer read (releases pooled and leased payloads).
            (response as IPooledEncodeable)?.Reuse();
            context.Response.ContentLength = encodedResponse.Length;
            context.Response.ContentType = context.Request.ContentType;
            context.Response.StatusCode = (int)HttpStatusCode.OK;
#if NET5_0_OR_GREATER
            await context
                .Response.Body.WriteAsync(encodedResponse.AsMemory(0, encodedResponse.Length), ct)
                .ConfigureAwait(false);
#else
            await context
                .Response.Body.WriteAsync(encodedResponse, 0, encodedResponse.Length, ct)
                .ConfigureAwait(false);
#endif
        }

        /// <summary>
        /// Writes a plain-text transport response without a UA service envelope.
        /// </summary>
        private static Task WriteResponseAsync(
            HttpResponse response,
            string message,
            HttpStatusCode status)
        {
            response.ContentLength = message.Length;
            response.ContentType = kHttpsContentType;
            response.StatusCode = (int)status;
            return response.WriteAsync(message);
        }

        /// <summary>
        /// Identifies requests allowed when the channel has no matching non-discovery endpoint.
        /// </summary>
        private static bool IsDiscoveryRequest(ExpandedNodeId typeId)
        {
            return typeId == DataTypeIds.GetEndpointsRequest ||
                typeId == DataTypeIds.FindServersRequest ||
                typeId == DataTypeIds.FindServersOnNetworkRequest;
        }

        /// <summary>
        /// Returns true when the DER encoded TLS client certificate is the leaf
        /// (first certificate) of the CreateSession ClientCertificate chain blob.
        /// A DER certificate is self-delimiting, so a byte prefix match means the
        /// first element of the blob is exactly that certificate.
        /// </summary>
        internal static bool IsLeafOfCertificateChain(byte[]? tlsCertificate, ByteString certificateChain)
        {
            return tlsCertificate != null &&
                tlsCertificate.Length > 0 &&
                certificateChain.Span.StartsWith(tlsCertificate);
        }

        /// <summary>
        /// Validate TLS client certificate at TLS handshake.
        /// </summary>
        /// <param name="clientCertificate">Client certificate</param>
        /// <param name="chain">Certificate chain</param>
        /// <param name="sslPolicyErrors">SSl policy errors</param>
        private bool ValidateClientCertificate(
            X509Certificate2? clientCertificate,
            X509Chain? chain,
            SslPolicyErrors sslPolicyErrors)
        {
            return ValidateClientCertificateWithUaValidator(
                m_quotas.CertificateValidator,
                clientCertificate,
                chain,
                sslPolicyErrors);
        }

        /// <summary>
        /// Minimal <see cref="ITcpChannelListener"/> adapter that the WSS
        /// reverse-connect uses to give the <see cref="TcpServerChannel"/>
        /// a back-reference to this listener without going through the
        /// shared multi-channel <see cref="WssChannelListener"/> path.
        /// </summary>
        private sealed class ReverseConnectChannelOwner : ITcpChannelListener
        {
            internal ReverseConnectChannelOwner(HttpsTransportListener owner)
            {
                m_owner = owner;
            }

            public Uri EndpointUrl => m_owner.EndpointUrl;

            public void ChannelClosed(uint channelId)
            {
                // No-op: the WSS reverse channel is per-connection; the
                // listener does not maintain a channel registry for it.
            }

            public bool ReconnectToExistingChannel(
                TcpListenerChannel reconnectingChannel,
                IUaSCByteTransport transport,
                uint requestId,
                uint sequenceNumber,
                uint channelId,
                Certificate clientCertificate,
                ChannelToken token,
                OpenSecureChannelRequest request)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTcpSecureChannelUnknown,
                    "Reverse-connect WSS channels do not support reconnect-to-existing-channel.");
            }

            public Task<bool> TransferListenerChannelAsync(uint channelId, string serverUri, Uri endpointUrl)
            {
                return Task.FromResult(false);
            }

            private readonly HttpsTransportListener m_owner;
        }

#if !NET8_0_OR_GREATER
        /// <summary>
        /// Adapts a legacy <see cref="IWebHost"/> to the
        /// <see cref="IHost"/> contract used by the shared-host registry.
        /// </summary>
        private sealed class WebHostAsIHost : IHost
        {
            public WebHostAsIHost(IWebHost webHost)
            {
                m_webHost = webHost;
            }

            public IServiceProvider Services => m_webHost.Services;

            public Task StartAsync(CancellationToken ct = default)
            {
                return m_webHost.StartAsync(ct);
            }

            public Task StopAsync(CancellationToken ct = default)
            {
                return m_webHost.StopAsync(ct);
            }

            public void Dispose()
            {
                m_webHost.Dispose();
            }

            private readonly IWebHost m_webHost;
        }
#endif

        /// <summary>
        /// Carries physical admission from the connection pipeline into HTTP and WebSocket request handling.
        /// </summary>
        private interface IHttpsTransportAdmissionFeature
        {
            /// <summary>
            /// Gets the physical connection lease shared by requests on this transport.
            /// </summary>
            UaScConnectionAdmission.Lease Lease { get; }

            /// <summary>
            /// Gets the reclaim callback of a shared host, which looks at all its listeners,
            /// or null when the listener owns the host.
            /// </summary>
            Func<bool>? SharedReclaimCapacity { get; }

            /// <summary>
            /// Gets the request activity that makes the connection reclaimable
            /// while it has no request in flight, or null when it is not tracked.
            /// </summary>
            HttpConnectionActivity? Activity { get; }

            /// <summary>
            /// Gets the tracked HTTP connections of the admission scope that
            /// counts this connection, or null when they are not tracked.
            /// </summary>
            HttpConnectionActivityRegistry? Connections { get; }

            /// <summary>
            /// Gets the TLS certificate the host presents on this connection.
            /// </summary>
            byte[]? ServerCertificate { get; }
        }

        /// <summary>
        /// Exposes a borrowed physical lease without transferring ownership to individual HTTP requests.
        /// </summary>
        /// <param name="lease">Lease retained by the physical connection pipeline.</param>
        /// <param name="sharedReclaimCapacity">Reclaim callback of a shared host.</param>
        /// <param name="activity">Request activity of the connection.</param>
        /// <param name="connections">Tracked HTTP connections of the admission scope.</param>
        /// <param name="serverCertificate">TLS certificate the host presents on the connection.</param>
        private sealed class HttpsTransportAdmissionFeature(
            UaScConnectionAdmission.Lease lease,
            Func<bool>? sharedReclaimCapacity,
            HttpConnectionActivity? activity,
            HttpConnectionActivityRegistry? connections,
            byte[]? serverCertificate)
            : IHttpsTransportAdmissionFeature
        {
            /// <inheritdoc/>
            public Func<bool>? SharedReclaimCapacity { get; } = sharedReclaimCapacity;

            /// <inheritdoc/>
            public HttpConnectionActivity? Activity { get; } = activity;

            /// <inheritdoc/>
            public HttpConnectionActivityRegistry? Connections { get; } = connections;

            /// <inheritdoc/>
            public byte[]? ServerCertificate { get; } = serverCertificate;

            /// <summary>
            /// Gets the physical reservation rather than a separate per-request admission.
            /// </summary>
            public UaScConnectionAdmission.Lease Lease { get; } = lease;
        }

        /// <summary>
        /// Binds independent physical admission to the shared host's lifetime rather than one routed listener.
        /// </summary>
        /// <param name="admission">Admission scope owned by the shared host.</param>
        /// <param name="logger">Reports connection cleanup failures during host shutdown.</param>
        /// <param name="sharedCapacityReclaimer">
        /// Lets the other listeners reclaim the host's connections, registered
        /// once the host exists; null for a reverse-connect host.
        /// </param>
        private sealed class AdmissionHostLifetime(
            UaScConnectionAdmission admission,
            ILogger logger,
            Func<bool>? sharedCapacityReclaimer) : IHostedService
        {
            /// <summary>
            /// Enables physical admission when the shared host starts.
            /// </summary>
            public Task StartAsync(CancellationToken cancellationToken)
            {
                admission.Start();
                if (sharedCapacityReclaimer != null)
                {
                    admission.SetSharedCapacityReclaimer(sharedCapacityReclaimer);
                }
                return Task.CompletedTask;
            }

            /// <summary>
            /// Stops admission and reports aggregate cleanup failures without interrupting host shutdown.
            /// </summary>
            public Task StopAsync(CancellationToken cancellationToken)
            {
                try
                {
                    admission.Stop();
                }
                catch (AggregateException ex)
                {
                    logger.WssAdmissionStopFailed(ex);
                }
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Per-WebSocket adapter that lets a single <see cref="TcpServerChannel"/>
        /// run inside the HTTPS listener without needing a full
        /// <see cref="ITcpChannelListener"/>-shaped lifecycle. There is one
        /// <see cref="WssChannelListener"/> per accepted WebSocket; it tracks
        /// one channel for reverse-connect handoff. The admission lease tracks
        /// physical close independently of that channel's lifetime.
        /// </summary>
        private sealed class WssChannelListener : ITcpChannelListener
        {
            internal WssChannelListener(HttpsTransportListener owner)
            {
                m_owner = owner;
            }

            public Uri EndpointUrl => m_owner.EndpointUrl;

            public bool ReconnectToExistingChannel(
                TcpListenerChannel reconnectingChannel,
                IUaSCByteTransport transport,
                uint requestId,
                uint sequenceNumber,
                uint channelId,
                Certificate clientCertificate,
                ChannelToken token,
                OpenSecureChannelRequest request)
            {
                // Each WSS upgrade owns exactly one channel; reconnect over a
                // different WebSocket would require a different listener.
                throw new ServiceResultException(
                    StatusCodes.BadTcpSecureChannelUnknown,
                    "Reconnect is not supported on the WSS transport.");
            }

            /// <summary>
            /// Hands off a reverse transport without releasing physical admission when its channel is disposed.
            /// </summary>
            public async Task<bool> TransferListenerChannelAsync(uint channelId, string serverUri, Uri endpointUrl)
            {
                // Forward (non-reverse) WSS upgrades never need a transfer.
                if (!m_owner.m_reverseConnectListener || m_channel == null || channelId != m_channelId)
                {
                    return false;
                }

                ConnectionWaitingHandlerAsync? handler = m_owner.ConnectionWaiting;
                if (handler == null)
                {
                    return false;
                }

                IUaSCByteTransport? transport = await m_channel.DetachTransportAsync()
                    .ConfigureAwait(false);
                if (transport == null)
                {
                    return false;
                }

                var args = new TcpConnectionWaitingEventArgs(serverUri, endpointUrl, transport);
                try
                {
                    await handler(m_owner, args).ConfigureAwait(false);
                    if (args.Accepted && transport is IUaSCHandshakeCompletionSource completion)
                    {
                        completion.CompleteHandshake();
                    }
                }
                catch
                {
                    transport.Close();
                    throw;
                }
                if (args.Accepted)
                {
                    // The admission lease keeps the request and its capacity
                    // alive until the adopted transport physically closes.
                    TcpListenerChannel? toDispose = Interlocked.Exchange(ref m_channel, null);
                    toDispose?.Dispose();
                    return true;
                }

                // Caller rejected: re-attach the transport so the channel
                // can keep working on retry.
                m_channel.Transport = transport;
                m_channel.StartReceiveLoop();
                return false;
            }

            /// <summary>
            /// Leaves admission ownership with the physical transport rather than the channel registry.
            /// </summary>
            public void ChannelClosed(uint channelId)
            {
                // Physical transport close, not channel registration, ends the request.
                m_owner.m_wssChannels.TryRemove(channelId, out _);
            }

            internal void AttachChannel(uint channelId, TcpListenerChannel channel)
            {
                m_channelId = channelId;
                m_channel = channel;
                m_owner.m_wssChannels[channelId] = channel;
            }

            private readonly HttpsTransportListener m_owner;
            private uint m_channelId;
            private TcpListenerChannel? m_channel;
        }

        private const string kHttpsContentType = "text/plain";
        private const string kApplicationContentType = "application/octet-stream";
        private const string kAuthorizationKey = "Authorization";
        private const string kBearerKey = "Bearer";

        /// <summary>
        /// WebSocket "Try Again Later" close status for temporary server capacity exhaustion.
        /// </summary>
        private const WebSocketCloseStatus kWebSocketTryAgainLater = (WebSocketCloseStatus)1013;

        /// <summary>
        /// Budgets two body-size units for reader growth storage and one for the retained payload copy.
        /// </summary>
        private const long kRetainedBodyBufferMultiplicity = 3L;
        private const long kPeerBodyCeilingMultiplicity = 2L;
        private PeerBodyLedger? m_peerBodyLedger;

        private List<EndpointDescription> m_descriptions = null!;
        private ChannelQuotas m_quotas = null!;
        private UaScConnectionAdmission? m_admission;

        /// <summary>
        /// The physical HTTP connections of a host this listener owns, reclaimable
        /// while they have no request in flight.
        /// </summary>
        private readonly HttpConnectionActivityRegistry m_httpConnections = new();
        private readonly ConcurrentDictionary<UaScConnectionAdmission.Lease, byte> m_activeUpgrades = new();

        /// <summary>
        /// JSON WebSocket activity indexed by unique physical connection identity.
        /// </summary>
        private readonly ConcurrentDictionary<string, WebSocketActivity> m_jsonWebSocketActivity = new();
        private int m_admissionStopped;
        private BufferManager m_bufferManager = null!;
        private readonly IBufferManagerFactory m_bufferManagerFactory;
        private ITransportListenerCallback? m_callback;
        private TaskCompletionSource<bool> m_acceptGate = CreateAcceptGate(accepting: true);
        private bool m_acceptRequested = true;
        private readonly Lock m_acceptLock = new();
#if NET8_0_OR_GREATER
        private IHost? m_host;
#else
        private IWebHost? m_host;
#endif
        private SharedHostLease? m_sharedHostLease;
        private ICertificateRegistry m_serverCertProvider = null!;
        private Certificate? m_pinnedServerCert;

        /// <summary>
        /// A failed shared-host rotation left the host on the previous TLS certificate.
        /// </summary>
        private bool m_tlsRotationIncomplete;
        private X509Certificate2? m_pinnedServerCertX509;
        private bool m_mutualTlsEnabled;
        private string m_sharedHostSettings = string.Empty;
        private bool m_reverseConnectListener;

        /// <summary>
        /// Tracks outbound reverse-connect TcpServerChannels owned by this
        /// listener. CreateReverseConnection registers each new channel;
        /// OnHttpsReverseHelloComplete + DisposeAsync drain the set so any
        /// ServerCertificateChain loaded during SetEndpointUrl is released
        /// deterministically — these channels live on outbound WS transports
        /// that are not bound to the Kestrel host lifecycle, so listener
        /// teardown must close them explicitly.
        /// </summary>
        private readonly ConcurrentDictionary<TcpServerChannel, byte> m_reverseConnectChannels = new();

        /// <summary>
        /// Tracks binary WebSocket channels for application peer-trust revalidation.
        /// </summary>
        private readonly ConcurrentDictionary<uint, TcpListenerChannel> m_wssChannels = new();
        private int m_nextChannelId;
        private readonly ILogger m_logger;
        private readonly ITelemetryContext m_telemetry;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="HttpsTransportListener"/>.
    /// </summary>
    internal static partial class HttpsTransportListenerLog
    {
        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 0, Level = LogLevel.Error,
            Message = "HTTPSLISTENER reverse connect handshake failed.")]
        public static partial void ReverseConnectHandshakeFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 1, Level = LogLevel.Warning,
            Message = "HTTPSLISTENER cannot share Kestrel host on {Key}; falling back to private host.")]
        public static partial void CannotShareKestrelHost(
            this ILogger logger,
            Exception exception,
            [NetworkAddress] SharedHostKey key);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 2, Level = LogLevel.Trace,
            Message = "Copy of the private key for https was denied: {Message}")]
        public static partial void PrivateKeyCopyDenied(this ILogger logger, [SensitiveText] string message);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 3, Level = LogLevel.Error,
            Message = "{Message}")]
        public static partial void ClientTlsCertificateMismatch(this ILogger logger, string message);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 4, Level = LogLevel.Error,
            Message = "{Message}")]
        public static partial void UnexpectedErrorProcessingRequest(
            this ILogger logger,
            Exception exception,
            string message);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 5, Level = LogLevel.Warning,
            Message = "WSSLISTENER - opcua+openapi+<accesstoken> upgrade rejected: " +
                "bearer credentials in the sub-protocol name must not flow over plain HTTP.")]
        public static partial void OpenApiTokenRejectedPlainHttp(this ILogger logger);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 6, Level = LogLevel.Warning,
            Message = "WSSLISTENER - opcua+openapi+<accesstoken> upgrade rejected: " +
                "no WSS bearer token validator registered.")]
        public static partial void OpenApiTokenValidatorMissing(this ILogger logger);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 7, Level = LogLevel.Error,
            Message = "WSSLISTENER - opcua+openapi+<accesstoken> upgrade rejected: " +
                "bearer token validator threw.")]
        public static partial void OpenApiTokenValidatorThrew(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 8, Level = LogLevel.Error,
            Message = "WSSLISTENER - unexpected error on WebSocket session.")]
        public static partial void UnexpectedWebSocketSessionError(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 9, Level = LogLevel.Error,
            Message = "WSSLISTENER - error processing request {RequestId}.")]
        public static partial void ErrorProcessingRequest(
            this ILogger logger,
            Exception exception,
            uint requestId);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 10, Level = LogLevel.Error,
            Message = "WSSLISTENER - error processing JSON request.")]
        public static partial void ErrorProcessingJsonRequest(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 11, Level = LogLevel.Error,
            Message = "WSSLISTENER - unexpected JSON WebSocket error.")]
        public static partial void UnexpectedJsonWebSocketError(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 12, Level = LogLevel.Error,
            Message = "WSSLISTENER - error processing OpenAPI request.")]
        public static partial void ErrorProcessingOpenApiRequest(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 13, Level = LogLevel.Error,
            Message = "WSSLISTENER - unexpected OpenAPI WebSocket error.")]
        public static partial void UnexpectedOpenApiWebSocketError(this ILogger logger, Exception exception);

        /// <summary>
        /// Reports admission cleanup failures while allowing listener or shared-host shutdown to continue.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 14, Level = LogLevel.Error,
            Message = "WSSLISTENER - failed to close one or more admitted connections during listener shutdown.")]
        public static partial void WssAdmissionStopFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 15, Level = LogLevel.Error,
            Message = "WSSLISTENER - opcua+openapi upgrade rejected: authenticator threw.")]
        public static partial void OpenApiUpgradeAuthenticatorThrew(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 16, Level = LogLevel.Warning,
            Message = "WSSLISTENER - opcua+openapi upgrade rejected: the credential expired at {Expiry}.")]
        public static partial void OpenApiCredentialExpired(this ILogger logger, DateTimeOffset expiry);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 17, Level = LogLevel.Information,
            Message = "WSSLISTENER - opcua+openapi WebSocket closed: the credential expired at {Expiry}.")]
        public static partial void OpenApiWebSocketCredentialExpired(this ILogger logger, DateTimeOffset expiry);

        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 18, Level = LogLevel.Error,
            Message = "WSSLISTENER - opcua+openapi upgrade rejected: identity resolution threw.")]
        public static partial void OpenApiIdentityResolverThrew(this ILogger logger, Exception exception);

        /// <summary>
        /// Reports a failed peer-trust sweep without interrupting revalidation of other channels.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 19, Level = LogLevel.Error,
            Message = "WSSLISTENER - failed to revalidate or close peer channel {ChannelId}.")]
        public static partial void WssPeerTrustRevalidationFailed(
            this ILogger logger,
            Exception exception,
            string channelId);

        /// <summary>
        /// Reports a channel that could not be closed after its server certificate was rotated.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsCertificateRotation + 0, Level = LogLevel.Warning,
            Message = "WSSLISTENER - failed to close channel {ChannelId} for certificate rotation.")]
        public static partial void WssCertificateRotationCloseFailed(
            this ILogger logger,
            Exception exception,
            string channelId);

        /// <summary>
        /// Reports a binary WebSocket channel closed because its send waited longer than the
        /// channel lifetime for a peer that stopped reading.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.HttpsTransportListener + 20, Level = LogLevel.Warning,
            Message = "WSSLISTENER - channel {ChannelId} closed: its send waited {StalledMs} ms for the peer " +
                "to read, {QueuedBytes} bytes queued.")]
        public static partial void WssChannelWriteStalled(
            this ILogger logger,
            uint channelId,
            long stalledMs,
            long queuedBytes);

        /// <summary>
        /// Reports binary WebSocket inactivity cleanup.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.WssChannelLifetime + 0, Level = LogLevel.Information,
            Message = "WSSLISTENER - channel {ChannelId} closed due to inactivity.")]
        public static partial void WssChannelInactive(this ILogger logger, uint channelId);

        /// <summary>
        /// Reports JSON WebSocket inactivity cleanup.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.WssChannelLifetime + 1, Level = LogLevel.Information,
            Message = "WSSLISTENER - JSON channel closed due to inactivity.")]
        public static partial void WssJsonChannelInactive(this ILogger logger);

        /// <summary>
        /// Reports successful admission reclamation without a session.
        /// </summary>
        [LoggerMessage(EventId = BindingsHttpsEventIds.WssChannelLifetime + 2, Level = LogLevel.Information,
            Message = "WSSLISTENER - reclaimed an unused channel for connection admission.")]
        public static partial void WssChannelReclaimed(this ILogger logger);
    }
}
