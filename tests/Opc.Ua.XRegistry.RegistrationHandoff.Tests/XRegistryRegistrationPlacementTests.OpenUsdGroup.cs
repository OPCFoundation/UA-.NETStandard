// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.OpenUsd;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// A colliding source receives a native allocation without changing another Group's committed
        /// asset record, and recovery projects the same Group without another commit.
        /// </summary>
        [Test]
        public async Task MountedGroupAdmissionRetainsOtherRecordsAndRecoversTheIssuedGroupAsync()
        {
            using var journal = new MountedPayloadJournal();
            XRegistryLocalGroupSelection first;
            XRegistryPayloadReference originalPayload;
            using (FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false))
            {
                var domain = new FixtureGroupDomain();
                await using var payloadDomain = new FixturePayloadDomain();
                await using MountedOpenUsd fixture = await StartGroupFixtureAsync(store, domain, payloadDomain)
                    .ConfigureAwait(false);
                XRegistryLocalPayloadResult original = await fixture.Manager.AdmitLocalPayloadAsync(AssetRequest)
                    .ConfigureAwait(false);
                Assert.That(original.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                originalPayload = original.Selection!.Payload;
                string originalManifest = Encoding.UTF8.GetString(
                    original.Decision!.CommittedCheckpoint!.Manifest.Span.ToArray());

                XRegistryLocalGroupResult admitted = await fixture.Manager.AdmitLocalGroupAsync(FixtureGroupRequest)
                    .ConfigureAwait(false);
                Assert.That(admitted.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(admitted.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                Assert.That(domain.AuthorizationChecks, Is.EqualTo(2));
                first = admitted.Selection!;
                Assert.That(first.Group.Identifier, Is.Not.EqualTo(kSharedGroup).IgnoreCase);
                var group = (OpenUsdAssetGroupState)fixture.Manager.Find(first.GroupNodeId)!;
                Assert.That(group.AssetContainerId!.Value, Is.EqualTo(FixtureGroupRequest.SourceIdentity));
                Assert.That(group.Xid!.Value, Is.EqualTo(first.Group.Xid));
                Assert.That(group.BrowseName,
                    Is.EqualTo(new QualifiedName(first.Group.Identifier, fixture.CloudNamespace)));
                await VerifyRetainedGroupAsync(store, first, originalManifest).ConfigureAwait(false);
            }

            using FileXRegistryStateStore reopened = journal.Open();
            var recovery = new FixtureGroupDomain();
            await using MountedOpenUsd recovered = await StartGroupFixtureAsync(reopened, recovery)
                .ConfigureAwait(false);
            Assert.That(recovered.Manager.Find(first.GroupNodeId), Is.Null);
            XRegistryLocalGroupResult replay = await recovered.Manager.AdmitLocalGroupAsync(FixtureGroupRequest)
                .ConfigureAwait(false);
            Assert.That(replay.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(replay.Decision, Is.Null);
            Assert.That(replay.Selection!.GroupNodeId, Is.EqualTo(first.GroupNodeId));
            Assert.That(replay.Selection.Group, Is.EqualTo(first.Group));
            Assert.That(replay.Selection.ResourceCollections.ToArray(),
                Is.EqualTo(first.ResourceCollections.ToArray()));
            Assert.That(recovered.Manager.Find(first.GroupNodeId), Is.TypeOf<OpenUsdAssetGroupState>());
            await VerifyRetainedGroupAsync(reopened, first, FixtureManifestEntry(originalPayload, AssetRequest))
                .ConfigureAwait(false);
            Assert.That(await reopened.PayloadStore.ReadAsync(originalPayload.ResourceStoreKey, 0, 4096)
                .ConfigureAwait(false), Is.EqualTo(AssetRequest.Content));

            async Task VerifyRetainedGroupAsync(
                FileXRegistryStateStore store, XRegistryLocalGroupSelection selected, string originalRecord)
            {
                await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(AssetRegistry)
                    .ConfigureAwait(false);
                XRegistryStateCheckpoint current = lease.Checkpoint;
                Assert.That(current.Revision.Number, Is.EqualTo(2UL));
                Assert.That(current.Payloads.ToArray(), Is.EqualTo(new[] { originalPayload }));
                Assert.That(Encoding.UTF8.GetString(current.Manifest.Span.ToArray()), Does.Contain(originalRecord));
                XRegistryCollectionAssignments groups = current.AllocationCollections.ToList()
                    .Single(table => table.Collection == FixtureGroupRequest.Collection);
                Assert.That(groups.FindIdentifier("fixture-group-source"), Is.EqualTo(kSharedGroup));
                Assert.That(groups.FindIdentifier(kFixtureGroupAuthority), Is.EqualTo(selected.Group.Identifier));
                Assert.That(current.AllocationCollections.ToList()
                    .Single(table => table.Collection == selected.ResourceCollections[0]).Assignments.IsEmpty, Is.True);
            }
        }

        /// <summary>
        /// Revoking a grant under the real publication fence admits neither a Group nor its tables.
        /// </summary>
        [Test]
        public async Task MountedGroupAdmissionDoesNotPlaceOrReserveARevokedGroupAsync()
        {
            using var journal = new MountedPayloadJournal(admitInitialGroup: true);
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            var domain = new FixtureGroupDomain(revoke: true);
            await using MountedOpenUsd fixture = await StartGroupFixtureAsync(store, domain, seedAssetGroup: false)
                .ConfigureAwait(false);
            XRegistryLocalGroupResult denied = await fixture.Manager.AdmitLocalGroupAsync(FixtureGroupRequest)
                .ConfigureAwait(false);
            Assert.That(denied.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(denied.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.NotPublished));
            Assert.That(denied.Selection, Is.Null);
            Assert.That(domain.AuthorizationChecks, Is.EqualTo(2));
            Assert.That(await BrowseAdmittedGroupsAsync(fixture).ConfigureAwait(false), Is.Empty);
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(AssetRegistry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Revision.Number, Is.Zero);
            Assert.That(lease.Checkpoint.AllocationCollections.Count, Is.EqualTo(1));
            Assert.That(lease.Checkpoint.AllocationCollections[0].Assignments.IsEmpty, Is.True);
        }

        /// <summary>
        /// Losing a real durable response does not expose a generated Group.
        /// </summary>
        [Test]
        public async Task MountedGroupAdmissionDoesNotPlaceAnIndeterminateCommitAsync()
        {
            using var journal = new MountedPayloadJournal(admitInitialGroup: true);
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            var boundary = new Mock<IXRegistryStateStore>(MockBehavior.Strict);
            boundary.Setup(backend => backend.CaptureAsync(AssetRegistry, It.IsAny<CancellationToken>()))
                .Returns((XRegistryEntityKey key, CancellationToken ct) => store.CaptureAsync(key, ct));
            boundary.Setup(backend => backend.PublishAsync(
                    It.IsAny<XRegistryStatePublication>(),
                    It.IsAny<Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (XRegistryStatePublication publication,
                    Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflight,
                    CancellationToken ct) =>
                {
                    XRegistryStateDecision actual = await store.PublishAsync(publication, preflight, ct)
                        .ConfigureAwait(false);
                    Assert.That(actual.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                    throw new IOException("The fixture dropped the durable Group decision.");
                });
            await using MountedOpenUsd fixture = await StartGroupFixtureAsync(
                boundary.Object, new FixtureGroupDomain(), seedAssetGroup: false).ConfigureAwait(false);
            XRegistryLocalGroupResult result = await fixture.Manager.AdmitLocalGroupAsync(FixtureGroupRequest)
                .ConfigureAwait(false);
            Assert.That(result.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
            Assert.That(result.Selection, Is.Null);
            Assert.That(await BrowseAdmittedGroupsAsync(fixture).ConfigureAwait(false), Is.Empty);
            XRegistryStateDecision retained = await store.LookupDecisionAsync(result.Decision!.AttemptedRevision)
                .ConfigureAwait(false);
            Assert.That(retained.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
        }

        private static async Task<List<ReferenceDescription>> BrowseAdmittedGroupsAsync(MountedOpenUsd fixture)
        {
            NodeId groups = await fixture.Manager.FindGroupCollectionIdAsync(FixtureGroupRequest.Collection)
                .ConfigureAwait(false);
            return await BrowseMountedAsync(fixture.Manager, groups, ReferenceTypeIds.Organizes).ConfigureAwait(false);
        }

        private static async Task<MountedOpenUsd> StartGroupFixtureAsync(
            IXRegistryStateStore store, FixtureGroupDomain domain, FixturePayloadDomain? payloadDomain = null,
            bool seedAssetGroup = true)
        {
            var fixture = new MountedOpenUsd(configure: options =>
            {
                options.StateStore = store;
                options.RegistrationMount = options.RegistrationMount! with
                {
                    LocalGroupDomain = domain,
                    LocalPayloadDomain = payloadDomain
                };
            }, seedAssetGroup: seedAssetGroup);
            try
            {
                await fixture.StartAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static XRegistryLocalGroupRequest FixtureGroupRequest =>
            new(XRegistryCollectionKey.ForGroups(AssetRegistry, kAssetGroups), kSharedGroup);

        private static string FixtureGroupManifestEntry(XRegistryLocalGroupRequest request, XRegistryEntityKey group)
        {
            return $"group\t{group.Xid}\t{request.SourceIdentity}";
        }

        private sealed class FixtureGroupDomain(bool revoke = false) : IXRegistryLocalGroupDomain
        {
            public int AuthorizationChecks { get; private set; }

            public ValueTask<XRegistryLocalGroupGrant?> AuthorizeAsync(
                XRegistryStateRevision revision,
                XRegistryLocalGroupRequest request,
                CancellationToken cancellationToken)
            {
                AuthorizationChecks++;
                return new ValueTask<XRegistryLocalGroupGrant?>(
                    revision.Registry == AssetRegistry &&
                    request == FixtureGroupRequest &&
                    (!revoke || AuthorizationChecks == 1)
                        ? new XRegistryLocalGroupGrant(kFixtureGroupAuthority, "fixture-create-asset-container")
                        : null);
            }

            public ByteString ComposeManifest(
                XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group)
            {
                return ByteString.From(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(current.Manifest.Span.ToArray()) +
                    "\n" +
                    FixtureGroupManifestEntry(request, group)));
            }

            public bool MatchesManifest(
                XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group)
            {
                return Encoding.UTF8.GetString(current.Manifest.Span.ToArray()).Split('\n')
                    .Contains(FixtureGroupManifestEntry(request, group), StringComparer.Ordinal);
            }

            public XRegistryLocalGroupPlacement GetPlacement(XRegistryCollectionKey groups)
            {
                return new(Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetGroupType,
                    [("usdassets", Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetCollectionType)]);
            }

            public GroupState CreateGroup(
                ISystemContext context, GroupCollectionState parent, XRegistryLocalGroupRequest request)
            {
                OpenUsdAssetGroupState group = context.CreateInstanceOfOpenUsdAssetGroupType(parent);
                group.AssetContainerId!.Value = request.SourceIdentity;
                return group;
            }
        }

        private const string kFixtureGroupAuthority = "fixture-authority/group/openusd";
    }
}
