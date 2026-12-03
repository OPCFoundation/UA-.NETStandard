// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Threading;

namespace Opc.Ua.Perf.ServerLoadHarness
{
    /// <summary>
    /// Listens in the server child (<c>--meters 1</c>) to the node manager instruments of the
    /// server: the cached exact-source read verdicts of monitored items, reused or validated again
    /// per path, and the wait for and hold of the lifecycle mutation per operation.
    /// </summary>
    /// <remarks>
    /// Without a listener those instruments return after one check. The listener makes each
    /// measurement call back here, so it is off by default and a run that reports it measures the
    /// listener's cost too. The counts are striped by thread so the callback does not contend.
    /// </remarks>
    internal sealed class ServerMeters : IDisposable
    {
        private const string kVerdictPrefix = "opcua.server.monitored_item.read_verdict.";
        private const string kMutationPrefix = "opcua.server.lifecycle.mutation.";

        public ServerMeters()
        {
            m_listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Name.StartsWith(kVerdictPrefix, StringComparison.Ordinal) ||
                        instrument.Name.StartsWith(kMutationPrefix, StringComparison.Ordinal))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            m_listener.SetMeasurementEventCallback<long>(OnCount);
            m_listener.SetMeasurementEventCallback<double>(OnDuration);
            m_listener.Start();
        }

        /// <summary>
        /// Starts a new measurement window.
        /// </summary>
        public void Mark()
        {
            Array.Clear(m_counts);
            lock (m_durations)
            {
                m_durations.Clear();
            }
        }

        /// <summary>
        /// The window's counts and durations as space-separated key=value pairs: verdict reuses
        /// and validations per path with the hit rate, and mutation wait and hold per operation as
        /// <c>count/p50/p99/max</c> in milliseconds.
        /// </summary>
        public string Report()
        {
            var report = new List<string>();
            for (int path = 0; path < s_paths.Length; path++)
            {
                long reused = Sum(path * 2);
                long validated = Sum((path * 2) + 1);
                double rate = reused + validated == 0 ? 0 : 100.0 * reused / (reused + validated);
                report.Add(FormattableString.Invariant(
                    $"verdict{s_paths[path]}Reused={reused} verdict{s_paths[path]}Validated={validated} verdict{s_paths[path]}Hit%={rate:F1}"));
            }
            lock (m_durations)
            {
                foreach (KeyValuePair<string, List<double>> entry in m_durations)
                {
                    List<double> values = entry.Value;
                    values.Sort();
                    report.Add(FormattableString.Invariant(
                        $"{entry.Key}={values.Count}/{Percentile(values, 0.5):F2}/{Percentile(values, 0.99):F2}/{values[^1]:F2}"));
                }
            }
            return string.Join(' ', report);
        }

        public void Dispose()
        {
            m_listener.Dispose();
        }

        private void OnCount(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            int path = Array.IndexOf(s_pathTags, Tag(tags, "opcua.path"));
            if (path < 0)
            {
                return;
            }
            int slot = (path * 2) + (instrument.Name.EndsWith(".reused", StringComparison.Ordinal) ? 0 : 1);
            int stripe = Environment.CurrentManagedThreadId & (kStripes - 1);
            Interlocked.Add(ref m_counts[((stripe * kSlots) + slot) * kPadding], value);
        }

        private void OnDuration(Instrument instrument, double seconds, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            // lifecycle operations are rare: a lock and a list per key are cheap enough
            string kind = instrument.Name.EndsWith(".wait", StringComparison.Ordinal) ? "Wait" : "Hold";
            string operation = Tag(tags, "opcua.operation") ?? "unknown";
            string key = string.Create(CultureInfo.InvariantCulture,
                $"lcMutation{kind}Ms.{operation}");
            lock (m_durations)
            {
                if (!m_durations.TryGetValue(key, out List<double>? values))
                {
                    values = [];
                    m_durations[key] = values;
                }
                values.Add(seconds * 1000);
            }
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

        private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == name)
                {
                    return tag.Value as string;
                }
            }
            return null;
        }

        private static double Percentile(List<double> sorted, double quantile)
        {
            return sorted[Math.Min(sorted.Count - 1, (int)(quantile * sorted.Count))];
        }

        // paths as the server tags them, and as the report names them
        private static readonly string[] s_pathTags = ["sampled", "reported"];
        private static readonly string[] s_paths = ["Sampled", "Reported"];

        private const int kStripes = 64;
        private const int kSlots = 4;
        // one counter per cache line
        private const int kPadding = 8;
        private readonly long[] m_counts = new long[kStripes * kSlots * kPadding];
        private readonly Dictionary<string, List<double>> m_durations = new(StringComparer.Ordinal);
        private readonly MeterListener m_listener;
    }
}
