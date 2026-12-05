// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.MigrationAnalyzer.Diagnostics
{
    /// <summary>
    /// Shared <c>DiagnosticDescriptor.Properties</c> keys passed from analyzers
    /// to their companion code-fix providers.
    /// </summary>
    /// <remarks>
    /// Defined here (in the analyzer DLL) and linked into the companion CodeFixes
    /// project so both assemblies can use the exact same string constants without
    /// the CodeFixes assembly needing a ProjectReference back to the analyzer
    /// (which would create a NuGet restore cycle). No rule passes properties yet.
    /// </remarks>
    internal static class WellKnownProperties
    {
    }
}
