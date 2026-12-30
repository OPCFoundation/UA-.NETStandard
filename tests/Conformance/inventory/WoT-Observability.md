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
| [CTT-WOTCO-HOST-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L25) | partial | WoT Connectivity Observability | [`WotOtlpDeliveryTests.RegistrationIsOptInAndStopsWithHost`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L517) (new; in-process; supporting only): Registration alone does not start a sender. Explicit startup permits activation and shutdown stops admission.<br>implementation: Establish a usable combination through registry deployment and verify actual acquisition and receiver observations. |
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
| [CTT-WOTCO-HOST-014](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L325) | partial | WoT Connectivity Observability | [`WotOtlpDeliveryTests.OverflowsOnlyBeyondRecordCapacity`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L115) (new; in-process; supporting only; 2 variants): Before first dispatch the third point overflows two waiting records; inspect both policies and exact surviving points.<br>[`WotOtlpDeliveryTests.BlockedRouteDoesNotDelayAnotherRouteOrRegistryRetirement`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L423) (new; in-process; supporting only): While one route has a blocked flight, the other sends successfully and registry withdrawal cancels the old sender.<br>[`WotOtlpDeliveryTests.RetryCannotExtendEitherClock`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L240) (new; in-process; supporting only; 2 variants): Retry due at a queue-age or first-send deadline is not attempted. The corresponding discard reason is checked.<br>[`WotOtlpDeliveryTests.AgeCanExpireBeforeAnySend`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L258) (new; in-process; supporting only): An age limit shorter than the batching interval discards the point without sending.<br>[`WotOtlpDeliveryTests.ExhaustsExactlyFourAttemptsWithExponentialBackoff`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L297) (new; in-process; supporting only): Verifies the original attempt followed by three retries and one local discard.<br>[specification](https://github.com/OPCF-Members/OPC10100-WoT/issues/236): Repeat with an independent receiver and live acquisition. Confirm the waiting versus in-flight precondition, restart counters and version isolation. |
| [CTT-WOTCO-HOST-015](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L350) | partial | WoT Connectivity Observability | [`WotOtlpDeliveryTests.ReceiverRejectionStaysWithTheOriginatingOwner`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L460) (new; in-process; supporting only): Independent owners produce distinct requests and counting periods. One rejection is never attributed to an individual record or to the second owner.<br>[`WotOtlpDeliveryTests.DistinguishesBatchReportsFromLocalLoss`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L199) (new; in-process; supporting only; 6 variants): Distinguishes receiver counts from local loss after overflowing a two-record queue.<br>[`WotOtlpDeliveryTests.FinalMissingAcknowledgementIsUnknownOncePerRecord`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L397) (new; in-process; supporting only): A lost reply on both attempts preserves request bytes and counts each unknown record exactly once.<br>[`WotOtlpDeliveryTests.MalformedAcknowledgementsDoNotCreditRecordsOrLoseTheHttpStatus`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L368) (new; in-process; supporting only): An invalid rejection count, invalid warning and oversized body retain HTTP status but do not credit points. The exact response size limit is accepted.<br>implementation: Observe external receiver logs and re-read the publication, membership and exact generation after each outcome. Exercise the complete committed host rather than a registry double. |
| [CTT-WOTCO-HOST-016](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L373) | partial | WoT Connectivity Observability | [`WotOtlpDeliveryTests.RevokedApprovalStopsRetryWithoutLookingUpCredentialsAgain`](../../../tests/Opc.Ua.WotCon.Tests/Observability/WotOtlpDeliveryTests.cs#L322) (new; in-process; supporting only): Withdrawing the grant stops admission and retry without a second credential lookup or HTTP attempt.<br>implementation: Exercise live credential replacement, active in-flight requests and restoration through the real hosting and policy paths. |
| [CTT-WOTCO-HOST-017](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L393) | missing | WoT Connectivity Observability | implementation: Exercise restart, failed activation and subsequent repair under diagnostic access restrictions. |
| [CTT-WOTCO-HOST-018](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L413) | missing | WoT Connectivity Observability | implementation: Remove one of two deployments sharing acquisition and verify the survivor. |
| [CTT-WOTCO-HOST-019](https://github.com/OPCF-Members/OPC10100-WoT/blob/b8681d7fcb00c53173d95cb557c019c10e9a0134/source/WoT-Observability/ctt-tests.md#L435) | missing | WoT Connectivity Observability | implementation: Switch ownership and access policy for a live snapshot route. |
