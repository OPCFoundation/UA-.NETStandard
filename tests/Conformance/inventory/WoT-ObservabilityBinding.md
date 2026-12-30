<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10101-5 (WoT-ObservabilityBinding)

[All catalogs](../readme.md) | Source `ad380e690d5c839afefa46c7f9181cc8036d1772`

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
| WOTOB-View | 0 | 6 |

## Declared role breakdown

Groups can overlap. Only explicit selectors are listed.

| Declared role | Implemented | Open |
|---|---:|---:|
| Comparator | 0 | 2 |
| Consumer | 0 | 4 |
| Exporter | 0 | 19 |
| Validator | 0 | 4 |

## Implemented tests

None.

## Open procedures

| Case | Status | Owner | Assertion evidence or remaining work |
|---|---|---|---|
| [CTT-WOTOB-VIEW-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L21) | missing | WoT Observability Binding | implementation: Resolve a versioned plan and reject a same-name but different source. |
| [CTT-WOTOB-VIEW-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L43) | missing | WoT Observability Binding | implementation: Compare two resolved export contracts, including changes that affect observations. |
| [CTT-WOTOB-TEMPLATE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L64) | missing | WoT Observability Binding | implementation: Expand reusable model selections into independently identifiable component instances. |
| [CTT-WOTOB-VIEW-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L86) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.RequiresOwnerSchemePublicationAndPinnedApprovedTarget`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L94) (new; in-process; supporting only): Rejects source-owned schemes, implicit multi-signal exact endpoints, unapproved routes and duplicate normalized endpoints. No request is sent.<br>[`WotOtlpDeliveryTests.RefusesUnsafeTargets`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L77) (new; in-process; supporting only; 5 variants): Rejects unsupported schemes, user information, fragments, queries and templates before activation.<br>[`WotOtlpDeliveryTests.RejectsConflictingOrUnsupportedDeclarations`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L88) (new; in-process; supporting only; 6 variants): Rejects conflicting destinations, invalid limits and unsupported export settings.<br>implementation: Integrate resolved view selection, route comparison and publication pin changes with authorized setup. Run owner credential and redirect controls against a receiver. |
| [CTT-WOTOB-VIEW-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L111) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.OnlyExplicitLiveDeliveryCanSupplyAnOtlpRoute`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L538) (new; in-process; supporting only): Only an explicit resolved delivery TD with one supported live binding can be used by this sender. Reject inherited or unsupported modes, duplicate declarations, recording, replay and multiple receivers.<br>[`WotOtlpDeliveryTests.RestartDiscardsWaitingRecordsBeforeDispatch`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L561) (new; in-process; supporting only): Stop a live host while a batch is queued. A fresh host starts empty and sends only the new observation to the controlled receiver.<br>implementation: Verify mapping output and acquisition isolation, unsupported combinations and real receiver controls. Full delivery requires gRPC, snapshots, recording and publication replay. |
| [CTT-WOTOB-SUBJECT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L136) | missing | WoT Observability Binding | implementation: Check subject identity, attribute names, values and collisions. |
| [CTT-WOTOB-DIRECT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L161) | missing | WoT Observability Binding | implementation: Verify direct property and event acquisition against a signed session. |
| [CTT-WOTOB-PUBLISHED-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L184) | missing | WoT Observability Binding | implementation: Validate an input publication against the exact selected source revision. |
| [CTT-WOTOB-VALUES-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L209) | missing | WoT Observability Binding | implementation: Check value, time and quality conversion, including invalid inputs. |
| [CTT-WOTOB-METRICS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L231) | missing | WoT Observability Binding | implementation: Check gauge and counter samples across reset and missing data. |
| [CTT-WOTOB-METRICS-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L253) | missing | WoT Observability Binding | implementation: Validate histogram boundaries, cumulative counts and interval closure. |
| [CTT-WOTOB-LOGS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L273) | missing | WoT Observability Binding | implementation: Verify exported event time, severity and formatted fields. |
| [CTT-WOTOB-SPAN-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L293) | missing | WoT Observability Binding | implementation: Correlate a span with its occurrence and preserve trace identity. |
| [CTT-WOTOB-SPAN-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L313) | missing | WoT Observability Binding | implementation: Pair overlapping operations and verify ambiguous and incomplete pairs. |
| [CTT-WOTOB-REPLAY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L343) | missing | WoT Observability Binding | implementation: Replay two successive source mappings without live lookups. |
| [CTT-WOTOB-REPLAY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L365) | missing | WoT Observability Binding | implementation: Resume an authorized replay without duplicating completed positions. |
| [CTT-WOTOB-DELIVERY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L399) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.DistinguishesBatchReportsFromLocalLoss`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L199) (new; in-process; supporting only; 6 variants): The controlled HTTP handler reports full, empty, warning, partial, permanent and redirect responses. Counts, sanitized diagnostics and request membership are checked.<br>[`WotOtlpDeliveryTests.SeparatesLogsAndSpansAndReadsTheirRejectionUnits`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L487) (new; in-process; supporting only): Checks service paths, envelopes and distinct rejection counts for logs and spans.<br>[`WotOtlpDeliveryTests.ReauthorizesEachSurvivorAfterThrottle`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L344) (new; in-process; supporting only; 2 variants): After HTTP 429 or 503 a disallowed optional attribute removes only the affected point before retry.<br>[`WotOtlpDeliveryTests.SplitsAtExactUncompressedRequestLimit`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L172) (new; in-process; supporting only): Verifies three ordered gzip requests at the uncompressed limit and a single oversized loss with exact byte counts.<br>implementation: Run against an independent OTLP receiver with actual field grants and signal mappings. Verify no diversion to a second endpoint and all applicable replay variants. |
| [CTT-WOTOB-DELIVERY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L422) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.SendsOneOrderedGzipBatchToTheApprovedService`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L43) (new; in-process; supporting only; 4 variants): Checks the actual POST message, base and explicit paths, authorization identity and ordered points one second apart in a controlled handler.<br>[`WotOtlpDeliveryTests.ImpossibleOfferPreservesFlightAndWaitingRecord`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L136) (new; in-process; supporting only; 2 variants): A record too large to coexist with the flight does not displace a waiting point under either policy.<br>[`WotOtlpDeliveryTests.RegroupingPreservesFirstSendAndAttemptsPerPoint`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L270) (new; in-process; supporting only): After regrouping, only the original point expires at its first-send deadline. A later point is delivered.<br>implementation: Use independent receivers to verify all declared endpoints, exact byte overflow choices and regrouping, including any applicable replay trials. |
| [CTT-WOTOB-SCRAPE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L443) | missing | WoT Observability Binding | implementation: Serve and read an authorized current snapshot; deny other readers. |
| [CTT-WOTOB-SCRAPE-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/ad380e690d5c839afefa46c7f9181cc8036d1772/source/WoT-ObservabilityBinding/ctt-tests.md#L465) | missing | WoT Observability Binding | implementation: Check series labels, escaping and histogram buckets on the scrape endpoint. |
