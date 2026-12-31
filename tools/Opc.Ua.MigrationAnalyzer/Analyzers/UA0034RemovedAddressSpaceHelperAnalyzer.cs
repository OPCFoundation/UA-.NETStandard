// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Opc.Ua.MigrationAnalyzer.Diagnostics;

namespace Opc.Ua.MigrationAnalyzer.Analyzers
{
    /// <summary>
    /// UA0034: a call of a node manager helper that 2.1 removed without an obsolete
    /// forwarder (<c>LoadPredefinedNodesAsync</c>, the <c>AddPredefinedNodeAsync</c>
    /// overloads that took a registration or the external references,
    /// <c>AddReverseReferencesAsync</c>, <c>AddExternalReference</c>,
    /// <c>RemovePredefinedNodeAsync</c>, the <c>FluentNodeManagerBase</c> activation
    /// helpers and <c>IAsyncNodeManager.AddNode</c>).
    /// </summary>
    /// <remarks>
    /// The removed members no longer bind, so the rule matches the invocation syntax: a
    /// call of one of these names that does not bind and whose receiver is a node
    /// manager. A call that binds to a method of the user's own code is not reported.
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class UA0034RemovedAddressSpaceHelperAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            [DiagnosticDescriptors.UA0034_RemovedAddressSpaceHelper];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        }

        private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
        {
            var invocation = (InvocationExpressionSyntax)context.Node;
            ExpressionSyntax receiver = null;
            SimpleNameSyntax name;
            switch (invocation.Expression)
            {
                case SimpleNameSyntax simpleName:
                    name = simpleName;
                    break;
                case MemberAccessExpressionSyntax memberAccess:
                    name = memberAccess.Name;
                    receiver = memberAccess.Expression;
                    break;
                case MemberBindingExpressionSyntax memberBinding:
                    // receiver?.Helper(...): the receiver is on the enclosing conditional access.
                    name = memberBinding.Name;
                    receiver = invocation.Ancestors()
                        .OfType<ConditionalAccessExpressionSyntax>()
                        .FirstOrDefault(access => access.WhenNotNull.Span.Contains(invocation.Span))
                        ?.Expression;
                    if (receiver is null)
                    {
                        return;
                    }
                    break;
                default:
                    return;
            }

            string methodName = name.Identifier.ValueText;
            bool isHelper = NodeManagerApi.RemovedHelpers.TryGetValue(methodName, out string replacement);
            if (!isHelper && methodName != "AddNode")
            {
                return;
            }

            SemanticModel model = context.SemanticModel;
            if (model.GetSymbolInfo(invocation, context.CancellationToken).Symbol != null)
            {
                return;
            }

            ITypeSymbol receiverType = receiver is null or ThisExpressionSyntax or BaseExpressionSyntax
                ? model.GetEnclosingSymbol(invocation.SpanStart, context.CancellationToken)?.ContainingType
                : model.GetTypeInfo(receiver, context.CancellationToken).Type;
            if (receiverType is null)
            {
                return;
            }

            if (isHelper && NodeManagerApi.IsCustomNodeManager(receiverType))
            {
                Report(context, name, methodName, replacement);
            }
            else if (methodName == "AddNode" &&
                receiver != null &&
                NodeManagerApi.IsNodeManager(receiverType) &&
                !NodeManagerApi.IsCustomNodeManager(receiverType))
            {
                Report(context, name, "IAsyncNodeManager.AddNode", NodeManagerApi.InterfaceAddNode);
            }
        }

        private static void Report(
            SyntaxNodeAnalysisContext context,
            SimpleNameSyntax name,
            string member,
            string replacement)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UA0034_RemovedAddressSpaceHelper,
                name.GetLocation(),
                member,
                replacement));
        }
    }
}
