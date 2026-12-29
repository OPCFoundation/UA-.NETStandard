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
    /// <c>AddPredefinedNodeAsync</c> is fixed only when awaited or called as a statement,
    /// because the editor returns <c>ValueTask&lt;NodeState&gt;</c>, and
    /// <c>CreateNodeAsync</c> and <c>ReplacePredefinedInstanceSubtypeAsync</c> only when
    /// the context is <c>null</c> or the manager's own <c>SystemContext</c>, because the
    /// editor always uses that context. <c>AddNodeAsync</c> and <c>DeleteNodeAsync</c> are
    /// fixed only when evaluating the context, which the editor call drops, has no side effect.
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

                (SyntaxNode Target, SyntaxNode Replacement)? rewrite =
                    Rewrite(model, invocation, context.CancellationToken);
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
        private static (SyntaxNode Target, SyntaxNode Replacement)? Rewrite(
            SemanticModel model,
            InvocationExpressionSyntax invocation,
            CancellationToken cancellationToken)
        {
            string editor;
            string methodName;
            ExpressionSyntax receiver;
            switch (invocation.Expression)
            {
                case IdentifierNameSyntax identifier:
                    // a local or parameter named AddressSpace would capture the bare name.
                    editor = BindsToManagerAddressSpace(model, invocation.SpanStart)
                        ? "AddressSpace"
                        : BindsToManagerAddressSpace(
                            model,
                            invocation.SpanStart,
                            model.GetEnclosingSymbol(invocation.SpanStart, cancellationToken)?.ContainingType)
                            ? "this.AddressSpace"
                            : CastEditor("this");
                    methodName = identifier.Identifier.ValueText;
                    receiver = null;
                    break;
                case MemberAccessExpressionSyntax memberAccess:
                    editor = BindsToManagerAddressSpace(
                        model,
                        invocation.SpanStart,
                        model.GetTypeInfo(memberAccess.Expression, cancellationToken).Type)
                        ? memberAccess.Expression + ".AddressSpace"
                        : CastEditor(
                            memberAccess.Expression is BaseExpressionSyntax
                                ? "this"
                                : memberAccess.Expression.ToString());
                    methodName = memberAccess.Name.Identifier.ValueText;
                    receiver = memberAccess.Expression;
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
            bool hasManagerContext = arguments.Count > 0 &&
                IsManagerSystemContext(model, arguments[0].Expression, receiver, cancellationToken);

            // the editor call drops the context: its evaluation must not do anything.
            bool canDropContext = hasManagerContext ||
                (arguments.Count > 0 && HasNoSideEffect(model, arguments[0].Expression, cancellationToken));

            string text;
            switch (methodName)
            {
                case "AddPredefinedNodeAsync" when args.Count is 1 or 2 && IsAwaitedOrStatement(invocation):
                    text = Call(editor, "AddNodeAsync", args[0], kNoModelChange, Optional(args, 1));
                    break;
                case "AddNode" or "AddPredefinedNodeSynchronously" when args.Count == 1:
                    text = Call(editor, "AddNode", args[0], kNoModelChange);
                    break;
                case "CreateNodeAsync" when args.Count is 5 or 6 && hasManagerContext:
                    text = Call(editor, "CreateInstanceAsync", args[1], args[2], args[3], args[4], Optional(args, 5));
                    break;
                case "DeleteNodeAsync" when args.Count is 2 or 3 && canDropContext:
                    // a bare default token would be ambiguous with the RemoveNodeOptions overload.
                    text = Call(
                        editor,
                        "RemoveNodeAsync",
                        args[1],
                        args.Count == 3 ? "cancellationToken: " + args[2] : null);
                    break;
                case "DeleteNodeAsync" when args.Count == 4 && canDropContext:
                    text = Call(
                        editor,
                        "RemoveNodeAsync",
                        args[1],
                        "new global::Opc.Ua.Server.RemoveNodeOptions { EmitModelChange = " + args[2] + " }",
                        args[3]);
                    break;
                case "ReplacePredefinedInstanceSubtypeAsync" when args.Count is >= 3 and <= 6 && hasManagerContext:
                    text = Call(
                        editor,
                        "ReplaceInstanceAsync",
                        args[1],
                        args[2],
                        ReplaceOptions(Optional(args, 3), Optional(args, 4), args.Count == 6),
                        Optional(args, 5));
                    break;
                case "AddNodeAsync" when args.Count is 3 or 4 && canDropContext:
                    return RewriteAddNode(model, invocation, editor, arguments, args, cancellationToken);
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
            SemanticModel model,
            InvocationExpressionSyntax invocation,
            string editor,
            SeparatedSyntaxList<ArgumentSyntax> arguments,
            List<string> args,
            CancellationToken cancellationToken)
        {
            string options =
                "new global::Opc.Ua.Server.AddNodeOptions { ParentId = " +
                args[1] +
                ", NodeIds = global::Opc.Ua.Server.NodeIdAssignment.Assign }";

            // the parent moves into the options after the node: name the arguments to keep
            // the parent evaluated first unless neither has a side effect.
            string text = HasNoSideEffect(model, arguments[1].Expression, cancellationToken) &&
                HasNoSideEffect(model, arguments[2].Expression, cancellationToken)
                ? Call(editor, "AddNodeAsync", args[2], options, Optional(args, 3))
                : Call(
                    editor,
                    "AddNodeAsync",
                    "options: " + options,
                    "node: " + args[2],
                    args.Count == 4 ? "cancellationToken: " + args[3] : null);
            ExpressionSyntax call = Parse(text).WithTriviaFrom(invocation);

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

        /// <summary>
        /// Whether the call's task is awaited as a statement or the call is a statement of
        /// its own, so the result type of the replacement does not matter.
        /// </summary>
        private static bool IsAwaitedOrStatement(InvocationExpressionSyntax invocation)
        {
            SyntaxNode call = invocation;
            if (call.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } configure &&
                configure.Parent is InvocationExpressionSyntax configureCall)
            {
                call = configureCall;
            }
            if (call.Parent is AwaitExpressionSyntax awaitExpression)
            {
                call = awaitExpression;
            }
            return call.Parent is ExpressionStatementSyntax;
        }

        /// <summary>
        /// Reads the editor past a member of the receiver's type that hides it.
        /// </summary>
        private static string CastEditor(string receiver)
        {
            return "((global::" + kNodeManager + ")" + receiver + ").AddressSpace";
        }

        /// <summary>
        /// Whether <c>AddressSpace</c> binds to the editor of the manager: the bare name, or
        /// the member of <paramref name="container"/>.
        /// </summary>
        private static bool BindsToManagerAddressSpace(
            SemanticModel model,
            int position,
            ITypeSymbol container = null)
        {
            ImmutableArray<ISymbol> symbols = model.LookupSymbols(position, container, "AddressSpace");
            return symbols.Length > 0 &&
                symbols[0] is IPropertySymbol property &&
                property.OriginalDefinition.ContainingType?.ToDisplayString() == kNodeManager;
        }

        /// <summary>
        /// Whether evaluating the expression has no side effect another argument could see:
        /// a literal, or a local, parameter or field, also through a chain of them. A property
        /// runs its getter, so it is not one of them.
        /// </summary>
        private static bool HasNoSideEffect(
            SemanticModel model,
            ExpressionSyntax expression,
            CancellationToken cancellationToken)
        {
            expression = Unparenthesize(expression);
            return expression switch
            {
                LiteralExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax => true,
                IdentifierNameSyntax or MemberAccessExpressionSyntax =>
                    model.GetSymbolInfo(expression, cancellationToken).Symbol switch
                    {
                        ILocalSymbol or IParameterSymbol or INamespaceOrTypeSymbol => true,
                        IFieldSymbol field => field.IsStatic ||
                            expression is not MemberAccessExpressionSyntax memberAccess ||
                            HasNoSideEffect(model, memberAccess.Expression, cancellationToken),
                        _ => false
                    },
                _ => false
            };
        }

        /// <summary>
        /// Whether a context argument is <c>null</c> or the <c>SystemContext</c> of the manager
        /// the helper is called on: <c>SystemContext</c> or <c>this.SystemContext</c> for an
        /// unqualified call, <c>x.SystemContext</c> for <c>x.Helper(...)</c>.
        /// </summary>
        private static bool IsManagerSystemContext(
            SemanticModel model,
            ExpressionSyntax argument,
            ExpressionSyntax receiver,
            CancellationToken cancellationToken)
        {
            argument = Unparenthesize(argument);
            if (argument.IsKind(SyntaxKind.NullLiteralExpression) ||
                argument.IsKind(SyntaxKind.DefaultLiteralExpression))
            {
                return true;
            }
            if (model.GetSymbolInfo(argument, cancellationToken).Symbol is not IPropertySymbol property ||
                property.Name != "SystemContext" ||
                property.OriginalDefinition.ContainingType?.ToDisplayString() != kNodeManager)
            {
                return false;
            }

            ExpressionSyntax contextOwner = argument is MemberAccessExpressionSyntax memberAccess
                ? Unparenthesize(memberAccess.Expression)
                : null;
            if (receiver is null or ThisExpressionSyntax)
            {
                return contextOwner is null or ThisExpressionSyntax;
            }
            return contextOwner is IdentifierNameSyntax &&
                SyntaxFactory.AreEquivalent(contextOwner, Unparenthesize(receiver));
        }

        private static ExpressionSyntax Unparenthesize(ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
            }
            return expression;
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
