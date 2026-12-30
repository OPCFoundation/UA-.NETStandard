<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10101-5 (WoT-ObservabilityBinding)

[All catalogs](../readme.md) | Source `b8681d7fcb00c53173d95cb557c019c10e9a0134`

E numbers identify expected results; S numbers identify supplementary source lines.
A mapping on a partial case covers only the observations described, not the full procedure.
Supporting checks run in CI but do not establish a complete numbered result.

## Conformance unit breakdown

Groups can overlap. Only explicit selectors are listed.

| Conformance unit | Implemented | Open |
|---|---:|---:|
| WOTOB-Direct | 0 | 1 |
| WOTOB-GRPC | 0 | 2 |
| WOTOB-HTTP | 0 | 2 |
| WOTOB-HTTP-JSON | 0 | 2 |
| WOTOB-Logs | 0 | 4 |
| WOTOB-Metrics | 0 | 5 |
| WOTOB-Pairing | 0 | 3 |
| WOTOB-Published | 0 | 1 |
| WOTOB-Replay | 0 | 2 |
| WOTOB-Scrape | 0 | 2 |
| WOTOB-Spans | 0 | 3 |
| WOTOB-Template | 0 | 1 |
| WOTOB-View | 0 | 5 |

## Declared role breakdown

Groups can overlap. Only explicit selectors are listed.

| Declared role | Implemented | Open |
|---|---:|---:|
| Comparator | 0 | 2 |
| Consumer | 0 | 4 |
| Exporter | 0 | 18 |
| Validator | 0 | 3 |

## Implemented tests

None.

## Open procedures

| Case | Status | Owner | Assertion evidence or remaining work |
|---|---|---|---|
| [CTT-WOTOB-VIEW-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L21) | missing | WoT Observability Binding | implementation: Resolve a versioned plan and reject a same-name but different source. |
| [CTT-WOTOB-VIEW-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L43) | missing | WoT Observability Binding | implementation: Compare two resolved export contracts, including changes that affect observations. |
| [CTT-WOTOB-TEMPLATE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L64) | missing | WoT Observability Binding | implementation: Expand reusable model selections into independently identifiable component instances. |
| [CTT-WOTOB-VIEW-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L86) | missing | WoT Observability Binding | implementation: Validate destination selection, precedence and rejected configurations. |
| [CTT-WOTOB-SUBJECT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L113) | missing | WoT Observability Binding | implementation: Check subject identity, attribute names, values and collisions. |
| [CTT-WOTOB-DIRECT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L138) | missing | WoT Observability Binding | implementation: Verify direct property and event acquisition against a signed session. |
| [CTT-WOTOB-PUBLISHED-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L161) | missing | WoT Observability Binding | implementation: Validate an input publication against the exact selected source revision. |
| [CTT-WOTOB-VALUES-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L186) | missing | WoT Observability Binding | implementation: Check value, time and quality conversion, including invalid inputs. |
| [CTT-WOTOB-METRICS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L208) | missing | WoT Observability Binding | implementation: Check gauge and counter samples across reset and missing data. |
| [CTT-WOTOB-METRICS-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L230) | missing | WoT Observability Binding | implementation: Validate histogram boundaries, cumulative counts and interval closure. |
| [CTT-WOTOB-LOGS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L250) | missing | WoT Observability Binding | implementation: Verify exported event time, severity and formatted fields. |
| [CTT-WOTOB-SPAN-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L270) | missing | WoT Observability Binding | implementation: Correlate a span with its occurrence and preserve trace identity. |
| [CTT-WOTOB-SPAN-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L290) | missing | WoT Observability Binding | implementation: Pair overlapping operations and verify ambiguous and incomplete pairs. |
| [CTT-WOTOB-REPLAY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L314) | missing | WoT Observability Binding | implementation: Replay two successive source mappings without live lookups. |
| [CTT-WOTOB-REPLAY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L336) | missing | WoT Observability Binding | implementation: Resume an authorized replay without duplicating completed positions. |
| [CTT-WOTOB-DELIVERY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L358) | missing | WoT Observability Binding | implementation: Exercise receiver permissions and actual OTLP response handling. |
| [CTT-WOTOB-DELIVERY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L381) | missing | WoT Observability Binding | implementation: Compare transport choices, budgets and timeout outcomes on independent receivers. |
| [CTT-WOTOB-SCRAPE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L402) | missing | WoT Observability Binding | implementation: Serve and read an authorized current snapshot; deny other readers. |
| [CTT-WOTOB-SCRAPE-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-ObservabilityBinding/ctt-tests.md#L424) | missing | WoT Observability Binding | implementation: Check series labels, escaping and histogram buckets on the scrape endpoint. |
