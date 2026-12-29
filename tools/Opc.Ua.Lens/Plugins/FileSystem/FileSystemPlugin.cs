// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Client.FileSystem;
using UaLens.ViewModels;
using UaLens.Views;

namespace UaLens.Plugins.FileSystem
{
    /// <summary>
    /// Three-way toggle that picks which node classes the
    /// <see cref="BrowsePickerDialog"/> behind "Pick root…" will accept.
    /// </summary>
    internal sealed record FileSystemRootFilter(bool AllowFileSystem, bool AllowDirectory, bool AllowFile)
    {
        /// <summary>
        /// Defaults: accept the standard <c>Server.FileSystem</c> plus any FileSystem-typed object.
        /// </summary>
        public static FileSystemRootFilter Default { get; } = new(true, true, false);

        /// <summary>
        /// Returns true if at least one node class is allowed.
        /// </summary>
        public bool AcceptsAnything => AllowFileSystem || AllowDirectory || AllowFile;
    }

    /// <summary>
    /// Windows-Explorer-style FileSystem tab. The left pane shows a tree of
    /// every <c>FileDirectoryType</c> / <c>FileSystem</c> root discovered on
    /// the connected server (auto-discovers <c>Server.FileSystem</c>; users
    /// add more with the "Pick root…" button). The right pane lists the
    /// currently selected directory's children in a flat ListBox.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built on the <see cref="FileSystemClient"/> SDK that landed in
    /// <c>Libraries/Opc.Ua.Client/FileSystem</c>. One client is created per
    /// added root; the tab disposes none of them explicitly because
    /// <see cref="FileSystemClient"/> has no IDisposable surface — all
    /// session-bound state is owned by the underlying <see cref="ISession"/>.
    /// </para>
    /// <para>
    /// Toolbar commands: PickRoot, Filter, AddFile, ExportFile, NewFolder,
    /// Rename, Delete, Refresh. Drag-and-drop and context-menu wiring lives
    /// in <see cref="FileSystemView"/>; this view-model exposes the same
    /// operations as public methods (<see cref="ImportFilesAsync"/>,
    /// <see cref="ExportFileAsync"/>, etc.) so the view can call them
    /// directly from drop handlers without dispatching through a command.
    /// </para>
    /// </remarks>
    internal sealed partial class FileSystemPlugin : ObservableObject, IPlugin
    {
        private static int s_nextNumber;

        private readonly PluginHost m_host;
        private readonly ILogger m_log;
        private FileSystemView? m_view;
        private FileSystemRootFilter m_filter = FileSystemRootFilter.Default;
        private bool m_disposed;
        private ISession? m_attachedSession;
        private readonly HashSet<NodeId> m_attachedRoots = new();

        [ObservableProperty]
        private string m_title;

        [ObservableProperty]
        private bool m_isRenaming;

        [ObservableProperty]
        private FsNode? m_selectedNode;

        [ObservableProperty]
        private string m_status = "● 0 roots";

        /// <summary>
        /// Tree-bound root rows; one per <see cref="FileSystemClient"/> attached to the tab.
        /// </summary>
        public ObservableCollection<FsNode> Roots { get; } = new();

        /// <summary>
        /// Right-pane "details" list: snapshot of the selected directory's
        /// immediate children. Updated whenever <see cref="SelectedNode"/>
        /// changes or its <c>Children</c> collection mutates.
        /// </summary>
        public ObservableCollection<FsNode> SelectedChildren { get; } = new();

        public FileSystemPlugin(PluginHost host)
        {
            m_host = host ?? throw new ArgumentNullException(nameof(host));
            m_log = host.Log;
            int n = Interlocked.Increment(ref s_nextNumber);
            m_title = $"File System {n}";

            // Roots are session-bound and are attached in OnConnectionStateChangedAsync,
            // which the workspace delivers on open and on every connection transition.
            // The document owns no fire-and-forget work in its constructor.
        }

        public PluginKind Kind => PluginKind.FileSystem;

        Control? IPlugin.View => m_view ??= new FileSystemView { DataContext = this };
        Control? IPlugin.HeaderToolbar => null;

        public bool SupportsDuplicate => true;

        public void OnActivated() { }
        public void OnDeactivated() { }

        /// <summary>
        /// Attaches the session-bound roots on connect and drops them on disconnect.
        /// The workspace awaits this on open and on every transition, and cancels it on
        /// disconnect or close. On connect the standard <c>Server.FileSystem</c> root is
        /// attached when the tree is empty, then any roots restored from a saved
        /// workspace are re-attached. On disconnect every root is dropped because the
        /// <see cref="FileSystemClient"/> handles hang off the dead session.
        /// </summary>
        public Task OnConnectionStateChangedAsync(CancellationToken cancellationToken)
        {
            return AttachConfiguredRootsAsync(m_host.Connection.CurrentSession, cancellationToken);
        }

        internal async Task AttachConfiguredRootsAsync(ISession? session, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (m_disposed)
            {
                return;
            }
            if (!ReferenceEquals(session, m_attachedSession))
            {
                Roots.Clear();
                m_attachedRoots.Clear();
                SelectedNode = null;
                m_attachedSession = session;
            }
            if (session is not null)
            {
                if (Roots.Count == 0)
                {
                    TryAttachServerFileSystem(session);
                }
                await AttachSavedRootsAsync(session, cancellationToken).ConfigureAwait(true);
            }
            else
            {
                Roots.Clear();
                SelectedNode = null;
                UpdateStatus();
            }
        }

        /// <summary>
        /// Re-attaches the roots restored from a saved workspace against a live session.
        /// Each root is attached at most once per session. Failed attachments retain
        /// their configuration and can be retried on the next notification.
        /// </summary>
        private async Task AttachSavedRootsAsync(ISession session, CancellationToken cancellationToken)
        {
            if (m_userRoots.Count == 0)
            {
                return;
            }
            var specs = new List<FileSystemState.RootSpec>(m_userRoots);
            foreach (FileSystemState.RootSpec spec in specs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(spec.NodeId) ||
                    !NodeId.TryParse(spec.NodeId, out NodeId rootId) ||
                    rootId.IsNull)
                {
                    continue;
                }
                await AttachRootAsync(session, rootId, spec.DisplayName, cancellationToken).ConfigureAwait(true);
            }
        }

        public IReadOnlyList<MenuItem> ContributeMenuItems()
        {
            var pickRoot = new MenuItem { Header = "_Pick Root\u2026" };
            var filter = new MenuItem { Header = "_Settings\u2026" };
            var refresh = new MenuItem { Header = "_Refresh" };
            var addFile = new MenuItem { Header = "_Add File\u2026" };
            var exportFile = new MenuItem { Header = "_Export File\u2026" };
            var newFolder = new MenuItem { Header = "_New Folder\u2026" };
            var rename = new MenuItem { Header = "Re_name\u2026" };
            var delete = new MenuItem { Header = "_Delete" };

            pickRoot.Click += async (_, _) => await PickRootAsync().ConfigureAwait(true);
            filter.Click += async (_, _) => await EditFilterAsync().ConfigureAwait(true);
            refresh.Click += async (_, _) => await RefreshAsync().ConfigureAwait(true);
            addFile.Click += async (_, _) => await AddFileAsync().ConfigureAwait(true);
            exportFile.Click += async (_, _) => await ExportFileAsync().ConfigureAwait(true);
            newFolder.Click += async (_, _) => await NewFolderAsync().ConfigureAwait(true);
            rename.Click += async (_, _) => await RenameAsync().ConfigureAwait(true);
            delete.Click += async (_, _) => await DeleteAsync().ConfigureAwait(true);

            return [pickRoot, filter, refresh, addFile, exportFile, newFolder, rename, delete];
        }

        public ValueTask DisposeAsync()
        {
            m_disposed = true;
            m_attachedSession = null;
            m_attachedRoots.Clear();
            Roots.Clear();
            SelectedNode = null;
            // FileSystemClient has no IDisposable surface — session-bound
            // state is owned by the underlying ISession. Nothing to clean.
            return ValueTask.CompletedTask;
        }

        partial void OnSelectedNodeChanged(FsNode? value)
        {
            RebuildSelectedChildren();
            UpdateStatus();
        }

        /// <summary>
        /// Opens <see cref="BrowsePickerDialog"/> filtered to FileSystem / Directory / File types.
        /// </summary>
        [RelayCommand]
        public async Task PickRootAsync()
        {
            if (m_host.Connection.CurrentSession is not { } session)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            // Root the picker at Server.FileSystem (i=16314) — the canonical
            // Part 20 entry point. Browsing from ObjectsFolder doesn't work
            // because i=16314 has no inverse HasComponent reference back to
            // Server in the standard NodeSet, so a BFS from ObjectsFolder
            // never reaches the file system content. Starting at i=16314
            // makes Flatten… actually return directories and files.
            var picker = new BrowsePickerDialog(new BrowsePickerDialog.Options(
                Session: session,
                Root: ObjectIds.FileSystem,
                Title: "Pick FileSystem root",
                AcceptedClasses: NodeClass.Object,
                AcceptPredicate: (id, cls) => MatchesFilterAsync(session, id, cls),
                Header: BuildFilterHeader(m_filter)));
            NodeId? pickedId = owner is null
                ? await picker.ShowDialog<NodeId?>(new Window()).ConfigureAwait(true)
                : await picker.ShowDialog<NodeId?>(owner).ConfigureAwait(true);
            if (!pickedId.HasValue || pickedId.Value.IsNull)
            {
                return;
            }
            TrackUserRoot(pickedId.Value.ToString(), picker.PickedDisplay);
            await AttachRootAsync(session, pickedId.Value, picker.PickedDisplay).ConfigureAwait(true);
        }

        /// <summary>
        /// Edits the type filter used by the next <see cref="PickRootAsync"/>.
        /// </summary>
        [RelayCommand]
        public async Task EditFilterAsync()
        {
            Window? owner = GetOwnerWindow();
            var dlg = new FilterDialog(m_filter);
            FileSystemRootFilter? result;
            if (owner is not null)
            {
                result = await dlg.ShowDialog<FileSystemRootFilter?>(owner).ConfigureAwait(true);
            }
            else
            {
                dlg.Show();
                return;
            }
            if (result is null)
            {
                return;
            }
            m_filter = result;
            m_log.FsFilterChanged(result.AllowFileSystem, result.AllowDirectory, result.AllowFile);
        }

        /// <summary>
        /// Re-enumerates the currently selected directory (or all roots when none is selected).
        /// </summary>
        [RelayCommand]
        public async Task RefreshAsync()
        {
            if (SelectedNode is { IsDirectory: true } dir)
            {
                await dir.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
                RebuildSelectedChildren();
                return;
            }
            foreach (FsNode root in Roots)
            {
                await root.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            }
        }

        /// <summary>
        /// OS-Open-File-Picker → CreateFile in the selected directory → stream-copy contents.
        /// </summary>
        [RelayCommand]
        public async Task AddFileAsync()
        {
            FsNode? target = SelectedDirectory();
            if (target is null || target.AsDirectory is not { } dir)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            var opts = new FilePickerOpenOptions
            {
                Title = "Add file to " + target.FullPath,
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } }
                }
            };
            IReadOnlyList<IStorageFile> files = await owner.StorageProvider
                .OpenFilePickerAsync(opts).ConfigureAwait(true);
            if (files.Count == 0)
            {
                return;
            }
            var paths = new List<string>(files.Count);
            foreach (IStorageFile f in files)
            {
                string? p = f.TryGetLocalPath();
                if (!string.IsNullOrEmpty(p))
                {
                    paths.Add(p!);
                }
            }
            await ImportFilesAsync(target, paths).ConfigureAwait(true);
        }

        /// <summary>
        /// OpenRead on the selected file → OS-Save-File-Picker → stream-copy contents.
        /// </summary>
        [RelayCommand]
        public async Task ExportFileAsync()
        {
            if (SelectedNode is not { IsDirectory: false } node || node.AsFile is not { } file)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            var opts = new FilePickerSaveOptions
            {
                Title = "Export " + node.Name,
                SuggestedFileName = node.Name,
                ShowOverwritePrompt = true
            };
            IStorageFile? target = await owner.StorageProvider
                .SaveFilePickerAsync(opts).ConfigureAwait(true);
            if (target is null)
            {
                return;
            }
            await ExportFileToAsync(file, target).ConfigureAwait(true);
        }

        /// <summary>
        /// Prompts for a name, then creates a new sub-directory under the selected directory.
        /// </summary>
        [RelayCommand]
        public async Task NewFolderAsync()
        {
            FsNode? parent = SelectedDirectory();
            if (parent?.AsDirectory is not { } dir)
            {
                return;
            }
            string? name = await PromptForNameAsync("New folder", "Enter folder name:", "New folder")
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            try
            {
                await dir.CreateSubdirectoryAsync(name, CancellationToken.None).ConfigureAwait(true);
                await parent.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
                RebuildSelectedChildren();
            }
            catch (Exception ex)
            {
                m_log.FsCreateDirectoryFailed(ex, name, parent.FullPath);
                Status = $"● Create folder failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Prompts for a new name and moves the selected node within its parent directory.
        /// </summary>
        [RelayCommand]
        public async Task RenameAsync()
        {
            if (SelectedNode is not { Info: { } info } node || node.IsRoot)
            {
                return;
            }
            string? name = await PromptForNameAsync("Rename", "Enter new name:", info.Name).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(name) || string.Equals(name, info.Name, StringComparison.Ordinal))
            {
                return;
            }
            try
            {
                if (info.Parent is { } parent)
                {
                    await info.MoveToAsync(parent, name, CancellationToken.None).ConfigureAwait(true);
                    FsNode? parentRow = FindNode(node.Root!, parent.NodeId);
                    if (parentRow is not null)
                    {
                        await parentRow.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
                        RebuildSelectedChildren();
                    }
                }
            }
            catch (Exception ex)
            {
                m_log.FsRenameFailed(ex, info.FullPath, name);
                Status = $"● Rename failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Deletes the selected file or directory after an explicit, scoped
        /// confirmation. Deleting a directory removes it and all of its contents
        /// recursively, which cannot be undone, so the confirmation states that scope.
        /// </summary>
        [RelayCommand]
        public async Task DeleteAsync()
        {
            if (SelectedNode is not { } node || node.IsRoot || node.Info is null)
            {
                return;
            }
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return;
            }
            bool isDirectory = node.AsDirectory is not null;
            string message = isDirectory
                ? string.Format(CultureInfo.InvariantCulture,
                    "Delete directory '{0}' and ALL of its contents on the server?\n\n" +
                    "This is recursive and cannot be undone.", node.FullPath)
                : string.Format(CultureInfo.InvariantCulture,
                    "Delete file '{0}' on the server?\n\nThis cannot be undone.", node.FullPath);
            bool confirmed = await ConfirmDangerousAsync(owner, "Delete", message, "Delete")
                .ConfigureAwait(true);
            if (!confirmed)
            {
                Status = "● Delete cancelled.";
                return;
            }
            try
            {
                if (node.AsDirectory is { } dir)
                {
                    await dir.DeleteAsync(recursive: true, CancellationToken.None).ConfigureAwait(true);
                }
                else
                {
                    await node.Info.DeleteAsync(CancellationToken.None).ConfigureAwait(true);
                }
                FsNode? parent = FindParent(node.Root!, node.Info.NodeId);
                if (parent is not null)
                {
                    await parent.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
                    SelectedNode = parent;
                }
            }
            catch (Exception ex)
            {
                m_log.FsDeleteFailed(ex, node.FullPath);
                Status = $"● Delete failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Drop-target entry point used by the view: copies every path in
        /// <paramref name="localFiles"/> into <paramref name="target"/>.
        /// </summary>
        public async Task ImportFilesAsync(FsNode target, IReadOnlyList<string> localFiles)
        {
            if (target.AsDirectory is not { } dir || localFiles.Count == 0)
            {
                return;
            }
            int ok = 0;
            foreach (string local in localFiles)
            {
                try
                {
                    string name = Path.GetFileName(local);
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }
                    UaFileInfo created = await dir
                        .CreateFileAsync(name, CancellationToken.None).ConfigureAwait(true);
                    UaFileStream writer = await created
                        .OpenWriteAsync(CancellationToken.None).ConfigureAwait(true);
                    await using (writer.ConfigureAwait(false))
                    {
                        FileStream src = File.OpenRead(local);
                        await using (src.ConfigureAwait(false))
                        {
                            await src.CopyToAsync(writer, 64 * 1024, CancellationToken.None).ConfigureAwait(true);
                        }
                    }
                    ok++;
                }
                catch (Exception ex)
                {
                    m_log.FsImportFailed(ex, local, target.FullPath);
                }
            }
            await target.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            RebuildSelectedChildren();
            Status = string.Format(CultureInfo.InvariantCulture,
                "● Imported {0} of {1} file{2}", ok, localFiles.Count, localFiles.Count == 1 ? string.Empty : "s");
        }

        /// <summary>
        /// Stream the contents of <paramref name="file"/> into the
        /// already-opened destination <see cref="IStorageFile"/>.
        /// </summary>
        public async Task ExportFileToAsync(UaFileInfo file, IStorageFile target)
        {
            try
            {
                Stream dst = await target.OpenWriteAsync().ConfigureAwait(true);
                await using (dst.ConfigureAwait(false))
                {
                    UaFileStream src = await file.OpenReadAsync(CancellationToken.None).ConfigureAwait(true);
                    await using (src.ConfigureAwait(false))
                    {
                        await src.CopyToAsync(dst, 64 * 1024, CancellationToken.None).ConfigureAwait(true);
                    }
                }
                Status = $"● Exported {file.Name}";
            }
            catch (Exception ex)
            {
                m_log.FsExportFailed(ex, file.FullPath);
                Status = $"● Export failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Best-effort attach of the standard <c>Server.FileSystem</c> root.
        /// </summary>
        private void TryAttachServerFileSystem(ISession session)
        {
            try
            {
                var client = FileSystemClient.OpenServerFileSystem(session);
                var root = new FsNode(client, "Server.FileSystem", m_log);
                Roots.Add(root);
                m_attachedRoots.Add(ObjectIds.FileSystem);
                SelectedNode = root;
                UpdateStatus();
            }
            catch (Exception ex)
            {
                m_log.FsOpenServerFileSystemThrew(ex);
            }
        }

        /// <summary>
        /// Attaches a user-picked <see cref="FileSystemClient"/> root.
        /// </summary>
        private async Task AttachRootAsync(
            ISession session,
            NodeId rootId,
            string displayName,
            CancellationToken cancellationToken = default)
        {
            if (m_attachedRoots.Contains(rootId))
            {
                return;
            }
            try
            {
                FileSystemClient client;
                string label = string.IsNullOrEmpty(displayName) ? rootId.ToString()! : displayName;
                // When the user picked a FileType node, root at its parent
                // directory and select the file in the right pane. The SDK
                // ctor itself requires a FileDirectoryType.
                NodeId typeDef = await ReadTypeDefinitionAsync(
                    session, rootId, throwOnError: true, cancellationToken).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                if (typeDef == ObjectTypeIds.FileType)
                {
                    NodeId parentId = await GetContainingDirectoryAsync(session, rootId, cancellationToken)
                        .ConfigureAwait(true);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (parentId.IsNull)
                    {
                        m_log.FsPickedFileNoDirectory(rootId);
                        return;
                    }
                    client = new FileSystemClient(session, parentId);
                }
                else
                {
                    client = new FileSystemClient(session, rootId);
                }
                var root = new FsNode(client, label, m_log);
                cancellationToken.ThrowIfCancellationRequested();
                if (m_disposed || !ReferenceEquals(session, m_attachedSession) || !m_attachedRoots.Add(rootId))
                {
                    return;
                }
                Roots.Add(root);
                SelectedNode = root;
                UpdateStatus();
                m_log.FsRootAttached(label, rootId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                m_log.FsAttachRootFailed(ex, rootId);
                Status = $"● Attach root failed: {ex.Message}";
            }
        }

        /// <summary>
        /// Predicate handed to <see cref="BrowsePickerDialog"/> to enforce <see cref="m_filter"/>.
        /// </summary>
        private async Task<bool> MatchesFilterAsync(ISession session, NodeId nodeId, NodeClass nodeClass)
        {
            if (nodeClass != NodeClass.Object || nodeId.IsNull)
            {
                return false;
            }
            if (m_filter.AllowFileSystem && nodeId == ObjectIds.FileSystem)
            {
                return true;
            }
            NodeId typeDef = await ReadTypeDefinitionAsync(session, nodeId).ConfigureAwait(true);
            if (typeDef.IsNull)
            {
                return false;
            }
            if (m_filter.AllowFile && typeDef == ObjectTypeIds.FileType)
            {
                return true;
            }
            if (m_filter.AllowDirectory && typeDef == ObjectTypeIds.FileDirectoryType)
            {
                return true;
            }
            if (m_filter.AllowFileSystem &&
                await IsSubtypeOfAsync(session, typeDef, ObjectTypeIds.FileDirectoryType).ConfigureAwait(true))
            {
                // Most servers expose FileSystems as FileDirectoryType (or a
                // subtype thereof) under Server / Objects.
                return true;
            }
            return false;
        }

        private static async Task<NodeId> ReadTypeDefinitionAsync(
            ISession session,
            NodeId nodeId,
            bool throwOnError = false,
            CancellationToken cancellationToken = default)
        {
            ArrayOf<BrowseDescription> browse = new BrowseDescription[]
            {
                new() {
                    NodeId = nodeId,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HasTypeDefinition,
                    IncludeSubtypes = false,
                    NodeClassMask = (uint)NodeClass.ObjectType,
                    ResultMask = (uint)BrowseResultMask.None
                }
            };
            try
            {
                BrowseResponse resp = await session
                    .BrowseAsync(null, null, 0, browse, cancellationToken).ConfigureAwait(false);
                if (resp.Results.Count != 1)
                {
                    throw new ServiceResultException(StatusCodes.BadUnexpectedError);
                }
                if (StatusCode.IsBad(resp.Results[0].StatusCode))
                {
                    throw new ServiceResultException(resp.Results[0].StatusCode);
                }
                foreach (ReferenceDescription r in resp.Results[0].References)
                {
                    return ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris);
                }
            }
            catch (Exception failure) when (!throwOnError && failure is not OperationCanceledException)
            {
                // Picker filtering remains best effort; configured-root attachment is strict.
            }
            return NodeId.Null;
        }

        private static async Task<bool> IsSubtypeOfAsync(
            ISession session, NodeId typeId, NodeId parentType, CancellationToken cancellationToken = default)
        {
            if (typeId.IsNull || parentType.IsNull)
            {
                return false;
            }
            NodeId current = typeId;
            for (int depth = 0; depth < 16; depth++)
            {
                if (current == parentType)
                {
                    return true;
                }
                ArrayOf<BrowseDescription> browse = new BrowseDescription[]
                {
                    new() {
                        NodeId = current,
                        BrowseDirection = BrowseDirection.Inverse,
                        ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                        IncludeSubtypes = false,
                        NodeClassMask = (uint)NodeClass.ObjectType,
                        ResultMask = (uint)BrowseResultMask.None
                    }
                };
                BrowseResponse resp;
                try
                {
                    resp = await session
                        .BrowseAsync(null, null, 0, browse, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return false;
                }
                if (resp.Results.Count == 0 || StatusCode.IsBad(resp.Results[0].StatusCode))
                {
                    return false;
                }
                NodeId next = NodeId.Null;
                foreach (ReferenceDescription r in resp.Results[0].References)
                {
                    next = ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris);
                    break;
                }
                if (next.IsNull)
                {
                    return false;
                }
                current = next;
            }
            return false;
        }

        private static async Task<NodeId> GetContainingDirectoryAsync(
            ISession session, NodeId fileId, CancellationToken cancellationToken)
        {
            ArrayOf<BrowseDescription> browse = new BrowseDescription[]
            {
                new() {
                    NodeId = fileId,
                    BrowseDirection = BrowseDirection.Inverse,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    NodeClassMask = (uint)NodeClass.Object,
                    ResultMask = (uint)BrowseResultMask.NodeClass
                }
            };
            try
            {
                BrowseResponse resp = await session
                    .BrowseAsync(null, null, 0, browse, cancellationToken).ConfigureAwait(false);
                if (resp.Results.Count == 0 || StatusCode.IsBad(resp.Results[0].StatusCode))
                {
                    return NodeId.Null;
                }
                // Materialise before awaiting — References' enumerator is a
                // ref-struct that cannot cross an await boundary.
                var candidates = new List<NodeId>();
                foreach (ReferenceDescription r in resp.Results[0].References)
                {
                    candidates.Add(ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris));
                }
                foreach (NodeId candidate in candidates)
                {
                    NodeId td = await ReadTypeDefinitionAsync(session, candidate, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    if (td == ObjectTypeIds.FileDirectoryType ||
                        await IsSubtypeOfAsync(session, td, ObjectTypeIds.FileDirectoryType, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort.
            }
            return NodeId.Null;
        }

        private static string BuildFilterHeader(FileSystemRootFilter filter)
        {
            var parts = new List<string>(3);
            if (filter.AllowFileSystem)
            {
                parts.Add("FileSystem");
            }
            if (filter.AllowDirectory)
            {
                parts.Add("Directory");
            }
            if (filter.AllowFile)
            {
                parts.Add("File");
            }
            return parts.Count == 0
                ? "No classes accepted — adjust 'Filter…' first."
                : "Accept: " + string.Join(" / ", parts);
        }

        /// <summary>
        /// Walks <paramref name="root"/> looking for a node whose Info matches <paramref name="nodeId"/>.
        /// </summary>
        private static FsNode? FindNode(FsNode root, NodeId nodeId)
        {
            if (root.Info?.NodeId == nodeId)
            {
                return root;
            }
            foreach (FsNode child in root.Children)
            {
                if (child.IsPlaceholder)
                {
                    continue;
                }
                FsNode? hit = FindNode(child, nodeId);
                if (hit is not null)
                {
                    return hit;
                }
            }
            return null;
        }

        /// <summary>
        /// Walks <paramref name="root"/> looking for the parent row of <paramref name="childId"/>.
        /// </summary>
        private static FsNode? FindParent(FsNode root, NodeId childId)
        {
            foreach (FsNode child in root.Children)
            {
                if (child.IsPlaceholder)
                {
                    continue;
                }
                if (child.Info?.NodeId == childId)
                {
                    return root;
                }
                FsNode? hit = FindParent(child, childId);
                if (hit is not null)
                {
                    return hit;
                }
            }
            return null;
        }

        /// <summary>
        /// The selected node if it's a directory; falls back to its parent for files.
        /// </summary>
        private FsNode? SelectedDirectory()
        {
            if (SelectedNode is { IsDirectory: true } dir)
            {
                return dir;
            }
            if (SelectedNode is { Info: { Parent: { } parentInfo }, Root: { } root })
            {
                return FindNode(root, parentInfo.NodeId);
            }
            return SelectedNode?.Root;
        }

        private void RebuildSelectedChildren()
        {
            SelectedChildren.Clear();
            if (SelectedNode is { IsDirectory: true } dir)
            {
                foreach (FsNode c in dir.Children)
                {
                    if (!c.IsPlaceholder)
                    {
                        SelectedChildren.Add(c);
                    }
                }
                if (!dir.ChildrenLoaded)
                {
                    _ = dir.LoadChildrenAsync(CancellationToken.None);
                }
            }
        }

        private void UpdateStatus()
        {
            if (Roots.Count == 0)
            {
                Status = "● No FileSystem roots — try Pick Root…";
                return;
            }
            string sel = SelectedNode is { } s ? s.FullPath : "/";
            Status = string.Format(CultureInfo.InvariantCulture,
                "● {0} root{1} · {2}", Roots.Count, Roots.Count == 1 ? string.Empty : "s", sel);
        }

        private static Window? GetOwnerWindow()
        {
            if (Avalonia.Application.Current?.ApplicationLifetime
                is IClassicDesktopStyleApplicationLifetime desk)
            {
                return desk.MainWindow;
            }
            return null;
        }

        private async Task<string?> PromptForNameAsync(string title, string prompt, string defaultValue)
        {
            Window? owner = GetOwnerWindow();
            if (owner is null)
            {
                return null;
            }
            var dlg = new NameInputDialog(title, prompt, defaultValue);
            if (m_disposed)
            {
                return null;
            }
            return await dlg.ShowDialog<string?>(owner).ConfigureAwait(true);
        }

        /// <summary>
        /// Shows a scoped confirmation for a destructive server-side operation. The
        /// message states the exact target and consequence; the default button is the
        /// safe Cancel. Returns true only when the user explicitly confirms.
        /// </summary>
        private static async Task<bool> ConfirmDangerousAsync(
            Window owner, string title, string message, string confirmText)
        {
            var confirm = new Button
            {
                Content = confirmText,
                Width = 110
            };
            var cancel = new Button
            {
                Content = "Cancel",
                IsCancel = true,
                IsDefault = true,
                Width = 110,
                Margin = new Avalonia.Thickness(8, 0, 0, 0)
            };
            var buttons = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                Margin = new Avalonia.Thickness(0, 12, 0, 0),
                Children = { confirm, cancel }
            };
            var body = new TextBlock
            {
                Text = message,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            };
            var panel = new DockPanel
            {
                Margin = new Avalonia.Thickness(16),
                LastChildFill = true
            };
            DockPanel.SetDock(buttons, Dock.Bottom);
            panel.Children.Add(buttons);
            panel.Children.Add(body);

            var window = new Window
            {
                Title = title,
                Width = 460,
                Height = 220,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = panel
            };
            if (Avalonia.Application.Current?.FindResource("AppBg") is Avalonia.Media.IBrush bg)
            {
                window.Background = bg;
            }
            if (Avalonia.Application.Current?.FindResource("TextPrimary") is Avalonia.Media.IBrush fg)
            {
                window.Foreground = fg;
            }
            confirm.Click += (_, _) => window.Close(true);
            cancel.Click += (_, _) => window.Close(false);
            object? result = await window.ShowDialog<object?>(owner).ConfigureAwait(true);
            return result is bool b && b;
        }
    }
}
