// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua
{
    /// <summary>
    /// Supports implementation for custom certificate store type.
    /// </summary>
    /// <remarks>
    /// Restored by the migration shim. 2.1 removes the static store-type
    /// registry that used this interface. Implement
    /// <see cref="ICertificateStoreProvider"/> instead, or wrap an existing
    /// implementation with
    /// <see cref="CertificateStoreTypeShims.ToCertificateStoreProvider(ICertificateStoreType, string)"/>.
    /// </remarks>
    [Obsolete(MigrationShim.Removed +
        "Implement ICertificateStoreProvider and register it with dependency injection, " +
        "CertificateManagerOptions.AddStoreProvider or ApplicationInstance.CertificateStoreProviders." +
        MigrationShim.CertificateStoreGuide)]
    public interface ICertificateStoreType
    {
        /// <summary>
        /// Determines if the store path is supported by the store type.
        /// </summary>
        /// <param name="storePath">The store path to examine.</param>
        /// <returns><see langword="true"/> if the store type supports the given store path, otherwise <see langword="false"/>.</returns>
        bool SupportsStorePath(string storePath);

        /// <summary>
        /// Creates a new certificate store.
        /// </summary>
        /// <param name="telemetry">Current telemetry context</param>
        /// <returns>A reference to the new certificate store object</returns>
        ICertificateStore CreateStore(ITelemetryContext telemetry);
    }

    /// <summary>
    /// Migration shims for the certificate store-type registry that 2.1
    /// removed.
    /// </summary>
    /// <remarks>
    /// Only the obsolete <c>CertificateStoreType.RegisterCertificateStoreType</c>
    /// filled the 2.0.3 registry, and 2.1 removes it without a shim. The
    /// restored lookups therefore find no store type, as they did in 2.0.3
    /// for code that registered none.
    /// </remarks>
    public static class CertificateStoreTypeShims
    {
        extension(CertificateStoreType)
        {
            /// <summary>
            /// Returns the registered type for a custom certificate store.
            /// </summary>
            /// <param name="storeTypeName">The name of the store type.</param>
            /// <returns>Always <see langword="null"/>: 2.1 has no store-type
            /// registry.</returns>
            /// <exception cref="ArgumentNullException">
            /// <paramref name="storeTypeName"/> compares equal to <see langword="null"/>.
            /// </exception>
            [Obsolete(MigrationShim.Removed +
                "Custom store types are ICertificateStoreProvider instances; the CertificateManager resolves them." +
                MigrationShim.CertificateStoreGuide)]
            public static ICertificateStoreType? GetCertificateStoreTypeByName(string storeTypeName)
            {
                if (storeTypeName == null)
                {
                    throw new ArgumentNullException(nameof(storeTypeName));
                }
                return null;
            }

            /// <summary>
            /// Returns the collection of registered certificate store keys.
            /// </summary>
            /// <remarks>
            /// Always empty: 2.1 has no store-type registry.
            /// </remarks>
            [Obsolete(MigrationShim.Removed +
                "Custom store types are ICertificateStoreProvider instances; the CertificateManager resolves them." +
                MigrationShim.CertificateStoreGuide)]
            public static IReadOnlyCollection<string> RegisteredStoreTypeNames => [];
        }

        extension(ICertificateStoreType storeType)
        {
            /// <summary>
            /// Wraps a 2.0.3 store type as the <see cref="ICertificateStoreProvider"/>
            /// that 2.1 resolves store types with.
            /// </summary>
            /// <param name="storeTypeName">The store type name that configurations
            /// use, the name the store type was registered with in 2.0.3.</param>
            /// <returns>A provider that forwards to the store type.</returns>
            [Obsolete(MigrationShim.Removed +
                "Implement ICertificateStoreProvider directly." +
                MigrationShim.CertificateStoreGuide)]
            public ICertificateStoreProvider ToCertificateStoreProvider(string storeTypeName)
            {
                if (storeType == null)
                {
                    throw new ArgumentNullException(nameof(storeType));
                }
                if (string.IsNullOrEmpty(storeTypeName))
                {
                    throw new ArgumentException("A store type name is required.", nameof(storeTypeName));
                }
                return new StoreTypeProvider(storeTypeName, storeType);
            }
        }

        /// <summary>
        /// Forwards the provider contract to a 2.0.3 store type.
        /// </summary>
        private sealed class StoreTypeProvider : ICertificateStoreProvider
        {
            public StoreTypeProvider(string storeTypeName, ICertificateStoreType storeType)
            {
                StoreTypeName = storeTypeName;
                m_storeType = storeType;
            }

            public string StoreTypeName { get; }

            public bool SupportsStorePath(string storePath)
            {
                return m_storeType.SupportsStorePath(storePath);
            }

            public ICertificateStore CreateStore(ITelemetryContext telemetry)
            {
                return m_storeType.CreateStore(telemetry);
            }

            private readonly ICertificateStoreType m_storeType;
        }
    }
}
