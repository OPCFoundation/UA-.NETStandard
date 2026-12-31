<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OpenUSD Binding/Scene model handoff (B-W1)

This probe builds the SDK with the checked-in 217-node Binding and 196-node Scene
models and the checked-in xRegistry model. It compares generated declarations
and encodings with authorized source and schema fixtures, which stay outside
the SDK worktree. It does not replace the model inputs to the build.
`Opc.Ua.OpenUsd.Tests` runs the generated model and wire checks that need only
checked-in data. The separate archive project also compiles
`GeneratedOpenUsdContractTests.Archive.cs` for the independent schemas,
profile definitions and allocation sources.

The older Binding v1 corpus is separate. Its CE source-byte fingerprint is
not reverified by this probe; do not substitute the recovered CE Git bytes
for it.

Run from an SDK worktree with PowerShell 7, using the authorized local archive
and a new external destination. Neither the source bytes nor build outputs
from this run are for publication.

```powershell
$target = 'C:\Temp\openusd-restart\inputs\metaverse'
.\tests\Opc.Ua.OpenUsd.ModelHandoff\Stage-OpenUsdModelHandoff.ps1 `
    -Destination C:\Temp\openusd-bw1-probe -Metaverse $target `
    -Framework net10.0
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
| `BindingCloudDependencyResolvesInTheCurrentModel` | `CTT-OU-Namespace-02` | Declared version/schema URI and all six qualified direct roots in the checked-in xRegistry model. |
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

## Hosted runtime tests

`Opc.Ua.OpenUsd.Tests`, `Opc.Ua.Di.Tests`, and
`Opc.Ua.XRegistry.RegistrationHandoff.Tests` build the same current models.
Their loopback fixtures cover scoped admission, exact-Version File reads,
closure and digest refusal, and the sample mounts. These fixtures do not
grant publication authority or qualify an external production deployment.
