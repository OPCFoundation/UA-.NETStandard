<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC 12001-1 Physical AI Core model handoff (C1)

This is an isolated source-generation and codec probe, not the active SDK model
import. It verifies the byte locks in [`provenance.json`](provenance.json),
stages unmodified member-source model assets outside the checkout, and runs
the actual `Opc.Ua.AI` generator with the Cloud C01b override. The staged
materials and generated output retain the upstream notices and are not for
publication. No model or specification prose is committed by this handoff.

From the SDK worktree, use an authorized Metaverse source tree and the local
Cloud C01b handoff (including its `evidence` directory):

```powershell
& .\tests\Opc.Ua.AI.ModelHandoff\Stage-AiModelHandoff.ps1 `
    -Destination 'D:\temp\ai-c1-ae2cf440-proof' `
    -Metaverse $metaverseRoot -CloudHandoff $cloudHandoff -Framework net10.0
```

Use a new destination each time. The script accepts `net48`, `net10.0`, and
`net11.0` and writes each requested framework's TRX and binlog to the
destination. Use `-DisableNuGetAudit` only for isolated execution where audit
access is unavailable. The project is not in the solution and does not change
the normal dependency graph.

For an isolated consumer build, keep the same override and properties that the
script uses. Set `CustomAfterMicrosoftCommonTargets` to the absolute path of
`Ai.ModelOverride.targets`, `AiC1NodeSet` to the staged Metaverse XML,
`AiC1CloudOverride` to the Cloud handoff's `evidence\C01b.ModelOverride.targets`,
and `XRegistryC01bRoot` to the Cloud handoff root. Use a separate artifact path
for each target framework; never consume these assemblies from an ordinary
build. The Cloud override's federation source rename is limited to intermediate
output and does not qualify the Client or Server runtime.

The normative Cloud RC2 input remains `9597b741`; the independent target
`880a93ac` is only a build input. The six direct Cloud referents resolve at both
editions. The reference closure contains 292 declarations in RC2 and 310 in
the independent target, which retires five event members. Resolution is not
proof of interchangeability.

| Authored case (pinned `ctt-tests.md` line) | Scoped probe | Boundary |
|---|---|---|
| `CTT-AiModelManagement-01` (102) | `GeneratedTypesUseExactCloudBaseTypes` | Seven generated Cloud inheritance edges; no live type hierarchy. |
| `CTT-AiModelManagement-03` (104) | `GeneratedMethodArgumentsMatchTheSourceDeclarations` | Generated method argument names, order, DataTypes, ranks and dimensions; no live Method calls. |
| `CTT-AiModelManagement-DataTypes-01` (125) | `AllGeneratedEnumsMatchNodeSetBsdAndXsd` | Staged and generated enum names and values; no live Browse/Read. |
| `CTT-AiModelManagement-DataTypes-02` (126), `CTT-AiModelManagement-DataTypes-03` (127) | `EveryStructureMatchesBothSchemasAndHasItsGeneratedBinaryId`, `IdentitySnapshotMatchesIndependentWireVectors` | Staged and generated field types/order/rank and IDs. Synthetic identity snapshot vectors cover Binary and Compact JSON, plus a populated XML body, not an XML encoding node. |

`NodeSetAndCsvAllocateTheSameNodes` verifies allocator and declaration IDs,
classes and namespace order independently of live conformance. The cases
above are partial checks only. The remaining cases in these CUs, the other
AI CUs, live integration, and native/AOT qualification are outside this
probe. It does not satisfy `CLOUD-MODEL-GATE`, C2, or C9.
