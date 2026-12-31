// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Verifies the model's <c>AttributesType</c> Methods, which the server binds on the
    /// <c>Labels</c> Object of the registry, of every group and of every resource.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class XRegistryAttributeTests
    {
        [Test]
        public async Task TheRegistryExposesTheAttributeMethodsAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);

            Assert.Multiple(() =>
            {
                Assert.That(registry.Labels, Is.Not.Null);
                Assert.That(registry.Labels!.AddAttribute, Is.Not.Null);
                Assert.That(registry.Labels!.RemoveAttribute, Is.Not.Null);
            });
        }

        [Test]
        public async Task GroupsAndResourcesExposeTheAttributeMethodsAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);

            CreateGroupMethodStateResult group = await nm
                .OnCreateGroupAsync(nm.SystemContext, null!, RegistrationTestOwner.RootId(nm),
                    "labelled", CancellationToken.None)
                .ConfigureAwait(false);
            CreateResourceMethodStateResult resource = await nm
                .OnCreateResourceAsync(
                    nm.SystemContext, null!, group.GroupNodeId, "r1", "1", false, CancellationToken.None)
                .ConfigureAwait(false);

            var groupState = (GroupState?)nm.Find(group.GroupNodeId);
            var resourceState = (ResourceState?)nm.Find(resource.ResourceNodeId);
            ResourceState metadataOwner = MetadataOwner(resourceState!);
            Assert.Multiple(() =>
            {
                Assert.That(groupState!.Labels!.AddAttribute, Is.Not.Null);
                Assert.That(groupState.Labels!.RemoveAttribute, Is.Not.Null);
                Assert.That(resourceState!.Labels!.AddAttribute, Is.Not.Null);
                Assert.That(resourceState.Labels!.RemoveAttribute, Is.Not.Null);
                Assert.That(metadataOwner.MetaLabels!.AddAttribute, Is.Not.Null);
                Assert.That(metadataOwner.MetaLabels!.RemoveAttribute, Is.Not.Null);
                Assert.That(metadataOwner.MetaCreatedAt, Is.Not.Null);
                Assert.That(metadataOwner.MetaModifiedAt, Is.Not.Null);
            });
        }

        [Test]
        public async Task AddAttributePublishesTheLabelAndBumpsTheEpochAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            uint epoch = registry.Epoch!.Value;

            AddAttributeMethodStateResult result = await AddAsync(nm, registry, "owner", "plant-1", epoch)
                .ConfigureAwait(false);

            PropertyState<string>? label = FindLabel(nm, registry, "owner");
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(label, Is.Not.Null);
                Assert.That(label!.Value, Is.EqualTo("plant-1"));
                Assert.That(registry.Epoch!.Value, Is.EqualTo(epoch + 1),
                    "A label change mutates the node, so the epoch has to advance.");
                Assert.That(nm.Find(label.NodeId), Is.Not.Null,
                    "The label is addressable, not just an in-memory child.");
            });
        }

        [Test]
        public async Task AddAttributeReplacesAnExistingLabelAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);

            await AddAsync(nm, registry, "owner", "plant-1", registry.Epoch!.Value).ConfigureAwait(false);
            AddAttributeMethodStateResult second =
                await AddAsync(nm, registry, "owner", "plant-2", registry.Epoch!.Value).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(second.ServiceResult), Is.True);
                Assert.That(FindLabel(nm, registry, "owner")!.Value, Is.EqualTo("plant-2"));
            });
        }

        [TestCase("registry")]
        [TestCase("group")]
        [TestCase("version")]
        [TestCase("meta")]
        public async Task AddAttributeCannotShadowFixedManagementMethodAsync(string owner)
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (AttributesState labels, PropertyState<uint> epoch) = await LabelsOfAsync(nm, owner)
                .ConfigureAwait(false);
            MethodState fixedMethod = labels.AddAttribute!;
            uint before = epoch.Value;

            AddAttributeMethodStateResult added = await labels.AddAttribute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), labels.AddAttribute, labels.NodeId, "AddAttribute", "shadow", 0).ConfigureAwait(false);
            var children = new List<BaseInstanceState>();
            labels.GetChildren(nm.SystemContext, children);

            Assert.Multiple(() =>
            {
                Assert.That(added.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadBrowseNameDuplicated));
                Assert.That(nm.Find(fixedMethod.NodeId), Is.SameAs(fixedMethod));
                Assert.That(children.FindAll(child => child.BrowseName == fixedMethod.BrowseName),
                    Has.Count.EqualTo(1));
                Assert.That(epoch.Value, Is.EqualTo(before));
            });
        }

        [TestCase("registry")]
        [TestCase("group")]
        [TestCase("version")]
        [TestCase("meta")]
        public async Task DynamicLabelsCannotReplaceOrRemoveFixedMetadataAsync(string owner)
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (AttributesState labels, PropertyState<uint> epoch) = await LabelsOfAsync(nm, owner)
                .ConfigureAwait(false);
            PropertyState<string> fixedMetadata = PropertyState<string>.With<VariantBuilder>(labels, "fixed");
            fixedMetadata.NodeId = new NodeId("fixed-metadata", NamespaceIndex(nm));
            fixedMetadata.BrowseName = new QualifiedName("FixedMetadata", NamespaceIndex(nm));
            labels.AddChild(fixedMetadata);
            uint before = epoch.Value;

            AddAttributeMethodStateResult added = await labels.AddAttribute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), labels.AddAttribute, labels.NodeId, "FixedMetadata", "replacement", 0).ConfigureAwait(false);
            RemoveAttributeMethodStateResult removed = await labels.RemoveAttribute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), labels.RemoveAttribute, labels.NodeId, "FixedMetadata", 0).ConfigureAwait(false);
            AddAttributeMethodStateResult ordinary = await labels.AddAttribute.OnCall!(
                new NodeCallbackContext(nm.SystemContext), labels.AddAttribute, labels.NodeId, "owner", "plant-1", before).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(added.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadBrowseNameDuplicated));
                Assert.That(removed.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(ordinary.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(labels.FindChild(nm.SystemContext, fixedMetadata.BrowseName), Is.SameAs(fixedMetadata));
                Assert.That(fixedMetadata.Value, Is.EqualTo("fixed"));
                Assert.That(epoch.Value, Is.EqualTo(before + 1));
            });
        }

        [TestCase("registry")]
        [TestCase("group")]
        [TestCase("version")]
        [TestCase("meta")]
        public async Task IdenticalUpdatesAdvanceTheEpochButMissingRemovalsDoNotAsync(string owner)
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (AttributesState labels, PropertyState<uint> epoch) = await LabelsOfAsync(nm, owner)
                .ConfigureAwait(false);
            var context = new NodeCallbackContext(nm.SystemContext);
            AddAttributeMethodStateResult first = await labels.AddAttribute!.OnCall!(
                context, labels.AddAttribute, labels.NodeId, "owner", "plant-1", 0).ConfigureAwait(false);
            Assert.That(first.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            uint before = epoch.Value;

            AddAttributeMethodStateResult repeated = await labels.AddAttribute.OnCall!(
                context, labels.AddAttribute, labels.NodeId, "owner", "plant-1", before).ConfigureAwait(false);
            Assert.That(repeated.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(epoch.Value, Is.EqualTo(before + 1));
            AddAttributeMethodStateResult stale = await labels.AddAttribute.OnCall!(
                context, labels.AddAttribute, labels.NodeId, "owner", "plant-1", before).ConfigureAwait(false);
            RemoveAttributeMethodStateResult missing = await labels.RemoveAttribute!.OnCall!(
                context, labels.RemoveAttribute, labels.NodeId, "missing", before + 1).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(stale.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(missing.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(epoch.Value, Is.EqualTo(before + 1));
            });
        }

        [TestCase("registry")]
        [TestCase("group")]
        [TestCase("version")]
        [TestCase("meta")]
        public async Task LabelKeysCountScalarsAndRejectControlsWithoutRenamingAsync(string owner)
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync().ConfigureAwait(false);
            (AttributesState labels, PropertyState<uint> epoch) = await LabelsOfAsync(nm, owner)
                .ConfigureAwait(false);
            var context = new NodeCallbackContext(nm.SystemContext);
            string key = new string('x', 509) + " \U0001F600\u00a0";
            uint before = epoch.Value;
            AddAttributeMethodStateResult added = await labels.AddAttribute!.OnCall!(
                context, labels.AddAttribute, labels.NodeId, key, string.Empty, before).ConfigureAwait(false);
            Assert.That(added.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(epoch.Value, Is.EqualTo(before + 1));
            var name = new QualifiedName(key, NamespaceIndex(nm));
            var property = (PropertyState<string>)labels.FindChild(nm.SystemContext, name)!;
            Assert.That(property.BrowseName.Name, Is.EqualTo(key));
            var children = new List<BaseInstanceState>();
            labels.GetChildren(nm.SystemContext, children);

            string[] invalid = [key + "x", "\0", "a\u001fb", "\u007f", "\u0080", "\u009f", "\ud800", "\udfff"];
            foreach (string candidate in invalid)
            {
                AddAttributeMethodStateResult rejected = await labels.AddAttribute.OnCall!(
                    context, labels.AddAttribute, labels.NodeId, candidate, "changed", before + 1)
                    .ConfigureAwait(false);
                var after = new List<BaseInstanceState>();
                labels.GetChildren(nm.SystemContext, after);
                Assert.Multiple(() =>
                {
                    Assert.That(rejected.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                    Assert.That(after, Is.EquivalentTo(children));
                    Assert.That(labels.FindChild(nm.SystemContext, name), Is.SameAs(property));
                    Assert.That(property.Value, Is.Empty);
                    Assert.That(epoch.Value, Is.EqualTo(before + 1));
                });
            }
        }

        [Test]
        public async Task AddAttributeRejectsAnEmptyKeyAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);

            AddAttributeMethodStateResult result =
                await AddAsync(nm, registry, string.Empty, "v", registry.Epoch!.Value).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task AddAttributeRejectsAStaleEpochAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);

            AddAttributeMethodStateResult result =
                await AddAsync(nm, registry, "owner", "v", registry.Epoch!.Value + 5).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(FindLabel(nm, registry, "owner"), Is.Null);
            });
        }

        [Test]
        public async Task RemoveAttributeDropsTheLabelAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            await AddAsync(nm, registry, "owner", "plant-1", registry.Epoch!.Value).ConfigureAwait(false);
            NodeId labelNodeId = FindLabel(nm, registry, "owner")!.NodeId;

            RemoveAttributeMethodStateResult result =
                await RemoveAsync(nm, registry, "owner", registry.Epoch!.Value).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(FindLabel(nm, registry, "owner"), Is.Null);
                Assert.That(nm.Find(labelNodeId), Is.Null, "The label is unpublished from the address space.");
            });
        }

        [TestCase("AddAttribute")]
        [TestCase("RemoveAttribute")]
        public async Task RemoveAttributeCannotDeleteFixedManagementMethodsAsync(string key)
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            AttributesState labels = registry.Labels!;
            MethodState fixedMethod = key == "AddAttribute" ? labels.AddAttribute! : labels.RemoveAttribute!;
            uint epoch = registry.Epoch!.Value;

            RemoveAttributeMethodStateResult removed = await labels.RemoveAttribute!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), labels.RemoveAttribute, labels.NodeId, key, 0)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(removed.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(nm.Find(fixedMethod.NodeId), Is.SameAs(fixedMethod));
                Assert.That(registry.Epoch.Value, Is.EqualTo(epoch));
            });
        }

        [Test]
        public async Task RemoveAttributeChecksTheGuardBeforeReportingAnUnknownKeyAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);

            uint epoch = registry.Epoch!.Value;
            RemoveAttributeMethodStateResult stale = await RemoveAsync(nm, registry, "missing", epoch + 1)
                .ConfigureAwait(false);
            RemoveAttributeMethodStateResult missing = await RemoveAsync(nm, registry, "missing", epoch)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(stale.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(missing.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(registry.Epoch.Value, Is.EqualTo(epoch));
            });
        }

        [Test]
        public async Task GuardedLabelCallsRejectUnavailableCountersButZeroIsAValueAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync().ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            registry.Epoch!.Value = 0;
            AddAttributeMethodStateResult seeded = await AddAsync(nm, registry, "owner", "plant-1", 0)
                .ConfigureAwait(false);
            Assert.That(seeded.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(registry.Epoch.Value, Is.EqualTo(1u));
            bool changed = false;
            AddAttributeMethodStateResult added = await nm.OnAddAttributeAsync(
                registry.Labels!, null, "owner", "plant-2", 1, () => changed = true).ConfigureAwait(false);
            RemoveAttributeMethodStateResult removed = await nm.OnRemoveAttributeAsync(
                registry.Labels!, null, "owner", 1, () => changed = true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(added.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(removed.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(FindLabel(nm, registry, "owner")!.Value, Is.EqualTo("plant-1"));
                Assert.That(registry.Epoch.Value, Is.EqualTo(1u));
                Assert.That(changed, Is.False);
            });
        }

        [Test]
        public async Task LastLabelIncrementSucceedsButFurtherUpdatesCannotWrapAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync().ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            registry.Epoch!.Value = uint.MaxValue - 1;
            AddAttributeMethodStateResult seeded = await AddAsync(
                nm, registry, "owner", "plant-1", uint.MaxValue - 1).ConfigureAwait(false);
            Assert.That(seeded.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(registry.Epoch.Value, Is.EqualTo(uint.MaxValue));
            PropertyState<string> original = FindLabel(nm, registry, "owner")!;

            AddAttributeMethodStateResult same = await AddAsync(nm, registry, "owner", "plant-1", 0)
                .ConfigureAwait(false);
            AddAttributeMethodStateResult replace = await AddAsync(nm, registry, "owner", "plant-2", uint.MaxValue)
                .ConfigureAwait(false);
            RemoveAttributeMethodStateResult remove = await RemoveAsync(nm, registry, "owner", 0)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(same.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadOutOfRange));
                Assert.That(replace.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadOutOfRange));
                Assert.That(remove.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadOutOfRange));
                Assert.That(FindLabel(nm, registry, "owner"), Is.SameAs(original));
                Assert.That(nm.Find(original.NodeId), Is.SameAs(original));
                Assert.That(original.Value, Is.EqualTo("plant-1"));
                Assert.That(registry.Epoch.Value, Is.EqualTo(uint.MaxValue));
            });
        }

        [Test]
        public async Task RemoveAttributeRejectsAStaleEpochAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            await AddAsync(nm, registry, "owner", "plant-1", registry.Epoch!.Value).ConfigureAwait(false);

            RemoveAttributeMethodStateResult result =
                await RemoveAsync(nm, registry, "owner", registry.Epoch!.Value + 3).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(FindLabel(nm, registry, "owner"), Is.Not.Null);
            });
        }

        [Test]
        public async Task AddAttributeWithEpochZeroForcesTheChangeAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);

            // Epoch starts at 1 and only ever increments, so a naive equality check would make 0
            // permanently unusable. The model defines 0 as "do not check".
            AddAttributeMethodStateResult result =
                await AddAsync(nm, registry, "owner", "plant-1", 0).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(FindLabel(nm, registry, "owner")!.Value, Is.EqualTo("plant-1"));
            });
        }

        [Test]
        public async Task RemoveAttributeWithEpochZeroForcesTheChangeAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            RegistryState registry = Registry(nm);
            await AddAsync(nm, registry, "owner", "plant-1", registry.Epoch!.Value).ConfigureAwait(false);

            RemoveAttributeMethodStateResult result =
                await RemoveAsync(nm, registry, "owner", 0).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(FindLabel(nm, registry, "owner"), Is.Null);
            });
        }

        private static ValueTask<AddAttributeMethodStateResult> AddAsync(
            XRegistryRegistrationNodeManager nm,
            RegistryState registry,
            string key,
            string value,
            uint expectedEpoch)
        {
            return nm.OnAddAttributeAsync(registry.Labels!, registry.Epoch, key, value, expectedEpoch);
        }

        private static async Task<(AttributesState Labels, PropertyState<uint> Epoch)> LabelsOfAsync(
            XRegistryRegistrationNodeManager nm,
            string owner)
        {
            RegistryState registry = Registry(nm);
            if (owner == "registry")
            {
                return (registry.Labels!, registry.Epoch!);
            }
            CreateGroupMethodStateResult createdGroup = await registry.CreateGroup!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), registry.CreateGroup, registry.NodeId, "schemas")
                .ConfigureAwait(false);
            var group = (GroupState)nm.Find(createdGroup.GroupNodeId)!;
            if (owner == "group")
            {
                return (group.Labels!, group.Epoch!);
            }
            CreateResourceMethodStateResult created = await group.CreateResource!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), group.CreateResource, group.NodeId, "document", "v1", false).ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;
            if (owner == "meta")
            {
                ResourceState metadata = MetadataOwner(resource);
                return (metadata.MetaLabels!, metadata.MetaEpoch!);
            }
            return (resource.Labels!, resource.Epoch!);
        }

        private static ResourceState MetadataOwner(ResourceState version)
        {
            Assert.That(version.MetaLabels, Is.Null);
            Assert.That(version.MetaEpoch, Is.Null);
            Assert.That(version.Parent, Is.TypeOf<ResourceVersionsState>());
            var versions = (ResourceVersionsState)version.Parent!;
            Assert.That(versions.Parent, Is.TypeOf<ResourceState>());
            return (ResourceState)versions.Parent!;
        }

        private static ValueTask<RemoveAttributeMethodStateResult> RemoveAsync(
            XRegistryRegistrationNodeManager nm,
            RegistryState registry,
            string key,
            uint expectedEpoch)
        {
            return nm.OnRemoveAttributeAsync(registry.Labels!, registry.Epoch, key, expectedEpoch);
        }

        private static PropertyState<string>? FindLabel(
            XRegistryRegistrationNodeManager nm,
            RegistryState registry,
            string key)
        {
            return registry.Labels!.FindChild(nm.SystemContext, new QualifiedName(key, NamespaceIndex(nm))) as
                PropertyState<string>;
        }

        private static RegistryState Registry(XRegistryRegistrationNodeManager nm)
        {
            return (RegistryState)nm.Find(
                new NodeId(XRegistryWellKnown.RegistryObject, NamespaceIndex(nm)))!;
        }

        private static ushort NamespaceIndex(XRegistryRegistrationNodeManager nm)
        {
            return (ushort)nm.SystemContext.NamespaceUris.GetIndex(
                XRegistryWellKnown.XRegistryNamespaceUri);
        }

        private static async Task<XRegistryRegistrationNodeManager> CreateAddressSpaceAsync()
        {
            var options = new XRegistryServerOptions();
            Mock<IServerInternal> server =
                XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri);
            var nm = new RegistrationTestOwner(server.Object.AsNodeProviderContext(), null!, options);
            await nm.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>(),
                CancellationToken.None).ConfigureAwait(false);
            return nm;
        }
    }
}
