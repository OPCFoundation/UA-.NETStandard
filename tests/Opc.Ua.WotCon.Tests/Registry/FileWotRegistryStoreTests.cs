// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Server.Materialization;
using Opc.Ua.WotCon.Server.Registry;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.WotCon.Tests.Registry
{
    /// <summary>
    /// Exercises strict fail-closed loading, serialized durable commits, stale
    /// generation rejection, and round-trip persistence.
    /// </summary>
    [TestFixture]
    public sealed class FileWotRegistryStoreTests
    {
        private static readonly string[] s_expectedProtectedVersionIds = ["v1", "v2", "v4"];
        private static readonly TimeSpan s_concurrentCommitHangGuard = TimeSpan.FromMinutes(2);

        private string m_root = null!;

        /// <summary>
        /// Creates an isolated storage directory for the registry tests.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            m_root = Path.Combine(
                Path.GetTempPath(),
                "wot-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(m_root);
        }

        /// <summary>
        /// Removes the isolated registry storage directory after the test.
        /// </summary>
        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(m_root))
                {
                    Directory.Delete(m_root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }

        /// <summary>
        /// Verifies that shared graphs preserve distinct committed and attempted observations.
        /// </summary>
        /// <param name="differentGraph">The different-graph flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SharedGraphsPreserveDistinctCommittedAndAttemptedObservations(bool differentGraph)
        {
            await StoreDependencyObservationsAsync(differentGraph).ConfigureAwait(false);
            JsonObject manifest = await ReadDependencyManifestAsync().ConfigureAwait(false);
            Assert.That(manifest["DependencyGraphs"]!.AsArray(),
                Has.Count.EqualTo(differentGraph ? 2 : 1));
            using var store = new FileWotRegistryStore(m_root);
            WotResourceVersion version = (await store.LoadAsync().ConfigureAwait(false))
                .FindResource(WotRegistryGroups.ThingDescriptions, "graph")!.DefaultVersion!;
            Assert.Multiple(() =>
            {
                Assert.That(version.DependencySnapshot!.RequestId, Is.EqualTo("committed"));
                Assert.That(version.DependencySnapshot.IsCommitted, Is.True);
                Assert.That(version.DependencySnapshot.Edges[0].TargetHref, Is.EqualTo("urn:dependency"));
                Assert.That(version.LastDependencyAttempt!.RequestId, Is.EqualTo("attempted"));
                Assert.That(version.LastDependencyAttempt.IsCommitted, Is.False);
                Assert.That(version.LastDependencyAttempt.Edges[0].TargetHref,
                    Is.EqualTo(differentGraph ? "urn:different" : "urn:dependency"));
            });
        }

        /// <summary>
        /// Verifies that shared graph target pins retain their registry origin.
        /// </summary>
        /// <param name="differentOrigin">The different-origin flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SharedGraphTargetPinsRetainTheirRegistryOrigin(bool differentOrigin)
        {
            await StoreDependencyObservationsAsync(differentGraph: false, differentOrigin).ConfigureAwait(false);
            JsonObject manifest = await ReadDependencyManifestAsync().ConfigureAwait(false);
            Assert.That(manifest["DependencyGraphs"]!.AsArray(), Has.Count.EqualTo(differentOrigin ? 2 : 1));
            using var store = new FileWotRegistryStore(m_root);
            WotResourceVersion version = (await store.LoadAsync().ConfigureAwait(false))
                .FindResource(WotRegistryGroups.ThingDescriptions, "graph")!.DefaultVersion!;
            WotDependencyTargetPin committed = version.DependencySnapshot!.Targets[0];
            WotDependencyTargetPin attempted = version.LastDependencyAttempt!.Targets[0];
            Assert.Multiple(() =>
            {
                Assert.That(committed.OriginRegistry!.OriginUri, Is.EqualTo("urn:registry"));
                Assert.That(attempted.OriginRegistry!.OriginUri,
                    Is.EqualTo(differentOrigin ? "urn:other-registry" : "urn:registry"));
                Assert.That(attempted.EdgeIndex, Is.EqualTo(committed.EdgeIndex));
                Assert.That(attempted.VersionXid, Is.EqualTo(committed.VersionXid));
                Assert.That(attempted.VersionNodeId, Is.EqualTo(committed.VersionNodeId));
                Assert.That(attempted.DocumentUri, Is.EqualTo(committed.DocumentUri));
                Assert.That(attempted.ContentDigest, Is.EqualTo(committed.ContentDigest));
            });
        }

        /// <summary>
        /// Verifies that invalid shared dependency graph fails closed.
        /// </summary>
        [TestCase("missing")]
        [TestCase("negative")]
        [TestCase("outOfRange")]
        [TestCase("mixed")]
        [TestCase("nullGraph")]
        [TestCase("nullEdge")]
        public async Task InvalidSharedDependencyGraphFailsClosed(string corruption)
        {
            await StoreDependencyObservationsAsync(differentGraph: false).ConfigureAwait(false);
            JsonObject manifest = await ReadDependencyManifestAsync().ConfigureAwait(false);
            JsonNode observation = manifest["Groups"]![0]!["Resources"]![0]!["Versions"]![0]!["DependencySnapshot"]!;
            switch (corruption)
            {
                case "missing":
                    manifest.Remove("DependencyGraphs");
                    break;
                case "negative":
                    observation["GraphIndex"] = -1;
                    break;
                case "outOfRange":
                    observation["GraphIndex"] = 1;
                    break;
                case "mixed":
                    observation["Edges"] = new JsonArray();
                    break;
                case "nullGraph":
                    manifest["DependencyGraphs"]![0] = null;
                    break;
                case "nullEdge":
                    manifest["DependencyGraphs"]![0]!["Edges"]![0] = null;
                    break;
            }
            await WriteDependencyManifestAsync(manifest).ConfigureAwait(false);
            using var store = new FileWotRegistryStore(m_root);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await store.LoadAsync().ConfigureAwait(false));
        }

        /// <summary>
        /// Mutating one resource must not rewrite the stored bytes of an
        /// unrelated one.
        /// </summary>
        /// <remarks>
        /// This is the property the content-addressed byte store exists to
        /// provide. While document bytes travelled inside the snapshot, every
        /// commit rewrote every referenced blob, so editing one small document
        /// rewrote the whole corpus. Now the snapshot carries only metadata and
        /// a blob is written once per digest, so an untouched document's file is
        /// never reopened. Both the content and the last-write time are checked:
        /// content alone would pass even if the file were rewritten with
        /// identical bytes, which is exactly the work this removes.
        /// </remarks>
        [Test]
        public async Task MutatingOneResourceDoesNotRewriteAnotherResourceBytes()
        {
            using var service = new WotRegistryService(new FileWotRegistryStore(m_root));
            await service.InitializeAsync().ConfigureAwait(false);
            WotRegistryMutationResult untouched = await service
                .UpsertResourceAsync(TdRequest("stable", "urn:stable"))
                .ConfigureAwait(false);
            await service.UpsertResourceAsync(TdRequest("edited", "urn:edited:v1")).ConfigureAwait(false);

            string untouchedBlob = BlobPath(untouched);
            Assert.That(File.Exists(untouchedBlob), Is.True,
                "The unrelated resource must have been persisted to its own blob.");
            byte[] before = File.ReadAllBytes(untouchedBlob);
            DateTime writtenAt = File.GetLastWriteTimeUtc(untouchedBlob);

            // Move the clock past the file system's timestamp resolution so a
            // rewrite would be visible rather than indistinguishable.
            await Task.Delay(50).ConfigureAwait(false);
            await service.UpsertResourceAsync(TdRequest("edited", "urn:edited:v2")).ConfigureAwait(false);

            Assert.That(File.ReadAllBytes(untouchedBlob), Is.EqualTo(before),
                "An unrelated document's bytes must not change.");
            Assert.That(File.GetLastWriteTimeUtc(untouchedBlob), Is.EqualTo(writtenAt),
                "An unrelated document's blob must not be rewritten at all.");
        }

        /// <summary>
        /// Verifies that persist and reload round trips resource.
        /// </summary>
        [Test]
        public async Task PersistAndReloadRoundTripsResource()
        {
            var store = new FileWotRegistryStore(m_root);
            WoTValidationOutcomeDataType expectedValidation;
            using (var service = new WotRegistryService(store))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "a",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(TestMaterialization.Td("urn:a"))
                }).ConfigureAwait(false);
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingModels,
                    ResourceId = "m",
                    Kind = WoTDocumentKindEnum.ThingModel,
                    Content = ByteString.From(TestMaterialization.Tm("urn:m"))
                }).ConfigureAwait(false);
                WotResource createdTd = service.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "a")!;
                await service.AddVersionLabelAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "a",
                    createdTd.DefaultVersionId!,
                    "version",
                    "one",
                    createdTd.DefaultVersion!.Epoch).ConfigureAwait(false);
                await service.AddResourceLabelAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "a",
                    "owner",
                    "plant-1",
                    createdTd.MetaEpoch).ConfigureAwait(false);
                expectedValidation = await service.ValidateResourceAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "a").ConfigureAwait(false);
            }

            var reloadStore = new FileWotRegistryStore(m_root);
            using var reloaded = new WotRegistryService(reloadStore);
            await reloaded.InitializeAsync().ConfigureAwait(false);

            WotResource? td = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions, "a");
            Assert.That(td, Is.Not.Null);
            Assert.That(td!.Kind, Is.EqualTo(WoTDocumentKindEnum.ThingDescription));
            Assert.That(td.Versions, Has.Length.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(td.DefaultVersion!.Epoch, Is.EqualTo(2));
                Assert.That(td.DefaultVersion.Labels["version"], Is.EqualTo("one"));
                Assert.That(
                    td.DefaultVersion.Validation!.FormatOutcome,
                    Is.EqualTo(WoTOutcomeEnum.Skipped));
                Assert.That(td.DefaultVersion.Validation.FormatValidated, Is.False);
                Assert.That(td.DefaultVersion.Validation.IsEqual(expectedValidation), Is.True);
                Assert.That(td.MetaLabels["owner"], Is.EqualTo("plant-1"));
                Assert.That(td.MetaCreatedAt, Is.Not.Default);
                Assert.That(td.MetaModifiedAt, Is.GreaterThanOrEqualTo(td.MetaCreatedAt));
            });
            ByteString tdContent = await reloaded.ReadContentAsync(td.Versions[0]).ConfigureAwait(false);
            Assert.That(
                Encoding.UTF8.GetString(tdContent.Span.ToArray()),
                Does.Contain("urn:a"));
            Assert.That(
                reloaded.Current.FindResource(WotRegistryGroups.ThingModels, "m"), Is.Not.Null);
        }

        /// <summary>
        /// Verifies that explicit version IDs round trip preserving case and punctuation.
        /// </summary>
        [Test]
        public async Task ExplicitVersionIdsRoundTripPreservingCaseAndPunctuation()
        {
            string[] versionIds = ["V1@prod", "a:b", "release~1"];
            using (var service = new WotRegistryService(new FileWotRegistryStore(m_root)))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                foreach (string versionId in versionIds)
                {
                    await service.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = "explicit-versions",
                        VersionId = versionId,
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        Content = ByteString.From(
                            TestMaterialization.Td("urn:explicit-versions", versionId)),
                        SetAsDefault = false
                    }).ConfigureAwait(false);
                }
            }

            using var reloaded = new WotRegistryService(new FileWotRegistryStore(m_root));
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource resource = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "explicit-versions")!;

            Assert.Multiple(() =>
            {
                Assert.That(
                    resource.Versions.Select(version => version.VersionId),
                    Is.EqualTo(versionIds));
                Assert.That(resource.FindVersion("V1@prod"), Is.Not.Null);
                Assert.That(resource.FindVersion("v1@prod"), Is.Null);
            });
        }

        /// <summary>
        /// Verifies that maximum numeric version ID reloads and rejects server assignment overflow.
        /// </summary>
        [Test]
        public async Task MaximumNumericVersionIdReloadsAndRejectsServerAssignmentOverflow()
        {
            string maximumVersionId = long.MaxValue.ToString(CultureInfo.InvariantCulture);
            using (var service = new WotRegistryService(new FileWotRegistryStore(m_root)))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "overflow",
                    VersionId = maximumVersionId,
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(TestMaterialization.Td("urn:overflow"))
                }).ConfigureAwait(false);
            }

            using var reloaded = new WotRegistryService(new FileWotRegistryStore(m_root));
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotRegistrySnapshot before = reloaded.Current;

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await reloaded.TryCreateVersionAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "overflow",
                    string.Empty,
                    WoTDocumentKindEnum.ThingDescription)))!;

            Assert.Multiple(() =>
            {
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
                Assert.That(reloaded.Current, Is.SameAs(before));
                Assert.That(reloaded.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "overflow")!.FindVersion(maximumVersionId), Is.Not.Null);
            });
        }

        /// <summary>
        /// Verifies that per version document metadata round trips across default switch.
        /// </summary>
        [Test]
        public async Task PerVersionDocumentMetadataRoundTripsAcrossDefaultSwitch()
        {
            var store = new FileWotRegistryStore(m_root);
            using (var service = new WotRegistryService(store))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                foreach ((string VersionId, string Title, string BaseUri) version in new[]
                {
                    ("v1", "first", "https://example.test/first/"),
                    ("v2", "second", "https://example.test/second/")
                })
                {
                    await service.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = "metadata",
                        VersionId = version.VersionId,
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        Content = ByteString.From(ThingDescriptionWithMetadata(
                            "urn:metadata",
                            "urn:metadata-" + version.Title,
                            version.BaseUri)),
                        SetAsDefault = false
                    }).ConfigureAwait(false);
                }
                WotResource before = service.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "metadata")!;
                await service.SetDefaultVersionAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "metadata",
                    "v2",
                    before.MetaEpoch).ConfigureAwait(false);

                foreach ((string VersionId, string Title, string ModelVersion) version in new[]
                {
                    ("v1", "first", "1.0.0"),
                    ("v2", "second", "2.0.0")
                })
                {
                    await service.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingModels,
                        ResourceId = "model-metadata",
                        VersionId = version.VersionId,
                        Kind = WoTDocumentKindEnum.ThingModel,
                        Content = ByteString.From(ThingModelWithMetadata(
                            "urn:model-metadata",
                            "urn:model-metadata-" + version.Title,
                            version.ModelVersion)),
                        SetAsDefault = false
                    }).ConfigureAwait(false);
                }
                WotResource modelBefore = service.Current.FindResource(
                    WotRegistryGroups.ThingModels,
                    "model-metadata")!;
                await service.SetDefaultVersionAsync(
                    WotRegistryGroups.ThingModels,
                    "model-metadata",
                    "v2",
                    modelBefore.MetaEpoch).ConfigureAwait(false);
            }

            using var reloaded = new WotRegistryService(new FileWotRegistryStore(m_root));
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource restored = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "metadata")!;

            Assert.Multiple(() =>
            {
                Assert.That(restored.DefaultVersionId, Is.EqualTo("v2"));
                Assert.That(restored.ThingId, Is.EqualTo("urn:metadata"));
                Assert.That(restored.Title, Is.EqualTo("urn:metadata-second"));
                Assert.That(
                    restored.FindVersion("v1")!.DocumentId,
                    Is.EqualTo("urn:metadata"));
                Assert.That(
                    restored.FindVersion("v1")!.Title,
                    Is.EqualTo("urn:metadata-first"));
                Assert.That(
                    restored.FindVersion("v1")!.BaseUri,
                    Is.EqualTo("https://example.test/first/"));
                Assert.That(
                    restored.FindVersion("v2")!.DocumentId,
                    Is.EqualTo("urn:metadata"));
                Assert.That(
                    restored.FindVersion("v2")!.Title,
                    Is.EqualTo("urn:metadata-second"));
                Assert.That(
                    restored.FindVersion("v2")!.BaseUri,
                    Is.EqualTo("https://example.test/second/"));
            });

            WotResource restoredModel = reloaded.Current.FindResource(
                WotRegistryGroups.ThingModels,
                "model-metadata")!;
            Assert.Multiple(() =>
            {
                Assert.That(restoredModel.Title, Is.EqualTo("urn:model-metadata-second"));
                Assert.That(
                    restoredModel.FindVersion("v1")!.ModelVersion,
                    Is.EqualTo("1.0.0"));
                Assert.That(
                    restoredModel.FindVersion("v2")!.ModelVersion,
                    Is.EqualTo("2.0.0"));
            });

            await reloaded.SetDefaultVersionAsync(
                WotRegistryGroups.ThingDescriptions,
                "metadata",
                "v1",
                restored.MetaEpoch).ConfigureAwait(false);
            Assert.That(
                reloaded.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "metadata")!.Title,
                Is.EqualTo("urn:metadata-first"));
        }

        /// <summary>
        /// Verifies that conflicting per version document identity fails closed.
        /// </summary>
        [Test]
        public async Task ConflictingPerVersionDocumentIdentityFailsClosed()
        {
            using (var service = new WotRegistryService(new FileWotRegistryStore(m_root)))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                foreach (string versionId in new[] { "v1", "v2" })
                {
                    await service.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = "identity",
                        VersionId = versionId,
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        Content = ByteString.From(
                            TestMaterialization.Td("urn:identity", versionId)),
                        SetAsDefault = false
                    }).ConfigureAwait(false);
                }
            }

            JsonObject manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!.AsObject();
            JsonObject secondVersion =
                manifest["Groups"]![0]!["Resources"]![0]!["Versions"]![1]!.AsObject();
            secondVersion["DocumentId"] = "urn:other";
            File.WriteAllText(
                ManifestPath,
                manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            using var reloaded = new WotRegistryService(new FileWotRegistryStore(m_root));
            InvalidDataException error = (await Assert.ThrowsAsync<InvalidDataException>(
                async () => await reloaded.InitializeAsync()))!;

            Assert.That(error.Message, Does.Contain("incompatible document identities"));
        }

        /// <summary>
        /// Verifies that retention round trip keeps active and default version references.
        /// </summary>
        [Test]
        public async Task RetentionRoundTripKeepsActiveAndDefaultVersionReferences()
        {
            var bounds = new WotRegistryPersistenceBounds { MaxVersionsPerResource = 3 };
            var store = new FileWotRegistryStore(m_root);
            using (var service = new WotRegistryService(store, bounds))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                foreach (string versionId in new[] { "v1", "v2", "v3" })
                {
                    await service.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = "retained",
                        VersionId = versionId,
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        Content = ByteString.From(
                            TestMaterialization.Td("urn:retained", versionId)),
                        SetAsDefault = false
                    }).ConfigureAwait(false);
                }
                await service.ApplyProjectionResultsAsync(
                [
                    new WotResourceProjection(
                        WotRegistryGroups.ThingDescriptions,
                        "retained",
                        WoTLoadStateEnum.Active,
                        "v1",
                        refreshGeneration: 1,
                        materializedNodeCount: 1,
                        rootNodeId: new NodeId(1u),
                        validation: null,
                        diagnostics: [],
                        lastRefreshTime: DateTime.UtcNow)
                    {
                        VersionId = "v1"
                    }
                ]).ConfigureAwait(false);
                WotResource beforeSwitch = service.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "retained")!;
                await service.SetDefaultVersionAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "retained",
                    "v2",
                    beforeSwitch.MetaEpoch).ConfigureAwait(false);
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "retained",
                    VersionId = "v4",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(TestMaterialization.Td("urn:retained", "v4")),
                    SetAsDefault = false
                }).ConfigureAwait(false);
            }

            using var reloaded = new WotRegistryService(
                new FileWotRegistryStore(m_root),
                bounds);
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource restored = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "retained")!;

            Assert.Multiple(() =>
            {
                Assert.That(restored.ActiveVersionId, Is.EqualTo("v1"));
                Assert.That(restored.DefaultVersionId, Is.EqualTo("v2"));
                Assert.That(restored.FindVersion(restored.ActiveVersionId), Is.Not.Null);
                Assert.That(restored.FindVersion(restored.DefaultVersionId), Is.Not.Null);
                Assert.That(
                    restored.Versions.Select(version => version.VersionId),
                    Is.EqualTo(s_expectedProtectedVersionIds));
            });
        }

        /// <summary>
        /// Verifies that structural version without content round trips.
        /// </summary>
        [Test]
        public async Task StructuralVersionWithoutContentRoundTrips()
        {
            var store = new FileWotRegistryStore(m_root);
            using (var service = new WotRegistryService(store))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                await service.GetOrCreateVersionAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "placeholder",
                    "v1",
                    WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);
            }

            using var reloaded = new WotRegistryService(new FileWotRegistryStore(m_root));
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource resource = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "placeholder")!;

            Assert.Multiple(() =>
            {
                using var manifest = JsonDocument.Parse(
                    File.ReadAllBytes(ManifestPath));
                Assert.That(
                    manifest.RootElement.GetProperty("SchemaVersion").GetInt32(),
                    Is.EqualTo(8));
                Assert.That(resource.DefaultVersionId, Is.EqualTo("v1"));
                Assert.That(resource.Versions, Has.Length.EqualTo(1));
                Assert.That(resource.Versions[0].HasContent, Is.False);
                Assert.That(resource.Versions[0].Epoch, Is.EqualTo(1));
                Assert.That(resource.MetaEpoch, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Verifies that pending version is recovered after restart and trimmed only on close.
        /// </summary>
        [Test]
        public async Task PendingVersionIsRecoveredAfterRestartAndTrimmedOnlyOnClose()
        {
            var bounds = new WotRegistryPersistenceBounds { MaxVersionsPerResource = 2 };
            string pendingVersionId;
            using (var service = new WotRegistryService(
                new FileWotRegistryStore(m_root),
                bounds))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                foreach (string versionId in new[] { "v1", "v2" })
                {
                    await service.UpsertResourceAsync(new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = "pending-restart",
                        VersionId = versionId,
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        Content = ByteString.From(
                            TestMaterialization.Td("urn:pending-restart", versionId)),
                        SetAsDefault = false
                    }).ConfigureAwait(false);
                }
                (WotResource Resource, WotResourceVersion Version)? created = await service.TryCreateVersionAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "pending-restart",
                    string.Empty,
                    WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);
                Assert.That(created, Is.Not.Null);
                pendingVersionId = created!.Value.Version.VersionId;
            }

            using var reloaded = new WotRegistryService(
                new FileWotRegistryStore(m_root),
                bounds);
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource beforeClose = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "pending-restart")!;
            (WotResource Resource, WotResourceVersion Version)? recovered = await reloaded.TryCreateVersionAsync(
                WotRegistryGroups.ThingDescriptions,
                "pending-restart",
                string.Empty,
                WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);
            Assert.That(recovered, Is.Not.Null);
            await reloaded.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "pending-restart",
                VersionId = pendingVersionId,
                ExpectedVersionDigestHex = string.Empty,
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(
                    TestMaterialization.Td("urn:pending-restart", "recovered")),
                SetAsDefault = false
            }).ConfigureAwait(false);
            WotResource afterClose = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "pending-restart")!;

            Assert.Multiple(() =>
            {
                Assert.That(beforeClose.FindVersion("v1"), Is.Not.Null);
                Assert.That(beforeClose.FindVersion("v2"), Is.Not.Null);
                Assert.That(beforeClose.FindVersion(pendingVersionId)!.HasContent, Is.False);
                Assert.That(
                    recovered!.Value.Version.VersionId,
                    Is.EqualTo(pendingVersionId));
                Assert.That(afterClose.FindVersion("v1"), Is.Not.Null);
                Assert.That(afterClose.FindVersion("v2"), Is.Null);
                Assert.That(afterClose.FindVersion(pendingVersionId)!.HasContent, Is.True);
            });
        }

        /// <summary>
        /// Verifies that an injected resource store holds the document bytes instead of the registry folder.
        /// </summary>
        [Test]
        public async Task AnInjectedResourceStoreHoldsTheDocumentBytesInsteadOfTheRegistryFolder()
        {
            string storeRoot = Path.Combine(m_root, "external");
            using var resourceStore = new WotBlobResourceStore(storeRoot);

            var store = new FileWotRegistryStore(m_root, resourceStore);
            using (var service = new WotRegistryService(store))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "a",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(TestMaterialization.Td("urn:a"))
                }).ConfigureAwait(false);
            }

            string registryBlobs = Path.Combine(m_root, "blobs");
            string[] inRegistry = Directory.Exists(registryBlobs)
                ? Directory.GetFiles(registryBlobs, "*.bin")
                : [];
            string[] inStore = Directory.GetFiles(storeRoot, "*.bin");

            var reloadStore = new FileWotRegistryStore(m_root, resourceStore);
            using var reloaded = new WotRegistryService(reloadStore);
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource? td = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions, "a");
            ByteString tdContent = await reloaded.ReadContentAsync(td!.Versions[0]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(inStore, Is.Not.Empty,
                    "The injected store must hold the document bytes, which is what lets a " +
                    "distributed deployment put them somewhere every node can reach.");
                Assert.That(inRegistry, Is.Empty,
                    "The registry folder must no longer hold blobs once a store is injected.");
                Assert.That(td, Is.Not.Null);
                Assert.That(
                    Encoding.UTF8.GetString(tdContent.Span.ToArray()),
                    Does.Contain("urn:a"),
                    "A reload must read the document back out of the injected store.");
            });
        }

        /// <summary>
        /// Verifies that injected store does not rewrite existing matching blob during metadata commit.
        /// </summary>
        [Test]
        public async Task InjectedStoreDoesNotRewriteExistingMatchingBlobDuringMetadataCommit()
        {
            var resourceStore = new CorruptingResourceStore();
            var store = new FileWotRegistryStore(m_root, resourceStore);
            using (var service = new WotRegistryService(store))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                await service.UpsertResourceAsync(TdRequest("a", "urn:a")).ConfigureAwait(false);
                Assert.That(resourceStore.WriteCount, Is.EqualTo(1));

                resourceStore.FailOnWrite = true;
                await service.AddRegistryLabelAsync("environment", "test").ConfigureAwait(false);
            }

            var reloadStore = new FileWotRegistryStore(m_root, resourceStore);
            using var reloaded = new WotRegistryService(reloadStore);
            await reloaded.InitializeAsync().ConfigureAwait(false);

            Assert.That(resourceStore.WriteCount, Is.EqualTo(1));
            Assert.That(
                reloaded.Current.FindResource(WotRegistryGroups.ThingDescriptions, "a"),
                Is.Not.Null);
        }

        /// <summary>
        /// Verifies that an injected resource store is required when the overload is used.
        /// </summary>
        [Test]
        public void AnInjectedResourceStoreIsRequiredWhenTheOverloadIsUsed()
        {
            Assert.That(
                () => new FileWotRegistryStore(m_root, resourceStore: null!),
                Throws.ArgumentNullException);
        }

        /// <summary>
        /// Verifies that invalid document survives reload with failure state.
        /// </summary>
        [Test]
        public async Task InvalidDocumentSurvivesReloadWithFailureState()
        {
            var store = new FileWotRegistryStore(m_root);
            using (var service = new WotRegistryService(store))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                await service.UpsertResourceAsync(new WotUpsertResourceRequest
                {
                    GroupId = WotRegistryGroups.ThingDescriptions,
                    ResourceId = "bad",
                    Kind = WoTDocumentKindEnum.ThingDescription,
                    Content = ByteString.From(TestMaterialization.InvalidJson())
                }).ConfigureAwait(false);
            }

            var reloadStore = new FileWotRegistryStore(m_root);
            using var reloaded = new WotRegistryService(reloadStore);
            await reloaded.InitializeAsync().ConfigureAwait(false);

            WotResource bad = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions, "bad")!;
            Assert.That(bad.LoadState, Is.EqualTo(WoTLoadStateEnum.Failed));
            Assert.That(bad.Validation, Is.Not.Null);
            Assert.That(bad.Validation!.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Failed));
        }

        /// <summary>
        /// A genuine commit preserves localized text and locale-only reasons across reopen.
        /// </summary>
        [TestCase("Invalid format", "Incompatible", "Incompatible")]
        [TestCase("Invalid format", "", null)]
        [TestCase("Invalid format", null, null)]
        public async Task LocalizedValidationReasonsRoundTrip(
            string formatText, string? compatibilityText, string? expectedCompatibilityText)
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            using (var store = new FileWotRegistryStore(m_root))
            {
                WotRegistrySnapshot snapshot = await store.LoadAsync().ConfigureAwait(false);
                WotResourceGroup group = snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                WotResource resource = group.Resources["a"];
                var validation = new WoTValidationOutcomeDataType
                {
                    FormatReason = new LocalizedText("en-GB", formatText),
                    CompatibilityReason = new LocalizedText("fr-CA", compatibilityText)
                };
                WotResource updated = resource.With(
                    versions: [resource.Versions[0].With(validation: validation)], validation: validation);
                await store.CommitAsync(snapshot.WithGroup(
                    group.WithResources(group.Resources.SetItem("a", updated), group.Epoch), snapshot.Generation + 1))
                    .ConfigureAwait(false);
            }

            JsonObject manifest = await ReadDependencyManifestAsync().ConfigureAwait(false);
            Assert.That(manifest["SchemaVersion"]!.GetValue<int>(), Is.EqualTo(8));
            JsonObject persisted = GetSingleVersion(manifest)["Validation"]!.AsObject();
            Assert.That(persisted["FormatReasonLocale"]!.GetValue<string>(), Is.EqualTo("en-GB"));
            Assert.That(persisted["CompatibilityReasonLocale"]!.GetValue<string>(), Is.EqualTo("fr-CA"));

            using var reopened = new FileWotRegistryStore(m_root);
            WoTValidationOutcomeDataType outcome = GetValidation(await reopened.LoadAsync().ConfigureAwait(false));
            Assert.That(outcome.FormatReason.Text, Is.EqualTo(formatText));
            Assert.That(outcome.FormatReason.Locale, Is.EqualTo("en-GB"));
            Assert.That(outcome.CompatibilityReason.Text, Is.EqualTo(expectedCompatibilityText));
            Assert.That(outcome.CompatibilityReason.Locale, Is.EqualTo("fr-CA"));
        }

        /// <summary>
        /// Verifies that upsert overwrites resource atomically.
        /// </summary>
        [Test]
        public async Task UpsertOverwritesResourceAtomically()
        {
            var store = new FileWotRegistryStore(m_root);
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);
            await service.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "a",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(TestMaterialization.Td("urn:a", "v1"))
            }).ConfigureAwait(false);
            await service.UpsertResourceAsync(new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = "a",
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(TestMaterialization.Td("urn:a", "v2"))
            }).ConfigureAwait(false);

            var reloadStore = new FileWotRegistryStore(m_root);
            using var reloaded = new WotRegistryService(reloadStore);
            await reloaded.InitializeAsync().ConfigureAwait(false);
            Assert.That(
                reloaded.Current.FindResource(WotRegistryGroups.ThingDescriptions, "a")!.Versions,
                Has.Length.EqualTo(2));
        }

        /// <summary>
        /// Verifies that pristine absent primary manifest loads empty registry.
        /// </summary>
        [Test]
        public async Task PristineAbsentPrimaryManifestLoadsEmptyRegistry()
        {
            WotRegistrySnapshot loaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);

            Assert.That(loaded, Is.SameAs(WotRegistrySnapshot.Empty));
            Assert.That(File.Exists(ManifestPath), Is.False);
            Assert.That(Directory.Exists(BlobsPath), Is.False);
        }

        /// <summary>
        /// Verifies that absent primary with prior state fails closed without data loss.
        /// </summary>
        [Test]
        public async Task AbsentPrimaryWithPriorStateFailsClosedWithoutDataLoss()
        {
            WotRegistryMutationResult persisted =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] backup = File.ReadAllBytes(BackupPath);
            byte[] blob = File.ReadAllBytes(BlobPath(persisted));
            File.Delete(ManifestPath);
            var store = new FileWotRegistryStore(m_root);

            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.LoadAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.CommitAsync(WotRegistrySnapshot.Empty));

            Assert.That(error.Message, Does.Contain("recovery artifacts"));
            Assert.That(error.Message, Does.Contain("cannot be treated as empty"));
            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(backup));
            Assert.That(File.ReadAllBytes(BlobPath(persisted)), Is.EqualTo(blob));
            Assert.That(File.Exists(ManifestPath), Is.False);
        }

        /// <summary>
        /// Verifies that absent primary with pending artifact fails closed.
        /// </summary>
        /// <param name="artifactName">The artifact name used by this test case.</param>
        /// <param name="directory">The directory flag for this test case.</param>
        [TestCase("manifest.json.tmp-test", false)]
        [TestCase("manifest.json.replace-backup-test", false)]
        [TestCase("manifest.json.rollback-test", false)]
        [TestCase("blobs", true)]
        public async Task AbsentPrimaryWithPendingArtifactFailsClosed(
            string artifactName,
            bool directory)
        {
            string artifactPath = Path.Combine(m_root, artifactName);
            if (directory)
            {
                Directory.CreateDirectory(artifactPath);
            }
            else
            {
                File.WriteAllText(artifactPath, "operator recovery evidence");
            }

            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await new FileWotRegistryStore(m_root).LoadAsync());

            Assert.That(error.Message, Does.Contain(artifactName));
            Assert.That(
                directory ? Directory.Exists(artifactPath) : File.Exists(artifactPath),
                Is.True);
        }

        /// <summary>
        /// Verifies that corrupt primary fails closed and cannot commit empty view.
        /// </summary>
        [Test]
        public async Task CorruptPrimaryFailsClosedAndCannotCommitEmptyView()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            File.WriteAllText(ManifestPath, "{ corrupt");
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            InvalidDataException loadError = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.LoadAsync());
            InvalidOperationException commitError =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await store.CommitAsync(WotRegistrySnapshot.Empty));

            Assert.That(loadError.Message, Does.Contain("primary manifest"));
            Assert.That(loadError.Message, Does.Contain("corrupt"));
            Assert.That(commitError.Message, Does.Contain("LoadAsync"));
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that unsupported schema fails closed without using valid backup.
        /// </summary>
        [TestCase(1)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public async Task UnsupportedSchemaFailsClosedWithoutUsingValidBackup(int schemaVersion)
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            File.WriteAllBytes(
                ManifestPath,
                WithSchemaVersion(File.ReadAllBytes(ManifestPath), schemaVersion));
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(
                async () => await store.LoadAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.CommitAsync(WotRegistrySnapshot.Empty));

            Assert.That(error.Message, Does.Contain($"uses schema {schemaVersion}; expected schema 8"));
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that future schema fails closed.
        /// </summary>
        [Test]
        public async Task FutureSchemaFailsClosed()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            File.WriteAllBytes(
                ManifestPath,
                WithSchemaVersion(File.ReadAllBytes(ManifestPath), schemaVersion: 9));
            var store = new FileWotRegistryStore(m_root);

            NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(
                async () => await store.LoadAsync());

            Assert.That(error.Message, Does.Contain("schema 9"));
        }

        /// <summary>
        /// Qualified identities survive a real allocation, write and reopen.
        /// </summary>
        [Test]
        public async Task CollectionQualifiedXidsSurviveARegistryReopen()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            using var store = new FileWotRegistryStore(m_root);
            WotRegistrySnapshot snapshot = await store.LoadAsync().ConfigureAwait(false);
            WotResourceGroup group = snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
            WotResource resource = group.Resources["a"];

            Assert.That(group.Xid, Is.EqualTo("/thingdescriptiongroups/" + group.GroupId));
            Assert.That(resource.Xid, Is.EqualTo(group.Xid + "/thingdescriptions/a"));
            Assert.That(snapshot.FindResourceByXid(resource.Xid), Is.SameAs(resource));
            Assert.That(snapshot.FindResourceByXid($"/groups/{group.GroupId}/resources/a"), Is.Null);
        }

        /// <summary>
        /// A malformed record cannot reopen with an unqualified resource identity.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task MissingOrUnqualifiedResourceXidFormatFailsClosed(bool missing)
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            JsonObject manifest = await ReadDependencyManifestAsync().ConfigureAwait(false);
            Assert.That(manifest["SchemaVersion"]!.GetValue<int>(), Is.EqualTo(8));
            JsonObject resource = manifest["Groups"]![0]!["Resources"]![0]!.AsObject();
            if (missing)
            {
                resource.Remove("UsesCollectionQualifiedXid");
            }
            else
            {
                resource["UsesCollectionQualifiedXid"] = false;
            }
            await WriteDependencyManifestAsync(manifest).ConfigureAwait(false);
            Dictionary<string, byte[]> expected = CaptureDataFiles();

            using var store = new FileWotRegistryStore(m_root);
            InvalidDataException refusal = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.LoadAsync());
            Assert.That(refusal.Message, Does.Contain("must declare collection-qualified Xids"));
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Schema 3 stored validation only on the Resource. Later schemas added per-Version
        /// metadata, explicit authorities and localized reasons, in that order.
        /// </summary>
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public async Task OfflineMigrationPreservesVersionsAndValidation(int schema)
        {
            byte[] content = ThingModelWithMetadata("urn:model", "Model", "1.0");
            string digest = WotContentDigest.ToHex(WotContentDigest.Compute(content));
            Directory.CreateDirectory(BlobsPath);
            File.WriteAllBytes(Path.Combine(BlobsPath, digest + ".bin"), content);
            JsonObject manifest = JsonNode.Parse($$"""
                {
                  "SchemaVersion": {{schema}}, "Generation": 31, "RegistryLabels": {"site":"west"},
                  "Groups": [{
                    "GroupId": "catalog", "Kind": 1, "Epoch": 20,
                    "Resources": [{
                      "GroupId": "catalog", "Kind": 1, "ResourceId": "model", "Epoch": 15,
                      "ThingId": "urn:model", "Title": "Model", "DefaultVersionId": "v1",
                      "DesiredVersionId": "v1", "RefreshGeneration": 9,
                      "Validation": {"FormatValidated": true, "FormatOutcome": 2, "FormatReason":"check"},
                      "Versions": [{
                        "VersionId": "v1", "DigestHex": "{{digest}}", "ContentLength": {{content.Length}},
                        "CreatedAt":"2026-01-01T00:00:00Z", "ModifiedAt":"2026-01-02T00:00:00Z"
                      }]
                    }]
                  }]
                }
                """)!.AsObject();
            JsonObject group = manifest["Groups"]![0]!.AsObject();
            JsonObject resource = group["Resources"]![0]!.AsObject();
            JsonObject version = GetSingleVersion(manifest);
            if (schema >= 4)
            {
                version["Validation"] = resource["Validation"]!.DeepClone();
                resource.Remove("Validation");
                version["Epoch"] = 5;
                version["HasContent"] = true;
                version["DocumentId"] = "urn:model";
                version["Title"] = "Model";
                version["Labels"] = new JsonObject { ["edition"] = "first" };
            }
            if (schema >= 5)
            {
                group["AuthorityEstablished"] = false;
                resource["AuthorityEstablished"] = true;
            }
            if (schema == 7)
            {
                version["Validation"]!["FormatReasonLocale"] = "en-GB";
            }
            await WriteDependencyManifestAsync(manifest).ConfigureAwait(false);
            CreateBackup();
            Dictionary<string, byte[]> original = CaptureDataFiles();

            using var source = new FileWotRegistryStore(m_root);
            ByteString converted = await source.ExportMigratedManifestAsync().ConfigureAwait(false);
            AssertDataFilesEqual(original);
            WotRegistrySnapshot snapshot = await InstallAndReopenAsync(converted).ConfigureAwait(false);
            WotResourceGroup catalog = snapshot.FindGroup("catalog")!;
            WotResource model = catalog.Resources["model"];
            WotResourceVersion restored = model.DefaultVersion!;
            Assert.Multiple(() =>
            {
                Assert.That(snapshot.Generation, Is.EqualTo(31));
                Assert.That(snapshot.Labels["site"], Is.EqualTo("west"));
                Assert.That(catalog.Epoch, Is.EqualTo(20));
                Assert.That(model.Xid, Is.EqualTo("/thingmodelgroups/catalog/thingmodels/model"));
                Assert.That(model.Epoch, Is.EqualTo(15));
                Assert.That(model.RefreshGeneration, Is.EqualTo(9));
                Assert.That(model.MetaCreatedAt, Is.EqualTo(restored.CreatedAt));
                Assert.That(model.MetaModifiedAt, Is.EqualTo(restored.ModifiedAt));
                Assert.That(restored.VersionId, Is.EqualTo("v1"));
                Assert.That(restored.DigestHex, Is.EqualTo(digest));
                Assert.That(restored.ContentLength, Is.EqualTo(content.Length));
                Assert.That(restored.DocumentId, Is.EqualTo("urn:model"));
                Assert.That(restored.Title, Is.EqualTo("Model"));
                Assert.That(restored.Epoch, Is.EqualTo(schema == 3 ? 1 : 5));
                Assert.That(restored.Validation!.FormatOutcome, Is.EqualTo(WoTOutcomeEnum.Warning));
                Assert.That(restored.Validation.FormatReason.Text, Is.EqualTo("check"));
                Assert.That(restored.Validation.FormatReason.Locale, Is.EqualTo(schema == 7 ? "en-GB" : null));
                if (schema >= 4)
                {
                    Assert.That(restored.Labels["edition"], Is.EqualTo("first"));
                }
            });
        }

        /// <summary>
        /// Both the inline and shared graph formats keep exact observations and origin pins.
        /// </summary>
        [TestCase(5)]
        [TestCase(6)]
        public async Task OfflineMigrationQualifiesDependencyGraphsAndRetainedInputs(int schema)
        {
            await StoreDependencyObservationsAsync(differentGraph: false).ConfigureAwait(false);
            JsonObject manifest = await ReadLegacyManifestAsync(schema).ConfigureAwait(false);
            JsonObject resource = manifest["Groups"]![0]!["Resources"]![0]!.AsObject();
            JsonObject version = GetSingleVersion(manifest);
            JsonObject graph = manifest["DependencyGraphs"]![0]!.AsObject();
            const string legacy = "/groups/thingdescriptions/resources/graph";
            graph["Edges"]![0]!["SourceXid"] = legacy;
            graph["Edges"]![0]!["TargetXid"] = legacy;
            graph["Targets"]![0]!["VersionXid"] = legacy + "/versions/1";
            if (schema == 5)
            {
                foreach (JsonNode? record in new[] { version, resource["CommittedVersion"] })
                {
                    foreach (string name in new[] { "DependencySnapshot", "LastDependencyAttempt" })
                    {
                        if (record?[name] is JsonObject observation)
                        {
                            observation.Remove("GraphIndex");
                            observation["Edges"] = graph["Edges"]!.DeepClone();
                            observation["Targets"] = graph["Targets"]!.DeepClone();
                        }
                    }
                }
                manifest.Remove("DependencyGraphs");
            }
            resource["CommittedVersion"] ??= version.DeepClone();
            JsonObject input = resource.DeepClone().AsObject();
            input.Remove("CommittedVersion");
            input.Remove("CommittedInputs");
            input.Remove("ActiveVersionId");
            input["Enabled"] = false;
            resource["CommittedInputs"] = new JsonArray(input);
            await WriteDependencyManifestAsync(manifest).ConfigureAwait(false);

            using var store = new FileWotRegistryStore(m_root);
            ByteString converted = await store.ExportMigratedManifestAsync().ConfigureAwait(false);
            WotRegistrySnapshot snapshot = await InstallAndReopenAsync(converted).ConfigureAwait(false);
            WotResource restored = snapshot.FindResource(WotRegistryGroups.ThingDescriptions, "graph")!;
            WotDependencySnapshot committed = restored.DefaultVersion!.DependencySnapshot!;
            Assert.Multiple(() =>
            {
                Assert.That(restored.CommittedInputs[0].Xid, Is.EqualTo(restored.Xid));
                Assert.That(restored.CommittedVersion!.DigestHex, Is.EqualTo(restored.DefaultVersion.DigestHex));
                Assert.That(committed.RequestId, Is.EqualTo("committed"));
                Assert.That(committed.Edges[0].SourceXid, Is.EqualTo(restored.Xid));
                Assert.That(committed.Edges[0].TargetXid, Is.EqualTo(restored.Xid));
                Assert.That(committed.Edges[0].TargetHref, Is.EqualTo("urn:dependency"));
                Assert.That(committed.Targets[0].VersionXid, Is.EqualTo(restored.Xid + "/versions/1"));
                Assert.That(committed.Targets[0].OriginRegistry!.OriginUri, Is.EqualTo("urn:registry"));
                Assert.That(committed.EffectiveInputDigest, Is.EqualTo(WotContentDigest.Compute("graph-input"u8)));
                Assert.That(restored.DefaultVersion.LastDependencyAttempt!.RequestId, Is.EqualTo("attempted"));
            });
        }

        /// <summary>
        /// View ownership and organizing links change Xids, not NodeIds, membership or View versions.
        /// </summary>
        [Test]
        public async Task OfflineMigrationPreservesCanonicalViewLinksAndHistory()
        {
            await PersistResourceAsync("child", "urn:child").ConfigureAwait(false);
            await PersistResourceAsync("parent", "urn:parent").ConfigureAwait(false);
            JsonObject manifest = await ReadLegacyManifestAsync(6).ConfigureAwait(false);
            const string prefix = "/groups/thingdescriptions/resources/";
            var namespaces = new NamespaceTable();
            ushort ns = namespaces.GetIndexOrAppend("urn:views");
            var context = new WotCanonicalViewGraphContext("urn:server", "urn:allocation", namespaces, []);
            WotCanonicalViewState previous = WotProjectionViewBuilder.PrepareCanonicalGraph(
                context, null,
                [
                    Request("child", []),
                    Request("parent", [new WotCanonicalViewLink(prefix + "child", "organized")])
                ], []).State;
            string draft = Encoding.UTF8.GetString(previous.ToByteString().Span.ToArray())
                .Replace(ReferenceTypeIds.HasWoTProjection.ToString(),
                    "nsu=http://opcfoundation.org/UA/WoT-Con/;i=64060", StringComparison.Ordinal)
                .Replace(ObjectTypeIds.WoTProjectionGroupType.ToString(),
                    "nsu=http://opcfoundation.org/UA/WoT-Con/;i=64053", StringComparison.Ordinal);
            Assert.That(draft, Does.Contain("i=64060").And.Contain("i=64053"));
            manifest["CanonicalViewGraphState"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(draft));
            await WriteDependencyManifestAsync(manifest).ConfigureAwait(false);

            using var store = new FileWotRegistryStore(m_root);
            ByteString converted = await store.ExportMigratedManifestAsync().ConfigureAwait(false);
            WotRegistrySnapshot snapshot = await InstallAndReopenAsync(converted).ConfigureAwait(false);
            WotCanonicalViewState current = WotCanonicalViewState.Parse(snapshot.CanonicalViewGraphState);
            string child = snapshot.FindResource(WotRegistryGroups.ThingDescriptions, "child")!.Xid;
            string parent = snapshot.FindResource(WotRegistryGroups.ThingDescriptions, "parent")!.Xid;
            Assert.That(current.Definitions[1].ResourceXid, Is.EqualTo(parent));
            Assert.That(current.Definitions[1].Links[0], Is.EqualTo(new WotCanonicalViewLink(child, "organized")));
            Assert.That(current.Views[1].ViewNodeId, Is.EqualTo(previous.Views[1].ViewNodeId));
            Assert.That(current.Views[1].ViewVersion, Is.EqualTo(previous.Views[1].ViewVersion));
            Assert.That(current.Views[1].MembershipDigest, Is.EqualTo(previous.Views[1].MembershipDigest));

            WotViewProjectionRequest Request(string name, ArrayOf<WotCanonicalViewLink> links)
            {
                return new WotViewProjectionRequest(
                    "closure", prefix + name, new NodeId("resource/" + name, ns), new NodeId(name, ns),
                    WotViewProjectionPlan.CreateCanonical("urn:view", WotDocumentKind.ThingDescription, [], links));
            }
        }

        /// <summary>
        /// An offline export must never bless corrupted content, ambiguous identity or a broken reference.
        /// </summary>
        [TestCase("blob")]
        [TestCase("xid")]
        [TestCase("authority")]
        [TestCase("unknown")]
        [TestCase("locale")]
        [TestCase("documentLink")]
        [TestCase("conflictingLength")]
        public async Task OfflineMigrationRefusesUnsafeConversionWithoutChangingFiles(string corruption)
        {
            WotRegistryMutationResult result = await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            JsonObject manifest = await ReadLegacyManifestAsync(6).ConfigureAwait(false);
            JsonObject version = GetSingleVersion(manifest);
            switch (corruption)
            {
                case "blob":
                    File.WriteAllText(BlobPath(result), "damaged");
                    break;
                case "xid":
                    manifest["Groups"]![0]!["UsesCollectionQualifiedXid"] = false;
                    break;
                case "authority":
                    manifest["Groups"]![0]!["Resources"]![0]!["AuthorityEstablished"] = false;
                    break;
                case "unknown":
                    version["NewerField"] = "do not discard";
                    break;
                case "locale":
                    version["Validation"] = new JsonObject { ["FormatReasonLocale"] = "en-GB" };
                    break;
                case "conflictingLength":
                    JsonObject other = version.DeepClone().AsObject();
                    other["VersionId"] = "v2";
                    other["ContentLength"] = 1;
                    version.Parent!.AsArray().Add(other);
                    break;
                case "documentLink":
                    byte[] content = """
                        {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:a","title":"a",
                         "links":[{"rel":"tm:extends","href":"/groups/g/resources/r"}]}
                        """u8.ToArray();
                    string digest = WotContentDigest.ToHex(WotContentDigest.Compute(content));
                    File.WriteAllBytes(Path.Combine(BlobsPath, digest + ".bin"), content);
                    version["DigestHex"] = digest;
                    version["ContentLength"] = content.Length;
                    version.Remove("Dependencies");
                    break;
            }
            await WriteDependencyManifestAsync(manifest).ConfigureAwait(false);
            CreateBackup();
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            using var source = new FileWotRegistryStore(m_root);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await source.ExportMigratedManifestAsync());
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Export cannot be used to bypass strict loading of malformed schema 8 or future manifests.
        /// </summary>
        [TestCase(2)]
        [TestCase(8)]
        [TestCase(9)]
        public async Task OfflineMigrationRejectsNonLegacySchemas(int schema)
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            await WriteDependencyManifestAsync(await ReadLegacyManifestAsync(schema).ConfigureAwait(false))
                .ConfigureAwait(false);
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            using var source = new FileWotRegistryStore(m_root);
            await Assert.ThrowsAsync<NotSupportedException>(async () => await source.ExportMigratedManifestAsync());
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that successful commit leaves operator backup untouched.
        /// </summary>
        [Test]
        public async Task SuccessfulCommitLeavesOperatorBackupUntouched()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] backup = File.ReadAllBytes(BackupPath);

            await PersistResourceAsync("b", "urn:b").ConfigureAwait(false);

            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(backup));
            Assert.That(ReplaceBackupPaths, Is.Empty);
            WotRegistrySnapshot reloaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Not.Null);
        }

        /// <summary>
        /// Verifies that delete retains blob referenced by operator backup.
        /// </summary>
        [Test]
        public async Task DeleteRetainsBlobReferencedByOperatorBackup()
        {
            WotRegistryMutationResult persisted =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] backup = File.ReadAllBytes(BackupPath);
            byte[] blob = File.ReadAllBytes(BlobPath(persisted));
            using var service = new WotRegistryService(
                new FileWotRegistryStore(m_root));
            await service.InitializeAsync().ConfigureAwait(false);

            await service.DeleteResourceAsync(
                WotRegistryGroups.ThingDescriptions, "a").ConfigureAwait(false);

            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(backup));
            Assert.That(File.ReadAllBytes(BlobPath(persisted)), Is.EqualTo(blob));
            WotRegistrySnapshot reloaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "a"),
                Is.Null);
        }

        /// <summary>
        /// Verifies that transient primary read failure does not use or overwrite backup.
        /// </summary>
        [Test]
        public async Task TransientPrimaryReadFailureDoesNotUseOrOverwriteBackup()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Ignore("FileShare.None is enforced by Windows for this test.");
            }

            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            using (new FileStream(
                ManifestPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None))
            {
                IOException error = await Assert.ThrowsAsync<IOException>(
                    async () => await store.LoadAsync());
                Assert.That(error.Message, Does.Contain("primary manifest"));
                Assert.That(error.Message, Does.Contain("left unchanged"));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.CommitAsync(WotRegistrySnapshot.Empty));
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that missing referenced blob fails closed without changing other blobs.
        /// </summary>
        [Test]
        public async Task MissingReferencedBlobFailsClosedWithoutChangingOtherBlobs()
        {
            WotRegistryMutationResult first =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            WotRegistryMutationResult second =
                await PersistResourceAsync("b", "urn:b").ConfigureAwait(false);
            CreateBackup();
            File.Delete(BlobPath(second));
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.LoadAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.CommitAsync(WotRegistrySnapshot.Empty));

            Assert.That(error.Message, Does.Contain("missing"));
            Assert.That(File.Exists(BlobPath(first)), Is.True);
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that locked referenced blob fails closed without changing files.
        /// </summary>
        [Test]
        public async Task LockedReferencedBlobFailsClosedWithoutChangingFiles()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Ignore("FileShare.None is enforced by Windows for this test.");
            }

            WotRegistryMutationResult persisted =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            using (new FileStream(
                BlobPath(persisted),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None))
            {
                IOException error = await Assert.ThrowsAsync<IOException>(
                    async () => await store.LoadAsync());
                Assert.That(error.Message, Does.Contain("blob"));
                Assert.That(error.Message, Does.Contain("left unchanged"));
            }

            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that tampered referenced blob fails closed without changing other blobs.
        /// </summary>
        [Test]
        public async Task TamperedReferencedBlobFailsClosedWithoutChangingOtherBlobs()
        {
            WotRegistryMutationResult first =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            WotRegistryMutationResult second =
                await PersistResourceAsync("b", "urn:b").ConfigureAwait(false);
            CreateBackup();
            File.WriteAllText(BlobPath(second), "tampered");
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.LoadAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.CommitAsync(WotRegistrySnapshot.Empty));

            Assert.That(error.Message, Does.Contain("SHA-256"));
            Assert.That(File.Exists(BlobPath(first)), Is.True);
            AssertDataFilesEqual(expected);
        }

        /// <summary>
        /// Verifies that duplicate group identifiers are rejected without modifying persisted files.
        /// </summary>
        [Test]
        public Task DuplicateGroupIdsFailClosedWithoutChangingFiles()
        {
            return AssertDuplicateManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.GroupDto group = manifest.Groups![0];
                    manifest.Groups = [group, group];
                },
                "group id");
        }

        /// <summary>
        /// Verifies that non document manifest kinds fail closed without changing files.
        /// </summary>
        [Test]
        public Task NonDocumentManifestKindsFailClosedWithoutChangingFiles(
            [Values(-1, 2, 3)] int kind, [Values] bool resource)
        {
            return AssertInvalidManifestRejected(
                manifest =>
                {
                    if (resource)
                    {
                        manifest.Groups![0].Resources![0].Kind = kind;
                    }
                    else
                    {
                        manifest.Groups![0].Kind = kind;
                    }
                },
                resource ? "resource" : "group",
                "document kind");
        }

        /// <summary>
        /// Verifies that duplicate resource identifiers are rejected without modifying persisted files.
        /// </summary>
        [Test]
        public Task DuplicateResourceIdsFailClosedWithoutChangingFiles()
        {
            return AssertDuplicateManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.GroupDto group = manifest.Groups![0];
                    FileWotRegistryStore.ResourceDto resource = group.Resources![0];
                    group.Resources = [resource, resource];
                },
                "resource id");
        }

        /// <summary>
        /// Verifies that duplicate version identifiers are rejected without modifying persisted files.
        /// </summary>
        [Test]
        public Task DuplicateVersionIdsFailClosedWithoutChangingFiles()
        {
            return AssertDuplicateManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.ResourceDto resource =
                        manifest.Groups![0].Resources![0];
                    FileWotRegistryStore.VersionDto version = resource.Versions![0];
                    resource.Versions = [version, version];
                },
                "version id");
        }

        /// <summary>
        /// Verifies that case-colliding version identifiers are rejected without modifying persisted files.
        /// </summary>
        [Test]
        public Task CaseCollidingVersionIdsFailClosedWithoutChangingFiles()
        {
            return AssertDuplicateManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.ResourceDto resource =
                        manifest.Groups![0].Resources![0];
                    FileWotRegistryStore.VersionDto first = resource.Versions![0];
                    FileWotRegistryStore.VersionDto second = CloneVersion(first);
                    first.VersionId = "V1@prod";
                    second.VersionId = "v1@prod";
                    resource.DefaultVersionId = first.VersionId;
                    resource.DesiredVersionId = first.VersionId;
                    resource.Versions = [first, second];
                },
                "version id");
        }

        /// <summary>
        /// Verifies that legacy overlong normalized version ID loads and round trips.
        /// </summary>
        [Test]
        public async Task LegacyOverlongNormalizedVersionIdLoadsAndRoundTrips()
        {
            await PersistResourceAsync("legacy-id", "urn:legacy-id").ConfigureAwait(false);
            string versionId = new('a', 160);
            JsonObject manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!.AsObject();
            JsonObject resource = manifest["Groups"]![0]!["Resources"]![0]!.AsObject();
            resource["DefaultVersionId"] = versionId;
            resource["DesiredVersionId"] = versionId;
            resource["Versions"]![0]!["VersionId"] = versionId;
            File.WriteAllText(
                ManifestPath,
                manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            using (var service = new WotRegistryService(new FileWotRegistryStore(m_root)))
            {
                await service.InitializeAsync().ConfigureAwait(false);
                WotResource loaded = service.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "legacy-id")!;
                Assert.That(loaded.FindVersion(versionId), Is.Not.Null);
                (WotResource openedResource, WotResourceVersion openedVersion, bool created) =
                    await service.GetOrCreateVersionAsync(
                        WotRegistryGroups.ThingDescriptions,
                        "legacy-id",
                        versionId,
                        WoTDocumentKindEnum.ThingDescription).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(created, Is.False);
                    Assert.That(openedResource, Is.SameAs(loaded));
                    Assert.That(openedVersion, Is.SameAs(loaded.FindVersion(versionId)));
                });
                WotRegistryMutationResult updated = await service.UpsertResourceAsync(
                    new WotUpsertResourceRequest
                    {
                        GroupId = WotRegistryGroups.ThingDescriptions,
                        ResourceId = "legacy-id",
                        VersionId = versionId,
                        ExpectedVersionDigestHex = loaded.FindVersion(versionId)!.DigestHex,
                        Kind = WoTDocumentKindEnum.ThingDescription,
                        Content = ByteString.From(
                            TestMaterialization.Td("urn:legacy-id", "updated"))
                    }).ConfigureAwait(false);
                Assert.That(updated.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
                WotResource afterUpdate = service.Current.FindResource(
                    WotRegistryGroups.ThingDescriptions,
                    "legacy-id")!;
                await service.AddResourceLabelAsync(
                    WotRegistryGroups.ThingDescriptions,
                    "legacy-id",
                    "roundtrip",
                    "true",
                    afterUpdate.MetaEpoch).ConfigureAwait(false);
            }

            using var reloaded = new WotRegistryService(new FileWotRegistryStore(m_root));
            await reloaded.InitializeAsync().ConfigureAwait(false);
            WotResource roundTripped = reloaded.Current.FindResource(
                WotRegistryGroups.ThingDescriptions,
                "legacy-id")!;
            Assert.Multiple(() =>
            {
                Assert.That(roundTripped.DefaultVersionId, Is.EqualTo(versionId));
                Assert.That(roundTripped.FindVersion(versionId), Is.Not.Null);
                Assert.That(
                    roundTripped.FindVersion(versionId)!.Title,
                    Is.EqualTo("urn:legacy-id-updated"));
                Assert.That(roundTripped.MetaLabels["roundtrip"], Is.EqualTo("true"));
            });
        }

        /// <summary>
        /// Verifies that cross-group resource spoof that duplicates node ID fails closed.
        /// </summary>
        [Test]
        public Task CrossGroupResourceSpoofThatDuplicatesNodeIdFailsClosed()
        {
            return AssertInvalidManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.GroupDto first = manifest.Groups![0];
                    FileWotRegistryStore.GroupDto spoofed = CloneGroup(first);
                    spoofed.GroupId = "spoofed-container";
                    manifest.Groups = [first, spoofed];
                },
                "does not belong",
                "spoofed-container");
        }

        /// <summary>
        /// Verifies that group and resource path identity collision fails segment safety.
        /// </summary>
        [Test]
        public Task GroupAndResourcePathIdentityCollisionFailsSegmentSafety()
        {
            return AssertInvalidManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.GroupDto first = manifest.Groups![0];
                    FileWotRegistryStore.GroupDto second = CloneGroup(first);
                    first.GroupId = "a";
                    first.Resources![0].GroupId = "a";
                    first.Resources[0].ResourceId = "b";
                    second.GroupId = "a/resources/b";
                    second.Resources = null;
                    manifest.Groups = [first, second];
                },
                "not segment-safe");
        }

        /// <summary>
        /// Verifies that cross-group resource path identity collision fails segment safety.
        /// </summary>
        [Test]
        public Task CrossGroupResourcePathIdentityCollisionFailsSegmentSafety()
        {
            return AssertInvalidManifestRejected(
                manifest =>
                {
                    FileWotRegistryStore.GroupDto first = manifest.Groups![0];
                    FileWotRegistryStore.GroupDto second = CloneGroup(first);
                    first.GroupId = "a";
                    first.Resources![0].GroupId = "a";
                    first.Resources[0].ResourceId = "b/resources/c";
                    second.GroupId = "a/resources/b";
                    second.Resources![0].GroupId = "a/resources/b";
                    second.Resources[0].ResourceId = "c";
                    manifest.Groups = [first, second];
                },
                "not segment-safe");
        }

        /// <summary>
        /// Verifies that public snapshot group ownership mismatch fails before disk mutation.
        /// </summary>
        [Test]
        public Task PublicSnapshotGroupOwnershipMismatchFailsBeforeDiskMutation()
        {
            return AssertMalformedSnapshotCommitRejected(
                snapshot =>
                {
                    WotResourceGroup group =
                        snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                    WotResource resource = group.Resources.Values.Single();
                    WotResource spoofed = CloneResource(
                        resource,
                        groupId: "spoofed-container");
                    WotResourceGroup malformed = group.WithResources(
                        group.Resources.SetItem(resource.ResourceId, spoofed),
                        group.Epoch);
                    return snapshot.WithGroup(malformed, snapshot.Generation);
                },
                "does not belong",
                WotRegistryGroups.ThingDescriptions);
        }

        /// <summary>
        /// Verifies that duplicate version identifiers in a public snapshot fail before any disk mutation.
        /// </summary>
        [Test]
        public Task PublicSnapshotDuplicateVersionIdsFailBeforeDiskMutation()
        {
            return AssertMalformedSnapshotCommitRejected(
                snapshot =>
                {
                    WotResourceGroup group =
                        snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                    WotResource resource = group.Resources.Values.Single();
                    WotResourceVersion version = resource.Versions[0];
                    WotResource malformed = CloneResource(
                        resource,
                        versions: ImmutableArray.Create(version, version));
                    return snapshot.WithGroup(
                        group.WithResources(
                            group.Resources.SetItem(resource.ResourceId, malformed),
                            group.Epoch),
                        snapshot.Generation);
                },
                "duplicate",
                "version id");
        }

        /// <summary>
        /// A version whose recorded digest does not describe its content must be
        /// rejected before anything is written.
        /// </summary>
        /// <remarks>
        /// The digest is the store key, so a version claiming a digest that does
        /// not name its content is a version pointing at a document that was
        /// never stored, and that is how the store reports it. The property
        /// under test - rejected, and rejected before any file is created - is
        /// unchanged; only the diagnostic tracks content addressing.
        /// </remarks>
        [Test]
        public Task PublicSnapshotDigestMismatchFailsBeforeDiskMutation()
        {
            return AssertMalformedSnapshotCommitRejected(
                snapshot =>
                {
                    WotResourceGroup group =
                        snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                    WotResource resource = group.Resources.Values.Single();
                    WotResourceVersion version = resource.Versions[0];
                    var tampered = new WotResourceVersion(
                        version.VersionId,
                        ByteString.From(new byte[32]),
                        version.ContentLength,
                        version.ContentType,
                        version.Format,
                        version.CreatedAt,
                        version.ModifiedAt);
                    WotResource malformed = CloneResource(
                        resource,
                        versions: ImmutableArray.Create(tampered));
                    return snapshot.WithGroup(
                        group.WithResources(
                            group.Resources.SetItem(resource.ResourceId, malformed),
                            group.Epoch),
                        snapshot.Generation);
                },
                "is missing");
        }

        /// <summary>
        /// Verifies that public snapshot unsafe group identity fails before disk mutation.
        /// </summary>
        [Test]
        public Task PublicSnapshotUnsafeGroupIdentityFailsBeforeDiskMutation()
        {
            return AssertMalformedSnapshotCommitRejected(
                snapshot =>
                {
                    WotResourceGroup group =
                        snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                    WotResource resource = group.Resources.Values.Single();
                    const string collidingGroupId = "a/resources/b";
                    WotResource moved = CloneResource(
                        resource,
                        groupId: collidingGroupId);
                    var malformedGroup = new WotResourceGroup(
                        collidingGroupId,
                        group.Kind,
                        ImmutableDictionary<string, WotResource>.Empty.Add(
                            moved.ResourceId,
                            moved),
                        epoch: group.Epoch);
                    return new WotRegistrySnapshot(
                        snapshot.Generation,
                        ImmutableDictionary<string, WotResourceGroup>.Empty.Add(
                            collidingGroupId,
                            malformedGroup),
                        snapshot.Labels);
                },
                "group id",
                "not segment-safe");
        }

        /// <summary>
        /// Verifies that public snapshot unsafe resource ID fails before disk mutation.
        /// </summary>
        [Test]
        public Task PublicSnapshotUnsafeResourceIdFailsBeforeDiskMutation()
        {
            return AssertMalformedSnapshotCommitRejected(
                snapshot =>
                {
                    WotResourceGroup group =
                        snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                    WotResource resource = group.Resources.Values.Single();
                    WotResource malformed = CloneResource(
                        resource,
                        resourceId: "b/resources/c");
                    return snapshot.WithGroup(
                        group.WithResources(
                            ImmutableDictionary<string, WotResource>.Empty.Add(
                                malformed.ResourceId,
                                malformed),
                            group.Epoch),
                        snapshot.Generation);
                },
                "resource id",
                "not segment-safe");
        }

        /// <summary>
        /// Verifies that public snapshot unsafe version ID fails before disk mutation.
        /// </summary>
        [Test]
        public Task PublicSnapshotUnsafeVersionIdFailsBeforeDiskMutation()
        {
            return AssertMalformedSnapshotCommitRejected(
                snapshot =>
                {
                    WotResourceGroup group =
                        snapshot.FindGroup(WotRegistryGroups.ThingDescriptions)!;
                    WotResource resource = group.Resources.Values.Single();
                    WotResourceVersion version = resource.Versions[0];
                    var unsafeVersion = new WotResourceVersion(
                        "version/path",
                        version.Digest,
                        version.ContentLength,
                        version.ContentType,
                        version.Format,
                        version.CreatedAt,
                        version.ModifiedAt);
                    WotResource malformed = CloneResource(
                        resource,
                        versions: ImmutableArray.Create(unsafeVersion));
                    return snapshot.WithGroup(
                        group.WithResources(
                            group.Resources.SetItem(resource.ResourceId, malformed),
                            group.Epoch),
                        snapshot.Generation);
                },
                "version id",
                "not segment-safe");
        }

        /// <summary>
        /// Verifies that concurrent stores serialize and reject stale commit without blob deletion.
        /// </summary>
        [Test]
        public async Task ConcurrentStoresSerializeAndRejectStaleCommitWithoutBlobDeletion()
        {
            WotRegistryMutationResult baseline =
                await PersistResourceAsync("base", "urn:base").ConfigureAwait(false);
            // A durable commit flushes several files and directories; on a loaded CI
            // runner a single commit has taken more than 10 s. The test proves an
            // ordering, not a latency, so it waits for the first commit to reach its
            // blob sync point (or to fail) and bounds that wait only as a hang guard.
            var firstEnteredSync = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseFirst = new ManualResetEventSlim();
            var firstStore = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (phase == FileWotRegistryStore.DirectorySyncPhase.BlobsBeforeManifest)
                    {
                        firstEnteredSync.TrySetResult(true);
                        if (!releaseFirst.Wait(s_concurrentCommitHangGuard))
                        {
                            throw new TimeoutException("Timed out waiting to release commit.");
                        }
                    }
                });
            var secondStore = new FileWotRegistryStore(m_root);
            using var firstService = new WotRegistryService(firstStore);
            using var secondService = new WotRegistryService(secondStore);
            await firstService.InitializeAsync().ConfigureAwait(false);
            await secondService.InitializeAsync().ConfigureAwait(false);

            Task<WotRegistryMutationResult> firstCommit = Task.Run(
                async () => await firstService.UpsertResourceAsync(
                    TdRequest("a", "urn:a")).ConfigureAwait(false));
            Task<WotRegistryMutationResult> staleCommit;
            try
            {
                Task reached = await Task.WhenAny(
                    firstEnteredSync.Task,
                    firstCommit,
                    Task.Delay(s_concurrentCommitHangGuard)).ConfigureAwait(false);
                if (reached == firstCommit)
                {
                    // Surfaces the first commit's own failure instead of a bare timeout.
                    await firstCommit.ConfigureAwait(false);
                }
                Assert.That(
                    reached,
                    Is.SameAs(firstEnteredSync.Task),
                    "The first commit did not reach its blob directory sync point.");

                staleCommit = Task.Run(
                    async () => await secondService.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));
                await Task.Delay(150).ConfigureAwait(false);
                Assert.That(staleCommit.IsCompleted, Is.False);
            }
            finally
            {
                // Never leave the first commit parked in its sync hook.
                releaseFirst.Set();
            }

            WotRegistryMutationResult committed = await firstCommit.ConfigureAwait(false);
            InvalidOperationException staleError =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await staleCommit);

            Assert.That(staleError.Message, Does.Contain("changed after this store loaded"));
            Assert.That(File.Exists(BlobPath(baseline)), Is.True);
            Assert.That(File.Exists(BlobPath(committed)), Is.True);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(2));
            WotRegistrySnapshot reloaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "a"),
                Is.Not.Null);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Null);
        }

        /// <summary>
        /// Verifies that stale absent store rejects recovery artifact ABA without mutation.
        /// </summary>
        [Test]
        public async Task StaleAbsentStoreRejectsRecoveryArtifactAbaWithoutMutation()
        {
            var staleStore = new FileWotRegistryStore(m_root);
            using var staleService = new WotRegistryService(staleStore);
            await staleService.InitializeAsync().ConfigureAwait(false);

            string? replaceBackupPath = null;
            var writerStore = new FileWotRegistryStore(
                m_root,
                directorySyncFailureInjector: null,
                (source, destination, backup) =>
                {
                    replaceBackupPath = backup;
                    File.Move(destination, backup);
                    throw new IOException(
                        "Injected replacement failure after moving destination to backup.");
                });
            using var writerService = new WotRegistryService(writerStore);
            await writerService.InitializeAsync().ConfigureAwait(false);
            await writerService.UpsertResourceAsync(TdRequest("a", "urn:a")).ConfigureAwait(false);
            byte[] committedPrimary = File.ReadAllBytes(ManifestPath);

            await Assert.ThrowsAsync<WotRegistryCommitIndeterminateException>(
                async () => await writerService.UpsertResourceAsync(
                    TdRequest("b", "urn:b")).ConfigureAwait(false));
            Assert.That(File.Exists(ManifestPath), Is.False);
            Assert.That(replaceBackupPath, Is.Not.Null);
            Assert.That(
                File.ReadAllBytes(replaceBackupPath!),
                Is.EqualTo(committedPrimary));
            Assert.That(ManifestContainsResource(replaceBackupPath!, "a"), Is.True);
            Assert.That(TemporaryManifestPaths, Has.Length.EqualTo(1));
            Dictionary<string, byte[]> indeterminateFiles = CaptureDataFiles();

            WotRegistryCommitIndeterminateException staleError =
                await Assert.ThrowsAsync<WotRegistryCommitIndeterminateException>(
                    async () => await staleService.UpsertResourceAsync(
                        TdRequest("c", "urn:c")).ConfigureAwait(false));

            Assert.That(
                staleError.PersistenceFailure.Message,
                Does.Contain("commit was not attempted"));
            Assert.That(
                staleError.ValidationFailure.Message,
                Does.Contain("recovery artifacts"));
            Assert.That(staleService.Current, Is.SameAs(WotRegistrySnapshot.Empty));
            AssertDataFilesEqual(indeterminateFiles);

            InvalidOperationException blocked =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await staleService.UpsertResourceAsync(
                        TdRequest("d", "urn:d")).ConfigureAwait(false));
            Assert.That(blocked.Message, Does.Contain("InitializeAsync"));
            await Assert.ThrowsAsync<InvalidDataException>(
                async () => await staleStore.LoadAsync());
            AssertDataFilesEqual(indeterminateFiles);
        }

        /// <summary>
        /// Verifies that same store rejects second snapshot with already committed generation.
        /// </summary>
        [Test]
        public async Task SameStoreRejectsSecondSnapshotWithAlreadyCommittedGeneration()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            var store = new FileWotRegistryStore(m_root);
            WotRegistrySnapshot loaded = await store.LoadAsync().ConfigureAwait(false);
            long nextGeneration = loaded.Generation + 1;
            var first = new WotRegistrySnapshot(
                nextGeneration, loaded.Groups, loaded.Labels);
            var stale = new WotRegistrySnapshot(
                nextGeneration, WotRegistrySnapshot.Empty.Groups, loaded.Labels);

            await store.CommitAsync(first).ConfigureAwait(false);
            byte[] committedManifest = File.ReadAllBytes(ManifestPath);
            InvalidOperationException error =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await store.CommitAsync(stale));
            Assert.That(error.Message, Does.Contain("strictly greater"));
            Assert.That(File.ReadAllBytes(ManifestPath), Is.EqualTo(committedManifest));
            WotRegistrySnapshot reloaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "a"),
                Is.Not.Null);
        }

        /// <summary>
        /// Verifies that same generation manifest rewrite rejects stale commit.
        /// </summary>
        [Test]
        public async Task SameGenerationManifestRewriteRejectsStaleCommit()
        {
            WotRegistryMutationResult baseline =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            var store = new FileWotRegistryStore(m_root);
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);
            File.AppendAllText(ManifestPath, Environment.NewLine);
            byte[] rewrittenManifest = File.ReadAllBytes(ManifestPath);

            InvalidOperationException error =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.Message, Does.Contain("manifest SHA-256"));
            Assert.That(File.ReadAllBytes(ManifestPath), Is.EqualTo(rewrittenManifest));
            Assert.That(File.Exists(BlobPath(baseline)), Is.True);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(1));
        }

        /// <summary>
        /// Verifies that exclusive open storage lock retries contention until cancellation.
        /// </summary>
        [Test]
        public async Task ExclusiveOpenStorageLockRetriesContentionUntilCancellation()
        {
            string lockPath = Path.Combine(m_root, ".wot-registry.lock");
            using var externalLock = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            using var cancellation = new CancellationTokenSource(
                TimeSpan.FromMilliseconds(250));

            await Assert.CatchAsync<OperationCanceledException>(
                async () => await new FileWotRegistryStore(m_root)
                    .LoadAsync(cancellation.Token)
                    .ConfigureAwait(false));
        }

        /// <summary>
        /// Verifies that multi level directory creation syncs every modified parent in order.
        /// </summary>
        [Test]
        public async Task MultiLevelDirectoryCreationSyncsEveryModifiedParentInOrder()
        {
            string nestedRoot = Path.Combine(m_root, "one", "two", "registry");
            var phases = new List<FileWotRegistryStore.DirectorySyncPhase>();
            var store = new FileWotRegistryStore(nestedRoot, phases.Add);
            using var service = new WotRegistryService(store);

            await service.InitializeAsync().ConfigureAwait(false);
            await service.UpsertResourceAsync(TdRequest("a", "urn:a")).ConfigureAwait(false);

            Assert.That(
                phases,
                Is.EqualTo(
                [
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.RootComponentParent,
                    FileWotRegistryStore.DirectorySyncPhase.BlobsBeforeManifest,
                    FileWotRegistryStore.DirectorySyncPhase.RootBeforeManifest,
                    FileWotRegistryStore.DirectorySyncPhase.RootAfterManifestStaging,
                    FileWotRegistryStore.DirectorySyncPhase.RootAfterManifest
                ]));
        }

        /// <summary>
        /// Verifies that multi level partial root sync failure resyncs every component on retry.
        /// </summary>
        [Test]
        public async Task MultiLevelPartialRootSyncFailureResyncsEveryComponentOnRetry()
        {
            string first = Path.Combine(m_root, "one");
            string second = Path.Combine(first, "two");
            string nestedRoot = Path.Combine(second, "registry");
            bool injectFailure = true;
            int syncAttempts = 0;
            var store = new FileWotRegistryStore(
                nestedRoot,
                phase =>
                {
                    if (phase ==
                        FileWotRegistryStore.DirectorySyncPhase.RootComponentParent)
                    {
                        syncAttempts++;
                        if (injectFailure && syncAttempts == 3)
                        {
                            throw new IOException(
                                "Injected root parent directory sync failure.");
                        }
                    }
                });

            await Assert.ThrowsAsync<IOException>(
                async () => await store.LoadAsync());
            Assert.That(Directory.Exists(first), Is.True);
            Assert.That(Directory.Exists(second), Is.True);
            Assert.That(Directory.Exists(nestedRoot), Is.False);
            Assert.That(
                File.Exists(Path.Combine(nestedRoot, ".wot-registry.lock")),
                Is.False);

            injectFailure = false;
            WotRegistrySnapshot loaded = await store.LoadAsync().ConfigureAwait(false);

            Assert.That(loaded, Is.SameAs(WotRegistrySnapshot.Empty));
            Assert.That(syncAttempts, Is.EqualTo(7));
            Assert.That(
                File.Exists(Path.Combine(nestedRoot, ".wot-registry.lock")),
                Is.True);
        }

        /// <summary>
        /// Verifies that pristine cancellation before manifest rolls back and retry succeeds.
        /// </summary>
        [Test]
        public async Task PristineCancellationBeforeManifestRollsBackAndRetrySucceeds()
        {
            bool injectFailure = true;
            using var cancellation = new CancellationTokenSource();
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (injectFailure &&
                        phase == FileWotRegistryStore.DirectorySyncPhase.BlobsBeforeManifest)
                    {
                        injectFailure = false;
                        cancellation.Cancel();
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);

            OperationCanceledException error =
                await Assert.ThrowsAsync<OperationCanceledException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("a", "urn:a"),
                        cancellation.Token).ConfigureAwait(false));

            Assert.That(error.CancellationToken, Is.EqualTo(cancellation.Token));
            Assert.That(File.Exists(ManifestPath), Is.False);
            Assert.That(Directory.Exists(BlobsPath), Is.False);
            Assert.That(TemporaryManifestPaths, Is.Empty);
            Assert.That(RollbackMarkerPaths, Is.Empty);

            WotRegistryMutationResult retry = await service.UpsertResourceAsync(
                TdRequest("a", "urn:a")).ConfigureAwait(false);

            Assert.That(retry.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(File.Exists(ManifestPath), Is.True);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(1));
        }

        /// <summary>
        /// Verifies that pristine manifest staging failure rolls back and retry succeeds.
        /// </summary>
        [Test]
        public async Task PristineManifestStagingFailureRollsBackAndRetrySucceeds()
        {
            bool injectFailure = true;
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (injectFailure &&
                        phase ==
                        FileWotRegistryStore.DirectorySyncPhase.RootAfterManifestStaging)
                    {
                        injectFailure = false;
                        throw new IOException(
                            "Injected manifest staging directory sync failure.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);

            IOException error = await Assert.ThrowsAsync<IOException>(
                async () => await service.UpsertResourceAsync(
                    TdRequest("a", "urn:a")).ConfigureAwait(false));

            Assert.That(error.Message, Does.Contain("manifest staging"));
            Assert.That(File.Exists(ManifestPath), Is.False);
            Assert.That(Directory.Exists(BlobsPath), Is.False);
            Assert.That(TemporaryManifestPaths, Is.Empty);
            Assert.That(RollbackMarkerPaths, Is.Empty);

            WotRegistryMutationResult retry = await service.UpsertResourceAsync(
                TdRequest("a", "urn:a")).ConfigureAwait(false);

            Assert.That(retry.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(File.Exists(ManifestPath), Is.True);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(1));
        }

        /// <summary>
        /// Verifies that ambiguous pristine artifacts remain fail closed.
        /// </summary>
        [Test]
        public async Task AmbiguousPristineArtifactsRemainFailClosed()
        {
            string unknownArtifact = Path.Combine(BlobsPath, "unknown.bin");
            bool injectFailure = true;
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (injectFailure &&
                        phase == FileWotRegistryStore.DirectorySyncPhase.RootBeforeManifest)
                    {
                        injectFailure = false;
                        File.WriteAllText(unknownArtifact, "ambiguous external artifact");
                        throw new IOException(
                            "Injected pre-switch failure with an ambiguous artifact.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);

            WotRegistryCommitIndeterminateException error =
                await Assert.ThrowsAsync<WotRegistryCommitIndeterminateException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("a", "urn:a")).ConfigureAwait(false));
            Dictionary<string, byte[]> retained = CaptureDataFiles();

            Assert.That(error.PersistenceFailure.Message, Does.Contain("ambiguous artifact"));
            Assert.That(error.ValidationFailure.Message, Does.Contain("rollback"));
            Assert.That(error.ValidationFailure.Message, Does.Contain("Unknown"));
            Assert.That(File.Exists(unknownArtifact), Is.True);
            Assert.That(File.Exists(ManifestPath), Is.False);
            Assert.That(Directory.GetFiles(BlobsPath), Has.Length.EqualTo(2));
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.UpsertResourceAsync(
                    TdRequest("b", "urn:b")));
            await Assert.ThrowsAsync<InvalidDataException>(
                async () => await new FileWotRegistryStore(m_root).LoadAsync());
            AssertDataFilesEqual(retained);
        }

        /// <summary>
        /// Verifies that failed pristine rollback retains marker and fails closed.
        /// </summary>
        [Test]
        public async Task FailedPristineRollbackRetainsMarkerAndFailsClosed()
        {
            bool injectCommitFailure = true;
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (injectCommitFailure &&
                        phase == FileWotRegistryStore.DirectorySyncPhase.RootBeforeManifest)
                    {
                        injectCommitFailure = false;
                        throw new IOException("Injected pre-switch failure.");
                    }
                    if (phase ==
                        FileWotRegistryStore.DirectorySyncPhase.BlobsAfterPristineRollback)
                    {
                        throw new IOException("Injected rollback directory sync failure.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);

            WotRegistryCommitIndeterminateException error =
                await Assert.ThrowsAsync<WotRegistryCommitIndeterminateException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("a", "urn:a")).ConfigureAwait(false));
            Dictionary<string, byte[]> retained = CaptureDataFiles();

            Assert.That(error.PersistenceFailure.Message, Does.Contain("pre-switch"));
            Assert.That(error.ValidationFailure.Message, Does.Contain("rollback"));
            Assert.That(RollbackMarkerPaths, Has.Length.EqualTo(1));
            Assert.That(Directory.Exists(BlobsPath), Is.True);
            Assert.That(Directory.GetFileSystemEntries(BlobsPath), Is.Empty);
            Assert.That(File.Exists(ManifestPath), Is.False);
            await Assert.ThrowsAsync<InvalidDataException>(
                async () => await new FileWotRegistryStore(m_root).LoadAsync());
            AssertDataFilesEqual(retained);
        }

        /// <summary>
        /// Verifies that a blob-directory synchronization failure leaves the primary registry generation readable.
        /// </summary>
        [Test]
        public Task BlobDirectorySyncFailureLeavesPrimaryGenerationReadable()
        {
            return AssertPreManifestDirectorySyncFailure(
                FileWotRegistryStore.DirectorySyncPhase.BlobsBeforeManifest);
        }

        /// <summary>
        /// Verifies that root-directory synchronization failure before manifest publication leaves the primary
        /// generation readable.
        /// </summary>
        [Test]
        public Task RootBeforeManifestSyncFailureLeavesPrimaryGenerationReadable()
        {
            return AssertPreManifestDirectorySyncFailure(
                FileWotRegistryStore.DirectorySyncPhase.RootBeforeManifest);
        }

        private async Task AssertPreManifestDirectorySyncFailure(
            FileWotRegistryStore.DirectorySyncPhase phaseToFail)
        {
            WotRegistryMutationResult baseline =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] primary = File.ReadAllBytes(ManifestPath);
            byte[] backup = File.ReadAllBytes(BackupPath);
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (phase == phaseToFail)
                    {
                        throw new IOException(
                            $"Injected {phaseToFail} directory sync failure.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);
            long previousGeneration = service.Current.Generation;

            IOException error = await Assert.ThrowsAsync<IOException>(
                async () => await service.UpsertResourceAsync(
                    TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.Message, Does.Contain("Injected"));
            Assert.That(
                error,
                Is.Not.InstanceOf<WotRegistryCommitDurabilityUncertainException>());
            Assert.That(service.Current.Generation, Is.EqualTo(previousGeneration));
            Assert.That(
                service.Current.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Null);
            Assert.That(File.ReadAllBytes(ManifestPath), Is.EqualTo(primary));
            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(backup));
            Assert.That(File.Exists(BlobPath(baseline)), Is.True);
            WotRegistrySnapshot reloaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "a"),
                Is.Not.Null);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Null);
        }

        /// <summary>
        /// Verifies that replace failure before moves is not committed and preserves staged manifest.
        /// </summary>
        [Test]
        public async Task ReplaceFailureBeforeMovesIsNotCommittedAndPreservesStagedManifest()
        {
            WotRegistryMutationResult baseline =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] primary = File.ReadAllBytes(ManifestPath);
            byte[] operatorBackup = File.ReadAllBytes(BackupPath);
            bool injectFailure = true;
            string? replaceBackupPath = null;
            var store = new FileWotRegistryStore(
                m_root,
                directorySyncFailureInjector: null,
                (source, destination, backup) =>
                {
                    replaceBackupPath = backup;
                    if (injectFailure)
                    {
                        injectFailure = false;
                        throw new IOException("Injected replacement failure before any move.");
                    }
                    File.Replace(source, destination, backup);
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);
            WotRegistrySnapshot before = service.Current;

            WotRegistryCommitNotCommittedException error =
                await Assert.ThrowsAsync<WotRegistryCommitNotCommittedException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.PersistenceFailure.Message, Does.Contain("before any move"));
            Assert.That(service.Current, Is.SameAs(before));
            Assert.That(File.ReadAllBytes(ManifestPath), Is.EqualTo(primary));
            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(operatorBackup));
            Assert.That(error.RecoveryArtifactPath, Is.Not.Null);
            Assert.That(File.Exists(error.RecoveryArtifactPath), Is.True);
            Assert.That(ManifestContainsResource(error.RecoveryArtifactPath!, "b"), Is.True);
            Assert.That(replaceBackupPath, Is.Not.Null);
            Assert.That(File.Exists(replaceBackupPath), Is.False);
            Assert.That(ReplaceBackupPaths, Is.Empty);
            Assert.That(File.Exists(BlobPath(baseline)), Is.True);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(2));

            WotRegistryMutationResult retry = await service.UpsertResourceAsync(
                TdRequest("b", "urn:b")).ConfigureAwait(false);

            Assert.That(retry.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(File.Exists(error.RecoveryArtifactPath), Is.True);
            Assert.That(
                service.Current.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Not.Null);
        }

        /// <summary>
        /// Verifies that replace reports failure after successful move as committed uncertain.
        /// </summary>
        [Test]
        public async Task ReplaceReportsFailureAfterSuccessfulMoveAsCommittedUncertain()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] primary = File.ReadAllBytes(ManifestPath);
            byte[] operatorBackup = File.ReadAllBytes(BackupPath);
            bool injectFailure = true;
            string? replaceBackupPath = null;
            var store = new FileWotRegistryStore(
                m_root,
                directorySyncFailureInjector: null,
                (source, destination, backup) =>
                {
                    replaceBackupPath = backup;
                    File.Replace(source, destination, backup);
                    if (injectFailure)
                    {
                        injectFailure = false;
                        throw new IOException(
                            "Injected replacement failure after destination move.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);

            WotRegistryCommitDurabilityUncertainException error =
                await Assert.ThrowsAsync<WotRegistryCommitDurabilityUncertainException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.PersistenceFailure.Message, Does.Contain("destination move"));
            Assert.That(service.Current, Is.SameAs(error.CommittedSnapshot));
            Assert.That(ManifestContainsResource(ManifestPath, "b"), Is.True);
            Assert.That(replaceBackupPath, Is.Not.Null);
            Assert.That(File.ReadAllBytes(replaceBackupPath!), Is.EqualTo(primary));
            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(operatorBackup));
            Assert.That(TemporaryManifestPaths, Is.Empty);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(2));

            WotRegistryMutationResult next = await service.UpsertResourceAsync(
                TdRequest("c", "urn:c")).ConfigureAwait(false);
            Assert.That(next.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
        }

        /// <summary>
        /// Verifies that destination moved to backup failure is indeterminate without data loss.
        /// </summary>
        [Test]
        public async Task DestinationMovedToBackupFailureIsIndeterminateWithoutDataLoss()
        {
            WotRegistryMutationResult baseline =
                await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] primary = File.ReadAllBytes(ManifestPath);
            byte[] operatorBackup = File.ReadAllBytes(BackupPath);
            bool injectFailure = true;
            string? replaceBackupPath = null;
            var store = new FileWotRegistryStore(
                m_root,
                directorySyncFailureInjector: null,
                (source, destination, backup) =>
                {
                    replaceBackupPath = backup;
                    if (injectFailure)
                    {
                        injectFailure = false;
                        File.Move(destination, backup);
                        throw new IOException(
                            "Injected replacement failure after moving destination to backup.");
                    }
                    File.Replace(source, destination, backup);
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);
            WotRegistrySnapshot before = service.Current;

            WotRegistryCommitIndeterminateException error =
                await Assert.ThrowsAsync<WotRegistryCommitIndeterminateException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.PersistenceFailure.Message, Does.Contain("moving destination"));
            Assert.That(error.ValidationFailure.Message, Does.Contain("primary manifest"));
            Assert.That(error.ValidationFailure.Message, Does.Contain("staged manifest"));
            Assert.That(error.ValidationFailure.Message, Does.Contain("replace backup manifest"));
            Assert.That(service.Current, Is.SameAs(before));
            Assert.That(File.Exists(ManifestPath), Is.False);
            Assert.That(replaceBackupPath, Is.Not.Null);
            Assert.That(File.ReadAllBytes(replaceBackupPath!), Is.EqualTo(primary));
            Assert.That(File.ReadAllBytes(BackupPath), Is.EqualTo(operatorBackup));
            Assert.That(TemporaryManifestPaths, Has.Length.EqualTo(1));
            Assert.That(ManifestContainsResource(TemporaryManifestPaths[0], "b"), Is.True);
            Assert.That(File.Exists(BlobPath(baseline)), Is.True);
            Assert.That(Directory.GetFiles(BlobsPath, "*.bin"), Has.Length.EqualTo(2));
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.UpsertResourceAsync(
                    TdRequest("c", "urn:c")).ConfigureAwait(false));

            using (var restarted = new WotRegistryService(
                new FileWotRegistryStore(m_root)))
            {
                InvalidDataException restartError =
                    await Assert.ThrowsAsync<InvalidDataException>(
                        async () => await restarted.InitializeAsync());
                Assert.That(restartError.Message, Does.Contain("recovery artifacts"));
                InvalidOperationException restartBlocked =
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        async () => await restarted.UpsertResourceAsync(
                            TdRequest("c", "urn:c")).ConfigureAwait(false));
                Assert.That(restartBlocked.Message, Does.Contain("InitializeAsync"));
            }

            File.Move(replaceBackupPath!, ManifestPath);
            await service.InitializeAsync().ConfigureAwait(false);
            WotRegistryMutationResult recovered = await service.UpsertResourceAsync(
                TdRequest("c", "urn:c")).ConfigureAwait(false);
            Assert.That(recovered.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(
                service.Current.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Null);
        }

        /// <summary>
        /// Verifies that final root sync failure publishes validated committed snapshot.
        /// </summary>
        [Test]
        public async Task FinalRootSyncFailurePublishesValidatedCommittedSnapshot()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            bool injectFailure = true;
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (injectFailure &&
                        phase == FileWotRegistryStore.DirectorySyncPhase.RootAfterManifest)
                    {
                        injectFailure = false;
                        throw new IOException("Injected root directory sync failure.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);

            WotRegistryCommitDurabilityUncertainException error =
                await Assert.ThrowsAsync<WotRegistryCommitDurabilityUncertainException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.PersistenceFailure.Message, Does.Contain("Injected"));
            Assert.That(service.Current, Is.SameAs(error.CommittedSnapshot));
            Assert.That(service.Current.Generation, Is.EqualTo(error.CommittedGeneration));
            Assert.That(
                service.Current.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Not.Null);

            WotRegistryMutationResult next = await service.UpsertResourceAsync(
                TdRequest("c", "urn:c")).ConfigureAwait(false);
            Assert.That(next.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            WotRegistrySnapshot reloaded =
                await new FileWotRegistryStore(m_root).LoadAsync().ConfigureAwait(false);
            Assert.That(reloaded.Generation, Is.EqualTo(service.Current.Generation));
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Not.Null);
            Assert.That(
                reloaded.FindResource(WotRegistryGroups.ThingDescriptions, "c"),
                Is.Not.Null);
        }

        /// <summary>
        /// Verifies that unvalidated post switch failure blocks mutation until reload.
        /// </summary>
        [Test]
        public async Task UnvalidatedPostSwitchFailureBlocksMutationUntilReload()
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            byte[] recoveryManifest = File.ReadAllBytes(BackupPath);
            bool injectFailure = true;
            var store = new FileWotRegistryStore(
                m_root,
                phase =>
                {
                    if (injectFailure &&
                        phase == FileWotRegistryStore.DirectorySyncPhase.RootAfterManifest)
                    {
                        File.WriteAllText(ManifestPath, "{ corrupt");
                        throw new IOException("Injected root directory sync failure.");
                    }
                });
            using var service = new WotRegistryService(store);
            await service.InitializeAsync().ConfigureAwait(false);
            WotRegistrySnapshot before = service.Current;

            WotRegistryCommitIndeterminateException error =
                await Assert.ThrowsAsync<WotRegistryCommitIndeterminateException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("b", "urn:b")).ConfigureAwait(false));

            Assert.That(error.IntendedGeneration, Is.EqualTo(before.Generation + 1));
            Assert.That(service.Current, Is.SameAs(before));
            InvalidOperationException blocked =
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await service.UpsertResourceAsync(
                        TdRequest("c", "urn:c")).ConfigureAwait(false));
            Assert.That(blocked.Message, Does.Contain("InitializeAsync"));

            injectFailure = false;
            File.WriteAllBytes(ManifestPath, recoveryManifest);
            await service.InitializeAsync().ConfigureAwait(false);
            WotRegistryMutationResult recovered = await service.UpsertResourceAsync(
                TdRequest("c", "urn:c")).ConfigureAwait(false);

            Assert.That(recovered.Outcome, Is.EqualTo(WoTOutcomeEnum.Success));
            Assert.That(
                service.Current.FindResource(WotRegistryGroups.ThingDescriptions, "b"),
                Is.Null);
            Assert.That(
                service.Current.FindResource(WotRegistryGroups.ThingDescriptions, "c"),
                Is.Not.Null);
        }

        private async Task<WotRegistryMutationResult> PersistResourceAsync(
            string resourceId,
            string thingId)
        {
            using var service = new WotRegistryService(
                new FileWotRegistryStore(m_root));
            await service.InitializeAsync().ConfigureAwait(false);
            return await service.UpsertResourceAsync(
                TdRequest(resourceId, thingId)).ConfigureAwait(false);
        }

        private async Task AssertDuplicateManifestRejected(
            Action<FileWotRegistryStore.ManifestDto> duplicate,
            string logicalId)
        {
            await AssertInvalidManifestRejected(
                duplicate,
                "duplicate",
                logicalId).ConfigureAwait(false);
        }

        private async Task AssertInvalidManifestRejected(
            Action<FileWotRegistryStore.ManifestDto> invalidate,
            params string[] diagnostics)
        {
            await PersistResourceAsync("a", "urn:a").ConfigureAwait(false);
            CreateBackup();
            FileWotRegistryStore.ManifestDto manifest = JsonSerializer.Deserialize(
                    File.ReadAllBytes(ManifestPath),
                    WotRegistryStoreJson.Default.ManifestDto) ??
                throw new InvalidDataException("The test manifest was null.");
            invalidate(manifest);
            File.WriteAllBytes(
                ManifestPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    manifest, WotRegistryStoreJson.Default.ManifestDto));
            Dictionary<string, byte[]> expected = CaptureDataFiles();
            var store = new FileWotRegistryStore(m_root);

            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.LoadAsync());
            foreach (string diagnostic in diagnostics)
            {
                Assert.That(error.Message, Does.Contain(diagnostic));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.CommitAsync(WotRegistrySnapshot.Empty));
            AssertDataFilesEqual(expected);
        }

        private async Task AssertMalformedSnapshotCommitRejected(
            Func<WotRegistrySnapshot, WotRegistrySnapshot> invalidate,
            params string[] diagnostics)
        {
            WotRegistrySnapshot valid = await CreateInMemorySnapshotAsync().ConfigureAwait(false);
            WotRegistrySnapshot malformed = invalidate(valid);
            Assert.That(Directory.GetFileSystemEntries(m_root), Is.Empty);
            var store = new FileWotRegistryStore(m_root);

            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
                async () => await store.CommitAsync(malformed));

            foreach (string diagnostic in diagnostics)
            {
                Assert.That(error.Message, Does.Contain(diagnostic));
            }
            Assert.That(
                Directory.GetFileSystemEntries(m_root),
                Is.Empty,
                "Malformed snapshots must fail before creating lock, blobs, or manifests.");
        }

        private static async Task<WotRegistrySnapshot> CreateInMemorySnapshotAsync()
        {
            using var service = new WotRegistryService(new InMemoryWotRegistryStore());
            await service.InitializeAsync().ConfigureAwait(false);
            await service.UpsertResourceAsync(TdRequest("a", "urn:a")).ConfigureAwait(false);
            return service.Current;
        }

        private static WotResource CloneResource(
            WotResource resource,
            string? groupId = null,
            string? resourceId = null,
            ImmutableArray<WotResourceVersion>? versions = null)
        {
            return new WotResource(
                groupId ?? resource.GroupId,
                resourceId ?? resource.ResourceId,
                resource.Kind,
                versions ?? resource.Versions,
                resource.DefaultVersionId,
                resource.DesiredVersionId,
                resource.ActiveVersionId,
                resource.Enabled,
                resource.LoadState,
                resource.Validation,
                resource.Diagnostics,
                resource.Epoch,
                resource.RefreshGeneration,
                resource.LastRefreshTime,
                resource.MaterializedNodeCount,
                resource.RootNodeId,
                resource.Name,
                resource.Description,
                resource.ThingId,
                resource.Title,
                resource.Labels);
        }

        private static FileWotRegistryStore.GroupDto CloneGroup(
            FileWotRegistryStore.GroupDto group)
        {
            return JsonSerializer.Deserialize(
                    JsonSerializer.SerializeToUtf8Bytes(
                        group,
                        WotRegistryStoreJson.Default.GroupDto),
                    WotRegistryStoreJson.Default.GroupDto) ??
                throw new InvalidDataException("The cloned test group was null.");
        }

        private static FileWotRegistryStore.VersionDto CloneVersion(
            FileWotRegistryStore.VersionDto version)
        {
            return JsonSerializer.Deserialize(
                    JsonSerializer.SerializeToUtf8Bytes(
                        version,
                        WotRegistryStoreJson.Default.VersionDto),
                    WotRegistryStoreJson.Default.VersionDto) ??
                throw new InvalidDataException("The cloned test Version was null.");
        }

        private void CreateBackup()
        {
            File.Copy(ManifestPath, BackupPath, overwrite: true);
        }

        /// <summary>
        /// Captures the durable data files of the registry root: the manifests
        /// and the committed blobs.
        /// </summary>
        /// <remarks>
        /// The lock file and the staging directory are excluded because neither
        /// is durable state. Staging holds bytes a writer made durable before
        /// asking for a commit, so a commit that fails closed necessarily leaves
        /// an entry there - that is the cost of writing content before the
        /// manifest that names it. Such an entry is inert: nothing can reference
        /// a document until a manifest names it, and only promoted entries are
        /// ever named. What must not change when a commit is refused is the
        /// committed data, which is what this captures.
        /// </remarks>
        private Dictionary<string, byte[]> CaptureDataFiles()
        {
            return Directory.GetFiles(m_root, "*", SearchOption.AllDirectories)
                .Where(path => !string.Equals(
                        Path.GetFileName(path),
                        ".wot-registry.lock",
                        StringComparison.Ordinal) &&
                    !IsUnderStaging(path))
                .ToDictionary(
                    RelativePath,
                    File.ReadAllBytes,
                    StringComparer.Ordinal);
        }

        private bool IsUnderStaging(string path)
        {
            return RelativePath(path).StartsWith(
                "staging" + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        private void AssertDataFilesEqual(Dictionary<string, byte[]> expected)
        {
            Dictionary<string, byte[]> actual = CaptureDataFiles();
            Assert.That(actual.Keys, Is.EquivalentTo(expected.Keys));
            foreach (KeyValuePair<string, byte[]> item in expected)
            {
                Assert.That(
                    actual[item.Key],
                    Is.EqualTo(item.Value),
                    $"File changed: {item.Key}");
            }
        }

        private string RelativePath(string path)
        {
            return path[m_root.Length..].TrimStart(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        }

        private string BlobPath(WotRegistryMutationResult result)
        {
            return Path.Combine(
                BlobsPath,
                result.Resource!.DefaultVersion!.DigestHex + ".bin");
        }

        private static bool ManifestContainsResource(string path, string resourceId)
        {
            FileWotRegistryStore.ManifestDto manifest = JsonSerializer.Deserialize(
                    File.ReadAllBytes(path),
                    WotRegistryStoreJson.Default.ManifestDto) ??
                throw new InvalidDataException("The test manifest was null.");
            return manifest.Groups?
                .SelectMany(group => group.Resources ?? [])
                .Any(resource => string.Equals(
                    resource.ResourceId,
                    resourceId,
                    StringComparison.Ordinal)) == true;
        }

        private string ManifestPath => Path.Combine(m_root, "manifest.json");

        private string BackupPath => Path.Combine(m_root, "manifest.json.bak");

        private string[] ReplaceBackupPaths =>
            Directory.GetFiles(m_root, "manifest.json.replace-backup-*");

        private string[] TemporaryManifestPaths =>
            Directory.GetFiles(m_root, "manifest.json.tmp-*");

        private string[] RollbackMarkerPaths =>
            Directory.GetFiles(m_root, "manifest.json.rollback-*");

        private string BlobsPath => Path.Combine(m_root, "blobs");

        private static byte[] WithSchemaVersion(byte[] manifest, int schemaVersion)
        {
            JsonObject json = JsonNode.Parse(manifest)!.AsObject();
            json["SchemaVersion"] = schemaVersion;
            return JsonSerializer.SerializeToUtf8Bytes(json);
        }

        private static JsonObject GetSingleVersion(JsonObject manifest)
        {
            return manifest["Groups"]!.AsArray()
                .SelectMany(group => group!["Resources"]!.AsArray())
                .Single()!["Versions"]![0]!.AsObject();
        }

        private static WoTValidationOutcomeDataType GetValidation(WotRegistrySnapshot snapshot)
        {
            return snapshot.FindResource(WotRegistryGroups.ThingDescriptions, "a")!.Versions[0].Validation!;
        }

        private static WotUpsertResourceRequest TdRequest(
            string resourceId,
            string thingId)
        {
            return new WotUpsertResourceRequest
            {
                GroupId = WotRegistryGroups.ThingDescriptions,
                ResourceId = resourceId,
                Kind = WoTDocumentKindEnum.ThingDescription,
                Content = ByteString.From(TestMaterialization.Td(thingId))
            };
        }

        private async Task<WotRegistrySnapshot> InstallAndReopenAsync(ByteString manifest)
        {
            string staged = ManifestPath + ".migrated";
            File.WriteAllBytes(staged, manifest.Span.ToArray());
            File.Replace(staged, ManifestPath, null);
            using var reopened = new FileWotRegistryStore(m_root);
            return await reopened.LoadAsync().ConfigureAwait(false);
        }

        private async Task<JsonObject> ReadLegacyManifestAsync(int schema)
        {
            JsonObject manifest = await ReadDependencyManifestAsync().ConfigureAwait(false);
            manifest["SchemaVersion"] = schema;
            foreach (JsonNode? group in manifest["Groups"]!.AsArray())
            {
                group!.AsObject().Remove("UsesCollectionQualifiedXid");
                foreach (JsonNode? resource in group["Resources"]!.AsArray())
                {
                    resource!.AsObject().Remove("UsesCollectionQualifiedXid");
                }
            }
            return manifest;
        }

        private async Task<JsonObject> ReadDependencyManifestAsync()
        {
            using var stream = new FileStream(
                ManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            JsonNode node = await JsonNode.ParseAsync(stream).ConfigureAwait(false) ??
                throw new InvalidDataException("The test dependency manifest is null.");
            return node.AsObject();
        }

        private async Task WriteDependencyManifestAsync(JsonObject manifest)
        {
            using var stream = new FileStream(
                ManifestPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await writer.WriteAsync(manifest.ToJsonString()).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
        }

        private async Task StoreDependencyObservationsAsync(bool differentGraph, bool differentOrigin = false)
        {
            using var store = new FileWotRegistryStore(m_root);
            using var registry = new WotRegistryService(store);
            await registry.InitializeAsync().ConfigureAwait(false);
            WotResource resource = (await registry.UpsertResourceAsync(TdRequest("graph", "urn:graph"))
                .ConfigureAwait(false)).Resource!;
            ByteString digest = WotContentDigest.Compute("graph-input"u8);
            string versionXid = WotRegistryXids.Resource(
                resource.GroupId, "pinned", resource.Kind) + "/versions/1";
            ExpandedNodeId versionNodeId = ExpandedNodeId.Parse("nsu=urn:registry;s=version");
            var committed = new WotDependencySnapshot(
                resource.DefaultVersionId!, 1, "committed", DateTime.UtcNow, true, digest,
                [new WotDependency(resource.Xid, "urn:dependency", resource.Xid, "tm:extends", true)],
                [new WotDependencyTargetPin(
                    0, new WotRegistryOrigin("urn:registry"), versionXid, "urn:dependency", versionNodeId, digest)]);
            var attempted = new WotDependencySnapshot(
                resource.DefaultVersionId!, 1, "attempted", DateTime.UtcNow, false, digest,
                [new WotDependency(
                    resource.Xid, differentGraph ? "urn:different" : "urn:dependency",
                    resource.Xid, "tm:extends", true)],
                [new WotDependencyTargetPin(
                    0, new WotRegistryOrigin(differentOrigin ? "urn:other-registry" : "urn:registry"),
                    versionXid, differentGraph ? "urn:different" : "urn:dependency", versionNodeId, digest)]);
            await registry.ApplyProjectionResultsAsync(
            [
                new WotResourceProjection(
                    resource.GroupId, resource.ResourceId, WoTLoadStateEnum.Active,
                    resource.DefaultVersionId, 1, 0, default, null, [], DateTime.UtcNow)
                {
                    DependencySnapshot = committed,
                    LastDependencyAttempt = attempted
                }
            ]).ConfigureAwait(false);
        }

        private static byte[] ThingDescriptionWithMetadata(
            string id,
            string title,
            string baseUri)
        {
            return Encoding.UTF8.GetBytes(
                "{\"@context\":\"https://www.w3.org/2022/wot/td/v1.1\"," +
                "\"@type\":\"uav:object\",\"id\":\"" +
                id +
                "\"," +
                "\"title\":\"" +
                title +
                "\",\"base\":\"" +
                baseUri +
                "\"}");
        }

        private static byte[] ThingModelWithMetadata(
            string id,
            string title,
            string modelVersion)
        {
            return Encoding.UTF8.GetBytes(
                "{\"@context\":\"https://www.w3.org/2022/wot/td/v1.1\"," +
                "\"@type\":\"tm:ThingModel\",\"id\":\"" +
                id +
                "\"," +
                "\"title\":\"" +
                title +
                "\",\"version\":{\"model\":\"" +
                modelVersion +
                "\"}}");
        }

        private sealed class CorruptingResourceStore : IXRegistryResourceStore
        {
            public int WriteCount { get; private set; }

            public bool FailOnWrite { get; set; }

            public ValueTask<ByteString> ReadAsync(
                string resourceKey,
                long offset,
                int count,
                CancellationToken ct = default)
            {
                if (!m_blobs.TryGetValue(resourceKey, out byte[]? content))
                {
                    return new ValueTask<ByteString>(default(ByteString));
                }
                if (offset >= content.Length)
                {
                    return new ValueTask<ByteString>(ByteString.From([]));
                }
                int take = (int)Math.Min(count, content.Length - offset);
                return new ValueTask<ByteString>(
                    ByteString.From(content.AsSpan((int)offset, take).ToArray()));
            }

            public ValueTask WriteAsync(
                string resourceKey,
                long offset,
                ByteString data,
                CancellationToken ct = default)
            {
                WriteCount++;
                if (FailOnWrite)
                {
                    m_blobs[resourceKey] = [0];
                    throw new IOException("Injected partial write.");
                }
                m_blobs[resourceKey] = data.Span.ToArray();
                return default;
            }

            public ValueTask<long> GetLengthAsync(
                string resourceKey,
                CancellationToken ct = default)
            {
                return new ValueTask<long>(
                    m_blobs.TryGetValue(resourceKey, out byte[]? content) ? content.Length : -1);
            }

            public ValueTask<bool> DeleteAsync(
                string resourceKey,
                CancellationToken ct = default)
            {
                return new ValueTask<bool>(m_blobs.Remove(resourceKey));
            }

            private readonly Dictionary<string, byte[]> m_blobs = new(StringComparer.Ordinal);
        }
    }
}
