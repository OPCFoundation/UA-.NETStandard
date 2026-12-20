// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Simplification;
using Opc.Ua.MigrationAnalyzer.Diagnostics;

namespace Opc.Ua.MigrationAnalyzer.CodeFixer
{
    /// <summary>
    /// UA0032 code fix: rewrite a call of an obsolete address space helper of
    /// <c>AsyncCustomNodeManager</c> as the editor call it forwards to, with the same
    /// model change behaviour.
    /// </summary>
    /// <remarks>
    /// Fixes <c>AddPredefinedNodeAsync</c>, <c>AddNode</c>,
    /// <c>AddPredefinedNodeSynchronously</c>, <c>AddNodeAsync</c> (when awaited),
    /// <c>CreateNodeAsync</c>, <c>DeleteNodeAsync</c> and
    /// <c>ReplacePredefinedInstanceSubtypeAsync</c> called with positional arguments.
    /// <c>AddReferenceFromNodeAsync</c> and <c>AddExternalReferenceAsync</c> have no fix,
    /// because the editor also emits a model change event, and the namespace setters have
    /// none, because the URIs move to the constructor.
    /// </remarks>
    [ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(UA0032ObsoleteAddressSpaceHelperCodeFix))]
    [Shared]
    public sealed class UA0032ObsoleteAddressSpaceHelperCodeFix : CodeFixProvider
    {
        private const string kNodeManager = "Opc.Ua.Server.AsyncCustomNodeManager";
        private const string kNoModelChange = "new global::Opc.Ua.Server.AddNodeOptions { EmitModelChange = false }";

        public override ImmutableArray<string> FixableDiagnosticIds { get; } = [DiagnosticIds.UA0032];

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
                SyntaxNode node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
                InvocationExpressionSyntax invocation = node.AncestorsAndSelf()
                    .OfType<InvocationExpressionSyntax>()
                    .FirstOrDefault();
                if (invocation is null || !IsNodeManagerHelper(model, invocation, context.CancellationToken))
                {
                    continue;
                }

                (SyntaxNode Target, SyntaxNode Replacement)? rewrite = Rewrite(invocation);
                if (rewrite is null)
                {
                    continue;
                }

                (SyntaxNode target, SyntaxNode replacement) = rewrite.Value;
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Use AsyncCustomNodeManager.AddressSpace",
                        createChangedDocument: ct => ApplyAsync(context.Document, target, replacement, ct),
                        equivalenceKey: DiagnosticIds.UA0032),
                    diagnostic);
            }
        }

        private static bool IsNodeManagerHelper(
            SemanticModel model,
            InvocationExpressionSyntax invocation,
            CancellationToken cancellationToken)
        {
            SymbolInfo info = model.GetSymbolInfo(invocation, cancellationToken);
            ISymbol symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
            return symbol is IMethodSymbol method &&
                method.OriginalDefinition.ContainingType?.ToDisplayString() == kNodeManager;
        }

        /// <summary>
        /// Returns the node to replace and its replacement, or <c>null</c> when the call has no
        /// mechanical rewrite.
        /// </summary>
        private static (SyntaxNode Target, SyntaxNode Replacement)? Rewrite(InvocationExpressionSyntax invocation)
        {
            string editor;
            string methodName;
            switch (invocation.Expression)
            {
                case IdentifierNameSyntax identifier:
                    editor = "AddressSpace";
                    methodName = identifier.Identifier.ValueText;
                    break;
                case MemberAccessExpressionSyntax memberAccess:
                    editor = memberAccess.Expression + ".AddressSpace";
                    methodName = memberAccess.Name.Identifier.ValueText;
                    break;
                default:
                    return null;
            }

            SeparatedSyntaxList<ArgumentSyntax> arguments = invocation.ArgumentList.Arguments;
            if (arguments.Any(a => a.NameColon != null))
            {
                return null;
            }
            List<string> args = [.. arguments.Select(a => a.ToString())];

            string text;
            switch (methodName)
            {
                case "AddPredefinedNodeAsync" when args.Count is 1 or 2:
                    text = Call(editor, "AddNodeAsync", args[0], kNoModelChange, Optional(args, 1));
                    break;
                case "AddNode" or "AddPredefinedNodeSynchronously" when args.Count == 1:
                    text = Call(editor, "AddNode", args[0], kNoModelChange);
                    break;
                case "CreateNodeAsync" when args.Count is 5 or 6:
                    text = Call(editor, "CreateInstanceAsync", args[1], args[2], args[3], args[4], Optional(args, 5));
                    break;
                case "DeleteNodeAsync" when args.Count is 2 or 3:
                    text = Call(editor, "RemoveNodeAsync", args[1], Optional(args, 2));
                    break;
                case "DeleteNodeAsync" when args.Count == 4:
                    text = Call(
                        editor,
                        "RemoveNodeAsync",
                        args[1],
                        "new global::Opc.Ua.Server.RemoveNodeOptions { EmitModelChange = " + args[2] + " }",
                        args[3]);
                    break;
                case "ReplacePredefinedInstanceSubtypeAsync" when args.Count is >= 3 and <= 6:
                    text = Call(
                        editor,
                        "ReplaceInstanceAsync",
                        args[1],
                        args[2],
                        ReplaceOptions(Optional(args, 3), Optional(args, 4), args.Count == 6),
                        Optional(args, 5));
                    break;
                case "AddNodeAsync" when args.Count is 3 or 4:
                    return RewriteAddNode(invocation, editor, args);
                default:
                    return null;
            }

            return (invocation, Parse(text).WithTriviaFrom(invocation));
        }

        /// <summary>
        /// <c>AddNodeAsync</c> returned the NodeId and the editor returns the node: the awaited
        /// result is read through <c>.NodeId</c> unless it is discarded.
        /// </summary>
        private static (SyntaxNode Target, SyntaxNode Replacement)? RewriteAddNode(
            InvocationExpressionSyntax invocation,
            string editor,
            List<string> args)
        {
            string options =
                "new global::Opc.Ua.Server.AddNodeOptions { ParentId = " + args[1] +
                ", NodeIds = global::Opc.Ua.Server.NodeIdAssignment.Assign }";
            ExpressionSyntax call = Parse(Call(editor, "AddNodeAsync", args[2], options, Optional(args, 3)))
                .WithTriviaFrom(invocation);

            // await AddNodeAsync(...) or await AddNodeAsync(...).ConfigureAwait(x)
            SyntaxNode awaited = invocation;
            if (awaited.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } configure &&
                configure.Parent is InvocationExpressionSyntax configureCall)
            {
                awaited = configureCall;
            }
            if (awaited.Parent is not AwaitExpressionSyntax awaitExpression)
            {
                return null;
            }

            if (awaitExpression.Parent is ExpressionStatementSyntax)
            {
                return (invocation, call);
            }

            AwaitExpressionSyntax newAwait = awaitExpression.ReplaceNode(invocation, call).WithoutTrivia();
            ExpressionSyntax nodeId = SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.ParenthesizedExpression(newAwait),
                SyntaxFactory.IdentifierName("NodeId"));
            return (awaitExpression, nodeId.WithTriviaFrom(awaitExpression));
        }

        private static string ReplaceOptions(string newChildNodeIds, string onReplaced, bool hasCancellationToken)
        {
            var initializers = new List<string>();
            if (newChildNodeIds != null && newChildNodeIds != "null")
            {
                initializers.Add("NewChildNodeIds = " + newChildNodeIds);
            }
            if (onReplaced != null && onReplaced != "null")
            {
                initializers.Add("OnReplaced = " + onReplaced);
            }
            if (initializers.Count > 0)
            {
                return "new global::Opc.Ua.Server.ReplaceInstanceOptions { " + string.Join(", ", initializers) + " }";
            }
            return hasCancellationToken ? "null" : null;
        }

        private static string Optional(List<string> args, int index)
        {
            return index < args.Count ? args[index] : null;
        }

        private static string Call(string editor, string method, params string[] args)
        {
            return editor + "." + method + "(" + string.Join(", ", args.Where(a => a != null)) + ")";
        }

        private static ExpressionSyntax Parse(string text)
        {
            // the simplifier reduces each annotated global:: name to what the file's usings allow.
            ExpressionSyntax expression = SyntaxFactory.ParseExpression(text);
            return expression.ReplaceNodes(
                expression.DescendantNodes().Where(n => IsGlobalName(n) && !IsGlobalName(n.Parent)),
                (_, name) => name.WithAdditionalAnnotations(Simplifier.Annotation));
        }

        private static bool IsGlobalName(SyntaxNode node)
        {
            return node is QualifiedNameSyntax or MemberAccessExpressionSyntax &&
                node.ToString().StartsWith("global::", System.StringComparison.Ordinal);
        }

        private static async Task<Document> ApplyAsync(
            Document document,
            SyntaxNode target,
            SyntaxNode replacement,
            CancellationToken cancellationToken)
        {
            SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
            return document.WithSyntaxRoot(root.ReplaceNode(target, replacement));
        }
    }
}
