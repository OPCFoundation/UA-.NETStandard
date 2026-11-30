// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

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
                    NodeManagerGenerationRegistry.GetHost(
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
        /// A NodeManager whose slot no host bound gets no host, even when the server's master is a host.
        /// </summary>
        [Test]
        public void UnboundManagerHasNoHost()
        {
            var manager = new Mock<IAsyncNodeManager>();
            Assert.That(NodeManagerGenerationRegistry.GetHost(manager.Object, out NodeManagerGeneration? none),
                Is.Null);
            Assert.That(none, Is.Null);

            NodeManagerSlot slot = NodeManagerGenerationRegistry.CreateAddition(manager.Object).Slot;
            Assert.That(slot.Host, Is.Null);
            Assert.That(NodeManagerGenerationRegistry.GetHost(manager.Object, out _), Is.Null);
            Assert.That(() => slot.BindHost(null!), Throws.ArgumentNullException);
        }
    }
}
