// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Opc.Ua.MigrationAnalyzer.Diagnostics;

namespace Opc.Ua.MigrationAnalyzer.CodeFixer
{
    /// <summary>
    /// UA0033 code fix: rewrite an override of
    /// <c>LoadPredefinedNodesAsync(ISystemContext, CancellationToken)</c> that only returns
    /// a node collection as a <c>DefineAddressSpace</c> override that adds the same nodes.
    /// </summary>
    /// <remarks>
    /// Offered when the override returns <c>new ValueTask&lt;NodeStateCollection&gt;(nodes)</c>,
    /// <c>ValueTask.FromResult(nodes)</c> or, for an <c>async</c> override, <c>nodes</c>,
    /// as its only statement, the nodes are a node collection rather than a task, do not use
    /// the cancellation token or await, and no part of the class already declares
    /// <c>DefineAddressSpace</c>. The other removed
    /// overrides need the code to be restructured and have no fix.
    /// </remarks>
    [ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(UA0033LoadPredefinedNodesCodeFix))]
    [Shared]
    public sealed class UA0033LoadPredefinedNodesCodeFix : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds { get; } = [DiagnosticIds.UA0033];

        public override FixAllProvider GetFixAllProvider()
        {
            return WellKnownFixAllProviders.BatchFixer;
        }

        public override async Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            SyntaxNode root = (await context.Document.GetSyntaxRootAsync(context.CancellationToken)
                .ConfigureAwait(false))!;
            SemanticModel model = (await context.Document.GetSemanticModelAsync(context.CancellationToken)
                .ConfigureAwait(false))!;

            foreach (Diagnostic diagnostic in context.Diagnostics)
            {
                MethodDeclarationSyntax method = root.FindToken(diagnostic.Location.SourceSpan.Start)
                    .Parent?.AncestorsAndSelf()
                    .OfType<MethodDeclarationSyntax>()
                    .FirstOrDefault();
                if (method is null || method.Identifier.ValueText != "LoadPredefinedNodesAsync")
                {
                    continue;
                }

                ExpressionSyntax nodes = GetReturnedNodes(model, method);
                if (nodes is null ||
                    model.GetDeclaredSymbol(method, context.CancellationToken) is not IMethodSymbol symbol ||
                    !ReturnsNodeCollection(model, symbol, nodes) ||
                    // any part of a partial class may already declare it.
                    !symbol.ContainingType.GetMembers("DefineAddressSpace").IsEmpty)
                {
                    continue;
                }

                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Override DefineAddressSpace",
                        createChangedDocument: ct => ApplyAsync(context.Document, method, nodes, ct),
                        equivalenceKey: DiagnosticIds.UA0033),
                    diagnostic);
            }
        }

        /// <summary>
        /// The node collection expression the override returns, or <c>null</c> when the
        /// override does more than return it.
        /// </summary>
        private static ExpressionSyntax GetReturnedNodes(SemanticModel model, MethodDeclarationSyntax method)
        {
            ParameterListSyntax parameters = method.ParameterList;
            if (parameters.Parameters.Count != 2)
            {
                return null;
            }

            ExpressionSyntax returned = method.ExpressionBody?.Expression;
            if (returned is null &&
                method.Body is { Statements: { Count: 1 } statements } &&
                statements[0] is ReturnStatementSyntax ret)
            {
                returned = ret.Expression;
            }
            if (returned is null)
            {
                return null;
            }

            bool isAsync = method.Modifiers.Any(SyntaxKind.AsyncKeyword);
            ExpressionSyntax nodes = isAsync ? returned : Unwrap(model, returned);
            if (nodes is null || nodes.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().Any())
            {
                return null;
            }

            string cancellationToken = parameters.Parameters[1].Identifier.ValueText;
            if (nodes.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Any(i => i.Identifier.ValueText == cancellationToken))
            {
                return null;
            }
            return nodes;
        }

        /// <summary>
        /// Whether the returned expression is the node collection itself: the
        /// <c>ValueTask&lt;T&gt;</c> constructor also takes a <c>Task&lt;T&gt;</c>, which the
        /// synchronous factory of <c>AddNodes</c> cannot take.
        /// </summary>
        private static bool ReturnsNodeCollection(SemanticModel model, IMethodSymbol method, ExpressionSyntax nodes)
        {
            if (method.ReturnType is not INamedTypeSymbol { TypeArguments.Length: 1 } returnType)
            {
                return false;
            }
            ITypeSymbol nodesType = model.GetTypeInfo(nodes).Type;
            if (nodesType is null || nodesType.TypeKind == TypeKind.Error)
            {
                return false;
            }
            Conversion conversion = model.ClassifyConversion(nodes, returnType.TypeArguments[0]);
            return conversion.Exists && conversion.IsImplicit;
        }

        /// <summary>
        /// A builder parameter name that no identifier of the original method uses, so the
        /// moved expression keeps its meaning.
        /// </summary>
        private static string BuilderName(MethodDeclarationSyntax method)
        {
            var used = new HashSet<string>(
                method.DescendantTokens()
                    .Where(t => t.IsKind(SyntaxKind.IdentifierToken))
                    .Select(t => t.ValueText),
                StringComparer.Ordinal);
            string name = "definition";
            for (int ii = 1; used.Contains(name); ii++)
            {
                name = "definition" + ii.ToString(CultureInfo.InvariantCulture);
            }
            return name;
        }

        /// <summary>
        /// The argument of the framework's <c>new ValueTask&lt;T&gt;(x)</c> or
        /// <c>ValueTask.FromResult(x)</c>; any other factory may transform the nodes.
        /// </summary>
        private static ExpressionSyntax Unwrap(SemanticModel model, ExpressionSyntax returned)
        {
            ISymbol symbol = model.GetSymbolInfo(returned).Symbol;
            if (symbol is not IMethodSymbol { ContainingType: { Name: "ValueTask" } valueTask } ||
                valueTask.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks")
            {
                return null;
            }
            switch (returned)
            {
                // new ValueTask<NodeStateCollection>(nodes), new(nodes)
                case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: 1 } created }:
                    return created[0].Expression;
                // ValueTask.FromResult(nodes), new ValueTask<NodeStateCollection>(nodes) via a helper
                case InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "FromResult" },
                    ArgumentList.Arguments: { Count: 1 } fromResult
                }:
                    return fromResult[0].Expression;
                default:
                    return null;
            }
        }

        private static async Task<Document> ApplyAsync(
            Document document,
            MethodDeclarationSyntax method,
            ExpressionSyntax nodes,
            CancellationToken cancellationToken)
        {
            SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
            string eol = root.ToFullString().Contains("\r\n") ? "\r\n" : "\n";
            // Text keeps an escaped name such as @event.
            string context = method.ParameterList.Parameters[0].Identifier.Text;
            string builder = BuilderName(method);
            string text =
                "protected override void DefineAddressSpace(" +
                "global::Opc.Ua.Server.AddressSpaceDefinitionBuilder " +
                builder +
                ")" +
                eol +
                "{" +
                eol +
                "    base.DefineAddressSpace(" +
                builder +
                ");" +
                eol +
                "    " +
                builder +
                ".AddNodes(" +
                context +
                " => " +
                nodes.WithoutTrivia().ToFullString() +
                ");" +
                eol +
                "}" +
                eol;

            MemberDeclarationSyntax replacement = SyntaxFactory.ParseMemberDeclaration(text)!
                .WithLeadingTrivia(method.GetLeadingTrivia())
                .WithTrailingTrivia(method.GetTrailingTrivia())
                .WithAdditionalAnnotations(Formatter.Annotation, Simplifier.Annotation);
            return document.WithSyntaxRoot(root.ReplaceNode(method, replacement));
        }
    }
}
