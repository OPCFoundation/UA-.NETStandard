// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Guards the single owner of namespace 0: one server node manager serves the
    /// whole standard address space, hosts the typed server services, and no
    /// built-in manager serves namespaces nobody registered for.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("ServerNodeManager")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class ServerNodeManagerOwnershipTests
    {
        private ServerFixture<ReferenceServer> m_fixture = null!;
        private ReferenceServer m_server = null!;
        private RequestHeader m_requestHeader = null!;
        private SecureChannelContext m_secureChannelContext = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AllNodeManagers = true,
                AutoAccept = true
            };
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
            (m_requestHeader, m_secureChannelContext) = await m_server.CreateAndActivateSessionAsync(
                nameof(ServerNodeManagerOwnershipTests)).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_server.CloseSessionAsync(m_secureChannelContext, m_requestHeader, CancellationToken.None)
                .ConfigureAwait(false);
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Namespace 0 has exactly one owner, the server node manager, and it is the
        /// only server node manager registered.
        /// </summary>
        [Test]
        public void NamespaceZeroHasTheServerNodeManagerAsSingleOwner()
        {
            IServerInternal server = m_server.CurrentInstance;
            var master = (MasterNodeManager)server.NodeManager;

            Assert.That(master.NamespaceManagers.TryGetValue(0, out IReadOnlyList<IAsyncNodeManager>? owners), Is.True);
            Assert.That(owners, Has.Count.EqualTo(1));
            Assert.That(owners![0], Is.SameAs(server.ServerNodeManager));
            Assert.That(master.ServerNodeManager, Is.SameAs(server.ServerNodeManager));
            Assert.That(
                master.AsyncNodeManagers.ToList().OfType<IServerNodeManager>().Count(),
                Is.EqualTo(1));
        }

        /// <summary>
        /// The typed services the server exposes are the ones the server node manager hosts.
        /// </summary>
        [Test]
        public void TypedServicesAreHostedByTheServerNodeManager()
        {
            IServerInternal server = m_server.CurrentInstance;
            IServerNodeManager serverNodeManager = server.ServerNodeManager;

            Assert.That(server.Diagnostics, Is.SameAs(serverNodeManager.Diagnostics));
            Assert.That(server.Capabilities, Is.SameAs(serverNodeManager.Capabilities));
            Assert.That(server.ServerConfiguration, Is.Not.Null);
            Assert.That(server.ServerConfiguration, Is.SameAs(serverNodeManager.ServerConfiguration));
            Assert.That(server.NamespaceMetadata, Is.SameAs(serverNodeManager.NamespaceMetadata));
        }

        /// <summary>
        /// Server and ServerConfiguration are linked in both directions in the one
        /// namespace-0 address space.
        /// </summary>
        [Test]
        public async Task ServerAndServerConfigurationAreLinkedBothWaysAsync()
        {
            ArrayOf<ReferenceDescription> forward = await BrowseAsync(
                ObjectIds.Server, BrowseDirection.Forward).ConfigureAwait(false);
            Assert.That(
                forward.ToList().Select(r => r.NodeId),
                Has.Member(new ExpandedNodeId(ObjectIds.ServerConfiguration)));

            ArrayOf<ReferenceDescription> inverse = await BrowseAsync(
                ObjectIds.ServerConfiguration, BrowseDirection.Inverse).ConfigureAwait(false);
            Assert.That(
                inverse.ToList().Select(r => r.NodeId),
                Has.Member(new ExpandedNodeId(ObjectIds.Server)));
        }

        /// <summary>
        /// A namespace no node manager registered for is not served by any built-in
        /// fallback manager.
        /// </summary>
        [Test]
        public async Task UnregisteredNamespaceIsNotServedAsync()
        {
            IServerInternal server = m_server.CurrentInstance;
            var master = (MasterNodeManager)server.NodeManager;
            ushort unregistered = (ushort)(master.NamespaceManagers.Keys.Max() + 1);
            if (unregistered < server.NamespaceUris.Count)
            {
                unregistered = (ushort)server.NamespaceUris.Count;
            }

            m_requestHeader.Timestamp = DateTimeUtc.Now;
            ReadResponse response = await m_server.ReadAsync(
                m_secureChannelContext,
                m_requestHeader,
                0,
                TimestampsToReturn.Neither,
                [
                    new ReadValueId
                    {
                        NodeId = new NodeId(1u, unregistered),
                        AttributeId = Attributes.BrowseName
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        private async Task<ArrayOf<ReferenceDescription>> BrowseAsync(NodeId nodeId, BrowseDirection direction)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            BrowseResponse response = await m_server.BrowseAsync(
                m_secureChannelContext,
                m_requestHeader,
                null,
                0,
                [
                    new BrowseDescription
                    {
                        NodeId = nodeId,
                        BrowseDirection = direction,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ],
                RequestLifetime.None).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            return response.Results[0].References;
        }
    }
}
