// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// Migration shims for the static logger surface of <see cref="Utils"/>
    /// removed in 2.1. They behave as in 2.0.3: the trace settings configure
    /// the stack's default trace logger (used where no telemetry context is
    /// passed), and the <c>Log*</c> and <c>Trace*</c> methods raise the
    /// <see cref="Tracing"/> event.
    /// </summary>
    public static class UtilsLoggingShims
    {
        private const string kTelemetry = MigrationShim.Removed +
            "Use a customized ITelemetryContext.LoggerFactory instead." + MigrationShim.Guide;
        private const string kLog = MigrationShim.Removed +
            "Use ITelemetryContext ILoggerFactory and ILogger.Log." + MigrationShim.Guide;
        private const string kTrace = MigrationShim.Removed +
            "Use ITelemetryContext.CreateLogger and ILogger.Log instead." + MigrationShim.Guide;

        extension(Utils)
        {
            /// <summary>
            /// Sets the output for tracing (thread safe).
            /// </summary>
            [Obsolete(kTelemetry)]
            public static void SetTraceOutput(Utils.TraceOutput output)
            {
                Utils.LoggerProvider.SetTraceOutput(output);
            }

            /// <summary>
            /// Gets the current trace mask settings.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static int TraceMask => Utils.LoggerProvider.TraceMask;

            /// <summary>
            /// Sets the mask for tracing (thread safe).
            /// </summary>
            [Obsolete(kTelemetry)]
            public static void SetTraceMask(int masks)
            {
                Utils.LoggerProvider.SetTraceMask(masks);
            }

            /// <summary>
            /// Returns Tracing class instance for event attaching.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static Tracing Tracing => Utils.LoggerProvider.Tracing;

            /// <summary>
            /// Sets the path to the log file to use for tracing.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static void SetTraceLog(string filePath, bool deleteExisting)
            {
                Utils.LoggerProvider.SetTraceLog(filePath, deleteExisting);
            }

            /// <summary>
            /// Writes an informational message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(string message)
            {
                Utils.LogInfo(message);
            }

            /// <summary>
            /// Writes an informational message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(string format, params object[] args)
            {
                Utils.LogInfo(format, args);
            }

            /// <summary>
            /// Writes a debug message to the trace log.
            /// </summary>
            [Conditional("DEBUG")]
            [Obsolete(kTrace)]
            public static void TraceDebug(string format, params object[] args)
            {
                Utils.LogDebug(format, args);
            }

            /// <summary>
            /// Writes an exception/error message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(Exception e, string message)
            {
                Utils.LogError(e, message);
            }

            /// <summary>
            /// Writes an exception/error message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(Exception e, string format, params object[] args)
            {
                Utils.LogError(e, format, args);
            }

            /// <summary>
            /// Writes an exception/error message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(Exception e, string format, bool handled, params object[] args)
            {
                Utils.LogError(e, format, handled, args);
            }

            /// <summary>
            /// Writes a message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(int traceMask, string format, params object[] args)
            {
                Utils.Log(traceMask, format, args);
            }

            /// <summary>
            /// Writes a message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(int traceMask, string format, bool handled, params object[] args)
            {
                Utils.Log(traceMask, format, handled, args);
            }

            /// <summary>
            /// Writes a message to the trace log.
            /// </summary>
            /// <typeparam name="TState">The state type.</typeparam>
            [Obsolete(kTrace)]
            public static void Trace<TState>(
                TState state,
                Exception? exception,
                int traceMask,
                Func<TState, Exception?, string> formatter)
            {
                Utils.LoggerProvider.Log(state, exception, traceMask, formatter);
            }

            /// <summary>
            /// Writes a message to the trace log.
            /// </summary>
            [Obsolete(kTrace)]
            public static void Trace(
                Exception e,
                int traceMask,
                string format,
                bool handled,
                params object[] args)
            {
                WriteTrace(e, traceMask, format, handled, args);
            }

            /// <summary>
            /// Did nothing in 2.0 and does nothing now.
            /// </summary>
            [Obsolete(kLog)]
            public static void SetLogLevel(LogLevel logLevel)
            {
                _ = logLevel;
            }

            /// <summary>
            /// Did nothing in 2.0 and does nothing now.
            /// </summary>
            [Obsolete(kLog)]
            public static void SetLogger(ILogger logger)
            {
                _ = logger;
            }

            /// <summary>
            /// Has no effect, as in 2.0.
            /// </summary>
            [Obsolete(kLog)]
            public static bool UseTraceEvent
            {
                get => s_useTraceEvent;
                set => s_useTraceEvent = value;
            }

            /// <summary>
            /// Formats and writes a debug log message.
            /// </summary>
            [Conditional("DEBUG")]
            [Obsolete(kLog)]
            public static void LogDebug(EventId eventId, Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Debug, eventId, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a debug log message.
            /// </summary>
            [Conditional("DEBUG")]
            [Obsolete(kLog)]
            public static void LogDebug(EventId eventId, string message, params object[] args)
            {
                Utils.Log(LogLevel.Debug, eventId, message, args);
            }

            /// <summary>
            /// Formats and writes a debug log message.
            /// </summary>
            [Conditional("DEBUG")]
            [Obsolete(kLog)]
            public static void LogDebug(Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Debug, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a debug log message.
            /// </summary>
            [Conditional("DEBUG")]
            [Obsolete(kLog)]
            public static void LogDebug(string message, params object[] args)
            {
                Utils.Log(LogLevel.Debug, message, args);
            }

            /// <summary>
            /// Formats and writes a trace log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogTrace(EventId eventId, Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Trace, eventId, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a trace log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogTrace(EventId eventId, string message, params object[] args)
            {
                Utils.Log(LogLevel.Trace, eventId, message, args);
            }

            /// <summary>
            /// Formats and writes a trace log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogTrace(Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Trace, 0, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a trace log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogTrace(string message, params object[] args)
            {
                Utils.Log(LogLevel.Trace, 0, message, args);
            }

            /// <summary>
            /// Formats and writes an informational log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogInfo(EventId eventId, Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Information, eventId, exception, message, args);
            }

            /// <summary>
            /// Formats and writes an informational log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogInfo(EventId eventId, string message, params object[] args)
            {
                Utils.Log(LogLevel.Information, eventId, message, args);
            }

            /// <summary>
            /// Formats and writes an informational log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogInfo(Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Information, exception, message, args);
            }

            /// <summary>
            /// Formats and writes an informational log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogInfo(string message, params object[] args)
            {
                Utils.Log(LogLevel.Information, message, args);
            }

            /// <summary>
            /// Formats and writes a warning log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogWarning(EventId eventId, Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Warning, eventId, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a warning log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogWarning(EventId eventId, string message, params object[] args)
            {
                Utils.Log(LogLevel.Warning, eventId, message, args);
            }

            /// <summary>
            /// Formats and writes a warning log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogWarning(Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Warning, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a warning log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogWarning(string message, params object[] args)
            {
                Utils.Log(LogLevel.Warning, message, args);
            }

            /// <summary>
            /// Formats and writes an error log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogError(EventId eventId, Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Error, eventId, exception, message, args);
            }

            /// <summary>
            /// Formats and writes an error log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogError(EventId eventId, string message, params object[] args)
            {
                Utils.Log(LogLevel.Error, eventId, message, args);
            }

            /// <summary>
            /// Formats and writes an error log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogError(Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Error, exception, message, args);
            }

            /// <summary>
            /// Formats and writes an error log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogError(string message, params object[] args)
            {
                Utils.Log(LogLevel.Error, message, args);
            }

            /// <summary>
            /// Writes an exception/error message to the trace log.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogError(Exception e, string format, bool handled, params object[] args)
            {
                StringBuilder message = Utils.LoggerProvider.TraceExceptionMessage(e, format, args);
                WriteTrace(e, Utils.TraceMasks.Error, message.ToString(), handled);
            }

            /// <summary>
            /// Formats and writes a critical log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogCritical(EventId eventId, Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Critical, eventId, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a critical log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogCritical(EventId eventId, string message, params object[] args)
            {
                Utils.Log(LogLevel.Critical, eventId, message, args);
            }

            /// <summary>
            /// Formats and writes a critical log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogCritical(Exception exception, string message, params object[] args)
            {
                Utils.Log(LogLevel.Critical, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a critical log message.
            /// </summary>
            [Obsolete(kLog)]
            public static void LogCritical(string message, params object[] args)
            {
                Utils.Log(LogLevel.Critical, message, args);
            }

            /// <summary>
            /// Formats and writes a log message at the specified log level.
            /// </summary>
            [Obsolete(kLog)]
            public static void Log(LogLevel logLevel, string message, params object[] args)
            {
                Utils.Log(logLevel, 0, null, message, args);
            }

            /// <summary>
            /// Formats and writes a log message at the specified log level.
            /// </summary>
            [Obsolete(kLog)]
            public static void Log(LogLevel logLevel, EventId eventId, string message, params object[] args)
            {
                Utils.Log(logLevel, eventId, null, message, args);
            }

            /// <summary>
            /// Formats and writes a log message at the specified log level.
            /// </summary>
            [Obsolete(kLog)]
            public static void Log(LogLevel logLevel, Exception? exception, string message, params object[] args)
            {
                Utils.Log(logLevel, 0, exception, message, args);
            }

            /// <summary>
            /// Formats and writes a log message at the specified log level.
            /// </summary>
            [Obsolete(kLog)]
            public static void Log(
                LogLevel logLevel,
                EventId eventId,
                Exception? exception,
                string message,
                params object[] args)
            {
                if (Tracing.IsEnabled())
                {
                    // call the legacy logging handler (TraceEvent)
                    int traceMask = TraceLoggerProvider.GetTraceMask(eventId, logLevel);
                    Tracing.Instance.RaiseTraceEvent(
                        new TraceEventArgs(traceMask, message, string.Empty, exception!, args));
                }
            }

            /// <summary>
            /// Writes a message to the trace log.
            /// </summary>
            [Obsolete(kLog)]
            public static void Log(int traceMask, string format, params object[] args)
            {
                const int informationMask = Utils.TraceMasks.Information |
                    Utils.TraceMasks.StartStop |
                    Utils.TraceMasks.Security;
                const int errorMask = Utils.TraceMasks.Error | Utils.TraceMasks.StackTrace;
                EventId eventId = TraceLoggerProvider.CreateLegacyTraceEventId(traceMask);
                if ((traceMask & errorMask) != 0)
                {
                    Utils.LogError(eventId, format, args);
                }
                else if ((traceMask & informationMask) != 0)
                {
                    Utils.LogInfo(eventId, format, args);
                }
                else
                {
                    Utils.LogTrace(eventId, format, args);
                }
            }

            /// <summary>
            /// Writes a message to the trace log.
            /// </summary>
            [Obsolete(kLog)]
            public static void Log(int traceMask, string format, bool handled, params object[] args)
            {
                WriteTrace(null, traceMask, format, handled, args);
            }
        }

        private static void WriteTrace(
            Exception? e,
            int traceMask,
            string format,
            bool handled,
            params object[] args)
        {
            if (!handled)
            {
                Tracing.Instance
                    .RaiseTraceEvent(new TraceEventArgs(traceMask, format, string.Empty, e!, args));
            }

            // do nothing if mask not enabled.
            if ((Utils.LoggerProvider.TraceMask & traceMask) == 0)
            {
                return;
            }

            var message = new StringBuilder();

            // append process and timestamp.
            message.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0:d} {0:HH:mm:ss.fff} ",
                DateTime.UtcNow.ToLocalTime());

            // format message.
            if (args != null && args.Length > 0)
            {
                try
                {
                    message.AppendFormat(CultureInfo.InvariantCulture, format, args);
                }
                catch (FormatException)
                {
                    message.Append(format);
                }
            }
            else
            {
                message.Append(format);
            }

            Utils.LoggerProvider.TraceWriteLine(message.ToString());
        }

        private static bool s_useTraceEvent = true;
    }

    /// <summary>
    /// Migration shims for the <see cref="Utils"/> helpers removed in 2.1.
    /// </summary>
    public static class UtilsShims
    {
        extension(Utils)
        {
            /// <summary>
            /// Creates a X509 certificate object from the DER encoded bytes.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ParseCertificateBlob with telemetry context." +
                MigrationShim.Guide)]
            public static Certificate ParseCertificateBlob(
                ReadOnlyMemory<byte> certificateData,
                bool useAsnParser = false)
            {
                return Utils.ParseCertificateBlob(
                    certificateData,
                    MigrationShim.Telemetry,
                    useAsnParser);
            }

            /// <summary>
            /// Creates a X509 certificate collection object from the DER encoded bytes.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ParseCertificateChainBlobs with telemetry context." +
                MigrationShim.Guide)]
            public static CertificateCollection ParseCertificateChainBlob(
                ReadOnlyMemory<byte> certificateData,
                bool useAsnParser = false)
            {
                return Utils.ParseCertificateChainBlob(
                    certificateData,
                    MigrationShim.Telemetry,
                    useAsnParser);
            }

            /// <summary>
            /// Checks if the file path is a relative path and returns an
            /// absolute path relative to the EXE location; returns
            /// <see langword="null"/> on error unless
            /// <paramref name="throwOnError"/> is set.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Catch exceptions from GetAbsoluteFilePath and handle !throwOnError" +
                MigrationShim.Guide)]
            public static string? GetAbsoluteFilePath(
                string filePath,
                bool checkCurrentDirectory,
                bool throwOnError,
                bool createAlways,
                bool writable = false)
            {
                try
                {
                    return Utils.GetAbsoluteFilePath(filePath, checkCurrentDirectory, createAlways, writable);
                }
                catch (Exception e) when (!throwOnError)
                {
                    MigrationShim.Telemetry.CreateLogger("Utils")
                        .LogError(e, "Could not get absolute path for {FileName}", filePath);
                    return null;
                }
            }

            /// <summary>
            /// Returns the TimeZone information for the current local time.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use TimeZoneDataType.Local property instead." +
                MigrationShim.Guide)]
            public static TimeZoneDataType GetTimeZoneInfo()
            {
                return TimeZoneDataType.Local;
            }

            /// <summary>
            /// Finds the file by searching the <c>Bin</c> folders of the
            /// current directory and its parents.
            /// </summary>
            /// <returns>The path to the file. Null if not found.</returns>
            [Obsolete(MigrationShim.Removed + "Not used in stack" + MigrationShim.Guide)]
            public static string? FindInstalledFile(string fileName)
            {
                if (string.IsNullOrEmpty(fileName))
                {
                    return null;
                }

                string? path = null;

                // check source tree.
                DirectoryInfo? directory = new(Directory.GetCurrentDirectory());

                while (directory != null)
                {
                    string candidate = Path.Combine(directory.FullName, "Bin", fileName);

                    try
                    {
                        path = Utils.GetAbsoluteFilePath(
                            candidate,
                            checkCurrentDirectory: false,
                            createAlways: false);
                    }
                    catch (Exception e)
                    {
                        ILogger logger = MigrationShim.Telemetry.CreateLogger("Utils");
                        if (logger.IsEnabled(LogLevel.Debug))
                        {
                            logger.LogDebug(e, "Could not find installed file: {FileName}", fileName);
                        }
                    }

                    if (path != null)
                    {
                        break;
                    }

                    directory = directory.Parent;
                }

                // return what was found.
                return path;
            }

            /// <summary>
            /// Returns the public static field names for a class.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Unused and will be removed in future versions." +
                MigrationShim.Guide)]
            [RequiresUnreferencedCode("Uses reflection to access public fields.")]
            public static string[] GetFieldNames(
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type systemType)
            {
                FieldInfo[] fields = systemType.GetFields(BindingFlags.Public | BindingFlags.Static);
                string[] names = new string[fields.Length];
                for (int ii = 0; ii < fields.Length; ii++)
                {
                    names[ii] = fields[ii].Name;
                }
                return names;
            }

            /// <summary>
            /// Returns the data member name for a property.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Unused and will be removed in future versions." +
                MigrationShim.Guide)]
            public static string? GetDataMemberName(PropertyInfo property)
            {
                foreach (object attribute in property.GetCustomAttributes(typeof(DataMemberAttribute), true))
                {
                    if (attribute is DataMemberAttribute contract)
                    {
                        return string.IsNullOrEmpty(contract.Name) ? property.Name : contract.Name;
                    }
                }

                return null;
            }

            /// <summary>
            /// Returns the numeric constant associated with a name.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Unused and will be removed in future versions." +
                MigrationShim.Guide)]
            [RequiresUnreferencedCode("Uses reflection to access public fields.")]
            public static uint GetIdentifier(
                string name,
                [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type constants)
            {
                foreach (FieldInfo field in constants.GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    if (field.Name == name)
                    {
                        return Convert.ToUInt32(field.GetValue(constants), CultureInfo.InvariantCulture);
                    }
                }

                return 0;
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="LoggerUtils"/> helpers removed in 2.1.
    /// </summary>
    public static class LoggerUtilsShims
    {
        /// <summary>
        /// Formats a certificate for a log message.
        /// </summary>
        [Obsolete(MigrationShim.Removed + "Use Certificate.ToString() instead." + MigrationShim.Guide)]
        public static string AsLogSafeString(this X509Certificate2 certificate)
        {
            if (certificate == null)
            {
                return "(none)";
            }

            var buffer = new StringBuilder();
            buffer
                .Append('[')
                .Append(certificate.Subject)
                .Append("], [")
                .Append(certificate.Thumbprint)
                .Append(']');

            if (certificate.Handle == IntPtr.Zero)
            {
                buffer.Append(" !!DISPOSED!!");
            }
            else if (certificate.HasPrivateKey)
            {
                buffer.Append(" (with Private Key)");
            }

            return buffer.ToString();
        }
    }
}
