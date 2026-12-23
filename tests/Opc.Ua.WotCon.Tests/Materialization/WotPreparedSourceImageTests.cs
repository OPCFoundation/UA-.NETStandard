// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Server.Materialization;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Tests the ownership of sources captured for a prepared projection.
    /// </summary>
    [TestFixture]
    [Category("WotCon")]
    public sealed class WotPreparedSourceImageTests
    {
        /// <summary>
        /// Excludes only the selected source owner, not a different owner that compares equal.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ExclusionMatchesExactLiveSourceAsync(bool excludeLiveOwner)
        {
            Mock<IServerInternal> host = CreateHost();
            using var live = new EqualSourceNodeManager(host.Object);
            using var distinct = new EqualSourceNodeManager(host.Object);
            var handle = new NodeHandle();
            var nodeId = new NodeId(42);
            var master = new Mock<IMasterNodeManager>();
            master.Setup(value => value.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<(NodeHandle?, IAsyncNodeManager?)>((handle, live)));
            var server = new Mock<IServerInternal>();
            server.SetupGet(value => value.NodeManager).Returns(master.Object);
            var image = new WotPreparedSourceImage();
            image.Exclude(excludeLiveOwner ? live : distinct);
            Assert.That(live, Is.EqualTo(distinct));

            (NodeHandle? found, IAsyncNodeManager? owner) =
                await image.FindAsync(server.Object, nodeId, CancellationToken.None).ConfigureAwait(false);

            Assert.That(found, excludeLiveOwner ? Is.Null : Is.SameAs(handle));
            Assert.That(owner, excludeLiveOwner ? Is.Null : Is.SameAs(live));
        }

        private static Mock<IServerInternal> CreateHost()
        {
            var namespaceUris = new NamespaceTable();
            var server = new Mock<IServerInternal>();
            server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            server.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            server.Setup(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            server.Setup(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);
            server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            return server;
        }

        /// <summary>
        /// Provides equal-valued sources backed by distinct node managers.
        /// </summary>
        private sealed class EqualSourceNodeManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates an equal-valued source.
            /// </summary>
            public EqualSourceNodeManager(IServerInternal server)
                : base(server.AsNodeProviderContext(), "urn:test:equal-source")
            {
            }

            /// <inheritdoc/>
            public override bool Equals(object? other)
            {
                return other is EqualSourceNodeManager;
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return 1;
            }
        }
    }
}
