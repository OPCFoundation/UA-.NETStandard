// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// A certificate store provider that creates
    /// <see cref="DirectoryCertificateStore"/> instances backed by the
    /// file system.
    /// </summary>
    public sealed class DirectoryStoreProvider : ICertificateStoreProvider
    {
        /// <summary>
        /// Creates a provider whose stores restrict the permissions of
        /// private keys, unless the
        /// <see cref="DirectoryCertificateStore.KeepPrivateKeyPermissionsSwitchName"/>
        /// switch is set.
        /// </summary>
        public DirectoryStoreProvider()
        {
        }

        /// <summary>
        /// Creates a provider that sets
        /// <see cref="DirectoryCertificateStore.RestrictPrivateKeyAccess"/>
        /// on every store it creates.
        /// </summary>
        /// <param name="restrictPrivateKeyAccess"><c>false</c> to keep the
        /// existing permissions of the private key folder and key files.</param>
        public DirectoryStoreProvider(bool restrictPrivateKeyAccess)
        {
            m_restrictPrivateKeyAccess = restrictPrivateKeyAccess;
        }

        /// <inheritdoc/>
        public string StoreTypeName => CertificateStoreType.Directory;

        /// <inheritdoc/>
        public bool SupportsStorePath(string storePath)
        {
            return !string.IsNullOrEmpty(storePath) &&
                !storePath.StartsWith(
                    "X509Store:",
                    StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc/>
        public ICertificateStore CreateStore(ITelemetryContext telemetry)
        {
            var store = new DirectoryCertificateStore(telemetry);
            if (m_restrictPrivateKeyAccess is bool restrict)
            {
                store.RestrictPrivateKeyAccess = restrict;
            }
            return store;
        }

        private readonly bool? m_restrictPrivateKeyAccess;
    }
}
