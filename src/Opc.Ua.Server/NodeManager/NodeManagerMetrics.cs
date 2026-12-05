// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Server-wide instruments of the node manager layer: how often a monitored item's cached
    /// exact-source read verdict is reused or computed again, and how long lifecycle operations wait
    /// for and hold the lifecycle mutation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One instance belongs to each <see cref="MasterNodeManager"/>, which closes it when it is disposed.
    /// Monitored nodes and sampling groups only reference it.
    /// </para>
    /// <para>
    /// No listener callback runs on the caller's thread. The verdict counters are observable: the
    /// caller adds to a striped count, and a listener reads the counts when it collects. The mutation
    /// histograms are recorded on the thread pool. Listener code therefore never runs inside a
    /// permission check or while lifecycle admission, the mutation or rebase priority is held.
    /// Without a listener every call returns after one field read.
    /// </para>
    /// </remarks>
    internal sealed class NodeManagerMetrics
    {
        /// <summary>
        /// The tag value of the sampled path (<see cref="SamplingGroup"/>).
        /// </summary>
        internal const string SampledPath = "sampled";

        /// <summary>
        /// The tag value of the reported path (<see cref="MonitoredNode2"/>).
        /// </summary>
        internal const string ReportedPath = "reported";

        /// <summary>
        /// Creates the instruments on a meter of the server's telemetry.
        /// </summary>
        /// <param name="telemetry">The server's telemetry context, or null for the default one.</param>
        public NodeManagerMetrics(ITelemetryContext? telemetry)
        {
            // The extension falls back to the default telemetry when the server (a test double,
            // for example) has none; the interface method would throw.
            Meter = TelemetryExtensions.CreateMeter(telemetry);
            m_verdictReused = Meter.CreateObservableCounter(
                "opcua.server.monitored_item.read_verdict.reused",
                () => Observe(kReused),
                description: "Exact-source read checks of monitored items answered from a cached verdict, by path.");
            m_verdictValidated = Meter.CreateObservableCounter(
                "opcua.server.monitored_item.read_verdict.validated",
                () => Observe(kValidated),
                description: "Exact-source read checks of monitored items computed again (cache miss), by path.");
            m_mutationWait = Meter.CreateHistogram<double>(
                "opcua.server.lifecycle.mutation.wait",
                unit: "s",
                description: "Time a lifecycle operation waited for the lifecycle mutation, by operation.");
            m_mutationHold = Meter.CreateHistogram<double>(
                "opcua.server.lifecycle.mutation.hold",
                unit: "s",
                description: "Time a lifecycle operation held the lifecycle mutation, by operation.");
        }

        /// <summary>
        /// The meter of the instruments.
        /// </summary>
        internal Meter Meter { get; }

        /// <summary>
        /// Gets the instruments of the server that hosts the supplied server context, or null when
        /// the server has no <see cref="MasterNodeManager"/>.
        /// </summary>
        /// <param name="server">The server, or a staging context of it.</param>
        public static NodeManagerMetrics? Of(IServerInternal? server)
        {
            while (server is ChangePreparer.StagingServer staging)
            {
                server = staging.ServingServer;
            }
            return (server?.NodeManager as MasterNodeManager)?.Metrics;
        }

        /// <summary>
        /// Counts a read check answered from a cached verdict.
        /// </summary>
        /// <param name="path">The path tag: <see cref="SampledPath"/> or <see cref="ReportedPath"/>.</param>
        public void VerdictReused(string path)
        {
            if (m_verdictReused.Enabled)
            {
                Count(kReused, path);
            }
        }

        /// <summary>
        /// Counts a read check computed again.
        /// </summary>
        /// <param name="path">The path tag: <see cref="SampledPath"/> or <see cref="ReportedPath"/>.</param>
        public void VerdictValidated(string path)
        {
            if (m_verdictValidated.Enabled)
            {
                Count(kValidated, path);
            }
        }

        /// <summary>
        /// Records the wait for and the hold of one lifecycle mutation on the thread pool.
        /// </summary>
        /// <param name="operation">The operation tag.</param>
        /// <param name="start">The <see cref="Stopwatch"/> timestamp before the wait.</param>
        /// <param name="acquired">The <see cref="Stopwatch"/> timestamp after the wait.</param>
        /// <param name="released">The <see cref="Stopwatch"/> timestamp just before the release.</param>
        public void RecordMutation(string operation, long start, long acquired, long released)
        {
            if (m_mutationWait.Enabled || m_mutationHold.Enabled)
            {
                // lifecycle operations are rare: one work item each is cheap
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => ((MutationSample)state!).Record(),
                    new MutationSample(
                        this,
                        operation,
                        (double)(acquired - start) / Stopwatch.Frequency,
                        (double)(released - acquired) / Stopwatch.Frequency));
            }
        }

        /// <summary>
        /// Disposes the meter: the instruments stop reporting.
        /// </summary>
        public void Close()
        {
            Meter.Dispose();
        }

        /// <summary>
        /// Adds one to the count of a kind and path on the caller's stripe.
        /// </summary>
        private void Count(int kind, string path)
        {
            int slot = (kind * 2) + (path == SampledPath ? 0 : 1);
            int stripe = Environment.CurrentManagedThreadId & (kStripes - 1);
            Interlocked.Increment(ref m_counts[((stripe * kSlots) + slot) * kPadding]);
        }

        /// <summary>
        /// The cumulative counts of a kind, one measurement per path.
        /// </summary>
        private Measurement<long>[] Observe(int kind)
        {
            return
            [
                new Measurement<long>(Sum((kind * 2) + 0), new KeyValuePair<string, object?>(kPathTag, SampledPath)),
                new Measurement<long>(Sum((kind * 2) + 1), new KeyValuePair<string, object?>(kPathTag, ReportedPath))
            ];
        }

        private long Sum(int slot)
        {
            long sum = 0;
            for (int stripe = 0; stripe < kStripes; stripe++)
            {
                sum += Volatile.Read(ref m_counts[((stripe * kSlots) + slot) * kPadding]);
            }
            return sum;
        }

        /// <summary>
        /// One lifecycle mutation's durations, recorded on the thread pool.
        /// </summary>
        private sealed class MutationSample(
            NodeManagerMetrics owner,
            string operation,
            double waitSeconds,
            double holdSeconds)
        {
            public void Record()
            {
                try
                {
                    var tag = new KeyValuePair<string, object?>(kOperationTag, operation);
                    owner.m_mutationWait.Record(waitSeconds, tag);
                    owner.m_mutationHold.Record(holdSeconds, tag);
                }
                catch (Exception)
                {
                    // a failing listener loses this measurement; it must not fault a pool thread
                }
            }
        }

        private const string kPathTag = "opcua.path";
        private const string kOperationTag = "opcua.operation";
        private const int kReused = 0;
        private const int kValidated = 1;
        // stripes of the verdict counts, so that sampling threads do not share a counter
        private const int kStripes = 16;
        // reused and validated, by sampled and reported path
        private const int kSlots = 4;
        // one counter per cache line
        private const int kPadding = 8;
        private readonly long[] m_counts = new long[kStripes * kSlots * kPadding];
        private readonly ObservableCounter<long> m_verdictReused;
        private readonly ObservableCounter<long> m_verdictValidated;
        private readonly Histogram<double> m_mutationWait;
        private readonly Histogram<double> m_mutationHold;
    }
}
