// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// Stores the configuration for the Global Discovery Server.
    /// Serialized via source-generated IEncodeable implementation.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaGds + "Configuration.xsd")]
    public partial class GlobalDiscoveryServerConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public GlobalDiscoveryServerConfiguration()
        {
        }

        [DataTypeField(Order = 0)]
        public string? AuthoritiesStorePath { get; set; }

        [DataTypeField(Order = 1)]
        public string? ApplicationCertificatesStorePath { get; set; }

        [DataTypeField(Order = 2)]
        public string? BaseCertificateGroupStorePath { get; set; }

        [DataTypeField(Order = 3)]
        public string? DefaultSubjectNameContext { get; set; }

        [DataTypeField(Order = 4)]
        public ArrayOf<CertificateGroupConfiguration> CertificateGroups { get; set; }

        [DataTypeField(Order = 5)]
        public ArrayOf<string> KnownHostNames { get; set; }

        [DataTypeField(Order = 6)]
        public string? DatabaseStorePath { get; set; }

        [DataTypeField(Order = 7)]
        public string? UsersDatabaseStorePath { get; set; }

        /// <summary>
        /// Enables the GDS AliasName Server facet (OPC 10000-17 Annex C):
        /// the GDS reads the AliasNames of every registered Server whose
        /// ServerCapabilities contain <c>ALIAS</c>, merges them into its own
        /// <c>Aliases</c> hierarchy and adds the Server to its
        /// <c>ServerArray</c>.
        /// </summary>
        /// <remarks>
        /// Off by default: the GDS then opens client connections to the
        /// DiscoveryUrls of registered applications.
        /// </remarks>
        [DataTypeField(Order = 8)]
        public bool EnableAliasNameAggregation { get; set; }

        /// <summary>
        /// Interval, in seconds, at which the GDS reads the AliasNames of
        /// the registered AliasName Servers again, which also retries a
        /// Server that could not be read when it registered. 0 reads them
        /// only on RegisterApplication and UpdateApplication.
        /// </summary>
        [DataTypeField(Order = 9)]
        public int AliasNameRefreshInterval { get; set; }

        /// <summary>
        /// Imports the Servers registered with LocalDiscoveryServers (LDS or
        /// LDS-ME) into the GDS. <c>null</c>, the default, imports nothing.
        /// </summary>
        [DataTypeField(Order = 10)]
        public LdsImportConfiguration? LdsImport { get; set; }
    }

    /// <summary>
    /// Selects the LocalDiscoveryServers a GDS reads and how it treats the
    /// Servers registered with them.
    /// </summary>
    /// <remarks>
    /// The data a LocalDiscoveryServer returns is not authenticated, so a
    /// Server found there waits for an administrator's approval unless
    /// <see cref="AutoApprove"/> is set. The import is off while
    /// <see cref="DiscoveryServerUrls"/> is empty and
    /// <see cref="IncludeRegisteredDiscoveryServers"/> is <c>false</c>.
    /// </remarks>
    [DataType(Namespace = Namespaces.OpcUaGds + "Configuration.xsd")]
    public sealed partial class LdsImportConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public LdsImportConfiguration()
        {
        }

        /// <summary>
        /// The DiscoveryUrls of the LocalDiscoveryServers to read, e.g.
        /// <c>opc.tcp://host:4840</c>.
        /// </summary>
        [DataTypeField(Order = 0)]
        public ArrayOf<string> DiscoveryServerUrls { get; set; }

        /// <summary>
        /// Also reads the LocalDiscoveryServers registered with the GDS,
        /// i.e. the applications with the ServerCapability <c>LDS</c> or
        /// <c>LDS-ME</c>. Records imported without approval are not read.
        /// </summary>
        [DataTypeField(Order = 1)]
        public bool IncludeRegisteredDiscoveryServers { get; set; }

        /// <summary>
        /// The interval in seconds at which the LocalDiscoveryServers are
        /// read. 0 selects the default of 60 seconds.
        /// </summary>
        [DataTypeField(Order = 2)]
        public int PollingInterval { get; set; }

        /// <summary>
        /// Registers imported Servers without an administrator's approval.
        /// Off by default. A Server that several LocalDiscoveryServers report
        /// always needs approval. Ignored without a <see cref="StateStorePath"/>:
        /// the GDS must remember which records nobody approved, because it does
        /// not connect to their DiscoveryUrls.
        /// </summary>
        [DataTypeField(Order = 3)]
        public bool AutoApprove { get; set; }

        /// <summary>
        /// The maximum number of Servers taken from one LocalDiscoveryServer,
        /// and the maximum number registered from it without approval. 0
        /// selects the default of 1000.
        /// </summary>
        [DataTypeField(Order = 4)]
        public int MaxRecordsPerDiscoveryServer { get; set; }

        /// <summary>
        /// The time in milliseconds after which reading one
        /// LocalDiscoveryServer is given up. 0 selects the default of 10000.
        /// </summary>
        [DataTypeField(Order = 5)]
        public int QueryTimeout { get; set; }

        /// <summary>
        /// The file that keeps which records were imported and which were
        /// rejected. When empty this is kept in memory only: after a restart
        /// the GDS treats earlier imports like records registered directly and
        /// offers rejected Servers for approval again. If the file cannot be
        /// read, the import does not start.
        /// </summary>
        [DataTypeField(Order = 6)]
        public string? StateStorePath { get; set; }

        /// <summary>
        /// Whether any LocalDiscoveryServer is selected.
        /// </summary>
        internal bool IsEnabled => IncludeRegisteredDiscoveryServers || DiscoveryServerUrls.Count > 0;
    }

    /// <summary>
    /// Stores the configuration for a certificate group.
    /// Serialized via source-generated IEncodeable implementation.
    /// </summary>
    [DataType(Namespace = Namespaces.OpcUaGds + "Configuration.xsd")]
    public sealed partial class CertificateGroupConfiguration
    {
        /// <summary>
        /// The default constructor.
        /// </summary>
        public CertificateGroupConfiguration()
        {
            DefaultCertificateLifetime = CertificateFactory.DefaultLifeTime;
            DefaultCertificateKeySize = CertificateFactory.DefaultKeySize;
            DefaultCertificateHashSize = CertificateFactory.DefaultHashSize;
            CACertificateLifetime = CertificateFactory.DefaultLifeTime;
            CACertificateKeySize = CertificateFactory.DefaultKeySize;
            CACertificateHashSize = CertificateFactory.DefaultHashSize;
            CertificateTypes = [];
        }

        [DataTypeField(Order = 0, IsRequired = true)]
        public string? Id { get; set; }

        [DataTypeField(Order = 1)]
        public ArrayOf<string> CertificateTypes { get; set; }

        [DataTypeField(Order = 2, IsRequired = true)]
        public string? SubjectName { get; set; }

        [DataTypeField(Order = 3, IsRequired = true)]
        public string? BaseStorePath { get; set; }

        [DataTypeField(Order = 4)]
        public ushort DefaultCertificateLifetime { get; set; }

        [DataTypeField(Order = 5)]
        public ushort DefaultCertificateKeySize { get; set; }

        [DataTypeField(Order = 6)]
        public ushort DefaultCertificateHashSize { get; set; }

        [DataTypeField(Order = 7)]
        public ushort CACertificateLifetime { get; set; }

        [DataTypeField(Order = 8)]
        public ushort CACertificateKeySize { get; set; }

        [DataTypeField(Order = 9)]
        public ushort CACertificateHashSize { get; set; }

        public string TrustedListPath
            => BaseStorePath + Path.DirectorySeparatorChar + "trusted";

        public string IssuerListPath
            => BaseStorePath + Path.DirectorySeparatorChar + "issuer";
    }
}
