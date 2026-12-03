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
        /// Reused and validated verdicts are counted per path tag.
        /// </summary>
        [Test]
        public void VerdictCountersCountPerPath()
        {
            // a tag value of this test alone: other tests' servers report the real paths concurrently
            string path = "test-" + Guid.NewGuid().ToString("N");
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            var counts = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            using MeterListener listener = Listen<long>((name, value, tag) =>
            {
                if (tag == path)
                {
                    counts.AddOrUpdate(name, value, (_, current) => current + value);
                }
            }, "opcua.path");

            metrics.VerdictReused(path);
            metrics.VerdictReused(path);
            metrics.VerdictValidated(path);

            Assert.That(counts.TryGetValue("opcua.server.monitored_item.read_verdict.reused", out long reused) ? reused : 0, Is.EqualTo(2));
            Assert.That(counts.TryGetValue("opcua.server.monitored_item.read_verdict.validated", out long validated) ? validated : 0, Is.EqualTo(1));
            metrics.Close();
        }

        /// <summary>
        /// A timed mutation records its wait when acquired and its hold when released, once.
        /// </summary>
        [Test]
        public async Task MutationRecordsWaitAndHoldOnceAsync()
        {
            string operation = "test-" + Guid.NewGuid().ToString("N");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            var recorded = new ConcurrentQueue<(string Name, double Seconds)>();
            using MeterListener listener = Listen<double>((name, value, tag) =>
            {
                if (tag == operation)
                {
                    recorded.Enqueue((name, value));
                }
            }, "opcua.operation");
            using var writer = new LifecycleWriter();
            using LifecycleWriter.OperationLifetime lifetime = writer.EnterOperation();

            LifecycleWriter.Mutation mutation = await writer.BeginMutationAsync(metrics, operation, timeout.Token)
                .ConfigureAwait(false);
            // nothing is recorded while the mutation is held
            Assert.That(recorded, Is.Empty);

            mutation.Dispose();
            mutation.Dispose();
            Assert.That(recorded, Has.Count.EqualTo(2));
            (string Name, double Seconds) wait = recorded.ToArray()[0];
            Assert.That(wait.Name, Is.EqualTo("opcua.server.lifecycle.mutation.wait"));
            Assert.That(wait.Seconds, Is.GreaterThanOrEqualTo(0));
            (string Name, double Seconds) hold = recorded.ToArray()[1];
            Assert.That(hold.Name, Is.EqualTo("opcua.server.lifecycle.mutation.hold"));
            Assert.That(hold.Seconds, Is.GreaterThanOrEqualTo(0));

            // an untimed mutation records nothing
            using (await writer.BeginMutationAsync(timeout.Token).ConfigureAwait(false))
            {
            }
            Assert.That(recorded, Has.Count.EqualTo(2));
            metrics.Close();
        }

        /// <summary>
        /// A listener that throws neither fails the read check nor leaves the lifecycle mutation held.
        /// </summary>
        [Test]
        public async Task ThrowingListenerDoesNotLeakMutationAsync()
        {
            string tag = "test-" + Guid.NewGuid().ToString("N");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var metrics = new NodeManagerMetrics(NUnitTelemetryContext.Create());
            int calls = 0;
            using MeterListener doubles = Listen<double>((name, value, t) =>
            {
                if (t == tag)
                {
                    Interlocked.Increment(ref calls);
                    throw new InvalidOperationException("listener failure");
                }
            }, "opcua.operation");
            using MeterListener longs = Listen<long>((name, value, t) =>
            {
                if (t == tag)
                {
                    Interlocked.Increment(ref calls);
                    throw new InvalidOperationException("listener failure");
                }
            }, "opcua.path");
            using var writer = new LifecycleWriter();
            using LifecycleWriter.OperationLifetime lifetime = writer.EnterOperation();

            Assert.DoesNotThrow(() => metrics.VerdictReused(tag));
            Assert.DoesNotThrow(() => metrics.VerdictValidated(tag));
            LifecycleWriter.Mutation first = await writer.BeginMutationAsync(metrics, tag, timeout.Token)
                .ConfigureAwait(false);
            Assert.DoesNotThrow(first.Dispose);

            // the mutation was released: a second one is admitted at once
            LifecycleWriter.Mutation second = await writer.BeginMutationAsync(metrics, tag, timeout.Token)
                .ConfigureAwait(false);
            second.Dispose();
            Assert.That(Volatile.Read(ref calls), Is.EqualTo(6));
            metrics.Close();
        }

        private static MeterListener Listen<T>(Action<string, T, string?> onMeasurement, string tagName)
            where T : struct
        {
            var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Name.StartsWith("opcua.server.monitored_item.read_verdict.", StringComparison.Ordinal) ||
                        instrument.Name.StartsWith("opcua.server.lifecycle.mutation.", StringComparison.Ordinal))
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
