// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Gds.Server.Database;
using Opc.Ua.Redaction;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// Periodically reads LocalDiscoveryServers and offers the Servers
    /// registered there for registration with the GDS (OPC 10000-12 §6.5.8).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A Server that is new to the GDS becomes a pending entry; the approval
    /// adds it to the <see cref="IApplicationsDatabase"/>. When an imported
    /// Server changes its registration, the change is a pending entry as well.
    /// Records registered or updated with the GDS Methods are never changed.
    /// </para>
    /// <para>
    /// A Server that disappears from its LocalDiscoveryServer is no longer
    /// pending, but an approved record stays until it is unregistered from the
    /// GDS. A LocalDiscoveryServer that cannot be read keeps the entries it
    /// reported last.
    /// </para>
    /// <para>
    /// The <see cref="ApplicationsNodeManager"/> starts and stops the polling.
    /// </para>
    /// </remarks>
    public sealed class LdsRegistrationImporter : ILdsRegistrationImporter, IDisposable
    {
        /// <summary>
        /// Creates the importer.
        /// </summary>
        /// <param name="configuration">The LocalDiscoveryServers to read and the limits.</param>
        /// <param name="database">The database approved Servers are registered with.</param>
        /// <param name="telemetry">The telemetry context.</param>
        /// <exception cref="ArgumentNullException">A parameter is <c>null</c>.</exception>
        /// <exception cref="System.IO.InvalidDataException">The state file is not valid.</exception>
        public LdsRegistrationImporter(
            LdsImportConfiguration configuration,
            IApplicationsDatabase database,
            ITelemetryContext telemetry)
        {
            m_configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            m_database = database ?? throw new ArgumentNullException(nameof(database));
            m_logger = (telemetry ?? throw new ArgumentNullException(nameof(telemetry)))
                .CreateLogger<LdsRegistrationImporter>();
            m_statePath = Utils.ReplaceSpecialFolderNames(configuration.StateStorePath);
            m_state = LdsImportState.Load(m_statePath);
            m_maxRecords = configuration.MaxRecordsPerDiscoveryServer > 0
                ? configuration.MaxRecordsPerDiscoveryServer
                : DefaultMaxRecords;
            m_queryTimeout = TimeSpan.FromMilliseconds(
                configuration.QueryTimeout > 0 ? configuration.QueryTimeout : DefaultQueryTimeout);
            m_pollingInterval = TimeSpan.FromSeconds(
                configuration.PollingInterval > 0
                    ? Math.Min(configuration.PollingInterval, MaxPollingInterval)
                    : DefaultPollingInterval);
        }

        /// <inheritdoc/>
        public ArrayOf<PendingLdsRegistration> PendingRegistrations
        {
            get
            {
                lock (m_lock)
                {
                    return m_pending
                        .OrderBy(p => p.Key, StringComparer.Ordinal)
                        .SelectMany(p => p.Value)
                        .ToArray()
                        .ToArrayOf();
                }
            }
        }

        /// <inheritdoc/>
        public async ValueTask<NodeId> ApproveAsync(
            PendingLdsRegistration registration,
            CancellationToken cancellationToken = default)
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }
            cancellationToken.ThrowIfCancellationRequested();

            ApplicationRecordDataType record;
            lock (m_lock)
            {
                // The registration can change while the administrator reviews
                // it; only the reviewed content is approved.
                PendingLdsRegistration? pending = FindPending(registration);
                ApplicationRecordDataType? existing = FindRecord(registration.ApplicationUri);
                if (pending == null ||
                    (existing?.ApplicationId ?? NodeId.Null) != pending.ApplicationId ||
                    (existing != null && FindImported(existing.ApplicationId) == null))
                {
                    Evaluate(registration.ApplicationUri, null);
                    throw new ServiceResultException(
                        StatusCodes.BadNotFound,
                        "The registration is no longer pending with the reviewed content.");
                }
                try
                {
                    record = Register(pending.Registration, pending.DiscoveryServerUrls[0], existing);
                }
                catch (ArgumentException ex)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidArgument, ex);
                }
                SaveState();
                Evaluate(registration.ApplicationUri, null);
            }
            await NotifyAsync(record, cancellationToken).ConfigureAwait(false);
            return record.ApplicationId;
        }

        /// <inheritdoc/>
        public bool Reject(PendingLdsRegistration registration)
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }
            lock (m_lock)
            {
                if (FindPending(registration) == null)
                {
                    return false;
                }
                m_state.Rejected.Add(new LdsImportState.RejectedRegistration
                {
                    ApplicationUri = registration.ApplicationUri,
                    Fingerprint = registration.Registration.Fingerprint
                });
                SaveState();
                Evaluate(registration.ApplicationUri, null);
                m_logger.RegistrationRejected(registration.ApplicationUri);
                return true;
            }
        }

        /// <inheritdoc/>
        /// <exception cref="ServiceResultException">The GDS has not started.</exception>
        public async ValueTask RefreshAsync(CancellationToken cancellationToken = default)
        {
            ILdsRegistrationReader reader = Reader ?? throw new ServiceResultException(
                StatusCodes.BadInvalidState,
                "The GDS that reads the LocalDiscoveryServers has not started.");

            await m_refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                List<Source> sources = FindSources();
                using var throttle = new SemaphoreSlim(MaxConcurrentReads);
                LdsRegistrationSnapshot?[] snapshots = await Task.WhenAll(
                    sources.Select(s => ReadSourceAsync(reader, s, throttle, cancellationToken)))
                    .ConfigureAwait(false);

                var registered = new List<ApplicationRecordDataType>();
                lock (m_lock)
                {
                    ApplySnapshots(sources, snapshots, registered);
                }
                foreach (ApplicationRecordDataType record in registered)
                {
                    await NotifyAsync(record, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                m_refreshGate.Release();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_shutdown?.Cancel();
            m_shutdown?.Dispose();
            m_shutdown = null;
            m_refreshGate.Dispose();
        }

        /// <summary>
        /// Reads the LocalDiscoveryServers; set by the GDS when it starts.
        /// </summary>
        internal ILdsRegistrationReader? Reader { get; set; }

        /// <summary>
        /// Called after the importer registered or updated a record.
        /// </summary>
        internal Func<ApplicationRecordDataType, CancellationToken, ValueTask>? RecordChanged { get; set; }

        /// <summary>
        /// Starts the polling.
        /// </summary>
        /// <param name="isRunning">Returns whether the GDS serves clients.</param>
        internal void Start(Func<bool> isRunning)
        {
            if (m_polling != null)
            {
                return;
            }
            m_shutdown = new CancellationTokenSource();
            CancellationToken ct = m_shutdown.Token;
            m_polling = Task.Run(() => PollAsync(isRunning, ct), CancellationToken.None);
        }

        /// <summary>
        /// Stops the polling and waits for a read in progress to end.
        /// </summary>
        internal async Task StopAsync()
        {
            Task? polling = m_polling;
            if (polling == null)
            {
                return;
            }
            m_polling = null;
            m_shutdown?.Cancel();
            await polling.ConfigureAwait(false);
            m_shutdown?.Dispose();
            m_shutdown = null;
        }

        /// <summary>
        /// Takes note of a RegisterApplication, UpdateApplication or
        /// UnregisterApplication call: the record now belongs to the caller.
        /// </summary>
        internal void OnRecordMaintained(NodeId applicationId, string? applicationUri)
        {
            lock (m_lock)
            {
                try
                {
                    LdsImportState.ImportedRecord? imported = FindImported(applicationId);
                    if (imported != null)
                    {
                        m_state.Imported.Remove(imported);
                        SaveState();
                    }
                    if (!string.IsNullOrEmpty(applicationUri))
                    {
                        Evaluate(applicationUri!, null);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The Method already succeeded; the next poll evaluates again.
                    m_logger.RefreshFailed(ex);
                }
            }
        }

        private async Task PollAsync(Func<bool> isRunning, CancellationToken ct)
        {
            try
            {
                while (!isRunning())
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                while (true)
                {
                    try
                    {
                        await RefreshAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                    {
                        m_logger.RefreshFailed(ex);
                    }
                    await Task.Delay(m_pollingInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        /// <summary>
        /// The configured LocalDiscoveryServers, then those registered with the GDS.
        /// </summary>
        private List<Source> FindSources()
        {
            var sources = new List<Source>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (string url in m_configuration.DiscoveryServerUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) && known.Add(LdsRegistrationReader.NormalizeUrl(url)))
                {
                    sources.Add(new Source(url, [url]));
                }
            }
            if (!m_configuration.IncludeRegisteredDiscoveryServers)
            {
                return sources;
            }
            foreach (string capability in s_discoveryServerCapabilities)
            {
                uint nextRecordId = 0;
                do
                {
                    uint startingRecordId = nextRecordId;
                    ApplicationDescription[] applications = m_database.QueryApplications(
                        startingRecordId,
                        QueryPageSize,
                        null!,
                        null!,
                        0,
                        null!,
                        [capability],
                        out DateTimeUtc _,
                        out nextRecordId) ?? [];
                    foreach (ApplicationDescription application in applications)
                    {
                        string[] urls = [.. (application.DiscoveryUrls.ToArray() ?? [])
                            .Where(u => !string.IsNullOrEmpty(u))
                            .Take(MaxUrlsPerDiscoveryServer)];
                        if (urls.Length == 0 ||
                            urls.Any(u => known.Contains(LdsRegistrationReader.NormalizeUrl(u))) ||
                            IsImported(application.ApplicationUri))
                        {
                            continue;
                        }
                        foreach (string url in urls)
                        {
                            known.Add(LdsRegistrationReader.NormalizeUrl(url));
                        }
                        sources.Add(new Source(urls[0], urls));
                    }
                    if (nextRecordId <= startingRecordId)
                    {
                        break;
                    }
                }
                while (nextRecordId != 0);
            }
            return sources;
        }

        private bool IsImported(string? applicationUri)
        {
            ApplicationRecordDataType? record = applicationUri == null ? null : FindRecord(applicationUri);
            if (record == null)
            {
                return false;
            }
            lock (m_lock)
            {
                return FindImported(record.ApplicationId) != null;
            }
        }

        /// <summary>
        /// Reads one LocalDiscoveryServer; returns <c>null</c> if it cannot be read.
        /// </summary>
        private async Task<LdsRegistrationSnapshot?> ReadSourceAsync(
            ILdsRegistrationReader reader,
            Source source,
            SemaphoreSlim throttle,
            CancellationToken ct)
        {
            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (string url in source.Urls)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(m_queryTimeout);
                    try
                    {
                        return await reader.ReadAsync(url, m_maxRecords, timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                    {
                        source.Error = ex.Message;
                    }
                }
                return null;
            }
            finally
            {
                throttle.Release();
            }
        }

        /// <summary>
        /// Replaces what the LocalDiscoveryServers reported; called under the lock.
        /// </summary>
        private void ApplySnapshots(
            List<Source> sources,
            LdsRegistrationSnapshot?[] snapshots,
            List<ApplicationRecordDataType> registered)
        {
            for (int ii = 0; ii < sources.Count; ii++)
            {
                Source source = sources[ii];
                Source? previous = m_sources.Find(s => s.Name == source.Name);
                LdsRegistrationSnapshot? snapshot = snapshots[ii];
                if (snapshot == null)
                {
                    source.Failed = true;
                    source.Snapshot = previous?.Snapshot ?? s_emptySnapshot;
                    if (previous?.Failed != true)
                    {
                        m_logger.DiscoveryServerNotRead(source.Name, source.Error);
                    }
                    continue;
                }
                source.Snapshot = snapshot;
                if (previous == null || previous.Failed ||
                    previous.Snapshot.Registrations.Count != snapshot.Registrations.Count)
                {
                    m_logger.DiscoveryServerRead(source.Name, snapshot.Registrations.Count);
                }
                if (snapshot.Skipped > 0 && previous?.Snapshot.Skipped != snapshot.Skipped)
                {
                    m_logger.RegistrationsSkipped(source.Name, snapshot.Skipped);
                }
            }
            m_sources = sources;

            var affected = new HashSet<string>(m_reported.Keys, StringComparer.Ordinal);
            affected.UnionWith(m_pending.Keys);
            m_entries.Clear();
            foreach (Source source in sources)
            {
                foreach (LdsRegistration registration in source.Snapshot.Registrations)
                {
                    affected.Add(registration.ApplicationUri);
                    if (!m_entries.TryGetValue(registration.ApplicationUri, out List<Entry>? entries))
                    {
                        entries = [];
                        m_entries.Add(registration.ApplicationUri, entries);
                    }
                    entries.Add(new Entry(source, registration));
                }
            }

            bool changed = m_state.Imported.RemoveAll(i => !RecordExists(i)) > 0;
            if (!sources.Exists(s => s.Failed))
            {
                changed |= m_state.Rejected.RemoveAll(r =>
                    !m_entries.TryGetValue(r.ApplicationUri, out List<Entry>? entries) ||
                    !entries.Exists(e => e.Registration.Fingerprint == r.Fingerprint)) > 0;
            }
            foreach (string applicationUri in affected)
            {
                Evaluate(applicationUri, registered);
            }
            if (changed || registered.Count > 0)
            {
                SaveState();
            }
        }

        /// <summary>
        /// Decides what to do with an ApplicationUri; called under the lock.
        /// </summary>
        /// <param name="applicationUri">The ApplicationUri.</param>
        /// <param name="registered">Receives the records registered without
        /// approval; <c>null</c> to register none.</param>
        private void Evaluate(string applicationUri, List<ApplicationRecordDataType>? registered)
        {
            m_pending.Remove(applicationUri);
            if (!m_entries.TryGetValue(applicationUri, out List<Entry>? entries))
            {
                m_reported.Remove(applicationUri);
                return;
            }

            bool conflict = entries.Count > 1;
            ApplicationRecordDataType? existing = FindRecord(applicationUri);
            LdsImportState.ImportedRecord? imported =
                existing == null ? null : FindImported(existing.ApplicationId);
            bool matches = existing != null && entries.Exists(e => e.Registration.Matches(existing));
            Report(applicationUri, entries, conflict, existing != null && imported == null && !matches);
            if (matches || (existing != null && imported == null))
            {
                return;
            }

            Entry first = entries[0];
            if (registered != null &&
                m_configuration.AutoApprove &&
                !conflict &&
                !first.Source.Failed &&
                !IsRejected(first.Registration) &&
                (imported != null
                    ? imported.DiscoveryServer == first.Source.Name
                    : m_state.Imported.Count(i => i.DiscoveryServer == first.Source.Name) < m_maxRecords))
            {
                try
                {
                    registered.Add(Register(first.Registration, first.Source.Name, existing));
                    return;
                }
                catch (Exception ex) when (ex is ArgumentException or ServiceResultException)
                {
                    m_logger.RegistrationNotImported(applicationUri, ex.Message);
                }
            }

            var pending = entries
                .Where(e => !IsRejected(e.Registration))
                .GroupBy(e => e.Registration.Fingerprint, StringComparer.Ordinal)
                .Select(g => new PendingLdsRegistration(
                    g.First().Registration,
                    g.Select(e => e.Source.Name).ToArray().ToArrayOf(),
                    existing?.ApplicationId ?? NodeId.Null,
                    conflict))
                .ToList();
            if (pending.Count > 0)
            {
                m_pending.Add(applicationUri, pending);
            }
        }

        /// <summary>
        /// Logs a conflict or a new pending Server once; called under the lock.
        /// </summary>
        private void Report(string applicationUri, List<Entry> entries, bool conflict, bool differs)
        {
            string signature = string.Concat(
                differs ? "D" : "-",
                string.Join("|", entries.Select(e => e.Source.Name + ' ' + e.Registration.Fingerprint)));
            if (m_reported.TryGetValue(applicationUri, out string? reported) && reported == signature)
            {
                return;
            }
            m_reported[applicationUri] = signature;
            string discoveryServers = string.Join(", ", entries.Select(e => e.Source.Name));
            if (conflict)
            {
                m_logger.ApplicationUriConflict(applicationUri, discoveryServers);
            }
            if (differs)
            {
                m_logger.RegisteredRecordDiffers(applicationUri, discoveryServers);
            }
            else if (!conflict)
            {
                m_logger.ServerFoundOnDiscoveryServer(applicationUri, discoveryServers);
            }
        }

        /// <summary>
        /// Writes a registration to the database; called under the lock.
        /// </summary>
        private ApplicationRecordDataType Register(
            LdsRegistration registration,
            string discoveryServer,
            ApplicationRecordDataType? existing)
        {
            ApplicationRecordDataType record = registration.ToRecord(
                existing?.ApplicationId ?? NodeId.Null, existing);
            if (existing == null)
            {
                record.ApplicationId = m_database.RegisterApplication(record);
            }
            else
            {
                m_database.UpdateApplication(record);
                LdsImportState.ImportedRecord? imported = FindImported(existing.ApplicationId);
                if (imported != null)
                {
                    m_state.Imported.Remove(imported);
                }
            }
            m_state.Imported.Add(new LdsImportState.ImportedRecord
            {
                ApplicationId = ToKey(record.ApplicationId),
                DiscoveryServer = discoveryServer
            });
            m_logger.RegistrationImported(registration.ApplicationUri, discoveryServer);
            return record;
        }

        private async ValueTask NotifyAsync(ApplicationRecordDataType record, CancellationToken ct)
        {
            if (RecordChanged != null)
            {
                await RecordChanged(record, ct).ConfigureAwait(false);
            }
        }

        private PendingLdsRegistration? FindPending(PendingLdsRegistration registration)
        {
            return m_pending.TryGetValue(registration.ApplicationUri, out List<PendingLdsRegistration>? pending)
                ? pending.Find(p =>
                    p.Registration.Fingerprint == registration.Registration.Fingerprint &&
                    p.ApplicationId == registration.ApplicationId)
                : null;
        }

        private ApplicationRecordDataType? FindRecord(string applicationUri)
        {
            return m_database.FindApplications(applicationUri)?.FirstOrDefault();
        }

        private LdsImportState.ImportedRecord? FindImported(NodeId applicationId)
        {
            string key = ToKey(applicationId);
            return m_state.Imported.Find(i => i.ApplicationId == key);
        }

        private bool RecordExists(LdsImportState.ImportedRecord imported)
        {
            return NodeId.TryParse(imported.ApplicationId, out NodeId id) &&
                m_database.GetApplication(id.WithNamespaceIndex(m_database.NamespaceIndex)) != null;
        }

        private bool IsRejected(LdsRegistration registration)
        {
            return m_state.Rejected.Exists(r =>
                r.Fingerprint == registration.Fingerprint &&
                r.ApplicationUri == registration.ApplicationUri);
        }

        private void SaveState()
        {
            try
            {
                m_state.Save(m_statePath);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                m_logger.StateNotSaved(ex);
            }
        }

        /// <summary>
        /// The persisted form of an ApplicationId. The NamespaceIndex of the
        /// GDS application namespace can differ after a restart.
        /// </summary>
        private static string ToKey(NodeId applicationId)
        {
            return applicationId.WithNamespaceIndex(0).ToString();
        }

        /// <summary>
        /// A LocalDiscoveryServer and what it reported last.
        /// </summary>
        private sealed class Source(string name, string[] urls)
        {
            public string Name { get; } = name;
            public string[] Urls { get; } = urls;
            public LdsRegistrationSnapshot Snapshot { get; set; } = s_emptySnapshot;
            public bool Failed { get; set; }
            public string Error { get; set; } = string.Empty;
        }

        private sealed record Entry(Source Source, LdsRegistration Registration);

        private const int DefaultMaxRecords = 1000;
        private const int DefaultQueryTimeout = 10_000;
        private const int DefaultPollingInterval = 60;
        private const int MaxPollingInterval = 24 * 60 * 60;
        private const int MaxConcurrentReads = 8;
        private const int MaxUrlsPerDiscoveryServer = 4;
        private const uint QueryPageSize = 1000;
        private static readonly string[] s_discoveryServerCapabilities = ["LDS", "LDS-ME"];
        private static readonly LdsRegistrationSnapshot s_emptySnapshot = new([], 0);

        private readonly LdsImportConfiguration m_configuration;
        private readonly IApplicationsDatabase m_database;
        private readonly ILogger m_logger;
        private readonly string? m_statePath;
        private readonly int m_maxRecords;
        private readonly TimeSpan m_queryTimeout;
        private readonly TimeSpan m_pollingInterval;
        private readonly SemaphoreSlim m_refreshGate = new(1, 1);

        /// <summary>
        /// Guards the state below; never held while a LocalDiscoveryServer is read.
        /// </summary>
        private readonly Lock m_lock = new();
        private readonly LdsImportState m_state;
        private readonly Dictionary<string, List<Entry>> m_entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<PendingLdsRegistration>> m_pending = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> m_reported = new(StringComparer.Ordinal);
        private List<Source> m_sources = [];
        private CancellationTokenSource? m_shutdown;
        private Task? m_polling;
    }

    /// <summary>
    /// Source-generated log messages for the LDS import.
    /// </summary>
    internal static partial class LdsRegistrationImporterLog
    {
        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 0, Level = LogLevel.Information,
            Message = "LDS import: {DiscoveryServer} reports {Count} servers.")]
        public static partial void DiscoveryServerRead(
            this ILogger logger, [NetworkAddress] string discoveryServer, int count);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 1, Level = LogLevel.Warning,
            Message = "LDS import: {DiscoveryServer} could not be read, its last known servers are kept: {Error}")]
        public static partial void DiscoveryServerNotRead(
            this ILogger logger, [NetworkAddress] string discoveryServer, [SensitiveText] string error);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 2, Level = LogLevel.Warning,
            Message = "LDS import: skipped {Count} registrations of {DiscoveryServer} that are invalid or " +
                "over the limit.")]
        public static partial void RegistrationsSkipped(
            this ILogger logger, [NetworkAddress] string discoveryServer, int count);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 3, Level = LogLevel.Information,
            Message = "LDS import: found server {ApplicationUri} on {DiscoveryServers}.")]
        public static partial void ServerFoundOnDiscoveryServer(
            this ILogger logger, [ApplicationIdentity] string applicationUri, [NetworkAddress] string discoveryServers);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 4, Level = LogLevel.Warning,
            Message = "LDS import: ApplicationUri conflict, {ApplicationUri} is registered with several " +
                "LocalDiscoveryServers ({DiscoveryServers}). An administrator must resolve it.")]
        public static partial void ApplicationUriConflict(
            this ILogger logger, [ApplicationIdentity] string applicationUri, [NetworkAddress] string discoveryServers);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 5, Level = LogLevel.Warning,
            Message = "LDS import: the GDS record of {ApplicationUri} differs from its registration with " +
                "{DiscoveryServers}. The record was not imported and is not changed.")]
        public static partial void RegisteredRecordDiffers(
            this ILogger logger, [ApplicationIdentity] string applicationUri, [NetworkAddress] string discoveryServers);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 6, Level = LogLevel.Information,
            Message = "LDS import: registered {ApplicationUri} from {DiscoveryServer} with the GDS.")]
        public static partial void RegistrationImported(
            this ILogger logger, [ApplicationIdentity] string applicationUri, [NetworkAddress] string discoveryServer);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 7, Level = LogLevel.Warning,
            Message = "LDS import: {ApplicationUri} could not be registered without approval: {Error}")]
        public static partial void RegistrationNotImported(
            this ILogger logger, [ApplicationIdentity] string applicationUri, [SensitiveText] string error);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 8, Level = LogLevel.Information,
            Message = "LDS import: an administrator rejected {ApplicationUri}.")]
        public static partial void RegistrationRejected(
            this ILogger logger, [ApplicationIdentity] string applicationUri);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 9, Level = LogLevel.Error,
            Message = "LDS import: the state could not be saved.")]
        public static partial void StateNotSaved(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 10, Level = LogLevel.Error,
            Message = "LDS import: refresh failed, it is repeated at the next interval.")]
        public static partial void RefreshFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 11, Level = LogLevel.Error,
            Message = "LDS import: could not be started. The GDS runs without it.")]
        public static partial void ImportNotStarted(this ILogger logger, Exception exception);
    }
}
