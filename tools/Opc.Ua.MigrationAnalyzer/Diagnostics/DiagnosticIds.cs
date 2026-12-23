// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.MigrationAnalyzer.Diagnostics
{
    /// <summary>
    /// Stable identifiers for every diagnostic shipped by the
    /// OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer analyzer package.
    /// Keep IDs immutable across releases — consumers may use them
    /// in <c>#pragma warning disable</c> or <c>.editorconfig</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// UA0001 to UA0030 were the 1.5.378 to 2.0 migration rules. They ship in
    /// the 2.0 analyzer package (release/2.0) and were removed in 2.1 together
    /// with the 1.5.378 compatibility shim. Never reuse these IDs.
    /// </para>
    /// <para>
    /// UA0031 is the DiagnosticId of the 2.0.3 <c>[Obsolete]</c> attributes on the
    /// synchronous node manager API. That API was removed in 2.1. Never reuse it.
    /// </para>
    /// <para>
    /// New 2.0 to 2.1 rules start at UA0032. Add each rule here, in
    /// <see cref="DiagnosticDescriptors"/> and in AnalyzerReleases.Unshipped.md.
    /// </para>
    /// </remarks>
    internal static class DiagnosticIds
    {
        /// <summary>The diagnostic category every UA00xx rule belongs to.</summary>
        public const string Category = "Migration";

        /// <summary>
        /// Obsolete address space helper of <c>AsyncCustomNodeManager</c>. Also the
        /// DiagnosticId of the <c>[Obsolete]</c> attributes on those helpers, which the
        /// compiler reports on .NET 5 and later; the analyzer reports it on .NET Framework.
        /// </summary>
        public const string UA0032 = "UA0032";

        /// <summary>Override of a removed address space activation virtual.</summary>
        public const string UA0033 = "UA0033";

        /// <summary>Call of a removed address space helper that has no obsolete forwarder.</summary>
        public const string UA0034 = "UA0034";

        /// <summary>
        /// Base URL for per-rule help. Each rule appends its own ID.
        /// Points at the migration guide, whose 2.0 to 2.1 section lists the
        /// removed APIs and their replacements.
        /// </summary>
        public const string HelpLinkUriBase =
            "https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#";

        /// <summary>Compose a per-rule help URL anchored at the rule ID.</summary>
        public static string HelpLinkFor(string id)
        {
            return HelpLinkUriBase + id.ToLowerInvariant();
        }
    }
}
