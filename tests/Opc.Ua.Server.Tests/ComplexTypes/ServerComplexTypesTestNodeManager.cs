// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// A minimal node manager that loads the synthetic
    /// <c>ServerComplexTypesTestModel.NodeSet2.xml</c> from an embedded
    /// resource at runtime. The custom DataTypes in that NodeSet have no
    /// compiled .NET backing, so the server must build dynamic stand-in
    /// encodeables from their <c>DataTypeDefinition</c> attributes. This is the
    /// integration fixture for the server side complex type system.
    /// </summary>
    internal sealed class ServerComplexTypesTestNodeManager : AsyncCustomNodeManager
    {
        /// <summary>
        /// The namespace URI of the runtime-loaded test model.
        /// </summary>
        public const string NamespaceUri = "http://opcfoundation.org/UA/ServerComplexTypesTest/";

        /// <summary>
        /// Identifier of the runtime <c>TestColor</c> enumeration DataType.
        /// </summary>
        public const uint TestColorDataType = 15001;

        /// <summary>
        /// Identifier of the runtime <c>TestPoint</c> structure DataType.
        /// </summary>
        public const uint TestPointDataType = 15010;

        /// <summary>
        /// Identifier of the <c>TestPoint</c> Default Binary encoding node.
        /// </summary>
        public const uint TestPointBinaryEncoding = 15011;

        /// <summary>
        /// Identifier of the <c>PointValue</c> variable (of type TestPoint).
        /// </summary>
        public const uint PointValueVariable = 15021;

        /// <summary>
        /// Identifier of the <c>ColorValue</c> variable (of type TestColor).
        /// </summary>
        public const uint ColorValueVariable = 15022;

        /// <summary>
        /// Identifier of the runtime <c>TestPoint3D</c> structure DataType, a
        /// subtype of <c>TestPoint</c> which adds the field <c>Z</c>.
        /// </summary>
        public const uint TestPoint3DDataType = 15030;

        /// <summary>
        /// Identifier of the <c>TestPoint3D</c> Default Binary encoding node.
        /// </summary>
        public const uint TestPoint3DBinaryEncoding = 15031;

        /// <summary>
        /// Identifier of the <c>Point3DValue</c> variable (of type TestPoint3D).
        /// </summary>
        public const uint Point3DValueVariable = 15032;

        /// <summary>
        /// Initializes the node manager for the test namespace.
        /// </summary>
        /// <param name="server">The server that owns the node manager.</param>
        /// <param name="configuration">The application configuration.</param>
        public ServerComplexTypesTestNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : base(server, configuration, NamespaceUri)
        {
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<NodeStateCollection>(LoadNodeSet(context));
        }

        private static NodeStateCollection LoadNodeSet(ISystemContext context)
        {
            var predefinedNodes = new NodeStateCollection();

            using Stream stream = typeof(ServerComplexTypesTestNodeManager).Assembly
                .GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException(
                    $"Embedded NodeSet2 resource '{ResourceName}' was not found.");

            var nodeSet = Export.UANodeSet.Read(stream);

            // Ensure the model namespaces exist in the server namespace table so
            // the imported node ids map to the correct server indexes.
            if (nodeSet!.NamespaceUris != null)
            {
                foreach (string namespaceUri in nodeSet.NamespaceUris)
                {
                    context.NamespaceUris.GetIndexOrAppend(namespaceUri);
                }
            }

            nodeSet.Import(context, predefinedNodes);
            return predefinedNodes;
        }

        private const string ResourceName =
            "Opc.Ua.Server.Tests.ComplexTypes.ServerComplexTypesTestModel.NodeSet2.xml";
    }
}
