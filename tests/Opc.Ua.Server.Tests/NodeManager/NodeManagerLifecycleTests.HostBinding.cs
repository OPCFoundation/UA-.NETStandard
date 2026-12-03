// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.NodeManager
{
    public sealed partial class NodeManagerLifecycleTests
    {
        /// <summary>
        /// The master binds itself to every slot it registers or prepares, so hosted NodeManagers reach the
        /// host through their own slot instead of type-testing the server's master NodeManager.
        /// </summary>
        [Test]
        public async Task HostBindsInitialAndPreparedSlotsExplicitlyAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            IMasterNodeManager master = m_server.CurrentInstance.NodeManager;
            var host = (IDynamicNodeManagerHost)master;

            // The server NodeManager is the single system manager.
            Assert.That(host.SystemSlots.Count, Is.EqualTo(1));
            foreach (NodeManagerSlot system in host.SystemSlots)
            {
                Assert.That(system.Host, Is.SameAs(host));
            }

            LifecycleResult added = await lifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateTrackingNodeManagementFactory(kFirstRegistrationValue, _ => { }))],
                timeout.Token).ConfigureAwait(false);
            NodeManagerRegistration registration = RequireRegistration(added.Registrations[0]);
            try
            {
                Assert.That(registration.Slot.Host, Is.SameAs(host));
                Assert.That(
                    ((MasterNodeManager)master).Generations.GetHost(
                        registration.NodeManager, out NodeManagerGeneration? generation),
                    Is.SameAs(host));
                Assert.That(generation!.Slot, Is.SameAs(registration.Slot));
            }
            finally
            {
                LifecycleResult removed = await lifecycle.ApplyAsync(
                    [LifecycleChange.Remove(registration.Slot)], timeout.Token).ConfigureAwait(false);
                await removed.Retired.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Server-level services such as the conformance catalog reach the host through the server
        /// NodeManager's slot, and monitored nodes through their cached generation token; both must name
        /// the same host as the server's master NodeManager.
        /// </summary>
        [Test]
        public void ServerNodeManagerSlotAndGenerationTokenNameServerHost()
        {
            IMasterNodeManager master = m_server.CurrentInstance.NodeManager;
            IServerNodeManager serverNodeManager = m_server.CurrentInstance.ServerNodeManager;

            Assert.That(
                ((MasterNodeManager)master).Generations.GetHost(serverNodeManager, out NodeManagerGeneration? generation),
                Is.SameAs(master));
            Assert.That(generation, Is.Not.Null);
            Assert.That(generation!.Reference.Host, Is.SameAs(master));
        }

        /// <summary>
        /// A completed stop releases the server's host binding, so a stopped server does not keep its old
        /// master NodeManager and server internals alive.
        /// </summary>
        [Test]
        public async Task StopReleasesNodeManagerHostAsync()
        {
            var fixture = new ServerFixture<StandardServer>(t => new ReferenceServer(t));
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            var lifecycleHost = (INodeManagerLifecycleHost)server;
            try
            {
                Assert.That(lifecycleHost.CurrentNodeManagerHost, Is.Not.Null);
                Assert.That(lifecycleHost.CurrentNodeManagerHost, Is.SameAs(server.CurrentInstance.NodeManager));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }

            Assert.That(lifecycleHost.CurrentNodeManagerHost, Is.Null);
        }

        /// <summary>
        /// A NodeManager whose slot no host bound gets no host, even when the server's master is a host.
        /// </summary>
        [Test]
        public void UnboundManagerHasNoHost()
        {
            var manager = new Mock<IAsyncNodeManager>();
            var registry = new NodeManagerGenerationRegistry();
            Assert.That(registry.GetHost(manager.Object, out NodeManagerGeneration? none), Is.Null);
            Assert.That(none, Is.Null);

            NodeManagerGeneration addition = registry.CreateAddition(manager.Object);
            NodeManagerSlot slot = addition.Slot;
            Assert.That(slot.Host, Is.Null);
            Assert.That(addition.Reference.Host, Is.Null);
            Assert.That(registry.GetHost(manager.Object, out _), Is.Null);
            Assert.That(() => slot.BindHost(null!), Throws.ArgumentNullException);
        }
    }
}
