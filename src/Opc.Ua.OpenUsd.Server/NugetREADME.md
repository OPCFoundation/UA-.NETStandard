<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Opc.Ua.OpenUsd.Server

Server-side reusable functionality for the draft **OPC UA - OpenUSD Bindings** and
**OpenUSD Scene Materialization** companion models.

Built on **Opc.Ua.OpenUsd**, it supports both ways of connecting an OPC UA address
space to OpenUSD.

## Bindings and asset delivery

The `Opc.Ua.OpenUsd.Server` namespace helps a server expose a live external twin:

- author `OpenUsdRepresentation` live, alarm, history, and command bindings;
- author component compositions on represented Objects;
- serve the artist-authored USD asset closure through a read-only OPC UA Part 5
  `FileType`, allowing a connector to fetch and verify the complete stage without an
  external asset resolver.

Pair these APIs with **Opc.Ua.OpenUsd.Client** on the connector side.

`UsdAssetDelivery.AttachStageAssets(context, stage, openUsdNs, assets, "pumps")`
bootstraps shared logical Resources and their first exact Versions in
`Server/OpenUSD/Artifacts`. Each stage's `Assets` folder only organizes references
to those Resources. Reusing a container and asset identifier reuses its Resource;
conflicting immutable definitions are rejected. The four-argument overload uses
the stage's symbolic name as the container identifier. Call before final NodeId
assignment and address-space registration.

## Scene materialization

The `Opc.Ua.OpenUsd.Server.Scene` namespace materializes a composed USD stage inside
the OPC UA address space and exports it back to a scene document:

| API | Purpose |
| --- | --- |
| `ISystemContext.MaterializeUsdStage(...)` | Materializes a `UsdStage` as a `UsdStageType` Object with its prim tree. |
| `ISystemContext.ExportUsdStage(...)` | Reads a materialized stage back into a scene document. |
| `ISystemContext.EnsureStagesFolder(...)` | Finds or creates the discovery folder containing materialized stages. |
| `UsdMaterializationResult.TryResolveBindingTarget(...)` | Resolves the scene attribute targeted by a Part 1 binding. |

`UsdMaterializationOptions` selects the optional composition, applied-schema, metadata,
georeference, and historical-access conformance units. It also sets the inclusive
`MaxHierarchyDepth` (default 64), `MaxRetainedTimeSamples` (default 100,000),
`MaxArrayElements` (default 1,000,000 authored slots per stage), and
`MaxValueNestingDepth` (default 64 container levels per value).
Materialization rejects an overage with `BadEncodingLimitsExceeded` before attaching
the Stage. These limits apply to the supplied scene, not its parser or composer.

Notable behavior:

- Known UsdGeom and UsdShade schemas are materialized as typed ObjectType subtypes.
- Unknown typed schemas, API schemas, and value types are retained for faithful export.
- Each attribute retains its exact `SdfValueTypeName` so many-to-one OPC UA DataType
  mappings remain reversible.
- Recognized Cesium georeference schemas can be dual-authored through the portable
  companion types.
- Live attributes can be server-maintained and exposed through HistoricalAccess.

Both companion models are drafts; their APIs, model shapes, and NodeIds may change until
the specifications are ratified.
