// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;

namespace Opc.Ua.ISA95.Wot
{
    /// <summary>
    /// UTC seconds and a normalized decimal fraction. Assignment times can be more precise
    /// than both DateTime ticks and the optional ten-picosecond increments in a DataValue.
    /// </summary>
    internal sealed record Isa95AssignmentTime(long Seconds, string Fraction)
    {
        /// <summary>
        /// Reads the intersection of RFC 3339 and the XML Schema dateTime lexical space.
        /// </summary>
        internal static Isa95AssignmentTime Parse(string text)
        {
            int zone = text.EndsWith('Z', StringComparison.Ordinal) ? text.Length - 1 : text.Length - 6;
            if (zone < 19 ||
                !DateTime.TryParseExact(
                    text[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out DateTime date))
            {
                throw new FormatException("Expected a date-time with a UTC offset.");
            }
            long seconds = date.Ticks / TimeSpan.TicksPerSecond;
            if (zone != text.Length - 1)
            {
                if (text[zone] is not ('+' or '-') ||
                    !TimeSpan.TryParseExact(text[(zone + 1)..], @"hh\:mm", CultureInfo.InvariantCulture,
                        out TimeSpan offset) ||
                    offset > TimeSpan.FromHours(14))
                {
                    throw new FormatException("Invalid assignment UTC offset.");
                }
                seconds -= (text[zone] == '+' ? 1 : -1) * (offset.Ticks / TimeSpan.TicksPerSecond);
            }
            if (zone == 19)
            {
                return new Isa95AssignmentTime(seconds, string.Empty);
            }
            if (text[19] != '.' || zone == 20)
            {
                throw new FormatException("Expected fractional seconds.");
            }
            for (int i = 20; i < zone; i++)
            {
                if (text[i] is < '0' or > '9')
                {
                    throw new FormatException("Invalid fractional seconds.");
                }
            }
            return new Isa95AssignmentTime(seconds, text[20..zone].TrimEnd('0'));
        }

        /// <summary>
        /// Compares normalized instants without rounding either fractional part.
        /// </summary>
        internal bool Precedes(Isa95AssignmentTime other)
        {
            return Seconds < other.Seconds ||
                (Seconds == other.Seconds && string.CompareOrdinal(Fraction, other.Fraction) < 0);
        }

        /// <summary>
        /// Checks a source timestamp without attributing earlier or undated readings.
        /// </summary>
        internal bool Includes(in DataValue reading)
        {
            if (reading.SourceTimestamp.IsNull)
            {
                return false;
            }
            long ticks = reading.SourceTimestamp.ToDateTime().Ticks;
            long seconds = ticks / TimeSpan.TicksPerSecond;
            if (seconds != Seconds)
            {
                return seconds > Seconds;
            }
            long units = (ticks % TimeSpan.TicksPerSecond * 10000) + reading.SourcePicoseconds;
            long start = 0;
            for (int i = 0; i < 11; i++)
            {
                start = (start * 10) + (i < Fraction.Length ? Fraction[i] - '0' : 0);
            }
            return units > start || (units == start && Fraction.Length <= 11);
        }
    }
}
