<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10101-6 (WoT-ISA95)

[All catalogs](../readme.md) | Source `b8681d7fcb00c53173d95cb557c019c10e9a0134`

E numbers identify expected results; S numbers identify supplementary source lines.
A mapping on a partial case covers only the observations described, not the full procedure.
Supporting checks run in CI but do not establish a complete numbered result.

## Conformance unit breakdown

Groups can overlap. Only explicit selectors are listed.

| Conformance unit | Implemented | Open |
|---|---:|---:|
| WoT-AnnotationAuthoring | 0 | 1 |
| WoT-ISA95Assets | 0 | 3 |
| WoT-ISA95Authoring | 0 | 7 |
| WoT-ISA95Classes | 0 | 4 |
| WoT-ISA95Export | 0 | 5 |
| WoT-ISA95Hierarchy | 0 | 6 |
| WoT-ISA95Processing | 0 | 2 |
| WoT-ISA95Provenance | 0 | 1 |

## Declared role breakdown

Groups can overlap. Only explicit selectors are listed.

| Declared role | Implemented | Open |
|---|---:|---:|
| Consumer | 0 | 2 |
| Converter | 0 | 6 |
| Materializer | 0 | 10 |
| Producer | 0 | 7 |
| Server | 0 | 1 |

## Implemented tests

None.

## Open procedures

| Case | Status | Owner | Assertion evidence or remaining work |
|---|---|---|---|
| [CTT-WOTI-CONTEXT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L23) | missing | WoT ISA-95 | implementation: Resolve relationship IRIs under equivalent and conflicting context declarations. |
| [CTT-WOTI-PROCESSING-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L48) | missing | WoT ISA-95 | implementation: Validate supported processing declarations and reject incompatible scopes. |
| [CTT-WOTI-MODEL-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L77) | missing | WoT ISA-95 | implementation: Check class and instance declarations against concrete TD and TM types. |
| [CTT-WOTI-LINKS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L100) | missing | WoT ISA-95 | implementation: Resolve typed relationships and reject ambiguous parents. |
| [CTT-WOTI-IDENTITY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L125) | missing | WoT ISA-95 | implementation: Verify distinct and shared device and role identities. |
| [CTT-WOTI-LEVEL-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L151) | missing | WoT ISA-95 | implementation: Distinguish a missing level from zero and check target compatibility. |
| [CTT-WOTI-PATH-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L178) | missing | WoT ISA-95 | implementation: Resolve ordered path selectors and conflicting parent assignments. |
| [CTT-WOTI-MOVE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L203) | missing | WoT ISA-95 | implementation: Move an equipment instance without deleting relationships owned by others. |
| [CTT-WOTI-ASSETS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L227) | missing | WoT ISA-95 | implementation: Replace a physical asset and verify the old and new assignments. |
| [CTT-WOTI-CLASSES-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L251) | missing | WoT ISA-95 | implementation: Check inherited class membership and conflicts in the target type hierarchy. |
| [CTT-WOTI-PROPERTIES-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L277) | missing | WoT ISA-95 | implementation: Verify namespaced property identity, rank, units and shape. |
| [CTT-WOTI-LIVE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L301) | missing | WoT ISA-95 | implementation: Connect a live reading to the assigned asset and verify incompatible targets are rejected. |
| [CTT-WOTI-EXPORT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L329) | missing | WoT ISA-95 | implementation: Validate authoring and typed-link emission through a TD consumer. |
| [CTT-WOTI-AUTHORING-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L354) | missing | WoT ISA-95 | implementation: Record the device association for separately materialized identities. |
| [CTT-WOTI-ASSOCIATION-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L373) | missing | WoT ISA-95 | implementation: Round-trip the generated model without relying on preserved native annotations. |
| [CTT-WOTI-PROVENANCE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L393) | missing | WoT ISA-95 | implementation: Verify projected device provenance under changed selections. |
| [CTT-WOTI-COMPARISON-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ISA95/ctt-tests.md#L415) | missing | WoT ISA-95 | implementation: Compare the round trip by namespace and typed relationships rather than local numeric indexes. |
