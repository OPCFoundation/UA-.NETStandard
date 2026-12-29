// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// How fast the host reads a variable whose provider tells the shortest interval it supports.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// The host makes up for the samples it missed during a slow read. It keeps the interval between them
        /// when the variable tells one, also a very short one.
        /// </summary>
        [Test]
        public async Task MissedSamplesKeepAShortIntervalAsync([Values(0.5, 1)] double minimumInterval)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            var times = new ConcurrentQueue<long>();
            raw.MinimumSamplingIntervals[SpeedPath] = minimumInterval;
            raw.ValueRead = _ => times.Enqueue(Stopwatch.GetTimestamp());
            raw.BeforeReadOf[SpeedPath] = async () =>
            {
                // the first sample after the first value takes as long as several of them.
                if (times.Count == 2)
                {
                    await Task.Delay(400).ConfigureAwait(false);
                }
            };
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                await ReadTimesAsync(times, 9).ConfigureAwait(false);

                // a thread can be interrupted for longer than an interval before it looks at the clock. That
                // moves a single read, so at most two intervals can seem shorter.
                long[] samples = [.. times.Skip(2).Take(7)];
                double[] intervals =
                [
                    .. samples.Skip(1).Zip(samples, (next, last) => ToMilliseconds(next - last))
                ];
                Array.Sort(intervals);
                Assert.That(intervals[2], Is.GreaterThanOrEqualTo(minimumInterval));
            }
            finally
            {
                raw.BeforeReadOf.Clear();
                raw.ValueRead = null;
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// The checks before a read can take longer than the interval: the first one is the one of the sample,
        /// the second one the one of the read. The next sample waits for the interval from the read on.
        /// </summary>
        [Test]
        public async Task IntervalCountsFromTheReadOfTheProviderAsync([Values(1, 2)] int slowCheck)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            const double minimumInterval = 500;
            var times = new ConcurrentQueue<long>();
            int checks = 0;
            raw.MinimumSamplingIntervals[SpeedPath] = minimumInterval;
            raw.ValueRead = _ => times.Enqueue(Stopwatch.GetTimestamp());
            raw.BeforeMetadata = async () =>
            {
                // the checks after a read come at once, so this one belongs to a later sample.
                if (times.Count == 2 &&
                    ElapsedMilliseconds(times.Last()) > 200 &&
                    Interlocked.Increment(ref checks) == slowCheck)
                {
                    await Task.Delay(1200).ConfigureAwait(false);
                }
            };
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                await ReadTimesAsync(times, 5).ConfigureAwait(false);

                Assert.That(checks, Is.GreaterThanOrEqualTo(slowCheck));
                AssertIntervals(times, minimumInterval);
            }
            finally
            {
                raw.BeforeMetadata = null;
                raw.ValueRead = null;
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// An item that a client modifies is sampled together with other items from then on. That does not
        /// read the variable sooner than it supports.
        /// </summary>
        [Test]
        public async Task ItemModifiedAfterASampleKeepsTheIntervalAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            const double minimumInterval = 1000;
            var times = new ConcurrentQueue<long>();
            raw.MinimumSamplingIntervals[SpeedPath] = minimumInterval;
            raw.ValueRead = _ => times.Enqueue(Stopwatch.GetTimestamp());
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                // after the first value, and after a sample.
                for (int ii = 1; ii <= 3; ii++)
                {
                    await ReadTimesAsync(times, ii).ConfigureAwait(false);
                    MonitoredItemModifyResult modified = await client
                        .ModifyItemAsync(item.MonitoredItemId, null, ii % 2 == 0 ? 50 : 5000)
                        .ConfigureAwait(false);
                    Assert.That(modified.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
                await ReadTimesAsync(times, 4).ConfigureAwait(false);

                AssertIntervals(times, minimumInterval);
            }
            finally
            {
                raw.ValueRead = null;
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// An item that is enabled again needs a first value like a new one, which does not wait for the
        /// interval either.
        /// </summary>
        [Test]
        public async Task EnabledItemIsSampledAtOnceAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.MinimumSamplingIntervals[SpeedPath] = 60000;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Disabled).ConfigureAwait(false);
                await client.SetModeAsync(item.MonitoredItemId, MonitoringMode.Reporting).ConfigureAwait(false);

                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            }
            finally
            {
                raw.MinimumSamplingIntervals.Clear();
            }
        }

        /// <summary>
        /// Waits until the provider was read a number of times.
        /// </summary>
        private static async Task ReadTimesAsync(ConcurrentQueue<long> times, int count)
        {
            var elapsed = Stopwatch.StartNew();
            while (times.Count < count)
            {
                Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The provider is not sampled.");
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Checks the time between the reads of a provider. The provider looks at the clock a little later than
        /// the host, and not always by the same time.
        /// </summary>
        private static void AssertIntervals(IEnumerable<long> times, double minimumInterval)
        {
            long[] samples = [.. times];
            for (int ii = 1; ii < samples.Length; ii++)
            {
                Assert.That(
                    ToMilliseconds(samples[ii] - samples[ii - 1]),
                    Is.GreaterThanOrEqualTo(0.9 * minimumInterval),
                    "sample " + ii);
            }
        }

        private static double ElapsedMilliseconds(long since)
        {
            return ToMilliseconds(Stopwatch.GetTimestamp() - since);
        }

        private static double ToMilliseconds(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }
    }
}
