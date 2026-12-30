<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10100-3 (WoT-Observability)

[All catalogs](../readme.md) | Source `b8681d7fcb00c53173d95cb557c019c10e9a0134`

E numbers identify expected results; S numbers identify supplementary source lines.
A mapping on a partial case covers only the observations described, not the full procedure.
Supporting checks run in CI but do not establish a complete numbered result.

## Conformance unit breakdown

Groups can overlap. Only explicit selectors are listed.

| Conformance unit | Implemented | Open |
|---|---:|---:|
| 1:WOTC-ProjectionMaterialization | 0 | 1 |
| WOTCO-Direct | 0 | 1 |
| WOTCO-Hosting | 0 | 15 |
| WOTCO-Materialized | 0 | 1 |
| WOTCO-Published | 0 | 2 |
| WOTCO-Replay | 0 | 1 |
| WOTCO-Scrape | 0 | 1 |

## Declared role breakdown

Groups can overlap. Only explicit selectors are listed.

| Declared role | Implemented | Open |
|---|---:|---:|
| Exporter | 0 | 6 |
| Server | 0 | 19 |

## Implemented tests

None.

## Open procedures

| Case | Status | Owner | Assertion evidence or remaining work |
|---|---|---|---|
| [CTT-WOTCO-HOST-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L25) | missing | WoT Connectivity Observability | implementation: Exercise each supported input, signal and destination together on the hosted registry. |
| [CTT-WOTCO-HOST-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L47) | missing | WoT Connectivity Observability | implementation: Correlate a live export with its exact revision across an update. |
| [CTT-WOTCO-HOST-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L69) | missing | WoT Connectivity Observability | implementation: Exercise independent export, administration and source-access permissions. |
| [CTT-WOTCO-HOST-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L95) | missing | WoT Connectivity Observability | implementation: Compare validation, dry run and activation with receiver and source call counts. |
| [CTT-WOTCO-HOST-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L117) | missing | WoT Connectivity Observability | implementation: Reject a partly unusable plan and verify the previous deployment is untouched. |
| [CTT-WOTCO-HOST-006](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L139) | missing | WoT Connectivity Observability | implementation: Distinguish changed effective inputs from an idempotent refresh. |
| [CTT-WOTCO-HOST-007](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L163) | missing | WoT Connectivity Observability | implementation: Instrument local acquisition and exclude duplicate sampling. |
| [CTT-WOTCO-HOST-008](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L185) | missing | WoT Connectivity Observability | implementation: Verify direct access permissions and prevent local binding bypass. |
| [CTT-WOTCO-HOST-009](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L205) | missing | WoT Connectivity Observability | implementation: Correlate a published input with the correct immutable publisher view. |
| [CTT-WOTCO-HOST-010](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L229) | missing | WoT Connectivity Observability | implementation: Compare time, quality and attributes at the receiver and source. |
| [CTT-WOTCO-HOST-011](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L253) | missing | WoT Connectivity Observability | implementation: Exercise historical replay without disturbing live routes. |
| [CTT-WOTCO-HOST-012](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L279) | missing | WoT Connectivity Observability | implementation: Race replacement with stale activation and check for overlapping senders. |
| [CTT-WOTCO-HOST-013](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L303) | missing | WoT Connectivity Observability | implementation: Recover each durable decision point after interruption. |
| [CTT-WOTCO-HOST-014](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L325) | missing | WoT Connectivity Observability | [specification](https://github.com/OPCF-Members/OPC10100-WoT/issues/236): Check waiting and in-flight overflow independently. Establish dispatch state before judging the discard. |
| [CTT-WOTCO-HOST-015](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L350) | missing | WoT Connectivity Observability | implementation: Observe destination responses and distinguish partial and terminal delivery outcomes. |
| [CTT-WOTCO-HOST-016](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L373) | missing | WoT Connectivity Observability | implementation: Revoke and rotate credentials with active requests and retries. |
| [CTT-WOTCO-HOST-017](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L393) | missing | WoT Connectivity Observability | implementation: Exercise restart, failed activation and subsequent repair under diagnostic access restrictions. |
| [CTT-WOTCO-HOST-018](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L413) | missing | WoT Connectivity Observability | implementation: Remove one of two deployments sharing acquisition and verify the survivor. |
| [CTT-WOTCO-HOST-019](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L435) | missing | WoT Connectivity Observability | implementation: Switch ownership and access policy for a live snapshot route. |
