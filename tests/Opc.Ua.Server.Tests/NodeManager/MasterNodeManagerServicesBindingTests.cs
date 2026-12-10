// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The stack master node manager binds its internal capabilities to its server, and only the
    /// server's bound master node manager serves them; a custom <see cref="IMasterNodeManager"/>
    /// gets none, so callers take their public-interface fallback.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable]
    public sealed class MasterNodeManagerServicesBindingTests
    {
        private Mock<IServerInternal> m_server = null!;

        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var namespaceUris = new NamespaceTable();
            namespaceUris.Append(Ua.Namespaces.OpcUa);
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateServerNodeManager())
                .Returns(new Mock<IServerNodeManager>().Object);
            m_server = new Mock<IServerInternal>();
            m_server.Setup(s => s.Telemetry).Returns(telemetry);
            m_server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            m_server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            m_server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(m_server.Object));
            m_server.SetupGet(s => s.MainNodeManagerFactory).Returns(factory.Object);
        }

        [Test]
        public void BoundMasterServesItsCapabilitiesWhenTheServerRegistryExistedFirst()
        {
            // A registry created before the master (by an early monitored item or node manager)
            // is adopted by the master, which must still bind its capabilities to it.
            NodeManagerGenerationRegistry early = NodeManagerGenerationRegistry.Of(m_server.Object);
            using MasterNodeManager master = CreateMaster();
            m_server.SetupGet(s => s.NodeManager).Returns(master);

            Assert.Multiple(() =>
            {
                Assert.That(master.Generations, Is.SameAs(early));
                Assert.That(m_server.Object.TryGetMasterServices(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetManagedNodeHost(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetRootNotifierHost(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetHistoryContinuationAdmission(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetSourceGenerationRouting(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetPooledReadHost(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetSessionActivationHost(), Is.SameAs(master));
                Assert.That(m_server.Object.TryGetNodeMaterializationQuery(), Is.SameAs(master));
                Assert.That(NodeManagerMetrics.Of(m_server.Object), Is.Not.Null);
            });
        }

        [Test]
        public void CustomMasterGetsNoCapabilitiesEvenWhenAStackMasterBoundTheServer()
        {
            using MasterNodeManager master = CreateMaster();
            m_server.SetupGet(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);

            Assert.Multiple(() =>
            {
                Assert.That(m_server.Object.TryGetMasterServices(), Is.Null);
                Assert.That(m_server.Object.TryGetManagedNodeHost(), Is.Null);
                Assert.That(m_server.Object.TryGetRootNotifierHost(), Is.Null);
                Assert.That(m_server.Object.TryGetHistoryContinuationAdmission(), Is.Null);
                Assert.That(m_server.Object.TryGetSourceGenerationRouting(), Is.Null);
                Assert.That(m_server.Object.TryGetPooledReadHost(), Is.Null);
                Assert.That(m_server.Object.TryGetSessionActivationHost(), Is.Null);
                Assert.That(m_server.Object.TryGetNodeMaterializationQuery(), Is.Null);
                Assert.That(NodeManagerMetrics.Of(m_server.Object), Is.Null);
            });
        }

        [Test]
        public void ServerWithoutANodeManagerGetsNoCapabilities()
        {
            using MasterNodeManager master = CreateMaster();
            m_server.SetupGet(s => s.NodeManager).Returns((IMasterNodeManager)null!);

            Assert.That(m_server.Object.TryGetMasterServices(), Is.Null);
        }

        [Test]
        public void ServerWhoseMasterNeverBoundGetsNoCapabilities()
        {
            m_server.SetupGet(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);

            Assert.That(m_server.Object.TryGetMasterServices(), Is.Null);
        }

        private MasterNodeManager CreateMaster()
        {
            return new MasterNodeManager(
                m_server.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                Array.Empty<IAsyncNodeManager>());
        }
    }
}
