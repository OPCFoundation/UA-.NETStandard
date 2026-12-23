// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.FileSystem
{
    /// <summary>
    /// Bounds the size of each file, the bytes of all files and the number of entries a
    /// writable mount can reach through the FileType and FileDirectoryType methods.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The accounting works with any <see cref="IFileSystemProvider"/>: the mount is enumerated
    /// once, when a call first needs its usage, and later calls only adjust the totals. Changes
    /// that bypass the host are noticed when a limit is reached, because the mount is then
    /// measured again, at most once per <see cref="RescanInterval"/>, before the call is refused.
    /// </para>
    /// <para>
    /// Creates, copies, moves, deletes and measurements of one mount run one at a time, so a
    /// measurement never observes half of a mutation. Writes to open files are not held up, except
    /// writes that extend a file while it is copied: the length of every file open for writing is
    /// tracked separately. When an outcome is unknown the
    /// usage is estimated too high rather than too low; the next measurement corrects it.
    /// </para>
    /// </remarks>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
        Justification = "The semaphore allocates no wait handle, and operations can outlive the host's disposal.")]
    internal sealed class FileStorageQuota
    {
        /// <summary>
        /// The default size in bytes up to which one file can grow.
        /// </summary>
        public const long DefaultMaxFileSize = 256L * 1024 * 1024;

        /// <summary>
        /// The default number of bytes all files of one mount can hold.
        /// </summary>
        public const long DefaultMaxTotalBytes = 1024L * 1024 * 1024;

        /// <summary>
        /// The default number of files and directories in one mount.
        /// </summary>
        public const int DefaultMaxTotalEntries = 10_000;

        /// <summary>
        /// Creates the quota of one mount with the default limits.
        /// </summary>
        public FileStorageQuota(IFileSystemProvider provider, ILogger logger, TimeProvider? timeProvider = null)
        {
            m_provider = provider;
            m_logger = logger;
            m_timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// The size in bytes up to which one file can grow; zero means no limit.
        /// </summary>
        public long MaxFileSize
        {
            get => Volatile.Read(ref m_maxFileSize);
            set => Volatile.Write(ref m_maxFileSize, ValidateLimit(value));
        }

        /// <summary>
        /// The bytes all files of the mount can hold; zero means no limit.
        /// </summary>
        public long MaxTotalBytes
        {
            get => Volatile.Read(ref m_maxTotalBytes);
            set => Volatile.Write(ref m_maxTotalBytes, ValidateLimit(value));
        }

        /// <summary>
        /// The files and directories in the mount; zero means no limit.
        /// </summary>
        public int MaxTotalEntries
        {
            get => Volatile.Read(ref m_maxTotalEntries);
            set => Volatile.Write(ref m_maxTotalEntries, (int)ValidateLimit(value));
        }

        /// <summary>
        /// The shortest time between two measurements of the mount.
        /// </summary>
        internal static TimeSpan RescanInterval { get; } = TimeSpan.FromSeconds(10);

        private bool TracksUsage => MaxTotalBytes > 0 || MaxTotalEntries > 0;

        private bool IsEnabled => MaxFileSize > 0 || TracksUsage;

        /// <summary>
        /// Opens a file for writing through the provider and tracks its length, or refuses an open
        /// that would create an entry beyond the limit.
        /// </summary>
        /// <param name="path">The provider path of the file.</param>
        /// <param name="mode">Whether the provider keeps, erases or appends to existing content.</param>
        /// <param name="open">Opens the provider stream; the caller owns the stream.</param>
        /// <param name="ct">Cancels waiting for running mutations of the mount.</param>
        public async ValueTask<(ServiceResult Result, FileWriter? Writer)> OpenWriterAsync(
            string path, FileWriteMode mode, Func<ValueTask<Stream>> open, CancellationToken ct)
        {
            FileWriter writer;
            if (!IsEnabled)
            {
                ForgetUsage();
                writer = AddWriter(path, 0);
            }
            else
            {
                await m_gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    FileSystemEntry? entry = await m_provider.GetEntryAsync(path, ct).ConfigureAwait(false);
                    if (entry == null)
                    {
                        // The gate is held until the file exists, so that a measurement counts it.
                        return await CreateWriterAsync(path, open, ct).ConfigureAwait(false);
                    }
                    writer = AddWriter(path, Math.Max(0, entry.Value.Length));
                }
                finally
                {
                    m_gate.Release();
                }
            }

            try
            {
                Stream stream = await open().ConfigureAwait(false);
                SynchronizeLength(writer, stream, erased: mode == FileWriteMode.Truncate);
                writer.Position = mode == FileWriteMode.Append ? writer.Length : 0;
            }
            catch
            {
                CloseWriter(writer);
                throw;
            }
            return (ServiceResult.Good, writer);
        }

        /// <summary>
        /// Stops tracking a file after its stream was closed or its open failed.
        /// </summary>
        public void CloseWriter(FileWriter writer)
        {
            lock (m_lock)
            {
                if (m_writers.TryGetValue(writer.Identity, out FileWriter? current) &&
                    ReferenceEquals(current, writer))
                {
                    m_writers.Remove(writer.Identity);
                }
            }
        }

        /// <summary>
        /// Reserves the bytes by which a write at the current position extends the file. The caller
        /// owns the stream's cursor and calls <see cref="CompleteWrite"/> after the write.
        /// </summary>
        public async ValueTask<ServiceResult> BeginWriteAsync(
            FileWriter writer, Stream stream, int count, CancellationToken ct)
        {
            if (count == 0)
            {
                return ServiceResult.Good;
            }
            bool canSeek = stream.CanSeek;
            long end = (canSeek ? stream.Position : writer.Position) + count;
            ServiceResult result = await ExtendAsync(writer, end, ct).ConfigureAwait(false);
            if (!canSeek && ServiceResult.IsGood(result))
            {
                // Also after a failed write, whose position is unknown.
                writer.Position = end;
            }
            return result;
        }

        /// <summary>
        /// Reserves the bytes by which a file grows to the given length, if it grows.
        /// </summary>
        private async ValueTask<ServiceResult> ExtendAsync(FileWriter writer, long length, CancellationToken ct)
        {
            if (length <= writer.Length)
            {
                return ServiceResult.Good;
            }
            long maxFileSize = MaxFileSize;
            if (maxFileSize > 0 && length > maxFileSize)
            {
                return Refused();
            }
            if (TryGrow(writer, length))
            {
                return ServiceResult.Good;
            }
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await TryAfterMeasuringAsync(() => TryGrow(writer, length), ct).ConfigureAwait(false)
                    ? ServiceResult.Good
                    : Refused();
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <summary>
        /// Replaces the reservation of a finished or failed write with the actual file length.
        /// </summary>
        public void CompleteWrite(FileWriter writer, Stream stream)
        {
            SynchronizeLength(writer, stream);
        }

        /// <summary>
        /// Applies a mutation of the mount if the entries and bytes it adds fit the limits.
        /// </summary>
        /// <exception cref="ServiceResultException">The mutation would exceed a limit.</exception>
        public async ValueTask ApplyAsync(
            FileSystemMutationKind kind,
            string path,
            string targetPath,
            Func<ValueTask> mutate,
            CancellationToken ct)
        {
            if (!IsEnabled)
            {
                ForgetUsage();
                await mutate().ConfigureAwait(false);
                return;
            }
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (kind == FileSystemMutationKind.Delete)
                {
                    await DeleteAsync(path, mutate, ct).ConfigureAwait(false);
                    return;
                }

                string destination = kind is FileSystemMutationKind.Move or FileSystemMutationKind.Copy
                    ? targetPath
                    : path;
                if (await m_provider.GetEntryAsync(destination, ct).ConfigureAwait(false) != null)
                {
                    // The provider reports the collision; it adds nothing.
                    await mutate().ConfigureAwait(false);
                    return;
                }

                if (!await ParentExistsAsync(destination, ct).ConfigureAwait(false))
                {
                    throw new ServiceResultException(ParentNotFound());
                }

                if (kind != FileSystemMutationKind.Copy)
                {
                    await AddAsync(
                        new Usage { Entries = kind == FileSystemMutationKind.Move ? 0 : 1 },
                        destination, mutate, ct).ConfigureAwait(false);
                    return;
                }
                List<FileWriter> held = HoldWriters(path);
                try
                {
                    Usage source = await MeasureAsync(path, ct).ConfigureAwait(false);
                    await AddAsync(source, destination, mutate, ct).ConfigureAwait(false);
                }
                finally
                {
                    ReleaseWriters(held);
                }
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <summary>
        /// Reserves what a mutation adds and applies it. The caller holds the mutation gate.
        /// </summary>
        /// <exception cref="ServiceResultException">The mutation would exceed a limit.</exception>
        private async ValueTask AddAsync(
            Usage added, string destination, Func<ValueTask> mutate, CancellationToken ct)
        {
            long maxFileSize = MaxFileSize;
            if ((maxFileSize > 0 && added.LargestFile > maxFileSize) ||
                !await TryReserveAsync(added.Bytes, added.Entries, ct).ConfigureAwait(false))
            {
                throw new ServiceResultException(Refused());
            }
            try
            {
                await mutate().ConfigureAwait(false);
            }
            catch
            {
                // Count what an interrupted mutation left behind instead of the reservation.
                Usage left = await MeasureAsync(destination, CancellationToken.None).ConfigureAwait(false);
                Adjust(added, left);
                throw;
            }
        }

        /// <summary>
        /// Lets the provider open create a missing file. The caller holds the mutation gate.
        /// </summary>
        private async ValueTask<(ServiceResult Result, FileWriter? Writer)> CreateWriterAsync(
            string path, Func<ValueTask<Stream>> open, CancellationToken ct)
        {
            if (!await ParentExistsAsync(path, ct).ConfigureAwait(false))
            {
                return (ParentNotFound(), null);
            }
            var added = new Usage { Entries = 1 };
            if (!await TryReserveAsync(added.Bytes, added.Entries, ct).ConfigureAwait(false))
            {
                return (Refused(), null);
            }
            Stream stream;
            try
            {
                stream = await open().ConfigureAwait(false);
            }
            catch
            {
                Usage left = await MeasureAsync(path, CancellationToken.None).ConfigureAwait(false);
                Adjust(added, left);
                throw;
            }
            FileWriter writer = AddWriter(path, 0);
            SynchronizeLength(writer, stream);
            return (ServiceResult.Good, writer);
        }

        /// <summary>
        /// Whether the directory that gets a new entry still exists. A provider may otherwise
        /// create missing directories, which are not counted.
        /// </summary>
        private async ValueTask<bool> ParentExistsAsync(string path, CancellationToken ct)
        {
            string parent = FileSystemDirectoryOperations.GetParentPath(path.TrimEnd('/'));
            return string.IsNullOrEmpty(parent) ||
                await m_provider.GetEntryAsync(parent, ct).ConfigureAwait(false) is { IsDirectory: true };
        }

        /// <summary>
        /// Makes writes that extend a file at, or below, the path wait for the mutation gate, so
        /// the source of a copy cannot outgrow its measurement. The caller holds the gate.
        /// </summary>
        private List<FileWriter> HoldWriters(string path)
        {
            string identity = FileSystemDirectoryOperations.GetPathIdentity(m_provider, path);
            var held = new List<FileWriter>();
            foreach (FileWriter writer in SnapshotWriters().Values)
            {
                if (FileSystemDirectoryOperations.IsSameOrDescendant(m_provider, writer.Path, identity))
                {
                    held.Add(writer);
                }
            }
            SetHeld(held, true);
            return held;
        }

        private void ReleaseWriters(List<FileWriter> held)
        {
            SetHeld(held, false);
        }

        private void SetHeld(List<FileWriter> writers, bool held)
        {
            lock (m_lock)
            {
                foreach (FileWriter writer in writers)
                {
                    writer.Held = held;
                }
            }
        }

        private async ValueTask DeleteAsync(string path, Func<ValueTask> mutate, CancellationToken ct)
        {
            bool measured;
            lock (m_lock)
            {
                measured = m_measured;
            }
            if (!measured)
            {
                await mutate().ConfigureAwait(false);
                return;
            }
            Usage before = await MeasureAsync(path, ct).ConfigureAwait(false);
            try
            {
                await mutate().ConfigureAwait(false);
            }
            catch
            {
                Usage left = await MeasureAsync(path, CancellationToken.None).ConfigureAwait(false);
                Adjust(before, left);
                throw;
            }
            Adjust(before, default);
        }

        private FileWriter AddWriter(string path, long length)
        {
            var writer = new FileWriter(
                path, FileSystemDirectoryOperations.GetPathIdentity(m_provider, path), length);
            lock (m_lock)
            {
                m_writers[writer.Identity] = writer;
            }
            return writer;
        }

        /// <summary>
        /// Takes over the length of the stream. A stream that cannot seek keeps its reservation
        /// unless it was just erased.
        /// </summary>
        private void SynchronizeLength(FileWriter writer, Stream stream, bool erased = false)
        {
            long length;
            try
            {
                if (stream.CanSeek)
                {
                    length = stream.Length;
                }
                else if (erased)
                {
                    length = 0;
                }
                else
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
            {
                return;
            }
            lock (m_lock)
            {
                m_usedBytes = Math.Max(0, m_usedBytes + length - writer.Length);
                writer.Length = length;
            }
        }

        private bool TryGrow(FileWriter writer, long length)
        {
            lock (m_lock)
            {
                if (writer.Held || !TryReserveNoLock(length - writer.Length, 0))
                {
                    return false;
                }
                writer.Length = length;
                return true;
            }
        }

        private bool TryReserveNoLock(long bytes, int entries)
        {
            if (!TracksUsage)
            {
                m_measured = false;
                return true;
            }
            long maxBytes = MaxTotalBytes;
            int maxEntries = MaxTotalEntries;
            if (!m_measured ||
                (bytes > 0 && maxBytes > 0 && bytes > maxBytes - m_usedBytes) ||
                (entries > 0 && maxEntries > 0 && entries > maxEntries - m_usedEntries))
            {
                return false;
            }
            m_usedBytes = Add(m_usedBytes, bytes);
            m_usedEntries = (int)Math.Min(int.MaxValue, (long)m_usedEntries + entries);
            return true;
        }

        /// <summary>
        /// Reserves bytes and entries. The caller holds the mutation gate.
        /// </summary>
        private ValueTask<bool> TryReserveAsync(long bytes, int entries, CancellationToken ct)
        {
            return bytes == 0 && entries == 0
                ? new ValueTask<bool>(true)
                : TryAfterMeasuringAsync(
                    () =>
                    {
                        lock (m_lock)
                        {
                            return TryReserveNoLock(bytes, entries);
                        }
                    },
                    ct);
        }

        /// <summary>
        /// Attempts a reservation and, when it is refused, measures the mount and attempts it again
        /// unless the last measurement is too recent. The caller holds the mutation gate.
        /// </summary>
        private async ValueTask<bool> TryAfterMeasuringAsync(Func<bool> attempt, CancellationToken ct)
        {
            if (attempt())
            {
                return true;
            }
            bool due;
            lock (m_lock)
            {
                // A mount that is slow to measure is measured less often.
                due = !m_measured ||
                    m_timeProvider.GetElapsedTime(m_measuredAt) >=
                        TimeSpan.FromTicks(Math.Max(RescanInterval.Ticks, m_measureDuration.Ticks * 10));
            }
            if (!due)
            {
                return false;
            }
            await MeasureMountAsync(ct).ConfigureAwait(false);
            return attempt();
        }

        /// <summary>
        /// Enumerates the whole mount and replaces the totals. The caller holds the mutation gate.
        /// </summary>
        private async ValueTask MeasureMountAsync(CancellationToken ct)
        {
            Dictionary<string, FileWriter> writers = SnapshotWriters();
            long started = m_timeProvider.GetTimestamp();
            var stored = new HashSet<FileWriter>();
            Usage found = await MeasureTreeAsync(string.Empty, writers, stored, ct).ConfigureAwait(false);
            lock (m_lock)
            {
                // Files open for writing contribute their current length, which includes bytes the
                // stream has not flushed and writes that happened during the enumeration.
                long bytes = found.Bytes;
                foreach (FileWriter writer in writers.Values)
                {
                    bytes = Add(bytes, writer.Length);
                }
                // A provider may store a new file only when it is closed.
                int entries = found.Entries + writers.Count - stored.Count;
                if (found.Failure != null && m_measured)
                {
                    // An incomplete measurement must not release space.
                    bytes = Math.Max(bytes, m_usedBytes);
                    entries = Math.Max(entries, m_usedEntries);
                }
                m_usedBytes = bytes;
                m_usedEntries = entries;
                m_measured = true;
                m_measuredAt = m_timeProvider.GetTimestamp();
                m_measureDuration = m_timeProvider.GetElapsedTime(started, m_measuredAt);
            }
            if (found.Failure != null)
            {
                m_logger.FileStorageMeasurementIncomplete(found.Failure, m_provider.MountName);
            }
        }

        /// <summary>
        /// Measures one file or directory including the directory's contents.
        /// </summary>
        private async ValueTask<Usage> MeasureAsync(string path, CancellationToken ct)
        {
            Dictionary<string, FileWriter> writers = SnapshotWriters();
            FileSystemEntry? entry;
            try
            {
                entry = await m_provider.GetEntryAsync(path, ct).ConfigureAwait(false);
                if (entry == null)
                {
                    return default;
                }
                if (!entry.Value.IsDirectory)
                {
                    var file = new Usage { Entries = 1 };
                    file.AddFile(Math.Max(FindWriter(writers, path)?.Length ?? 0, entry.Value.Length));
                    return file;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return new Usage { Failure = ex };
            }
            Usage tree = await MeasureTreeAsync(path, writers, stored: null, ct).ConfigureAwait(false);
            tree.Entries++;
            return tree;
        }

        /// <summary>
        /// Measures the contents of a directory. Files open for writing are added to
        /// <paramref name="stored"/> instead of counting their bytes. Without it they count the larger
        /// of the written and the stored length, because a provider may store the content on close.
        /// </summary>
        private async ValueTask<Usage> MeasureTreeAsync(
            string path,
            Dictionary<string, FileWriter> writers,
            HashSet<FileWriter>? stored,
            CancellationToken ct)
        {
            Usage usage = default;
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.Count != 0)
            {
                try
                {
                    await foreach (FileSystemEntry entry in m_provider.EnumerateAsync(pending.Pop(), ct)
                        .ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        usage.Entries++;
                        if (entry.IsDirectory)
                        {
                            pending.Push(entry.Path);
                            continue;
                        }
                        FileWriter? writer = FindWriter(writers, entry.Path);
                        if (writer == null)
                        {
                            usage.AddFile(entry.Length);
                        }
                        else if (stored != null)
                        {
                            stored.Add(writer);
                        }
                        else
                        {
                            usage.AddFile(Math.Max(writer.Length, entry.Length));
                        }
                    }
                }
                catch (DirectoryNotFoundException)
                {
                    // Removed outside the server since its parent was enumerated.
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Keep counting the directories that can be enumerated.
                    usage.Failure ??= ex;
                }
            }
            return usage;
        }

        private FileWriter? FindWriter(Dictionary<string, FileWriter> writers, string path)
        {
            return writers.Count != 0 &&
                writers.TryGetValue(
                    FileSystemDirectoryOperations.GetPathIdentity(m_provider, path), out FileWriter? writer)
                ? writer
                : null;
        }

        private Dictionary<string, FileWriter> SnapshotWriters()
        {
            lock (m_lock)
            {
                return new Dictionary<string, FileWriter>(m_writers, StringComparer.Ordinal);
            }
        }

        /// <summary>
        /// Replaces previously counted usage with what is there now. A usage that could not be
        /// measured completely releases nothing.
        /// </summary>
        private void Adjust(Usage counted, Usage actual)
        {
            lock (m_lock)
            {
                if (!m_measured || actual.Failure != null)
                {
                    return;
                }
                m_usedBytes = Math.Max(0, Add(m_usedBytes, actual.Bytes) - counted.Bytes);
                m_usedEntries = (int)Math.Min(
                    int.MaxValue, Math.Max(0, (long)m_usedEntries + actual.Entries - counted.Entries));
            }
        }

        /// <summary>
        /// Drops the totals while no limit needs them, so enabling one measures the mount again.
        /// </summary>
        private void ForgetUsage()
        {
            lock (m_lock)
            {
                m_measured = false;
            }
        }

        private static ServiceResult Refused()
        {
            return ServiceResult.Create(
                StatusCodes.BadResourceUnavailable,
                "The storage limit of the file system was reached.");
        }

        private static ServiceResult ParentNotFound()
        {
            return ServiceResult.Create(StatusCodes.BadNotFound, "The directory does not exist.");
        }

        private static long Add(long left, long right)
        {
            return right > long.MaxValue - left ? long.MaxValue : left + right;
        }

        private static long ValidateLimit(long value)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "A limit cannot be negative.");
            }
            return value;
        }

        /// <summary>
        /// The length of one file that is open for writing.
        /// </summary>
        internal sealed class FileWriter
        {
            /// <summary>
            /// Creates the state of a file with the given current length.
            /// </summary>
            public FileWriter(string path, string identity, long length)
            {
                Path = path;
                Identity = identity;
                m_length = length;
            }

            /// <summary>
            /// Gets the provider path of the file.
            /// </summary>
            public string Path { get; }

            /// <summary>
            /// Gets the path identity of the file.
            /// </summary>
            public string Identity { get; }

            /// <summary>
            /// Gets or sets whether the file cannot grow because it is being copied.
            /// Guarded by the lock of the quota.
            /// </summary>
            public bool Held { get; set; }

            /// <summary>
            /// Gets or sets where the next write starts in a stream that cannot seek. Only the
            /// operation that owns the stream uses it.
            /// </summary>
            public long Position { get; set; }

            /// <summary>
            /// Gets or sets the length counted for the file.
            /// </summary>
            public long Length
            {
                get => Volatile.Read(ref m_length);
                set => Volatile.Write(ref m_length, value);
            }

            private long m_length;
        }

        /// <summary>
        /// The measured contents of a file, a directory or the mount.
        /// </summary>
        private struct Usage
        {
            public long Bytes;
            public int Entries;
            public long LargestFile;

            /// <summary>The first error that kept a part from being measured.</summary>
            public Exception? Failure;

            public void AddFile(long length)
            {
                length = Math.Max(0, length);
                Bytes = Add(Bytes, length);
                LargestFile = Math.Max(LargestFile, length);
            }
        }

        private readonly IFileSystemProvider m_provider;
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;

        /// <summary>Serializes mutations and measurements of the mount.</summary>
        private readonly SemaphoreSlim m_gate = new(1, 1);

        /// <summary>Guards the totals and the open writers; never held across provider calls.</summary>
        private readonly Lock m_lock = new();
        private readonly Dictionary<string, FileWriter> m_writers = new(StringComparer.Ordinal);
        private long m_maxFileSize = DefaultMaxFileSize;
        private long m_maxTotalBytes = DefaultMaxTotalBytes;
        private int m_maxTotalEntries = DefaultMaxTotalEntries;
        private long m_usedBytes;
        private int m_usedEntries;
        private bool m_measured;
        private long m_measuredAt;
        private TimeSpan m_measureDuration;
    }

    /// <summary>
    /// Records measurements of a mounted file system that could not be completed.
    /// </summary>
    internal static partial class FileStorageQuotaLog
    {
        /// <summary>
        /// Reports that a part of the mount could not be enumerated and is not counted.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.FileStorageQuota, Level = LogLevel.Warning,
            Message = "The storage usage of file system {MountName} could not be measured completely. " +
                "Entries that cannot be enumerated do not count towards its limits.")]
        public static partial void FileStorageMeasurementIncomplete(
            this ILogger logger, Exception ex, string mountName);
    }
}
