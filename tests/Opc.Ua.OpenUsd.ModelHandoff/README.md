<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OpenUSD Binding/Scene model handoff (B-W1)

This isolated probe imports the exact 217-node Binding and 196-node Scene models
from `ae2cf440101f16209033e82c35196edb05451e6a` into the actual SDK OpenUSD type
project. It does not replace the production AdditionalFiles. The two NodeSets,
allocation CSVs, Binary/XML schemas, manifests, profiles and dependency sources
stay outside the SDK worktree. The normative Cloud `9597b741…` and reciprocal
OpenUSD `f0a7177…` pins are unchanged. The generated SDK probe uses the separate
Cloud `880a93ac…` candidate through the shared C01b model override, which
adapts the renamed origin type in intermediate source only.
There is only one xRegistry model URI and one generated xRegistry assembly in
the resulting candidate graph. Direct type resolution across both Cloud
editions does not establish inherited event or runtime equivalence.

The older Binding v1 corpus is separate. Its CE source-byte fingerprint is
not reverified by this probe; do not substitute the recovered CE Git bytes
for it.

Run from an SDK worktree with PowerShell 7, using authorized local archives
and a new external destination. Neither the source bytes nor build outputs
from this run are for publication.

```powershell
$target = 'D:\temp\openusd-restart\inputs\metaverse'
$reciprocal = 'D:\temp\openusd-restart\inputs\reciprocal'
$cloud = 'D:\temp\cloud-c01a-880a93ac-r01'
.\tests\Opc.Ua.OpenUsd.ModelHandoff\Stage-OpenUsdModelHandoff.ps1 `
    -Destination D:\temp\openusd-bw1-probe -Metaverse $target `
    -ReciprocalMetaverse $reciprocal -CloudHandoff $cloud -Framework net10.0
```

The script verifies both the original and staged file hashes. MSBuild is
capped at two nodes; the destination receives isolated build outputs, a
binlog and TRX per selected framework. NuGet vulnerability auditing uses
all dependencies at low severity or higher, with missing audit data failing
the probe.

## Evidence boundaries

The exact IDs below refer to the Binding and Scene `ctt-tests.md` files at
`ae2cf440…`. They identify the authored case to which each assertion
contributes. A generated object or a codec vector does not execute a CTT
procedure that needs Browse, Read, Call, security, state mutation or a backend.

| Probe | Authored case(s) | What it checks |
| --- | --- | --- |
| `ModelDeclarationsAndAllocationsAgree` | `CTT-OU-Namespace-01`, `-04` (source preconditions only) | Both exact source namespace and schema URIs, allocation/class join and unique IDs. |
| `BindingCloudDependencyResolvesInBothLockedEditions` | `CTT-OU-Namespace-02` | Declared version/schema URI and all six qualified direct roots across both locked Cloud editions. |
| `GeneratedBindingSelectorsAndFieldIdentityMatchFrozenDeclarations` | Shared generated consumer contract | Qualified representation placeholders, source and target Properties, component selectors, and PubSub field identity. No `HasAddIn` instance ownership, delivery, or grant is inferred. |
| `GeneratedArtifactTypesResolveExactQualifiedSupertypes` | `CTT-OU-Namespace-03`, `-04`; `CTT-OU-ArtifactRegistry-01` | Qualified type IDs, names and supertypes, generated inheritance and abstract flags under two namespace orders. |
| `RootFactoryMaterializesQualifiedDiscoveryFolders` | `CTT-OU-Discovery-02` through `-05` | Declaration and factory topology, including empty folders and no Cloud-qualified alias. No Server mount or Translate request. |
| `RegistryFactoriesMaterializeTypedCollectionsAndDropLegacyIds` | `CTT-OU-ArtifactRegistry-01`, `-02`, `-03`, `-05` | Factory-provided typed collections and identity fields; no retired identifier Properties. No registration/ownership operation or `Model` file body. |
| `GeneratedAssetDeliverySeparatesSourceAndVersionIdentity` | `CTT-OU-ArtifactRegistry-02`, `-03`, `-05` (detached shape only) | Mandatory Registry accessors and distinct Files; qualified collection placement, source text versus BrowseName, and logical Resource versus exact Version under both namespace orders. Values are fixtures, not owner-issued state. |
| `GeneratedRegistrationSignaturesAreFamilySpecific` | `CTT-OU-ArtifactRegistry-07`, `-17` | Declaration-only signature, qualified argument Properties and exact response arity/types. No mutation, inherited-call result or event assertion. |
| `ClosureDeclarationsPreserveQualifiedTypesRanksAndReadMasks` | `CTT-OU-AssetDelivery-01`, `-02` | Read-only closure declaration types, ranks and modelling rules. No stable-snapshot or inventory proof. |
| `BindingEnumerationsMatchBothSchemas`, `BindingAssetEnumsMatchPeerBinary` | `CTT-OU-Namespace-05` | All nine generated enum label/integer sets agree with NodeSet, BSD and XSD; representative peer Binary values match. |
| `ProfilesKeepPathInvalidationOptionalAndDeclareItsRevisionProperties` | `CTT-OU-PathInvalidation-01` | Exact revision declarations and profile inputs, not revision behavior or conformance claims. |
| `SceneVariantSelectionMatchesPeerBinaryAndJson` | `CTT-OUS-CompositionProvenance-04` | Encoding IDs for three Scene structures and independent peer Binary/JSON vectors for one named selection type; no authored/composed Scene comparison. |

## B-W6 runtime rewrite map (not implemented here)

| Existing site | Required change after Cloud and consumer gates |
| --- | --- |
| Registry (`102`, `103`, `106`, `107`) | The `Artifacts` factory creates mandatory `Xid`, `Epoch`, `SpecVersion`, `Capabilities` and `Model`. Write the first three through their existing accessors and bind existing File objects; the four `Add*` calls are invalid. `Capabilities == null` is no longer an initialization sentinel. The Registry owner must supply the committed identity/epoch, edition and both File bodies. |
| Group (`122`, `126`, `220`) | `Xid` is mandatory. `GroupId` is not a Property. The Group has an xRegistry-qualified BrowseName under the Binding-qualified `usdassetgroups` or `usdschemaplugingroups` collection; `AssetContainerId` or `PluginName` preserves source text. The collection owner assigns and admits the identifier; neither the source string nor a local child scan is an allocation decision. |
| Resource and Version (`162`, `178`, `242`, `248`) | `Xid` is mandatory. `ResourceId` is not a Property on either node. The exact Version uses its own xRegistry-qualified BrowseName under its logical Resource's `Versions`; only the logical Resource carries the default `VersionId` and owns the collection. Group/Resource `Epoch` is optional in the model. The selected owner receipt must return separate committed logical Resource and exact Version identities before `Stage.Assets` can project a non-owning reference. |
| Bootstrap flow and four generated domain Methods | Authorization, persistence, collection-qualified identity, epochs, no-op retry and events must share one atomic admission decision. `Create*` returns a NodeId; `GetOrCreate*` adds `Created`. Do not wire inherited collection-ambiguous Methods as aliases. The stock 131-node Registry path is not a Cloud436 owner contract. |
| `OpenUsdConnector.Assets.cs:45–108,208–248`; `OpenUsdModel.cs` | Select exact Versions through the closure manifest, not layer-kind hints or flat identity. Replace handwritten IDs/enums with generated client metadata when the import lands. The candidate does not change these consumers or any provider. |

Use this single `OpenUsdModelHandoff.targets` for both model lanes. For
consumer probes, pass the same `OpenUsdModelInputs`, `C01bTargets`,
`XRegistryC01bRoot`, `CustomTestTarget`, and isolated artifacts path used in
the model qualification. A consumer's ordinary build has no staged inputs.
Compiler acceptance alone does not establish runtime equivalence.

With those inputs and `-p:XRegistryCloud436Registration=true`, the
`Opc.Ua.XRegistry.RegistrationHandoff.Tests` project also exercises the
native owner with the generated `Artifacts` component. It uses fixture-owned
Registry metadata and groups to browse both Binding-qualified collections
through one registered owner, checks collection isolation and rollback on a
wrong qualification, and checks that the mount does not enable mutation.
The same project exercises opt-in owner admission against a real local journal
with a fixture-only authority: it checks retained allocation and separate
generated logical/exact identities after reopen, and no placement after denial
or a lost durable reply. Those admission-only cases do not qualify wire
registration or File transfer.
The hosted delivery case in that project also runs the staged OpenUSD Server
consumer with a fixture-only authority. An encrypted loopback Session browses
the Stage's non-owning asset link and reads the exact Version and both existing
Registry files. A separate hosted case reads the typed ClosureManifest for three
explicitly configured layers, including two same-named layers in different
directories and a dependency anchored with `../`. It verifies that unresolved,
denied and conflicting members leave the Stage without a complete snapshot.
The staged Connector reads that same signed snapshot with logical File opens
disabled by the fixture, preserving both same-named files under their distinct
paths. It also refuses absent, mismatched and changed manifests without caching.
The signed closure fixture admits its Group through the mounted owner before
delivery. Additional journal cases verify retained Group identity on reopen,
preservation of existing payload records, and no placement after revocation or a
lost durable Group response.
The Site Composition hosted case starts the actual sample manager with a
fixture-configured mount and streams its embedded `Site.usda` through the
staged connector. The staged samples require a host-supplied mount and
explicit Group and asset admission policies; ordinary builds retain their
legacy bootstrap. This does not install production grants or qualify sustained
delivery.

The staged `Opc.Ua.OpenUsd.Tests` asset, viewport, and Generator fixtures use
certificate-pinned loopback sessions with grants limited to their configured
Groups and exact assets. Stock assertions for flat file discovery,
identifier sanitization and optional digests remain on the stock path. The
corresponding staged cases verify exact-Version reads and refusal before
caching, not fallback to the flat path. Scene RC2 georeference fixtures
verify that vendor coordinates are retained without publishing a portable
anchor when the governing CRS, ellipsoidal height, or tangent plane is absent.

On the recovered SDK base `6b7468d37`, the exact-model Server build still
reports eleven Binding errors in `UsdAssetDelivery.cs` (generated mandatory
Registry members and retired `GroupId`/`ResourceId`) and ten Scene errors
in the materializer and exporter (connection and relationship reference names,
`UsdCollectionApiState`, and georeference ancestry). Those are consumer
gates, not failures of the generated model probe.

Live NamespaceArray/Browse/Translate, method Call/authorization,
concurrent/restarted identity allocation, closure ownership, events and native
execution remain gated. Scene snapshot/USDA fixtures and B-W10 packages are
outside this handoff.
