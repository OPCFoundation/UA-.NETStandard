// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Migration shims for the <see cref="ApplicationConfiguration"/>
    /// members removed in 2.1.
    /// </summary>
    public static class ApplicationConfigurationShims
    {
        private const string kLoad = MigrationShim.Removed + "Use LoadAsync instead." + MigrationShim.Guide;

        extension(ApplicationConfiguration)
        {
            /// <summary>
            /// Loads the configuration file named in the app.config section.
            /// </summary>
            [Obsolete(kLoad)]
            public static Task<ApplicationConfiguration> Load(
                string sectionName,
                ApplicationType applicationType)
            {
                return ApplicationConfiguration.LoadAsync(
                    sectionName,
                    applicationType,
                    LoggerUtils.Null.Logger,
                    MigrationShim.Telemetry);
            }

            /// <summary>
            /// Loads the configuration file named in the app.config section.
            /// </summary>
            [Obsolete(kLoad)]
            public static Task<ApplicationConfiguration> Load(
                string sectionName,
                ApplicationType applicationType,
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type systemType)
            {
                return ApplicationConfiguration.LoadAsync(
                    sectionName,
                    applicationType,
                    systemType,
                    LoggerUtils.Null.Logger,
                    MigrationShim.Telemetry);
            }

            /// <summary>
            /// Loads a configuration file.
            /// </summary>
            [Obsolete(kLoad)]
            public static Task<ApplicationConfiguration> Load(
                FileInfo file,
                ApplicationType applicationType,
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type? systemType)
            {
                return ApplicationConfiguration.LoadAsync(
                    file,
                    applicationType,
                    systemType,
                    MigrationShim.Telemetry);
            }

            /// <summary>
            /// Loads a configuration file.
            /// </summary>
            [Obsolete(kLoad)]
            public static Task<ApplicationConfiguration> Load(
                FileInfo file,
                ApplicationType applicationType,
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type? systemType,
                bool applyTraceSettings,
                ICertificatePasswordProvider? certificatePasswordProvider = null)
            {
                return ApplicationConfiguration.LoadAsync(
                    file,
                    applicationType,
                    systemType,
                    applyTraceSettings,
                    MigrationShim.Telemetry,
                    certificatePasswordProvider);
            }

            /// <summary>
            /// Loads a configuration from a stream.
            /// </summary>
            [Obsolete(kLoad)]
            public static Task<ApplicationConfiguration> Load(
                Stream stream,
                ApplicationType applicationType,
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type? systemType,
                bool applyTraceSettings,
                ICertificatePasswordProvider? certificatePasswordProvider = null)
            {
                return ApplicationConfiguration.LoadAsync(
                    stream,
                    applicationType,
                    systemType,
                    applyTraceSettings,
                    MigrationShim.Telemetry,
                    certificatePasswordProvider);
            }
        }

        extension(ServerSecurityPolicy)
        {
            /// <summary>
            /// Calculates the security level of an endpoint.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use CalculateSecurityLevel(MessageSecurityMode mode, string policyUri, ILogger logger) instead." +
                MigrationShim.Guide)]
            public static byte CalculateSecurityLevel(MessageSecurityMode mode, string policyUri)
            {
                return ServerSecurityPolicy.CalculateSecurityLevel(
                    mode,
                    policyUri,
                    MigrationShim.Telemetry.CreateLogger<ServerSecurityPolicy>());
            }
        }

        extension(ApplicationConfiguration configuration)
        {
            /// <summary>
            /// Creates a message context with the configured encodeable factory.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use CreateMessageContext() without parameters or CreateMessageContext(IEncodeableFactory) instead." +
                MigrationShim.Guide)]
            public ServiceMessageContext CreateMessageContext(bool clonedFactory)
            {
                _ = clonedFactory;
                return configuration.CreateMessageContext(null);
            }

            /// <summary>
            /// Validates the configuration.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ValidateAsync instead." + MigrationShim.Guide)]
            public Task Validate(ApplicationType applicationType)
            {
                return configuration.ValidateAsync(applicationType);
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ConfiguredEndpoint"/> members
    /// removed in 2.1.
    /// </summary>
    public static class ConfiguredEndpointShims
    {
        private const string kSync = MigrationShim.Removed + "Use UpdateFromServerAsync() instead." +
            MigrationShim.Guide;
        private const string kTelemetry = MigrationShim.Removed +
            "Use UpdateFromServerAsync with ITelemetryContext instead" + MigrationShim.Guide;

        extension(ConfiguredEndpoint endpoint)
        {
            /// <summary>
            /// Updates the endpoint description from the server.
            /// </summary>
            [Obsolete(kSync)]
            public void UpdateFromServer()
            {
                MigrationShim.Wait(endpoint.UpdateFromServerAsync(MigrationShim.Telemetry));
            }

            /// <summary>
            /// Updates the endpoint description from the server.
            /// </summary>
            [Obsolete(kSync)]
            public void UpdateFromServer(
                Uri endpointUrl,
                MessageSecurityMode securityMode,
                string securityPolicyUri)
            {
                MigrationShim.Wait(endpoint.UpdateFromServerAsync(
                    endpointUrl,
                    securityMode,
                    securityPolicyUri,
                    MigrationShim.Telemetry));
            }

            /// <summary>
            /// Updates the endpoint description from the server.
            /// </summary>
            [Obsolete(kSync)]
            public void UpdateFromServer(
                Uri endpointUrl,
                ITransportWaitingConnection connection,
                MessageSecurityMode securityMode,
                string securityPolicyUri)
            {
                MigrationShim.Wait(endpoint.UpdateFromServerAsync(
                    endpointUrl,
                    connection,
                    securityMode,
                    securityPolicyUri,
                    MigrationShim.Telemetry));
            }

            /// <summary>
            /// Updates the endpoint description from the server.
            /// </summary>
            [Obsolete(kTelemetry)]
            public Task UpdateFromServerAsync(CancellationToken ct = default)
            {
                return endpoint.UpdateFromServerAsync(MigrationShim.Telemetry, ct);
            }

            /// <summary>
            /// Updates the endpoint description from the server.
            /// </summary>
            [Obsolete(kTelemetry)]
            public Task UpdateFromServerAsync(
                Uri endpointUrl,
                ITransportWaitingConnection connection,
                MessageSecurityMode securityMode,
                string securityPolicyUri,
                CancellationToken ct = default)
            {
                return endpoint.UpdateFromServerAsync(
                    endpointUrl,
                    connection,
                    securityMode,
                    securityPolicyUri,
                    MigrationShim.Telemetry,
                    ct);
            }

            /// <summary>
            /// Updates the endpoint description from the server.
            /// </summary>
            [Obsolete(kTelemetry)]
            public Task UpdateFromServerAsync(
                Uri endpointUrl,
                MessageSecurityMode securityMode,
                string securityPolicyUri,
                CancellationToken ct = default)
            {
                return endpoint.UpdateFromServerAsync(
                    endpointUrl,
                    securityMode,
                    securityPolicyUri,
                    MigrationShim.Telemetry,
                    ct);
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ComplexTypeSystem"/> members
    /// removed in 2.1.
    /// </summary>
    public static class ComplexTypeSystemShims
    {
        extension(ComplexTypeSystem typeSystem)
        {
            /// <summary>
            /// Loads the custom types of the server.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use LoadAsync instead." + MigrationShim.Guide)]
            public Task<bool> Load(
                bool onlyEnumTypes = false,
                bool throwOnError = false,
                CancellationToken ct = default)
            {
                return typeSystem.LoadAsync(onlyEnumTypes, throwOnError, ct).AsTask();
            }
        }
    }
}

namespace Opc.Ua.Configuration
{
    /// <summary>
    /// Migration shims for the <see cref="ApplicationInstance"/> members
    /// removed in 2.1.
    /// </summary>
    public static class ApplicationInstanceShims
    {
        extension(ApplicationInstance application)
        {
            /// <summary>
            /// Stops the server, blocking until it has stopped.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use StopAsync" + MigrationShim.Guide)]
            public void Stop()
            {
                MigrationShim.Wait(application.StopAsync());
            }
        }

        extension(IApplicationConfigurationBuilderSecurity builder)
        {
            /// <summary>
            /// Adds the security configuration with one application
            /// certificate, identified by its subject name, and the default
            /// stores below the PKI roots.
            /// </summary>
            /// <param name="subjectName">Application certificate subject name as
            /// distinguished name. A DC=localhost entry is converted to the
            /// hostname. The common name CN= is mandatory.</param>
            /// <param name="pkiRoot">The path to the pki root. By default all
            /// cert stores use the pki root.</param>
            /// <param name="appRoot">The path to the app cert store, if
            /// different than the pki root.</param>
            /// <param name="rejectedRoot">The path to the rejected certificate
            /// store.</param>
            [Obsolete(MigrationShim.Removed +
                "Use AddSecurityConfiguration(ArrayOf<CertificateIdentifier> certIdList, string pkiRoot = null, string rejectedRoot = null) instead." +
                MigrationShim.Guide)]
            public IApplicationConfigurationBuilderSecurityOptions AddSecurityConfiguration(
                string subjectName,
                string? pkiRoot = null,
                string? appRoot = null,
                string? rejectedRoot = null)
            {
                string resolvedAppRoot = DefaultPKIRoot(appRoot ?? pkiRoot);
                var applicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreIdentifier.DetermineStoreType(resolvedAppRoot),
                    StorePath = DefaultApplicationStorePath(resolvedAppRoot),
                    SubjectName = Utils.ReplaceDCLocalhost(subjectName)
                };
                return builder.AddSecurityConfiguration(
                    [applicationCertificate],
                    pkiRoot,
                    rejectedRoot);
            }
        }

        // Mirrors ApplicationConfigurationBuilder.DefaultPKIRoot.
        private static string DefaultPKIRoot(string? root)
        {
            if (root == null ||
                root.Equals(CertificateStoreType.Directory, StringComparison.OrdinalIgnoreCase))
            {
                return CertificateStoreIdentifier.DefaultPKIRoot;
            }
            if (root.Equals(CertificateStoreType.X509Store, StringComparison.OrdinalIgnoreCase))
            {
                return CertificateStoreIdentifier.CurrentUser;
            }
            return root;
        }

        // Mirrors ApplicationConfigurationBuilder.DefaultCertificateStorePath
        // for the application certificate store.
        private static string DefaultApplicationStorePath(string pkiRoot)
        {
            string pkiRootType = CertificateStoreIdentifier.DetermineStoreType(pkiRoot);
            if (pkiRootType.Equals(CertificateStoreType.Directory, StringComparison.OrdinalIgnoreCase))
            {
                const string leafPath = "own";

                // The caller may have provided the leaf path already.
                int startIndex = pkiRoot.Length - leafPath.Length;
                char lastChar = pkiRoot[pkiRoot.Length - 1];
                if (lastChar == Path.DirectorySeparatorChar ||
                    lastChar == Path.AltDirectorySeparatorChar)
                {
                    startIndex--;
                }
                if (startIndex > 0 &&
                    pkiRoot
                        .Substring(startIndex, leafPath.Length)
                        .Equals(leafPath, StringComparison.OrdinalIgnoreCase))
                {
                    return pkiRoot;
                }
                return Path.Combine(pkiRoot, leafPath);
            }
            if (pkiRootType.Equals(CertificateStoreType.X509Store, StringComparison.OrdinalIgnoreCase))
            {
#if !NETFRAMEWORK
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                    pkiRoot.StartsWith(CertificateStoreIdentifier.CurrentUser, StringComparison.OrdinalIgnoreCase))
                {
                    return pkiRoot + "My";
                }
#endif
                return pkiRoot + "UA_MachineDefault";
            }
            throw new NotSupportedException("Unsupported store type.");
        }
    }
}
