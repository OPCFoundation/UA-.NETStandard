// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua.Lds.Server
{
    /// <summary>
    /// Thread-safe in-memory database of servers registered with the LDS plus
    /// network records advertised via LDS-ME.
    /// </summary>
    /// <remarks>
    /// Per OPC UA Part 12 §6.4.5.1, registered servers should re-register
    /// periodically; entries are pruned when they have not been refreshed
    /// within <see cref="RegistrationLifetime"/>. mDNS-observed records
    /// follow their own TTL via <see cref="MulticastRecordLifetime"/>.
    /// With a persistence path, the registrations are saved and restored when the
    /// store is created again. A registration with a semaphore file is restored while
    /// the file exists (Part 4 §7.31); any other registration keeps the time of its
    /// last register call, so a restart does not extend its lifetime, and gets network
    /// records only when the server registers again.
    /// </remarks>
    public sealed class RegisteredServerStore : IRegisteredServerStore
    {
        private readonly SemaphoreSlim m_lock = new(1, 1);

        private readonly Dictionary<string, RegistrationEntry> m_byUri
            = new(StringComparer.Ordinal);

        private readonly List<ServerOnNetworkRecord> m_records = [];
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;

        /// <summary>File system for validated local semaphore paths.</summary>
        private readonly IFileSystem m_fileSystem;

        /// <summary>File that keeps the registrations, or null.</summary>
        private readonly string? m_persistencePath;

        /// <summary>Content of the persistence file, to write only when it changes.</summary>
        private byte[] m_persisted = [];
        private bool m_persistFailed;

        /// <summary>
        /// A refreshed registration is saved when its saved time is a tenth of the
        /// lifetime old.
        /// </summary>
        private const int kRefreshSavesPerLifetime = 10;

        private uint m_nextRecordId = 1;
        private DateTime m_lastCounterResetTime;
        private readonly Lock m_pruneTimerLock = new();
        private ITimer? m_pruneTimer;
        private int m_pruneTimerLeases;
        private bool m_pruneTimerPinned;
        private bool m_disposed;

        /// <summary>
        /// Creates a new in-memory store.
        /// </summary>
        /// <param name="logger">Optional logger; defaults to a null logger.</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/> used for the
        /// background prune timer and registration timestamps. Defaults to
        /// <see cref="TimeProvider.System"/> when <c>null</c>.</param>
        public RegisteredServerStore(ILogger? logger = null, TimeProvider? timeProvider = null)
            : this(logger, timeProvider, LocalFileSystem.Instance)
        {
        }

        /// <summary>
        /// Creates a store with an injectable file system for local semaphore checks.
        /// </summary>
        /// <param name="logger">Optional logger.</param>
        /// <param name="timeProvider">Optional clock and timer provider.</param>
        /// <param name="fileSystem">File system used only after semaphore path validation.</param>
        /// <exception cref="ArgumentNullException"><paramref name="fileSystem"/> is null.</exception>
        public RegisteredServerStore(ILogger? logger, TimeProvider? timeProvider, IFileSystem fileSystem)
        {
            m_fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            m_logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_lastCounterResetTime = m_timeProvider.GetUtcNow().UtcDateTime;
        }

        /// <summary>
        /// Creates a store that keeps the registrations in a persistent file and
        /// restores them from it. Registrations without a semaphore file (Part 4 §7.31)
        /// that are older than the default <see cref="RegistrationLifetime"/> are dropped.
        /// </summary>
        /// <param name="logger">Optional logger.</param>
        /// <param name="timeProvider">Optional clock and timer provider.</param>
        /// <param name="fileSystem">File system used for the persistence file and for
        /// semaphore checks after path validation.</param>
        /// <param name="persistencePath">Path of the persistence file. It is created with
        /// the first registration. An unreadable file is logged and the store starts
        /// empty.</param>
        /// <exception cref="ArgumentNullException"><paramref name="fileSystem"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="persistencePath"/> is null or empty.</exception>
        public RegisteredServerStore(
            ILogger? logger,
            TimeProvider? timeProvider,
            IFileSystem fileSystem,
            string persistencePath)
            : this(logger, timeProvider, fileSystem)
        {
            if (string.IsNullOrEmpty(persistencePath))
            {
                throw new ArgumentException("The persistence path must be set.", nameof(persistencePath));
            }

            m_persistencePath = persistencePath;
            m_persisted = SerializePersistentRegistrations();
            LoadPersistentRegistrations(persistencePath);
        }

        /// <summary>
        /// Lifetime for explicit RegisterServer registrations. After this period
        /// without a refresh, the registration is considered stale and removed.
        /// Default: 10 minutes (informational guidance from Part 12; servers in
        /// practice re-register every 30 seconds).
        /// </summary>
        public TimeSpan RegistrationLifetime { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// TTL for mDNS-observed network records. Defaults to 75 seconds, which
        /// matches the standard mDNS service-record TTL.
        /// </summary>
        public TimeSpan MulticastRecordLifetime { get; set; } = TimeSpan.FromSeconds(75);

        /// <summary>
        /// Most recent time the network record id counter was reset. Exposed via
        /// <see cref="ServerOnNetworkRecord"/> queries for client cursor logic.
        /// </summary>
        public DateTime LastCounterResetTime
        {
            get
            {
                m_lock.Wait();
                try
                {
                    return m_lastCounterResetTime;
                }
                finally
                {
                    m_lock.Release();
                }
            }
        }

        /// <summary>
        /// Test/diagnostic helper: snapshot of all current registrations.
        /// </summary>
        public IReadOnlyList<RegistrationEntry> Snapshot()
        {
            m_lock.Wait();
            try
            {
                return [.. m_byUri.Values.Select(Clone)];
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Test/diagnostic helper: snapshot of all current network records.
        /// </summary>
        public IReadOnlyList<ServerOnNetworkRecord> SnapshotNetworkRecords()
        {
            m_lock.Wait();
            try
            {
                return m_records.ConvertAll(Clone);
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Starts the background pruning timer. Tests typically skip this and
        /// drive prune deterministically via <see cref="Prune(DateTime)"/>.
        /// </summary>
        public void StartPruneTimer(TimeSpan? interval = null)
        {
            lock (m_pruneTimerLock)
            {
                StartPruneTimerCore(interval);
                m_pruneTimerPinned = true;
            }
        }

        /// <summary>
        /// Starts the background pruning timer until the returned lease is disposed.
        /// The timer keeps running while another lease is held, and after
        /// <see cref="StartPruneTimer"/> was called.
        /// </summary>
        internal IDisposable AcquirePruneTimer()
        {
            lock (m_pruneTimerLock)
            {
                StartPruneTimerCore(interval: null);
                m_pruneTimerLeases++;
            }
            return new PruneTimerLease(this);
        }

        private void ReleasePruneTimer()
        {
            lock (m_pruneTimerLock)
            {
                if (--m_pruneTimerLeases == 0 && !m_pruneTimerPinned)
                {
                    m_pruneTimer?.Dispose();
                    m_pruneTimer = null;
                }
            }
        }

        private void StartPruneTimerCore(TimeSpan? interval)
        {
            TimeSpan tick = interval ?? TimeSpan.FromSeconds(30);
            ITimer timer = m_timeProvider.CreateTimer(_ =>
            {
                try
                {
                    Prune(m_timeProvider.GetUtcNow().UtcDateTime);
                }
                catch (Exception ex)
                {
                    m_logger.RegisteredServerStorePruneFailed(ex);
                }
            }, null, tick, tick);
            m_pruneTimer?.Dispose();
            m_pruneTimer = timer;
        }

        /// <summary>
        /// Adds, updates, or removes a registration based on
        /// <paramref name="server"/>'s state. Returns the live registration
        /// (post-merge) or <c>null</c> if it was removed.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="server"/> is null.</exception>
        /// <exception cref="ServiceResultException">The semaphore path is not a local absolute file path.</exception>
        /// <remarks>
        /// Callers accepting protocol requests must independently enforce peer locality, as this store has no
        /// transport context. <see cref="LdsServer"/> permits semaphores only for observed loopback peers.
        /// </remarks>
        public async Task<RegistrationEntry?> RegisterAsync(
            RegisteredServer server,
            MdnsDiscoveryConfiguration? mdnsConfig,
            CancellationToken cancellationToken = default)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }

            // Validate even offline registrations, and never pass the unvalidated DTO path to I/O.
            string? semaphoreFilePath = server.SemaphoreFilePath;
            if (!LocalSemaphorePath.IsValid(semaphoreFilePath))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument);
            }

            await m_lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string uri = server.ServerUri!;

                // Part 4 §7.31: when a semaphore file is provided the isOnline flag is
                // ignored, the registration lasts while the file exists; a specified
                // but missing file removes the registration.
                bool hasSemaphore = !string.IsNullOrEmpty(semaphoreFilePath);
                bool semaphoreValid = !hasSemaphore || SemaphoreExists(semaphoreFilePath);
                bool online = hasSemaphore ? semaphoreValid : server.IsOnline;

                if (!online)
                {
                    if (m_byUri.Remove(uri))
                    {
                        m_logger.LdsRemovedRegistration(uri, server.IsOnline, semaphoreValid);
                    }
                    RemoveNetworkRecordsForUriCore(uri);
                    PersistCore();
                    return null;
                }

                bool changed = !m_byUri.TryGetValue(uri, out RegistrationEntry? entry);
                if (changed)
                {
                    entry = new RegistrationEntry { ServerUri = uri };
                    m_byUri[uri] = entry;
                }

                List<LocalizedText> names = server.ServerNames.IsNull
                    ? []
                    : server.ServerNames.ToList();
                List<string> urls = server.DiscoveryUrls.IsNull
                    ? []
                    : server.DiscoveryUrls.ToList();
                changed |= entry!.ProductUri != server.ProductUri ||
                    !SameNames(entry.ServerNames, names) ||
                    entry.ServerType != server.ServerType ||
                    entry.GatewayServerUri != server.GatewayServerUri ||
                    !entry.DiscoveryUrls.SequenceEqual(urls) ||
                    entry.SemaphoreFilePath != semaphoreFilePath;

                entry.ProductUri = server.ProductUri;
                entry.ServerNames = names;
                entry.ServerType = server.ServerType;
                entry.GatewayServerUri = server.GatewayServerUri;
                entry.DiscoveryUrls = urls;
                entry.SemaphoreFilePath = semaphoreFilePath;
                entry.IsOnline = true;
                entry.LastSeenUtc = m_timeProvider.GetUtcNow().UtcDateTime;

                if (mdnsConfig != null)
                {
                    List<string> capabilities = mdnsConfig.ServerCapabilities.IsNull
                        ? []
                        : mdnsConfig.ServerCapabilities.ToList();
                    changed |= !entry.HasMdnsConfiguration ||
                        entry.MdnsServerName != mdnsConfig.MdnsServerName ||
                        !entry.ServerCapabilities.SequenceEqual(capabilities);
                    entry.HasMdnsConfiguration = true;
                    entry.MdnsServerName = mdnsConfig.MdnsServerName;
                    entry.ServerCapabilities = capabilities;

                    UpdateNetworkRecordsCore(entry);
                }
                else if (entry.HasMdnsConfiguration)
                {
                    // refresh the LastSeen of the mDNS records, or add them again after a restart
                    UpdateNetworkRecordsCore(entry);
                }

                changed |= SaveRefreshesCore(RegistrationLifetime.Ticks / kRefreshSavesPerLifetime);
                if (changed || m_persistFailed)
                {
                    PersistCore();
                }
                return Clone(entry);
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Returns translated <see cref="ApplicationDescription"/> entries for
        /// every active registration whose ServerUri passes <paramref name="serverUriFilter"/>.
        /// </summary>
        public IList<ApplicationDescription> Find(
            ICollection<string> serverUriFilter,
            ICollection<string> requestedLocaleIds)
        {
            m_lock.Wait();
            try
            {
                var result = new List<ApplicationDescription>(m_byUri.Count);
                foreach (RegistrationEntry e in m_byUri.Values)
                {
                    if (serverUriFilter is { Count: > 0 } &&
                        !serverUriFilter.Contains(e.ServerUri))
                    {
                        continue;
                    }

                    // Part 4 §7.31: the Discovery Server checks that the semaphore file
                    // exists before it returns the ApplicationDescription (the prune
                    // timer removes the registration later).
                    if (!SemaphoreExists(e.SemaphoreFilePath))
                    {
                        continue;
                    }

                    LocalizedText name = SelectName(e.ServerNames, requestedLocaleIds);

                    result.Add(new ApplicationDescription
                    {
                        ApplicationUri = e.ServerUri,
                        ProductUri = e.ProductUri,
                        ApplicationName = name,
                        ApplicationType = e.ServerType,
                        GatewayServerUri = e.GatewayServerUri,
                        DiscoveryUrls = [.. e.DiscoveryUrls]
                    });
                }
                return result;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Returns paginated <see cref="ServerOnNetwork"/> records honoring
        /// <paramref name="startingRecordId"/>, <paramref name="maxRecordsToReturn"/>,
        /// and <paramref name="serverCapabilityFilter"/>.
        /// </summary>
        public (IList<ServerOnNetwork> records, DateTime lastCounterResetTime) ListOnNetwork(
            uint startingRecordId,
            uint maxRecordsToReturn,
            ICollection<string> serverCapabilityFilter)
        {
            m_lock.Wait();
            try
            {
                IEnumerable<ServerOnNetworkRecord> source = m_records
                    .Where(r => r.RecordId > startingRecordId)
                    .OrderBy(r => r.RecordId);

                if (serverCapabilityFilter is { Count: > 0 })
                {
                    source = source.Where(r =>
                        serverCapabilityFilter.All(cap => r.ServerCapabilities.Contains(cap)));
                }

                if (maxRecordsToReturn > 0)
                {
                    source = source.Take((int)maxRecordsToReturn);
                }

                IList<ServerOnNetwork> dto = [.. source
                    .Select(r => new ServerOnNetwork
                    {
                        RecordId = r.RecordId,
                        ServerName = r.ServerName,
                        DiscoveryUrl = r.DiscoveryUrl,
                        ServerCapabilities = [.. r.ServerCapabilities]
                    })];

                return (dto, m_lastCounterResetTime);
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Adds or refreshes mDNS-observed peer records. Called by
        /// <see cref="MulticastDiscovery"/> when service discoveries occur.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="discoveryUrl"/> is null or empty.</exception>
        public void UpsertMulticastRecord(
            string? serverUri,
            string serverName,
            string discoveryUrl,
            IEnumerable<string> capabilities)
        {
            if (string.IsNullOrEmpty(discoveryUrl))
            {
                throw new ArgumentException("DiscoveryUrl must be provided.", nameof(discoveryUrl));
            }

            m_lock.Wait();
            try
            {
                ServerOnNetworkRecord? existing = m_records.FirstOrDefault(r =>
                    r.ObservedViaMulticast &&
                    string.Equals(r.DiscoveryUrl, discoveryUrl, StringComparison.Ordinal));

                if (existing != null)
                {
                    existing.LastSeenUtc = m_timeProvider.GetUtcNow().UtcDateTime;
                    existing.ServerName = serverName;
                    existing.ServerCapabilities = capabilities?.ToList() ?? [];
                    return;
                }

                m_records.Add(new ServerOnNetworkRecord
                {
                    RecordId = m_nextRecordId++,
                    ServerUri = serverUri,
                    ServerName = serverName,
                    DiscoveryUrl = discoveryUrl,
                    ServerCapabilities = capabilities?.ToList() ?? [],
                    LastSeenUtc = m_timeProvider.GetUtcNow().UtcDateTime,
                    ObservedViaMulticast = true
                });
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Removes stale registrations and stale mDNS-observed records.
        /// </summary>
        public void Prune(DateTime nowUtc)
        {
            m_lock.Wait();
            try
            {
                var staleUris = m_byUri.Values
                    .Where(e =>
                        !SemaphoreExists(e.SemaphoreFilePath) ||
                        // Part 4 §7.31: a registration backed by a semaphore file lasts as long
                        // as the file exists, the server is not expected to re-register.
                        (string.IsNullOrEmpty(e.SemaphoreFilePath) &&
                            nowUtc - e.LastSeenUtc > RegistrationLifetime))
                    .Select(e => e.ServerUri)
                    .ToList();

                foreach (string uri in staleUris)
                {
                    m_byUri.Remove(uri);
                    RemoveNetworkRecordsForUriCore(uri);
                }
                PersistCore();

                m_records.RemoveAll(r =>
                    r.ObservedViaMulticast &&
                    nowUtc - r.LastSeenUtc > MulticastRecordLifetime);
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Test seam: directly insert a registration without protocol validation.
        /// Used by the LdsTestFixture to deterministically populate state.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="entry"/> is null.</exception>
        /// <exception cref="ArgumentException">The <see cref="RegistrationEntry.ServerUri"/> of <paramref name="entry"/> is null or empty.</exception>
        internal void SeedRegistration(RegistrationEntry entry)
        {
            if (entry == null)
            {
                throw new ArgumentNullException(nameof(entry));
            }
            if (string.IsNullOrEmpty(entry.ServerUri))
            {
                throw new ArgumentException("ServerUri must be set.", nameof(entry));
            }

            m_lock.Wait();
            try
            {
                m_byUri[entry.ServerUri] = entry;
                if (!string.IsNullOrEmpty(entry.MdnsServerName) &&
                    entry.ServerCapabilities is { Count: > 0 })
                {
                    UpdateNetworkRecordsCore(entry);
                }
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Test seam: drop all state and reset counters.
        /// </summary>
        internal void Clear()
        {
            m_lock.Wait();
            try
            {
                m_byUri.Clear();
                m_records.Clear();
                m_nextRecordId = 1;
                m_lastCounterResetTime = m_timeProvider.GetUtcNow().UtcDateTime;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            m_pruneTimer?.Dispose();

            // an orderly stop keeps the exact time of every last register call.
            m_lock.Wait();
            try
            {
                SaveRefreshesCore(1);
                PersistCore();
            }
            finally
            {
                m_lock.Release();
            }
            m_lock.Dispose();
        }

        /// <summary>
        /// Restores the saved registrations that are still valid and removes the
        /// others from the persistence file.
        /// </summary>
        private void LoadPersistentRegistrations(string path)
        {
            PersistentRegistrations? document;
            try
            {
                if (!m_fileSystem.Exists(path))
                {
                    return;
                }

                using var buffer = new MemoryStream();
                using (Stream input = m_fileSystem.OpenRead(path))
                {
                    input.CopyTo(buffer);
                }
                byte[] content = buffer.ToArray();
                document = JsonSerializer.Deserialize(
                    content, PersistentRegistrationsJsonContext.Default.PersistentRegistrations);
                m_persisted = content;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                m_logger.LdsLoadRegistrationsFailed(ex, path);
                return;
            }

            DateTime now = m_timeProvider.GetUtcNow().UtcDateTime;
            foreach (PersistentRegistration? saved in document?.Registrations ?? [])
            {
                // SemaphoreExists rejects an unsafe path before it accesses the file system.
                if (saved == null ||
                    string.IsNullOrEmpty(saved.ServerUri) ||
                    !SemaphoreExists(saved.SemaphoreFilePath))
                {
                    continue;
                }

                bool hasSemaphore = !string.IsNullOrEmpty(saved.SemaphoreFilePath);
                DateTime lastSeen = now;
                if (!hasSemaphore)
                {
                    // the restart does not extend the lifetime. An entry without a time
                    // cannot be aged, and a time in the future (the clock was set back)
                    // must not keep the registration longer than a new one.
                    if (saved.LastSeenUtc is not { } savedLastSeen)
                    {
                        continue;
                    }
                    lastSeen = savedLastSeen.UtcDateTime;
                    if (lastSeen > now)
                    {
                        lastSeen = now;
                    }
                    if (now - lastSeen > RegistrationLifetime)
                    {
                        continue;
                    }
                }

                var entry = new RegistrationEntry
                {
                    ServerUri = saved.ServerUri!,
                    ProductUri = saved.ProductUri,
                    ServerNames = [.. (saved.ServerNames ?? [])
                        .Where(n => n != null)
                        .Select(n => new LocalizedText(n!.Locale, n.Text))],
                    ServerType = (ApplicationType)saved.ServerType,
                    GatewayServerUri = saved.GatewayServerUri,
                    DiscoveryUrls = [.. (saved.DiscoveryUrls ?? []).OfType<string>()],
                    SemaphoreFilePath = saved.SemaphoreFilePath,
                    IsOnline = true,
                    LastSeenUtc = lastSeen,
                    SavedLastSeenUtc = lastSeen,
                    HasMdnsConfiguration = saved.HasMdnsConfiguration,
                    MdnsServerName = saved.MdnsServerName,
                    ServerCapabilities = [.. (saved.ServerCapabilities ?? []).OfType<string>()]
                };
                m_byUri[entry.ServerUri] = entry;

                // without a semaphore file it is not known that the server still runs, so
                // it is announced on the network only when it registers again.
                if (hasSemaphore && entry.HasMdnsConfiguration)
                {
                    UpdateNetworkRecordsCore(entry);
                }
            }

            PersistCore();
        }

        /// <summary>
        /// Takes over the times of the last register calls for saving once one of them is
        /// <paramref name="minimumTicks"/> newer than the saved one. This limits the
        /// writes for servers that only refresh their registration; an LDS that is not
        /// stopped orderly can lose this part of a registration's lifetime.
        /// </summary>
        private bool SaveRefreshesCore(long minimumTicks)
        {
            if (m_persistencePath == null ||
                !m_byUri.Values.Any(e =>
                    Math.Abs((e.LastSeenUtc - e.SavedLastSeenUtc).Ticks) >= minimumTicks))
            {
                return false;
            }

            bool changed = false;
            foreach (RegistrationEntry entry in m_byUri.Values)
            {
                changed |= string.IsNullOrEmpty(entry.SemaphoreFilePath) &&
                    entry.SavedLastSeenUtc != entry.LastSeenUtc;
                entry.SavedLastSeenUtc = entry.LastSeenUtc;
            }
            return changed;
        }

        private static bool SameNames(IList<LocalizedText> left, List<LocalizedText> right)
        {
            if (left.Count != right.Count)
            {
                return false;
            }
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].Locale != right[i].Locale || left[i].Text != right[i].Text)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Saves the registrations when they changed. A failure is
        /// logged and retried with the next change or prune, it does not fail the caller.
        /// </summary>
        private void PersistCore()
        {
            if (m_persistencePath == null)
            {
                return;
            }

            byte[] content = SerializePersistentRegistrations();
            if (content.AsSpan().SequenceEqual(m_persisted))
            {
                m_persistFailed = false;
                return;
            }

            try
            {
                // stage the content so that an interrupted write keeps the previous file.
                string stagedPath = m_persistencePath + ".tmp";
                using (Stream output = m_fileSystem.OpenWrite(stagedPath))
                {
                    output.Write(content, 0, content.Length);
                    output.Flush();
                }
                m_fileSystem.Replace(stagedPath, m_persistencePath);
                m_persisted = content;
                m_persistFailed = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                m_persistFailed = true;
                m_logger.LdsSaveRegistrationsFailed(ex, m_persistencePath);
            }
        }

        private byte[] SerializePersistentRegistrations()
        {
            var document = new PersistentRegistrations
            {
                Registrations = [.. m_byUri.Values
                    .OrderBy(e => e.ServerUri, StringComparer.Ordinal)
                    .Select(e => new PersistentRegistration
                    {
                        ServerUri = e.ServerUri,
                        ProductUri = e.ProductUri,
                        ServerNames = [.. e.ServerNames
                            .Select(n => new PersistentServerName { Locale = n.Locale, Text = n.Text })],
                        ServerType = (int)e.ServerType,
                        GatewayServerUri = e.GatewayServerUri,
                        DiscoveryUrls = [.. e.DiscoveryUrls],
                        SemaphoreFilePath = e.SemaphoreFilePath,
                        LastSeenUtc = string.IsNullOrEmpty(e.SemaphoreFilePath)
                            ? new DateTimeOffset(DateTime.SpecifyKind(e.SavedLastSeenUtc, DateTimeKind.Utc))
                            : null,
                        HasMdnsConfiguration = e.HasMdnsConfiguration,
                        MdnsServerName = e.MdnsServerName,
                        ServerCapabilities = [.. e.ServerCapabilities]
                    })]
            };
            return JsonSerializer.SerializeToUtf8Bytes(
                document, PersistentRegistrationsJsonContext.Default.PersistentRegistrations);
        }

        /// <summary>
        /// Checks a captured path, rejecting unsafe stored/loaded entries before any file system call.
        /// </summary>
        private bool SemaphoreExists(string? path)
        {
            return string.IsNullOrEmpty(path) ||
                (LocalSemaphorePath.IsValid(path) && m_fileSystem.Exists(path));
        }

        private void UpdateNetworkRecordsCore(RegistrationEntry entry)
        {
            // Replace any prior records for this ServerUri originating from
            // explicit registration (preserve mDNS-observed records).
            m_records.RemoveAll(r =>
                !r.ObservedViaMulticast &&
                string.Equals(r.ServerUri, entry.ServerUri, StringComparison.Ordinal));

            foreach (string url in entry.DiscoveryUrls)
            {
                LocalizedText firstName = entry.ServerNames.Count > 0
                    ? entry.ServerNames[0]
                    : LocalizedText.Null;

                m_records.Add(new ServerOnNetworkRecord
                {
                    RecordId = m_nextRecordId++,
                    ServerUri = entry.ServerUri,
                    ServerName = entry.MdnsServerName ?? firstName.Text,
                    DiscoveryUrl = url,
                    ServerCapabilities = [.. entry.ServerCapabilities],
                    LastSeenUtc = m_timeProvider.GetUtcNow().UtcDateTime,
                    ObservedViaMulticast = false
                });
            }
        }

        /// <summary>
        /// Lexical, platform-independent rejection of network/device syntax, followed by native absolute-path checks.
        /// Does not resolve paths, expand variables, or access the file system.
        /// </summary>
        internal static class LocalSemaphorePath
        {
            /// <summary>
            /// Accepts an absent semaphore or an ordinary fully qualified native file path.
            /// </summary>
            internal static bool IsValid(string? path)
            {
                if (string.IsNullOrEmpty(path))
                {
                    return true;
                }

                // Check both separators on every platform: Path APIs on Unix do not recognize Windows UNC/device paths.
                if (char.IsWhiteSpace(path[0]) ||
                    (IsSeparator(path[0]) && (path.Length < 2 || IsSeparator(path[1]))))
                {
                    return false;
                }

                int start;
                if (Path.DirectorySeparatorChar == '\\')
                {
                    if (path.Length < 4 ||
                        !((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) ||
                        path[1] != ':' ||
                        !IsSeparator(path[2]))
                    {
                        return false;
                    }
                    start = 3;
                }
                else
                {
                    if (path[0] != '/' || path.Contains('\\', StringComparison.Ordinal))
                    {
                        return false;
                    }
                    start = 1;
                }

                foreach (char ch in path.AsSpan(start))
                {
                    if (char.IsControl(ch) || ch is ':' or '"' or '<' or '>' or '|' or '?' or '*')
                    {
                        return false;
                    }
                }

                foreach (string component in path.Substring(start).Split(['\\', '/']))
                {
                    if (component.Length == 0 ||
                        component[^1] is '.' or ' ' ||
                        char.IsWhiteSpace(component[0]))
                    {
                        return false;
                    }

                    string name = component.Split('.')[0].TrimEnd(' ');
                    if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                        (name.Length == 4 &&
                            (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                                name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                            (name[3] is (>= '1' and <= '9') or '¹' or '²' or '³')))
                    {
                        return false;
                    }
                }

                return true;
            }

            /// <summary>
            /// Recognizes either Windows path separator regardless of the current platform.
            /// </summary>
            private static bool IsSeparator(char value)
            {
                return value is '\\' or '/';
            }
        }

        /// <summary>
        /// One user of the background pruning timer.
        /// </summary>
        private sealed class PruneTimerLease : IDisposable
        {
            public PruneTimerLease(RegisteredServerStore store)
            {
                m_store = store;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref m_store, null)?.ReleasePruneTimer();
            }

            private RegisteredServerStore? m_store;
        }

        private void RemoveNetworkRecordsForUriCore(string serverUri)
        {
            m_records.RemoveAll(r =>
                !r.ObservedViaMulticast &&
                string.Equals(r.ServerUri, serverUri, StringComparison.Ordinal));
        }

        private static LocalizedText SelectName(
            IList<LocalizedText> names,
            ICollection<string> requestedLocaleIds)
        {
            if (names == null || names.Count == 0)
            {
                return new LocalizedText(string.Empty);
            }

            if (requestedLocaleIds is { Count: > 0 })
            {
                foreach (string locale in requestedLocaleIds)
                {
                    LocalizedText match = names.FirstOrDefault(n =>
                        string.Equals(n.Locale, locale, StringComparison.OrdinalIgnoreCase));
                    if (!match.IsNullOrEmpty)
                    {
                        return match;
                    }
                }
            }

            return names[0];
        }

        private static RegistrationEntry Clone(RegistrationEntry e)
        {
            return new()
            {
                ServerUri = e.ServerUri,
                ProductUri = e.ProductUri,
                ServerNames = [.. e.ServerNames],
                ServerType = e.ServerType,
                GatewayServerUri = e.GatewayServerUri,
                DiscoveryUrls = [.. e.DiscoveryUrls],
                SemaphoreFilePath = e.SemaphoreFilePath,
                IsOnline = e.IsOnline,
                LastSeenUtc = e.LastSeenUtc,
                ServerCapabilities = [.. e.ServerCapabilities],
                MdnsServerName = e.MdnsServerName,
                HasMdnsConfiguration = e.HasMdnsConfiguration
            };
        }

        private static ServerOnNetworkRecord Clone(ServerOnNetworkRecord r)
        {
            return new()
            {
                RecordId = r.RecordId,
                ServerUri = r.ServerUri,
                ServerName = r.ServerName,
                DiscoveryUrl = r.DiscoveryUrl,
                ServerCapabilities = [.. r.ServerCapabilities],
                LastSeenUtc = r.LastSeenUtc,
                ObservedViaMulticast = r.ObservedViaMulticast
            };
        }
    }

    internal static partial class RegisteredServerStoreLog
    {
        [LoggerMessage(EventId = LdsServerEventIds.RegisteredServerStore + 0, Level = LogLevel.Warning,
            Message = "RegisteredServerStore prune failed.")]
        public static partial void RegisteredServerStorePruneFailed(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = LdsServerEventIds.RegisteredServerStore + 1, Level = LogLevel.Information,
            Message = "LDS: removed registration for {Uri} (IsOnline={Online}, SemaphoreOk={Sem}).")]
        public static partial void LdsRemovedRegistration(
            this ILogger logger,
            [ApplicationIdentity] string uri,
            bool online,
            bool sem);

        [LoggerMessage(EventId = LdsServerEventIds.RegisteredServerStore + 2, Level = LogLevel.Warning,
            Message = "LDS: cannot read the saved registrations from {Path}; starting without them.")]
        public static partial void LdsLoadRegistrationsFailed(
            this ILogger logger,
            Exception ex,
            [FilePath] string path);

        [LoggerMessage(EventId = LdsServerEventIds.RegisteredServerStore + 3, Level = LogLevel.Warning,
            Message = "LDS: cannot save the registrations to {Path}.")]
        public static partial void LdsSaveRegistrationsFailed(
            this ILogger logger,
            Exception ex,
            [FilePath] string path);
    }
}
