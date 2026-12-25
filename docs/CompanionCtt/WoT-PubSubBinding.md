<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC 10101-4 (WoT-PubSubBinding)

[All catalogs](../CompanionCtt.md) | Source `6d9d1af97816c60a9ddd0030afd70af4b8b42d20`

E numbers identify expected results; S numbers identify supplementary source lines.
A mapping on a partial case covers only the observations described, not the full procedure.

## Conformance unit breakdown

Groups can overlap. Only explicit selectors are listed.

| Conformance unit | Implemented | Open |
|---|---:|---:|
| WoT-EventMapping | 0 | 2 |
| WoT-ExternalResolver | 0 | 16 |
| WoT-ModelVocabulary | 0 | 16 |
| WoT-PubSubAction | 0 | 4 |
| WoT-PubSubActionMinimal | 0 | 1 |
| WoT-PubSubCorrelation | 0 | 10 |
| WoT-PubSubProjection | 0 | 10 |
| WoT-PubSubWrite | 0 | 2 |

## Declared role breakdown

Groups can overlap. Only explicit selectors are listed.

| Declared role | Implemented | Open |
|---|---:|---:|
| Consumer | 0 | 16 |
| Resolver | 0 | 8 |
| Responder | 0 | 1 |
| Specification review | 0 | 7 |
| Subscriber | 0 | 2 |
| Validator | 0 | 7 |

## Implemented tests

None.

## Open procedures

| Case | Status | Owner | Assertion evidence or remaining work |
|---|---|---|---|
| [CTT-WOTB-PUBSUB-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L36) | blocked | WoT PubSub Binding | Qualify the original pump projection pair and its invalid writer and destination controls, then review the mapping. |
| [CTT-WOTB-PUBSUB-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L65) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L89) | blocked | WoT PubSub Binding | Check the prescribed Part 14 recipe masks and effective encodings against independent frame witnesses and the normative clauses. |
| [CTT-WOTB-PUBSUB-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L134) | blocked | WoT PubSub Binding | Reconcile metadata delivery and revision requirements with the applicable Part 14 tables and transport configuration. |
| [CTT-WOTB-PUBSUB-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L161) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-006](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L185) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-007](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L217) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-008](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L241) | blocked | WoT PubSub Binding | Check contract type derivation and malformed controls with the agreed naming rules and source review. |
| [CTT-WOTB-PUBSUB-015](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L269) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-009](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L301) | blocked | WoT PubSub Binding | Supply independent contract-revision decisions for paired publisher configurations and verify reuse and change rules. |
| [CTT-WOTB-PUBSUB-010](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L327) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-011](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L351) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-012](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L388) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-013](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L415) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-014](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L459) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-ACTION-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L485) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-ACTION-PART2-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L513) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-ACTION-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L534) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-ACTION-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L585) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-ACTION-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L618) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-SUBSCRIPTION-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L667) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-SUBSCRIPTION-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L692) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-SUBSCRIPTION-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L724) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTB-PUBSUB-SUBSCRIPTION-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L810) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-DATASET-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L842) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-DATASET-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L864) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-DATASET-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L886) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-DATASET-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L916) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-PUBMETA-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L935) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-PUBMETA-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L959) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-PUBMETA-003](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L987) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-PIN-007](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L1013) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-PUBLISHER-001](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L1037) | blocked | WoT PubSub Binding | Map the normative event shape and operand selection duties to the execution owner and verify the static controls. |
| [CTT-WOTP-PUBLISHER-002](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L1063) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
| [CTT-WOTP-PUBLISHER-004](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L1083) | blocked | WoT PubSub Binding | Review the host publication requirements against execution evidence, including destination authority and generation ownership. |
| [CTT-WOTP-DATASET-005](https://github.com/OPCF-Members/OPC10100-WoT/blob/6d9d1af97816c60a9ddd0030afd70af4b8b42d20/source/WoT-PubSubBinding/ctt-tests.md#L1120) | unreviewed | WoT PubSub Binding | Compare the authored procedure with executable assertions before awarding coverage. |
