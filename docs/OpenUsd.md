<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC UA — OpenUSD

This guide covers the client- and server-side libraries that bridge an OPC UA address space to an
[OpenUSD](https://openusd.org/) stage. For the OPC 40010 Robotics companion SDK used to label and drive robot-cell
twins, see [Robotics](Robotics.md).

The work comes in two parts, covered here in turn. **Part 1** — the binding model — keeps the USD scene *outside* OPC
UA and binds process values to it. **Part 2** — [scene materialization](#part-2--scene-materialization) — puts the
scene *inside* the address space, so the composed prim tree becomes the node hierarchy and browsing the server is
browsing the scene. The two interoperate — a Part 1 binding may target a Part 2 attribute Variable — but neither
requires the other.

|  | Part 1 — bindings | Part 2 — scene materialization |
|---|---|---|
| USD scene lives | outside OPC UA | inside OPC UA |
| OPC UA carries | *which* prim/attribute a value maps to | the prims and attributes themselves |
| Consumer | a connector that writes an external stage | a client that browses/subscribes, or exports `.usda` |

## Contents

- [Libraries](#libraries)
- [The connector](#the-connector)
  - [Progressive API](#progressive-api)
  - [Values cross the boundary as `Variant`](#values-cross-the-boundary-as-variant)
  - [History replay and commands](#history-replay-and-commands)
  - [Integrity](#integrity)
- [Dependency injection](#dependency-injection)
- [Server-side authoring](#server-side-authoring)
- [Samples](#samples)
- [The connector tool](#the-connector-tool)
  - [Rendering the twin live](#rendering-the-twin-live)
    - [Viewport colour, materials and cameras](#viewport-colour-materials-and-cameras)
- [Part 2 — scene materialization](#part-2--scene-materialization)
  - [Materializing a stage](#materializing-a-stage)
  - [Nothing is ever dropped](#nothing-is-ever-dropped)
  - [Types carry USD roles](#types-carry-usd-roles)
  - [Live attributes](#live-attributes)
  - [Georeferencing](#georeferencing)
  - [Conversion and the round-trip contract](#conversion-and-the-round-trip-contract)
  - [Discovery and Part 1 interop](#discovery-and-part-1-interop)
  - [Conformance units](#conformance-units)
  - [Materialization limits](#materialization-limits)

> Both companion models are **draft** (experimental) models. The type NodeIds and the
> `Server/OpenUSD/Representations` registry described here are subject to change until the companion specifications
> are ratified.

## Libraries

| Package | Role |
| --- | --- |
| `OPCFoundation.NetStandard.Opc.Ua.OpenUsd` | The draft binding and scene-materialization companion models, scene document model, `.usda` reader/writer, and value-type map. |
| `OPCFoundation.NetStandard.Opc.Ua.OpenUsd.Client` | The generic, domain-agnostic `OpenUsdConnector`, the `IUsdSink` abstraction, and the file/mock sinks. |
| `OPCFoundation.NetStandard.Opc.Ua.OpenUsd.Server` | Binding authoring and asset delivery plus scene materialization, export, discovery, and Part 1 interop. |
| `OPCFoundation.NetStandard.Opc.Ua.OpenUsd.Connector` | A ready-to-run console connector tool built on the client library. |
| `OPCFoundation.NetStandard.Opc.Ua.OpenUsd.Connector.Viewer` | Optional viewport for the connector's `--view` option. Renders the composed stage and exposes it as an `IUsdSink`. |

Part 2 APIs use the nested CLR namespaces `Opc.Ua.OpenUsd.Scene`,
`Opc.Ua.OpenUsd.Scene.Conversion`, and `Opc.Ua.OpenUsd.Server.Scene`; they ship in
the same core and server packages as Part 1.

The runtime path is intentionally narrow: the connector is an OPC UA client that
discovers binding descriptors, subscribes to source Variables, converts values to
USD-shaped `Variant`s, and writes them into one or more sinks. The optional viewer
is just another sink, so the on-disk override layer and the picture receive the
same updates.

```mermaid
flowchart LR
    Server["OPC UA Server<br/>OpenUSD representations + bindings"]
    Registry["Server/OpenUSD/Representations"]
    Sources["Bound source Variables<br/>telemetry + alarms"]
    History["Historized source Variables"]
    Connector["OpenUsdConnector<br/>discover + subscribe + compose"]
    Descriptor["RepresentationInfo + BindingInfo<br/>prim path + property + conversion"]
    Sink["IUsdSink"]
    File["UsdFileSink<br/>live.usda override layer"]
    Viewer["Viewport sink<br/>optional --view"]
    Stage["USD stage assets<br/>fetched and digest-verified"]

    Server --> Registry --> Connector
    Sources -->|"MonitoredItems"| Connector
    History -->|"ReplayHistoryAsync"| Connector
    Connector -->|"discovers"| Descriptor
    Descriptor -.->|"selects prim + conversion"| Connector
    Connector -->|"converted Variant"| Sink
    Connector -->|"FetchServedAssetsAsync"| Stage
    Sink --> File
    Sink --> Viewer
    Stage --> Viewer
```

## The connector

`OpenUsdConnector` is a **client**: it discovers a server's `OpenUsdRepresentation` instances through the Part 1
`Server/OpenUSD/Representations` registry, subscribes to the bound source Variables, applies the declared conversion,
and writes the target USD attributes into an `IUsdSink`. It is domain-agnostic — it knows only the OpenUSD binding
model, never "pump" or "robot".

Ordinary telemetry requires one local OpenUSD-qualified `HasProperty` named `Enabled` with a Good scalar
Boolean `true` before the connector reads its target, conversion, or source metadata. A valid `false` remains
discoverable without a source or subscription. Missing or invalid declarations are reported and stay inactive.

An enabled binding must supply exactly one populated qualified source selector: `SourceNodeId`,
`SourceBrowsePath`, or `SourceSemanticId`. `Scale` and `Offset` are finite qualified `Double` Properties;
defaults of 1 and 0 apply only when the corresponding Property is absent. Ordinary scalar targets, including
non-transform Scale, require both engineering units absent or a supported pair of qualified UNECE units.
The connector applies unit conversion, including Celsius/Kelvin's offset, before `Scale` and `Offset`.

`TargetPrimPath` and `TargetPropertyName` must be Good scalar Strings from unique local OpenUSD-qualified
Properties. An absolute prim path does not depend on the representation's `PrimPath`. A relative path or
an explicit empty String requires a canonical absolute representation path; an empty String selects that
prim itself. Doubled and trailing slashes are rejected, not normalized. This checks declaration syntax,
not whether the attribute exists or has the expected type on a composed stage.

### Progressive API

The simplest usage needs only a connected session and a sink:

```csharp
using Opc.Ua.OpenUsd.Client;

// session is a connected ISession (for example a ManagedSession).
var sink = new UsdFileSink("live.usda");
await using var connector = new OpenUsdConnector(session, sink);

await connector.StartAsync(cancellationToken);   // discover + subscribe + compose
// ... the sink now receives live updates ...
await connector.StopAsync(cancellationToken);      // stop streaming
```

`OpenUsdConnector` implements `IAsyncDisposable`; `await using` (or an explicit `DisposeAsync`) stops streaming and
closes any connector-owned remote sessions opened for cross-server federation. The caller-provided primary session is
never closed by the connector.

Advanced behaviour is configured through `OpenUsdConnectorOptions`:

```csharp
var options = new OpenUsdConnectorOptions
{
    EnableCommands = true,                                   // opt in to UsdToUaCommand actuation (fail-closed by default)
    RemoteSessionFactory = (endpointUrl, ct) => OpenRemoteSessionAsync(endpointUrl, ct), // §5.14 cross-server federation
    MaxAssetBytes = 32 * 1024 * 1024,                        // per-asset read cap
    MaxTotalAssetBytes = 128L * 1024 * 1024,                 // per-fetch read cap
};
await using var connector = new OpenUsdConnector(session, sink, options, telemetry);
```

For cross-server composition, a `One` descriptor identifies the application with
`ComponentServerUri` and the Object with a URI-qualified `ComponentExpandedNodeId`.
`ComponentEndpointUrl` is only a route hint. The factory must return an independently
trusted, secured session. The connector verifies the peer identity, resolves the
Object by namespace URI, and selects an attached, registered representation.
Only static `Child` placements with root telemetry are supported. The connector
does not import remote asset arcs, descendants, or dynamic placements. If the
remote selector cannot be resolved, the connector logs that the remote component
is `Unresolved` and leaves the layer unchanged.

### Values cross the boundary as `Variant`

`IUsdSink` never exposes `object`. A scalar attribute is a `double`, a colour is a three-element `float` array
(`ArrayOf<float>`), and a token/visibility value is a `string` — all carried as `Variant`:

```csharp
public interface IUsdSink
{
    void SetAttribute(string primPath, string propertyName, Variant value);
    void SetTimeSample(string primPath, string propertyName, DateTime time, Variant value);
    void ComposePrim(string primPath, OpenUsdCompositionArc arc, string? assetReference, bool active);
    IDisposable BeginBatch();
}
```

Two sinks ship in the box:

* `UsdFileSink` authors a text USD override layer (`live.usda`). It validates every prim-path segment and property
  name as a USD identifier, escapes token values, and rejects unsafe asset references, so a hostile or malformed name
  from the server cannot corrupt or inject into the layer. For default-value opinions, it writes an `Int32` variant as
  USD `int` and a `Double` variant as USD `double`. The sink does not select or qualify a binding's target type.
* `MockUsdSink` is an in-memory, thread-safe sink used by tests and diagnostics.

`BeginBatch()` lets a file-backed sink defer flushes; history replay uses it to author many time samples with a single
file write.

An enabled local `One` component must supply a nonempty `ComponentBrowsePath` or a non-null
`ComponentRepresentation`. An enabled local `Many` component requires a non-null `ComponentTypeDefinition`
and must omit the `ComponentRepresentation` Property entirely. A present null `NodeId` is not absence.
Invalid selector declarations are diagnosed before the connector writes to the target scope.

Static local `One` resolves a directly selected representation through inverse `HasAddIn` and checks the
component's actual type when specified. `ComponentReferenceType` (default `HasComponent`) constrains only the
final edge of a populated path, not direct selection. Intermediate steps require a BrowseName; the final step
can leave it empty to match any BrowseName on an otherwise eligible edge. Both selectors must identify the
same Object when supplied together. Unresolved or ambiguous selections write no component prim.

Static local `Many` resolves the declared container path, or uses the represented Object when the path is
unpopulated. It selects distinct Objects by reference and type, checks representation ambiguity, and preflights
all prim paths before writing. `TargetPrimNameSource` accepts `BrowseName` (the default), `template:<text>`, or
`path:<RelativePath>`. Templates expand `{BrowseName}` and the namespace-portable `{NodeId}`; double braces
produce literal braces. A path such as `path:<HasProperty>2:Label` starts at each selected Object, not at
the selection container. It must identify one distinct local Property with a Good, type-compatible scalar
String or integer value. The connector uses the String unchanged and formats integers as invariant ASCII
decimal. Names encode each non-portable UTF-8 byte as `_HH`, including underscore (`Pump_1` becomes `Pump_5F1`).
Invalid, unverifiable, oversized, or colliding names leave the descriptor's prim opinions unchanged.
Property and template naming apply only to static local `Many`, not to `One`, Dynamic, or federated components.

### History replay and commands

* `ReplayHistoryAsync(startTime, endTime, ct)` replays Part 11 history for every `UaHistoryToUsd` binding, following
  continuation points and authoring the returned values as USD time samples. Sources that do not historize degrade to
  zero samples without throwing.
* `IssueCommandAsync(value, ct)` actuates the opt-in `UsdToUaCommand` binding. It is **fail-closed**: it throws unless
  the connector was constructed with `EnableCommands = true`.

### Integrity

When a stage advertises a `RootLayerDigest`, the connector verifies it (constant-time) before authoring any opinions,
and refuses to compose on a mismatch. Served asset closures (`FetchServedAssetsAsync`) are streamed through the Part 5
`FileType`, digest-verified fail-closed, and cached under sanitized relative paths (path-traversal is defended).
Distinct served assets that use the same relative identifier are read separately before sharing a cached copy.
The connector refuses conflicting bytes or layer kinds instead of silently selecting the first asset.

## Dependency injection

Both a standalone `IServiceCollection` extension and the fluent `IOpcUaClientBuilder` extension register the singleton
`OpenUsdConnectorFactory`; the direct constructors remain available as a non-DI fallback.

```csharp
// Standalone.
services.AddOpenUsdConnector(o => o.EnableCommands = true);

// Fluent, chained onto the client builder.
services.AddOpcUa()
    .AddClient(configuration)
    .AddOpenUsdConnector(o => o.MaxAssetBytes = 32 * 1024 * 1024);
```

Resolve the factory and create a connector per connected session:

```csharp
public sealed class TwinWorker(OpenUsdConnectorFactory connectors)
{
    public async Task RunAsync(ISession session, IUsdSink sink, CancellationToken ct)
    {
        await using OpenUsdConnector connector = connectors.Create(session, sink);
        await connector.StartAsync(ct);
        // ...
    }
}
```

Observability is threaded through `ITelemetryContext` (resolved from DI), which the factory passes to each connector.

## Server-side authoring

`context.CreateRepresentation(owner, stage, primPath, openUsdNs)` attaches an `OpenUsdRepresentation` to a domain
Object and points it at a stage and prim path. The representation is an **AddIn**, so it is mounted with
`HasAddIn` — not plain `HasComponent`. The distinction is easy to get wrong because `HasAddIn` is a *subtype* of
`HasComponent`: an AddIn mounted with the wrong reference type still browses, still aggregates, and still works
end to end, so only a conformance checker notices. The `IOpenUsdRepresentedType` model placeholder declares the
same `HasAddIn` contract. `CreateRepresentation` is the supported authoring path; do not hand-roll a mount with
`CreateInstanceOfOpenUsdRepresentationType` and a manually assigned reference type. The sample servers assert the
reference type in their E2E suites.

The binding model tracks the OPC 12001-1 version 0.9.0 draft from `OPC12000-Metaverse` and now depends on the
stack's xRegistry companion model. The local `IOpenUsdRepresentedType` placeholder retains its `HasAddIn`
correction. Load `nodes.AddOpcUaXRegistry(context)` before `nodes.AddOpcUaOpenUsd(context)` and include both
model namespace URIs in the node manager.

`UsdAssetDelivery.AttachStageAssets(context, stage, openUsdNs, assets, "pumps")` bootstraps an asset container in
`Server/OpenUSD/Artifacts`. The registry organizes typed asset groups; each group organizes stable logical
`OpenUsdAssetType` Resources. Each Resource owns a typed `Versions` folder organizing its first exact Version,
`1`. Both logical and exact files expose the same immutable bytes through read-only Part 5 streaming, with
SHA-256 digests and xRegistry identity metadata. The registry also exposes `SpecVersion` and a read-only
`Capabilities` document declaring `available.entities.mutable` as `false` and an empty `mutable` list.
Runtime registration, deletion, and default-Version switching are not implemented by
this bootstrap helper.

The stage's `Assets` folder contains only explicit `Organizes` references to the logical Resources, never
duplicate or owned file instances. Stages using the same container and normalized `AssetIdentifier` share the
same Resource NodeId. Leading `./` segments are removed; resource BrowseNames use `XRegistryIdentifier`, including
collision disambiguation, rather than the previous underscore substitution. Conflicting bytes, asset kinds,
or content types for an existing Resource are rejected. Empty asset identifiers are rejected.

`assets` is an `ArrayOf<ServedAsset>`; the return value is an `ArrayOf<OpenUsdAssetState>` containing the logical
Resources in input order. The four-argument overload allocates a container identifier from the stage's name,
disambiguates collisions with existing groups, and reuses the allocation for that stage instance. Use the
explicit-container overload for intentional sharing. Call either overload before the facility's final
NodeId assignment and registration.
Supply the stage's complete layer closure, with exactly one `RootLayer` whose `AssetIdentifier` equals
`RootLayerIdentifier`. The sample servers now publish their served `.usda` identifiers rather than unrelated
`asset-repo/*.usd` paths.

Mount each Part 1 stage under `Server/OpenUSD/Stages` with `ReferenceTypeId = ReferenceTypeIds.Organizes`
before calling `AddChild`. The instance factory leaves the reference type unset; `AddChild` alone registers
the child but does not make it browsable. A representation's NodeId-valued `Stage` property does not replace
this hierarchy link. The registry hierarchy and the stage's non-owning `Assets` view let a hierarchy-only
address-space snapshot discover the stage and its shared asset closure.

The internal cyclic PubSub declaration check matches one read-only scalar
Variable's complete `Value` to a selected Part 14 JSON-Minimal writer. It retains
the native field GUID and type, typed publisher, writer and metadata versions.
The single-Double processing-document check verifies exact URI and SHA-256 pins
for the Descriptor, resolved TD, payload schema and projected source in the
Binding's WoT `7c84d94` / CloudEvents `6ac67d40` edition. It correlates the form,
writer and source field and checks the preserved live Double Scene annotations.
The explicit archive tests take the frozen Shaft `extras/openusd-binding/examples/pubsub`
directory from `OPCUA_OPENUSD_SHAFT_VECTORS`; they do not fetch example URLs.

Neither check admits a deployment or starts a publisher or receiver. The
runtime still needs the native field-target's committed revision, independent
deployment authorization and an owning transaction or read lease spanning the
exact four processing documents. Guarded Scene/Binding UA nodes and individually
verified artifact Versions do not establish that generation.

The server library has an internal, no-I/O wire encoder for a previously admitted
`json-minimal-dataset` keyframe. It writes the bare JSON payload with the Part 14
encoder and carries binary CloudEvents context in MQTT 5 properties. It targets
the OpenUSD Binding's pinned WoT `7c84d94` and CloudEvents `6ac67d40` drafts.
Encoding does not authorize or activate a publication, deliver MQTT messages,
or provide subscriber behavior.

### WoT PubSub receive prerequisites

The internal receipt ledger consumes decoded JSON-Minimal facts only after a host has
admitted one exact interpretation and generation. It keeps native sequence, cyclic
baseline and liveness separate from CloudEvents keepalive identity and native event
occurrence identity. It retains no field history for replay. A rejected frame does
not advance the sequence; a failed conversion after acceptance does not roll back
the receipt or suppress an eligible sibling.

The local apply queue accepts receipts before destination lookup and rechecks the
installed generation, qualified Stage identity, composition, target grant and
cyclic field deadline at the host's serialized edit boundary. It does not own
Stage lifecycle or opinion removal. These prerequisites do not activate a subscriber,
resolve a Descriptor, or prove wire admission.

## Samples

* [`MinimalRobotServer`](../samples/Robotics/MinimalRobotServer) — a self-contained server exposing an OPC 40010
  MotionDeviceSystem with two independently mobile robots. OPC 10000-210 RSL
  frames drive live `double3` translation/rotation, and OPC 10000-211 GPOS
  locations drive geospatial metadata; a generic connector renders the cell
  live. See [Positioning](Positioning.md).
* The Robotics samples also include an agent-plus-viewer Robot Intent flow: the OpenUSD viewport shows the same robot
  that the MCP tools command, and a viewport prim pick can become a robot command through
  `UsdViewOptions.PrimPicked`. See [Robot Intent](Robotics.md#robot-intent) and the
  [Robotics samples](../samples/Robotics/README.md).
* [`PumpDeviceIntegrationServer`](../samples/Di/PumpDeviceIntegrationServer) — a DI pump line bound to OpenUSD, including
  component composition and served-asset delivery.
* [`GeneratorServer`](../samples/OpenUsd/GeneratorServer) — the Generators companion
  specification with a datasheet-driven simulation and one independent twin per
  configured generating set.
* [`SiteCompositionServer`](../samples/OpenUsd/SiteCompositionServer) — a supervisory server that owns no devices and
  declares exact remote component identities for the site stage. Use the connector's `--federate`
  option. See [Samples](../samples/OpenUsd/SiteCompositionServer/README.md).

## The connector tool

`Opc.Ua.OpenUsd.Connector` is a console application that connects to any server implementing the draft binding,
discovers `Server/OpenUSD/Representations`, subscribes, optionally fetches the served asset closure, and authors a live
`live.usda` override layer. It is the end-to-end reference for the client library.

```
dotnet run --project tools/Opc.Ua.OpenUsd.Connector -- \
    --server opc.tcp://localhost:62830/MinimalRobotServer \
    --fetch-assets ./stage --insecure --seconds 30
```

| Option | Meaning |
| --- | --- |
| `--server <url>` | Endpoint to connect to. |
| `--out <live.usda>` | Override layer to author. Defaults to `live.usda` in the working directory. |
| `--seconds N` | Stop after `N` seconds instead of waiting for Ctrl+C. |
| `--fetch-assets <dir>` | Download the served USD layer closure (§5.15) and compose a self-contained `stage.usda`. |
| `--insecure` | Demo only: unsecured endpoint and blanket certificate acceptance. |
| `--trust-server` | Trust the `--server` certificate on first use and store it; endpoint security is selected as without the flag (signed at least). |
| `--pki <dir>` | PKI root. Defaults to a stable per-user directory, so a trusted server stays trusted across runs. |
| `--enable-commands` | Opt in to actuating `UsdToUaCommand` bindings (fail-closed by default). |
| `--command-value <double>` | Setpoint written once at start when commands are enabled. |
| `--view` | Render the composed stage and stream the same live values into it. |
| `--renderer <Auto\|Storm\|D3D12\|Vulkan>` | Renderer preference for `--view`. |
| `--stage <stage.usda>` | Render an existing local stage instead of a fetched one. |
| `--plugins <dir>` | Directory holding the staged USD plugin tree, when it is not beside the connector. |
| `--pick-command [<prim path>]` | With `--view`, print picked target prim paths. |

### Rendering the twin live

`--view` opens a viewport on the composed stage and fans every subscribed value into **both** the override layer and
the stage being rendered, so the twin animates in one process:

```
dotnet run --project tools/Opc.Ua.OpenUsd.Connector -- \
    --server opc.tcp://localhost:62830/MinimalRobotServer \
    --insecure --view
```

Without `--fetch-assets` or `--stage`, `--view` fetches the asset closure into a temporary directory, because a
renderer needs geometry it can resolve. Closing the window stops the session; `--seconds` closes it automatically.

For fetched stages, the connector resolves and writes structural component composition before the viewport opens.
Live streaming then updates values in the rendered stage while continuing to persist later structural changes in
`live.usda`; reload the viewport to apply a structural model change that occurs after startup.
The viewer session callback and both Robotics sample viewport connectors enforce a shared
`UsdViewportValueSink` boundary: remote structural updates never reach native composition, regardless of the
asset's spelling or command enablement. Values, history samples and batch scopes continue to flow.
This prevents live metadata from initiating external asset resolution with the viewer's ambient credentials.
Host-controlled initial stages and file sinks retain composition support. Operators must still trust initial-stage
content and its resolver: delivered-file digest verification does not authorize external dependencies.

The renderer itself lives in a separate, optional assembly, `Opc.Ua.OpenUsd.Connector.Viewer`
(`OPCFoundation.NetStandard.Opc.Ua.OpenUsd.Connector.Viewer`), which the connector loads on demand from its own
directory. That keeps the connector package free of a UI framework and a native OpenUSD payload, and lets it keep
targeting .NET Framework. When the assembly is absent, `--view` explains how to install it and every other option
keeps working.

Internally the viewport supplies a sink that authors into the scheduler-owned stage the renderer already owns — the
connector never opens the stage a second time. `CompositeUsdSink` fans values out to that sink and to `UsdFileSink`,
so the on-disk artefact and the picture never diverge.

The connector client API also exposes `UsdViewOptions.PrimPicked`, a callback that receives picked USD prim paths.
Renderer-backed pointer picking works: the OpenUSD viewer owns input handling, DPI scaling, physical-pixel conversion
and stale-revision retry, and reports hits through the host callback. `Auto` uses the renderer first and falls back to
the command-prim watcher only when renderer picking is unavailable, `Renderer` requires renderer-backed picks, and
`CommandPrim` uses the fallback directly. Misses do not submit intents. For the fallback, set a `targetPrim`
relationship, string attribute, or token attribute on `UsdViewOptions.CommandPrimPath` (default `/World/IntentCommand`)
and the callback fires when that target changes.

> The viewport requires .NET 10 or later, a matching optional viewer assembly, and the OpenUSD packages
> (`OpenUsd`, `OpenUsd.Viewer`, `OpenUsd.Runtime.Imaging`),
> which are published on nuget.org, so a plain restore is enough. The RID-agnostic runtime metapackages resolve the
> correct native payload per RID; `win-x64`, `linux-x64` and `osx-arm64` are all supported. With `0.8.0-alpha`, a
> RID-less build or publish on a supported host copies that host's OpenUSD native payload. Use an explicit RID when
> publishing for another platform. Publish the connector and the viewport into the *same* directory, substituting your
> own RID:
> ```
> dotnet publish tools/Opc.Ua.OpenUsd.Connector -c Release -f net10.0 -r win-x64 --self-contained false -o out
> dotnet publish tools/Opc.Ua.OpenUsd.Connector.Viewer -c Release -f net10.0 -r win-x64 --self-contained false -o out
> ```
> Publishing both into the same directory puts the optional assembly, its dependencies, and the native
> plugin tree where the connector looks for them.

#### Viewport colour, materials and cameras

Current OpenUSD packages support the live viewport features the connector samples rely on:

- `primvars:displayColor` is authored through the managed `color3f[]` API, so DisplayColor bindings animate in the
  viewport instead of only appearing in the override layer.
- Bound `UsdPreviewSurface` material networks are shaded, so material colour inputs can be used for scalar shader
  colour targets without requiring a duplicate displayColor fallback.
- Authored stage cameras are opened automatically, so samples can frame their intended operator view.

**Visibility** bindings remain a good fit for binary state such as run lamps, alarm beacons and fault halos. Use them
when an on/off condition should be unmistakable; they are no longer needed as a workaround for colour or material
limitations.


## Part 2 — scene materialization

Where the binding model above keeps the USD scene **outside** OPC UA, scene materialization puts the
composed prim tree **inside** the address space: browsing the server is browsing the scene, and an
ordinary Subscription on an attribute Variable is a live feed of that part of it.

The scene document and source-generated companion types are in `Opc.Ua.OpenUsd.Scene`,
conversion helpers are in `Opc.Ua.OpenUsd.Scene.Conversion`, and server extensions are in
`Opc.Ua.OpenUsd.Server.Scene`.

### Materializing a stage

```csharp
UsdStage stage = UsdaReader.ReadFile("Plant.usda");

FolderState stages = context.EnsureStagesFolder(serverObject, sceneNamespaceIndex);
UsdMaterializationResult result = context.MaterializeUsdStage(stages, stage, sceneNamespaceIndex);
```

`MaterializeUsdStage` walks the composed prim tree depth first and creates, for each prim, a
`HasComponent` child typed by its USD `typeName`; for each attribute a `UsdAttributeType`
Variable; and for each relationship a `UsdRelationshipType` Object with ordered `Targets` and
`TargetPaths`.

The result carries two indexes — `PrimsByPath` and `AttributesByPath` — so a caller can bind live
data to a materialized attribute without re-browsing.

### Nothing is ever dropped

The specification is emphatic that an importer must not discard what it does not understand
(§8.4), because an exporter has to be able to reproduce it. So:

- an **unknown typed schema** stays a `UsdPrimType` carrying its `TypeName` token;
- an **unknown API schema** degrades to a generic `UsdApiSchemaType` AddIn carrying its
  `SchemaName`;
- an **unknown value type** is carried opaquely as `BaseDataType`, with the exact
  `SdfValueTypeName` preserved in `UsdTypeName`.

Opaque materialized Values remain remotely read-only even when their authored attribute is live:
their UA String transport is not a validated USD value schema. Server-side value maintenance,
subscriptions and configured history remain available. Known typed live Values remain writable.
On export, complete supported opaque scalar/tuple/array literals retain their spelling; incomplete or
trailing syntax is encoded as quoted data rather than emitted as layer structure. Exported liveness,
which is inferred from write access, is not retained for these read-only opaque Values.

### Types carry USD roles

USD's `color3f`, `normal3f`, `point3f` and `vector3f` all decompose to three floats and differ
only by *role*. Rather than flatten that away, the model gives each its own DataType that
**subtypes the built-in** — the same idiom the OPC UA standard uses for `Duration : Double` or
`UtcTime : DateTime`.

Because the role type subtypes a built-in, the value bytes are unchanged: a generic client reads
a `Float[3]` exactly as before, while a renderer or material editor can tell a colour from a point
straight from the type system instead of parsing a string. `UsdValueTypeMap` implements the
mapping, and the attribute's `UsdTypeName` keeps it reversible even where several USD types share
one OPC UA DataType.

### Live attributes

A materialized attribute is an ordinary Variable, so USD's static/time-sampled duality maps onto
the OPC UA value surface in two modes a Server may mix per attribute:

- **Mode A — live.** The Value is server-maintained and time-varying; a Subscription delivers
  changes and, where retained, `HistoryRead` exposes the timeline — the OPC UA counterpart of USD
  time samples. Rotating `xformOp`s and process-driven attributes use this mode.
- **Mode B — static.** The Value is the authored default.

Driving Mode A is a **Server-side** responsibility. An external Part 1 connector authors into a
USD sink and cannot write an in-server Variable; a Part 1 binding *declares* the mapping, and the
Server (or a server-hosted connector) applies it.

### Georeferencing

Core OpenUSD has no geodetic schema, so a georeferenced stage is expressed today through vendor
extension schemas (Cesium for Omniverse, NVIDIA's geospatial schema). Those materialize through
the ordinary vendor-extension mechanism — a georeference prim type as an ObjectType subtype, an
anchor API schema as an AddIn.

To give a client something portable, the model also defines `UsdGeoreferenceApiType` (a
stage-level origin: latitude, longitude, height, EPSG code, tangent plane) and
`UsdGlobeAnchorApiType` (a per-prim geodetic position). When the materializer recognises a Cesium
schema it **dual-authors** the portable one with the same values, so a generic client reads the
anchor from one well-known type while a vendor-aware client still reads the native schema.

A partial anchor is never published: a wrong position is worse than no position.

The opt-in RC2 consumer uses the generated `HasUsdConnection`,
`HasUsdRelationshipTarget`, and `UsdCollectionApiType` declarations. Its
portable Geo AddIns are not applied schemas. Until the source establishes
the governing CRS, height convention, and tangent-plane mapping, the RC2
consumer retains vendor attributes and applied schemas without projecting a
portable origin or globe anchor. The stock model and consumer are unchanged.

### Conversion and the round-trip contract

`UsdaReader` and `UsdaWriter` convert between `.usda` and the scene document model, and
`UsdSceneExporter` reads a materialized address space back out, so the full round trip is

```mermaid
flowchart LR
    source[".usda"] --> first["UsdStage"] --> address["Address space"] --> second["UsdStage"] --> output[".usda"]
```

The contract (§7.4) is **composed-scene lossless**: the exported stage is prim-for-prim,
attribute-for-attribute (name, `SdfValueTypeName`, resolved value and array shape),
relationship-for-relationship (ordered targets), metadata-, variant-selection-, kind- and
specifier-equivalent to the input's *composed* result, and the recorded composition arc list is
preserved.

For portable single-layer conversion, `UsdStage.UpAxis` distinguishes an
authored Y or Z from a site fallback and from uninspected authorship. The
reader accepts an `upAxisFallback` (Y by default). Materialization exposes
the resolved `UpAxis` and retains source evidence in its result. Export
from that result preserves an explicit opinion or omits a verified absent
opinion so the destination can apply its own fallback. Exporting from the
UA node alone only observes the resolved value; the writer refuses to save
it as an authored round trip without source evidence.
`UsdStage.MetersPerUnit` similarly retains explicit scale separately from
the standard 0.01 metres-per-unit fallback and from uninspected authorship.

Textual, token and asset array elements, including nested composite values, are
encoded as data in their USDA context. Quotes, delimiters and newlines in a
writable attribute cannot introduce prims or composition arcs during export.
The reader likewise keeps escaped strings and metadata literals separate from
USDA structure, while retaining explicitly authored composition.

It is deliberately **not** authoring-layer lossless: the input's per-layer opinion stack, sublayer
structure and value clips are summarised as provenance under `Composition/` and
`RootLayerIdentifier` rather than reproduced layer by layer. `UsdSceneSignature` computes the
equivalence used to check the contract.

### Discovery and Part 1 interop

`EnsureStagesFolder` returns the folder stages are organized under: Part 1's
`Server/OpenUSD/Stages` when the bindings model is also implemented — so one connector discovers
both external-stage bindings and in-server materialized stages — or a standalone
`Server/OpenUSDScene/Stages` otherwise.

A Part 1 live binding may target a Part 2 attribute Variable. Part 1 ≥ 0.3.0 carries the target
two ways, and a Server should author both so that path-resolving and NodeId-resolving connectors
agree:

```csharp
NodeId target = result.ResolveBindingTargetNodeId(
    "/Plant/Pumps/Pump_1/Pump/Impeller", "xformOp:rotateZ");
```

### Conformance units

The conformance switches in `UsdMaterializationOptions` select independent, additive
units. **Scene Structure** is the baseline; the rest are optional:
composition provenance, typed schemas, applied schemas, georeferencing, live attributes,
conversion, and Part 1 interop.

### Materialization limits

Pass `UsdMaterializationOptions` to `MaterializeUsdStage` to set the following inclusive limits:

| Option | Default | What counts |
|---|---:|---|
| `MaxHierarchyDepth` | 64 | Root prims are at depth 1; each child prim or represented variant branch adds one level. Generated UA folders and variant-set objects do not count. Valid range: 0 (no prims) to 256. |
| `MaxRetainedTimeSamples` | 100,000 | Total authored time samples across all attributes retained for the stage. Zero disallows samples. Attribute defaults do not count. |
| `MaxArrayElements` | 1,000,000 | Total authored array slots across one stage. Zero permits empty arrays. |
| `MaxValueNestingDepth` | 64 | Nested containers within one value. The outermost array, tuple, matrix, or dictionary has depth 1. Scalar leaves do not add a level. Valid range: 1 to 256. |

The array budget counts authored slots before conversion. A group inside an array contributes
its component slots, not an extra slot for the group. An empty group inside an array still
occupies one slot. Standalone fixed groups, generated UA arrays, and separate relationship and
connection path lists do not count. An array used as both a default and a sample counts in both
positions. Samples count even when `HistorizeLiveAttributes` is disabled because they are
retained for export. Metadata values count only where the materializer represents them.

When `MaterializeComposition` is enabled, the limits include every represented variant branch,
not just the selected one. When it is disabled, unmaterialized branches do not count.
An overage throws `ServiceResultException` with `BadEncodingLimitsExceeded` and a diagnostic
naming the exceeded option and configured limit. No Stage or child nodes are attached; the
materializer does not return a truncated result.

For DI hosting, configure `UsdMaterializationOptions` through the .NET options pattern and pass
the injected `IOptions<UsdMaterializationOptions>.Value` to `MaterializeUsdStage`. These limits
apply to the supplied scene document at materialization time. They do not measure bytes or
bound parser memory or upstream composition expansion.
