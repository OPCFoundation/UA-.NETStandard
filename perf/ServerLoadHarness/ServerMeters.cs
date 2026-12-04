// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;

namespace Opc.Ua.Perf.ServerLoadHarness
{
    /// <summary>
    /// Listens in the server child (<c>--meters 1</c>) to the node manager instruments of the
    /// server: the cached exact-source read verdicts of monitored items, reused or validated again
    /// per path, and the wait for and hold of the lifecycle mutation per operation.
    /// </summary>
    /// <remarks>
    /// Without a listener those instruments return after one check. With it the server counts each
    /// verdict on a striped counter, so the option is off by default and a run that reports it
    /// measures that cost too. The verdict counters are observable: they are read here at the mark
    /// and at the report. The mutation durations arrive from the thread pool.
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
            m_base = Collect();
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
            long[] counts = Collect();
            for (int path = 0; path < s_paths.Length; path++)
            {
                long reused = counts[path * 2] - m_base[path * 2];
                long validated = counts[(path * 2) + 1] - m_base[(path * 2) + 1];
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
            // cumulative values, one per path and instrument; summed over meters (servers)
            int slot = (path * 2) + (instrument.Name.EndsWith(".reused", StringComparison.Ordinal) ? 0 : 1);
            m_collected[slot] += value;
        }

        /// <summary>
        /// Reads the cumulative verdict counts of the observable counters.
        /// </summary>
        private long[] Collect()
        {
            lock (m_collected)
            {
                Array.Clear(m_collected);
                m_listener.RecordObservableInstruments();
                return (long[])m_collected.Clone();
            }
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

        // reused and validated, by sampled and reported path
        private readonly long[] m_collected = new long[4];
        private long[] m_base = new long[4];
        private readonly Dictionary<string, List<double>> m_durations = new(StringComparer.Ordinal);
        private readonly MeterListener m_listener;
    }
}
