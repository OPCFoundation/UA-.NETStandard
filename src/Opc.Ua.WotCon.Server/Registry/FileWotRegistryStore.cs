// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Opc.Ua.WotCon.Server.Materialization;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.WotCon.Server.Registry
{
    /// <summary>
    /// A durable, file-backed registry store. A storage-root lock serializes loads
    /// and commits across store instances and processes. Every load validates the
    /// primary manifest and all content-addressed blobs; any failure other than an
    /// absent primary manifest with no store-owned recovery artifacts fails closed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="CommitAsync"/> revalidates the expected on-disk generation and
    /// requires a strictly newer snapshot under the lock. It flushes new blobs and
    /// synchronizes the blobs and root directory entries before atomically switching
    /// <c>manifest.json</c>, then synchronizes the storage root again. A stale store
    /// instance is rejected before it can stage blobs or replace the primary manifest.
    /// A confirmed pre-switch failure on a proven-pristine store rolls back only the
    /// artifacts created by that attempt and durably synchronizes their removal.
    /// Every lock acquisition also resynchronizes the root path component parents so
    /// a partially completed multi-level root creation is retry-safe.
    /// A reported manifest-replacement failure is classified only after validating
    /// the primary, staged manifest, recovery backup, and all referenced blobs.
    /// </para>
    /// <para>
    /// A <c>manifest.json.bak</c> left by an operator or older implementation is
    /// never loaded or overwritten automatically. Atomic replacement uses a unique
    /// recovery backup and preserves staged artifacts whenever replacement reports
    /// failure. Blobs are not pruned automatically, so operator recovery evidence
    /// cannot lose referenced content.
    /// </para>
    /// </remarks>
    public sealed partial class FileWotRegistryStore
        : IWotRegistryPreparedStore, IWotRegistryResourceStoreProvider, IDisposable
    {
        /// <summary>
        /// Initializes a new file-backed store rooted at <paramref name="rootFolder"/>.
        /// </summary>
        public FileWotRegistryStore(string rootFolder)
            : this(
                rootFolder,
                directorySyncFailureInjector: null,
                manifestReplace: null)
        {
        }

        /// <summary>
        /// Initializes a new file-backed store that keeps the manifest itself but delegates the
        /// document bytes to <paramref name="resourceStore"/>.
        /// <para>
        /// Substituting the byte layer is what lets a WoT registry run in a high-availability or
        /// distributed deployment: the documents then live in a store every node can reach. The
        /// manifest is still written and switched atomically by this class, which is safe because
        /// blobs are content-addressed and therefore immutable — a document is always written
        /// before the manifest that references it, so an interrupted commit can leave an orphaned
        /// document but never a dangling reference.
        /// </para>
        /// <para>
        /// When a store is supplied it owns the durability of the document bytes; the directory
        /// fsync this class performs for its own <c>blobs</c> folder does not apply to it.
        /// </para>
        /// </summary>
        /// <param name="rootFolder">The registry folder that holds the manifest.</param>
        /// <param name="resourceStore">The store that holds the document bytes.</param>
        /// <exception cref="ArgumentNullException"><paramref name="resourceStore"/> is <c>null</c>.</exception>
        public FileWotRegistryStore(string rootFolder, IXRegistryResourceStore resourceStore)
            : this(
                rootFolder,
                directorySyncFailureInjector: null,
                manifestReplace: null,
                resourceStore: resourceStore ?? throw new ArgumentNullException(nameof(resourceStore)))
        {
        }

        /// <summary>
        /// Initializes a new <c>FileWotRegistryStore</c> instance.
        /// </summary>
        /// <param name="rootFolder">The root folder used to initialize the instance.</param>
        /// <param name="directorySyncFailureInjector">
        /// The directory sync failure injector used to initialize the instance.
        /// </param>
        /// <param name="manifestReplace">The manifest replace used to initialize the instance.</param>
        /// <param name="resourceStore">The resource store used to initialize the instance.</param>
        internal FileWotRegistryStore(
            string rootFolder,
            Action<DirectorySyncPhase>? directorySyncFailureInjector,
            Action<string, string, string>? manifestReplace = null,
            IXRegistryResourceStore? resourceStore = null)
        {
            m_root = Path.GetFullPath(
                rootFolder ?? throw new ArgumentNullException(nameof(rootFolder)));
            m_blobsFolder = Path.Combine(m_root, "blobs");
            m_stagingFolder = Path.Combine(m_root, "staging");
            m_lockPath = Path.Combine(m_root, LockFile);
            if (resourceStore is null)
            {
                // Writes land in staging and are promoted into blobs/ by the
                // commit, so that bytes are durable before the manifest names
                // them without a blobs/ directory ever existing without one.
                FileSystemResourceStore? staging = null;
                try
                {
                    staging = new FileSystemResourceStore(m_stagingFolder);
                    m_stagedStore = new StagedResourceStore(
                        new BlobDirectoryResourceStore(m_blobsFolder), staging);
                    staging = null;
                }
                finally
                {
                    staging?.Dispose();
                }
                ResourceStore = m_stagedStore;
            }
            else
            {
                // An injected store owns the durability of the bytes it holds
                // and does not use this root's blob directory, so there is
                // nothing to stage or promote.
                m_stagedStore = null;
                ResourceStore = resourceStore;
            }
            m_directorySyncFailureInjector = directorySyncFailureInjector;
            m_manifestReplace = manifestReplace;
        }

        /// <summary>
        /// Gets the resource store for <c>FileWotRegistryStore</c>.
        /// </summary>
        /// <inheritdoc/>
        public IXRegistryResourceStore ResourceStore { get; }

        /// <summary>
        /// Releases the resource-store areas this store created. An injected
        /// resource store is owned by its provider and is left alone.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) == 0)
            {
                InvalidatePreparedInput();
                m_stagedStore?.Dispose();
            }
        }

        /// <inheritdoc/>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public async ValueTask<WotRegistrySnapshot> LoadAsync(
            CancellationToken cancellationToken = default)
        {
            InvalidatePreparedInput();
            m_expectedManifest = null;
            m_expectedGeneration = null;
            using StorageLock storageLock = await AcquireStorageLockAsync(cancellationToken)
                .ConfigureAwait(false);
            LoadedGeneration? loaded = await ReadGenerationAsync(cancellationToken)
                .ConfigureAwait(false);
            if (loaded is null)
            {
                string[] recoveryArtifacts = FindRecoveryArtifacts();
                if (recoveryArtifacts.Length != 0)
                {
                    throw CreateRecoveryArtifactsException(recoveryArtifacts);
                }
                m_expectedManifest = ManifestStamp.Absent;
                m_expectedGeneration = WotRegistrySnapshot.Empty.Generation;
                return WotRegistrySnapshot.Empty;
            }

            m_expectedManifest = loaded.Stamp;
            m_expectedGeneration = loaded.Snapshot.Generation;
            return loaded.Snapshot;
        }

        private string[] FindRecoveryArtifacts()
        {
            try
            {
                return [.. Directory.GetFileSystemEntries(m_root)
                    .Where(path =>
                    {
                        string name = Path.GetFileName(path);
                        return string.Equals(name, "blobs", StringComparison.Ordinal) ||
                            string.Equals(name, ManifestFile, StringComparison.Ordinal) ||
                            name.StartsWith(ManifestFile + ".", StringComparison.Ordinal);
                    })
                    .OrderBy(path => path, StringComparer.Ordinal)];
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(
                    $"Access to WoT registry root '{m_root}' was denied while checking " +
                    "for recovery artifacts.",
                    ex);
            }
            catch (IOException ex)
            {
                throw new IOException(
                    $"Unable to inspect WoT registry root '{m_root}' for recovery artifacts.",
                    ex);
            }
        }

        private static InvalidDataException CreateRecoveryArtifactsException(
            string[] recoveryArtifacts)
        {
            return new InvalidDataException(
                "The WoT registry primary manifest is absent, but store-owned " +
                "recovery artifacts indicate prior or staged state: " +
                $"{string.Join(", ", recoveryArtifacts)}. Operator recovery " +
                "is required; the registry cannot be treated as empty.");
        }

        /// <inheritdoc/>
        /// <param name="snapshot">The WoT registry snapshot.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public ValueTask CommitAsync(
            WotRegistrySnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            return CommitCoreAsync(snapshot, cancellationToken);
        }

        private async ValueTask CommitCoreAsync(
            WotRegistrySnapshot snapshot,
            CancellationToken cancellationToken,
            PreparedFileCommit? prepared = null)
        {
            snapshot ??= WotRegistrySnapshot.Empty;
            ValidatedCommit intended = prepared?.Validated ?? await ValidateIntendedSnapshotAsync(
                    snapshot,
                    cancellationToken)
                .ConfigureAwait(false);
            using StorageLock storageLock = await AcquireStorageLockAsync(cancellationToken)
                .ConfigureAwait(false);
            if (m_expectedManifest is not { } expected ||
                m_expectedGeneration is not { } expectedGeneration)
            {
                throw new InvalidOperationException(
                    "LoadAsync must complete successfully before this file-backed " +
                    "registry store can commit.");
            }

            PristineCommitArtifacts? pristineArtifacts = null;
            List<string> promoted = [];
            LoadedGeneration? current = prepared is null
                ? await ReadGenerationAsync(cancellationToken).ConfigureAwait(false)
                : await ReadCapturedGenerationAsync(prepared.Expected, cancellationToken, snapshot)
                    .ConfigureAwait(false);
            if (current is null && !expected.Exists)
            {
                string[] recoveryArtifacts = FindRecoveryArtifacts();
                if (recoveryArtifacts.Length != 0)
                {
                    m_expectedManifest = null;
                    m_expectedGeneration = null;
                    InvalidDataException validationFailure =
                        CreateRecoveryArtifactsException(recoveryArtifacts);
                    throw new WotRegistryCommitIndeterminateException(
                        snapshot,
                        new InvalidOperationException(
                            "The commit was not attempted because the expected absent " +
                            "primary manifest state is indeterminate."),
                        validationFailure);
                }
                pristineArtifacts = new PristineCommitArtifacts();
            }
            ManifestStamp actual = current?.Stamp ?? ManifestStamp.Absent;
            if (!expected.Equals(actual))
            {
                throw new InvalidOperationException(
                    "The on-disk WoT registry changed after this store loaded it. " +
                    $"Expected {expected}; found {actual}. Reload before retrying.");
            }
            if (snapshot.Generation <= expectedGeneration)
            {
                throw new InvalidOperationException(
                    $"WoT registry snapshot generation {snapshot.Generation} must be " +
                    $"strictly greater than the loaded generation {expectedGeneration}.");
            }
            bool projectionMetadata = prepared?.Scope == WotRegistryCommitScope.ProjectionMetadata;
            CapturedGeneration? committedGeneration = null;
            try
            {
                try
                {
                    if (!projectionMetadata)
                    {
                        pristineArtifacts?.ClaimBlobsDirectory();
                        Directory.CreateDirectory(m_blobsFolder);
                        foreach (KeyValuePair<string, byte[]> blob in intended.Blobs)
                        {
                            if (!await ResourceStoreBlobMatchesAsync(
                                    ResourceStore, blob.Key, blob.Value, cancellationToken)
                                .ConfigureAwait(false))
                            {
                                await ResourceStore.WriteAsync(
                                    blob.Key, 0, ByteString.From(blob.Value), cancellationToken).ConfigureAwait(false);
                            }
                        }
                        promoted = await PromoteStagedBlobsAsync(
                            snapshot, pristineArtifacts, cancellationToken).ConfigureAwait(false);
                        SyncDirectory(m_blobsFolder, DirectorySyncPhase.BlobsBeforeManifest);
                    }
                    SyncDirectory(m_root, DirectorySyncPhase.RootBeforeManifest);
                    if (prepared is not null)
                    {
                        committedGeneration = await CaptureGenerationAsync(
                            snapshot, intended.Stamp, intended.ManifestBytes,
                            prepared.Expected, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception failure) when (IsConfirmedPreSwitchFailure(failure))
                {
                    committedGeneration?.Dispose();
                    committedGeneration = null;
                    await RollbackPristinePreSwitchFailureAsync(snapshot, pristineArtifacts, failure)
                        .ConfigureAwait(false);
                    throw;
                }

                Dictionary<string, ContentEvidence>? evidence = null;
                if (prepared is not null && committedGeneration is not null)
                {
                    evidence = new Dictionary<string, ContentEvidence>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, ContentEvidence> entry in prepared.Expected.Contents)
                    {
                        evidence.Add(entry.Key, entry.Value);
                    }
                    foreach (KeyValuePair<string, ContentEvidence> entry in committedGeneration.Contents)
                    {
                        evidence[entry.Key] = entry.Value;
                    }
                }
                string? replaceBackupPath = await AtomicReplaceManifestAsync(
                    snapshot, intended.ManifestBytes, intended.Stamp, expected,
                    expectedGeneration, pristineArtifacts, cancellationToken, evidence,
                    () =>
                    {
                        committedGeneration?.Dispose();
                        committedGeneration = null;
                    }).ConfigureAwait(false);
                try
                {
                    SyncDirectory(m_root, DirectorySyncPhase.RootAfterManifest);
                }
                catch (IOException durabilityFailure)
                {
                    await ResolvePostSwitchFailureAsync(
                            snapshot, intended.ManifestBytes, intended.Stamp, durabilityFailure, evidence)
                            .ConfigureAwait(false);
                }
                m_expectedManifest = intended.Stamp;
                m_expectedGeneration = snapshot.Generation;
                RetainCommittedGeneration(prepared, committedGeneration);
                committedGeneration = null;
                if (replaceBackupPath is not null)
                {
                    TryDelete(replaceBackupPath);
                }
                if (!projectionMetadata)
                {
                    await SweepPromotedStagingAsync(promoted, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (WotRegistryCommitDurabilityUncertainException)
            {
                RetainCommittedGeneration(prepared, committedGeneration);
                committedGeneration = null;
                throw;
            }
            finally
            {
                committedGeneration?.Dispose();
            }
        }

        private async ValueTask<ValidatedCommit> ValidateIntendedSnapshotAsync(
            WotRegistrySnapshot snapshot,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null)
        {
            if (snapshot.Generation < 0)
            {
                throw new InvalidDataException(
                    $"WoT registry snapshot generation {snapshot.Generation} cannot be negative.");
            }

            var contentLengths = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, WotResourceGroup> groupEntry in snapshot.Groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WotResourceGroup group = groupEntry.Value;
                if (!string.Equals(
                    groupEntry.Key,
                    group.GroupId,
                    StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"WoT registry snapshot group key '{groupEntry.Key}' does not " +
                        $"match group id '{group.GroupId}'.");
                }

                foreach (KeyValuePair<string, WotResource> resourceEntry in group.Resources)
                {
                    WotResource resource = resourceEntry.Value;
                    if (!string.Equals(
                        resourceEntry.Key,
                        resource.ResourceId,
                        StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"WoT registry snapshot resource key '{resourceEntry.Key}' " +
                            $"does not match resource id '{resource.ResourceId}'.");
                    }
                    if (!string.Equals(
                        resource.GroupId,
                        group.GroupId,
                        StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            "WoT registry snapshot resource " +
                            $"'{resource.GroupId}/{resource.ResourceId}' does not belong " +
                            $"to group '{group.GroupId}'.");
                    }

                    foreach (WotResourceVersion version in resource.RetainedVersions)
                    {
                        if (!version.HasContent)
                        {
                            if (version.ContentLength != 0)
                            {
                                throw new InvalidDataException(
                                    "Registry snapshot placeholder version " +
                                    $"'{version.VersionId}' has a non-zero content length.");
                            }
                            continue;
                        }
                        string digestHex = version.DigestHex;
                        if (!IsSha256Hex(digestHex))
                        {
                            throw new InvalidDataException(
                                $"Registry snapshot version '{version.VersionId}' has " +
                                "an invalid SHA-256 digest.");
                        }
                        if (contentLengths.TryGetValue(digestHex, out long existingLength))
                        {
                            if (existingLength != version.ContentLength)
                            {
                                throw new InvalidDataException(
                                    $"Registry snapshot digest '{digestHex}' identifies " +
                                    "different content lengths.");
                            }
                        }
                        else
                        {
                            // Content presence and integrity are checked only
                            // after every structural rule has passed, so that a
                            // malformed snapshot is reported for what is wrong
                            // with it rather than for content it was never
                            // entitled to reference.
                            contentLengths.Add(digestHex, version.ContentLength);
                        }
                    }
                }
            }

            ManifestDto manifest = ToManifest(snapshot);
            byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                WotRegistryStoreJson.Default.ManifestDto);
            ManifestDto roundTripped = JsonSerializer.Deserialize(
                    manifestBytes,
                    WotRegistryStoreJson.Default.ManifestDto) ??
                throw new InvalidDataException(
                    "The serialized WoT registry snapshot manifest was null.");
            if (roundTripped.SchemaVersion is not (LocalizedReasonSchemaVersion or CollectionXidSchemaVersion))
            {
                throw new NotSupportedException(
                    "WoT registry snapshot manifest uses schema " +
                    $"{roundTripped.SchemaVersion}; expected {LocalizedReasonSchemaVersion} or " +
                    $"{CollectionXidSchemaVersion}.");
            }

            var deferredVerifications = new List<string>();
            WotRegistrySnapshot validated = await LoadSnapshotAsync(
                    roundTripped,
                    "intended snapshot manifest",
                    suppliedBlobs: null,
                    deferredVerifications,
                    cancellationToken)
                .ConfigureAwait(false);
            if (validated.Generation != snapshot.Generation)
            {
                throw new InvalidDataException(
                    $"WoT registry snapshot generation {snapshot.Generation} does not " +
                    $"cover contained epoch {validated.Generation}.");
            }

            // Every structural rule has passed, so a content failure now is
            // genuinely about the content and not a symptom of a malformed
            // snapshot that should have been rejected first.
            foreach (string digestHex in deferredVerifications)
            {
                long storedLength = evidence is not null &&
                    evidence.TryGetValue(digestHex, out ContentEvidence? retained)
                    ? retained.ContentLength
                    : await VerifyBlobFromResourceStoreAsync(
                        digestHex, "intended snapshot manifest", cancellationToken).ConfigureAwait(false);
                if (contentLengths.TryGetValue(digestHex, out long recordedLength) &&
                    storedLength != recordedLength)
                {
                    throw new InvalidDataException(
                        $"Registry snapshot records length {recordedLength} for document " +
                        $"'{digestHex}', but the document has length {storedLength}.");
                }
            }

            return new ValidatedCommit(
                manifestBytes,
                new ManifestStamp(
                    exists: true,
                    roundTripped.Generation,
                    WotContentDigest.ToHex(WotContentDigest.Compute(manifestBytes))),
                []);
        }

        private async ValueTask ResolvePostSwitchFailureAsync(
            WotRegistrySnapshot intendedSnapshot,
            byte[] intendedManifestBytes,
            ManifestStamp intendedStamp,
            IOException durabilityFailure,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null)
        {
            m_expectedManifest = null;
            m_expectedGeneration = null;

            LoadedGeneration actual;
            try
            {
                actual = await ReadGenerationAsync(CancellationToken.None, evidence)
                    .ConfigureAwait(false) ??
                    throw new InvalidDataException(
                        "The primary manifest is missing after its atomic switch.");
                if (actual.Snapshot.Generation != intendedSnapshot.Generation ||
                    !actual.Stamp.Equals(intendedStamp) ||
                    !actual.ManifestBytes.AsSpan().SequenceEqual(intendedManifestBytes))
                {
                    throw new InvalidDataException(
                        "The primary manifest does not exactly match the intended " +
                        "committed generation.");
                }
            }
            catch (Exception validationFailure)
                when (IsCommitValidationFailure(validationFailure))
            {
                throw new WotRegistryCommitIndeterminateException(
                    intendedSnapshot,
                    durabilityFailure,
                    validationFailure);
            }

            m_expectedManifest = actual.Stamp;
            m_expectedGeneration = actual.Snapshot.Generation;
            throw new WotRegistryCommitDurabilityUncertainException(
                actual.Snapshot,
                durabilityFailure);
        }

        private static bool IsCommitValidationFailure(Exception exception)
        {
            return exception is InvalidDataException or IOException or
                NotSupportedException or ArgumentException or InvalidOperationException or
                ServiceResultException;
        }

        private ValueTask<LoadedGeneration?> ReadGenerationAsync(
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null)
        {
            return ReadGenerationAsync(
                Path.Combine(m_root, ManifestFile),
                "primary manifest",
                cancellationToken,
                evidence);
        }

        private async ValueTask<LoadedGeneration?> ReadGenerationAsync(
            string manifestPath,
            string manifestRole,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null)
        {
            byte[] manifestBytes;
            try
            {
                manifestBytes = await ReadAllBytesAsync(manifestPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (IOException ex)
            {
                throw new IOException(
                    $"Unable to read WoT registry {manifestRole} '{manifestPath}'. " +
                    "The registry was left unchanged.",
                    ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(
                    $"Access to WoT registry {manifestRole} '{manifestPath}' was denied. " +
                    "The registry was left unchanged.",
                    ex);
            }

            ManifestDto manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(
                        manifestBytes, WotRegistryStoreJson.Default.ManifestDto) ??
                    throw new JsonException("The manifest root is null.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"WoT registry {manifestRole} '{manifestPath}' is corrupt. " +
                    "The registry was left unchanged.",
                    ex);
            }
            if (manifest.SchemaVersion is < OldestSupportedSchemaVersion or
                > CurrentSchemaVersion)
            {
                throw new NotSupportedException(
                    $"WoT registry {manifestRole} '{manifestPath}' uses schema " +
                    $"{manifest.SchemaVersion}; supported schemas are " +
                    $"{OldestSupportedSchemaVersion} through {CurrentSchemaVersion}. " +
                    "The registry was left unchanged.");
            }
            manifest = MigrateManifest(manifest);

            List<string>? deferred = evidence is null ? null : [];
            WotRegistrySnapshot loaded = await LoadSnapshotAsync(
                    manifest,
                    manifestRole,
                    suppliedBlobs: null,
                    deferredVerifications: deferred,
                    cancellationToken)
                .ConfigureAwait(false);
            if (deferred is not null)
            {
                foreach (WotResource resource in loaded.AllResources())
                {
                    foreach (WotResourceVersion version in resource.RetainedVersions)
                    {
                        if (!version.HasContent)
                        {
                            continue;
                        }
                        long length = evidence!.TryGetValue(version.DigestHex, out ContentEvidence? retained)
                            ? retained.ContentLength
                            : await VerifyBlobFromResourceStoreAsync(
                                version.DigestHex, manifestRole, cancellationToken).ConfigureAwait(false);
                        if (length != version.ContentLength)
                        {
                            throw new InvalidDataException("Manifest content length differs from immutable evidence.");
                        }
                    }
                }
            }
            return new LoadedGeneration(
                loaded,
                new ManifestStamp(
                    exists: true,
                    manifest.Generation,
                    WotContentDigest.ToHex(WotContentDigest.Compute(manifestBytes))),
                manifestBytes);
        }

        private static ManifestDto MigrateManifest(ManifestDto manifest)
        {
            if (manifest.SchemaVersion < CollectionXidSchemaVersion)
            {
                foreach (GroupDto group in manifest.Groups ?? [])
                {
                    if (group.UsesCollectionQualifiedXid.HasValue ||
                        (group.Resources ?? []).Any(HasXidFormat))
                    {
                        throw new InvalidDataException("A legacy WoT manifest cannot declare an Xid format.");
                    }
                }
            }
            if (manifest.SchemaVersion < LocalizedReasonSchemaVersion)
            {
                foreach (GroupDto group in manifest.Groups ?? [])
                {
                    foreach (ResourceDto resource in group.Resources ?? [])
                    {
                        RejectLegacyReasonLocales(resource.Validation);
                        RejectLegacyReasonLocales(resource.CommittedVersion?.Validation);
                        foreach (VersionDto version in resource.Versions ?? [])
                        {
                            RejectLegacyReasonLocales(version.Validation);
                        }
                    }
                }
            }
            if (manifest.SchemaVersion >= 5)
            {
                return manifest;
            }

            foreach (GroupDto group in manifest.Groups ?? [])
            {
                group.AuthorityEstablished = group.CatalogUri is not null;
                foreach (ResourceDto resource in group.Resources ?? [])
                {
                    resource.AuthorityEstablished = WotRegistryIdentity.IsAbsoluteUri(resource.ThingId);
                }
            }
            if (manifest.SchemaVersion == 4)
            {
                return manifest;
            }
            foreach (GroupDto group in manifest.Groups ?? [])
            {
                foreach (ResourceDto resource in group.Resources ?? [])
                {
                    string? defaultVersionId =
                        resource.DefaultVersionId ?? resource.DesiredVersionId;
                    foreach (VersionDto version in resource.Versions ?? [])
                    {
                        version.Epoch ??= 1;
                        version.HasContent ??=
                            !string.IsNullOrEmpty(version.DigestHex);
                        version.DocumentId ??= resource.ThingId;
                        version.Title ??= resource.Title;
                        if (version.Validation is null &&
                            string.Equals(
                                version.VersionId,
                                defaultVersionId,
                                StringComparison.Ordinal))
                        {
                            version.Validation = resource.Validation;
                        }
                    }

                    if (string.IsNullOrEmpty(resource.MetaCreatedAt) &&
                        resource.Versions is { Length: > 0 })
                    {
                        resource.MetaCreatedAt = FormatDate(
                            resource.Versions.Min(
                                version => ParseDate(version.CreatedAt)));
                    }
                    if (string.IsNullOrEmpty(resource.MetaModifiedAt) &&
                        resource.Versions is { Length: > 0 })
                    {
                        resource.MetaModifiedAt = FormatDate(
                            resource.Versions.Max(
                                version => ParseDate(version.ModifiedAt)));
                    }
                }
            }
            return manifest;
        }

        private static bool HasXidFormat(ResourceDto resource)
        {
            return resource.UsesCollectionQualifiedXid.HasValue ||
                (resource.CommittedInputs ?? []).Any(HasXidFormat);
        }

        private static bool GetXidFormat(bool? qualified, bool hasExplicitXidFormat)
        {
            if (hasExplicitXidFormat && qualified is null)
            {
                throw new InvalidDataException("The WoT manifest is missing an admitted Xid format.");
            }
            return qualified.GetValueOrDefault();
        }

        private static void RejectLegacyReasonLocales(ValidationDto? validation)
        {
            if (validation is { FormatReasonLocale: not null } or { CompatibilityReasonLocale: not null })
            {
                throw new InvalidDataException(
                    "A WoT registry validation reason locale requires " +
                    $"manifest schema {LocalizedReasonSchemaVersion}.");
            }
        }

        /// <summary>
        /// Materializes a snapshot from a manifest.
        /// </summary>
        /// <param name="manifest">The manifest to materialize.</param>
        /// <param name="manifestRole">The manifest's role, used in diagnostics.</param>
        /// <param name="suppliedBlobs">
        /// Content supplied by the caller instead of read from the store.
        /// </param>
        /// <param name="deferredVerifications">
        /// When supplied, referenced documents are recorded here instead of
        /// being verified in place, so that the caller can run every structural
        /// rule before touching content. When null, each document is verified as
        /// it is encountered, which is what loading a committed generation from
        /// disk wants.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="InvalidDataException">
        /// The manifest contains invalid document kinds, identities or ownership.
        /// </exception>
        private async ValueTask<WotRegistrySnapshot> LoadSnapshotAsync(
            ManifestDto manifest,
            string manifestRole,
            IReadOnlyDictionary<string, byte[]>? suppliedBlobs,
            List<string>? deferredVerifications,
            CancellationToken cancellationToken)
        {
            ImmutableSortedDictionary<string, string> registryLabels =
                ToLabels(manifest.RegistryLabels);
            long generation = manifest.Generation;
            var loadedBlobs = new Dictionary<string, long>(StringComparer.Ordinal);
            var dependencyGraphs = new DependencyGraphReader(manifest.DependencyGraphs);
            ImmutableDictionary<string, WotResourceGroup>.Builder groups =
                ImmutableDictionary.CreateBuilder<string, WotResourceGroup>();
            var identities = new HashSet<string>(RegistryTextFolding.AsciiTokenComparer)
            {
                RegistryXid,
                RegistryNodeIdPath
            };
            if (manifest.Groups is not null)
            {
                foreach (GroupDto groupDto in manifest.Groups)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (groupDto.AuthorityEstablished is null ||
                        groupDto.AuthorityEstablished.Value != (groupDto.CatalogUri is not null) ||
                        (groupDto.AuthorityEstablished.Value &&
                            (!WotRegistryIdentity.IsAbsoluteUri(groupDto.CatalogUri) ||
                                !string.Equals(groupDto.Name, groupDto.CatalogUri, StringComparison.Ordinal))))
                    {
                        throw new InvalidDataException("The catalogue authority mapping is missing or contradictory.");
                    }
                    if (!WotDocumentKinds.IsDocument((WoTDocumentKindEnum)groupDto.Kind))
                    {
                        throw new InvalidDataException("WoT registry manifest group has an invalid document kind.");
                    }
                    if (string.IsNullOrEmpty(groupDto.GroupId))
                    {
                        throw new InvalidDataException(
                            "WoT registry manifest contains an empty group id.");
                    }
                    ValidateSegment(groupDto.GroupId, "group id");
                    bool hasExplicitXidFormat = manifest.SchemaVersion >= CollectionXidSchemaVersion;
                    bool qualified = GetXidFormat(groupDto.UsesCollectionQualifiedXid, hasExplicitXidFormat);
                    var kind = (WoTDocumentKindEnum)groupDto.Kind;
                    string groupXid = WotRegistryXids.Group(groupDto.GroupId, kind, qualified);
                    string groupNodeIdPath =
                        $"{RegistryNodeIdPath}/groups/{groupDto.GroupId}";
                    if (!identities.Add(groupXid) ||
                        !identities.Add(groupNodeIdPath))
                    {
                        throw new InvalidDataException(
                            "WoT registry manifest contains duplicate group id or " +
                            $"identity '{groupDto.GroupId}'.");
                    }
                    ImmutableDictionary<string, WotResource>.Builder resources =
                        ImmutableDictionary.CreateBuilder<string, WotResource>();
                    if (groupDto.Resources is not null)
                    {
                        foreach (ResourceDto resourceDto in groupDto.Resources)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!WotDocumentKinds.IsDocument((WoTDocumentKindEnum)resourceDto.Kind) ||
                                resourceDto.Kind != groupDto.Kind)
                            {
                                throw new InvalidDataException(
                                    "WoT registry manifest resource has an invalid document kind.");
                            }
                            if (!string.Equals(
                                resourceDto.GroupId,
                                groupDto.GroupId,
                                StringComparison.Ordinal))
                            {
                                throw new InvalidDataException(
                                    "WoT registry manifest resource " +
                                    $"'{resourceDto.GroupId}/{resourceDto.ResourceId}' " +
                                    "does not belong to containing group " +
                                    $"'{groupDto.GroupId}'.");
                            }
                            if (string.IsNullOrEmpty(resourceDto.ResourceId))
                            {
                                throw new InvalidDataException(
                                    $"WoT registry manifest group '{groupDto.GroupId}' " +
                                    "contains an empty resource id.");
                            }
                            ValidateSegment(resourceDto.ResourceId, "resource id");
                            string resourceXid = WotRegistryXids.Resource(
                                resourceDto.GroupId, resourceDto.ResourceId, kind, qualified);
                            string resourceNodeIdPath =
                                $"{RegistryNodeIdPath}/groups/{resourceDto.GroupId}/" +
                                $"resources/{resourceDto.ResourceId}";
                            if (!identities.Add(resourceXid) ||
                                !identities.Add(resourceNodeIdPath))
                            {
                                throw new InvalidDataException(
                                    "WoT registry manifest contains duplicate resource id " +
                                    $"or identity '{resourceXid}'.");
                            }
                            WotResource resource = await LoadResourceAsync(
                                    resourceDto,
                                    hasExplicitXidFormat,
                                    loadedBlobs,
                                    manifestRole,
                                    suppliedBlobs,
                                    deferredVerifications,
                                    dependencyGraphs,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            resources[resource.ResourceId] = resource;
                            generation = Math.Max(generation, resource.Epoch);
                        }
                    }

                    var group = new WotResourceGroup(
                        groupDto.GroupId,
                        (WoTDocumentKindEnum)groupDto.Kind,
                        resources.ToImmutable(),
                        groupDto.Name,
                        groupDto.Description,
                        groupDto.Epoch,
                        ToLabels(groupDto.Labels),
                        groupDto.CatalogUri)
                    {
                        UsesCollectionQualifiedXid = qualified
                    };
                    groups[group.GroupId] = group;
                    generation = Math.Max(generation, groupDto.Epoch);
                }
            }

            ByteString graphState = default;
            if (manifest.CanonicalViewGraphState is not null)
            {
                try
                {
                    graphState = ByteString.From(Convert.FromBase64String(manifest.CanonicalViewGraphState));
                }
                catch (FormatException failure)
                {
                    throw new InvalidDataException(
                        $"The {manifestRole} contains an invalid canonical View graph carrier.", failure);
                }
            }
            var snapshot = new WotRegistrySnapshot(
                generation, groups.ToImmutable(), registryLabels, graphState, manifest.RefreshGeneration);
            WotRegistryIdentity.ValidateSnapshot(snapshot);
            return snapshot;
        }

        private async ValueTask<WotResource> LoadResourceAsync(
            ResourceDto dto,
            bool hasExplicitXidFormat,
            Dictionary<string, long> loadedBlobs,
            string manifestRole,
            IReadOnlyDictionary<string, byte[]>? suppliedBlobs,
            List<string>? deferredVerifications,
            DependencyGraphReader dependencyGraphs,
            CancellationToken cancellationToken)
        {
            if (dto.AuthorityEstablished is null ||
                dto.AuthorityEstablished.Value != WotRegistryIdentity.IsAbsoluteUri(dto.ThingId))
            {
                throw new InvalidDataException("The resource source-authority mapping is missing or invalid.");
            }
            foreach (VersionDto version in dto.Versions ?? [])
            {
                ValidateVersionId(version.VersionId);
            }
            if (dto.Versions is { Length: > 0 } &&
                !dto.Versions.Any(version => string.Equals(
                    version.VersionId, dto.DefaultVersionId, StringComparison.Ordinal)))
            {
                throw new InvalidDataException("The resource is missing its exact default Version.");
            }
            ImmutableArray<WotResourceVersion>.Builder versions =
                ImmutableArray.CreateBuilder<WotResourceVersion>();
            var versionIds = new HashSet<string>(RegistryTextFolding.AsciiTokenComparer);
            bool hasPerVersionDocumentMetadata = dto.Versions?.Any(version =>
                version.DocumentId is not null ||
                version.Title is not null ||
                version.BaseUri is not null ||
                version.ModelVersion is not null) == true;
            WotResourceVersion? committedVersion = null;
            if (dto.Versions is not null || dto.CommittedVersion is not null)
            {
                foreach (VersionDto version in EnumerateVersionDtos(dto))
                {
                    bool committed = ReferenceEquals(version, dto.CommittedVersion);
                    if (version.DocumentId is not null &&
                        dto.ThingId is not null &&
                        !string.Equals(version.DocumentId, dto.ThingId, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            "A Version and its Resource contain incompatible document identities.");
                    }
                    if (string.IsNullOrEmpty(version.VersionId) ||
                        (!committed && !versionIds.Add(version.VersionId)))
                    {
                        throw new InvalidDataException(
                            $"Registry resource '{dto.GroupId}/{dto.ResourceId}' " +
                            "contains a duplicate or empty version id " +
                            $"'{version.VersionId}'.");
                    }
                    ValidateVersionId(version.VersionId);
                    bool hasContent = version.HasContent ??
                        !string.IsNullOrEmpty(version.DigestHex);
                    if (hasContent && !IsSha256Hex(version.DigestHex))
                    {
                        throw new InvalidDataException(
                            $"Registry resource '{dto.GroupId}/{dto.ResourceId}' version " +
                            $"'{version.VersionId}' has an invalid SHA-256 DigestHex.");
                    }
                    string digestHex = hasContent
                        ? version.DigestHex!.ToLowerInvariant()
                        : string.Empty;
                    if (version.ContentLength < 0)
                    {
                        throw new InvalidDataException(
                            $"Registry resource '{dto.GroupId}/{dto.ResourceId}' version " +
                            $"'{version.VersionId}' has an invalid ContentLength.");
                    }
                    long contentLength = version.ContentLength;
                    if (hasContent &&
                        !loadedBlobs.TryGetValue(digestHex, out contentLength))
                    {
                        if (suppliedBlobs is not null)
                        {
                            if (!suppliedBlobs.TryGetValue(digestHex, out byte[]? content))
                            {
                                throw new InvalidDataException(
                                    $"WoT registry blob '{digestHex}' referenced by the " +
                                    $"{manifestRole} is missing.");
                            }
                            string suppliedDigest = WotContentDigest.ToHex(
                                WotContentDigest.Compute(content.AsSpan()));
                            if (!string.Equals(
                                digestHex,
                                suppliedDigest,
                                StringComparison.Ordinal))
                            {
                                throw new InvalidDataException(
                                    $"WoT registry blob supplied for the {manifestRole} " +
                                    $"has SHA-256 '{suppliedDigest}', not '{digestHex}'.");
                            }
                            contentLength = content.Length;
                        }
                        else if (deferredVerifications is not null)
                        {
                            // Structural validation is still running; record the
                            // reference and trust the recorded length until every
                            // rule has passed.
                            deferredVerifications.Add(digestHex);
                            contentLength = version.ContentLength;
                        }
                        else
                        {
                            contentLength = await VerifyBlobFromResourceStoreAsync(
                                    digestHex, manifestRole, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        if (contentLength != version.ContentLength)
                        {
                            throw new InvalidDataException(
                                $"Registry resource '{dto.GroupId}/{dto.ResourceId}' version " +
                                $"'{version.VersionId}' records length {version.ContentLength}, " +
                                $"but document '{digestHex}' has length {contentLength}.");
                        }
                        loadedBlobs.Add(digestHex, contentLength);
                    }
                    var restoredVersion = new WotResourceVersion(
                        version.VersionId,
                        hasContent ? FromHexDigest(digestHex) : ByteString.Empty,
                        contentLength,
                        version.ContentType ?? string.Empty,
                        version.Format ?? string.Empty,
                        ParseDate(version.CreatedAt),
                        ParseDate(version.ModifiedAt))
                    {
                        Epoch = version.Epoch ?? 1,
                        Labels = ToLabels(version.Labels),
                        HasContent = hasContent,
                        Validation = FromDto(version.Validation),
                        DocumentId = committed || hasPerVersionDocumentMetadata
                            ? version.DocumentId
                            : dto.ThingId,
                        Title = committed || hasPerVersionDocumentMetadata
                            ? version.Title
                            : dto.Title,
                        BaseUri = version.BaseUri,
                        ModelVersion = version.ModelVersion,
                        Dependencies = FromDto(version.Dependencies, digestHex),
                        DependencySnapshot = FromDto(
                            version.DependencySnapshot, version.VersionId, committed: true, dependencyGraphs),
                        LastDependencyAttempt = FromDto(
                            version.LastDependencyAttempt, version.VersionId, committed: false, dependencyGraphs)
                    };
                    if (committed)
                    {
                        if (version.VersionId != dto.ActiveVersionId || !restoredVersion.HasContent ||
                            !versionIds.Contains(version.VersionId))
                        {
                            throw new InvalidDataException("The committed input has no matching active Version.");
                        }
                        committedVersion = restoredVersion;
                    }
                    else
                    {
                        versions.Add(restoredVersion);
                    }
                }
            }

            ImmutableArray<WotResourceVersion> loadedVersions = versions.ToImmutable();
            string? documentIdentity = null;
            foreach (WotResourceVersion version in loadedVersions)
            {
                if (string.IsNullOrWhiteSpace(version.DocumentId))
                {
                    continue;
                }
                if (documentIdentity is null)
                {
                    documentIdentity = version.DocumentId;
                }
                else if (!string.Equals(
                    documentIdentity,
                    version.DocumentId,
                    StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Registry resource '{dto.GroupId}/{dto.ResourceId}' contains " +
                        $"incompatible document identities '{documentIdentity}' and " +
                        $"'{version.DocumentId}'.");
                }
            }
            DateTime derivedMetaCreatedAt = loadedVersions.IsDefaultOrEmpty
                ? DateTime.MinValue
                : loadedVersions.Min(version => version.CreatedAt);
            DateTime derivedMetaModifiedAt = loadedVersions.IsDefaultOrEmpty
                ? derivedMetaCreatedAt
                : loadedVersions.Max(version => version.ModifiedAt);
            WoTValidationOutcomeDataType? validation = FromDto(dto.Validation) ??
                loadedVersions.FirstOrDefault(version => string.Equals(
                    version.VersionId,
                    dto.DefaultVersionId ?? dto.DesiredVersionId,
                    StringComparison.Ordinal))?.Validation;
            WotResourceVersion? selectedVersion = loadedVersions.FirstOrDefault(version =>
                string.Equals(
                    version.VersionId,
                    dto.DefaultVersionId ?? dto.DesiredVersionId,
                    StringComparison.Ordinal));
            WotResource resource = new WotResource(
                dto.GroupId,
                dto.ResourceId,
                (WoTDocumentKindEnum)dto.Kind,
                loadedVersions,
                defaultVersionId: dto.DefaultVersionId,
                desiredVersionId: dto.DesiredVersionId,
                activeVersionId: dto.ActiveVersionId,
                enabled: dto.Enabled,
                loadState: (WoTLoadStateEnum)dto.LoadState,
                validation: validation,
                diagnostics: dto.Diagnostics is null
                    ? []
                    : ImmutableArray.Create(dto.Diagnostics),
                epoch: dto.Epoch,
                refreshGeneration: dto.RefreshGeneration,
                lastRefreshTime: ParseDate(dto.LastRefreshTime),
                materializedNodeCount: dto.MaterializedNodeCount,
                rootNodeId: ParseNodeId(dto.RootNodeId),
                name: dto.Name,
                description: dto.Description,
                thingId: dto.ThingId,
                title: selectedVersion?.Title ?? dto.Title,
                labels: ToLabels(dto.Labels))
            {
                UsesCollectionQualifiedXid = GetXidFormat(dto.UsesCollectionQualifiedXid, hasExplicitXidFormat),
                MetaCreatedAt = string.IsNullOrEmpty(dto.MetaCreatedAt)
                    ? derivedMetaCreatedAt
                    : ParseDate(dto.MetaCreatedAt),
                MetaModifiedAt = string.IsNullOrEmpty(dto.MetaModifiedAt)
                    ? derivedMetaModifiedAt
                    : ParseDate(dto.MetaModifiedAt)
            }.WithCommittedVersion(committedVersion);
            if (dto.CommittedInputs is not null)
            {
                var inputs = new List<WotResource>(dto.CommittedInputs.Length);
                foreach (ResourceDto input in dto.CommittedInputs)
                {
                    if (input is null || input.CommittedInputs is not null || input.CommittedVersion is not null ||
                        input.ActiveVersionId is not null || input.Enabled || input.Versions?.Length != 1)
                    {
                        throw new InvalidDataException(
                            "A retained resolution input is not a flat exact-Version record.");
                    }
                    ValidateSegment(input.GroupId, "retained input group id");
                    ValidateSegment(input.ResourceId, "retained input resource id");
                    inputs.Add(await LoadResourceAsync(
                        input, hasExplicitXidFormat, loadedBlobs, manifestRole, suppliedBlobs, deferredVerifications,
                        dependencyGraphs, cancellationToken)
                        .ConfigureAwait(false));
                }
                try
                {
                    resource = resource.WithCommittedInputs(inputs.ToArrayOf());
                }
                catch (ArgumentException failure)
                {
                    throw new InvalidDataException("The committed resolution input image is invalid.", failure);
                }
            }
            return resource;
        }

        private static IEnumerable<VersionDto> EnumerateVersionDtos(ResourceDto resource)
        {
            foreach (VersionDto version in resource.Versions ?? [])
            {
                yield return version;
            }
            if (resource.CommittedVersion is not null)
            {
                yield return resource.CommittedVersion;
            }
        }

        private static ManifestDto ToManifest(WotRegistrySnapshot snapshot)
        {
            bool hasExplicitXidFormat = snapshot.Groups.Values.Any(group => group.UsesCollectionQualifiedXid ||
                group.Resources.Values.Any(HasQualifiedInputs));
            var dependencyGraphs = new DependencyGraphWriter();
            var groups = new List<GroupDto>(snapshot.Groups.Count);
            foreach (WotResourceGroup group in snapshot.Groups.Values)
            {
                var resources = new List<ResourceDto>(group.Resources.Count);
                foreach (WotResource resource in group.Resources.Values)
                {
                    resources.Add(ToDto(resource, dependencyGraphs, hasExplicitXidFormat));
                }
                groups.Add(new GroupDto
                {
                    GroupId = group.GroupId,
                    UsesCollectionQualifiedXid = hasExplicitXidFormat ? group.UsesCollectionQualifiedXid : null,
                    Kind = (int)group.Kind,
                    CatalogUri = group.CatalogUri,
                    AuthorityEstablished = group.CatalogUri is not null,
                    Name = group.Name,
                    Description = group.Description,
                    Epoch = group.Epoch,
                    Labels = FromLabels(group.Labels),
                    Resources = resources.Count == 0 ? null : [.. resources]
                });
            }
            return new ManifestDto
            {
                SchemaVersion = hasExplicitXidFormat ? CollectionXidSchemaVersion : LocalizedReasonSchemaVersion,
                Generation = snapshot.Generation,
                RefreshGeneration = snapshot.RefreshGeneration,
                CanonicalViewGraphState = snapshot.CanonicalViewGraphState.IsNull
                    ? null
                    : Convert.ToBase64String(snapshot.CanonicalViewGraphState.Span.ToArray()),
                RegistryLabels = FromLabels(snapshot.Labels),
                Groups = groups.Count == 0 ? null : [.. groups],
                DependencyGraphs = dependencyGraphs.ToArray()
            };
        }

        private static bool HasQualifiedInputs(WotResource resource)
        {
            foreach (WotResource input in resource.CommittedInputs)
            {
                if (input.UsesCollectionQualifiedXid)
                {
                    return true;
                }
            }
            return false;
        }

        private static ResourceDto ToDto(
            WotResource resource, DependencyGraphWriter dependencyGraphs, bool hasExplicitXidFormat)
        {
            var versions = new VersionDto[resource.Versions.Length];
            for (int i = 0; i < resource.Versions.Length; i++)
            {
                versions[i] = ToDto(resource.Versions[i], dependencyGraphs);
            }
            return new ResourceDto
            {
                GroupId = resource.GroupId,
                ResourceId = resource.ResourceId,
                UsesCollectionQualifiedXid = hasExplicitXidFormat ? resource.UsesCollectionQualifiedXid : null,
                Kind = (int)resource.Kind,
                Name = resource.Name,
                Description = resource.Description,
                DefaultVersionId = resource.DefaultVersionId,
                DesiredVersionId = resource.DesiredVersionId,
                ActiveVersionId = resource.ActiveVersionId,
                CommittedVersion = resource.CommittedVersion is null
                    ? null : ToDto(resource.CommittedVersion, dependencyGraphs),
                CommittedInputs = resource.CommittedInputs.IsNull
                    ? null : resource.CommittedInputs.ConvertAll(
                        input => ToDto(input, dependencyGraphs, hasExplicitXidFormat)).ToArray(),
                Enabled = resource.Enabled,
                LoadState = (int)resource.LoadState,
                Epoch = resource.Epoch,
                RefreshGeneration = resource.RefreshGeneration,
                LastRefreshTime = FormatDate(resource.LastRefreshTime),
                MaterializedNodeCount = resource.MaterializedNodeCount,
                RootNodeId = resource.RootNodeId.IsNull ? null : resource.RootNodeId.ToString(),
                ThingId = resource.ThingId,
                AuthorityEstablished = WotRegistryIdentity.IsAbsoluteUri(resource.SourceId),
                Title = resource.Title,
                Diagnostics = resource.Diagnostics.IsDefaultOrEmpty
                    ? null
                    : System.Linq.Enumerable.ToArray(resource.Diagnostics),
                Versions = versions.Length == 0 ? null : versions,
                Labels = FromLabels(resource.MetaLabels),
                MetaCreatedAt = FormatDate(resource.MetaCreatedAt),
                MetaModifiedAt = FormatDate(resource.MetaModifiedAt)
            };
        }

        private static VersionDto ToDto(WotResourceVersion version, DependencyGraphWriter dependencyGraphs)
        {
            return new VersionDto
            {
                VersionId = version.VersionId,
                ContentType = version.ContentType,
                Format = version.Format,
                CreatedAt = FormatDate(version.CreatedAt),
                ModifiedAt = FormatDate(version.ModifiedAt),
                DigestHex = version.DigestHex,
                ContentLength = version.ContentLength,
                Epoch = version.Epoch,
                Labels = FromLabels(version.Labels),
                HasContent = version.HasContent,
                Validation = ToDto(version.Validation),
                DocumentId = version.DocumentId,
                Title = version.Title,
                BaseUri = version.BaseUri,
                ModelVersion = version.ModelVersion,
                Dependencies = ToDto(version.Dependencies),
                DependencySnapshot = ToDto(version.DependencySnapshot, dependencyGraphs),
                LastDependencyAttempt = ToDto(version.LastDependencyAttempt, dependencyGraphs)
            };
        }

        /// <summary>
        /// Converts a possibly-null DTO dictionary into the ordinally-ordered
        /// immutable label dictionary, defaulting to <see cref="WotLabels.Empty"/>.
        /// </summary>
        private static ImmutableSortedDictionary<string, string> ToLabels(
            Dictionary<string, string>? labels)
        {
            if (labels is null || labels.Count == 0)
            {
                return WotLabels.Empty;
            }
            return ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, labels);
        }

        /// <summary>
        /// Converts the immutable label dictionary into a plain
        /// <see cref="Dictionary{TKey, TValue}"/> for JSON serialization, or
        /// <c>null</c> when empty (kept out of the persisted document).
        /// </summary>
        private static Dictionary<string, string>? FromLabels(
            ImmutableSortedDictionary<string, string> labels)
        {
            return labels.Count == 0 ? null : new Dictionary<string, string>(labels);
        }

        private static DependenciesDto? ToDto(WotResourceDependencies? dependencies)
        {
            return dependencies is null ? null : new DependenciesDto
            {
                IndexVersion = WotResourceDependencies.CurrentIndexVersion,
                ContentDigest = WotContentDigest.ToHex(dependencies.ContentDigest),
                References = dependencies.References.ToList().Select(reference => new DependencyReferenceDto
                {
                    TargetUri = reference.TargetUri,
                    LookupUri = reference.LookupUri,
                    RefType = reference.RefType,
                    RequiresOrdering = reference.RequiresOrdering,
                    Lookup = reference.Lookup
                }).ToArray(),
                OwnedModelUris = dependencies.OwnedModelUris.ToArray(),
                RequiredModelUris = dependencies.RequiredModelUris.ToArray(),
                DefinedNodeIds = dependencies.DefinedNodeIds.ToArray(),
                DataTypeDefinitionIds = dependencies.DataTypeDefinitionIds.ToArray(),
                DataTypeDefinitionNames = dependencies.DataTypeDefinitionNames.ToArray(),
                Error = dependencies.Error
            };
        }

        private static WotResourceDependencies? FromDto(DependenciesDto? dto, string digestHex)
        {
            if (dto is null)
            {
                return null;
            }
            if (dto.ContentDigest != digestHex || dto.References is null ||
                dto.OwnedModelUris is null || dto.RequiredModelUris is null || dto.DefinedNodeIds is null ||
                dto.Error is null)
            {
                throw new InvalidDataException("Dependency metadata does not identify the exact Version content.");
            }
            if (dto.IndexVersion == 0)
            {
                return null;
            }
            if (dto.IndexVersion != WotResourceDependencies.CurrentIndexVersion || dto.DataTypeDefinitionIds is null ||
                dto.DataTypeDefinitionNames is null || dto.References.Any(reference =>
                    reference.Lookup is not (WotResourceReferenceLookup.Document or
                        WotResourceReferenceLookup.DataTypeName or WotResourceReferenceLookup.DataTypeNodeId)))
            {
                throw new InvalidDataException("Dependency metadata has an unsupported or incomplete index version.");
            }
            return new WotResourceDependencies(
                FromHexDigest(digestHex),
                dto.References.Select(reference => new WotResourceReference(
                    reference.TargetUri ?? throw new InvalidDataException("Missing dependency target."),
                    reference.LookupUri ?? throw new InvalidDataException("Missing contextual dependency identity."),
                    reference.RefType ?? throw new InvalidDataException("Missing dependency relation."),
                    reference.RequiresOrdering,
                    reference.Lookup)).ToArrayOf(),
                dto.OwnedModelUris.ToArrayOf(),
                dto.RequiredModelUris.ToArrayOf(),
                dto.DefinedNodeIds.ToArrayOf(),
                dto.Error,
                dto.DataTypeDefinitionIds.ToArrayOf(),
                dto.DataTypeDefinitionNames.ToArrayOf());
        }

        private static DependencySnapshotDto? ToDto(
            WotDependencySnapshot? snapshot, DependencyGraphWriter dependencyGraphs)
        {
            return snapshot is null ? null : new DependencySnapshotDto
            {
                SourceVersionId = snapshot.SourceVersionId,
                Generation = snapshot.Generation,
                RequestId = snapshot.RequestId,
                ResolvedAt = FormatDate(snapshot.ResolvedAt),
                IsCommitted = snapshot.IsCommitted,
                EffectiveInputDigest = snapshot.EffectiveInputDigest.Length == 0
                    ? string.Empty : WotContentDigest.ToHex(snapshot.EffectiveInputDigest),
                GraphIndex = dependencyGraphs.GetIndex(snapshot)
            };
        }

        private static DependencyGraphDto ToGraphDto(WotDependencySnapshot snapshot)
        {
            return new DependencyGraphDto
            {
                Edges = snapshot.Graph.Edges.ToList().Select(edge => new DependencyEdgeDto
                {
                    SourceXid = edge.SourceXid,
                    TargetHref = edge.TargetHref,
                    TargetXid = edge.TargetXid,
                    RefType = edge.RefType,
                    Resolved = edge.Resolved
                }).ToArray(),
                Targets = snapshot.Graph.Targets.ToList().Select(target => new DependencyTargetDto
                {
                    EdgeIndex = target.EdgeIndex,
                    OriginRegistry = target.OriginRegistry is null ? null : new RegistryOriginDto
                    {
                        OriginUri = target.OriginRegistry.OriginUri,
                        ServerUri = target.OriginRegistry.ServerUri,
                        RegistryNodeId = target.OriginRegistry.RegistryNodeId.IsNull
                            ? null : target.OriginRegistry.RegistryNodeId.ToString()
                    },
                    VersionXid = target.VersionXid,
                    DocumentUri = target.DocumentUri,
                    VersionNodeId = target.VersionNodeId.IsNull ? null : target.VersionNodeId.ToString(),
                    ContentDigest = WotContentDigest.ToHex(target.ContentDigest)
                }).ToArray()
            };
        }

        private static WotDependencySnapshot? FromDto(
            DependencySnapshotDto? dto, string versionId, bool committed, DependencyGraphReader dependencyGraphs)
        {
            if (dto is null)
            {
                return null;
            }
            if (dto.SourceVersionId != versionId || dto.RequestId is null ||
                string.IsNullOrEmpty(dto.ResolvedAt) || dto.IsCommitted != committed ||
                dto.EffectiveInputDigest is null ||
                ((committed || dto.EffectiveInputDigest.Length != 0) && !IsSha256Hex(dto.EffectiveInputDigest)))
            {
                throw new InvalidDataException("A dependency observation does not identify its exact Version state.");
            }
            try
            {
                WotDependencySnapshot.ValidatedGraph graph = dependencyGraphs.Read(dto);
                return new WotDependencySnapshot(
                    versionId, dto.Generation, dto.RequestId, ParseDate(dto.ResolvedAt), dto.IsCommitted,
                    dto.EffectiveInputDigest.Length == 0 ? ByteString.Empty : FromHexDigest(dto.EffectiveInputDigest),
                    graph);
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException)
            {
                throw new InvalidDataException("The persisted dependency observation is invalid.", exception);
            }
        }

        private static WotDependencyTargetPin FromDto(DependencyTargetDto dto)
        {
            if (dto.VersionXid is null || dto.DocumentUri is null ||
                dto.ContentDigest is null || !IsSha256Hex(dto.ContentDigest))
            {
                throw new InvalidDataException("A dependency target is missing its exact content pin.");
            }
            WotRegistryOrigin? origin = null;
            if (dto.OriginRegistry is { } source)
            {
                if (source.OriginUri is null || source.ServerUri is null)
                {
                    throw new InvalidDataException("The dependency target registry origin is incomplete.");
                }
                origin = new WotRegistryOrigin(
                    source.OriginUri, source.ServerUri, ParseDependencyNodeId(source.RegistryNodeId));
            }
            return new WotDependencyTargetPin(
                dto.EdgeIndex, origin, dto.VersionXid, dto.DocumentUri,
                ParseDependencyNodeId(dto.VersionNodeId), FromHexDigest(dto.ContentDigest));
        }

        private static ExpandedNodeId ParseDependencyNodeId(string? value)
        {
            if (value is null)
            {
                return ExpandedNodeId.Null;
            }
            if (!ExpandedNodeId.TryParse(value, out ExpandedNodeId nodeId))
            {
                throw new InvalidDataException("A dependency observation contains an invalid portable NodeId.");
            }
            return nodeId;
        }

        private static ValidationDto? ToDto(WoTValidationOutcomeDataType? validation)
        {
            if (validation is null)
            {
                return null;
            }
            return new ValidationDto
            {
                FormatValidated = validation.FormatValidated,
                FormatOutcome = (int)validation.FormatOutcome,
                FormatReason = validation.FormatReason.Text,
                FormatReasonLocale = validation.FormatReason.Locale,
                CompatibilityValidated = validation.CompatibilityValidated,
                CompatibilityOutcome = (int)validation.CompatibilityOutcome,
                CompatibilityReason = validation.CompatibilityReason.Text,
                CompatibilityReasonLocale = validation.CompatibilityReason.Locale,
                CompatibilityPolicy = validation.CompatibilityPolicy,
                ValidatedAt = FormatDate(validation.ValidatedAt.ToDateTime()),
                VocabularyVersion = validation.VocabularyVersion
            };
        }

        private static WoTValidationOutcomeDataType? FromDto(ValidationDto? dto)
        {
            if (dto is null)
            {
                return null;
            }
            return new WoTValidationOutcomeDataType
            {
                FormatValidated = dto.FormatValidated,
                FormatOutcome = (WoTOutcomeEnum)dto.FormatOutcome,
                FormatReason = new LocalizedText(dto.FormatReasonLocale, dto.FormatReason),
                CompatibilityValidated = dto.CompatibilityValidated,
                CompatibilityOutcome = (WoTOutcomeEnum)dto.CompatibilityOutcome,
                CompatibilityReason = new LocalizedText(dto.CompatibilityReasonLocale, dto.CompatibilityReason),
                CompatibilityPolicy = dto.CompatibilityPolicy,
                ValidatedAt = ParseDate(dto.ValidatedAt),
                VocabularyVersion = dto.VocabularyVersion
            };
        }

        private string BlobPath(string digestHex)
        {
            return Path.Combine(m_blobsFolder, digestHex + ".bin");
        }

        private async ValueTask<StorageLock> AcquireStorageLockAsync(
            CancellationToken cancellationToken,
            bool writeIntent = true)
        {
            if (writeIntent)
            {
                EnsureRootDirectoryDurable();
            }
            else if (!Directory.Exists(m_root) || !File.Exists(m_lockPath))
            {
                throw new InvalidOperationException("The loaded registry storage root is no longer present.");
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    FileStream? lockStream = null;
                    try
                    {
                        lockStream = new FileStream(
                            m_lockPath,
                            writeIntent ? FileMode.OpenOrCreate : FileMode.Open,
                            FileAccess.ReadWrite,
                            FileShare.None,
                            bufferSize: 1,
                            FileOptions.None);
                        var storageLock = new StorageLock(lockStream);
                        lockStream = null;
                        return storageLock;
                    }
                    finally
                    {
                        lockStream?.Dispose();
                    }
                }
                catch (IOException ex) when (IsLockContention(ex))
                {
                }
                await Task.Delay(s_lockRetryDelay, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private void EnsureRootDirectoryDurable()
        {
            string[] durabilityPath = m_rootDurabilityPath ??=
                BuildRootDurabilityPath();
            foreach (string path in durabilityPath)
            {
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }
                DirectoryInfo? parent = Directory.GetParent(path);
                if (parent is null)
                {
                    continue;
                }
                SyncDirectory(
                    parent.FullName,
                    DirectorySyncPhase.RootComponentParent);
            }
        }

        private string[] BuildRootDurabilityPath()
        {
            var components = new Stack<string>();
            var current = new DirectoryInfo(m_root);
            while (current is not null && !current.Exists)
            {
                components.Push(current.FullName);
                current = current.Parent;
            }
            if (current is null)
            {
                throw new IOException(
                    $"No existing ancestor was found for registry root '{m_root}'.");
            }

            var durabilityPath = new List<string>(components.Count + 1)
            {
                current.FullName
            };
            while (components.Count > 0)
            {
                durabilityPath.Add(components.Pop());
            }
            return [.. durabilityPath];
        }

        private static bool IsLockContention(IOException exception)
        {
            int error = exception.HResult & 0xffff;
            // Unix contention may surface as errno or the mapped Win32 sharing code.
            return error is 4 or 11 or 13 or 16 or 32 or 33 or 35;
        }

        /// <summary>
        /// Streams the document stored under <paramref name="expectedDigest"/>
        /// and verifies that its content hashes to that digest, returning its
        /// length.
        /// </summary>
        /// <remarks>
        /// Content addressing is only an integrity guarantee if something
        /// checks it. Comparing the recorded length alone would accept a blob
        /// whose bytes were altered without changing its size, and would not
        /// notice a blob that cannot be read at all, because a length can be
        /// taken from a directory entry without opening the file. The digest is
        /// computed incrementally over streamed chunks so that verifying a
        /// document never requires holding it in memory - which is the point of
        /// keeping bytes out of the snapshot in the first place.
        /// </remarks>
        /// <exception cref="InvalidDataException">
        /// A referenced blob is missing or its digest does not match.
        /// </exception>
        /// <exception cref="IOException">
        /// A blob cannot be read completely from the resource store.
        /// </exception>
        private async ValueTask<long> VerifyBlobFromResourceStoreAsync(
            string expectedDigest,
            string manifestRole,
            CancellationToken cancellationToken)
        {
            long length = await ResourceStore.GetLengthAsync(expectedDigest, cancellationToken)
                .ConfigureAwait(false);
            return await VerifyBlobContentsAsync(
                expectedDigest,
                manifestRole,
                length,
                (offset, count, ct) => ResourceStore.ReadAsync(expectedDigest, offset, count, ct),
                cancellationToken).ConfigureAwait(false);
        }

        private static async ValueTask<long> VerifyBlobContentsAsync(
            string expectedDigest,
            string manifestRole,
            long length,
            Func<long, int, CancellationToken, ValueTask<ByteString>> readAsync,
            CancellationToken cancellationToken)
        {
            if (length < 0)
            {
                throw new InvalidDataException(
                    $"WoT registry document '{expectedDigest}' referenced by the {manifestRole} " +
                    "is missing.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long offset = 0;
            while (offset < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int take = (int)Math.Min(BlobVerifyChunkSize, length - offset);
                ByteString chunk;
                try
                {
                    chunk = await readAsync(offset, take, cancellationToken).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new IOException(
                        $"Access to WoT registry blob '{expectedDigest}' referenced by " +
                        $"the {manifestRole} was denied. The registry was left unchanged.",
                        ex);
                }
                catch (IOException ex)
                {
                    throw new IOException(
                        $"WoT registry blob '{expectedDigest}' referenced by the " +
                        $"{manifestRole} could not be read. The registry was left unchanged.",
                        ex);
                }
                if (chunk.IsNull || chunk.Length == 0 || chunk.Length > take)
                {
                    throw new InvalidDataException(
                        $"WoT registry document '{expectedDigest}' referenced by the " +
                        $"{manifestRole} ended after {offset} of {length} bytes.");
                }
                AppendToHash(hash, chunk);
                offset += chunk.Length;
            }

            string actualDigest = WotContentDigest.ToHex(hash.GetHashAndReset());
            if (!string.Equals(expectedDigest, actualDigest, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"WoT registry blob '{expectedDigest}' has SHA-256 '{actualDigest}', " +
                    $"but the {manifestRole} requires '{expectedDigest}'; its content " +
                    $"hashes to '{actualDigest}'. The registry was left unchanged.");
            }
            return length;
        }

        private static void AppendToHash(IncrementalHash hash, ByteString chunk)
        {
#if NETFRAMEWORK
            hash.AppendData(chunk.Span.ToArray());
#else
            hash.AppendData(chunk.Span);
#endif
        }

        private static bool IsSha256Hex(string? value)
        {
            if (value?.Length != Sha256HexLength)
            {
                return false;
            }
            foreach (char character in value)
            {
                if (character is not ((>= '0' and <= '9') or
                    (>= 'a' and <= 'f') or
                    (>= 'A' and <= 'F')))
                {
                    return false;
                }
            }
            return true;
        }

        private static ByteString FromHexDigest(string digestHex)
        {
            byte[] bytes = new byte[Sha256HexLength / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                // TODO: the span overload of byte.Parse is only available on
                // .NET Core; this project also targets net48, where the
                // string overload is the portable equivalent. Revisit if the
                // minimum TFM floor is ever raised to drop those targets.
#pragma warning disable CA1846
                bytes[i] = byte.Parse(
                    digestHex.Substring(i * 2, 2),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture);
#pragma warning restore CA1846
            }
            return ByteString.From(bytes);
        }

        private static void ValidateSegment(string value, string description)
        {
            if (WotRegistryIdentity.IsIdentifier(value))
            {
                return;
            }
            string normalized;
            try
            {
                normalized = WotRegistryService.NormalizeSegment(value, description);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException(
                    $"WoT registry {description} '{value}' is not segment-safe.",
                    ex);
            }
            if (!string.Equals(value, normalized, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"WoT registry {description} '{value}' is not segment-safe.");
            }
        }

        private static void ValidateVersionId(string value)
        {
            if (WotRegistryService.IsValidExplicitVersionId(value))
            {
                return;
            }
            try
            {
                if (string.Equals(
                    value,
                    WotRegistryService.NormalizeSegment(value, "version id"),
                    StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
            }
            throw new InvalidDataException(
                $"WoT registry version id '{value}' is not segment-safe.");
        }

        private async ValueTask RollbackPristinePreSwitchFailureAsync(
            WotRegistrySnapshot intendedSnapshot,
            PristineCommitArtifacts? artifacts,
            Exception persistenceFailure)
        {
            if (artifacts is null)
            {
                return;
            }

            try
            {
                await RollbackPristinePreSwitchArtifactsAsync(artifacts)
                    .ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
                when (IsConfirmedPreSwitchFailure(cleanupFailure))
            {
                throw CreatePristineRollbackIndeterminate(
                    intendedSnapshot,
                    persistenceFailure,
                    cleanupFailure);
            }
        }

        private async ValueTask RollbackPristinePreSwitchArtifactsAsync(
            PristineCommitArtifacts artifacts)
        {
            if (!ValidatePristinePreSwitchArtifacts(artifacts))
            {
                return;
            }

            string rollbackMarker = Path.Combine(
                m_root,
                ManifestFile + ".rollback-" + Guid.NewGuid().ToString("N"));
            byte[] markerBytes = [];
            await WriteThroughAsync(
                    rollbackMarker,
                    markerBytes,
                    CancellationToken.None,
                    artifacts.TrackFile)
                .ConfigureAwait(false);
            SyncDirectory(
                m_root,
                DirectorySyncPhase.RootAfterPristineRollbackMarker);

            foreach (string path in artifacts.Files
                .Where(path => !PathsEqual(path, rollbackMarker))
                .OrderBy(path => path, s_fileSystemPathComparer))
            {
                if (Directory.Exists(path))
                {
                    throw new InvalidDataException(
                        $"Pristine WoT registry rollback artifact '{path}' changed " +
                        "from a file to a directory.");
                }
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            if (Directory.Exists(m_blobsFolder))
            {
                string[] remaining = Directory.GetFileSystemEntries(m_blobsFolder);
                if (remaining.Length != 0)
                {
                    throw new InvalidDataException(
                        "The pristine WoT registry blob directory acquired unknown " +
                        $"artifacts during rollback: {string.Join(", ", remaining)}.");
                }
                SyncDirectory(
                    m_blobsFolder,
                    DirectorySyncPhase.BlobsAfterPristineRollback);
                Directory.Delete(m_blobsFolder);
            }
            SyncDirectory(
                m_root,
                DirectorySyncPhase.RootAfterPristineRollback);

            await RemovePristineRollbackMarkerAsync(rollbackMarker, markerBytes)
                .ConfigureAwait(false);
        }

        private bool ValidatePristinePreSwitchArtifacts(
            PristineCommitArtifacts artifacts)
        {
            bool foundArtifacts = false;
            foreach (string path in FindRecoveryArtifacts())
            {
                if (PathsEqual(path, m_blobsFolder))
                {
                    if (!artifacts.OwnsBlobsDirectory || !Directory.Exists(path))
                    {
                        throw new InvalidDataException(
                            $"Unexpected WoT registry artifact '{path}' prevents " +
                            "a proven pristine rollback.");
                    }
                    foundArtifacts = true;
                    continue;
                }
                if (!artifacts.OwnsFile(path))
                {
                    throw new InvalidDataException(
                        $"Unknown WoT registry artifact '{path}' prevents a proven " +
                        "pristine rollback.");
                }
                ValidateOwnedRollbackFile(path);
                foundArtifacts = true;
            }

            if (Directory.Exists(m_blobsFolder))
            {
                foreach (string path in Directory.GetFileSystemEntries(m_blobsFolder))
                {
                    if (!artifacts.OwnsFile(path))
                    {
                        throw new InvalidDataException(
                            $"Unknown WoT registry blob artifact '{path}' prevents a " +
                            "proven pristine rollback.");
                    }
                    ValidateOwnedRollbackFile(path);
                }
            }
            return foundArtifacts;
        }

        private static void ValidateOwnedRollbackFile(string path)
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new InvalidDataException(
                    $"Pristine WoT registry rollback artifact '{path}' is not a " +
                    "regular file.");
            }
        }

        private async ValueTask RemovePristineRollbackMarkerAsync(
            string rollbackMarker,
            byte[] markerBytes)
        {
            try
            {
                File.Delete(rollbackMarker);
                SyncDirectory(
                    m_root,
                    DirectorySyncPhase.RootAfterPristineRollbackMarkerRemoval);
            }
            catch (Exception cleanupFailure)
                when (IsConfirmedPreSwitchFailure(cleanupFailure))
            {
                throw await PreservePristineRollbackMarkerAsync(
                        rollbackMarker,
                        markerBytes,
                        cleanupFailure)
                    .ConfigureAwait(false);
            }
        }

        private async ValueTask<IOException> PreservePristineRollbackMarkerAsync(
            string rollbackMarker,
            byte[] markerBytes,
            Exception cleanupFailure)
        {
            try
            {
                if (!File.Exists(rollbackMarker))
                {
                    await WriteThroughAsync(
                            rollbackMarker,
                            markerBytes,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                SyncDirectory(
                    m_root,
                    DirectorySyncPhase.RootAfterPristineRollbackMarker);
                return new IOException(
                    "The pristine WoT registry rollback marker could not be " +
                    "durably removed and was retained.",
                    cleanupFailure);
            }
            catch (Exception retentionFailure)
                when (IsConfirmedPreSwitchFailure(retentionFailure))
            {
                return CreateRollbackMarkerRetentionFailure(
                    cleanupFailure,
                    retentionFailure);
            }
        }

        private static IOException CreateRollbackMarkerRetentionFailure(
            Exception cleanupFailure,
            Exception retentionFailure)
        {
            return new IOException(
                "The pristine WoT registry rollback marker could neither be " +
                "durably removed nor retained.",
                new AggregateException(cleanupFailure, retentionFailure));
        }

        private WotRegistryCommitIndeterminateException
            CreatePristineRollbackIndeterminate(
                WotRegistrySnapshot intendedSnapshot,
                Exception persistenceFailure,
                Exception cleanupFailure)
        {
            m_expectedManifest = null;
            m_expectedGeneration = null;
            return new WotRegistryCommitIndeterminateException(
                intendedSnapshot,
                persistenceFailure,
                new IOException(
                    "The confirmed pre-switch failure occurred on a pristine WoT " +
                    "registry, but rollback could not be proven durable. Any remaining " +
                    "store-owned artifacts were retained for fail-closed recovery. " +
                    $"Cleanup failure: {cleanupFailure.Message}",
                    cleanupFailure));
        }

        private static bool PathsEqual(string left, string right)
        {
            return s_fileSystemPathComparer.Equals(left, right);
        }

        private static bool IsConfirmedPreSwitchFailure(Exception exception)
        {
            return exception is OperationCanceledException or
                UnauthorizedAccessException or InvalidDataException or IOException;
        }

        /// <summary>
        /// Copies every blob the snapshot references from the staging area into
        /// the blob directory, and returns the keys promoted so the caller can
        /// unstage them once the commit succeeds.
        /// </summary>
        /// <remarks>
        /// Content addressing makes a matching blob immutable, so a digest
        /// already present in the blob directory is left alone rather than
        /// rewritten. Promotion goes through <see cref="EnsureBlobAsync"/> so
        /// that a corrupted or unwritable existing blob is reported exactly as
        /// it is on every other path into the blob directory.
        /// </remarks>
        /// <exception cref="InvalidDataException">
        /// A referenced staged or committed blob fails verification.
        /// </exception>
        private async ValueTask<List<string>> PromoteStagedBlobsAsync(
            WotRegistrySnapshot snapshot,
            PristineCommitArtifacts? pristineArtifacts,
            CancellationToken cancellationToken)
        {
            var promoted = new List<string>();
            if (m_stagedStore is null)
            {
                return promoted;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (WotResource resource in snapshot.AllResources())
            {
                foreach (WotResourceVersion version in resource.RetainedVersions)
                {
                    if (!version.HasContent)
                    {
                        continue;
                    }
                    string digestHex = version.DigestHex;
                    if (!seen.Add(digestHex))
                    {
                        continue;
                    }
                    if (await m_stagedStore
                            .IsCommittedAsync(digestHex, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        continue;
                    }
                    ByteString staged = await m_stagedStore
                        .ReadStagedAsync(digestHex, cancellationToken)
                        .ConfigureAwait(false);
                    if (staged.IsNull)
                    {
                        throw new InvalidDataException(
                            $"WoT registry blob '{digestHex}' referenced by the intended " +
                            "snapshot manifest is missing.");
                    }
                    await EnsureBlobAsync(
                            BlobPath(digestHex),
                            staged.ToArray(),
                            digestHex,
                            pristineArtifacts,
                            cancellationToken)
                        .ConfigureAwait(false);
                    promoted.Add(digestHex);
                }
            }
            return promoted;
        }

        /// <summary>
        /// Removes the staged copies of blobs that a successful commit promoted.
        /// A failure here costs disk space and nothing else, because a staged
        /// entry no manifest names can never be read.
        /// </summary>
        private async ValueTask SweepPromotedStagingAsync(
            List<string> promoted,
            CancellationToken cancellationToken)
        {
            if (m_stagedStore is null || promoted.Count == 0)
            {
                return;
            }
            try
            {
                await m_stagedStore.UnstageAsync(promoted, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException)
            {
                // Orphaned staging entries are inert. Losing the sweep must not
                // turn a committed generation into a reported failure.
            }
        }

        private static async ValueTask EnsureBlobAsync(
            string path,
            byte[] content,
            string expectedDigest,
            PristineCommitArtifacts? pristineArtifacts,
            CancellationToken cancellationToken)
        {
            try
            {
                byte[] existing = await ReadAllBytesAsync(path, cancellationToken)
                    .ConfigureAwait(false);
                string existingDigest = WotContentDigest.ToHex(
                    WotContentDigest.Compute(existing));
                if (!string.Equals(
                    expectedDigest, existingDigest, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Existing WoT registry blob '{path}' has SHA-256 " +
                        $"'{existingDigest}', not '{expectedDigest}'.");
                }
                return;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(
                    $"Access to existing WoT registry blob '{path}' was denied.",
                    ex);
            }
            catch (IOException ex)
            {
                throw new IOException(
                    $"Unable to validate existing WoT registry blob '{path}'.",
                    ex);
            }

            await DurableWriteAsync(
                    path,
                    content,
                    pristineArtifacts,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        private static async ValueTask<bool> ResourceStoreBlobMatchesAsync(
            IXRegistryResourceStore resourceStore,
            string resourceKey,
            byte[] expected,
            CancellationToken cancellationToken)
        {
            long length = await resourceStore.GetLengthAsync(resourceKey, cancellationToken)
                .ConfigureAwait(false);
            if (length != expected.Length || length < 0 || length > int.MaxValue)
            {
                return false;
            }

            ByteString existing = await resourceStore
                .ReadAsync(resourceKey, 0, (int)length, cancellationToken)
                .ConfigureAwait(false);
            if (existing.IsNull || existing.Length != expected.Length)
            {
                return false;
            }

            return string.Equals(
                resourceKey,
                WotContentDigest.ToHex(WotContentDigest.Compute(existing.Span)),
                StringComparison.Ordinal);
        }

        private static async ValueTask DurableWriteAsync(
            string path,
            byte[] bytes,
            PristineCommitArtifacts? pristineArtifacts,
            CancellationToken cancellationToken)
        {
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            bool moved = false;
            try
            {
                await WriteThroughAsync(
                        tmp,
                        bytes,
                        cancellationToken,
                        pristineArtifacts is null
                            ? null
                            : pristineArtifacts.TrackFile)
                    .ConfigureAwait(false);
                File.Move(tmp, path);
                pristineArtifacts?.TrackFile(path);
                moved = true;
            }
            finally
            {
                if (!moved)
                {
                    TryDelete(tmp);
                }
            }
        }

        private async ValueTask<string?> AtomicReplaceManifestAsync(
            WotRegistrySnapshot intendedSnapshot,
            byte[] bytes,
            ManifestStamp intendedStamp,
            ManifestStamp expectedStamp,
            long expectedGeneration,
            PristineCommitArtifacts? pristineArtifacts,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null,
            Action? beforePristineRollback = null)
        {
            string path = Path.Combine(m_root, ManifestFile);
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            string? replaceBackupPath = null;
            bool preserveTemporary = false;
            try
            {
                try
                {
                    await WriteThroughAsync(
                            tmp,
                            bytes,
                            cancellationToken,
                            pristineArtifacts is null
                                ? null
                                : pristineArtifacts.TrackFile)
                        .ConfigureAwait(false);
                    SyncDirectory(
                        m_root,
                        DirectorySyncPhase.RootAfterManifestStaging);
                }
                catch (Exception failure)
                    when (pristineArtifacts is not null &&
                        IsConfirmedPreSwitchFailure(failure))
                {
                    preserveTemporary = true;
                    beforePristineRollback?.Invoke();
                    await RollbackPristinePreSwitchFailureAsync(
                            intendedSnapshot,
                            pristineArtifacts,
                            failure)
                        .ConfigureAwait(false);
                    throw;
                }
                if (expectedStamp.Exists)
                {
                    replaceBackupPath =
                        path + ".replace-backup-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        if (m_manifestReplace is null)
                        {
                            File.Replace(tmp, path, replaceBackupPath);
                        }
                        else
                        {
                            m_manifestReplace(tmp, path, replaceBackupPath);
                        }
                    }
                    catch (Exception replaceFailure)
                    {
                        // ReplaceFile can report failure after moving either source
                        // or destination. Preserve every artifact and classify only
                        // from validated disk state while the root lock is held.
                        preserveTemporary = true;
                        await ResolveReplaceFailureAsync(
                                intendedSnapshot,
                                bytes,
                                intendedStamp,
                                expectedStamp,
                                expectedGeneration,
                                tmp,
                                replaceBackupPath,
                                replaceFailure,
                                evidence)
                            .ConfigureAwait(false);
                        throw;
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
                preserveTemporary = true;
                return replaceBackupPath;
            }
            finally
            {
                if (!preserveTemporary)
                {
                    TryDelete(tmp);
                }
            }
        }

        private async ValueTask ResolveReplaceFailureAsync(
            WotRegistrySnapshot intendedSnapshot,
            byte[] intendedManifestBytes,
            ManifestStamp intendedStamp,
            ManifestStamp expectedStamp,
            long expectedGeneration,
            string temporaryManifestPath,
            string replaceBackupPath,
            Exception replaceFailure,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null)
        {
            ManifestCandidate primary = await InspectManifestCandidateAsync(
                    Path.Combine(m_root, ManifestFile),
                    "primary manifest",
                    evidence)
                .ConfigureAwait(false);
            ManifestCandidate temporary = await InspectManifestCandidateAsync(
                    temporaryManifestPath,
                    "staged manifest",
                    evidence)
                .ConfigureAwait(false);
            ManifestCandidate backup = await InspectManifestCandidateAsync(
                    replaceBackupPath,
                    "replace backup manifest",
                    evidence)
                .ConfigureAwait(false);

            if (MatchesIntended(
                primary,
                intendedSnapshot.Generation,
                intendedStamp,
                intendedManifestBytes))
            {
                LoadedGeneration committed = primary.Generation!;
                m_expectedManifest = committed.Stamp;
                m_expectedGeneration = committed.Snapshot.Generation;
                throw new WotRegistryCommitDurabilityUncertainException(
                    committed.Snapshot,
                    replaceFailure);
            }

            if (MatchesGeneration(primary, expectedGeneration, expectedStamp) &&
                MatchesIntended(
                    temporary,
                    intendedSnapshot.Generation,
                    intendedStamp,
                    intendedManifestBytes))
            {
                m_expectedManifest = expectedStamp;
                m_expectedGeneration = expectedGeneration;
                throw new WotRegistryCommitNotCommittedException(
                    intendedSnapshot,
                    replaceFailure,
                    temporaryManifestPath);
            }

            m_expectedManifest = null;
            m_expectedGeneration = null;
            throw new WotRegistryCommitIndeterminateException(
                intendedSnapshot,
                replaceFailure,
                new InvalidDataException(
                    "Unable to establish the result of the manifest replacement. " +
                    $"{primary.Describe()}; {temporary.Describe()}; {backup.Describe()}."));
        }

        private async ValueTask<ManifestCandidate> InspectManifestCandidateAsync(
            string path,
            string role,
            IReadOnlyDictionary<string, ContentEvidence>? evidence = null)
        {
            try
            {
                LoadedGeneration? generation = await ReadGenerationAsync(
                        path,
                        role,
                        CancellationToken.None,
                        evidence)
                    .ConfigureAwait(false);
                return generation is null
                    ? ManifestCandidate.Missing(path, role)
                    : ManifestCandidate.Valid(path, role, generation);
            }
            catch (Exception validationFailure)
            {
                return ManifestCandidate.Invalid(path, role, validationFailure);
            }
        }

        private static bool MatchesGeneration(
            ManifestCandidate candidate,
            long generation,
            ManifestStamp stamp)
        {
            return candidate.Generation is { } loaded &&
                loaded.Snapshot.Generation == generation &&
                loaded.Stamp.Equals(stamp);
        }

        private static bool MatchesIntended(
            ManifestCandidate candidate,
            long generation,
            ManifestStamp stamp,
            byte[] manifestBytes)
        {
            return MatchesGeneration(candidate, generation, stamp) &&
                candidate.Generation!.ManifestBytes.AsSpan().SequenceEqual(manifestBytes);
        }

        private static async ValueTask WriteThroughAsync(
            string path,
            byte[] bytes,
            CancellationToken cancellationToken,
            Action<string>? fileCreated = null)
        {
            // FileOptions.WriteThrough bypasses the OS write cache so the bytes
            // reach stable storage before the handle closes; this preserves the
            // "blobs durable before manifest switch" ordering the commit relies on.
            using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough | FileOptions.Asynchronous);
            fileCreated?.Invoke(path);
#if NET
            await stream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
#else
            await stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
#endif
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        private void SyncDirectory(string path, DirectorySyncPhase phase)
        {
            m_directorySyncFailureInjector?.Invoke(phase);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                using SafeFileHandle handle = CreateFileW(
                    path,
                    GenericWrite,
                    FileShareRead | FileShareWrite | FileShareDelete,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics,
                    IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    throw new IOException(
                        $"Unable to open WoT registry directory '{path}' for a " +
                        "durability flush.",
                        new Win32Exception(error));
                }
                if (!FlushFileBuffers(handle))
                {
                    int error = Marshal.GetLastWin32Error();
                    throw new IOException(
                        $"Unable to durably synchronize WoT registry directory '{path}'.",
                        new Win32Exception(error));
                }
                return;
            }

            byte[] utf8Path = System.Text.Encoding.UTF8.GetBytes(path + "\0");
            using SafeUnixDirectoryHandle directory =
                OpenUnixDirectory(utf8Path, OpenReadOnly);
            if (directory.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                throw new IOException(
                    $"Unable to open WoT registry directory '{path}' for a " +
                    "durability flush.",
                    new Win32Exception(error));
            }
            if (Fsync(directory) != 0)
            {
                int error = Marshal.GetLastWin32Error();
                throw new IOException(
                    $"Unable to durably synchronize WoT registry directory '{path}'.",
                    new Win32Exception(error));
            }
        }

        private static async ValueTask<byte[]> ReadAllBytesAsync(
            string path,
            CancellationToken cancellationToken)
        {
#if NET
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
#else
            await Task.CompletedTask.ConfigureAwait(false);
            return File.ReadAllBytes(path);
#endif
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static string FormatDate(DateTime value)
        {
            return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        private static DateTime ParseDate(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return DateTime.MinValue;
            }
            return DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTime parsed)
                ? parsed
                : DateTime.MinValue;
        }

        private static NodeId ParseNodeId(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return NodeId.Null;
            }
            try
            {
                return NodeId.Parse(value);
            }
            catch (ServiceResultException)
            {
                return NodeId.Null;
            }
        }

        [DllImport(
            "kernel32.dll",
            EntryPoint = "CreateFileW",
            ExactSpelling = true,
            CharSet = CharSet.Unicode,
            SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport(
            "kernel32.dll",
            EntryPoint = "FlushFileBuffers",
            ExactSpelling = true,
            SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(SafeFileHandle file);

        [DllImport(
            "libc",
            EntryPoint = "open",
            ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl,
            SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static extern SafeUnixDirectoryHandle OpenUnixDirectory(
            [In] byte[] path,
            int flags);

        [DllImport(
            "libc",
            EntryPoint = "fsync",
            CallingConvention = CallingConvention.Cdecl,
            SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static extern int Fsync(SafeUnixDirectoryHandle file);

        [DllImport(
            "libc",
            EntryPoint = "close",
            CallingConvention = CallingConvention.Cdecl,
            SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static extern int CloseUnix(IntPtr file);

        /// <summary>
        /// Identifies the file-system durability barrier reached while committing a manifest.
        /// </summary>
        internal enum DirectorySyncPhase
        {
            /// <summary>
            /// The parent directory for a created root path component is being flushed.
            /// </summary>
            RootComponentParent,

            /// <summary>
            /// Blob content has been written and is being flushed before the manifest switch.
            /// </summary>
            BlobsBeforeManifest,

            /// <summary>
            /// The registry root is being flushed before replacing the primary manifest.
            /// </summary>
            RootBeforeManifest,

            /// <summary>
            /// The registry root is being flushed after staging the replacement manifest.
            /// </summary>
            RootAfterManifestStaging,

            /// <summary>
            /// The registry root is being flushed after the primary manifest replacement.
            /// </summary>
            RootAfterManifest,

            /// <summary>
            /// The registry root is being flushed after writing the pristine rollback marker.
            /// </summary>
            RootAfterPristineRollbackMarker,

            /// <summary>
            /// Blob content is being flushed after restoring a pristine generation.
            /// </summary>
            BlobsAfterPristineRollback,

            /// <summary>
            /// The registry root is being flushed after restoring pristine content.
            /// </summary>
            RootAfterPristineRollback,

            /// <summary>
            /// The registry root is being flushed after removing the pristine rollback marker.
            /// </summary>
            RootAfterPristineRollbackMarkerRemoval
        }

        private sealed class PristineCommitArtifacts
        {
            public PristineCommitArtifacts()
            {
                Files = new HashSet<string>(s_fileSystemPathComparer);
            }

            public bool OwnsBlobsDirectory { get; private set; }

            public HashSet<string> Files { get; }

            public void ClaimBlobsDirectory()
            {
                OwnsBlobsDirectory = true;
            }

            public bool OwnsFile(string path)
            {
                return Files.Contains(path);
            }

            public void TrackFile(string path)
            {
                Files.Add(path);
            }
        }

        private sealed class StorageLock : IDisposable
        {
            public StorageLock(FileStream stream)
            {
                m_stream = stream;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref m_stream, null)?.Dispose();
            }

            private FileStream? m_stream;
        }

        private sealed class SafeUnixDirectoryHandle : SafeHandleMinusOneIsInvalid
        {
            private SafeUnixDirectoryHandle()
                : base(ownsHandle: true)
            {
            }

            protected override bool ReleaseHandle()
            {
                return CloseUnix(handle) == 0;
            }
        }

        private sealed class LoadedGeneration
        {
            public LoadedGeneration(
                WotRegistrySnapshot snapshot,
                ManifestStamp stamp,
                byte[] manifestBytes)
            {
                Snapshot = snapshot;
                Stamp = stamp;
                ManifestBytes = manifestBytes;
            }

            public WotRegistrySnapshot Snapshot { get; }

            public ManifestStamp Stamp { get; }

            public byte[] ManifestBytes { get; }
        }

        private sealed class ValidatedCommit
        {
            public ValidatedCommit(
                byte[] manifestBytes,
                ManifestStamp stamp,
                Dictionary<string, byte[]> blobs)
            {
                ManifestBytes = manifestBytes;
                Stamp = stamp;
                Blobs = blobs;
            }

            public byte[] ManifestBytes { get; }

            public ManifestStamp Stamp { get; }

            public Dictionary<string, byte[]> Blobs { get; }
        }

        private sealed class ManifestCandidate
        {
            private ManifestCandidate(
                string path,
                string role,
                LoadedGeneration? generation,
                Exception? failure)
            {
                Path = path;
                Role = role;
                Generation = generation;
                Failure = failure;
            }

            public string Path { get; }

            public string Role { get; }

            public LoadedGeneration? Generation { get; }

            public Exception? Failure { get; }

            public static ManifestCandidate Missing(string path, string role)
            {
                return new ManifestCandidate(path, role, generation: null, failure: null);
            }

            public static ManifestCandidate Valid(
                string path,
                string role,
                LoadedGeneration generation)
            {
                return new ManifestCandidate(path, role, generation, failure: null);
            }

            public static ManifestCandidate Invalid(
                string path,
                string role,
                Exception failure)
            {
                return new ManifestCandidate(path, role, generation: null, failure);
            }

            public string Describe()
            {
                if (Generation is { } generation)
                {
                    return $"{Role} '{Path}' is valid ({generation.Stamp})";
                }
                if (Failure is { } failure)
                {
                    return $"{Role} '{Path}' is invalid ({failure.Message})";
                }
                return $"{Role} '{Path}' is absent";
            }
        }

        private readonly struct ManifestStamp : IEquatable<ManifestStamp>
        {
            public ManifestStamp(bool exists, long generation, string digestHex)
            {
                Exists = exists;
                Generation = generation;
                DigestHex = digestHex;
            }

            public static ManifestStamp Absent => new(
                exists: false,
                generation: 0,
                digestHex: string.Empty);

            public bool Exists { get; }

            public long Generation { get; }

            public string DigestHex { get; }

            public bool Equals(ManifestStamp other)
            {
                return Exists == other.Exists &&
                    Generation == other.Generation &&
                    string.Equals(DigestHex, other.DigestHex, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj)
            {
                return obj is ManifestStamp stamp && Equals(stamp);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = Exists ? 1 : 0;
                    hash = (hash * 397) ^ Generation.GetHashCode();
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(DigestHex);
                    return hash;
                }
            }

            public override string ToString()
            {
                return Exists
                    ? $"generation {Generation}, manifest SHA-256 {DigestHex}"
                    : "an absent primary manifest";
            }
        }

        private const string ManifestFile = "manifest.json";
        private const string LockFile = ".wot-registry.lock";
        private const string RegistryXid = "/";
        private const string RegistryNodeIdPath = "WoTRegistry";
        private const int LocalizedReasonSchemaVersion = 7;
        private const int CollectionXidSchemaVersion = 8;
        private const int CurrentSchemaVersion = CollectionXidSchemaVersion;
        private const int OldestSupportedSchemaVersion = 3;
        private const int Sha256HexLength = 64;
        private const int BlobVerifyChunkSize = 64 * 1024;
        private const int OpenReadOnly = 0;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private static readonly TimeSpan s_lockRetryDelay = TimeSpan.FromMilliseconds(25);

        private static readonly StringComparer s_fileSystemPathComparer =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

        private readonly string m_root;
        private readonly string m_blobsFolder;
        private readonly string m_stagingFolder;
        private readonly StagedResourceStore? m_stagedStore;
        private readonly string m_lockPath;
        private readonly Action<DirectorySyncPhase>? m_directorySyncFailureInjector;
        private readonly Action<string, string, string>? m_manifestReplace;
        private string[]? m_rootDurabilityPath;
        private ManifestStamp? m_expectedManifest;
        private long? m_expectedGeneration;

        /// <summary>
        /// Serializes the manifest root document for the file-backed WoT registry store.
        /// </summary>
        internal sealed class ManifestDto
        {
            /// <summary>
            /// Gets or sets the manifest schema version used to validate compatibility.
            /// </summary>
            public int SchemaVersion { get; set; }

            /// <summary>
            /// Gets or sets the committed registry generation number.
            /// </summary>
            public long Generation { get; set; }

            /// <summary>
            /// Gets or sets the last committed materialization generation.
            /// </summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public uint RefreshGeneration { get; set; }

            /// <summary>
            /// Gets or sets the optional canonical View graph carrier in base64.
            /// </summary>
            public string? CanonicalViewGraphState { get; set; }

            /// <summary>
            /// Gets or sets registry-level labels persisted with the manifest.
            /// </summary>
            public Dictionary<string, string>? RegistryLabels { get; set; }

            /// <summary>
            /// Gets or sets the resource groups contained in the generation.
            /// </summary>
            public GroupDto[]? Groups { get; set; }

            /// <summary>
            /// Gets or sets shared exact dependency graphs referenced by Version observations.
            /// </summary>
            public DependencyGraphDto[]? DependencyGraphs { get; set; }
        }

        /// <summary>
        /// Serializes one xRegistry group inside a manifest document.
        /// </summary>
        internal sealed class GroupDto
        {
            /// <summary>
            /// Gets or sets the admitted Xid format when explicitly recorded.
            /// </summary>
            public bool? UsesCollectionQualifiedXid { get; set; }

            /// <summary>
            /// Gets or sets the xRegistry group identifier.
            /// </summary>
            public string GroupId { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the serialized group kind.
            /// </summary>
            public int Kind { get; set; }

            /// <summary>
            /// Gets or sets the exact catalogue authority.
            /// </summary>
            public string? CatalogUri { get; set; }

            /// <summary>
            /// Gets or sets whether this record has an established authority mapping.
            /// </summary>
            public bool? AuthorityEstablished { get; set; }

            /// <summary>
            /// Gets or sets the display name stored for the group.
            /// </summary>
            public string Name { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the description stored for the group.
            /// </summary>
            public string Description { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the group epoch used for optimistic consistency.
            /// </summary>
            public long Epoch { get; set; }

            /// <summary>
            /// Gets or sets group labels stored in the manifest.
            /// </summary>
            public Dictionary<string, string>? Labels { get; set; }

            /// <summary>
            /// Gets or sets the resources that belong to the group.
            /// </summary>
            public ResourceDto[]? Resources { get; set; }
        }

        /// <summary>
        /// Serializes one resource Version entry inside a manifest resource.
        /// </summary>
        internal sealed class VersionDto
        {
            /// <summary>
            /// Gets or sets the resource version identifier.
            /// </summary>
            public string VersionId { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the media type recorded for the version blob.
            /// </summary>
            public string? ContentType { get; set; }

            /// <summary>
            /// Gets or sets the format label recorded for the version.
            /// </summary>
            public string? Format { get; set; }

            /// <summary>
            /// Gets or sets the version creation timestamp text.
            /// </summary>
            public string? CreatedAt { get; set; }

            /// <summary>
            /// Gets or sets the version modification timestamp text.
            /// </summary>
            public string? ModifiedAt { get; set; }

            /// <summary>
            /// Gets or sets the SHA-256 digest of the version blob as hexadecimal text.
            /// </summary>
            public string? DigestHex { get; set; }

            /// <summary>
            /// Gets or sets the version blob length in bytes.
            /// </summary>
            public long ContentLength { get; set; }

            /// <summary>
            /// Gets or sets the independently versioned epoch.
            /// </summary>
            public long? Epoch { get; set; }

            /// <summary>
            /// Gets or sets Version labels.
            /// </summary>
            public Dictionary<string, string>? Labels { get; set; }

            /// <summary>
            /// Gets or sets whether document bytes have been committed.
            /// </summary>
            public bool? HasContent { get; set; }

            /// <summary>
            /// Gets or sets validation metadata recorded for this Version.
            /// </summary>
            public ValidationDto? Validation { get; set; }

            /// <summary>
            /// Gets or sets the document identity parsed from this Version.
            /// </summary>
            public string? DocumentId { get; set; }

            /// <summary>
            /// Gets or sets the document title parsed from this Version.
            /// </summary>
            public string? Title { get; set; }

            /// <summary>
            /// Gets or sets the Thing Description base URI parsed from this Version.
            /// </summary>
            public string? BaseUri { get; set; }

            /// <summary>
            /// Gets or sets the Thing Model <c>version.model</c> value.
            /// </summary>
            public string? ModelVersion { get; set; }

            /// <summary>
            /// Gets or sets the exact content's dependency metadata.
            /// </summary>
            public DependenciesDto? Dependencies { get; set; }

            /// <summary>
            /// Gets or sets the last committed exact-Version dependency graph.
            /// </summary>
            public DependencySnapshotDto? DependencySnapshot { get; set; }

            /// <summary>
            /// Gets or sets the last actual dependency attempt, separately from the committed graph.
            /// </summary>
            public DependencySnapshotDto? LastDependencyAttempt { get; set; }
        }

        /// <summary>
        /// Represents a resource dependency snapshot in the persisted registry manifest.
        /// </summary>
        internal sealed class DependencySnapshotDto
        {
            /// <summary>
            /// Gets or sets the source version ID for <c>DependencySnapshotDto</c>.
            /// </summary>
            public string? SourceVersionId { get; set; }

            /// <summary>
            /// Gets or sets the generation for <c>DependencySnapshotDto</c>.
            /// </summary>
            public uint Generation { get; set; }

            /// <summary>
            /// Gets or sets the request ID for <c>DependencySnapshotDto</c>.
            /// </summary>
            public string? RequestId { get; set; }

            /// <summary>
            /// Gets or sets the resolved at for <c>DependencySnapshotDto</c>.
            /// </summary>
            public string? ResolvedAt { get; set; }

            /// <summary>
            /// Gets or sets the is committed for <c>DependencySnapshotDto</c>.
            /// </summary>
            public bool IsCommitted { get; set; }

            /// <summary>
            /// Gets or sets the effective input digest for <c>DependencySnapshotDto</c>.
            /// </summary>
            public string? EffectiveInputDigest { get; set; }

            /// <summary>
            /// Gets or sets the graph index for <c>DependencySnapshotDto</c>.
            /// </summary>
            public int? GraphIndex { get; set; }

            /// <summary>
            /// Gets or sets the edges for <c>DependencySnapshotDto</c>.
            /// </summary>
            public DependencyEdgeDto[]? Edges { get; set; }

            /// <summary>
            /// Gets or sets the targets for <c>DependencySnapshotDto</c>.
            /// </summary>
            public DependencyTargetDto[]? Targets { get; set; }
        }

        /// <summary>
        /// Represents a serialized dependency edge in a registry snapshot.
        /// </summary>
        internal sealed class DependencyEdgeDto
        {
            /// <summary>
            /// Gets or sets the source xid for <c>DependencyEdgeDto</c>.
            /// </summary>
            public string? SourceXid { get; set; }

            /// <summary>
            /// Gets or sets the target href for <c>DependencyEdgeDto</c>.
            /// </summary>
            public string? TargetHref { get; set; }

            /// <summary>
            /// Gets or sets the target xid for <c>DependencyEdgeDto</c>.
            /// </summary>
            public string? TargetXid { get; set; }

            /// <summary>
            /// Gets or sets the ref type for <c>DependencyEdgeDto</c>.
            /// </summary>
            public string? RefType { get; set; }

            /// <summary>
            /// Gets or sets the resolved for <c>DependencyEdgeDto</c>.
            /// </summary>
            public bool Resolved { get; set; }
        }

        /// <summary>
        /// Represents a serialized pinned target of a registry dependency.
        /// </summary>
        internal sealed class DependencyTargetDto
        {
            /// <summary>
            /// Gets or sets the edge index for <c>DependencyTargetDto</c>.
            /// </summary>
            public uint EdgeIndex { get; set; }

            /// <summary>
            /// Gets or sets the origin registry for <c>DependencyTargetDto</c>.
            /// </summary>
            public RegistryOriginDto? OriginRegistry { get; set; }

            /// <summary>
            /// Gets or sets the version xid for <c>DependencyTargetDto</c>.
            /// </summary>
            public string? VersionXid { get; set; }

            /// <summary>
            /// Gets or sets the document URI for <c>DependencyTargetDto</c>.
            /// </summary>
            public string? DocumentUri { get; set; }

            /// <summary>
            /// Gets or sets the version node ID for <c>DependencyTargetDto</c>.
            /// </summary>
            public string? VersionNodeId { get; set; }

            /// <summary>
            /// Gets or sets the content digest for <c>DependencyTargetDto</c>.
            /// </summary>
            public string? ContentDigest { get; set; }
        }

        /// <summary>
        /// Represents the serialized origin identity of a registry.
        /// </summary>
        internal sealed class RegistryOriginDto
        {
            /// <summary>
            /// Gets or sets the origin URI for <c>RegistryOriginDto</c>.
            /// </summary>
            public string? OriginUri { get; set; }

            /// <summary>
            /// Gets or sets the server URI for <c>RegistryOriginDto</c>.
            /// </summary>
            public string? ServerUri { get; set; }

            /// <summary>
            /// Gets or sets the registry node ID for <c>RegistryOriginDto</c>.
            /// </summary>
            public string? RegistryNodeId { get; set; }
        }

        /// <summary>
        /// Persists the dependency index inside its owning Version's existing manifest entry.
        /// </summary>
        internal sealed class DependenciesDto
        {
            /// <summary>
            /// Gets or sets the index version for <c>DependenciesDto</c>.
            /// </summary>
            public int IndexVersion { get; set; }

            /// <summary>
            /// Gets or sets the content digest for <c>DependenciesDto</c>.
            /// </summary>
            public string? ContentDigest { get; set; }

            /// <summary>
            /// Gets or sets the references for <c>DependenciesDto</c>.
            /// </summary>
            public DependencyReferenceDto[]? References { get; set; }

            /// <summary>
            /// Gets or sets the owned model URIs for <c>DependenciesDto</c>.
            /// </summary>
            public string[]? OwnedModelUris { get; set; }

            /// <summary>
            /// Gets or sets the required model URIs for <c>DependenciesDto</c>.
            /// </summary>
            public string[]? RequiredModelUris { get; set; }

            /// <summary>
            /// Gets or sets the defined node IDs for <c>DependenciesDto</c>.
            /// </summary>
            public string[]? DefinedNodeIds { get; set; }

            /// <summary>
            /// Gets or sets the data type definition IDs for <c>DependenciesDto</c>.
            /// </summary>
            public string[]? DataTypeDefinitionIds { get; set; }

            /// <summary>
            /// Gets or sets the data type definition names for <c>DependenciesDto</c>.
            /// </summary>
            public string[]? DataTypeDefinitionNames { get; set; }

            /// <summary>
            /// Gets or sets the error for <c>DependenciesDto</c>.
            /// </summary>
            public string? Error { get; set; }
        }

        /// <summary>
        /// Persists one original/contextual semantic edge.
        /// </summary>
        internal sealed class DependencyReferenceDto
        {
            /// <summary>
            /// Gets or sets the target URI for <c>DependencyReferenceDto</c>.
            /// </summary>
            public string? TargetUri { get; set; }

            /// <summary>
            /// Gets or sets the lookup URI for <c>DependencyReferenceDto</c>.
            /// </summary>
            public string? LookupUri { get; set; }

            /// <summary>
            /// Gets or sets the ref type for <c>DependencyReferenceDto</c>.
            /// </summary>
            public string? RefType { get; set; }

            /// <summary>
            /// Gets or sets the requires ordering for <c>DependencyReferenceDto</c>.
            /// </summary>
            public bool RequiresOrdering { get; set; }

            /// <summary>
            /// Gets or sets the lookup for <c>DependencyReferenceDto</c>.
            /// </summary>
            public WotResourceReferenceLookup Lookup { get; set; }
        }

        /// <summary>
        /// Serializes validation metadata for one manifest entity.
        /// </summary>
        internal sealed class ValidationDto
        {
            /// <summary>
            /// Gets or sets whether the resource format has been validated.
            /// </summary>
            public bool FormatValidated { get; set; }

            /// <summary>
            /// Gets or sets the serialized format validation outcome.
            /// </summary>
            public int FormatOutcome { get; set; }

            /// <summary>
            /// Gets or sets the reason associated with the format validation outcome.
            /// </summary>
            public string? FormatReason { get; set; }

            /// <summary>
            /// Gets or sets the locale associated with the format validation reason.
            /// </summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? FormatReasonLocale { get; set; }

            /// <summary>
            /// Gets or sets whether compatibility validation has run.
            /// </summary>
            public bool CompatibilityValidated { get; set; }

            /// <summary>
            /// Gets or sets the serialized compatibility validation outcome.
            /// </summary>
            public int CompatibilityOutcome { get; set; }

            /// <summary>
            /// Gets or sets the reason associated with the compatibility validation outcome.
            /// </summary>
            public string? CompatibilityReason { get; set; }

            /// <summary>
            /// Gets or sets the locale associated with the compatibility validation reason.
            /// </summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? CompatibilityReasonLocale { get; set; }

            /// <summary>
            /// Gets or sets the compatibility policy used for validation.
            /// </summary>
            public string? CompatibilityPolicy { get; set; }

            /// <summary>
            /// Gets or sets the timestamp text for the validation result.
            /// </summary>
            public string? ValidatedAt { get; set; }

            /// <summary>
            /// Gets or sets the WoT vocabulary version used during validation.
            /// </summary>
            public string? VocabularyVersion { get; set; }
        }

        /// <summary>
        /// Serializes one xRegistry resource and its materialization state in a manifest.
        /// </summary>
        internal sealed class ResourceDto
        {
            /// <summary>
            /// Gets or sets the admitted Xid format when explicitly recorded.
            /// </summary>
            public bool? UsesCollectionQualifiedXid { get; set; }

            /// <summary>
            /// Gets or sets the identifier of the group that owns the resource.
            /// </summary>
            public string GroupId { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the xRegistry resource identifier.
            /// </summary>
            public string ResourceId { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the serialized resource kind.
            /// </summary>
            public int Kind { get; set; }

            /// <summary>
            /// Gets or sets the display name stored for the resource.
            /// </summary>
            public string Name { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the description stored for the resource.
            /// </summary>
            public string Description { get; set; } = string.Empty;

            /// <summary>
            /// Gets or sets the default version identifier for clients that do not request one.
            /// </summary>
            public string? DefaultVersionId { get; set; }

            /// <summary>
            /// Gets or sets the desired version identifier selected by management operations.
            /// </summary>
            public string? DesiredVersionId { get; set; }

            /// <summary>
            /// Gets or sets the active version identifier currently materialized.
            /// </summary>
            public string? ActiveVersionId { get; set; }

            /// <summary>
            /// Gets or sets the exact input retained by the committed materialization image.
            /// </summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public VersionDto? CommittedVersion { get; set; }

            /// <summary>
            /// Gets or sets flat exact-Version inputs retained without activation by this publication.
            /// </summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public ResourceDto[]? CommittedInputs { get; set; }

            /// <summary>
            /// Gets or sets whether the resource participates in materialization.
            /// </summary>
            public bool Enabled { get; set; }

            /// <summary>
            /// Gets or sets the serialized resource load state.
            /// </summary>
            public int LoadState { get; set; }

            /// <summary>
            /// Gets or sets the resource epoch used for optimistic consistency.
            /// </summary>
            public long Epoch { get; set; }

            /// <summary>
            /// Gets or sets the projection refresh generation that produced the materialized state.
            /// </summary>
            public uint RefreshGeneration { get; set; }

            /// <summary>
            /// Gets or sets the timestamp text for the last projection refresh.
            /// </summary>
            public string? LastRefreshTime { get; set; }

            /// <summary>
            /// Gets or sets the number of OPC UA nodes materialized for the resource.
            /// </summary>
            public int MaterializedNodeCount { get; set; }

            /// <summary>
            /// Gets or sets the root OPC UA NodeId assigned to the materialized resource.
            /// </summary>
            public string? RootNodeId { get; set; }

            /// <summary>
            /// Gets or sets the Thing Description identifier discovered in the active version.
            /// </summary>
            public string? ThingId { get; set; }

            /// <summary>
            /// Gets or sets whether the exact source-authority mapping is established.
            /// </summary>
            public bool? AuthorityEstablished { get; set; }

            /// <summary>
            /// Gets or sets the Thing Description title discovered in the active version.
            /// </summary>
            public string? Title { get; set; }

            /// <summary>
            /// Gets or sets diagnostic messages captured while loading or materializing the resource.
            /// </summary>
            public string[]? Diagnostics { get; set; }

            /// <summary>
            /// Gets or sets legacy schema-3 validation metadata for the default Version.
            /// </summary>
            public ValidationDto? Validation { get; set; }

            /// <summary>
            /// Gets or sets the versions stored for the resource.
            /// </summary>
            public VersionDto[]? Versions { get; set; }

            /// <summary>
            /// Gets or sets resource-level labels persisted with the manifest.
            /// </summary>
            public Dictionary<string, string>? Labels { get; set; }

            /// <summary>
            /// Gets or sets the Resource Meta creation timestamp.
            /// </summary>
            public string? MetaCreatedAt { get; set; }

            /// <summary>
            /// Gets or sets the Resource Meta modification timestamp.
            /// </summary>
            public string? MetaModifiedAt { get; set; }
        }
    }

    /// <summary>
    /// Source-generated JSON metadata serialization for the file-backed store,
    /// keeping the store trimming/AOT-safe (no reflection-based serialization).
    /// </summary>
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(FileWotRegistryStore.ManifestDto))]
    [JsonSerializable(typeof(FileWotRegistryStore.GroupDto))]
    [JsonSerializable(typeof(FileWotRegistryStore.ResourceDto))]
    [JsonSerializable(typeof(FileWotRegistryStore.VersionDto))]
    [JsonSerializable(typeof(FileWotRegistryStore.DependencyGraphDto))]
    [JsonSerializable(typeof(FileWotRegistryStore.ValidationDto))]
    internal sealed partial class WotRegistryStoreJson : JsonSerializerContext;
}
