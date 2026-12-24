// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry.Client;
using Opc.Ua.XRegistry.Server;
using Quickstarts.ReferenceServer;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Verifies the native federation client against a real secured loopback session that is bound to a
    /// real registry node manager, using only public APIs.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    [Category("Integration")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed partial class XRegistryClientFederationLiveTests
    {
        /// <summary>
        /// Verifies that the trusted application/registry-root target verifies against the real Resource.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceAcceptsTheTrustedResourceAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await context.Client.VerifyLogicalResourceAsync(
                    target, context.EndpointUrl, context.Token).ConfigureAwait(false);

                Assert.That(context.Session.Connected, Is.True, "Verification must not close the owner session.");
            }).ConfigureAwait(false);
        }

#if XREGISTRY_CLOUD436_REGISTRATION
        /// <summary>
        /// A matching Resource and Xid do not authorize a contradictory collection declaration.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task VerifyLogicalResourceRejectsAContradictoryCollectionNameAsync(bool groupCollection)
        {
            await WithRegistryAsync(async context =>
            {
                var resources = (ResourceCollectionState)context.Resource.Parent!;
                var group = (GroupState)resources.Parent!;
                var groups = (GroupCollectionState)group.Parent!;
                if (groupCollection)
                {
                    groups.CollectionName!.Value = "differentgroups";
                }
                else
                {
                    resources.CollectionName!.Value = "differentresources";
                }

                await AssertStatusAsync(context.Client.VerifyLogicalResourceAsync(
                        context.CreateTarget(), context.EndpointUrl, context.Token).AsTask(),
                    StatusCodes.BadSecurityChecksFailed, "collection ownership").ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Collection BrowseNames are discovery labels, not the pinned model keys.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceAcceptsDistinctCollectionBrowseNamesAsync()
        {
            await WithRegistryAsync(async context =>
            {
                var resources = (ResourceCollectionState)context.Resource.Parent!;
                var group = (GroupState)resources.Parent!;
                var groups = (GroupCollectionState)group.Parent!;
                resources.BrowseName = new QualifiedName("Published Documents", resources.BrowseName.NamespaceIndex);
                groups.BrowseName = new QualifiedName("Published Groups", groups.BrowseName.NamespaceIndex);

                await context.Client.VerifyLogicalResourceAsync(context.CreateTarget(), context.EndpointUrl,
                    context.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
#endif

        /// <summary>
        /// Verifies that a different trusted application URI is rejected as a security failure.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsADifferentTrustedApplicationAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget(serverUri: "urn:other:application");

                await AssertStatusAsync(
                    context.Client.VerifyLogicalResourceAsync(
                        target, context.EndpointUrl, context.Token).AsTask(),
                    StatusCodes.BadSecurityChecksFailed).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that an endpoint different from the authorized Session endpoint is rejected.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsADifferentEndpointAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await AssertStatusAsync(
                    context.Client.VerifyLogicalResourceAsync(
                        target, "opc.tcp://localhost:1/other", context.Token).AsTask(),
                    StatusCodes.BadSecurityChecksFailed).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a different pinned registry root identity is rejected.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsADifferentRegistryRootAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget(registryIdentifier: 1234u);

                await AssertStatusAsync(
                    context.Client.VerifyLogicalResourceAsync(
                        target, context.EndpointUrl, context.Token).AsTask(),
                    StatusCodes.BadSecurityChecksFailed).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a logical Xid that differs from the real Resource is rejected.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsADifferentLogicalXidAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget(xid: "/groups/schemas/resources/other");

                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await context.Client.VerifyLogicalResourceAsync(
                        target, context.EndpointUrl, context.Token).ConfigureAwait(false));
                await Task.CompletedTask.ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a Resource NodeId that is not the real Resource is rejected.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsAnUnknownResourceNodeAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget(resourceIdentifier: "unknown-resource");

                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await context.Client.VerifyLogicalResourceAsync(
                        target, context.EndpointUrl, context.Token).ConfigureAwait(false));
                await Task.CompletedTask.ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a closed owner Session cannot authorize a verification.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsAClosedSessionAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();
                string endpointUrl = context.EndpointUrl;
                await context.Session.CloseAsync(CancellationToken.None).ConfigureAwait(false);

                await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await context.Client.VerifyLogicalResourceAsync(
                        target, endpointUrl, context.Token).ConfigureAwait(false));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that an admitted native Proxy is followed to the logical Resource over a secured Session.
        /// </summary>
        [Test]
        public async Task FollowExternalReferenceReturnsTheVerifiedLogicalResourceAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await WithProxyAsync(context, target, async (proxySession, proxyNodeId) =>
                {
                    ResourceTypeClient followed = await context.Client.FollowExternalReferenceAsync(
                        proxySession, proxyNodeId, target, context.Token).ConfigureAwait(false);

                    Assert.That(followed, Is.Not.Null);
                    Assert.That(followed.ObjectId, Is.EqualTo(context.Resource.NodeId));
                    Assert.That(context.Session.Connected, Is.True);
                    Assert.That(proxySession.Connected, Is.True);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a different trusted application is not followed even when the proxy metadata matches.
        /// </summary>
        [Test]
        public async Task FollowExternalReferenceRejectsADifferentTrustedApplicationAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await WithProxyAsync(context, target, async (proxySession, proxyNodeId) =>
                {
                    XRegistryFederationTarget other = context.CreateTarget(serverUri: "urn:other:application");
                    await AssertStatusAsync(
                        context.Client.FollowExternalReferenceAsync(
                            proxySession, proxyNodeId, other, context.Token).AsTask(),
                        StatusCodes.BadSecurityChecksFailed).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a different trusted registry root origin is not followed.
        /// </summary>
        [Test]
        public async Task FollowExternalReferenceRejectsADifferentRegistryRootAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await WithProxyAsync(context, target, async (proxySession, proxyNodeId) =>
                {
                    XRegistryFederationTarget other = context.CreateTarget(registryIdentifier: 1234u);
                    await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await context.Client.FollowExternalReferenceAsync(
                            proxySession, proxyNodeId, other, context.Token).ConfigureAwait(false));
                    await Task.CompletedTask.ConfigureAwait(false);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a different trusted logical Resource is not followed.
        /// </summary>
        [Test]
        public async Task FollowExternalReferenceRejectsADifferentLogicalResourceAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await WithProxyAsync(context, target, async (proxySession, proxyNodeId) =>
                {
                    XRegistryFederationTarget other = context.CreateTarget(resourceIdentifier: "unknown-resource");
                    await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await context.Client.FollowExternalReferenceAsync(
                            proxySession, proxyNodeId, other, context.Token).ConfigureAwait(false));
                    await Task.CompletedTask.ConfigureAwait(false);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a different trusted Xid is not followed.
        /// </summary>
        [Test]
        public async Task FollowExternalReferenceRejectsADifferentLogicalXidAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await WithProxyAsync(context, target, async (proxySession, proxyNodeId) =>
                {
                    XRegistryFederationTarget other = context.CreateTarget(xid: "/groups/schemas/resources/other");
                    await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await context.Client.FollowExternalReferenceAsync(
                            proxySession, proxyNodeId, other, context.Token).ConfigureAwait(false));
                    await Task.CompletedTask.ConfigureAwait(false);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a non-proxy Object is not followed.
        /// </summary>
        [Test]
        public async Task FollowExternalReferenceRejectsANonProxyNodeAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();

                await WithProxyAsync(context, target, async (proxySession, _) =>
                {
                    await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await context.Client.FollowExternalReferenceAsync(
                            proxySession, Ua.ObjectIds.Server, target, context.Token).ConfigureAwait(false));
                    await Task.CompletedTask.ConfigureAwait(false);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a logical Resource whose Open method is not executable is rejected.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsANonExecutableOpenMethodAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();
                context.Resource.Open!.Executable = false;

                await AssertStatusAsync(
                    context.Client.VerifyLogicalResourceAsync(
                        target, context.EndpointUrl, context.Token).AsTask(),
                    StatusCodes.BadNotSupported,
                    "does not support the required FileType reads").ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that a logical Resource whose Read method is not user executable is rejected.
        /// </summary>
        [Test]
        public async Task VerifyLogicalResourceRejectsANonUserExecutableReadMethodAsync()
        {
            await WithRegistryAsync(async context =>
            {
                XRegistryFederationTarget target = context.CreateTarget();
                context.Resource.Read!.UserExecutable = false;

                await AssertStatusAsync(
                    context.Client.VerifyLogicalResourceAsync(
                        target, context.EndpointUrl, context.Token).AsTask(),
                    StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private static async Task WithProxyAsync(
            RegistryContext context,
            XRegistryFederationTarget target,
            Func<ISession, NodeId, Task> action)
        {
            string proxyRoot = Path.Combine(context.Root, "proxy");
            var factory = new FederationNodeManagerFactory(new XRegistryServerOptions
            {
                PublishFederationProxy = true,
                RemoteEndpointUrl = context.EndpointUrl,
                FederationTarget = target,
                FederationProvider = context.Client
            });
            var fixture = new ServerFixture<ProxyServer>(telemetry => new ProxyServer(telemetry, factory))
            {
                AutoAccept = true
            };
            ProxyServer? server = null;
            try
            {
                server = await fixture.StartAsync(proxyRoot).ConfigureAwait(false);
                await using var connection = new ClientFixture(context.Telemetry);
                await connection.LoadClientConfigurationAsync(proxyRoot, "XRegistryFederationProxyClient")
                    .ConfigureAwait(false);
                using ISession session = await connection.ConnectAsync(
                    new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{fixture.Port}"),
                    SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
                try
                {
#if XREGISTRY_CLOUD436_REGISTRATION
                    Assert.That(factory.ProxyId.IsNull, Is.False);
                    await action(session, factory.ProxyId).ConfigureAwait(false);
#else
                    ushort ns = (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
                    await action(session, new NodeId(XRegistryWellKnown.FederationProxyObject, ns)).ConfigureAwait(false);
#endif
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

        private static async Task AssertStatusAsync(Task action, StatusCode expected, string? detail = null)
        {
            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await action.ConfigureAwait(false));
            Assert.That(ex!.StatusCode, Is.EqualTo(expected.Code));
            if (detail is not null)
            {
                Assert.That(ex.Message, Does.Contain(detail));
            }
            await Task.CompletedTask.ConfigureAwait(false);
        }

        private static async Task WithRegistryAsync(Func<RegistryContext, Task> action)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string root = Path.Combine(Path.GetTempPath(), "xrf-" + Guid.NewGuid().ToString("N")[..8]);
            var factory = new RegistryNodeManagerFactory("schemas", "doc");
            var fixture = new ServerFixture<RegistryServer>(context => new RegistryServer(context, factory))
            {
                AutoAccept = true
            };
            RegistryServer? server = null;
            try
            {
                server = await fixture.StartAsync(root).ConfigureAwait(false);
                ResourceState resource = factory.Manager!.LogicalResource!;
                NodeId resourceNodeId = resource.NodeId;
                const string resourceXid = "/groups/schemas/resources/doc";

                await using var connection = new ClientFixture(telemetry);
                await connection.LoadClientConfigurationAsync(root, "XRegistryFederationClient")
                    .ConfigureAwait(false);
                using ISession session = await connection.ConnectAsync(
                    new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{fixture.Port}"),
                    SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
                try
                {
                    var client = new GenericXRegistryClient(session, telemetry);
#if XREGISTRY_CLOUD436_REGISTRATION
                    await AssertRemoteCollectionsAsync(session, client.RegistryNodeId, resourceNodeId, timeout.Token)
                        .ConfigureAwait(false);
#endif
                    await action(new RegistryContext(
                        client, session, resourceNodeId, resourceXid, resource, root, telemetry, timeout.Token))
                        .ConfigureAwait(false);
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
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }

#if XREGISTRY_CLOUD436_REGISTRATION
        private static async Task AssertRemoteCollectionsAsync(
            ISession session, NodeId registryId, NodeId resourceId, CancellationToken ct)
        {
            ushort ns = (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var browser = new Opc.Ua.Client.Browser(session, new Opc.Ua.Client.BrowserOptions
            {
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IncludeSubtypes = false,
                NodeClassMask = (int)NodeClass.Object
            });
            NodeId groups = await RequireNamedChildAsync(registryId, "groups").ConfigureAwait(false);
            NodeId group = await RequireNamedChildAsync(groups, "schemas").ConfigureAwait(false);
            NodeId resources = await RequireNamedChildAsync(group, "resources").ConfigureAwait(false);
            Assert.That(await RequireNamedChildAsync(resources, "doc").ConfigureAwait(false), Is.EqualTo(resourceId));

            async Task<NodeId> RequireNamedChildAsync(NodeId parent, string name)
            {
                ArrayOf<ReferenceDescription> children = await browser.BrowseAsync(parent, ct).ConfigureAwait(false);
                Assert.That(children.Count, Is.EqualTo(1));
                Assert.That(children[0].BrowseName, Is.EqualTo(new QualifiedName(name, ns)));
                return ExpandedNodeId.ToNodeId(children[0].NodeId, session.NamespaceUris);
            }
        }
#endif

        private sealed class RegistryContext
        {
            public RegistryContext(
                GenericXRegistryClient client,
                ISession session,
                NodeId resourceNodeId,
                string resourceXid,
                ResourceState resource,
                string root,
                ITelemetryContext telemetry,
                CancellationToken token)
            {
                Resource = resource;
                Root = root;
                Telemetry = telemetry;
                Client = client;
                Session = session;
                Token = token;
                m_resourceNodeId = resourceNodeId;
                m_resourceXid = resourceXid;
            }

            public GenericXRegistryClient Client { get; }

            public ResourceState Resource { get; }

            public string Root { get; }

            public ITelemetryContext Telemetry { get; }

            public ISession Session { get; }

            public CancellationToken Token { get; }

            public string EndpointUrl => Session.Endpoint.EndpointUrl!;

            public XRegistryFederationTarget CreateTarget(
                string? serverUri = null,
                uint? registryIdentifier = null,
                string? xid = null,
                string? resourceIdentifier = null)
            {
                ushort registryNamespace = (ushort)Session.NamespaceUris.GetIndex(
                    XRegistryWellKnown.XRegistryNamespaceUri);
                string applicationUri = serverUri ?? Session.Endpoint.Server.ApplicationUri!;
                NodeId resourceNode = resourceIdentifier is null
                    ? m_resourceNodeId
                    : new NodeId(resourceIdentifier, m_resourceNodeId.NamespaceIndex);
                return new XRegistryFederationTarget(
                    new()
                    {
                        OriginUri = string.Empty,
                        ServerUri = applicationUri,
                        RegistryNodeId = NodeId.ToExpandedNodeId(
                            new NodeId(registryIdentifier ?? XRegistryWellKnown.RegistryObject, registryNamespace),
                            Session.NamespaceUris)
                    },
                    applicationUri,
                    NodeId.ToExpandedNodeId(resourceNode, Session.NamespaceUris),
                    xid ?? m_resourceXid);
            }

            private readonly NodeId m_resourceNodeId;
            private readonly string m_resourceXid;
        }

        private sealed class RegistryServer : ReferenceServer
        {
            public RegistryServer(ITelemetryContext telemetry, IAsyncNodeManagerFactory factory)
                : base(telemetry)
            {
                AddNodeManager(factory);
            }
        }

        private sealed class ProxyServer : ReferenceServer
        {
            public ProxyServer(ITelemetryContext telemetry, IAsyncNodeManagerFactory factory)
                : base(telemetry)
            {
                AddNodeManager(factory);
            }
        }

        private sealed class FederationNodeManagerFactory : IAsyncNodeManagerFactory
        {
            public FederationNodeManagerFactory(XRegistryServerOptions options)
            {
                m_options = options;
            }

            public ArrayOf<string> NamespacesUris => [XRegistryWellKnown.XRegistryNamespaceUri];

#if XREGISTRY_CLOUD436_REGISTRATION
            public NodeId ProxyId { get; private set; }
#endif

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
#if XREGISTRY_CLOUD436_REGISTRATION
                return new ValueTask<IAsyncNodeManager>(
                    new FederationAdmissionTestRegistry(server, configuration, "federated", AdmitAsync));
#else
                return new ValueTask<IAsyncNodeManager>(
                    new XRegistryFederationNodeManager(server, configuration, m_options));
#endif
            }

#if XREGISTRY_CLOUD436_REGISTRATION
            private async ValueTask AdmitAsync(FederationAdmissionTestRegistry owner, CancellationToken ct)
            {
                // The fixture supplies the pinned binding from its connected Session. Follow is
                // responsible for verifying it; a startup verification would mask its negative tests.
                XRegistryFederationTarget target = m_options.FederationTarget!;
                owner.Context.ServerUris.GetIndexOrAppend(target.ServerUri);
                XRegistryProxyAdmissionResult admission = await owner.AdmitFederationProxyAsync(
                    new XRegistryProxyAdmissionRequest(target, m_options.RemoteEndpointUrl, "federated",
                        "federated-resource", m_options.FederatedFormat), ct).ConfigureAwait(false);
                Assert.That(admission.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                ResourceState proxy = owner.FindProxy("federated-resource")!;
                Assert.That(proxy, Is.Not.Null);
                Assert.That(proxy.Versions, Is.Null);
                Assert.That(proxy.VersionId, Is.Null);
                Assert.That(proxy.Xid!.Value, Is.EqualTo("/groups/federated/resources/federated-resource"));
                ProxyId = proxy.NodeId;
            }
#endif

            private readonly XRegistryServerOptions m_options;
        }

        private sealed class RegistryNodeManagerFactory : IAsyncNodeManagerFactory
        {
            public RegistryNodeManagerFactory(string groupId, string resourceId)
            {
                m_groupId = groupId;
                m_resourceId = resourceId;
            }

            public ArrayOf<string> NamespacesUris => [XRegistryWellKnown.XRegistryNamespaceUri];

            public XRegistryLogicalProjectionNodeManager? Manager { get; private set; }

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Manager = new XRegistryLogicalProjectionNodeManager(
#if XREGISTRY_CLOUD436_REGISTRATION
                    server, configuration, m_groupId, m_resourceId);
#else
                    server.GetServer(), configuration, m_groupId, m_resourceId);
#endif
                return new ValueTask<IAsyncNodeManager>(Manager);
            }

            private readonly string m_groupId;
            private readonly string m_resourceId;
        }
    }
}
