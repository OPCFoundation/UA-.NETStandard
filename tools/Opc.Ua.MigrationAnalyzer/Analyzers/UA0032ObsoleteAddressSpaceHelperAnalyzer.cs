// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Opc.Ua.MigrationAnalyzer.Diagnostics;
using Opc.Ua.MigrationAnalyzer.Helpers;

namespace Opc.Ua.MigrationAnalyzer.Analyzers
{
    /// <summary>
    /// UA0032: a use of an obsolete address space helper of <c>AsyncCustomNodeManager</c>.
    /// </summary>
    /// <remarks>
    /// On .NET 5 and later the <c>[Obsolete]</c> attributes of the helpers carry the
    /// DiagnosticId <c>UA0032</c> and the compiler reports it. On .NET Framework the
    /// attributes carry no id and the compiler reports <c>CS0618</c>; this analyzer then
    /// reports <c>UA0032</c> as well, so that the code fix applies on every target.
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class UA0032ObsoleteAddressSpaceHelperAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            [DiagnosticDescriptors.UA0032_ObsoleteAddressSpaceHelper];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
            context.RegisterOperationAction(AnalyzeAssignment, OperationKind.SimpleAssignment);
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            IMethodSymbol method = invocation.TargetMethod?.OriginalDefinition;
            if (method is null ||
                !NodeManagerApi.ObsoleteHelpers.TryGetValue(method.Name, out string replacement) ||
                !IsDeclaredOnNodeManager(method) ||
                !NeedsAnalyzerReport(method) ||
                IsInObsoleteContext(context.ContainingSymbol))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UA0032_ObsoleteAddressSpaceHelper,
                invocation.Syntax.GetLocation(),
                method.Name,
                replacement));
        }

        private static void AnalyzeAssignment(OperationAnalysisContext context)
        {
            var assignment = (ISimpleAssignmentOperation)context.Operation;
            if (assignment.Target is not IPropertyReferenceOperation reference ||
                reference.Property.Name != "NamespaceUris" ||
                reference.Property.SetMethod is not IMethodSymbol setter ||
                !IsDeclaredOnNodeManager(setter.OriginalDefinition) ||
                !NeedsAnalyzerReport(setter) ||
                IsInObsoleteContext(context.ContainingSymbol))
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UA0032_ObsoleteAddressSpaceHelper,
                assignment.Syntax.GetLocation(),
                "NamespaceUris",
                NodeManagerApi.ObsoleteHelpers["SetNamespaces"]));
        }

        private static bool IsDeclaredOnNodeManager(IMethodSymbol method)
        {
            return method.ContainingType?.ToDisplayString() == NodeManagerApi.AsyncCustomNodeManager;
        }

        /// <summary>
        /// True when the member is obsolete but its attribute has no DiagnosticId, so the
        /// compiler reports CS0618 rather than UA0032.
        /// </summary>
        private static bool NeedsAnalyzerReport(ISymbol member)
        {
            foreach (AttributeData attribute in member.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() != "System.ObsoleteAttribute")
                {
                    continue;
                }
                foreach (System.Collections.Generic.KeyValuePair<string, TypedConstant> argument in
                    attribute.NamedArguments)
                {
                    if (argument.Key == "DiagnosticId")
                    {
                        return false;
                    }
                }
                return true;
            }
            return false;
        }

        private static bool IsInObsoleteContext(ISymbol symbol)
        {
            for (ISymbol current = symbol; current != null; current = current.ContainingSymbol)
            {
                if (current.IsObsolete())
                {
                    return true;
                }
                if (current is IMethodSymbol { AssociatedSymbol: ISymbol associated } && associated.IsObsolete())
                {
                    return true;
                }
            }
            return false;
        }
    }
}
