<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Companion CTT coverage

Generated from the [procedure inventory and test ledger](../tests/Conformance/CompanionCtt/).
These are SDK regression tests, not certification results. Source links require member access.
An implementation mapping is not a run result. CI separately checks the exact passing test variants.
The 1,533 procedures include 1,531 CTT cases and 2 Vision interoperability cases.
Test origins are relative to the initial coverage audit (`59a80cb1`). Enabled tests were
previously outside the ordinary test suite. The CI execution artifact records outcomes by case.

| Specification | Total | Implemented | Partial | Blocked | Missing | Unreviewed |
|---|---:|---:|---:|---:|---:|---:|
| [OPC 12001-1 (ai-model-management)](CompanionCtt/ai-model-management.md) | 134 | 23 | 42 | 62 | 7 | 0 |
| [OPC 12001-2 (robot-intent)](CompanionCtt/robot-intent.md) | 316 | 15 | 205 | 23 | 73 | 0 |
| [OPC 12001-3 (vision)](CompanionCtt/vision.md) | 183 | 5 | 111 | 0 | 67 | 0 |
| [OPC 12000-1 (openusd-binding)](CompanionCtt/openusd-binding.md) | 234 | 58 | 72 | 19 | 85 | 0 |
| [OPC 12000-2 (openusd-scene)](CompanionCtt/openusd-scene.md) | 81 | 3 | 46 | 13 | 19 | 0 |
| [OPC 30460-1 (xregistry)](CompanionCtt/xregistry.md) | 223 | 44 | 71 | 95 | 13 | 0 |
| [OPC 10100-1 (WoT-Connectivity)](CompanionCtt/WoT-Connectivity.md) | 82 | 1 | 64 | 2 | 15 | 0 |
| [OPC 10100-2 (WoT-PubSub)](CompanionCtt/WoT-PubSub.md) | 35 | 0 | 4 | 1 | 30 | 0 |
| [OPC 10101-1 (WoT-Binding)](CompanionCtt/WoT-Binding.md) | 49 | 10 | 30 | 2 | 7 | 0 |
| [OPC 10101-2 (WoT-ModelMapping)](CompanionCtt/WoT-ModelMapping.md) | 110 | 1 | 76 | 1 | 32 | 0 |
| [OPC 10101-3 (WoT-Projections)](CompanionCtt/WoT-Projections.md) | 50 | 9 | 30 | 1 | 10 | 0 |
| [OPC 10101-4 (WoT-PubSubBinding)](CompanionCtt/WoT-PubSubBinding.md) | 36 | 0 | 2 | 7 | 27 | 0 |
| **All** | **1533** | **169** | **753** | **226** | **385** | **0** |

Partial tests have some assertion evidence. Blocked cases require an unavailable
prerequisite. Missing cases have no sufficient test. Unreviewed cases have not yet been
matched to assertions; they are neither passes nor proven absences. All four remain open.

See [maintaining this ledger](DeveloperGuide.md#companion-ctt-evidence).
