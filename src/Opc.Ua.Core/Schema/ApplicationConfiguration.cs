// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Opc.Ua.Bindings;
using Opc.Ua.Security;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// Stores the configurable configuration information for a UA application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ApplicationConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ApplicationConfiguration()
        {
            m_securityConfiguration = new SecurityConfiguration();
            m_transportConfigurations = [];
            m_properties = [];
            m_extensionObjects = [];

            m_logger = m_telemetry.CreateLogger<ApplicationConfiguration>();
        }

        /// <summary>
        /// The default constructor.
        /// </summary>
        public ApplicationConfiguration(ITelemetryContext telemetry)
        {
            m_securityConfiguration = new SecurityConfiguration();
            m_transportConfigurations = [];
            m_properties = [];
            m_extensionObjects = [];

            m_telemetry = telemetry;
            m_logger = telemetry.CreateLogger<ApplicationConfiguration>();
        }

        /// <summary>
        /// The constructor from a template.
        /// </summary>
        public ApplicationConfiguration(ApplicationConfiguration template)
        {
            ApplicationName = template.ApplicationName;
            ApplicationType = template.ApplicationType;
            ApplicationUri = template.ApplicationUri;
            DiscoveryServerConfiguration = template.DiscoveryServerConfiguration;
            m_securityConfiguration = template.m_securityConfiguration;
            m_transportConfigurations = template.m_transportConfigurations;
            ServerConfiguration = template.ServerConfiguration;
            ClientConfiguration = template.ClientConfiguration;
            DisableHiResClock = template.DisableHiResClock;
            // Share the same CertificateManager instance with the template so that
            // both configurations see the same trust list, rejected store, and
            // cached validators.
            ICertificateManager certificateManager = template.CertificateManager;
            if (certificateManager is CertificateManager manager &&
                template.IsCertificateManagerBorrowed(manager))
            {
                SetBorrowedCertificateManager(manager);
            }
            else
            {
                CertificateManager = certificateManager;
            }
            TransportQuotas = template.TransportQuotas;
            TraceConfiguration = template.TraceConfiguration;
            m_extensions = template.m_extensions;
            m_extensionObjects = template.m_extensionObjects;
            SourceFilePath = template.SourceFilePath;
            m_certificateStoreProviders = template.m_certificateStoreProviders;
            m_properties = template.m_properties;
            m_telemetry = template.m_telemetry;
            m_logger = template.m_logger;
        }

        /// <summary>
        /// Gets a dictionary used to save state associated with the
        /// application.
        /// </summary>
        /// <remarks>
        /// The dictionary synchronizes itself, so every individual operation on
        /// it is atomic without the caller taking a lock. To make a read and a
        /// write atomic with respect to each other - the only combination the
        /// stack needs - use
        /// <see cref="GetOrAddProperty{T}(string, Func{T})"/> rather than
        /// reading and then writing.
        /// </remarks>
        public IDictionary<string, object> Properties => m_properties;

        /// <summary>
        /// Returns the property stored under <paramref name="key"/>, adding the
        /// value produced by <paramref name="valueFactory"/> if there is none.
        /// </summary>
        /// <remarks>
        /// This replaces the removed <c>PropertiesLock</c>. That property
        /// returned the properties dictionary itself, so a caller that took it
        /// shared one monitor with the dictionary and with every other caller,
        /// in an order none of them could see.
        /// <para>
        /// <paramref name="valueFactory"/> is deliberately <b>not</b> invoked
        /// under a lock. Holding a lock across a caller-supplied callback is how
        /// a critical section escapes the object that understands it. The cost
        /// is that under contention the factory may run more than once; only one
        /// result is published, and every caller receives that same instance.
        /// Keep the factory free of side effects that would matter if it ran
        /// twice.
        /// </para>
        /// </remarks>
        /// <typeparam name="T">The type of the property.</typeparam>
        /// <param name="key">The key the property is stored under.</param>
        /// <param name="valueFactory">Produces the value when none is present.</param>
        /// <exception cref="ArgumentNullException">
        /// Thrown if <paramref name="key"/> or <paramref name="valueFactory"/> is null.
        /// </exception>
        public T GetOrAddProperty<T>(string key, Func<T> valueFactory)
        {
            if (key == null)
            {
                throw new ArgumentNullException(nameof(key));
            }
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }

            if (m_properties.TryGetValue(key, out object? existing) && existing is T typed)
            {
                return typed;
            }

            var created = (object)valueFactory.Invoke()!;
            return (T)m_properties.AddOrUpdate(
                key,
                created,
                (_, current) => current is T ? current : created);
        }

        /// <summary>
        /// Storage for decoded extensions of the application.
        /// Used by ParseExtension if no matching XmlElement is found.
        /// </summary>
        public IList<object> ExtensionObjects => m_extensionObjects;

        /// <summary>
        /// A descriptive name for the application (not necessarily unique).
        /// </summary>
        [DataTypeField(Order = 0, IsRequired = true)]
        public string? ApplicationName { get; set; }

        /// <summary>
        /// A unique identifier for the application instance.
        /// </summary>
        [DataTypeField(Order = 1, IsRequired = true)]
        public string? ApplicationUri { get; set; }

        /// <summary>
        /// A unique identifier for the product.
        /// </summary>
        [DataTypeField(Order = 2)]
        public string? ProductUri { get; set; }

        /// <summary>
        /// The type of application.
        /// </summary>
        [DataTypeField(Order = 3, IsRequired = true)]
        public ApplicationType ApplicationType { get; set; }

        /// <summary>
        /// The security configuration for the application.
        /// </summary>
        [DataTypeField(Order = 4, StructureHandling = StructureHandling.Inline)]
        public SecurityConfiguration SecurityConfiguration
        {
            get => m_securityConfiguration;
            set => m_securityConfiguration = value ?? new SecurityConfiguration();
        }

        /// <summary>
        /// The transport configuration for the application.
        /// </summary>
        [DataTypeField(Order = 5, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<TransportConfiguration> TransportConfigurations
        {
            get => m_transportConfigurations;
            set => m_transportConfigurations = value;
        }

        /// <summary>
        /// The quotas that are used at the transport layer.
        /// </summary>
        [DataTypeField(Order = 6, StructureHandling = StructureHandling.Inline)]
        public TransportQuotas? TransportQuotas { get; set; }

        /// <summary>
        /// Additional configuration for server applications.
        /// </summary>
        [DataTypeField(Order = 7, StructureHandling = StructureHandling.Inline)]
        public ServerConfiguration? ServerConfiguration { get; set; }

        /// <summary>
        /// Additional configuration for client applications.
        /// </summary>
        [DataTypeField(Order = 8, StructureHandling = StructureHandling.Inline)]
        public ClientConfiguration? ClientConfiguration { get; set; }

        /// <summary>
        /// Additional configuration of the discovery server.
        /// </summary>
        [DataTypeField(Order = 9, StructureHandling = StructureHandling.Inline)]
        public DiscoveryServerConfiguration? DiscoveryServerConfiguration { get; set; }

        /// <summary>
        /// A bucket to store additional application specific configuration data.
        /// </summary>
        [DataTypeField(Order = 10)]
        public ArrayOf<XmlElement> Extensions
        {
            get => m_extensions;
            set => m_extensions = value;
        }

        /// <summary>
        /// Configuration of the trace and information about log file
        /// </summary>
        [DataTypeField(Order = 11, StructureHandling = StructureHandling.Inline)]
        public TraceConfiguration? TraceConfiguration { get; set; }

        /// <summary>
        /// Disabling / enabling high resolution clock
        /// </summary>
        [DataTypeField(Order = 12)]
        public bool DisableHiResClock { get; set; }

        private readonly ITelemetryContext m_telemetry = null!;
        private readonly ILogger m_logger = null!;
        private SecurityConfiguration m_securityConfiguration;
        private ArrayOf<TransportConfiguration> m_transportConfigurations;
        private ArrayOf<XmlElement> m_extensions;
        private readonly List<object> m_extensionObjects;
        private readonly ConcurrentDictionary<string, object> m_properties;
    }

    /// <summary>
    /// Specifies various limits that apply to the transport or secure channel layers.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class TransportQuotas
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public TransportQuotas()
        {
            // encoding limits
            MaxMessageSize = DefaultEncodingLimits.MaxMessageSize;
            MaxStringLength = DefaultEncodingLimits.MaxStringLength;
            MaxByteStringLength = DefaultEncodingLimits.MaxByteStringLength;
            MaxArrayLength = DefaultEncodingLimits.MaxArrayLength;
            MaxEncodingNestingLevels = DefaultEncodingLimits.MaxEncodingNestingLevels;
            MaxDecoderRecoveries = DefaultEncodingLimits.MaxDecoderRecoveries;

            // message limits
            MaxBufferSize = TcpMessageLimits.DefaultMaxBufferSize;
            OperationTimeout = TcpMessageLimits.DefaultOperationTimeout;
            ChannelLifetime = TcpMessageLimits.DefaultChannelLifetime;
            SecurityTokenLifetime = TcpMessageLimits.DefaultSecurityTokenLifeTime;
        }

        /// <summary>
        /// The default timeout to use when sending requests (in milliseconds).
        /// </summary>
        [DataTypeField(Order = 0)]
        public int OperationTimeout { get; set; }

        /// <summary>
        /// The maximum length of string encoded in a message body.
        /// </summary>
        [DataTypeField(Order = 1)]
        public int MaxStringLength { get; set; }

        /// <summary>
        /// The maximum length of a byte string encoded in a message body.
        /// </summary>
        [DataTypeField(Order = 2)]
        public int MaxByteStringLength { get; set; }

        /// <summary>
        /// The maximum length of an array encoded in a message body.
        /// </summary>
        [DataTypeField(Order = 3)]
        public int MaxArrayLength { get; set; }

        /// <summary>
        /// The maximum length of a message body.
        /// </summary>
        [DataTypeField(Order = 4)]
        public int MaxMessageSize { get; set; }

        /// <summary>
        /// The maximum size of the buffer to use when sending
        /// messages.
        /// </summary>
        [DataTypeField(Order = 5)]
        public int MaxBufferSize { get; set; }

        /// <summary>
        /// The maximum nesting level accepted while encoding
        /// or decoding objects.
        /// </summary>
        [DataTypeField(Order = 6)]
        public int MaxEncodingNestingLevels { get; set; }

        /// <summary>
        /// The number of times the decoder can recover from a
        /// decoder error of an IEncodeable before throwing a
        /// decoder error.
        /// </summary>
        [DataTypeField(Order = 7)]
        public int MaxDecoderRecoveries { get; set; }

        /// <summary>
        /// The lifetime of a secure channel (in milliseconds).
        /// </summary>
        [DataTypeField(Order = 8)]
        public int ChannelLifetime { get; set; }

        /// <summary>
        /// The lifetime of a security token (in milliseconds).
        /// </summary>
        [DataTypeField(Order = 9)]
        public int SecurityTokenLifetime { get; set; }
    }

    /// <summary>
    /// Specifies parameters used for tracing.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class TraceConfiguration
    {
        /// <summary>
        /// The output file used to log the trace information.
        /// </summary>
        [DataTypeField(Order = 0)]
        public string? OutputFilePath { get; set; }

        /// <summary>
        /// Whether the existing log file should be deleted when the
        /// application configuration is loaded.
        /// </summary>
        [DataTypeField(Order = 1)]
        public bool DeleteOnLoad { get; set; }

        /// <summary>
        /// The masks used to select what is written to the output
        /// Masks supported by the trace feature:
        /// - Do not output any messages -None = 0x0;
        /// - Output error messages - Error = 0x1;
        /// - Output informational messages - Information = 0x2;
        /// - Output stack traces - StackTrace = 0x4;
        /// - Output basic messages for service calls - Service = 0x8;
        /// - Output detailed messages for service calls - ServiceDetail = 0x10;
        /// - Output basic messages for each operation - Operation = 0x20;
        /// - Output detailed messages for each operation - OperationDetail = 0x40;
        /// - Output messages related to application initialization or shutdown - StartStop = 0x80;
        /// - Output messages related to a call to an external system - ExternalSystem = 0x100;
        /// - Output messages related to security. - Security = 0x200;
        /// </summary>
        [DataTypeField(Order = 2)]
        public int TraceMasks { get; set; }
    }

    /// <summary>
    /// Specifies the configuration information for a transport protocol
    /// </summary>
    /// <remarks>
    /// Each application is allows to have one transport configure per protocol type.
    /// </remarks>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class TransportConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public TransportConfiguration()
        {
        }

        /// <summary>
        /// Create TransportConfiguration with scheme and type
        /// </summary>
        public TransportConfiguration(string urlScheme, Type type)
        {
            UriScheme = urlScheme;
            TypeName = type.AssemblyQualifiedName!;
        }

        /// <summary>
        /// The URL prefix used by the application (http, opc.tcp, net.tpc, etc.).
        /// </summary>
        [DataTypeField(IsRequired = true, Order = 0)]
        public string UriScheme { get; set; } = string.Empty;

        /// <summary>
        /// The name of the class that defines the binding for the transport.
        /// <para>
        /// This can be any instance of the System.ServiceModel.Channels.Binding class
        /// that implements these constructors:
        /// </para>
        /// <para>
        /// XxxBinding(EndpointDescription description, EndpointConfiguration configuration);
        /// XxxBinding(IList{EndpointDescription} descriptions, EndpointConfiguration configuration)
        /// XxxBinding(EndpointConfiguration configuration)
        /// </para>
        /// </summary>
        [DataTypeField(IsRequired = true, Order = 1)]
        public string TypeName { get; set; } = string.Empty;
    }

    /// <summary>
    /// A class that defines a group of security policies supported by the server.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ServerSecurityPolicy
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ServerSecurityPolicy()
        {
            SecurityMode = MessageSecurityMode.SignAndEncrypt;
            SecurityPolicyUri = SecurityPolicies.Basic256Sha256;
        }

        /// <summary>
        /// Obsolete version of CalculateSecurityLevel that does not take a logger.
        /// </summary>
        [Obsolete("Use CalculateSecurityLevel(MessageSecurityMode mode, string policyUri, ILogger logger) instead.")]
        public static byte CalculateSecurityLevel(
            MessageSecurityMode mode,
            string policyUri)
        {
            return SecuredApplication.CalculateSecurityLevel(mode, policyUri);
        }

        /// <summary>
        /// Calculates the security level, given the security mode and policy
        /// Invalid and none is discouraged
        /// Just signing is always weaker than any use of encryption
        /// </summary>
        public static byte CalculateSecurityLevel(
            MessageSecurityMode mode,
            string policyUri,
            ILogger logger)
        {
            return SecuredApplication.CalculateSecurityLevel(mode, policyUri, logger);
        }

        /// <summary>
        /// Specifies whether the messages are signed and encrypted
        /// or simply signed
        /// </summary>
        [DataTypeField(Order = 0)]
        public MessageSecurityMode SecurityMode { get; set; }

        /// <summary>
        /// The security policy to use.
        /// </summary>
        [DataTypeField(Order = 1)]
        public string SecurityPolicyUri { get; set; } = SecurityPolicies.Basic256Sha256;
    }

    /// <summary>
    /// The security configuration for the application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class SecurityConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public SecurityConfiguration()
        {
            m_applicationCertificates = [];
            m_trustedIssuerCertificates = new CertificateTrustList();
            m_trustedPeerCertificates = new CertificateTrustList();
            MinimumCertificateKeySize = CertificateFactory.DefaultKeySize;
        }

        /// <summary>
        /// The application instance certificate.
        /// Kept for backward compatibility with configuration files which only
        /// support RSA certificates.
        /// This certificate must contain the application uri.
        /// For servers, URLs for each supported protocol must also be present.
        /// </summary>
        public CertificateIdentifier? ApplicationCertificate
        {
            get
            {
                if (m_applicationCertificates.Count > 0)
                {
                    return m_applicationCertificates[0];
                }
                return null;
            }
            set
            {
                var list = new List<CertificateIdentifier>(m_applicationCertificates.ToArray() ?? []);
                if (list.Count > 0)
                {
                    if (value == null)
                    {
                        list.RemoveAt(0);
                    }
                    else
                    {
                        list[0] = value;
                    }
                }
                else if (value != null)
                {
                    list.Add(value);
                }
                m_applicationCertificates = list.ToArrayOf();
                SupportedSecurityPolicies = BuildSupportedSecurityPolicies();

                if (m_applicationCertificates.Count > 0)
                {
                    m_applicationCertificates[0].CertificateType =
                        ObjectTypeIds.RsaSha256ApplicationCertificateType;
                }
                IsDeprecatedConfiguration = true;
            }
        }

        /// <summary>
        /// This private property exists solely to control serialization of the legacy single
        /// certificate element. It is emitted only when the configuration was marked deprecated.
        /// </summary>
        [DataTypeField(Order = 0, StructureHandling = StructureHandling.Inline, Name = "ApplicationCertificate")]
        private CertificateIdentifier? ApplicationCertificateLegacy
        {
            get => IsDeprecatedConfiguration ? ApplicationCertificate : null;
            set
            {
                if (value != null)
                {
                    ApplicationCertificate = value;
                }
            }
        }

        /// <summary>
        /// The application instance certificates in use for the application.
        /// </summary>
        [DataTypeField(Order = 1, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<CertificateIdentifier> ApplicationCertificates
        {
            get => m_applicationCertificates;
            set
            {
                // When the element is absent from XML, the decoder passes default (IsNull).
                // Preserve existing state (e.g., set by the legacy ApplicationCertificate).
                if (value.IsNull)
                {
                    return;
                }

                if (value.IsEmpty)
                {
                    m_applicationCertificates = [];
                    m_rejectedCertificateTypes = [];
                    SupportedSecurityPolicies = BuildSupportedSecurityPolicies();
                    return;
                }

                // If both legacy (<ApplicationCertificate>) and modern (<ApplicationCertificates>) elements
                // are present during deserialization (as a consequence of previous serialization that included both unintentionally),
                // prefer the modern representation and clear the
                // deprecated flag when we process the collection below.

                var newCertificates = new List<CertificateIdentifier>(value.ToArray() ?? []);
                var rejectedCertificateTypes = new List<string>();

                // Remove unsupported certificate types
                for (int i = newCertificates.Count - 1; i >= 0; i--)
                {
                    NodeId certificateType = newCertificates[i].CertificateType;

                    // An identifier which does not name a certificate type means the default
                    // application certificate type, the same assumption the legacy single
                    // ApplicationCertificate element carries.
                    if (certificateType.IsNull)
                    {
                        newCertificates[i].CertificateType = ObjectTypeIds
                            .RsaSha256ApplicationCertificateType;
                        continue;
                    }

                    if (!Utils.IsSupportedCertificateType(certificateType))
                    {
                        // remember what was dropped, Validate reports it once telemetry is available
                        rejectedCertificateTypes.Insert(0, certificateType.ToString());
                        newCertificates.RemoveAt(i);
                    }
                }

                m_rejectedCertificateTypes = rejectedCertificateTypes;

                // Remove any duplicates based on thumbprint
                for (int i = 0; i < newCertificates.Count; i++)
                {
                    for (int j = newCertificates.Count - 1; j > i; j--)
                    {
                        bool isDuplicate = false;

                        if (!string.IsNullOrEmpty(newCertificates[i].Thumbprint) &&
                            !string.IsNullOrEmpty(newCertificates[j].Thumbprint))
                        {
                            isDuplicate = newCertificates[i].Thumbprint!.Equals(
                                newCertificates[j].Thumbprint,
                                StringComparison.OrdinalIgnoreCase);
                        }

                        if (isDuplicate)
                        {
                            newCertificates.RemoveAt(j);
                        }
                    }
                }

                m_applicationCertificates = newCertificates.ToArrayOf();

                // Presence of the modern collection takes precedence over legacy; clear the flag so
                // hybrid configurations are treated as modern.
                IsDeprecatedConfiguration = false;
                SupportedSecurityPolicies = BuildSupportedSecurityPolicies();
            }
        }

        /// <summary>
        /// The store containing any additional issuer certificates.
        /// </summary>
        [DataTypeField(IsRequired = true, Order = 2, StructureHandling = StructureHandling.Inline)]
        public CertificateTrustList TrustedIssuerCertificates
        {
            get => m_trustedIssuerCertificates;
            set => m_trustedIssuerCertificates = value ?? new CertificateTrustList();
        }

        /// <summary>
        /// The trusted certificate store.
        /// </summary>
        [DataTypeField(IsRequired = true, Order = 3, StructureHandling = StructureHandling.Inline)]
        public CertificateTrustList TrustedPeerCertificates
        {
            get => m_trustedPeerCertificates;
            set => m_trustedPeerCertificates = value ?? new CertificateTrustList();
        }

        /// <summary>
        /// The length of nonce in the CreateSession service.
        /// </summary>
        [DataTypeField(Order = 4)]
        public int NonceLength { get; set; } = 32;

        /// <summary>
        /// A store where invalid certificates can be placed for later review
        /// by the administrator.
        /// </summary>
        [DataTypeField(Order = 5, StructureHandling = StructureHandling.Inline)]
        public CertificateStoreIdentifier? RejectedCertificateStore { get; set; }

        /// <summary>
        /// Gets or sets a value indicating how many certificates are kept
        /// in the rejected store before the oldest is removed.
        /// </summary>
        /// <remarks>
        /// This value can be set by applications.
        /// The number of certificates to keep in the rejected store before
        /// it is updated.
        /// <see langword="0"/> to keep all rejected certificates.
        /// A negative number to keep no history.
        /// Default is 5.
        /// </remarks>
        [DataTypeField(Order = 6)]
        public int MaxRejectedCertificates { get; set; } = 5;

        /// <summary>
        /// Gets or sets a value indicating whether untrusted certificates
        /// should be automatically accepted.
        /// </summary>
        /// <remarks>
        /// This flag can be set to by servers that allow anonymous clients
        /// or use user credentials for authentication.
        /// It can be set by clients that connect to URLs specified in
        /// configuration rather than with user entry.
        /// </remarks>
        [DataTypeField(Order = 7)]
        public bool AutoAcceptUntrustedCertificates { get; set; }

        /// <summary>
        /// Gets or sets a directory which contains files representing
        /// users roles.
        /// </summary>
        [DataTypeField(Order = 8)]
        public string? UserRoleDirectory { get; set; }

        /// <summary>
        /// This flag can be set to false by servers that accept SHA-1
        /// signed certificates.
        /// </summary>
        [DataTypeField(Order = 9)]
        public bool RejectSHA1SignedCertificates { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether certificates with
        /// unavailable revocation lists are not accepted.
        /// This flag can be set to true by servers that must have a
        /// revocation list for each CA (even if empty).
        /// </summary>
        [DataTypeField(Order = 10)]
        public bool RejectUnknownRevocationStatus { get; set; }

        /// <summary>
        /// Gets or sets a value indicating which minimum certificate
        /// key strength is accepted.
        /// The value is ignored for certificates with a ECDSA signature.
        /// This value can be set to 1024, 2048 or 4096 for servers
        /// </summary>
        [DataTypeField(Order = 11)]
        public ushort MinimumCertificateKeySize { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the Validator skips
        /// the full chain validation for already validated or accepted
        /// certificates.
        /// This flag can be set to true for applications.
        /// </summary>
        [DataTypeField(Order = 12)]
        public bool UseValidatedCertificates { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the application cert
        /// should be copied to the trusted store.
        /// It is useful for client/server applications running on the
        /// same host and sharing the cert store to autotrust.
        /// </summary>
        [DataTypeField(Order = 13)]
        public bool AddAppCertToTrustedStore { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether the application
        /// should send the complete certificate chain.
        /// If set to true the complete certificate chain will be sent
        /// for CA signed certificates.
        /// </summary>
        [DataTypeField(Order = 14)]
        public bool SendCertificateChain { get; set; } = true;

        /// <summary>
        /// The store containing additional user issuer certificates.
        /// </summary>
        [DataTypeField(Order = 15, StructureHandling = StructureHandling.Inline)]
        public CertificateTrustList? UserIssuerCertificates
        {
            get => m_userIssuerCertificates;
            set => m_userIssuerCertificates = value;
        }

        /// <summary>
        /// The store containing trusted user certificates.
        /// </summary>
        [DataTypeField(Order = 16, StructureHandling = StructureHandling.Inline)]
        public CertificateTrustList? TrustedUserCertificates
        {
            get => m_trustedUserCertificates;
            set => m_trustedUserCertificates = value;
        }

        /// <summary>
        /// The store containing additional Https issuer certificates.
        /// </summary>
        [DataTypeField(Order = 17, StructureHandling = StructureHandling.Inline)]
        public CertificateTrustList? HttpsIssuerCertificates
        {
            get => m_httpsIssuerCertificates;
            set => m_httpsIssuerCertificates = value;
        }

        /// <summary>
        /// The store containing trusted Https certificates.
        /// </summary>
        [DataTypeField(Order = 18, StructureHandling = StructureHandling.Inline)]
        public CertificateTrustList? TrustedHttpsCertificates
        {
            get => m_trustedHttpsCertificates;
            set => m_trustedHttpsCertificates = value;
        }

        /// <summary>
        /// Gets or sets a value indicating whether the server nonce
        /// validation errors should be suppressed.
        /// Allows client interoperability with legacy servers which
        /// do not comply with the specification for nonce usage.
        /// If set to true the server nonce validation errors are suppressed.
        /// Please set this flag to true only in close and secured
        /// networks since it can cause security vulnerabilities.
        /// </summary>
        [DataTypeField(Order = 19)]
        public bool SuppressNonceValidationErrors { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether a client may send a
        /// UserName identity token whose password is not encrypted over
        /// a channel that does not encrypt messages.
        /// By default the client refuses to open a session with a UserName
        /// token when the effective user token security policy is
        /// <see cref="SecurityPolicies.None"/> and the channel security
        /// mode is not SignAndEncrypt, because the password would be
        /// transmitted in plain text (OPC 10000-4 v1.05.07 7.40.4). The specification
        /// says this configuration should not be used unless the network
        /// traffic is encrypted in some other manner, such as a VPN. A server
        /// that offers such a policy on a channel that does not encrypt does
        /// not follow 7.40.4, which expects it to specify a security policy
        /// for the user token in that case.
        /// Set this flag to true only for interoperability with such legacy
        /// devices, and only where the network traffic is encrypted in some
        /// other manner, since the password is readable by anyone who can
        /// observe it.
        /// </summary>
        [DataTypeField(Order = 20)]
        public bool AllowUnencryptedUserNameTokens { get; set; }

        /// <summary>
        /// The type of Configuration (deprecated or not)
        /// </summary>
        public bool IsDeprecatedConfiguration { get; set; }

        private ArrayOf<CertificateIdentifier> m_applicationCertificates;
        private List<string> m_rejectedCertificateTypes = [];
        private CertificateTrustList m_trustedIssuerCertificates;
        private CertificateTrustList m_trustedPeerCertificates;
        private CertificateTrustList? m_httpsIssuerCertificates;
        private CertificateTrustList? m_trustedHttpsCertificates;
        private CertificateTrustList? m_userIssuerCertificates;
        private CertificateTrustList? m_trustedUserCertificates;
    }

    /// <summary>
    /// A class that defines a group of sampling rates supported by the server.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class SamplingRateGroup
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public SamplingRateGroup()
        {
        }

        /// <summary>
        /// Creates a group with the specified settings.
        /// </summary>
        /// <param name="start">The start.</param>
        /// <param name="increment">The increment.</param>
        /// <param name="count">The count.</param>
        public SamplingRateGroup(int start, int increment, int count)
        {
            Start = start;
            Increment = increment;
            Count = count;
        }

        /// <summary>
        /// The first sampling rate in the group (in milliseconds).
        /// </summary>
        /// <value>The first sampling rate in the group (in milliseconds).</value>
        [DataTypeField(Order = 0)]
        public double Start { get; set; } = 1000;

        /// <summary>
        /// The increment between sampling rates in the group (in milliseconds).
        /// </summary>
        /// <value>The increment.</value>
        /// <remarks>
        /// An increment of 0 means the group only contains one sampling rate equal to the start.
        /// </remarks>
        [DataTypeField(Order = 1)]
        public double Increment { get; set; }

        /// <summary>
        /// The number of sampling rates in the group.
        /// </summary>
        /// <value>The count.</value>
        /// <remarks>
        /// A count of 0 means there is no limit.
        /// </remarks>
        [DataTypeField(Order = 2)]
        public int Count { get; set; }
    }

    /// <summary>
    /// Specifies the configuration for a server application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ServerBaseConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ServerBaseConfiguration()
        {
            m_baseAddresses = [];
            m_alternateBaseAddresses = [];
            m_securityPolicies = [];
        }

        /// <summary>
        /// Remove unsupported security policies and expand wild cards. A policy None
        /// with a security mode other than None can not be offered and is removed too.
        /// </summary>
        internal void ValidateSecurityPolicies()
        {
            var newPolicies = new List<ServerSecurityPolicy>();
            foreach (ServerSecurityPolicy securityPolicy in m_securityPolicies)
            {
                if (string.IsNullOrWhiteSpace(securityPolicy.SecurityPolicyUri))
                {
                    // add wild card policies
                    foreach (string policyUri in Ua.SecurityPolicies.Default.GetDefaultUris())
                    {
                        var newPolicy = new ServerSecurityPolicy
                        {
                            SecurityMode = securityPolicy.SecurityMode,
                            SecurityPolicyUri = policyUri
                        };
                        if (newPolicies.Find(s =>
                                s.SecurityMode == newPolicy.SecurityMode &&
                                string.Equals(
                                    s.SecurityPolicyUri,
                                    newPolicy.SecurityPolicyUri,
                                    StringComparison.Ordinal)
                            ) == null)
                        {
                            newPolicies.Add(newPolicy);
                        }
                    }
                }
                else if (string.Equals(
                    Ua.SecurityPolicies.Default.GetInfo(securityPolicy.SecurityPolicyUri)?.Uri,
                    securityPolicy.SecurityPolicyUri,
                    StringComparison.Ordinal) &&
                    !MessageSecurityRules.IsMismatch(
                        securityPolicy.SecurityMode,
                        securityPolicy.SecurityPolicyUri))
                {
                    if (newPolicies.Find(s =>
                            s.SecurityMode == securityPolicy.SecurityMode &&
                            string.Equals(
                                s.SecurityPolicyUri,
                                securityPolicy.SecurityPolicyUri,
                                StringComparison.Ordinal)
                        ) == null)
                    {
                        newPolicies.Add(securityPolicy);
                    }
                }
            }
            m_securityPolicies = newPolicies.ToArrayOf();
        }

        /// <summary>
        /// The base addresses for the server.
        /// </summary>
        /// <value>The base addresses.</value>
        /// <remarks>
        /// The actually endpoints are constructed from the security policies.
        /// On one base address per supported transport protocol is allowed.
        /// </remarks>
        [DataTypeField(Order = 0)]
        public ArrayOf<string> BaseAddresses
        {
            get => m_baseAddresses;
            set => m_baseAddresses = value;
        }

        /// <summary>
        /// Gets or sets the alternate base addresses.
        /// </summary>
        /// <value>The alternate base addresses.</value>
        /// <remarks>
        /// These addresses are used to specify alternate paths to ther via firewalls, proxies
        /// or similar network infrastructure. If these paths are specified in the configuration
        /// file then the server will use the domain of the URL used by the client to determine
        /// which, if any, or the alternate addresses to use instead of the primary addresses.
        /// </remarks>
        [DataTypeField(Order = 1)]
        public ArrayOf<string> AlternateBaseAddresses
        {
            get => m_alternateBaseAddresses;
            set => m_alternateBaseAddresses = value;
        }

        /// <summary>
        /// The security policies supported by the server.
        /// </summary>
        /// <value>The security policies.</value>
        /// <remarks>
        /// An endpoint description is created for each combination of base address and security policy.
        /// </remarks>
        [DataTypeField(Order = 2, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<ServerSecurityPolicy> SecurityPolicies
        {
            get => m_securityPolicies;
            set => m_securityPolicies = value;
        }

        /// <summary>
        /// The lower bound of the request concurrency limit; values below 1 are raised to 1.
        /// </summary>
        /// <remarks>
        /// Requests do not run on dedicated threads. With a resource isolation profile
        /// other than SharedOnly, this many request workers are started with the server.
        /// <see cref="MaxRequestThreadCount"/> is raised to this value.
        /// </remarks>
        /// <value>The minimum request concurrency.</value>
        [DataTypeField(Order = 3)]
        public int MinRequestThreadCount { get; set; } = 10;

        /// <summary>
        /// The maximum number of requests that execute at once (the request concurrency limit).
        /// </summary>
        /// <remarks>
        /// Requests run on the .NET thread pool, not on dedicated threads. A request that
        /// finds the limit reached waits in the request queue (see
        /// <see cref="MaxQueuedRequestCount"/>). With <see cref="DecoupleHeldPublishRequests"/>
        /// a held request, such as a <c>Publish</c> waiting for notifications, does not
        /// count against the limit while it waits.
        /// </remarks>
        /// <value>The maximum request concurrency.</value>
        [DataTypeField(Order = 4)]
        public int MaxRequestThreadCount { get; set; } = 100;

        /// <summary>
        /// The maximum number of requests that will be queued waiting to execute.
        /// </summary>
        /// <value>The maximum queued request count.</value>
        [DataTypeField(Order = 5)]
        public int MaxQueuedRequestCount { get; set; } = 200;

        /// <summary>
        /// Whether a held long-poll request (such as a <c>Publish</c> waiting for
        /// notifications) releases its processing worker at the park point instead of
        /// occupying it for the whole wait.
        /// </summary>
        /// <value>
        /// <c>true</c> (the default) decouples held requests from the worker/thread
        /// budget so a small worker pool can service many concurrently-held requests;
        /// <c>false</c> restores the legacy behavior where each held request occupies a
        /// worker slot for the duration of its wait.
        /// </value>
        [DataTypeField(Order = 6)]
        public bool DecoupleHeldPublishRequests { get; set; } = true;

        private ArrayOf<string> m_baseAddresses;
        private ArrayOf<string> m_alternateBaseAddresses;
        private ArrayOf<ServerSecurityPolicy> m_securityPolicies;
    }

    /// <summary>
    /// Specifies the configuration for a server application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ServerConfiguration : ServerBaseConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ServerConfiguration()
        {
            m_userTokenPolicies = [];
            AvailableSamplingRates = [];
            // https://opcfoundation-onlineapplications.org/profilereporting/ for list of available profiles
            m_serverProfileArray = ["http://opcfoundation.org/UA-Profile/Server/StandardUA2017"];
            m_serverCapabilities = ["DA"];
            m_supportedPrivateKeyFormats = ["PFX", "PEM"];
        }

        /// <summary>
        /// The user tokens accepted by the server.
        /// </summary>
        /// <value>The user token policies.</value>
        [DataTypeField(Order = 0, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<UserTokenPolicy> UserTokenPolicies
        {
            get => m_userTokenPolicies;
            set => m_userTokenPolicies = value;
        }

        /// <summary>
        /// Whether diagnostics are enabled.
        /// </summary>
        /// <value><c>true</c> if diagnostic is enabled; otherwise, <c>false</c>.</value>
        [DataTypeField(Order = 1)]
        public bool DiagnosticsEnabled { get; set; }

        /// <summary>
        /// The maximum number of open sessions.
        /// </summary>
        /// <value>The maximum session count.</value>
        [DataTypeField(Order = 2)]
        public int MaxSessionCount { get; set; } = 100;

        /// <summary>
        /// The maximum number of supported secure channels.
        /// </summary>
        /// <value>The channel lifetime.</value>
        [DataTypeField(Order = 3)]
        public int MaxChannelCount { get; set; } = 1000;

        /// <summary>
        /// That minimum period of that a session is allowed to remain
        /// open without communication from the client (in milliseconds).
        /// </summary>
        /// <value>The minimum session timeout.</value>
        [DataTypeField(Order = 4)]
        public int MinSessionTimeout { get; set; } = 10000;

        /// <summary>
        /// That maximum period of that a session is allowed to remain
        /// open without communication from the client (in milliseconds).
        /// </summary>
        /// <value>The maximum session timeout.</value>
        [DataTypeField(Order = 5)]
        public int MaxSessionTimeout { get; set; } = 3600000;

        /// <summary>
        /// The maximum number of continuation points used for
        /// Browse/BrowseNext operations.
        /// </summary>
        /// <value>The maximum number of continuation points used for Browse/BrowseNext operations</value>
        [DataTypeField(Order = 6)]
        public int MaxBrowseContinuationPoints { get; set; } = 10;

        /// <summary>
        /// The maximum number of continuation points used for
        /// Query/QueryNext operations.
        /// </summary>
        /// <value>The maximum number of query continuation points.</value>
        [DataTypeField(Order = 7)]
        public int MaxQueryContinuationPoints { get; set; } = 10;

        /// <summary>
        /// The maximum number of continuation points used for HistoryRead operations.
        /// </summary>
        /// <value>The maximum number of  history continuation points.</value>
        [DataTypeField(Order = 8)]
        public int MaxHistoryContinuationPoints { get; set; } = 100;

        /// <summary>
        /// The maximum age of an incoming request (old requests are rejected) (in milliseconds).
        /// </summary>
        /// <value>The maximum age of an incoming request.</value>
        [DataTypeField(Order = 9)]
        public int MaxRequestAge { get; set; } = 600000;

        /// <summary>
        /// The minimum publishing interval supported by the server (in milliseconds).
        /// </summary>
        /// <value>The minimum publishing interval.</value>
        [DataTypeField(Order = 10)]
        public int MinPublishingInterval { get; set; } = 100;

        /// <summary>
        /// The maximum publishing interval supported by the server (in milliseconds).
        /// </summary>
        /// <value>The maximum publishing interval.</value>
        [DataTypeField(Order = 11)]
        public int MaxPublishingInterval { get; set; } = 3600000;

        /// <summary>
        /// The minimum difference between supported publishing interval (in milliseconds).
        /// </summary>
        /// <value>The publishing resolution.</value>
        [DataTypeField(Order = 12)]
        public int PublishingResolution { get; set; } = 100;

        /// <summary>
        /// How long the subscriptions will remain open without a publish from the client.
        /// </summary>
        /// <value>The maximum subscription lifetime.</value>
        [DataTypeField(Order = 13)]
        public int MaxSubscriptionLifetime { get; set; } = 3600000;

        /// <summary>
        /// The maximum number of messages saved in the queue for each subscription.
        /// </summary>
        /// <value>The maximum size of the  message queue.</value>
        [DataTypeField(Order = 14)]
        public int MaxMessageQueueSize { get; set; } = 10;

        /// <summary>
        /// The maximum number of notificates saved in the queue for each monitored item.
        /// </summary>
        /// <value>The maximum size of the notification queue.</value>
        [DataTypeField(Order = 15)]
        public int MaxNotificationQueueSize { get; set; } = 100;

        /// <summary>
        /// The maximum number of notifications per publish.
        /// </summary>
        /// <value>The maximum number of notifications per publish.</value>
        [DataTypeField(Order = 16)]
        public int MaxNotificationsPerPublish { get; set; } = 100;

        /// <summary>
        /// The minimum sampling interval supported by the server (in milliseconds).
        /// </summary>
        /// <value>The minimum supported sampling interval.</value>
        /// <remarks>
        /// The value is published in the <c>Server.ServerCapabilities.MinSupportedSampleRate</c>
        /// Property and is used as a server wide lower bound when the sampling interval of a
        /// monitored item is revised. Nodes that declare a MinimumSamplingInterval of
        /// <see cref="MinimumSamplingIntervals.Continuous"/> report by exception and are not
        /// bound by this value. The default of zero means the server does not impose a
        /// server wide lower bound.
        /// </remarks>
        [DataTypeField(Order = 17)]
        public double MinSupportedSamplingInterval { get; set; }

        /// <summary>
        /// The available sampling rates.
        /// </summary>
        /// <value>The available sampling rates.</value>
        [DataTypeField(Order = 18, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<SamplingRateGroup> AvailableSamplingRates { get; set; }

        /// <summary>
        /// The endpoint description for the registration endpoint.
        /// </summary>
        /// <value>The registration endpoint.</value>
        [DataTypeField(Order = 19, StructureHandling = StructureHandling.Inline)]
        public EndpointDescription? RegistrationEndpoint { get; set; }

        /// <summary>
        /// The maximum time between registration attempts (in milliseconds).
        /// </summary>
        /// <value>The maximum time between registration attempts (in milliseconds).</value>
        [DataTypeField(Order = 20)]
        public int MaxRegistrationInterval { get; set; } = 30000;

        /// <summary>
        /// The path to the file containing nodes persisted by the core node manager.
        /// </summary>
        /// <value>The path to the file containing nodes persisted by the core node manager.</value>
        [DataTypeField(Order = 21)]
        public string? NodeManagerSaveFile { get; set; }

        /// <summary>
        /// The minimum lifetime for a subscription (in milliseconds).
        /// </summary>
        /// <value>The minimum lifetime for a subscription.</value>
        [DataTypeField(Order = 22)]
        public int MinSubscriptionLifetime { get; set; } = 10000;

        /// <summary>
        /// The max publish request count.
        /// </summary>
        /// <value>The max publish request count.</value>
        [DataTypeField(Order = 23)]
        public int MaxPublishRequestCount { get; set; } = 20;

        /// <summary>
        /// The max subscription count.
        /// </summary>
        /// <value>The max subscription count.</value>
        [DataTypeField(Order = 24)]
        public int MaxSubscriptionCount { get; set; } = 100;

        /// <summary>
        /// The max size of the event queue.
        /// </summary>
        /// <value>The max size of the event queue.</value>
        [DataTypeField(Order = 25)]
        public int MaxEventQueueSize { get; set; } = 10000;

        /// <summary>
        /// The server profile array.
        /// </summary>
        /// <value>The array of server profiles.</value>
        [DataTypeField(Order = 26)]
        public ArrayOf<string> ServerProfileArray
        {
            get => m_serverProfileArray;
            set => m_serverProfileArray = value;
        }

        /// <summary>
        /// The server shutdown delay.
        /// </summary>
        /// <value>The number of seconds to delay the shutdown if a client is connected.</value>
        [DataTypeField(Order = 27)]
        public int ShutdownDelay { get; set; } = 5;

        /// <summary>
        /// The server capabilities.
        /// The latest set of server capabilities is listed
        /// <see href="http://www.opcfoundation.org/UA/schemas/1.05/ServerCapabilities.csv">here.</see>
        /// </summary>
        /// <value>The array of server capabilites.</value>
        [DataTypeField(Order = 28)]
        public ArrayOf<string> ServerCapabilities
        {
            get => m_serverCapabilities;
            set => m_serverCapabilities = value;
        }

        /// <summary>
        /// Gets or sets the supported private key format.
        /// </summary>
        /// <value>The array of server profiles.</value>
        [DataTypeField(Order = 29)]
        public ArrayOf<string> SupportedPrivateKeyFormats
        {
            get => m_supportedPrivateKeyFormats;
            set => m_supportedPrivateKeyFormats = value;
        }

        /// <summary>
        /// Gets or sets the max size of the trust list.
        /// </summary>
        [DataTypeField(Order = 30)]
        public int MaxTrustListSize { get; set; }

        /// <summary>
        /// Gets or sets if multicast DNS is enabled.
        /// </summary>
        [DataTypeField(Order = 31)]
        public bool MultiCastDnsEnabled { get; set; }

        /// <summary>
        /// Gets or sets reverse connect server configuration.
        /// </summary>
        [DataTypeField(Order = 32, StructureHandling = StructureHandling.Inline)]
        public ReverseConnectServerConfiguration? ReverseConnect { get; set; }

        /// <summary>
        /// Gets or sets the operation limits of the OPC UA Server.
        /// </summary>
        [DataTypeField(Order = 33, StructureHandling = StructureHandling.Inline)]
        public OperationLimits OperationLimits { get; set; } = new();

        /// <summary>
        /// Whether auditing is enabled.
        /// </summary>
        /// <value><c>true</c> if auditing is enabled; otherwise, <c>false</c>.</value>
        [DataTypeField(Order = 34)]
        public bool AuditingEnabled { get; set; }

        /// <summary>
        /// Whether mTLS is required/enforced by the HttpsTransportListener
        /// </summary>
        /// <value><c>true</c> if mutual TLS is enabled; otherwise, <c>false</c>.</value>
        [DataTypeField(Order = 35)]
        public bool HttpsMutualTls { get; set; } = true;

        /// <summary>
        /// Enable / disable support for durable subscriptions
        /// </summary>
        /// <value><c>true</c> if durable subscriptions are enabled; otherwise, <c>false</c>.</value>
        [DataTypeField(Order = 36)]
        public bool DurableSubscriptionsEnabled { get; set; }

        /// <summary>
        /// The maximum number of notifications saved in the durable queue for each monitored item.
        /// </summary>
        /// <value>The maximum size of the durable notification queue.</value>
        [DataTypeField(Order = 37)]
        public int MaxDurableNotificationQueueSize { get; set; } = 200000;

        /// <summary>
        /// The max size of the durable event queue.
        /// </summary>
        /// <value>The max size of the durable event queue.</value>
        [DataTypeField(Order = 38)]
        public int MaxDurableEventQueueSize { get; set; } = 200000;

        /// <summary>
        /// How long the durable subscriptions will remain open without a publish from the client.
        /// </summary>
        /// <value>The maximum durable subscription lifetime.</value>
        [DataTypeField(Order = 39)]
        public int MaxDurableSubscriptionLifetimeInHours { get; set; } = 10;

        /// <summary>
        /// The number of consecutive failed authentications before a five-minute lockout.
        /// The server tracks each case-sensitive username or verified X.509 user certificate
        /// separately for each client origin. The origin is the client application instance
        /// certificate thumbprint, or the transport-observed peer IP address when no client
        /// certificate is used (including SecurityPolicy None). If the transport does not
        /// provide a peer address, the lockout is scoped to the server-created session.
        /// Application URIs are not used.
        /// Application-signature and user-token validation failures each have a separate
        /// per-origin counter. Anonymous activation does not clear these counters.
        /// Issued tokens and X.509 tokens without proof of possession each share a lockout
        /// per token type and origin. Anonymous tokens have no account counter.
        /// Each table has its own global limit, and the account table also has a
        /// per-origin limit. At capacity, existing entries are
        /// retained and new keys are rejected until space is available. A failure that
        /// races with saturation blocks new keys for five minutes, scoped to the origin
        /// for per-origin saturation or to the table for global saturation.
        /// With auditing enabled, blocked attempts produce a failed AuditActivateSessionEvent
        /// without invoking user token authenticators. A value of zero or less disables lockout.
        /// </summary>
        /// <value>The maximum number of failed authentication attempts before lockout.</value>
        [DataTypeField(Order = 40)]
        public int MaxFailedAuthenticationAttempts { get; set; } = 5;

        /// <summary>
        /// The maximum number of monitored items the server supports across all
        /// subscriptions. CreateMonitoredItems returns Bad_TooManyMonitoredItems for the
        /// items that exceed it (Part 4 §5.13.2.4). The value is published in
        /// <c>Server.ServerCapabilities.MaxMonitoredItems</c>.
        /// The default is 1 000 000. A value of zero or less means the server does not
        /// impose a limit; a client can then exhaust the memory of the server with
        /// monitored items.
        /// </summary>
        /// <value>The maximum number of monitored items in the server.</value>
        [DataTypeField(Order = 41)]
        public int MaxMonitoredItemCount { get; set; } = 1_000_000;

        /// <summary>
        /// The maximum number of monitored items per subscription. CreateMonitoredItems
        /// returns Bad_TooManyMonitoredItems for the items that exceed it (Part 4
        /// §5.13.2.4). The value is published in
        /// <c>Server.ServerCapabilities.MaxMonitoredItemsPerSubscription</c>.
        /// A value of zero or less means the server does not impose a limit (the default,
        /// compatible with earlier versions).
        /// </summary>
        /// <value>The maximum number of monitored items per subscription.</value>
        [DataTypeField(Order = 42)]
        public int MaxMonitoredItemsPerSubscription { get; set; }

        /// <summary>
        /// The maximum number of select clauses of an EventFilter. CreateMonitoredItems and
        /// ModifyMonitoredItems return Bad_EventFilterInvalid for an event item whose filter
        /// has more. Every queued event keeps one field per select clause, so the limit
        /// bounds the memory a queued event can hold. The value is published in
        /// <c>Server.ServerCapabilities.MaxSelectClauseParameters</c>.
        /// A value of zero or less means the server does not impose a limit.
        /// </summary>
        /// <value>The maximum number of select clauses of an event filter.</value>
        [DataTypeField(Order = 43)]
        public int MaxSelectClauseParameters { get; set; } = DefaultMaxSelectClauseParameters;

        /// <summary>
        /// The default of <see cref="MaxSelectClauseParameters"/>.
        /// </summary>
        public const int DefaultMaxSelectClauseParameters = 256;

        /// <summary>
        /// The maximum number of raw values that the aggregate calculator of a monitored item
        /// with an AggregateFilter keeps for its current processing interval. When an interval
        /// receives more values, the newest kept value is replaced by each later one and the
        /// processed value of the interval is reported as Uncertain_DataSubNormal instead of Good.
        /// Values of completed intervals are not counted, so the limit only applies to intervals
        /// with an unusually high number of samples.
        /// A value of zero or less means the server does not impose a limit.
        /// </summary>
        /// <value>The maximum number of raw values kept per aggregate monitored item.</value>
        [DataTypeField(Order = 44)]
        public int MaxMonitoredItemAggregateRawValues { get; set; } =
            DefaultMaxMonitoredItemAggregateRawValues;

        /// <summary>
        /// The default of <see cref="MaxMonitoredItemAggregateRawValues"/>.
        /// </summary>
        public const int DefaultMaxMonitoredItemAggregateRawValues = 10_000;

        /// <summary>
        /// The maximum number of raw values that the server keeps for one processing interval
        /// when it calculates a HistoryRead ReadProcessedDetails operation from raw history
        /// (a historian without native processed reads). An operation that needs more returns
        /// Bad_TooManyOperations.
        /// A value of zero or less means the server does not impose a limit.
        /// </summary>
        /// <value>The maximum number of raw values per processed history interval.</value>
        [DataTypeField(Order = 45)]
        public int MaxProcessedHistoryRawValues { get; set; } =
            DefaultMaxProcessedHistoryRawValues;

        /// <summary>
        /// The default of <see cref="MaxProcessedHistoryRawValues"/>.
        /// </summary>
        public const int DefaultMaxProcessedHistoryRawValues = 100_000;

        /// <summary>
        /// The maximum total number of values that the HistoryRead continuation points of one
        /// session may hold (values buffered for processed reads that the server calculates).
        /// Saving a continuation point that does not fit releases the oldest continuation points
        /// of earlier requests; if that is not enough the operation returns
        /// Bad_NoContinuationPoints.
        /// A value of zero or less means the server does not impose a limit.
        /// </summary>
        /// <value>The maximum number of values held by the history continuation points of a session.</value>
        [DataTypeField(Order = 46)]
        public int MaxHistoryContinuationPointValues { get; set; } =
            DefaultMaxHistoryContinuationPointValues;

        /// <summary>
        /// The default of <see cref="MaxHistoryContinuationPointValues"/>.
        /// </summary>
        public const int DefaultMaxHistoryContinuationPointValues = 100_000;

        /// <summary>
        /// The shortest time (in milliseconds) an <c>opc.tcp</c> listener waits before it answers
        /// an invalid message with an Error message and closes the connection. It must not
        /// exceed <see cref="MaxTransportErrorDelay"/>.
        /// </summary>
        /// <value>The minimum transport error delay.</value>
        [DataTypeField(Order = 47)]
        public int MinTransportErrorDelay { get; set; }

        /// <summary>
        /// The longest time (in milliseconds) an <c>opc.tcp</c> listener waits before it answers
        /// an invalid message with an Error message and closes the connection. The server waits
        /// a random time between <see cref="MinTransportErrorDelay"/> and this value, so that the
        /// response time does not reveal which check failed (OPC 10000-2 §6.3).
        /// A value of zero turns the delay off; the largest value is 10000.
        /// </summary>
        /// <value>The maximum transport error delay.</value>
        [DataTypeField(Order = 48)]
        public int MaxTransportErrorDelay { get; set; } = DefaultMaxTransportErrorDelay;

        /// <summary>
        /// The default of <see cref="MaxTransportErrorDelay"/>.
        /// </summary>
        public const int DefaultMaxTransportErrorDelay = 500;

        /// <summary>
        /// The maximum memory in bytes that the queued events of one subscription may hold,
        /// estimated from the number of events and their fields. When it is used up, events are
        /// discarded as if the queue of the monitored item were full: the client receives an
        /// EventQueueOverflowEventType event, and a RefreshRequiredEventType event when Condition
        /// events were lost. The events of durable subscriptions are not counted.
        /// A value of zero or less means the server does not impose a limit.
        /// </summary>
        /// <value>The maximum number of bytes held by the queued events of a subscription.</value>
        [DataTypeField(Order = 49)]
        public long MaxEventQueueMemoryPerSubscription { get; set; } =
            DefaultMaxEventQueueMemoryPerSubscription;

        /// <summary>
        /// The default of <see cref="MaxEventQueueMemoryPerSubscription"/>: 64 MB.
        /// </summary>
        public const long DefaultMaxEventQueueMemoryPerSubscription = 64 * 1024 * 1024;

        /// <summary>
        /// The maximum memory in bytes that the queued events of all subscriptions of the server
        /// may hold together, estimated and enforced like
        /// <see cref="MaxEventQueueMemoryPerSubscription"/>. Every subscription can queue a small
        /// number of events even when the others use up this memory.
        /// A value of zero or less means the server does not impose a limit; a client can then
        /// use the limit per subscription as often as it can create subscriptions.
        /// </summary>
        /// <value>The maximum number of bytes held by the queued events of the server.</value>
        [DataTypeField(Order = 50)]
        public long MaxEventQueueMemory { get; set; } = DefaultMaxEventQueueMemory;

        /// <summary>
        /// The default of <see cref="MaxEventQueueMemory"/>: 512 MB.
        /// </summary>
        public const long DefaultMaxEventQueueMemory = 512 * 1024 * 1024;

        private ArrayOf<UserTokenPolicy> m_userTokenPolicies;
        private ArrayOf<string> m_serverProfileArray;
        private ArrayOf<string> m_serverCapabilities;
        private ArrayOf<string> m_supportedPrivateKeyFormats;
    }

    /// <summary>
    /// Stores the configuration of the reverse connections.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ReverseConnectServerConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ReverseConnectServerConfiguration()
        {
        }

        /// <summary>
        /// A collection of reverse connect clients.
        /// </summary>
        [DataTypeField(Order = 0, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<ReverseConnectClient> Clients { get; set; }

        /// <summary>
        /// The interval after which a new reverse connection is attempted.
        /// </summary>
        [DataTypeField(Order = 1)]
        public int ConnectInterval { get; set; } = 15000;

        /// <summary>
        /// The default timeout to wait for a response to a reverse connection.
        /// </summary>
        [DataTypeField(Order = 2)]
        public int ConnectTimeout { get; set; } = 30000;

        /// <summary>
        /// The timeout to wait to establish a new reverse
        /// connection after a rejected attempt.
        /// </summary>
        [DataTypeField(Order = 3)]
        public int RejectTimeout { get; set; } = 60000;
    }

    /// <summary>
    /// Stores the operation limits of a OPC UA Server.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class OperationLimits
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public OperationLimits()
        {
        }

        /// <summary>
        /// Indicates the maximum size of the nodesToRead array when a Client calls the Read Service.
        /// </summary>
        [DataTypeField(Order = 0)]
        public uint MaxNodesPerRead { get; set; }

        /// <summary>
        /// Indicates the maximum size of the nodesToRead array when a Client calls the HistoryRead
        /// Service using the historyReadDetails RAW, PROCESSED, MODIFIED or ATTIME.
        /// </summary>
        [DataTypeField(Order = 1)]
        public uint MaxNodesPerHistoryReadData { get; set; }

        /// <summary>
        /// Indicates the maximum size of the nodesToRead array when a Client calls the HistoryRead
        /// Service using the historyReadDetails EVENTS.
        /// </summary>
        [DataTypeField(Order = 2)]
        public uint MaxNodesPerHistoryReadEvents { get; set; }

        /// <summary>
        /// Indicates the maximum size of the nodesToWrite array when a Client calls the Write Service.
        /// </summary>
        [DataTypeField(Order = 3)]
        public uint MaxNodesPerWrite { get; set; }

        /// <summary>
        /// Indicates the maximum size of the historyUpdateDetails array supported by the Server
        /// when a Client calls the HistoryUpdate Service.
        /// </summary>
        [DataTypeField(Order = 4)]
        public uint MaxNodesPerHistoryUpdateData { get; set; }

        /// <summary>
        /// Indicates the maximum size of the historyUpdateDetails array
        /// when a Client calls the HistoryUpdate Service.
        /// </summary>
        [DataTypeField(Order = 5)]
        public uint MaxNodesPerHistoryUpdateEvents { get; set; }

        /// <summary>
        /// Indicates the maximum size of the methodsToCall array when a Client calls the Call Service.
        /// </summary>
        [DataTypeField(Order = 6)]
        public uint MaxNodesPerMethodCall { get; set; }

        /// <summary>
        /// Indicates the maximum size of the nodesToBrowse array when calling the Browse Service
        /// or the continuationPoints array when a Client calls the BrowseNext Service.
        /// </summary>
        [DataTypeField(Order = 7)]
        public uint MaxNodesPerBrowse { get; set; }

        /// <summary>
        /// Indicates the maximum size of the nodesToRegister array when a Client calls the RegisterNodes Service
        /// and the maximum size of the nodesToUnregister when calling the UnregisterNodes Service.
        /// </summary>
        [DataTypeField(Order = 8)]
        public uint MaxNodesPerRegisterNodes { get; set; }

        /// <summary>
        /// Indicates the maximum size of the browsePaths array when a Client calls the TranslateBrowsePathsToNodeIds Service.
        /// </summary>
        [DataTypeField(Order = 9)]
        public uint MaxNodesPerTranslateBrowsePathsToNodeIds { get; set; }

        /// <summary>
        /// Indicates the maximum size of the nodesToAdd array when a Client calls the AddNodes Service,
        /// the maximum size of the referencesToAdd array when a Client calls the AddReferences Service,
        /// the maximum size of the nodesToDelete array when a Client calls the DeleteNodes Service,
        /// and the maximum size of the referencesToDelete array when a Client calls the DeleteReferences Service.
        /// </summary>
        [DataTypeField(Order = 10)]
        public uint MaxNodesPerNodeManagement { get; set; }

        /// <summary>
        /// Indicates the maximum size of the itemsToCreate array when a Client calls the CreateMonitoredItems Service,
        /// the maximum size of the itemsToModify array when a Client calls the ModifyMonitoredItems Service,
        /// the maximum size of the monitoredItemIds array when a Client calls the SetMonitoringMode Service or the DeleteMonitoredItems Service,
        /// the maximum size of the sum of the linksToAdd and linksToRemove arrays when a Client calls the SetTriggering Service.
        /// </summary>
        [DataTypeField(Order = 11)]
        public uint MaxMonitoredItemsPerCall { get; set; }
    }

    /// <summary>
    /// Stores the configuration of the reverse connections.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ReverseConnectClient
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ReverseConnectClient()
        {
        }

        /// <summary>
        /// The endpoint Url of the reverse connect client endpoint.
        /// </summary>
        [DataTypeField(Order = 0)]
        public string? EndpointUrl { get; set; }

        /// <summary>
        /// The timeout to wait for a response to a reverse connection.
        /// Overrides the default reverse connection setting.
        /// </summary>
        [DataTypeField(Order = 1)]
        public int Timeout { get; set; }

        /// <summary>
        /// The maximum count of active reverse connect sessions.
        /// This setting is ignored and is no longer serialized.
        /// </summary>
        [Obsolete("MaxSessionCount is no longer supported and is ignored.")]
        public int MaxSessionCount { get; set; }

        /// <summary>
        /// Specifies whether the sending of reverse connect attempts is enabled.
        /// </summary>
        [DataTypeField(Order = 2, DefaultValueHandling = DefaultValueHandling.Emit)]
        public bool Enabled { get; set; } = true;
    }

    /// <summary>
    /// The configuration for a client application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ClientConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ClientConfiguration()
        {
            m_wellKnownDiscoveryUrls = [];
            m_discoveryServers = [];
        }

        /// <summary>
        /// The default session timeout (in milliseconds).
        /// </summary>
        /// <value>The default session timeout.</value>
        [DataTypeField(Order = 0)]
        public int DefaultSessionTimeout { get; set; } = 60000;

        /// <summary>
        /// The well known URLs for the local discovery servers.
        /// </summary>
        /// <value>The well known discovery URLs.</value>
        [DataTypeField(Order = 1)]
        public ArrayOf<string> WellKnownDiscoveryUrls
        {
            get => m_wellKnownDiscoveryUrls;
            set => m_wellKnownDiscoveryUrls = value;
        }

        /// <summary>
        /// The endpoint descriptions for central discovery servers.
        /// </summary>
        /// <value>The endpoint descriptions for central discovery servers.</value>
        [DataTypeField(Order = 2, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<EndpointDescription> DiscoveryServers
        {
            get => m_discoveryServers;
            set => m_discoveryServers = value;
        }

        /// <summary>
        /// The path to the file containing the cached endpoints.
        /// </summary>
        /// <value>The path to the file containing the cached endpoints.</value>
        [DataTypeField(Order = 3)]
        public string EndpointCacheFilePath { get; set; } = string.Empty;

        /// <summary>
        /// The minimum lifetime for a subscription (in milliseconds).
        /// </summary>
        /// <value>The minimum lifetime for a subscription.</value>
        [DataTypeField(Order = 4)]
        public int MinSubscriptionLifetime { get; set; } = 10000;

        /// <summary>
        /// The reverse connect Client configuration.
        /// </summary>
        [DataTypeField(Order = 5, StructureHandling = StructureHandling.Inline)]
        public ReverseConnectClientConfiguration? ReverseConnect { get; set; }

        /// <summary>
        /// Gets or sets the default operation limits of the OPC UA client.
        /// </summary>
        /// <remarks>
        /// Values not equal to zero are overwritten with smaller values set by the server.
        /// The values are used to limit client service calls.
        /// </remarks>
        [DataTypeField(Order = 6, StructureHandling = StructureHandling.Inline)]
        public OperationLimits OperationLimits { get; set; } = new();

        /// <summary>
        /// Whether a session verifies the ServerEndpoints returned by CreateSession
        /// against the endpoints returned by the DiscoveryEndpoint its endpoint was
        /// selected from. Default <c>true</c>.
        /// </summary>
        /// <remarks>
        /// OPC 10000-4 §5.7.2.2 requires the Client to verify the list when it used a
        /// DiscoveryEndpoint to select the security options, comparing only the
        /// EndpointDescriptions that match the transportProfileUri of the current
        /// SecureChannel. The same clause lets a Client that has the security options
        /// configured for the connection use that configuration and ignore the list.
        /// Set this to <c>false</c> only for such a configured connection: the check
        /// is what detects a discovery reply from which stronger endpoints were removed.
        /// </remarks>
        [DataTypeField(Order = 7, DefaultValueHandling = DefaultValueHandling.Emit)]
        public bool VerifyServerEndpointsWithDiscovery { get; set; } = true;

        private ArrayOf<string> m_wellKnownDiscoveryUrls;
        private ArrayOf<EndpointDescription> m_discoveryServers;
    }

    /// <summary>
    /// Stores the configuration of the reverse connections.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ReverseConnectClientConfiguration
    {
        /// <summary>
        /// A collection of reverse connect client endpoints.
        /// </summary>
        [DataTypeField(Order = 0, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<ReverseConnectClientEndpoint> ClientEndpoints { get; set; }

        /// <summary>
        /// The time a reverse hello port is held open to wait for a
        /// reverse connection until the request is rejected.
        /// </summary>
        [DataTypeField(Order = 1)]
        public int HoldTime { get; set; } = 15000;

        /// <summary>
        /// The timeout to wait for a reverse hello message.
        /// </summary>
        [DataTypeField(Order = 2)]
        public int WaitTimeout { get; set; } = 20000;
    }

    /// <summary>
    /// Stores the configuration of the reverse connections.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ReverseConnectClientEndpoint
    {
        /// <summary>
        /// The endpoint Url of a reverse connect client.
        /// </summary>
        [DataTypeField(Order = 0)]
        public string? EndpointUrl { get; set; }
    }

    /// <summary>
    /// Specifies the configuration for a discovery server application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class DiscoveryServerConfiguration : ServerBaseConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public DiscoveryServerConfiguration()
        {
            ServerNames = [];
            ServerRegistrations = [];
        }

        /// <summary>
        /// The localized names for the discovery server.
        /// </summary>
        /// <value>The server names.</value>
        [DataTypeField(Order = 0)]
        public ArrayOf<LocalizedText> ServerNames { get; set; }

        /// <summary>
        /// The path to the file containing servers saved by the discovery server.
        /// </summary>
        /// <value>The discovery server cache file.</value>
        [DataTypeField(Order = 1)]
        public string? DiscoveryServerCacheFile { get; set; }

        /// <summary>
        /// Gets or sets the server registrations associated with the discovery server.
        /// </summary>
        /// <value>The server registrations.</value>
        [DataTypeField(Order = 2, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<ServerRegistration> ServerRegistrations { get; set; }
    }

    /// <summary>
    /// Specifies the configuration for a discovery server application.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ServerRegistration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ServerRegistration()
        {
            AlternateDiscoveryUrls = [];
        }

        /// <summary>
        /// Gets or sets the application URI of the server which the registration applies to.
        /// </summary>
        /// <value>The application uri.</value>
        [DataTypeField(Order = 0)]
        public string? ApplicationUri { get; set; }

        /// <summary>
        /// Gets or sets the alternate discovery urls.
        /// </summary>
        /// <value>The alternate discovery urls.</value>
        /// <remarks>
        /// <para>
        /// These addresses are used to specify alternate paths to ther via firewalls, proxies
        /// or similar network infrastructure. If these paths are specified in the configuration
        /// file then the server will use the domain of the URL used by the client to determine
        /// which, if any, or the alternate addresses to use instead of the primary addresses.
        /// </para>
        /// <para>
        /// In the ideal world the server would provide these URLs during registration but this
        /// table allows the administrator to provide the information to the discovery server
        /// directly without requiring a patch to the server.
        /// </para>
        /// </remarks>
        [DataTypeField(Order = 1)]
        public ArrayOf<string> AlternateDiscoveryUrls { get; set; }
    }

    /// <summary>
    /// Describes a certificate store.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class CertificateStoreIdentifier
    {
        /// <summary>
        /// The type of certificate store.
        /// </summary>
        /// <value>
        /// If the StoreName is not empty, the CertificateStoreType.X509Store is returned, otherwise the StoreType is returned.
        /// </value>
        [DataTypeField(Order = 0)]
        public string? StoreType { get; set; }

        /// <summary>
        /// The path that identifies the certificate store.
        /// </summary>
        /// <value>
        /// If the StoreName is not empty and the StoreLocation is empty, the Utils.Format("CurrentUser\\{0}", m_storeName) is returned.
        /// If the StoreName is not empty and the StoreLocation is not empty, the Utils.Format("{1}\\{0}", m_storeName, m_storeLocation) is returned.
        /// If the StoreName is empty, the m_storePath is returned.
        /// </value>
        [DataTypeField(Order = 1)]
        public string? StorePath
        {
            get => m_storePath;
            set
            {
                m_storePath = value;

                if (!string.IsNullOrEmpty(m_storePath) && string.IsNullOrEmpty(StoreType))
                {
                    StoreType = DetermineStoreType(m_storePath!);
                }
            }
        }

        /// <summary>
        /// Options that can be used to suppress certificate validation errors.
        /// </summary>
        [DataTypeField(Order = 2, Name = "ValidationOptions")]
        internal int XmlEncodedValidationOptions
        {
            get => (int)ValidationOptions;
            set => ValidationOptions = (CertificateValidationOptions)value;
        }

        private string? m_storePath;
    }

    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class CertificateTrustList : CertificateStoreIdentifier
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public CertificateTrustList()
        {
            m_trustedCertificates = [];
        }

        /// <summary>
        /// The list of trusted certificates.
        /// </summary>
        /// <value>
        /// The list of trusted certificates.
        /// </value>
        [DataTypeField(Order = 0, StructureHandling = StructureHandling.Inline)]
        public ArrayOf<CertificateIdentifier> TrustedCertificates
        {
            get => m_trustedCertificates;
            set => m_trustedCertificates = value;
        }

        private ArrayOf<CertificateIdentifier> m_trustedCertificates;
    }

    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class CertificateIdentifier
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public CertificateIdentifier()
        {
        }

        /// <summary>
        /// The type of certificate store.
        /// </summary>
        /// <value>The type of the store - defined in the <see cref="CertificateStoreType"/>.</value>
        [DataTypeField(Order = 0)]
        public string? StoreType { get; set; }

        /// <summary>
        /// The path that identifies the certificate store.
        /// </summary>
        /// <value>The store path in the form <c>StoreName\\Store Location</c> .</value>
        [DataTypeField(Order = 1)]
        public string? StorePath
        {
            get => m_storePath;
            set
            {
                m_storePath = value;

                if (!string.IsNullOrEmpty(m_storePath) && string.IsNullOrEmpty(StoreType))
                {
                    StoreType = CertificateStoreIdentifier.DetermineStoreType(m_storePath!);
                }
            }
        }

        /// <summary>
        /// The certificate's subject name - the distinguished name of an X509 certificate.
        /// </summary>
        [DataTypeField(Order = 2)]
        public string? SubjectName
        {
            get => m_subjectName;
            set => m_subjectName = value;
        }

        /// <summary>
        /// The certificate's thumbprint.
        /// </summary>
        [DataTypeField(Order = 3)]
        public string? Thumbprint
        {
            get => m_thumbprint;
            set => m_thumbprint = value;
        }

        /// <summary>
        /// Gets the DER encoded certificate data, or sets it from raw bytes.
        /// </summary>
        /// <remarks>
        /// When set, derives <see cref="SubjectName"/>, <see cref="Thumbprint"/>,
        /// and <see cref="CertificateType"/> by parsing the certificate. The
        /// resolver consumes <see cref="RawData"/> via its inline branch
        /// (Certificate.FromRawData) to materialize a Certificate on demand.
        /// </remarks>
        public byte[]? RawData
        {
            get => m_rawData;
            set
            {
                if (value == null || value.Length == 0)
                {
                    m_rawData = null;
                    return;
                }

                m_rawData = value;
                using var parsed = Certificate.FromRawData(value);
                m_subjectName = parsed.Subject;
                m_thumbprint = parsed.Thumbprint;
                CertificateType = GetCertificateType(parsed);
            }
        }

        /// <summary>
        /// Gets or sets the XML encoded validation options - use to serialize the validation options.
        /// </summary>
        /// <value>The XML encoded validation options.</value>
        [DataTypeField(Order = 4, Name = "ValidationOptions")]
        internal int XmlEncodedValidationOptions
        {
            get => (int)ValidationOptions;
            set => ValidationOptions = (CertificateValidationOptions)value;
        }

        /// <summary>
        /// Gets or sets the certificate type.
        /// </summary>
        /// <value>The NodeId of the certificate type, e.g. EccNistP256ApplicationCertificateType.</value>
        [DataTypeField(Order = 5)]
        public NodeId CertificateType { get; set; }

        /// <summary>
        /// The string representation of the certificate
        /// </summary>
        /// <value>Rsa, RsaMin, RsaSha256, NistP256, NistP384, BrainpoolP256r1, BrainpoolP384r1, Curve25519, Curve448, Https</value>
        [DataTypeField(Order = 6)]
        public string? CertificateTypeString
        {
            get => EncodeCertificateType(CertificateType);
            set => CertificateType = DecodeCertificateType(value);
        }

        private string? m_storePath;
        private string? m_subjectName;
        private string? m_thumbprint;
        private byte[]? m_rawData;
    }

    /// <summary>
    /// Stores a list of cached endpoints.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ConfiguredEndpointCollection
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ConfiguredEndpointCollection()
        {
            m_knownHosts = [];
            m_discoveryUrls = [.. Utils.DiscoveryUrls];
            m_endpoints = [];
            DefaultConfiguration = EndpointConfiguration.Create();
        }

        /// <summary>
        /// A list of known hosts that can be used for discovery.
        /// </summary>
        [DataTypeField(Order = 0)]
        public ArrayOf<string> KnownHosts
        {
            get => m_knownHosts;
            set => m_knownHosts = value;
        }

        /// <summary>
        /// The configured endpoints.
        /// </summary>
        public List<ConfiguredEndpoint> Endpoints
        {
            get => m_endpoints;
            private set
            {
                m_endpoints = value ?? [];

                foreach (ConfiguredEndpoint endpoint in m_endpoints)
                {
                    endpoint.Collection = this;
                }
            }
        }

        [DataTypeField(Order = 1, StructureHandling = StructureHandling.Inline, Name = "Endpoints")]
        private ArrayOf<ConfiguredEndpoint> EndpointsEncodeable
        {
            get => m_endpoints.ToArrayOf();
            set
            {
                m_endpoints = value.ToList();
                foreach (ConfiguredEndpoint endpoint in m_endpoints)
                {
                    endpoint.Collection = this;
                }
            }
        }

        /// <summary>
        /// The URL of the UA TCP proxy server.
        /// </summary>
        public Uri? TcpProxyUrl { get; set; }

        [DataTypeField(Order = 2, Name = "TcpProxyUrl")]
        private string? TcpProxyUrlString
        {
            get => TcpProxyUrl?.ToString();
            set => TcpProxyUrl = value != null ? new Uri(value) : null;
        }

        private string? m_filepath;
        private ArrayOf<string> m_knownHosts;
        private ArrayOf<string> m_discoveryUrls;
        private List<ConfiguredEndpoint> m_endpoints;
    }

    /// <summary>
    /// Stores the configuration information for an endpoint.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ConfiguredEndpoint
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ConfiguredEndpoint()
        {
            m_description = new EndpointDescription();
            BinaryEncodingSupport = BinaryEncodingSupport.Optional;
        }

        /// <summary>
        /// The description for the endpoint.
        /// </summary>
        [DataTypeField(IsRequired = true, Order = 0, Name = "Endpoint", StructureHandling = StructureHandling.Inline)]
        public EndpointDescription Description
        {
            get => m_description;
            private set => m_description = value ?? new EndpointDescription();
        }

        /// <summary>
        /// The configuration to use when connecting to an endpoint.
        /// </summary>
        [DataTypeField(Order = 1, StructureHandling = StructureHandling.Inline)]
        public EndpointConfiguration? Configuration
        {
            get => m_configuration;
            set
            {
                m_configuration = value;

                // copy default configuration if not already set.
                if (m_configuration == null)
                {
                    if (m_collection != null)
                    {
                        Update(m_collection.DefaultConfiguration);
                    }
                    else
                    {
                        Update(EndpointConfiguration.Create());
                    }
                }
            }
        }

        /// <summary>
        /// Whether the endpoint information should be updated before connecting
        /// to the server.
        /// </summary>
        [DataTypeField(Order = 2, DefaultValueHandling = DefaultValueHandling.Emit)]
        public bool UpdateBeforeConnect { get; set; } = true;

        /// <summary>
        /// The user identity to use when connecting to the endpoint.
        /// </summary>
        public BinaryEncodingSupport BinaryEncodingSupport { get; set; }

        [DataTypeField(Order = 3, Name = "BinaryEncodingSupport")]
        private string BinaryEncodingSupportString
        {
            get => BinaryEncodingSupport.ToString();
            set
            {
                if (Enum.TryParse(value, out BinaryEncodingSupport parsed))
                {
                    BinaryEncodingSupport = parsed;
                }
            }
        }

        /// <summary>
        /// The user identity to use when connecting to the endpoint.
        /// </summary>
        [DataTypeField(Order = 4, Name = "SelectedUserTokenPolicy")]
        public int SelectedUserTokenPolicyIndex { get; set; }

        /// <summary>
        /// The user identity to use when connecting to the endpoint.
        /// </summary>
        [DataTypeField(Order = 5, StructureHandling = StructureHandling.Inline)]
        public UserIdentityToken? UserIdentity { get; set; }

        /// <summary>
        /// The reverse connect information.
        /// </summary>
        [DataTypeField(Order = 6, StructureHandling = StructureHandling.Inline)]
        public ReverseConnectEndpoint? ReverseConnect { get; set; }

        /// <summary>
        /// A bucket to store additional application specific configuration data.
        /// </summary>
        [DataTypeField(Order = 7)]
        public ArrayOf<XmlElement> Extensions
        {
            get => m_extensions;
            set => m_extensions = value;
        }

        private ConfiguredEndpointCollection? m_collection;
        private EndpointDescription m_description;
        private EndpointConfiguration? m_configuration;
        private ArrayOf<XmlElement> m_extensions;
    }

    /// <summary>
    /// The type of binary encoding support allowed by a channel.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public enum BinaryEncodingSupport
    {
        /// <summary>
        /// The UA binary encoding may be used.
        /// </summary>
        Optional,

        /// <summary>
        /// The UA binary encoding must be used.
        /// </summary>
        Required,

        /// <summary>
        /// The UA binary encoding may not be used.
        /// </summary>
        None
    }

    /// <summary>
    /// Stores the reverse connect information for an endpoint.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaConfig)]
    public partial class ReverseConnectEndpoint
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public ReverseConnectEndpoint()
        {
            Enabled = false;
            ServerUri = null;
            Thumbprint = null;
        }

        /// <summary>
        /// Whether reverse connect is enabled for the endpoint.
        /// </summary>
        [DataTypeField(Order = 1)]
        public bool Enabled { get; set; }

        /// <summary>
        /// The server Uri of the endpoint.
        /// </summary>
        [DataTypeField(Order = 2)]
        public string? ServerUri { get; set; }

        /// <summary>
        /// The thumbprint of the certificate which contains
        /// the server Uri.
        /// </summary>
        [DataTypeField(Order = 3)]
        public string? Thumbprint { get; set; }
    }
}
