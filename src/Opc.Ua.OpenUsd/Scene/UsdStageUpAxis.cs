// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.OpenUsd.Scene
{
    /// <summary>
    /// A Stage's resolved up axis and independently established source authorship.
    /// </summary>
    public readonly record struct UsdStageUpAxis
    {
        private UsdStageUpAxis(string? resolvedToken, string? authoredToken, bool isAuthorshipKnown)
        {
            ResolvedToken = resolvedToken;
            AuthoredToken = authoredToken;
            IsAuthorshipKnown = isAuthorshipKnown;
        }

        /// <summary>
        /// The observed axis, or null when no valid axis is known.
        /// </summary>
        public string? ResolvedToken { get; }

        /// <summary>
        /// The authored axis. Null establishes absence only when authorship is known.
        /// </summary>
        public string? AuthoredToken { get; }

        /// <summary>
        /// Whether the source opinion or its absence has been established.
        /// </summary>
        public bool IsAuthorshipKnown { get; }

        /// <summary>
        /// Records an explicit Y or Z opinion.
        /// </summary>
        public static UsdStageUpAxis Authored(string token)
        {
            return new(ValidateToken(token), token, true);
        }

        /// <summary>
        /// Records verified absence and the source site's resolved fallback.
        /// </summary>
        public static UsdStageUpAxis Unauthored(string siteFallback)
        {
            return new(ValidateToken(siteFallback), null, true);
        }

        /// <summary>
        /// Records an observed axis without inferring an authored opinion.
        /// </summary>
        public static UsdStageUpAxis Uninspected(string? resolvedToken)
        {
            return new(resolvedToken is "Y" or "Z" ? resolvedToken : null, null, false);
        }

        private static string ValidateToken(string token)
        {
            return token is "Y" or "Z" ? token :
                throw new ArgumentOutOfRangeException(nameof(token), "Stage up axis must be Y or Z.");
        }
    }
}
