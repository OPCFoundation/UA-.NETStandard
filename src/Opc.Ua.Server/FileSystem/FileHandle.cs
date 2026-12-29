// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.FileSystem
{
    /// <summary>
    /// Per-file handle bag. Tracks the streams opened against a single
    /// file via repeated <c>FileType.Open</c> calls (one writer +
    /// many readers per the spec) and dispenses the integer
    /// file-handle values returned to OPC UA clients.
    /// </summary>
    internal sealed class FileHandle : IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// Creates a handle bag with an optional admission check for the hosting session lifecycle.
        /// </summary>
        public FileHandle(
            IFileSystemProvider provider,
            string providerPath,
            Func<NodeId, bool>? isSessionTerminated = null,
            Action? openCountChanged = null)
        {
            m_provider = provider;
            ProviderPath = providerPath;
            m_isSessionTerminated = isSessionTerminated;
            m_openCountChanged = openCountChanged;
            m_table = new FileTypeHandleTable<OpenFile>(
                m_lock,
                new FileTypeHandleTableOptions { Allocation = FileTypeHandleAllocation.Random });
        }

        public string ProviderPath { get; }

        /// <summary>
        /// The quota of open files shared by the handles of a mount, or <c>null</c>
        /// when the opens of this file are not bounded by one.
        /// </summary>
        public FileOpenQuota? OpenQuota { get; set; }

        /// <summary>
        /// The storage limits shared by the files of a mount, or <c>null</c> when writes to
        /// this file are not bounded by them. Applies to files opened with <see cref="OpenAsync"/>.
        /// </summary>
        public FileStorageQuota? StorageQuota { get; set; }

        /// <summary>
        /// Gets the number of completed file opens, excluding reservations still waiting for provider streams.
        /// </summary>
        public ushort OpenCount
        {
            get
            {
                lock (m_lock)
                {
                    int count = 0;
                    foreach (FileTypeHandle<OpenFile> handle in m_table.HandlesNoLock)
                    {
                        if (handle.State is { Stream: not null, Closing: false })
                        {
                            count++;
                        }
                    }
                    return (ushort)count;
                }
            }
        }

        /// <summary>
        /// Gets whether both the provider and the current file entry permit writing.
        /// </summary>
        public bool IsWriteable
        {
            get
            {
                lock (m_lock)
                {
                    if (!m_provider.IsWritable)
                    {
                        return false;
                    }
                }
                // Outside the lock: ask the provider for the latest
                // writable bit without serialising readers.
                FileSystemEntry? entry = m_provider.GetEntryAsync(
                    ProviderPath, CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
                return entry?.IsWritable ?? false;
            }
        }

        public long Length
        {
            get
            {
                FileSystemEntry? entry = m_provider.GetEntryAsync(
                    ProviderPath, CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
                return entry?.Length ?? 0L;
            }
        }

        public DateTime LastModifiedTime
        {
            get
            {
                FileSystemEntry? entry = m_provider.GetEntryAsync(
                    ProviderPath, CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
                return entry?.LastModifiedUtc ?? DateTime.MinValue;
            }
        }

        public string MimeType
        {
            get
            {
                FileSystemEntry? entry = m_provider.GetEntryAsync(
                    ProviderPath, CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
                return entry?.MimeType ?? string.Empty;
            }
        }

        /// <summary>
        /// Gets or sets the maximum lifecycle wait. Expiry never releases an unfinished reservation.
        /// </summary>
        public TimeSpan CloseTimeout
        {
            get => m_closeTimeout;
            set => m_closeTimeout = ValidateCloseTimeout(value);
        }

        /// <summary>
        /// Returns all cleanup outcomes, including work that outlived an earlier deadline.
        /// </summary>
        internal Task CleanupCompletion
        {
            get
            {
                lock (m_lock)
                {
                    return Task.WhenAll(m_cleanup);
                }
            }
        }

        /// <summary>
        /// Returns a session-owned stream only when its open mode includes all requested access bits.
        /// </summary>
        public Stream? GetStream(NodeId sessionId, uint fileHandle, byte requiredMode = 0)
        {
            lock (m_lock)
            {
                OpenFile? openFile = m_table.FindNoLock(fileHandle)?.State;
                if (openFile != null &&
                    !openFile.Closing &&
                    openFile.SessionId.Equals(sessionId) &&
                    (openFile.Mode & requiredMode) == requiredMode)
                {
                    return openFile.Stream;
                }
                return null;
            }
        }

        /// <summary>
        /// Explains why <paramref name="fileHandle"/> cannot be used by
        /// <paramref name="sessionId"/> for an operation that needs
        /// <paramref name="requiredMode"/> access.
        /// </summary>
        /// <returns>
        /// Bad_InvalidArgument for an unknown, pending or closed handle
        /// (OPC 10000-20 §4.2: "Invalid file handle in the call"),
        /// Bad_UserAccessDenied for a handle of another Session, Bad_InvalidState
        /// for a handle not opened for the access, or Good.
        /// </returns>
        public ServiceResult Validate(NodeId sessionId, uint fileHandle, byte requiredMode = 0)
        {
            lock (m_lock)
            {
                ServiceResult result = m_table.LookupNoLock(sessionId, fileHandle, out FileTypeHandle<OpenFile>? handle);
                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
                OpenFile file = handle!.State!;
                if (file.Closing || file.Stream == null)
                {
                    return ServiceResult.Create(StatusCodes.BadInvalidArgument, "The file handle is closed.");
                }
                if ((file.Mode & requiredMode) != requiredMode)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadInvalidState,
                        (requiredMode & 0x2) != 0
                            ? "The file was not opened for writing."
                            : "The file was not opened for reading.");
                }
                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Implements <c>FileType.Open</c>. The mode bits are per
        /// Part 5 §C: 0x1 = Read, 0x2 = Write, 0x4 = EraseExisting,
        /// 0x8 = Append.
        /// </summary>
        public ServiceResult Open(NodeId sessionId, byte mode, out uint fileHandle)
        {
            fileHandle = 0u;
            if (!TryReserveOpen(sessionId, mode, out OpenFile? pending, out ServiceResult error))
            {
                return error;
            }
            Stream? stream = null;
            bool accepted = false;
            try
            {
                stream = OpenProviderAsync(mode, pending!.Lifetime.Token).AsTask().GetAwaiter().GetResult();
                error = CompleteOpen(pending!, stream);
                accepted = ServiceResult.IsGood(error);
                if (accepted)
                {
                    fileHandle = pending!.Handle;
                }
                return error;
            }
            catch (FileNotFoundException ex)
            {
                return ServiceResult.Create(ex, StatusCodes.BadNotFound, "File not found");
            }
            catch (UnauthorizedAccessException ex)
            {
                return ServiceResult.Create(ex, StatusCodes.BadUserAccessDenied, "Failed to open file");
            }
            catch (IOException ex)
            {
                return ServiceResult.Create(ex, StatusCodes.BadInvalidState, "Failed to open file");
            }
            finally
            {
                if (!accepted)
                {
                    try
                    {
                        DisposeRejectedStream(pending!, stream);
                    }
                    finally
                    {
                        lock (m_lock)
                        {
                            pending!.Closing = true;
                        }
                        pending.Opened.TrySetResult(true);
                        TrackCleanup(pending);
                    }
                }
                pending!.Opened.TrySetResult(true);
            }
        }

        /// <summary>
        /// Reserves compatible access, opens the provider stream and publishes the handle if the reservation survives.
        /// </summary>
        public async ValueTask<(ServiceResult Result, uint Handle)> OpenAsync(
            NodeId sessionId,
            byte mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReserveOpen(sessionId, mode, out OpenFile? pending, out ServiceResult error,
                linkedOpenCancellation: true))
            {
                return (error, 0);
            }
            Stream? stream = null;
            bool accepted = false;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, pending!.Lifetime.Token);
            try
            {
                if (StorageQuota != null && (mode & 2) != 0)
                {
                    (error, pending.Writer) = await StorageQuota.OpenWriterAsync(
                        ProviderPath,
                        GetWriteMode(mode),
                        async () => stream = await OpenProviderAsync(mode, linked.Token).ConfigureAwait(false),
                        linked.Token).ConfigureAwait(false);
                    if (ServiceResult.IsBad(error))
                    {
                        return (error, 0);
                    }
                }
                else
                {
                    stream = await OpenProviderAsync(mode, linked.Token).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                error = CompleteOpen(pending!, stream!);
                accepted = ServiceResult.IsGood(error);
                return (error, accepted ? pending!.Handle : 0);
            }
            catch (FileNotFoundException ex)
            {
                return (ServiceResult.Create(ex, StatusCodes.BadNotFound, "File not found"), 0);
            }
            catch (UnauthorizedAccessException ex)
            {
                return (ServiceResult.Create(ex, StatusCodes.BadUserAccessDenied, "Failed to open file"), 0);
            }
            catch (IOException ex)
            {
                return (ServiceResult.Create(ex, StatusCodes.BadInvalidState, "Failed to open file"), 0);
            }
            catch (OperationCanceledException) when (
                pending.Lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return (StatusCodes.BadSessionClosed, 0);
            }
            finally
            {
                try
                {
                    if (!accepted)
                    {
                        try
                        {
                            await DisposeRejectedStreamAsync(pending, stream).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (m_lock)
                            {
                                pending.Closing = true;
                            }
                        }
                    }
                }
                finally
                {
                    // Inline shutdown may treat an opened handle as idle once this signal is set.
                    linked.Dispose();
                    pending!.Opened.TrySetResult(true);
                    if (!accepted)
                    {
                        await TrackCleanup(pending, defer: true).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Records unsuccessful stream disposal without releasing the exclusive reservation.
        /// </summary>
        private static void DisposeRejectedStream(OpenFile pending, Stream? stream)
        {
            try
            {
                stream?.Dispose();
            }
            catch (Exception exception)
            {
                pending.OpenCleanupError = exception;
                throw;
            }
        }

        /// <summary>
        /// Records unsuccessful asynchronous stream disposal without releasing the exclusive reservation.
        /// </summary>
        private static async ValueTask DisposeRejectedStreamAsync(OpenFile pending, Stream? stream)
        {
            try
            {
                if (stream != null)
                {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP3_1_OR_GREATER
                    await stream.DisposeAsync().ConfigureAwait(false);
#else
                    stream.Dispose();
#endif
                }
            }
            catch (Exception exception)
            {
                pending.OpenCleanupError = exception;
                throw;
            }
        }

        /// <summary>
        /// Selects one provider stream for the accepted access bits.
        /// </summary>
        private ValueTask<Stream> OpenProviderAsync(byte mode, CancellationToken ct)
        {
            if ((mode & 3) == 3)
            {
                return ((IFileSystemReadWriteProvider)m_provider).OpenReadWriteAsync(
                    ProviderPath, GetWriteMode(mode), ct);
            }
            return (mode & 1) != 0 ? m_provider.OpenReadAsync(ProviderPath, ct) :
                m_provider.OpenWriteAsync(ProviderPath, GetWriteMode(mode), ct);
        }

        /// <summary>
        /// Validates the session and mode and reserves compatible access before opening the provider stream.
        /// </summary>
        private bool TryReserveOpen(
            NodeId sessionId,
            byte mode,
            out OpenFile? pending,
            out ServiceResult error,
            bool linkedOpenCancellation = false)
        {
            pending = null;
            if (sessionId.IsNull)
            {
                error = ServiceResult.Create(
                    StatusCodes.BadSessionIdInvalid,
                    "A valid Session is required to open a file.");
                return false;
            }

            bool wantsRead = (mode & 0x1) != 0;
            bool wantsWrite = (mode & 0x2) != 0;

            if (!wantsRead && !wantsWrite)
            {
                error = ServiceResult.Create(
                    StatusCodes.BadInvalidArgument,
                    "FileType.Open mode must include read or write.");
                return false;
            }
            // Part 20 4.2.2: bits 4:7 shall be zero and EraseExisting can only
            // be set when the file is opened for writing.
            if ((mode & 0xF0) != 0 || ((mode & 0x4) != 0 && !wantsWrite))
            {
                error = ServiceResult.Create(
                    StatusCodes.BadInvalidArgument,
                    "FileType.Open mode setting is invalid.");
                return false;
            }
            if (wantsRead && wantsWrite && m_provider is not IFileSystemReadWriteProvider)
            {
                // Read and Write are independent mode bits, so the mode is valid (Part 20
                // 4.2.2); IFileSystemProvider only hands out read-only or write-only streams.
                error = ServiceResult.Create(
                    StatusCodes.BadNotSupported,
                    "Simultaneous read + write open not supported.");
                return false;
            }
            if (wantsWrite && !m_provider.IsWritable)
            {
                error = ServiceResult.Create(
                    StatusCodes.BadUserAccessDenied,
                    "Provider is read-only.");
                return false;
            }

            while (true)
            {
                int epoch = Volatile.Read(ref m_closeEpoch);
                bool terminated = m_isSessionTerminated?.Invoke(sessionId) == true;
                lock (m_lock)
                {
                    // Session registry callbacks can acquire the server's event gate. Call them outside
                    // this bag's lock and retry if a session-close snapshot passed us in the meantime.
                    if (epoch != m_closeEpoch)
                    {
                        continue;
                    }
                    if (m_disposed)
                    {
                        error = StatusCodes.BadShutdown;
                        return false;
                    }
                    if (terminated)
                    {
                        error = StatusCodes.BadSessionClosed;
                        return false;
                    }
                    if (m_openBlocks != 0)
                    {
                        error = wantsWrite
                            ? ServiceResult.Create(StatusCodes.BadInvalidState,
                                "The file is being deleted or moved and thus not writable.")
                            : ServiceResult.Create(StatusCodes.BadNotReadable,
                                "The file is being deleted or moved and thus not readable.");
                        return false;
                    }
                    // Many readers or one writer (OPC 10000-20 §4.2.2). Handles
                    // that are still closing or whose provider open is pending
                    // count as open.
                    error = m_table.CheckOpenNoLock(wantsWrite);
                    if (ServiceResult.IsBad(error))
                    {
                        return false;
                    }
                    if (OpenQuota != null && !OpenQuota.TryAcquire(sessionId, out error))
                    {
                        return false;
                    }
                    error = m_table.TryReserveNoLock(
                        sessionId,
                        wantsWrite,
                        handle => new OpenFile(handle, sessionId, mode, linkedOpenCancellation),
                        out FileTypeHandle<OpenFile>? reserved);
                    Debug.Assert(ServiceResult.IsGood(error));
                    pending = reserved!.State;
                    return true;
                }
            }
        }

        /// <summary>
        /// Attaches an opened stream only if its reservation has not been closed or disposed.
        /// </summary>
        private ServiceResult CompleteOpen(OpenFile pending, Stream stream)
        {
            if ((pending.Mode & 0x9) == 0x9 && (pending.Mode & 0x2) == 0)
            {
                if (!stream.CanSeek)
                {
                    return ServiceResult.Create(StatusCodes.BadNotSupported,
                        "Read with Append requires a stream that can seek to the end of the file.");
                }
                stream.Seek(0, SeekOrigin.End);
            }
            lock (m_lock)
            {
                FileTypeHandle<OpenFile>? current = FindEntryNoLock(pending);
                if (pending.Closing || current == null)
                {
                    return ServiceResult.Create(StatusCodes.BadSessionClosed,
                        "The file open was closed before the provider completed.");
                }
                if ((pending.Mode & 3) == 3 && (!stream.CanRead || !stream.CanWrite || !stream.CanSeek))
                {
                    return ServiceResult.Create(StatusCodes.BadNotSupported,
                        "Combined access requires one seekable, readable and writable stream.");
                }
                pending.Stream = stream;
                m_table.PublishNoLock(current, pending, null);
                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Removes an unsuccessful open reservation without disturbing a replacement.
        /// </summary>
        private void CancelOpen(OpenFile pending)
        {
            lock (m_lock)
            {
                FileTypeHandle<OpenFile>? current = FindEntryNoLock(pending);
                if (current != null)
                {
                    m_table.RemoveNoLock(current);
                    OpenQuota?.Release(pending.SessionId);
                }
            }
        }

        /// <summary>
        /// Finds the table entry that still holds <paramref name="file"/>.
        /// </summary>
        private FileTypeHandle<OpenFile>? FindEntryNoLock(OpenFile file)
        {
            FileTypeHandle<OpenFile>? entry = m_table.FindNoLock(file.Handle);
            return entry != null && ReferenceEquals(entry.State, file) ? entry : null;
        }

        /// <summary>
        /// Maps FileType erase and append flags to the provider's write mode.
        /// </summary>
        private static FileWriteMode GetWriteMode(byte mode)
        {
            if ((mode & 4) != 0)
            {
                return FileWriteMode.Truncate;
            }
            return (mode & 8) != 0 ? FileWriteMode.Append : FileWriteMode.OpenOrCreate;
        }

        /// <summary>
        /// Waits for <paramref name="task"/> for at most <paramref name="timeout"/>
        /// and reports whether it completed in time. The timeout timer is
        /// cancelled as soon as the task wins, so it does not outlive the wait.
        /// </summary>
        internal static async Task<bool> CompletesWithinAsync(Task task, TimeSpan timeout)
        {
            using var deadlineCts = new CancellationTokenSource();
            Task winner = await Task.WhenAny(task, Task.Delay(timeout, deadlineCts.Token)).ConfigureAwait(false);
            deadlineCts.Cancel();
            return winner == task;
        }

        /// <summary>
        /// Validates lifecycle timeout values consistently on .NET Framework and modern .NET.
        /// </summary>
        internal static TimeSpan ValidateCloseTimeout(TimeSpan timeout)
        {
            if ((timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) ||
                timeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }
            return timeout;
        }

        /// <summary>
        /// Admits an operation before waiting for its turn at the handle's single cursor.
        /// </summary>
        public async ValueTask<Operation?> AcquireAsync(
            NodeId sessionId, uint fileHandle, byte mode, CancellationToken ct)
        {
            OpenFile? file = Admit(sessionId, fileHandle, mode);
            if (file == null)
            {
                return null;
            }
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, file.Lifetime.Token);
            try
            {
                await file.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
                return new Operation(file.Stream!, linked, () =>
                {
                    file.Gate.Release();
                    CompleteOperation(file);
                }, StorageQuota, file.Writer);
            }
            catch
            {
                linked.Dispose();
                CompleteOperation(file);
                throw;
            }
        }

        /// <summary>
        /// Admits a synchronous compatibility callback without exposing the stream outside its lease.
        /// </summary>
        public Operation? Acquire(NodeId sessionId, uint fileHandle, byte mode)
        {
            OpenFile? file = Admit(sessionId, fileHandle, mode);
            if (file == null)
            {
                return null;
            }
            var linked = CancellationTokenSource.CreateLinkedTokenSource(file.Lifetime.Token);
            try
            {
                file.Gate.Wait(linked.Token);
                return new Operation(file.Stream!, linked, () =>
                {
                    file.Gate.Release();
                    CompleteOperation(file);
                });
            }
            catch
            {
                linked.Dispose();
                CompleteOperation(file);
                throw;
            }
        }

        /// <summary>
        /// Closes admission and starts draining a synchronous compatibility close.
        /// </summary>
        public bool Close(NodeId sessionId, uint fileHandle)
        {
            OpenFile? file;
            lock (m_lock)
            {
                file = Find(sessionId, fileHandle, 0);
                if (file == null || file.Closing)
                {
                    return false;
                }
                file.Closing = true;
            }
            TrackCleanup(file);
            return true;
        }

        /// <summary>
        /// Stops admission and drains admitted operations before closing the stream.
        /// </summary>
        public async ValueTask<bool> CloseAsync(NodeId sessionId, uint fileHandle)
        {
            OpenFile? file;
            bool accepted;
            lock (m_lock)
            {
                file = Find(sessionId, fileHandle, 0);
                if (file == null)
                {
                    return false;
                }
                accepted = !file.Closing;
                file.Closing = true;
            }
            await TrackCleanup(file, defer: true).ConfigureAwait(false);
            return accepted;
        }

        /// <summary>
        /// Joins lifecycle cleanup already requested for a handle, without starting a new close.
        /// </summary>
        internal async ValueTask WaitForCloseAsync(NodeId sessionId, uint fileHandle)
        {
            OpenFile? file;
            lock (m_lock)
            {
                file = Find(sessionId, fileHandle, 0);
                if (file?.Closing != true)
                {
                    return;
                }
            }
            await TrackCleanup(file, defer: true).ConfigureAwait(false);
        }

        /// <summary>
        /// Requests cancellation and retains cleanup ownership after the lifecycle deadline.
        /// </summary>
        /// <param name="sessionId">The session whose handles must close.</param>
        /// <param name="defer">Whether to defer provider disposal rather than starting it on the calling thread.</param>
        public void CloseSession(NodeId sessionId, bool defer = true)
        {
            _ = BeginShutdown(sessionId, defer: defer);
        }

        /// <summary>
        /// Requests cancellation and waits up to the configured lifecycle deadline.
        /// </summary>
        public ValueTask CloseSessionAsync(NodeId sessionId)
        {
            return WaitForCleanupAsync(BeginShutdown(sessionId));
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _ = BeginShutdown(default, all: true, defer: false);
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            return WaitForCleanupAsync(BeginShutdown(default, all: true));
        }

        /// <summary>
        /// Requests shutdown without invoking arbitrary provider disposal on the lifecycle caller's thread.
        /// </summary>
        internal Task RequestShutdown()
        {
            return BeginShutdown(default, all: true);
        }

        private OpenFile? Find(NodeId session, uint id, byte mode)
        {
            OpenFile? file = m_table.FindNoLock(id)?.State;
            return file != null && file.SessionId == session && (file.Mode & mode) == mode ? file : null;
        }

        private OpenFile? Admit(NodeId session, uint id, byte mode)
        {
            lock (m_lock)
            {
                OpenFile? file = Find(session, id, mode);
                if (file == null || file.Closing || file.Stream == null)
                {
                    return null;
                }
                file.Active++;
                return file;
            }
        }

        private void CompleteOperation(OpenFile file)
        {
            lock (m_lock)
            {
                file.Active--;
                if (file.Closing && file.Active == 0)
                {
                    file.Drained.TrySetResult(true);
                }
            }
        }

        private Task BeginShutdown(NodeId session, bool all = false, bool defer = true)
        {
            List<OpenFile> files = [];
            lock (m_lock)
            {
                m_closeEpoch++;
                if (all)
                {
                    m_disposed = true;
                }
                foreach (FileTypeHandle<OpenFile> handle in m_table.HandlesNoLock)
                {
                    if (all || handle.SessionId == session)
                    {
                        files.Add(handle.State!);
                    }
                }
                foreach (OpenFile file in files)
                {
                    file.Closing = true;
                }
            }
            foreach (OpenFile file in files)
            {
                // Cancellation callbacks are provider code; never run them under the bag lock.
                TrackCleanup(file, cancel: true, defer);
            }
            return CleanupCompletion;
        }

        private Task TrackCleanup(OpenFile file, bool cancel = false, bool defer = false)
        {
            TaskCompletionSource<bool>? completion = null;
            TaskCompletionSource<bool>? cancellation = null;
            lock (m_lock)
            {
                // Inline idle cleanup has no provider request left to cancel. In particular, do not
                // queue the legacy CancelAsync polyfill before releasing an already-drained reservation.
                if (cancel &&
                    (defer ||
                    m_disposed ||
                    !file.LinkedOpenCancellation ||
                        file.Active != 0 ||
                    !file.Opened.Task.IsCompleted) &&
                    !file.Finished &&
                    file.Cancellation == null)
                {
                    cancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    file.Cancellation = cancellation.Task;
                }
                if (file.Active == 0)
                {
                    file.Drained.TrySetResult(true);
                }
                if (file.Cleanup == null)
                {
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    file.Cleanup = completion.Task;
                    m_cleanup.Add(file.Cleanup);
                }
            }
            if (cancellation != null)
            {
                _ = CancelLifetimeAsync(file, cancellation);
            }
            if (completion != null)
            {
                _ = CleanupAsync(file, completion, defer);
            }
            return file.Cleanup;
        }

        private static async Task CancelLifetimeAsync(OpenFile file, TaskCompletionSource<bool> completion)
        {
            try
            {
                await file.Lifetime.CancelAsync().ConfigureAwait(false);
                completion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }

        private async Task CleanupAsync(OpenFile file, TaskCompletionSource<bool> completion, bool defer)
        {
            if (defer)
            {
                await Task.Yield();
            }
            Exception? error = null;
            try
            {
                await file.Opened.Task.ConfigureAwait(false);
                await file.Drained.Task.ConfigureAwait(false);
                if (file.OpenCleanupError != null)
                {
                    throw file.OpenCleanupError;
                }
                if (file.Stream != null)
                {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP3_1_OR_GREATER
                    await file.Stream.DisposeAsync().ConfigureAwait(false);
#else
                    file.Stream.Dispose();
#endif
                }
            }
            catch (Exception exception)
            {
                error = exception;
            }
            finally
            {
                lock (m_lock)
                {
                    file.Finished = true;
                }
            }
            try
            {
                if (file.Cancellation != null)
                {
                    await file.Cancellation.ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                error = error == null ? exception : new AggregateException(error, exception);
            }
            finally
            {
                file.Lifetime.Dispose();
                file.Gate.Dispose();
            }
            if (error == null)
            {
                // Before the reservation is released, so a delete or a new writer sees the closed file.
                if (file.Writer != null)
                {
                    StorageQuota?.CloseWriter(file.Writer);
                }
                lock (m_lock)
                {
                    CancelOpen(file);
                }
                try
                {
                    m_openCountChanged?.Invoke();
                    lock (m_lock)
                    {
                        m_cleanup.Remove(completion.Task);
                    }
                    completion.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            }
            else
            {
                completion.TrySetException(error);
            }
        }

        private async ValueTask WaitForCleanupAsync(Task cleanup)
        {
            if (await CompletesWithinAsync(cleanup, CloseTimeout).ConfigureAwait(false))
            {
                try
                {
                    await cleanup.ConfigureAwait(false);
                }
                catch
                {
                    throw cleanup.Exception ?? new AggregateException("File cleanup failed.");
                }
            }
        }

        /// <summary>
        /// Retires an idle bag atomically with open reservation admission.
        /// A caller that obtained this bag just before retirement must reacquire it from its host.
        /// </summary>
        internal bool TryRetire()
        {
            lock (m_lock)
            {
                if (m_table.CountNoLock != 0 || m_cleanup.Count != 0)
                {
                    return false;
                }
                m_disposed = true;
                return true;
            }
        }

        /// <summary>
        /// Blocks new opens for a Delete or MoveOrCopy of this file or an ancestor
        /// directory. Fails, without blocking, while the file is open, including an
        /// open whose provider stream is still pending, so that the lock check and
        /// the mutation cannot interleave with an open.
        /// </summary>
        internal bool TryBlockOpens()
        {
            lock (m_lock)
            {
                if (m_table.CountNoLock != 0)
                {
                    return false;
                }
                m_openBlocks++;
                return true;
            }
        }

        /// <summary>
        /// Blocks new opens of a handle created while a mutation of its path or an
        /// ancestor directory is running.
        /// </summary>
        internal void BlockOpens()
        {
            lock (m_lock)
            {
                m_openBlocks++;
            }
        }

        /// <summary>
        /// Releases one block taken by <see cref="TryBlockOpens"/> or <see cref="BlockOpens"/>.
        /// </summary>
        internal void UnblockOpens()
        {
            lock (m_lock)
            {
                if (m_openBlocks > 0)
                {
                    m_openBlocks--;
                }
            }
        }

        private readonly Lock m_lock = new();
        private readonly List<Task> m_cleanup = [];

        /// <summary>Bounds lifecycle waiting without shortening stream ownership.</summary>
        private TimeSpan m_closeTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The handles of the file, including reservations whose provider open
        /// is pending and handles whose cleanup has not finished.
        /// </summary>
        private readonly FileTypeHandleTable<OpenFile> m_table;
        private readonly IFileSystemProvider m_provider;

        /// <summary>Rejects a late reservation after its session's close notification has already run.</summary>
        private readonly Func<NodeId, bool>? m_isSessionTerminated;

        /// <summary>Publishes the count after asynchronous stream cleanup.</summary>
        private readonly Action? m_openCountChanged;

        /// <summary>
        /// Prevents new open reservations after the handle bag has been disposed.
        /// </summary>
        private bool m_disposed;

        /// <summary>
        /// Number of running Delete or MoveOrCopy mutations that currently refuse new opens.
        /// </summary>
        private int m_openBlocks;

        /// <summary>Detects session closure while admission checks the external session registry.</summary>
        private int m_closeEpoch;

        /// <summary>
        /// Retains a session-owned open reservation and its eventual provider stream.
        /// </summary>
        private sealed class OpenFile
        {
            /// <summary>
            /// Creates an open reservation for a session with the requested FileType mode bits.
            /// </summary>
            public OpenFile(uint handle, NodeId sessionId, byte mode, bool linkedOpenCancellation)
            {
                Handle = handle;
                SessionId = sessionId;
                Mode = mode;
                LinkedOpenCancellation = linkedOpenCancellation;
            }

            /// <summary>
            /// Gets the nonzero FileType handle allocated for this reservation.
            /// </summary>
            public uint Handle { get; }

            /// <summary>
            /// Gets the session authorized to access the reserved handle.
            /// </summary>
            public NodeId SessionId { get; }

            /// <summary>
            /// Gets the access and positioning flags accepted when reserving the handle.
            /// </summary>
            public byte Mode { get; }

            /// <summary>
            /// Gets whether completed provider-open cancellation is detached from the handle lifetime.
            /// </summary>
            public bool LinkedOpenCancellation { get; }

            /// <summary>
            /// Gets or sets the opened stream, or null while the provider open is still pending.
            /// </summary>
            public Stream? Stream { get; set; }

            /// <summary>
            /// Gets or sets the storage accounting of a file opened for writing.
            /// </summary>
            public FileStorageQuota.FileWriter? Writer { get; set; }

            /// <summary>
            /// Gets or sets the failure of rejected provider-stream cleanup.
            /// </summary>
            public Exception? OpenCleanupError { get; set; }

            /// <summary>
            /// Serializes access to the stream cursor.
            /// </summary>
            public SemaphoreSlim Gate { get; } = new(1, 1);

            /// <summary>
            /// Cancels provider requests when session or server lifetime ends.
            /// </summary>
            public CancellationTokenSource Lifetime { get; } = new();

            /// <summary>
            /// Signals completion of provider open and any rejected-stream cleanup.
            /// </summary>
            public TaskCompletionSource<bool> Opened { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Signals that all admitted operations have left the stream.
            /// </summary>
            public TaskCompletionSource<bool> Drained { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Gets or sets the number of admitted operations.
            /// </summary>
            public int Active { get; set; }

            /// <summary>
            /// Gets or sets whether operation admission has stopped.
            /// </summary>
            public bool Closing { get; set; }

            /// <summary>
            /// Gets or sets the retained stream cleanup task.
            /// </summary>
            public Task? Cleanup { get; set; }

            /// <summary>
            /// Gets or sets the asynchronous cancellation notification.
            /// </summary>
            public Task? Cancellation { get; set; }

            /// <summary>
            /// Gets or sets whether stream cleanup has finished.
            /// </summary>
            public bool Finished { get; set; }
        }

        /// <summary>
        /// Owns one serialized stream operation, including its request and lifetime cancellation.
        /// </summary>
        internal sealed class Operation : IDisposable
        {
            /// <summary>
            /// Creates an admitted operation after acquiring its cursor semaphore.
            /// </summary>
            internal Operation(
                Stream stream,
                CancellationTokenSource cancellation,
                Action complete,
                FileStorageQuota? storageQuota = null,
                FileStorageQuota.FileWriter? writer = null)
            {
                Stream = stream;
                m_complete = complete;
                m_cancellation = cancellation;
                m_storageQuota = storageQuota;
                m_writer = writer;
            }

            /// <summary>
            /// Gets the stream while this operation owns its cursor.
            /// </summary>
            public Stream Stream { get; }

            /// <summary>
            /// Gets the combined request and handle-lifetime cancellation token.
            /// </summary>
            public CancellationToken CancellationToken => m_cancellation.Token;

            /// <summary>
            /// Reserves the bytes a write at the current position adds to the mount, or reports
            /// that they exceed a storage limit.
            /// </summary>
            public ValueTask<ServiceResult> BeginWriteAsync(int count)
            {
                return m_storageQuota == null || m_writer == null
                    ? new ValueTask<ServiceResult>(ServiceResult.Good)
                    : m_storageQuota.BeginWriteAsync(m_writer, Stream, count, CancellationToken);
            }

            /// <summary>
            /// Settles an admitted write, whether it succeeded or failed.
            /// </summary>
            public void CompleteWrite()
            {
                if (m_writer != null)
                {
                    m_storageQuota?.CompleteWrite(m_writer, Stream);
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_disposed, 1) == 0)
                {
                    m_cancellation.Dispose();
                    m_complete();
                }
            }

            private readonly Action m_complete;
            private readonly CancellationTokenSource m_cancellation;
            private readonly FileStorageQuota? m_storageQuota;
            private readonly FileStorageQuota.FileWriter? m_writer;
            private int m_disposed;
        }
    }
}
