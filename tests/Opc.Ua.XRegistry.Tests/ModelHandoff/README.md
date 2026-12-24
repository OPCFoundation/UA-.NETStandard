<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# xRegistry model handoff (C01)

The Cloud `880a93ac` NodeSet is a staged build input, not a production pin.
The default SDK uses the separate 131-node draft model with 630xx identifiers.
The 397-node tested comparison (`7f1b4a3`) and the 384-node previous Cloud edition
(`208c7d32`) are neither of those inputs.

## Reproduce the source checks

From the SDK checkout, use PowerShell 7.4+ and a GitHub CLI account with access to
the member repositories. Keep the staged bytes outside the checkout.

```powershell
$handoff = Resolve-Path '.\tests\Opc.Ua.XRegistry.Tests\ModelHandoff'
$root = 'D:\temp\cloud-c01a-880a93ac-r01'
& "$handoff\Stage-XRegistryModelHandoff.ps1" -Destination $root
& "$handoff\Test-XRegistryModelHandoff.ps1" -Root $root
```

`provenance.xml` records exact commit paths and Git blobs. The model CSV, BSD,
XSD and NodeSet also have independent SHA-256 pins. The generation inputs are
from `model/`, byte-identical to their `docs/assets/model/` mirrors; do not use
the different CSV under `artifacts/`. For C05, the case-fold source is
`upstream\Unicode-17.0.0-CaseFolding.txt` with SHA-256
`ff8d8fefbf123574205085d6714c36149eb946d717a0c585c27f0f4ef58c4183`;
the case-fold generator verifies its own input.

The source checks cover exact allocations, the ordered field deltas and encoding
roles, and the normative-to-target dependency closures from the actual consumer
NodeSets. WoT reaches 299 to 310 Cloud declarations from its `cc508739` vendor.
AI and Binding separately reach 292 to 310 from their respective `9597b741`
vendors. Both Metaverse vendors have the same bytes, but stay independently pinned.
The retained IDs whose reachable declarations change are `2`, `10`, `99`, and
`128` for WoT; `1`, `2`, `3`, `10`, `80`, `86`, `90`, `99`, `108`, `128`, and
`269` for each Metaverse vendor.
The `XREG-CTT-182` check verifies the abstract types and interface declarations
against the authored procedure in source only. It is not a live Browse or Read.

## Isolated SDK generation (C01b)

Pass the same target framework and isolated artifact directory to restore, build,
and test. The override replaces the single xRegistry XML item and carries its
generator metadata forward, including import-only metadata in consumers. Its
intermediate SDK source uses the real generated `OriginDataType` name. It does
not produce an alias or change the checkout's source or model pins.

```powershell
$common = @(
    '-p:CustomTestTarget=net11.0'
    "-p:CustomAfterMicrosoftCommonTargets=$handoff\C01b.ModelOverride.targets"
    "-p:XRegistryC01bRoot=$root"
    "-p:ArtifactsPath=$root\build-net11"
)
dotnet build '.\src\Opc.Ua.XRegistry\Opc.Ua.XRegistry.csproj' @common
dotnet test '.\tests\Opc.Ua.XRegistry.ModelHandoff.Tests\Opc.Ua.XRegistry.ModelHandoff.csproj' @common
```

The opt-in test project decodes fixed Binary and Compact JSON fixtures through
the generated SDK and encodes them into the other form. It distinguishes absent
and present-empty optional fields and uses a typed Constraints ExtensionObject.

| Model structure | Binary / JSON encoding IDs | Required rewrite |
|---|---|---|
| `CapabilitiesDataType` | `11` / `12` | Append optional `Views`; honor its encoding mask. |
| `CapabilitiesSnapshotDataType` | `129` / `130` | Make `Available` optional; append optional `Views`, shifting existing mask bits. |
| `CapabilitiesDocumentDataType` | `225` / `226` | Append the `Views` field. |
| `GroupModelDataType` | `261` / `262` | Append subtype-capable `Constraints`. |

Federation uses the generated `OriginDataType` from the staged model:
`OriginRegistry` declares `i=118`, with Binary `i=119` and JSON `i=120`.
The staged RegistrationHandoff tests exercise the Client's origin-read path
with Binary values and a controlled Session. This is not a live federation
test or permission to accept the stock encoding on the staged model.

The unchanged encoding IDs in the table are not evidence of old-layout compatibility.
Rebuild consumers rather than restoring retired `Changed` members (`81`, `87`,
`91`, `100`, `109`) or adding generated-name aliases. Runtime owners must move
collection lookups to the declared typed owners, distinguish exact Version IDs
from logical Resource IDs, and map native events from admitted outcomes.
Consumer compilation, live Browse/Read, runtime CTT, and NativeAOT are separate
gates. Do not activate the target model on the strength of the source or model
assembly checks alone.
