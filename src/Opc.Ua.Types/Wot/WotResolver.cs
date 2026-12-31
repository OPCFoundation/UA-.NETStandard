// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// The kind of external document being resolved.
    /// </summary>
    public enum WotResolutionKind
    {
        /// <summary>
        /// A JSON-LD <c>@context</c> document.
        /// </summary>
        Context,

        /// <summary>
        /// An external DataSchema referenced by <c>uav:externalSchema</c>.
        /// </summary>
        Schema,

        /// <summary>
        /// A referenced Thing Description or Thing Model document.
        /// </summary>
        Thing
    }

    /// <summary>
    /// Identifies the revision interpretation established by a trusted source, not a wire value.
    /// </summary>
    public enum WotSourceVersionProfile
    {
        /// <summary>
        /// No trusted profile was supplied.
        /// </summary>
        Unknown,

        /// <summary>
        /// The source uses semantic versions.
        /// </summary>
        SemVer,

        /// <summary>
        /// The source uses canonical positive decimal revisions.
        /// </summary>
        Incremental
    }

    /// <summary>
    /// The supplied source facts for one captured Thing revision.
    /// </summary>
    public sealed class WotCapturedThingPin
    {
        /// <summary>
        /// Captures the exact source identity and a copy of its digest.
        /// </summary>
        /// <param name="source">The authority's stable identifier in the capture.</param>
        /// <param name="thingId">The absolute document or definition identifier.</param>
        /// <param name="versionId">The exact Version identifier.</param>
        /// <param name="profile">The source's trusted profile.</param>
        /// <param name="compatibilityLine">The exact trusted compatibility-line IRI.</param>
        /// <param name="contentDigest">The SHA-256 digest of the original bytes.</param>
        public WotCapturedThingPin(
            string? source,
            string? thingId,
            string? versionId,
            WotSourceVersionProfile profile,
            string? compatibilityLine,
            ByteString contentDigest)
        {
            Source = source;
            ThingId = thingId;
            VersionId = versionId;
            Profile = profile;
            CompatibilityLine = compatibilityLine;
            ContentDigest = contentDigest.IsNull ? default : ByteString.From(contentDigest.Span);
        }

        /// <summary>
        /// Gets the stable source authority identifier supplied by the caller.
        /// </summary>
        public string? Source { get; }

        /// <summary>
        /// Gets the absolute document or definition identifier.
        /// </summary>
        public string? ThingId { get; }

        /// <summary>
        /// Gets the exact source Version identifier.
        /// </summary>
        public string? VersionId { get; }

        /// <summary>
        /// Gets the trusted source version profile.
        /// </summary>
        public WotSourceVersionProfile Profile { get; }

        /// <summary>
        /// Gets the trusted line for the exact Version and digest.
        /// </summary>
        public string? CompatibilityLine { get; }

        /// <summary>
        /// Gets the SHA-256 digest of the original bytes.
        /// </summary>
        public ByteString ContentDigest { get; }
    }

    /// <summary>
    /// A source-scoped exact replay pin, independent of any version selection profile.
    /// </summary>
    public sealed class WotRawReplayPin
    {
        /// <summary>
        /// Captures the retained identity and a copy of the optional SHA-256 digest.
        /// </summary>
        /// <param name="source">The authority's stable identifier.</param>
        /// <param name="thingId">The absolute document or definition identifier.</param>
        /// <param name="versionId">The opaque exact Version identifier, or null for a digest-only pin.</param>
        /// <param name="contentDigest">The retained SHA-256 digest, or null for a Version-only pin.</param>
        public WotRawReplayPin(string source, string thingId, string? versionId, ByteString contentDigest = default)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
            ThingId = thingId ?? throw new ArgumentNullException(nameof(thingId));
            VersionId = versionId;
            ContentDigest = contentDigest.IsNull ? default : ByteString.From(contentDigest.Span);
        }

        /// <summary>
        /// Gets the stable source authority identifier.
        /// </summary>
        public string Source { get; }

        /// <summary>
        /// Gets the absolute identifier of the document or definition.
        /// </summary>
        public string ThingId { get; }

        /// <summary>
        /// Gets the opaque exact source Version identifier, if retained.
        /// </summary>
        public string? VersionId { get; }

        /// <summary>
        /// Gets the SHA-256 content digest, if retained.
        /// </summary>
        public ByteString ContentDigest { get; }
    }

    /// <summary>
    /// Bounded options that govern external document resolution.
    /// </summary>
    public sealed class WotResolverOptions
    {
        /// <summary>
        /// Gets or sets the maximum resolution depth.
        /// </summary>
        public int MaxDepth { get; set; } = 16;

        /// <summary>
        /// Gets or sets the maximum number of documents resolved.
        /// </summary>
        public int MaxDocuments { get; set; } = 256;

        /// <summary>
        /// Gets or sets the maximum accepted size of a single resolved document.
        /// </summary>
        public int MaxDocumentBytes { get; set; } = 16 * 1024 * 1024;

        /// <summary>
        /// Gets or sets the maximum total size of all resolved documents.
        /// </summary>
        public long MaxTotalBytes { get; set; } = 128L * 1024 * 1024;

        /// <summary>
        /// Validates the option values and throws when a limit is not positive.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when any configured limit is not strictly positive.
        /// </exception>
        public void Validate()
        {
            EnsurePositive(MaxDepth, nameof(MaxDepth));
            EnsurePositive(MaxDocuments, nameof(MaxDocuments));
            EnsurePositive(MaxDocumentBytes, nameof(MaxDocumentBytes));
            if (MaxTotalBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxTotalBytes),
                    MaxTotalBytes,
                    "The configured limit must be a positive value.");
            }
        }

        private static void EnsurePositive(int value, string name)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    name,
                    value,
                    "The configured limit must be a positive value.");
            }
        }
    }

    /// <summary>
    /// The result of resolving one external document.
    /// </summary>
    public sealed class WotResolverResult
    {
        private WotResolverResult(
            bool found,
            ReadOnlyMemory<byte> content,
            string? contentType)
        {
            Found = found;
            Content = content;
            ContentType = contentType;
        }

        /// <summary>
        /// Gets a value indicating whether the document was found.
        /// </summary>
        public bool Found { get; }

        /// <summary>
        /// Gets the resolved UTF-8 document bytes.
        /// </summary>
        public ReadOnlyMemory<byte> Content { get; }

        /// <summary>
        /// Gets the media type of the resolved document, if known.
        /// </summary>
        public string? ContentType { get; }

        /// <summary>
        /// A shared result indicating the document was not found.
        /// </summary>
        public static WotResolverResult NotFound { get; } =
            new WotResolverResult(false, ReadOnlyMemory<byte>.Empty, null);

        /// <summary>
        /// Creates a successful result from resolved bytes.
        /// </summary>
        /// <param name="content">The resolved UTF-8 document bytes.</param>
        /// <param name="contentType">The media type of the document, if known.</param>
        public static WotResolverResult FromBytes(
            ReadOnlyMemory<byte> content,
            string? contentType = null)
        {
            return new WotResolverResult(true, content, contentType);
        }

        /// <summary>
        /// Verifies already acquired bytes for a source-scoped raw exact replay.
        /// </summary>
        /// <remarks>
        /// The caller authenticates the source revision facts independently of the acquired bytes
        /// and supplies the authorization decision for the matching source and revision. Replay does
        /// not validate the document or interpret a version profile, floor, line or prerelease policy.
        /// A successful replay is not a composition admission.
        /// </remarks>
        /// <param name="retained">The retained Version, digest, or both, scoped to the source and Thing.</param>
        /// <param name="authenticatedRevision">Independently authenticated exact Version and digest, or null.</param>
        /// <param name="acquired">The original bytes already acquired from that exact source and Version.</param>
        /// <param name="authorized">The caller's authorization decision for the authenticated revision.</param>
        /// <returns>Owned verified bytes, or a terminal failure without looking up another source or Version.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="acquired"/> is null.</exception>
        public static WotConversionResult<WotResolverResult> AdmitRawExactReplay(
            WotRawReplayPin? retained,
            WotRawReplayPin? authenticatedRevision,
            WotResolverResult acquired,
            bool authorized)
        {
            if (acquired is null)
            {
                throw new ArgumentNullException(nameof(acquired));
            }
            if (!authorized ||
                !acquired.Found ||
                retained is null ||
                authenticatedRevision is null ||
                !HasSourceIdentity(retained.Source, retained.ThingId) ||
                (retained.VersionId is null && retained.ContentDigest.IsNull) ||
                (!retained.ContentDigest.IsNull && retained.ContentDigest.Length != 32) ||
                string.IsNullOrWhiteSpace(authenticatedRevision.VersionId) ||
                authenticatedRevision.ContentDigest.Length != 32 ||
                !string.Equals(retained.Source, authenticatedRevision.Source, StringComparison.Ordinal) ||
                !string.Equals(retained.ThingId, authenticatedRevision.ThingId, StringComparison.Ordinal) ||
                (retained.VersionId is not null &&
                    !string.Equals(retained.VersionId, authenticatedRevision.VersionId, StringComparison.Ordinal)))
            {
                return Failure(WotDiagnosticCode.ResolverNotFound,
                    "Raw exact replay could not verify an authorized source revision for the retained pin.");
            }
            return VerifyAcquiredBytes(acquired, authenticatedRevision.ContentDigest, retained.ContentDigest);
        }

        /// <summary>
        /// Admits an already acquired Incremental Thing to snapshot composition.
        /// </summary>
        /// <remarks>
        /// The caller verifies the capture manifest, source authorization and provider publication
        /// before supplying these facts. This check does not select or acquire a revision, interpret the
        /// JSON document, validate a raw replay pin, or apply SemVer requirements.
        /// </remarks>
        /// <param name="captured">The expected exact binding from the verified capture.</param>
        /// <param name="supplied">The trusted source metadata accompanying the acquired bytes.</param>
        /// <param name="acquired">The original bytes already acquired from that exact source.</param>
        /// <param name="requiredLine">The admitted absolute compatibility-line IRI.</param>
        /// <param name="minimumRevision">The admitted canonical revision floor, or null if absent.</param>
        /// <returns>The owned resolver result, or a terminal composition diagnostic.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="acquired"/> is null.</exception>
        /// <exception cref="ArgumentException">The caller supplied a missing line or malformed requirement.</exception>
        public static WotConversionResult<WotResolverResult> AdmitCapturedIncrementalThing(
            WotCapturedThingPin? captured,
            WotCapturedThingPin? supplied,
            WotResolverResult acquired,
            string requiredLine,
            string? minimumRevision = null)
        {
            if (acquired is null)
            {
                throw new ArgumentNullException(nameof(acquired));
            }
            if (minimumRevision is not null && !IsPositiveRevision(minimumRevision))
            {
                throw new ArgumentException(
                    "Expected an admitted Incremental revision floor.", nameof(minimumRevision));
            }
            if (!IsAbsoluteIri(requiredLine))
            {
                throw new ArgumentException("Expected an admitted absolute line IRI.", nameof(requiredLine));
            }
            WotConversionResult<WotResolverResult> verified = VerifyCapturedThing(
                captured, supplied, acquired, WotSourceVersionProfile.Incremental);
            if (!verified.Success)
            {
                return verified;
            }
            if ((minimumRevision is not null &&
                SemVerPrecedence.CompareDecimal(captured!.VersionId.AsSpan(), minimumRevision.AsSpan()) < 0) ||
                !string.Equals(requiredLine, captured!.CompatibilityLine, StringComparison.Ordinal))
            {
                return Failure(WotDiagnosticCode.ValidationError,
                    "unsatisfied: The verified revision does not meet the required Incremental floor or line.");
            }
            return verified;
        }

        /// <summary>
        /// Admits an already acquired SemVer Thing to snapshot composition.
        /// </summary>
        /// <remarks>
        /// The caller verifies the capture manifest, source authorization and provider publication
        /// and supplies the effective floor and target kind from the admitted occurrence. The
        /// captured prerelease policy is independent of the live selection option. This check
        /// never looks up, selects, or substitutes another revision.
        /// </remarks>
        /// <param name="captured">The expected exact binding from the verified capture.</param>
        /// <param name="supplied">The trusted source metadata accompanying the acquired bytes.</param>
        /// <param name="acquired">The original bytes already acquired from that exact source.</param>
        /// <param name="targetKind">The admitted target document kind.</param>
        /// <param name="effectiveFloor">The effective SemVer floor, or null if absent.</param>
        /// <param name="rejectPrerelease">True only if the caller rejects a captured prerelease.</param>
        /// <returns>The owned resolver result, or a terminal composition diagnostic.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="acquired"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="targetKind"/> is not a TD or TM.</exception>
        public static WotConversionResult<WotResolverResult> AdmitCapturedSemVerThing(
            WotCapturedThingPin? captured,
            WotCapturedThingPin? supplied,
            WotResolverResult acquired,
            WotDocumentKind targetKind,
            string? effectiveFloor = null,
            bool rejectPrerelease = false)
        {
            if (acquired is null)
            {
                throw new ArgumentNullException(nameof(acquired));
            }
            if (targetKind is not (WotDocumentKind.ThingDescription or WotDocumentKind.ThingModel))
            {
                throw new ArgumentOutOfRangeException(nameof(targetKind));
            }
            WotSemanticVersion floor = default;
            if (effectiveFloor is not null &&
                (!WotSemanticVersion.TryParse(effectiveFloor, out floor) ||
                    floor.IsGenerated))
            {
                return Failure(WotDiagnosticCode.ValidationError,
                    "invalid-version: The effective SemVer floor is malformed or is a generated bookkeeping revision.");
            }
            WotConversionResult<WotResolverResult> verified = VerifyCapturedThing(
                captured, supplied, acquired, WotSourceVersionProfile.SemVer);
            if (!verified.Success)
            {
                return verified;
            }
            if (!WotSemanticVersion.TryParse(captured!.VersionId, out WotSemanticVersion version))
            {
                return IncompleteCapture();
            }
            if (captured.CompatibilityLine is not null || supplied!.CompatibilityLine is not null)
            {
                return Failure(WotDiagnosticCode.ValidationError,
                    "invalid-line: A SemVer source revision does not carry a compatibility line.");
            }
            if ((rejectPrerelease && version.IsPrerelease) ||
                (effectiveFloor is not null &&
                    (version.ComparePrecedence(floor) < 0 ||
                        (targetKind == WotDocumentKind.ThingDescription && version.Major != floor.Major))))
            {
                return Failure(WotDiagnosticCode.ValidationError,
                    "unsatisfied: The verified revision does not meet the SemVer floor, TD cap or caller acceptance.");
            }
            return verified;
        }

        private static WotConversionResult<WotResolverResult> VerifyCapturedThing(
            WotCapturedThingPin? captured,
            WotCapturedThingPin? supplied,
            WotResolverResult acquired,
            WotSourceVersionProfile expectedProfile)
        {
            bool incremental = expectedProfile == WotSourceVersionProfile.Incremental;
            if (!acquired.Found ||
                acquired.Content.IsEmpty ||
                captured is null ||
                supplied is null ||
                captured.Profile != expectedProfile ||
                !HasSourceIdentity(captured.Source, captured.ThingId) ||
                !HasSourceIdentity(supplied.Source, supplied.ThingId) ||
                supplied.Profile is not (WotSourceVersionProfile.Incremental or WotSourceVersionProfile.SemVer) ||
                (incremental &&
                    (!IsAbsoluteIri(captured.CompatibilityLine) ||
                        !IsAbsoluteIri(supplied.CompatibilityLine) ||
                        !IsPositiveRevision(captured.VersionId))) ||
                string.IsNullOrEmpty(captured.VersionId) ||
                captured.ContentDigest.Length != 32 ||
                supplied.ContentDigest.Length != 32 ||
                !string.Equals(captured.Source, supplied.Source, StringComparison.Ordinal) ||
                !string.Equals(captured.ThingId, supplied.ThingId, StringComparison.Ordinal) ||
                !string.Equals(captured.VersionId, supplied.VersionId, StringComparison.Ordinal))
            {
                return IncompleteCapture();
            }

            WotConversionResult<WotResolverResult> verified = VerifyAcquiredBytes(
                acquired, supplied.ContentDigest, captured.ContentDigest);
            if (!verified.Success)
            {
                return verified;
            }
            if (captured.Profile != supplied.Profile ||
                (incremental &&
                    !string.Equals(captured.CompatibilityLine, supplied.CompatibilityLine, StringComparison.Ordinal)))
            {
                return Failure(WotDiagnosticCode.ValidationError,
                    "inconsistent-publication: Trusted facts disagree for the same source revision and digest.");
            }
            return verified;
        }

        private static WotConversionResult<WotResolverResult> VerifyAcquiredBytes(
            WotResolverResult acquired, ByteString authenticatedDigest, ByteString retainedDigest)
        {
            byte[] content = acquired.Content.ToArray();
            byte[] digest = SHA256.HashData(content);
            if (!digest.AsSpan().SequenceEqual(authenticatedDigest.Span) ||
                (!retainedDigest.IsNull && !digest.AsSpan().SequenceEqual(retainedDigest.Span)))
            {
                return Failure(WotDiagnosticCode.DigestMismatch,
                    "pin-mismatch: The acquired bytes do not match the required source digest.");
            }
            return new WotConversionResult<WotResolverResult>(FromBytes(content, acquired.ContentType), []);
        }

        private static WotConversionResult<WotResolverResult> IncompleteCapture()
        {
            return Failure(WotDiagnosticCode.ResolverNotFound,
                "closure-incomplete: The exact captured source or its trusted revision facts are unavailable.");
        }

        private static bool HasSourceIdentity(string? source, string? thingId)
        {
            return !string.IsNullOrWhiteSpace(source) && IsAbsoluteIri(thingId);
        }

        private static bool IsAbsoluteIri(string? value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.IsWellFormedOriginalString();
        }

        private static bool IsPositiveRevision(string? value)
        {
            return !string.IsNullOrEmpty(value) &&
                value[0] != '0' &&
                SemVerPrecedence.IsAsciiDecimal(value.AsSpan());
        }

        private static WotConversionResult<WotResolverResult> Failure(WotDiagnosticCode code, string message)
        {
            return new WotConversionResult<WotResolverResult>(
                null, [new WotDiagnostic(WotDiagnosticSeverity.Error, code, message)]);
        }
    }

    /// <summary>
    /// Resolves external JSON-LD <c>@context</c> documents. Implementations
    /// supply their own transport; this library performs no network I/O.
    /// </summary>
    public interface IWotContextResolver
    {
        /// <summary>
        /// Resolves a context document by reference.
        /// </summary>
        /// <param name="reference">The context reference (absolute or relative IRI).</param>
        /// <param name="context">The active resolution context.</param>
        /// <param name="cancellationToken">A token that cancels the resolution operation.</param>
        /// <returns>The resolution result.</returns>
        ValueTask<WotResolverResult> ResolveContextAsync(
            string reference,
            WotResolutionContext context,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Resolves external DataSchema documents referenced by an affordance.
    /// Implementations supply their own transport; this library performs no
    /// network I/O.
    /// </summary>
    public interface IWotSchemaResolver
    {
        /// <summary>
        /// Resolves a schema document by reference.
        /// </summary>
        /// <param name="reference">The schema reference (absolute or relative IRI or path).</param>
        /// <param name="context">The active resolution context.</param>
        /// <param name="cancellationToken">A token that cancels the resolution operation.</param>
        /// <returns>The resolution result.</returns>
        ValueTask<WotResolverResult> ResolveSchemaAsync(
            string reference,
            WotResolutionContext context,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Resolves referenced Thing Description or Thing Model documents.
    /// Implementations supply their own transport; this library performs no
    /// network I/O.
    /// </summary>
    public interface IWotThingResolver
    {
        /// <summary>
        /// Resolves a referenced TD/TM document by reference.
        /// </summary>
        /// <param name="reference">The document reference (absolute or relative IRI).</param>
        /// <param name="context">The active resolution context.</param>
        /// <param name="cancellationToken">A token that cancels the resolution operation.</param>
        /// <returns>The resolution result.</returns>
        ValueTask<WotResolverResult> ResolveThingAsync(
            string reference,
            WotResolutionContext context,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// A resolver that never resolves anything. Use it as an explicit
    /// "no external resolution" policy; it performs no I/O.
    /// </summary>
    public sealed class NullWotResolver
        : IWotContextResolver, IWotSchemaResolver, IWotThingResolver
    {
        /// <summary>
        /// The shared instance.
        /// </summary>
        public static NullWotResolver Instance { get; } = new NullWotResolver();

        /// <inheritdoc/>
        public ValueTask<WotResolverResult> ResolveContextAsync(
            string reference,
            WotResolutionContext context,
            CancellationToken cancellationToken)
        {
            return new ValueTask<WotResolverResult>(WotResolverResult.NotFound);
        }

        /// <inheritdoc/>
        public ValueTask<WotResolverResult> ResolveSchemaAsync(
            string reference,
            WotResolutionContext context,
            CancellationToken cancellationToken)
        {
            return new ValueTask<WotResolverResult>(WotResolverResult.NotFound);
        }

        /// <inheritdoc/>
        public ValueTask<WotResolverResult> ResolveThingAsync(
            string reference,
            WotResolutionContext context,
            CancellationToken cancellationToken)
        {
            return new ValueTask<WotResolverResult>(WotResolverResult.NotFound);
        }
    }

    /// <summary>
    /// Tracks resolution depth, the set of documents currently being resolved
    /// (for cycle detection) and cumulative resource usage. A context is
    /// created per conversion and is not shared across threads.
    /// </summary>
    public sealed class WotResolutionContext
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="WotResolutionContext"/> class.
        /// </summary>
        /// <param name="options">The bounded resolution options.</param>
        public WotResolutionContext(WotResolverOptions? options = null)
        {
            Options = options ?? new WotResolverOptions();
            Options.Validate();
            m_active = new HashSet<ResolutionKey>();
            m_activeStack = [];
            m_diagnostics = [];
        }

        /// <summary>
        /// Gets the bounded resolution options.
        /// </summary>
        public WotResolverOptions Options { get; }

        /// <summary>
        /// Gets the current resolution depth.
        /// </summary>
        public int Depth => m_depth;

        /// <summary>
        /// Gets the number of documents entered so far.
        /// </summary>
        public int DocumentCount => m_documentCount;

        /// <summary>
        /// Gets the cumulative resolved byte count.
        /// </summary>
        public long TotalBytes => m_totalBytes;

        /// <summary>
        /// Gets the diagnostics accumulated during resolution.
        /// </summary>
        public IReadOnlyList<WotDiagnostic> Diagnostics => m_diagnostics;

        /// <summary>
        /// Attempts to begin resolving <paramref name="reference"/>. On success
        /// the reference is pushed and the caller must invoke
        /// <see cref="Leave(string)"/> in a finally block. On failure a
        /// diagnostic describing the cycle or limit is produced.
        /// </summary>
        /// <param name="kind">The kind of document being resolved.</param>
        /// <param name="reference">The document reference.</param>
        /// <param name="diagnostic">The blocking diagnostic when the method returns <c>false</c>.</param>
        /// <returns><c>true</c> when resolution may proceed.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        public bool TryEnter(
            WotResolutionKind kind,
            string reference,
            out WotDiagnostic? diagnostic)
        {
            if (reference is null)
            {
                throw new ArgumentNullException(nameof(reference));
            }

            var location = new WotLocation(reference: reference);

            var key = new ResolutionKey(kind, reference);

            if (m_active.Contains(key))
            {
                diagnostic = Add(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ResolverCycle,
                    $"External {kind} resolution detected a cycle at '{reference}'.",
                    location);
                return false;
            }

            if (m_depth >= Options.MaxDepth)
            {
                diagnostic = Add(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ResolverDepthExceeded,
                    $"External {kind} resolution exceeded the maximum depth of {Options.MaxDepth}.",
                    location);
                return false;
            }

            if (m_documentCount >= Options.MaxDocuments)
            {
                diagnostic = Add(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ResolverLimitExceeded,
                    $"External resolution exceeded the maximum document count of {Options.MaxDocuments}.",
                    location);
                return false;
            }

            m_active.Add(key);
            m_activeStack.Add(key);
            m_depth++;
            m_documentCount++;
            diagnostic = null;
            return true;
        }

        /// <summary>
        /// Ends resolving <paramref name="reference"/>. Must be paired with a
        /// successful <see cref="TryEnter(WotResolutionKind, string, out WotDiagnostic?)"/>.
        /// </summary>
        /// <param name="reference">The document reference.</param>
        /// <exception cref="ArgumentNullException"></exception>
        public void Leave(string reference)
        {
            if (reference is null)
            {
                throw new ArgumentNullException(nameof(reference));
            }
            for (int ii = m_activeStack.Count - 1; ii >= 0; ii--)
            {
                ResolutionKey key = m_activeStack[ii];
                if (string.Equals(key.Reference, reference, StringComparison.Ordinal))
                {
                    m_activeStack.RemoveAt(ii);
                    if (m_active.Remove(key))
                    {
                        m_depth--;
                    }
                    return;
                }
            }
        }

        /// <summary>
        /// Records that <paramref name="byteCount"/> bytes were resolved and
        /// verifies the per-document and cumulative byte limits.
        /// </summary>
        /// <param name="reference">The document reference.</param>
        /// <param name="byteCount">The size of the resolved document.</param>
        /// <param name="diagnostic">The blocking diagnostic when the method returns <c>false</c>.</param>
        /// <returns><c>true</c> when the byte counts remain within the configured limits.</returns>
        public bool TryAddBytes(string reference, int byteCount, out WotDiagnostic? diagnostic)
        {
            var location = new WotLocation(reference: reference);
            if (byteCount > Options.MaxDocumentBytes)
            {
                diagnostic = Add(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ResolverLimitExceeded,
                    $"Resolved document '{reference}' of {byteCount} bytes exceeds the " +
                    $"per-document limit of {Options.MaxDocumentBytes}.",
                    location);
                return false;
            }

            if (m_totalBytes + byteCount > Options.MaxTotalBytes)
            {
                diagnostic = Add(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ResolverLimitExceeded,
                    $"Cumulative resolved size exceeded the total limit of {Options.MaxTotalBytes} bytes.",
                    location);
                return false;
            }

            m_totalBytes += byteCount;
            diagnostic = null;
            return true;
        }

        private WotDiagnostic Add(
            WotDiagnosticSeverity severity,
            WotDiagnosticCode code,
            string message,
            WotLocation location)
        {
            var diagnostic = new WotDiagnostic(severity, code, message, location);
            m_diagnostics.Add(diagnostic);
            return diagnostic;
        }

        private readonly struct ResolutionKey : IEquatable<ResolutionKey>
        {
            public ResolutionKey(WotResolutionKind kind, string reference)
            {
                Kind = kind;
                Reference = reference;
            }

            public WotResolutionKind Kind { get; }

            public string Reference { get; }

            public bool Equals(ResolutionKey other)
            {
                return Kind == other.Kind &&
                    string.Equals(Reference, other.Reference, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj)
            {
                return obj is ResolutionKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((int)Kind * 397) ^ StringComparer.Ordinal.GetHashCode(Reference);
                }
            }
        }

        private readonly HashSet<ResolutionKey> m_active;
        private readonly List<ResolutionKey> m_activeStack;
        private readonly List<WotDiagnostic> m_diagnostics;
        private int m_depth;
        private int m_documentCount;
        private long m_totalBytes;
    }
}
