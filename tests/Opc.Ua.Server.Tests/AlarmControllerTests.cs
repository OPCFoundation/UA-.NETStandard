// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Alarms;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests for the alarm simulation that drives the Quickstarts alarm node manager
    /// in CTT mode.
    /// </summary>
    [TestFixture]
    [Category("Alarms")]
    [Parallelizable]
    public class AlarmControllerTests
    {
        private static readonly string[] s_limitStates = ["HighHigh", "High", "Normal", "Low", "LowLow"];

        [Test]
        public void BooleanAndAnalogSourcesChangeStateOnTheSameStep()
        {
            // CTT A and C Enable Test_003 needs an active event from every alarm type
            // within a tenth of the Alarm Cycle Time. That only holds deterministically
            // when the boolean and analog sources cross their limits on the same step.
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var analog = new SteppableAlarmController(new BaseDataVariableState(null), isBoolean: false, telemetry);
            var boolean = new SteppableAlarmController(new BaseDataVariableState(null), isBoolean: true, telemetry);
            analog.Start(uint.MaxValue);
            boolean.Start(uint.MaxValue);

            var bands = new HashSet<string>();
            for (int step = 0; step < 80; step++)
            {
                (int analogValue, bool analogActive) = analog.Step();
                (int booleanValue, bool booleanActive) = boolean.Step();

                Assert.That(booleanValue, Is.EqualTo(analogValue), $"step {step}");
                bool limitActive = analogValue >= AlarmDefines.HIGH_ALARM ||
                    analogValue <= AlarmDefines.LOW_ALARM;
                Assert.That(booleanActive, Is.EqualTo(limitActive), $"step {step} value {booleanValue}");
                Assert.That(analogActive, Is.EqualTo(limitActive), $"step {step} value {analogValue}");

                bands.Add(analogValue switch
                {
                    >= AlarmDefines.HIGHHIGH_ALARM => "HighHigh",
                    >= AlarmDefines.HIGH_ALARM => "High",
                    <= AlarmDefines.LOWLOW_ALARM => "LowLow",
                    <= AlarmDefines.LOW_ALARM => "Low",
                    _ => "Normal"
                });
            }

            Assert.That(bands, Is.EquivalentTo(s_limitStates),
                "One simulation period must visit every limit state.");
        }

        [Test]
        public async Task RateSourceNeverPairsASampleWithTheTimestampOfAnotherAsync()
        {
            // A client computes the rate from two values and their source timestamps.
            const int requiredChanges = 10_000;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var context = new SystemContext(telemetry);
            var variable = new BaseDataVariableState(null) { Value = -1.0 };
            var controller = new RateOfChangeAlarmController(variable, 1000, false, telemetry);

            using var done = new CancellationTokenSource();
            int changes = 0;
            Task<int> reader = Task.Run(() =>
            {
                int torn = 0;
                ValueReadRequest last = variable.CreateValueReadRequest(default, default);
                while (!done.IsCancellationRequested)
                {
                    ValueReadRequest read = variable.CreateValueReadRequest(default, default);
                    if (read.CachedValue != last.CachedValue == (read.CachedTimestamp == last.CachedTimestamp))
                    {
                        torn++;
                    }
                    if (read.CachedValue != last.CachedValue)
                    {
                        Interlocked.Increment(ref changes);
                    }
                    last = read;
                }
                return torn;
            });
            try
            {
                // Write until the reader saw enough samples change, however late it starts.
                var elapsed = Stopwatch.StartNew();
                for (int i = 0;
                    Volatile.Read(ref changes) < requiredChanges && elapsed.Elapsed < TimeSpan.FromSeconds(30);
                    i++)
                {
                    controller.AddManualSample(context, i, StatusCodes.Good);
                }
            }
            finally
            {
                done.Cancel();
            }

            int tornReads = await reader.ConfigureAwait(false);
            Assert.That(changes, Is.GreaterThanOrEqualTo(requiredChanges), "Samples the reader saw change");
            Assert.That(tornReads, Is.Zero);
        }

        [Test]
        public void ControllersScheduleTheirStepsOnSharedIntervalBoundaries()
        {
            // Two controllers that stepped a few milliseconds apart must still be due in the
            // same simulation pass; relative scheduling let them drift a timer tick apart.
            var analogStep = new DateTime(2026, 9, 14, 9, 17, 4, 980, DateTimeKind.Local);
            DateTime booleanStep = analogStep.AddMilliseconds(15);

            DateTime analogNext = SteppableAlarmController.NextBoundary(analogStep, 1000);
            DateTime booleanNext = SteppableAlarmController.NextBoundary(booleanStep, 1000);

            Assert.That(analogNext, Is.EqualTo(new DateTime(2026, 9, 14, 9, 17, 5, DateTimeKind.Local)));
            Assert.That(booleanNext, Is.EqualTo(analogNext));
            Assert.That(analogNext.Kind, Is.EqualTo(DateTimeKind.Local));
            Assert.That(
                SteppableAlarmController.NextBoundary(analogNext.AddMilliseconds(2), 1000),
                Is.EqualTo(analogNext.AddSeconds(1)),
                "A step taken just after a boundary is due at the next one.");
        }

        private sealed class SteppableAlarmController : AlarmController
        {
            public SteppableAlarmController(
                BaseDataVariableState variable,
                bool isBoolean,
                ITelemetryContext telemetry)
                : base(variable, 1000, isBoolean, telemetry)
            {
            }

            public (int Value, bool Active) Step()
            {
                int value = 0;
                bool active = false;
                GetValue(ref value, ref active);
                return (value, active);
            }

            public static DateTime NextBoundary(DateTime now, int interval)
            {
                return GetNextIntervalBoundary(now, interval);
            }
        }
    }
}
