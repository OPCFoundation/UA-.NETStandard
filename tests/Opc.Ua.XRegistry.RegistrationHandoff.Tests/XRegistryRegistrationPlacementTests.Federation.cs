// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    /// <summary>
    /// Exercises Registry-owned federation Proxy admission with a real local journal. This fixture does not
    /// establish remote verification, restart re-verification or wire authorization.
    /// </summary>
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// A durable admission places only a logical Proxy, and relocation records a new locator first.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-076, XREG-CTT-082")]
        public async Task AdmittedProxyIsDurableLogicalAndHasNoVersions()
        {
            using var journal = new JournalFixture();
            var policy = new FixturePolicy(allow: true);
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(store, policy).ConfigureAwait(false);
            (GroupState group, ResourceCollectionState resources) = await CreatePumpAsync(manager)
                .ConfigureAwait(false);
            int index = manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            Assert.That(result.Decision!.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            Assert.That(result.Decision.CommittedCheckpoint!.Revision.Number, Is.EqualTo(2UL));
            var proxy = (ResourceState)manager.Find(result.NodeId)!;
            ushort model = (ushort)manager.SystemContext.NamespaceUris.GetIndex(
                XRegistryWellKnown.XRegistryNamespaceUri);
            Assert.That(proxy.Parent, Is.SameAs(resources));
            Assert.That(proxy.BrowseName, Is.EqualTo(new QualifiedName("Remote", model)));
            Assert.That(proxy.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Remote"));
            Assert.That(proxy.Versions, Is.Null);
            Assert.That(proxy.VersionId, Is.Null);
            Assert.That(proxy.ExternalReference!.Value,
                Is.EqualTo(RemoteResource.WithServerIndex((uint)index)));
            Assert.That(proxy.OriginRegistry!.UserAccessLevel, Is.EqualTo(AccessLevels.CurrentRead));
            Assert.That(proxy.ResourceUrl!.Value, Is.EqualTo("opc.tcp://remote:4840"));
            Assert.That(Assignment(result.Decision.CommittedCheckpoint, journal.Resources), Is.EqualTo("Remote"));
            Assert.That(AllChildren(manager.SystemContext, group).FindAll(static n => n is ResourceState), Is.Empty);

            XRegistryProxyAdmissionResult moved = await manager.RelocateFederationProxyAsync(
                Request("opc.tcp://relocated:4840")).ConfigureAwait(false);

            Assert.That(moved.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            Assert.That(moved.NodeId, Is.EqualTo(result.NodeId));
            Assert.That(moved.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(3UL));
            Assert.That(proxy.ResourceUrl.Value, Is.EqualTo("opc.tcp://relocated:4840"));
            Assert.That(proxy.Xid.Value, Is.EqualTo("/devices/Pump/documents/Remote"));
        }

        /// <summary>
        /// The owner projects its own ServerArray entry for the trusted application only after a durable
        /// decision; a caller that seeded another table cannot leave a durable binding unprojected.
        /// </summary>
        [Test]
        public async Task DurableAdmissionAppendsTrustedApplicationToOwnerServerArray()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            using (RegistrationOwner denied = await CreateFederationOwnerAsync(
                store, new FixturePolicy(allow: false)).ConfigureAwait(false))
            {
                await CreatePumpAsync(denied).ConfigureAwait(false);
                XRegistryProxyAdmissionResult refused = await denied.AdmitFederationProxyAsync(
                    Request("opc.tcp://remote:4840")).ConfigureAwait(false);
                Assert.That(refused.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
                Assert.That(denied.Context.ServerUris.GetIndex(kRemoteApplication), Is.EqualTo(-1));
            }
            using RegistrationOwner manager = await CreateFederationOwnerAsync(store, new FixturePolicy(allow: true))
                .ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            manager.Context.ServerUris.Append("urn:local:application");
            Assert.That(manager.Context.ServerUris.GetIndex(kRemoteApplication), Is.EqualTo(-1));

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            Assert.That(result.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(2UL));
            int index = manager.Context.ServerUris.GetIndex(kRemoteApplication);
            Assert.That(index, Is.EqualTo(1));
            var proxy = (ResourceState)manager.Find(result.NodeId)!;
            Assert.That(proxy.Parent, Is.SameAs(resources));
            Assert.That(proxy.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Remote"));
            Assert.That(proxy.Versions, Is.Null);
            Assert.That(proxy.ExternalReference!.Value, Is.EqualTo(RemoteResource.WithServerIndex((uint)index)));
        }

        /// <summary>
        /// A policy denial neither publishes a revision nor places a node.
        /// </summary>
        [Test]
        public async Task PolicyDenialPublishesAndPlacesNothing()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(store, new FixturePolicy(allow: false))
                .ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(1UL));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
        }

        /// <summary>
        /// Federation never creates a Group implicitly, and the denial precedes authorization.
        /// </summary>
        [Test]
        public async Task MissingGroupIsDeniedBeforeAuthorization()
        {
            using var journal = new JournalFixture();
            var policy = new FixturePolicy(allow: true);
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(store, policy).ConfigureAwait(false);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
            Assert.That(policy.Calls, Is.Zero);
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(1UL));
        }

        /// <summary>
        /// A Registry with no configured state authority or policy denies admission.
        /// </summary>
        [Test]
        public async Task UnconfiguredOwnerDeniesByDefault()
        {
            using RegistrationOwner manager = CreateOwner();
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(result.Decision, Is.Null);
        }

        /// <summary>
        /// A collection without retained assignment evidence is unverified and is not treated as empty.
        /// </summary>
        [Test]
        public async Task MissingAssignmentEvidenceIsDenied()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: false).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(store, new FixturePolicy(allow: true))
                .ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(1UL));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
        }

        /// <summary>
        /// A publication failure is indeterminate, not a refusal, and nothing is placed.
        /// </summary>
        [Test]
        public async Task AmbiguousPublicationIsIndeterminateAndPlacesNothing()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore real = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            var store = new Mock<IXRegistryStateStore>();
            store.Setup(s => s.CaptureAsync(It.IsAny<XRegistryEntityKey>(), It.IsAny<CancellationToken>()))
                .Returns((XRegistryEntityKey key, CancellationToken ct) => real.CaptureAsync(key, ct));
            store.Setup(s => s.PublishAsync(
                    It.IsAny<XRegistryStatePublication>(),
                    It.IsAny<Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Lost flush acknowledgement."));
            using RegistrationOwner manager = await CreateFederationOwnerAsync(
                store.Object, new FixturePolicy(allow: true)).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Indeterminate));
            Assert.That(result.Decision!.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
            Assert.That(result.Decision.AttemptedRevision.Number, Is.EqualTo(2UL));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
        }

        /// <summary>
        /// An enabled federation proxy without a Registry owner is refused before remote verification.
        /// </summary>
        [Test]
        public async Task FederationWithoutOwnerRefusesStartup()
        {
            IServerInternal server = CreateServer();
            server.ServerUris.Append("urn:local:application");
            var provider = new Mock<IXRegistryFederationProvider>();
            using var federation = new XRegistryFederationNodeManager(
                server.AsNodeProviderContext(), null!, FederationOptions(provider.Object, owner: null));

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await federation.CreateAddressSpaceAsync(
                    new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            provider.Verify(
                p => p.VerifyLogicalResourceAsync(
                    It.IsAny<XRegistryFederationTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Federation startup verifies the remote Resource and delegates placement to the Registry owner.
        /// </summary>
        [Test]
        public async Task FederationStartupAdmitsThroughRegistryOwner()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            IServerInternal server = CreateServer();
            server.ServerUris.Append("urn:local:application");
            using RegistrationOwner manager = CreateOwner(server, options =>
            {
                options.StateStore = store;
                options.FederationAdmissionPolicy = new FixturePolicy(allow: true);
            });
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            var provider = new Mock<IXRegistryFederationProvider>();
            provider.Setup(p => p.VerifyLogicalResourceAsync(
                    It.IsAny<XRegistryFederationTarget>(), "opc.tcp://remote:4840", It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            using var federation = new XRegistryFederationNodeManager(
                server.AsNodeProviderContext(), null!, FederationOptions(provider.Object, manager));

            await federation.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            provider.Verify(
                p => p.VerifyLogicalResourceAsync(
                    It.IsAny<XRegistryFederationTarget>(), "opc.tcp://remote:4840", It.IsAny<CancellationToken>()),
                Times.Once);
            var proxy = AllChildren(manager.SystemContext, resources)
                .Find(static n => n is ResourceState) as ResourceState;
            Assert.That(proxy, Is.Not.Null);
            Assert.That(proxy!.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Remote"));
            Assert.That(proxy.Versions, Is.Null);
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(2UL));
        }

        private static XRegistryServerOptions FederationOptions(
            IXRegistryFederationProvider provider,
            IXRegistryFederationProxyOwner? owner)
        {
            return new XRegistryServerOptions
            {
                RegistryNamespaceUri = kDomain,
                PublishFederationProxy = true,
                FederationTarget = Target,
                FederationProvider = provider,
                FederationProxyOwner = owner,
                RemoteEndpointUrl = "opc.tcp://remote:4840",
                FederationProxyGroupId = "Pump",
                FederationProxyResourceId = "Remote"
            };
        }

        private static async Task<RegistrationOwner> CreateFederationOwnerAsync(
            IXRegistryStateStore store,
            IXRegistryFederationAdmissionPolicy policy)
        {
            RegistrationOwner manager = CreateOwner(options =>
            {
                options.StateStore = store;
                options.FederationAdmissionPolicy = policy;
            });
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            return manager;
        }

        private static async Task<(GroupState Group, ResourceCollectionState Resources)> CreatePumpAsync(
            RegistrationOwner manager)
        {
            ServerSystemContext context = manager.SystemContext;
            ushort ns = (ushort)context.NamespaceUris.GetIndex(kDomain);
            var root = (RegistryState)manager.Find(new NodeId(XRegistryWellKnown.RegistryObject, ns))!;
            CreateGroupMethodStateResult created = await root.CreateGroup!.OnCall!(
                new NodeCallbackContext(context), root.CreateGroup, root.NodeId, "Pump").ConfigureAwait(false);
            Assert.That(created.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var group = (GroupState)manager.Find(created.GroupNodeId)!;
            return (group, Child<ResourceCollectionState>(context, group, ReferenceTypeIds.Organizes));
        }

        private static XRegistryProxyAdmissionRequest Request(string endpointUrl)
        {
            return new XRegistryProxyAdmissionRequest(Target, endpointUrl, "Pump", "Remote", "avro");
        }

        private static async Task<ulong> SelectedRevisionAsync(FileXRegistryStateStore store)
        {
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(s_registry)
                .ConfigureAwait(false);
            return lease.Checkpoint.Revision.Number;
        }

        private static string? Assignment(XRegistryStateCheckpoint checkpoint, XRegistryCollectionKey collection)
        {
            foreach (XRegistryCollectionAssignments assignments in checkpoint.AllocationCollections)
            {
                if (assignments.Collection == collection)
                {
                    return assignments.FindIdentifier(kAuthority);
                }
            }
            return null;
        }

        private static ExpandedNodeId RemoteResource => new("RemotePump", "urn:test:remote:model");

        private static XRegistryFederationTarget Target => new(
            new OriginDataType { OriginUri = "urn:test:remote:registry", ServerUri = string.Empty },
            kRemoteApplication,
            RemoteResource,
            "/machines/Pump/documents/Shared");

        /// <summary>
        /// Allows or denies every attempt and owns a manifest that holds only the typed binding records.
        /// </summary>
        private sealed class FixturePolicy(bool allow, bool dropBinding = false) : IXRegistryFederationAdmissionPolicy
        {
            public int Calls { get; private set; }

            public ValueTask<string?> AuthorizeAsync(
                XRegistryStateRevision revision,
                XRegistryProxyAdmission admission,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                return new ValueTask<string?>(allow ? "federation" : null);
            }

            public string GetSourceAuthorityKey(XRegistryProxyAdmission admission)
            {
                return kAuthority;
            }

            public ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryProxyBinding binding)
            {
                return dropBinding
                    ? current.Manifest
                    : XRegistryProxyBindingCodec.Encode(
                        s_registry, XRegistryProxyBindingCodec.With(ReadProxyBindings(current), binding));
            }

            public ArrayOf<XRegistryProxyBinding> ReadProxyBindings(XRegistryStateCheckpoint checkpoint)
            {
                return XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest);
            }
        }

        /// <summary>
        /// A temporary journal seeded at revision 1 for the fixture Registry.
        /// </summary>
        private sealed class JournalFixture : IDisposable
        {
            public JournalFixture()
            {
                m_path = Path.Combine(
                    TestContext.CurrentContext.WorkDirectory, "proxy-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(m_path, "payloads"));
                var group = XRegistryEntityKey.CreateGroup(
                    XRegistryCollectionKey.ForGroups(s_registry, "devices"), "Pump");
                Resources = XRegistryCollectionKey.ForResources(group, "documents");
            }

            public XRegistryCollectionKey Resources { get; }

            public async Task<FileXRegistryStateStore> OpenAsync(bool withEvidence)
            {
                FileXRegistryStateStore store = Reopen();
                ArrayOf<XRegistryCollectionAssignments> evidence = withEvidence
                    ? [new XRegistryCollectionAssignments(Resources, [])]
                    : [];
                await store.InitializeAsync(new XRegistryStateCheckpoint(
                    new XRegistryStateRevision(s_registry, 1, Guid.NewGuid()),
                    XRegistryProxyBindingCodec.Encode(s_registry, []),
                    [],
                    evidence)).ConfigureAwait(false);
                return store;
            }

            public async Task<FileXRegistryStateStore> OpenWithGroupEvidenceAsync()
            {
                FileXRegistryStateStore store = Reopen();
                await store.InitializeAsync(new XRegistryStateCheckpoint(
                    new XRegistryStateRevision(s_registry, 1, Guid.NewGuid()),
                    XRegistryProxyBindingCodec.Encode(s_registry, [], []),
                    [],
                    [new XRegistryCollectionAssignments(XRegistryCollectionKey.ForGroups(s_registry, "devices"), [])]))
                    .ConfigureAwait(false);
                return store;
            }

            public FileXRegistryStateStore Reopen()
            {
                return new FileXRegistryStateStore(
                    s_registry, Path.Combine(m_path, "state.log"), Path.Combine(m_path, "payloads"),
                    static checkpoint => XRegistryProxyBindingCodec.Decode(s_registry, checkpoint.Manifest));
            }

            public void Dispose()
            {
                Directory.Delete(m_path, recursive: true);
            }

            private readonly string m_path;
        }

        private static readonly XRegistryEntityKey s_registry = XRegistryEntityKey.CreateRegistry(kRegistryId);

        private const string kRegistryId = "urn:opcfoundation:xregistry";
        private const string kRemoteApplication = "urn:test:remote:application";
        private const string kAuthority = "federation:urn:test:remote:registry:/machines/Pump/documents/Shared";
    }
}
