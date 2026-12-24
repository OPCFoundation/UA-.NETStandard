// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Client;
using Opc.Ua.WotCon.Server;
using Opc.Ua.WotCon.Server.Registry;
using Opc.Ua.XRegistry;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Contains tests for WoT atomic publication native.
    /// </summary>
    public sealed partial class WotAtomicPublicationNativeTests
    {
        /// <summary>
        /// Verifies that client discovers implicit registry group and resource without mutation.
        /// </summary>
        [Test]
        public async Task ClientDiscoversImplicitRegistryGroupAndResourceWithoutMutation()
        {
            WotResource resource = await AddClientDiscoveryResourceAsync().ConfigureAwait(false);
            long generation = m_registry.Current.Generation;

            WotRegistryClient client = await WotRegistryClient.ForServerAsync(
                m_session, NUnitTelemetryContext.Create()).ConfigureAwait(false);
            WotRegistryGroupClient group = await client.OpenGroupAsync(resource.GroupId).ConfigureAwait(false);
            Assert.That(group.GroupId, Is.EqualTo(WotRegistryClient.ThingDescriptionsGroupId));
            Assert.That(group.Kind, Is.EqualTo(WoTDocumentKindEnum.ThingDescription));
            WotRegistryResourceClient opened = await group.OpenResourceAsync(resource.ResourceId).ConfigureAwait(false);
            Assert.That(opened.ResourceNodeId, Is.EqualTo(ResourceId(resource)));
            ByteString downloaded = await opened.DownloadAsync().ConfigureAwait(false);
            Assert.That(downloaded.ToArray(), Is.EqualTo(TestMaterialization.Td("urn:implicit-client-resource")));
            Assert.That(m_registry.Current.Generation, Is.EqualTo(generation));
            Assert.That(m_coordinator.Generation, Is.Zero);
            Assert.That(m_registry.Current.FindResourceByXid(resource.Xid)!.ActiveVersionId, Is.Null.Or.Empty);
        }

        /// <summary>
        /// Verifies that native registry exposes its declared hierarchy.
        /// </summary>
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        public async Task NativeRegistryExposesItsDeclaredHierarchy(int level)
        {
            WotResource resource = await AddClientDiscoveryResourceAsync().ConfigureAwait(false);
            WotRegistryClient client = await WotRegistryClient.ForServerAsync(
                m_session, NUnitTelemetryContext.Create()).ConfigureAwait(false);
            ushort ns = client.RegistryNodeId.NamespaceIndex;
            ushort xreg = m_session.NamespaceUris.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
            var group = new NodeId($"WoTRegistry/groups/{resource.GroupId}", ns);
            NodeId logical = ResourceId(resource);
            NodeId groups = await FindChildAsync(
                client.RegistryNodeId, Ua.ReferenceTypeIds.Organizes, new QualifiedName("ThingDescriptionGroups", ns))
                .ConfigureAwait(false);
            NodeId resources = level < 2 ? NodeId.Null : await FindChildAsync(
                group, Ua.ReferenceTypeIds.Organizes, new QualifiedName("ThingDescriptions", ns)).ConfigureAwait(false);
            NodeId versions = NodeId.Null;
            if (level >= 4)
            {
                versions = await FindChildAsync(
                    logical, Ua.ReferenceTypeIds.HasComponent, new QualifiedName("Versions", xreg))
                    .ConfigureAwait(false);
            }
            var version = new NodeId(
                $"WoTRegistry/groups/{resource.GroupId}/resources/{resource.ResourceId}/versions/v1", ns);
            (NodeId parent, NodeId child, NodeId referenceType) = level switch
            {
                0 => (client.RegistryNodeId, groups, Ua.ReferenceTypeIds.Organizes),
                1 => (groups, group, Ua.ReferenceTypeIds.Organizes),
                2 => (group, resources, Ua.ReferenceTypeIds.Organizes),
                3 => (resources, logical, Ua.ReferenceTypeIds.Organizes),
                4 => (logical, versions, Ua.ReferenceTypeIds.HasComponent),
                _ => (versions, version, Ua.ReferenceTypeIds.Organizes)
            };
            (_, _, ArrayOf<ReferenceDescription> forward) = await m_session.BrowseAsync(
                null, null, parent, 0, BrowseDirection.Forward, referenceType, false,
                (uint)NodeClass.Object, CancellationToken.None).ConfigureAwait(false);
            Assert.That(forward.ToList().Count(reference =>
                ExpandedNodeId.ToNodeId(reference.NodeId, m_session.NamespaceUris) == child), Is.EqualTo(1),
                "The declared forward hierarchy must exist independently of HasNotifier.");
            (_, _, ArrayOf<ReferenceDescription> inverse) = await m_session.BrowseAsync(
                null, null, child, 0, BrowseDirection.Inverse, referenceType, false,
                (uint)NodeClass.Object, CancellationToken.None).ConfigureAwait(false);
            Assert.That(inverse.ToList().Count(reference =>
                ExpandedNodeId.ToNodeId(reference.NodeId, m_session.NamespaceUris) == parent), Is.EqualTo(1),
                "The child must identify its actual containing parent through the same reference type.");
            QualifiedName qualifiedEntry = level switch
            {
                1 => new QualifiedName(resource.GroupId, xreg),
                3 => new QualifiedName(resource.ResourceId, xreg),
                5 => new QualifiedName("v1", xreg),
                _ => default
            };
            if (!qualifiedEntry.IsNull)
            {
                Assert.That(await FindChildAsync(parent, referenceType, qualifiedEntry).ConfigureAwait(false),
                    Is.EqualTo(child));
            }

            async Task<NodeId> FindChildAsync(NodeId owner, NodeId referenceType, QualifiedName name)
            {
                (_, _, ArrayOf<ReferenceDescription> entries) = await m_session.BrowseAsync(
                    null, null, owner, 0, BrowseDirection.Forward, referenceType, false,
                    (uint)NodeClass.Object, CancellationToken.None).ConfigureAwait(false);
                ReferenceDescription[] matches = entries.ToList().Where(reference => reference.BrowseName == name)
                    .ToArray();
                Assert.That(matches, Has.Length.EqualTo(1), $"{name} must have exactly one qualified owner edge.");
                return ExpandedNodeId.ToNodeId(matches[0].NodeId, m_session.NamespaceUris);
            }
        }

        private async Task<WotResource> AddClientDiscoveryResourceAsync()
        {
            await m_server.NodeManagerLifecycle.ApplyAsync([LifecycleChange.Add(new WotRegistryNodeManagerFactory(
                new WotRegistryServerOptions
                {
                    AutoRefresh = false,
                    ManagementAccess = new WotManagementAccessPolicy
                    {
                        MinimumSecurityMode = MessageSecurityMode.None,
                        AllowAnonymous = true,
                        RequiredRoleId = Ua.ObjectIds.WellKnownRole_Anonymous
                    }
                }, m_registry, m_coordinator))]).ConfigureAwait(false);
            WotResource resource = await AddAsync("implicit-client-resource").ConfigureAwait(false);
            await AwaitStockRegistryProjectionAsync().ConfigureAwait(false);
            await m_session.FetchNamespaceTablesAsync().ConfigureAwait(false);
            return resource;
        }
    }
}
