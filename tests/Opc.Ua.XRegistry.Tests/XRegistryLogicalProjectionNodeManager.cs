// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Hosts the remote fixture via the native Registration manager and generated collection graph.
    /// </summary>
    internal sealed class XRegistryLogicalProjectionNodeManager(
        INodeProviderContext context, ApplicationConfiguration configuration, string groupId, string resourceId)
        : RegistrationTestOwner(context, configuration, new XRegistryServerOptions())
    {
        /// <summary>
        /// Gets the indexed native logical Resource used by the remote client fixture.
        /// </summary>
        public ResourceState? LogicalResource { get; private set; }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition.OnActivated((_, ct) => CreateNativeGraphAsync(ct));
        }

        private async ValueTask CreateNativeGraphAsync(CancellationToken ct)
        {
            ushort ns = (ushort)SystemContext.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var rootId = new NodeId(XRegistryWellKnown.RegistryObject, ns);
            var root = (RegistryState)Find(rootId)!;
            var call = new NodeCallbackContext(SystemContext, ct);
            CreateGroupMethodStateResult createdGroup = await root.CreateGroup!.OnCall!(
                call, root.CreateGroup, rootId, groupId).ConfigureAwait(false);
            Assert.That(createdGroup.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var group = (GroupState)Find(createdGroup.GroupNodeId)!;
            CreateResourceMethodStateResult createdResource = await group.CreateResource!.OnCall!(
                call, group.CreateResource, group.NodeId, resourceId, "1", false).ConfigureAwait(false);
            Assert.That(createdResource.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var exact = (ResourceState)Find(createdResource.ResourceNodeId)!;
            Assert.That(exact.Parent, Is.TypeOf<ResourceVersionsState>());
            LogicalResource = (ResourceState)((ResourceVersionsState)exact.Parent!).Parent!;
            Assert.That(LogicalResource.Parent, Is.TypeOf<ResourceCollectionState>());
            var resources = (ResourceCollectionState)LogicalResource.Parent!;
            Assert.That(resources.Parent, Is.SameAs(group));
            Assert.That(group.Parent, Is.TypeOf<GroupCollectionState>());
            Assert.That(((GroupCollectionState)group.Parent!).Parent, Is.SameAs(root));
        }
    }
}
