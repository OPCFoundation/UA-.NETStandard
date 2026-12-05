// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies the node manager instruments: verdict counters and lifecycle mutation timings.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerMetricsTests
    {
        /// <summary>
        /// Reused and validated verdicts are counted per path, and only a collection reads them:
        /// counting never calls the listener.
        /// </summary>
        [Test]
        public void VerdictCountersCountPerPathWithoutCallingTheListener()
        {
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            var counts = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            using MeterListener listener = Listen<long>(metrics, (name, value, path) =>
                counts[name + "|" + path] = value);

            metrics.VerdictReused(NodeManagerMetrics.SampledPath);
            metrics.VerdictReused(NodeManagerMetrics.SampledPath);
            metrics.VerdictValidated(NodeManagerMetrics.SampledPath);
            metrics.VerdictReused(NodeManagerMetrics.ReportedPath);
            Assert.That(counts, Is.Empty);

            listener.RecordObservableInstruments();
            Assert.That(counts["opcua.server.monitored_item.read_verdict.reused|sampled"], Is.EqualTo(2));
            Assert.That(counts["opcua.server.monitored_item.read_verdict.validated|sampled"], Is.EqualTo(1));
            Assert.That(counts["opcua.server.monitored_item.read_verdict.reused|reported"], Is.EqualTo(1));
            Assert.That(counts["opcua.server.monitored_item.read_verdict.validated|reported"], Is.Zero);
            metrics.Close();
        }

        /// <summary>
        /// Without a listener the counters count nothing.
        /// </summary>
        [Test]
        public void VerdictCountersAreOffWithoutListener()
        {
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            metrics.VerdictReused(NodeManagerMetrics.SampledPath);

            var counts = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            using MeterListener listener = Listen<long>(metrics, (name, value, path) =>
                counts[name + "|" + path] = value);
            listener.RecordObservableInstruments();
            Assert.That(counts["opcua.server.monitored_item.read_verdict.reused|sampled"], Is.Zero);
            metrics.Close();
        }

        /// <summary>
        /// A timed mutation records its wait and its hold once, after the release and off the
        /// releasing thread; an untimed mutation records nothing.
        /// </summary>
        [Test]
        public async Task MutationRecordsWaitAndHoldOnceAfterReleaseAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            var recorded = new ConcurrentQueue<(string Name, double Seconds, string? Operation)>();
            using var bothRecorded = new SemaphoreSlim(0);
            using MeterListener listener = Listen<double>(metrics, (name, value, operation) =>
            {
                recorded.Enqueue((name, value, operation));
                bothRecorded.Release();
            }, "opcua.operation");
            using var writer = new LifecycleWriter();
            using LifecycleWriter.OperationLifetime lifetime = writer.EnterOperation();

            using (await writer.BeginMutationAsync(timeout.Token).ConfigureAwait(false))
            {
            }
            LifecycleWriter.Mutation mutation = await writer.BeginMutationAsync(metrics, "commit", timeout.Token)
                .ConfigureAwait(false);
            Assert.That(recorded, Is.Empty);

            mutation.Dispose();
            mutation.Dispose();
            await bothRecorded.WaitAsync(timeout.Token).ConfigureAwait(false);
            await bothRecorded.WaitAsync(timeout.Token).ConfigureAwait(false);
            (string Name, double Seconds, string? Operation)[] values = recorded.ToArray();
            Assert.That(values, Has.Length.EqualTo(2));
            Assert.That(values[0].Name, Is.EqualTo("opcua.server.lifecycle.mutation.wait"));
            Assert.That(values[1].Name, Is.EqualTo("opcua.server.lifecycle.mutation.hold"));
            Assert.That(values[0].Operation, Is.EqualTo("commit"));
            Assert.That(values[0].Seconds, Is.GreaterThanOrEqualTo(0));
            Assert.That(values[1].Seconds, Is.GreaterThanOrEqualTo(0));
            metrics.Close();
        }

        /// <summary>
        /// A listener that blocks or throws neither holds up the release nor keeps the mutation held.
        /// </summary>
        [Test]
        public async Task BlockingThrowingListenerDoesNotHoldMutationAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            using var unblock = new ManualResetEventSlim();
            using var entered = new SemaphoreSlim(0);
            using MeterListener listener = Listen<double>(metrics, (name, value, operation) =>
            {
                entered.Release();
                // a listener that waits for lifecycle work would deadlock if it ran on the releasing thread
                unblock.Wait(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("listener failure");
            }, "opcua.operation");
            using var writer = new LifecycleWriter();
            using LifecycleWriter.OperationLifetime lifetime = writer.EnterOperation();

            LifecycleWriter.Mutation first = await writer.BeginMutationAsync(metrics, "commit", timeout.Token)
                .ConfigureAwait(false);
            first.Dispose();
            await entered.WaitAsync(timeout.Token).ConfigureAwait(false);

            // the listener is still blocked, and the mutation is admitted again at once
            LifecycleWriter.Mutation second = await writer.BeginMutationAsync(timeout.Token).ConfigureAwait(false);
            second.Dispose();
            unblock.Set();
            metrics.Close();
        }

        private static MeterListener Listen<T>(
            NodeManagerMetrics metrics,
            Action<string, T, string?> onMeasurement,
            string tagName = "opcua.path")
            where T : struct
        {
            var listener = new MeterListener
            {
                // only this test's meter: other tests' servers publish the same instrument names
                InstrumentPublished = (instrument, l) =>
                {
                    if (ReferenceEquals(instrument.Meter, metrics.Meter))
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<T>((instrument, value, tags, state) =>
            {
                string? tag = null;
                foreach (KeyValuePair<string, object?> item in tags)
                {
                    if (item.Key == tagName)
                    {
                        tag = item.Value as string;
                    }
                }
                onMeasurement(instrument.Name, value, tag);
            });
            listener.Start();
            return listener;
        }
    }
}
