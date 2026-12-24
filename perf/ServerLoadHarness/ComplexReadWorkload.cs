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
    /// Reads the same fixed-size, server-defined Vector on a new session per operation
    /// (complex-load) or on one warmed session (complex-read).
    /// </summary>
    internal sealed class ComplexReadWorkload(
        ISession? warmSession,
        Func<ManagedSessionBuilder> createClient,
        string mode,
        bool resolve) : Workload
    {
        public override double Operations => m_completed;

        public override string OperationName => warmSession == null ? "session + first read" : "read";

        public override Task SetupAsync()
        {
            if (warmSession != null)
            {
                m_node = GetNode(warmSession);
            }
            return CycleAsync();
        }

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

        public override void ResetStats()
        {
            Interlocked.Increment(ref m_epoch);
            Interlocked.Exchange(ref m_operations, 0);
        }

        public override string Report(double seconds)
        {
            return FormattableString.Invariant($"mode={mode} resolve={resolve} operations={m_completed} ") +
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
            if (warmSession != null)
            {
                await ReadAsync(warmSession, m_node).ConfigureAwait(false);
                return;
            }

            ManagedSession session = await createClient().ConnectAsync().ConfigureAwait(false);
            await using ConfiguredAsyncDisposable dispose = session.ConfigureAwait(false);
            await ReadAsync(session, GetNode(session)).ConfigureAwait(false);
        }

        private NodeId GetNode(ISession session)
        {
            // Check a second, unrequested type to distinguish a full load from on-demand discovery.
            bool eager = mode == "eager";
            if (session.Factory.ContainsEncodeableType(TestData.DataTypeIds.Vector) != eager ||
                session.Factory.ContainsEncodeableType(TestData.DataTypeIds.ScalarStructureDataType) != eager)
            {
                throw new InvalidOperationException("Unexpected TestData registration for " + mode);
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
            if (mode is "explicit" or "off")
            {
                if (!body.TryGetAsBinary(out ByteString bytes) || bytes.Length != 3 * sizeof(double))
                {
                    throw new InvalidOperationException("Expected the raw binary Vector.");
                }
                if (!resolve)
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

        private NodeId m_node;
        private int m_epoch;
        private long m_operations;
        private long m_completed;
        private double m_seconds;
    }
}
