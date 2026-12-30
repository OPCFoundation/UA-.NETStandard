// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Net.Http;
using Opc.Ua.Bindings;

namespace Opc.Ua.Client.WebApi
{
    /// <summary>
    /// Options for <see cref="WebApiClient"/>.
    /// </summary>
    public sealed class WebApiClientOptions
    {
        /// <summary>
        /// The OPC UA JSON encoding flavour to advertise on outbound
        /// requests and use to decode responses. Defaults to
        /// <see cref="WebApiEncoding.Compact"/> per Part 6 §5.4.9.
        /// </summary>
        public WebApiEncoding Encoding { get; set; } = WebApiMediaType.DefaultEncoding;

        /// <summary>
        /// Encoding context (namespace tables, server tables, quotas,
        /// telemetry) used to encode requests and decode responses.
        /// When <c>null</c>, the client constructs an empty default
        /// context the first time it is needed.
        /// </summary>
        public IServiceMessageContext? MessageContext { get; set; }

        /// <summary>
        /// Optional <see cref="HttpMessageHandler"/> used to construct
        /// the underlying <c>HttpClient</c>. Set this to inject a
        /// pre-configured handler (e.g. <c>SocketsHttpHandler</c> with
        /// custom client certificates, mock handler in tests).
        /// </summary>
        public HttpMessageHandler? HttpMessageHandler { get; set; }

        /// <summary>
        /// When <c>true</c>, <see cref="HttpMessageHandler"/> is disposed
        /// together with the client. Defaults to <c>false</c>: an injected
        /// handler belongs to the caller, and it is commonly shared between
        /// channels - the first channel to close would otherwise dispose it
        /// and every other channel would fail with
        /// <see cref="System.ObjectDisposedException"/>. The transport channel
        /// sets it to <c>true</c> for the TLS handler it creates itself.
        /// </summary>
        public bool DisposeHandler { get; set; }

        /// <summary>
        /// Bearer token to attach to every outbound request as
        /// <c>Authorization: Bearer &lt;token&gt;</c>. <c>null</c> to
        /// omit the header. Cannot be combined with
        /// <see cref="BasicCredentials"/>.
        /// </summary>
        public string? BearerToken { get; set; }

        /// <summary>
        /// Offers <c>opcua+openapi</c> alongside the token-bearing WSS sub-protocol.
        /// Enable only for listeners known to validate companion tokens: older
        /// listeners may select the base protocol without authenticating the token.
        /// The default is to require the token-bearing protocol.
        /// </summary>
        public bool OfferWssBearerAsCompanion { get; set; }

        /// <summary>
        /// The form of the requests over an <c>opcua+openapi</c> WebSocket. The client
        /// understands responses in both forms. Defaults to
        /// <see cref="WebApiWssMessageFormat.JsonMessage"/>, which servers built with this stack
        /// have always accepted. Not used for HTTPS.
        /// </summary>
        public WebApiWssMessageFormat WssMessageFormat { get; set; }

        /// <summary>
        /// The locales for the responses to requests without a Session, the preferred one first.
        /// They are part of <see cref="WebApiWssMessageFormat.OpenApiEnvelope"/>, and are not
        /// sent in the other form or over HTTPS. A Session has the locales it was activated with.
        /// </summary>
        public ArrayOf<string> WssLocaleIds { get; set; } = [];

        /// <summary>
        /// HTTP Basic credentials to attach as
        /// <c>Authorization: Basic base64(user:password)</c>. <c>null</c>
        /// to omit the header. Cannot be combined with
        /// <see cref="BearerToken"/>.
        /// </summary>
        public (string Username, string Password)? BasicCredentials { get; set; }

        /// <summary>
        /// Per-request timeout for the underlying <c>HttpClient</c>.
        /// Defaults to 100 seconds, matching
        /// <c>HttpClient.Timeout</c>. Set to
        /// <c>System.Threading.Timeout.InfiniteTimeSpan</c> for the
        /// long-poll <c>/publish</c> endpoint so the server-side
        /// <see cref="RequestHeader.TimeoutHint"/> governs cancellation
        /// instead of the client timeout.
        /// </summary>
        public TimeSpan? RequestTimeout { get; set; }

        /// <summary>
        /// When <c>true</c>, requests carry <c>Accept-Encoding: gzip</c> so
        /// a server that compresses responses can answer with gzip
        /// compressed JSON (OPC 10000-6 §7.4.5). Defaults to <c>false</c>.
        /// A gzip response (<c>Content-Encoding: gzip</c>) is decompressed
        /// whether or not it was asked for, within the
        /// <c>MaxMessageSize</c> of <see cref="MessageContext"/>.
        /// </summary>
        public bool AcceptCompressedResponses { get; set; }
    }
}
