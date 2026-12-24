// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if XREGISTRY_CLOUD436_REGISTRATION
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.XRegistry.Client;
using Opc.Ua.XRegistry.Server;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Restarts a hosted Proxy owner over its reopened journal against the real signed loopback Registry.
    /// The owner restores the durably admitted Group from the selected checkpoint under fixture-only grants;
    /// the fixture never creates the Group after restart.
    /// </summary>
    public sealed partial class XRegistryClientFederationLiveTests
    {
        /// <summary>
        /// After restart, the owner restores the admitted Group from the selected checkpoint while the selected
        /// durable Proxy binding stays hidden until re-verified and authorized; a refused re-verification
        /// publishes and places nothing, and a successful restore publishes no revision. Without a current
        /// Group grant, neither the Group nor its Proxy is projected.
        /// </summary>
        [Test]
        [Property("Spec", "xregistry/spec.md:1242, xregistry/spec.md:1244")]
        public async Task HostedProxyRestartReexposesSelectedBindingOnlyAfterReverificationAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();
                CancellationToken ct = context.Token;
                string proxyRoot = Path.Combine(context.Root, "proxy");
                string journal = Path.Combine(context.Root, "proxy-journal");

                using (FileXRegistryStateStore store = FederationAdmissionTestRegistry.OpenJournal(journal))
                {
                    var first = new RestartFactory(store, initializeStore: true, async (owner, token) =>
                    {
                        await context.Client.VerifyLogicalResourceAsync(target, context.EndpointUrl, token)
                            .ConfigureAwait(false);
                        owner.Context.ServerUris.GetIndexOrAppend(target.ServerUri);
                        XRegistryProxyAdmissionResult admitted = await owner.AdmitFederationProxyAsync(
                            new XRegistryProxyAdmissionRequest(
                                target, context.EndpointUrl, "federated", kProxyId, "avro"), token)
                            .ConfigureAwait(false);
                        Assert.That(admitted.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                    });
                    await WithHostedOwnerAsync(context, proxyRoot, first, async session =>
                    {
                        NodeId proxy = await BrowseProxyAsync(session, ct).ConfigureAwait(false);
                        await AssertLogicalProxyAsync(session, proxy, target, ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    Assert.That(await SelectedRevisionAsync(store, ct).ConfigureAwait(false), Is.EqualTo(3UL));
                }

                XRegistryProxyBinding? binding = null;
                using (FileXRegistryStateStore reopened = FederationAdmissionTestRegistry.OpenJournal(journal))
                {
                    var second = new RestartFactory(reopened, initializeStore: false, onReady: null);
                    await WithHostedOwnerAsync(context, proxyRoot, second, async session =>
                    {
                        FederationAdmissionTestRegistry owner = second.Owner!;
                        Assert.That(owner.GroupRestores, Has.Count.EqualTo(1));
                        XRegistryGroupAdmissionResult group = owner.GroupRestores[0];
                        Assert.That(group.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                        Assert.That(group.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(3UL));
                        Assert.That(await BrowseGroupAsync(session, ct).ConfigureAwait(false),
                            Is.EqualTo(group.NodeId));
                        Assert.That(await SelectedRevisionAsync(reopened, ct).ConfigureAwait(false), Is.EqualTo(3UL));
                        Assert.That((await BrowseProxyAsync(session, ct).ConfigureAwait(false)).IsNull, Is.True,
                            "A durable binding must not be exposed before re-verification.");
                        ArrayOf<XRegistryProxyBinding> bindings = await owner.ReadFederationProxyBindingsAsync(ct)
                            .ConfigureAwait(false);
                        Assert.That(bindings.Count, Is.EqualTo(1));
                        binding = bindings[0];
                        Assert.That(binding.Proxy.Xid, Is.EqualTo(kProxyXid));
                        Assert.That(binding.EndpointUrl, Is.EqualTo(context.EndpointUrl));
                        Assert.That(binding.Target.ResourceNodeId, Is.EqualTo(target.ResourceNodeId));
                        Assert.That(binding.Target.ResourceXid, Is.EqualTo(target.ResourceXid));

                        context.Resource.Read!.UserExecutable = false;
                        XRegistryProxyAdmissionResult refused;
                        try
                        {
                            refused = await owner.RestoreFederationProxyAsync(binding, context.Client, ct)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            context.Resource.Read.UserExecutable = true;
                        }
                        Assert.That(refused.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.NotVerified));
                        Assert.That(refused.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
                        Assert.That(await SelectedRevisionAsync(reopened, ct).ConfigureAwait(false), Is.EqualTo(3UL));
                        Assert.That((await BrowseProxyAsync(session, ct).ConfigureAwait(false)).IsNull, Is.True);

                        XRegistryProxyAdmissionResult restored = await owner.RestoreFederationProxyAsync(
                            binding, context.Client, ct).ConfigureAwait(false);

                        Assert.That(restored.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                        Assert.That(restored.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(3UL));
                        Assert.That(await SelectedRevisionAsync(reopened, ct).ConfigureAwait(false), Is.EqualTo(3UL));
                        NodeId proxy = await BrowseProxyAsync(session, ct).ConfigureAwait(false);
                        Assert.That(proxy, Is.EqualTo(restored.NodeId));
                        // Restore appended the remote server URI after this session connected.
                        await session.FetchNamespaceTablesAsync(ct).ConfigureAwait(false);
                        await AssertLogicalProxyAsync(session, proxy, target, ct).ConfigureAwait(false);
                        ResourceTypeClient followed = await context.Client.FollowExternalReferenceAsync(
                            session, proxy, target, ct).ConfigureAwait(false);
                        Assert.That(followed.ObjectId, Is.EqualTo(context.Resource.NodeId));
                    }).ConfigureAwait(false);
                }

                using FileXRegistryStateStore withheld = FederationAdmissionTestRegistry.OpenJournal(journal);
                var third = new RestartFactory(
                    withheld, initializeStore: false, onReady: null, grantGroupRestore: false);
                await WithHostedOwnerAsync(context, proxyRoot, third, async session =>
                {
                    FederationAdmissionTestRegistry owner = third.Owner!;
                    Assert.That(owner.GroupRestores, Has.Count.EqualTo(1));
                    Assert.That(owner.GroupRestores[0].Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
                    Assert.That(owner.GroupRestores[0].StatusCode,
                        Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
                    Assert.That((await BrowseGroupAsync(session, ct).ConfigureAwait(false)).IsNull, Is.True);
                    XRegistryProxyAdmissionResult orphan = await owner.RestoreFederationProxyAsync(
                        binding!, context.Client, ct).ConfigureAwait(false);
                    Assert.That(orphan.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
                    Assert.That(orphan.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
                    Assert.That((await BrowseGroupAsync(session, ct).ConfigureAwait(false)).IsNull, Is.True);
                    Assert.That(await SelectedRevisionAsync(withheld, ct).ConfigureAwait(false), Is.EqualTo(3UL));
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private static async Task WithHostedOwnerAsync(
            RegistryContext context,
            string proxyRoot,
            RestartFactory factory,
            Func<ISession, Task> action)
        {
            var fixture = new ServerFixture<ProxyServer>(telemetry => new ProxyServer(telemetry, factory))
            {
                AutoAccept = true
            };
            ProxyServer? server = null;
            try
            {
                server = await fixture.StartAsync(proxyRoot).ConfigureAwait(false);
                await using var connection = new ClientFixture(context.Telemetry);
                await connection.LoadClientConfigurationAsync(proxyRoot, "XRegistryFederationRestartClient")
                    .ConfigureAwait(false);
                using ISession session = await connection.ConnectAsync(
                    new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{fixture.Port}"),
                    SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
                try
                {
                    await action(session).ConfigureAwait(false);
                }
                finally
                {
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                server?.Dispose();
            }
        }

        /// <summary>
        /// Browses Registry and groups to the federated Group; returns null when it is not placed.
        /// </summary>
        private static async Task<NodeId> BrowseGroupAsync(ISession session, CancellationToken ct)
        {
            ushort ns = (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var browser = new Browser(session, new BrowserOptions
            {
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IncludeSubtypes = false,
                NodeClassMask = (int)NodeClass.Object
            });
            NodeId node = NodeId.Null;
            foreach (ReferenceDescription child in await browser.BrowseAsync(
                new NodeId(XRegistryWellKnown.RegistryObject, ns), ct).ConfigureAwait(false))
            {
                if (child.BrowseName == new QualifiedName("groups", ns))
                {
                    node = ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
                }
            }
            Assert.That(node.IsNull, Is.False, "The native Group collection is missing.");
            foreach (ReferenceDescription child in await browser.BrowseAsync(node, ct).ConfigureAwait(false))
            {
                if (child.BrowseName == new QualifiedName("federated", ns))
                {
                    return ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
                }
            }
            return NodeId.Null;
        }

        /// <summary>
        /// Browses Registry, groups, federated and resources to the Proxy; returns null when it is not placed.
        /// </summary>
        private static async Task<NodeId> BrowseProxyAsync(ISession session, CancellationToken ct)
        {
            ushort ns = (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var browser = new Browser(session, new BrowserOptions
            {
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IncludeSubtypes = false,
                NodeClassMask = (int)NodeClass.Object
            });
            NodeId node = new(XRegistryWellKnown.RegistryObject, ns);
            foreach (string name in new[] { "groups", "federated", "resources" })
            {
                node = await ChildAsync(node, name).ConfigureAwait(false);
                Assert.That(node.IsNull, Is.False, $"The native '{name}' placement is missing.");
            }
            return await ChildAsync(node, kProxyId).ConfigureAwait(false);

            async Task<NodeId> ChildAsync(NodeId parent, string name)
            {
                ArrayOf<ReferenceDescription> children = await browser.BrowseAsync(parent, ct).ConfigureAwait(false);
                foreach (ReferenceDescription child in children)
                {
                    if (child.BrowseName == new QualifiedName(name, ns))
                    {
                        return ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
                    }
                }
                return NodeId.Null;
            }
        }

        /// <summary>
        /// Reads the logical Xid and ExternalReference and checks that no local Versions or VersionId exist.
        /// </summary>
        private static async Task AssertLogicalProxyAsync(
            ISession session, NodeId proxy, XRegistryFederationTarget target, CancellationToken ct)
        {
            Assert.That(proxy.IsNull, Is.False);
            var browser = new Browser(session, new BrowserOptions
            {
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true
            });
            ArrayOf<ReferenceDescription> members = await browser.BrowseAsync(proxy, ct).ConfigureAwait(false);
            NodeId xid = NodeId.Null;
            NodeId externalReference = NodeId.Null;
            foreach (ReferenceDescription member in members)
            {
                string name = member.BrowseName.Name ?? string.Empty;
                Assert.That(name, Is.Not.EqualTo("Versions").And.Not.EqualTo("VersionId"),
                    "A Proxy must not have local Versions.");
                if (name == "Xid")
                {
                    xid = ExpandedNodeId.ToNodeId(member.NodeId, session.NamespaceUris);
                }
                else if (name == "ExternalReference")
                {
                    externalReference = ExpandedNodeId.ToNodeId(member.NodeId, session.NamespaceUris);
                }
            }
            DataValue xidValue = await session.ReadValueAsync(xid, ct).ConfigureAwait(false);
            Assert.That(xidValue.WrappedValue.TryGetValue(out string value), Is.True);
            Assert.That(value, Is.EqualTo(kProxyXid));
            DataValue referenceValue = await session.ReadValueAsync(externalReference, ct).ConfigureAwait(false);
            Assert.That(referenceValue.WrappedValue.TryGetValue(out ExpandedNodeId remote), Is.True);
            Assert.That(remote.ServerIndex, Is.GreaterThan(0u));
            Assert.That(remote.WithServerIndex(0), Is.EqualTo(target.ResourceNodeId));
        }

        private static async Task<ulong> SelectedRevisionAsync(FileXRegistryStateStore store, CancellationToken ct)
        {
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(
                XRegistryEntityKey.CreateRegistry("urn:opcfoundation:xregistry"), ct).ConfigureAwait(false);
            return lease.Checkpoint.Revision.Number;
        }

        /// <summary>
        /// Creates one hosted Proxy owner incarnation over a caller-owned journal.
        /// </summary>
        private sealed class RestartFactory(
            FileXRegistryStateStore store,
            bool initializeStore,
            Func<FederationAdmissionTestRegistry, CancellationToken, ValueTask>? onReady,
            bool grantGroupRestore = true)
            : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [XRegistryWellKnown.XRegistryNamespaceUri];

            public FederationAdmissionTestRegistry? Owner { get; private set; }

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Owner = new FederationAdmissionTestRegistry(
                    server, configuration, "federated", store, initializeStore, grantGroupRestore, onReady);
                return new ValueTask<IAsyncNodeManager>(Owner);
            }
        }

        private const string kProxyId = "federated-resource";
        private const string kProxyXid = "/groups/federated/resources/federated-resource";
    }
}
#endif
