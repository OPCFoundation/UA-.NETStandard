// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.FileSystem
{
    /// <summary>
    /// Exposes an <see cref="IFileSystemProvider"/> in the server's
    /// address space using the standard OPC UA Part 5 §C / Part 20 §4
    /// <c>FileType</c> / <c>FileDirectoryType</c> companion model.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The provider is mounted as a single
    /// <c>FileDirectoryType</c> instance under the standard
    /// <c>Server.FileSystem</c> object (<c>ObjectIds.FileSystem</c>,
    /// <c>i=16314</c>) via a <c>HasComponent</c> reference. This is
    /// what <c>FileSystemClient.OpenServerFileSystem</c> on the
    /// client side expects to find.
    /// </para>
    /// <para>
    /// To mount several providers side-by-side, register one
    /// <see cref="FileSystemNodeManager"/> per provider — each owns
    /// its own namespace and adds its own <c>HasComponent</c> child
    /// under <c>i=16314</c>.
    /// </para>
    /// </remarks>
    public sealed class FileSystemNodeManager :
        AsyncCustomNodeManager, IFileSystemHost, INodeManagerCleanupParticipant
    {
        /// <summary>
        /// Base URI used to build the namespace URI of a mounted
        /// provider. The full URI is
        /// <c>{NamespaceUriBase}/{MountName}</c>.
        /// </summary>
        public const string NamespaceUriBase = "http://opcfoundation.org/UA/Server/FileSystem";

        /// <summary>
        /// Initialises a new node manager backed by
        /// <paramref name="provider"/>.
        /// </summary>
        public FileSystemNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            IFileSystemProvider provider)
            : base(server, configuration, BuildNamespaceUri(provider))
        {
            Provider = provider ?? throw new ArgumentNullException(nameof(provider));
            m_storageQuota = new FileStorageQuota(
                provider, m_logger, (server as ITimeProviderProvider)?.TimeProvider);
            SystemContext.SystemHandle = this;

            NamespaceUris = [BuildNamespaceUri(provider)];
            NamespaceIndex = base.NamespaceIndex;
        }

        /// <summary>
        /// The provider backing this node manager.
        /// </summary>
        public IFileSystemProvider Provider { get; }

        /// <summary>
        /// Gets or sets the lifecycle wait limit for subsequently opened files. Unfinished operations keep
        /// their writer reservation until the provider operation and stream cleanup have actually finished.
        /// </summary>
        public TimeSpan CloseTimeout
        {
            get => m_closeTimeout;
            set => m_closeTimeout = FileHandle.ValidateCloseTimeout(value);
        }

        /// <summary>
        /// Namespace index assigned to this provider's nodes.
        /// </summary>
        public new ushort NamespaceIndex { get; }

        /// <summary>
        /// Gets the number of files with retained handle state.
        /// </summary>
        internal int TrackedFileCount
        {
            get
            {
                lock (m_lock)
                {
                    return m_handles.Count;
                }
            }
        }

        bool IFileSystemHost.AllowCreate => true;

        bool IFileSystemHost.AllowDelete => true;

        bool IFileSystemHost.AllowMoveOrCopy => true;

        bool IFileSystemHost.UsesVirtualDirectoryBrowsing => true;

        FileStorageQuota IFileSystemHost.StorageQuota => m_storageQuota;

        void IFileSystemHost.RegisterDirectoryCursor(DirectoryCursorOwnership ownership)
        {
            lock (m_lock)
            {
                if (m_cursorAdmissionClosed || m_fileSystemDisposed)
                {
                    throw new ObjectDisposedException(nameof(FileSystemNodeManager));
                }
                m_directoryCursors.RemoveAll(static cursor => cursor.IsReleased);
                m_directoryCursors.Add(ownership);
            }
        }

        void IFileSystemHost.CompleteDirectoryCursor(DirectoryCursorOwnership ownership)
        {
            lock (m_lock)
            {
                if (ownership.IsReleased)
                {
                    m_directoryCursors.Remove(ownership);
                }
            }
        }

        void IFileSystemHost.TrackCursorCleanup(Task cleanup)
        {
            lock (m_lock)
            {
                m_cursorCleanups.RemoveAll(static pending => pending.Status == TaskStatus.RanToCompletion);
                m_cursorCleanups.Add(cleanup);
            }
        }

        /// <inheritdoc/>
        ArrayOf<NodeManagerCleanupFailure> INodeManagerCleanupParticipant.GetCleanupFailures(
            NodeManagerCleanupAccess access)
        {
            if (access is null)
            {
                throw new ArgumentNullException(nameof(access));
            }
            lock (m_lock)
            {
                if (!access.IsAuthorizedFor(this))
                {
                    throw new UnauthorizedAccessException("The cleanup discovery capability is invalid.");
                }
                var failures = new List<NodeManagerCleanupFailure>();
                foreach (DirectoryCursorOwnership cursor in m_directoryCursors)
                {
                    if (cursor.TryGetFailure(out _, out _))
                    {
                        failures.Add(new NodeManagerCleanupFailure(
                            cursor.Id, "DirectoryCursor", null, StatusCodes.BadUnexpectedError));
                    }
                }
                return [.. failures];
            }
        }

        /// <inheritdoc/>
        NodeManagerCleanupResource INodeManagerCleanupParticipant.GetCleanupResource(
            NodeManagerCleanupVerification verification)
        {
            if (verification is null)
            {
                throw new ArgumentNullException(nameof(verification));
            }
            lock (m_lock)
            {
                if (!verification.TryConsume(this, out Guid id))
                {
                    throw new InvalidOperationException("The cleanup verification capability is invalid.");
                }
                foreach (DirectoryCursorOwnership cursor in m_directoryCursors)
                {
                    if (cursor.Id == id)
                    {
                        return cursor.GetCleanupResource();
                    }
                }
                throw new InvalidOperationException("The retained directory cursor was not found.");
            }
        }

        /// <inheritdoc/>
        void INodeManagerCleanupParticipant.ConfirmCleanup(NodeManagerCleanupConfirmation confirmation)
        {
            if (confirmation is null)
            {
                throw new ArgumentNullException(nameof(confirmation));
            }
            TaskCompletionSource<bool>? changed = null;
            bool confirmed = false;
            lock (m_lock)
            {
                if (!confirmation.TryConsume(this, out Guid id))
                {
                    throw new InvalidOperationException("The cleanup confirmation capability is invalid.");
                }
                for (int index = 0; index < m_directoryCursors.Count; index++)
                {
                    DirectoryCursorOwnership cursor = m_directoryCursors[index];
                    if (cursor.Id == id && cursor.TryConfirm())
                    {
                        m_directoryCursors.RemoveAt(index);
                        changed = m_cursorFailuresChanged;
                        m_cursorFailuresChanged = null;
                        confirmed = true;
                        break;
                    }
                }
            }
            if (!confirmed)
            {
                throw new InvalidOperationException("The retained directory cursor was not found.");
            }
            changed?.TrySetResult(true);
        }

        string IFileSystemHost.CombineProviderPath(string parent, string name)
        {
            return CombineProviderPath(parent, name);
        }

        NodeId IFileSystemHost.GetParentNodeId(string providerPath)
        {
            return GetParentNodeId(providerPath);
        }

        FileHandle? IFileSystemHost.GetOrCreateHandle(NodeId nodeId, string providerPath)
        {
            return GetOrCreateHandle(nodeId, providerPath);
        }

        FileHandle? IFileSystemHost.FindHandle(string providerPath)
        {
            string identity = FileSystemDirectoryOperations.GetPathIdentity(Provider, providerPath);
            lock (m_lock)
            {
                return m_handles.TryGetValue(identity, out FileHandle? handle) ? handle : null;
            }
        }

        void IFileSystemHost.ReleaseHandle(FileHandle handle)
        {
            ReleaseHandle(handle);
        }

        void IFileSystemHost.ForgetHandle(NodeId nodeId)
        {
            ForgetHandle(nodeId);
        }

        bool IFileSystemHost.TryBeginMutation(string providerPath)
        {
            lock (m_lock)
            {
                return FileSystemDirectoryOperations.TryBeginMutation(
                    Provider, m_handles.Values, m_mutations, providerPath);
            }
        }

        void IFileSystemHost.EndMutation(string providerPath)
        {
            lock (m_lock)
            {
                FileSystemDirectoryOperations.EndMutation(
                    Provider, m_handles.Values, m_mutations, providerPath);
            }
        }

        bool IFileSystemHost.CanUserWrite(ISystemContext context)
        {
            return AllowAnonymousWrite || FileSystemDirectoryOperations.IsNonAnonymousOrInternal(context);
        }

        /// <summary>
        /// Whether anonymous sessions may modify the mounted file system
        /// (open for writing, create, delete, move or copy). Defaults to
        /// <c>false</c>: only sessions with a non-anonymous user identity may
        /// modify it. Enable only when the mount is meant to be writable by
        /// every client.
        /// </summary>
        public bool AllowAnonymousWrite { get; set; }

        /// <summary>
        /// The files one Session can keep open in this mount through <c>FileType.Open</c>,
        /// 64 by default; zero means no limit. An open beyond it fails with
        /// <see cref="StatusCodes.BadTooManyOperations"/>.
        /// </summary>
        public int MaxOpenFilesPerSession
        {
            get => m_openQuota.MaxOpenFilesPerSession;
            set => m_openQuota.MaxOpenFilesPerSession = value;
        }

        /// <summary>
        /// The files all Sessions together can keep open in this mount through
        /// <c>FileType.Open</c>, 1024 by default; zero means no limit. An open beyond it
        /// fails with <see cref="StatusCodes.BadTooManyOperations"/>.
        /// </summary>
        public int MaxOpenFiles
        {
            get => m_openQuota.MaxOpenFiles;
            set => m_openQuota.MaxOpenFiles = value;
        }

        /// <summary>
        /// The size in bytes up to which a file of this mount can grow through
        /// <c>FileType.Write</c> or be created by a copy, 256 MiB by default; zero means no
        /// limit. A call beyond it fails with <see cref="StatusCodes.BadResourceUnavailable"/>.
        /// </summary>
        public long MaxFileSize
        {
            get => m_storageQuota.MaxFileSize;
            set => m_storageQuota.MaxFileSize = value;
        }

        /// <summary>
        /// The bytes all files of this mount can hold together, 1 GiB by default; zero means no
        /// limit. A write or copy beyond it fails with
        /// <see cref="StatusCodes.BadResourceUnavailable"/>.
        /// </summary>
        public long MaxTotalBytes
        {
            get => m_storageQuota.MaxTotalBytes;
            set => m_storageQuota.MaxTotalBytes = value;
        }

        /// <summary>
        /// The files and directories that can exist in this mount at any depth, 10,000 by
        /// default; zero means no limit. A create or copy beyond it fails with
        /// <see cref="StatusCodes.BadResourceUnavailable"/>.
        /// </summary>
        public int MaxTotalEntries
        {
            get => m_storageQuota.MaxTotalEntries;
            set => m_storageQuota.MaxTotalEntries = value;
        }


        private readonly FileStorageQuota m_storageQuota;
        private readonly FileOpenQuota m_openQuota = new();

        /// <inheritdoc/>
        public override NodeId New(ISystemContext context, NodeState node)
        {
            return FileSystemNodeId.ConstructIdForComponent(node, NamespaceIndex);
        }

        /// <inheritdoc/>
        public override ValueTask CreateAddressSpaceAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            lock (m_lock)
            {
                if (!externalReferences.TryGetValue(ObjectIds.FileSystem,
                    out IList<IReference>? references))
                {
                    externalReferences[ObjectIds.FileSystem] = references = [];
                }
                NodeId rootId = FileSystemNodeId.BuildRoot(NamespaceIndex);
                references.Add(new NodeStateReference(
                    ReferenceTypeIds.HasComponent, false, rootId));
            }

            return default;
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeHandle> GetManagerHandleAsync(
            ServerSystemContext context,
            NodeId nodeId,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            lock (m_lock)
            {
                if (!IsNodeIdInNamespace(nodeId))
                {
                    return new ValueTask<NodeHandle>();
                }

                if (nodeId.IdType != IdType.String &&
                    PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
                {
                    return new ValueTask<NodeHandle>(new NodeHandle
                    {
                        NodeId = nodeId,
                        Node = node,
                        Validated = true
                    });
                }

                if (FileSystemNodeId.TryParse(nodeId, out FileSystemNodeId parsed))
                {
                    return new ValueTask<NodeHandle>(new NodeHandle
                    {
                        NodeId = nodeId,
                        Validated = false,
                        ParsedNodeId = new ParsedFileSystemNodeId(parsed)
                    });
                }

                return new ValueTask<NodeHandle>();
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Deletion closes cursor admission and waits for every previously registered cursor.
        /// A failed cursor remains retained until its cleanup is verified.
        /// </remarks>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            await WaitForCursorCleanupsAsync().ConfigureAwait(false);

            FileHandle[] handles;
            lock (m_lock)
            {
                handles = [.. m_handles.Values];
            }

            await CloseHandlesAsync(handles).ConfigureAwait(false);
            foreach (FileHandle handle in handles)
            {
                ReleaseHandle(handle);
            }

            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public override async ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            FileHandle[] handles;
            lock (m_lock)
            {
                handles = [.. m_handles.Values];
            }

            List<Task> cleanup = [];
            foreach (FileHandle handle in handles)
            {
                cleanup.Add(handle.CloseSessionAsync(sessionId).AsTask());
            }
            cleanup.Add(base.SessionClosingAsync(context, sessionId, deleteSubscriptions, cancellationToken).AsTask());
            Task all = Task.WhenAll(cleanup);
            try
            {
                await all.ConfigureAwait(false);
            }
            catch
            {
                throw all.Exception ?? new AggregateException("Session file cleanup failed.");
            }
            finally
            {
                foreach (FileHandle handle in handles)
                {
                    ReleaseHandle(handle);
                }
            }
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                FileHandle[] handles;
                lock (m_lock)
                {
                    m_fileSystemDisposed = true;
                    handles = [.. m_handles.Values];
                }

                foreach (FileHandle handle in handles)
                {
                    _ = handle.RequestShutdown();
                }
            }
            base.Dispose(disposing);
        }

        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            Task cleanup = base.DisposeAsync().AsTask();
            if (!await FileHandle.CompletesWithinAsync(cleanup, CloseTimeout).ConfigureAwait(false) &&
                !cleanup.IsCompleted)
            {
                throw new NodeManagerCleanupDeferredException(cleanup);
            }
            await cleanup.ConfigureAwait(false);
        }

        /// <inheritdoc/>
        protected override async ValueTask DisposeAsyncCore()
        {
            await WaitForCursorCleanupsAsync(waitForConfirmation: true).ConfigureAwait(false);
            FileHandle[] handles;
            lock (m_lock)
            {
                handles = [.. m_handles.Values];
            }
            try
            {
                await CloseHandlesAsync(handles, waitUntilFinished: true).ConfigureAwait(false);
            }
            finally
            {
                await base.DisposeAsyncCore().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Closes cursor admission and waits for registered cursors and recorded cleanup tasks.
        /// </summary>
        /// <param name="waitForConfirmation">Whether unresolved failures keep disposal pending.</param>
        /// <exception cref="AggregateException">
        /// No cleanup task remains pending and a registered cleanup failed, was canceled or retains a cursor failure.
        /// </exception>
        private async ValueTask WaitForCursorCleanupsAsync(bool waitForConfirmation = false)
        {
            while (true)
            {
                Task[] pending;
                var failures = new List<Exception>();
                int retainedCursorFailures = 0;
                lock (m_lock)
                {
                    m_cursorAdmissionClosed = true;
                    m_cursorCleanups.RemoveAll(static cleanup => cleanup.Status == TaskStatus.RanToCompletion);
                    m_directoryCursors.RemoveAll(static cursor => cursor.IsReleased);
                    var active = new List<Task>();
                    foreach (Task cleanup in m_cursorCleanups)
                    {
                        if (cleanup.IsFaulted)
                        {
                            failures.Add(cleanup.Exception!);
                        }
                        else if (cleanup.IsCanceled)
                        {
                            failures.Add(new TaskCanceledException(cleanup));
                        }
                        else
                        {
                            active.Add(cleanup);
                        }
                    }
                    foreach (DirectoryCursorOwnership cursor in m_directoryCursors)
                    {
                        if (cursor.TryGetFailure(out _, out Exception? failure) && failure is not null)
                        {
                            failures.Add(failure);
                            retainedCursorFailures++;
                        }
                        else
                        {
                            active.Add(cursor.Completion);
                        }
                    }
                    if (active.Count == 0 && retainedCursorFailures != 0 && waitForConfirmation)
                    {
                        active.Add((m_cursorFailuresChanged ??= new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously)).Task);
                    }
                    pending = [.. active];
                }
                if (pending.Length == 0)
                {
                    if (failures.Count != 0)
                    {
                        throw new AggregateException("Directory cursor cleanup failed.", failures);
                    }
                    return;
                }
                await Task.WhenAny(pending).ConfigureAwait(false);
            }
        }

        private static async ValueTask CloseHandlesAsync(FileHandle[] handles, bool waitUntilFinished = false)
        {
            List<Task> cleanup = [];
            foreach (FileHandle handle in handles)
            {
                if (waitUntilFinished)
                {
                    cleanup.Add(handle.RequestShutdown());
                }
                else
                {
                    cleanup.Add(handle.DisposeAsync().AsTask());
                }
            }
            Task all = Task.WhenAll(cleanup);
            try
            {
                await all.ConfigureAwait(false);
            }
            catch
            {
                throw all.Exception ?? new AggregateException("File cleanup failed.");
            }
        }

        private bool IsSessionTerminated(NodeId sessionId)
        {
            ISessionManager? sessions = Server.SessionManager;
            if (sessions == null)
            {
                return false;
            }
            foreach (ISession session in sessions.GetSessions())
            {
                if (session.Id == sessionId)
                {
                    return SessionTermination.IsClosingOrClaimed(session) || session.HasExpired;
                }
            }
            return false;
        }

        /// <summary>Bounds lifecycle waiting without shortening provider operation ownership.</summary>
        private TimeSpan m_closeTimeout = TimeSpan.FromSeconds(10);

        /// <inheritdoc/>
        protected override async ValueTask<NodeState> ValidateNodeAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            if (handle == null)
            {
                return null!;
            }
            if (handle.Validated)
            {
                return handle.Node;
            }

            NodeState? target = null;
            if (cache != null && cache.TryGetValue(handle.NodeId, out target))
            {
                if (target == null)
                {
                    return null!;
                }
                handle.Node = target;
                handle.Validated = true;
                return target;
            }

            try
            {
                if (handle.ParsedNodeId is not ParsedFileSystemNodeId parsed)
                {
                    return null!;
                }

                if (!TryNormalizeProviderPath(
                    parsed.Value.ProviderPath, Path.DirectorySeparatorChar == '\\', out string providerPath))
                {
                    return null!;
                }

                FileSystemEntry? entry = await Provider
                    .GetEntryAsync(providerPath, cancellationToken)
                    .ConfigureAwait(false);
                // The NodeId kind must match the provider entry: a file NodeId for a
                // directory (or the reverse) does not name an existing node.
                if (parsed.Value.RootType != FileSystemNodeId.Root &&
                    (entry == null || entry.Value.IsDirectory != (parsed.Value.RootType == FileSystemNodeId.Directory)))
                {
                    return null!;
                }

                NodeState? root = parsed.Value.RootType switch
                {
                    FileSystemNodeId.Root => new DirectoryObjectState(
                        context,
                        FileSystemNodeId.BuildRoot(NamespaceIndex),
                        string.Empty,
                        Provider.MountName,
                        isRoot: true),
                    FileSystemNodeId.Directory => new DirectoryObjectState(
                        context,
                        FileSystemNodeId.BuildDirectory(providerPath, NamespaceIndex),
                        providerPath,
                        entry!.Value.Name,
                        isRoot: false),
                    FileSystemNodeId.File => new FileObjectState(
                        context,
                        FileSystemNodeId.BuildFile(providerPath, NamespaceIndex),
                        providerPath,
                        entry!.Value.Name),
                    _ => null
                };
                if (root == null)
                {
                    return null!;
                }

                if (string.IsNullOrEmpty(parsed.Value.ComponentPath))
                {
                    handle.Validated = true;
                    handle.Node = target = root;
                    return target;
                }

                NodeState? component = root.FindChildBySymbolicName(
                    context, parsed.Value.ComponentPath!);
                if (component == null)
                {
                    return null!;
                }
                handle.Validated = true;
                handle.Node = target = component;
                return target;
            }
            catch (Exception ex) when (
                ex is IOException or
                UnauthorizedAccessException or
                ArgumentException or
                NotSupportedException or
                PathTooLongException)
            {
                return null!;
            }
            finally
            {
                cache?.Add(handle.NodeId, target!);
            }
        }

        /// <summary>
        /// Returns the NodeId of the parent directory of the supplied
        /// provider path, or <see cref="NodeId.Null"/> when the path
        /// is at the root.
        /// </summary>
        internal NodeId GetParentNodeId(string providerPath)
        {
            if (string.IsNullOrEmpty(providerPath))
            {
                return NodeId.Null;
            }
            int slash = providerPath.LastIndexOf('/', StringComparison.Ordinal);
            string parent = slash < 0 ? string.Empty : providerPath[..slash];
            return string.IsNullOrEmpty(parent)
                ? FileSystemNodeId.BuildRoot(NamespaceIndex)
                : FileSystemNodeId.BuildDirectory(parent, NamespaceIndex);
        }

        internal static bool TryGetSessionId(
            ISystemContext context,
            out NodeId sessionId,
            out ServiceResult result)
        {
            if (context is ISessionSystemContext sessionContext &&
                sessionContext.SessionId is { IsNull: false } validSessionId)
            {
                sessionId = validSessionId;
                result = ServiceResult.Good;
                return true;
            }

            sessionId = NodeId.Null;
            result = ServiceResult.Create(
                StatusCodes.BadSessionIdInvalid,
                "A valid Session is required for file-handle operations.");
            return false;
        }

        /// <summary>
        /// Combines a parent provider path with a child name, taking
        /// care of empty parents and trailing slashes.
        /// </summary>
        internal string CombineProviderPath(string parent, string name)
        {
            if (string.IsNullOrEmpty(parent))
            {
                return name;
            }
            return parent.TrimEnd('/') + "/" + name;
        }

        /// <summary>
        /// Looks up or creates the file handle for the given file
        /// NodeId. Returns <c>null</c> if the NodeId is not a file
        /// NodeId in this provider's namespace.
        /// </summary>
        internal FileHandle? GetOrCreateHandle(NodeId nodeId, string providerPath)
        {
            if (nodeId.NamespaceIndex != NamespaceIndex)
            {
                return null;
            }
            string identity = FileSystemDirectoryOperations.GetPathIdentity(Provider, providerPath);
            lock (m_lock)
            {
                if (m_fileSystemDisposed)
                {
                    return null;
                }
                if (m_handles.TryGetValue(identity, out FileHandle? handle))
                {
                    return handle;
                }
                handle = new FileHandle(Provider, providerPath, IsSessionTerminated)
                {
                    CloseTimeout = CloseTimeout,
                    OpenQuota = m_openQuota,
                    StorageQuota = m_storageQuota
                };
                FileSystemDirectoryOperations.BlockForRunningMutations(Provider, m_mutations, handle);
                m_handles.Add(identity, handle);
                return handle;
            }
        }

        private void ReleaseHandle(FileHandle handle)
        {
            string identity = FileSystemDirectoryOperations.GetPathIdentity(Provider, handle.ProviderPath);
            lock (m_lock)
            {
                if (m_handles.TryGetValue(identity, out FileHandle? current) &&
                    ReferenceEquals(current, handle) &&
                    handle.TryRetire())
                {
                    m_handles.Remove(identity);
                }
            }
        }

        /// <summary>
        /// Drops and disposes the file handle associated with
        /// <paramref name="nodeId"/>. Called after delete / move so
        /// stale handles don't leak.
        /// </summary>
        internal void ForgetHandle(NodeId nodeId)
        {
            if (nodeId.NamespaceIndex != NamespaceIndex ||
                !FileSystemNodeId.TryParse(nodeId, out FileSystemNodeId parsed))
            {
                return;
            }
            string identity = FileSystemDirectoryOperations.GetPathIdentity(Provider, parsed.ProviderPath);
            FileHandle? retired;
            lock (m_lock)
            {
                if (m_handles.TryGetValue(identity, out retired))
                {
                    m_handles.Remove(identity);
                }
            }
            retired?.Dispose();
        }

        NodeId IFileSystemHost.BuildDirectoryNodeId(string providerPath)
        {
            return string.IsNullOrEmpty(providerPath)
                ? FileSystemNodeId.BuildRoot(NamespaceIndex)
                : FileSystemNodeId.BuildDirectory(providerPath, NamespaceIndex);
        }

        NodeId IFileSystemHost.BuildFileNodeId(string providerPath)
        {
            return FileSystemNodeId.BuildFile(providerPath, NamespaceIndex);
        }

        /// <inheritdoc/>
        ValueTask IFileSystemHost.ApplyMutationAsync(
            FileSystemMutationKind kind,
            string path,
            string targetPath,
            NodeId sourceNodeId,
            CancellationToken cancellationToken)
        {
            return FileSystemDirectoryOperations.ApplyProviderMutationAsync(
                this, kind, path, targetPath, sourceNodeId, cancellationToken);
        }

        /// <inheritdoc/>
        bool IFileSystemHost.TryGetProviderPath(
            NodeId nodeId,
            out string providerPath,
            out bool isDirectory,
            out bool isRoot)
        {
            if (nodeId.NamespaceIndex != NamespaceIndex ||
                !FileSystemNodeId.TryParse(nodeId, out FileSystemNodeId parsed) ||
                parsed.ComponentPath != null ||
                !TryNormalizeProviderPath(parsed.ProviderPath, Path.DirectorySeparatorChar == '\\', out providerPath) ||
                (parsed.RootType == FileSystemNodeId.Root && !string.IsNullOrEmpty(providerPath)))
            {
                providerPath = string.Empty;
                isDirectory = false;
                isRoot = false;
                return false;
            }

            isDirectory = parsed.RootType != FileSystemNodeId.File;
            isRoot = string.IsNullOrEmpty(providerPath);
            return true;
        }

        /// <summary>
        /// Normalizes root spellings and rejects provider paths with ambiguous or traversal segments.
        /// </summary>
        internal static bool TryNormalizeProviderPath(string path, bool windowsPaths, out string providerPath)
        {
            providerPath = string.Empty;
            if ((windowsPaths ? path.Trim(s_pathSeparators) : path.Trim('/')).Length == 0)
            {
                return true;
            }
            if (windowsPaths && path.AsSpan().IndexOfAny('\\', ':') >= 0)
            {
                return false;
            }
            foreach (string segment in path.Split('/'))
            {
                if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..")
                {
                    return false;
                }
            }
            providerPath = path;
            return true;
        }

        private static string BuildNamespaceUri(IFileSystemProvider provider)
        {
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
            if (string.IsNullOrEmpty(provider.MountName))
            {
                throw new ArgumentException(
                    "Provider MountName must be non-empty.",
                    nameof(provider));
            }
            return NamespaceUriBase + "/" + provider.MountName;
        }

        private readonly Dictionary<string, FileHandle> m_handles = new(StringComparer.Ordinal);

        /// <summary>
        /// Path identities of the Delete and Move mutations currently running; guarded by m_lock.
        /// </summary>
        private readonly List<string> m_mutations = [];
        private readonly List<DirectoryCursorOwnership> m_directoryCursors = [];
        private readonly List<Task> m_cursorCleanups = [];
        private readonly Lock m_lock = new();
        private TaskCompletionSource<bool>? m_cursorFailuresChanged;
        private bool m_cursorAdmissionClosed;
        private bool m_fileSystemDisposed;

        /// <summary>
        /// Identifies separator-only spellings of the mounted root.
        /// </summary>
        private static readonly char[] s_pathSeparators = ['/', '\\'];

        /// <summary>
        /// Boxes a <see cref="FileSystemNodeId"/> for storage in
        /// <see cref="NodeHandle.ParsedNodeId"/> (which expects a
        /// reference type).
        /// </summary>
        private sealed class ParsedFileSystemNodeId
        {
            public ParsedFileSystemNodeId(FileSystemNodeId value)
            {
                Value = value;
            }

            public FileSystemNodeId Value { get; }
        }
    }
}
