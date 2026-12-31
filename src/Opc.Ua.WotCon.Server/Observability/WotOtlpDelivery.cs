// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.WotCon.Bindings;
using Opc.Ua.WotCon.Bindings.Observability;
using Opc.Ua.WotCon.Server.Registry;

namespace Opc.Ua.WotCon.Server.Observability
{
    /// <summary>
    /// A single live route. Admission never waits for a credential lookup, receiver or retry.
    /// Disposing the route retires it and cancels outstanding work.
    /// </summary>
    public sealed class WotOtlpDelivery : IAsyncDisposable
    {
        /// <summary>
        /// Starts an isolated serial sender for a verified publication.
        /// </summary>
        internal WotOtlpDelivery(
            WotOtlpPublication publication,
            WotOtlpBinding binding,
            IWotRegistryService registry,
            IWotOtlpPolicy policy,
            WotEndpointPolicy endpoints,
            IWotCredentialProvider credentials,
            TimeProvider clock,
            HttpClient client)
        {
            Publication = publication;
            Binding = binding;
            m_registry = registry;
            m_policy = policy;
            m_endpoints = endpoints;
            m_credentials = credentials;
            m_clock = clock;
            m_origin = clock.GetTimestamp();
            m_started = clock.GetUtcNow();
            m_client = client;
            m_worker = Task.Run(RunAsync);
        }

        /// <summary>
        /// Gets the originating publication.
        /// </summary>
        public WotOtlpPublication Publication { get; }

        /// <summary>
        /// Gets the effective route, including its finite limits.
        /// </summary>
        public WotOtlpBinding Binding { get; }

        /// <summary>
        /// Gets whether the old sender has completely stopped and its slot can be reused.
        /// </summary>
        internal bool Stopped => Volatile.Read(ref m_retirement)?.IsCompleted == true;

        private WotOtlpLimits Limits => Binding.Limits;

        private TimeSpan Now => m_clock.GetElapsedTime(m_origin);

        /// <summary>
        /// Offers a mapped item to this selected route. False means no record was retained.
        /// A true return is admission, not an acknowledgement.
        /// </summary>
        public bool TryEnqueue(WotOtlpRecord record)
        {
            if (record is null)
            {
                throw new ArgumentNullException(nameof(record));
            }
            if ((Binding.Signals & record.Signal) == 0)
            {
                throw new ArgumentException("The signal is not routed to this binding.", nameof(record));
            }
            bool authorized = Approved() && Allowed(record);
            lock (m_gate)
            {
                if (m_retired)
                {
                    return false;
                }
                TimeSpan now = Now;
                Expire(now);
                var entry = new Entry(++m_sequence, record, now, Limits);
                if (!authorized)
                {
                    Discard(entry, WotOtlpReason.Authorization);
                    return false;
                }
                int size = record.RequestBytes;
                if (size > Limits.RequestBytes)
                {
                    Discard(entry, WotOtlpReason.RequestBytes, size, Limits.RequestBytes);
                    return false;
                }
                // First check the irreducible flight. An impossible offer must not evict a survivor.
                if (m_flight.Count >= Limits.QueueRecords || size > Limits.QueueBytes - m_flightBytes)
                {
                    Overflow(entry, m_flight.Count + 1, (long)m_flightBytes + size);
                    return false;
                }
                while (m_waiting.Count + m_flight.Count >= Limits.QueueRecords ||
                    size > Limits.QueueBytes - m_waitingBytes - m_flightBytes)
                {
                    Entry victim = Limits.DiscardIncoming ? entry : m_waiting.First!.Value;
                    Overflow(victim, m_waiting.Count + m_flight.Count + 1,
                        (long)m_waitingBytes + m_flightBytes + size);
                    if (Limits.DiscardIncoming)
                    {
                        return false;
                    }
                    RemoveFirst();
                }
                m_waiting.AddLast(entry);
                m_waitingBytes += size;
                if (m_collecting != null &&
                    m_waiting.First!.Value == m_collecting &&
                    now < m_collecting.Ready &&
                    m_collecting.Record.CanBatchWith(record) &&
                    record.AdditionalBytes <= Limits.RequestBytes - m_collectingBytes)
                {
                    m_collectingBytes += record.AdditionalBytes;
                }
                else
                {
                    Wake();
                }
                return true;
            }
        }

        /// <summary>
        /// Returns counters and the most recent 128 delivery diagnostics to an authorized operator.
        /// </summary>
        public WotOtlpDiagnostics Inspect()
        {
            if (!m_policy.CanInspect(Publication, Binding))
            {
                throw new UnauthorizedAccessException();
            }
            lock (m_gate)
            {
                Expire(Now);
                return new WotOtlpDiagnostics(
                    Publication, Binding, m_period, m_started,
                    m_waiting.Count, m_waitingBytes, m_flight.Count, m_flightBytes,
                    m_attempts, m_accepted, m_rejected, m_discarded, m_unknown,
                    m_counts.Select(pair => new WotOtlpCount(pair.Key, pair.Value)).ToArray(),
                    m_recent.ToArray());
            }
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            return new ValueTask(Retire());
        }

        /// <summary>
        /// Stops admission synchronously without executing transport callbacks on the registry thread.
        /// </summary>
        internal Task Retire()
        {
            lock (m_gate)
            {
                if (m_retirement is null)
                {
                    m_retired = true;
                    m_collecting = null;
                    while (m_waiting.First is not null)
                    {
                        Discard(RemoveFirst(), WotOtlpReason.Retired);
                    }
                    m_retirement = StopAsync();
                }
                return m_retirement;
            }
        }

        private async Task StopAsync()
        {
            try
            {
                await Task.WhenAll(m_stop.CancelAsync(), m_worker).ConfigureAwait(false);
            }
            finally
            {
                m_client.Dispose();
                m_stop.Dispose();
            }
        }

        private async Task RunAsync()
        {
            CancellationToken token = m_stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    List<Entry>? batch;
                    Task? wait = null;
                    lock (m_gate)
                    {
                        if (m_retired)
                        {
                            return;
                        }
                        TimeSpan now = Now;
                        Expire(now);
                        batch = Select(now, out TimeSpan delay);
                        if (batch is null)
                        {
                            m_wake ??= new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                            wait = m_wake.Task.WaitAsync(delay, m_clock, token);
                            if (delay != Timeout.InfiniteTimeSpan && Now - now >= delay)
                            {
                                Wake();
                            }
                        }
                    }
                    if (batch is null)
                    {
                        try
                        {
                            await wait!.ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            // A batching, retry or expiry deadline is now due.
                        }
                    }
                    else
                    {
                        await DispatchAsync(batch, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Retirement has already closed admission.
            }
        }

        private List<Entry>? Select(TimeSpan now, out TimeSpan delay)
        {
            m_collecting = null;
            delay = Timeout.InfiniteTimeSpan;
            if (m_waiting.First is null)
            {
                return null;
            }
            Entry head = m_waiting.First.Value;
            TimeSpan due = head.Ready;
            int bytes = 0;
            var batch = new List<Entry>();
            foreach (Entry entry in m_waiting)
            {
                int additional = bytes == 0 ? entry.Record.RequestBytes : entry.Record.AdditionalBytes;
                if (!head.Record.CanBatchWith(entry.Record) ||
                    additional > Limits.RequestBytes - bytes ||
                    (entry.Attempts != 0 && entry.Ready > now && entry != head) ||
                    (entry.Attempts == 0 && entry.Admitted >= head.Ready))
                {
                    if (head.Attempts == 0)
                    {
                        due = now;
                    }
                    break;
                }
                batch.Add(entry);
                bytes += additional;
            }
            if (due <= now)
            {
                return batch;
            }
            if (head.Attempts == 0)
            {
                // Appending a compatible item does not change the current batching deadline.
                m_collecting = head;
                m_collectingBytes = bytes;
            }
            delay = (head.Deadline < due ? head.Deadline : due) - now;
            return null;
        }

        private async Task DispatchAsync(List<Entry> batch, CancellationToken token)
        {
            WotOtlpSignal signal = batch[0].Record.Signal;
            Uri endpoint = Binding.GetEndpoint(signal);
            TimeSpan until = batch[0].Deadline - Now;
            if (until <= TimeSpan.Zero)
            {
                return;
            }
            AuthenticationHeaderValue? auth = null;
            if (Approved())
            {
                using CancellationTokenSource expiry = m_clock.CreateCancellationTokenSource(until);
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token, expiry.Token);
                try
                {
                    auth = await WotOtlpHttp.ResolveAsync(m_credentials, Binding, endpoint, lookup.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Credential failures must not expose provider exception text.
                }
            }
            token.ThrowIfCancellationRequested();
            if (!Filter(batch, auth is not null && Approved()))
            {
                return;
            }
            using HttpRequestMessage request = WotOtlpHttp.CreateRequest(
                endpoint, auth!, batch.ConvertAll(entry => entry.Record), Binding);
            int prepared = batch.Count;
            if (!Filter(batch, Approved()) || batch.Count != prepared)
            {
                return;
            }
            lock (m_gate)
            {
                TimeSpan now = Now;
                Expire(now);
                if (m_retired || !IsHead(batch))
                {
                    return;
                }
                foreach (Entry entry in batch)
                {
                    RemoveFirst();
                    entry.FirstSend ??= now;
                    entry.Attempts++;
                    m_flight.Add(entry);
                    m_flightBytes += entry.Record.RequestBytes;
                }
                m_attempts++;
                until = batch[0].Deadline - now;
            }
            WotOtlpResponse response;
            try
            {
                using CancellationTokenSource expiry = m_clock.CreateCancellationTokenSource(until);
                using var send = CancellationTokenSource.CreateLinkedTokenSource(token, expiry.Token);
                response = await WotOtlpHttp.SendAsync(
                    m_client, request, signal, batch.Count, m_clock, send.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                response = new WotOtlpResponse(0, Retry: true, Unknown: true);
            }
            string? message = null;
            if (!string.IsNullOrEmpty(response.Message))
            {
                try
                {
                    message = m_policy.RedactReceiverMessage(response.Message!);
                }
                catch (Exception)
                {
                    // A failed redactor cannot change a receiver acknowledgement.
                }
            }
            lock (m_gate)
            {
                Complete(batch, response, message);
                m_flight.Clear();
                m_flightBytes = 0;
            }
        }

        private bool Filter(List<Entry> batch, bool approved)
        {
            var denied = new HashSet<Entry>();
            foreach (Entry entry in batch)
            {
                if (!approved || !Allowed(entry.Record))
                {
                    denied.Add(entry);
                }
            }
            lock (m_gate)
            {
                Expire(Now);
                if (m_retired || !IsHead(batch))
                {
                    return false;
                }
                if (denied.Count != 0)
                {
                    LinkedListNode<Entry>? node = m_waiting.First;
                    foreach (Entry entry in batch)
                    {
                        LinkedListNode<Entry> current = node!;
                        node = current.Next;
                        if (denied.Contains(entry))
                        {
                            m_waiting.Remove(current);
                            m_waitingBytes -= entry.Record.RequestBytes;
                            Discard(entry, WotOtlpReason.Authorization);
                        }
                    }
                    batch.RemoveAll(denied.Contains);
                }
                return batch.Count != 0;
            }
        }

        private bool IsHead(List<Entry> batch)
        {
            LinkedListNode<Entry>? node = m_waiting.First;
            foreach (Entry entry in batch)
            {
                if (node is null || node.Value != entry)
                {
                    return false;
                }
                node = node.Next;
            }
            return true;
        }

        private bool Approved()
        {
            try
            {
                return Publication.IsCurrent(m_registry.Current) &&
                    WotOtlpHost.Permits(Binding, m_endpoints) &&
                    ReferenceEquals(m_policy.Authorize(Publication, Binding), m_credentials);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool Allowed(WotOtlpRecord record)
        {
            try
            {
                return m_policy.CanSend(Publication, Binding, record);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void Complete(List<Entry> batch, WotOtlpResponse response, string? message)
        {
            if (response.Status == 200 && !response.Retry)
            {
                m_accepted += batch.Count - response.Rejected;
                m_rejected += response.Rejected;
                if (response.Rejected != 0 || !string.IsNullOrEmpty(response.Message))
                {
                    Report(new WotOtlpDiagnostic(
                        response.Rejected != 0 ? WotOtlpReason.Rejected : WotOtlpReason.Warning,
                        batch[0].Record.Signal, null, response.Rejected, false, 0, 0, response.Status, message));
                }
                return;
            }
            TimeSpan now = Now;
            // Prepend survivors in reverse so retries retain the original admission order.
            for (int index = batch.Count - 1; index >= 0; index--)
            {
                Entry entry = batch[index];
                entry.Unknown = response.Unknown;
                entry.Status = response.Status;
                if (!response.Retry)
                {
                    Discard(entry, WotOtlpReason.PermanentFailure);
                }
                else if (m_retired)
                {
                    Discard(entry, WotOtlpReason.Retired);
                }
                else if (now >= entry.Deadline)
                {
                    Expired(entry, now);
                }
                else if (entry.Attempts > Limits.MaxRetries)
                {
                    Discard(entry, WotOtlpReason.Attempts, entry.Attempts, Limits.MaxRetries + 1);
                }
                else
                {
                    TimeSpan backoff = response.RetryAfter ??
                        TimeSpan.FromSeconds(1 << Math.Min(entry.Attempts - 1, 5));
                    entry.Ready = backoff >= entry.Deadline - now ? entry.Deadline : now + backoff;
                    m_waiting.AddFirst(entry);
                    m_waitingBytes += entry.Record.RequestBytes;
                }
            }
        }

        private void Expire(TimeSpan now)
        {
            // One FIFO sender preserves both admission and first-send order, including retries.
            // With fixed route budgets, only a prefix can have expired.
            while (m_waiting.First is { } first && now >= first.Value.Deadline)
            {
                Expired(RemoveFirst(), now);
            }
        }

        private void Expired(Entry entry, TimeSpan now)
        {
            if (entry.Deadline == entry.AgeLimit)
            {
                Discard(entry, WotOtlpReason.QueueAgeMs, (long)(now - entry.Admitted).TotalMilliseconds,
                    Limits.QueueAgeMs);
            }
            else
            {
                Discard(entry, WotOtlpReason.TimeoutMs, (long)(now - entry.FirstSend!.Value).TotalMilliseconds,
                    Limits.TimeoutMs);
            }
        }

        private void Overflow(Entry entry, int records, long bytes)
        {
            if (records > Limits.QueueRecords)
            {
                Discard(entry, WotOtlpReason.QueueRecords, records, Limits.QueueRecords);
            }
            else
            {
                Discard(entry, WotOtlpReason.QueueBytes, bytes, Limits.QueueBytes);
            }
        }

        private Entry RemoveFirst()
        {
            Entry entry = m_waiting.First!.Value;
            m_waiting.RemoveFirst();
            m_waitingBytes -= entry.Record.RequestBytes;
            return entry;
        }

        private void Discard(Entry entry, WotOtlpReason reason, long value = 0, long limit = 0)
        {
            m_discarded++;
            if (entry.Unknown)
            {
                m_unknown++;
            }
            Report(new WotOtlpDiagnostic(
                reason, entry.Record.Signal, entry.Sequence, 1, entry.Unknown, value, limit, entry.Status, null));
        }

        private void Report(WotOtlpDiagnostic diagnostic)
        {
            m_counts.TryGetValue(diagnostic.Reason, out long count);
            m_counts[diagnostic.Reason] = count + Math.Max(1, diagnostic.Count);
            if (m_recent.Count == 128)
            {
                m_recent.Dequeue();
            }
            m_recent.Enqueue(diagnostic);
        }

        private void Wake()
        {
            m_collecting = null;
            m_wake?.TrySetResult(true);
            m_wake = null;
        }

        private sealed class Entry
        {
            public Entry(long sequence, WotOtlpRecord record, TimeSpan now, WotOtlpLimits limits)
            {
                Sequence = sequence;
                Record = record;
                Admitted = now;
                Ready = now + TimeSpan.FromMilliseconds(limits.BatchDelayMs);
                AgeLimit = now + TimeSpan.FromMilliseconds(limits.QueueAgeMs);
                m_timeout = TimeSpan.FromMilliseconds(limits.TimeoutMs);
            }

            public long Sequence { get; }
            public WotOtlpRecord Record { get; }
            public TimeSpan Admitted { get; }
            public TimeSpan AgeLimit { get; }
            public TimeSpan Ready { get; set; }
            public TimeSpan? FirstSend { get; set; }
            public int Attempts { get; set; }
            public bool Unknown { get; set; }
            public int Status { get; set; }

            public TimeSpan Deadline => FirstSend is { } first && first + m_timeout < AgeLimit
                ? first + m_timeout : AgeLimit;

            private readonly TimeSpan m_timeout;
        }

        private readonly Lock m_gate = new();
        private readonly IWotRegistryService m_registry;
        private readonly IWotOtlpPolicy m_policy;
        private readonly WotEndpointPolicy m_endpoints;
        private readonly IWotCredentialProvider m_credentials;
        private readonly TimeProvider m_clock;
        private readonly long m_origin;
        private readonly DateTimeOffset m_started;
        private readonly Guid m_period = Guid.NewGuid();
        private readonly HttpClient m_client;
        private readonly CancellationTokenSource m_stop = new();
        private readonly Task m_worker;
        private readonly LinkedList<Entry> m_waiting = new();
        private readonly List<Entry> m_flight = [];
        private readonly Queue<WotOtlpDiagnostic> m_recent = new();
        private readonly Dictionary<WotOtlpReason, long> m_counts = [];
        private Entry? m_collecting;
        private int m_collectingBytes;
        private TaskCompletionSource<bool>? m_wake;
        private Task? m_retirement;
        private bool m_retired;
        private int m_waitingBytes;
        private int m_flightBytes;
        private long m_sequence;
        private long m_attempts;
        private long m_accepted;
        private long m_rejected;
        private long m_discarded;
        private long m_unknown;
    }
}
