// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Generates the client assembly's session entry points from the service contract compiled into Core.
    /// </summary>
    internal static class SessionServiceGeneration
    {
        /// <summary>
        /// Registers the session-only output without adding service stubs to consumer models.
        /// </summary>
        internal static void Register(IncrementalGeneratorInitializationContext context)
        {
            IncrementalValueProvider<bool> enabled = context.AnalyzerConfigOptionsProvider
                .Select(static (options, _) => options.GlobalOptions.GetBool("SessionServices"));
            context.RegisterSourceOutput(enabled.Combine(context.CompilationProvider), static (production, input) =>
            {
                if (input.Left)
                {
                    SourceGenerator.Guard(production, () => Emit(production, input.Right));
                }
            });
        }

        private static void Emit(SourceProductionContext context, Compilation compilation)
        {
            INamedTypeSymbol contract = compilation.GetTypeByMetadataName("Opc.Ua.ISessionClientMethods")
                ?? throw new InvalidOperationException("Session services require Opc.Ua.ISessionClientMethods.");
            var entries = new StringBuilder();
            var adapter = new StringBuilder();
            var subscriptions = new StringBuilder();
            var controlRequests = new List<string>();
            foreach (INamedTypeSymbol serviceSet in contract.AllInterfaces.Add(contract))
            {
                foreach (IMethodSymbol method in serviceSet.GetMembers().OfType<IMethodSymbol>())
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    string signature = Signature(method);
                    string arguments = string.Join(", ", method.Parameters.Select(p => p.Name));
                    string call = $"{method.Name}({arguments})";
                    // The engine receives notification messages before ordered conversion.
                    if (serviceSet.Name == "ISubscriptionServiceSetClientMethods" &&
                        method.Name is not ("PublishAsync" or "RepublishAsync"))
                    {
                        string target = method.Name == "TransferSubscriptionsAsync"
                            ? "m_session.ControlServices" : "m_session";
                        subscriptions.AppendLine($$"""
                                    /// <inheritdoc/>
                                    public {{signature}}
                                    {
                                        return {{target}}.{{call}};
                                    }

                        """);
                    }

                    // Opening a session and cancelling outstanding Publish requests during close
                    // must work without creating a type cache or reviving a retired generation.
                    if (method.Name is "CreateSessionAsync" or "ActivateSessionAsync" or "CloseSessionAsync"
                        or "CancelAsync")
                    {
                        controlRequests.Add($"global::Opc.Ua.{RequestName(method)}");
                        adapter.AppendLine($$"""
                                /// <inheritdoc/>
                                public {{signature}}
                                {
                                    return m_session.{{call}};
                                }

                        """);
                        continue;
                    }

                    string bypass = string.Empty;
                    if (method.Parameters.FirstOrDefault(p =>
                        p.Name is "releaseContinuationPoint" or "releaseContinuationPoints") is { } release)
                    {
                        bypass = $" || {release.Name}";
                        controlRequests.Add(
                            $"global::Opc.Ua.{RequestName(method)} {{ {release.Name.ToUpperCamelCase()}: true }}");
                    }
                    entries.AppendLine($$"""
                            /// <inheritdoc/>
                            public override {{signature}}
                            {
                                return m_serviceAdapter == null{{bypass}}
                                    ? base.{{call}}
                                    : m_serviceAdapter.{{call}};
                            }

                    """);
                    WriteDelivery(adapter, method, signature);
                }
            }

            context.AddSource("Session.Services.g.cs", $$"""
                {{CodeTemplates.CodeHeader}}

                namespace Opc.Ua.Client
                {
                    public partial class Session
                    {
                {{entries}}
                        private sealed partial class SessionEngineContext
                        {
                {{subscriptions}}
                        }
                    }

                    internal sealed partial class ComplexTypeServiceAdapter
                    {
                        private static bool BypassesDelivery(global::Opc.Ua.IServiceRequest request)
                        {
                            return request is {{string.Join(" or\n                ", controlRequests)}};
                        }

                {{adapter}}
                    }
                }
                """);
        }

        private static string Signature(IMethodSymbol method)
        {
            string parameters = string.Join(",\n            ", method.Parameters.Select(p =>
                $"{p.Type.ToDisplayString(s_typeFormat)} {p.Name}"));
            return $"{method.ReturnType.ToDisplayString(s_typeFormat)} {method.Name}(\n            " +
                parameters + ")";
        }

        private static string RequestName(IMethodSymbol method)
        {
            // ClientApiGenerator emits the request fields in order, followed by the cancellation token.
            const string suffix = "Async";
            if (!method.Name.EndsWith(suffix, StringComparison.Ordinal) ||
                method.Parameters.Length < 2 || method.Parameters[0].Name != "requestHeader" ||
                method.Parameters[^1].Name != "ct")
            {
                throw new InvalidOperationException($"Unexpected session service signature: {method}.");
            }
            return method.Name[..^suffix.Length] + "Request";
        }

        private static void WriteDelivery(StringBuilder output, IMethodSymbol method, string signature)
        {
            string request = RequestName(method);
            // The read fast path skips the request clone. Batching must not update the caller's header.
            string header = method.Name == "ReadAsync" ? "(global::Opc.Ua.RequestHeader?)requestHeader?.Clone()"
                : "requestHeader";
            var fields = method.Parameters.Take(method.Parameters.Length - 1)
                .Select(p => (p.Name, Field: p.Name.ToUpperCamelCase())).ToArray();
            string assignments = string.Join("\n", fields.Skip(1).Select(p =>
                $"            request.{p.Field} = {p.Name};"));
            string arguments = string.Join(", ", fields.Skip(1).Select(p => $"prepared.{p.Field}")
                .Prepend("useDefaults ? null : prepared.RequestHeader"));
            output.AppendLine($$"""
                    /// <inheritdoc/>
                    public {{signature}}
                    {
                        var request = new global::Opc.Ua.{{request}}();
                        request.RequestHeader = {{header}} ?? request.RequestHeader;
            {{assignments}}
                        return ExecuteDeliveryAsync(request, requestHeader == null,
                            static (next, prepared, useDefaults, token) =>
                            next.{{method.Name}}({{arguments}}, token), ct);
                    }

            """);
        }

        private static readonly SymbolDisplayFormat s_typeFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    }
}
