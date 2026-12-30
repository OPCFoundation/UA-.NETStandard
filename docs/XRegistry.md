<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# xRegistry — abstract registry base model

**Model qualification:** The [target artifact pins](../tests/Conformance/sources.json)
and the model compiled into the SDK are not yet the same. Compare the complete
NodeSet, allocation table and schemas before registering encodings. The namespace,
version and publication date alone do not establish compatible field layouts.
In particular, `DiagnosticDataType` (`i=170`) has the same field count and encoding
identifiers in both inputs, but its `Detail` changes from `String` to `LocalizedText`.
Do not use the compiled decoder as evidence for that target layout.

The **xRegistry** libraries implement the generic, registry-agnostic *abstract registry base model*
for OPC UA. They provide the substrate a concrete registry builds on: **structural xRegistry
identity**, an **Opaque-NodeId content fast path** that reads a document directly without browsing, a
**model-driven registration lifecycle** with auto-bootstrap, and a **federation** model for resources
hosted by another registry, and optional native OPC UA events for registry mutations.

The libraries are deliberately domain-neutral: they know nothing about what a *resource* contains.
A concrete registry supplies its own companion namespace and a fingerprinting strategy, and reuses
everything else. The PubSub Schema Registry and WoT Connectivity registry are concrete
specializations: PubSub resources are schema documents, while WoT resources are Thing Description /
Thing Model documents.

## Contents

- [Packages](#packages)
- [Core concepts](#core-concepts)
  - [Structural identity and content lookup](#structural-identity-and-content-lookup)
  - [State-store publication contract](#state-store-publication-contract)
  - [Opaque-NodeId fast path](#opaque-nodeid-fast-path)
  - [Registration lifecycle and auto-bootstrap](#registration-lifecycle-and-auto-bootstrap)
  - [Resource Meta and default-Version views](#resource-meta-and-default-version-views)
  - [Source-derived identifier allocation](#source-derived-identifier-allocation)
  - [Registry text comparisons](#registry-text-comparisons)
  - [File open modes](#file-open-modes)
  - [Resource storage](#resource-storage)
  - [Transport security](#transport-security)
  - [Federation](#federation)
  - [Labels](#labels)
  - [Native xRegistry events](#native-xregistry-events)
- [Server-side usage](#server-side-usage)
  - [Async lifecycle](#async-lifecycle)
  - [Resource-exhaustion bounds](#resource-exhaustion-bounds)
- [Client-side usage](#client-side-usage)
  - [Extending for a domain registry](#extending-for-a-domain-registry)
- [Well-known identifiers](#well-known-identifiers)
- [Related documentation](#related-documentation)

## Packages

| Package | Depends on | Contains |
| --- | --- | --- |
| `OPCFoundation.NetStandard.Opc.Ua.XRegistry` | `Opc.Ua.Core` | The source-generated base companion model (types, NodeIds, `NodeState`s and `*TypeClient` proxies), `XRegistryWellKnown`, `IResourceContentIdProvider` |
| `OPCFoundation.NetStandard.Opc.Ua.XRegistry.Client` | `Opc.Ua.XRegistry`, `Opc.Ua.Client` | `XRegistryClient` — fast-path resolve and lifecycle registration |
| `OPCFoundation.NetStandard.Opc.Ua.XRegistry.Server` | `Opc.Ua.XRegistry`, `Opc.Ua.Server` | The three node managers and `XRegistryServerOptions` |

`Opc.Ua.XRegistry` has no dependency on either SDK, so a codec or a shared contracts assembly can
reference the identity abstraction without pulling in the client or the server.

## Core concepts

### Structural identity and content lookup

`Xid` is always the stable structural path relative to the registry root: `/` for the registry,
`/groups/{group}` for a group, `/groups/{group}/resources/{resource}` for a Resource, and that
Resource path plus `/versions/{version}` for a materialized Version file. Replacing document bytes
never changes `Xid`, `ResourceId`, `VersionId`, AddressSpace placement, or event `Subject`.

Projected groups, logical Resources and concrete Versions retain their
collection references after generated-node initialization. The inherited
`Versions` child keeps its xRegistry-qualified browse name, even when a domain
registry uses another namespace for instance NodeIds. Generic clients accept
`Organizes` or `HasComponent` collection links and distinguish those from the
parallel event-notifier chain when checking deletion scope.

Every registry may separately supply an `IResourceContentIdProvider` that maps a document plus its
format to an opaque content key:

```csharp
public interface IResourceContentIdProvider
{
    ByteString ComputeContentId(string format, ReadOnlySpan<byte> document);

    string? GetAlgorithm(string format);
}
```

`GetAlgorithm` names the (canonicalization, hash) pair used for a format and returns `null` for
formats the registry does not handle. This key is an implementation fast path, not entity identity.
It is tracked per Version and reference-counted, so equal bytes in different Versions share one
Opaque node while replacing or deleting one Version releases only that Version's reference.

The collection-aware contracts in `Opc.Ua.XRegistry` are independent of the live browse
projection. `XRegistryEntityKey` uses a stable, host-supplied Registry scope;
`XRegistryCollectionKey` adds the exact effective Model plural key under that Registry or Group.
A collection's `BrowseName` may differ from its `CollectionName`. For example, a folder named
`Schemas` can hold the model key `schemas`. The entity path uses `schemas`, not the folder name.
Exact keys do not fold case, include type or instance `NodeId` values, or identify content.

`XRegistryCollectionSelection` selects an implicit collection from the effective Model, never
from the caller's visible subset. `XRegistryVersionSelection` keeps an exact Version key
separate from a request for the logical Resource's usable default. The caller checks authority,
retention, and default eligibility in the same committed revision before passing a candidate.
`XRegistryResourcePlacement` supplies the domain-selected types without affecting key equality.
A metadata-only Resource is not the `/meta` view of a payload Resource, and an exact metadata
Version need not have a separate OPC UA Object. The contracts do not establish runtime
ownership, ancestry, or browse visibility.

The normal `Opc.Ua.XRegistry.Tests` project runs the Binary and Compact JSON
contract fixtures and the collection projection checks against the checked-in
RC. These checks complement the signed registration and recovery fixtures in
`Opc.Ua.XRegistry.RegistrationHandoff.Tests`. The
[historical model handoff](../tests/Opc.Ua.XRegistry.Tests/ModelHandoff/README.md)
remains an independent comparison, not a prerequisite for the normal build.

The same probe can stage a local payload Resource beneath its exact Group and
Resource collection. The caller supplies the concrete types, instance NodeIds,
retained Version keys, and any usable default designation. The projection keeps
the logical identity distinct from every Version, including when their names are
equal. It refuses foreign placements and does not substitute another Version
when the requested one is absent. The probe does not decode opaque checkpoint
manifests, authorize a selection, bind FileType operations, or publish a graph.
The stock server does not compile this Resource stage either.

### State-store publication contract

`IXRegistryStateStore` defines one durable authority. Its checkpoint pairs a complete
state image with immutable payload references by exact Version. The state revision and
backend decision ID are separate from entity epochs and wire transaction IDs. A retained
lease keeps the original bytes accessible through the existing resource-store owner.
`XRegistryStateView` refuses payload resolution if the retained revision or reauthorized
view differs, rather than substituting current state or another Version.

The store rechecks the expected revision and operation authorization under the same
transaction or fence used to publish. It must make the bytes and complete checkpoint
durable before publishing and acknowledge only after the required barriers. A missing
or contradictory decision is indeterminate, not a refusal; an observed publication
without proven durability is also not a successful response. Resolve either through an
exact decision lookup before any retry or cleanup. The browse projection, handle
transfer, and events follow the durable decision and are not a second commit authority.
This contract does not install a durable backend or change the existing runtime path.

`FileXRegistryStateStore` is an opt-in local backend for an exclusively owned journal
and a dedicated directory of preexisting immutable payloads. The caller explicitly
initializes a new journal and supplies a semantic checkpoint validator; normal recovery
never initializes, truncates, or falls back to an earlier frame. The journal stores
the manifest, collection reservations, exact payload references, and decision token
in each checksummed frame. The store flushes the selected file to disk before it
acknowledges a decision. An incomplete or corrupt tail blocks recovery, while a
complete but uncertain append can be reconciled through exact decision lookup.

The caller must ensure durability of the initial directory entry and preexisting
payloads and exclude other writers. Ordinary publication cannot add a blob.
`FileXRegistryStateStore.PublishWithPayloadAsync` can add one new exact-Version
payload with an unused blob key. The candidate must supply the matching immutable
reference, length and SHA-256, and the caller must supply fenced preflight. The
checkpoint and payload together must fit the 16 MiB frame limit. The store
stages the bytes in the established journal, flushes them before writing the
frame checksum, and flushes again before acknowledging the decision. It does
not create or replace a separate blob file. A torn frame, even after its bytes
were flushed, blocks recovery rather than exposing a staged payload.
Journals without staged payloads keep the original frame format. Once a staged
payload is written, the journal requires a reader that understands the new frame
format. Reads rescan journal evidence; this is a bounded local staging path, not
a large-blob or high-throughput store.

Read `PayloadStore` outside publication callbacks and use blob keys from
validated checkpoints. Reopening retains both the selected and historical
committed payloads; a key that no committed checkpoint references is not
readable. The backend does not delete blobs, remove collections, compact history,
or claim process-kill, power-loss, or distributed qualifications.

### Opaque-NodeId fast path

A registered resource is reachable at an **Opaque `NodeId`** in the registry namespace whose
Identifier is the *raw content-id bytes*. A consumer that received the id on the wire needs
no Browse or fingerprint recomputation. It reads the node's `Value` directly;
larger documents can require multiple range-based `Read` requests:

```csharp
var fastPathNodeId = new NodeId(contentId, registryNamespaceIndex);

// Use the ranged read extension rather than a plain ReadValue: a document larger than the
// session's MaxByteStringLength is fetched in slices instead of failing.
ByteString document = await session.ReadBytesAsync(fastPathNodeId, 0, ct).ConfigureAwait(false);
```

`XRegistryFastPathNodeManager` serves these nodes and can optionally **pre-publish a seed resource**
so a freshly started server resolves at least one content-addressed resource before any registration
has happened.

### Registration lifecycle and auto-bootstrap

The RC Registration owner supports one declared Group
collection per Registry and one declared Resource collection per Group. Set
`GroupsAttributeName`, `ResourcesAttributeName`, and `RegistrationModel` from the
effective domain Model. The Registration owner must load all four concrete
ObjectType declarations before activating the root; it does not invent types.
The existing Registration Methods publish logical Resources under the generated
Resource collection and return the exact Version under `Versions`. The logical
`VersionId` identifies the selected default, not the logical Resource itself.
This changes local placement. It does not install a
durable state authority or enable Federation.

For a facility that already defines a typed Registry component, set
`XRegistryServerOptions.RegistrationMount` instead of `RegistrationModel`.
Supply the facility node source, assigned Registry NodeId and concrete TypeDefinition,
and every effective-model Group collection key. The same manager registers the
facility subtree and binds the generated Group collections by their exact
namespace-qualified BrowseNames. The source supplies the Registry identity, epoch,
edition, and read-only Model and Capabilities files. The manager does not create
a second Registry or synthesize missing collections or files.

`FindGroupCollectionIdAsync` resolves a Registry-scoped Model key to the owned
collection's NodeId. A mount does not enable standalone group Methods or
federation admission. To opt in to initial Group admission, configure an
`IXRegistryLocalGroupDomain` and an `IXRegistryStateStore`. The owner requires a
retained allocation table for the exact mounted collection. It commits the
Group's definition, allocation, and initial empty Resource tables without
replacing other records or payloads. Only then does it place the generated Group
and return its assigned identity. Recovery requires fresh authorization and an
identical retained definition. This does not expose a wire Method.

To opt in to local payload admission, supply an
`IXRegistryLocalPayloadDomain` and an `IXRegistryPayloadStateStore`. The domain
authorizes the exact request and revision, composes the complete manifest, and
provides generated read-only file nodes. The owner requires existing qualified
Group and Resource collection nodes and retained allocation evidence for both.
It publishes the allocation, manifest and immutable bytes together before placing
the logical Resource and its first exact Version. An identical request can
reattach a retained selection after reopen without another commit. This does
not enable a UA Method, automatic Group creation or subsequent Versions.

The standalone registry serves the model's own Methods. Its root (`RegistryType`) is materialized from
the compiled model. Each Group organizes stable logical Resources; each logical Resource has a
typed `ResourceVersionsType` container that organizes its exact Version files (`ResourceType`).
The logical Resource is also a `ResourceType`, but is not one of its own Versions.

1. **`RegistryType.CreateGroup(GroupId)`** returns the new group's NodeId; `GetOrCreateGroup`
   is the idempotent form and also reports `Created`.
2. **`GroupType.CreateResource(ResourceId, VersionId, RequestFileOpen)`** creates a resource
   version and returns `(ResourceNodeId, AssignedVersionId, FileHandle)`. An empty `VersionId`
   lets the server assign the next one. `GetOrCreateResource` additionally reports `Created`;
   an explicit id returns or creates that exact Version, while an empty id returns the existing
   Resource's selected default, or creates its first assigned Version if absent. Both return the
   **exact Version NodeId**, not the logical Resource NodeId.
   The WoT domain additionally validates a non-empty `VersionId` as 1-128 characters: the first
   character is an ASCII letter, digit, or `_`, and subsequent characters may additionally use
   `-`, `.`, `~`, `:`, or `@`. Lookup is case-sensitive, while sibling Version ids must be unique
   without regard to case. In that domain, a Resource may have one contentless pending Version while an upload is
   open. Allocating it never evicts committed content; retention is applied atomically when the
   upload closes, and a close that cannot preserve active/default/desired Versions is rejected.
   An empty Version id reuses that pending Version after an abort or restart; requesting a
   different explicit Version while it remains pending is rejected. Existing manifests retain
   compatibility with longer, already-normalized legacy Version ids.
3. Because `ResourceType` **is a `FileType`**, the document is streamed with the standard
   `Write`/`Read` file Methods against the handle — there is no registry-specific transfer.
4. **`Close`** commits content staged by a nonempty `Write` or an explicit `Open` with
   `EraseExisting`. A successful commit increments the exact Version's `Epoch` once and updates
   `ModifiedAt`, even when the bytes match. The Opaque fast-path node is reused when the content
   key matches. Closing without staged content, abandoning a transfer or failing a precommit check
   leaves the committed document and metadata unchanged.
5. **`Delete(ExpectedEpoch)`** on an exact Version uses its `Epoch` and deletes only that Version,
   even when it is the default or its VersionId equals the ResourceId. Logical Resource Delete
   uses `MetaEpoch` and removes its Versions; Group Delete uses the Group's `Epoch`.
   The last Version's removal also removes its generic logical Resource. Domain lifecycle
   policies may further restrict deletion. A stale nonzero guard returns `Bad_InvalidState`;
   passing `0` deliberately disables the guard.

Registration commits Resource and Version structural identity before the create Method returns.
When `RequestFileOpen` is true, a later dirty `Close` is a separate mutation; it updates the Version
but does not repeat the create operation or its events.

### Resource Meta and default-Version views

| Role | Owned state |
| --- | --- |
| Logical Resource Meta | Version membership, default selection, `MetaLabels`, `MetaEpoch`, `MetaCreatedAt`, `MetaModifiedAt` |
| Exact Version | Document bytes, `Labels`, `Epoch`, `CreatedAt`, `ModifiedAt`, format/content metadata, and domain validation metadata |
| Logical non-Meta view | Delegates to the selected **default** Version; it does not choose the active or desired Version |

Meta fields on generic exact-Version nodes remain synchronized compatibility views, not independent
owners. A default-only selection change advances Meta, not either Version's epoch. Version content
or label changes advance only that Version's owned state; if it is the default, the logical view is
updated too. A committing `Close` emits `VersionUpdated` and, for the default Version, a
`ResourceUpdated` with the same time and Version epoch when events are enabled. It does not
advance `MetaEpoch`. An exhausted Version counter rejects the commit with `Bad_OutOfRange`
before storage changes.

Each new Version starts at `Epoch = 1` with `CreatedAt` and `ModifiedAt` set to the same captured
instant, including first-Version creation through an empty GetOrCreate. Resource Meta has its own
initial timestamp pair; adding a Version preserves the timestamps of existing Versions.

New logical Opens resolve the default under the registrar's existing file gate. The existing handle
entry pins both the exact Version and the caller's file identity, so a later default change cannot
redirect its reads, cursor, writes or Close. Logical and direct access share the same Session checks,
writer reservations and content store. Closing an old pin does not replace the current default view.

For the generic registrar, newly created Versions become the default; GetOrCreate of an existing
explicit Version does not change the default. WoT preserves its own selection policy and exposes
`SetDefaultVersion` separately. Generic options do **not** define active/desired selection,
per-resource retention or metadata reload. Persisting bytes through `IXRegistryResourceStore` alone
does not restore the generic address-space metadata after restart. Use the existing
[WoT registry service and persistence](WotCon.md#112-registry-service-and-persistence)
for those domain contracts; this registrar does not invent a retention-lease or reload API.

**Browse compatibility:** clients that previously searched for flattened `resource:version` Group
children must browse the logical Resource, then its typed `Versions` container. Existing numeric
method/type IDs and argument layouts are unchanged. Structural Xids remain independent of content
keys, and equal bytes share only the content fast path, never entity nodes.

For example, the generated proxies return exact Versions while preserving an existing default:

```csharp
GroupTypeClient group = client.GetGroup(groupNodeId);
(NodeId v7, _, _) = await group.CreateResourceAsync("pump", "v7", false, ct).ConfigureAwait(false);
(NodeId v8, _, _) = await group.CreateResourceAsync("pump", "v8", false, ct).ConfigureAwait(false);
(NodeId selected, string versionId, uint handle, bool created) =
    await group.GetOrCreateResourceAsync("pump", string.Empty, false, ct).ConfigureAwait(false);
// selected == v8, versionId == "v8", handle == 0, created == false.
// v7 and v8 are distinct children of pump's Versions container.
```

### Source-derived identifier allocation

`XRegistryIdentifier` constructs readable tokens from source identities, never from
document bytes or content digests. URI authority parsing discards query and fragment
text even when there is no slash after the authority. Readable path labels are
percent-decoded, but that lossy operation must never change the registry's exact
authority key.

A domain registry first reuses its durable exact-authority mapping. For a new
allocation, the helper compares occupied identifiers by folding ASCII A–Z. It tries
the readable token, then SHA-256 suffixes of 8, 16, 32 and 64 lowercase hexadecimal
digits over the original UTF-8 identity. Each suffix reserves its space within
the 128-character limit. Full-hash collisions use positive decimal ordinals;
the default declared bound is 1,024, with explicit failure on exhaustion.
The overload accepting `ArrayOf<string>` also accepts a readable domain prefix
and a finite ordinal bound. Candidate construction alone is not a transaction:
the domain service commits mapping, allocation and structure together.

The shared projection engine supports preparing a preserving exact-Version write
reservation before a domain's durable structural commit. It uses the same file
provider and session-handle lifecycle as normal reconciliation, which adopts the
prepared entry after commit. Providers opt in through
`IXRegistryProjectedPreservingResourceFile`; no second content store is introduced.
`XRegistryResourceFileReservation.SessionClosedToken` invalidates a reservation
when its owning Session is discarded. A domain must link this token into the
existing creation transaction's cancellation token before the store's commit
point. Complete the reservation only after commit and reconciliation; otherwise
dispose it. Session cleanup after a completed store commit does not roll back the
committed generation.

### Registry text comparisons

Use `RegistryTextFolding.AsciiTokenComparer` for defined flags, views and
capability tokens. Use `UnicodeTextComparer` for arbitrary case-insensitive
model text, including `ifvalues` branch selection and duplicate-key checks.
The comparer does not change stored key spelling. Exact authority keys, entity
selectors, Browse paths and document identity do not use either comparer.

Unicode comparison uses Unicode 17.0.0 default full folding without
normalization or locale-specific rules. For example, `Straße` matches
`STRASSE`, but `é` does not match `e` followed by a combining acute accent.
`MatchesWildcard` applies the same folding to Core string filters. `*`
matches zero or more characters of a present value, and `\*` matches a literal
asterisk. This helper does not define sort collation or enable filter and
model operations by itself.

The table is compiled into the shared library. The direct, DI and fluent
registry paths use the same comparison, with no runtime globalization table
or data file download. To regenerate the table, download the pinned
[`CaseFolding.txt`](https://www.unicode.org/Public/17.0.0/ucd/CaseFolding.txt)
and run:

```powershell
.\tests\Opc.Ua.XRegistry.Tests\ModelHandoff\New-RegistryCaseFoldTable.ps1 `
    -CaseFoldingPath '.\CaseFolding.txt' `
    -OutputPath '.\src\Opc.Ua.XRegistry\RegistryTextFolding.g.cs'
```

The generator rejects an input that does not match the pinned SHA-256.
The [package README](../src/Opc.Ua.XRegistry/NugetREADME.md#unicode-data-notice)
carries the Unicode data notice.

### File open modes

The generic registrar's handle returned by `CreateResource` / `GetOrCreateResource` starts with
an empty upload buffer. A nonempty `Write` stages a replacement. Closing that registration handle
without writing releases it without erasing an existing document.

Reopening a version with the inherited `Open` uses the standard `FileType` mode bits (OPC 10000-5 §C:
Read = 1, Write = 2, EraseExisting = 4, Append = 8):

| Mode | Behaviour |
| --- | --- |
| `Read` | Read the committed document. |
| `Write \| EraseExisting` | Replace the document wholesale. |
| `Write \| Append` | Start from the stored bytes with the cursor at the end. |
| `Write` | Start from the stored bytes with the cursor at 0 — writes replace only the range they cover and **do not** truncate the remainder. |
| `Read \| Write` | Share one cursor over the staged bytes, starting from committed content. |

A mode requesting neither read nor write, reserved mode bits, `EraseExisting` or `Append` without
`Write`, or `EraseExisting` combined with `Append` is rejected with `Bad_InvalidArgument`. Each Version permits one writer; a second write open fails
with `Bad_NotWritable`, and a read open while that writer is active fails with `Bad_NotReadable`.
Existing readers also exclude a writer, including across logical/direct aliases. A handle is valid
only on the file object *and* the Session that opened it, and a Session's handles are
released when it closes. An explicit `Open` with `EraseExisting` stages an empty document.
Closing it without a `Write` commits that empty document. A valid `Write` with a null or empty
`ByteString` returns `Good` without moving the cursor, staging content or canceling an earlier
erase or write. Without earlier staging, `Close` then changes no metadata and emits no event.

`GetPosition` and `SetPosition` return `Bad_InvalidArgument` for unknown, closed, or foreign-session
handles (OPC 10000-20, 4.2.6 and 4.2.7), without moving a cursor or consuming the owner's handle.
Genuine handle-state errors still return `Bad_InvalidState`.

For projected logical files, explicit `Close` also requires exact session ownership: a scoped
caller cannot consume an unscoped pin, or vice versa.

### Resource storage

Document bytes live behind an injectable `IXRegistryResourceStore`. Because a resource is a
`ResourceType`, which *is* a `FileType`, the store mirrors the file access model: reads and writes are
**offset and length based**, so a document never has to be materialized as a whole.

Set the store on the [configured registration options](#server-side-usage)
before constructing the manager:

```csharp
// Keeps the documents in the server process (the default).
options.ResourceStore = new InMemoryResourceStore();

// Or back them with files so they outlive the process and a shared volume can serve a cluster.
options.ResourceStore = new FileSystemResourceStore("/var/lib/xregistry");
```

`FileSystemResourceStore` is built on the `IFileSystem` abstraction, so a deployment can
substitute its own — and a test can run it against a `VirtualFileSystem` without touching disk:

```csharp
using var fileSystem = new VirtualFileSystem();
using var store = new FileSystemResourceStore("resources", fileSystem);
```

The server pieces are also wired for dependency injection, with direct construction still supported:

```csharp
services
    .AddXRegistryContentIdProvider<MyContentIdProvider>()
    .AddXRegistryFileSystemResourceStore("/var/lib/xregistry")
    .AddXRegistryServer(options =>
    {
        ConfigureRegistration(options);
        options.RequireEncryptionForReads = true;
    });
```

`XRegistryServerOptions` is sealed. The three node managers are deliberately **not** sealed:
subclassing them is the server-side extension seam a domain registry uses to serve its own companion
model on top of the base one, mirroring how a domain client derives from `XRegistryClient`.

#### Implementing a store

Use the in-box `InMemoryResourceStore` or `FileSystemResourceStore` unless the
application requires another persistence backend. A custom `IXRegistryResourceStore`
must implement four operations:

| Operation | Contract |
| --- | --- |
| `ReadAsync` | Read from the requested offset, returning fewer bytes at the end. Return a null `ByteString` for an unknown key, and an empty non-null value for an empty read of an existing resource. |
| `WriteAsync` | Replace the addressed byte range without truncating the remainder. Extend the document and zero-fill any gap when writing beyond its end. |
| `GetLengthAsync` | Return the byte length, or `-1` for an unknown key. |
| `DeleteAsync` | Return whether a resource was deleted; an absent key returns `false`. |

For implementation examples, see
[`InMemoryResourceStore`](../src/Opc.Ua.XRegistry.Server/InMemoryResourceStore.cs)
and [`FileSystemResourceStore`](../src/Opc.Ua.XRegistry.Server/FileSystemResourceStore.cs).
Concurrent writes must preserve non-overlapping updates. A concurrent dictionary
alone does not make a read-modify-write sequence atomic.

Two rules make a store substitutable:

* **Error reporting.** Argument faults throw — `ArgumentException` for a null or empty key,
  `ArgumentOutOfRangeException` for a negative offset or count. Everything a caller is expected to
  handle is a return value instead: a null `ByteString`, a `-1` length, a `false` delete. Genuine
  infrastructure failures (an unreachable share, a permission fault) should throw a
  `ServiceResultException` with an appropriate status code, which the node manager surfaces as the
  Method's result rather than faulting the server.
* **Concurrency.** Implementations must be safe for concurrent calls.

The contract is exercised by `XRegistryResourceStoreContractTests`; deriving a fixture from it is the
quickest way to validate a new implementation.

Whole-document publication uses the optional `IXRegistryAtomicResourceStore.ReplaceAsync` capability,
implemented by both stock stores. An offset-only store supports initial uploads, but the registrar
must first remove any **uncommitted** bytes left by a failed upload and failed compensating cleanup.
If that cleanup still fails, `Close` fails without writing or publishing the retry. Replacing
**committed** content with different bytes requires the atomic capability and otherwise returns
`Bad_NotSupported`. An offset-only store can retain identical bytes while the Version advances.
The registrar never deletes established content to emulate atomic replacement.

`Opc.Ua.WotCon.Server` is a worked example: `WotBlobResourceStore` implements this interface over
the `{root}/{digest}.bin` layout the WoT registry has always written, so a domain registry can adopt
the shared byte layer without an on-disk migration. See
[WoT Connectivity — keeping the document bytes in a shared store](WotCon.md#keeping-the-document-bytes-in-a-shared-store).

### Transport security

Registry **writes always require a `SignAndEncrypt` secure channel**. A document and its
content lookup are integrity-critical, so `CreateGroup`, `GetOrCreateGroup`,
`CreateResource`, `GetOrCreateResource`, `Delete`, `AddAttribute`, `RemoveAttribute`, opening a file
for writing, `Write` and a committing `Close` are rejected with `BadSecurityModeInsufficient` on a channel that
is merely signed or unprotected. This is not configurable.

Native registration also requires an authenticated user by default. The
`XRegistryWrite` decision on `IServerAuthorizationPolicy` receives the target
object's NodeId in `ServerAuthorizationRequest.ApplicationId`. The server
rechecks permission when a dirty handle closes, including the pinned Version
for a logical Resource. Denial discards the upload and releases the writer
without changing the document or epoch. Clean closes follow the read policy.

An isolated test host can set `XRegistryServerOptions.AllowAnonymousWrite = true`.
This does not relax encryption, session ownership, node permissions or the
host's authorization policy. In-process bootstrap does not require a remote user.

Reads are permitted on any secure channel by default, because a registry is usually a public
catalogue. Set `RequireEncryptionForReads` when the documents themselves are confidential:

```csharp
options.RequireEncryptionForReads = true;
```

The encrypted-read option covers both FileType access and the complete document
stored in registered or seeded Opaque content-id variables. Direct reads,
monitored admission and later delivery enforce the subscriber's current endpoint;
missing endpoint evidence does not imply encryption.
The session's original HTTPS label cannot authorize a later plaintext channel.
Reactivation rejects an effective-confidentiality downgrade before rebinding, so
queued confidential document bytes also remain confined to the accepted secure
transport.

Server-owned bootstrap calls remain permitted without a channel.
A requestless monitored context still belongs to its remote subscriber and is
not treated as a trusted in-process call.

### Federation

`XRegistryFederationNodeManager` publishes a **proxy** for a resource hosted by another registry. The
proxy is a `ResourceType` Object carrying three different facts:

| Property | Meaning |
| --- | --- |
| `OriginRegistry` | Read-only, immutable origin identity from an independently trusted binding. |
| `ExternalReference` | The remote **logical Resource** Object, never its content-digest Variable or an exact Version. |
| `ResourceUrl` | An authorized transport locator, not evidence of application or registry identity. |

The proxy retains its own configured `ResourceId`, `VersionId` and historical structural `Xid`;
the remote logical Xid is pinned separately in `XRegistryFederationTarget`. Equal bytes do not merge
different remote entities. A non-materialized proxy has no local `Versions` folder: follow its
verified remote logical Resource to browse Versions and use the generated FileType client.

#### Configuring the trusted binding

`PublishFederationProxy` requires an immutable `FederationTarget`, an authorized `RemoteEndpointUrl`
and an `IXRegistryFederationProvider`. The provider must verify the origin, logical Resource
ownership/Xid and FileType/Versions capability before publication. Missing or unsupported verification
fails with `Bad_NotSupported`; it never falls back to a content link. A disabled proxy needs none of
these optional settings.

With the staged collection-qualified model, native verification requires both a single inverse
owner at each collection hop and a unique forward entry for the bound Group and Resource names
in their respective collections. It checks the target's type before comparing its BrowseName:
a `Versions` folder is rejected as `Bad_TypeMismatch`, and ambiguous membership as
`Bad_BrowseNameDuplicated`, before any document read.

An existing `XRegistryClient`, including `WotRegistryClient`, implements the native provider over its
already connected Session. Establish that Session using the application's endpoint authorization and
certificate trust policy, independently of proxy/document metadata. Pin the expected ApplicationUri,
registry-root NodeId and assigned logical Resource identity from trusted configuration:

```csharp
const string remoteNamespace = "urn:example:remote-registry:nodes";
const string applicationUri = "urn:example:remote-registry";
var binding = new XRegistryFederationTarget(
    new OriginDataType
    {
        OriginUri = string.Empty,
        ServerUri = applicationUri,
        RegistryNodeId = new ExpandedNodeId(XRegistryWellKnown.RegistryObject, remoteNamespace)
    },
    applicationUri,
    new ExpandedNodeId("pump-resource", remoteNamespace),
    "/groups/pumps/resources/pump-resource");

var remote = new GenericXRegistryClient(remoteSession, remoteNamespace, telemetry);
var options = new XRegistryServerOptions
{
    PublishFederationProxy = true,
    FederationProxyOwner = registration,
    FederationTarget = binding,
    FederationProvider = remote,
    RemoteEndpointUrl = authorizedEndpointUrl
};
var federation = new XRegistryFederationNodeManager(server, configuration, options);
```

Here `registration` is the running [Registry owner](#registry-owned-proxy-admission)
with a state store, an admission policy and an existing local Group. These
options are for the federation manager, not a second Registration manager.

Use the actual assigned remote NodeIds and Xid, not identifiers derived from document bytes or an
endpoint path. Portable NodeIds carry a namespace URI and no session-local namespace/server index.
The native provider requires a signed or encrypted authenticated channel, verifies the channel's
actual application/endpoint rather than mutable configured endpoint labels, and checks the
registry root, Group ownership, logical Resource type/Xid, typed Versions folder and executable
FileType read Methods. Verification does not open a file or read content.

Both the remote session and referencing session must provide [`ISessionBindingProvider`](SessionBindings.md).
Stock native/managed sessions capture authenticated dispatch, session incarnation and namespace/server maps
coherently. All verification requests and the returned generated client use that binding, not a mutable ISession
forwarder. Sessions without a binding are rejected with `Bad_NotSupported` before native verification or content
actions.

The alternative stable `OriginUri` form is available to explicitly configured custom providers.
It has empty `ServerUri` and null `RegistryNodeId` inside `OriginRegistry`; the native Session
provider rejects that form with `Bad_NotSupported` rather than inventing an application/root
identity. Origin URI comparisons preserve exact spelling, including case and percent escapes.

DI uses the existing `AddXRegistryServer` seam:

```csharp
services.AddSingleton<IXRegistryFederationProvider>(remote);
services.AddXRegistryServer(options =>
{
    options.PublishFederationProxy = true;
    options.FederationProxyOwner = registration;
    options.FederationTarget = binding;
    options.RemoteEndpointUrl = authorizedEndpointUrl;
});
```

Direct construction remains supported. The application owns the provider's Session lifetime.
The node manager captures its configuration at construction; later mutation of the options or
of an `OriginRegistry` copy cannot replace the captured authority.

#### Registry-owned Proxy admission

The federation manager does not create a Proxy object itself.
After provider verification it passes an `XRegistryProxyAdmissionRequest`
(the verified target, locator, `FederationProxyGroupId`, `FederationProxyResourceId` and format)
to the configured `FederationProxyOwner`. Without an owner an enabled proxy fails startup with
`Bad_NotSupported` before any remote verification.

`XRegistryRegistrationNodeManager` implements `IXRegistryFederationProxyOwner`. It denies with
`Bad_NotSupported` unless both `StateStore` and `FederationAdmissionPolicy` are configured. For each
attempt it requires an existing Group (no implicit Group creation) and a free local identifier,
captures the selected checkpoint, asks the policy to authorize that exact revision, and reserves the
ResourceId under the policy's source authority key in the retained assignment table. A collection
without retained assignment evidence is unverified and is refused. The candidate checkpoint uses the
policy's complete manifest and is published with the policy re-run inside the store fence. Only a
`Durable` decision places the logical Proxy (`Xid`, BrowseName, `ExternalReference`, read-only
`OriginRegistry`, `ResourceUrl`, `Format`) under the Group's Resource collection; it never has a local
`Versions` folder or `VersionId`. A failed or ambiguous publication returns `Indeterminate` and places
nothing; resolve it with `LookupDecisionAsync`. `UpdateEndpointAsync` reverifies, then records the
relocation durably before changing `ResourceUrl`. Start the Registration manager before the
federation manager.

The policy is the sole owner of the opaque manifest. Its contract is narrowed so the Registry owner never
parses it: `ComposeManifest(current, binding)` must write the typed `XRegistryProxyBinding` (local key,
verified target, locator, format and the source authority key of the retained assignment) and keep every
other record, and `ReadProxyBindings(checkpoint)` must read them back exactly. The owner reads each candidate
back and refuses to publish one that loses or alters a binding. Policies can embed the versioned
`XRegistryProxyBindingCodec` record set in their own manifest framing; the journal format is unchanged.

After restart, `ReadFederationProxyBindingsAsync` returns the bindings of the selected checkpoint, each
checked against the retained assignment, without placing anything. `RestoreFederationProxyAsync(binding,
verifier)` requires the exact binding to be selected durable state before any remote contact, then remote
re-verification through the recorded locator (a failure returns `NotVerified` and places nothing), then
policy authorization of the current revision. It re-exposes the logical Proxy without publishing a revision.
Federation startup with the same configured binding takes the same path after its own verification.
If the configured endpoint differs from the stored endpoint, startup fails with
`Bad_InvalidState` and leaves the binding unchanged. After relocation, configure
the stored endpoint and its verification provider before restarting. Only an
explicit `UpdateEndpointAsync` can change the locator.
Withdrawal of a binding and removal on shutdown are not yet implemented.

Standalone Groups are persisted by a separate `GroupAdmissionPolicy` (`IXRegistryGroupAdmissionPolicy`)
over the same manifest. `AdmitRegistryGroupAsync(groupId)` authorizes the exact revision, reserves the
GroupId under the policy's source authority key in the retained Group collection assignment (refused when
that collection has no retained evidence), records empty retained evidence for the Group's Resource
collection and publishes the typed `XRegistryGroupBinding`; only a `Durable` decision places the Group.
After restart, `ReadRegistryGroupBindingsAsync` returns the selected records, each checked against both
retained collections, and `RestoreRegistryGroupAsync(record)` re-exposes the exact selected record after
policy authorization of the current revision, without publishing a revision. A configured Group name, an
unselected candidate, a changed record or an unreadable manifest restores nothing. Codec format 2 carries
Group records ahead of Proxy bindings; format 1 still decodes as having no Groups. Each owner refuses a
candidate that loses the other's records. Restoring a Group does not restore its Proxies, which still
need remote re-verification. Deleting a durably admitted Group returns `Bad_NotSupported` because durable
Group withdrawal is not implemented. Groups created through the `CreateGroup` Methods stay non-durable,
and Group `Epoch`, timestamps and labels are not persisted.

#### Following and relocating a proxy

The client walks four direct inverse `Organizes`
references from the pinned logical Resource to the pinned Registry. It verifies
the concrete types, qualified entity BrowseNames and each folder's exact
`CollectionName` before using the Resource. Folder BrowseNames may differ from
the model keys. A flat path or an alternative owning ReferenceType is not used
by the verifier.

Use the independently selected remote client and trusted binding to follow metadata obtained from
the local referencing Session:

```csharp
ResourceTypeClient logical = await remote.FollowExternalReferenceAsync(
    localSession, proxyNodeId, binding, ct);
try
{
    ResourceVersionsTypeClient? versions = await logical.GetVersionsAsync(telemetry, ct);
    ByteString document = await logical.ReadDocumentAsync(ct: ct);
}
finally
{
    await logical.Session.CloseAsync(CancellationToken.None);
    logical.Session.Dispose();
}
```

Close any explicit file handles before releasing the returned binding.
In-place session recreation, native/managed channel replacement or map mutation
invalidates it; it cannot redirect a later Open/Read to another peer. Acquire a
fresh verified binding after authorized same-origin relocation or table changes.

The client validates the actual scalar declarations as well as their values: `OriginRegistry`
must declare the generated xRegistry Origin type used by the client build,
`ExternalReference` must declare `ExpandedNodeId`, and
`ResourceUrl` and the remote Group/Resource `Xid` must declare `String`. Wrong DataTypes or ranks
fail with `Bad_TypeMismatch`, even if the encoded value would otherwise look valid.

`ExternalReference.ServerIndex` resolves through the referencing Session's `ServerUris`;
zero means that referencing application. An index-only namespace resolves through that Session's
`NamespaceUris`. The resulting portable identity is then resolved against the selected remote
Session's current namespace table. Neither an old Session's indexes nor a source server's indexes
are reused as remote identity.

A default-Version change leaves the logical target, origin and local Xid unchanged. A new FileType
handle reads the new default; a handle opened before the switch retains its original exact bytes.
The independent content fast path may be removed or replaced without changing these identities or
invalidating the logical handle. `FederatedDocument`, `ContentIdProvider` and the legacy
`RemoteRegistryNamespaceUri` content-lookup hint do not gate proxy publication. The legacy
`RemoteServerIndex` hint is ignored; the current ServerArray index is derived from the pinned
ApplicationUri when the reference is read.

For an authorized endpoint relocation, establish a replacement trusted Session/client and call:

```csharp
await federation.UpdateEndpointAsync(replacementEndpointUrl, replacementClient, ct);
```

This verifies the **same** pinned origin, logical target and Xid before changing only `ResourceUrl`.
Failed or cancelled verification leaves the published binding unchanged, including cancellation
while waiting for another update or after a provider returns. An origin change requires a new
binding, not a locator update. Startup verification and locator updates are awaited and serialized;
no connection manager, automatic URL fetch, resolver or content cache is created.

These are the bounded client/provider and proxy-publication surfaces for the xRegistry federation
and WoT Connectivity federated-origin contracts. They do not implement automatic federated
dependency acquisition, durable federation-record storage or projection restore/startup orchestration.
Hosts retain their trusted configuration and obtain fresh provider verification on reconstruction.
This support alone is not a claim of Full, XREG-Federation or WOTC-Federation conformance.

### Labels

`RegistryType`, `GroupType` and each Version `ResourceType` expose a `Labels` Object of type
`AttributesType`. Version label Methods use that Version's `Epoch`, increment it, update Version
`ModifiedAt`, and emit `VersionUpdated` when events are enabled. Resource Meta is distinct:
`MetaEpoch`, `MetaLabels`, `MetaCreatedAt`, and `MetaModifiedAt` are owned by the logical Resource
and mirrored on its generic Version files. The logical `Labels` container forwards mutations to
the default Version using that Version's epoch. Meta label Methods use `MetaEpoch`, update only Resource Meta, and emit
`ResourceUpdated`. Adding or removing a Version advances Resource Meta; modifying Version bytes or
Version labels does not.

`AddAttribute` uses the exact label key as the `BrowseName` text. Keys must contain 1 to 512
Unicode scalar values and no C0 or C1 controls. Invalid keys return `Bad_InvalidArgument`. The
label value may be empty. Each successful `AddAttribute` advances the owning counter once, even
when it sets the existing value.

Both Methods check a nonzero `ExpectedEpoch` against the committed counter immediately before
the update. A stale or unavailable counter returns `Bad_InvalidState`. Zero skips the comparison.
After that check, `RemoveAttribute` returns `Bad_InvalidArgument` for a missing label, even at the
maximum counter. A change that would increment `UInt32.MaxValue` returns `Bad_OutOfRange`.
Rejected calls leave labels, counters and modification times unchanged and emit no mutation event.

### Native xRegistry events

The xRegistry model includes `XRegistryEventType` and the 19 concrete registry, model,
capabilities, group, resource and version event types. The model source generator emits the typed
`*EventState`, `*EventTypeRecord` and `EventFilters.Build(...)` surfaces directly from the NodeSet.
Applications subscribe with the standard OPC UA event APIs; there is no separate xRegistry
subscription protocol and no CloudEvents document is serialized into a Variable or Method.

Generic event publication is disabled by default. Enable it only with a stable absolute source URL
and the concrete registry's canonical collection/document attribute names:

```csharp
options.EventsEnabled = true;
options.EventSourceUrl = "https://registry.example.com";
options.GroupsAttributeName = "groups";
options.ResourcesAttributeName = "resources";
options.ResourceDocumentAttributeName = "schema";
```

Incomplete enabled configuration throws during node-manager construction. `SourceUrl` is the
configured registry URL, independently of the OPC UA endpoint and event `SourceNode`; `Subject` is
the changed entity xid. The RC exposes the optional transaction property as `TxId`
instead of `CorrelationId`. The generic stack leaves it absent when the Method
does not return a corresponding transaction identity.

`SourceNode` identifies the native AddressSpace source rather than the registry URL. A version event
uses that Version's exact `ResourceType` file. A Resource event uses the stable logical Resource,
including after default changes; `ResourceCreated` and `VersionCreated` therefore have distinct
sources. Registry, model, modelsource, and capabilities events
always use the registry root. A deleted event retains the removed source's former `SourceNode` and
`SourceName`, but is reported through the nearest surviving notifier so subscriptions continue to
receive it.

One successful Method mutation, dirty file `Close`, or post-startup projection reconciliation is
coalesced into one logical event batch. Events in a batch share one `Time`; duplicate
type-and-subject changes are merged; `Changed` names are ordinally sorted and de-duplicated; and
deleted/created/updated precedence is applied per subject. Initial projection is a silent baseline,
and failed, stale, idempotent, clean-close and no-op interactions emit nothing. Recursive deletion
reports version leaves before resources, groups and their surviving parent update.

When creating or deleting a Version selects another default for a surviving Resource,
`ResourceUpdated.Changed` includes `meta.defaultversionid` and every non-null delegated attribute
from either the old or new default, as well as the membership and Meta changes. This includes
Version timestamps, labels, format/content type and the configured document attribute when present.
Selection alone does not emit `VersionUpdated`. Deleting a non-default Version names only
membership and Meta changes in the Resource update.

The registration manager registers its registry root with the node manager's root-notifier API.
Consequently a MonitoredItem on `ObjectIds.Server` receives descendant group, Resource, and Version
events, while monitoring the registry or a narrower notifier remains supported.

Enabling XREG-Events commits the implementation to every event marked MUST by the xRegistry event
specification for each supported mutation mechanism. `RegistryCreated`, `RegistryDeleted`, and
descendant events caused by deleting an entire registry are recommendations because registry
creation/deletion is outside the core mutation API. Descendant events produced by recursive group or
resource deletion are required and are never suppressed.

The stack publishes native OPC UA events only. If an application separately serializes one of these
events as CloudEvents JSON, it maps the opaque `BaseEventType.EventId` bytes to the CloudEvents `id`
using standard Base64 encoding.

For projected domain registries, existing `IXRegistryProjectionStrategy` implementations and the
original six-parameter `XRegistryProjectionContext` constructor remain supported when events are
disabled. Event-enabled strategies additionally implement
`IXRegistryProjectionGenerationProvider`, which captures projection data and event metadata from one
immutable generation. `IXRegistryVersionedProjectionStrategy` is additive and lets a domain honor
explicit/server-assigned Version ids, materialize stable per-Version NodeIds, and separate Version
labels from Resource Meta without breaking existing strategies.
`IXRegistryProjectionContextualDelete` is an additive, optional capability for Group, Version and
Resource deletes. When a strategy implements it, the engine passes the same `ISystemContext` of the
delete call (and thus the caller's `IOperationContext`) instead of the context-free members, which
remain in use for legacy strategies.

`XRegistryProjectionContext.ProjectionDispatcher` optionally orders current-state
reconciliation with a domain's notification delivery. The engine uses it for
native mutation-triggered reconciliation as well as direct
`ReconcileProjectionAsync` calls. Each dispatched operation uses its captured
admission-time generation rather than rereading a later snapshot when it runs,
so an earlier operation cannot apply later removals ahead of queued notifications.
Supplied immutable transitions retain their
caller's existing ordering and do not recursively dispatch. Without this
callback, the engine retains its direct reconciliation behavior. The WoT registry
uses its existing FIFO so native deletion cannot remove a Version/notifier ahead
of an already queued failure. This callback does not create a new durable
transaction or generation owner.

Providers that need an asynchronous owner acquisition can opt into
`IXRegistryAsyncProjectedResourceFileHandleForwarder`,
`IXRegistryAsyncProjectedContentlessResourceFile` and `IXRegistryPreparedResourceFile`.
The existing file and logical pin tables still own the handles; synchronous providers
retain their existing paths. The stock [WoT Version lease provider](WotCon.md#version-leases)
uses these capabilities without adding retention or activation options to the generic registrar.

## Server-side usage

The Registration manager requires exactly one of `RegistrationModel` and
`RegistrationMount`. This standalone example assumes a domain NodeSet that
declares concrete subtypes of `RegistryType`, `GroupType`, `ResourceType` and
`ResourceVersionsType` with numeric identifiers 101–104, respectively. Use the
identifiers, namespace and collection names from your own model. For an existing
facility component, [configure a mount instead](#registration-lifecycle-and-auto-bootstrap).

```csharp
static void ConfigureRegistration(XRegistryServerOptions options)
{
    const string domain = "http://example.org/UA/MyRegistry/";
    options.RegistryNamespaceUri = domain;
    options.GroupsAttributeName = "groups";
    options.ResourcesAttributeName = "resources";
    options.RegistrationModel = new XRegistryRegistrationModel(
        new ExpandedNodeId(101u, domain),
        new ExpandedNodeId(102u, domain),
        new ExpandedNodeId(103u, domain),
        new ExpandedNodeId(104u, domain));
}
```

The identifiers alone do not load the declarations. The base manager loads
the generated xRegistry model. Add the domain model in the same manager's
`DefineAddressSpace` override. Here `AddMyRegistry` is the loader generated
from the example domain NodeSet:

```csharp
public sealed class MyRegistrationNodeManager(
    INodeProviderContext server, ApplicationConfiguration configuration, XRegistryServerOptions options)
    : XRegistryRegistrationNodeManager(server, configuration, options)
{
    protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
    {
        base.DefineAddressSpace(definition);
        definition.AddNodes(static context => new NodeStateCollection().AddMyRegistry(context));
    }
}
```

Configure the options before constructing the managers:

```csharp
var options = new XRegistryServerOptions
{
    ContentIdProvider = new MyContentIdProvider(),

    // Optional: pre-publish one resource on the fast path at start-up.
    PublishSeedResource = true,
    SeedDocument = seedBytes,
    SeedFormat = "avro",
};
ConfigureRegistration(options);

var registration = new MyRegistrationNodeManager(server, configuration, options);
var fastPath = new XRegistryFastPathNodeManager(server, configuration, options);
var federation = new XRegistryFederationNodeManager(server, configuration, options);
```

All three managers derive from `AsyncCustomNodeManager`. Register them through the server's
`AddNodeManager(IAsyncNodeManagerFactory)` overload; the factory's `CreateAsync` returns an
`IAsyncNodeManager`. Direct construction and `AddXRegistryServer` options/provider registrations
are supported. Startup, node publication/removal, session cleanup, and event
delivery are awaited rather than routed through a synchronous node-manager wrapper.

The registry's companion model is **compiled into the assembly** by the OPC UA model source
generator: `Opc.Ua.XRegistry.NodeSet2.xml` is a generator input (`AdditionalFiles`), so the
ObjectTypes, Methods, Variables, NodeId constants, `NodeState` classes and typed
[ObjectType proxies](../tools/Opc.Ua.SourceGeneration/readme.md) are emitted at build time. No
NodeSet2 XML is parsed at runtime.

A concrete registry composes its own companion model on top of the base model in dependency
order, declaring `RequiredModel` on the xRegistry namespace in its NodeSet.

### Async lifecycle

Custom subclasses override the async lifecycle hooks and await their base implementations.
Use `AddressSpace.AddNodeAsync` and `AddressSpace.RemoveNodeAsync` for runtime graph mutations. In-memory lookups
such as `Find` and `FindPredefinedNode<T>` are synchronous. Hosting and custom callbacks use the
async interface without blocking on tasks.

Cancellation is observed before a registration mutation starts and during document reads. Once
a dirty Close consumes its handle, or a deletion changes the graph, the manager finishes the
commit/cleanup even if the caller subsequently cancels. Await `DeleteAddressSpaceAsync` before
disposal to drain active operations and release handles without disposing the injected store.
Failed or cancelled startup removes its partially indexed nodes and does not publish incomplete
external references. Await successful startup before invoking registration Methods; a failed
startup can be retried on the same manager.
Deletion cleanup attempts every removed subtree and stored document before reporting callback or
storage failures. Removals that could not complete are retried before an explicit deletion or during
teardown, never midway through an unrelated file operation. Retiring resources reject new file
handles and label mutations.
See [Async server support](AsyncServerSupport.md) for the async base's hosting and notification
contracts.

> **Note:** the instance identifiers in `XRegistryWellKnown` are outside the
> model's allocated range in the registry namespace.

### Resource-exhaustion bounds

The registration Methods are remotely callable, so `XRegistryServerOptions` bounds every unbounded
dimension. Exceeding a bound fails the call rather than the server:

| Option | Default | Enforced on | Status code |
| --- | --- | --- | --- |
| `MaxConcurrentUploads` | 64 | `CreateResource` / file `Open` | `BadTooManyOperations` |
| `MaxResourceBytes` | 16 MiB | file `Write` | `BadRequestTooLarge` |
| `MaxRegisteredResources` | 4096 | `CreateResource` | `BadTooManyOperations` |

## Client-side usage

The client layer is built entirely on the **source-generated ObjectType proxies** — no hand-rolled
service calls. `XRegistryClient` is an **abstract** base carrying the xRegistry-level API;
`GenericXRegistryClient` is the sealed implementation for callers that only need the base model,
and a domain registry client derives from the same base:

```mermaid
classDiagram
    XRegistryClient <|-- GenericXRegistryClient
    XRegistryClient <|-- SchemaRegistryClient
    XRegistryClient <|-- WotRegistryClient
    note for XRegistryClient "Abstract"
    note for GenericXRegistryClient "Sealed; any registry namespace"
    note for SchemaRegistryClient "Domain registry"
    note for WotRegistryClient "Domain registry"
```

Tools that decode xRegistry structures on an existing session can call
`session.MessageContext.Factory.EnsureXRegistryTypes()`. This registers the encodings
from the compiled model; it does not negotiate compatibility with a different wire layout.

`ResolveResourceAsync` reads through `ReadBytesAsync`, so a document larger than
the session's `MaxByteStringLength` is fetched with
range-based reads rather than failing. It returns a **null** `ByteString` — check `IsNull` — when no
fast-path node is registered, so the caller can fall back to a Browse or a registry-specific download:

```csharp
var client = new GenericXRegistryClient(session, "http://example.org/UA/MyRegistry/", telemetry);

ByteString document = await client.ResolveResourceAsync(contentId, ct: ct).ConfigureAwait(false);
if (document.IsNull)
{
    // Not registered on this server — fall back.
}
```

Registering a document drives the model's own lifecycle: the group's `CreateResource` creates the
version and opens it for writing, and the document is streamed through the `FileType` methods that
`ResourceType` inherits.

```csharp
ResourceRegistrationResult registered = await client.RegisterResourceAsync(
    groupNodeId,
    resourceId: "urn:my:resource",
    document: documentBytes,
    ct: ct).ConfigureAwait(false);

NodeId resourceNodeId = registered.ResourceNodeId;
string assignedVersionId = registered.AssignedVersionId;
```

Groups, idempotent registration and deletion are covered by the same convenience layer. Delete takes
the node's `ExpectedEpoch`, so a caller working from a stale read is rejected rather than clobbering a
concurrent change:

```csharp
// The registry root sits at a well-known identifier in the registry namespace, so there is no
// need to Browse for it.
GroupRegistrationResult group = await client
    .GetOrCreateGroupAsync(client.RegistryNodeId, "schemas", ct)
    .ConfigureAwait(false);

// Only streams the document when it actually created the version.
ResourceRegistrationResult resource = await client.GetOrRegisterResourceAsync(
    group.GroupNodeId, "urn:my:resource", documentBytes, ct: ct).ConfigureAwait(false);

if (resource.Created)
{
    // The version is new on this server.
}

await client.DeleteResourceAsync(resource.ResourceNodeId, expectedEpoch, ct).ConfigureAwait(false);
await client.DeleteGroupAsync(group.GroupNodeId, groupEpoch, ct).ConfigureAwait(false);
```

Both results are `readonly record struct`s, so they carry named members instead of positional tuple
elements and still deconstruct when that reads better:

```csharp
(NodeId nodeId, string versionId, bool created) = resource;
```

The typed proxies are also available directly for domain clients to build on:
```csharp
GroupTypeClient group = client.GetGroup(groupNodeId);
(NodeId nodeId, string versionId, uint fileHandle, bool created) =
    await group.GetOrCreateResourceAsync("urn:my:resource", string.Empty, true, ct)
        .ConfigureAwait(false);

ResourceTypeClient resource = client.GetResource(nodeId);
if (created)
{
    await resource.WriteDocumentAsync(fileHandle, documentBytes, ct: ct).ConfigureAwait(false);
}
else
{
    await resource.CloseAsync(fileHandle, CancellationToken.None).ConfigureAwait(false);
}
```

Prefer the registration helpers above when the client can change sessions. They keep the allocation,
write and close on the issuing session. If [local delivery](ComplexTypes.md#failure-buffering-and-limits)
fails after the server opened the version, inspect the original response and `CleanupResult` before
deciding whether to retry. A failed conversion does not mean that the version was not created.

### Extending for a domain registry

A domain model subtypes the xRegistry base types — for example a schema registry declares
`SchemaFileType : ResourceType` — so the generator emits a proxy chain that mirrors the OPC UA
hierarchy (`SchemaFileTypeClient : ResourceTypeClient : FileTypeClient`). Two things follow:

* A **domain client** derives from `XRegistryClient` and inherits the whole lifecycle. Helpers
  written as extension methods over a base proxy (such as `WriteDocumentAsync` on
  `ResourceTypeClient`) are directly callable on the domain proxy, with no inheritance in the
  client layer.
* A **generic client** still drives a domain registry, because a domain instance *is* an instance
  of the base type. Discovery must be subtype-aware (browse with `includeSubtypes`, test with
  `IsTypeOf`) rather than comparing TypeDefinition NodeIds for equality.

#### Registry roots that are not well-known

`XRegistryWellKnown.RegistryObject` (`65000`) is *provisional*, and a domain registry generally
declares its own root instead — the WoT Connectivity registry publishes `WoTRegistry` as a
`HasComponent` child of the `Server` object, which a client discovers by Browse. Pass the resolved
NodeId to the constructor so the root is a construction-time input that cannot subsequently drift:

```csharp
public sealed class WotRegistryClient : XRegistryClient
{
    public WotRegistryClient(ISession session, NodeId registryObjectId, ITelemetryContext telemetry)
        : base(session, Namespaces.WotCon, registryObjectId, telemetry)
    {
        Proxy = new WoTRegistryTypeClient(session, registryObjectId, telemetry);
    }
}
```

`RegistryNodeId` then reports that root, and every inherited lifecycle method targets it. Passing a
null NodeId selects the well-known root, so the overload stays equivalent to the namespace-only
constructor. `GenericXRegistryClient` exposes the same overload, so a caller can drive a domain
registry without deriving a client at all:

```csharp
var registry = new GenericXRegistryClient(
    session, Namespaces.WotCon, wotRegistryNodeId, telemetry);
```

`Opc.Ua.WotCon.Client` is the worked example: `WotRegistryClient` derives from `XRegistryClient`,
inherits `Session`, `RegistryNodeId` and the group/resource lifecycle, and adds only WoT-specific
surface — the `ForServerAsync` Browse resolution, the reserved Thing Description / Thing Model
groups, a typed `Refresh` result and a dependency-ordered bulk load.

## Well-known identifiers

`XRegistryWellKnown` carries the base companion namespace URI and the provisional NodeIds a generic
registry materializes. A concrete registry reuses the same numeric identifiers inside **its own**
namespace, so the client-side lookup logic is shared.

> **Note:** the NodeIds are *provisional*. Final identifiers are assigned by the OPC Foundation.

| Member | Value | Meaning |
| --- | --- | --- |
| `XRegistryNamespaceUri` | `http://opcfoundation.org/UA/xRegistry/` | Abstract base companion namespace |
| `RegistryObject` | 65000 | The registry root, a `RegistryType` instance |
| `FederationProxyObject` | 66001 | Federated resource proxy, a `ResourceType` instance |
| `FirstDynamicInstance` | 100000 | Start of the range allocated to runtime groups and resources |

Everything else — the ObjectTypes, their Methods and their Variables — comes from the compiled model
via the generated `ObjectTypeIds`, `MethodIds` and `VariableIds` classes.

## Related documentation

* [Source generation](../tools/Opc.Ua.SourceGeneration/readme.md) — how the companion model and its typed proxies are compiled into the assembly.
* [Node management](NodeManagement.md) — the node manager model the three managers build on.
* [PubSub (Part 14)](PubSub.md) — the PubSub Schema Registry specialization of this model.
