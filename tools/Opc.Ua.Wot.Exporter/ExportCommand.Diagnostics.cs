// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Wot.Exporter
{
    internal sealed partial class ExportCommand
    {
        /// <summary>
        /// Reports every error and optionally groups warnings by diagnostic code.
        /// </summary>
        private async Task WriteDiagnosticsAsync(
            IReadOnlyList<WotDiagnostic> diagnostics, bool summaryWarnings, CancellationToken cancellationToken)
        {
            var warnings = new Dictionary<WotDiagnosticCode, (WotDiagnostic First, int Count)>();
            foreach (WotDiagnostic diagnostic in diagnostics)
            {
                if (summaryWarnings && diagnostic.Severity == WotDiagnosticSeverity.Warning)
                {
                    warnings.TryGetValue(diagnostic.Code, out (WotDiagnostic First, int Count) current);
                    warnings[diagnostic.Code] = (current.Count == 0 ? diagnostic : current.First, current.Count + 1);
                    continue;
                }
                TextWriter writer = diagnostic.Severity == WotDiagnosticSeverity.Info ? m_output : m_error;
                await writer.WriteLineAsync(
                    $"  {diagnostic.Severity.ToString().ToUpperInvariant()}: {diagnostic}".AsMemory(),
                    cancellationToken)
                    .ConfigureAwait(false);
            }
            foreach ((WotDiagnostic first, int count) in warnings.Values)
            {
                await m_error.WriteLineAsync(
                    $"  WARNING: {count} warning(s) for {first.Code}; first: {first}".AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Retains full mapping diagnostics by default and bounds opt-in warning summaries.
        /// </summary>
        private async Task WriteWarningsAsync(
            List<string> diagnostics, bool summaryWarnings, CancellationToken cancellationToken)
        {
            string[] distinct = [.. diagnostics.Distinct(StringComparer.Ordinal)];
            int shown = summaryWarnings ? Math.Min(5, distinct.Length) : distinct.Length;
            for (int index = 0; index < shown; index++)
            {
                await m_error.WriteLineAsync($"  WARNING: {distinct[index]}".AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
            }
            if (shown < distinct.Length)
            {
                await m_error.WriteLineAsync(
                    $"  WARNING: {distinct.Length - shown} additional mapping warnings omitted.".AsMemory(),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
