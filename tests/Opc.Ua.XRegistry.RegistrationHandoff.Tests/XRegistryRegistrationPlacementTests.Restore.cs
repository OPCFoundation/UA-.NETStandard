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
    /// Persists and restores typed federation Proxy bindings through a reopened local journal. Remote
    /// verification is a fixture provider; this does not establish wire, CTT or hosted restart evidence.
    /// </summary>
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// Both origin forms round-trip exactly; truncated, trailing and contradictory records are rejected.
        /// </summary>
        [Test]
        public void BindingRecordsRoundTripExactlyAndRejectMalformedData()
        {
            var rootOrigin = new XRegistryFederationTarget(
                new OriginDataType
                {
                    OriginUri = string.Empty,
                    ServerUri = kRemoteApplication,
                    RegistryNodeId = new ExpandedNodeId(7u, "urn:test:remote:model")
                },
                kRemoteApplication,
                new ExpandedNodeId(Guid.Parse("4bd0bd7c-56f3-4fd1-a35c-7b8e0c3d6b0a"), "urn:test:remote:model"),
                "/machines/Pump/documents/Other");
            XRegistryProxyBinding first = ExpectedBinding("opc.tcp://remote:4840");
            var second = new XRegistryProxyBinding(
                XRegistryEntityKey.CreateResource(first.Proxy.OwningCollection!, "Other"),
                rootOrigin, "opc.tcp://remote:4841", string.Empty, "authority;with=separators");

            ByteString encoded = XRegistryProxyBindingCodec.Encode(s_registry, [first, second]);
            ArrayOf<XRegistryProxyBinding> decoded = XRegistryProxyBindingCodec.Decode(s_registry, encoded);

            Assert.That(decoded.Count, Is.EqualTo(2));
            Assert.That(decoded[0].Matches(first), Is.True);
            Assert.That(decoded[1].Matches(second), Is.True);
            Assert.That(decoded[1].Target.OriginRegistry.RegistryNodeId,
                Is.EqualTo(rootOrigin.OriginRegistry.RegistryNodeId));
            byte[] bytes = encoded.Span.ToArray();
            Assert.Throws<InvalidDataException>(() => XRegistryProxyBindingCodec.Decode(
                s_registry, ByteString.From(bytes.AsSpan(0, bytes.Length - 1))));
            Assert.Throws<InvalidDataException>(() => XRegistryProxyBindingCodec.Decode(
                s_registry, ByteString.From([.. bytes, 0])));
            Assert.Throws<ArgumentException>(() => XRegistryProxyBindingCodec.Encode(s_registry, [first, first]));
            Assert.Throws<ArgumentException>(() => XRegistryProxyBindingCodec.Encode(
                XRegistryEntityKey.CreateRegistry("urn:test:other"), [first]));
        }

        /// <summary>
        /// A reopened store exposes the exact typed binding and its retained assignment, but nothing is placed.
        /// </summary>
        [Test]
        [Property("Spec", "xregistry/spec.md:1244 (re-verify before exposure)")]
        public async Task ReopenedStoreExposesExactBindingWithoutPlacingIt()
        {
            using var journal = new JournalFixture();
            await AdmitOnceAsync(journal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            using RegistrationOwner manager = await CreateFederationOwnerAsync(reopened, new FixturePolicy(allow: true))
                .ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);

            ArrayOf<XRegistryProxyBinding> bindings = await manager.ReadFederationProxyBindingsAsync()
                .ConfigureAwait(false);

            Assert.That(bindings.Count, Is.EqualTo(1));
            Assert.That(bindings[0].Matches(ExpectedBinding("opc.tcp://remote:4840")), Is.True);
            Assert.That(bindings[0].Proxy.Xid, Is.EqualTo("/devices/Pump/documents/Remote"));
            Assert.That(await SelectedRevisionAsync(reopened).ConfigureAwait(false), Is.EqualTo(2UL));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
        }

        /// <summary>
        /// A failed remote recheck is not admitted; a later successful recheck re-exposes the same logical Proxy
        /// without publishing a revision.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-076, XREG-CTT-082")]
        public async Task RestoreRequiresSuccessfulRemoteRecheck()
        {
            using var journal = new JournalFixture();
            await AdmitOnceAsync(journal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            var policy = new FixturePolicy(allow: true);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(reopened, policy).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            XRegistryProxyBinding binding = (await manager.ReadFederationProxyBindingsAsync().ConfigureAwait(false))[0];
            var failing = new Mock<IXRegistryFederationProvider>();
            failing.Setup(p => p.VerifyLogicalResourceAsync(
                    It.IsAny<XRegistryFederationTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new ServiceResultException(StatusCodes.BadCertificateUntrusted));

            XRegistryProxyAdmissionResult rejected = await manager.RestoreFederationProxyAsync(
                binding, failing.Object).ConfigureAwait(false);

            Assert.That(rejected.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.NotVerified));
            Assert.That(rejected.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadCertificateUntrusted));
            Assert.That(rejected.NodeId.IsNull, Is.True);
            Assert.That(policy.Calls, Is.Zero);
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);

            var verifier = new Mock<IXRegistryFederationProvider>();
            XRegistryProxyAdmissionResult restored = await manager.RestoreFederationProxyAsync(
                binding, verifier.Object).ConfigureAwait(false);

            Assert.That(restored.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            verifier.Verify(
                p => p.VerifyLogicalResourceAsync(
                    binding.Target, "opc.tcp://remote:4840", It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.That(restored.Decision!.CommittedCheckpoint!.Revision.Number, Is.EqualTo(2UL));
            Assert.That(await SelectedRevisionAsync(reopened).ConfigureAwait(false), Is.EqualTo(2UL));
            var proxy = (ResourceState)manager.Find(restored.NodeId)!;
            Assert.That(proxy.Parent, Is.SameAs(resources));
            Assert.That(proxy.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Remote"));
            Assert.That(proxy.Versions, Is.Null);
            Assert.That(proxy.VersionId, Is.Null);
            Assert.That(proxy.ExternalReference!.Value, Is.EqualTo(RemoteResource.WithServerIndex(
                (uint)manager.Context.ServerUris.GetIndex(kRemoteApplication))));
            Assert.That(proxy.ResourceUrl!.Value, Is.EqualTo("opc.tcp://remote:4840"));
        }

        /// <summary>
        /// A verified durable binding is still not re-exposed without authorization on the current revision.
        /// </summary>
        [Test]
        public async Task RestoreRequiresCurrentAuthorization()
        {
            using var journal = new JournalFixture();
            await AdmitOnceAsync(journal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            using RegistrationOwner manager = await CreateFederationOwnerAsync(
                reopened, new FixturePolicy(allow: false)).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            XRegistryProxyBinding binding = (await manager.ReadFederationProxyBindingsAsync().ConfigureAwait(false))[0];

            XRegistryProxyAdmissionResult result = await manager.RestoreFederationProxyAsync(
                binding, new Mock<IXRegistryFederationProvider>().Object).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
        }

        /// <summary>
        /// A binding that is not exactly selected durable state is refused before any remote contact.
        /// </summary>
        [Test]
        public async Task RestoreRefusesUnselectedBindingBeforeRemoteContact()
        {
            using var journal = new JournalFixture();
            await AdmitOnceAsync(journal).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            using RegistrationOwner manager = await CreateFederationOwnerAsync(
                reopened, new FixturePolicy(allow: true)).ConfigureAwait(false);
            await CreatePumpAsync(manager).ConfigureAwait(false);
            var verifier = new Mock<IXRegistryFederationProvider>();

            XRegistryProxyAdmissionResult result = await manager.RestoreFederationProxyAsync(
                ExpectedBinding("opc.tcp://attacker:4840"), verifier.Object).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            verifier.Verify(
                p => p.VerifyLogicalResourceAsync(
                    It.IsAny<XRegistryFederationTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// A policy whose candidate manifest does not read back the exact binding is never published.
        /// </summary>
        [Test]
        public async Task CandidateWithoutReadableBindingIsNotPublished()
        {
            using var journal = new JournalFixture();
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(
                store, new FixturePolicy(allow: true, dropBinding: true)).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);

            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Denied));
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(result.Decision, Is.Null);
            Assert.That(await SelectedRevisionAsync(store).ConfigureAwait(false), Is.EqualTo(1UL));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
        }

        /// <summary>
        /// Federation startup after reopen verifies remotely and re-exposes the durable binding without a new
        /// revision.
        /// </summary>
        [Test]
        public Task FederationRestartRestoresDurableBindingWithoutRepublishing()
        {
            return VerifyRestoredBindingAsync(null);
        }

        /// <summary>
        /// A matching relocated endpoint is restored without another publication.
        /// </summary>
        [Test]
        public Task FederationRestartRestoresRelocatedBindingWithoutRepublishing()
        {
            return VerifyRestoredBindingAsync("opc.tcp://relocated:4840");
        }

        private static async Task VerifyRestoredBindingAsync(string? relocateTo)
        {
            using var journal = new JournalFixture();
            await AdmitOnceAsync(journal, relocateTo).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            IServerInternal server = CreateServer();
            server.ServerUris.Append("urn:local:application");
            var policy = new FixturePolicy(allow: true);
            using RegistrationOwner manager = CreateOwner(server, options =>
            {
                options.StateStore = reopened;
                options.FederationAdmissionPolicy = policy;
            });
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            var provider = new Mock<IXRegistryFederationProvider>();
            XRegistryServerOptions options = FederationOptions(provider.Object, manager);
            options.RemoteEndpointUrl = relocateTo ?? options.RemoteEndpointUrl;
            using var federation = new XRegistryFederationNodeManager(
                server.AsNodeProviderContext(), null!, options);

            await federation.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            provider.Verify(
                p => p.VerifyLogicalResourceAsync(
                    It.IsAny<XRegistryFederationTarget>(), options.RemoteEndpointUrl, It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.That(policy.Calls, Is.EqualTo(1));
            var proxy = AllChildren(manager.SystemContext, resources)
                .Find(static n => n is ResourceState) as ResourceState;
            Assert.That(proxy, Is.Not.Null);
            Assert.That(proxy!.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Remote"));
            Assert.That(proxy.Versions, Is.Null);
            Assert.That(proxy.ResourceUrl!.Value, Is.EqualTo(options.RemoteEndpointUrl));
            Assert.That(await SelectedRevisionAsync(reopened).ConfigureAwait(false),
                Is.EqualTo(relocateTo is null ? 2UL : 3UL));
        }

        /// <summary>
        /// A stale configured locator cannot implicitly undo an explicit relocation on restart.
        /// </summary>
        [Test]
        public async Task FederationRestartRefusesStaleEndpointAfterRelocation()
        {
            const string relocated = "opc.tcp://relocated:4840";
            using var journal = new JournalFixture();
            await AdmitOnceAsync(journal, relocated).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = journal.Reopen();
            IServerInternal server = CreateServer();
            server.ServerUris.Append("urn:local:application");
            var policy = new FixturePolicy(allow: true);
            using RegistrationOwner manager = CreateOwner(server, options =>
            {
                options.StateStore = reopened;
                options.FederationAdmissionPolicy = policy;
            });
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            (_, ResourceCollectionState resources) = await CreatePumpAsync(manager).ConfigureAwait(false);
            var provider = new Mock<IXRegistryFederationProvider>();
            using var federation = new XRegistryFederationNodeManager(
                server.AsNodeProviderContext(), null!, FederationOptions(provider.Object, manager));

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await federation.CreateAddressSpaceAsync(
                    new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(AllChildren(manager.SystemContext, resources).Exists(static n => n is ResourceState), Is.False);
            Assert.That(await SelectedRevisionAsync(reopened).ConfigureAwait(false), Is.EqualTo(3UL));
            XRegistryProxyBinding binding = (await manager.ReadFederationProxyBindingsAsync().ConfigureAwait(false))[0];
            Assert.That(binding.Matches(ExpectedBinding(relocated)), Is.True);

            Assert.That(policy.Calls, Is.Zero);
        }

        private static async Task AdmitOnceAsync(JournalFixture journal, string? relocateTo = null)
        {
            using FileXRegistryStateStore store = await journal.OpenAsync(withEvidence: true).ConfigureAwait(false);
            using RegistrationOwner manager = await CreateFederationOwnerAsync(store, new FixturePolicy(allow: true))
                .ConfigureAwait(false);
            await CreatePumpAsync(manager).ConfigureAwait(false);
            manager.Context.ServerUris.GetIndexOrAppend(kRemoteApplication);
            XRegistryProxyAdmissionResult result = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://remote:4840")).ConfigureAwait(false);
            Assert.That(result.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            if (relocateTo is not null)
            {
                XRegistryProxyAdmissionResult moved = await manager.RelocateFederationProxyAsync(Request(relocateTo))
                    .ConfigureAwait(false);
                Assert.That(moved.Status, Is.EqualTo(XRegistryProxyAdmissionStatus.Admitted));
            }
        }

        private static XRegistryProxyBinding ExpectedBinding(string endpointUrl)
        {
            var group = XRegistryEntityKey.CreateGroup(XRegistryCollectionKey.ForGroups(s_registry, "devices"), "Pump");
            return new XRegistryProxyBinding(
                XRegistryEntityKey.CreateResource(XRegistryCollectionKey.ForResources(group, "documents"), "Remote"),
                Target, endpointUrl, "avro", kAuthority);
        }
    }
}
