<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC 10100-1 Connectivity Core generated model handoff (C1)

This offline probe compiles the actual `Opc.Ua.WotCon` SDK project with the
exact 392-node XML and allocation CSV from WoT `6d9d1af97816c60a9ddd0030afd70af4b8b42d20`.
The MSBuild override checks both hashes and the normative vendor XML hash before
generation. The CSV has 431 rows: the remaining 39 reserve published IDs for
design-only declarations and do not supply nodes. The normative xRegistry
source remains Cloud `cc50873995b298d7813a107979ab95d1849352d2`.
The independent build uses Cloud `880a93ac74639cb4ae04bdc24425a6c74c73b0d6`
through its staged C01b targets, including their intermediate Origin type
adaptation. All seven direct
WoT references historically resolved at both editions, but their inherited
closure differed (299 versus 310 nodes). This probe does not remeasure that
closure or treat the editions as interchangeable.

Use authorized local inputs outside the SDK checkout. Do not publish the member
sources, generated output, TRX files, or binlogs. The probe is not part of the
solution and does not change ordinary SDK model generation.

```powershell
# Set $wotModel to the authorized model directory at 6d9d1af9, $cloudHandoff
# to the local C01b bundle, and $out to a fresh directory outside this checkout.
$probe = 'tests\Opc.Ua.WotCon.ModelHandoff'
$override = (Resolve-Path "$probe\WotCon.ModelOverride.targets").Path
$cloudEvidence = Join-Path $cloudHandoff 'evidence'
$stage = @(
    "-p:CustomAfterMicrosoftCommonTargets=$override",
    "-p:WotConModelSource=$wotModel",
    "-p:WotConCloudEvidence=$cloudEvidence",
    "-p:XRegistryC01bRoot=$cloudHandoff"
)
foreach ($tfm in 'net48', 'net10.0', 'net11.0') {
    dotnet test "$probe\Opc.Ua.WotCon.ModelHandoff.csproj" -f $tfm -m:2 --nologo `
        --artifacts-path "$out\build-$tfm" --results-directory $out `
        --logger "trx;LogFileName=wot-c1-$tfm.trx" "-p:CustomTestTarget=$tfm" `
        "-bl:$out\wot-c1-$tfm.binlog" @stage
    if ($LASTEXITCODE) { throw "Connectivity model proof failed on $tfm." }
}
```

### Scoped traceability

These are source and generated-contract checks, **not executions of the
authored CTT procedures**. Links identify the exact authored case and its
CU selectors at the pinned revision; the right column states what is tested.

| Authored case / source | Exact CU selectors | Scoped test evidence |
|---|---|---|
| [`CTT-WOTC-MODEL-003`][model-003] | `WOTC-Refresh`, `WOTC-RegistryDiscovery` | `GeneratedStructureDefinitionsMatchTarget`: selector kind values, ordered fields, and Binary/JSON encoding declarations. |
| [`CTT-WOTC-MODEL-004`][model-004] | `1:XREG-Registry`, `1:XREG-Collections`, `1:XREG-Group`, `WOTC-DocumentWrite`, `WOTC-Identity` | `CollectionsOwnQualifiedEntryDeclarations` and `RegistryCollectionKeysUseTheCloudBrowseNamespace`: mandatory collection declarations, source entry ownership, and generated root collection key values, not Browse or Call results. |
| [`CTT-WOTC-LIFECYCLE-020`][lifecycle-020] | `WOTC-Refresh`, `WOTC-DependencySnapshots` | `GeneratedStructureDefinitionsMatchTarget`: snapshot and target structure field order, types, ranks, and optionality, not snapshot values or publication. |
| [`CTT-WOTC-LIFECYCLE-001`][lifecycle-001] | `WOTC-TDValidation`, `WOTC-Events`, `WOTC-Refresh`, `WOTC-VersionLifecycle`, `WOTC-DocumentRead`, `WOTC-DocumentWrite` | `ValidationReasonsUseLocalizedTextWireEncoding`: independent Binary and Compact JSON treatment of the two reason fields only. |
| [`CTT-WOTC-LIFECYCLE-017`][lifecycle-017] | `WOTC-ProjectionMaterialization`, `WOTC-Refresh`, `WOTC-DocumentRead` | `LoadResultMessageUsesLocalizedTextWireEncoding`: independent Binary and Compact JSON for `Message`, not omission diagnostics or publication. |

Other C1 checks cover preserved 1.02 allocation rows, corrected asset successor
declarations, the five `LocalizedText` Properties and the binding title. The
binding XML check exercises the generated body, not an advertised Default XML
encoding node. All 82 authored procedures, 27 local CUs, and inherited profile
claims still need their behavioral evidence; this probe closes none. It does
not replace the active model or qualify combined runtime, NativeAOT, or release.

### Consumer rewrite boundary

To include the scoped C3 qualification, append
`"-p:WotConC3ResolverSource=$resolver"` to `$stage` before running the probe.
Point `$resolver` at the exact recovered C3 `WotConBrowsePathResolver.cs`, not
the ordinary checkout's resolver. The project validates the candidate bytes
and compiles that source against the staged model. The fixture uses the
SDK Browser with a local Browse service double to check continuation,
collection-qualified identities, and exact Version ownership without a
default fallback. It does not compile the full staged WoT client or claim
live Browse, Call, or Refresh conformance.

On the Cloud436 integration line, the pinned model also supports building
`Opc.Ua.WotCon.Bindings`. With the same `$stage` arguments, run:

```powershell
dotnet test tests\Opc.Ua.WotCon.Bindings.Tests\Opc.Ua.WotCon.Bindings.Tests.csproj `
    -f net11.0 -p:CustomTestTarget=net11.0 -m:2 --artifacts-path "$out\build-net11.0" `
    --filter 'FullyQualifiedName~.WotBindingCapabilityTruthTests.' @stage
```

The capability projection writes a `LocalizedText` title without inventing a
locale for a binder that supplied only plain text. This consumer port is for
the staged generated contract; the stock model still declares a `String`.

The staged hosted Registry publishes Groups and logical Resources through their
declared collections. The client takes assigned IDs from the xRegistry-qualified
BrowseNames on those owner edges. Opening a Resource returns the logical entry;
provisioning checks the exact returned Version and its owner instead of looking
up the default. Neither path reads retired `GroupId` or `ResourceId` Properties.

The staged server uses the generated callbacks for the original asset Method
declarations. The Method IDs and input/output argument lists are unchanged.
For the pinned model, the Registry manager owns declarations `173..419`,
including the singleton, while the asset manager owns the published
`1..172` declarations and successors `420..431`. The stock draft's `64000+`
cutoff does not apply to this staged owner split.
The Registry store reads schema 6 `FormatReason` and `CompatibilityReason`
strings without a locale. A durable commit writes schema 7, which retains
both locale and text and is refused by older writers. See
[Manifest schema](../../docs/WotCon.md#manifest-schema).

The target dependency already gates the live WoT projects on a green
`Opc.Ua.XRegistry.Server` and `Opc.Ua.XRegistry.Client` build. The independent
SDK compile does not substitute for either. Before landing the active model:

- Traverse generated owner, collection, and entry nodes. Clients must use
  namespace-qualified entry BrowseNames, not read the retired `GroupId` and
  `ResourceId` Properties. From a Version, resolve its owning logical Resource.
- Use `OriginDataType` in `WotDependencySnapshot` and coordinate the new origin
  shape with Cloud. Initializing a renamed record does not verify federation.
- Adapt `WotRegistryProjection`, validation, persistence, binding capabilities,
  failure events, and materialization results to pass `LocalizedText` through
  without dropping its locale. Replace string-only reads and concatenation with
  an explicit locale policy. Rebind successor instantiation and dynamic
  children in the legacy asset path to
  `CreateInstanceOfWoTAsset2Type` (423) and
  `CreateInstanceOfWoTAssetConfiguration2Type` (429) while retaining the
  separately required published 1.02 surface.

[model-003]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1356
[model-004]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1387
[lifecycle-020]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1048
[lifecycle-001]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L533
[lifecycle-017]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1257
