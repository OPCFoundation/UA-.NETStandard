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
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// A single authorized admission stages real bytes before graph publication and reuses both identities
        /// on an authorized restart without a second commit.
        /// </summary>
        [Test]
        public async Task LocalAssetAdmissionPublishesTypedIdentitiesAndRecoversThemAfterReopenAsync()
        {
            using var journal = new MountedPayloadJournal();
            XRegistryLocalPayloadSelection first;
            using (FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false))
            {
                await using var domain = new FixturePayloadDomain();
                await using MountedOpenUsd fixture = await StartPayloadMountAsync(store, domain).ConfigureAwait(false);
                XRegistryLocalPayloadResult result = await fixture.Manager.AdmitLocalPayloadAsync(AssetRequest)
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(result.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                first = result.Selection!;
                Assert.That(first.LogicalResource.Identifier, Is.Not.EqualTo("Fan.usda"),
                    "The seed retains the readable identifier for a different source.");
                Assert.That(first.ExactVersion.Parent, Is.EqualTo(first.LogicalResource));
                Assert.That(first.VersionNodeId, Is.Not.EqualTo(first.ResourceNodeId));
                AssertProjectedAsset(fixture, first);
                Assert.That(AssetResources(fixture, kPluginGroups), Is.Empty);
                await AssertSelectedPayloadAsync(store, first.ExactVersion).ConfigureAwait(false);
                Assert.That(domain.AuthorizationChecks, Is.EqualTo(2));
            }

            using FileXRegistryStateStore reopened = journal.Open();
            await using var recoveredDomain = new FixturePayloadDomain();
            await using MountedOpenUsd recovered = await StartPayloadMountAsync(reopened, recoveredDomain)
                .ConfigureAwait(false);
            Assert.That(AssetResources(recovered), Is.Empty);
            XRegistryLocalPayloadResult replay = await recovered.Manager.AdmitLocalPayloadAsync(AssetRequest)
                .ConfigureAwait(false);
            Assert.That(replay.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(replay.Decision, Is.Null, "Reconciliation must not create another checkpoint.");
            Assert.That(replay.Selection, Is.EqualTo(first));
            AssertProjectedAsset(recovered, first);
            await AssertSelectedPayloadAsync(reopened, first.ExactVersion).ConfigureAwait(false);

            XRegistryLocalPayloadResult conflict = await recovered.Manager.AdmitLocalPayloadAsync(
                AssetRequest with { Content = ByteString.From(90) }).ConfigureAwait(false);
            Assert.That(conflict.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNodeIdExists));
            Assert.That(conflict.Selection, Is.Null);
        }

        /// <summary>
        /// Missing authorization and revocation inside the real store fence leave both graph and journal untouched.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task LocalAssetAdmissionLeavesNothingOnMissingOrRevokedAuthorizationAsync(bool revoke)
        {
            using var journal = new MountedPayloadJournal();
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain(revoke);
            await using MountedOpenUsd fixture = await StartPayloadMountAsync(store, revoke ? domain : null)
                .ConfigureAwait(false);
            XRegistryLocalPayloadResult denied = await fixture.Manager.AdmitLocalPayloadAsync(AssetRequest)
                .ConfigureAwait(false);
            Assert.That(denied.StatusCode, Is.EqualTo((StatusCode)(revoke
                ? StatusCodes.BadUserAccessDenied : StatusCodes.BadNotSupported)));
            Assert.That(denied.Decision?.Disposition, Is.EqualTo(
                revoke ? XRegistryStateDisposition.NotPublished : (XRegistryStateDisposition?)null));
            Assert.That(denied.Selection, Is.Null);
            Assert.That(AssetResources(fixture), Is.Empty);
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(AssetRegistry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Revision.Number, Is.Zero);
            Assert.That(lease.Checkpoint.Payloads.IsEmpty, Is.True);
            Assert.That(AssetAssignments(lease.Checkpoint).FindIdentifier(kAssetAuthority), Is.Null);
        }

        /// <summary>
        /// Visible Group and Resource collection nodes do not establish an allocation table.
        /// </summary>
        [Test]
        public async Task LocalAssetAdmissionDoesNotInferMissingAllocationEvidenceFromBrowseAsync()
        {
            using var journal = new MountedPayloadJournal();
            using FileXRegistryStateStore store = await journal.InitializeAsync(withResources: false)
                .ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain();
            await using MountedOpenUsd fixture = await StartPayloadMountAsync(store, domain).ConfigureAwait(false);
            XRegistryLocalPayloadResult denied = await fixture.Manager.AdmitLocalPayloadAsync(AssetRequest)
                .ConfigureAwait(false);
            Assert.That(denied.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(denied.Decision, Is.Null);
            Assert.That(AssetResources(fixture), Is.Empty);
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(AssetRegistry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Revision.Number, Is.Zero);
            Assert.That(lease.Checkpoint.Payloads.IsEmpty, Is.True);
            Assert.That(lease.Checkpoint.AllocationCollections.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// Loss of a real durable response does not place anything, even when lookup proves the historical commit.
        /// </summary>
        [Test]
        public async Task LocalAssetAdmissionDoesNotProjectAnIndeterminateCommitAsync()
        {
            using var journal = new MountedPayloadJournal();
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            var boundary = new Mock<IXRegistryPayloadStateStore>(MockBehavior.Strict);
            boundary.Setup(backend => backend.CaptureAsync(AssetRegistry, It.IsAny<CancellationToken>()))
                .Returns((XRegistryEntityKey key, CancellationToken ct) => store.CaptureAsync(key, ct));
            boundary.Setup(backend => backend.PublishWithPayloadAsync(
                    It.IsAny<XRegistryStatePublication>(), It.IsAny<XRegistryEntityKey>(), It.IsAny<ByteString>(),
                    It.IsAny<Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (XRegistryStatePublication publication, XRegistryEntityKey version, ByteString bytes,
                    Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflight,
                    CancellationToken ct) =>
                {
                    XRegistryStateDecision real = await store.PublishWithPayloadAsync(publication, version, bytes,
                        preflight, ct).ConfigureAwait(false);
                    Assert.That(real.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                    throw new IOException("The fixture dropped the durable response.");
                });
            await using var domain = new FixturePayloadDomain();
            await using MountedOpenUsd fixture = await StartPayloadMountAsync(boundary.Object, domain)
                .ConfigureAwait(false);
            XRegistryLocalPayloadResult result = await fixture.Manager.AdmitLocalPayloadAsync(AssetRequest)
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsBad(result.StatusCode), Is.True);
            Assert.That(result.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
            Assert.That(result.Selection, Is.Null);
            Assert.That(AssetResources(fixture), Is.Empty);
            XRegistryStateDecision recovered = await store.LookupDecisionAsync(result.Decision!.AttemptedRevision)
                .ConfigureAwait(false);
            Assert.That(recovered.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            await AssertSelectedPayloadAsync(store, recovered.CommittedCheckpoint!.Payloads[0].Version)
                .ConfigureAwait(false);
        }

        private static async Task<MountedOpenUsd> StartPayloadMountAsync(
            IXRegistryPayloadStateStore store, FixturePayloadDomain? domain)
        {
            var fixture = new MountedOpenUsd(configure: options =>
            {
                options.StateStore = store;
                options.RegistrationMount = options.RegistrationMount! with { LocalPayloadDomain = domain };
            });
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

        private static void AssertProjectedAsset(MountedOpenUsd fixture, XRegistryLocalPayloadSelection selection)
        {
            var logical = (OpenUsdAssetState)fixture.Manager.Find(selection.ResourceNodeId)!;
            var exact = (OpenUsdAssetState)fixture.Manager.Find(selection.VersionNodeId)!;
            Assert.That(AssetResources(fixture), Is.EqualTo(new[] { logical }));
            Assert.That(logical.Xid!.Value, Is.EqualTo(selection.LogicalResource.Xid));
            Assert.That(logical.VersionId!.Value, Is.EqualTo(selection.ExactVersion.Identifier));
            Assert.That(exact.Parent, Is.SameAs(logical.Versions));
            Assert.That(logical.Versions, Is.TypeOf<OpenUsdAssetVersionsState>());
            Assert.That(exact.VersionId, Is.Null);
            Assert.That(exact.Versions, Is.Null);
            Assert.That(exact.Xid!.Value, Is.EqualTo(selection.ExactVersion.Xid));
            Assert.That(exact.AssetIdentifier!.Value, Is.EqualTo(AssetRequest.SourceIdentity));
            Assert.That(exact.ContentType!.Value, Is.EqualTo(AssetRequest.ContentType));
            Assert.That(exact.Writable!.Value, Is.False);
            Assert.That(exact.Size!.Value, Is.EqualTo((ulong)AssetRequest.Content.Length));
        }

        private static async Task AssertSelectedPayloadAsync(FileXRegistryStateStore store, XRegistryEntityKey version)
        {
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(AssetRegistry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Revision.Number, Is.EqualTo(1UL));
            Assert.That(lease.Checkpoint.Payloads.Count, Is.EqualTo(1));
            XRegistryPayloadReference payload = lease.Checkpoint.Payloads[0];
            Assert.That(payload.Version, Is.EqualTo(version));
            Assert.That(AssetAssignments(lease.Checkpoint).FindIdentifier(kAssetAuthority),
                Is.EqualTo(version.Parent!.Identifier));
            Assert.That(await store.PayloadStore.ReadAsync(payload.ResourceStoreKey, 0, 100).ConfigureAwait(false),
                Is.EqualTo(AssetRequest.Content));
        }

        private static List<BaseInstanceState> AssetResources(MountedOpenUsd fixture, string family = kAssetGroups)
        {
            ISystemContext context = fixture.Manager.SystemContext;
            GroupCollectionState groups = GetFixtureCollection(fixture.Registry, context, family);
            GroupState group = AllChildren(context, groups).OfType<GroupState>().Single();
            ResourceCollectionState resources = AllChildren(context, group).OfType<ResourceCollectionState>().Single();
            return AllChildren(context, resources).FindAll(node => node is ResourceState);
        }

        private static XRegistryCollectionAssignments AssetAssignments(XRegistryStateCheckpoint checkpoint)
        {
            return checkpoint.AllocationCollections.ToList().Single(table => table.Collection == AssetCollection);
        }

        private static XRegistryEntityKey AssetRegistry => XRegistryEntityKey.CreateRegistry(kOpenUsdRegistry);

        private static XRegistryCollectionKey AssetCollection => XRegistryCollectionKey.ForResources(
            XRegistryEntityKey.CreateGroup(XRegistryCollectionKey.ForGroups(AssetRegistry, kAssetGroups), kSharedGroup),
            "usdassets");

        private static XRegistryLocalPayloadRequest AssetRequest =>
            new(AssetCollection, "Fan.usda", "model/vnd.usda",
                ByteString.From(Encoding.UTF8.GetBytes("#usda 1.0\ndef Xform \"Fan\" {}\n")))
            {
                DomainKind = (int)OpenUsdAssetKindEnum.RootLayer
            };

        private static string FixtureManifestEntry(
            XRegistryPayloadReference payload, XRegistryLocalPayloadRequest request)
        {
            return FormattableString.Invariant(
                $"{payload.Version.Xid}\t{request.SourceIdentity}\t{request.ContentType}\t{request.DomainKind}");
        }

        private static string FixtureAuthority(XRegistryLocalPayloadRequest request)
        {
            return "fixture-authority/plant/" + request.SourceIdentity;
        }

        private sealed class FixturePayloadDomain(
            bool revoke = false,
            ArrayOf<XRegistryLocalPayloadRequest> definitions = default) :
            IXRegistryLocalPayloadDomain, IAsyncDisposable
        {
            public int AuthorizationChecks { get; private set; }

            public ValueTask<XRegistryLocalPayloadGrant?> AuthorizeAsync(
                XRegistryStateRevision revision,
                XRegistryLocalPayloadRequest request,
                CancellationToken cancellationToken)
            {
                AuthorizationChecks++;
                ArrayOf<XRegistryLocalPayloadRequest> allowed = definitions.IsNull ? [AssetRequest] : definitions;
                bool matches = false;
                foreach (XRegistryLocalPayloadRequest definition in allowed)
                {
                    if (definition.Collection == request.Collection &&
                        definition.SourceIdentity == request.SourceIdentity &&
                        definition.DomainKind == request.DomainKind &&
                        definition.ContentType == request.ContentType)
                    {
                        matches = true;
                        break;
                    }
                }
                return new ValueTask<XRegistryLocalPayloadGrant?>(
                    revision.Registry == AssetRegistry && matches && (!revoke || AuthorizationChecks == 1)
                        ? new XRegistryLocalPayloadGrant(FixtureAuthority(request), "fixture-assets")
                        : null);
            }

            public ByteString ComposeManifest(
                XRegistryStateCheckpoint current,
                XRegistryLocalPayloadRequest request,
                XRegistryPayloadReference payload)
            {
                return ByteString.From(Encoding.UTF8.GetBytes(
                    Encoding.UTF8.GetString(current.Manifest.Span.ToArray()) +
                    "\n" +
                    FixtureManifestEntry(payload, request)));
            }

            public bool MatchesManifest(
                XRegistryStateCheckpoint current,
                XRegistryLocalPayloadRequest request,
                XRegistryPayloadReference payload)
            {
                return Encoding.UTF8.GetString(current.Manifest.Span.ToArray()).Split('\n')
                    .Contains(FixtureManifestEntry(payload, request), StringComparer.Ordinal);
            }

            public XRegistryResourcePlacement GetPlacement(XRegistryCollectionKey collection)
            {
                return XRegistryResourcePlacement.ForPayload(collection, Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetType,
                    Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetVersionsType);
            }

            public ResourceState CreateResource(
                ISystemContext context,
                NodeState parent,
                XRegistryLocalPayloadRequest request,
                XRegistryPayloadReference payload,
                ByteString committedBytes)
            {
                OpenUsdAssetState asset = context.CreateInstanceOfOpenUsdAssetType(parent);
                m_files.Add(UsdAssetDelivery.BindRegistryAssetFile(
                    context, asset, request, payload, committedBytes, new FileTypeBinder()));
                return asset;
            }

            public ResourceVersionsState CreateVersions(ISystemContext context, ResourceState logical)
            {
                var asset = (OpenUsdAssetState)logical;
                return asset.CreateOrReplaceVersions(context, context.CreateInstanceOfOpenUsdAssetVersionsType(asset));
            }

            public async ValueTask DisposeAsync()
            {
                foreach (IFileTypeBinding file in m_files)
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                }
            }

            private readonly List<IFileTypeBinding> m_files = [];
        }

        private sealed class MountedPayloadJournal(
            ArrayOf<XRegistryLocalPayloadRequest> definitions = default,
            bool admitInitialGroup = false) : IDisposable
        {
            public FileXRegistryStateStore Open()
            {
                return new(AssetRegistry, Path.Combine(m_directory.FullName, "registry.journal"),
                    m_directory.FullName, Validate);
            }

            public async Task<FileXRegistryStateStore> InitializeAsync(bool withResources = true)
            {
                FileXRegistryStateStore store = Open();
                try
                {
                    var groups = new XRegistryCollectionAssignments(
                        FixtureGroupRequest.Collection,
                        admitInitialGroup ? [] : [new("fixture-group-source", kSharedGroup)]);
                    ArrayOf<XRegistryCollectionAssignments> tables = withResources && !admitInitialGroup
                        ? [groups, new(AssetCollection, [new("retired-other-asset", "Fan.usda")])]
                        : [groups];
                    var initial = new XRegistryStateCheckpoint(new(AssetRegistry, 0, Guid.NewGuid()),
                        ByteString.From(Encoding.UTF8.GetBytes(kFixtureManifestHeader)), [], tables);
                    await store.InitializeAsync(initial).ConfigureAwait(false);
                    return store;
                }
                catch
                {
                    store.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                m_directory.Delete(recursive: true);
            }

            private void Validate(XRegistryStateCheckpoint checkpoint)
            {
                var expected = new HashSet<string>(StringComparer.Ordinal) { kFixtureManifestHeader };
                ArrayOf<XRegistryLocalPayloadRequest> allowed = definitions.IsNull ? [AssetRequest] : definitions;
                foreach (XRegistryPayloadReference payload in checkpoint.Payloads)
                {
                    XRegistryCollectionAssignments allocations = AssetAssignments(checkpoint);
                    XRegistryEntityKey asset = payload.Version.Parent!;
                    XRegistryLocalPayloadRequest definition = allowed.ToList().Single(request =>
                        request.Collection == asset.OwningCollection &&
                        allocations.FindIdentifier(FixtureAuthority(request)) == asset.Identifier);
                    expected.Add(FixtureManifestEntry(payload, definition));
                }
                XRegistryCollectionAssignments groups = checkpoint.AllocationCollections.ToList().Single(
                    table => table.Collection == FixtureGroupRequest.Collection);
                if (groups.FindIdentifier(kFixtureGroupAuthority) is { } identifier)
                {
                    var group = XRegistryEntityKey.CreateGroup(groups.Collection, identifier);
                    expected.Add(FixtureGroupManifestEntry(FixtureGroupRequest, group));
                    var resourceCollection = XRegistryCollectionKey.ForResources(group, "usdassets");
                    if (!checkpoint.AllocationCollections.ToList().Any(table => table.Collection == resourceCollection))
                    {
                        throw new InvalidDataException(
                            "A committed fixture Group has no retained Resource collection.");
                    }
                }
                string[] entries = Encoding.UTF8.GetString(checkpoint.Manifest.Span.ToArray()).Split('\n');
                if (entries.Length != expected.Count || !expected.SetEquals(entries))
                {
                    throw new InvalidDataException(
                        "The selected fixture manifest or source allocation does not match.");
                }
            }

            private readonly DirectoryInfo m_directory = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), "opcua-mounted-payload-" + Guid.NewGuid().ToString("N")));
        }

        private const string kAssetAuthority = "fixture-authority/plant/Fan.usda";
        private const string kFixtureManifestHeader = "fixture-openusd/1";
    }
}
