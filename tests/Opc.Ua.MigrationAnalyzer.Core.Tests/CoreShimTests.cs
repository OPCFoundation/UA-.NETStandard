// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [NonParallelizable]
    public class CoreShimTests
    {
        [Test]
        public void HiResClockReturnsCurrentTime()
        {
            DateTime now = HiResClock.UtcNow;

            Assert.That(now, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
            Assert.That(HiResClock.TicksPerMillisecond, Is.GreaterThan(0));
        }

        [Test]
        public void TraceMaskRoundTrips()
        {
            int original = Utils.TraceMask;
            try
            {
                Utils.SetTraceMask(Utils.TraceMasks.Error);
                Assert.That(Utils.TraceMask, Is.EqualTo(Utils.TraceMasks.Error));
            }
            finally
            {
                Utils.SetTraceMask(original);
            }
        }

        [Test]
        public void TraceRaisesTraceEvent()
        {
            int original = Utils.TraceMask;
            string? received = null;
            void OnTrace(object? sender, TraceEventArgs e)
            {
                received = e.Format;
            }

            Utils.Tracing.TraceEventHandler += OnTrace;
            try
            {
                Utils.SetTraceMask(Utils.TraceMasks.All);
                Utils.UseTraceEvent = true;
                Utils.LogWarning("shim trace {0}", 1);

                Assert.That(received, Is.EqualTo("shim trace {0}"));
            }
            finally
            {
                Utils.Tracing.TraceEventHandler -= OnTrace;
                Utils.UseTraceEvent = false;
                Utils.SetTraceMask(original);
            }
        }

        [Test]
        public void CalculateSecurityLevelRanksSignAndEncrypt()
        {
            byte none = ServerSecurityPolicy.CalculateSecurityLevel(
                MessageSecurityMode.None,
                SecurityPolicies.None);
            byte encrypted = ServerSecurityPolicy.CalculateSecurityLevel(
                MessageSecurityMode.SignAndEncrypt,
                SecurityPolicies.Basic256Sha256);

            Assert.That(encrypted, Is.GreaterThan(none));
        }

        [Test]
        public void GetTimeZoneInfoReturnsLocalOffset()
        {
            TimeZoneDataType timeZone = Utils.GetTimeZoneInfo();

            Assert.That(
                timeZone.Offset,
                Is.EqualTo((short)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes));
        }
    }
}
