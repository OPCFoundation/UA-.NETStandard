// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Configuration
{
    /// <summary>
    /// Tests how <see cref="KeyCredentialPushBinder"/> locates, materializes and binds the standard
    /// KeyCredentialConfiguration folder through the node registration services of its host.
    /// </summary>
    [TestFixture]
    [Category("ServerConfigurationService")]
    [NonParallelizable]
    [Parallelizable(ParallelScope.None)]
    public class KeyCredentialPushBinderTests
    {
        private ServerFixture<StandardServer> m_fixture;
        private StandardServer m_server;
        private DiagnosticsNodeManager m_serverNodeManager;
        private ServerConfigurationService m_serverConfiguration;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<StandardServer>(t => new ReferenceServer(t));
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
            m_serverNodeManager = (m_server.CurrentInstance.DiagnosticsNodeManager as DiagnosticsNodeManager)!;
            Assert.That(m_serverNodeManager, Is.Not.Null);
            m_serverConfiguration = m_serverNodeManager.ServerConfiguration!;
            Assert.That(m_serverConfiguration, Is.Not.Null);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_fixture != null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public void ConstructorRejectsNullHostAndEngine()
        {
            var host = new FakeHost(m_serverNodeManager.SystemContext, null);

            Assert.Throws<ArgumentNullException>(() =>
                _ = new KeyCredentialPushBinder(null!, m_serverConfiguration.PushConfiguration));
            Assert.Throws<ArgumentNullException>(() => _ = new KeyCredentialPushBinder(host, null!));
        }

        [Test]
        public async Task BindReplacesPassiveFolderWithTypedFolderAsync()
        {
            ServerSystemContext context = m_serverNodeManager.SystemContext;
            var parent = new FolderState(null)
            {
                NodeId = new NodeId("KeyCredentialBinderTestParent", 1),
                BrowseName = new QualifiedName("Parent", 1)
            };
            var passive = new BaseObjectState(parent)
            {
                NodeId = KeyCredentialPushSubject.StandardConfigurationFolderNodeId,
                BrowseName = new QualifiedName(BrowseNames.KeyCredentialConfiguration),
                DisplayName = new LocalizedText(BrowseNames.KeyCredentialConfiguration)
            };
            parent.AddChild(passive);
            var host = new FakeHost(context, passive);
            var binder = new KeyCredentialPushBinder(host, m_serverConfiguration.PushConfiguration);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);

            await binder.BindAsync(subject, CancellationToken.None).ConfigureAwait(false);

            Assert.That(host.Added, Has.Count.GreaterThanOrEqualTo(1));
            KeyCredentialConfigurationFolderState? folder =
                host.Added[0] as KeyCredentialConfigurationFolderState;
            Assert.That(folder, Is.Not.Null, "The passive node is replaced by a typed folder.");
            Assert.That(folder!.NodeId, Is.EqualTo(KeyCredentialPushSubject.StandardConfigurationFolderNodeId));
            Assert.That(
                parent.FindChild(context, passive.BrowseName),
                Is.SameAs(folder),
                "The parent references the typed folder instead of the passive node.");
            Assert.That(folder.CreateCredential, Is.Not.Null, "The subject is bound to the typed folder.");
        }

        [Test]
        public async Task BindRejectsNodeThatIsNotAnObjectAsync()
        {
            var variable = new BaseDataVariableState(null)
            {
                NodeId = KeyCredentialPushSubject.StandardConfigurationFolderNodeId,
                BrowseName = new QualifiedName(BrowseNames.KeyCredentialConfiguration)
            };
            var host = new FakeHost(m_serverNodeManager.SystemContext, variable);
            var binder = new KeyCredentialPushBinder(host, m_serverConfiguration.PushConfiguration);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await binder.BindAsync(subject, CancellationToken.None).ConfigureAwait(false));

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(host.Added, Is.Empty);
        }

        [Test]
        public async Task BindFindsFolderInAddressSpaceWhenHostDoesNotOwnItAsync()
        {
            var host = new FakeHost(m_serverNodeManager.SystemContext, null);
            var binder = new KeyCredentialPushBinder(host, m_serverConfiguration.PushConfiguration);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);

            await binder.BindAsync(subject, CancellationToken.None).ConfigureAwait(false);

            NodeState node = (await m_server.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(
                    KeyCredentialPushSubject.StandardConfigurationFolderNodeId,
                    CancellationToken.None)
                .ConfigureAwait(false))!;
            Assert.That(node, Is.TypeOf<KeyCredentialConfigurationFolderState>());
            Assert.That(
                host.Added,
                Has.None.SameAs(node),
                "A typed folder found in the address space is bound in place, not registered again.");
        }

        private sealed class FakeHost : IKeyCredentialPushHost
        {
            public FakeHost(ServerSystemContext context, NodeState? folder)
            {
                SystemContext = context;
                m_folder = folder;
            }

            public ServerSystemContext SystemContext { get; }

            public List<NodeState> Added { get; } = [];

            public NodeState? FindPredefinedNode(NodeId nodeId)
            {
                return m_folder != null && m_folder.NodeId == nodeId ? m_folder : null;
            }

            public ValueTask AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken)
            {
                Added.Add(node);
                return default;
            }

            public ValueTask DeleteNodeAsync(NodeState node, CancellationToken cancellationToken)
            {
                Added.Remove(node);
                return default;
            }

            private readonly NodeState? m_folder;
        }
    }
}
