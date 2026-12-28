// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Template strings
    /// </summary>
    internal static class ClientApiTemplates
    {
        /// <summary>
        /// Client API file template
        /// </summary>
        public static readonly TemplateString File = TemplateString.Parse(
            $$"""
            {{Tokens.CodeHeader}}

            using System;

            namespace {{Tokens.Prefix}}
            {
                {{Tokens.ServiceSets}}
            }
            """);

        /// <summary>
        /// Service implementations that share the client assembly's private session state.
        /// </summary>
        public static readonly TemplateString SessionServices = TemplateString.Parse(
            $$"""
            {{Tokens.CodeHeader}}

            using System;

            namespace {{Tokens.Prefix}}.Client
            {
                public partial class Session
                {
                    {{Tokens.SessionOverrides}}

                    private sealed partial class SessionEngineContext
                    {
                        {{Tokens.SubscriptionMethods}}
                    }
                }

                internal sealed partial class ComplexTypeServiceAdapter
                {
                    private static bool BypassesDelivery(global::Opc.Ua.IServiceRequest request)
                    {
                        return request is {{Tokens.ControlRequests}};
                    }

                    {{Tokens.ControlMethods}}

                    {{Tokens.DeliveryMethods}}
                }
            }
            """);

        /// <summary>
        /// Dispatch through the optional adapter unless this call releases a continuation point.
        /// </summary>
        public static readonly TemplateString SessionOverride = TemplateString.Parse(
            $$"""
            /// <inheritdoc/>
            {{Tokens.ClientMethodAsync}}
            {
                return m_serviceAdapter == null{{Tokens.DeliveryBypass}}
                    ? base.{{Tokens.Name}}Async({{Tokens.ListOfInputArguments}})
                    : m_serviceAdapter.{{Tokens.Name}}Async({{Tokens.ListOfInputArguments}});
            }

            """);

        /// <summary>
        /// Forward a control service or a subscription engine call directly to its owner.
        /// </summary>
        public static readonly TemplateString ForwardMethod = TemplateString.Parse(
            $$"""
            /// <inheritdoc/>
            {{Tokens.ClientMethodAsync}}
            {
                return {{Tokens.ForwardTarget}}.{{Tokens.Name}}Async({{Tokens.ListOfInputArguments}});
            }

            """);

        /// <summary>
        /// Prepare a logical request once before the client splits it into wire batches.
        /// </summary>
        public static readonly TemplateString DeliveryMethod = TemplateString.Parse(
            $$"""
            /// <inheritdoc/>
            {{Tokens.ClientMethodAsync}}
            {
                var request = new global::Opc.Ua.{{Tokens.Name}}Request();
                {{Tokens.RequestParameters}}
                return ExecuteDeliveryAsync(request, requestHeader == null,
                    static (next, prepared, useDefaults, token) =>
                    next.{{Tokens.Name}}Async({{Tokens.PreparedArguments}}), ct);
            }

            """);

        /// <summary>
        /// Client API service set template (interface + class)
        /// </summary>
        public static readonly TemplateString ServiceSet = TemplateString.Parse(
            $$"""
            /// <summary>
            /// An interface used by by clients to access a UA server.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            public interface I{{Tokens.ServiceSet}}ClientMethods{{Tokens.BaseInterfaces}}
            {
                {{Tokens.ClientMethod}}
            }

            /// <summary>
            /// The client side interface for a UA server.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            #if !OPCUA_COVER_PARTIAL_TYPES
            [global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute()]
            #endif
            public partial class {{Tokens.ServiceSet}}Client :
                global::Opc.Ua.ClientBase,
                global::Opc.Ua.I{{Tokens.ServiceSet}}ClientMethods
            {
                /// <summary>
                /// Intializes the object with a channel and a message context.
                /// </summary>
                public {{Tokens.ServiceSet}}Client(
                    global::Opc.Ua.ITransportChannel channel,
                    global::Opc.Ua.ITelemetryContext telemetry)
                    : base(channel, telemetry)
                {
                }

                {{Tokens.ClientApi}}
            }

            """);

        /// <summary>
        /// Client API service set template (interface only, no class)
        /// </summary>
        public static readonly TemplateString ServiceSetInterfaceOnly = TemplateString.Parse(
            $$"""
            /// <summary>
            /// An interface used by by clients to access a UA server.
            /// </summary>
            [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
            public interface I{{Tokens.ServiceSet}}ClientMethods{{Tokens.BaseInterfaces}}
            {
                {{Tokens.ClientMethod}}
            }

            """);

        /// <summary>
        /// Client API interface method template
        /// </summary>
        public static readonly TemplateString InterfaceMethods = TemplateString.Parse(
            $$"""
            /// <summary>
            /// Invokes the {{Tokens.Name}} service.
            /// </summary>
            {{Tokens.ClientMethodAsync}}

            """);

        /// <summary>
        /// Client API method implementations template
        /// </summary>
        public static readonly TemplateString Methods = TemplateString.Parse(
            $$"""
            /// <summary>
            /// Invokes the {{Tokens.Name}} service.
            /// </summary>
            /// <remarks>
            /// The state machine is pooled, so the returned task must be awaited once,
            /// like any value task. A completed call keeps no reference to its response:
            /// a call that waited long enough to be promoted (a Publish waits for the
            /// publishing interval) would otherwise keep every later response alive
            /// until the next full collection.
            /// </remarks>
            #if NET6_0_OR_GREATER
            [global::System.Runtime.CompilerServices.AsyncMethodBuilder(
                typeof(global::System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
            #endif
            {{Tokens.ClientMethodAsync}}
            {
                {{Tokens.Name}}Request request = new {{Tokens.Name}}Request();
                {{Tokens.Name}}Response response = null;

                {{Tokens.RequestParameters}}

                UpdateRequestHeader(request, requestHeader == null, "{{Tokens.Name}}");

                try
                {
                    global::Opc.Ua.IServiceResponse? genericResponse =
                        await SendServiceRequestAsync(request, ct).ConfigureAwait(false);

                    if (genericResponse == null)
                    {
                        throw new global::Opc.Ua.ServiceResultException(StatusCodes.BadUnknownResponse);
                    }

                    ValidateResponse(genericResponse.ResponseHeader);
                    response = ({{Tokens.Name}}Response)genericResponse;
                }
                finally
                {
                    RequestCompleted(request, response, "{{Tokens.Name}}");
                }

                return response;
            }

            """);
    }
}
