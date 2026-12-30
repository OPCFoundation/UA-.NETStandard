// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;
using Opc.Ua.Server.Alarms;

namespace Opc.Ua.Server.Tests.Alarms
{
    [TestFixture]
    [Category("Alarms")]
    [Parallelizable]
    public sealed class AlarmLimitEvaluatorTests
    {
        [TestCase(91, true, LimitAlarmStates.HighHigh)]
        [TestCase(90, true, LimitAlarmStates.HighHigh)]
        [TestCase(90, false, LimitAlarmStates.High)]
        [TestCase(70, true, LimitAlarmStates.High)]
        [TestCase(70, false, LimitAlarmStates.Inactive)]
        [TestCase(50, true, LimitAlarmStates.Inactive)]
        [TestCase(30, true, LimitAlarmStates.Low)]
        [TestCase(30, false, LimitAlarmStates.Inactive)]
        [TestCase(10, true, LimitAlarmStates.LowLow)]
        [TestCase(10, false, LimitAlarmStates.Low)]
        [TestCase(9, false, LimitAlarmStates.LowLow)]
        public void ValueIsComparedWithTheLimits(double value, bool activeAtLimit, LimitAlarmStates expected)
        {
            LimitAlarmState alarm = CreateAlarm();

            Assert.That(
                AlarmLimitEvaluator.GetState(alarm, value, activeAtLimit: activeAtLimit),
                Is.EqualTo(expected));
        }

        [TestCase(19.5, LimitAlarmStates.Inactive, LimitAlarmStates.Inactive)]
        [TestCase(19.5, LimitAlarmStates.High, LimitAlarmStates.High)]
        [TestCase(19, LimitAlarmStates.High, LimitAlarmStates.High)]
        [TestCase(18.9, LimitAlarmStates.High, LimitAlarmStates.Inactive)]
        [TestCase(19.5, LimitAlarmStates.HighHigh, LimitAlarmStates.High)]
        [TestCase(39, LimitAlarmStates.HighHigh, LimitAlarmStates.HighHigh)]
        [TestCase(39, LimitAlarmStates.High, LimitAlarmStates.High)]
        public void DeadbandDelaysTheReturnToNormal(
            double value, LimitAlarmStates current, LimitAlarmStates expected)
        {
            LimitAlarmState alarm = CreateAlarm(highHigh: 40, high: 20, low: double.NaN, lowLow: double.NaN);
            alarm.HighDeadband = Property(1);
            alarm.HighHighDeadband = Property(2);

            Assert.That(AlarmLimitEvaluator.GetState(alarm, value, current), Is.EqualTo(expected));
        }

        [TestCase(31, LimitAlarmStates.Low, LimitAlarmStates.Low)]
        [TestCase(33, LimitAlarmStates.Low, LimitAlarmStates.Inactive)]
        [TestCase(31, LimitAlarmStates.LowLow, LimitAlarmStates.Low)]
        [TestCase(31, LimitAlarmStates.High, LimitAlarmStates.Inactive)]
        public void DeadbandOfTheLowLimitIsAboveIt(
            double value, LimitAlarmStates current, LimitAlarmStates expected)
        {
            LimitAlarmState alarm = CreateAlarm();
            alarm.LowDeadband = Property(2);

            Assert.That(AlarmLimitEvaluator.GetState(alarm, value, current), Is.EqualTo(expected));
        }

        [Test]
        public void ValueThatIsNotANumberIsRejected()
        {
            LimitAlarmState alarm = CreateAlarm();

            Assert.That(
                () => AlarmLimitEvaluator.GetState(alarm, double.NaN, LimitAlarmStates.High),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void ValidLimitsAreAccepted()
        {
            LimitAlarmState alarm = CreateAlarm();
            alarm.HighDeadband = Property(5);
            alarm.LowDeadband = Property(5);

            Assert.That(() => AlarmLimitEvaluator.Validate(alarm), Throws.Nothing);
        }

        [TestCase(double.NaN, double.NaN, double.NaN, double.NaN, 0)]
        [TestCase(70, 90, 30, 10, 0)]
        [TestCase(90, 70, 10, 30, 0)]
        [TestCase(90, 90, 30, 10, 0)]
        [TestCase(double.PositiveInfinity, 70, 30, 10, 0)]
        [TestCase(90, 70, 30, 10, 20)]
        [TestCase(90, 70, 30, 10, -1)]
        [TestCase(90, double.NaN, double.NaN, double.NaN, double.PositiveInfinity)]
        [TestCase(double.MaxValue, double.NaN, double.NaN, double.NaN, double.PositiveInfinity)]
        public void UnusableLimitsAreRejected(
            double highHigh, double high, double low, double lowLow, double deadband)
        {
            LimitAlarmState alarm = CreateAlarm(highHigh, high, low, lowLow);
            alarm.HighHighDeadband = Property(deadband);

            Assert.That(
                () => AlarmLimitEvaluator.Validate(alarm),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo((StatusCode)StatusCodes.BadConfigurationError));
        }

        private static ExclusiveLimitAlarmState CreateAlarm(
            double highHigh = 90, double high = 70, double low = 30, double lowLow = 10)
        {
            return new ExclusiveLimitAlarmState(null)
            {
                HighHighLimit = double.IsNaN(highHigh) ? null : Property(highHigh),
                HighLimit = double.IsNaN(high) ? null : Property(high),
                LowLimit = double.IsNaN(low) ? null : Property(low),
                LowLowLimit = double.IsNaN(lowLow) ? null : Property(lowLow)
            };
        }

        private static PropertyState<double> Property(double value)
        {
            PropertyState<double> property = PropertyState<double>.With<VariantBuilder>(null!);
            property.Value = value;
            return property;
        }
    }
}
