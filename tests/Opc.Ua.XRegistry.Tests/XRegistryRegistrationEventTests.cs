// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    [TestFixture]
    [Category("XRegistry")]
    public sealed partial class XRegistryRegistrationEventTests
    {
        [Test]
        public async Task RecursiveGroupDeleteReportsLeavesBeforeContainersAsync()
        {
            (
                XRegistryRegistrationNodeManager nodeManager,
                RegistryState registry,
                _) = await CreateAddressSpaceAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager manager = nodeManager;
            var events = new List<BaseEventState>();
            registry.OnReportEvent = (_, _, target) =>
            {
                if (target is BaseEventState evt)
                {
                    events.Add(evt);
                }
            };
            CreateGroupMethodStateResult groupResult = await manager.OnCreateGroupAsync(
                manager.SystemContext,
                null!,
                registry.NodeId,
                "schemas",
                CancellationToken.None).ConfigureAwait(false);
            var group = (GroupState)manager.Find(groupResult.GroupNodeId)!;
            CreateResourceMethodStateResult first = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.NodeId,
                "pump",
                "v1",
                false,
                CancellationToken.None).ConfigureAwait(false);
            CreateResourceMethodStateResult second = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.NodeId,
                "pump",
                "v2",
                false,
                CancellationToken.None).ConfigureAwait(false);
            var v1 = (ResourceState)manager.Find(first.ResourceNodeId)!;
            var v2 = (ResourceState)manager.Find(second.ResourceNodeId)!;
            ResourceState logical = LogicalResourceOf(v1);
            bool deletedNodeReported = false;
            v1.OnReportEvent += (_, _, _) => deletedNodeReported = true;
            v2.OnReportEvent += (_, _, _) => deletedNodeReported = true;
            events.Clear();

            DeleteMethodStateResult deleted = await manager.OnDeleteGroupAsync(
                group,
                group.Epoch!.Value).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(deleted.ServiceResult), Is.True);
                Assert.That(events.Select(evt => evt.GetType()).ToArray(), Is.EqualTo(
                [
                    typeof(VersionDeletedEventState),
                    typeof(VersionDeletedEventState),
                    typeof(ResourceDeletedEventState),
                    typeof(GroupDeletedEventState),
                    typeof(RegistryUpdatedEventState)
                ]));
                Assert.That(events.Select(evt => evt.Time!.Value).Distinct().ToArray(),
                    Has.Length.EqualTo(1));
                Assert.That(events.OfType<VersionDeletedEventState>()
                    .Select(evt => evt.SourceNode!.Value).ToArray(),
                    Is.EquivalentTo([v1.NodeId, v2.NodeId]));
                Assert.That(events.OfType<ResourceDeletedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(logical.NodeId));
                Assert.That(events.OfType<GroupDeletedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(group.NodeId));
                Assert.That(deletedNodeReported, Is.False);
            });
        }

        [Test]
        public async Task RegistrationLifecycleEmitsCoalescedNativeEventsAsync()
        {
            (
                XRegistryRegistrationNodeManager nodeManager,
                RegistryState registry,
                Dictionary<NodeId, IList<IReference>> externalReferences) =
                await CreateAddressSpaceAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager manager = nodeManager;
            var events = new List<BaseEventState>();
            registry.OnReportEvent = (_, _, target) =>
            {
                if (target is BaseEventState evt)
                {
                    events.Add(evt);
                }
            };
            Assert.Multiple(() =>
            {
                Assert.That(registry.EventNotifier,
                    Is.EqualTo(EventNotifiers.SubscribeToEvents));
                Assert.That(registry.EventSourceUrl!.Value,
                    Is.EqualTo("https://registry.example.test"));
                Assert.That(externalReferences[Ua.ObjectIds.Server].Any(reference =>
                    reference.ReferenceTypeId == ReferenceTypeIds.HasNotifier &&
                    !reference.IsInverse &&
                    reference.TargetId == registry.NodeId), Is.True);
            });

            CreateGroupMethodStateResult groupResult = await manager.OnCreateGroupAsync(
                manager.SystemContext,
                null!,
                registry.NodeId,
                "schemas",
                CancellationToken.None).ConfigureAwait(false);
            var group = (GroupState)manager.Find(groupResult.GroupNodeId)!;
            Assert.That(events.Select(evt => evt.GetType()), Is.EquivalentTo(
            [
                typeof(GroupCreatedEventState),
                typeof(RegistryUpdatedEventState)
            ]));
            Assert.Multiple(() =>
            {
                Assert.That(events.OfType<GroupCreatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(group.NodeId));
                Assert.That(events.OfType<RegistryUpdatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(registry.NodeId));
            });
            events.Clear();

            CreateResourceMethodStateResult first = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.NodeId,
                "pump",
                "v1",
                false,
                CancellationToken.None).ConfigureAwait(false);
            var v1 = (ResourceState)manager.Find(first.ResourceNodeId)!;
            ResourceState logical = LogicalResourceOf(v1);
            Assert.Multiple(() =>
            {
                Assert.That(events.Select(evt => evt.GetType()), Is.EquivalentTo(
                [
                    typeof(ResourceCreatedEventState),
                    typeof(VersionCreatedEventState),
                    typeof(GroupUpdatedEventState)
                ]));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(logical.MetaEpoch!.Value, Is.EqualTo(1u));
                Assert.That(v1.MetaEpoch, Is.Null);
#else
                Assert.That(v1.MetaEpoch!.Value, Is.EqualTo(1u));
#endif
                Assert.That(
                    events.Select(evt => evt.Time!.Value).Distinct().ToArray(),
                    Has.Length.EqualTo(1));
                Assert.That(events.OfType<ResourceCreatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(logical.NodeId));
                Assert.That(events.OfType<VersionCreatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(v1.NodeId));
            });
            events.Clear();

            GetOrCreateResourceMethodStateResult existing =
                await manager.OnGetOrCreateResourceAsync(
                    manager.SystemContext,
                    null!,
                    group.NodeId,
                    "pump",
                    "v1",
                    false,
                    CancellationToken.None).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(existing.Created, Is.False);
                Assert.That(events, Is.Empty);
            });

            CreateResourceMethodStateResult second = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.NodeId,
                "pump",
                "v2",
                true,
                CancellationToken.None).ConfigureAwait(false);
            var v2 = (ResourceState)manager.Find(second.ResourceNodeId)!;
            Assert.Multiple(() =>
            {
                Assert.That(events.Select(evt => evt.GetType()), Is.EquivalentTo(
                [
                    typeof(VersionCreatedEventState),
                    typeof(ResourceUpdatedEventState)
                ]));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(logical.MetaEpoch!.Value, Is.EqualTo(2u));
                Assert.That(v1.MetaEpoch, Is.Null);
                Assert.That(v2.MetaEpoch, Is.Null);
#else
                Assert.That(v1.MetaEpoch!.Value, Is.EqualTo(2u));
                Assert.That(v2.MetaEpoch!.Value, Is.EqualTo(2u));
#endif
                Assert.That(events.OfType<ResourceUpdatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(logical.NodeId));
                Assert.That(events.OfType<VersionCreatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(v2.NodeId));
            });
            events.Clear();

            await v2.Write!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                v2.Write,
                v2.NodeId,
                second.FileHandle,
                ByteString.From([1, 2, 3])).ConfigureAwait(false);
            await v2.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                v2.Close,
                v2.NodeId,
                second.FileHandle).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(events.Select(evt => evt.GetType()), Is.EquivalentTo(
                [
                    typeof(VersionUpdatedEventState),
                    typeof(ResourceUpdatedEventState)
                ]));
                var versionUpdated = (VersionUpdatedEventState)events.Single(
                    evt => evt is VersionUpdatedEventState);
#if XREGISTRY_CLOUD436_REGISTRATION
                Cloud436EventAssertions.HasNoChangedChild(manager.SystemContext, versionUpdated);
                Assert.That(versionUpdated.Epoch!.Value, Is.EqualTo(v2.Epoch!.Value));
                Assert.That(versionUpdated.Subject!.Value, Is.EqualTo(v2.Xid!.Value));
                Assert.That(versionUpdated.TxId, Is.Null);
#else
                Assert.That(versionUpdated.Changed!.Value, Is.EqualTo(s_versionChanged));
                Assert.That(versionUpdated.CorrelationId, Is.Null);
#endif
                Assert.That(versionUpdated.SourceNode!.Value, Is.EqualTo(v2.NodeId));
                Assert.That(events.OfType<ResourceUpdatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(logical.NodeId));
            });
            events.Clear();

            GetOrCreateResourceMethodStateResult cleanHandle =
                await manager.OnGetOrCreateResourceAsync(
                    manager.SystemContext,
                    null!,
                    group.NodeId,
                    "pump",
                    "v2",
                    true,
                    CancellationToken.None).ConfigureAwait(false);
            await v2.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                v2.Close,
                v2.NodeId,
                cleanHandle.FileHandle).ConfigureAwait(false);
            Assert.That(events, Is.Empty);

            bool v2ReportedDeletedVersion = false;
            v2.OnReportEvent += (_, _, target) =>
                v2ReportedDeletedVersion |= target is VersionDeletedEventState;
            bool logicalReportedDeletedVersion = false;
            logical.OnReportEvent += (_, _, target) =>
                logicalReportedDeletedVersion |= target is VersionDeletedEventState;
            string? deletedVersionSourceName = v1.DisplayName.Text;
            DeleteMethodStateResult deletedOne = await manager.OnDeleteResourceAsync(v1, 1)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(deletedOne.ServiceResult), Is.True);
                Assert.That(events.Select(evt => evt.GetType()), Is.EquivalentTo(
                [
                    typeof(VersionDeletedEventState),
                    typeof(ResourceUpdatedEventState)
                ]));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(logical.MetaEpoch!.Value, Is.EqualTo(3u));
                Assert.That(v2.MetaEpoch, Is.Null);
#else
                Assert.That(v2.MetaEpoch!.Value, Is.EqualTo(3u));
#endif
                VersionDeletedEventState deletedVersion =
                    events.OfType<VersionDeletedEventState>().Single();
                Assert.That(deletedVersion.SourceNode!.Value, Is.EqualTo(v1.NodeId));
                Assert.That(deletedVersion.SourceName!.Value, Is.EqualTo(deletedVersionSourceName));
                Assert.That(events.OfType<ResourceUpdatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(logical.NodeId));
                Assert.That(v2ReportedDeletedVersion, Is.False);
                Assert.That(logicalReportedDeletedVersion, Is.True);
            });
            events.Clear();

            DeleteMethodStateResult stale = await manager.OnDeleteResourceAsync(v2, 1)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(stale.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(events, Is.Empty);
            });

            DeleteMethodStateResult deletedLast = await manager.OnDeleteResourceAsync(
                v2,
                v2.Epoch!.Value).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(deletedLast.ServiceResult), Is.True);
                Assert.That(events.Select(evt => evt.GetType()), Is.EquivalentTo(
                [
                    typeof(VersionDeletedEventState),
                    typeof(ResourceDeletedEventState),
                    typeof(GroupUpdatedEventState)
                ]));
                Assert.That(events.OfType<VersionDeletedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(v2.NodeId));
                Assert.That(events.OfType<ResourceDeletedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(logical.NodeId));
                Assert.That(events.OfType<GroupUpdatedEventState>().Single().SourceNode!.Value,
                    Is.EqualTo(group.NodeId));
            });
        }

        [Test]
        public async Task ByteIdenticalCloseLeavesVersionFieldsAndEventsUnchangedAsync()
        {
            (
                XRegistryRegistrationNodeManager nodeManager,
                RegistryState registry,
                _) = await CreateAddressSpaceAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager manager = nodeManager;
            var events = new List<BaseEventState>();
            registry.OnReportEvent = (_, _, target) =>
            {
                if (target is BaseEventState evt)
                {
                    events.Add(evt);
                }
            };
            CreateGroupMethodStateResult group = await manager.OnCreateGroupAsync(
                manager.SystemContext,
                null!,
                registry.NodeId,
                "schemas",
                CancellationToken.None).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.GroupNodeId,
                "pump",
                "v1",
                true,
                CancellationToken.None).ConfigureAwait(false);
            var resource = (ResourceState)manager.Find(created.ResourceNodeId)!;
            byte[] document = [1, 2, 3];
            await resource.Write!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                resource.Write,
                resource.NodeId,
                created.FileHandle,
                ByteString.From(document)).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                resource.Close,
                resource.NodeId,
                created.FileHandle).ConfigureAwait(false);
            uint epoch = resource.Epoch!.Value;
            DateTimeUtc modifiedAt = resource.ModifiedAt!.Value;
            events.Clear();

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                resource.Open,
                resource.NodeId,
                6).ConfigureAwait(false);
            await resource.Write!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                resource.Write,
                resource.NodeId,
                opened.FileHandle,
                ByteString.From(document)).ConfigureAwait(false);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                resource.Close,
                resource.NodeId,
                opened.FileHandle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
                Assert.That(resource.Epoch.Value, Is.EqualTo(epoch));
                Assert.That(resource.ModifiedAt.Value, Is.EqualTo(modifiedAt));
                Assert.That(events, Is.Empty);
            });
        }

        [Test]
        public async Task VersionAndResourceMetaLabelsHaveIndependentOwnershipAsync()
        {
            (
                XRegistryRegistrationNodeManager nodeManager,
                RegistryState registry,
                _) = await CreateAddressSpaceAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager manager = nodeManager;
            var events = new List<BaseEventState>();
            registry.OnReportEvent = (_, _, target) =>
            {
                if (target is BaseEventState evt)
                {
                    events.Add(evt);
                }
            };
            CreateGroupMethodStateResult group = await manager.OnCreateGroupAsync(
                manager.SystemContext,
                null!,
                registry.NodeId,
                "schemas",
                CancellationToken.None).ConfigureAwait(false);
            CreateResourceMethodStateResult first = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.GroupNodeId,
                "pump",
                "v1",
                false,
                CancellationToken.None).ConfigureAwait(false);
            CreateResourceMethodStateResult second = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.GroupNodeId,
                "pump",
                "v2",
                false,
                CancellationToken.None).ConfigureAwait(false);
            var v1 = (ResourceState)manager.Find(first.ResourceNodeId)!;
            var v2 = (ResourceState)manager.Find(second.ResourceNodeId)!;
            ResourceState logical = LogicalResourceOf(v1);
#if XREGISTRY_CLOUD436_REGISTRATION
            ResourceState metaOwner = logical;
#else
            ResourceState metaOwner = v1;
#endif
            DateTimeUtc metaCreatedAt = metaOwner.MetaCreatedAt!.Value;
            uint metaEpoch = metaOwner.MetaEpoch!.Value;
            events.Clear();

            AddAttributeMethodStateResult staleVersion =
                await v1.Labels!.AddAttribute!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext),
                    v1.Labels.AddAttribute,
                    v1.NodeId,
                    "version",
                    "stale",
                    v1.Epoch!.Value + 1).ConfigureAwait(false);
            AddAttributeMethodStateResult versionLabel =
                await v1.Labels.AddAttribute.OnCall!(
                    new NodeCallbackContext(manager.SystemContext),
                    v1.Labels.AddAttribute,
                    v1.NodeId,
                    "version",
                    "one",
                    v1.Epoch.Value).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    staleVersion.ServiceResult.StatusCode,
                    Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(ServiceResult.IsGood(versionLabel.ServiceResult), Is.True);
                Assert.That(v1.Epoch.Value, Is.EqualTo(2u));
                Assert.That(v2.Epoch!.Value, Is.EqualTo(1u));
                Assert.That(metaOwner.MetaEpoch.Value, Is.EqualTo(metaEpoch));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(v1.MetaLabels, Is.Null);
                Assert.That(v2.MetaLabels, Is.Null);
#else
                Assert.That(v2.MetaEpoch!.Value, Is.EqualTo(metaEpoch));
#endif
                Assert.That(events.Select(evt => evt.GetType()),
                    Is.EquivalentTo([typeof(VersionUpdatedEventState)]));
            });
            events.Clear();

            AddAttributeMethodStateResult staleMeta =
                await metaOwner.MetaLabels!.AddAttribute!.OnCall!(
                    new NodeCallbackContext(manager.SystemContext),
                    metaOwner.MetaLabels.AddAttribute,
                    metaOwner.NodeId,
                    "owner",
                    "stale",
                    metaEpoch + 1).ConfigureAwait(false);
            AddAttributeMethodStateResult metaLabel =
                await metaOwner.MetaLabels.AddAttribute.OnCall!(
                    new NodeCallbackContext(manager.SystemContext),
                    metaOwner.MetaLabels.AddAttribute,
                    metaOwner.NodeId,
                    "owner",
                    "plant-1",
                    metaEpoch).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    staleMeta.ServiceResult.StatusCode,
                    Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(ServiceResult.IsGood(metaLabel.ServiceResult), Is.True);
                Assert.That(metaOwner.MetaEpoch!.Value, Is.EqualTo(metaEpoch + 1));
                Assert.That(metaOwner.MetaCreatedAt!.Value, Is.EqualTo(metaCreatedAt));
                Assert.That(Label(manager.SystemContext, metaOwner.MetaLabels!, "owner"), Is.EqualTo("plant-1"));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(v1.MetaEpoch, Is.Null);
                Assert.That(v2.MetaEpoch, Is.Null);
                Assert.That(v1.MetaLabels, Is.Null);
                Assert.That(v2.MetaLabels, Is.Null);
#else
                Assert.That(v2.MetaEpoch!.Value, Is.EqualTo(metaEpoch + 1));
                Assert.That(v2.MetaCreatedAt!.Value, Is.EqualTo(metaCreatedAt));
                Assert.That(metaOwner.MetaModifiedAt!.Value, Is.EqualTo(v2.MetaModifiedAt!.Value));
                Assert.That(
                    Label(manager.SystemContext, v2.MetaLabels!, "owner"),
                    Is.EqualTo("plant-1"));
#endif
                Assert.That(v1.Epoch!.Value, Is.EqualTo(2u));
                Assert.That(v2.Epoch!.Value, Is.EqualTo(1u));
                ResourceUpdatedEventState resourceUpdated =
                    events.OfType<ResourceUpdatedEventState>().Single();
                Assert.That(resourceUpdated.SourceNode!.Value, Is.EqualTo(logical.NodeId));
#if XREGISTRY_CLOUD436_REGISTRATION
                Cloud436EventAssertions.HasNoChangedChild(manager.SystemContext, resourceUpdated);
                Assert.That(resourceUpdated.MetaEpoch!.Value, Is.EqualTo(logical.MetaEpoch!.Value));
                Assert.That(resourceUpdated.Subject!.Value, Is.EqualTo(logical.Xid!.Value));
#else
                Assert.That(resourceUpdated.Changed!.Value, Is.EqualTo(s_metaChanged));
#endif
            });
        }

        [Test]
        public async Task EventsDisabledStillAdvanceCanonicalEpochsAsync()
        {
            (
                XRegistryRegistrationNodeManager nodeManager,
                RegistryState registry,
                _) = await CreateAddressSpaceAsync(eventsEnabled: false).ConfigureAwait(false);
            using XRegistryRegistrationNodeManager manager = nodeManager;
            uint registryEpoch = registry.Epoch!.Value;
            CreateGroupMethodStateResult groupResult = await manager.OnCreateGroupAsync(
                manager.SystemContext,
                null!,
                registry.NodeId,
                "schemas",
                CancellationToken.None).ConfigureAwait(false);
            var group = (GroupState)manager.Find(groupResult.GroupNodeId)!;
            CreateResourceMethodStateResult first = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.NodeId,
                "pump",
                "v1",
                false,
                CancellationToken.None).ConfigureAwait(false);
            CreateResourceMethodStateResult second = await manager.OnCreateResourceAsync(
                manager.SystemContext,
                null!,
                group.NodeId,
                "pump",
                "v2",
                false,
                CancellationToken.None).ConfigureAwait(false);
            var v1 = (ResourceState)manager.Find(first.ResourceNodeId)!;
            var v2 = (ResourceState)manager.Find(second.ResourceNodeId)!;
#if XREGISTRY_CLOUD436_REGISTRATION
            ResourceState metaOwner = LogicalResourceOf(v1);
#else
            ResourceState metaOwner = v1;
#endif

            await v1.Labels!.AddAttribute!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                v1.Labels.AddAttribute,
                v1.NodeId,
                "version",
                "one",
                v1.Epoch!.Value).ConfigureAwait(false);
            await metaOwner.MetaLabels!.AddAttribute!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                metaOwner.MetaLabels.AddAttribute,
                metaOwner.NodeId,
                "owner",
                "plant-1",
                metaOwner.MetaEpoch!.Value).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(registry.Epoch.Value, Is.EqualTo(registryEpoch + 1));
                Assert.That(group.Epoch!.Value, Is.EqualTo(2u));
                Assert.That(v1.Epoch.Value, Is.EqualTo(2u));
                Assert.That(v2.Epoch!.Value, Is.EqualTo(1u));
                Assert.That(metaOwner.MetaEpoch.Value, Is.EqualTo(3u));
#if XREGISTRY_CLOUD436_REGISTRATION
                Assert.That(v1.MetaEpoch, Is.Null);
                Assert.That(v2.MetaEpoch, Is.Null);
#else
                Assert.That(v2.MetaEpoch!.Value, Is.EqualTo(3u));
#endif
                Assert.That(metaOwner.MetaCreatedAt, Is.Not.Null);
                Assert.That(metaOwner.MetaModifiedAt, Is.Not.Null);
                Assert.That(metaOwner.MetaLabels, Is.Not.Null);
            });
        }

        private static async Task<(
            XRegistryRegistrationNodeManager Manager,
            RegistryState Registry,
            Dictionary<NodeId, IList<IReference>> ExternalReferences)> CreateAddressSpaceAsync(
            bool eventsEnabled = true)
        {
            var options = new XRegistryServerOptions
            {
                EventsEnabled = eventsEnabled,
                EventSourceUrl = "https://registry.example.test",
                ContentIdProvider = new XRegistryServerTestHarness.FakeContentIdProvider()
            };
            Mock<IServerInternal> server =
                XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri);
            var manager = new RegistrationTestOwner(server.Object.AsNodeProviderContext(), null!, options);
            var externalReferences = new Dictionary<NodeId, IList<IReference>>();
            await manager.CreateAddressSpaceAsync(
                externalReferences,
                CancellationToken.None).ConfigureAwait(false);
            ushort ns = (ushort)manager.SystemContext.NamespaceUris.GetIndex(
                XRegistryWellKnown.XRegistryNamespaceUri);
            var registry = (RegistryState)manager.Find(
                new NodeId(XRegistryWellKnown.RegistryObject, ns))!;
            return (manager, registry, externalReferences);
        }

        private static string? Label(
            ISystemContext context,
            AttributesState labels,
            string key)
        {
            var children = new List<BaseInstanceState>();
            labels.GetChildren(context, children);
            return children.OfType<PropertyState<string>>()
                .FirstOrDefault(child =>
                    string.Equals(child.BrowseName.Name, key, System.StringComparison.Ordinal))?
                .Value;
        }

#if !XREGISTRY_CLOUD436_REGISTRATION
        private static readonly string[] s_versionChanged =
            ["epoch", "modifiedat", "resource"];

        private static readonly string[] s_metaChanged =
            ["meta.epoch", "meta.labels", "meta.modifiedat"];
#endif
    }
}
