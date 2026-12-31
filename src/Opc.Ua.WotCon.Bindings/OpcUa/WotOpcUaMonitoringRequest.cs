// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Bindings.OpcUa
{
    /// <summary>
    /// The authored monitoring parameters of an OPC UA property, before application defaults.
    /// </summary>
    internal sealed record WotOpcUaMonitoringRequest
    {
        /// <summary>
        /// Gets the native sampling interval in milliseconds, or null when omitted.
        /// </summary>
        public double? SamplingInterval { get; private init; }

        /// <summary>
        /// Gets the authored queue size, or null when omitted.
        /// </summary>
        public uint? QueueSize { get; private init; }

        /// <summary>
        /// Gets the authored discard policy, or null when omitted.
        /// </summary>
        public bool? DiscardOldest { get; private init; }

        /// <summary>
        /// Gets the absolute deadband, or null when omitted.
        /// </summary>
        public double? AbsoluteDeadband { get; private init; }

        /// <summary>
        /// Gets the requested Percentage and the property's advertised engineering range.
        /// </summary>
        public (double Percentage, double Minimum, double Maximum)? PercentDeadband { get; private init; }

        /// <summary>
        /// Compiles the owning property's monitoring terms without supplying runtime defaults.
        /// </summary>
        public static bool TryCompile(
            WotAffordanceForm form,
            List<WotBindingDiagnostic> diagnostics,
            out WotOpcUaMonitoringRequest request)
        {
            const string intervalTerm = "uav:monitoringSamplingInterval";
            const string queueTerm = "uav:monitoringQueueSize";
            const string discardTerm = "uav:monitoringDiscardOldest";
            const string absoluteTerm = "uav:absoluteDeadband";
            const string percentTerm = "uav:percentDeadband";
            JsonElement property = form.AffordanceElement;
            double? interval = null;
            uint? queue = null;
            bool? discard = null;
            double? absolute = null;
            (double Percentage, double Minimum, double Maximum)? percentDeadband = null;
            request = new WotOpcUaMonitoringRequest();
            if (property.ValueKind != JsonValueKind.Object)
            {
                return true;
            }
            if (property.TryGetProperty(intervalTerm, out JsonElement sampling))
            {
                if (!TryReadNumber(sampling, out double value) ||
                    (value < 0 && (value != -1 || !IsExactInteger(sampling, -1))) ||
                    (value == 0 && !IsExactInteger(sampling, 0)))
                {
                    return Invalid(intervalTerm, "Sampling interval must be -1 or a nonnegative native Double.");
                }
                interval = value;
            }
            if (property.TryGetProperty(queueTerm, out JsonElement size))
            {
                if (!TryReadNumber(size, out double value) ||
                    value is < 0 or > uint.MaxValue ||
                    !IsExactInteger(size, (long)value))
                {
                    return Invalid(queueTerm, "Monitoring queue size must be an unsigned 32-bit integer.");
                }
                queue = (uint)value;
            }
            if (property.TryGetProperty(discardTerm, out JsonElement discardPolicy))
            {
                if (discardPolicy.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return Invalid(discardTerm, "Monitoring discard policy must be a Boolean.");
                }
                discard = discardPolicy.GetBoolean();
            }
            bool hasAbsolute = property.TryGetProperty(absoluteTerm, out JsonElement absoluteValue);
            bool hasPercent = property.TryGetProperty(percentTerm, out JsonElement percentValue);
            if (hasAbsolute && hasPercent)
            {
                diagnostics.Add(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.ConflictingFields,
                    "A property cannot request both Absolute and Percent deadband.",
                    form.AffordancePointer(), absoluteTerm));
                return false;
            }
            if ((hasAbsolute || hasPercent) &&
                (!property.TryGetProperty("type", out JsonElement type) ||
                    type.ValueKind != JsonValueKind.String ||
                    type.GetString() is not ("number" or "integer")))
            {
                return Invalid(hasAbsolute ? absoluteTerm : percentTerm, "Deadband requires a numeric property.");
            }
            if (hasAbsolute)
            {
                if (!TryReadNumber(absoluteValue, out double value) ||
                    value < 0 ||
                    (value == 0 && !IsExactInteger(absoluteValue, 0)))
                {
                    return Invalid(absoluteTerm, "Absolute deadband must be a finite nonnegative native Double.");
                }
                absolute = value;
            }
            if (hasPercent)
            {
                if (!TryReadNumber(percentValue, out double percent) ||
                    percent is < 0 or > 100 ||
                    (percent == 0 && !IsExactInteger(percentValue, 0)) ||
                    (percent == 100 &&
                        (!TryCompareInteger(percentValue, 100, out int comparison) || comparison > 0)))
                {
                    return Invalid(percentTerm, "Percent deadband must be a finite number between 0 and 100.");
                }
                if (form.AdvertisedEngineeringRange is not { Minimum: double low, Maximum: double high })
                {
                    return Invalid(
                        percentTerm, "Percent deadband requires both advertised engineering range endpoints.");
                }
                percentDeadband = (percent, low, high);
            }
            request = new WotOpcUaMonitoringRequest
            {
                SamplingInterval = interval,
                QueueSize = queue,
                DiscardOldest = discard,
                AbsoluteDeadband = absolute,
                PercentDeadband = percentDeadband
            };
            return true;

            bool Invalid(string term, string message)
            {
                diagnostics.Add(WotBindingDiagnostic.Error(
                    WotBindingDiagnosticCode.InvalidFieldValue, message, form.AffordancePointer(term), term));
                return false;
            }
        }

        private static bool TryReadNumber(JsonElement element, out double value)
        {
            value = 0;
            return element.ValueKind == JsonValueKind.Number &&
                element.TryGetDouble(out value) &&
                !double.IsInfinity(value) &&
                !double.IsNaN(value);
        }

        private static bool IsExactInteger(JsonElement number, long candidate)
        {
            return TryCompareInteger(number, candidate, out int comparison) && comparison == 0;
        }

        private static bool TryCompareInteger(JsonElement number, long candidate, out int comparison)
        {
            using var integer = JsonDocument.Parse(candidate.ToString(CultureInfo.InvariantCulture));
            return WotJsonNumberComparer.TryCompare(number, integer.RootElement, out comparison, out _);
        }
    }
}
