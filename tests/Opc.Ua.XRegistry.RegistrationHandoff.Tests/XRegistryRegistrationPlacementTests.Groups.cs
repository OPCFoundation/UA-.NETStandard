// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    /// <summary>
    /// Persists and restores typed standalone Group records through a reopened local journal. This does not
    /// establish wire, CTT or hosted restart evidence.
    /// </summary>
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// Group records round-trip with Proxy bindings; format 1 has no Group records; malformed data is refused.
        /// </summary>
        [Test]
        public void GroupRecordsRoundTripWithBindingsAndRejectMalformedData()
        {
            XRegistryProxyBinding proxy = ExpectedBinding("opc.tcp://remote:4840");
            XRegistryGroupBinding pump = ExpectedGroup();
            var other =
                new XRegistryGroupBinding(XRegistryEntityKey.CreateGroup(GroupCollectionKey, "Valve"), "group;b");

            ByteString encoded = XRegistryProxyBindingCodec.Encode(s_registry, [pump, other], [proxy]);
            ArrayOf<XRegistryGroupBinding> groups = XRegistryProxyBindingCodec.DecodeGroups(s_registry, encoded);
            ArrayOf<XRegistryProxyBinding> bindings = XRegistryProxyBindingCodec.Decode(s_registry, encoded);

            Assert.That(groups.Count, Is.EqualTo(2));
            Assert.That(groups[0].Matches(pump) && groups[1].Matches(other), Is.True);
            Assert.That(bindings.Count, Is.EqualTo(1));
            Assert.That(bindings[0].Matches(proxy), Is.True);
            Assert.That(XRegistryProxyBindingCodec.DecodeGroups(
                s_registry, XRegistryProxyBindingCodec.Encode(s_registry, [proxy])).Count, Is.Zero);
            byte[] bytes = encoded.Span.ToArray();
            Assert.Throws<InvalidDataException>(() => XRegistryProxyBindingCodec.DecodeGroups(
                s_registry, ByteString.From(bytes.AsSpan(0, bytes.Length - 1))));
            Assert.Throws<InvalidDataException>(() => XRegistryProxyBindingCodec.DecodeGroups(
                s_registry, ByteString.From([.. bytes, 0])));
            Assert.Throws<ArgumentException>(() => XRegistryProxyBindingCodec.Encode(s_registry, [pump, pump], []));
            Assert.Throws<ArgumentException>(() => XRegistryProxyBindingCodec.Encode(
                XRegistryEntityKey.CreateRegistry("urn:test:other"), [pump], []));
            Assert.Throws<ArgumentException>(() => new XRegistryGroupBinding(proxy.Proxy, "a"));
        }

        /// <summary>
        /// Admission publishes the typed record, the retained GroupId assignment and Resource collection evidence
        /// before placing the Group; a reopened owner places nothing until it restores the exact selected record,
        /// which publishes no revision.
        /// </summary>
        [Test]
        public async Task AdmittedGroupIsRestoredFromReopenedStoreWithoutRepublishing()
        {
            using var journal = new JournalFixture();
            var policy = new GroupFixturePolicy();
            using (FileXRegistryStateStore store = await journal.OpenWithGroupEvidenceAsync().ConfigureAwait(false))
            {
                using RegistrationOwner first = await CreateGroupOwnerAsync(store, policy).ConfigureAwait(false);
                XRegistryGroupAdmissionResult admitted = await first.AdmitRegistryGroupAsync("Pump")
                    .ConfigureAwait(false);

                Assert.That(admitted.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                Assert.That(admitted.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(2UL));
                var group = (GroupState)first.Find(admitted.NodeId)!;
                Assert.That(group.Xid!.Value, Is.EqualTo("/devices/Pump"));
                await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(s_registry)
                    .ConfigureAwait(false);
                Assert.That(FindIdentifier(lease.Checkpoint, GroupCollectionKey, kGroupAuthority), Is.EqualTo("Pump"));
                Assert.That(FindCollection(lease.Checkpoint, journal.Resources), Is.True);
                Assert.That((await first.AdmitRegistryGroupAsync("Pump").ConfigureAwait(false)).StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadNodeIdExists));
            }

            using FileXRegistryStateStore reopened = journal.Reopen();
            using RegistrationOwner manager = await CreateGroupOwnerAsync(reopened, policy).ConfigureAwait(false);
            GroupCollectionState groups = GroupsOf(manager);
            Assert.That(AllChildren(manager.SystemContext, groups).Exists(static n => n is GroupState), Is.False);
            ArrayOf<XRegistryGroupBinding> records = await manager.ReadRegistryGroupBindingsAsync()
                .ConfigureAwait(false);
            Assert.That(records.Count, Is.EqualTo(1));
            Assert.That(records[0].Matches(ExpectedGroup()), Is.True);

            int before = policy.Calls;
            XRegistryGroupAdmissionResult restored = await manager.RestoreRegistryGroupAsync(records[0])
                .ConfigureAwait(false);

            Assert.That(restored.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            Assert.That(policy.Calls, Is.EqualTo(before + 1));
            Assert.That(policy.LastRestoration, Is.True);
            Assert.That(restored.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(2UL));
            Assert.That(await SelectedRevisionAsync(reopened).ConfigureAwait(false), Is.EqualTo(2UL));
            var restoredGroup = Child<GroupState>(manager.SystemContext, groups, ReferenceTypeIds.Organizes);
            Assert.That(restoredGroup.NodeId, Is.EqualTo(restored.NodeId));
            Assert.That(restoredGroup.Xid!.Value, Is.EqualTo("/devices/Pump"));
            var resources = Child<ResourceCollectionState>(
                manager.SystemContext, restoredGroup, ReferenceTypeIds.Organizes);
            Assert.That(resources.CollectionName!.Value, Is.EqualTo("documents"));
            Assert.That((await manager.RestoreRegistryGroupAsync(records[0]).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadNodeIdExists));
            DeleteMethodStateResult delete = await restoredGroup.Delete!.OnCall!(
                new NodeCallbackContext(manager.SystemContext), restoredGroup.Delete, restoredGroup.NodeId,
                restoredGroup.Epoch!.Value).ConfigureAwait(false);
            Assert.That(delete.ServiceResult.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(manager.Find(restoredGroup.NodeId), Is.SameAs(restoredGroup));
        }

        /// <summary>
        /// Restoration requires authorization of the current revision; a denial projects nothing.
        /// </summary>
        [Test]
        public async Task GroupRestoreRequiresCurrentAuthorization()
        {
            using var journal = new JournalFixture();
            await AdmitGroupOnceAsync(journal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            var policy = new GroupFixturePolicy(allowRestore: false);
            using RegistrationOwner manager = await CreateGroupOwnerAsync(reopened, policy).ConfigureAwait(false);
            XRegistryGroupBinding record = (await manager.ReadRegistryGroupBindingsAsync().ConfigureAwait(false))[0];

            XRegistryGroupAdmissionResult result = await manager.RestoreRegistryGroupAsync(record)
                .ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(policy.LastRestoration, Is.True);
            AssertNoGroup(manager);
        }

        /// <summary>
        /// A record that is absent from, or differs from, the selected checkpoint is refused before authorization.
        /// A configured Group name alone is never authority.
        /// </summary>
        [Test]
        public async Task GroupRestoreRefusesMissingOrChangedRecord()
        {
            using var journal = new JournalFixture();
            using (FileXRegistryStateStore store = await journal.OpenWithGroupEvidenceAsync().ConfigureAwait(false))
            {
                var policy = new GroupFixturePolicy();
                using RegistrationOwner manager = await CreateGroupOwnerAsync(store, policy).ConfigureAwait(false);
                Assert.That((await manager.ReadRegistryGroupBindingsAsync().ConfigureAwait(false)).Count, Is.Zero);
                XRegistryGroupAdmissionResult missing = await manager.RestoreRegistryGroupAsync(ExpectedGroup())
                    .ConfigureAwait(false);
                Assert.That(missing.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
                Assert.That(policy.Calls, Is.Zero);
                AssertNoGroup(manager);
            }

            using var admittedJournal = new JournalFixture();
            await AdmitGroupOnceAsync(admittedJournal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = admittedJournal.Reopen();
            var restorePolicy = new GroupFixturePolicy();
            using RegistrationOwner restarted = await CreateGroupOwnerAsync(reopened, restorePolicy)
                .ConfigureAwait(false);
            XRegistryGroupAdmissionResult changed = await restarted.RestoreRegistryGroupAsync(
                new XRegistryGroupBinding(ExpectedGroup().Group, "group:other")).ConfigureAwait(false);
            XRegistryGroupAdmissionResult renamed = await restarted.RestoreRegistryGroupAsync(
                new XRegistryGroupBinding(XRegistryEntityKey.CreateGroup(GroupCollectionKey, "Valve"), kGroupAuthority))
                .ConfigureAwait(false);

            Assert.That(changed.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(renamed.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(restorePolicy.Calls, Is.Zero);
            AssertNoGroup(restarted);
        }

        /// <summary>
        /// An undecodable manifest, or a record without its retained assignment, is never read as authority.
        /// </summary>
        [Test]
        public async Task GroupRestoreRefusesUndecodableOrUnassignedState()
        {
            using var journal = new JournalFixture();
            await AdmitGroupOnceAsync(journal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            var broken = new GroupFixturePolicy(throwOnRead: true);
            using RegistrationOwner manager = await CreateGroupOwnerAsync(reopened, broken).ConfigureAwait(false);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.ReadRegistryGroupBindingsAsync().ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            XRegistryGroupAdmissionResult result = await manager.RestoreRegistryGroupAsync(ExpectedGroup())
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(broken.Calls, Is.Zero);
            AssertNoGroup(manager);

            using var unassigned = new JournalFixture();
            using FileXRegistryStateStore store = unassigned.Reopen();
            await store.InitializeAsync(new XRegistryStateCheckpoint(
                new XRegistryStateRevision(s_registry, 1, Guid.NewGuid()),
                XRegistryProxyBindingCodec.Encode(s_registry, [ExpectedGroup()], []),
                [],
                [new XRegistryCollectionAssignments(GroupCollectionKey, []),
                    new XRegistryCollectionAssignments(unassigned.Resources, [])])).ConfigureAwait(false);
            using RegistrationOwner forged = await CreateGroupOwnerAsync(store, new GroupFixturePolicy())
                .ConfigureAwait(false);
            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await forged.ReadRegistryGroupBindingsAsync().ConfigureAwait(false));
            Assert.That((await forged.RestoreRegistryGroupAsync(ExpectedGroup()).ConfigureAwait(false)).StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            AssertNoGroup(forged);
        }

        /// <summary>
        /// A candidate refused at the store fence is not selected: nothing is placed and nothing restores later.
        /// </summary>
        [Test]
        public async Task UnselectedGroupCandidateIsNeitherPlacedNorRestored()
        {
            using var journal = new JournalFixture();
            using (FileXRegistryStateStore store = await journal.OpenWithGroupEvidenceAsync().ConfigureAwait(false))
            {
                using RegistrationOwner manager = await CreateGroupOwnerAsync(
                    store, new GroupFixturePolicy(denyAtFence: true)).ConfigureAwait(false);

                XRegistryGroupAdmissionResult result = await manager.AdmitRegistryGroupAsync("Pump")
                    .ConfigureAwait(false);

                Assert.That(result.Status, Is.Not.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                Assert.That(result.NodeId.IsNull, Is.True);
                Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(1UL));
                AssertNoGroup(manager);
            }

            using FileXRegistryStateStore reopened = journal.Reopen();
            using RegistrationOwner restarted = await CreateGroupOwnerAsync(reopened, new GroupFixturePolicy())
                .ConfigureAwait(false);
            Assert.That((await restarted.ReadRegistryGroupBindingsAsync().ConfigureAwait(false)).Count, Is.Zero);
        }

        /// <summary>
        /// A Group needs retained evidence of the Group collection; without it nothing is published.
        /// </summary>
        [Test]
        public async Task GroupAdmissionRequiresRetainedGroupCollectionEvidence()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: false).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateGroupOwnerAsync(store, new GroupFixturePolicy())
                .ConfigureAwait(false);

            XRegistryGroupAdmissionResult result = await manager.AdmitRegistryGroupAsync("Pump").ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(1UL));
            AssertNoGroup(manager);
        }

        /// <summary>
        /// Each record owner refuses a candidate that loses the other owner's records; a manifest that keeps both
        /// is published and a restored Group admits a Proxy that leaves the Group record intact.
        /// </summary>
        [Test]
        public async Task GroupAndProxyCandidatesMustPreserveEachOthersRecords()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenWithGroupEvidenceAsync().ConfigureAwait(false);
            var groupPolicy = new GroupFixturePolicy();
            using (RegistrationOwner lossy = await CreateGroupOwnerAsync(
                store, groupPolicy, new FixturePolicy(allow: true)).ConfigureAwait(false))
            {
                Assert.That((await lossy.AdmitRegistryGroupAsync("Pump").ConfigureAwait(false)).Status,
                    Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
                lossy.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

                XRegistryProxyAdmissionResult dropped = await lossy.AdmitFederationProxyAsync(
                    Request("opc.tcp://remote:4840")).ConfigureAwait(false);

                // The format 1 Proxy-only policy would erase the Group record.
                Assert.That(dropped.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
                Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(2UL));
            }

            using RegistrationOwner manager = await CreateGroupOwnerAsync(
                store, groupPolicy, new PreservingProxyPolicy()).ConfigureAwait(false);
            XRegistryGroupBinding record = (await manager.ReadRegistryGroupBindingsAsync().ConfigureAwait(false))[0];
            Assert.That((await manager.RestoreRegistryGroupAsync(record).ConfigureAwait(false)).Status,
                Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

            XRegistryProxyAdmissionResult admitted = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(admitted.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(3UL));
            ArrayOf<XRegistryGroupBinding> groups = await manager.ReadRegistryGroupBindingsAsync()
                .ConfigureAwait(false);
            Assert.That(groups.Count, Is.EqualTo(1));
            Assert.That(groups[0].Matches(record), Is.True);
            Assert.That((await manager.ReadFederationProxyBindingsAsync().ConfigureAwait(false)).Count, Is.EqualTo(1));
        }

        private static async Task AdmitGroupOnceAsync(JournalFixture journal)
        {
            using FileXRegistryStateStore store = await journal.OpenWithGroupEvidenceAsync().ConfigureAwait(false);
            using RegistrationOwner manager = await CreateGroupOwnerAsync(store, new GroupFixturePolicy())
                .ConfigureAwait(false);
            Assert.That((await manager.AdmitRegistryGroupAsync("Pump").ConfigureAwait(false)).Status,
                Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
        }

        private static async Task<RegistrationOwner> CreateGroupOwnerAsync(
            IXRegistryStateStore store,
            IXRegistryGroupAdmissionPolicy policy,
            IXRegistryFederationAdmissionPolicy? proxyPolicy = null)
        {
            RegistrationOwner manager = CreateOwner(options =>
            {
                options.StateStore = store;
                options.GroupAdmissionPolicy = policy;
                options.FederationAdmissionPolicy = proxyPolicy;
            });
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            return manager;
        }

        private static GroupCollectionState GroupsOf(RegistrationOwner manager)
        {
            ServerSystemContext context = manager.SystemContext;
            ushort ns = (ushort)context.NamespaceUris.GetIndex(kDomain);
            var root = (RegistryState)manager.Find(new NodeId(XRegistryWellKnown.RegistryObject, ns))!;
            return Child<GroupCollectionState>(context, root, ReferenceTypeIds.Organizes);
        }

        private static void AssertNoGroup(RegistrationOwner manager)
        {
            Assert.That(
                AllChildren(manager.SystemContext, GroupsOf(manager)).Exists(static n => n is GroupState), Is.False);
        }

        private static XRegistryGroupBinding ExpectedGroup()
        {
            return new XRegistryGroupBinding(
                XRegistryEntityKey.CreateGroup(GroupCollectionKey, "Pump"), kGroupAuthority);
        }

        private static string? FindIdentifier(
            XRegistryStateCheckpoint checkpoint, XRegistryCollectionKey collection, string authority)
        {
            foreach (XRegistryCollectionAssignments assignments in checkpoint.AllocationCollections)
            {
                if (assignments.Collection == collection)
                {
                    return assignments.FindIdentifier(authority);
                }
            }
            return null;
        }

        private static bool FindCollection(XRegistryStateCheckpoint checkpoint, XRegistryCollectionKey collection)
        {
            foreach (XRegistryCollectionAssignments assignments in checkpoint.AllocationCollections)
            {
                if (assignments.Collection == collection)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Grants or denies Group attempts and owns a format 2 manifest that keeps every Proxy binding.
        /// </summary>
        private sealed class GroupFixturePolicy(
            bool allowRestore = true,
            bool denyAtFence = false,
            bool throwOnRead = false) : IXRegistryGroupAdmissionPolicy
        {
            public int Calls { get; private set; }

            public bool LastRestoration { get; private set; }

            public ValueTask<string?> AuthorizeAsync(
                XRegistryStateRevision revision,
                XRegistryGroupAdmission admission,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                LastRestoration = admission.IsRestoration;
                bool allow = admission.IsRestoration ? allowRestore : !(denyAtFence && Calls > 1);
                return new ValueTask<string?>(allow ? "groups" : null);
            }

            public string GetSourceAuthorityKey(XRegistryGroupAdmission admission)
            {
                return kGroupAuthority;
            }

            public ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryGroupBinding binding)
            {
                return XRegistryProxyBindingCodec.Encode(
                    s_registry,
                    XRegistryProxyBindingCodec.WithGroup(ReadGroupBindings(current), binding),
                    XRegistryProxyBindingCodec.Decode(s_registry, current.Manifest));
            }

            public ArrayOf<XRegistryGroupBinding> ReadGroupBindings(XRegistryStateCheckpoint checkpoint)
            {
                if (throwOnRead)
                {
                    throw new InvalidDataException("Fixture manifest is unreadable.");
                }
                return XRegistryProxyBindingCodec.DecodeGroups(s_registry, checkpoint.Manifest);
            }
        }

        /// <summary>
        /// Admits every Proxy and owns a format 2 manifest that keeps every Group record.
        /// </summary>
        private sealed class PreservingProxyPolicy : IXRegistryFederationAdmissionPolicy
        {
            public ValueTask<string?> AuthorizeAsync(
                XRegistryStateRevision revision,
                XRegistryProxyAdmission admission,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<string?>("federation");
            }

            public string GetSourceAuthorityKey(XRegistryProxyAdmission admission)
            {
                return kAuthority;
            }

            public ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryProxyBinding binding)
            {
                return XRegistryProxyBindingCodec.Encode(
                    s_registry,
                    XRegistryProxyBindingCodec.DecodeGroups(s_registry, current.Manifest),
                    XRegistryProxyBindingCodec.With(ReadProxyBindings(current), binding));
            }

            public ArrayOf<XRegistryProxyBinding> ReadProxyBindings(XRegistryStateCheckpoint checkpoint)
            {
                return XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest);
            }
        }

        private static XRegistryCollectionKey GroupCollectionKey =>
            XRegistryCollectionKey.ForGroups(s_registry, "devices");

        private const string kGroupAuthority = "group:local:Pump";
    }
}
