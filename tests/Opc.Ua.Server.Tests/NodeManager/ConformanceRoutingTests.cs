// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Exercises conformance publication against routing images without starting a server.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Parallelizable(ParallelScope.All)]
    public sealed class ConformanceRoutingTests
    {
        /// <summary>
        /// Hidden managers are not read or advertised until they become visible.
        /// </summary>
        [Test]
        public async Task PublicationReadsOnlyVisibleManagersAsync()
        {
            var routing = new NodeManagerRoutingTable();
            var visible = new Mock<IAsyncNodeManager>();
            Mock<IConformanceContributor> visibleContributor = visible.As<IConformanceContributor>();
            visibleContributor.SetupGet(value => value.ConformanceUnits).Returns([new("Visible Unit")]);
            visibleContributor.SetupGet(value => value.ServerProfiles).Returns(["urn:profile:visible"]);
            var hidden = new Mock<IAsyncNodeManager>();
            Mock<IConformanceContributor> hiddenContributor = hidden.As<IConformanceContributor>();
            int hiddenUnitReads = 0;
            int hiddenProfileReads = 0;
            hiddenContributor.SetupGet(value => value.ConformanceUnits).Returns(() =>
            {
                hiddenUnitReads++;
                return [new QualifiedName("Hidden Unit")];
            });
            hiddenContributor.SetupGet(value => value.ServerProfiles).Returns(() =>
            {
                hiddenProfileReads++;
                return ["urn:profile:hidden"];
            });
            routing.Add(visible.Object, [1]);
            routing.Add(hidden.Object, [2], visible: false);
            Assert.That(routing.Revision.GetGeneration(hidden.Object).Gate.State,
                Is.EqualTo(NodeManagerGenerationState.Prepared));

            var capabilities = new Mock<IServerCapabilitiesRegistry>();
            ArrayOf<string> publishedProfiles = default;
            capabilities.Setup(value => value.PublishConformanceUnitsAsync(
                    It.IsAny<ArrayOf<QualifiedName>>(), It.IsAny<ArrayOf<string>>(), It.IsAny<CancellationToken>()))
                .Callback<ArrayOf<QualifiedName>, ArrayOf<string>, CancellationToken>(
                    (_, profiles, _) => publishedProfiles = profiles)
                .Returns(default(ValueTask));
            Mock<IServerInternal> server = CreateServer(routing, capabilities.Object);
            using var catalog = new ConformanceUnitsManager(server.Object);

            await catalog.PublishAsync().ConfigureAwait(false);
            Assert.That(catalog.IsSupported(new QualifiedName("Visible Unit")), Is.True);
            Assert.That(catalog.IsSupported(new QualifiedName("Hidden Unit")), Is.False);
            Assert.That(publishedProfiles.ToArray(), Is.EqualTo(s_visibleProfiles));
            Assert.That(hiddenUnitReads, Is.Zero);
            Assert.That(hiddenProfileReads, Is.Zero);

            routing.SetVisible(hidden.Object, visible: true);
            await catalog.PublishAsync().ConfigureAwait(false);
            Assert.That(catalog.IsSupported(new QualifiedName("Hidden Unit")), Is.True);
            Assert.That(publishedProfiles.ToArray(),
                Is.EqualTo(s_visibleAndHiddenProfiles));
            Assert.That(hiddenUnitReads, Is.EqualTo(1));
            Assert.That(hiddenProfileReads, Is.EqualTo(1));

            routing.SetVisible(hidden.Object, visible: false);
            await catalog.PublishAsync().ConfigureAwait(false);
            Assert.That(catalog.IsSupported(new QualifiedName("Hidden Unit")), Is.False);
            Assert.That(publishedProfiles.ToArray(), Is.EqualTo(s_visibleProfiles));
            Assert.That(hiddenUnitReads, Is.EqualTo(1));
            Assert.That(hiddenProfileReads, Is.EqualTo(1));
        }

        /// <summary>
        /// Creates a server whose batch host exposes the supplied routing table.
        /// </summary>
        /// <summary>
        /// A host binding left on the server node manager slot by an earlier master is ignored: the catalog reads the
        /// server's current master instead of the stale host's routing image.
        /// </summary>
        [Test]
        public async Task PublicationIgnoresHostThatIsNoLongerTheServerMasterAsync()
        {
            var staleRouting = new NodeManagerRoutingTable();
            var staleManager = new Mock<IAsyncNodeManager>();
            Mock<IConformanceContributor> staleContributor = staleManager.As<IConformanceContributor>();
            staleContributor.SetupGet(value => value.ConformanceUnits).Returns([new("Stale Unit")]);
            staleContributor.SetupGet(value => value.ServerProfiles).Returns([]);
            staleRouting.Add(staleManager.Object, [1]);

            var currentManager = new Mock<IAsyncNodeManager>();
            Mock<IConformanceContributor> currentContributor = currentManager.As<IConformanceContributor>();
            currentContributor.SetupGet(value => value.ConformanceUnits).Returns([new("Current Unit")]);
            currentContributor.SetupGet(value => value.ServerProfiles).Returns([]);

            var capabilities = new Mock<IServerCapabilitiesRegistry>();
            capabilities.Setup(value => value.PublishConformanceUnitsAsync(
                    It.IsAny<ArrayOf<QualifiedName>>(), It.IsAny<ArrayOf<string>>(), It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            // The earlier master bound the server node manager slot and was then replaced.
            Mock<IServerInternal> server = CreateServer(staleRouting, capabilities.Object);
            var current = new Mock<IMasterNodeManager>();
            current.SetupGet(value => value.AsyncNodeManagers).Returns([currentManager.Object]);
            server.SetupGet(value => value.NodeManager).Returns(current.Object);
            using var catalog = new ConformanceUnitsManager(server.Object);

            await catalog.PublishAsync().ConfigureAwait(false);
            Assert.That(catalog.IsSupported(new QualifiedName("Current Unit")), Is.True);
            Assert.That(catalog.IsSupported(new QualifiedName("Stale Unit")), Is.False);
        }

        private static Mock<IServerInternal> CreateServer(
            NodeManagerRoutingTable routing,
            IServerCapabilitiesRegistry capabilities)
        {
            var serverNodeManager = new Mock<IServerNodeManager>();
            serverNodeManager.SetupGet(value => value.Capabilities).Returns(capabilities);
            var master = new Mock<IMasterNodeManager>();
            Mock<IDynamicNodeManagerHost> host = master.As<IDynamicNodeManagerHost>();
            master.As<IDynamicNodeManagerBatchHost>()
                .SetupGet(value => value.RoutingRevision).Returns(() => routing.Revision);
            // The catalog reaches the host through the server NodeManager's slot, as the master binds it.
            routing.Generations.GetOrCreate(serverNodeManager.Object).Slot.BindHost(host.Object);
            var server = new Mock<IServerInternal>();
            server.SetupGet(value => value.NodeManager).Returns(master.Object);
            server.SetupGet(value => value.ServerNodeManager).Returns(serverNodeManager.Object);
            server.SetupGet(value => value.Capabilities).Returns(capabilities);
            NodeManagerGenerationRegistry.Bind(server.Object, routing.Generations);
            return server;
        }

        /// <summary>The profile exposed by the visible routed contributor.</summary>
        private static readonly string[] s_visibleProfiles = ["urn:profile:visible"];

        /// <summary>The profiles exposed while both routed contributors are visible.</summary>
        private static readonly string[] s_visibleAndHiddenProfiles = ["urn:profile:visible", "urn:profile:hidden"];
    }
}
