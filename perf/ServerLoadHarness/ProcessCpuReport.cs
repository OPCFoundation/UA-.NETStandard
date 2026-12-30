// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Opc.Ua.Perf.ServerLoadHarness
{
    /// <summary>
    /// Formats process CPU time and reads its unrounded tick count when present.
    /// </summary>
    internal static class ProcessCpuReport
    {
        /// <summary>
        /// Reports the compatibility millisecond field and the captured TimeSpan ticks.
        /// </summary>
        internal static string Format(TimeSpan cpu)
        {
            if (cpu.Ticks < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cpu));
            }

            return FormattableString.Invariant($"cpuMs={cpu.TotalMilliseconds:F0} cpuTicks={cpu.Ticks}");
        }

        /// <summary>
        /// Reads CPU time from ticks, or from the rounded millisecond field in older reports.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="fields"/> is <see langword="null"/>.
        /// </exception>
        internal static double GetMilliseconds(IReadOnlyDictionary<string, string> fields)
        {
            if (fields is null)
            {
                throw new ArgumentNullException(nameof(fields));
            }

            double milliseconds = fields.TryGetValue("cpuTicks", out string? ticks)
                ? long.Parse(ticks, NumberStyles.None, CultureInfo.InvariantCulture) /
                    (double)TimeSpan.TicksPerMillisecond
                : double.Parse(fields["cpuMs"], CultureInfo.InvariantCulture);
            if (double.IsNaN(milliseconds) || double.IsInfinity(milliseconds) || milliseconds < 0)
            {
                throw new FormatException("Process CPU time must be finite and nonnegative.");
            }
            return milliseconds;
        }

        /// <summary>
        /// Formats CPU microseconds per measured operation.
        /// </summary>
        internal static string FormatPerOperation(double milliseconds, double operations)
        {
            if (double.IsNaN(milliseconds) || double.IsInfinity(milliseconds) || milliseconds < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(milliseconds));
            }
            if (double.IsNaN(operations) || double.IsInfinity(operations) || operations <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(operations));
            }

            double microseconds = milliseconds / operations * 1000;
            if (double.IsInfinity(microseconds))
            {
                throw new OverflowException("CPU time per operation is too large to represent.");
            }
            return microseconds.ToString("F6", CultureInfo.InvariantCulture);
        }
    }
}
