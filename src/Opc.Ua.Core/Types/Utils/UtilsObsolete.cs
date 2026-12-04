// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// Defines various static utility functions.
    /// </summary>
    public static partial class Utils
    {
        /// <summary>
        /// Sets the output for tracing (thread safe).
        /// </summary>
        [Obsolete("Use a customized ITelemetryContext.LoggerFactory instead.")]
        public static void SetTraceOutput(TraceOutput output)
        {
            LoggerProvider.SetTraceOutput(output);
        }

        /// <summary>
        /// Sets the mask for tracing (thread safe).
        /// </summary>
        [Obsolete("Use a customized ITelemetryContext.LoggerFactory instead.")]
        public static void SetTraceMask(int masks)
        {
            LoggerProvider.SetTraceMask(masks);
        }

        /// <summary>
        /// Sets the path to the log file to use for tracing.
        /// </summary>
        [Obsolete("Use a customized ITelemetryContext.LoggerFactory instead.")]
        public static void SetTraceLog(string filePath, bool deleteExisting)
        {
            LoggerProvider.SetTraceLog(filePath, deleteExisting);
        }
    }
}
