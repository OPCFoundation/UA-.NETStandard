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

With the checked-in Binding/Scene and xRegistry RC, use
`UsdAssetDelivery.AttachStageAssetAsync(owner, stage, resourceCollection, asset, ct)`.
Supply the layer payload as a `ByteString` when constructing the `ServedAsset`.
Register the facility, its typed `Artifacts` component and the Stage's
`Assets` folder with the same native owner before calling. The host must configure
a durable Registry store, an explicit domain provider, and an already admitted
qualified Group and Resource collection; the delivery API does not bootstrap them.
The domain can use `BindRegistryAssetFile` to expose committed bytes read-only.
The returned receipt identifies the logical Resource, exact Version and digest;
use that receipt to author the dependency closure. Only the logical Resource is
linked from `Stage.Assets`, without moving it into the Stage.

For an initial closure of hosted relative layers, use
`UsdAssetDelivery.PublishStageClosureAsync(owner, stage, members, ct)`. Pass every
member of the evaluated closure and its direct dependency paths relative to that
layer's directory. The API checks reachability from `RootLayerIdentifier`, admits
or reauthorizes each exact payload, and verifies all selections in one retained
Registry checkpoint. It publishes `ClosureManifest` and a nonempty `ClosureId`
after the complete Assets view is installed. A denied or unresolved
member does not publish a closure; any already committed registry assets remain
admitted. This API does not parse USD, evaluate custom resolvers, supply an owner
authorization policy, handle session layers, or replace a published snapshot.

### Sample hosts

The Pump, Generator, Site Composition, Minimal Robot, Robot Intent and
Bin Picking servers use `IOpenUsdHostedStageProvider` instead of authoring a
second Registry. Each sample registers the shared `SampleOpenUsdStage` provider
and starts its native Registry owner before the sample node manager. The owner
must mount the generated facility, with its `Representations`, Registry
Files, and a Stage with the sample's `RootLayerIdentifier` and qualified
`Assets` folder. `FindMount` receives one of the sample scopes `pumps`,
`generators`, `site`, `robots`, `intent-robots`, or `bin-picking` and returns
the corresponding owner, Stage, and exact Group admission request. The
sample provider authorizes only that Group and the exact embedded assets.
It uses a separate file-backed journal for each run, removed at shutdown.
A missing scope or refused admission fails startup. Production hosts supply
their own retained store and admission policies; the SDK grants nothing by default.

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
