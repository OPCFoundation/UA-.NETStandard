// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client.FileSystem
{
    /// <summary>
    /// Strongly-typed handle to a single OPC UA <c>FileType</c>
    /// instance. Mirrors <see cref="FileInfo"/>.
    /// </summary>
    /// <remarks>
    /// File metadata properties (<see cref="Size"/>,
    /// <see cref="Writable"/>, <see cref="MimeType"/>, …) are populated
    /// lazily by <see cref="RefreshAsync"/>; before the first call they
    /// return their default values. The property
    /// <see cref="Writable"/> / <see cref="UserWritable"/> are advisory
    /// only (TOCTOU-prone): rely on the server's
    /// <see cref="OpenAsync(UaFileMode, CancellationToken)"/> response
    /// to determine whether write access is actually granted.
    /// </remarks>
    public sealed class UaFileInfo : UaFileSystemInfo
    {
        /// <summary>
        /// Creates a handle to the <c>FileType</c> instance with the given
        /// NodeId inside a known directory, for a file that is already known
        /// by its NodeId rather than by a path below the
        /// <see cref="FileSystemClient"/> root.
        /// </summary>
        /// <remarks>
        /// The file belongs to the <see cref="UaFileSystemInfo.Owner"/> of
        /// <paramref name="parent"/>, and its path is the path of
        /// <paramref name="parent"/> followed by
        /// <paramref name="browseName"/>. Every operation, including
        /// <see cref="UaFileSystemInfo.DeleteAsync(CancellationToken)"/>,
        /// moving and copying, is available.
        /// </remarks>
        /// <param name="parent">The directory that contains the file.</param>
        /// <param name="nodeId">The NodeId of the <c>FileType</c> instance.</param>
        /// <param name="browseName">The BrowseName of the file.</param>
        /// <exception cref="ArgumentNullException"><paramref name="parent"/>
        /// or <paramref name="nodeId"/> is null.</exception>
        public UaFileInfo(
            UaDirectoryInfo parent,
            NodeId nodeId,
            QualifiedName browseName)
            : this(
                (parent ?? throw new ArgumentNullException(nameof(parent))).Owner,
                parent,
                nodeId,
                browseName,
                FileSystemClient.AppendSegment(parent.Segments, browseName))
        {
        }

        /// <summary>
        /// Creates a handle to a detached <c>FileType</c> instance: a file
        /// that is known only by its NodeId, for example from a reference
        /// or a method result, and whose containing directory is not known.
        /// </summary>
        /// <remarks>
        /// A detached file can be refreshed, opened, read and written. It
        /// cannot be deleted, moved or copied, because these operations
        /// are methods of the containing <c>FileDirectoryType</c>; they
        /// throw <see cref="InvalidOperationException"/>. Its
        /// <see cref="UaFileSystemInfo.Parent"/> is <c>null</c>, and its
        /// <see cref="UaFileSystemInfo.Segments"/> contain only
        /// <paramref name="browseName"/> because its location below the
        /// root of <paramref name="owner"/> is not known. Use
        /// <see cref="UaFileInfo(UaDirectoryInfo, NodeId, QualifiedName)"/>
        /// when the directory is known.
        /// </remarks>
        /// <param name="owner">The file system client whose session is used.</param>
        /// <param name="nodeId">The NodeId of the <c>FileType</c> instance.</param>
        /// <param name="browseName">The BrowseName of the file.</param>
        /// <exception cref="ArgumentNullException"><paramref name="owner"/>
        /// or <paramref name="nodeId"/> is null.</exception>
        public UaFileInfo(
            FileSystemClient owner,
            NodeId nodeId,
            QualifiedName browseName)
            : this(owner, parent: null, nodeId, browseName, [browseName])
        {
            IsDetached = true;
        }

        internal UaFileInfo(
            FileSystemClient owner,
            UaDirectoryInfo? parent,
            NodeId nodeId,
            QualifiedName browseName,
            IReadOnlyList<QualifiedName> segments)
            : base(owner, parent, nodeId, browseName, segments)
        {
            Proxy = new FileTypeClient(
                owner.Session,
                nodeId,
                owner.Session.MessageContext.Telemetry);
        }

        /// <inheritdoc/>
        public override bool IsDirectory => false;

        /// <summary>
        /// <c>true</c> when the file was created for a known NodeId
        /// without its containing directory; see
        /// <see cref="UaFileInfo(FileSystemClient, NodeId, QualifiedName)"/>.
        /// Deleting, moving and copying a detached file throw
        /// <see cref="InvalidOperationException"/>.
        /// </summary>
        public bool IsDetached { get; }

        /// <summary>The cached <c>Size</c> property in bytes.</summary>
        public ulong Size { get; private set; }

        /// <summary>The cached <c>Writable</c> property (advisory).</summary>
        public bool Writable { get; private set; }

        /// <summary>The cached <c>UserWritable</c> property (advisory).</summary>
        public bool UserWritable { get; private set; }

        /// <summary>The cached <c>OpenCount</c> property.</summary>
        public ushort OpenCount { get; private set; }

        /// <summary>The cached <c>MimeType</c> property; <c>null</c>
        /// when the server does not expose it.</summary>
        public string? MimeType { get; private set; }

        /// <summary>The cached <c>MaxByteStringLength</c> property;
        /// <c>null</c> when the server does not expose it.</summary>
        public uint? MaxByteStringLength { get; private set; }

        /// <summary>The cached <c>LastModifiedTime</c> property;
        /// <c>null</c> when the server does not expose it.</summary>
        public DateTime? LastModifiedTime { get; private set; }

        /// <summary>
        /// The underlying <see cref="FileTypeClient"/> proxy.
        /// Exposed so advanced callers can reach the raw method
        /// wrappers when the high-level API does not suffice.
        /// </summary>
        public FileTypeClient Proxy { get; }

        /// <inheritdoc/>
        public override async ValueTask RefreshAsync(CancellationToken ct = default)
        {
            FileMetadata metadata = await Owner
                .ReadFileMetadataAsync(NodeId, FullPath, ct)
                .ConfigureAwait(false);

            Size = metadata.Size ?? 0UL;
            Writable = metadata.Writable ?? false;
            UserWritable = metadata.UserWritable ?? false;
            OpenCount = metadata.OpenCount ?? 0;
            MimeType = metadata.MimeType;
            MaxByteStringLength = metadata.MaxByteStringLength;
            LastModifiedTime = metadata.LastModifiedTime;
        }

        /// <summary>
        /// Opens this file with the supplied <paramref name="mode"/>.
        /// </summary>
        /// <param name="mode">The combined open-mode flags.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>A <see cref="UaFileStream"/> wrapping the server
        /// handle.</returns>
        /// <exception cref="ArgumentException"><paramref name="mode"/></exception>
        public async ValueTask<UaFileStream> OpenAsync(
            UaFileMode mode,
            CancellationToken ct = default)
        {
            if (mode == 0)
            {
                throw new ArgumentException(
                    "UaFileMode must include at least one of Read or Write.",
                    nameof(mode));
            }

            bool opened = false;
            try
            {
                ISession session = Owner.Session is IActiveSessionSource active
                    ? active.Current ?? throw new ServiceResultException(StatusCodes.BadInvalidState)
                    : Owner.Session;
                return await SessionRequestContext.WithHandleOwnerAsync<UaFileStream>(session, async owner =>
                {
                    ValidateActiveSession(session);
                    uint handle = await Proxy.OpenOwnedAsync(
                        owner, (byte)mode, default, default, allowAdditionalOutputs: false, ct).ConfigureAwait(false);
                    opened = true;
                    return await InitializeStreamAsync(owner, session, handle, mode, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (!opened)
            {
                throw FileSystemErrors.Translate(ex, FullPath, targetIsDirectory: false);
            }
        }

        /// <summary>
        /// Equivalent to <see cref="OpenAsync"/> with
        /// <see cref="UaFileMode.Read"/>.
        /// </summary>
        public ValueTask<UaFileStream> OpenReadAsync(CancellationToken ct = default)
        {
            return OpenAsync(UaFileMode.Read, ct);
        }

        /// <summary>
        /// Equivalent to <see cref="OpenAsync"/> with
        /// <see cref="UaFileMode.Write"/> | <see cref="UaFileMode.EraseExisting"/>
        /// (truncates).
        /// </summary>
        public ValueTask<UaFileStream> OpenWriteAsync(CancellationToken ct = default)
        {
            return OpenAsync(UaFileMode.Write | UaFileMode.EraseExisting, ct);
        }

        /// <summary>
        /// Equivalent to <see cref="OpenAsync"/> with
        /// <see cref="UaFileMode.Write"/> | <see cref="UaFileMode.Append"/>.
        /// </summary>
        public ValueTask<UaFileStream> OpenAppendAsync(CancellationToken ct = default)
        {
            return OpenAsync(UaFileMode.Write | UaFileMode.Append, ct);
        }

        /// <summary>
        /// Reads the entire file contents into memory. Throws when the
        /// file size exceeds
        /// <see cref="FileSystemClientOptions.MaxBufferedReadSize"/>.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask<byte[]> ReadAllBytesAsync(CancellationToken ct = default)
        {
            UaFileStream stream = await OpenReadAsync(ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                long length = stream.Length;
                if (length > Owner.Options.MaxBufferedReadSize)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "File '{0}' size ({1}) exceeds MaxBufferedReadSize ({2}).",
                        FullPath,
                        length,
                        Owner.Options.MaxBufferedReadSize);
                }

                using var ms = new MemoryStream(length > 0 ? (int)length : 0);
                int rentSize = length > 0
                    ? (int)Math.Min(length, Owner.Options.ChunkSize)
                    : Owner.Options.ChunkSize;
                byte[] rented = ArrayPool<byte>.Shared.Rent(rentSize);
                try
                {
                    while (true)
                    {
#if NET
                        int read = await stream.ReadAsync(rented.AsMemory(), ct)
                            .ConfigureAwait(false);
#else
                        int read = await stream.ReadAsync(rented, 0, rented.Length, ct)
                            .ConfigureAwait(false);
#endif
                        if (read == 0)
                        {
                            break;
                        }
                        ms.Write(rented, 0, read);
                        if (ms.Length > Owner.Options.MaxBufferedReadSize)
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadEncodingLimitsExceeded,
                                "File '{0}' size exceeds MaxBufferedReadSize ({1}).",
                                FullPath,
                                Owner.Options.MaxBufferedReadSize);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Reads the entire file contents and decodes it as text using
        /// the supplied <paramref name="encoding"/> (UTF-8 by default).
        /// </summary>
        public async ValueTask<string> ReadAllTextAsync(
            Encoding? encoding = null,
            CancellationToken ct = default)
        {
            byte[] bytes = await ReadAllBytesAsync(ct).ConfigureAwait(false);
            return (encoding ?? Encoding.UTF8).GetString(bytes);
        }

        /// <summary>
        /// Truncates the file and writes <paramref name="bytes"/> as
        /// the new contents.
        /// </summary>
        public async ValueTask WriteAllBytesAsync(
            ReadOnlyMemory<byte> bytes,
            CancellationToken ct = default)
        {
            UaFileStream stream = await OpenWriteAsync(ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                if (!bytes.IsEmpty)
                {
#if NET
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
#else
                    byte[] buffer = bytes.ToArray();
                    await stream.WriteAsync(buffer, 0, buffer.Length, ct)
                        .ConfigureAwait(false);
#endif
                }
            }
        }

        /// <summary>
        /// Truncates the file and writes <paramref name="contents"/>
        /// using the supplied <paramref name="encoding"/> (UTF-8 by
        /// default).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="contents"/> is <c>null</c>.</exception>
        public ValueTask WriteAllTextAsync(
            string contents,
            Encoding? encoding = null,
            CancellationToken ct = default)
        {
            if (contents == null)
            {
                throw new ArgumentNullException(nameof(contents));
            }
            byte[] bytes = (encoding ?? Encoding.UTF8).GetBytes(contents);
            return WriteAllBytesAsync(bytes, ct);
        }

        private async ValueTask<UaFileStream> InitializeStreamAsync(
            CallOwner owner, ISession session, uint handle, UaFileMode mode, CancellationToken ct)
        {
            var file = new FileTypeClient(owner.Client, NodeId, Proxy.Telemetry)
            {
                ValidateOwner = owner.IsCurrent
            };
            try
            {
                long initialPosition = 0;
                long initialLength = (long)Size;
                if ((mode & UaFileMode.Append) != 0)
                {
                    ulong serverPos = await file.GetPositionAsync(handle, ct).ConfigureAwait(false);
                    initialPosition = checked((long)serverPos);
                    initialLength = Math.Max(initialLength, initialPosition);
                }
                else if ((mode & UaFileMode.EraseExisting) != 0)
                {
                    initialLength = 0;
                }

                int chunk = Owner.Options.ChunkSize;
                if (MaxByteStringLength is uint cap && cap > 0 && cap < int.MaxValue)
                {
                    chunk = Math.Min(chunk, (int)cap);
                }

                owner.Validate();
                ValidateActiveSession(session);
                // The borrowed client expires when initialization returns. The stream needs the live session.
                FileTypeClient streamProxy = ReferenceEquals(session, Proxy.Session)
                    ? Proxy : new FileTypeClient(session, NodeId, Proxy.Telemetry);
                return new UaFileStream(streamProxy, handle, mode, initialLength, initialPosition, chunk);
            }
            catch (Exception ex)
            {
                if (ex is IReceivedCallFailure failure)
                {
                    await FileTypeStreamExtensions.CloseUndeliveredHandleAsync(
                        owner, NodeId, handle, failure, ct: CancellationToken.None)
                        .ConfigureAwait(false);
                }
                else
                {
                    await file.CloseAfterFailureAsync(handle).ConfigureAwait(false);
                }
                throw;
            }
        }

        private void ValidateActiveSession(ISession session)
        {
            if (Owner.Session is IActiveSessionSource active && !ReferenceEquals(active.Current, session))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState);
            }
        }
    }
}
