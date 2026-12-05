// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Opc.Ua.MigrationAnalyzer.Diagnostics
{
    /// <summary>
    /// Centralised registry of every <see cref="DiagnosticDescriptor"/> shipped
    /// by the OPC UA migration analyzer package. Descriptors are created once
    /// and shared by analyzers and tests, so message text and severity stay
    /// consistent across the codebase.
    /// </summary>
    /// <remarks>
    /// The package currently ships no rules: the 1.5.378 to 2.0 rules were
    /// removed in 2.1 (see <see cref="DiagnosticIds"/>). Add a descriptor per
    /// 2.0 to 2.1 rule with <see cref="Create"/>.
    /// </remarks>
    internal static class DiagnosticDescriptors
    {
        /// <summary>
        /// Create a descriptor in the migration category with a help link to
        /// the migration guide.
        /// </summary>
        internal static DiagnosticDescriptor Create(
            string id,
            string title,
            string messageFormat,
            DiagnosticSeverity defaultSeverity,
            string description)
        {
            return new DiagnosticDescriptor(
                id: id,
                title: title,
                messageFormat: messageFormat,
                category: DiagnosticIds.Category,
                defaultSeverity: defaultSeverity,
                isEnabledByDefault: true,
                description: description,
                helpLinkUri: DiagnosticIds.HelpLinkFor(id));
        }
    }
}
