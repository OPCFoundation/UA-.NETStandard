// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Types.Tests.Utils
{
    /// <summary>
    /// Contains tests for string table private view.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class StringTablePrivateViewTests
    {
        /// <summary>
        /// Appends share the existing prefix, while reassignment changes the version and preserves earlier snapshots.
        /// </summary>
        [Test]
        public void CapturePrefixesShareStorageUntilReassignment()
        {
            var table = new NamespaceTable();
            table.Append("urn:one");
            table.CapturePrefix(out _);
            table.Append("urn:two");
            ArrayOf<string> first = table.CapturePrefix(out long before);
            table.Append("urn:three");
            ArrayOf<string> second = table.CapturePrefix(out long appended);
            Assert.That(second.Span.Overlaps(first.Span, out int offset), Is.True);
            Assert.That(offset, Is.Zero);
            Assert.That(first.Count, Is.EqualTo(3));
            Assert.That(appended, Is.EqualTo(before));
            table.Update([Namespaces.OpcUa, "urn:replacement"]);
            ArrayOf<string> replaced = table.CapturePrefix(out long changed);
            Assert.That(changed, Is.Not.EqualTo(before));
            Assert.That(replaced[1], Is.EqualTo("urn:replacement"));
            Assert.That(first[1], Is.EqualTo("urn:one"));
            Assert.That(second[3], Is.EqualTo("urn:three"));
        }

        /// <summary>
        /// An unrelated alias materializes reserved indices permanently, even when publication is abandoned.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void UnrelatedAliasPreservesReservedIndicesAfterPublicationDisposal(bool namespaces)
        {
            StringTable serving = CreateTable(namespaces);
            StringTable staged = serving.CaptureSnapshot();
            staged.Append("urn:reserved");
            long version = serving.Version;
            using (StringTable.Publication publication = serving.BeginPublication(staged, version))
            {
                Assert.That(publication.GetIndexOrAppend("urn:base"), Is.EqualTo(1));
                Assert.That(serving.GetIndex("urn:reserved"), Is.EqualTo(-1));
                Assert.That(publication.GetIndexOrAppend("urn:unrelated"), Is.EqualTo(3));
                long publishedVersion = serving.Version;
                Assert.That(publication.GetIndexOrAppend("urn:unrelated"), Is.EqualTo(3));
                Assert.That(serving.Version, Is.EqualTo(publishedVersion));
                Assert.That(serving.ToArray(),
                    Is.EqualTo([Namespaces.OpcUa, "urn:base", "urn:reserved", "urn:unrelated"]));
            }

            Assert.That(serving.GetString(2), Is.EqualTo("urn:reserved"));
            Assert.That(serving.GetString(3), Is.EqualTo("urn:unrelated"));
            Assert.That(serving.Append("urn:later"), Is.EqualTo(4));
            Assert.That(staged.GetIndex("urn:unrelated"), Is.EqualTo(-1));
        }

        /// <summary>
        /// Invalid unrelated aliases cannot publish any private namespace prefix.
        /// </summary>
        [TestCase(false, null)]
        [TestCase(false, "")]
        [TestCase(true, null)]
        [TestCase(true, "")]
        public void InvalidAliasLeavesReservedPrefixPrivate(bool namespaces, string? value)
        {
            StringTable serving = CreateTable(namespaces);
            StringTable staged = serving.CaptureSnapshot();
            staged.Append("urn:reserved");
            long version = serving.Version;
            using StringTable.Publication publication = serving.BeginPublication(staged, version);

            Assert.That(() => publication.GetIndexOrAppend(value!), Throws.ArgumentNullException);
            Assert.That(serving.GetIndex("urn:reserved"), Is.EqualTo(-1));
            Assert.That(serving.Count, Is.EqualTo(2));
            Assert.That(serving.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// A consumed reservation cannot append aliases after publication disposal.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void DisposedPublicationRejectsAliasWithoutChangingServingTable(bool namespaces)
        {
            StringTable serving = CreateTable(namespaces);
            StringTable staged = serving.CaptureSnapshot();
            staged.Append("urn:reserved");
            using StringTable.Publication publication = serving.BeginPublication(staged, serving.Version);
            publication.Dispose();
            long version = serving.Version;

            Assert.That(() => publication.GetIndexOrAppend("urn:late"), Throws.InvalidOperationException);
            Assert.That(serving.GetIndex("urn:late"), Is.EqualTo(-1));
            Assert.That(serving.GetIndex("urn:reserved"), Is.EqualTo(-1));
            Assert.That(serving.Version, Is.EqualTo(version));
            Assert.That(serving.Append("urn:next"), Is.EqualTo(2));
        }

        /// <summary>
        /// An alias cannot overflow the namespace index while a full prefix is reserved.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void FullReservedPrefixRejectsAliasWithoutChangingServingTable(bool namespaces)
        {
            StringTable serving = CreateTable(namespaces);
            string[] full = new string[ushort.MaxValue];
            full[0] = Namespaces.OpcUa;
            full[1] = "urn:base";
            for (int index = 2; index < full.Length; index++)
            {
                full[index] = "urn:full:" + index.ToString(CultureInfo.InvariantCulture);
            }
            StringTable staged = serving.CaptureSnapshot();
            staged.Update(full);
            long version = serving.Version;
            using StringTable.Publication publication = serving.BeginPublication(staged, version);

            Assert.That(
                () => publication.GetIndexOrAppend("urn:overflow"),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(serving.Count, Is.EqualTo(2));
            Assert.That(serving.GetIndex("urn:overflow"), Is.EqualTo(-1));
            Assert.That(serving.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// Verifies that publication rebinds cached tables and preserves future additions.
        /// </summary>
        /// <param name="namespaces">Whether to exercise a namespace table.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void PublishedCachedHandlesObserveFutureAdditionsAndDetachBeforeCleanup(bool namespaces)
        {
            StringTable serving = CreateTable(namespaces);
            StringTable staged = serving.CaptureSnapshot();
            StringTable cached = CreateTable(namespaces);
            cached.BindTo(staged);
            staged.Append("urn:first");
            Assert.That(serving.GetIndex("urn:first"), Is.EqualTo(-1));
            using (StringTable.Publication publication = serving.BeginPublication(staged, serving.Version))
            {
                Assert.Throws<InvalidOperationException>(() => serving.Append("urn:conflict"));
                Assert.Throws<InvalidOperationException>(() => serving.GetIndexOrAppend("urn:conflict"));
                Assert.That(serving.GetIndexOrAppend("urn:base"), Is.EqualTo(1));
                publication.Complete();
                cached.BindTo(serving);
            }
            Assert.That(serving.GetIndex("urn:conflict"), Is.EqualTo(-1));
            serving.Append("urn:second");
            Assert.That(cached.GetIndex("urn:second"), Is.EqualTo(3));
            cached.Detach();
            cached.Update([Namespaces.OpcUa]);
            Assert.That(serving.GetString(2), Is.EqualTo("urn:first"));
            Assert.That(serving.GetString(3), Is.EqualTo("urn:second"));
        }

        /// <summary>
        /// Verifies that a changed source rejects publication without changing either namespace prefix.
        /// </summary>
        /// <param name="namespaces">Whether to exercise a namespace table.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void ChangedSourceRejectsPublicationBeforeInstallingPrivateNamespaces(bool namespaces)
        {
            StringTable serving = CreateTable(namespaces);
            StringTable staged = serving.CaptureSnapshot();
            long revision = serving.Version;
            staged.Append("urn:private");
            serving.Append("urn:concurrent");
            Assert.Throws<OptimisticPublicationConflictException>(() => serving.BeginPublication(staged, revision));
            Assert.That(serving.GetIndex("urn:private"), Is.EqualTo(-1));
            Assert.That(serving.GetString(2), Is.EqualTo("urn:concurrent"));
            Assert.That(staged.GetString(2), Is.EqualTo("urn:private"));
        }

        /// <summary>
        /// Verifies that private mapping is execution local and preserves concurrent live changes.
        /// </summary>
        /// <param name="namespaces">The namespaces flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PrivateMappingIsExecutionLocalAndPreservesConcurrentLiveChanges(bool namespaces)
        {
            StringTable table = CreateTable(namespaces);
            StringTable serving = table;
            ArrayOf<string> before = table.GetSnapshot(out long version);
            var inspectLive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var live = Task.Run(async () =>
            {
                await inspectLive.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                Assert.That(serving.ToArrayOf(), Is.EqualTo(before));
                Assert.That(serving.Version, Is.EqualTo(version));
                serving.Append("urn:live");
            });

            table = table.CaptureSnapshot();
            {
                try
                {
                    table.Append("urn:private");
                    Assert.That(table.GetIndex("urn:private"), Is.EqualTo(2));
                    Assert.That(table.Version, Is.EqualTo(version + 1));
                }
                finally
                {
                    inspectLive.TrySetResult(true);
                }
                await live.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                Assert.That(table.GetIndex("urn:live"), Is.EqualTo(-1));
                Assert.That(table.GetString(2), Is.EqualTo("urn:private"));
                Assert.That(table.Count, Is.EqualTo(3));
            }
            table = serving;
            Assert.That(table.ToArray(), Is.EqualTo([Namespaces.OpcUa, "urn:base", "urn:live"]));
            Assert.That(table.GetIndex("urn:private"), Is.EqualTo(-1));
            Assert.That(table.Version, Is.EqualTo(version + 1));
        }

        /// <summary>
        /// Verifies that private mapping supports the complete table api.
        /// </summary>
        /// <param name="namespaces">The namespaces flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void PrivateMappingSupportsTheCompleteTableApi(bool namespaces)
        {
            StringTable table = CreateTable(namespaces);
            ArrayOf<string> before = table.GetSnapshot(out long version);

            StringTable serving = table;
            table = table.CaptureSnapshot();
            {
                table.Update([Namespaces.OpcUa, "urn:updated"]);
                Assert.That(table.Append("urn:appended"), Is.EqualTo(2));
                Assert.That(table.GetIndexOrAppend("urn:appended"), Is.EqualTo(2));
                Assert.That(table.GetIndexOrAppend("urn:inserted"), Is.EqualTo(3));
                Assert.That(table.GetIndex("urn:base"), Is.EqualTo(-1));
                Assert.That(table.GetIndex(string.Empty), Is.EqualTo(-1));
                Assert.That(table.GetString(3), Is.EqualTo("urn:inserted"));
                Assert.That(table.GetString(4), Is.Null);
                Assert.That(table.Count, Is.EqualTo(4));
                Assert.That(table.ToArray(),
                    Is.EqualTo([Namespaces.OpcUa, "urn:updated", "urn:appended", "urn:inserted"]));
                Assert.That(table.GetSnapshot(out long privateVersion), Is.EqualTo(table.ToArrayOf()));
                Assert.That(privateVersion, Is.EqualTo(version + 3));
                var source = new StringTable([Namespaces.OpcUa, "urn:mapped"]);
                Assert.That(table.CreateMapping(source, false), Is.EqualTo(new ushort[] { 0, ushort.MaxValue }));
                Assert.That(table.CreateMapping(source, true), Is.EqualTo(new ushort[] { 0, 4 }));
                Assert.That(table.GetString(4), Is.EqualTo("urn:mapped"));
                Assert.That(table.Version, Is.EqualTo(version + 4));
            }
            table = serving;
            Assert.That(table.ToArrayOf(), Is.EqualTo(before));
            Assert.That(table.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// Verifies that nested private mappings restore their parent across await.
        /// </summary>
        /// <param name="namespaces">The namespaces flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task NestedPrivateMappingsRestoreTheirParentAcrossAwait(bool namespaces)
        {
            StringTable table = CreateTable(namespaces);
            ArrayOf<string> before = table.GetSnapshot(out long version);

            StringTable serving = table;
            table = table.CaptureSnapshot();
            {
                table.Append("urn:outer");
                StringTable parent = table;
                table = table.CaptureSnapshot();
                table.Append("urn:inner");
                await Task.Yield();
                Assert.That(table.GetString(2), Is.EqualTo("urn:outer"));
                Assert.That(table.GetString(3), Is.EqualTo("urn:inner"));
                table = parent;
                Assert.That(table.GetIndex("urn:inner"), Is.EqualTo(-1));
                Assert.That(table.GetString(2), Is.EqualTo("urn:outer"));
                Assert.That(table.Version, Is.EqualTo(version + 1));
            }
            table = serving;
            Assert.That(table.ToArrayOf(), Is.EqualTo(before));
            Assert.That(table.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// Verifies that copy constructor copies the private mapping without sharing its storage.
        /// </summary>
        /// <param name="namespaces">The namespaces flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void CopyConstructorCopiesThePrivateMappingWithoutSharingItsStorage(bool namespaces)
        {
            StringTable table = CreateTable(namespaces);
            StringTable copy;
            StringTable serving = table;
            table = table.CaptureSnapshot();
            {
                table.Append("urn:private");
                copy = table is NamespaceTable namespaceTable
                    ? new NamespaceTable(namespaceTable)
                    : new StringTable(table);
                table.Append("urn:later");
                Assert.That(copy.Count, Is.EqualTo(3));
            }
            table = serving;
            Assert.That(copy.GetString(2), Is.EqualTo("urn:private"));
            Assert.That(copy.GetIndex("urn:later"), Is.EqualTo(-1));
            Assert.That(table.Count, Is.EqualTo(2));
        }

        /// <summary>
        /// Verifies that invalid private namespace update still validates the candidate and leaves the live mapping
        /// intact.
        /// </summary>
        [Test]
        public void InvalidPrivateNamespaceUpdateStillValidatesTheCandidateAndLeavesTheLiveMappingIntact()
        {
            var table = new NamespaceTable([Namespaces.OpcUa, "urn:base"]);
            ArrayOf<string> before = table.GetSnapshot(out long version);
            var staging = (NamespaceTable)table.CaptureSnapshot();
            {
                Assert.That(() => staging.Update(["urn:not-the-opc-ua-namespace"]),
                    Throws.TypeOf<ArgumentException>());
            }
            Assert.That(table.ToArrayOf(), Is.EqualTo(before));
            Assert.That(table.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// Verifies that server mapping preserves local identity without aliasing it as a remote URI.
        /// </summary>
        /// <param name="preserveLocal">Whether index zero represents the destination's local server.</param>
        /// <param name="update">Whether missing remote URIs may extend the destination.</param>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void MappingPreservesLocalServerIdentityAndOnlyAppendsMissingRemoteUris(bool preserveLocal, bool update)
        {
            var source = new StringTable(["urn:source-local", "urn:target-local", "urn:remote", "urn:missing"]);
            var destination = new StringTable(["urn:target-local", "urn:remote"]);
            ArrayOf<string> originalSource = source.GetSnapshot(out long sourceVersion);
            ArrayOf<string> originalDestination = destination.GetSnapshot(out long destinationVersion);

            ushort[] expected = preserveLocal
                ? [0, update ? (ushort)2 : ushort.MaxValue, 1, update ? (ushort)3 : ushort.MaxValue]
                : [update ? (ushort)2 : ushort.MaxValue, 0, 1, update ? (ushort)3 : ushort.MaxValue];
            Assert.That(destination.CreateMapping(source, update, preserveLocal), Is.EqualTo(expected));
            Assert.That(source.ToArrayOf(), Is.EqualTo(originalSource));
            Assert.That(source.Version, Is.EqualTo(sourceVersion));
            if (update)
            {
                Assert.That(destination.ToArrayOf(), Is.EqualTo(
                [
                    "urn:target-local", "urn:remote",
                    preserveLocal ? "urn:target-local" : "urn:source-local", "urn:missing"
                ]));
                Assert.That(destination.Version, Is.EqualTo(destinationVersion + 2));
            }
            else
            {
                Assert.That(destination.ToArrayOf(), Is.EqualTo(originalDestination));
                Assert.That(destination.Version, Is.EqualTo(destinationVersion));
            }
        }

        /// <summary>
        /// Verifies that an empty destination never maps an external server to the reserved local index.
        /// </summary>
        /// <param name="update">Whether missing remote URIs may extend the destination.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void MappingIntoEmptyDestinationKeepsRemoteServerIndicesNonzero(bool update)
        {
            var source = new StringTable(["urn:source-local", "urn:remote"]);
            var destination = new StringTable();
            long version = destination.Version;
            Assert.That(
                destination.CreateMapping(source, update, preserveLocalServerIndex: true),
                Is.EqualTo(new ushort[] { 0, update ? (ushort)1 : ushort.MaxValue }));
            Assert.That(destination.ToArrayOf(),
                Is.EqualTo(update ? [string.Empty, "urn:remote"] : Array.Empty<string>()));
            Assert.That(destination.Version, Is.EqualTo(version + (update ? 2 : 0)));
        }

        /// <summary>
        /// Verifies that empty and local-only source mappings do not allocate destination slots.
        /// </summary>
        /// <param name="localOnly">Whether the source contains only its reserved local slot.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void MappingWithoutRemoteServerUrisLeavesEmptyDestinationUnchanged(bool localOnly)
        {
            string[] sourceUris = localOnly ? ["urn:source-local"] : [];
            var source = new StringTable(sourceUris);
            var destination = new StringTable();
            long version = destination.Version;
            Assert.That(destination.CreateMapping(source, true, preserveLocalServerIndex: true),
                Is.EqualTo(localOnly ? [0] : Array.Empty<ushort>()));
            Assert.That(destination.Count, Is.Zero);
            Assert.That(destination.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// A rebased publication without additions keeps the entries appended after preparation.
        /// </summary>
        /// <param name="namespaces">Whether the table is a namespace table.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void RebasedPublicationKeepsEntriesAppendedAfterPreparation(bool namespaces)
        {
            StringTable serving = CreateTable(namespaces);
            StringTable staged = serving.CaptureSnapshot();
            long version = serving.Version;
            serving.Append("urn:other");

            Assert.Throws<OptimisticPublicationConflictException>(() => serving.BeginPublication(staged, version));
            using (StringTable.Publication publication = serving.BeginPublication(staged, version, rebase: true))
            {
                publication.Complete();
            }
            Assert.That(serving.ToArray(), Is.EqualTo([Namespaces.OpcUa, "urn:base", "urn:other"]));
        }

        /// <summary>
        /// A rebased publication accepts entries appended meanwhile at the indexes it prepared, when they match.
        /// </summary>
        [Test]
        public void RebasedPublicationAcceptsMatchingEntryAtPreparedIndex()
        {
            StringTable serving = CreateTable(namespaces: true);
            StringTable staged = serving.CaptureSnapshot();
            staged.Append("urn:shared");
            staged.Append("urn:candidate");
            long version = serving.Version;
            serving.Append("urn:shared");

            using (StringTable.Publication publication = serving.BeginPublication(staged, version, rebase: true))
            {
                publication.Complete();
            }
            Assert.That(serving.ToArray(),
                Is.EqualTo([Namespaces.OpcUa, "urn:base", "urn:shared", "urn:candidate"]));
        }

        /// <summary>
        /// A rebased publication rejects a different entry appended meanwhile at an index it prepared.
        /// </summary>
        [Test]
        public void RebasedPublicationRejectsDifferentEntryAtPreparedIndex()
        {
            StringTable serving = CreateTable(namespaces: true);
            StringTable staged = serving.CaptureSnapshot();
            staged.Append("urn:candidate");
            long version = serving.Version;
            serving.Append("urn:other");

            Assert.Throws<OptimisticPublicationConflictException>(() =>
                serving.BeginPublication(staged, version, rebase: true));
            Assert.That(serving.ToArray(), Is.EqualTo([Namespaces.OpcUa, "urn:base", "urn:other"]));
        }

        private static StringTable CreateTable(bool namespaces)
        {
            return namespaces
                ? new NamespaceTable([Namespaces.OpcUa, "urn:base"])
                : new StringTable([Namespaces.OpcUa, "urn:base"]);
        }
    }
}
