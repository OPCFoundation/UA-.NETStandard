// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.CoverageTest;
using Opc.Ua.CoverageTestSecondary;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.CoverageNodeSet
{
    /// <summary>
    /// A <see cref="ReferenceServer"/> that hosts the kitchen-sink coverage
    /// model through the <b>source-generation</b> pipeline. The model XML is
    /// consumed at compile time via
    /// <c>&lt;AdditionalFiles ModelSourceGeneratorPrefix="Opc.Ua.CoverageTest"&gt;</c>;
    /// the generated <c>AddOpcUaCoverageTest</c> extension composes the
    /// predefined nodes — each authored node materialising as its strongly
    /// typed, generated <see cref="NodeState"/> subclass — inside the
    /// hand-written <see cref="CoverageTestNodeManager"/>.
    /// </summary>
    public sealed class CoverageTestSourceGenServer : ReferenceServer
    {
        /// <summary>
        /// The model namespace URI shared by both coverage pipelines.
        /// </summary>
        public const string NamespaceUri = CoverageTestCatalogue.NamespaceUri;

        /// <summary>
        /// Initializes the server and registers the source-generation node
        /// manager factory for the coverage model.
        /// </summary>
        /// <param name="telemetry">
        /// Telemetry context forwarded to the base server.
        /// </param>
        public CoverageTestSourceGenServer(ITelemetryContext telemetry)
            : base(telemetry)
        {
            AddNodeManager(new CoverageTestNodeManagerFactory());
        }
    }

    /// <summary>
    /// The <see cref="IAsyncNodeManagerFactory"/> for the source-generation coverage
    /// node manager.
    /// </summary>
    public sealed class CoverageTestNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris =>
            [CoverageTestCatalogue.NamespaceUri, CoverageTestCatalogue.SecondaryNamespaceUri];

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            IServerInternal server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<IAsyncNodeManager>(new CoverageTestNodeManager(server, configuration));
        }
    }

    /// <summary>
    /// An <see cref="AsyncCustomNodeManager"/> that composes the coverage model from
    /// the source-generated <c>AddOpcUaCoverageTest</c> extension. It owns both
    /// the primary and the secondary (dependent) namespaces and composes both
    /// generated node sets.
    /// </summary>
    public sealed class CoverageTestNodeManager : AsyncCustomNodeManager
    {
        /// <summary>
        /// Initializes the node manager for the coverage model namespaces.
        /// </summary>
        /// <param name="server">
        /// The server that owns the node manager.
        /// </param>
        /// <param name="configuration">
        /// The application configuration.
        /// </param>
        public CoverageTestNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : base(
                server,
                configuration,
                CoverageTestCatalogue.NamespaceUri,
                CoverageTestCatalogue.SecondaryNamespaceUri)
        {
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var predefinedNodes = new NodeStateCollection();
            predefinedNodes.AddOpcUaCoverageTest(context);
            predefinedNodes.AddOpcUaCoverageTestSecondary(context);
            return new ValueTask<NodeStateCollection>(predefinedNodes);
        }
    }
}
