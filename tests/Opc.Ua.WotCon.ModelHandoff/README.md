<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC 10100-1 Connectivity Core generated model handoff (C1)

This probe builds the ordinary SDK and checks the checked-in Connectivity
NodeSet and its allocation table. The table contains 431 rows: 392 live node
allocations and 39 reserved identifiers. No model or client source override
is used. The main `Opc.Ua.WotCon.Tests` project compiles the same fixture
against the same checked-in inputs for every normal test run.

```powershell
dotnet test tests\Opc.Ua.WotCon.ModelHandoff\Opc.Ua.WotCon.ModelHandoff.csproj `
    -c Release -f net11.0 -p:CustomTestTarget=net11.0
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

The probe also checks reserved IDs, generated successor declarations, and
localized fields. The binding XML check exercises the generated body, not an
advertised Default XML encoding node. Use `Opc.Ua.WotCon.Tests` for live
Registry Browse, exact-Version operations, and projected behavior.

[model-003]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1356
[model-004]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1387
[lifecycle-020]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1048
[lifecycle-001]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L533
[lifecycle-017]: https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Connectivity/ctt-tests.md#L1257
