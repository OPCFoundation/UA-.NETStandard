// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Opc.Ua
{
    /// <summary>
    /// Opens certificate stores through a set of store providers before a
    /// <see cref="CertificateManager"/> exists, for example while a configuration validates
    /// the stores it names.
    /// </summary>
    internal sealed class CertificateStoreProviderResolver : ICertificateStoreResolver
    {
        /// <summary>
        /// Creates a resolver over a snapshot of the providers.
        /// </summary>
        /// <param name="providers">The providers, tried before the built-in store types.</param>
        /// <param name="telemetry">The telemetry context for the created stores.</param>
        public CertificateStoreProviderResolver(
            IEnumerable<ICertificateStoreProvider> providers,
            ITelemetryContext telemetry)
        {
            m_providers = [.. providers ?? throw new ArgumentNullException(nameof(providers))];
            m_telemetry = telemetry;
        }

        /// <inheritdoc/>
        public ICertificateStore OpenCertificateStore(
            string storePath,
            string? storeType = null,
            bool noPrivateKeys = true)
        {
            if (string.IsNullOrEmpty(storePath))
            {
                throw new ArgumentException("Store path must not be null or empty.", nameof(storePath));
            }
            // Directory is also the type a configuration infers for any path it
            // does not recognize, so a provider that claims the path wins over it.
            if (storeType == null || storeType == CertificateStoreType.Directory)
            {
                // The built-in directory provider is a catch-all, not a path-specific
                // provider; it still creates the store once the type is Directory.
                storeType = CertificateStoreIdentifier.DetermineStoreType(
                    storePath,
                    m_providers.Where(static provider => provider is not DirectoryStoreProvider));
            }
            ICertificateStore store = CertificateStoreIdentifier.CreateStore(storeType, m_telemetry, m_providers);
            try
            {
                store.Open(storePath, noPrivateKeys);
                return store;
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }

        private readonly List<ICertificateStoreProvider> m_providers;
        private readonly ITelemetryContext m_telemetry;
    }
}
