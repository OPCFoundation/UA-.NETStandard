<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC 12001-1 Physical AI Core model handoff (C1)

This source-generation and codec probe builds the normal `Opc.Ua.AI` and
xRegistry projects. It checks the checked-in AI model against
[`provenance.json`](provenance.json) and uses the authorized source bundle
only as test data for the source declarations and independent schema checks.
`Opc.Ua.AI.Tests` also runs the generated method, inheritance and identity
wire checks directly from the SDK checkout. Only `GeneratedAiContractTests.Archive.cs`
needs the external allocation table or schemas.

From the SDK worktree, use an authorized Metaverse source tree:

```powershell
& .\tests\Opc.Ua.AI.ModelHandoff\Stage-AiModelHandoff.ps1 `
    -Destination 'C:\Temp\ai-c1-ae2cf440-proof' `
    -Metaverse $metaverseRoot -Framework net10.0
```

Use a new destination each time. The script accepts `net48`, `net10.0`, and
`net11.0` and writes each requested framework's TRX and binlog to the
destination. Use `-DisableNuGetAudit` only for isolated execution where audit
access is unavailable. The project is not in the solution and does not change
the normal dependency graph.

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
