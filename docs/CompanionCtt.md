<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Companion CTT coverage

Generated from the [procedure inventory and test ledger](../tests/Conformance/CompanionCtt/).
These are SDK regression tests, not certification results. Source links require member access.
An implementation mapping is not a run result. CI separately checks the exact passing test variants.

| Specification | Total | Implemented | Partial | Blocked | Missing | Unreviewed |
|---|---:|---:|---:|---:|---:|---:|
| [OPC 12001-1 (ai-model-management)](CompanionCtt/ai-model-management.md) | 134 | 14 | 3 | 0 | 17 | 100 |
| [OPC 12001-2 (robot-intent)](CompanionCtt/robot-intent.md) | 316 | 0 | 0 | 0 | 0 | 316 |
| [OPC 12001-3 (vision)](CompanionCtt/vision.md) | 183 | 0 | 0 | 0 | 0 | 183 |
| [OPC 12000-1 (openusd-binding)](CompanionCtt/openusd-binding.md) | 234 | 11 | 7 | 0 | 0 | 216 |
| [OPC 12000-2 (openusd-scene)](CompanionCtt/openusd-scene.md) | 81 | 0 | 1 | 0 | 0 | 80 |
| [OPC 30460-1 (xregistry)](CompanionCtt/xregistry.md) | 223 | 1 | 0 | 0 | 0 | 222 |
| [OPC 10100-1 (WoT-Connectivity)](CompanionCtt/WoT-Connectivity.md) | 82 | 0 | 3 | 1 | 0 | 78 |
| [OPC 10100-2 (WoT-PubSub)](CompanionCtt/WoT-PubSub.md) | 35 | 0 | 0 | 1 | 0 | 34 |
| [OPC 10101-1 (WoT-Binding)](CompanionCtt/WoT-Binding.md) | 49 | 0 | 0 | 2 | 0 | 47 |
| [OPC 10101-2 (WoT-ModelMapping)](CompanionCtt/WoT-ModelMapping.md) | 110 | 0 | 0 | 1 | 0 | 109 |
| [OPC 10101-3 (WoT-Projections)](CompanionCtt/WoT-Projections.md) | 50 | 0 | 0 | 1 | 0 | 49 |
| [OPC 10101-4 (WoT-PubSubBinding)](CompanionCtt/WoT-PubSubBinding.md) | 36 | 0 | 0 | 7 | 0 | 29 |
| **All** | **1533** | **26** | **14** | **13** | **17** | **1463** |

Partial tests have some assertion evidence. Blocked cases require an unavailable
prerequisite. Missing cases have no sufficient test. Unreviewed cases have not yet been
matched to assertions; they are neither passes nor proven absences. All four remain open.

See [maintaining this ledger](DeveloperGuide.md#companion-ctt-evidence).
