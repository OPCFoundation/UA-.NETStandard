// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Opc.Ua.MigrationAnalyzer.Diagnostics;

namespace Opc.Ua.MigrationAnalyzer.Analyzers
{
    /// <summary>
    /// UA0033: an override of a 2.0 activation virtual of <c>AsyncCustomNodeManager</c>
    /// (<c>LoadPredefinedNodesAsync</c>, <c>CreateAddressSpaceAsync</c>,
    /// <c>AddBehaviourToPredefinedNodeAsync</c>, the registration observers) that 2.1
    /// removed or made non-virtual.
    /// </summary>
    /// <remarks>
    /// The compiler reports such an override as CS0115 or CS0506; this rule names the
    /// replacement. An override that still resolves to a virtual member, for example one
    /// a user base class declares, is not reported.
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class UA0033RemovedActivationOverrideAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            [DiagnosticDescriptors.UA0033_RemovedActivationOverride];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSymbolAction(AnalyzeMethod, SymbolKind.Method);
        }

        private static void AnalyzeMethod(SymbolAnalysisContext context)
        {
            var method = (IMethodSymbol)context.Symbol;
            if (!method.IsOverride ||
                !NodeManagerApi.RemovedOverrides.TryGetValue(method.Name, out string replacement) ||
                !NodeManagerApi.IsCustomNodeManager(method.ContainingType))
            {
                return;
            }

            // an override the compiler binds to an overridable member (for example one a
            // user base class declares) is valid code.
            IMethodSymbol overridden = method.OverriddenMethod;
            if (overridden != null && (overridden.IsVirtual || overridden.IsAbstract || overridden.IsOverride))
            {
                return;
            }

            foreach (Location location in method.Locations)
            {
                if (location.IsInSource)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.UA0033_RemovedActivationOverride,
                        location,
                        method.Name,
                        replacement));
                }
            }
        }
    }
}
