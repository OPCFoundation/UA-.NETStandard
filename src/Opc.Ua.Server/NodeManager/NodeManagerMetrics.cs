// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Server-wide instruments of the node manager layer: how often a monitored item's cached
    /// exact-source read verdict is reused or computed again, and how long lifecycle operations wait
    /// for and hold the lifecycle mutation.
    /// </summary>
    /// <remarks>
    /// One instance belongs to each <see cref="MasterNodeManager"/>, which closes it when it is disposed.
    /// Monitored nodes and sampling groups only reference it.
    /// An instrument without a listener returns from <c>Add</c> or <c>Record</c> after one check, so
    /// the per-sample and per-notification counters cost nothing measurable unless a listener
    /// (<c>dotnet-counters</c>, an OpenTelemetry exporter, a <see cref="MeterListener"/>) enables them.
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
        /// <param name="telemetry">The server's telemetry context.</param>
        public NodeManagerMetrics(ITelemetryContext telemetry)
        {
            m_meter = telemetry.CreateMeter();
            m_verdictReused = m_meter.CreateCounter<long>(
                "opcua.server.monitored_item.read_verdict.reused",
                description: "Exact-source read checks of monitored items answered from a cached verdict, by path.");
            m_verdictValidated = m_meter.CreateCounter<long>(
                "opcua.server.monitored_item.read_verdict.validated",
                description: "Exact-source read checks of monitored items computed again (cache miss), by path.");
            m_mutationWait = m_meter.CreateHistogram<double>(
                "opcua.server.lifecycle.mutation.wait",
                unit: "s",
                description: "Time a lifecycle operation waited for the lifecycle mutation, by operation.");
            m_mutationHold = m_meter.CreateHistogram<double>(
                "opcua.server.lifecycle.mutation.hold",
                unit: "s",
                description: "Time a lifecycle operation held the lifecycle mutation, by operation.");
        }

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
                m_verdictReused.Add(1, new KeyValuePair<string, object?>(kPathTag, path));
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
                m_verdictValidated.Add(1, new KeyValuePair<string, object?>(kPathTag, path));
            }
        }

        /// <summary>
        /// Records the wait for the lifecycle mutation that ended at <paramref name="acquired"/>.
        /// </summary>
        /// <param name="operation">The operation tag.</param>
        /// <param name="start">The <see cref="Stopwatch"/> timestamp before the wait.</param>
        /// <param name="acquired">The <see cref="Stopwatch"/> timestamp after the wait.</param>
        public void RecordMutationWait(string operation, long start, long acquired)
        {
            m_mutationWait.Record(
                (double)(acquired - start) / Stopwatch.Frequency,
                new KeyValuePair<string, object?>(kOperationTag, operation));
        }

        /// <summary>
        /// Records the hold of the lifecycle mutation acquired at <paramref name="acquired"/>.
        /// </summary>
        /// <param name="operation">The operation tag.</param>
        /// <param name="acquired">The <see cref="Stopwatch"/> timestamp of the acquisition.</param>
        public void RecordMutationHold(string operation, long acquired)
        {
            m_mutationHold.Record(
                (double)(Stopwatch.GetTimestamp() - acquired) / Stopwatch.Frequency,
                new KeyValuePair<string, object?>(kOperationTag, operation));
        }

        /// <summary>
        /// Disposes the meter: the instruments stop reporting.
        /// </summary>
        public void Close()
        {
            m_meter.Dispose();
        }

        private const string kPathTag = "opcua.path";
        private const string kOperationTag = "opcua.operation";
        private readonly Meter m_meter;
        private readonly Counter<long> m_verdictReused;
        private readonly Counter<long> m_verdictValidated;
        private readonly Histogram<double> m_mutationWait;
        private readonly Histogram<double> m_mutationHold;
    }
}
