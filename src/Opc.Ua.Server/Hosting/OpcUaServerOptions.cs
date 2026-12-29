// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Opc.Ua.Configuration;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// Options for an OPC UA server hosted by the .NET Generic Host via
    /// <see cref="Microsoft.Extensions.DependencyInjection.OpcUaServerBuilderExtensions.AddServer(IOpcUaBuilder,Action{OpcUaServerOptions})"/>.
    /// </summary>
    /// <remarks>
    /// Only the most common knobs are exposed directly. Use
    /// <see cref="ConfigureBuilder"/> for full control of the underlying
    /// server-policy and server-option builder stages. Use
    /// <see cref="OpcUaApplicationOptions.ConfigureSecurity"/> through
    /// <c>ConfigureApplication(...)</c> for post-security certificate and
    /// validation settings. Set <see cref="ConfigurationFile"/> to load the
    /// configuration from an existing OPC UA XML configuration file instead
    /// of building it from these options.
    /// </remarks>
    public sealed class OpcUaServerOptions
    {
        /// <summary>
        /// Application name. Used as the default for the certificate subject
        /// common-name and the PKI root path when those are not set explicitly.
        /// </summary>
        public string ApplicationName { get; set; } = "OpcUaServer";

        /// <summary>
        /// Application URI (e.g. <c>urn:localhost:Org:Product</c>).
        /// </summary>
        public string ApplicationUri { get; set; } = string.Empty;

        /// <summary>
        /// Product URI (e.g. <c>uri:org:product</c>).
        /// </summary>
        public string ProductUri { get; set; } = string.Empty;

        /// <summary>
        /// Optional explicit certificate subject. When not set, defaults to
        /// <c>CN={ApplicationName}, O=OPC Foundation, DC=localhost</c>.
        /// </summary>
        public string SubjectName { get; set; } = string.Empty;

        /// <summary>
        /// Listen URLs. Mutated in place by <c>options.EndpointUrls.Add(...)</c>.
        /// </summary>
        public IList<string> EndpointUrls { get; } = [];

        /// <summary>
        /// Filesystem root used for the certificate stores. When empty, defaults
        /// to the per-user <c>LocalApplicationData/OPC Foundation/{ApplicationName}/pki</c>
        /// directory (e.g. <c>%LOCALAPPDATA%</c> on Windows, <c>~/.local/share</c> on Linux).
        /// </summary>
        public string PkiRoot { get; set; } = string.Empty;

        /// <summary>
        /// Whether unknown peer certificates are auto-accepted. Convenient for
        /// quickstart samples; do not enable in production.
        /// </summary>
        public bool AutoAcceptUntrustedCertificates { get; set; }

        /// <summary>
        /// Whether the server, session and subscription diagnostics
        /// (<see cref="IServerDiagnostics"/>) are enabled.
        /// </summary>
        public bool DiagnosticsEnabled { get; set; } = true;

        /// <summary>
        /// When <c>false</c> (default), the endpoints serve clients only after
        /// every <see cref="IServerStartupTask"/> has run, so no client sees the
        /// server before its post-start wiring is complete. A client that
        /// connects earlier waits and is served afterwards. Set to <c>true</c>
        /// to serve clients as soon as the server is started, while the startup
        /// tasks run, e.g. when a startup task connects to this server itself.
        /// </summary>
        public bool ServeClientsDuringStartupTasks { get; set; }

        /// <summary>
        /// Maximum byte-string length advertised on the transport. Defaults to
        /// 4 MiB.
        /// </summary>
        public uint MaxByteStringLength { get; set; } = 4 * 1024 * 1024;

        /// <summary>
        /// Maximum string length advertised on the transport. Defaults to
        /// <see cref="DefaultEncodingLimits.MaxStringLength"/>.
        /// </summary>
        /// <remarks>
        /// This is a separate quota from <see cref="MaxByteStringLength"/> and
        /// <see cref="MaxArrayLength"/>: none of those govern a <c>String</c>, so a
        /// Server whose address space legitimately carries a long string - a serialised
        /// document, a URI carrying an inline payload - could not raise the limit through
        /// the hosting API at all before this option existed. The Server reports it as
        /// <c>ServerCapabilities.MaxStringLength</c> (OPC 10000-5, 6.3.2). Set it in code:
        /// it is not bound from <c>IConfiguration</c>.
        /// </remarks>
        public uint MaxStringLength { get; set; } = (uint)DefaultEncodingLimits.MaxStringLength;

        /// <summary>
        /// Maximum array length advertised on the transport. Defaults to 1 Mi
        /// elements.
        /// </summary>
        public uint MaxArrayLength { get; set; } = 1024 * 1024;

        /// <summary>
        /// When true (default), <c>AddSignAndEncryptPolicies()</c> is applied to
        /// the configuration builder.
        /// </summary>
        public bool IncludeSignAndEncryptPolicies { get; set; } = true;

        /// <summary>
        /// When true, <c>AddUnsecurePolicyNone()</c> is applied to the
        /// configuration builder. Off by default.
        /// </summary>
        public bool IncludeUnsecurePolicyNone { get; set; }

        /// <summary>
        /// When <c>true</c>, ECC sign-and-encrypt security policies are added
        /// to the configuration builder via
        /// <c>AddEccSignAndEncryptPolicies()</c>. Off by default.
        /// </summary>
        public bool IncludeEccPolicies { get; set; }

        /// <summary>
        /// User-token policies to advertise on every endpoint. Each entry
        /// is appended via
        /// <c>IApplicationConfigurationBuilderServerSelected.AddUserTokenPolicy</c>.
        /// When this list is empty the hosted service falls back to
        /// <see cref="UserTokenType.Anonymous"/>.
        /// </summary>
        public IList<OpcUaUserTokenPolicy> UserTokenPolicies { get; }
            = [];

        /// <summary>
        /// What an anonymous session may do with nodes that carry no
        /// <c>RolePermissions</c>, in namespaces other than namespace 0 that
        /// configure no <c>DefaultRolePermissions</c>. Defaults to
        /// <see cref="AnonymousAccess.ReadOnly"/>: anonymous sessions browse,
        /// read and receive events, while writes, method calls, history
        /// updates and node management need an authenticated user.
        /// </summary>
        /// <remarks>
        /// The hosted server applies
        /// <see cref="ServerDefaultRolePermissions.AnonymousReadOnly"/> as the
        /// server-wide namespace default. To grant an anonymous session more
        /// on selected nodes, set <c>RolePermissions</c> on those nodes or
        /// <c>DefaultRolePermissions</c> on the namespace metadata; both
        /// override this default. <see cref="AnonymousAccess.Unrestricted"/>
        /// restores the behavior of earlier versions and is applied even when
        /// loading an XML configuration.
        /// </remarks>
        public AnonymousAccess AnonymousAccess { get; set; } = AnonymousAccess.ReadOnly;

        /// <summary>
        /// Server-side identity authenticators and trusted JWT issuers.
        /// </summary>
        public OpcUaServerIdentityOptions Identity { get; set; } = new();

        /// <summary>
        /// Maximum message size advertised on the transport, in bytes.
        /// When <c>null</c>, the stack default is kept. When set, the value
        /// is forwarded to
        /// <c>IApplicationConfigurationBuilderTransportQuotas.SetMaxMessageSize</c>.
        /// </summary>
        public int? MaxMessageSize { get; set; }

        /// <summary>
        /// Operation timeout advertised on the transport, in milliseconds.
        /// When <c>null</c>, the stack default is kept. When set, the value
        /// is forwarded to
        /// <c>IApplicationConfigurationBuilderTransportQuotas.SetOperationTimeout</c>.
        /// </summary>
        public int? OperationTimeoutMs { get; set; }

        /// <summary>
        /// Reject SHA-1-signed certificates during certificate validation
        /// (server-wide hardening). Defaults to <c>true</c>; flip to
        /// <c>false</c> only for legacy interop scenarios. Forwarded to
        /// <c>SetRejectSHA1SignedCertificates</c>.
        /// </summary>
        public bool RejectSHA1Certificates { get; set; } = true;

        /// <summary>
        /// Minimum accepted certificate RSA key size during validation.
        /// Defaults to 2048; set to <c>0</c> to keep the stack default.
        /// Forwarded to <c>SetMinimumCertificateKeySize</c>.
        /// </summary>
        public ushort MinCertificateKeySize { get; set; } = 2048;

        /// <summary>
        /// Optional URL of an LDS/GDS registration endpoint. When set, the
        /// hosted service builds a minimal
        /// <see cref="EndpointDescription"/> and forwards it to
        /// <c>SetRegistrationEndpoint</c> so the server registers itself
        /// with the configured discovery server on startup.
        /// </summary>
        public string? RegistrationEndpointUrl { get; set; }

        /// <summary>
        /// Server-side reverse-connect configuration. When non-null the
        /// hosted service builds the equivalent
        /// <see cref="ReverseConnectServerConfiguration"/> and forwards it
        /// to <c>SetReverseConnect</c>.
        /// </summary>
        public ServerReverseConnectOptions? ReverseConnect { get; set; }

        /// <summary>
        /// Operation limits advertised by the server (max nodes per read,
        /// write, browse, etc.). When non-null the hosted service projects
        /// the value into <see cref="OperationLimits"/> and forwards it to
        /// <c>SetOperationLimits</c>.
        /// </summary>
        public OperationLimitsOptions? OperationLimits { get; set; }

        /// <summary>
        /// Optional path to a classic OPC UA application configuration XML
        /// file (e.g. <c>MyServer.Config.xml</c>). When set, the hosted
        /// service loads the <see cref="ApplicationConfiguration"/> from this
        /// file instead of building one from the other options, so existing
        /// applications can adopt dependency injection and keep every setting
        /// from their configuration file (base addresses, security policies,
        /// certificate stores, transport quotas, operation limits, ...).
        /// </summary>
        /// <remarks>
        /// <para>
        /// A relative path is resolved against the current working directory.
        /// The file must validate as a <see cref="ApplicationType.Server"/>
        /// (or client-and-server) configuration.
        /// </para>
        /// <para>
        /// Because the file is authoritative, the options that feed the
        /// configuration builder (<see cref="ApplicationName"/>,
        /// <see cref="EndpointUrls"/>, <see cref="PkiRoot"/>, the policy
        /// toggles, transport quotas, <see cref="ConfigureBuilder"/>, ...)
        /// are not applied on this path. The hosted service logs a warning
        /// that names each one that was changed from its default. Use
        /// <see cref="ConfigureLoadedConfiguration"/> for programmatic
        /// overrides of the loaded file. Options that act on the hosted
        /// server rather than the configuration (<see cref="Identity"/>,
        /// <see cref="ConfigureRateLimits"/>) keep working. This path also
        /// takes precedence over a shared application registered with
        /// <c>ConfigureApplication(...)</c>. Mutually exclusive with
        /// <see cref="ConfigurationStream"/>.
        /// </para>
        /// </remarks>
        public string? ConfigurationFile { get; set; }

        /// <summary>
        /// Optional stream containing a classic OPC UA application
        /// configuration XML document, e.g. an embedded resource. When set,
        /// the hosted service loads the <see cref="ApplicationConfiguration"/>
        /// from this stream instead of building one from the other options,
        /// with the same semantics as <see cref="ConfigurationFile"/>.
        /// </summary>
        /// <remarks>
        /// The stream must remain open until the host starts the server; it
        /// is read once and disposed by the hosted service during startup.
        /// Mutually exclusive with <see cref="ConfigurationFile"/>.
        /// </remarks>
        public Stream? ConfigurationStream { get; set; }

        /// <summary>
        /// Optional callback invoked with the <see cref="ApplicationConfiguration"/>
        /// loaded from <see cref="ConfigurationFile"/> or
        /// <see cref="ConfigurationStream"/>, after the document has been
        /// read and validated but before certificates are checked and the
        /// server starts. Use it to override individual settings from code
        /// without editing the document. Ignored when neither
        /// <see cref="ConfigurationFile"/> nor
        /// <see cref="ConfigurationStream"/> is set.
        /// </summary>
        public Action<ApplicationConfiguration>? ConfigureLoadedConfiguration { get; set; }

        /// <summary>
        /// Optional escape hatch invoked after the standard transport-quota,
        /// server-policy, and server-option steps, but before the application
        /// security configuration is added. Use it to add bespoke server
        /// policies or override server options. Use
        /// <see cref="OpcUaApplicationOptions.ConfigureSecurity"/> through
        /// <c>ConfigureApplication(...)</c> for post-security certificate and
        /// validation settings. Not applied when <see cref="ConfigurationFile"/>
        /// or <see cref="ConfigurationStream"/> is set.
        /// </summary>
        public Action<IApplicationConfigurationBuilderServerSelected>? ConfigureBuilder { get; set; }

        /// <summary>
        /// Optional callback to tune the server's admission-control (rate limiting)
        /// limits: the listener backlog, the inbound-connection token bucket, and
        /// the session-establishment concurrency limit.
        /// </summary>
        /// <remarks>
        /// Rate limiting is ON by default with conservative limits, so this is only
        /// needed to tune or disable it. Ignored when a custom
        /// <see cref="IServerRateLimiterProvider"/> is registered in dependency
        /// injection, which takes precedence.
        /// </remarks>
        public Action<ServerRateLimitOptions>? ConfigureRateLimits { get; set; }

        /// <summary>
        /// Runtime resource isolation. Applied even when loading an XML configuration.
        /// An explicitly registered isolation provider takes precedence over these options.
        /// </summary>
        public ServerResourceIsolationOptions ResourceIsolation { get; set; } = new();
    }
}
