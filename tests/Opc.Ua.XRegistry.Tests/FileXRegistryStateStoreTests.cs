// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Exercises local file reopening and controlled failures, not power-loss or distributed durability.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    public sealed class FileXRegistryStateStoreTests
    {
        /// <summary>
        /// Reopening preserves exact checkpoint data, reservations, payload bytes and past decisions.
        /// </summary>
        [Test]
        [Property("CTT", "XREG-CTT-091/092 (retained checkpoint evidence only)")]
        public async Task ReopenKeepsManifestExactPayloadReservationsAndHistoricalDecisions()
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            XRegistryStateCheckpoint candidate = fixture.Checkpoint(1, includeNewReservation: true);
            using (FileXRegistryStateStore first = fixture.Open())
            {
                await first.InitializeAsync(original).ConfigureAwait(false);
                await using IXRegistryStateRevisionLease old = await first.CaptureAsync(fixture.Registry)
                    .ConfigureAwait(false);
                XRegistryStateDecision committed = await first.PublishAsync(
                    Publication(original, candidate), AllowAsync).ConfigureAwait(false);
                Assert.That(committed.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                Assert.That(old.Checkpoint.Manifest[0], Is.Zero);
                Assert.That(Assignment(old.Checkpoint, fixture.Groups, "another"), Is.Null);
            }
            using FileXRegistryStateStore reopened = fixture.Open();
            await using IXRegistryStateRevisionLease lease = await reopened.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            XRegistryStateCheckpoint checkpoint = lease.Checkpoint;
            Assert.That(checkpoint.Revision, Is.EqualTo(candidate.Revision));
            Assert.That(checkpoint.Manifest[0], Is.EqualTo(1));
            Assert.That(Assignment(checkpoint, fixture.Groups, "Source"), Is.EqualTo("Pump"));
            Assert.That(Assignment(checkpoint, fixture.Groups, "source"), Is.EqualTo("Other"));
            Assert.That(Assignment(checkpoint, fixture.Groups, "another"), Is.EqualTo("Added"));
            Assert.That(Assignment(checkpoint, fixture.Resources, "Source"), Is.EqualTo("Shared"));
            Assert.That(checkpoint.Payloads[0].Version.Xid, Is.EqualTo("/devices/Pump/docs/Shared/versions/Old"));
            Assert.That(checkpoint.Payloads[0].ResourceStoreKey, Is.EqualTo("original"));
            ByteString bytes = await reopened.PayloadStore.ReadAsync("original", 0, 4).ConfigureAwait(false);
            Assert.That(bytes.Length, Is.EqualTo(2));
            Assert.That(bytes[0], Is.EqualTo(1));
            Assert.That(bytes[1], Is.EqualTo(2));
            Assert.That(() => reopened.PayloadStore.WriteAsync("original", 0, ByteString.From(9)),
                Throws.TypeOf<NotSupportedException>());
            XRegistryStateDecision historical = await reopened.LookupDecisionAsync(original.Revision)
                .ConfigureAwait(false);
            Assert.That(historical.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            Assert.That(historical.CommittedCheckpoint!.Manifest[0], Is.Zero);
            Assert.That(Assignment(historical.CommittedCheckpoint, fixture.Groups, "another"), Is.Null);
            XRegistryStateDecision unknown = await reopened.LookupDecisionAsync(fixture.Checkpoint(2).Revision)
                .ConfigureAwait(false);
            Assert.That(unknown.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
        }

        /// <summary>
        /// A refused exact preflight and a stale revision append no bytes.
        /// </summary>
        [Test]
        [Property("Contract", "P1")]
        public async Task FencedRefusalAndStaleRevisionLeaveJournalUnchanged()
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            using FileXRegistryStateStore store = fixture.Open();
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            await store.InitializeAsync(original).ConfigureAwait(false);
            long length = new FileInfo(fixture.JournalPath).Length;
            XRegistryStateCheckpoint candidate = fixture.Checkpoint(2, includeNewReservation: true);
            int checks = 0;
            XRegistryStateDecision denied = await store.PublishAsync(Publication(original, candidate), (selected, _) =>
            {
                checks++;
                Assert.That(selected.Revision, Is.EqualTo(original.Revision));
                return new ValueTask<string?>("other-view");
            }).ConfigureAwait(false);
            XRegistryStateDecision stale = await store.PublishAsync(
                Publication(fixture.Checkpoint(1), candidate), (_, _) =>
                {
                    checks++;
                    return new ValueTask<string?>("authorized");
                }).ConfigureAwait(false);
            Assert.That(denied.Disposition, Is.EqualTo(XRegistryStateDisposition.NotPublished));
            Assert.That(stale.Disposition, Is.EqualTo(XRegistryStateDisposition.NotPublished));
            Assert.That(checks, Is.EqualTo(1));
            Assert.That(new FileInfo(fixture.JournalPath).Length, Is.EqualTo(length));
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Revision, Is.EqualTo(original.Revision));
        }

        /// <summary>
        /// Bootstrap cannot replace an established journal, and a reused decision token cannot append a new frame.
        /// </summary>
        [Test]
        public async Task BootstrapAndReusedDecisionCannotReplaceEstablishedHistory()
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            using FileXRegistryStateStore store = fixture.Open();
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            XRegistryStateCheckpoint candidate = fixture.Checkpoint(1, includeNewReservation: true);
            await store.InitializeAsync(original).ConfigureAwait(false);
            _ = await Assert.ThrowsAsync<IOException>(
                () => store.InitializeAsync(candidate).AsTask()).ConfigureAwait(false);
            _ = await store.PublishAsync(Publication(original, candidate), AllowAsync).ConfigureAwait(false);

            XRegistryStateCheckpoint later = fixture.Checkpoint(2);
            var reused = new XRegistryStateCheckpoint(
                new XRegistryStateRevision(fixture.Registry, later.Revision.Number, original.Revision.DecisionId),
                later.Manifest, later.Payloads, candidate.AllocationCollections);
            long length = new FileInfo(fixture.JournalPath).Length;
            XRegistryStateDecision result = await store.PublishAsync(Publication(candidate, reused), (_, _) =>
                throw new AssertionException("A reused decision reached preflight.")).ConfigureAwait(false);
            Assert.That(result.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
            Assert.That(new FileInfo(fixture.JournalPath).Length, Is.EqualTo(length));
            XRegistryStateDecision previous = await store.LookupDecisionAsync(original.Revision).ConfigureAwait(false);
            Assert.That(previous.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            Assert.That(previous.CommittedCheckpoint!.Manifest[0], Is.Zero);
            await using IXRegistryStateRevisionLease current = await store.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(current.Checkpoint.Revision, Is.EqualTo(candidate.Revision));
        }

        /// <summary>
        /// Deterministic append interruptions exercise refusal, torn recovery and ambiguous publication.
        /// </summary>
        [Property("Contract", "P3/P4/P6 (injected, real files)")]
        [TestCase(0, XRegistryStateDisposition.NotPublished, false, false)]
        [TestCase(1, XRegistryStateDisposition.Indeterminate, true, false)]
        [TestCase(2, XRegistryStateDisposition.DurabilityUncertain, false, true)]
        [TestCase(3, XRegistryStateDisposition.Indeterminate, false, true)]
        public async Task AppendFaultDoesNotAcknowledgeUnprovedDecision(
            int phase,
            XRegistryStateDisposition expected,
            bool torn,
            bool complete)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            XRegistryStateCheckpoint candidate = fixture.Checkpoint(1, includeNewReservation: true);
            using (FileXRegistryStateStore faulted = fixture.Open(stage =>
            {
                if ((int)stage == phase)
                {
                    throw new IOException("Injected append interruption.");
                }
            }))
            {
                await faulted.InitializeAsync(original).ConfigureAwait(false);
                XRegistryStateDecision outcome = await faulted.PublishAsync(
                    Publication(original, candidate), AllowAsync).ConfigureAwait(false);
                Assert.That(outcome.Disposition, Is.EqualTo(expected));
                Assert.That(outcome.CommittedCheckpoint, Is.Null);
                Assert.That(outcome.AttemptedRevision, Is.EqualTo(candidate.Revision));
            }
            using FileXRegistryStateStore reopened = fixture.Open();
            XRegistryStateDecision lookup = await reopened.LookupDecisionAsync(candidate.Revision)
                .ConfigureAwait(false);
            if (torn)
            {
                Assert.That(lookup.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
                _ = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                {
                    await using IXRegistryStateRevisionLease _ = await reopened.CaptureAsync(fixture.Registry)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);
                return;
            }
            await using IXRegistryStateRevisionLease lease = await reopened.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Revision, Is.EqualTo(complete ? candidate.Revision : original.Revision));
            Assert.That(Assignment(lease.Checkpoint, fixture.Groups, "another"), Is.EqualTo(complete ? "Added" : null));
            Assert.That(lookup.Disposition,
                Is.EqualTo(complete ? XRegistryStateDisposition.Durable : XRegistryStateDisposition.Indeterminate));
        }

        /// <summary>
        /// Recovery rejects missing or corrupt selected evidence instead of reopening an earlier frame.
        /// </summary>
        [Property("CTT", "XREG-CTT-091 (recovery refusal only)")]
        [TestCase("journal")]
        [TestCase("checksum")]
        [TestCase("payload")]
        [TestCase("digest")]
        [TestCase("owner")]
        [TestCase("model")]
        public async Task CorruptMissingOrMismatchedEvidenceRefusesRecovery(string failure)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            XRegistryStateCheckpoint candidate = fixture.Checkpoint(1, includeNewReservation: true);
            using (FileXRegistryStateStore initialized = fixture.Open())
            {
                await initialized.InitializeAsync(original).ConfigureAwait(false);
                XRegistryStateDecision committed = await initialized.PublishAsync(
                    Publication(original, candidate), AllowAsync).ConfigureAwait(false);
                Assert.That(committed.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            }
            await fixture.DamageAsync(failure).ConfigureAwait(false);
            using FileXRegistryStateStore reopened = fixture.Open(
                alternateOwner: failure == "owner", invalidateModel: failure == "model");
            await Assert.ThatAsync(async () =>
            {
                await using IXRegistryStateRevisionLease _ = await reopened.CaptureAsync(fixture.Registry)
                    .ConfigureAwait(false);
            }, failure == "journal" ? Throws.TypeOf<FileNotFoundException>() : Throws.TypeOf<InvalidDataException>())
                .ConfigureAwait(false);
            XRegistryStateDecision lookup = await reopened.LookupDecisionAsync(original.Revision)
                .ConfigureAwait(false);
            Assert.That(lookup.Disposition, Is.EqualTo(XRegistryStateDisposition.Indeterminate));
        }

        /// <summary>
        /// Replacing an old assignment or introducing unprepared blob evidence cannot reach preflight/publication.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CannotRemapReservationsOrIntroduceUnpreparedPayloads(bool blob)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            using FileXRegistryStateStore store = fixture.Open();
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            await store.InitializeAsync(original).ConfigureAwait(false);
            long length = new FileInfo(fixture.JournalPath).Length;
            XRegistryStateCheckpoint invalid = fixture.Checkpoint(1, remap: !blob, unprepared: blob);

            _ = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                _ = await store.PublishAsync(Publication(original, invalid), (_, _) =>
                    throw new AssertionException("Invalid evidence reached preflight.")).ConfigureAwait(false);
            }).ConfigureAwait(false);
            Assert.That(new FileInfo(fixture.JournalPath).Length, Is.EqualTo(length));
            await using IXRegistryStateRevisionLease lease = await store.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(Assignment(lease.Checkpoint, fixture.Groups, "Source"), Is.EqualTo("Pump"));
        }

        /// <summary>
        /// A staged payload remains readable by its immutable key after reopen and later selection.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Property("Contract", "P2 (local journal payload only)")]
        public async Task StagedPayloadSurvivesReopenAndLaterSelection(bool empty)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            ByteString bytes = empty ? ByteString.From([]) : ByteString.From(10, 20, 30);
            XRegistryStateCheckpoint candidate = AddPayload(original, 1, fixture.NewVersion, "inline", bytes);
            using (FileXRegistryStateStore store = fixture.Open())
            {
                await store.InitializeAsync(original).ConfigureAwait(false);
                XRegistryStateDecision result = await store.PublishWithPayloadAsync(
                    Publication(original, candidate), fixture.NewVersion, bytes, AllowAsync).ConfigureAwait(false);
                Assert.That(result.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                Assert.That(result.CommittedCheckpoint!.Matches(candidate), Is.True);
            }
            using FileXRegistryStateStore reopened = fixture.Open();
            await using IXRegistryStateRevisionLease lease = await reopened.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Matches(candidate), Is.True);
            Assert.That(await reopened.PayloadStore.GetLengthAsync("inline").ConfigureAwait(false),
                Is.EqualTo(bytes.Length));
            ByteString tail = await reopened.PayloadStore.ReadAsync("inline", 1, 50).ConfigureAwait(false);
            Assert.That(tail.IsNull, Is.False);
            Assert.That(tail, Is.EqualTo(empty ? ByteString.From([]) : ByteString.From(20, 30)));
            Assert.That(await reopened.PayloadStore.ReadAsync("original", 0, 20).ConfigureAwait(false),
                Is.EqualTo(ByteString.From(1, 2)));

            XRegistryStateCheckpoint next = fixture.Checkpoint(2);
            Assert.That((await reopened.PublishAsync(Publication(candidate, next), AllowAsync).ConfigureAwait(false))
                .Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            using FileXRegistryStateStore latest = fixture.Open();
            await using IXRegistryStateRevisionLease selected = await latest.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(selected.Checkpoint.TryGetPayload(fixture.NewVersion, out _), Is.False);
            XRegistryStateDecision historical = await latest.LookupDecisionAsync(candidate.Revision)
                .ConfigureAwait(false);
            Assert.That(historical.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
            Assert.That(historical.CommittedCheckpoint!.Matches(candidate), Is.True);
            Assert.That(await latest.PayloadStore.ReadAsync("inline", 0, 50).ConfigureAwait(false), Is.EqualTo(bytes));
        }

        /// <summary>
        /// A stale attempt does not call preflight; a refused current attempt does, and neither appends.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RefusedOrStaleStageDoesNotExposePayload(bool stale)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            XRegistryStateCheckpoint current = stale ? fixture.Checkpoint(1) : original;
            var bytes = ByteString.From(20, 30);
            XRegistryStateCheckpoint candidate = AddPayload(current, 2, fixture.NewVersion, "inline", bytes);
            long journalLength;
            using (FileXRegistryStateStore store = fixture.Open())
            {
                await store.InitializeAsync(original).ConfigureAwait(false);
                if (stale)
                {
                    XRegistryStateDecision advance = await store.PublishAsync(
                        Publication(original, current), AllowAsync).ConfigureAwait(false);
                    Assert.That(advance.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                }
                journalLength = new FileInfo(fixture.JournalPath).Length;
                int checks = 0;
                XRegistryStateDecision result = await store.PublishWithPayloadAsync(
                    Publication(original, candidate), fixture.NewVersion, bytes,
                    (selected, _) =>
                    {
                        checks++;
                        Assert.That(selected.Revision, Is.EqualTo(current.Revision));
                        return new ValueTask<string?>((string?)null);
                    }).ConfigureAwait(false);
                Assert.That(checks, Is.EqualTo(stale ? 0 : 1));
                Assert.That(result.Disposition, Is.EqualTo(XRegistryStateDisposition.NotPublished));
            }
            Assert.That(new FileInfo(fixture.JournalPath).Length, Is.EqualTo(journalLength));
            using FileXRegistryStateStore reopened = fixture.Open();
            await using IXRegistryStateRevisionLease lease = await reopened.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Matches(current), Is.True);
            Assert.That(await reopened.PayloadStore.GetLengthAsync("inline").ConfigureAwait(false), Is.EqualTo(-1));
            Assert.That((await reopened.PayloadStore.ReadAsync("inline", 0, 50).ConfigureAwait(false)).IsNull, Is.True);
        }

        /// <summary>
        /// After an interrupted append, only a complete recoverable frame can expose staged bytes.
        /// </summary>
        [TestCase((int)FileXRegistryStateStore.AppendPhase.BeforeAppend,
            XRegistryStateDisposition.NotPublished, false, false)]
        [TestCase((int)FileXRegistryStateStore.AppendPhase.AfterPayloadFlush,
            XRegistryStateDisposition.Indeterminate, true, false)]
        [TestCase((int)FileXRegistryStateStore.AppendPhase.BeforeDurableFlush,
            XRegistryStateDisposition.DurabilityUncertain, false, true)]
        [TestCase((int)FileXRegistryStateStore.AppendPhase.AfterDurableFlush,
            XRegistryStateDisposition.Indeterminate, false, true)]
        public async Task InterruptedPayloadPublicationRequiresCompleteFrame(
            int phase,
            XRegistryStateDisposition disposition,
            bool torn,
            bool complete)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            var bytes = ByteString.From(20, 30);
            XRegistryStateCheckpoint candidate = AddPayload(original, 1, fixture.NewVersion, "inline", bytes);
            using (FileXRegistryStateStore store = fixture.Open(at =>
            {
                if ((int)at == phase)
                {
                    throw new IOException("Injected staged append interruption.");
                }
            }))
            {
                await store.InitializeAsync(original).ConfigureAwait(false);
                XRegistryStateDecision outcome = await store.PublishWithPayloadAsync(
                    Publication(original, candidate), fixture.NewVersion, bytes, AllowAsync).ConfigureAwait(false);
                Assert.That(outcome.Disposition, Is.EqualTo(disposition));
                Assert.That(outcome.CommittedCheckpoint, Is.Null);
            }
            using FileXRegistryStateStore reopened = fixture.Open();
            XRegistryStateDecision lookup = await reopened.LookupDecisionAsync(candidate.Revision)
                .ConfigureAwait(false);
            Assert.That(lookup.Disposition,
                Is.EqualTo(complete ? XRegistryStateDisposition.Durable : XRegistryStateDisposition.Indeterminate));
            if (torn)
            {
                _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    reopened.PayloadStore.ReadAsync("inline", 0, 50).AsTask()).ConfigureAwait(false);
                _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    reopened.CaptureAsync(fixture.Registry).AsTask()).ConfigureAwait(false);
                return;
            }
            await using IXRegistryStateRevisionLease lease = await reopened.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Matches(complete ? candidate : original), Is.True);
            ByteString recovered = await reopened.PayloadStore.ReadAsync("inline", 0, 50).ConfigureAwait(false);
            if (complete)
            {
                Assert.That(recovered, Is.EqualTo(bytes));
            }
            else
            {
                Assert.That(recovered.IsNull, Is.True);
            }
        }

        /// <summary>
        /// A new stage cannot reassign a historical key or Version after it leaves the selected checkpoint.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CannotStageOverHistoricalKeyOrVersion(bool reuseKey)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            var bytes = ByteString.From(20, 30);
            XRegistryStateCheckpoint first = AddPayload(original, 1, fixture.NewVersion, "retained", bytes);
            XRegistryStateCheckpoint current = fixture.Checkpoint(2);
            using (FileXRegistryStateStore store = fixture.Open())
            {
                await store.InitializeAsync(original).ConfigureAwait(false);
                _ = await store.PublishWithPayloadAsync(
                    Publication(original, first), fixture.NewVersion, bytes, AllowAsync).ConfigureAwait(false);
                _ = await store.PublishAsync(Publication(first, current), AllowAsync).ConfigureAwait(false);
            }
            using FileXRegistryStateStore reopened = fixture.Open();
            long journalLength = new FileInfo(fixture.JournalPath).Length;
            XRegistryEntityKey version = reuseKey
                ? XRegistryEntityKey.CreateVersion(fixture.NewVersion.Parent!, "Another")
                : fixture.NewVersion;
            var replacement = ByteString.From(90);
            XRegistryStateCheckpoint attempt = AddPayload(
                current, 3, version, reuseKey ? "retained" : "another", replacement);
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => reopened.PublishWithPayloadAsync(
                Publication(current, attempt), version, replacement, (_, _) =>
                    throw new AssertionException("Reused evidence reached preflight.")).AsTask()).ConfigureAwait(false);
            Assert.That(new FileInfo(fixture.JournalPath).Length, Is.EqualTo(journalLength));
            Assert.That(await reopened.PayloadStore.ReadAsync("retained", 0, 50).ConfigureAwait(false),
                Is.EqualTo(bytes));
        }

        /// <summary>
        /// The exact payload descriptor and bounded frame are checked before fenced preflight.
        /// </summary>
        [TestCase("digest")]
        [TestCase("length")]
        [TestCase("missing")]
        [TestCase("alias")]
        [TestCase("limit")]
        public async Task StageRequiresMatchingDescriptorAndFrameBudget(string invalid)
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            using FileXRegistryStateStore store = fixture.Open();
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            await store.InitializeAsync(original).ConfigureAwait(false);
            long journalLength = new FileInfo(fixture.JournalPath).Length;
            ByteString supplied = invalid switch
            {
                "digest" => ByteString.From(20, 40),
                "length" => ByteString.From(20),
                "limit" => ByteString.From(new byte[XRegistryCheckpointCodec.MaxCheckpointBytes]),
                _ => ByteString.From(20, 30)
            };
            XRegistryStateCheckpoint candidate = invalid == "missing" ? fixture.Checkpoint(1) : AddPayload(
                original, 1, fixture.NewVersion, "inline", invalid == "limit" ? supplied : ByteString.From(20, 30));
            if (invalid == "alias")
            {
                var other = XRegistryEntityKey.CreateVersion(fixture.NewVersion.Parent!, "Another");
                candidate = AddPayload(candidate, 1, other, "inline", supplied);
            }
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishWithPayloadAsync(
                Publication(original, candidate), fixture.NewVersion, supplied, (_, _) =>
                    throw new AssertionException("Invalid staged evidence reached preflight.")).AsTask())
                .ConfigureAwait(false);
            Assert.That(new FileInfo(fixture.JournalPath).Length, Is.EqualTo(journalLength));
        }

        /// <summary>
        /// A valid but unreferenced external file cannot be observed or adopted by ordinary publication.
        /// </summary>
        [Test]
        public async Task UnreferencedExternalBlobCannotBeReadOrAdopted()
        {
            using var fixture = new JournalFixture();
            await fixture.StagePayloadAsync().ConfigureAwait(false);
            await fixture.StagePayloadAsync("unreferenced").ConfigureAwait(false);
            XRegistryStateCheckpoint original = fixture.Checkpoint(0);
            XRegistryStateCheckpoint candidate = AddPayload(
                original, 1, fixture.NewVersion, "unreferenced", ByteString.From(1, 2));
            using (FileXRegistryStateStore store = fixture.Open())
            {
                await store.InitializeAsync(original).ConfigureAwait(false);
                _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(
                    Publication(original, candidate), (_, _) =>
                        throw new AssertionException("An unreferenced file reached preflight.")).AsTask())
                    .ConfigureAwait(false);
            }
            using FileXRegistryStateStore reopened = fixture.Open();
            await using IXRegistryStateRevisionLease lease = await reopened.CaptureAsync(fixture.Registry)
                .ConfigureAwait(false);
            Assert.That(lease.Checkpoint.Matches(original), Is.True);
            ByteString unreferenced = await reopened.PayloadStore.ReadAsync("unreferenced", 0, 20)
                .ConfigureAwait(false);
            Assert.That(unreferenced.IsNull, Is.True);
        }

        private static XRegistryStateCheckpoint AddPayload(
            XRegistryStateCheckpoint current,
            byte number,
            XRegistryEntityKey version,
            string key,
            ByteString bytes)
        {
            var payload = new XRegistryPayloadReference(
                version, key, bytes.Length, ByteString.From(XRegistryCheckpointCodec.Hash(bytes.Span)));
            return new XRegistryStateCheckpoint(
                new XRegistryStateRevision(current.Revision.Registry, number, Guid.NewGuid()),
                ByteString.From(number), [.. current.Payloads.Span, payload], current.AllocationCollections);
        }

        private static XRegistryStatePublication Publication(
            XRegistryStateCheckpoint current,
            XRegistryStateCheckpoint candidate)
        {
            return new(new XRegistryStateView(current.Revision, "authorized"), candidate);
        }

        private static ValueTask<string?> AllowAsync(XRegistryStateCheckpoint checkpoint, CancellationToken token)
        {
            return new ValueTask<string?>("authorized");
        }

        private static string? Assignment(
            XRegistryStateCheckpoint checkpoint,
            XRegistryCollectionKey collection,
            string authority)
        {
            foreach (XRegistryCollectionAssignments assignments in checkpoint.AllocationCollections)
            {
                if (assignments.Collection == collection)
                {
                    return assignments.FindIdentifier(authority);
                }
            }
            throw new AssertionException("The checkpoint lost the verified collection.");
        }

        private sealed class JournalFixture : IDisposable
        {
            public JournalFixture()
            {
                m_path = Path.Combine(TestContext.CurrentContext.TestDirectory, "c04-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(m_path);
                Registry = XRegistryEntityKey.CreateRegistry("tenant:exact");
                Groups = XRegistryCollectionKey.ForGroups(Registry, "devices");
                var group = XRegistryEntityKey.CreateGroup(Groups, "Pump");
                Resources = XRegistryCollectionKey.ForResources(group, "docs");
                var resource = XRegistryEntityKey.CreateResource(Resources, "Shared");
                m_exactVersion = XRegistryEntityKey.CreateVersion(resource, "Old");
                NewVersion = XRegistryEntityKey.CreateVersion(resource, "New");
            }

            public XRegistryEntityKey Registry { get; }

            public XRegistryCollectionKey Groups { get; }

            public XRegistryCollectionKey Resources { get; }

            public XRegistryEntityKey NewVersion { get; }

            public string JournalPath => Path.Combine(m_path, "state.log");

            public FileXRegistryStateStore Open(
                Action<FileXRegistryStateStore.AppendPhase>? fault = null,
                bool alternateOwner = false,
                bool invalidateModel = false)
            {
                return new FileXRegistryStateStore(
                    Registry, JournalPath, Path.Combine(m_path, alternateOwner ? "other" : "payloads"),
                    checkpoint =>
                    {
                        if (invalidateModel ||
                            checkpoint.Manifest.Length != 1 ||
                            Assignment(checkpoint, Groups, "Source") is null)
                        {
                            throw new InvalidDataException("Checkpoint did not match fixture model.");
                        }
                    }, fault);
            }

            public XRegistryStateCheckpoint Checkpoint(
                byte number,
                bool includeNewReservation = false,
                bool remap = false,
                bool unprepared = false)
            {
                ArrayOf<XRegistrySourceAssignment> groups = includeNewReservation
                    ? [new("Source", "Pump"), new("source", "Other"), new("another", "Added")]
                    : [new("Source", remap ? "Different" : "Pump"), new("source", "Other")];
                byte[] digest = Convert.FromBase64String("oShx/uIQ+4YZKR6uoZRYHL0lMeSyN1nSJfaAaSP2MiI=");
                return new(
                    new XRegistryStateRevision(Registry, number, new Guid(number + 1, 0, 0, new byte[8])),
                    ByteString.From(number),
                    [new(m_exactVersion, unprepared ? "unprepared" : "original", 2, ByteString.From(digest))],
                    [new(Groups, groups), new(Resources, [new("Source", "Shared")])]);
            }

            public async ValueTask StagePayloadAsync(string key = "original")
            {
                using var store = new FileSystemResourceStore(Path.Combine(m_path, "payloads"));
                await store.ReplaceAsync(key, ByteString.From(1, 2)).ConfigureAwait(false);
            }

            public async ValueTask DamageAsync(string kind)
            {
                switch (kind)
                {
                    case "journal":
                        File.Delete(JournalPath);
                        break;
                    case "checksum":
                        using (var file = new FileStream(JournalPath, FileMode.Open, FileAccess.ReadWrite))
                        {
                            file.Position = file.Length - 1;
                            int last = file.ReadByte();
                            file.Position--;
                            file.WriteByte((byte)(last ^ 1));
                        }
                        break;
                    case "payload":
                        using (var store = new FileSystemResourceStore(Path.Combine(m_path, "payloads")))
                        {
                            Assert.That(await store.DeleteAsync("original").ConfigureAwait(false), Is.True);
                        }
                        break;
                    case "digest":
                        using (var store = new FileSystemResourceStore(Path.Combine(m_path, "payloads")))
                        {
                            await store.ReplaceAsync("original", ByteString.From(9, 8)).ConfigureAwait(false);
                        }
                        break;
                }
            }

            public void Dispose()
            {
                Directory.Delete(m_path, recursive: true);
            }

            private readonly string m_path;
            private readonly XRegistryEntityKey m_exactVersion;
        }
    }
}
