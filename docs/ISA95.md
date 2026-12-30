<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC UA ISA-95 (OPC-10030 / OPC-10031-4)

End-to-end developer guide for the `Opc.Ua.ISA95*` library trio: the OPC-10030 ISA-95 Common Model and the OPC-10031-4 Job Control V1 and V2 companion models.

## Contents

- [Library layout](#library-layout)
- [Models and namespaces](#models-and-namespaces)
- [Quick start — server](#quick-start--server)
- [Quick start — client](#quick-start--client)
- [Server hosting model](#server-hosting-model)
- [Common-model builder reference](#common-model-builder-reference)
- [WoT mapping (OPC 10101-6)](#wot-mapping-opc-10101-6)
- [Job Control (V1 and V2)](#job-control-v1-and-v2)
  - [Server-independent Job Control](#server-independent-job-control)
- [GeoSpatialLocationType provider seam](#geospatiallocationtype-provider-seam)
- [Client](#client)
  - [Use neutral records with a UA client](#use-neutral-records-with-a-ua-client)
- [In-memory limitations and HA guidance](#in-memory-limitations-and-ha-guidance)
- [Conformance matrix](#conformance-matrix)
- [Model sources, identifier mappings, and normative repairs](#model-sources-identifier-mappings-and-normative-repairs)
  - [Provenance](#provenance)
  - [Normative Common Model repairs](#normative-common-model-repairs)

## Library layout

| Library | Role |
|---------|------|
| `Opc.Ua.ISA95` | Model assembly: source-generated NodeId tables, DataTypes, and ObjectType client proxies for the Common Model and both Job Control versions, plus server-independent Job Control records, conversions, and rules. |
| `Opc.Ua.ISA95.Server` | Server: `Isa95NodeManager` (one multi-namespace `FluentNodeManagerBase`), the typed common-model builder, Job Control provider abstractions plus an in-memory implementation, the `GeoSpatialLocationType` provider seam, and `AddIsa95Server` hosting integration. |
| `Opc.Ua.ISA95.Client` | Client: `Isa95Client` discovery entry point, direct V1/V2 Job Control clients, typed V2 status-event streaming, and `AddIsa95Client` hosting integration. |

The running example is [`samples/ISA95/MinimalIsa95Server`](../samples/ISA95/MinimalIsa95Server), a minimal server hosting all three namespaces with a seeded demo job order.

## Models and namespaces

| Model | Spec | ModelUri | Version | Publication date | C# namespace |
|-------|------|----------|---------|-------------------|---------------|
| Common Model | OPC-10030 | `http://www.OPCFoundation.org/UA/2013/01/ISA95` | 1.00 | 2013-11-06 | `Opc.Ua.ISA95` |
| Job Control V1 | OPC-10031-4 | `http://opcfoundation.org/UA/ISA95-JOBCONTROL` | 1.0.0 | 2021-03-31 | `Opc.Ua.ISA95.JobControl.V1` |
| Job Control V2 | OPC-10031-4 | `http://opcfoundation.org/UA/ISA95-JOBCONTROL_V2/` | 2.0.0 | 2024-01-31 | `Opc.Ua.ISA95.JobControl.V2` |

## Quick start — server

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Opc.Ua.ISA95;
using Opc.Ua.ISA95.Server.Builders;
using Opc.Ua.ISA95.Server.Providers;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddOpcUa()
    .AddServer(options =>
    {
        options.ApplicationName = "MyIsa95Server";
        options.ApplicationUri = "urn:localhost:OPCFoundation:MyIsa95Server";
        options.EndpointUrls.Add("opc.tcp://localhost:62545/MyIsa95Server");
    })
    .AddIsa95Server()
    .ConfigureModel(async (model, ct) =>
    {
        EquipmentClassState reactorClass =
            await model.CreateEquipmentClassAsync(model.Root, "ReactorClass", ct)
                .ConfigureAwait(false);
        EquipmentState reactor =
            await model.CreateEquipmentAsync(model.Root, "Reactor-1", ct)
                .ConfigureAwait(false);
        model.DefinedByEquipmentClass(reactor, reactorClass);
    });

await builder.Build().RunAsync();
```

`AddIsa95Server` registers the default in-memory Job Control provider (V1 and V2) only when no Job Control provider facet is already registered, plus the `Isa95NodeManagerFactory` and `Isa95ServerOptions`.

`ConfigureModel` runs after the ISA-95 root folder is created but before the server accepts connections; it is the extension point for populating OPC-10030 common-model instances.

See [`samples/ISA95/MinimalIsa95Server/Program.cs`](../samples/ISA95/MinimalIsa95Server/Program.cs) for a complete example that also creates Personnel, PhysicalAsset, Material (class/definition/lot/sublot), and a provider-backed `GeoSpatialLocationType`.

## Quick start — client

```csharp
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua.ISA95.Client;

IIsa95ClientFactory isa95ClientFactory = serviceProvider
    .GetRequiredService<IIsa95ClientFactory>();
Isa95Client client = await isa95ClientFactory.ConnectAsync(ct);

Isa95JobControlDiscovery discovery =
    await client.DiscoverJobControlAsync(ct).ConfigureAwait(false);
Isa95JobControlEndpoint v2 = discovery.V2Endpoints[0];

Isa95JobControlV2Client jobControl = client.CreateJobControlV2Client(
    v2.NodeId,
    discovery.V2Endpoints[1].NodeId,
    discovery.V2Endpoints[2].NodeId);

ulong status = await jobControl.StoreAndStartAsync(
    new Opc.Ua.ISA95.JobControl.V2.ISA95JobOrderDataType
    {
        JobOrderID = "Job-1",
        Priority = 1
    },
    ct: ct).ConfigureAwait(false);
```

`IIsa95ClientFactory` is registered by `AddIsa95Client`; resolve it through constructor injection, call `ConnectAsync` to lazily acquire the registered `ManagedSession`, or call `Create` with an existing connected `ISession`.

## Server hosting model

`services.AddOpcUa().AddServer(...).AddIsa95Server(...).ConfigureModel(...)` is the full registration surface:

- `AddIsa95Server(configure, configureJobControl)` registers `Isa95ServerOptions`, the default `InMemoryIsa95JobControlProvider` (unless overridden — see below), and adds `Isa95NodeManagerFactory` to the server's node-manager pipeline. It returns `IIsa95ServerBuilder`.
- `IIsa95ServerBuilder.ConfigureModel(Func<IIsa95ModelBuilder, CancellationToken, ValueTask>)` registers a callback invoked once, after the ISA-95 root folder and Job Control endpoints exist, with a typed `IIsa95ModelBuilder` scoped to that node manager.
- `Isa95NodeManager` (`Opc.Ua.ISA95.Server.Isa95NodeManager`) is a single `FluentNodeManagerBase` that owns all three namespaces at once (Common Model, Job Control V1, Job Control V2) — there is one node manager instance, not one per namespace.
- The `GeoSpatialLocationType` variable exposed by the common model is provider-backed by the stack's shared `IGeoLocationProvider` seam, so one provider implementation serves both this model and OPC 10000-211 (GPOS); `Isa95GeoSpatialLocationBinder.Bind` wires an instance's async read hook and background update loop to a provider without ever blocking the stack on synchronous I/O.

**Custom providers.** Register a cohesive custom Job Control provider set **before** calling `AddIsa95Server`. If any Job Control facet is already registered, `AddIsa95Server` does not backfill the other facets from the in-memory provider, preventing unrelated stores from being combined; adding a partial custom provider after the default registration is rejected when the provider aggregate resolves. A complete distributed provider commonly implements `IIsa95JobOrderReceiverV1/V2`, `IIsa95JobResponseProviderV1/V2`, `IIsa95JobResponseReceiverV1/V2`, `IIsa95JobStatusSourceV2`, `IIsa95JobExecutionController`, `IIsa95JobOrderCatalog`, and `IIsa95JobOrderCatalogChangeSource`. The geospatial location seam is independent of Job Control: supply any `IGeoLocationProvider` to `CreateGeoSpatialLocationAsync` or `BindGeoSpatialLocation`.

## Common-model builder reference

`IIsa95ModelBuilder` (implemented by `Isa95ModelBuilder`) exposes typed `Create*Async` factory methods for every OPC-10030 primary object and class type, concrete property factories, and relationship helpers constrained to the normative source and target node classes:

- Creation: `CreatePersonnelClassAsync`, `CreatePersonAsync`, `CreateEquipmentClassAsync`, `CreateEquipmentAsync`, `CreatePhysicalAssetClassAsync`, `CreatePhysicalAssetAsync`, `CreateMaterialClassAsync`, `CreateMaterialDefinitionAsync`, `CreateMaterialLotAsync`, `CreateMaterialSublotAsync`, `CreateEquipmentCapabilityTestSpecificationAsync`, `CreatePhysicalAssetCapabilityTestSpecificationAsync`, `CreateQualificationTestSpecificationAsync`, `CreateMaterialTestSpecificationAsync`, `CreateTestResultAsync`, `AddClassPropertyAsync`, `AddPropertyAsync`.
- Classification/aggregation references: `DefinedByPersonnelClass`, `DefinedByEquipmentClass`, `DefinedByPhysicalAssetClass`, `DefinedByMaterialClass`, `DefinedByMaterialDefinition`, `MadeUpOfEquipment`, `MadeUpOfPhysicalAsset`, `MadeUpOfMaterialSublot`, `AssembledFromClass`, `AssembledFromDefinition`, `AssembledFromLot`, `AssembledFromSublot`.
- Testing references: `TestedByEquipmentTest`, `TestedByPhysicalAssetTest`, `TestedByQualificationTest`, `TestedByMaterialTest`, `HasTestResult`, `ResultsForSpecification`.
- Other: `LocatedIn` (a Variable/VariableType instance to `GeoSpatialLocationType`), bidirectional Equipment/PhysicalAsset `ImplementedBy` overloads, `Relate` (escape hatch for any `NodeId` reference type), `BindGeoSpatialLocation` (wraps `Isa95GeoSpatialLocationBinder.Bind`), `RegisterAsync`/`RemoveAsync` (address-space add/remove through the owning node manager).

`AddClassPropertyAsync` and the owner-specific `AddPropertyAsync` overloads always instantiate the concrete OPC-10030 property type for the supplied owner; the abstract `ISA95ClassPropertyType` and `ISA95PropertyType` are never instantiated. Material sublots use the standard `MaterialLotPropertyType`, as defined by the published model.

`model.Root` is the ISA-95 root `FolderState` created by the node manager (organized under the standard `ObjectsFolder`); every `Create*Async` call defaults to parenting under a supplied parent node, typically `model.Root` or a previously created instance.

## WoT mapping (OPC 10101-6)

`Isa95WotMappingProvider` converts a selected set of WoT documents to a detached OPC 10030
subtree. `Inspect` distinguishes annotations, unknown scope, known but unsupported requests,
templates, projection plans and instances. Pass `authoring: true` to validate a revision 1.1 declaration, including
its location. A profile, subject annotation or referenced TM cannot activate the mapping for a TD.
Only the root processing declaration with the string `"1.1"` does that.
Resolve a projection with `WotProjectionResolver` first. Only a resolved TD with its own
request contributes instances. The TD `id` identifies the Thing; `isa95:subject` identifies
the equipment or physical asset. Omit the latter for a single object or use the same IRI.
For a separate device, supply a distinct subject IRI.
For sources with independent contexts, use equivalent local term definitions on the plan.
The resolver isolates imported properties with a JSON-LD context reset. Such a reset cannot
discard the protected `isa95` prefix of the published context; the mapper rejects that view.

Use the existing system context and a registered instance namespace URI. Include referenced TMs
with their retrieval locations; relative `type` links resolve against the TD location, never
against an equipment identifier. Supply an `IWotNodeResolver` for additional loaded plant types.
No network access is required.

```csharp
using Opc.Ua;
using Opc.Ua.ISA95.Server.Wot;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;

using WotDocument line = WotDocument.Parse(lineUtf8);
using WotDocument position = WotDocument.Parse(positionUtf8);
var provider = new Isa95WotMappingProvider();
Isa95WotMapping result = await provider.MapAsync(
    context, instanceNamespaceUri,
    [new Isa95WotSource(position, positionLocation), new Isa95WotSource(line)], cancellationToken);
if (result.TryGetObject("urn:plant:p07", out BaseObjectState? node))
{
    Console.WriteLine(node.NodeId);
}
```

For a server, register `services.AddIsa95WotMapping()` to resolve `IIsa95WotMappingProvider`
directly, or use `.AddIsa95Server(...).WithWotMapping(instanceNamespaceUri, sources)` for one
initial document set. The latter captures the sources and adds the `ISA95WoT` browse folder
in one registration after all requests succeed. A `FormatException` reports a mapping conflict;
a `NotSupportedException` identifies an unsupported request. Nothing is registered if conversion fails.

The converter resolves identities before links. `References` contains forward model facts, not
default folder links. `Associations` records verified device/role pairs. `ReplaceAsync` recomputes
a proposal for one source location while retaining other contributions; it does not edit a running
server. `Reemit()` replays the original documents, including their contexts, forms and extension
members. Dispose each returned document. `HasSameModel` compares reconstructed mapped facts, not
the serialized bytes. Replay is not export of arbitrary server edits or NodeSet2 residue.
For actual model facts, `ExportModelAsync("plant")` exports the generated subtree through the
verified Part 2 document-set converter. Check `Success` and `Diagnostics`, then dispose the
returned `WotDocumentSet`. This route keeps role and device nodes separate.

Pair `isa95:assignedSince` with `isa95:implementedBy`. Include a UTC offset. The mapper
compares all fractional digits and rejects an earlier start when replacing the asset.
To compare with a plant snapshot, register `Isa95CurrentAssignmentStart` in DI or pass it
as `currentAssignmentStart` to the provider. Look up the exact equipment and asset IRIs;
return the current start as an offset-qualified string or `null` for no entry.
`result.TryGetAssignedAsset(equipmentIri, reading, out string? assetIri)` checks the forward
link and, for a dated assignment, requires a source timestamp at or after its start.
It does not use the server timestamp or infer a previous asset. No history is created.

The shipped Common NodeSet constrains which requests can succeed:

- `isa95:Other` requires a nonempty `isa95:otherValue` on individual equipment. This
  model has no hierarchy scope or `ToEquipmentScope`, so the request is unsupported.
- `EquipmentLevel` (`i=5039` and `i=5047`) is a `PropertyType`, not the DataVariable required
  by `HasISA95Attribute` through `HasComponent`. Omit level assertions and level selectors for
  placement with this model. The converter never substitutes zero or drops an asserted level.
- `PhysicalAssetPropertyType` (`i=5065`) derives from `ISA95ClassPropertyType`, not the
  `ISA95PropertyType` required by `HasISA95Property`. Both live asset properties and membership
  requiring such an occurrence fail. An asset assignment alone does not create assignment history.
- Scalar class constants use the WoT payload binding and generated class and equipment property
  factories. A marked live equipment property requires a readable source outside this document-only
  converter. A read form or a coincidentally equal value does not establish a source.

## Job Control (V1 and V2)

Applications that exchange jobs without an OPC UA server and authors of durable providers can reuse the
[server-independent Job Control model and rules](#server-independent-job-control).

The default `InMemoryIsa95JobControlProvider` implements every V1 and V2 provider interface over a **single shared, version-neutral store** keyed by job-order ID (`Isa95JobCanonicalState`), so a job order created through one Job Control version is visible and controllable through the other.

| Canonical state | V2 term | V1 term |
|---|---|---|
| `NotAllowedToStart` | NotAllowedToStart | Waiting |
| `AllowedToStart` | AllowedToStart | Ready |
| `Running` | Running | Running |
| `Held` | Interrupted / Held | Held |
| `Suspended` | Interrupted / Suspended | Suspended |
| `Completed` (terminal) | Ended / Completed | Completed |
| `Aborted` (terminal) | Aborted | Aborted |
| `Closed` (terminal) | Ended / Closed | Closed |
| `Loaded` (V1 response state) | NotAllowedToStart / Loaded | Loaded |
| `Error` (V1 response state) | Aborted projection | Error |

The neutral store preserves every standard V1/V2 job-order and job-response field, including work masters, personnel/equipment/physical-asset/material requirements and actuals, nested parameters/properties, engineering units, and V2 optional-field `EncodingMask` bits. Same-version round trips are lossless; cross-version views project only the fields representable by the target specification.

V1 behavior remains distinct where the specifications differ: `RequestJobResponse` requires exactly one selector (job-order ID or state), V1 `Stop` removes the stored order, and V1-only `Loaded`/`Error` response states round-trip without being collapsed.

V2 preparation, interrupted, and ended substates use the standard two-entry state path: a top-level entry
with an empty browse path, followed by the substate's standard number under `HasSubStateMachine`. No private
composite state numbers are emitted.

**V2 job-order operations** (`Isa95JobOrderOperationV2`, applied through `IIsa95JobOrderReceiverV2.ReceiveJobOrderAsync`):

| Operation | Effect |
|---|---|
| `Store` | Creates a new order → `NotAllowedToStart`. |
| `StoreAndStart` | Creates a new order → `AllowedToStart`. |
| `Start` | `NotAllowedToStart` → `AllowedToStart`. |
| `Update` | Updates a stored, not-yet-started order in place. |
| `Stop` | `Running`/`Held`/`Suspended` → `Completed` (ends it). |
| `Pause` | `Running` → `Suspended` (interrupts it). |
| `Resume` | `Held`/`Suspended` → `Running`. |
| `Abort` | Any non-terminal state → `Aborted`. |
| `RevokeStart` | `AllowedToStart` → `NotAllowedToStart`. |
| `Cancel` | Removes a `NotAllowedToStart`/`AllowedToStart` order from the store. |
| `Clear` | Removes a terminal (`Completed`/`Aborted`/`Closed`) order from the store. |

**Execution-system transitions.** V2 `Store` and `StoreAndStart` both begin in Waiting. `Start` and
`RevokeStart` change permission without resetting readiness. Use `IIsa95JobExecutionController.TransitionAsync`
to signal `MarkReady` when prerequisites are met, `Load` or `Unload` for program or configuration changes,
and `MarkNotReady` if prerequisites are no longer met. `BeginExecution` requires permission to start and
either Ready or Loaded. The execution system can also signal `Hold`, `Complete`, and `Close`.
V1-created orders retain the legacy execution workflow.

**Status events.** The in-memory provider publishes a status notification on creation and on transitions with a status-event effect. Close and Prepare-only changes update the catalog without sending a status event. Subscribe to the catalog for all order mutations. The node manager reports a concrete subtype of the abstract `ISA95JobOrderStatusEventType`. Each notification carries the current event state in `JobResponse.JobState` and the latest non-empty V2 `Comment`.

**Catalog changes.** A successful V2 `Update` is a standard self-transition and emits the required status event with the modified order; it also emits an `Updated` catalog change so `JobOrderList` projections refresh. Cancel/Clear/V1-Stop removals emit a `Removed` catalog change without fabricating a life-cycle transition. The node manager consumes `IIsa95JobOrderCatalogChangeSource` so V1/V2 lists stay current even when a shared provider is changed outside the local method handler.

**Return status.** Every Job Control V1/V2 method returns a `UInt64 ReturnStatus` bitmap as defined by Annex B.2 of the two companion specifications; `Isa95JobReturnStatus` names the bits used by this implementation (`Success` = bit 0, `UnknownJobOrderId` = bit 1, `InvalidCommand` = bit 2 (V1), `InvalidStatus` = bit 3, `UnableToAccept` = bit 4, `InvalidRequest` = bit 32) and more than one bit can be set at once.

**Business failures are `Uncertain`, not `Bad`.** When an operation cannot be applied for a business reason (unknown job order, invalid state transition, and similar), the in-memory provider returns `ServiceResult(StatusCodes.Uncertain, ...)` together with the relevant `ReturnStatus` bits, rather than a `Bad_*` status code; the OPC UA `ReturnStatus` output argument is the authoritative outcome channel, and `Uncertain` signals "the call was serviced but the requested business operation did not succeed" as opposed to a protocol-level failure.

**Bounding.** `Isa95JobControlProviderOptions` bounds the in-memory engine: `MaxJobOrders` (default 1024) and `MaxJobResponses` (default 1024) cap concurrent storage and reject new entries beyond the bound; `ResponseRetention` (default `TimeSpan.Zero`, meaning disabled) purges responses older than the configured age using the injected `TimeProvider` before each new response is received or a query is served.

### Server-independent Job Control

Reference `OPCFoundation.NetStandard.Opc.Ua.ISA95` and import `Opc.Ua.ISA95.JobControl`. The neutral
records, conversions, and rules work without a UA client, server, or session.

#### Evaluate a command before storing it

```csharp
using Opc.Ua.ISA95.JobControl;

var order = new Isa95JobOrder { Id = "batch-42" };
Isa95JobDecision decision = Isa95JobControlRules.Evaluate(
    current: null,
    Isa95JobOperation.StoreAndStart,
    Isa95JobControlVersion.V2);

if (decision.ReturnStatus == Isa95JobReturnStatusBits.Success)
{
    // On Create, persist the order and decision.State atomically.
    // Publish a status event after commit only if decision.PublishStatusEvent is true.
}
```

Pass `null` only if no order exists. A durable provider must evaluate and apply each decision in the same
transaction (or use optimistic concurrency and retry from the latest state). Capacity, scheduling, response
retention, and message delivery remain with the caller. `ValidateV1ResponseSelector` checks the V1 requirement
to select by order ID or by state, but not both.

#### Convert orders and responses

Use the `FromV1Order`/`ToV1Order` and `FromV2Order`/`ToV2Order` pairs on `Isa95JobControlConversions` and the
corresponding pairs for responses. Supply the OPC UA namespace index of
`http://opcfoundation.org/UA/ISA95-JOBCONTROL_V2/` when converting V2 responses or emitting state arrays; the
index comes from the message context or session, not from the NodeSet. On an unchanged V2 response, the converter
preserves the received state array, including a missing Prepare substate. For a changed state, it emits the
applicable standard substate. V2 field presence is retained when a record is copied with `with`, even when the
field's value is the default.

The neutral records retain wire metadata in memory, not as a persistence format. If a durable relay must
replay received wire details after a restart, store the received V2 structure and its namespace context
alongside the canonical data.

The SDK maps V1 Waiting/Ready by start permission; the specification does not define this mapping.
The [state table](#job-control-v1-and-v2) shows the cross-version projections for V1 Loaded and Error.

## GeoSpatialLocationType provider seam

OPC-10030's `GeoSpatialLocationType` models a location as **text**, not as coordinates: the type is `DataType=String` with `ValueRank=0 (OneOrMoreDimensions)`, so its value is an array of literals such as Well-Known-Text geometries or postal addresses.

The variable is backed by the stack's shared [`IGeoLocationProvider`](Positioning.md#server-authoring) seam, which lives in `Opc.Ua.Server` (namespace `Opc.Ua`) so it is available to every companion model that publishes location. `Isa95GeoSpatialLocationBinder.Bind` wires an instance's async read hook and background update loop to a provider without ever blocking the stack on synchronous I/O; the loop is only started when the provider reports `SupportsPush`.

**One provider serves both models.** Because the seam is shared, a single provider implementation drives ISA-95 `GeoSpatialLocationType` variables *and* OPC 10000-211 (GPOS) `GlobalLocation` variables. The projection is directional: a structured `GeoPosition` is rendered into text by an `IGeoLocationTextFormatter` (defaulting to `WktGeoLocationTextFormatter`, which emits `POINT Z (lon lat height)` and prefixes `SRID=<epsg>;` when the sample declares one), while a source that only knows a textual location publishes `Labels` and no coordinates. Such a text-only sample remains first class here, and is simply rejected by GPOS, which requires coordinates.

```csharp
using var provider = new InMemoryGeoLocationProvider();
provider.Update("plant", new GeoPosition(47.3769, 8.5417, EpsgCode: 4326));

Isa95GeoSpatialLocationBinding location =
    await model.CreateGeoSpatialLocationAsync(
        model.Root,
        "PlantLocation",
        provider,
        "plant",
        cancellationToken: ct);
// The Variable publishes ["SRID=4326;POINT (8.5417 47.3769)"].
```

Pass a custom `IGeoLocationTextFormatter` to `CreateGeoSpatialLocationAsync` or `BindGeoSpatialLocation` to publish a different geometry encoding or a site-specific literal.

## Client

`Isa95Client` (constructed directly from an `ISession`/`ManagedSession` plus `ITelemetryContext`, or resolved through `AddIsa95Client`) is the discovery entry point:

- `DiscoverCommonObjectsAsync(rootNodeId, recursive, ct)` walks the address space below a root using `Session.ManagedBrowseAsync`, which transparently follows `BrowseNext` continuation points, and returns every OPC-10030 primary object or vendor-defined subtype it finds (`Isa95CommonObjectKind`: PersonnelClass, Person, EquipmentClass, Equipment, PhysicalAssetClass, PhysicalAsset, MaterialClass, MaterialDefinition, MaterialLot, MaterialSublot).
- `DiscoverJobControlAsync(rootNodeId, ct)` (and the `ObjectsFolder`-rooted overload) recognizes the standard V1/V2 endpoint ObjectTypes and vendor-defined subtypes, returning every match in `Isa95JobControlDiscovery.V1Endpoints`/`V2Endpoints` so callers can explicitly handle a missing or ambiguous facet instead of an implicit "first match wins" choice.
- `CreatePersonClient`/`CreateEquipmentClient`/`CreatePhysicalAssetClient`/`CreateMaterialLotClient` return generated `*TypeClient` proxies for direct property access.
- `CreateJobControlV1Client`/`CreateJobControlV2Client` return the direct Job Control clients described below.

`Isa95JobControlV1Client` and `Isa95JobControlV2Client` wrap the three generated endpoint-object proxies (Job Order Receiver, Job Response Provider, Job Response Receiver) behind flat, per-operation async methods (`StoreAsync`, `StoreAndStartAsync`, `StartAsync`, `UpdateAsync`, `StopAsync`, `PauseAsync`, `ResumeAsync`, `AbortAsync`, `RevokeStartAsync`, `CancelAsync`, `ClearAsync` for V2; `ReceiveJobOrderAsync` with an explicit command for V1) plus response query/receive methods. Their public constructors idempotently register all Common/V1/V2 encodeables with the supplied session, so direct standalone use is wire-safe; each still exposes the underlying generated proxy for advanced scenarios.

**Typed V2 status-event streaming.** `Isa95JobControlV2Client.SubscribeJobOrderStatusEventsAsync(streaming, notifierId, registry, options, ct)` builds the generated `ISA95JobOrderStatusEventTypeRecord` event filter, registers the V2 event-record decoders, and decodes each `EventNotification` from an `IStreamingSubscription` (typically `session.DefaultStreaming`) into a strongly-typed record — no manual `EventFieldList` unpacking required:

```csharp
IStreamingSubscription streaming = session.DefaultStreaming;
await foreach (ISA95JobOrderStatusEventTypeRecord record in
    jobControl.SubscribeJobOrderStatusEventsAsync(streaming, jobControl.JobResponseProviderId, ct: ct))
{
    // record.JobOrderID, record.State, ...
}
```

`AddIsa95Client` (on `IOpcUaBuilder` or `IOpcUaClientBuilder`) registers `ITelemetryContext` and the injectable `IIsa95ClientFactory`. `Create` wraps an existing session; when `Isa95ClientOptions.LazyConnect` is true (the default), `ConnectAsync` lazily acquires the `ManagedSession` registered by `AddClient` on first use and caches the resulting client.

### Use neutral records with a UA client

The V1 and V2 clients can convert orders and responses while retaining their version-specific methods
and return-status bits. For example, with an `Isa95JobControlV2Client`:

```csharp
using Opc.Ua.ISA95.JobControl;

ulong status = await client.ReceiveNeutralJobOrderAsync(
    Isa95JobOperation.Store,
    new Isa95JobOrder { Id = "batch-42" },
    ct: cancellationToken);

if ((status & Isa95JobReturnStatusBits.Success) != 0)
{
    var (response, responseStatus) =
        await client.RequestNeutralJobResponseByIdAsync("batch-42", cancellationToken);
}
```

V1 uses `ReceiveNeutralJobOrderAsync` with the V1 command enum and `RequestNeutralJobResponseAsync` with the
existing V1 selectors. Both clients support `ReceiveNeutralJobResponseAsync`.

## In-memory limitations and HA guidance

`InMemoryIsa95JobControlProvider` is a single-process, non-durable engine: all job orders, responses, and subscriptions live in process memory guarded by a `System.Threading.Lock`, and are lost on process restart or crash. It is appropriate for development, demos, and single-instance deployments, not for production high-availability topologies.

For a highly-available or horizontally distributed server, implement the provider interfaces (`IIsa95JobOrderReceiverV1/V2`, `IIsa95JobResponseProviderV1/V2`, `IIsa95JobResponseReceiverV1/V2`, `IIsa95JobStatusSourceV2`, `IIsa95JobExecutionController`, `IIsa95JobOrderCatalog`, `IIsa95JobOrderCatalogChangeSource`) against one shared, durable backing store (for example a database or distributed cache reachable by every server instance) and register that cohesive set before calling `AddIsa95Server`. This mirrors the provider-model guidance in [Historical Access](HistoricalAccess.md) and the general redundancy guidance in [High Availability and OPC UA Redundancy](HighAvailability.md): state that must survive failover belongs behind a shared provider, not in server-local memory.

`IIsa95JobStatusSourceV2.SubscribeAsync` and `IIsa95JobOrderCatalogChangeSource.SubscribeCatalogChangesAsync` provide independent post-subscription streams. A durable provider must publish one catalog change per committed mutation and one status notification only when the rules indicate an event, or document its replay and checkpoint semantics.

## Conformance matrix

Status key: ✅ Implemented and tested · 📄 Static NodeSet structure only (no runtime provider/server/client behavior exercises it yet) · 🔲 Optional per the published modelling rule.

This matrix distinguishes **static NodeSet structure** (what the NodeSet2 XML declares, validated by asset-level tests against the embedded XML/CSV) from **runtime-tested facets** (behavior exercised through the server, provider, or client at runtime).

| Area | Static structure | Runtime | Source | Tests |
|---|---|---|---|---|
| Common Model primary types and concrete property types (Person/Equipment/PhysicalAsset/Material class+instance hierarchy) | ✅ | ✅ | [`Isa95ModelBuilder`](../src/Opc.Ua.ISA95.Server/Builders/Isa95ModelBuilder.cs) | `ModelAssetTests`; `Isa95ModelBuilderTests`; `Isa95EndToEndTests` |
| `DefinedByMaterialClass` / `AssembledFromSublot` repairs | ✅ | ✅ | [`Opc.ISA95.NodeSet2.xml`](../src/Opc.Ua.ISA95/Design/Common/Opc.ISA95.NodeSet2.xml) | `ModelAssetTests.CommonModelContainsNormativeMaterialReferenceRepairs` |
| `GeoSpatialLocationType` (String, ValueRank OneOrMoreDimensions), backed by the shared `IGeoLocationProvider` | ✅ | ✅ | [`Isa95GeoSpatialLocationBinder`](../src/Opc.Ua.ISA95.Server/Builders/Isa95GeoSpatialLocationBinder.cs) | `Isa95GeoSpatialLocationTests`; `Isa95EndToEndTests` |
| GPOS/RSL (Part 210/211) coordinate model, shared with ISA-95 through `IGeoLocationProvider` | ✅ | ✅ | [`IGeoLocationProvider`](../src/Opc.Ua.Server/Location/IGeoLocationProvider.cs); [`Positioning`](Positioning.md) | `SharedGeoLocationProviderTests`; `InMemoryGeoLocationProviderTests` |
| Job Control V1 `ReceiveJobOrder`/`RequestJobResponse`/`ReceiveJobResponse` (all mandatory, modelling rule `i=78`) | ✅ | ✅ | [`InMemoryIsa95JobControlProvider`](../src/Opc.Ua.ISA95.Server/Providers/InMemoryIsa95JobControlProvider.cs) | `ModelAssetTests.JobControlV1MethodsAreMandatory`; `InMemoryIsa95JobControlProviderV1Tests` |
| Job Control V2 Job Order Receiver operations (Store/StoreAndStart/Start/Update/Stop/Pause/Resume/Abort/RevokeStart/Cancel/Clear — 🔲 optional, modelling rule `i=80`) | ✅ | ✅ | same | `ModelAssetTests.JobControlV2MethodRulesMatchPublishedModel`; `InMemoryIsa95JobControlProviderV2Tests` |
| Job Control V2 response methods (`RequestJobResponseByJobOrderID`, `RequestJobResponseByJobOrderState`, `ReceiveJobResponse` — mandatory, modelling rule `i=78`) | ✅ | ✅ | same | same |
| Job Control V2 state-machine causes and standard state paths (`HasCause`, `HasSubStateMachine`, scoped sub-state numbers) | ✅ | ✅ | same | `ModelAssetTests.JobControlV2StateMachineHasPublishedCauses`; `Isa95V2StateMachineTests` |
| Job Control V1/V2 lossless fields, V1 selectors/Stop/Loaded/Error, and V2 comments | ✅ | ✅ | [`Isa95JobControlConversions`](../src/Opc.Ua.ISA95/JobControl/Isa95JobControlConversions.cs) | `Isa95JobControlConversionsTests`; `InMemoryIsa95JobControlProviderV1Tests`; `InMemoryIsa95JobControlProviderV2Tests` |
| Job Control V2 abstract status-event shape, concrete server subtype, and live delivery | ✅ | ✅ | [`Isa95NodeManager`](../src/Opc.Ua.ISA95.Server/Isa95NodeManager.cs) | `ModelAssetTests.JobControlV2StatusEventHasRequiredShape`; `Isa95JobControlClientTests`; `Isa95EndToEndTests` |
| Catalog mutation projection (`Updated`/`Removed`) | — | ✅ | [`IIsa95JobOrderCatalogChangeSource`](../src/Opc.Ua.ISA95.Server/Providers/IIsa95JobOrderCatalogChangeSource.cs) | `InMemoryIsa95JobControlProviderV2Tests`; `Isa95EndToEndTests` |
| `ReturnStatus` Annex B bitmap / `Uncertain` business-failure result | — | ✅ | [`Isa95JobReturnStatus`](../src/Opc.Ua.ISA95.Server/Providers/Isa95JobReturnStatus.cs) | `InMemoryIsa95JobControlProviderV1Tests`; `InMemoryIsa95JobControlProviderV2Tests` |
| Subtype-aware client discovery (common objects + Job Control endpoints), continuation-safe via `ManagedBrowseAsync` | — | ✅ | [`Isa95Client`](../src/Opc.Ua.ISA95.Client/Isa95Client.cs) | `Isa95JobControlClientTests`; `Isa95EndToEndTests` |
| Typed V2 status-event client streaming | — | ✅ | [`Isa95JobControlV2Client`](../src/Opc.Ua.ISA95.Client/Isa95JobControlV2Client.cs) | `Isa95JobControlClientTests`; `Isa95EndToEndTests` |
| Cohesive server/client DI wiring (`AddIsa95Server`, `AddIsa95Client`) | — | ✅ | [`OpcUaIsa95ServerBuilderExtensions`](../src/Opc.Ua.ISA95.Server/Hosting/OpcUaIsa95ServerBuilderExtensions.cs), [`OpcUaIsa95ClientBuilderExtensions`](../src/Opc.Ua.ISA95.Client/Hosting/OpcUaIsa95ClientBuilderExtensions.cs) | `Isa95ServerBuilderTests`; `Isa95JobControlProviderOptionsTests` |
| Persistent NativeAOT roots | — | ✅ | [`Isa95AotTests`](../tests/Opc.Ua.Aot.Tests/Isa95AotTests.cs) | NativeAOT publish + source-generated test execution |
| Durable/HA Job Control provider | ❌ not shipped (in-memory only; see [In-memory limitations and HA guidance](#in-memory-limitations-and-ha-guidance)) | — | — | — |

## Model sources, identifier mappings, and normative repairs

All three NodeSet2 XML documents live under [`src/Opc.Ua.ISA95/Design`](../src/Opc.Ua.ISA95/Design) and are compiled by the repository's model source generator (`Opc.Ua.SourceGeneration`, `ModelSourceGeneratorVersion=v105`).

Each NodeSet2 XML file has a hand-maintained identifier mapping CSV (`*.NodeIds.csv`) that pins every symbolic name to its numeric NodeId and NodeClass. The V1 and V2 folders also contain an unmodified `*.Upstream.NodeIds.csv` copy of the identifiers published by the OPC Foundation so the generated mapping can be compared directly with its source. The Common Model has no separate upstream mapping because its local mapping includes the two normative repairs described below.

`Tests/Opc.Ua.ISA95.Tests/ModelAssetTests.cs` verifies that every mapping row resolves to the matching NodeId and NodeClass, every numeric NodeSet node is represented, model identity and node counts remain stable, mandatory and optional method rules match the specifications, and the V2 status-event and state-machine references retain their published shape.

### Provenance

The model assets were derived from these upstream source revisions:

| Asset | Upstream source commit |
|---|---|
| Common Model (`Design/Common`) | `2a11da3dee11e623ce552f956ece0a571cc6e571` |
| Job Control V1 (`Design/JobControl/V1`) | `90d4ebe362b8cba3d745c7760fda187c35b4f9f4` |
| Job Control V2 (`Design/JobControl/V2`) | `e0b5d80cfff698f0276393e28df138a7fbc4b541` |

`ModelAssetTests.CanonicalNodeSetHasExpectedIdentity` pins each NodeSet2's `ModelUri`, `Version`, publication date, and total node count (Common: 390, Job Control V1: 91, Job Control V2: 258), preventing accidental upstream drift or unreviewed local edits.

### Normative Common Model repairs

The published OPC-10030 v1.00 NodeSet2 XML has two gaps against the specification text. Both are corrected transparently in [`src/Opc.Ua.ISA95/Design/Common/Opc.ISA95.NodeSet2.xml`](../src/Opc.Ua.ISA95/Design/Common/Opc.ISA95.NodeSet2.xml) with an inline XML comment at each repair site.

**`DefinedByMaterialClass` (assigned `ns=1;i=5300`).** OPC-10030 §9.6.2 and Table 76 require this ReferenceType so that `MaterialDefinitionType` can declare its `<MaterialClass>` reference, but the published NodeSet omits the declaration and leaves that reference orphaned. NodeId 5300 is the unused identifier immediately preceding the published `DefinedByMaterialDefinition` (5301), so it does not collide with any published identifier.

**`AssembledFromSublot` (assigned `ns=1;i=5333`).** OPC-10030 §9.6.8 and Table 77 require this ReferenceType so that `MaterialLotType` can declare its `<AssemblySublot>` reference, but the published NodeSet omits it in the same way. Identifier 5333 follows the published model's highest assigned identifier and is collision-free.

The repairs restore each ReferenceType declaration with the correct `HasSubtype` supertype, `InverseName`, and specification link, and wire the previously orphaned forward/inverse references on `MaterialDefinitionType` (`ns=1;i=5219`) and `MaterialLotType` (`ns=1;i=5232`, `ns=1;i=5259`). `ModelAssetTests.CommonModelContainsNormativeMaterialReferenceRepairs` verifies the repaired source and target NodeIds.
