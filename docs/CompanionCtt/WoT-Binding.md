<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10101-1 (WoT-Binding)

[All catalogs](../CompanionCtt.md) | Source `6d9d1af97816c60a9ddd0030afd70af4b8b42d20`

E numbers identify expected results; S numbers identify supplementary source lines.
A mapping on a partial case covers only the observations described, not the full procedure.

## Conformance unit breakdown

Groups can overlap. Only explicit selectors are listed.

| Conformance unit | Implemented | Open |
|---|---:|---:|
| WoT-ConditionMapping | 0 | 1 |
| WoT-CoreNativeMapping | 0 | 2 |
| WoT-DataTypeDefinition | 0 | 1 |
| WoT-EventMapping | 0 | 2 |
| WoT-ExactRoundtrip | 0 | 1 |
| WoT-ExternalResolver | 0 | 10 |
| WoT-ModelVocabulary | 0 | 19 |
| WoT-NativeMapping | 0 | 13 |
| WoT-PercentDeadband | 0 | 2 |
| WoT-ProtocolBinding | 0 | 11 |
| WoT-RuntimeResponses | 0 | 6 |
| WoT-StructuredFallback | 0 | 2 |

## Declared role breakdown

Groups can overlap. Only explicit selectors are listed.

| Declared role | Implemented | Open |
|---|---:|---:|
| Client | 0 | 18 |
| Consumer | 0 | 29 |
| Converter | 0 | 13 |
| Document | 0 | 11 |
| Producer | 0 | 2 |
| Resolver | 0 | 7 |
| Specification review | 0 | 2 |
| Validator | 0 | 12 |

## Implemented tests

None.

## Open procedures

| Case | Status | Owner | Assertion evidence or remaining work |
|---|---|---|---|
| [CTT-WOTB-DOCUMENT-IDENTITY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L34) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-NATIVE-METADATA-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L60) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L86) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L112) | blocked | WoT Binding | Release owner: supply the prior and candidate vocabulary releases, resolver catalog, and controlled immutable publication endpoint. |
| [CTT-WOTB-IDENTITY-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L141) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L168) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L195) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-006](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L225) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-007](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L260) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-008](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L285) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-IDENTITY-PART1-009](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L308) | blocked | WoT Binding | Specification owner: identify a candidate interpretation change and compare its declared scope to previously accepted documents. |
| [CTT-WOTB-PROTOCOL-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L331) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L359) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L389) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L413) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L445) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-006](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L472) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-LOCAL-ALIAS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L512) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-PART1-007](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L534) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-009](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L560) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-010](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L587) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-NATIVE-METADATA-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L614) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-011](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L640) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-012](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L668) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-013](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L698) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-014](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L722) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-015](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L747) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-016](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L780) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-017](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L804) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-018](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L829) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-019](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L854) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-020](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L876) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-021](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L908) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PROTOCOL-023](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L936) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-OBSERVE-FORM-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L970) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-EVENT-PART1-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L992) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-REFERENCE-PART1-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1017) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-DTD-PART1-006](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1046) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VALIDATION-PART1-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1076) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VALIDATION-PART1-011](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1104) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VALIDATION-PART1-016](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1131) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VALIDATION-PART1-027](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1162) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VALIDATION-036](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1195) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PATH-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1223) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PATH-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1252) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VERSION-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1274) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VERSION-101](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1543) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VERSION-103](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1576) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-VERSION-102](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-Binding/ctt-tests.md#L1596) | unreviewed | WoT Binding | Compare the authored procedure with executable assertions before awarding coverage. |
