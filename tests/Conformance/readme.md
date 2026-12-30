<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Companion CTT coverage

Generated from the [procedure inventory](inventory/) and [test ledger](evidence.json).
These are SDK regression tests, not certification results. Source links require member access.
An implementation mapping is not a run result. CI separately checks the exact passing test variants.
The 1,679 procedures include 1,677 CTT cases and 2 Vision interoperability cases.
Test origins are relative to the initial coverage audit (`59a80cb1`). Enabled tests were
previously outside the ordinary test suite. The CI execution artifact records outcomes by case.

**Model alignment pending.** These inputs differ from the target edition or are missing.
Strict acceptance requires the reviewed target bytes.

- `src/Opc.Ua.AI/Model/Opc.Ua.AI.NodeSet2.xml`
- `src/Opc.Ua.Robotics/Model/Opc.Ua.RobotIntent.NodeSet2.xml`
- `src/Opc.Ua.Vision/Model/Opc.Ua.Vision.NodeSet2.xml`
- `src/Opc.Ua.Vision/Model/Opc.Ua.Vision.NodeIds.csv`
- `src/Opc.Ua.OpenUsd/Model/Opc.Ua.OpenUsd.NodeSet2.xml`
- `src/Opc.Ua.OpenUsd/Model/Opc.Ua.OpenUsd.NodeSet2.csv`
- `src/Opc.Ua.OpenUsd/Model/Opc.Ua.OpenUsd.Scene.NodeSet2.xml`
- `src/Opc.Ua.OpenUsd/Model/Opc.Ua.OpenUsd.Scene.NodeSet2.csv`
- `src/Opc.Ua.XRegistry/Opc.Ua.XRegistry.NodeSet2.xml`
- `src/Opc.Ua.WotCon/Design/Opc.Ua.WotCon.NodeSet2.xml`
- `src/Opc.Ua.WotCon/Design/Opc.Ua.WotCon.NodeSet2.csv`
- `ai-model-management: model/Opc.Ua.AiModelManagement.NodeIds.csv`
- `ai-model-management: model/Opc.Ua.AiModelManagement.Types.bsd`
- `ai-model-management: model/Opc.Ua.AiModelManagement.Types.xsd`
- `robot-intent: model/Opc.Ua.RobotIntent.NodeIds.csv`
- `robot-intent: model/Opc.Ua.RobotIntent.Types.bsd`
- `robot-intent: model/Opc.Ua.RobotIntent.Types.xsd`
- `vision: model/Opc.Ua.Vision.Types.bsd`
- `vision: model/Opc.Ua.Vision.Types.xsd`
- `openusd-binding: model/Opc.Ua.OpenUsd.Types.bsd`
- `openusd-binding: model/Opc.Ua.OpenUsd.Types.xsd`
- `openusd-scene: model/Opc.Ua.OpenUsdScene.Types.bsd`
- `openusd-scene: model/Opc.Ua.OpenUsdScene.Types.xsd`
- `xregistry: model/Opc.Ua.XRegistry.NodeIds.csv`
- `xregistry: model/Opc.Ua.XRegistry.Types.bsd`
- `xregistry: model/Opc.Ua.XRegistry.Types.xsd`
- `WoT-Connectivity: model/Opc.Ua.WoTCon.Types.bsd`
- `WoT-Connectivity: model/Opc.Ua.WoTCon.Types.xsd`
- `WoT-ModelExchange: model/Opc.Ua.WoT.NodeSet2.xml`
- `WoT-ModelExchange: model/Opc.Ua.WoT.NodeIds.csv`
- `WoT-ModelExchange: model/Opc.Ua.WoT.Types.bsd`
- `WoT-ModelExchange: model/Opc.Ua.WoT.Types.xsd`

| Specification | Total | Implemented | Partial | Blocked | Missing | Unreviewed |
|---|---:|---:|---:|---:|---:|---:|
| [OPC 12001-1 (ai-model-management)](inventory/ai-model-management.md) | 140 | 10 | 59 | 62 | 9 | 0 |
| [OPC 12001-2 (robot-intent)](inventory/robot-intent.md) | 325 | 3 | 221 | 23 | 78 | 0 |
| [OPC 12001-3 (vision)](inventory/vision.md) | 190 | 1 | 115 | 0 | 74 | 0 |
| [OPC 12000-1 (openusd-binding)](inventory/openusd-binding.md) | 243 | 15 | 115 | 19 | 94 | 0 |
| [OPC 12000-2 (openusd-scene)](inventory/openusd-scene.md) | 85 | 0 | 49 | 13 | 23 | 0 |
| [OPC 30460-1 (xregistry)](inventory/xregistry.md) | 223 | 10 | 107 | 93 | 13 | 0 |
| [OPC 10100-1 (WoT-Connectivity)](inventory/WoT-Connectivity.md) | 89 | 0 | 65 | 2 | 22 | 0 |
| [OPC 10100-2 (WoT-PubSub)](inventory/WoT-PubSub.md) | 35 | 0 | 4 | 1 | 30 | 0 |
| [OPC 10100-3 (WoT-Observability)](inventory/WoT-Observability.md) | 19 | 0 | 4 | 0 | 15 | 0 |
| [OPC 10101-1 (WoT-Binding)](inventory/WoT-Binding.md) | 57 | 3 | 37 | 2 | 15 | 0 |
| [OPC 10101-2 (WoT-ModelMapping)](inventory/WoT-ModelMapping.md) | 169 | 0 | 110 | 1 | 58 | 0 |
| [OPC 10101-3 (WoT-ModelExchange)](inventory/WoT-ModelExchange.md) | 25 | 0 | 6 | 0 | 19 | 0 |
| [OPC 10101-4 (WoT-PubSubBinding)](inventory/WoT-PubSubBinding.md) | 43 | 0 | 2 | 9 | 32 | 0 |
| [OPC 10101-5 (WoT-ObservabilityBinding)](inventory/WoT-ObservabilityBinding.md) | 19 | 0 | 3 | 0 | 16 | 0 |
| [OPC 10101-6 (WoT-ISA95)](inventory/WoT-ISA95.md) | 17 | 1 | 14 | 2 | 0 | 0 |
| **All** | **1679** | **43** | **911** | **227** | **498** | **0** |

Partial tests have some assertion evidence. Blocked cases require an unavailable
prerequisite. Missing cases have no sufficient test. Unreviewed cases have not yet been
matched to assertions; they are neither passes nor proven absences. All four remain open.

See [maintaining this ledger](../../docs/DeveloperGuide.md#companion-ctt-evidence).
