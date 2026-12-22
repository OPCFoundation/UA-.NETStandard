// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Tests state-store contract behavior independently of filesystem barriers and wire status mapping.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    public sealed class XRegistryStateStoreContractTests
    {
        /// <summary>
        /// A later checkpoint cannot provide the payload for an earlier view, even for the same Version.
        /// </summary>
        [Test]
        [Property("CTT", "XREG-CTT-168 (retained revision only)")]
        public async Task CapturedViewResolvesPayloadOnlyFromItsRetainedCheckpoint()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey version = CreateVersion(root, "v1");
            var store = new InMemoryResourceStore();
            byte[] oldBytes = [1, 2];
            byte[] newBytes = [3, 4, 5];
            await store.WriteAsync("old-blob", 0, ByteString.From(oldBytes)).ConfigureAwait(false);
            byte[] oldDigest = Convert.FromBase64String("oShx/uIQ+4YZKR6uoZRYHL0lMeSyN1nSJfaAaSP2MiI=");
            XRegistryStateCheckpoint first = Checkpoint(
                root, 0, 1, 42, [new(version, "old-blob", oldBytes.Length, ByteString.From(oldDigest))]);
            var pinned = new XRegistryStateView(first.Revision, "Viewer");
            await using IXRegistryStateRevisionLease oldLease = CreateLease(first);

            await store.WriteAsync("new-blob", 0, ByteString.From(newBytes)).ConfigureAwait(false);
            byte[] newDigest = Convert.FromBase64String("KEhpiqSzQx49sGw0PKLLBFX4qvFshc3YKMkt333BNPg=");
            XRegistryStateCheckpoint second = Checkpoint(
                root, 1, 2, 43, [new(version, "new-blob", newBytes.Length, ByteString.From(newDigest))]);
            var fresh = new XRegistryStateView(second.Revision, "Viewer");
            await using IXRegistryStateRevisionLease newLease = CreateLease(second);

            Assert.That(pinned.TryResolvePayload(newLease, "Viewer", version, out var selected), Is.False);
            Assert.That(selected, Is.Null);
            Assert.That(pinned.TryResolvePayload(oldLease, "Viewer", version, out var original), Is.True);
            Assert.That(fresh.TryResolvePayload(newLease, "Viewer", version, out var updated), Is.True);
            ByteString oldRead = await store.ReadAsync(original!.ResourceStoreKey, 0, 10).ConfigureAwait(false);
            ByteString newRead = await store.ReadAsync(updated!.ResourceStoreKey, 0, 10).ConfigureAwait(false);
            Assert.That(oldLease.Checkpoint.Manifest.Span.ToArray(), Is.EqualTo(new byte[] { 42 }));
            Assert.That(newLease.Checkpoint.Manifest.Span.ToArray(), Is.EqualTo(new byte[] { 43 }));
            Assert.That(oldRead.Span.ToArray(), Is.EqualTo(oldBytes));
            Assert.That(newRead.Span.ToArray(), Is.EqualTo(newBytes));
        }

        /// <summary>
        /// Refuses unavailable or changed policy, without selecting a fallback payload.
        /// </summary>
        [Property("CTT", "XREG-CTT-179 (authorization view binding only)")]
        [TestCase(null)]
        [TestCase("viewer")]
        [TestCase("Restricted")]
        public void CapturedViewRefusesMissingOrDifferentReauthorization(string? reauthorizedViewKey)
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey version = CreateVersion(root, "v1");
            XRegistryStateCheckpoint checkpoint = Checkpoint(
                root, 1, 1, 42, [Payload(version, "blob", 4)]);
            var view = new XRegistryStateView(checkpoint.Revision, "Viewer");
            var lease = new Mock<IXRegistryStateRevisionLease>();
            lease.SetupGet(value => value.Checkpoint).Returns(checkpoint);

            Assert.That(view.TryResolvePayload(lease.Object, "Viewer", version, out var selected), Is.True);
            Assert.That(selected?.ResourceStoreKey, Is.EqualTo("blob"));
            Assert.That(view.TryResolvePayload(lease.Object, reauthorizedViewKey, version, out selected), Is.False);
            Assert.That(selected, Is.Null);
            lease.VerifyGet(value => value.Checkpoint, Times.Once);
        }

        /// <summary>
        /// Separates a real zero-length payload from missing content and never resolves a logical default.
        /// </summary>
        [Test]
        public void PayloadSelectionDistinguishesEmptyFromAbsentWithoutDefaultFallback()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey version = CreateVersion(root, "v1");
            XRegistryEntityKey missing = CreateVersion(root, "v2");
            XRegistryStateCheckpoint checkpoint = Checkpoint(root, 0, 1, 42, [Payload(version, "empty", 0, 0)]);
            var view = new XRegistryStateView(checkpoint.Revision, "Viewer");
            IXRegistryStateRevisionLease lease = CreateLease(checkpoint);

            Assert.That(view.TryResolvePayload(lease, "Viewer", version, out var selected), Is.True);
            Assert.That(selected?.ResourceStoreKey, Is.EqualTo("empty"));
            Assert.That(selected?.Length, Is.Zero);
            Assert.That(view.TryResolvePayload(lease, "Viewer", missing, out selected), Is.False);
            Assert.That(selected, Is.Null);
            Assert.That(view.TryResolvePayload(lease, "Viewer", version.Parent!, out selected), Is.False);
            Assert.That(selected, Is.Null);
            Assert.That(view.TryResolvePayload(lease, "Viewer", CreateVersion(root, "V1"), out selected), Is.False);
            Assert.That(selected, Is.Null);
        }

        /// <summary>
        /// Preparation copies the manifest, digest and reference collection before the caller can change them.
        /// </summary>
        [Test]
        public void CheckpointOwnsInputBuffersAndPayloadAssociations()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey version = CreateVersion(root, "v1");
            byte[] manifest = [11, 12];
            byte[] digest = new byte[32];
            digest[0] = 13;
            XRegistryPayloadReference[] refs =
                [new(version, "blob", 2, new ByteString(new ReadOnlyMemory<byte>(digest)))];
            var checkpoint = new XRegistryStateCheckpoint(
                Revision(root, 0, 1),
                new ByteString(new ReadOnlyMemory<byte>(manifest)),
                new ArrayOf<XRegistryPayloadReference>(refs));
            manifest[0] = 21;
            digest[0] = 22;
            refs[0] = Payload(version, "substitution", 23);
            var view = new XRegistryStateView(checkpoint.Revision, "Viewer");

            Assert.That(checkpoint.Manifest.Span.ToArray(), Is.EqualTo(new byte[] { 11, 12 }));
            Assert.That(checkpoint.Payloads[0].ResourceStoreKey, Is.EqualTo("blob"));
            Assert.That(view.TryResolvePayload(CreateLease(checkpoint), "Viewer", version, out var selected), Is.True);
            Assert.That(selected?.ResourceStoreKey, Is.EqualTo("blob"));
            Assert.That(selected?.Sha256.Span[0], Is.EqualTo(13));
        }

        /// <summary>
        /// Refuses foreign or duplicate Version mappings and contradictory claims for shared immutable content.
        /// </summary>
        [Test]
        public void CheckpointRejectsForeignDuplicateAndContradictoryPayloads()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            var other = XRegistryEntityKey.CreateRegistry("other");
            XRegistryEntityKey version = CreateVersion(root, "v1");
            XRegistryEntityKey nextVersion = CreateVersion(root, "v2");
            XRegistryPayloadReference original = Payload(version, "blob", 4);

            Assert.That(() => Checkpoint(root, 1, 1, 42, [Payload(CreateVersion(other, "v1"), "blob", 4)]),
                Throws.ArgumentException);
            Assert.That(() => Checkpoint(root, 1, 1, 42, [original, original]), Throws.ArgumentException);
            Assert.That(() => Checkpoint(root, 1, 1, 42, [original, Payload(nextVersion, "blob", 5)]),
                Throws.ArgumentException);
            Assert.That(() => Checkpoint(root, 1, 1, 42, [original, Payload(nextVersion, "blob", 4)]), Throws.Nothing);
            Assert.That(() => Payload(version.Parent!, "blob", 4), Throws.ArgumentException);
            XRegistryEntityKey metadata = XRegistryEntityKey.CreateMetadataResource(version.Parent!.OwningCollection!,
                "metadata");
            Assert.That(() => Payload(XRegistryEntityKey.CreateVersion(metadata, "v1"), "blob", 4),
                Throws.ArgumentException);
        }

        /// <summary>
        /// A matching revision number does not substitute for the Registry, decision or reauthorized view.
        /// </summary>
        [Test]
        [Property("Contract", "P1")]
        public void PreflightRefusesStaleRegistryDecisionOrPolicy()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            var other = XRegistryEntityKey.CreateRegistry("other");
            XRegistryStateCheckpoint current = Checkpoint(root, 1, 1, 42, []);
            XRegistryStateCheckpoint candidate = Checkpoint(root, 2, 2, 43, []);
            var publication = new XRegistryStatePublication(new(current.Revision, "Editor"), candidate);

            Assert.That(publication.CanPublish(current, "Editor"), Is.True);
            Assert.That(publication.CanPublish(current, "editor"), Is.False);
            Assert.That(publication.CanPublish(current, null), Is.False);
            Assert.That(publication.CanPublish(Checkpoint(root, 0, 1, 42, []), "Editor"), Is.False);
            Assert.That(publication.CanPublish(Checkpoint(root, 1, 3, 42, []), "Editor"), Is.False);
            Assert.That(publication.CanPublish(Checkpoint(other, 1, 1, 42, []), "Editor"), Is.False);
            Assert.That(publication.CanPublish(candidate, "Editor"), Is.False);
        }

        /// <summary>
        /// Allows verified reuse only for the same bytes; a replacement must have a fresh immutable key.
        /// </summary>
        [Test]
        [Property("Contract", "P1/P2")]
        public void PreflightRefusesChangingBlobEvidenceAtAnExistingKey()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey version = CreateVersion(root, "v1");
            XRegistryEntityKey nextVersion = CreateVersion(root, "v2");
            XRegistryStateCheckpoint current = Checkpoint(root, 1, 1, 42, [Payload(version, "blob", 4)]);
            var expected = new XRegistryStateView(current.Revision, "Editor");

            Assert.That(new XRegistryStatePublication(expected,
                Checkpoint(root, 2, 2, 43, [Payload(nextVersion, "blob", 4)])).CanPublish(current, "Editor"),
                Is.True);
            Assert.That(new XRegistryStatePublication(expected,
                Checkpoint(root, 2, 2, 43, [Payload(version, "new-blob", 5)])).CanPublish(current, "Editor"),
                Is.True);
            Assert.That(new XRegistryStatePublication(expected,
                Checkpoint(root, 2, 2, 43, [Payload(nextVersion, "blob", 5)])).CanPublish(current, "Editor"),
                Is.False);
            Assert.That(new XRegistryStatePublication(expected,
                Checkpoint(root, 2, 2, 43, [Payload(nextVersion, "blob", 4, 2)])).CanPublish(current, "Editor"),
                Is.False);
        }

        /// <summary>
        /// Requires a new decision and a strictly later revision of the same Registry.
        /// </summary>
        [Test]
        [Property("Contract", "P1/P4")]
        public void PublicationRejectsAnOldForeignOrReusedAttemptStamp()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            var other = XRegistryEntityKey.CreateRegistry("other");
            var expected = new XRegistryStateView(Revision(root, 1, 1), "Editor");

            Assert.That(() => new XRegistryStatePublication(expected, Checkpoint(root, 2, 2, 43, [])),
                Throws.Nothing);
            Assert.That(() => new XRegistryStatePublication(expected, Checkpoint(other, 2, 2, 43, [])),
                Throws.ArgumentException);
            Assert.That(() => new XRegistryStatePublication(expected, Checkpoint(root, 0, 2, 43, [])),
                Throws.ArgumentException);
            Assert.That(() => new XRegistryStatePublication(expected, Checkpoint(root, 1, 2, 43, [])),
                Throws.ArgumentException);
            Assert.That(() => new XRegistryStatePublication(expected, Checkpoint(root, 2, 1, 43, [])),
                Throws.ArgumentException);
        }

        /// <summary>
        /// Validates a separately recovered checkpoint without requiring its associations to be ordered.
        /// </summary>
        [Test]
        [Property("Contract", "P4/P5/P6")]
        public void MatchingDurableDecisionCarriesOnlyTheExactCheckpoint()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey first = CreateVersion(root, "v1");
            XRegistryEntityKey second = CreateVersion(root, "v2");
            var publication = new XRegistryStatePublication(
                new(Revision(root, 1, 1), "Editor"),
                Checkpoint(root, 2, 2, 43, [Payload(first, "a", 4), Payload(second, "b", 5)]));
            XRegistryStateCheckpoint recovered = Checkpoint(
                root, 2, 2, 43, [Payload(second, "b", 5), Payload(first, "a", 4)]);

            XRegistryStateDecision result = publication.ConfirmDecision(XRegistryStateDecision.Durable(recovered));

            Assert.That(result.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            Assert.That(result.CommittedCheckpoint, Is.SameAs(recovered));
            Assert.That(result.AttemptedRevision, Is.EqualTo(publication.Candidate.Revision));
        }

        /// <summary>
        /// Rejects a success receipt with inconsistent content, and never interprets a foreign refusal as rollback.
        /// </summary>
        [Test]
        [Property("Contract", "P4/P5/P6")]
        public void ContradictoryOrMissingReceiptsStayIndeterminateWithoutCheckpoint()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            XRegistryEntityKey first = CreateVersion(root, "v1");
            XRegistryEntityKey second = CreateVersion(root, "v2");
            var publication = new XRegistryStatePublication(
                new(Revision(root, 1, 1), "Editor"),
                Checkpoint(root, 2, 2, 43, [Payload(first, "a", 4)]));

            XRegistryStateDecision?[] mismatched =
            [
                XRegistryStateDecision.Durable(Checkpoint(root, 2, 2, 42, [Payload(first, "a", 4)])),
                XRegistryStateDecision.Durable(Checkpoint(root, 2, 2, 43, [Payload(first, "a", 5)])),
                XRegistryStateDecision.Durable(Checkpoint(root, 2, 2, 43, [Payload(second, "a", 4)])),
                XRegistryStateDecision.Durable(Checkpoint(root, 2, 2, 43, [])),
                XRegistryStateDecision.NotPublished(Revision(root, 2, 3)),
                null
            ];
            foreach (XRegistryStateDecision? receipt in mismatched)
            {
                XRegistryStateDecision result = publication.ConfirmDecision(receipt);
                Assert.That(result.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
                Assert.That(result.CommittedCheckpoint, Is.Null);
                Assert.That(result.AttemptedRevision, Is.EqualTo(publication.Candidate.Revision));
            }
        }

        /// <summary>
        /// Keeps refusal, observed publication without barriers, and unknown publication distinct.
        /// </summary>
        [Test]
        [Property("Contract", "P4")]
        public void PublicationDoesNotTurnUncertainOutcomesIntoRefusalOrSuccess()
        {
            var root = XRegistryEntityKey.CreateRegistry("primary");
            var publication = new XRegistryStatePublication(
                new(Revision(root, 0, 1), "Editor"),
                Checkpoint(root, 1, 2, 43, []));
            XRegistryStateRevision attempt = publication.Candidate.Revision;

            XRegistryStateDecision[] decisions =
            [
                XRegistryStateDecision.NotPublished(attempt),
                XRegistryStateDecision.DurabilityUncertain(attempt),
                XRegistryStateDecision.Indeterminate(attempt)
            ];
            Assert.That(publication.ConfirmDecision(decisions[0]).Disposition,
                Is.EqualTo(XRegistryStateDisposition.NotPublished));
            Assert.That(publication.ConfirmDecision(decisions[1]).Disposition,
                Is.EqualTo(XRegistryStateDisposition.DurabilityUncertain));
            Assert.That(publication.ConfirmDecision(decisions[2]).Disposition,
                Is.EqualTo(XRegistryStateDisposition.Indeterminate));
            foreach (XRegistryStateDecision decision in decisions)
            {
                Assert.That(publication.ConfirmDecision(decision).CommittedCheckpoint, Is.Null);
            }
        }

        private static IXRegistryStateRevisionLease CreateLease(XRegistryStateCheckpoint checkpoint)
        {
            var lease = new Mock<IXRegistryStateRevisionLease>();
            lease.SetupGet(value => value.Checkpoint).Returns(checkpoint);
            return lease.Object;
        }

        private static XRegistryStateCheckpoint Checkpoint(
            XRegistryEntityKey root,
            ulong number,
            int token,
            byte manifest,
            ArrayOf<XRegistryPayloadReference> payloads)
        {
            return new(Revision(root, number, token), ByteString.From(manifest), payloads);
        }

        private static XRegistryStateRevision Revision(XRegistryEntityKey root, ulong number, int token)
        {
            return new(root, number, new Guid(token, 0, 0, new byte[8]));
        }

        private static XRegistryPayloadReference Payload(
            XRegistryEntityKey version,
            string key,
            byte marker,
            long length = 1)
        {
            byte[] digest = new byte[32];
            digest[0] = marker;
            return new(version, key, length, ByteString.From(digest));
        }

        private static XRegistryEntityKey CreateVersion(XRegistryEntityKey root, string versionId)
        {
            var group = XRegistryEntityKey.CreateGroup(XRegistryCollectionKey.ForGroups(root, "devices"), "Pump");
            var resource = XRegistryEntityKey.CreateResource(
                XRegistryCollectionKey.ForResources(group, "schemas"), "Shared");
            return XRegistryEntityKey.CreateVersion(resource, versionId);
        }
    }
}
