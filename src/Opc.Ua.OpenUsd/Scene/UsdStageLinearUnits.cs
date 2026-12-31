// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.OpenUsd.Scene
{
    /// <summary>
    /// A Stage's resolved metres per unit and independently established source authorship.
    /// </summary>
    public readonly record struct UsdStageLinearUnits
    {
        private UsdStageLinearUnits(double? resolvedValue, double? authoredValue, bool isAuthorshipKnown)
        {
            ResolvedValue = resolvedValue;
            AuthoredValue = authoredValue;
            IsAuthorshipKnown = isAuthorshipKnown;
        }

        /// <summary>
        /// The observed metres per unit, or null when no valid scale is known.
        /// </summary>
        public double? ResolvedValue { get; }

        /// <summary>
        /// The authored scale. Null establishes absence only when authorship is known.
        /// </summary>
        public double? AuthoredValue { get; }

        /// <summary>
        /// Whether the source opinion or its absence has been established.
        /// </summary>
        public bool IsAuthorshipKnown { get; }

        /// <summary>
        /// Records verified absence and the standard USD fallback of 0.01 metres per unit.
        /// </summary>
        public static UsdStageLinearUnits Unauthored => new(0.01, null, true);

        /// <summary>
        /// Records an explicit finite positive scale.
        /// </summary>
        public static UsdStageLinearUnits Authored(double value)
        {
            return IsValid(value)
            ? new(value, value, true)
            : throw new ArgumentOutOfRangeException(nameof(value), "Stage linear scale must be finite and positive.");
        }

        /// <summary>
        /// Records an observed scale without inferring an authored opinion.
        /// </summary>
        public static UsdStageLinearUnits Uninspected(double? value)
        {
            return new(value is double scale && IsValid(scale) ? scale : null, null, false);
        }

        /// <summary>
        /// Determines whether the scale is finite and positive.
        /// </summary>
        internal static bool IsValid(double value)
        {
            return value > 0 && value < double.PositiveInfinity;
        }
    }
}
