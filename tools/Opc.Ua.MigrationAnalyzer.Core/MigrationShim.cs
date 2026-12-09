// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Settings and helpers shared by the 2.0 to 2.1 migration shims.
    /// </summary>
    /// <remarks>
    /// The shims restore API that 2.0.x marked <c>[Obsolete]</c>
    /// and 2.1 removed. Each shim keeps its 2.0 signature and its obsolete
    /// message, and forwards to the 2.1 replacement. They exist so that a
    /// project upgraded to 2.1 builds again with the same warnings it had on
    /// 2.0.3; fix the warnings and remove the package afterwards.
    /// </remarks>
    public static class MigrationShim
    {
        /// <summary>
        /// Prefix of every shim's obsolete message.
        /// </summary>
        internal const string Removed = "Removed in 2.1 and restored by the migration shim. ";

        /// <summary>
        /// Link to the replacement table of the migration guide.
        /// </summary>
        internal const string Guide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#removed-obsolete-api";

        /// <summary>
        /// The telemetry context passed to the replacement API by the
        /// shims of members that had no telemetry parameter.
        /// </summary>
        /// <remarks>
        /// <see langword="null"/> by default, which is what the 2.0 members
        /// passed: the stack then falls back to its default telemetry.
        /// Set it once at startup to route those calls to the application's
        /// logger factory.
        /// </remarks>
        public static ITelemetryContext? Telemetry { get; set; }

        /// <summary>
        /// Blocks on a task the way the 2.0 synchronous members did.
        /// </summary>
        /// <typeparam name="T">The result type.</typeparam>
        internal static T Wait<T>(Task<T> task)
        {
            return task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Blocks on a task the way the 2.0 synchronous members did.
        /// </summary>
        internal static void Wait(Task task)
        {
            task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Blocks on a value task the way the 2.0 synchronous members did.
        /// </summary>
        /// <typeparam name="T">The result type.</typeparam>
        internal static T Wait<T>(ValueTask<T> task)
        {
            return task.AsTask().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Blocks on a value task the way the 2.0 synchronous members did.
        /// </summary>
        internal static void Wait(ValueTask task)
        {
            task.AsTask().GetAwaiter().GetResult();
        }
    }
}
