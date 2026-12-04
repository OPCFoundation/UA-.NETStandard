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
            using var live = new EqualSourceNodeManager(CreateManagerServer().Object);
            using var distinct = new EqualSourceNodeManager(CreateManagerServer().Object);
            var handle = new object();
            var nodeId = new NodeId(42);
            var master = new Mock<IMasterNodeManager>();
            master.Setup(value => value.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<(object?, IAsyncNodeManager?)>((handle, (IAsyncNodeManager)live)));
            var server = new Mock<IServerInternal>();
            server.SetupGet(value => value.NodeManager).Returns(master.Object);
            var image = new WotPreparedSourceImage();
            image.Exclude(excludeLiveOwner ? live : distinct);
            Assert.That(live, Is.EqualTo(distinct));

            (object? found, IAsyncNodeManager? owner) =
                await image.FindAsync(server.Object, nodeId, CancellationToken.None).ConfigureAwait(false);

            Assert.That(found, excludeLiveOwner ? Is.Null : Is.SameAs(handle));
            Assert.That(owner, excludeLiveOwner ? Is.Null : Is.SameAs(live));
        }

        /// <summary>
        /// Creates a minimal server that can host a node manager.
        /// </summary>
        private static Mock<IServerInternal> CreateManagerServer()
        {
            var namespaceUris = new NamespaceTable();
            var server = new Mock<IServerInternal>();
            server.Setup(value => value.NamespaceUris).Returns(namespaceUris);
            server.Setup(value => value.ServerUris).Returns(new StringTable());
            server.Setup(value => value.TypeTree).Returns(new TypeTable(namespaceUris));
            server.Setup(value => value.Factory).Returns(EncodeableFactory.Create());
            server.Setup(value => value.Telemetry).Returns(NUnitTelemetryContext.Create());
            server.Setup(value => value.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);
            server.Setup(value => value.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            return server;
        }

        /// <summary>
        /// Provides equal-valued sources backed by distinct manager instances.
        /// </summary>
        private sealed class EqualSourceNodeManager : AsyncCustomNodeManager
        {
            /// <summary>
            /// Creates an equal-valued source hosted by the server.
            /// </summary>
            public EqualSourceNodeManager(IServerInternal server)
                : base(server, "urn:wot:equal-source")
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
