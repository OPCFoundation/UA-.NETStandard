// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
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
    /// Records registered or updated with the GDS Methods or by the device
    /// registrar are never changed.
    /// </para>
    /// <para>
    /// The GDS connects to the DiscoveryUrls of an imported record only after an
    /// administrator approved it. What was imported without approval is saved
    /// before the record is written, so that a restart cannot turn it into a
    /// trusted record; <see cref="LdsImportConfiguration.AutoApprove"/> therefore
    /// needs a <see cref="LdsImportConfiguration.StateStorePath"/>.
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
        public LdsRegistrationImporter(
            LdsImportConfiguration configuration,
            IApplicationsDatabase database,
            ITelemetryContext telemetry)
        {
            m_configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            m_database = database ?? throw new ArgumentNullException(nameof(database));
            m_logger = (telemetry ?? throw new ArgumentNullException(nameof(telemetry)))
                .CreateLogger<LdsRegistrationImporter>();
            try
            {
                m_statePath = Utils.ReplaceSpecialFolderNames(configuration.StateStorePath);
                m_state = LdsImportState.Load(m_statePath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The GDS runs without the import, but still has to know that
                // it cannot tell which records nobody approved.
                m_state = new LdsImportState();
                m_stateError = ex;
            }
            m_autoApprove = configuration.AutoApprove && !string.IsNullOrEmpty(m_statePath);
            if (configuration.AutoApprove && !m_autoApprove && m_stateError == null)
            {
                m_logger.AutoApproveNeedsStateStore();
            }
            m_maxRecords = configuration.MaxRecordsPerDiscoveryServer > 0
                ? configuration.MaxRecordsPerDiscoveryServer
                : DefaultMaxRecords;
            m_queryTimeout = TimeSpan.FromMilliseconds(
                configuration.QueryTimeout > 0 ? configuration.QueryTimeout : DefaultQueryTimeout);
            m_pollingInterval = TimeSpan.FromSeconds(
                configuration.PollingInterval > 0
                    ? Math.Min(configuration.PollingInterval, MaxPollingInterval)
                    : DefaultPollingInterval);
            s_importers.GetOrCreateValue(database).Importer = this;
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

            CancellationTokenSource operation = BeginOperation(cancellationToken);
            try
            {
                ApplicationRecordDataType record;
                lock (m_lock)
                {
                    // The registration can change while the administrator reviews
                    // it; only the reviewed content and its source are approved.
                    PendingLdsRegistration? pending = FindPending(registration);
                    ApplicationRecordDataType? existing = FindRecord(registration.ApplicationUri);
                    if (pending == null ||
                        (existing?.ApplicationId ?? NodeId.Null) != pending.ApplicationId ||
                        (existing != null && FindImported(existing) == null))
                    {
                        Evaluate(registration.ApplicationUri, null);
                        throw new ServiceResultException(
                            StatusCodes.BadNotFound,
                            "The registration is no longer pending as it was reviewed.");
                    }
                    try
                    {
                        record = Register(pending.Application, registration.DiscoveryServerUrls[0], reviewed: true);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidArgument, ex);
                    }
                    SaveState();
                    Evaluate(registration.ApplicationUri, null);
                }
                await NotifyAsync(record, operation.Token).ConfigureAwait(false);
                return record.ApplicationId;
            }
            finally
            {
                EndOperation(operation);
            }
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
                PendingLdsRegistration? pending = FindPending(registration);
                if (pending == null)
                {
                    return false;
                }
                m_state.Rejected.Add(new LdsImportState.RejectedRegistration
                {
                    ApplicationUri = registration.ApplicationUri,
                    Fingerprint = registration.Registration.Fingerprint,
                    DiscoveryServers = [.. pending.DiscoveryServerUrls.ToArray() ?? []]
                });
                SaveState();
                Evaluate(registration.ApplicationUri, null);
                m_logger.RegistrationRejected(registration.ApplicationUri);
                return true;
            }
        }

        /// <inheritdoc/>
        /// <exception cref="ServiceResultException">The GDS has not started or has
        /// stopped, or the state file cannot be read.</exception>
        public async ValueTask RefreshAsync(CancellationToken cancellationToken = default)
        {
            ILdsRegistrationReader reader = Reader ??
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "The GDS that reads the LocalDiscoveryServers has not started.");

            if (m_stateError != null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "The state of the LDS import cannot be read.",
                    m_stateError);
            }

            CancellationTokenSource operation = BeginOperation(cancellationToken);
            try
            {
                await m_refreshGate.WaitAsync(operation.Token).ConfigureAwait(false);
                try
                {
                    await RefreshCoreAsync(reader, operation.Token).ConfigureAwait(false);
                }
                finally
                {
                    m_refreshGate.Release();
                }
            }
            finally
            {
                EndOperation(operation);
            }
        }

        /// <summary>
        /// Cancels what is in progress. The last operation releases the resources.
        /// </summary>
        public void Dispose()
        {
            lock (m_operationLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                m_stopped = true;
                m_operations++;
            }
            try
            {
                m_shutdown.Cancel();
            }
            finally
            {
                EndOperation(null);
            }
            if (s_importers.TryGetValue(m_database, out Attachment? attachment) && attachment.Importer == this)
            {
                attachment.Importer = null;
            }
        }

        /// <summary>
        /// Registers, updates or unregisters an application on behalf of
        /// anybody but the import: the record then belongs to the caller.
        /// </summary>
        /// <remarks>
        /// The change and the handover are one step for the import, so it can
        /// neither overwrite the change nor miss it. Without an import on
        /// <paramref name="database"/> this only calls <paramref name="change"/>.
        /// </remarks>
        /// <typeparam name="T">The result of the change.</typeparam>
        /// <param name="database">The database that is changed.</param>
        /// <param name="applicationUri">The ApplicationUri of the record.</param>
        /// <param name="change">Changes the database.</param>
        internal static T Maintain<T>(IApplicationsDatabase database, string? applicationUri, Func<T> change)
        {
            if (!s_importers.TryGetValue(database, out Attachment? attachment) ||
                attachment.Importer is not { } importer)
            {
                return change();
            }
            lock (importer.m_lock)
            {
                T result = change();
                importer.OnRecordMaintained(applicationUri);
                return result;
            }
        }

        /// <summary>
        /// Returns a record if the GDS may connect to its DiscoveryUrls, or
        /// <c>null</c> if it does not exist or was imported without approval.
        /// </summary>
        internal ApplicationRecordDataType? GetReviewedApplication(NodeId applicationId)
        {
            lock (m_lock)
            {
                ApplicationRecordDataType? record = m_database.GetApplication(applicationId);
                return record == null || IsUnreviewed(record) ? null : record;
            }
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
            if (m_stateError != null)
            {
                m_logger.ImportNotStarted(m_stateError);
                return;
            }
            lock (m_operationLock)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(LdsRegistrationImporter));
                }
                if (m_polling != null)
                {
                    return;
                }
                if (m_stopped)
                {
                    if (m_operations == 0)
                    {
                        m_shutdown.Dispose();
                    }
                    m_shutdown = new CancellationTokenSource();
                    m_stopped = false;
                }
                CancellationToken ct = m_shutdown.Token;
                m_polling = Task.Run(() => PollAsync(isRunning, ct), CancellationToken.None);
            }
        }

        /// <summary>
        /// Stops the polling, refuses new refreshes and approvals, cancels
        /// those in progress and waits for them to end.
        /// </summary>
        internal async Task StopAsync()
        {
            Task? polling;
            Task drained;
            CancellationTokenSource shutdown;
            lock (m_operationLock)
            {
                if (m_disposed && m_operations == 0)
                {
                    return;
                }
                m_stopped = true;
                polling = m_polling;
                m_polling = null;
                shutdown = m_shutdown;
                m_drained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = m_drained.Task;

                // Keeps the resources until everything is canceled.
                m_operations++;
            }
            try
            {
                shutdown.Cancel();
            }
            finally
            {
                EndOperation(null);
            }
            await drained.ConfigureAwait(false);
            if (polling != null)
            {
                await polling.ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Admits a refresh or an approval, which <see cref="StopAsync"/> then waits for.
        /// </summary>
        /// <returns>Canceled by the caller or when the import stops; ended with
        /// <see cref="EndOperation"/>.</returns>
        private CancellationTokenSource BeginOperation(CancellationToken cancellationToken)
        {
            lock (m_operationLock)
            {
                if (m_stopped)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState, "The LDS import has stopped.");
                }
                var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, m_shutdown.Token);
                m_operations++;
                return operation;
            }
        }

        private void EndOperation(CancellationTokenSource? operation)
        {
            operation?.Dispose();
            lock (m_operationLock)
            {
                if (--m_operations > 0)
                {
                    return;
                }
                m_drained?.TrySetResult(true);
                m_drained = null;
                if (m_disposed)
                {
                    m_shutdown.Dispose();
                    m_refreshGate.Dispose();
                }
            }
        }

        /// <summary>
        /// Reads all LocalDiscoveryServers and applies what they report.
        /// </summary>
        private async ValueTask RefreshCoreAsync(ILdsRegistrationReader reader, CancellationToken ct)
        {
            List<Source> sources = FindSources();
            using var throttle = new SemaphoreSlim(MaxConcurrentReads);
            LdsRegistrationSnapshot?[] snapshots = await Task.WhenAll(
                sources.Select(s => ReadSourceAsync(reader, s, throttle, ct)))
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var registered = new List<ApplicationRecordDataType>();
            lock (m_lock)
            {
                ApplySnapshots(sources, snapshots, registered);
            }
            foreach (ApplicationRecordDataType record in registered)
            {
                await NotifyAsync(record, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Takes note that a record now belongs to somebody else; called under the lock.
        /// </summary>
        private void OnRecordMaintained(string? applicationUri)
        {
            if (string.IsNullOrEmpty(applicationUri))
            {
                return;
            }
            try
            {
                if (m_stateError != null)
                {
                    m_maintained.Add(applicationUri!);
                    return;
                }
                if (SetImported(applicationUri!, null))
                {
                    SaveState();
                }
                Evaluate(applicationUri!, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The change already succeeded; the next poll evaluates again.
                m_logger.RefreshFailed(ex);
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
            catch (Exception ex) when (ex is not OutOfMemoryException && ct.IsCancellationRequested)
            {
                // A refresh can also fail because the import has stopped or its
                // connection was closed; the shutdown must go on.
            }
        }

        /// <summary>
        /// The configured LocalDiscoveryServers, then those registered with the GDS.
        /// </summary>
        private List<Source> FindSources()
        {
            var sources = new List<Source>();
            var known = new Dictionary<string, Source>(StringComparer.Ordinal);
            foreach (string url in m_configuration.DiscoveryServerUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) && !known.ContainsKey(LdsRegistrationReader.NormalizeUrl(url)))
                {
                    AddSource(url, null, [url]);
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
                        out nextRecordId) ??
                        [];
                    foreach (ApplicationDescription application in applications)
                    {
                        string[] urls = [.. (FindReviewedRecord(application.ApplicationUri)
                            ?.DiscoveryUrls.ToArray() ??
                            [])
                            .Where(u => !string.IsNullOrEmpty(u))];
                        if (urls.Length == 0)
                        {
                            continue;
                        }
                        Source? source = urls
                            .Select(u => known.TryGetValue(LdsRegistrationReader.NormalizeUrl(u), out Source? s)
                                ? s
                                : null)
                            .FirstOrDefault(s => s != null);
                        if (source == null)
                        {
                            AddSource(urls[0], application.ApplicationUri, urls);
                        }
                        else if (source.ApplicationUri == null)
                        {
                            // A configured LocalDiscoveryServer that is also registered:
                            // its other URLs are used when the configured one fails.
                            source.ApplicationUri = application.ApplicationUri;
                            AddUrls(source, urls);
                        }
                    }
                    if (nextRecordId <= startingRecordId)
                    {
                        break;
                    }
                }
                while (nextRecordId != 0);
            }
            return sources;

            void AddSource(string name, string? applicationUri, string[] urls)
            {
                var source = new Source(name) { ApplicationUri = applicationUri };
                sources.Add(source);
                AddUrls(source, urls);
            }

            void AddUrls(Source source, string[] urls)
            {
                foreach (string url in urls)
                {
                    string key = LdsRegistrationReader.NormalizeUrl(url);
                    if (source.Urls.Count < MaxUrlsPerDiscoveryServer && !known.ContainsKey(key))
                    {
                        known.Add(key, source);
                        source.Urls.Add(url);
                    }
                }
            }
        }

        private ApplicationRecordDataType? FindReviewedRecord(string? applicationUri)
        {
            lock (m_lock)
            {
                ApplicationRecordDataType? record =
                    string.IsNullOrEmpty(applicationUri) ? null : FindRecord(applicationUri!);
                return record == null || IsUnreviewed(record) ? null : record;
            }
        }

        /// <summary>
        /// Whether the content of a record came from a LocalDiscoveryServer and
        /// nobody approved it, or this is unknown; called under the lock.
        /// </summary>
        /// <remarks>
        /// Other content than the import wrote came from an administrator or the
        /// device registrar, also if that could not be saved before a restart.
        /// </remarks>
        private bool IsUnreviewed(ApplicationRecordDataType record)
        {
            if (m_stateError != null)
            {
                return record.ApplicationUri == null || !m_maintained.Contains(record.ApplicationUri);
            }
            return m_state.Imported.Exists(i =>
                !i.Reviewed &&
                i.ApplicationUri == record.ApplicationUri &&
                (i.Interrupted || HasImportedContent(i, record)));
        }

        /// <summary>
        /// Whether a record has the content the import wrote, read the same way
        /// as after the write; called under the lock.
        /// </summary>
        private bool HasImportedContent(
            LdsImportState.ImportedRecord imported,
            ApplicationRecordDataType record)
        {
            return imported.RecordFingerprint == LdsRegistration.ComputeFingerprint(
                m_database.GetApplication(record.ApplicationId) ?? record);
        }

        /// <summary>
        /// Drops the entries of records that were unregistered or changed by
        /// somebody else; called under the lock.
        /// </summary>
        private bool ReconcileImported()
        {
            bool changed = false;
            foreach (LdsImportState.ImportedRecord imported in m_state.Imported.ToArray())
            {
                ApplicationRecordDataType? record = FindRecord(imported.ApplicationUri);
                if (record != null && HasImportedContent(imported, record))
                {
                    changed |= imported.Interrupted;
                    imported.Interrupted = false;
                }
                else if (record == null || !imported.Interrupted)
                {
                    m_state.Imported.Remove(imported);
                    changed = true;
                }
            }
            return changed;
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
                if (previous == null ||
                    previous.Failed ||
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

            bool changed = ReconcileImported();
            changed |= UpdateRejections(sources);
            foreach (string applicationUri in affected)
            {
                Evaluate(applicationUri, registered);
            }
            if (changed || registered.Count > 0 || m_unsaved)
            {
                SaveState();
            }
        }

        /// <summary>
        /// Ends the rejections of registrations that every LocalDiscoveryServer
        /// that reported them has removed. One that cannot be read, or whose
        /// registration of the Server was skipped, removed nothing, but does not
        /// keep the rejections of the others.
        /// </summary>
        private bool UpdateRejections(List<Source> sources)
        {
            bool changed = false;
            foreach (LdsImportState.RejectedRegistration rejected in m_state.Rejected)
            {
                var servers = new HashSet<string>(
                    sources
                        .Where(s => s.Failed || s.Snapshot.SkippedUris.Contains(rejected.ApplicationUri))
                        .Select(s => s.Name),
                    StringComparer.Ordinal);
                servers.IntersectWith(rejected.DiscoveryServers);
                if (m_entries.TryGetValue(rejected.ApplicationUri, out List<Entry>? entries))
                {
                    servers.UnionWith(entries
                        .Where(e => e.Registration.Fingerprint == rejected.Fingerprint)
                        .Select(e => e.Source.Name));
                }
                if (!servers.SetEquals(rejected.DiscoveryServers))
                {
                    rejected.DiscoveryServers = [.. servers.OrderBy(s => s, StringComparer.Ordinal)];
                    changed = true;
                }
            }
            return m_state.Rejected.RemoveAll(r => r.DiscoveryServers.Count == 0) > 0 || changed;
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
                existing == null ? null : FindImported(existing);
            bool matches = existing != null && entries.Exists(e => e.Registration.Matches(existing));
            Report(applicationUri, entries, conflict, existing != null && imported == null && !matches);
            if (matches || (existing != null && imported == null))
            {
                return;
            }

            Entry first = entries[0];
            if (registered != null &&
                m_autoApprove &&
                !conflict &&
                !first.Source.Failed &&
                !IsRejected(first.Registration) &&
                (imported != null
                    ? imported.DiscoveryServer == first.Source.Name
                    : m_state.Imported.Count(i => i.DiscoveryServer == first.Source.Name) < m_maxRecords))
            {
                try
                {
                    registered.Add(Register(
                        first.Registration.ToRecord(existing?.ApplicationId ?? NodeId.Null, existing),
                        first.Source.Name,
                        reviewed: false));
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
                    existing,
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
        /// Writes a record to the database; called under the lock.
        /// </summary>
        private ApplicationRecordDataType Register(
            ApplicationRecordDataType record,
            string discoveryServer,
            bool reviewed)
        {
            string applicationUri = record.ApplicationUri!;
            LdsImportState.ImportedRecord? previous =
                m_state.Imported.Find(i => i.ApplicationUri == applicationUri);
            var imported = new LdsImportState.ImportedRecord
            {
                ApplicationUri = applicationUri,
                DiscoveryServer = discoveryServer,
                Reviewed = reviewed,
                Interrupted = !reviewed,
                RecordFingerprint = LdsRegistration.ComputeFingerprint(record)
            };
            SetImported(applicationUri, imported);

            // Saved first: after a restart the record must not look like one
            // that somebody registered on purpose.
            if (!reviewed && !SaveState())
            {
                SetImported(applicationUri, previous);
                throw new ServiceResultException(
                    StatusCodes.BadResourceUnavailable,
                    "The state of the LDS import could not be saved.");
            }
            try
            {
                if (record.ApplicationId.IsNull)
                {
                    record.ApplicationId = m_database.RegisterApplication(record);
                }
                else
                {
                    m_database.UpdateApplication(record);
                }
            }
            catch
            {
                // The database may have kept a part of the change. An entry
                // without a record is dropped by the next refresh.
                if (previous != null)
                {
                    previous.Reviewed &= reviewed;
                    previous.Interrupted = true;
                    SetImported(applicationUri, previous);
                }
                m_unsaved = true;
                throw;
            }

            // The database can store the content in another form.
            imported.RecordFingerprint = LdsRegistration.ComputeFingerprint(
                m_database.GetApplication(record.ApplicationId) ?? record);
            imported.Interrupted = false;
            m_logger.RegistrationImported(applicationUri, discoveryServer);
            return record;
        }

        private async ValueTask NotifyAsync(ApplicationRecordDataType record, CancellationToken ct)
        {
            if (RecordChanged is { } recordChanged)
            {
                await recordChanged(record, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Finds the entry the administrator reviewed. Its LocalDiscoveryServer
        /// may later update the record, so a change of the LocalDiscoveryServers
        /// or a new conflict needs another review.
        /// </summary>
        private PendingLdsRegistration? FindPending(PendingLdsRegistration registration)
        {
            return m_pending.TryGetValue(registration.ApplicationUri, out List<PendingLdsRegistration>? pending)
                ? pending.Find(p =>
                    p.Registration.Fingerprint == registration.Registration.Fingerprint &&
                    p.RecordFingerprint == registration.RecordFingerprint &&
                    p.ApplicationId == registration.ApplicationId &&
                    p.HasConflict == registration.HasConflict &&
                    new HashSet<string>(p.DiscoveryServerUrls.ToArray() ?? [], StringComparer.Ordinal)
                        .SetEquals(registration.DiscoveryServerUrls.ToArray() ?? []))
                : null;
        }

        private ApplicationRecordDataType? FindRecord(string applicationUri)
        {
            return m_database.FindApplications(applicationUri)?.FirstOrDefault();
        }

        /// <summary>
        /// Returns the entry of a record that still has the content the import wrote.
        /// </summary>
        private LdsImportState.ImportedRecord? FindImported(ApplicationRecordDataType record)
        {
            LdsImportState.ImportedRecord? imported =
                m_state.Imported.Find(i => i.ApplicationUri == record.ApplicationUri);
            return imported != null &&
                HasImportedContent(imported, record)
                    ? imported
                    : null;
        }

        /// <summary>
        /// Replaces the entry of an ApplicationUri; returns whether there was one.
        /// </summary>
        private bool SetImported(string applicationUri, LdsImportState.ImportedRecord? imported)
        {
            bool removed = m_state.Imported.RemoveAll(i => i.ApplicationUri == applicationUri) > 0;
            if (imported != null)
            {
                m_state.Imported.Add(imported);
            }
            return removed;
        }

        private bool IsRejected(LdsRegistration registration)
        {
            return m_state.Rejected.Exists(r =>
                r.Fingerprint == registration.Fingerprint &&
                r.ApplicationUri == registration.ApplicationUri);
        }

        /// <summary>
        /// Saves the state. A failure is repeated with the next refresh.
        /// </summary>
        private bool SaveState()
        {
            try
            {
                m_state.Save(m_statePath);
                m_unsaved = false;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_unsaved = true;
                m_logger.StateNotSaved(ex);
                return false;
            }
        }

        /// <summary>
        /// A LocalDiscoveryServer and what it reported last.
        /// </summary>
        private sealed class Source(string name)
        {
            public string Name { get; } = name;
            public List<string> Urls { get; } = [];

            /// <summary>
            /// The ApplicationUri of its record in the GDS, if known.
            /// </summary>
            public string? ApplicationUri { get; set; }

            public LdsRegistrationSnapshot Snapshot { get; set; } = s_emptySnapshot;
            public bool Failed { get; set; }
            public string Error { get; set; } = string.Empty;
        }

        /// <summary>
        /// The importer that writes to a database.
        /// </summary>
        private sealed class Attachment
        {
            public LdsRegistrationImporter? Importer
            {
                get => Volatile.Read(ref m_importer);
                set => Volatile.Write(ref m_importer, value);
            }

            private LdsRegistrationImporter? m_importer;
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

        private static readonly ConditionalWeakTable<IApplicationsDatabase, Attachment> s_importers = new();

        private readonly LdsImportConfiguration m_configuration;
        private readonly IApplicationsDatabase m_database;
        private readonly ILogger m_logger;
        private readonly string? m_statePath;
        private readonly Exception? m_stateError;
        private readonly bool m_autoApprove;
        private readonly int m_maxRecords;
        private readonly TimeSpan m_queryTimeout;
        private readonly TimeSpan m_pollingInterval;
        private readonly SemaphoreSlim m_refreshGate = new(1, 1);

        /// <summary>
        /// Guards the state below and serializes the import with other changes
        /// of the records; never held while a LocalDiscoveryServer is read.
        /// </summary>
        private readonly Lock m_lock = new();
        private readonly LdsImportState m_state;
        private readonly Dictionary<string, List<Entry>> m_entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<PendingLdsRegistration>> m_pending = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> m_reported = new(StringComparer.Ordinal);
        private readonly HashSet<string> m_maintained = new(StringComparer.Ordinal);
        private List<Source> m_sources = [];
        private bool m_unsaved;

        /// <summary>
        /// Guards the state below, which decides who may still use the import.
        /// </summary>
        private readonly Lock m_operationLock = new();
        private CancellationTokenSource m_shutdown = new();
        private TaskCompletionSource<bool>? m_drained;
        private Task? m_polling;
        private int m_operations;
        private bool m_stopped;
        private bool m_disposed;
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

        [LoggerMessage(EventId = GdsServerCommonEventIds.LdsRegistrationImporter + 12, Level = LogLevel.Warning,
            Message = "LDS import: AutoApprove is ignored because no StateStorePath is configured. " +
                "Servers wait for approval.")]
        public static partial void AutoApproveNeedsStateStore(this ILogger logger);
    }
}
