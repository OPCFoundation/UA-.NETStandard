<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Opc.Ua.Vision

Server/client-independent models for **OPC 40100-1** control/management and the
**Perception model** for capture, inference, media, results, and coordinate frames.
Part 2 asset management/condition monitoring is in `Opc.Ua.MachineVision`.

The OPC 12001-3 draft 0.5.0 Perception NodeSet is **source-generated** in
`Opc.Ua.Vision.Perception` over the base OPC UA namespace (no DI, Machinery
or Robotics dependency), exposing generated
ObjectTypes, ReferenceTypes, enums, typed node states and client proxies, plus
the `AddOpcUaVisionPerception` model loader. The generated `ObjectTypeIds`,
`ReferenceTypeIds` and `DataTypeIds` classes are the source of truth for the
model.

Part 1 types use `Opc.Ua.Vision.MachineVision` and `AddOpcUaMachineVision`.
Part 2 types use `Opc.Ua.Vision.MachineVision.AMCM` and
`AddOpcUaMachineVisionAMCM` from `Opc.Ua.MachineVision`. Both models retain
their official wire identities. Part 1 requires UA core; Part 2 requires
DI/Machinery without a model dependency on Part 1.

See the [Machine Vision guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/main/docs/Vision.md)
for exact provenance, generated API namespaces, hosting, and the implementation map.

The Perception model covers a `VisionRootType` topology
grouping vision sensors (`VisionSensorType`, `ImageSensorType`,
`Depth3DSensorType`) together with their `OpticsType` and `IlluminationType`
components; `CoordinateFrameType`, `VisionCalibrationType`,
`IntrinsicCalibrationType` and `ExtrinsicCalibrationType` for the spatial
grounding of every sensor; media surfaces (`MediaEndpointType`,
`StreamEndpointType`, `ClipEndpointType`, `VisionMediaManagementType`) for how
image and video data leaves the server; inference (`InferencePipelineType`);
results (`VisionResultType`, `InspectionResultType`, `DetectionResultType`,
`SegmentationResultType`) and their `VisionFeedbackType` correction cycle; and
the `IVisionSimulatedType` marker interface for simulated sensors. The
`HasCalibration`, `MountedOn`, `HasScenePrim` and `ProducedBy` reference types
carry the semantic relationships between these components.

## Numerical conventions

The Perception DataTypes follow §5.12 of their specification:

- Positions are metres.
- Orientations are unit quaternions ordered `(x, y, z, w)`.
- `VisionIntrinsicsDataType.Cx` / `Cy` are corner-datum principal-point
  coordinates.
- An empty covariance array is the sentinel for "not reported" — not a
  zero matrix.

## Related packages

| Package | Adds |
|---|---|
| `OPCFoundation.NetStandard.Opc.Ua.Vision.Server` | Hosting a Vision server: `AddVision`, `ConfigureVision`, provider abstractions, fluent topology builders, facet derivation |
| `OPCFoundation.NetStandard.Opc.Ua.Vision.Client` | `VisionClient` discovery, sensors, media, inference, results, `VisionFrameGraph` pose composition, `VisionFeedbackClient` |
| `OPCFoundation.NetStandard.Opc.Ua.MachineVision` | Part 2 asset models, with corresponding `.Client` and `.Server` modules |
| `OPCFoundation.NetStandard.Opc.Ua.Vision.OpenUsd` | Rendering a simulated sensor's camera view offscreen from an OpenUSD stage |
| `OPCFoundation.NetStandard.Opc.Ua.Mcp.Vision` | MCP tools for perception agents, including `vision_get_frame` returning an MCP `ImageContentBlock` |

See the [Vision developer guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/main/docs/Vision.md)
for usage instructions, code examples and the bin-picking sample.

> The namespace `http://opcfoundation.org/UA/Vision/` and every NodeId in it are
> **provisional**. The model is a working-group draft.

## Versioning

This package follows the repository root version without a forced-preview override.
Development builds still use the root prerelease version. The separate
`Opc.Ua.Vision.OpenUsd` renderer is preview-only. The Perception specification is a draft.

## License

MIT (`SPDX-License-Identifier: MIT`)
