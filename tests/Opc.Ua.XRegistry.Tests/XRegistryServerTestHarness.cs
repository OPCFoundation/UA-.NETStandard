// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using Opc.Ua.Server;
using Opc.Ua.Tests;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Builds the mocked <see cref="IServerInternal"/> the xRegistry node managers are exercised
    /// against, and the deterministic content-id provider the registration lifecycle needs.
    /// </summary>
    internal static class XRegistryServerTestHarness
    {
        /// <summary>
        /// Creates a mocked server that hosts the given registry namespace.
        /// </summary>
        /// <param name="namespaceUri">The registry companion namespace URI.</param>
        /// <param name="policy">Optional authorization policy for the server.</param>
        /// <returns>The mocked server.</returns>
        public static Mock<IServerInternal> CreateServer(string namespaceUri, IServerAuthorizationPolicy? policy = null)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var namespaceUris = new NamespaceTable();
            namespaceUris.GetIndexOrAppend(namespaceUri);
            var serverUris = new StringTable();
            var server = new Mock<IServerInternal>();
            if (policy != null)
            {
                server.As<IServerAuthorizationPolicyProvider>().SetupGet(p => p.AuthorizationPolicy).Returns(policy);
            }
            var masterNodeManager = new Mock<IMasterNodeManager>();
            masterNodeManager.Setup(m => m.AsyncNodeManagers).Returns([]);
            server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            server.Setup(s => s.ServerUris).Returns(serverUris);
            server.Setup(s => s.TypeTree).Returns(CreateTypeTable(namespaceUris));
            server.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            server.Setup(s => s.Telemetry).Returns(telemetry);
            server.Setup(s => s.NodeManager).Returns(masterNodeManager.Object);
            server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            return server;
        }

        /// <summary>
        /// Routes real service permission checks and dispatch to the supplied in-memory registry owner.
        /// </summary>
        public static MasterNodeManager CreateMasterNodeManager(
            Mock<IServerInternal> server,
            IAsyncNodeManager owner)
        {
            var namespaceMetadata = new Mock<INamespaceMetadataService>();
            var diagnostics = new Mock<IServerDiagnostics>();
            var capabilities = new Mock<IServerCapabilitiesRegistry>();
            var configuration = new Mock<IServerNodeManager>();
            configuration.SetupGet(value => value.NamespaceMetadata).Returns(namespaceMetadata.Object);
            configuration.SetupGet(value => value.Diagnostics).Returns(diagnostics.Object);
            configuration.SetupGet(value => value.Capabilities).Returns(capabilities.Object);
            server.SetupGet(value => value.Diagnostics).Returns(diagnostics.Object);
            server.SetupGet(value => value.Capabilities).Returns(capabilities.Object);
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateServerNodeManager()).Returns(configuration.Object);
            server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
            server.SetupGet(value => value.NamespaceMetadata).Returns(namespaceMetadata.Object);
            var master = new MasterNodeManager(server.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() }, owner);
            server.SetupGet(value => value.NodeManager).Returns(master);
            return master;
        }

        /// <summary>
        /// Seeds the standard base types the compiled xRegistry model derives from. A real server
        /// loads these with the core NodeSet; the type table rejects a subtype whose supertype it
        /// does not already know.
        /// </summary>
        /// <param name="namespaceUris">The server namespace table.</param>
        /// <returns>The seeded type table.</returns>
        public static TypeTable CreateTypeTable(NamespaceTable namespaceUris)
        {
            var typeTable = new TypeTable(namespaceUris);
            typeTable.AddSubtype(Ua.ObjectTypeIds.BaseObjectType, NodeId.Null);
            typeTable.AddSubtype(Ua.ObjectTypeIds.FolderType, Ua.ObjectTypeIds.BaseObjectType);
            typeTable.AddSubtype(Ua.ObjectTypeIds.BaseInterfaceType, Ua.ObjectTypeIds.BaseObjectType);
            typeTable.AddSubtype(Ua.ObjectTypeIds.FileType, Ua.ObjectTypeIds.BaseObjectType);
            typeTable.AddSubtype(Ua.ObjectTypeIds.BaseEventType, Ua.ObjectTypeIds.BaseObjectType);
            typeTable.AddSubtype(VariableTypeIds.BaseVariableType, NodeId.Null);
            typeTable.AddSubtype(
                VariableTypeIds.BaseDataVariableType, VariableTypeIds.BaseVariableType);
            typeTable.AddSubtype(VariableTypeIds.PropertyType, VariableTypeIds.BaseVariableType);
            typeTable.AddSubtype(Ua.DataTypeIds.BaseDataType, NodeId.Null);
            typeTable.AddSubtype(Ua.DataTypeIds.Structure, Ua.DataTypeIds.BaseDataType);
            return typeTable;
        }

        /// <summary>
        /// A content-id provider whose identity is the document itself, so a test can predict the
        /// Opaque NodeId a document is published under.
        /// </summary>
        internal sealed class FakeContentIdProvider : IResourceContentIdProvider
        {
            /// <inheritdoc/>
            public ByteString ComputeContentId(string format, ReadOnlySpan<byte> document)
            {
                return ByteString.From(document.ToArray());
            }

            /// <inheritdoc/>
            public string? GetAlgorithm(string format)
            {
                return "test";
            }
        }
    }
}
