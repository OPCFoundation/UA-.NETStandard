<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10101-5 (WoT-ObservabilityBinding)

[All catalogs](../readme.md) | Source `aad49105bde9268c4c0ca7aae819c30b9bec8d38`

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
| [CTT-WOTOB-VIEW-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L21) | missing | WoT Observability Binding | implementation: Resolve a versioned plan and reject a same-name but different source. |
| [CTT-WOTOB-VIEW-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L43) | missing | WoT Observability Binding | implementation: Compare two resolved export contracts, including changes that affect observations. |
| [CTT-WOTOB-TEMPLATE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L64) | missing | WoT Observability Binding | implementation: Expand reusable model selections into independently identifiable component instances. |
| [CTT-WOTOB-VIEW-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L86) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.RequiresOwnerSchemePublicationAndPinnedApprovedTarget`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L95) (new; in-process; supporting only): Rejects inline security, a multi-signal single endpoint, unapproved destinations and duplicate effective endpoints before transmission.<br>[`WotOtlpDeliveryTests.RefusesUnsafeTargets`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L78) (new; in-process; supporting only; 5 variants): Rejects unsupported schemes, user information, fragments, queries and templates before activation.<br>[`WotOtlpDeliveryTests.RejectsConflictingOrUnsupportedDeclarations`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L89) (new; in-process; supporting only; 6 variants): Rejects conflicting destinations, invalid limits and unsupported export settings.<br>implementation: Integrate resolved view selection, route comparison and publication pin changes with authorized setup. Run owner credential and redirect controls against a receiver. |
| [CTT-WOTOB-VIEW-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L111) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.OnlyExplicitLiveDeliveryCanSupplyAnOtlpRoute`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L543) (new; in-process; supporting only): Only an explicit resolved delivery TD with one supported live binding can be used by this sender. Reject inherited or unsupported modes, duplicate declarations, recording, replay and multiple receivers.<br>[`WotOtlpDeliveryTests.RestartDiscardsWaitingRecordsBeforeDispatch`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L566) (new; in-process; supporting only): Stop a live host while a batch is queued. A fresh host starts empty and sends only the new observation to the controlled receiver.<br>implementation: Verify mapping output and acquisition isolation, unsupported combinations and real receiver controls. Full delivery requires gRPC, snapshots, recording and publication replay. |
| [CTT-WOTOB-SUBJECT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L136) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.MetricPointMustMatchTheResourceSubjectAndIdentifyItsSource`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L632) (new; in-process; supporting only): Rejects missing exporter and resource identity, duplicate keys, inconsistent point and resource subjects, and missing source pointer.<br>implementation: Verify the originating subject selection, stable per-exporter identity across restart, distinct owners and automatic handling of conflicting observations. |
| [CTT-WOTOB-DIRECT-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L166) | missing | WoT Observability Binding | implementation: Verify direct property and event acquisition against a signed session. |
| [CTT-WOTOB-PUBLISHED-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L189) | missing | WoT Observability Binding | implementation: Validate an input publication against the exact selected source revision. |
| [CTT-WOTOB-VALUES-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L214) | missing | WoT Observability Binding | implementation: Check value, time and quality conversion, including invalid inputs. |
| [CTT-WOTOB-METRICS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L242) | missing | WoT Observability Binding | implementation: Check gauge and counter samples across reset and missing data. |
| [CTT-WOTOB-METRICS-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L266) | missing | WoT Observability Binding | implementation: Validate histogram boundaries, cumulative counts and interval closure. |
| [CTT-WOTOB-LOGS-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L288) | missing | WoT Observability Binding | implementation: Verify exported event time, severity and formatted fields. |
| [CTT-WOTOB-SPAN-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L310) | missing | WoT Observability Binding | implementation: Correlate a span with its occurrence and preserve trace identity. |
| [CTT-WOTOB-SPAN-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L330) | missing | WoT Observability Binding | implementation: Pair overlapping operations and verify ambiguous and incomplete pairs. |
| [CTT-WOTOB-REPLAY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L360) | missing | WoT Observability Binding | implementation: Replay two successive source mappings without live lookups. |
| [CTT-WOTOB-REPLAY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L382) | missing | WoT Observability Binding | implementation: Resume an authorized replay without duplicating completed positions. |
| [CTT-WOTOB-DELIVERY-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L416) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.DistinguishesBatchReportsFromLocalLoss`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L200) (new; in-process; supporting only; 6 variants): The controlled HTTP handler reports full, empty, warning, partial, permanent and redirect responses. Counts, sanitized diagnostics and request membership are checked.<br>[`WotOtlpDeliveryTests.SeparatesLogsAndSpansAndReadsTheirRejectionUnits`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L488) (new; in-process; supporting only): Checks service paths, envelopes and distinct rejection counts for logs and spans.<br>[`WotOtlpDeliveryTests.ReauthorizesEachSurvivorAfterThrottle`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L345) (new; in-process; supporting only; 2 variants): After HTTP 429 or 503 a disallowed optional attribute removes only the affected point before retry.<br>[`WotOtlpDeliveryTests.SplitsAtExactUncompressedRequestLimit`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L173) (new; in-process; supporting only): Verifies three ordered gzip requests at the uncompressed limit and a single oversized loss with exact byte counts.<br>implementation: Run against an independent OTLP receiver with actual field grants and signal mappings. Verify no diversion to a second endpoint and all applicable replay variants. |
| [CTT-WOTOB-DELIVERY-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L439) | partial | WoT Observability Binding | [`WotOtlpDeliveryTests.SendsOneOrderedGzipBatchToTheApprovedService`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L43) (new; in-process; supporting only; 4 variants): Checks the actual POST message, base and explicit paths, authorization identity and ordered points one second apart in a controlled handler.<br>[`WotOtlpDeliveryTests.ImpossibleOfferPreservesFlightAndWaitingRecord`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L137) (new; in-process; supporting only; 2 variants): A record too large to coexist with the flight does not displace a waiting point under either policy.<br>[`WotOtlpDeliveryTests.RegroupingPreservesFirstSendAndAttemptsPerPoint`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L271) (new; in-process; supporting only): After regrouping, only the original point expires at its first-send deadline. A later point is delivered.<br>[`WotOtlpDeliveryTests.ReceiverNameSelectsExactlyOneApprovedConfiguration`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L588) (new; in-process; supporting only): Checks case-sensitive name resolution, ambiguity, owner approval, the configured header and credential reference, and revision withdrawal before the next lookup.<br>[`WotOtlpDeliveryTests.AdditionalHeadersCannotSupplyCredentialsOrChangeAuthority`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L621) (new; in-process; supporting only): Rejects credential, cookie and authority headers without regard to case before constructing a route.<br>implementation: Verify independent receivers, temporality admission, lifetime series limits and replay range validation with controlled queue pressure. |
| [CTT-WOTOB-SCRAPE-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L465) | missing | WoT Observability Binding | implementation: Serve and read an authorized current snapshot; deny other readers. |
| [CTT-WOTOB-SCRAPE-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/aad49105bde9268c4c0ca7aae819c30b9bec8d38/source/WoT-ObservabilityBinding/ctt-tests.md#L487) | missing | WoT Observability Binding | implementation: Check series labels, escaping and histogram buckets on the scrape endpoint. |
