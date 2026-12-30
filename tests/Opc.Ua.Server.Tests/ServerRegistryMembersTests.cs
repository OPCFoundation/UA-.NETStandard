// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Moq;
using NUnit.Framework;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Tests.NodeManager;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies that the server components read the registries and the NodeId factory from
    /// <see cref="IServerInternal"/>. The mocked servers do not implement
    /// <see cref="INodeIdFactoryProvider"/>, <see cref="IHistorianRegistryProvider"/> or
    /// <see cref="IAliasNameStoreRegistryProvider"/>, so a probe would find nothing.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Parallelizable]
    public sealed class ServerRegistryMembersTests
    {
        [Test]
        public void StagingFacadeForwardsTheMembersOfTheServer()
        {
            var factory = new DefaultNodeIdFactory(NodeIdAssignmentMode.Guid, 1);
            Mock<IServerInternal> server = DeterministicServerMock.Create(out _);
            server.SetupGet(value => value.NodeIdFactory).Returns(factory);
            server.SetupGet(value => value.DetectNodeIdCollisions).Returns(true);

            using ChangePreparer.StagingServer facade = new ChangePreparer(server.Object).CreateServer();
            facade.Bind();

            Assert.Multiple(() =>
            {
                Assert.That(server.Object, Is.Not.InstanceOf<INodeIdFactoryProvider>());
                Assert.That(facade.NodeIdFactory, Is.SameAs(factory));
                Assert.That(facade.DetectNodeIdCollisions, Is.True);
                Assert.That(facade.AliasNameStoreRegistry, Is.SameAs(server.Object.AliasNameStoreRegistry));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HistorianIsResolvedFromTheRegistryOfTheServer(bool throughFacade)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out _);
            Assert.That(server.Object, Is.Not.InstanceOf<IHistorianRegistryProvider>());
            IHistorianProvider provider = new Mock<IHistorianProvider>().Object;
            var node = new BaseDataVariableState(null) { NodeId = new NodeId("Historized", 1) };
            server.Object.HistorianRegistry.RegisterForNode(node.NodeId, provider);
            using ChangePreparer.StagingServer facade = new ChangePreparer(server.Object).CreateServer();

            Assert.That(
                HistorianDispatcher.ResolveProvider(throughFacade ? facade : server.Object, node, null),
                Is.SameAs(provider));
        }
    }
}
