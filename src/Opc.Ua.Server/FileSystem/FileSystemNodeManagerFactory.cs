// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.FileSystem
{
    /// <summary>
    /// <see cref="IAsyncNodeManagerFactory"/> that wraps an
    /// <see cref="IFileSystemProvider"/> so it can be plugged into a
    /// <c>StandardServer</c> via the standard
    /// <c>AsyncNodeManagerFactories</c> collection.
    /// </summary>
    public sealed class FileSystemNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <summary>
        /// Creates a new factory backed by <paramref name="provider"/>.
        /// </summary>
        public FileSystemNodeManagerFactory(IFileSystemProvider provider)
        {
            m_provider = provider ?? throw new ArgumentNullException(nameof(provider));
        }

        /// <summary>
        /// Whether anonymous sessions may modify the mounted file system.
        /// Defaults to <c>false</c>; see <see cref="FileSystemNodeManager.AllowAnonymousWrite"/>.
        /// </summary>
        public bool AllowAnonymousWrite { get; set; }

        /// <summary>
        /// The size in bytes up to which a file of the mount can grow, 256 MiB by default;
        /// zero means no limit. See <see cref="FileSystemNodeManager.MaxFileSize"/>.
        /// </summary>
        public long MaxFileSize { get; set; } = FileStorageQuota.DefaultMaxFileSize;

        /// <summary>
        /// The bytes all files of the mount can hold together, 1 GiB by default; zero means
        /// no limit. See <see cref="FileSystemNodeManager.MaxTotalBytes"/>.
        /// </summary>
        public long MaxTotalBytes { get; set; } = FileStorageQuota.DefaultMaxTotalBytes;

        /// <summary>
        /// The files and directories that can exist in the mount, 10,000 by default; zero means
        /// no limit. See <see cref="FileSystemNodeManager.MaxTotalEntries"/>.
        /// </summary>
        public int MaxTotalEntries { get; set; } = FileStorageQuota.DefaultMaxTotalEntries;

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris =>
        [
            FileSystemNodeManager.NamespaceUriBase + "/" + m_provider.MountName
        ];

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
#pragma warning disable CA2000 // Ownership is transferred to the server via returned node manager instance.
            return new ValueTask<IAsyncNodeManager>(
                new FileSystemNodeManager(server, configuration, m_provider)
                {
                    AllowAnonymousWrite = AllowAnonymousWrite,
                    MaxFileSize = MaxFileSize,
                    MaxTotalBytes = MaxTotalBytes,
                    MaxTotalEntries = MaxTotalEntries
                });
#pragma warning restore CA2000
        }

        private readonly IFileSystemProvider m_provider;
    }
}
