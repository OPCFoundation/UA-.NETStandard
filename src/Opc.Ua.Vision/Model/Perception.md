<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Perception model source and verification

The Perception model is OPC 12001-3 draft 0.5.0, frozen at
`OPCF-Members/OPC12000-Metaverse@ae2cf440101f16209033e82c35196edb05451e6a`.
The generated CLR namespace is `Opc.Ua.Vision.Perception`; the wire namespace
is `http://opcfoundation.org/UA/Vision/`. The released Machine Vision models
remain independent. The generator reads the NodeSet. The CSV independently
verifies numeric allocations, and the BSD and XSD preserve the accompanying
upstream schemas. All four files retain their exact upstream bytes.

| Upstream path | Git blob |
|---|---|
| `model/Opc.Ua.Vision.NodeSet2.xml` | `67d1c28244e98ec84fe4196a7e0183da6a19a20b` |
| `model/Opc.Ua.Vision.NodeIds.csv` | `fdceb885e15b2f461fa0afa7d9b9ea14bd57d911` |
| `model/Opc.Ua.Vision.Types.bsd` | `182e69d024e2419bd017676448648d376573cfdd` |
| `model/Opc.Ua.Vision.Types.xsd` | `6d1b9d0dd367c6149de9c162507d974c4cda4f4b` |

These tests verify declaration and codec prerequisites, not complete CTT
execution or deployed conformant behavior:

| Frozen conformance unit | Verified prerequisite |
|---|---|
| `CTT-Vision-01` | `PerceptionModelTests.GeneratedAddressSpaceMatchesPinnedAllocations` compares IDs, browse names, types and modelling rules at different namespace indexes. |
| `CTT-Vision-DataTypes-01` through `-03` | `GeneratedStructureDefinitionsMatchPinnedFieldOrderAndTypes`, `GeneratedEnumerationDefinitionsMatchPinnedLiterals` and `PerceptionEncodingTests.BinaryExtensionObjectResolvesThroughRegisteredVisionEncoding` verify structures, enumeration values and Default Binary registration. |
| `CTT-Vision-Events-01` and `-02` | `ConcreteEventsInheritMandatoryAcquisitionClock` checks inherited event members and the separate acquisition clock, not event delivery. |
| `CTT-VIS-Media-Rtsp-02`, `CTT-VIS-Media-Rtsp-03` and `CTT-VIS-Media-Jpeg-02` | `VisionMethodSurfaceTests.SensorWithAMediaProviderExposesTheMediaMethods` checks `SelectedEndpoint` in the generated instance signature, not selection or delivery. |
| `CTT-VIS-Media-Inline-04` | `PerceptionEncodingTests.BinaryEnvelopeDecodesAnIndependentPrimitiveVector` checks layout, not inline delivery, correlation or retention. |
| `CTT-VIS-Feedback-01` and `CTT-VIS-Feedback-16` | `GeneratedMethodsMatchPinnedArgumentTables`, `ReconciliationFactoryCreatesTypedMandatoryMembers` and `VisionPipelineClientTests.SubmitInspectionResultRequiresAReconciliationNodeId` check the declaration and client response. `VisionMethodSurfaceTests.PipelineWithAFeedbackSinkDoesNotAdvertiseReconciliation` verifies that the SDK server does not expose a status-only implementation. |

`PerceptionEncodingTests` also exercises the stable string `CharacteristicId`
and the separate `LocalizedText` name, including preservation of its locale.
