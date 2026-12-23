// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Templates emitted by the <see cref="NodeManagerGenerator"/>.
    /// </summary>
    /// <remarks>
    /// All emitted code uses fully-qualified type names so the consuming
    /// project only needs to reference <c>Opc.Ua.Server</c> (which itself
    /// transitively brings in <c>Opc.Ua.Core</c>).
    /// </remarks>
    internal static class NodeManagerTemplates
    {
        /// <summary>
        /// Top-level template for the partial <c>NodeManager</c> class.
        /// </summary>
        public static readonly TemplateString File = TemplateString.Parse(
            $$"""
            {{Tokens.CodeHeader}}

            // The namespace-taking constructor is emitted for every manager,
            // but the user's partial decides whether the class is sealed and
            // the generator cannot see that. In a sealed manager the protected
            // constructor is merely unreachable, not wrong.
            #pragma warning disable CS0628 // New protected member in sealed type

            namespace {{Tokens.NamespacePrefix}}
            {
                /// <summary>
                /// Source-generated node manager for the
                /// <c>{{Tokens.NamespaceUri}}</c> namespace.
                /// </summary>
                /// <remarks>
                /// The generated <c>DefineAddressSpace</c> describes the model's
                /// predefined nodes and the fluent wiring into the manager's
                /// immutable address space definition; the host activates it in
                /// one step. Implement
                /// <c>partial void Configure(INodeManagerBuilder builder)</c> in a
                /// sibling partial to wire per-node callbacks using the fluent API
                /// in <c>Opc.Ua.Server.Fluent</c>, and
                /// <c>partial void Define(AddressSpaceDefinitionBuilder definition)</c>
                /// to add instance hooks, bindings or activation steps. Wiring that
                /// has to await goes into an override of
                /// <c>ConfigureAsync(INodeManagerBuilder, CancellationToken)</c>,
                /// which runs first so <c>Configure</c> sees the nodes it created.
                /// </remarks>
                [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
                public partial class {{Tokens.NodeManagerClassName}} :
                    global::Opc.Ua.Server.Fluent.FluentNodeManagerBase,
                    global::Opc.Ua.Server.Nodes.INodeSetImportFactoryProvider
                {
                    /// <summary>
                    /// The namespace URIs this manager owns, in the order they
                    /// are reported to the master node manager. The first entry
                    /// becomes <c>NamespaceIndexes[0]</c> and therefore the
                    /// manager's own <c>NamespaceIndex</c>: the namespace an
                    /// unqualified browse path resolves in. Where runtime
                    /// NodeIds are minted is the NodeId factory's to decide,
                    /// not this order's. Pass a different array to the
                    /// protected constructor to change the set or the order.
                    /// </summary>
                    public static string[] DefaultNamespaceUris()
                    {
                        return new string[] { {{Tokens.NamespaceUri}}{{Tokens.AdditionalNamespaceUris}} };
                    }

                    {{Tokens.NodeManagerDefaultConstructor}}

                    /// <summary>
                    /// Initializes a new <see cref="{{Tokens.NodeManagerClassName}}"/>
                    /// that owns <paramref name="namespaceUris"/>. Chain to this
                    /// from a constructor of your own to take collaborators the
                    /// generated signature does not carry, to change which
                    /// namespaces the manager owns, or to change their order.
                    /// </summary>
                    /// <param name="server">The context the hosting server created for the manager.</param>
                    /// <param name="configuration">The application configuration.</param>
                    /// <param name="namespaceUris">
                    /// The namespace URIs to report, in order. <c>null</c> adopts
                    /// <see cref="DefaultNamespaceUris"/>.
                    /// </param>
                    protected {{Tokens.NodeManagerClassName}}(
                        global::Opc.Ua.Server.INodeProviderContext server,
                        global::Opc.Ua.ApplicationConfiguration configuration,
                        string[]? namespaceUris)
                        : base(
                            server,
                            configuration,
                            global::Opc.Ua.TelemetryExtensions.CreateLogger<{{Tokens.NodeManagerClassName}}>(
                                server.Telemetry),
                            namespaceUris ?? DefaultNamespaceUris())
                    {
                    }

                    /// <summary>
                    /// User extensibility hook. Implement in a sibling
                    /// <c>partial</c> to wire callbacks via the fluent builder.
                    /// Override
                    /// <c>FluentNodeManagerBase.ConfigureAsync</c> instead when
                    /// the wiring has to await.
                    /// </summary>
                    partial void Configure(global::Opc.Ua.Server.Fluent.INodeManagerBuilder builder);

                    /// <summary>
                    /// Source-generated typed counterpart of
                    /// <see cref="Configure(global::Opc.Ua.Server.Fluent.INodeManagerBuilder)"/>.
                    /// Implement in a sibling <c>partial</c> to wire callbacks via the
                    /// strongly-typed model-traversal surface generated for this manager.
                    /// </summary>
                    partial void Configure(I{{Tokens.NodeManagerClassName}}Builder builder);

                    /// <summary>
                    /// Supplies the concrete states used when a NodeSet2
                    /// document imported through
                    /// <c>INodeManagerBuilder.Import</c> declares a node of
                    /// this model.
                    /// </summary>
                    public global::Opc.Ua.ArrayOf<
                        global::Opc.Ua.Server.Nodes.INodeSetImportFactory>
                        GetNodeSetImportFactories()
                    {
                        var __factories = new global::System.Collections.Generic.List<
                            global::Opc.Ua.Server.Nodes.INodeSetImportFactory>();
                        global::Opc.Ua.ArrayOf<
                            global::Opc.Ua.Server.Nodes.INodeSetImportFactory>
                            __generatedFactories =
                                global::{{Tokens.Prefix}}.
                                    {{Tokens.NodeSetImportFactoryProviderClassName}}.Instance.
                                    GetNodeSetImportFactories();
                        for (int __index = 0;
                            __index < __generatedFactories.Count;
                            __index++)
                        {
                            __factories.Add(__generatedFactories[__index]);
                        }
                        AddNodeSetImportFactories(__factories);
                        return new global::Opc.Ua.ArrayOf<
                            global::Opc.Ua.Server.Nodes.INodeSetImportFactory>(
                                __factories.ToArray());
                    }

                    /// <summary>
                    /// Adds import factories supplied by dependency models or
                    /// by the application. Implement in a sibling
                    /// <c>partial</c>.
                    /// </summary>
                    partial void AddNodeSetImportFactories(
                        global::System.Collections.Generic.List<
                            global::Opc.Ua.Server.Nodes.INodeSetImportFactory> factories);

                    /// <summary>
                    /// Describes this manager's address space: the model's
                    /// predefined nodes and the <c>Configure</c> partials as a
                    /// fluent configure step, followed by whatever the
                    /// <c>Define</c> partial adds.
                    /// </summary>
                    /// <param name="definition">The definition builder.</param>
                    protected override void DefineAddressSpace(
                        global::Opc.Ua.Server.AddressSpaceDefinitionBuilder definition)
                    {
                        base.DefineAddressSpace(definition);
                        definition.AddNodes(
                            static (global::Opc.Ua.ISystemContext context) =>
                                global::{{Tokens.Prefix}}.{{Tokens.Namespace}}Extensions.Add{{Tokens.Namespace}}(
                                    new global::Opc.Ua.NodeStateCollection(),
                                    context));
                        global::Opc.Ua.Server.Fluent.FluentAddressSpaceDefinitionExtensions.ConfigureFluent(
                            definition,
                            (global::Opc.Ua.Server.Fluent.INodeManagerBuilder __builder) =>
                            {
                                Configure(__builder);
                                Configure(new {{Tokens.NodeManagerClassName}}TypedBuilder(__builder));
                            });
                        Define(definition);
                    }

                    /// <summary>
                    /// User extensibility hook. Implement in a sibling
                    /// <c>partial</c> to add instance hooks
                    /// (<c>definition.OnInstanceOf&lt;T&gt;</c>), node bindings and
                    /// configure or activated steps to the definition.
                    /// </summary>
                    partial void Define(global::Opc.Ua.Server.AddressSpaceDefinitionBuilder definition);
                }
            }
            """);

        /// <summary>
        /// The public <c>(server, configuration)</c> constructor. Emitted
        /// unless the binding sets <c>GenerateDefaultConstructor=false</c>,
        /// which managers do when they cannot be built from those two
        /// arguments alone.
        /// </summary>
        public static readonly TemplateString DefaultConstructor = TemplateString.Parse(
            $$"""
            /// <summary>
            /// Initializes a new <see cref="{{Tokens.NodeManagerClassName}}"/>
            /// owning <see cref="DefaultNamespaceUris"/>.
            /// </summary>
            /// <param name="server">The context the hosting server created for the manager.</param>
            /// <param name="configuration">The application configuration.</param>
            public {{Tokens.NodeManagerClassName}}(
                global::Opc.Ua.Server.INodeProviderContext server,
                global::Opc.Ua.ApplicationConfiguration configuration)
                : this(server, configuration, null)
            {
            }
            """);

        /// <summary>
        /// Top-level template for the generated factory class.
        /// </summary>
        public static readonly TemplateString FactoryFile = TemplateString.Parse(
            $$"""
            {{Tokens.CodeHeader}}

            namespace {{Tokens.NamespacePrefix}}
            {
                /// <summary>
                /// Source-generated <see cref="global::Opc.Ua.Server.IAsyncNodeManagerFactory"/>
                /// for the <c>{{Tokens.NamespaceUri}}</c> namespace.
                /// </summary>
                [global::System.CodeDom.Compiler.GeneratedCodeAttribute("{{Tokens.Tool}}", "{{Tokens.Version}}")]
                public partial class {{Tokens.NodeManagerFactoryClassName}} : global::Opc.Ua.Server.IAsyncNodeManagerFactory
                {
                    /// <inheritdoc/>
                    public virtual global::Opc.Ua.ArrayOf<string> NamespacesUris
                        => new global::Opc.Ua.ArrayOf<string>(new string[] { {{Tokens.NamespaceUri}}{{Tokens.AdditionalNamespaceUris}} });

                    /// <inheritdoc/>
                    public virtual global::System.Threading.Tasks.ValueTask<global::Opc.Ua.Server.IAsyncNodeManager> CreateAsync(
                        global::Opc.Ua.Server.INodeProviderContext server,
                        global::Opc.Ua.ApplicationConfiguration configuration,
                        global::System.Threading.CancellationToken cancellationToken = default)
                    {
                        return new global::System.Threading.Tasks.ValueTask<global::Opc.Ua.Server.IAsyncNodeManager>(
                            new {{Tokens.NodeManagerClassName}}(server, configuration));
                    }
                }
            }
            """);
    }
}
