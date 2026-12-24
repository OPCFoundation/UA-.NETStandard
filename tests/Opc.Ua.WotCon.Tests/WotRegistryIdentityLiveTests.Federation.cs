// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.WotCon.Client;
using Opc.Ua.WotCon.Server;
using Opc.Ua.WotCon.Server.Materialization;
using Opc.Ua.WotCon.Server.Registry;
using Opc.Ua.WotCon.Tests.Materialization;
using Opc.Ua.WotCon.Tests.Registry;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Client;
using Opc.Ua.XRegistry.Server;
using Quickstarts.ReferenceServer;

using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.WotCon.Tests
{
    /// <summary>
    /// Contains tests for WoT registry identity live.
    /// </summary>
    public sealed partial class WotRegistryIdentityLiveTests
    {
        /// <summary>
        /// Verifies that federation follows logical resource and pins default version handles.
        /// </summary>
        [Test]
        public async Task FederationFollowsLogicalResourceAndPinsDefaultVersionHandles()
        {
            const string source = "urn:federation:thing";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            WotRegistryGroupClient group = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:catalogue", ct).ConfigureAwait(false);
            WotRegistryResourceAllocation first = await group.CreateThingDescriptionResourceAsync(source, "v1", ct: ct)
                .ConfigureAwait(false);
            WotRegistryResourceAllocation second = await group.CreateThingDescriptionResourceAsync(source, "v2", ct: ct)
                .ConfigureAwait(false);
            var firstBytes = ByteString.From(TestMaterialization.Td(source, "first"));
            var secondBytes = ByteString.From(TestMaterialization.Td(source, "second"));
            await first.Version.Proxy.UploadAsync(firstBytes, ct: ct).ConfigureAwait(false);
            await second.Version.Proxy.UploadAsync(secondBytes, ct: ct).ConfigureAwait(false);
            await WaitForFederationDefaultAsync(first.LogicalResource.ResourceNodeId, "v1", ct).ConfigureAwait(false);

            await using var remoteConnection = new ClientFixture(m_telemetry);
            await WotTestPki.SeedAsync(Path.Combine(m_root, "fr"), "FederationRemoteClient").ConfigureAwait(false);
            await remoteConnection.LoadClientConfigurationAsync(
                Path.Combine(m_root, "fr"), "FederationRemoteClient").ConfigureAwait(false);
            using ISession remoteSession = await remoteConnection.ConnectAsync(
                new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{m_serverFixture.Port}"),
                SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
            Ua.Server.NodeManagerRegistration? lookupRegistration = null;
            try
            {
                WotRegistryClient remote = await WotRegistryClient.ForServerAsync(remoteSession, m_telemetry, ct)
                    .ConfigureAwait(false);
                XRegistryFederationTarget target = CreateNativeFederationTarget(group, first);
                LifecycleResult lookupAdded = await m_server.NodeManagerLifecycle.ApplyAsync(
                    [LifecycleChange.Add(new FederationContentLookupFactory(firstBytes))], ct).ConfigureAwait(false);
                Assert.That(lookupAdded.CleanupFailure, Is.Null);
                Assert.That(lookupAdded.Registrations[0].TryGetRegistration(out lookupRegistration), Is.True);
                await remoteSession.FetchNamespaceTablesAsync(ct).ConfigureAwait(false);
                var contentClient = new GenericXRegistryClient(remoteSession, kFederationContentNamespace, m_telemetry);
                Assert.That(await contentClient.ResolveResourceAsync(firstBytes, ct: ct).ConfigureAwait(false),
                    Is.EqualTo(firstBytes));
                var options = new XRegistryServerOptions
                {
                    PublishFederationProxy = true,
                    RegistryNamespaceUri = kFederationProxyNamespace,
                    FederationTarget = target,
                    FederationProvider = remote,
                    RemoteEndpointUrl = remoteSession.ConfiguredEndpoint.Description.EndpointUrl ??
                        throw new InvalidOperationException("The connected Session has no endpoint locator."),
                    FederatedFormat = "application/td+json"
                };
                string localRoot = Path.Combine(m_root, "fl");
                var localFixture = new ServerFixture<FederationProxyServer>(
                    telemetry => new FederationProxyServer(telemetry, options, localRoot))
                {
                    AutoAccept = true
                };
                FederationProxyServer? localServer = null;
                try
                {
                    localServer = await localFixture.StartAsync(localRoot).ConfigureAwait(false);
                    await localServer.MountProxyAsync(ct).ConfigureAwait(false);
                    await using var localConnection = new ClientFixture(m_telemetry);
                    await WotTestPki.SeedAsync(Path.Combine(m_root, "fc"), "FederationLocalClient").ConfigureAwait(false);
                    await localConnection.LoadClientConfigurationAsync(
                        Path.Combine(m_root, "fc"), "FederationLocalClient").ConfigureAwait(false);
                    using ISession localSession = await localConnection.ConnectAsync(
                        new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{localFixture.Port}"),
                        SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
                    try
                    {
                        NodeId localNodeId = localServer.ProxyNodeId(localSession.NamespaceUris);
                        ExpandedNodeId before = await ReadFederationReferenceAsync(localSession, localNodeId, ct)
                            .ConfigureAwait(false);
                        DataValue localXid = await ReadFederationPropertyAsync(
                            localSession, localNodeId, XRegistry.BrowseNames.Xid, ct).ConfigureAwait(false);
                        int reads = m_store.Blobs.Reads;
                        ResourceTypeClient resource = await remote.FollowExternalReferenceAsync(
                            localSession, localNodeId, target, ct).ConfigureAwait(false);
                        using ISessionClient resourceSession = resource.Session;
                        ResourceVersionsTypeClient? versions = await resource.GetVersionsAsync(m_telemetry, ct)
                            .ConfigureAwait(false);
                        Assert.That(versions, Is.Not.Null);
                        var browser = new Browser(remoteSession, new BrowserOptions
                        {
                            ReferenceTypeId = Ua.ReferenceTypeIds.Organizes
                        });
                        ArrayOf<ReferenceDescription> versionNodes = await browser.BrowseAsync(versions!.ObjectId, ct)
                            .ConfigureAwait(false);
                        Assert.Multiple(() =>
                        {
                            Assert.That(m_store.Blobs.Reads, Is.EqualTo(reads),
                                "Verification must not read file content.");
                            Assert.That(resource.ObjectId, Is.EqualTo(first.LogicalResource.ResourceNodeId));
                            Assert.That(resource.ObjectId, Is.Not.EqualTo(first.Version.ResourceNodeId));
                            Assert.That(versionNodes.ToArrayOf(reference =>
                                ExpandedNodeId.ToNodeId(reference.NodeId, remoteSession.NamespaceUris)).ToArray(),
                                Does.Contain(first.Version.ResourceNodeId).And.Contain(second.Version.ResourceNodeId));
                            Assert.That(localSession.ServerUris.GetString(before.ServerIndex),
                                Is.EqualTo(m_serverFixture.Config.ApplicationUri));
                            Assert.That(before.ServerIndex, Is.Not.Zero);
                            Assert.That(before.NamespaceUri, Is.EqualTo(Namespaces.WotCon));
                            Assert.That(localSession.NamespaceUris.GetIndex(Namespaces.WotCon), Is.EqualTo(-1));
                            Assert.That(remoteSession.NamespaceUris.GetIndex(Namespaces.WotCon), Is.GreaterThan(0));
                        });

                        uint oldHandle = await resource.OpenAsync(1, ct).ConfigureAwait(false);
                        uint newHandle = 0;
                        ISessionClient? currentBinding = null;
                        try
                        {
                            ILifecycleCapture removalCapture = m_server.NodeManagerLifecycle.CaptureChanges();
                            await using ILifecycleWriter removalWriter =
                                await removalCapture.BeginAsync(ct).ConfigureAwait(false);
                            Assert.That(m_server.NodeManagerLifecycle.Registrations.Contains(
                                current => ReferenceEquals(current, lookupRegistration)), Is.True);
                            await using IPreparedChanges removal = await removalWriter.PrepareAsync(
                                [LifecycleChange.Remove(lookupRegistration!.Slot)], ct).ConfigureAwait(false);
                            LifecycleResult removed = await removal.CommitAsync(cancellationToken: ct)
                                .ConfigureAwait(false);
                            Assert.That(removed.CleanupFailure, Is.Null);
                            await removed.Retired.ConfigureAwait(false);
                            lookupRegistration = null;
                            Assert.That((await contentClient.ResolveResourceAsync(firstBytes, ct: ct)
                                .ConfigureAwait(false)).IsNull, Is.True, "The independent fast path has been retired.");
                            await second.Version.SetDefaultVersionAsync("v2", expectedEpoch: 0, ct: ct)
                                .ConfigureAwait(false);
                            await WaitForFederationDefaultAsync(resource.ObjectId, "v2", ct).ConfigureAwait(false);
                            lookupAdded = await m_server.NodeManagerLifecycle.ApplyAsync(
                                [LifecycleChange.Add(new FederationContentLookupFactory(secondBytes))], ct)
                                .ConfigureAwait(false);
                            Assert.That(lookupAdded.CleanupFailure, Is.Null);
                            Assert.That(lookupAdded.Registrations[0].TryGetRegistration(out lookupRegistration),
                                Is.True);
                            Assert.That(await contentClient.ResolveResourceAsync(secondBytes, ct: ct)
                                    .ConfigureAwait(false),
                                Is.EqualTo(secondBytes));
                            ResourceTypeClient current = await remote.FollowExternalReferenceAsync(
                                localSession, localNodeId, target, ct).ConfigureAwait(false);
                            currentBinding = current.Session;
                            newHandle = await current.OpenAsync(1, ct).ConfigureAwait(false);
                            ByteString oldContent = await resource.ReadAsync(oldHandle, 4096, ct).ConfigureAwait(false);
                            ByteString newContent = await current.ReadAsync(newHandle, 4096, ct).ConfigureAwait(false);
                            ExpandedNodeId after = await ReadFederationReferenceAsync(localSession, localNodeId, ct)
                                .ConfigureAwait(false);
                            DataValue afterXid = await ReadFederationPropertyAsync(
                                localSession, localNodeId, XRegistry.BrowseNames.Xid, ct).ConfigureAwait(false);
                            Assert.Multiple(() =>
                            {
                                Assert.That(after, Is.EqualTo(before));
                                Assert.That(current.ObjectId, Is.EqualTo(resource.ObjectId));
                                Assert.That(afterXid.WrappedValue, Is.EqualTo(localXid.WrappedValue));
                                Assert.That(oldContent, Is.EqualTo(firstBytes));
                                Assert.That(newContent, Is.EqualTo(secondBytes));
                                Assert.That(newHandle, Is.Not.EqualTo(oldHandle));
                            });
                        }
                        finally
                        {
                            try
                            {
                                try
                                {
                                    await resource.CloseAsync(oldHandle, CancellationToken.None).ConfigureAwait(false);
                                }
                                finally
                                {
                                    if (newHandle != 0)
                                    {
                                        await resource.CloseAsync(newHandle, CancellationToken.None)
                                            .ConfigureAwait(false);
                                    }
                                }
                            }
                            finally
                            {
                                currentBinding?.Dispose();
                            }
                        }

                        await using var alternateConnection = new ClientFixture(m_telemetry);
                        await WotTestPki.SeedAsync(Path.Combine(m_root, "fa"), "FederationAlternateClient").ConfigureAwait(false);
                        await alternateConnection.LoadClientConfigurationAsync(
                            Path.Combine(m_root, "fa"), "FederationAlternateClient").ConfigureAwait(false);
                        EndpointDescription originalEndpoint = remoteSession.Endpoint;
                        string alternateUrl = new UriBuilder(originalEndpoint.EndpointUrl!)
                        {
                            Host = "127.0.0.1"
                        }.Uri.OriginalString;
                        var alternateEndpoint = new EndpointDescription
                        {
                            EndpointUrl = alternateUrl,
                            Server = originalEndpoint.Server,
                            ServerCertificate = originalEndpoint.ServerCertificate,
                            SecurityMode = originalEndpoint.SecurityMode,
                            SecurityPolicyUri = originalEndpoint.SecurityPolicyUri,
                            UserIdentityTokens = originalEndpoint.UserIdentityTokens,
                            TransportProfileUri = originalEndpoint.TransportProfileUri,
                            SecurityLevel = originalEndpoint.SecurityLevel
                        };
                        using ISession alternateSession = await alternateConnection.ConnectAsync(new ConfiguredEndpoint(
                            null, alternateEndpoint, EndpointConfiguration.Create(alternateConnection.Config)))
                            .ConfigureAwait(false);
                        try
                        {
                            WotRegistryClient alternate = await WotRegistryClient.ForServerAsync(
                                alternateSession, m_telemetry, ct).ConfigureAwait(false);
                            await localServer.RelocateAsync(alternateUrl, alternate, ct)
                                .ConfigureAwait(false);
                            ResourceTypeClient relocated = await alternate.FollowExternalReferenceAsync(
                                localSession, localNodeId, target, ct).ConfigureAwait(false);
                            using ISessionClient relocatedSession = relocated.Session;
                            ExpandedNodeId relocatedReference = await ReadFederationReferenceAsync(
                                localSession, localNodeId, ct).ConfigureAwait(false);
                            ByteString relocatedBytes = await relocated.ReadDocumentAsync(ct: ct).ConfigureAwait(false);
                            Assert.Multiple(() =>
                            {
                                Assert.That(alternateSession.Endpoint.EndpointUrl, Is.EqualTo(alternateUrl));
                                Assert.That(alternateUrl, Is.Not.EqualTo(originalEndpoint.EndpointUrl));
                                Assert.That(relocatedReference, Is.EqualTo(before));
                                Assert.That(relocated.ObjectId, Is.EqualTo(resource.ObjectId));
                                Assert.That(relocatedBytes, Is.EqualTo(secondBytes));
                            });
                        }
                        finally
                        {
                            await alternateSession.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        await localSession.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await localFixture.StopAsync().ConfigureAwait(false);
                    localServer?.Dispose();
                }
            }
            finally
            {
                if (lookupRegistration is not null)
                {
                    ILifecycleCapture removalCapture = m_server.NodeManagerLifecycle.CaptureChanges();
                    await using ILifecycleWriter removalWriter = await removalCapture.BeginAsync()
                        .ConfigureAwait(false);
                    Assert.That(m_server.NodeManagerLifecycle.Registrations.Contains(
                        current => ReferenceEquals(current, lookupRegistration)), Is.True);
                    await using IPreparedChanges removal = await removalWriter.PrepareAsync(
                        [LifecycleChange.Remove(lookupRegistration.Slot)]).ConfigureAwait(false);
                    LifecycleResult removed = await removal.CommitAsync().ConfigureAwait(false);
                    Assert.That(removed.CleanupFailure, Is.Null);
                    await removed.Retired.ConfigureAwait(false);
                }
                await remoteSession.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Verifies that federation rejects invalid remote identity or capability before content reads.
        /// </summary>
        [TestCase("missing-resource")]
        [TestCase("content-variable")]
        [TestCase("versions-folder")]
        [TestCase("exact-version")]
        [TestCase("wrong-registry")]
        [TestCase("wrong-application")]
        [TestCase("missing-namespace")]
        [TestCase("conflicting-xid")]
        [TestCase("ambiguous-resource")]
#if XREGISTRY_CLOUD436_REGISTRATION
        [TestCase("ambiguous-owner")]
#endif
        [TestCase("unsupported-read")]
        public async Task FederationRejectsInvalidRemoteIdentityOrCapabilityBeforeContentReads(string fault)
        {
            StatusCode expectedStatus = fault switch
            {
                "missing-resource" or "missing-namespace" => StatusCodes.BadNodeIdUnknown,
                "content-variable" => StatusCodes.BadNodeClassInvalid,
                "versions-folder" => StatusCodes.BadTypeMismatch,
                "ambiguous-resource" or "ambiguous-owner" => StatusCodes.BadBrowseNameDuplicated,
                "unsupported-read" => StatusCodes.BadNotSupported,
                _ => StatusCodes.BadSecurityChecksFailed
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            WotRegistryGroupClient group = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:rejection-catalogue", ct).ConfigureAwait(false);
            WotRegistryResourceAllocation allocation = await group.CreateThingDescriptionResourceAsync(
                "urn:federation:rejection-thing", "v1", ct: ct).ConfigureAwait(false);
            XRegistryFederationTarget valid = CreateNativeFederationTarget(group, allocation);
            OriginDataType origin = valid.OriginRegistry;
            ExpandedNodeId resourceId = valid.ResourceNodeId;
            string serverUri = valid.ServerUri;
            ResourceState logical = m_manager.FindPredefinedNode<ResourceState>(
                allocation.LogicalResource.ResourceNodeId)!;
            ResourceState? ambiguousResource = null;
#if XREGISTRY_CLOUD436_REGISTRATION
            NodeId alternateOwner = NodeId.Null;
#endif
            void PreserveAmbiguity(ISystemContext context, NodeState node, NodeStateChangeMasks changes) =>
                node.BrowseName = logical.BrowseName;
            try
            {
                switch (fault)
                {
                    case "missing-resource":
                        resourceId = new ExpandedNodeId("missing-federation-resource", Namespaces.WotCon);
                        break;
                    case "content-variable":
                        resourceId = NodeId.ToExpandedNodeId(
                            m_manager.FindPredefinedNode<WoTDocumentState>(allocation.Version.ResourceNodeId)!
                                .ContentDigest!.NodeId,
                            m_client.Session.NamespaceUris);
                        break;
                    case "versions-folder":
                        resourceId = NodeId.ToExpandedNodeId(logical.Versions!.NodeId, m_client.Session.NamespaceUris);
                        break;
                    case "exact-version":
                        resourceId = NodeId.ToExpandedNodeId(
                            allocation.Version.ResourceNodeId, m_client.Session.NamespaceUris);
                        break;
                    case "wrong-registry":
                        origin.RegistryNodeId = new ExpandedNodeId("other-registry", Namespaces.WotCon);
                        break;
                    case "wrong-application":
                        origin.ServerUri = serverUri = "urn:untrusted:application";
                        break;
                    case "missing-namespace":
                        resourceId = resourceId.WithNamespaceUri("urn:federation:missing-namespace");
                        break;
                    case "conflicting-xid":
                        logical.Xid!.Value = "/groups/other/resources/other";
                        break;
                    case "ambiguous-resource":
                        WotRegistryResourceAllocation other = await group.CreateThingDescriptionResourceAsync(
                            "urn:federation:other-thing", "v1", ct: ct).ConfigureAwait(false);
                        ambiguousResource = m_manager.FindPredefinedNode<ResourceState>(
                            other.LogicalResource.ResourceNodeId)!;
                        // Queued projection updates must not remove the fault before native verification.
                        ambiguousResource.StateChanged += PreserveAmbiguity;
                        ambiguousResource.BrowseName = logical.BrowseName;
                        await group.CreateThingDescriptionResourceAsync(
                            "urn:federation:reconcile-trigger", "v1", ct: ct).ConfigureAwait(false);
                        break;
                    case "unsupported-read":
                        logical.Read!.Executable = false;
                        break;
#if XREGISTRY_CLOUD436_REGISTRATION
                    case "ambiguous-owner":
                        WotRegistryGroupClient otherGroup = await m_client.CreateDocumentGroupAsync(
                            WoTDocumentKindEnum.ThingDescription, "urn:federation:other-catalogue", ct)
                            .ConfigureAwait(false);
                        WotRegistryResourceAllocation otherMember =
                            await otherGroup.CreateThingDescriptionResourceAsync(
                                    "urn:federation:other-member", "v1", ct: ct)
                                .ConfigureAwait(false);
                        ResourceState otherNode = m_manager.FindPredefinedNode<ResourceState>(
                            otherMember.LogicalResource.ResourceNodeId)!;
                        Assert.That(otherNode.Parent, Is.InstanceOf<ResourceCollectionState>());
                        alternateOwner = otherNode.Parent!.NodeId;
                        Assert.That(alternateOwner, Is.Not.EqualTo(logical.Parent!.NodeId));
                        logical.AddReference(Ua.ReferenceTypeIds.Organizes, true, alternateOwner);
                        break;
#endif
                    default:
                        Assert.Fail("Unknown federation fault.");
                        break;
                }
                var target = new XRegistryFederationTarget(origin, serverUri, resourceId, valid.ResourceXid);

                await WithNativeFederationClientAsync(async (session, client) =>
                {
                    int before = m_store.Blobs.Reads;
#if XREGISTRY_CLOUD436_REGISTRATION
                    if (!alternateOwner.IsNull)
                    {
                        var parents = new Browser(session, new BrowserOptions
                        {
                            BrowseDirection = BrowseDirection.Inverse,
                            ReferenceTypeId = Ua.ReferenceTypeIds.Organizes,
                            IncludeSubtypes = false,
                            MaxReferencesReturned = 1
                        });
                        ArrayOf<ReferenceDescription> owners = await parents.BrowseAsync(logical.NodeId, ct)
                            .ConfigureAwait(false);
                        var observed = new List<NodeId>(owners.Count);
                        foreach (ReferenceDescription owner in owners)
                        {
                            observed.Add(ExpandedNodeId.ToNodeId(owner.NodeId, session.NamespaceUris));
                        }
                        Assert.That(observed,
                            Is.EquivalentTo(new[] { logical.Parent!.NodeId, alternateOwner }));
                    }
#endif
                    if (ambiguousResource is not null)
                    {
#if XREGISTRY_CLOUD436_REGISTRATION
                        Assert.That(logical.Parent, Is.InstanceOf<ResourceCollectionState>());
                        Assert.That(ambiguousResource.Parent, Is.SameAs(logical.Parent));
                        NodeId collection = logical.Parent!.NodeId;
                        var browser = new Browser(session, new BrowserOptions
                        {
                            ReferenceTypeId = Ua.ReferenceTypeIds.Organizes,
                            IncludeSubtypes = false
                        });
#else
                        NodeId collection = group.GroupNodeId;
                        var browser = new Browser(session, new BrowserOptions
                        {
                            ReferenceTypeId = Ua.ReferenceTypeIds.HierarchicalReferences
                        });
#endif
                        ArrayOf<ReferenceDescription> references = await browser.BrowseAsync(collection, ct)
                            .ConfigureAwait(false);
                        var matchingNodes = new HashSet<NodeId>();
                        foreach (ReferenceDescription reference in references)
                        {
                            if (reference.BrowseName == logical.BrowseName)
                            {
                                matchingNodes.Add(ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris));
                            }
                        }
                        Assert.Multiple(() =>
                        {
                            Assert.That(ambiguousResource.NodeId, Is.Not.EqualTo(logical.NodeId));
                            Assert.That(matchingNodes, Has.Count.EqualTo(2));
                            Assert.That(matchingNodes, Does.Contain(logical.NodeId));
                            Assert.That(matchingNodes, Does.Contain(ambiguousResource.NodeId));
                        });
                    }
                    await Assert.ThatAsync(async () => await client.VerifyLogicalResourceAsync(
                            target, session.Endpoint.EndpointUrl!, ct).ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(expectedStatus))
                        .ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(m_store.Blobs.Reads, Is.EqualTo(before));
                        Assert.That(logical.OpenCount!.Value, Is.Zero);
                        Assert.That(session.NamespaceUris.GetIndex("urn:federation:missing-namespace"), Is.EqualTo(-1));
                        if (ambiguousResource is not null)
                        {
                            Assert.That(ambiguousResource.BrowseName, Is.EqualTo(logical.BrowseName));
                        }
                    });
                }).ConfigureAwait(false);
            }
            finally
            {
#if XREGISTRY_CLOUD436_REGISTRATION
                if (!alternateOwner.IsNull)
                {
                    logical.RemoveReference(Ua.ReferenceTypeIds.Organizes, true, alternateOwner);
                }
#endif
                ambiguousResource?.StateChanged -= PreserveAmbiguity;
            }
        }

        /// <summary>
        /// Verifies that federation uses authenticated channel instead of mutable endpoint labels.
        /// </summary>
        [Test]
        public async Task FederationUsesAuthenticatedChannelInsteadOfMutableEndpointLabels()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            WotRegistryGroupClient group = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:channel-catalogue", ct).ConfigureAwait(false);
            WotRegistryResourceAllocation allocation = await group.CreateThingDescriptionResourceAsync(
                "urn:federation:channel-thing", "v1", ct: ct).ConfigureAwait(false);
            XRegistryFederationTarget target = CreateNativeFederationTarget(group, allocation);
            int reads = m_store.Blobs.Reads;

            await Assert.ThatAsync(async () => await m_client.VerifyLogicalResourceAsync(
                    target, m_client.Session.Endpoint.EndpointUrl!, ct).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadSecurityModeInsufficient)).ConfigureAwait(false);

            await WithNativeFederationClientAsync(async (session, client) =>
            {
                EndpointDescription authenticated = session.Endpoint;
                EndpointDescription configured = session.ConfiguredEndpoint.Description;
                var misleading = new EndpointDescription
                {
                    EndpointUrl = "opc.tcp://not-authorized.invalid:4840",
                    Server = new ApplicationDescription { ApplicationUri = "urn:federation:false-label" },
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None
                };
                session.ConfiguredEndpoint.Update(misleading);
                try
                {
                    await client.VerifyLogicalResourceAsync(target, authenticated.EndpointUrl!, ct)
                        .ConfigureAwait(false);
                    await Assert.ThatAsync(async () => await client.VerifyLogicalResourceAsync(
                            target, misleading.EndpointUrl, ct).ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                            .EqualTo(StatusCodes.BadSecurityChecksFailed)).ConfigureAwait(false);
                    var providerOrigin = new XRegistryFederationTarget(new OriginDataType
                    {
                        OriginUri = "urn:federation:non-native-origin",
                        ServerUri = string.Empty,
                        RegistryNodeId = ExpandedNodeId.Null
                    }, target.ServerUri, target.ResourceNodeId, target.ResourceXid);
                    await Assert.ThatAsync(async () => await client.VerifyLogicalResourceAsync(
                            providerOrigin, authenticated.EndpointUrl!, ct).ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                            .EqualTo(StatusCodes.BadNotSupported)).ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(session.Endpoint.EndpointUrl, Is.EqualTo(authenticated.EndpointUrl));
                        Assert.That(session.Endpoint.Server.ApplicationUri, Is.EqualTo(target.ServerUri));
                        Assert.That(session.ConfiguredEndpoint.Description.EndpointUrl,
                            Is.EqualTo(misleading.EndpointUrl));
                        Assert.That(m_store.Blobs.Reads, Is.EqualTo(reads));
                        Assert.That(m_manager.FindPredefinedNode<ResourceState>(
                            allocation.LogicalResource.ResourceNodeId)!.OpenCount!.Value, Is.Zero);
                    });
                }
                finally
                {
                    session.ConfiguredEndpoint.Update(configured);
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that federation keeps equal content in distinct remote entities.
        /// </summary>
        [Test]
        public async Task FederationKeepsEqualContentInDistinctRemoteEntities()
        {
            const string source = "urn:federation:shared-description";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            WotRegistryGroupClient firstGroup = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:first-catalogue", ct).ConfigureAwait(false);
            WotRegistryGroupClient secondGroup = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:second-catalogue", ct).ConfigureAwait(false);
            WotRegistryResourceAllocation first = await firstGroup.CreateThingDescriptionResourceAsync(
                source, "v1", ct: ct).ConfigureAwait(false);
            WotRegistryResourceAllocation second = await secondGroup.CreateThingDescriptionResourceAsync(
                source, "v1", ct: ct).ConfigureAwait(false);
            var bytes = ByteString.From(TestMaterialization.Td(source, "identical"));
            await first.Version.Proxy.UploadAsync(bytes, ct: ct).ConfigureAwait(false);
            await second.Version.Proxy.UploadAsync(bytes, ct: ct).ConfigureAwait(false);
            XRegistryFederationTarget firstTarget = CreateNativeFederationTarget(firstGroup, first);
            XRegistryFederationTarget secondTarget = CreateNativeFederationTarget(secondGroup, second);

            await WithNativeFederationClientAsync(async (session, client) =>
            {
                int readsBeforeVerification = m_store.Blobs.Reads;
                await client.VerifyLogicalResourceAsync(firstTarget, session.Endpoint.EndpointUrl!, ct)
                    .ConfigureAwait(false);
                await client.VerifyLogicalResourceAsync(secondTarget, session.Endpoint.EndpointUrl!, ct)
                    .ConfigureAwait(false);
                Assert.That(m_store.Blobs.Reads, Is.EqualTo(readsBeforeVerification));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(firstTarget.GroupXid, Is.EqualTo("/thingdescriptiongroups/" + firstGroup.GroupId));
                Assert.That(firstTarget.ResourceXid,
                    Is.EqualTo(firstTarget.GroupXid + "/thingdescriptions/" + first.Version.ResourceId));
                DataValue versionXid = await ReadFederationPropertyAsync(
                    session, first.Version.ResourceNodeId, XRegistry.BrowseNames.Xid, ct).ConfigureAwait(false);
                Assert.That(versionXid.WrappedValue.GetString(), Is.EqualTo(firstTarget.ResourceXid + "/versions/v1"));
#endif
                ByteString firstContent = await client.GetResource(first.LogicalResource.ResourceNodeId)
                    .ReadDocumentAsync(ct: ct).ConfigureAwait(false);
                ByteString secondContent = await client.GetResource(second.LogicalResource.ResourceNodeId)
                    .ReadDocumentAsync(ct: ct).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(firstTarget.OriginRegistry, Is.EqualTo(secondTarget.OriginRegistry));
                    Assert.That(firstTarget.ResourceNodeId, Is.Not.EqualTo(secondTarget.ResourceNodeId));
                    Assert.That(firstTarget.ResourceXid, Is.Not.EqualTo(secondTarget.ResourceXid));
                    Assert.That(firstContent, Is.EqualTo(bytes));
                    Assert.That(secondContent, Is.EqualTo(bytes));
                    Assert.That(firstGroup.GroupId, Is.Not.EqualTo(secondGroup.GroupId));
                    Assert.That(first.LogicalResource.Kind, Is.EqualTo(WoTDocumentKindEnum.ThingDescription));
                    Assert.That(second.LogicalResource.Kind, Is.EqualTo(WoTDocumentKindEnum.ThingDescription));
                });
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that federation rebases current native namespace and server tables.
        /// </summary>
        [Test]
        public async Task FederationRebasesCurrentNativeNamespaceAndServerTables()
        {
            const string source = "urn:federation:reordered-thing";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            WotRegistryGroupClient group = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:reordered-catalogue", ct).ConfigureAwait(false);
            WotRegistryResourceAllocation allocation = await group.CreateThingDescriptionResourceAsync(
                source, "v1", ct: ct).ConfigureAwait(false);
            var bytes = ByteString.From(TestMaterialization.Td(source, "reordered"));
            await allocation.Version.Proxy.UploadAsync(bytes, ct: ct).ConfigureAwait(false);
            XRegistryFederationTarget target = CreateNativeFederationTarget(group, allocation);

            await WithNativeFederationClientAsync(async (remoteSession, remote) =>
                await WithNativeFederationProxyAsync(target, remote, async (localServer, localSession, localNodeId) =>
                {
                    ResourceTypeClient original = await remote.FollowExternalReferenceAsync(
                        localSession, localNodeId, target, ct).ConfigureAwait(false);
                    using ISessionClient originalSession = original.Session;
                    ResourceState local = localServer.FindProxy(localNodeId);
                    ExpandedNodeId originalReference = await ReadFederationReferenceAsync(
                        localSession, localNodeId, ct).ConfigureAwait(false);
                    int originalNamespace = remoteSession.NamespaceUris.GetIndex(Namespaces.WotCon);
                    await WithRelocatedNativeFederationClientAsync(
                        target, group.GroupId, allocation.LogicalResource.ResourceId,
                        async (replacementSession, replacement) =>
                    {
                        int replacementNamespace = replacementSession.NamespaceUris.GetIndex(Namespaces.WotCon);
                        int extraServer = localServer.CurrentInstance.ServerUris.Append("urn:federation:unused-server");
                        string[] serverUris = localServer.CurrentInstance.ServerUris.ToArray();
                        (serverUris[originalReference.ServerIndex], serverUris[extraServer]) =
                            (serverUris[extraServer], serverUris[originalReference.ServerIndex]);
                        localServer.CurrentInstance.ServerUris.Update(serverUris);
                        await localSession.FetchNamespaceTablesAsync(ct).ConfigureAwait(false);
                        ExpandedNodeId reordered = await ReadFederationReferenceAsync(localSession, localNodeId, ct)
                            .ConfigureAwait(false);
                        await localServer.RelocateAsync(
                            replacementSession.Endpoint.EndpointUrl!, replacement, ct).ConfigureAwait(false);
                        ResourceTypeClient rebased = await replacement.FollowExternalReferenceAsync(
                            localSession, localNodeId, target, ct).ConfigureAwait(false);
                        using ISessionClient rebasedSession = rebased.Session;
                        ByteString content = await rebased.ReadDocumentAsync(ct: ct).ConfigureAwait(false);
                        Assert.Multiple(() =>
                        {
                            Assert.That(replacementNamespace, Is.Not.EqualTo(originalNamespace));
                            Assert.That(rebased.ObjectId.NamespaceIndex, Is.EqualTo(replacementNamespace));
                            Assert.That(rebased.ObjectId, Is.Not.EqualTo(original.ObjectId));
                            Assert.That(NodeId.ToExpandedNodeId(rebased.ObjectId, replacementSession.NamespaceUris),
                                Is.EqualTo(target.ResourceNodeId));
                            Assert.That(reordered.ServerIndex,
                                Is.EqualTo(extraServer).And.Not.EqualTo(originalReference.ServerIndex));
                            Assert.That(localSession.ServerUris.GetString(reordered.ServerIndex),
                                Is.EqualTo(target.ServerUri));
                            Assert.That(content, Is.EqualTo(bytes));
                        });

                        if (localServer.CurrentInstance.NamespaceUris.Count == replacementNamespace)
                        {
                            localServer.CurrentInstance.NamespaceUris.Append("urn:federation:source-index-separator");
                        }
                        int sourceNamespace = localServer.CurrentInstance.NamespaceUris.Append(Namespaces.WotCon);
                        await localSession.FetchNamespaceTablesAsync(ct).ConfigureAwait(false);
                        local.ExternalReference!.ValueSource = VariableValueSource.Stored;
                        local.ExternalReference.Value = new ExpandedNodeId(
                            target.ResourceNodeId.InnerNodeId.WithNamespaceIndex((ushort)sourceNamespace),
                            null, reordered.ServerIndex);
                        ResourceTypeClient indexed = await replacement.FollowExternalReferenceAsync(
                            localSession, localNodeId, target, ct).ConfigureAwait(false);
                        using ISessionClient indexedSession = indexed.Session;
                        Assert.Multiple(() =>
                        {
                            Assert.That(sourceNamespace, Is.Not.EqualTo(replacementNamespace));
                            Assert.That(indexed.ObjectId, Is.EqualTo(rebased.ObjectId),
                                "A source namespace index must not be reused in the remote Session.");
                            Assert.That(local.OriginRegistry!.Value, Is.EqualTo(target.OriginRegistry));
#if XREGISTRY_CLOUD436_REGISTRATION
                            Assert.That(local.Versions, Is.Null, "A Proxy does not expose local Versions.");
                            Assert.That(local.Xid!.Value, Is.EqualTo("/groups/federated/resources/federated-resource"));
#else
                            Assert.That(local.Xid!.Value,
                                Is.EqualTo("/groups/federated/resources/federated-resource/versions/1"));
#endif
                        });
                    }, ct).ConfigureAwait(false);
                }).ConfigureAwait(false)).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that federation proxy metadata cannot replace trusted origin or entity.
        /// </summary>
        [Test]
        public async Task FederationProxyMetadataCannotReplaceTrustedOriginOrEntity()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            WotRegistryGroupClient group = await m_client.CreateDocumentGroupAsync(
                WoTDocumentKindEnum.ThingDescription, "urn:federation:metadata-catalogue", ct).ConfigureAwait(false);
            WotRegistryResourceAllocation allocation = await group.CreateThingDescriptionResourceAsync(
                "urn:federation:metadata-thing", "v1", ct: ct).ConfigureAwait(false);
            XRegistryFederationTarget target = CreateNativeFederationTarget(group, allocation);

            await WithNativeFederationClientAsync(async (remoteSession, remote) =>
                await WithNativeFederationProxyAsync(target, remote, async (localServer, localSession, localNodeId) =>
                {
                    ResourceState proxy = localServer.FindProxy(localNodeId);
                    ExpandedNodeId reference = proxy.ExternalReference!.Value;
                    string? endpointUrl = proxy.ResourceUrl!.Value;
                    NodeId originDataType = proxy.OriginRegistry!.DataType;
                    NodeId referenceDataType = proxy.ExternalReference.DataType;
                    NodeId locatorDataType = proxy.ResourceUrl.DataType;
                    ResourceState remoteResource = m_manager.FindPredefinedNode<ResourceState>(
                        allocation.LogicalResource.ResourceNodeId)!;
                    NodeId xidDataType = remoteResource.Xid!.DataType;
                    proxy.ExternalReference.ValueSource = VariableValueSource.Stored;
                    string[] faults =
                    [
                        "origin", "mixed-origin", "resource", "self-server", "unknown-server", "unknown-namespace",
                        "locator", "origin-data-type", "origin-rank", "reference-data-type", "reference-rank",
                        "locator-data-type", "locator-rank", "xid-data-type", "xid-rank"
                    ];
                    foreach (string fault in faults)
                    {
                        proxy.OriginRegistry.Value = target.OriginRegistry;
                        proxy.OriginRegistry.DataType = originDataType;
                        proxy.OriginRegistry.ValueRank = ValueRanks.Scalar;
                        proxy.ExternalReference.Value = reference;
                        proxy.ExternalReference.DataType = referenceDataType;
                        proxy.ExternalReference.ValueRank = ValueRanks.Scalar;
                        proxy.ResourceUrl.Value = endpointUrl;
                        proxy.ResourceUrl.DataType = locatorDataType;
                        proxy.ResourceUrl.ValueRank = ValueRanks.Scalar;
                        remoteResource.Xid.DataType = xidDataType;
                        remoteResource.Xid.ValueRank = ValueRanks.Scalar;
                        StatusCode expectedStatus = StatusCodes.BadSecurityChecksFailed;
                        switch (fault)
                        {
                            case "origin":
                                proxy.OriginRegistry.Value.ServerUri = "urn:untrusted:origin";
                                break;
                            case "mixed-origin":
                                proxy.OriginRegistry.Value.OriginUri = "urn:untrusted:origin";
                                break;
                            case "resource":
                                proxy.ExternalReference.Value = new ExpandedNodeId(
                                    "untrusted-resource", reference.NamespaceUri, reference.ServerIndex);
                                break;
                            case "self-server":
                                proxy.ExternalReference.Value = reference.WithServerIndex(0);
                                break;
                            case "unknown-server":
                                proxy.ExternalReference.Value = reference.WithServerIndex(uint.MaxValue);
                                break;
                            case "unknown-namespace":
                                proxy.ExternalReference.Value = new ExpandedNodeId(
                                    reference.InnerNodeId.WithNamespaceIndex(ushort.MaxValue),
                                    null, reference.ServerIndex);
                                break;
                            case "locator":
                                proxy.ResourceUrl.Value = "opc.tcp://not-configured.invalid:4840";
                                break;
                            case "origin-data-type":
                                proxy.OriginRegistry.DataType = Ua.DataTypeIds.String;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "origin-rank":
                                proxy.OriginRegistry.ValueRank = ValueRanks.OneDimension;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "reference-data-type":
                                proxy.ExternalReference.DataType = Ua.DataTypeIds.String;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "reference-rank":
                                proxy.ExternalReference.ValueRank = ValueRanks.OneDimension;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "locator-data-type":
                                proxy.ResourceUrl.DataType = Ua.DataTypeIds.ExpandedNodeId;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "locator-rank":
                                proxy.ResourceUrl.ValueRank = ValueRanks.OneDimension;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "xid-data-type":
                                remoteResource.Xid.DataType = Ua.DataTypeIds.UInt32;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            case "xid-rank":
                                remoteResource.Xid.ValueRank = ValueRanks.OneDimension;
                                expectedStatus = StatusCodes.BadTypeMismatch;
                                break;
                            default:
                                Assert.Fail("Unknown proxy fault.");
                                break;
                        }
                        BaseVariableState? declaration = fault switch
                        {
                            "origin-data-type" or "origin-rank" => proxy.OriginRegistry,
                            "reference-data-type" or "reference-rank" => proxy.ExternalReference,
                            "locator-data-type" or "locator-rank" => proxy.ResourceUrl,
                            "xid-data-type" or "xid-rank" => remoteResource.Xid,
                            _ => null
                        };
                        if (declaration is not null)
                        {
                            ISession metadataSession = fault is "xid-data-type" or "xid-rank"
                                ? remoteSession
                                : localSession;
                            Node observed = await metadataSession.ReadNodeAsync(declaration.NodeId, ct)
                                .ConfigureAwait(false);
                            Assert.That(observed, Is.InstanceOf<VariableNode>(), $"Native declaration: {fault}");
                            var variable = (VariableNode)observed;
                            Assert.Multiple(() =>
                            {
                                Assert.That(variable.DataType, Is.EqualTo(declaration.DataType),
                                    $"Native declaration: {fault}");
                                Assert.That(variable.ValueRank, Is.EqualTo(declaration.ValueRank),
                                    $"Native declaration: {fault}");
                            });
                        }
                        int reads = m_store.Blobs.Reads;
                        await Assert.ThatAsync(async () =>
                        {
                            ResourceTypeClient unexpected = await remote.FollowExternalReferenceAsync(
                                localSession, localNodeId, target, ct).ConfigureAwait(false);
                            using ISessionClient binding = unexpected.Session;
                            await binding.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                        }, Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(expectedStatus),
                            $"Proxy fault: {fault}").ConfigureAwait(false);
                        Assert.That(m_store.Blobs.Reads, Is.EqualTo(reads), $"Proxy fault: {fault}");
                        Assert.That(remoteSession.Endpoint.EndpointUrl, Is.EqualTo(endpointUrl));
                    }
                }).ConfigureAwait(false)).ConfigureAwait(false);
        }

        private async Task WithNativeFederationProxyAsync(
            XRegistryFederationTarget target,
            WotRegistryClient remote,
            Func<FederationProxyServer, ISession, NodeId, Task> action)
        {
            var options = new XRegistryServerOptions
            {
                PublishFederationProxy = true,
                RegistryNamespaceUri = kFederationProxyNamespace,
                FederationTarget = target,
                FederationProvider = remote,
                RemoteEndpointUrl = remote.Session.Endpoint.EndpointUrl!
            };
            string localRoot = Path.Combine(m_root, "fp");
            var fixture = new ServerFixture<FederationProxyServer>(
                telemetry => new FederationProxyServer(telemetry, options, localRoot))
            {
                AutoAccept = true
            };
            FederationProxyServer? server = null;
            try
            {
                server = await fixture.StartAsync(localRoot).ConfigureAwait(false);
                await server.MountProxyAsync(CancellationToken.None).ConfigureAwait(false);
                await using var connection = new ClientFixture(m_telemetry);
                await WotTestPki.SeedAsync(Path.Combine(m_root, "fpc"), "FederationProxyClient").ConfigureAwait(false);
                await connection.LoadClientConfigurationAsync(Path.Combine(m_root, "fpc"), "FederationProxyClient")
                    .ConfigureAwait(false);
                using ISession session = await connection.ConnectAsync(
                    new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{fixture.Port}"), SecurityPolicies.Basic256Sha256)
                    .ConfigureAwait(false);
                try
                {
                    NodeId nodeId = server.ProxyNodeId(session.NamespaceUris);
                    await action(server, session, nodeId).ConfigureAwait(false);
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

        private async Task WithNativeFederationClientAsync(Func<ISession, WotRegistryClient, Task> action)
        {
            await using var connection = new ClientFixture(m_telemetry);
            await WotTestPki.SeedAsync(Path.Combine(m_root, "fv"), "FederationVerifier").ConfigureAwait(false);
            await connection.LoadClientConfigurationAsync(
                Path.Combine(m_root, "fv"), "FederationVerifier").ConfigureAwait(false);
            using ISession session = await connection.ConnectAsync(
                new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{m_serverFixture.Port}"),
                SecurityPolicies.Basic256Sha256).ConfigureAwait(false);
            try
            {
                WotRegistryClient client = await WotRegistryClient.ForServerAsync(session, m_telemetry)
                    .ConfigureAwait(false);
                await action(session, client).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task WithRelocatedNativeFederationClientAsync(
            XRegistryFederationTarget target,
            string groupId,
            string resourceId,
            Func<ISession, WotRegistryClient, Task> action,
            CancellationToken ct)
        {
            var fixture = new ServerFixture<ReferenceServer>(telemetry => new ReferenceServer(telemetry))
            {
                AutoAccept = true
            };
            ReferenceServer? server = null;
            WotMaterializationCoordinator? coordinator = null;
            WotRegistryService? restoredRegistry = null;
            FileWotRegistryStore? relocatedStore = null;
            PreparedWotTestStorage? relocatedStorage = null;
            try
            {
                server = await fixture.StartAsync(Path.Combine(m_root, "fb")).ConfigureAwait(false);
                Assert.That(fixture.Config.ApplicationUri, Is.EqualTo(target.ServerUri));
                server.CurrentInstance.NamespaceUris.Append("urn:federation:before-registry");
                relocatedStorage = new PreparedWotTestStorage(
                    Path.Combine(m_root, "relocated-registry"));
                relocatedStore = relocatedStorage.OpenStore();
                await relocatedStore.LoadAsync(ct).ConfigureAwait(false);
                WotRegistrySnapshot snapshot = await m_store.LoadAsync(ct).ConfigureAwait(false);
                foreach (WotResource resource in snapshot.AllResources())
                {
                    foreach (WotResourceVersion version in resource.Versions)
                    {
                        if (version.HasContent)
                        {
                            ByteString content = await m_registry.ReadContentAsync(version, ct).ConfigureAwait(false);
                            await relocatedStore.ResourceStore.WriteAsync(version.DigestHex, 0, content, ct)
                                .ConfigureAwait(false);
                        }
                    }
                }
                await relocatedStore.CommitAsync(snapshot, ct).ConfigureAwait(false);
                restoredRegistry = new WotRegistryService(
                    relocatedStore, m_options.Bounds, m_options.IdentityBindings);
                await restoredRegistry.InitializeAsync(ct).ConfigureAwait(false);
                WotResource? restored = restoredRegistry.Current.FindResource(groupId, resourceId);
                Assert.That(restored, Is.Not.Null);
                Assert.That(restored!.Xid, Is.EqualTo(target.ResourceXid));
                var projectionHost = new PausableWotProjectionHost(
                    new LifecycleWotProjectionHost(server.NodeManagerLifecycle));
                coordinator = new WotMaterializationCoordinator(
                    restoredRegistry, projectionHost,
                    documentConverter: new FakeWotDocumentConverter());
                await server.NodeManagerLifecycle.ApplyAsync(
                    [LifecycleChange.Add(new WotRegistryNodeManagerFactory(m_options, restoredRegistry, coordinator))],
                    ct)
                    .ConfigureAwait(false);
                Assert.That(projectionHost.Documents, Has.Count.EqualTo(1));
                await using var connection = new ClientFixture(m_telemetry);
                await WotTestPki.SeedAsync(Path.Combine(m_root, "fbc"), "FederationRebasedClient").ConfigureAwait(false);
                await connection.LoadClientConfigurationAsync(Path.Combine(m_root, "fbc"), "FederationRebasedClient")
                    .ConfigureAwait(false);
                using ISession session = await connection.ConnectAsync(
                    new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{fixture.Port}"), SecurityPolicies.Basic256Sha256)
                    .ConfigureAwait(false);
                try
                {
                    WotRegistryClient client = await WotRegistryClient.ForServerAsync(session, m_telemetry, ct)
                        .ConfigureAwait(false);
                    Assert.That(NodeId.ToExpandedNodeId(client.RegistryNodeId, session.NamespaceUris),
                        Is.EqualTo(target.OriginRegistry.RegistryNodeId));
                    await action(session, client).ConfigureAwait(false);
                }
                finally
                {
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                coordinator?.Dispose();
                restoredRegistry?.Dispose();
                relocatedStore?.Dispose();
                relocatedStorage?.Dispose();
                server?.Dispose();
            }
        }

        private XRegistryFederationTarget CreateNativeFederationTarget(
            WotRegistryGroupClient group,
            WotRegistryResourceAllocation allocation)
        {
            WotResource resource = m_registry.Current.FindResource(group.GroupId, allocation.Version.ResourceId)!;
            string applicationUri = m_serverFixture.Config.ApplicationUri ??
                throw new InvalidOperationException("The controlled remote server has no application identity.");
            return new XRegistryFederationTarget(
                new OriginDataType
                {
                    OriginUri = string.Empty,
                    ServerUri = applicationUri,
                    RegistryNodeId = NodeId.ToExpandedNodeId(m_client.RegistryNodeId, m_client.Session.NamespaceUris)
                },
                applicationUri,
                NodeId.ToExpandedNodeId(allocation.LogicalResource.ResourceNodeId, m_client.Session.NamespaceUris),
                resource.Xid);
        }

        private async Task WaitForFederationDefaultAsync(NodeId logicalResource, string versionId, CancellationToken ct)
        {
            while (!string.Equals(
                await ReadStringAsync(logicalResource, XRegistry.BrowseNames.VersionId,
                    XRegistryWellKnown.XRegistryNamespaceUri).ConfigureAwait(false),
                versionId, StringComparison.Ordinal))
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }

        private static async ValueTask<ExpandedNodeId> ReadFederationReferenceAsync(
            ISession session, NodeId proxy, CancellationToken ct)
        {
            DataValue value = await ReadFederationPropertyAsync(
                session, proxy, XRegistry.BrowseNames.ExternalReference, ct).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out ExpandedNodeId reference), Is.True);
            return reference;
        }

        private static async ValueTask<DataValue> ReadFederationPropertyAsync(
            ISession session, NodeId proxy, string name, CancellationToken ct)
        {
            var browser = new Browser(session, new BrowserOptions
            {
                ReferenceTypeId = Ua.ReferenceTypeIds.HasProperty
            });
            var expectedName = new QualifiedName(name,
                (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri));
            ArrayOf<ReferenceDescription> references = await browser.BrowseAsync(proxy, ct).ConfigureAwait(false);
            ReferenceDescription property = references.ToArray()!.Single(
                reference => reference.BrowseName == expectedName);
            DataValue value = await session.ReadValueAsync(
                ExpandedNodeId.ToNodeId(property.NodeId, session.NamespaceUris), ct).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            return value;
        }

        private sealed class FederationProxyServer : ReferenceServer
        {
            /// <summary>
            /// Initializes a new <c>FederationProxyServer</c> instance.
            /// </summary>
            /// <param name="telemetry">The telemetry used to initialize the instance.</param>
            /// <param name="options">The x registry server options used to initialize the instance.</param>
            /// <param name="directory">The isolated fixture root.</param>
            public FederationProxyServer(ITelemetryContext telemetry, XRegistryServerOptions options, string directory)
                : base(telemetry)
            {
                m_factory = new FederationProxyFactory(options);
#if XREGISTRY_CLOUD436_REGISTRATION
                m_ownerFactory = new NativeOwnerFactory(options, Path.Combine(directory, "native-registry"));
                AddNodeManager(m_ownerFactory);
#else
                AddNodeManager(m_factory);
#endif
            }

            public NodeId ProxyNodeId(NamespaceTable namespaces)
            {
#if XREGISTRY_CLOUD436_REGISTRATION
                NodeId native = m_ownerFactory.Owner!.FindProxy().NodeId;
                return ExpandedNodeId.ToNodeId(
                    NodeId.ToExpandedNodeId(native, CurrentInstance.NamespaceUris), namespaces);
#else
                return new NodeId(XRegistryWellKnown.FederationProxyObject,
                    (ushort)namespaces.GetIndex(kFederationProxyNamespace));
#endif
            }

            public ResourceState FindProxy(NodeId nodeId)
            {
#if XREGISTRY_CLOUD436_REGISTRATION
                ResourceState proxy = m_ownerFactory.Owner!.FindProxy();
                Assert.That(proxy.NodeId, Is.EqualTo(nodeId));
                return proxy;
#else
                return (ResourceState)m_factory.Manager!.Find(nodeId)!;
#endif
            }

            public ValueTask RelocateAsync(string endpoint, IXRegistryFederationProvider provider, CancellationToken ct)
            {
#if XREGISTRY_CLOUD436_REGISTRATION
                m_ownerFactory.Owner!.AllowRelocation(endpoint);
#endif
                return m_factory.Manager!.UpdateEndpointAsync(endpoint, provider, ct);
            }

#if XREGISTRY_CLOUD436_REGISTRATION
            public async ValueTask MountProxyAsync(CancellationToken ct)
            {
                WotNativeFederationFixtureOwner owner = m_ownerFactory.Owner ??
                    throw new InvalidOperationException("The native Registration owner did not mount.");
                m_factory.Options.FederationProxyOwner = owner;
                LifecycleResult publication;
                try
                {
                    publication = await NodeManagerLifecycle.ApplyAsync([LifecycleChange.Add(m_factory)], ct)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException failure) when (failure.StatusCode == StatusCodes.BadSecurityChecksFailed)
                {
                    await owner.AssertUnpublishedAsync(ct).ConfigureAwait(false);
                    throw;
                }
                Assert.That(publication.CleanupFailure, Is.Null);
                Assert.That(publication.Registrations[0].TryGetRegistration(out _), Is.True);
            }

            private sealed class NativeOwnerFactory(XRegistryServerOptions options, string directory)
                : Ua.Server.IAsyncNodeManagerFactory
            {
                public ArrayOf<string> NamespacesUris => [options.RegistryNamespaceUri,
                    XRegistryWellKnown.XRegistryNamespaceUri];

                public WotNativeFederationFixtureOwner? Owner { get; private set; }

                public ValueTask<Ua.Server.IAsyncNodeManager> CreateAsync(
                    INodeProviderContext context, ApplicationConfiguration configuration,
                    CancellationToken ct = default)
                {
                    ct.ThrowIfCancellationRequested();
                    Owner = new WotNativeFederationFixtureOwner(context, configuration, options, directory);
                    return new ValueTask<Ua.Server.IAsyncNodeManager>(Owner);
                }
            }

            private readonly NativeOwnerFactory m_ownerFactory;
#else
            public ValueTask MountProxyAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                _ = m_factory.Manager ?? throw new InvalidOperationException("The legacy proxy did not mount.");
                return default;
            }
#endif

            private readonly FederationProxyFactory m_factory;
        }

        private sealed class FederationProxyFactory : Ua.Server.IAsyncNodeManagerFactory
        {
            /// <summary>
            /// Initializes a new <c>FederationProxyFactory</c> instance.
            /// </summary>
            /// <param name="options">The x registry server options used to initialize the instance.</param>
            public FederationProxyFactory(XRegistryServerOptions options)
            {
                m_options = options;
            }

            public ArrayOf<string> NamespacesUris => [kFederationProxyNamespace];

            public XRegistryServerOptions Options => m_options;

            /// <summary>
            /// Gets or sets the manager for <c>FederationProxyFactory</c>.
            /// </summary>
            public XRegistryFederationNodeManager? Manager { get; private set; }

            /// <summary>
            /// Creates the node manager for the server.
            /// </summary>
            /// <param name="server">The server internal.</param>
            /// <param name="configuration">The application configuration.</param>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public ValueTask<Ua.Server.IAsyncNodeManager> CreateAsync(
                Ua.Server.INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Manager = new XRegistryFederationNodeManager(server, configuration, m_options);
                return new ValueTask<Ua.Server.IAsyncNodeManager>(Manager);
            }

            private readonly XRegistryServerOptions m_options;
        }

        private sealed class FederationContentLookupFactory
            : Ua.Server.IAsyncNodeManagerFactory, IResourceContentIdProvider
        {
            /// <summary>
            /// Initializes a new <c>FederationContentLookupFactory</c> instance.
            /// </summary>
            /// <param name="document">The document used to initialize the instance.</param>
            public FederationContentLookupFactory(ByteString document)
            {
                m_document = document;
            }

            public ArrayOf<string> NamespacesUris => [kFederationContentNamespace];

            /// <summary>
            /// Creates the node manager for the server.
            /// </summary>
            /// <param name="server">The server internal.</param>
            /// <param name="configuration">The application configuration.</param>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public ValueTask<Ua.Server.IAsyncNodeManager> CreateAsync(
                Ua.Server.INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ValueTask<Ua.Server.IAsyncNodeManager>(new XRegistryFastPathNodeManager(
                    server, configuration, new XRegistryServerOptions
                    {
                        RegistryNamespaceUri = kFederationContentNamespace,
                        PublishSeedResource = true,
                        SeedDocument = m_document,
                        ContentIdProvider = this
                    }));
            }

            public ByteString ComputeContentId(string format, ReadOnlySpan<byte> document)
            {
                return ByteString.From(document.ToArray());
            }

            public string? GetAlgorithm(string format)
            {
                return "test";
            }

            private readonly ByteString m_document;
        }

        private const string kFederationProxyNamespace = "urn:opcua:tests:federation:proxy";
        private const string kFederationContentNamespace = "urn:opcua:tests:federation:content";
    }
}
