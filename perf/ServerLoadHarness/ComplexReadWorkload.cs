// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.Perf.ServerLoadHarness
{
    /// <summary>
    /// Selects client initialization and the representation the workload must verify.
    /// </summary>
    internal enum ComplexReadMode
    {
        /// <summary>Leave custom types unregistered.</summary>
        Off,
        /// <summary>Load the complete model before the first request.</summary>
        Eager,
        /// <summary>Resolve the required types before delivering each response.</summary>
        Materialized,
        /// <summary>Receive encoded bodies and optionally resolve them in the workload.</summary>
        Explicit
    }

    /// <summary>
    /// Reads the same fixed-size, server-defined Vector on a new session per operation
    /// (complex-load) or on one warmed session (complex-read).
    /// </summary>
    internal sealed class ComplexReadWorkload : Workload
    {
        /// <summary>
        /// Selects a reusable session or a fresh connection for each measured read.
        /// </summary>
        internal ComplexReadWorkload(
            ISession? warmSession, Func<ManagedSessionBuilder> createClient, ComplexReadMode mode, bool resolve)
        {
            m_warmSession = warmSession;
            m_createClient = createClient;
            m_mode = mode;
            m_resolve = resolve;
        }

        /// <summary>
        /// Gets the number of cycles completed inside the measurement window.
        /// </summary>
        public override double Operations => m_completed;

        /// <summary>
        /// Identifies whether the reported cost includes opening and closing a session.
        /// </summary>
        public override string OperationName => m_warmSession == null ? "session + first read" : "read";

        /// <summary>
        /// Resolves the test node and checks a complete read before measurement.
        /// </summary>
        public override Task SetupAsync()
        {
            if (m_warmSession != null)
            {
                m_node = GetNode(m_warmSession);
            }
            return CycleAsync();
        }

        /// <summary>
        /// Counts successful cycles without interrupting the last conversion at the window boundary.
        /// </summary>
        public override async Task RunAsync(CancellationToken ct)
        {
            // Finish the last cycle so cancellation cannot mask a failed read or discovery.
            while (!ct.IsCancellationRequested)
            {
                int epoch = Volatile.Read(ref m_epoch);
                await CycleAsync().ConfigureAwait(false);
                if (epoch == Volatile.Read(ref m_epoch))
                {
                    Interlocked.Increment(ref m_operations);
                }
            }
        }

        /// <summary>
        /// Excludes warmup cycles, including a read that straddles the measurement boundary.
        /// </summary>
        public override void ResetStats()
        {
            Interlocked.Increment(ref m_epoch);
            Interlocked.Exchange(ref m_operations, 0);
        }

        /// <summary>
        /// Reports the selected delivery mode, throughput and elapsed time per completed cycle.
        /// </summary>
        public override string Report(double seconds)
        {
            string mode = m_mode.ToString().ToLowerInvariant();
            return FormattableString.Invariant($"mode={mode} resolve={m_resolve} operations={m_completed} ") +
                FormattableString.Invariant(
                    $"req/s={m_completed / m_seconds:F0} elapsedUs={m_seconds * 1e6 / m_completed:F3} errors=0");
        }

        /// <summary>
        /// Freeze the count at the client measurement boundary, before waiting for the server report.
        /// </summary>
        internal void EndMeasurement(ProcessStats start, ProcessStats end)
        {
            m_completed = Interlocked.Read(ref m_operations);
            m_seconds = Stopwatch.GetElapsedTime(start.Timestamp, end.Timestamp).TotalSeconds;
            if (m_completed == 0)
            {
                throw new InvalidOperationException("No completed complex-type operations; increase --duration.");
            }
        }

        private async Task CycleAsync()
        {
            if (m_warmSession != null)
            {
                await ReadAsync(m_warmSession, m_node).ConfigureAwait(false);
                return;
            }

            ManagedSession session = await m_createClient().ConnectAsync().ConfigureAwait(false);
            await using ConfiguredAsyncDisposable dispose = session.ConfigureAwait(false);
            await ReadAsync(session, GetNode(session)).ConfigureAwait(false);
        }

        private NodeId GetNode(ISession session)
        {
            // Check a second, unrequested type to distinguish a full load from on-demand discovery.
            bool eager = m_mode == ComplexReadMode.Eager;
            if (session.Factory.ContainsEncodeableType(TestData.DataTypeIds.Vector) != eager ||
                session.Factory.ContainsEncodeableType(TestData.DataTypeIds.ScalarStructureDataType) != eager)
            {
                throw new InvalidOperationException("Unexpected TestData registration for " + m_mode);
            }
            return ExpandedNodeId.ToNodeId(
                TestData.VariableIds.Data_Static_Structure_VectorStructure,
                session.NamespaceUris);
        }

        private async Task ReadAsync(ISession session, NodeId node)
        {
            DataValue sample = await session.ReadValueAsync(node).ConfigureAwait(false);
            if (!StatusCode.IsGood(sample.StatusCode) || !sample.WrappedValue.TryGetValue(out ExtensionObject body))
            {
                throw new InvalidOperationException("Vector read failed: " + sample.StatusCode);
            }
            if (m_mode is ComplexReadMode.Explicit or ComplexReadMode.Off)
            {
                if (!body.TryGetAsBinary(out ByteString bytes) || bytes.Length != 3 * sizeof(double))
                {
                    throw new InvalidOperationException("Expected the raw binary Vector.");
                }
                if (!m_resolve)
                {
                    return;
                }
                body = await body.ResolveAsync().ConfigureAwait(false);
            }
            if (!body.TryGetValue(out IEncodeable? decoded) || decoded is not IStructure vector ||
                !vector["X"].TryGetValue(out double _))
            {
                throw new InvalidOperationException("Expected a decoded Vector with a Double X field.");
            }
        }

        private readonly ISession? m_warmSession;
        private readonly Func<ManagedSessionBuilder> m_createClient;
        private readonly ComplexReadMode m_mode;
        private readonly bool m_resolve;
        private NodeId m_node;
        private int m_epoch;
        private long m_operations;
        private long m_completed;
        private double m_seconds;
    }
}
