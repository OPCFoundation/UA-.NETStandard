<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Companion CTT coverage

Generated from the [procedure inventory](inventory/) and [test ledger](evidence.json).
These are SDK regression tests, not certification results. Source links require member access.
An implementation mapping is not a run result. CI separately checks the exact passing test variants.
The 1,640 procedures include 1,638 CTT cases and 2 Vision interoperability cases.
Test origins are relative to the initial coverage audit (`59a80cb1`). Enabled tests were
previously outside the ordinary test suite. The CI execution artifact records outcomes by case.

**Model alignment pending.** These inputs differ from the target edition or are missing.
Strict acceptance requires the reviewed target bytes.

- `src/Opc.Ua.Robotics/Model/Opc.Ua.RobotIntent.NodeSet2.xml`
- `src/Opc.Ua.WotCon/Design/Opc.Ua.WotCon.NodeSet2.xml`
- `src/Opc.Ua.WotCon/Design/Opc.Ua.WotCon.NodeSet2.csv`
- `WoT-ModelExchange: model/Opc.Ua.WoT.NodeSet2.xml`
- `WoT-ModelExchange: model/Opc.Ua.WoT.NodeIds.csv`
- `WoT-ModelExchange: model/Opc.Ua.WoT.Types.bsd`
- `WoT-ModelExchange: model/Opc.Ua.WoT.Types.xsd`

| Specification | Total | Implemented | Partial | Blocked | Missing | Unreviewed |
|---|---:|---:|---:|---:|---:|---:|
| [OPC 12001-1 (ai-model-management)](inventory/ai-model-management.md) | 134 | 28 | 41 | 62 | 3 | 0 |
| [OPC 12001-2 (robot-intent)](inventory/robot-intent.md) | 316 | 18 | 206 | 23 | 69 | 0 |
| [OPC 12001-3 (vision)](inventory/vision.md) | 183 | 5 | 111 | 0 | 67 | 0 |
| [OPC 12000-1 (openusd-binding)](inventory/openusd-binding.md) | 234 | 58 | 72 | 19 | 85 | 0 |
| [OPC 12000-2 (openusd-scene)](inventory/openusd-scene.md) | 81 | 3 | 46 | 13 | 19 | 0 |
| [OPC 30460-1 (xregistry)](inventory/xregistry.md) | 223 | 50 | 67 | 93 | 13 | 0 |
| [OPC 10100-1 (WoT-Connectivity)](inventory/WoT-Connectivity.md) | 85 | 0 | 65 | 2 | 18 | 0 |
| [OPC 10100-2 (WoT-PubSub)](inventory/WoT-PubSub.md) | 35 | 0 | 4 | 1 | 30 | 0 |
| [OPC 10100-3 (WoT-Observability)](inventory/WoT-Observability.md) | 19 | 0 | 4 | 0 | 15 | 0 |
| [OPC 10101-1 (WoT-Binding)](inventory/WoT-Binding.md) | 57 | 4 | 36 | 2 | 15 | 0 |
| [OPC 10101-2 (WoT-ModelMapping)](inventory/WoT-ModelMapping.md) | 169 | 0 | 110 | 1 | 58 | 0 |
| [OPC 10101-3 (WoT-ModelExchange)](inventory/WoT-ModelExchange.md) | 25 | 0 | 6 | 0 | 19 | 0 |
| [OPC 10101-4 (WoT-PubSubBinding)](inventory/WoT-PubSubBinding.md) | 43 | 0 | 2 | 9 | 32 | 0 |
| [OPC 10101-5 (WoT-ObservabilityBinding)](inventory/WoT-ObservabilityBinding.md) | 19 | 0 | 3 | 0 | 16 | 0 |
| [OPC 10101-6 (WoT-ISA95)](inventory/WoT-ISA95.md) | 17 | 1 | 14 | 2 | 0 | 0 |
| **All** | **1640** | **167** | **787** | **227** | **459** | **0** |

Partial tests have some assertion evidence. Blocked cases require an unavailable
prerequisite. Missing cases have no sufficient test. Unreviewed cases have not yet been
matched to assertions; they are neither passes nor proven absences. All four remain open.

See [maintaining this ledger](../../docs/DeveloperGuide.md#companion-ctt-evidence).
