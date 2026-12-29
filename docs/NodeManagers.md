<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Node Managers

A node manager exposes part of a server's address space: variables, methods,
events, and their behavior. Start with the [overview](#overview) and
[first model](#start-with-a-model), then use the architecture and lifecycle
sections when you need custom or dynamically loaded models. If you have not run
a server yet, start with [Getting started](GettingStarted.md).

## Table of contents

- [Overview](#overview)
- [Start with a model](#start-with-a-model)
  - [Single-file `Program.cs` — what it looks like](#single-file-programcs--what-it-looks-like)
- [Built-in node managers](#built-in-node-managers)
  - [Master node manager](#master-node-manager)
    - [Service dispatch: route once](#service-dispatch-route-once)
    - [Implementer contract](#implementer-contract)
  - [Server node manager](#server-node-manager)
  - [Services hosted by the server node manager](#services-hosted-by-the-server-node-manager)
  - [Managers supplied by server features](#managers-supplied-by-server-features)
  - [Runtime lifecycle provider](#runtime-lifecycle-provider)
    - [Why the lifecycle provider exists](#why-the-lifecycle-provider-exists)
- [Provider tiers](#provider-tiers)
  - [Observers and the historian](#observers-and-the-historian)
  - [Raw provider contract](#raw-provider-contract)
- [Provider context](#provider-context)
- [Server vs custom node managers](#server-vs-custom-node-managers)
  - [Storage and data structures](#storage-and-data-structures)
  - [Extensibility](#extensibility)
  - [Operational behaviour](#operational-behaviour)
    - [Reading & Writing](#reading--writing)
    - [Value sources](#value-sources)
    - [Pushing values from a source](#pushing-values-from-a-source)
    - [Concurrency contract for value sources](#concurrency-contract-for-value-sources)
    - [Attribute middleware](#attribute-middleware)
    - [Write cache suppression](#write-cache-suppression)
    - [Method Calls](#method-calls)
    - [Browsing and path translation](#browsing-and-path-translation)
    - [Runtime subtype replacement (`ReplaceInstanceAsync`)](#runtime-subtype-replacement-replaceinstanceasync)
  - [Monitoring and subscriptions](#monitoring-and-subscriptions)
    - [Sampling interval revision](#sampling-interval-revision)
    - [Final-value publication before node removal](#final-value-publication-before-node-removal)
  - [History](#history)
  - [Security](#security)
  - [Threading contract for nodes and browsers](#threading-contract-for-nodes-and-browsers)
  - [Delivery and callback lifecycle](#delivery-and-callback-lifecycle)
- [Declaring the address space](#declaring-the-address-space)
  - [The definition and its builder](#the-definition-and-its-builder)
  - [Activation order](#activation-order)
  - [Instance hooks](#instance-hooks)
  - [Node hooks and bindings](#node-hooks-and-bindings)
  - [The address space editor](#the-address-space-editor)
- [Registering node managers](#registering-node-managers)
  - [Startup registration](#startup-registration)
  - [Awaited readiness](#awaited-readiness)
    - [Concurrent operations, cancellation and failure](#concurrent-operations-cancellation-and-failure)
    - [Execution-context scopes](#execution-context-scopes)
    - [Session binding and shutdown ordering](#session-binding-and-shutdown-ordering)
    - [Initializing managers in a custom host](#initializing-managers-in-a-custom-host)
  - [Registration generations](#registration-generations)
  - [Runtime registration](#runtime-registration)
    - [Lifecycle change sets](#lifecycle-change-sets)
    - [Preparation, decision and abort](#preparation-decision-and-abort)
    - [Recovering retained cleanup](#recovering-retained-cleanup)
    - [Capturing inputs and validating candidates](#capturing-inputs-and-validating-candidates)
    - [Publishing typed metadata](#publishing-typed-metadata)
    - [Prepared forwarded sources](#prepared-forwarded-sources)
    - [Managed NodeId reservations and conformance](#managed-nodeid-reservations-and-conformance)
    - [Historian registration ownership](#historian-registration-ownership)
  - [Node manager lifecycle impact on clients](#node-manager-lifecycle-impact-on-clients)
    - [Reload modes](#reload-modes)
    - [MonitoredItems](#monitoreditems)
    - [Continuation points](#continuation-points)
    - [Namespaces](#namespaces)
    - [DataTypes](#datatypes)
    - [Retrying committed reconciliation](#retrying-committed-reconciliation)
    - [Invocation publication units](#invocation-publication-units)
    - [Lifecycle interfaces](#lifecycle-interfaces)
    - [Prepared Session and all-events bindings](#prepared-session-and-all-events-bindings)
    - [Prepared external references](#prepared-external-references)
    - [Change notifications](#change-notifications)
  - [How to make a node manager reloadable](#how-to-make-a-node-manager-reloadable)
  - [Related documentation](#related-documentation)
- [Server address-space metadata](#server-address-space-metadata)
  - [NamespaceMetadata for every namespace](#namespacemetadata-for-every-namespace)
    - [Node-manager authoring note](#node-manager-authoring-note)
  - [Historical-access reconciliation](#historical-access-reconciliation)
  - [See also](#see-also)
- [Source-generated node managers](#source-generated-node-managers)
  - [What the generator produces](#what-the-generator-produces)
    - [The generated activation pipeline](#the-generated-activation-pipeline)
  - [Opting in](#opting-in)
    - [Per-class opt-in via `[NodeManager]` (recommended)](#per-class-opt-in-via-nodemanager-recommended)
      - [Taking over the constructor and the namespace order](#taking-over-the-constructor-and-the-namespace-order)
      - [Binding to a model a referenced assembly supplies](#binding-to-a-model-a-referenced-assembly-supplies)
    - [Project-wide opt-in via MSBuild property (legacy)](#project-wide-opt-in-via-msbuild-property-legacy)
  - [Wiring callbacks: the `Configure` partial](#wiring-callbacks-the-configure-partial)
    - [Addressing modes](#addressing-modes)
    - [On-demand virtual node families](#on-demand-virtual-node-families)
    - [Monitored-item creation and lifecycle](#monitored-item-creation-and-lifecycle)
    - [Creating nodes under other managers' nodes (Objects folder)](#creating-nodes-under-other-managers-nodes-objects-folder)
    - [Creating nodes from scratch — the `Add*` surface](#creating-nodes-from-scratch--the-add-surface)
  - [Typed model-traversal — the `Configure(I{Manager}NodeManagerBuilder)` partial](#typed-model-traversal--the-configureimanagernodemanagerbuilder-partial)
    - [What the generator emits per model](#what-the-generator-emits-per-model)
    - [Methods with arguments — typed `OnCall` overloads](#methods-with-arguments--typed-oncall-overloads)
    - [Complete Method results and diagnostic forwarding](#complete-method-results-and-diagnostic-forwarding)
  - [Event sources — typed `Publish<TEvent>` on notifier wrappers](#event-sources--typed-publishtevent-on-notifier-wrappers)
    - [Where the typed overload appears](#where-the-typed-overload-appears)
    - [Two registration shapes](#two-registration-shapes)
    - [Tuning lifecycle with `EventPublishOptions`](#tuning-lifecycle-with-eventpublishoptions)
    - [Hand-written node managers](#hand-written-node-managers)
  - [Multi-namespace and manager-swap subclassing](#multi-namespace-and-manager-swap-subclassing)
  - [NativeAOT publishing](#nativeaot-publishing)
  - [Runtime NodeSet alternative](#runtime-nodeset-alternative)
  - [Building richer node managers — the fluent extension surface](#building-richer-node-managers--the-fluent-extension-surface)
    - [Engineering units & EU range](#engineering-units--eu-range)
    - [Bulk property initialisation](#bulk-property-initialisation)
    - [References & dynamic child objects](#references--dynamic-child-objects)
    - [Creating instances of model types](#creating-instances-of-model-types)
    - [Alarm setup (MVP)](#alarm-setup-mvp)
    - [Boolean supervision → alarm activation (NAMUR pattern)](#boolean-supervision--alarm-activation-namur-pattern)
    - [Simulation timers](#simulation-timers)
    - [Pushing runtime value changes to subscribers](#pushing-runtime-value-changes-to-subscribers)
    - [Subscription-gated sources](#subscription-gated-sources)
    - [Multi-model composition](#multi-model-composition)
    - [Mixing ModelDesign and NodeSet2 in one project](#mixing-modeldesign-and-nodeset2-in-one-project)
    - [Importing a NodeSet2 overlay at runtime — `builder.Import`](#importing-a-nodeset2-overlay-at-runtime--builderimport)
    - [NodeSet2 access-level bitmasks](#nodeset2-access-level-bitmasks)
  - [Materialising instances at runtime — NodeId assignment](#materialising-instances-at-runtime--nodeid-assignment)
    - [Custom node types and assignment control](#custom-node-types-and-assignment-control)
  - [Current limitations](#current-limitations)
  - [Sample](#sample)

## Overview

A node manager is the server-side component that owns a portion of the server address space and implements the service behavior for the nodes in that portion. In this stack a node manager is an `IAsyncNodeManager` that can create nodes during address-space startup, return manager handles for `NodeId`s it owns, browse and translate references, read and write attributes, dispatch methods, validate monitored items, and participate in history, events, and node-management services.

`StandardServer` creates a `MasterNodeManager` while the server starts. The master node manager is the server's routing layer: OPC UA service implementations call it, and it dispatches each operation to the node manager that owns the requested node. Ownership is resolved primarily from the `NodeId.NamespaceIndex`, then confirmed by asking the candidate manager for a handle. This keeps application models, runtime NodeSets, diagnostics, configuration, and namespace 0 infrastructure independent while presenting one coherent address space to clients.

Developers need to care about node managers when they expose application data, methods, events, alarms, file-system objects, alias names, runtime NodeSets, or companion-spec models from a server. A node manager is also where model-specific behavior is attached: read and write callbacks, method callbacks, historian providers, event notifiers, permissions, model-change notifications, and cross-manager references to nodes owned elsewhere. For simple generated models, the source generator and fluent builder hide much of the plumbing; for dynamic or backed-by-service models, a custom manager is the boundary between the OPC UA services and the application's data source.

The server builds the initial set of node managers before accepting connections. Additional managers can be registered by hosting extensions such as `AddNodeManager` and `AddRuntimeNodeSet`, and the lifecycle API can add, reload, or remove lifecycle-managed managers while the server is running. Regardless of how a manager is supplied, it must cooperate with the master node manager's routing and reference-merging rules so clients can browse, monitor, and call nodes consistently across namespace and manager boundaries.

## Start with a model

For a first server, use the
[MinimalBoilerServer sample](../samples/MinimalApi/MinimalBoilerServer).
It supplies a model and a generated node-manager factory, so you can start
with variables and callbacks rather than implementing service dispatch.
To write a model of your own and use it from a client, follow the
[Your first information model](FirstModel.md) tutorial.

1. Follow [source-generated node managers](#source-generated-node-managers)
   to include your model and generate its factory.
2. Register the factory with `AddOpcUa().AddServer(...).AddNodeManager<TFactory>()`;
   the [single-file host example](#single-file-programcs--what-it-looks-like)
   shows the complete hosting shape.
3. Attach value and method handlers in the generated `Configure` partial, then
   connect a client and browse the model.

If models change independently of the binary, start with
[runtime NodeSets](RuntimeNodeSets.md#quick-start-examples) instead.
Both paths use the same routing, permissions, and lifecycle contracts below.

### Single-file `Program.cs` — what it looks like

The shipping `services.AddOpcUa().AddServer(...)` extension wires the
server into the .NET Generic Host: configuration, certificate check,
`ApplicationInstance` lifetime and Ctrl+C/SIGTERM handling are all owned
by the host. User code stays at ~12 lines.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole();

builder.Services
    .AddOpcUa()
    .AddServer(o =>
    {
        o.ApplicationName = "MyServer";
        o.ApplicationUri  = "urn:localhost:MyServer";
        o.ProductUri      = "uri:opcfoundation.org:MyServer";
        o.AutoAcceptUntrustedCertificates = true;
        o.EndpointUrls.Add("opc.tcp://localhost:51210/MyServer");
    })
    .AddNodeManager<MyModel.MyModelNodeManagerFactory>();

await builder.Build().RunAsync();
```

`AddOpcUa()` registers a `ServiceProviderTelemetryContext` that adapts
the host's `ILoggerFactory` to `ITelemetryContext` — no separate logging
pipeline is required. `IOpcUaServerBuilder.AddNodeManager<T>()` registers
an `IAsyncNodeManagerFactory`. For advanced configuration (custom security
policies, additional builder calls), set `OpcUaServerOptions.ConfigureBuilder`.

That's the whole server. The Boiler version is in
`samples/MinimalApi/MinimalBoilerServer/Program.cs`.

> `AutoAcceptUntrustedCertificates` is enabled here only for a local sample.
> Configure trusted certificates and disable automatic acceptance in production;
> see [Certificates](Certificates.md).

## Built-in node managers

Replicated application managers require a fixed
[replica NodeId identity configuration](ReplicaNodeIdentity.md). It runs before
their constructors, so namespace indexes and callback keys are already final.
The shared registration policy survives factory rebasing/replacement and runs
before predefined-node indexing, including during import and hydration. Shared
model namespaces must be declared up front; loading a new shared namespace at
runtime requires a coordinated layout revision. The built-in namespaces of the
server node manager (namespace 0 and the diagnostics namespace) retain their
replica-local role.

Every `StandardServer` creates a `MasterNodeManager`, which asks the server's `IMainNodeManagerFactory` for the one system manager that is always present: `CreateServerNodeManager()` returns the `IServerNodeManager` that owns namespace 0. The default `MainNodeManagerFactory` creates a `ServerNodeManager`; application-provided managers from `AddNodeManager` or derived-server overrides are appended after it. There is no separate core, configuration or diagnostics node manager.

### Master node manager

`MasterNodeManager` is not an address-space model in the same sense as an application manager. The server stores this coordinator as `IServerInternal.NodeManager` and exposes it through `IMasterNodeManager`. Service implementations route through it for reads, writes, browsing, TranslateBrowsePaths, method calls, node management, monitored-item setup, history, and event-related operations.

Internally, `MasterNodeManager` is a facade over focused collaborators. The session-service implementations live in the internal `NodeManagerServiceDispatcher`, which depends only on the lock-free routing-table snapshot and a narrow `IEventGenerationSource` (notification-dispatch leases and retiring event generations); it holds no reference to the master and never acquires lifecycle semaphores. Event-source emission (`NodeManagerEventSources`), namespace-manager registration (`NodeManagerNamespaceRegistrar`) and the reference cleanup of destroyed node managers (`NodeManagerReferenceCleanup`) are separate collaborators as well. `MasterNodeManager` keeps the public service surface (every virtual entry point and protected helper delegates to a collaborator, so derived classes are unaffected) together with NodeManager lifecycle coordination. A custom node handle lookup is installed explicitly with `MasterNodeManager.SetHandleLookup(INodeManagerHandleLookup)`; dispatch does not inspect the type of the master. The node-management services (AddNodes, DeleteNodes, AddReferences, DeleteReferences) sit between the two: they dispatch per item like other services but serialize address-space mutation with runtime NodeManager lifecycle operations.

`AddNodes` rejects colliding identifiers whether supplied by the client,
derived from a parent and browse name, or returned by a custom allocator.
Registration atomically admits the new root without replacing an existing
node. This add-only rule does not change the explicit runtime
replacement/re-registration APIs.

Variable admission also checks the supplied value against its datatype, rank
and array dimensions. Each nonzero `ArrayDimensions` entry is a maximum length:
shorter values are valid, while exceeding any dimension returns
`BadNodeAttributesInvalid` without registering the node. Zero denotes an
unknown maximum; null and empty arrays remain valid for compatible array types.

The master node manager builds a routing table keyed by namespace index. During construction it registers the server node manager first, routes namespace 0 to it, and then registers application managers. For a service request, the dispatcher uses the `NodeId.NamespaceIndex` to find the candidate manager list and resolves each operation to exactly one owner (see [Service dispatch: route once](#service-dispatch-route-once)). No built-in manager serves a namespace without an explicit route; such NodeIds normally fail with `BadNodeIdUnknown`. A namespace route is a candidate list, not a single-owner map.

Multiple managers can serve the same namespace. `RegisterNamespaceManager(string namespaceUri, IAsyncNodeManager nodeManager)` appends a manager to the namespace route instead of replacing the existing route; the routing table also preserves manager order during lifecycle replacement. This is important for namespace 0 and for generated or runtime models that add nodes in namespaces already used by another manager.

`OperationContext` is the request descriptor a node manager reads: request header data (request
type and id, client handle, audit entry id, diagnostics mask, deadline), the Session, the identity,
the preferred locales, the cancellation token and the string table of the response. The state the
server keeps while it runs the request (the routing view and its pin, the response byte budget,
request-tracking and Session-less leases, node-management admission, history flow, and the
per-request system-context and namespace-default caches) is internal execution state held in the
context. It costs no extra allocation, and node managers do not see it.

An admitted request owns its routing view on `OperationContext`, before application admission callbacks run.
Dispatch and permission lookups use that explicit view; completing the request releases it. Independent
background work does not inherit the request's routes through `ExecutionContext`: contextless master lookups
read live routes, and internal subscriber contexts are not permanently pinned. Browse continuations validate
their recorded generation; history continuations do the same with the built-in Session store. Later-page targets
resolve through the request's current view. Metadata lookups use shared additive type and encodeable registrations,
not request-selected metadata images.

Service dispatch borrows an unpinned `OperationContext` without taking ownership of the context itself.
Nested and overlapping calls on that same context share one captured routing view until the last
service scope returns, including exception and cancellation unwinding. The next call then captures
the current view. Continuous overlap can extend this shared view and delay retirement; there is no
bounded-retirement guarantee for a context that never reaches quiescence. Independent contexts retain
independent views, and callbacks receive the original context instance.

A custom lookup installed with `MasterNodeManager.SetHandleLookup` receives the caller's
context; falling back to `ResolveManagerHandleAsync` with that context resolves through the
caller's routing view. A lookup with a null context, including the context-free
`IMasterNodeManager.GetManagerHandleAsync`, reads live routes.

An explicit internal `PinRouting` call transfers the current view to context ownership, even if a
borrowed service scope acquired it first. Service return does not release that explicit pin.
Disposing a context is terminal: no new service scope or explicit pin may enter afterward, but
already-active borrowed scopes retain their admission until they finish. The final scope releases
the view without restoring a stale snapshot.

Request tracking handles cancellation and deadlines independently of routing lifetime. Validation does not
register a separate lifecycle scope, and publication never snapshots or drains all executing requests.
Retirement waits only for the retired generation's view pins and admitted generation work.

Server-internal application-state providers, such as WoT Connectivity, implement `INodeManagerReadImageSource`
for live reads. Since 2.1 only `INodeManagerReadImage` is public. Request-aware consumers call
`source.GetReadImage(operationContext, owner)` explicitly. A pinned view with no state for the owner returns
`null`, even if a later publication has state; work without a request pin reads the provider's live image.
Application-state images remain request-specific even though metadata is shared.
Consumers that inspect immutable state on the owners themselves use
`master.GetNodeManagers(operationContext)` rather than enumerating live `AsyncNodeManagers`.
This preserves the captured owners across initial publication, replacement, and retirement.

A lookup installed with `MasterNodeManager.SetHandleLookup` remains effective during dispatch. An owner registered
only in a newer routing view cannot replace the request's pinned owner. Owners outside both the pinned and live
managed routing tables are trusted as external proxy owners: the lookup must manage their lifetime and must
not return stale instances already retired through the lifecycle API.

A manager receives only the operations routed to it. A manager that serves nodes outside the namespaces it registers must register them with `RegisterNamespaceManager` to receive those operations.

#### Service dispatch: route once

Read, Write, Call, HistoryRead, HistoryUpdate and CreateMonitoredItems (data items) are dispatched in four steps:

1. **Validate and route.** Each request item is validated, then its node is resolved once: the lookup installed with `SetHandleLookup`, if any, then the namespace's managers in order (skipping managers that are not ready). The result is the owning manager and the handle it returned from `GetManagerHandleAsync`. For an `AsyncCustomNodeManager` whose node is in memory the routing resolves the `NodeState` itself without allocating a `NodeHandle`: the operation then has `Node` set and `Handle` `null`. Call routes by `ObjectId`, HistoryUpdate by the details' `NodeId`, CreateMonitoredItems by `ItemToMonitor.NodeId`. An item no manager resolves is answered `Bad_NodeIdUnknown` and never reaches a manager.
2. **Check permissions.** For client requests (a session, user identity or secure channel is present) the dispatcher checks RolePermissions, AccessRestrictions and the service's access level on the resolved owner and handle, fail-closed: no handle or no metadata is `Bad_NodeIdUnknown`. Denied items get their error (and audit event, for Write) and are never passed to a manager. Internal calls without a session, identity or channel are not checked.
3. **Partition and run.** The routed items are grouped by owner into one pooled array, request order kept within an owner. Each owner receives one `ReadOnlyMemory<…Operation>` slice. A single owner is awaited directly; several owners run concurrently and the dispatcher waits for all of them. If a manager throws, the others still finish before the service faults; CreateMonitoredItems instead maps a manager's failure to an error on that manager's items.
4. **Collate.** Managers write results straight into the response arrays by request index, so the response is already in request order. The dispatcher then applies timestamps, diagnostics and audit as before. For Read it charges the response budget once for all returned values and fails with `Bad_ResponseTooLarge` when the limit is exceeded.

ModifyMonitoredItems, SetMonitoringMode, DeleteMonitoredItems and transfer are grouped by the manager each monitored item is bound to and passed as `MonitoredItemModifyOperation` / `MonitoredItemOperation` slices in the same way. Event monitored items stay with the master node manager.

A Call is routed by its `ObjectId`, and the owner of the object resolves the method once with `FindMethodStateAsync(context, request, objectHandle, objectNode)`, which receives the object the routing already resolved. The rules of OPC 10000-4 §5.12.2 apply there: an `ObjectId` that is not an Object or ObjectType is `Bad_NodeIdInvalid` (Table 61); on an ObjectType only a Method without a ModellingRule can be called, so an instance declaration is `Bad_MethodInvalid` (Table 59); a `MethodId` that names the declaration on the type definition of an Object resolves to the Method of the Object with the same BrowseName. For a client request the dispatcher then checks the Call permission on the object and on that Method, and passes the call to the owner with `CallOperation.Method` set. `AsyncCustomNodeManager.CallAsync` executes `operation.Method` on `operation.Node` without another lookup or permission check, and answers an operation without a method with `Bad_MethodInvalid`. A manager that resolves its methods differently overrides `FindMethodState(ServerSystemContext, NodeState, CallMethodRequest)`. AddComment, Acknowledge and Confirm called on the ConditionType node itself are `Bad_NodeIdInvalid` before routing (OPC 10000-9).

Browse, TranslateBrowsePaths, ConditionRefresh, event subscriptions, `RestoreMonitoredItemsAsync` and the node-management services keep their shapes: they already address one manager per node or are broadcasts by design.

For binary Read, Call and Publish responses the server uses the smaller of the
server limit and the channel's negotiated message and chunk capacity. A node
manager can opt in to a smaller representation for optional inline data:

- Set `BaseVariableState.OmitValueOnResponseOverflow` only when the client can
  retrieve the value separately. If a Read or Publish response would overflow,
  the server can return a null payload with `BadEncodingLimitsExceeded` instead.
  It preserves timestamps and status flags. The server reserves space for
  required data, metadata, diagnostics and the smallest representation of
  each optional value. It omits the payloads that save the most bytes first,
  keeping earlier entries on ties. It never omits a payload if reporting the
  error would cost as much or more, and it does not split notifications.
  Configure this option before monitoring starts: the built-in data change item captures the setting on
  creation, restoration or source rebind. Queued samples retain their original
  policy across a rebind. Publish never omits a tracked final observation.
  It fits every message in a batch to the request that creates it, **before**
  queueing or mirroring it. A later Publish or Republish returns that same
  representation. A smaller channel limit or more acknowledgement data on
  the later request can therefore make a queued message too large to send.
  A larger limit cannot recover payloads already omitted.
- Custom sampled items can implement `IOptionalDataChangeMonitoredItem`.
  `PublishWithOmissionPolicy` returns one flag per appended notification, in
  the same order. Record that flag when queuing each sample, not from the
  current source at Publish time. Never mark a required final observation
  optional. Without explicit, aligned flags the server keeps all the item's
  payloads. A wrapper can expose `IOptionalDataChangeMonitoredItem` through
  `DataChangeItem` to use that facet's `PublishWithOmissionPolicy` instead of
  the wrapper's `Publish`. Exposing a built-in item alone keeps the wrapper's
  `Publish` callback and does not opt its notifications into omission.
  An encoding error during fitting leaves the original message for normal
  delivery and transport checks.
- Set `MethodState.OnResponseBudgetFallback` to project smaller outputs from
  the successful result. Keep the output signature and do not repeat the
  method's side effects. The dispatcher can project a result during dispatch
  to bound retained output bytes. It also checks the completed batch, including
  failed calls and diagnostics. If it still cannot fit, the service fails
  with `BadResponseTooLarge` without calling the methods again.

#### Implementer contract

The service methods on `IAsyncNodeManager` take the operations of one request that belong to the manager:

```csharp
ValueTask ReadAsync(OperationContext context, double maxAge,
    ReadOnlyMemory<ReadOperation> operations, CancellationToken cancellationToken = default);
ValueTask WriteAsync(OperationContext context,
    ReadOnlyMemory<WriteOperation> operations, CancellationToken cancellationToken = default);
ValueTask CallAsync(OperationContext context,
    ReadOnlyMemory<CallOperation> operations, CancellationToken cancellationToken = default);
ValueTask HistoryReadAsync(OperationContext context, HistoryReadDetails details,
    TimestampsToReturn timestampsToReturn, bool releaseContinuationPoints,
    ReadOnlyMemory<HistoryReadOperation> operations, CancellationToken cancellationToken = default);
ValueTask HistoryUpdateAsync(OperationContext context, Type detailsType,
    ReadOnlyMemory<HistoryUpdateOperation> operations, CancellationToken cancellationToken = default);
// CreateMonitoredItemsAsync, ModifyMonitoredItemsAsync, DeleteMonitoredItemsAsync,
// SetMonitoringModeAsync and TransferMonitoredItemsAsync follow the same pattern.
```

An operation is a small struct view of one request index. It exposes `Index`, `Request` (the `ReadValueId`, `WriteValue`, … of that index), `Handle` (the `NodeHandle` the owner returned from `GetManagerHandleAsync`, or `null` when the routing resolved the in-memory node directly), `Node` (that in-memory node, or the node of an already validated handle), for Call the resolved `Method`, and the current outcome, and has `SetResult` / `SetError` to write the outcome. At least one of `Handle` and `Node` is set.

- Every operation passed is the manager's own. There is nothing to skip and nothing to claim.
- For client requests, permissions were already checked by the dispatcher.
- Set a result or an error on each operation. An operation left alone is answered `Bad_NodeIdUnknown` (`Bad_MonitoredItemIdInvalid` for monitored-item operations).
- A manager may run concurrently with other managers for the same request, never concurrently with itself for one request. Each operation writes only its own index, so no locking is needed for the results.
- `Span` cannot be held across `await`. In async code read `operations.Span[i]` into a local before awaiting; the operation struct itself can be kept across awaits.
- Read: do not charge the response budget. A manager may stop early once its own estimate exceeds `context.ResponseBytesRemaining`.

```csharp
public override async ValueTask ReadAsync(
    OperationContext context, double maxAge,
    ReadOnlyMemory<ReadOperation> operations, CancellationToken cancellationToken = default)
{
    for (int i = 0; i < operations.Length; i++)
    {
        ReadOperation operation = operations.Span[i];
        if (operation.Handle is not MyNodeHandle node)
        {
            continue; // stays Bad_NodeIdUnknown
        }

        DataValue value = await node.ReadAsync(operation.Request.AttributeId, cancellationToken)
            .ConfigureAwait(false);
        operation.SetResult(value);
    }
}
```

`AsyncCustomNodeManager` implements these methods. It takes the node from `operation.Node`, validates a handle that is not yet validated with `ValidateNodeAsync` (the extension point for dynamic nodes, together with `GetManagerHandleAsync` and `FindNodeInCacheAsync`), and calls the per-node hooks. Its history hooks (`HistoryReadRawModifiedAsync`, `HistoryUpdateDataAsync`, …) receive `IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)>` lists of the manager's own operations.

Handles are typed. `GetManagerHandleAsync` returns a `NodeHandle`, and every place that passes a handle back to a manager (`GetNodeMetadataAsync`, `TranslateBrowsePathAsync`, `DeleteReferenceAsync`, `IsNodeInViewAsync`, `GetPermissionMetadataAsync`, `SubscribeToEventsAsync`, `ContinuationPoint.NodeToBrowse`, `IMonitoredItem.ManagerHandle`) takes one. A manager that needs its own per-node state derives a class from `NodeHandle` or keeps it in `NodeHandle.ParsedNodeId`. A handle can come from another manager (a browse continuation point, metadata or event subscription call): check ownership with `IsHandleInNamespace` before casting to a derived handle type.

The master node manager also merges references across managers. Each manager receives an `ExternalReferences` set of its own while `CreateAddressSpaceAsync` runs, tagged with the manager as `Publisher`, and declares in it the references it needs on nodes of other managers. After all managers have created their nodes and historical-access advertisement has been reconciled, the master calls `AddReferencesAsync` on every manager with the union of the sets; a manager adds the references whose source it owns and ignores the others. `MasterNodeManager.GetDeclaredReferences(manager)` returns what one manager declared. An `AsyncCustomNodeManager` fills its set from its activation: its reverse-reference pass, and every `activation.Editor.AddReferenceAsync` or `AddNodeAsync` with a `ParentId` owned by another manager inside a configure step, stage the cross-manager reference there (see [Declaring the address space](#declaring-the-address-space)). A manager that implements `IAsyncNodeManager` directly calls `externalReferences.Add(sourceId, referenceTypeId, isInverse, targetId)`. The target manager then materialises the reference on the node it owns, so a node owned by one manager can be browseable from a parent, folder, metadata object, or notifier owned by another manager. Attaching a child only in the source manager is not enough when the source and target owners differ.

At runtime, the same reference handling is used for lifecycle-managed managers. A prepared manager builds its address space while hidden from client routing, the master adds its external references during commit, and rollback/removal removes the cross-manager references that were added for that generation.

### Server node manager

`ServerNodeManager` is the always-present manager for the standard server address space. It is the single owner of namespace 0 and of the server's diagnostics namespace (`http://opcfoundation.org/UA/Diagnostics`): it loads the namespace-0 nodes, binds the namespace-0 methods it implements (`LockServer`, `SetSubscriptionDurable`, `GetMonitoredItems`, `ResendData`, `ConditionRefresh`) and the well-known OPC UA Part 17 alias-name methods, and hosts the server features as typed services (see [below](#services-hosted-by-the-server-node-manager)). It derives from `AsyncCustomNodeManager` and implements `IServerNodeManager`.

The master routes namespace 0 to the server node manager whatever namespaces it declares. No built-in manager serves the server's own ApplicationUri namespace (index 1) or any other namespace without a route: a NodeId in such a namespace fails with `BadNodeIdUnknown` unless an application manager claims it. Applications that put nodes in the ApplicationUri namespace must register a manager for it.

The master identifies the server node manager by its system slot, not by its
position in the manager enumeration. `IMasterNodeManager.ServerNodeManager`
returns the slot's current generation, or null when that slot is withdrawn.
`IServerInternal.ServerNodeManager` returns the same manager, and
`IServerInternal.Diagnostics`, `.Capabilities`, `.ServerConfiguration` and
`.NamespaceMetadata` return its services.

`AsyncCustomNodeManager.Dispose()` stops admission to gate-backed operations and
starts cleanup without blocking on outstanding work. `DisposeAsync()` also waits
for admitted operations and semaphore owners to finish before releasing the
address space, monitored-item manager and synchronization resources. Diagnostics
mutations participate in the same lifetime. `MasterNodeManager` and the server's
asynchronous teardown await this cleanup; prefer `await using` when directly
owning a manager. Subclasses release deferred resources in `DisposeAsyncCore`,
which runs after admitted operations drain, and await its base implementation.
Cleanup starts outside the admission lock, including when all operations have
already completed. Guarded helpers remain available within the active
`DisposeAsyncCore` async context, but new caller operations remain rejected.
Subclasses must await their teardown operations before the callback returns.
Operation lifetime extends through post-processing callbacks even after their
semaphore scope has ended.

Derived managers use the protected `ExecuteNodeManagerOperationAsync<T>` helper
for application-facing operations that acquire provider data and then register
or remove nodes. The helper awaits the complete callback before releasing
admission, so shutdown waits for its registration and rollback work. Nested
manager calls remain available to that callback after shutdown rejects new
operations. Await all work inside the callback; a background task that outlives
it does not retain access. The caller's cancellation token is passed through
unchanged, and shutdown does not cancel it. A provider must therefore finish
its acquisition or observe caller cancellation before disposal can complete.
Do not await the manager's own `DisposeAsync()` inside the callback, because
disposal is waiting for that callback to return.

Before serializing address-space deletion or disposal, the master drains
configuration work that can call back into the server. Session-closing
notifications and the address space remain available until accepted user
deactivations and deferred configuration effects complete.

The server node manager owns every namespace-0 node; there is no separate import step. Other managers attach their nodes to namespace-0 nodes through external references (the `ExternalReferences` set of the activation, or `MasterNodeManager.AddReferencesAsync` at runtime), and a manager that adds nodes to namespace 0 or the diagnostics namespace does so through the server node manager's editor (`AddressSpace.AddNodeAsync`).

### Services hosted by the server node manager

The server features that live on namespace-0 nodes are not node managers. The server node manager hosts them as typed services, reached through the `IServerNodeManager` properties and through the matching `IServerInternal` accessors:

| Service | `IServerNodeManager` / `IServerInternal` property | Concrete type | Responsibility |
| :--- | :--- | :--- | :--- |
| `IServerDiagnostics` | `Diagnostics` | `ServerDiagnosticsService` | Part 5 §6.3.3-§6.3.6 server, session and subscription diagnostics, the diagnostics enable/disable state and the diagnostics scan |
| `IServerCapabilitiesRegistry` | `Capabilities` | `ServerCapabilitiesService` | aggregate functions, modelling rules, conformance units, history capabilities and the `Server` object `EventNotifier` |
| `IServerConfigurationService` | `ServerConfiguration` (nullable) | `ServerConfigurationService` | the OPC UA Part 12 ServerConfiguration nodes, push configuration and certificate alarms |
| `INamespaceMetadataService` | `NamespaceMetadata` (nullable) | `NamespaceMetadataService` | the `Server/Namespaces` metadata objects and namespace default permissions |

`MainNodeManagerFactory.CreateServerNodeManager` creates the `ServerNodeManager` with the factory's `PushConfigurationDependencies` (the defaults when none are supplied) and `AliasNameServerOptions`. A `ServerNodeManager` constructed without `PushConfigurationDependencies` hosts no server configuration, and `ServerConfiguration` is `null`. During server binding, `ServerInternalData.SetNodeManager` stores the master's current server node manager and its four services in the `IServerInternal` accessors.

To change how the standard address space behaves, subclass `ServerNodeManager` and return the subclass from a custom `IMainNodeManagerFactory.CreateServerNodeManager` (the reference server's `ReferenceServerSystemNodeManager` does this). To use a feature, call the service, for example `server.Diagnostics.SetDiagnosticsEnabledAsync(...)`, `server.Capabilities.AddAggregateFunctionAsync(...)` or `server.NamespaceMetadata?.GetNamespaceMetadataStateAsync(...)`.

`ServerConfigurationService` binds the OPC UA Part 12 ServerConfiguration nodes, but it does not implement push configuration itself. It composes one internal `ServerPushConfiguration` engine, which owns the push state (certificate groups and stores, transaction coordination, pending regenerated keys, the key generator) and binds the ServerConfiguration methods to its components: `ServerCertificatePush` (the certificate methods and slot bookkeeping), `PushConfigurationApplyChanges` (`ApplyChanges`, `CancelChanges`, `ResetToServerDefaults` and the deferred post-`ApplyChanges` effects), `PushConfigurationTrustMaterial` (the §7.10.9 TrustList effects and the trust-material enforcement pump) and `KeyCredentialPushBinder`. The components reach the shared state through the internal `IServerPushContext`. `ApplicationConfigurationPushBinding` composes its own engine, with `ManagedApplicationPush` for the managed application's effects, instead of a whole server node manager. The service keeps the certificate alarms (`ServerConfigurationService.CertificateAlarms.cs`) and delegates their scheduling to the internal `CertificateAlarmScheduler`; `NamespaceMetadataService` delegates to the internal `NamespaceMetadataRegistry`.

### Managers supplied by server features

The default server does not create file-system, alias-name, or runtime-NodeSet managers unless the application opts in. Hosting extensions register their factories as normal startup node-manager factories: for example, file-system support uses `FileSystemNodeManagerFactory`, runtime NodeSet loading uses `RuntimeNodeSetNodeManagerFactory`, and alias-name support can use `AliasNameNodeManager`. Once registered, these managers are routed by the same master-node-manager table and follow the same cross-reference and lifecycle rules as hand-written or source-generated managers.

### Runtime lifecycle provider

`StandardServer` also creates an internal lifecycle provider. It is not itself a node manager; it is the host control-plane object behind `INodeManagerLifecycle`. Hosted servers expose it through dependency injection, and direct `StandardServer` users can access `StandardServer.NodeManagerLifecycle`. The lifecycle provider prepares, commits, reloads, removes, and drains lifecycle-managed managers through the master node manager.

#### Why the lifecycle provider exists

Without it, a node manager can only be added at startup. Changing the address space of a running
server would then require a restart, which drops every session and subscription. The provider
lets an application add, reload or remove a manager while the server runs. An admitted request
can finish against its captured generation before that generation is disposed. The selected
reload transition and item compatibility determine whether MonitoredItems migrate or are
invalidated. A saved Browse continuation cannot resume after its recorded generation's gate
closes; the client must start a new Browse to continue. See [Reload modes](#reload-modes) and
[Continuation points](#continuation-points). If you do not need runtime changes, register the
manager as a normal startup factory and ignore the provider.

## Provider tiers

Every namespace of a server is served by a node provider. All providers end up
as an `IAsyncNodeManager` in the routing table, so routing, the permission
stage, paging, the node manager lifecycle and reloads work the same for all of
them. Which one to use depends on one question: are your nodes in memory?

| Nodes | Use | You write |
| :--- | :--- | :--- |
| In memory (`NodeState` objects: variables, NodeSets, companion models) | a fluent node manager | a delegate, a `[NodeManager]` class or a `FluentNodeManagerBase` subclass |
| In another system (aggregating or proxy servers, databases, gateways) | `INodeProvider`, hosted with `NodeProviders.CreateFactory(...)` | resolve, metadata, references and the values of routed `ReadOperation` slices; opt-in write, call, monitoring and reference capabilities |

The forms of a fluent node manager differ only in where the code lives. They all
have the same `AddressSpaceDefinition` and the same fluent builder:

- **Delegate:** no class at all. `AddNodeManager` on the server builder, or
  `FluentNodeManagerFactory` for a server without dependency injection.
- **`[NodeManager]`:** a partial class the source generator completes from a
  NodeSet or model.
- **`FluentNodeManagerBase`:** a subclass, for managers with their own state.

Derive from `AsyncCustomNodeManager` directly only to replace behaviour the
definition and the fluent builder do not cover.

```csharp
// a few nodes in one namespace
server.AddNodeManager("urn:example:machine", nodes =>
{
    NodeId machine = nodes.AddFolder("Machine").Node.NodeId;
    nodes.AddVariable<double>("Temperature", machine).OnRead(() => sensor.Temperature);
    nodes.AddVariable<int>("Speed", machine).Node.Value = 1200;
    nodes.AddMethod("Reset", machine).OnCall((context, call) => ResetAsync(call));
});

// a definition: NodeSets, hooks, observers, a historian and the fluent builder
server.AddNodeManager(
    definition => definition
        .AddNodeSetResource(typeof(Program).Assembly, "Model.NodeSet2.xml")
        .OnInstanceOf<BoilerState>(BoilerTypeId, (context, boiler) => Bind(boiler))
        .Observe(new AuditingObserver())
        .UseHistorian(historian)
        .ConfigureFluent(nodes => nodes.AddFolder("Reports")),
    "urn:example:boiler");

// nodes in another system: a provider that answers from its own store
server.AddNodeManager(NodeProviders.CreateFactory(
    (context, configuration) => new DatabaseNodeProvider(connectionString),
    "urn:example:database"));
```

Without a server builder, pass the same delegates to a factory:
`standardServer.AddNodeManager(new FluentNodeManagerFactory("urn:example:machine", nodes => ...))`.

The samples show each form:

| Form | Sample |
| :--- | :--- |
| Delegate with a fluent callback | [BasicFluentApiServer](../samples/FluentApi/README.md) |
| Delegate with a definition | [Quickstarts Boiler](../samples/Quickstarts.Servers/Boiler/BoilerNodeManagerFactory.cs) |
| `[NodeManager]` | [MinimalBoilerServer](../samples/MinimalApi/MinimalBoilerServer) |
| `FluentNodeManagerBase` subclass | [FlatTagServer](../samples/WotCon/FlatTagServer) |
| `FluentNodeManagerBase` subclass with virtual nodes (`ResolveNodes`) | [Quickstarts MemoryBuffer](../samples/Quickstarts.Servers/MemoryBuffer/MemoryBufferNodeManager.cs) |
| Steps for the ready server and before the nodes are released | [Quickstarts reference server](../samples/Quickstarts.Servers/ReferenceServer/ReferenceNodeManager.cs), [Quickstarts Alarms](../samples/Quickstarts.Servers/Alarms/AlarmNodeManager.cs) |
| `AsyncCustomNodeManager` subclass with an observer, a historian and a release step | [Quickstarts TestData](../samples/Quickstarts.Servers/TestData/TestDataNodeManager.cs) |
| Raw `INodeProvider` | [NodeProviderServer](../samples/NodeProviders/README.md) |

### Observers and the historian

`definition.Observe(observer)` adds a `NodeManagerObserver`: override the members
you need to follow the data change items of the manager and closing sessions.
They run on the request path, so keep them short. A subclass that overrides one
of the monitoring hooks of `AsyncCustomNodeManager` has to call the base
implementation, which calls the observers. An observer that throws changes neither
the result of the request nor what the other observers see: the manager logs the
error and continues. Only `OnMonitoredItemAttachedAsync`, for an item that moves to
the manager, can refuse the item with an exception. `OnMonitoredItemsTransferredAsync`
runs once the subscription belongs to its new session and the old session was told; a
transfer that fails is not reported. It can delete that subscription, transfer it again
or close a session, and wait for it. When another transfer moves something of that at the
same time, the observer waits until the other one is committed, but not for its observers.
The next observer hears only of the items that the new session still has. Other requests for
them wait until all observers have run.

`definition.UseHistorian(provider)` sets the historian for all historizing nodes
of the manager. It takes precedence over the historian registry of the server.
`definition.UseHistorian(node => ...)` is asked for every history request, for a
historian that exists only once the server has started or that differs between
nodes.

The server adds the capabilities of the historian of `UseHistorian(historian)` to
those it configures itself in `HistoryServerCapabilities` while the manager is part
of the address space, and `new HistorianConformanceContributor(server)` claims its
profiles. It is not added to the registry. A historian selected per node is used for
the requests of its nodes only, so register it with the server as well when the
capabilities have to include it. `Historize()` of the fluent builder captures values
into the historian of the manager, which has to exist when `Historize()` runs; another
provider for a variable of the manager throws an `InvalidOperationException`. An
`InMemoryHistorianProvider` gets the historized nodes and their capabilities when the
manager is published, so a reload that fails leaves the historian unchanged. The events
reported until then are recorded with the event types and fields the notifier has at that
time.

### Which override becomes what

A manager that overrides a member of `AsyncCustomNodeManager` only for one of these
reasons needs no subclass:

| Override | Instead |
| :--- | :--- |
| `DefineAddressSpace` | the definition delegate: `AddNodes`, `AddNodeSetResource`, `Configure`, `OnActivated` |
| setting `NodeIdFactory` | set it on `activation.NodeManager` in a `Configure` step; derive it from the current factory to keep the NodeId policy of the server |
| `AllowNodeManagement` | `AllowNodeManagement()` |
| `ReadAsync`, `WriteAsync` | `BindValue`, `UseMiddleware`, `OnRead` / `OnWrite` of the fluent builder |
| `CallAsync` | `BindMethod`, `OnCall` of the fluent builder |
| `GetHistorianProvider` | `UseHistorian` |
| `ValidateMonitoringFilterAsync` | `ValidateMonitoringFilter(validator)`, called when an item with a filter is created, modified or taken over |
| `CreateMonitoredItemAsync`, `CreateMonitoredItemsAsync` | `OnCreateMonitoredItem` of the fluent builder, on a node or on the family of nodes `ResolveNodes` serves |
| `OnMonitoredItem...`, `OnMonitoringModeChangedAsync`, `SessionClosingAsync` | `Observe(observer)` |
| `ConditionRefreshAsync` | nothing for conditions in the address space: a refresh reports each retained condition with its retained branches. `NodeState.OnConditionRefresh` or `OnConditionRefresh` of the fluent builder on the notifier adds events from another source |
| `DisposeAsyncCore` | `OnDispose(release)` |
| `DeleteAddressSpaceAsync` or `Dispose`, to stop a timer or a simulation | `OnDeactivating(stop)` |
| `INodeManagerReadinessNotification` | `OnServerReady(step)` |

Acknowledge and Confirm of a condition branch need no `CallAsync` override either:
the methods of the condition find the branch by the EventId.

### Raw provider contract

- `ResolveAsync` must not block on I/O for ids it cannot answer cheaply; return an
  unvalidated handle and let `GetMetadataAsync` return null for unknown nodes.
  A handle claims the node: when several node managers share a namespace, the
  server asks no other one. Return null for every id outside the provider's part
  of the namespace.
- `GetMetadataAsync` feeds routing, access checks and the target attributes
  of Browse results (`NodeClass`, `BrowseName`, `DisplayName`,
  `TypeDefinition`, `RolePermissions`, `AccessLevel`, `Executable`). The host asks
  for it several times per operation, so cache the metadata of a remote backend.
- The host enforces the metadata, so an attribute that is not set denies the
  access. It answers `Bad_NotReadable` and `Bad_NotWritable` from the
  `AccessLevel` of a Variable, `Bad_NotWritable` for any other attribute whose
  `WriteMask` bit is not set, and `Bad_NotExecutable` from `Executable`. A write
  that sets a StatusCode or SourceTimestamp without the `StatusWrite` or
  `TimestampWrite` bit answers `Bad_WriteNotSupported`. So does a write of any
  attribute other than the Value whose StatusCode is not exactly `Good` or that has a
  timestamp.
- `AccessLevel`, `WriteMask` and `Executable` can depend on the user. With a
  context, return what its user may do (UserAccessLevel, UserWriteMask,
  UserExecutable); with a null context, what the node allows. The host asks for
  both and requires both; it answers `Bad_UserAccessDenied` when only the user is
  denied. A `UserAccessLevel`, `UserWriteMask` or `UserExecutable` that `ReadAsync`
  answers itself is limited to what both allow. `UserRolePermissions` that `ReadAsync`
  answers show no role that the user does not have, and no permission that the host
  denies: it combines the `RolePermissions` and the `UserRolePermissions` that
  `GetMetadataAsync` returns for the user, or else the defaults of the namespace.
- `DefaultRolePermissions`, `DefaultUserRolePermissions` and
  `DefaultAccessRestrictions` of the namespace metadata in the server apply to a
  node that sets none of its own, as they do to in-memory nodes. Setting
  `AccessRestrictions` to `None` is a setting of its own: the default does not apply.
- `GetReferencesAsync` returns every reference of a node, forward and inverse
  (`HasTypeDefinition` included). The host filters by direction, reference type
  and node class, pages with BrowseNext and answers TranslateBrowsePathsToNodeIds
  from the same array, so Browse and path translation always agree. The host does
  not copy the array. A continuation point keeps it, so do not change it after you
  returned it. Browse leaves out targets the user may not browse, so set
  `RolePermissions` and `AccessRestrictions` in the metadata of nodes that are not
  visible to everybody.
- To translate a path, the host goes through all references of each node on it, reads
  the metadata of the targets of the matching reference type, and looks up the supertypes
  of the reference types a provider owns. A path that needs more than 100,000 of these
  references and supertypes, or a request that needs more than 1,000,000, answers
  `Bad_QueryTooComplex`.
- A Browse of a raw provider's node with a View answers `Bad_ViewIdUnknown`.
- `ReadAsync` answers the Value attribute. The host reads the attributes the
  metadata holds from the metadata when the provider leaves the operation alone,
  and answers `Bad_AttributeIdInvalid` for the rest. Set a result yourself for
  attributes the metadata has no member for, such as Description.
- A `NodeState` in the handle of `ResolveAsync` is for the provider only. The host takes
  the values from `ReadAsync` and the permissions from `GetMetadataAsync`.
- `WriteAsync` and `CallAsync` of the capabilities receive the routed operation
  slices of the request; set a result or an error on every operation. Permissions
  are checked before the provider is called, and a call whose method is unknown or
  no method answers `Bad_MethodInvalid`.
- The host reports an `AuditWriteUpdateEventType` event for every write, refused
  or not, when auditing is on. The event has no old value, because only the
  provider could read it.
- The host reports an `AuditUpdateMethodEventType` event for a call it refuses,
  without the input arguments. The provider reports the calls it runs, because it
  knows which arguments are secret.
- The outputs of a call count towards the size limit of the response. When a
  result exceeds it, `CallOperation.Error` is `Bad_ResponseTooLarge` and the whole
  Call fails, so stop running the remaining methods.
- A method that can be called is a `HasComponent` target of the object in
  `GetReferencesAsync`, or of its type or a supertype. The host answers
  `Bad_MethodInvalid` for any other method. A client may call the method of an object
  by the declaration on the type, also when another node manager owns the type.
  `CallOperation.Method` is then the component of the object with the name of the
  declaration, and its permissions count.
- The host owns the data change monitored items. It samples the nodes with
  `ReadAsync` at the sampling rates and queue limits of the server configuration,
  in one call for all items with the same rate, and applies deadbands. It restores the
  items of durable subscriptions, and samples them once the server runs. The items continue
  when the provider is reloaded at runtime.
- To limit how fast the host samples the Value of a variable, answer the
  `MinimumSamplingInterval` attribute in `ReadAsync`. The host reads it when an item is
  created, modified or restored, and when a replacement of the provider takes it over.
  Without an answer, or with one that is not positive, only the limits of the server apply.
  The host makes up for the samples it missed during a slow read, without an answer one right after
  the other. With an answer it asks the provider for a sample no sooner than that interval after it
  asked for the last one, also when a client changes the sampling interval in between or during
  the checks before a read. An item that
  is new, enabled again or continued by a replacement gets its first value at once.
  The host reads it for itself, with a context that has no Session and no user
  (`IsServerInitiated`), so the limit applies to a client that may not read the attribute too.
- An item on an attribute that the `NodeClass` of the metadata does not have answers
  `Bad_AttributeIdInvalid`. A node without a `NodeClass` in its metadata counts as a variable, for
  Browse, Read and every other service. An `AggregateFilter` answers
  `Bad_MonitoredItemFilterUnsupported`.
- A deadband needs a numeric `DataType`: a number, or a type of a provider that derives from
  one. A deadband in percent also needs an `EURange` property that the provider returns with
  `HasProperty`. The host reads it like a Read of the user: another node manager can own
  or replace the property, and a user who may not read it gets
  `Bad_DeadbandFilterInvalid`. A range with a bad status is no range.
- Nothing tells the host that a provider changed a permission, so the host asks for the
  metadata of a sampled node after every read, the first one included, and checks the
  permissions and the `AccessLevel` before it reports a sample. The last answer of
  `GetMetadataAsync` counts, so an access that ends during the check hides the value, also for
  the values of an `IMonitoringNodeProvider`. The host checks the permissions
  before a sample too, and does not read a value its subscriber may not see.
- The host restores a durable item when `ResolveAsync` returns a handle for its node. It asks for the
  metadata of the node and reads the `MinimumSamplingInterval`, the `EURange` and the first value
  once the server runs, because the provider may not be ready before that. An
  item whose node does not exist or whose filter does not fit any more reports `Bad_NodeIdUnknown`.
  When the provider fails, the item reports that, and the host tries again every second. The items do
  not wait for each other for longer than a second, and for less when many calls hang, so a call
  that does not complete delays only its own item. Do not block the thread in these calls: the
  items that are left wait once 16 calls block theirs.
- An item continues with the replacement of its provider under the terms of the replacement: the
  host checks the access of the subscriber before it reads the first value, and the item
  reports only the status when the access is denied. A deadband in percent uses the `EURange` of the replacement.
  When the filter of an item does not fit any more, or its `EURange` cannot be read, that item ends.
  When the client changes the filter meanwhile, another session takes over the subscription or the
  rights of the subscriber change, the host asks the replacement again.
- The host calls `StopAsync` and disposes the provider after the last sample returned, after the
  last request that creates, modifies, restores or takes over an item, and after the last change of
  a reference of another node manager. Observe the cancellation in
  `ReadAsync` and `GetMetadataAsync`: the server waits 30 seconds for a sample. After that the
  removal, the reload or the shutdown goes on without the provider, which is stopped and
  disposed when the last read has ended. As with every node manager, it waits for the
  requests of clients without a limit. The disposal of the host stops a provider that was
  started when no deletion of the address space did, and disposes it also when the stop fails.
- Implement `IMonitoringNodeProvider` only for a backend that pushes its changes
  or that has to see every item, such as a server that forwards subscriptions. The
  provider then creates the items with the `IProviderMonitoredItemFactory` of the
  request and reports the values with `QueueValue`. The host checks the permissions
  and the `AccessLevel` for the current user of the subscription before every value,
  and reports `Bad_UserAccessDenied` or `Bad_NotReadable` without a value when the
  access is denied. When the check takes long, the reported values wait for it in
  their order: the filter, the sampling interval and the discard policy of the item
  apply as if there were no wait, so no more values wait than its queue holds. The
  filter compares a value with the last one the subscriber was allowed to see. The
  client gets the status of a denied access once, not for every value, and the
  sampling starts anew after it, so the first value it may see again is not delayed: it
  does not wait for the end of the sampling interval either. A queue of size 1 holds
  only the newest notification (OPC 10000-4, 5.13.1.5), so there a value that follows
  the status before the next Publish replaces it. Pass the
  cancellation token of `GetMetadataAsync` on to the backend: the check is cancelled
  when the item is disabled or deleted. The result of an operation has to be the item
  the factory created for it: the host refuses any other one with `Bad_NotSupported`
  and has the provider delete the items of the request that are not a result.
- `UserRolePermissions`, `UserAccessLevel`, `UserExecutable` and `UserWriteMask` depend
  on the user, whom an `IMonitoringNodeProvider` does not know when it reports a
  value. For an item on one of them, `QueueValue` only tells that the attribute
  changed: the host then reads it with `ReadAsync` for the current user of the
  subscription, and the client gets that value. Return the new value from `ReadAsync`
  before you report it. Several reports that wait for one read are one change. A report
  that arrives during a read causes another one, and the client gets both values, so a
  provider that reports faster than it is read does not hold them back.
- An `IMonitoringNodeProvider` reports values the way the client asked for them. Apply
  the `IndexRange` and the `DataEncoding` of the item to a copy of the value, for
  example with `BaseVariableState.ApplyIndexRangeAndDataEncoding`, before you call
  `QueueValue`. Report the error, such as `Bad_IndexRangeNoData`, when a value cannot
  be transformed.
- The host validates the attribute and the filter of a monitored item before an
  `IMonitoringNodeProvider` gets the request, and the item applies the filter. To modify
  an item, call `Modify` of the `IProviderMonitoredItemModifier` of the request with the
  revised sampling interval and queue size. It applies them with the validated filter of
  the operation and sets the result. The items refuse a direct `ModifyAttributes`.
- The queue of an item is never larger than `MaxNotificationQueueSize` of the server
  configuration, whatever size the provider passes on.
- The sampling interval of an item is never shorter than `MinSupportedSamplingInterval`
  of the server configuration and the `MinimumSamplingInterval` attribute of the node,
  which the host reads for itself with `ReadAsync`, as for the items it samples. No limit
  applies when that attribute is 0, for a node that reports continuously. Sample the
  source with the `SamplingInterval` of the item after `Create` or `Modify`, not with
  the value the provider passed on.
- A provider can own types. Return their supertype as an inverse `HasSubtype`
  reference: the type tree of the server does not have them, so the host asks the
  provider when a Browse, a path translation or a call depends on a subtype. This
  also holds for the nodes of in-memory node managers with references of such a type.
- A type of an in-memory node manager can derive from a type of a provider. The type
  tree then takes over the type of the provider and its supertypes, as they are at that
  time, until the last type that needs them is deleted. Browse and path translations still ask
  the provider for the supertype, which a replacement can have changed. As with all types, they stay
  when the node manager is removed at runtime. The registration asks the provider, so
  register the provider before that node manager, and add such a type at runtime with
  an asynchronous method.
- The items of an `IMonitoringNodeProvider` cannot move to another provider: items
  of a durable subscription answer `Bad_NotSupported`, and a runtime reload or
  removal of the provider fails with a `NotSupportedException` while clients
  monitor its nodes.
- `IExternalReferenceTarget.AddReferencesAsync` gets the references on the nodes for
  which `ResolveAsync` returns a handle, and no others. Ignore one the node has already.
- `IExternalReferenceTarget.RemoveReferenceAsync` returns whether the reference
  existed. The host treats a reference that is already gone as removed; throw when
  it exists and cannot be removed.
- A provider can be reloaded at runtime with another raw provider. The host adds the
  references other node managers declared on the nodes to the replacement, and removes
  the other side of a reference whose node the replacement does not have. The metadata decides:
  a handle alone does not prove that the node exists, and the reload fails when the metadata cannot
  be read. When there are such references, the replacement has to implement
  `IExternalReferenceTarget`; without it the reload fails with a `NotSupportedException`.
  The old provider serves until the replacement is published, so both get the references that
  change in between: first the old one, then the replacement. When one of them fails, the host
  takes the change back at both, and the caller gets the failure. For that it asks for the
  references of the node first, and changes nothing when the provider cannot answer.
- When a provider goes for good, the host removes the other side of the references on its nodes.
  It asks for the metadata of these nodes before `StopAsync`, because another node manager with the
  same namespace can own them.
- The host changes the references of a provider one at a time, and names a target on
  this server with its namespace index.
- A provider that is no `IExternalReferenceTarget` cannot keep references other node
  managers add to its nodes. The server logs a warning for those declared at startup.
  Adding one at runtime fails with `Bad_NotSupported`, and the other end does not keep
  its half either.
- Without `IWritableNodeProvider` writes answer `Bad_NotWritable`; without
  `ICallableNodeProvider` calls fail before they reach the provider. Event
  monitored items answer `Bad_NotSupported`; history answers
  `Bad_HistoryOperationUnsupported`; the node management services answer
  `Bad_UserAccessDenied`.

## Provider context

A node manager receives an `INodeProviderContext`, not the server. The host
creates one per node manager instance (`NodeProviderContext.Create(IServerInternal)`,
or `server.AsNodeProviderContext()` in hosts and tests) and passes it to
`IAsyncNodeManagerFactory.CreateAsync`; the replacement a reload stages gets the
context of its staging server. The context has:

| Member | Content |
| :--- | :--- |
| `NamespaceUris`, `ServerUris`, `TypeTree`, `Factory`, `MessageContext` | the server tables |
| `Telemetry`, `TimeProvider` | logging, metrics and the server clock |
| `DefaultSystemContext` | copy it (`Copy(operationContext)`) for callbacks |
| `ServerObject`, `IsRunning`, `CurrentState` | the Server object and the server state |
| `ReportEvent(Async)`, `ReportAuditEvent`, `Auditing` | event and audit reporting (the context is an `IAuditEventServer`) |
| `AddressSpace` (`IAddressSpaceDirectory`) | the other node managers: `ResolveAsync`, `FindNodeAsync`, `Providers`, `FindProviders<T>`, internal `Browse`/`Read`/`Write`/`Call`, namespace registration, and adding and removing references on their nodes |
| `Services` (`IServerServices`) | `ServerNodeManager`, `Diagnostics`, `Capabilities`, `ServerConfiguration`, `NamespaceMetadata`, `RoleManager`, `IdentityRegistry`, `UserManagement`, `AggregateManager`, `ResourceManager`, `SessionManager`, and `GetService<T>()` for capability interfaces of the server (historian and alias-name registries, ...) |

The members that also exist on `IServerInternal` keep their names. The context
does not lead back to the server: `GetService<T>()` returns null for the server
interfaces. Do not cast the context to a capability interface; such a cast
compiles but fails at run time. Ask `Services.GetService<T>()` instead.

`AsyncCustomNodeManager.Context` exposes the context of a manager:

```csharp
public sealed class MyNodeManager : AsyncCustomNodeManager
{
    public MyNodeManager(INodeProviderContext server, ApplicationConfiguration configuration)
        : base(server, configuration, "urn:example:machine")
    {
    }

    public ValueTask LinkAsync(NodeId source, NodeId target, CancellationToken ct)
    {
        // a reference on a node of another node manager
        return Context.AddressSpace.AddReferencesAsync(
            source,
            [new ReferenceNode { ReferenceTypeId = ReferenceTypeIds.Organizes, TargetId = target }],
            ct);
    }
}
```

A reference added at run time whose source no node manager owns is ignored. Add
it once the owner is registered, or declare it at activation in the
`ExternalReferences` set of the manager.

## Server vs custom node managers

`ServerNodeManager` is the built-in owner of the namespace-0 server nodes. It derives from
`AsyncCustomNodeManager` and therefore shares its NodeState-based service,
monitoring, and synchronization infrastructure. For application models, prefer
source-generated managers or an application-owned `AsyncCustomNodeManager`.

### Storage and data structures

| Concern | ServerNodeManager / AsyncCustomNodeManager |
| :--- | :--- |
| Nodes | `NodeState` instances indexed by `PredefinedNodes` |
| Service handles | Validated `NodeHandle` objects |
| Namespace ownership | The server node manager owns namespace 0 and the diagnostics namespace; application managers declare their namespaces |
| Synchronization | Awaitable manager operations and privately synchronized node state |

The manager does not expose a node's internal lock. Follow the
[threading contract](#threading-contract-for-nodes-and-browsers), not an external
`lock (node)`.

### Extensibility

Use the generated `Configure` partial and fluent callbacks for model behavior.
For specialized services, use `AsyncCustomNodeManager`'s asynchronous extension
points. The server node manager is server infrastructure, not the preferred
home for application business logic.

### Operational behaviour

#### Reading & Writing

The async manager takes the node from each routed operation (see the
[implementer contract](#implementer-contract)) and delegates attribute access to
`NodeState.ReadAttributeAsync` / `WriteAttributeAsync`. The server node manager inherits that path.
Type/rank checks, access checks, audit reporting, and
semantic-change notifications remain part of the manager service path; directly
mutating a node value is not a replacement for a client Write service call.

#### Value sources

A variable's Value comes from exactly one `BaseVariableState.ValueSource`:

| Source | Create with | Use for |
| --- | --- | --- |
| Stored (default) | `VariableValueSource.Stored` | the value cached on the node; writes update it |
| Callback | `VariableValueSource.Callback(read, write)` or `new CallbackValueSource(read, write)` | a computed value or a write hook on one variable |
| External | `VariableValueSource.External(provider, address)` | many variables backed by one device, PLC or database |

Callbacks come in two shapes. The synchronous `ValueReadHandler` /
`ValueWriteHandler` (`ServiceResult (NodeCallbackContext, BaseVariableState,
ref Variant)`) cover the common case; the framework applies index ranges and
data encodings. The asynchronous `ValueReadCallback` /
`ValueWriteCallback` receive a `ValueReadRequest` / `ValueWriteRequest` and
return a `ValueReadResult` / `AttributeWriteResult`. A null direction falls back
to the stored value. Set `CallbackValueSource.SupportsIndexRangeWrites` when the
write callback applies `request.IndexRange` itself; otherwise index-range writes
are rejected with `Bad_WriteNotSupported`.

`variable.OnRead(handler)` and `variable.OnWrite(handler)` set one direction and
keep the other, so a read handler and a write handler combine into one callback
source. They throw `InvalidOperationException` on a variable with an external
source; assign `ValueSource` to replace it.

```csharp
temperature.OnRead((context, node, ref value) =>
{
    value = Variant.From(sensor.Read());
    return ServiceResult.Good;
});

setpoint.ValueSource = new CallbackValueSource(
    async (context, node, request) =>
        new ValueReadResult(Variant.From(await plc.ReadAsync(context.CancellationToken))),
    async (context, node, request) =>
        new AttributeWriteResult(await plc.WriteAsync(request.Value, context.CancellationToken)));
```

An `IValueIo` normally receives its Value reads in one `ReadAsync` batch in
request order. For interleaved providers A, B, A, a budgeted Read can fetch
both A values together while still running completion middleware in A, B, A
order. For optional values waiting behind other providers, the manager reserves
space using the scalar type or the configured string or byte string quota.
When the bound is unknown or would exceed the remaining read-ahead budget,
the manager defers the later A value to another batch. It does not assume a
cached sample bounds a future one. It selects the session's translation before
deciding whether to retain a payload. The dispatcher checks the final
response after applying timestamps and adding operation diagnostics.
A node with node middleware is read on its own so the middleware sees it.
Writes are batched the same way: the Value writes of one Write request to
variables of one `IValueIo` (without node middleware, writable) reach a single
`WriteAsync` call in request order, after the access, type and timestamp checks
and before the stored values, audit events and change notifications are
committed. A write rejected by the I/O leaves its variable unchanged. With
`ExternalValueSource.Writable = false` (or a `CallbackValueSource` without a
`Write` callback) a write updates the stored value instead, as it did for a
variable with only a read handler; restrict the access level, or reject the
write in `ValidateValueWrite` or node middleware, to make the variable read-only.

A Read honours its `MaxAge` (OPC 10000-4, 5.11.2) for the Value of a variable
with an external source. The variable caches the last value the server received
from the source: a `MonitoredValue.ReportAsync`, or a write the I/O accepted.
The age of that cache is the time since the server received it, not the source
timestamp of the value, so a value that has not changed at the device for an
hour is still fresh if it was reported a second ago, and a cache that stopped
being refreshed (monitoring stopped, the device went quiet) ages out.

| `MaxAge` | Value of an external variable |
| --- | --- |
| `0` | always read from the `IValueIo` |
| `> 0` | the cached value when it is no older than `MaxAge` milliseconds, otherwise read from the `IValueIo` |
| `>= Int32.MaxValue` | the cached value whatever its age |

A cached value is only served when it came from the source: the value loaded
with the node, and a value the application stored on the variable afterwards
(`variable.Value`, `variable.StatusCode`), are never served from the cache, so
such a read goes to the I/O for any `MaxAge`. A value served from the cache
keeps its source timestamp and status code, and its `ServerTimestamp` is the
time the server received it (also when the clock of the device is ahead), so the
client can see its age. A read of the I/O does not refresh the cache. Assigning
another `ValueSource` makes the cache of the old one stale, and so does a write
with an index range (the I/O confirmed only the written elements). When writes
of several requests to one variable overlap, the cache keeps the value the
server got from the source last, even if an older request commits later.
Stored values are always current and callback sources are always called, so
`MaxAge` does not change their reads. A node with node middleware, and a node read through `ValidateNodeAsync`, always read the
source.

A synchronous `ReadValue` / `WriteValue` call on a variable whose source only
completes asynchronously returns `Bad_NotSupported`. The services always use the
asynchronous path. To validate a value before it is stored, override
`BaseVariableState.ValidateValueWrite` or add node middleware.

Callbacks receive a `NodeCallbackContext` instead of an `ISystemContext`. It
carries the `SystemContext`, the request `CancellationToken`, the
`OperationContext`, `UserId`, `SessionId` and `UserIdentity`; `Opc.Ua.Server`
adds `ServerContext`, `Server`, `RequestContext` and `Session`. The fluent
builders also accept the 2.0 `ISystemContext` callback shapes and adapt them to
these callbacks (see [the 2.1 migration guide](migrate/2.1/node-managers.md#fluent-api)).

#### Pushing values from a source

A value source either reports its changes or has to be polled
(`VariableValueSource.ReportsChanges`). Stored and callback sources report: a
write, or `ClearChangeMasksAsync` after the application changed the value,
reaches subscribers at once. An external source reports when its `IValueIo` also
implements `IValueMonitor`; otherwise the manager's shared sampler polls it (see
[sampler policy](AsyncServerSupport.md#monitored-item-manager-selection)).
Set `ReportsChanges` or `Monitor` on any source to override that:

```csharp
sealed class PlcIo : IValueIo, IValueMonitor
{
    public ValueTask StartMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values)
    {
        foreach (MonitoredValue value in values.Span)
        {
            // value.Address, value.SamplingInterval: subscribe or change the rate
            value.State = m_plc.Subscribe(value.Address, value.SamplingInterval,
                v => value.ReportAsync(new DataValue(v)));
        }
        return default;
    }

    public ValueTask StopMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values)
    {
        foreach (MonitoredValue value in values.Span)
        {
            ((IDisposable)value.State!).Dispose();
        }
        return default;
    }
    // ReadAsync / WriteAsync as before
}
```

The manager keeps one `MonitoredValue` per monitored variable. It calls
`StartMonitoringAsync` when the first enabled item appears and again whenever
the fastest sampling interval of the enabled items changes, and
`StopMonitoringAsync` when the last one is deleted or disabled; each call batches
the values of one monitor. A value reported through `MonitoredValue.ReportAsync`
goes to the pushed items of the variable without a read, after each
subscriber's access checks and the node middleware (`OnReading` may reject it,
`OnRead` may change it, as for a read). It is stamped once: a missing source
timestamp becomes the receive time, and the server timestamp is the receive
time. It is also stored, under the variable's `CopyPolicy`, as the node's
cached value, status code and timestamp (`BaseVariableState.Value`), so code in the server
sees the latest reported value, and a Read with a `MaxAge` the report meets is
answered from it without reading the source (see [Value sources](#value-sources)).
A stopped value reaches no item, but its reports still update the cache.
Start and stop notifications, once the registry recorded them, are not
cancelled with the request that caused them, and disposing the node manager
stops every started value, so a monitor can release its device subscription.
`AsyncCustomNodeManager.GetMonitoredValue`
returns the current monitored value of a variable.

#### Concurrency contract for value sources

`AsyncCustomNodeManager` has no manager-wide write lock:

- Writes to one node are serialized, in request order, whenever the write reads
  before it writes or runs node code: a callback source, node middleware, an
  index range or OptionSet merge, a Property, a non-Value attribute, or auditing.
  Writes to different nodes, from one request or from several sessions, run
  concurrently; a slow write callback delays only later writes to its own node.
- A plain Value write of a stored variable takes no lock: it commits atomically
  in the variable, and concurrent writers of one node are last-writer-wins. A
  `ValidateValueWrite` override of a stored variable can therefore run
  concurrently for the same node; add node middleware (or a callback source) if
  it needs exclusive access.
- Batched external writes are not serialized per node: an `IValueIo` may receive
  two batches at once and orders writes to the same address itself.
- Reads, sampling and value reports never wait for writes. A read can observe a
  value a concurrent write has not yet committed to the node.
- `IValueIo` and `IValueMonitor` calls of different requests can overlap. Start
  and stop notifications of one manager never overlap each other.
- History updates are serialized per node by the historian. Method calls take
  no manager lock; a method that changes several nodes coordinates itself.

#### Attribute middleware

`AttributeMiddleware` observes or rejects attribute reads and writes. Attach it
to a node (`node.UseMiddleware(m)`, fluent `.UseMiddleware(m)`) or to every node
of a manager (`AsyncCustomNodeManager.UseMiddleware(m)`). The order is: manager
`OnReading`/`OnWriting`, node `OnReading`/`OnWriting`, the access, node
`OnRead`/`OnWritten`, manager `OnRead`/`OnWritten`. A rejected access still
runs the `OnRead`/`OnWritten` callbacks with the error. Manager middleware runs
on the Read and Write services, not on monitored-item sampling.
Every manager starts with `InstrumentRangeMiddleware`, which rejects writes
outside an AnalogItem's `InstrumentRange` with `Bad_OutOfRange`; remove it with
`RemoveMiddleware(InstrumentRangeMiddleware.Instance)`.

#### Write cache suppression

For write callbacks and external sources, successful results normally
copy the requested value, status and source timestamp into the node cache.
An external committed-state publisher can opt out for that operation:

```csharp
return new AttributeWriteResult(result)
{
    SuppressCacheUpdate = true
};
```

This returns the handler's result without changing cached data or manufacturing
a value-change mask. Access, type and writable-metadata checks still run.
The external publisher owns observation updates and their notifications; for an
indexed write, the handler also owns applying the range to its authoritative data.
The default is `false`, so existing handlers and ordinary write-through variables
keep their current behavior. Suppression does not turn an uncommitted or failed
command into a successful write.

#### Method Calls

Use `CallAsync` and the asynchronous overrides for work that can suspend.
The awaitable path completes only after that work finishes. It applies
node ownership, method resolution, role-permission checks, and
argument-result handling.

A method has one binding, `MethodState.OnCall`, a `MethodCallHandler`:

```csharp
reset.OnCall = async (context, call) =>
{
    if (!call.InputArguments[0].TryGetValue(out uint channel))
    {
        return StatusCodes.BadInvalidArgument;
    }
    call.OutputArguments[0] = Variant.From(await device.ResetAsync(channel, context.CancellationToken));
    return ServiceResult.Good;
};
```

`call.OutputArguments` is pre-sized to the declared outputs. Use
`MethodCall.FromSync(...)` to bind a synchronous handler (fluent builders take
one directly: `.OnCall((context, call) => ...)`), and
`call.Complete(MethodInvocationResult)` to return operation diagnostics and
per-input results. Generated method states (`XMethodState`) expose a typed
`OnCall` that receives the unpacked inputs and returns an `XMethodStateResult`.
Subclasses override `CallAsync(NodeCallbackContext, MethodCall)`.

A method without an `OutputArguments` property has no declared outputs; its
handler returns outputs with `call.SetUndeclaredOutputArguments(...)`.

Framework types bind some of their methods themselves: the condition methods
(Enable, Disable, AddComment, Acknowledge, Confirm, Shelve, ...) and the
program state machine causes. Such a built-in binding is marked with
`MethodState.MarkOnCallAsDefault()` (`HasDefaultOnCall` is then `true`). An
application binding, set directly or through the fluent `OnCall`, replaces it,
and the type does not reinstall its default over an application binding when
it initializes again. The fluent `OnCall` rejects a method that already has an
application binding with `BadConfigurationError`.

#### Browsing and path translation

Both manager bases browse through `NodeState.CreateBrowser`, validate browse
permissions, and participate in cross-manager path resolution. The async manager
uses `INodeBrowser.NextAsync` for iteration; see the
[browser contract](#threading-contract-for-nodes-and-browsers).

Browse continuation ownership transfers explicitly between the dispatcher,
node manager, and session store. Permission rejection, metadata/fetch
failure, and cancellation release the claimed point. If a batch is
canceled, any earlier retained pages that were not returned to the client
are released too. Successful continuation pages remain owned by the
session until resumed, released, or expired.

#### Runtime subtype replacement (`ReplaceInstanceAsync`)

`AsyncCustomNodeManager` implements the `IAddressSpaceEditorProvider` capability interface; its `AddressSpace` editor (see [The address space editor](#the-address-space-editor)) has `ReplaceInstanceAsync`. It swaps an already-registered instance node for a **differently-typed instance** (typically a generated subtype) at runtime, while preserving the node's identity in the address space:

* the replacement inherits the existing node's `NodeId`, `BrowseName`, `SymbolicName`, `DisplayName` and `ReferenceTypeId`;
* children shared by both types (matched by `BrowseName` at any depth) keep the existing child's `NodeId` and value, so well-known instance NodeIds survive the swap;
* children that only exist on the replacement take their `NodeId` from a caller-supplied `BrowseName → NodeId` map, or a freshly minted one;
* the old subtree is removed and the new one runs the registration pipeline (instance hooks included) into the manager's `PredefinedNodes` index, and a `ModelChange` is emitted (subject to `ModelChangeEmissionEnabled`) so live clients observe the new type definition and members.

**When to use it.** Reach for this capability when a well-known instance node's concrete type is a *runtime* decision — for example modelling `Server.ServerRedundancy` as `TransparentRedundancyType` vs `NonTransparentRedundancyType` from configuration, and changing that mode live (see `Opc.Ua.Redundancy.Server.ServerRedundancyController`). It is the right tool whenever you would otherwise mutate a node's `TypeDefinitionId` in place and hand-build the subtype-specific children.

**When not to use it.** If you only need to re-index an already-reparented replacement of the *same* type (e.g. promoting a passive nodeset node to a typed proxy), an [instance hook](#instance-hooks) with a `create` factory upgrades the node as it is registered. (Inside `Opc.Ua.Server`, `RoleStateBinding` and the `ServerConfigurationService` passive→typed promotion still use the internal index-only `ReplacePredefinedNode(nodeId, node)` swap.) If you are *creating* a new node subtree, use `AddressSpace.AddNodeAsync` / `AddressSpace.CreateInstanceAsync` or the fluent `CreateInstance<TState>(...)` builder instead.

Create the replacement with the generated `CreateInstanceOf<Type>` factory, then hand it to the editor of the manager that owns the node:

```csharp
// server.ServerNodeManager (or any AsyncCustomNodeManager) exposes the editor.
if (server.ServerNodeManager is IAddressSpaceEditorProvider provider)
{
    ISystemContext context = server.DefaultSystemContext;
    ServerObjectState serverObject = server.ServerObject;
    var existing = serverObject.ServerRedundancy;

    // Build the target subtype instance (typed, generated).
    NonTransparentRedundancyState subtype = context.CreateInstanceOfNonTransparentRedundancyType();

    await provider.AddressSpace.ReplaceInstanceAsync(
        existing,
        subtype,
        new ReplaceInstanceOptions
        {
            // well-known NodeIds for members that only exist on the subtype
            NewChildNodeIds = new Dictionary<QualifiedName, NodeId>
            {
                [new QualifiedName(BrowseNames.ServerUriArray, 0)]
                    = VariableIds.Server_ServerRedundancy_ServerUriArray
            },
            // keep the parent's typed backing slot in sync (setters don't reparent)
            OnReplaced = node => serverObject.ServerRedundancy = (ServerRedundancyState)node
        },
        cancellationToken);
}
```

When the owner is not known up front, `server.FindNodeManagers<IAddressSpaceEditorProvider>()` lists the candidates; the owner is the one whose `AddressSpace.Find(nodeId)` returns the node.

The operation is deliberately exposed as a capability interface method rather than a construction-time fluent builder: the fluent `INodeBuilder` surface models building a node *before* it is registered, whereas subtype replacement mutates a node that is already live in the address space. Callers that already hold a fluent builder can still create the replacement instance with `CreateInstance<TState>(...)` and then pass the built node to the capability.

### Monitoring and subscriptions

Monitoring is push-first. The server node manager pushes every item; its
diagnostics service samples the diagnostics variables itself. An application
`AsyncCustomNodeManager` pushes the items of sources that report their changes
and polls the rest with one shared sampler, as its `ValueSamplingPolicy` selects
(`Auto` by default, `Always` to sample every data-change item, `Never` to sample
none). Both paths support filter validation, event subscriptions, condition
refresh, and role checks. See
[monitoring selection](AsyncServerSupport.md#monitored-item-manager-selection)
for the policies and [pushing values from a source](#pushing-values-from-a-source)
for sources that monitor their values.

For terminal observations before deleting dynamic nodes, use the
[final-value publication barrier](#final-value-publication-before-node-removal),
not `ClearChangeMasksAsync` alone.

A sampling group checks the Read permission of an item through
`ValidateRolePermissionsAsync` when it starts sampling the item, and reuses the
verdict until one of its inputs changes: the Session or its effective identity
(ActivateSession with another user, or granted roles refreshed after a role
change), the item's node handle, the `RolePermissions` or `UserRolePermissions`
of any `NodeState`, or the default permissions of a namespace. A revoked
permission therefore yields `BadUserAccessDenied` within one or two sampling
cycles, as before. Each item
is also revalidated at least once per second, which bounds the delay for
permissions a node manager computes without such a change, for example through
`OnReadRolePermissions`.

Periodic sampling also retains a successful exact-source read verdict alongside
the role verdict. Reuse requires the same manager, node, attribute, owner context,
identity-refresh generation, permission epoch, endpoint, secure channel,
transport, security mode and access restrictions. A namespace metadata replacement
or a namespace-default permission change invalidates the verdict. Failed
exact-source checks are not cached; permission callbacks, dynamic namespace
defaults and registered Value read policies still run on each sample. Generation
admission and the current-source queue check remain mandatory even on a cache hit.

Sampling uses the shared subscriber context with the group's operation diagnostics
mask and its stable per-manager system-context copy. Sessionless items retain
their own identity-keyed context instead of sharing a prior session's grant.
Different diagnostics masks use separate bounded slots; a context change
invalidates the sampled verdict, and the weak template table does not retain
retired managers.
An ordinary request that owns its routing pin retains its per-manager copies until
the operation is disposed, because the pin already protects those manager
generations. Unpinned operations and operations borrowing a routing view retain
only their first copy directly and weakly key further copies. Acquiring a pin
after a lookup preserves the existing copies and their weak ownership. Switching
to subscriber caching releases the directly retained copies.
Identity, endpoint, secure-channel and preferred-locale changes replace the
cached subscriber context. If a session rebinds its channel while a read or
authorization callback is suspended, the sampling pass rejects the stale
channel context instead of queuing its value.

For an asynchronous, caller-specific Value read policy, register
`AsyncCustomNodeManager.RegisterValueReadAuthorization(node, authorize)` and keep
its disposable registration for the binding's lifetime. The policy runs at
monitored-item admission and each subscriber delivery, independently of cached
role verdicts. It receives the subscriber's current identity and session context,
not the context that reported a change. Endpoint access restrictions are also
rechecked around awaited reads and authorization. A value read callback check alone
does not authorize a shared notification snapshot.

The default session retains its original endpoint contract separately from the
last successfully accepted channel's transport evidence. Reactivation cannot
reduce effective confidentiality merely by retaining the same UA security mode
and policy: an HTTPS-to-plaintext-TCP downgrade is rejected before rebinding,
protecting values already queued for Publish as well as future notifications.
Confidential HTTPS-to-HTTPS or HTTPS-to-WSS transitions retain their supported
behavior; this is not a blanket transport-profile equality rule.

Retiring the registration denies further reads with `BadShutdown`, including
work already awaiting the policy; a replacement registration can authorize new
work. Binding shutdown must cancel and drain its admitted asynchronous work
before releasing callback resources.

#### Sampling interval revision

When a client creates or modifies a monitored item the node manager revises the
requested `samplingInterval` before the server returns it in
`revisedSamplingInterval`. Three inputs take part:

| Input | Where it comes from |
| :--- | :--- |
| Requested sampling interval | `MonitoringParameters.SamplingInterval`; a negative value means "use the default sampling interval" (see below) |
| Node minimum | `BaseVariableState.MinimumSamplingInterval` of the monitored node, and only for the `Value` Attribute |
| Server minimum | `ServerConfiguration.MinSupportedSamplingInterval`, published in `Server.ServerCapabilities.MinSupportedSampleRate` |

The rule applied by `SubscriptionManager.CalculateRevisedSamplingInterval` is:

1. A requested interval below zero is resolved to the default sampling interval:
   the **publishing interval of the subscription** when the item is created, and
   the item's **current sampling interval** when it is modified. A
   `ModifyMonitoredItems` call that leaves the sampling interval unspecified
   therefore does not silently retune the item.
2. If the node declares `MinimumSamplingIntervals.Continuous` (`0`) for the
   `Value` Attribute, it reports by exception and **no** lower bound is applied —
   the requested interval is returned unchanged.
3. Otherwise the interval is raised to the larger of the node minimum and
   `MinSupportedSamplingInterval`. Attributes other than `Value`, nodes that
   declare `MinimumSamplingIntervals.Indeterminate` (`-1`), and nodes that are
   not Variables are only bound by `MinSupportedSamplingInterval`.
4. `double.MaxValue` is capped to one year.

Event monitored items do not sample and are not affected.

`MinSupportedSamplingInterval` defaults to `0`, which means the server does not
impose a server-wide lower bound. Configure it in XML:

```xml
<ServerConfiguration>
  <!-- ... -->
  <MaxNotificationsPerPublish>1000</MaxNotificationsPerPublish>
  <MinSupportedSamplingInterval>2000</MinSupportedSamplingInterval>
  <!-- ... -->
</ServerConfiguration>
```

or with the fluent configuration builder:

```csharp
application.Build(applicationUri, productUri)
    .AsServer([endpointUrl])
    .SetMinSupportedSamplingInterval(2000);
```

With `MinSupportedSamplingInterval` set to 2000 ms, a client that requests a
10 ms sampling interval on a node that declares a minimum of 100 ms is revised
to 2000 ms; a node that declares 5000 ms still wins and is revised to 5000 ms.

`AsyncCustomNodeManager` picks the configured value up
automatically through its `MinSupportedSamplingInterval` property. Node
managers that implement `IAsyncNodeManager` directly can call
`SubscriptionManager.CalculateRevisedSamplingInterval` to apply the same rule.

#### Final-value publication before node removal

`AsyncCustomNodeManager` implements `INodeValuePublication` for terminal
observations such as a completed production job. Stop the subtree's producers,
keep its values unchanged, and await the owning manager's barrier before deletion:

```csharp
await manager.WaitForValuePublicationAsync(
    [job], TimeSpan.FromSeconds(10), cancellationToken);
cancellationToken.ThrowIfCancellationRequested();
await manager.AddressSpace.RemoveNodeAsync(job.NodeId, cancellationToken);
```

Completion means final Value notifications entered **responses to real Publish
requests**, not merely a queue, transport delivery or client acknowledgment.
Only the terminal queue entry counts; an earlier equal-valued notification
cannot satisfy the barrier.
The barrier makes permission-checked final reads, preserves index ranges and
protects pending terminal samples from overwrite. Ordinary refreshes should
continue using `ClearChangeMasksAsync` without waiting for Publish requests.

Membership is a snapshot of reporting Value items with live sessions;
descendants are included. New subscriptions, event/non-Value items and
detached durable subscriptions are outside it. Losing a captured subscriber
releases its obligation; disabling publishing does not. There is no atomic
subscription-admission/deletion transaction.

The default deadline is 30 seconds; explicit deadlines must be positive and
finite. Timeout, cancellation, read/permission failure, transfer or unsupported
aggregate/custom items fail rather than imply delivery. **Retain the nodes on
failure.** Never await the barrier while holding a gate its callbacks need.

### History

The server node manager inherits the async manager's history dispatch rather than maintaining a
separate `ILocalNode` history path. Advertising history access does not itself
provide storage: configure the appropriate historian provider and node handlers.
See [Historical Access](HistoricalAccess.md) for provider contracts, read/update
operations, and capability advertisement.

### Security

Both manager bases participate in access-level, attribute-write, and role-permission
checks. The server node manager uses the async base's implementation. Application callbacks must
preserve those service checks and enforce any additional data-source permissions.
See [role-based user management](RoleBasedUserManagement.md).

### Threading contract for nodes and browsers

A `NodeState` synchronizes itself. Its attributes, children, notifiers and references each sit
behind a private lock inside the node, and `NodeState.CreateBrowser` holds a browse lock while it
assembles the browser. **No caller — inside or outside the stack — may take a lock on a node
instance.** A `lock (node)` is a lock on a monitor that guards nothing: every path that touches the
node's data takes the node's own locks instead, so the two never interlock. This is enforced by
convention rather than by the compiler, so the rule is: if you feel the need to lock a node, the
operation you want is missing from `NodeState` — add it there.

The `PredefinedNodes` index and the async manager's `RootNotifiers` index
support concurrent direct writes. Their
`TryRemove(nodeId, node)` and `TryUpdate(nodeId, replacement, node)` methods
only change the entry if it still contains that exact node instance; a
different node with the same NodeId is retained even if the nodes compare
equal. Index operations do not make a transaction of the node's children,
references, or the rest of the address space.

| You want | Use |
| --- | --- |
| A consistent read of one attribute | `ReadAttribute` / `ReadAttributeAsync` — already guarded |
| A consistent read of several attributes | `ReadAttributes` — each attribute is guarded; there is deliberately no cross-attribute transaction |
| A consistent snapshot of the references | `GetReferences`, `GetChildren` — already guarded |
| Add a reference only if it is absent | `AddReferenceIfMissing` — the check and the insert are one critical section |
| Everything browsable, without locking the node | `CreateBrowser` — the node guards the build |

**What `CreateBrowser` does and does not promise.** Browser construction on a node is
serialized, so two concurrent browses do not interleave their `PopulateBrowser` /
`OnPopulateBrowser` work — a handler that mutates the node during population depends on that.
The browser is a point-in-time copy: later changes to the node do not appear in it. It is **not**
an atomic snapshot across the node's children, notifiers and references. Writers take those
collections' own locks, not the browse lock, so a browser built while a writer runs can pair
children from before a change with references from after it. Each collection is read
consistently; the combination is not a transaction. Making it one would mean funnelling every
child, notifier and reference write through the browse lock, which is a far larger contract than
browsing needs.

An **`INodeBrowser` is single-consumer.** It performs no synchronization of its own and belongs
to whoever created it. Where a browser outlives a single service call — the instance parked in a
continuation point for `BrowseNext` — its owner serializes access to it: `AsyncCustomNodeManager`
does so through the continuation point's `BrowserContext`. A derived browser must not add locking of its own; `NodeBrowser` does not
expose one to inherit.

An **`INodeBrowser` is iterated through `NextAsync`** by the async server paths. `Next()` and
`NextAsync(CancellationToken)` drain the same sequence, and the default `NextAsync` simply wraps
`Next()`, so a browser that only overrides `Next()` works unchanged. `AsyncCustomNodeManager`
drives both `BrowseAsync` and `TranslateBrowsePathAsync` through `NextAsync`, which gives a
browser whose references come from I/O — an aggregating server that browses another server, a
device, a file system — a place to `await` instead of holding a request worker on a blocking
call. Creation stays synchronous: `OnCreateBrowser` and `CreateBrowser` build the browser under
the node's browse lock, so the fetch happens lazily on the first `NextAsync`, not in the
constructor.

```csharp
public sealed class RemoteBrowser : NodeBrowser
{
    public override async ValueTask<IReference?> NextAsync(CancellationToken cancellationToken)
    {
        // In-memory references first, exactly as the base class hands them out.
        IReference? reference = base.Next();
        if (reference != null)
        {
            return reference;
        }

        m_remote ??= await m_session.BrowseAsync(..., cancellationToken).ConfigureAwait(false);
        return m_remote.Count > 0 ? m_remote.Dequeue() : null;
    }

    // Synchronous consumers still exist (the nodeset exporter);
    // bridge them rather than duplicating the fetch.
    public override IReference? Next()
    {
        return NextAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }
}
```

Three rules follow for node types that customise browsing:

* An override of `PopulateBrowser` runs with the node's browse lock held. Keep it to in-memory
  work — the lock is held for its duration, so blocking on I/O there stalls every other browse of
  that node. A browser that has to reach an underlying system does that lazily in its own
  `NextAsync`, outside every node lock, as `DirectoryBrowser` does for the file-system provider.
* A browser that overrides `NextAsync` also overrides `Next()`, because the base `Next()` only
  sees the in-memory references. Bridging `Next()` to `NextAsync` is the usual shape; the async
  server never calls it, so the blocking only ever happens on a synchronous caller's own thread.
* An override of `CreateBrowser` that builds its own browser instead of delegating to
  `base.CreateBrowser` must fill it through `PopulateBrowserSynchronized`. Calling
  `PopulateBrowser` directly leaves construction unserialized against other browses of the same
  node and skips `OnPopulateBrowser` altogether.

### Delivery and callback lifecycle

Composed asynchronous session resources use
`AsyncCustomNodeManager.RegisterSessionClosingHandler` and retain its
registration lease. The existing session-close pipeline awaits each handler
outside manager gates and attempts the remaining handlers after a failure.
Disposing the lease unregisters future calls; manager disposal drains admitted
calls. Overrides of `SessionClosingAsync` must await their base implementation.
A handler must not await disposal of its own manager. The synchronous
`SessionManager.SessionClosing` event remains suitable only for nonblocking
cleanup.

`FluentNodeManagerBase.RegisterNodeResource` attaches one composite resource
to an exact indexed node. Actual node removal and manager disposal await its
cleanup, including disposal-only startup aborts. The resource must join
concurrent disposal calls; Machinery's per-machine resource group supplies
that behavior. This registration does not use value change-mask callbacks,
which can run on an unrelated publisher's execution path.

Event delivery for a node follows enqueue order. The Server node and
nodes opting into parallel event consumers deliver each event concurrently
to independent monitored items, then complete that event before advancing
the shared queue. A slow permission check cannot let a later event overtake
an earlier one; the bounded queue still applies backpressure.

Background event and value delivery use the subscriber's current effective
identity and accepted channel, not the identity that reported a change.
Role invalidation is reconciled before authorization; an asynchronous check
cannot enqueue a result after its captured authorization context changes.

Changes to semantic properties such as `EURange` resample the exact monitored
source under each subscriber's read permissions and channel restrictions.
The semantic-property writer's permission does not authorize reading the
parent value. Both monitored-node and sampling-group consumers own this work
for their lifetime and recheck authorization before queuing the result.
Namespace defaults and registered value-read authorizers apply to these reads
as they do to ordinary monitored delivery.

Monitored-item deletion and mode changes isolate failures by owner.
Already completed results are retained, remaining items for a failed
owner receive an explicit error, and other owners still run. Event
unsubscribe failures likewise do not skip later owners or monitored items.
Request cancellation continues to stop the operation rather than being
converted into an ordinary per-item failure.

Fluent node builders reject new handler registration once graph authoring
is sealed, including callbacks wired directly to node slots. History,
removal, condition-refresh, and monitored-item callbacks on ad-hoc child
and instance builders use the same dispatcher as regular node builders.
A manager without that dispatcher rejects those registrations explicitly.

Monitored-source lifecycle ownership is rechecked after a worker stops.
A superseded deactivate/reactivate cycle keeps its live source rather than
reacquiring it and releasing the replacement. Callback invocation is
coordinated without holding a gate across its asynchronous completion, so
first-subscriber callbacks can still reenter monitoring operations.
Virtual monitored sources register the same shutdown behavior as concrete
sources; every live materialized instance is released at teardown.

## Declaring the address space

An `AsyncCustomNodeManager` describes its address space once, declaratively,
and the host activates that description in one step. After activation every
change goes through one editor, `NodeManager.AddressSpace`. The design is
tracked in issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735); the
[2.1 migration notes](migrate/2.1/node-managers.md#declarative-address-space-build-and-the-address-space-editor)
map the removed 2.0 methods to it.

```text
DefineAddressSpace(AddressSpaceDefinitionBuilder)   describe (sync, no I/O)
        |  Build()
        v
AddressSpaceDefinition (immutable)                   sources, hooks, bindings, steps
        |  CreateAddressSpaceAsync (host, once, not virtual)
        v
activation                                           namespaces -> sources (+ instance hooks)
        |                                            -> configure steps -> authored nodes
        |                                            -> node hooks/bindings -> references
        |                                            -> seal -> activated steps
        v
IAddressSpaceEditor (NodeManager.AddressSpace)       every later add / remove / reference change
```

### The definition and its builder

Override `protected virtual void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)`
and call the base implementation **first**, so the hooks and steps of a base
class (for example the fluent `ConfigureAsync` pass of `FluentNodeManagerBase`)
run before those of the derived class. The method only describes: it must not
touch the address space or do I/O. The manager calls it once, the first time
`Definition` is read (at the latest by `CreateAddressSpaceAsync`), and freezes
the builder into an immutable `AddressSpaceDefinition`; reading `Definition`
from inside `DefineAddressSpace` throws `InvalidOperationException`.

```csharp
protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
{
    base.DefineAddressSpace(definition);
    definition
        .AddNodes(context => new NodeStateCollection().AddBoiler(context))
        .OnInstanceOf<BoilerState>(ObjectTypeIds.BoilerType,
            (ctx, boiler) => StartSimulationAsync(ctx.SystemContext, boiler, ctx.CancellationToken),
            create: parent => new BoilerState(parent))
        .OnNode<MethodState>(MethodIds.Server_ResendData, (ctx, m) => m.OnCall = OnResendData)
        .BindValue(VariableIds.Foo, VariableValueSource.Callback(read, write))
        .BindMethod(MethodIds.Bar, handler)
        .UseMiddleware(VariableIds.Baz, middleware)
        .Configure(async (activation, ct) => await activation.Editor.AddNodeAsync(folder, ct))
        .OnActivated((activation, ct) => StartTimersAsync(ct));
}
```

| Builder member | Adds |
| --- | --- |
| `AddNodes(Func<ISystemContext, NodeStateCollection>)` | a node source, such as the generated `Add{Model}(context)`; an overload takes an async factory, another a `NodeSource` (`NodeSource.FromFactory`, `FromAsyncFactory`, `FromResource`) |
| `AddNodeSetResource(Assembly, string)` | the nodes of an embedded `.uanodes` / NodeSet resource |
| `OnInstanceOf<TState>(typeId, hook, create?, includeSubtypes)` | an [instance hook](#instance-hooks) |
| `OnNode<TState>(nodeId, hook, optional)` | a [node hook](#node-hooks-and-bindings) |
| `BindValue(variableId, source, optional)`, `BindMethod(methodId, handler, optional)`, `UseMiddleware(nodeId, middleware, optional)` | node hooks that set `ValueSource`, `OnCall` or attribute middleware |
| `Configure(step)` | a step that runs against the indexed address space |
| `OnActivated(step)` | a step that runs after the seal |
| `OnServerReady(step)` | a step that runs once the manager is published and the server is ready, see [Awaited readiness](#awaited-readiness) |
| `OnDeactivating(stop)` | a step that stops what the manager runs, such as a timer, while its nodes still exist; the last one registered runs first |
| `OnDispose(release)` | a step that releases a resource when the manager is disposed, after its nodes are released; the last one registered runs first |
| `AllowNodeManagement()` | the permission for clients to add and delete nodes and references |
| `ValidateMonitoringFilter(validator)` | a check that can refuse the filter of a data change item |
| `Observe(observer)`, `UseHistorian(...)` | an [observer or a historian](#observers-and-the-historian) |
| `ConfigureFluent(builder => ...)` (extension in `Opc.Ua.Server.Fluent`) | a configure step that receives the activation's fluent `INodeManagerBuilder`; the manager must derive from `FluentNodeManagerBase` |

Steps are `AddressSpaceActivationStep` delegates,
`(AddressSpaceActivationContext activation, CancellationToken ct) => ValueTask`.
The context carries `NodeManager`, `Definition`, `SystemContext`,
`NamespaceIndexes` and `Editor` (the manager's `AddressSpace`).

Type and node ids are `ExpandedNodeId`s. One carrying a namespace URI is
resolved against the server namespace table at activation, so a definition
needs no namespace indexes. The manager's namespaces come from its constructor
(`namespaceUris`); `SetNamespaces`, `SetNamespaceIndexes` and the
`NamespaceUris` setter no longer exist. A fluent manager that resolves
unqualified browse paths in another namespace overrides
`DefaultBrowseNamespaceIndex`. A source-generated manager emits
`DefineAddressSpace` itself and calls `partial void Define(AddressSpaceDefinitionBuilder definition)`
last, so a sibling partial adds its hooks and steps there (see
[The generated activation pipeline](#the-generated-activation-pipeline)).

### Activation order

The host calls `CreateAddressSpaceAsync(externalReferences, ct)` once per
manager. It is not virtual; a manager changes what is activated only through
its definition. The steps run in this order:

1. **Bind namespaces.** The manager's namespace URIs are added to the server
   namespace table (idempotent; the constructor already did it for routing).
2. **Register node sources.** Every source is loaded in order; the type nodes
   among their roots enter the type tree first, so instance hooks match
   subtypes the manager defines itself. Each root then runs the registration
   pipeline: NodeId repair, create lifecycle, **instance hooks** (pre-order),
   indexing, children, `OnPredefinedNodeAdded` (children before parent).
3. **Configure steps**, in registration order: `FluentNodeManagerBase`'s
   `ConfigureAsync` pass first, then a generated manager's `Configure`
   partials, then the steps of overrides. Steps may use `activation.Editor`.
4. **Authored nodes** (fluent): the activation builder's staged nodes and
   NodeSet imports are registered.
5. **Node hooks and bindings**, in registration order (see below).
6. **References to other managers**: the reverse-reference pass stages
   references to nodes of other managers. They reach the host's
   `externalReferences` only once the last activated step succeeded; the host
   publishes them once every manager is activated.
7. **Seal** (fluent): no more graph authoring, `NotifyNodeAdded` replay,
   staged root notifiers and simulations start.
8. **Activated steps**, only when every earlier step succeeded. The editor is
   in runtime mode from here: edits emit model change events. The references to
   nodes of other managers are still staged: other managers do not see one that a
   step adds before the last step succeeded, and removing a node or a reference
   drops the staged entry.

A failure in any step propagates out of `CreateAddressSpaceAsync`; the
lifecycle's abort path disposes the candidate manager. A failure or
cancellation of any step, also of an activated one, releases the behaviors
attached to the nodes, removes every node the activation indexed, undoes
the type registrations made ahead of the nodes, and hands none of its staged
references to the host, so no other manager is left with a reference to a
rolled-back node.

The deactivating steps are the counterpart of the configure and activated steps.
They run once, before anything of the address space is released: at the start of
`DeleteAddressSpaceAsync`, at the start of the disposal when the address space was
not deleted, and before the nodes of a failed activation are removed. In the last
case a step may not have started what `OnDeactivating` stops. The nodes are released
when the steps have completed, also when one of them fails. Then the behaviors
attached to the nodes, the nodes and the monitored items are released, and the
`OnDispose` steps run last.

```csharp
definition
    .OnActivated((activation, ct) =>
    {
        simulation = RunSimulationAsync(activation, stopping.Token);
        return default;
    })
    .OnDeactivating(async () =>
    {
        stopping.Cancel();
        await (simulation ?? Task.CompletedTask);
    })
    .OnDispose(() =>
    {
        stopping.Dispose();
        return default;
    });
```

### Instance hooks

```csharp
public delegate ValueTask InstanceHook<in TState>(InstanceHookContext context, TState node)
    where TState : NodeState;

definition.OnInstanceOf<PumpState>(
    PumpTypeIds.PumpType,
    (ctx, pump) => pump.Start.OnCall = StartPump,      // sync overload: Action<InstanceHookContext, TState>
    create: parent => new PumpState(parent),
    includeSubtypes: true);
```

- **Match.** A `BaseInstanceState` that is not part of the type hierarchy
  (instance declarations inside types are not instances) whose
  `TypeDefinitionId` is the hook's type or, with `includeSubtypes` (the
  default), a subtype of it in the server type tree. A hook whose type
  namespace is not registered is inactive and logged at debug level.
- **When.** At activation for every node a source produced, and at runtime for
  every node added later through the editor or the AddNodes service.
  `InstanceHookContext.IsActivation` tells them apart; the context also carries
  `NodeManager`, `SystemContext`, `CancellationToken` and `CallbackContext`.
- **Upgrade.** When the matched node is not a `TState`, `create(parent)` builds
  the active node, which is initialized from the passive one
  (`NodeState.Create(context, source)`) and swapped into the parent with
  `ReplaceChild`; later hooks and indexing see the replacement. Without
  `create`, a mismatch fails the registration with `BadConfigurationError`.
- **Order.** Per node, hooks run in registration order, base class hooks first.
  Nodes run pre-order: a parent's hooks run before its children are visited,
  so the children of a replaced parent are the ones visited. A hook sees its
  node with its final NodeId and its children, not yet indexed.
- **Restrictions.** A hook may change the node and its subtree: bind value
  sources, set `OnCall`, add middleware, add children. It must not call the
  editor: a re-entrant edit throws `InvalidOperationException`, because the
  subtree is indexed right after the hook. The synchronous
  `AddressSpace.AddNode` requires every matching hook to complete
  synchronously and fails with `BadConfigurationError` otherwise; use
  `AddNodeAsync` for subtrees whose hooks await.

### Node hooks and bindings

`OnNode<TState>(nodeId, hook, optional)` is the single-node variant;
`BindValue`, `BindMethod` and `UseMiddleware` are node hooks too. They run
**once**, in registration order, in step 5 of the activation: after the
configure steps and the fluent authored nodes, so they can target nodes the
fluent configuration created, with the node and its children already indexed.

They fail closed: a node hook whose node is not in the manager's address space
fails activation with `BadConfigurationError`, unless it was registered with
`optional: true`. A node of the wrong class fails the same way. Node hooks are
not re-run for nodes added at runtime, and not re-applied when a node is
removed and re-added under the same NodeId. A hook that must add children, or
must apply to runtime instances too, belongs in an instance hook. Calling the
editor from a node hook throws like it does from an instance hook.

```csharp
definition
    .BindValue(MyIds.Line1_Speed, VariableValueSource.Callback(ReadSpeed, WriteSpeed))
    .BindMethod(MyIds.Line1_Reset, ResetAsync)
    .OnNode<BaseObjectState>(MyIds.Diagnostics, (_, node) => node.EventNotifier = EventNotifiers.SubscribeToEvents,
        optional: true);
```

### The address space editor

`AsyncCustomNodeManager.AddressSpace` (`IAddressSpaceEditor`, also handed to
configure steps as `activation.Editor`) is the only way to change a manager's
address space during and after activation. The node-management services and
`ILocalAddressSpace` are adapters over the same core.

| Member | Does |
| --- | --- |
| `Find(nodeId)` | the node with that NodeId, or null |
| `AddNodeAsync(node, ct)`, `AddNodeAsync(node, AddNodeOptions, ct)` | adds a subtree; returns the registered root (the node or an instance hook's replacement) |
| `AddNode(node, AddNodeOptions?)` | synchronous add for callers that cannot await: hooks must complete synchronously, a parent of another manager is not supported, and pending monitored-item sources of other managers are not resolved |
| `CreateInstanceAsync(parentId, referenceTypeId, browseName, instance, ct)` | creates an instance from its type under a parent of this manager and adds it |
| `RemoveNodeAsync(nodeId, ct)`, `RemoveNodeAsync(nodeId, RemoveNodeOptions, ct)` | removes a subtree; returns whether it existed |
| `RemoveNodeAsync(node, RemoveNodeOptions?, ct)` | removes the subtree only while the manager still indexes this instance; returns `false` when the NodeId is unknown or now indexes a replacement |
| `ReplaceInstanceAsync(existing, replacement, ReplaceInstanceOptions?, ct)` | swaps an instance for another type under the same NodeId (see [Runtime subtype replacement](#runtime-subtype-replacement-replaceinstanceasync)) |
| `AddReferenceAsync(sourceId, referenceTypeId, isInverse, targetId, ct)` | adds a reference; either end may belong to another manager, the end this manager owns must exist |
| `RemoveReferenceAsync(sourceId, referenceTypeId, isInverse, targetId, ct)` | removes a reference in both directions |

`AddNodeOptions` has `ParentId` and `ReferenceTypeId` (attach under a parent of
this or another manager; `HasComponent` by default), `NodeIds`
(`NodeIdAssignment.Preserve`, the default, keeps the caller's ids and repairs
only missing or colliding ones; `Assign` runs `AssignNodeIds` over the
subtree) and `EmitModelChange`. `RemoveNodeOptions` has `EmitModelChange`.

```csharp
NodeState added = await AddressSpace.AddNodeAsync(
    device,
    new AddNodeOptions { ParentId = ObjectIds.ObjectsFolder, ReferenceTypeId = ReferenceTypeIds.Organizes },
    ct);

await AddressSpace.RemoveNodeAsync(
    added.NodeId,
    new RemoveNodeOptions { EmitModelChange = false },
    ct);
```

The contract, for every operation:

- **Consistency.** Added subtrees run the registration pipeline, instance hooks
  included. The parent's forward reference is added locally, or through the
  owning manager when the parent belongs to another manager (staged into
  `externalReferences` during activation and its activated steps; removing the
  reference before they completed drops the staged entry again). Removal releases monitored items
  (final values first), root notifiers, NodeId reservations and the references
  other managers hold, exactly as the DeleteNodes service does, and raises
  `OnPredefinedNodeRemoved` for every removed node. Fluent managers see
  `NotifyNodeAdded` / `NotifyNodeRemoved` for every operation once the builder
  is sealed.
- **Model change events.** Emitted after activation when
  `ModelChangeEmissionEnabled` is `true`; `EmitModelChange = false` suppresses
  the event for one operation (`null` and `true` follow the manager setting).
  Never emitted during activation: no client can have seen the earlier state.
- **Serialization.** Adds, instance replacement and reference edits on one
  manager are serialized by an edit gate held for the whole operation, and the
  AddNodes service takes the same gate around its NodeId and BrowseName
  checks and reservations, so a client add waits for an edit in progress and
  sees its nodes. It leaves the gate before registration, because instance
  hooks and the manager of a remote parent may await; from there its
  reservations keep the identifiers unique and its registration never
  replaces a node. The gate is independent
  of the manager's node lock and of service reads, which see a node once it is
  indexed. Operations on different managers do not share a gate.
- **Removal.** Removal does not hold the gate, because it awaits `Deleted`
  callbacks and other managers that may add a replacement node. It captures
  the indexed instance before its first await and removes only that instance,
  so a replacement published under the same NodeId meanwhile survives. Code
  that holds a node and must not remove a later replacement passes the
  instance: `RemoveNodeAsync(node)`.
- **Re-entrancy.** An instance hook, a node hook, `OnPredefinedNodeAdded`, a
  create callback (`OnBeforeCreate`, `OnAfterCreate`) of a node being added, a
  Fluent `OnNodeAdded` handler, an `OnReplaced` callback and the removal
  callbacks of the instance that `ReplaceInstanceAsync` replaces run inside an
  edit of their manager. An edit they make, on this or on any other manager, throws
  `InvalidOperationException` instead of deadlocking: two hooks that edit each
  other's manager would wait for each other. Change the node passed to the hook
  instead, or edit the other manager after the add completed. Work a hook starts
  in the background may edit once the hook returned. Code of another manager
  that an edit calls (a reference callback, for example) is not marked: an edit
  it starts on this manager waits for the running one, so it must not be awaited
  there.
- **Failed adds.** An add under a `ParentId` no manager serves fails with
  `Bad_NodeIdUnknown` and changes nothing. An add that fails later or is
  cancelled (a throwing hook on any node of the subtree, a parent reference its
  owner refuses) removes the nodes it indexed and the links it made, and keeps
  nodes that were indexed before. The subtree keeps the children it was built
  with, so the add can be retried. `AddNode` does not wait for a removal
  callback that awaits; the rollback then finishes in the background.

`AsyncCustomNodeManager` implements `IAddressSpaceEditorProvider`, so code
outside a manager finds the editor by capability:
`server.FindNodeManagers<IAddressSpaceEditorProvider>()` lists the candidates,
and the owner of a node is the one whose `AddressSpace.Find(nodeId)` returns it.

## Registering node managers

A NodeManager owns a part of the server address space. This section explains the three points at
which a NodeManager can be registered with a server, and what the server guarantees when
registrations change while the server is running.

For how to author a NodeManager, see [source-generated NodeManagers](#source-generated-node-managers),
[runtime NodeSets](RuntimeNodeSets.md), and
[Server vs custom node managers](#server-vs-custom-node-managers).

There are several ways a NodeManager originates and is added to a server, shown in the following
table.

| Registration point | API | When the address space is built |
| --- | --- | --- |
| Compile time | A source-generated or hand-written `AsyncCustomNodeManager` type | When the server creates its address space |
| Startup | `IOpcUaServerBuilder.AddNodeManager(...)`, `IOpcUaServerBuilder.AddRuntimeNodeSet(...)` | During `CreateAddressSpaceAsync`, before the server accepts connections |
| Runtime | `INodeManagerLifecycle.PrepareAsync` followed by the prepared owner's `CommitAsync` | While the server is running and serving Clients |

Compile-time and startup registration are the normal path. Use runtime registration only when the
set of models has to change without restarting the server.

### Startup registration

`AddNodeManager` and `AddRuntimeNodeSet` register a factory on `IOpcUaServerBuilder`; the server
builds its address space from all factories while it starts. Each application NodeManager then
appears as a [generation-1 entry](#registration-generations) in `INodeManagerLifecycle.Slots`.

`StandardServer` installs and initializes the system managers before invoking application
factories. Application factories and `CreateAddressSpaceAsync` receive private staged metadata;
their candidates are not routable during preparation. The initial additions use the same
transaction pipeline as runtime additions. The initial view is published before runtime
subsystems finish initialization; binding and readiness wait until sessions, subscriptions and
events are available. Public lifecycle operations remain unavailable until the server is Running.

The protected system roles participate in the initial batch's binding and awaited readiness,
including when no application factories are registered. They retain their stable slot identities
but are not included in the public application `Slots` collection.

A `CreateMasterNodeManagerAsync` override composes registered
factories with `GetInitialNodeManagerFactories()` and passes the result to the
`MasterNodeManager` constructor. Collect factories without invoking them. The server
owns their creation, publication and readiness; the override must not initialize them again.
The reference server uses this path for its reference model, optional file system and
registered application models.

Construct the master with
`new MasterNodeManager(server, configuration, initialFactories)`.
Its read-only `InitialFactories` exposes the same configured factory list.
Before constructing system managers, cold bootstrap reserves the URI strings declared by those
factories' `NamespacesUris` in configuration order. Repeated declarations reuse their indexes.
These reservations preserve application namespace order independently of manager construction;
they do not install application managers, routes, nodes, types or encodeable registrations.
A failed initial factory leaves its configured URI reservations, but constructor-discovered
namespaces and other candidate contributions remain private and are discarded on abort.
Restarting with the same declarations reproduces their order. Runtime additions reserve nothing
in the serving namespace table until publication, including their declared namespace strings.

Preconstructed applications cannot be registered at startup: their construction cannot be
retroactively isolated from the serving metadata. Register a factory instead:

```csharp
services.AddOpcUa()
    .AddServer(o => { /* … */ })
    .AddNodeManager<MyNodeManagerFactory>(); // an IAsyncNodeManagerFactory
```

For a one-shot fluent node manager, the callback creates and places the
complete contributed graph. The hosting API does not add an implicit root:

```csharp
const string namespaceUri = "urn:example:line";

services.AddOpcUa()
    .AddServer(o => { /* … */ })
    .AddNodeManager(namespaceUri, builder =>
    {
        ushort namespaceIndex =
            (ushort)builder.Context.NamespaceUris.GetIndex(namespaceUri);
        builder.CreateInstance(
                new QualifiedName("Line", namespaceIndex),
                parent => new FolderState(parent))
            .Configure(node => node.UnderObjectsFolder());
    });
```

### Awaited readiness

Some work needs the initialized subsystems of the server, such as setting up a
historian or registering dependent runtime NodeManagers. Add it to the definition as
an `OnServerReady` step. This also works for a manager built from a delegate:

```csharp
definition.OnServerReady(async (activation, ct) =>
    await new HistorianBuilder(activation.NodeManager.Context)
        .UseProvider(historian)
        .HistorizeAsync(level, activation.SystemContext, cancellationToken: ct));
```

A node manager class can implement `INodeManagerReadinessNotification` instead:

```csharp
public interface INodeManagerReadinessNotification
{
    ValueTask OnServerReadyAsync(CancellationToken cancellationToken = default);
}
```

Describe the manager's own address space in `DefineAddressSpace` (see
[Declaring the address space](#declaring-the-address-space); the host activates it with
`CreateAddressSpaceAsync`) and register dependent runtime managers in `OnServerReadyAsync`, when the server can process lifecycle operations. The async and
sync adapters forward the callback. A manager with both completes the callback and its
deferred configuration before the `OnServerReady` steps run. Readiness runs:

- **At startup**, after the initial address spaces are built; startup awaits every initial manager.
- **After a runtime transaction adds or replaces a manager**, once the new generation is visible;
  `CommitAsync` awaits readiness before returning the result.

A manager added by a readiness callback gets its own callback through its transaction, not a second one
as an initial manager.

`StandardServer` registers online with the Local Discovery Server (LDS) only
after initial reconciliation and all initial readiness callbacks succeed.
A readiness failure stops startup before the registration timer starts.
Shutdown sends an offline update only if the server registered online.
Readiness retries for dynamic registrations do not change the whole server's
LDS status.

A retry after a failed `OnServerReady` step continues with that step; the steps before it and
the readiness callback of the manager do not run again.

Ordinary requests do not reach the manager before its steps have completed. A step reads the nodes
of the manager through the services, or publishes a dependent node manager, with
`activation.Readiness`. It is null in the other steps and in a host that runs the steps itself:

```csharp
definition.OnServerReady(async (activation, ct) =>
    await activation.Readiness!.PublishAsync(server, [LifecycleChange.Add(dependentFactory)], ct));
```

`DeferConfigurationUntilReady` and `DeferPublishedAuthoringUntilReady` require
a manager that has an `OnServerReady` step or implements
`INodeManagerReadinessNotification`. A lifecycle-managed
readiness operation completes deferred configuration after the callback returns and
before releasing readiness. A manager can call `CompletePublishedConfigurationAsync`
from its callback when later callback work depends on those services. Custom hosts
that invoke readiness directly must include that call in the callback. Configuration
rejects a manager without readiness participation before its address space is published.

New historian bindings created during preparation belong to a candidate-owned overlay,
not the serving registry. They become visible after readiness succeeds; see
[historian registration ownership](#historian-registration-ownership).
When historization inherits a binding owned by the predecessor generation, the lifecycle
retains that binding under the candidate owner while replacement readiness runs. Candidate
changes can replace or remove it; successful readiness publishes the candidate's complete
binding set.
A manager that only borrows an already serving historian binding does not need
its own readiness callback. Explicit candidate registrations still require
readiness, even when they use an existing provider instance.
Alias-name contributors and other serving-service registrations belong in readiness.
The reference model loads its nodes privately, then registers and seeds its historian
during its awaited readiness callback and refreshes the server capability rollup. GDS alias aggregation likewise starts after
publication. Its source reads and periodic worker are canceled and joined before address-space
removal releases their registry contribution, cancellation source, or semaphore.
The reference sample seeds its tag aliases after the application namespace is published and awaits
their materialization before accepting clients, so discovery by browsing sees the complete snapshot.

#### Concurrent operations, cancellation and failure

- A generation is unreadable to external clients until its readiness completes. Read, Browse,
  CreateMonitoredItems, HistoryUpdate and event delivery for a pending generation return a Bad status or
  skip it, and `Server.IsRunning` stays false during initial startup readiness. The initializer's own
  reads and nested Add calls run under a revocable readiness scope that does not depend on the request
  context. During readiness, an all-events subscription receives events from a pending source
  immediately only on items bound to that source's generation.
- An unresolved Call returns `BadServerTooBusy` if any visible owner of the published namespace
  identified by `ObjectId` is still completing readiness. This includes unknown ObjectIds and
  namespaces shared with ready owners; it does not dispatch into the pending owner. Calls that
  resolve through a ready co-owner remain available. Unresolved Calls in fully ready or unmapped
  namespaces return `BadNodeIdUnknown`. Pending nodes remain hidden from Browse.
- Delivery to other items is retained until the source's readiness completes.
  The retained queue holds at most 1024 events per generation and drops the oldest first, so
  an initializer that emits more than that loses the earliest events. Retained events can also reach
  subscribers after events the source emits later. If a retained delivery fails, the remaining events are
  still delivered and the failure surfaces to the caller.
- Unrelated registrations, including dependent addition transactions, stay available while readiness
  runs. Removing or reloading the initializing registration throws `InvalidOperationException`;
  retry afterwards, and never do it from inside its own readiness callback.
- Cancellation can abort preparation or the durable decision. After publication, runtime readiness
  receives a noncancelable token and runs to completion; it cannot undo the published transaction.
  A participant that independently throws cancellation reports a committed reconciliation failure.
  Initial startup readiness receives the startup token instead: cancellation must release awaited
  initialization so the server can shut down the published managers and their dependencies.
- A readiness failure after publication leaves the registration live and is reported in the committed
  result's `CleanupFailure`. Its `ChangedSlots`, `Revision`, and `Slots` remain authoritative;
  do not retry an addition as a new registration. Because its readiness never completed, the
  generation stays unreadable to external clients. Retry unfinished readiness
  through `result.RetryReconciliationAsync`, or remove the registration.
  Reload is rejected until readiness succeeds. A startup failure is reported after
  `StandardServer` shuts everything down.
- Keep the handle of every dependency you add and remove them in `DeleteAddressSpaceAsync`, which
  the host runs outside the lifecycle operation, so it can await those removals during runtime
  deletion. Check `IsShuttingDown` before requesting dependent removal: shutdown already withdraws
  dependencies and rejects new lifecycle operations. Dispose injected registries or stores only
  if you own them.
- Shutdown rejects new lifecycle operations and waits for active readiness work. After an orderly
  `StopAsync` the same server can be started again.

#### Execution-context scopes

Lifecycle execution-context scopes carry callback authority or reject re-entry into
an operation that is waiting for that callback. They do not select request routes.
Request routing remains owned by the explicit `OperationContext` view.

| Scope | Purpose and expiration | Retained state |
| --- | --- | --- |
| Legacy namespace getter | The writer binds a marker around context-free routing getters. It rejects serving namespace changes that would wait on the getter's own reservation. | A revocable marker; no manager or generation |
| Legacy session-close callback scope | Supplies a permit to context-free calls from the released session-close callback. Disposal rejects new borrows and drains existing borrows before the callback releases host admission. | Capability flags, borrow accounting and the preceding permit; no manager or generation |
| Legacy virtual handle lookup | Passes the pinned view and the request's readiness admission to the released context-free override, including when it calls `base`. Return, failure and cancellation clear both. | The pinned view and the revocable readiness scope only during the override |
| Node registration, AddNodes, adapter notification and NodeVersion guards | Suppresses nested notifications or reserves a request's NodeId only while the owning operation is active. Disposal revokes the value in captured contexts, including on failure. An ended inner guard can fall back to a still-active enclosing operation. | A Boolean or NodeId, an active flag and preceding guard; no manager or generation |
| Certificate rotation and user-change collectors | Admit additions only through the nearest active typed guard. Their owners clear the collected rotations or deactivation tasks after completing the owned work. | The callback's collection; a revoked guard cannot collect later work |
| Async and synchronous manager operation scopes | Permit re-entry only while the inherited operation is active. Disposal ends admission before restoring the preceding operation. Async disposal also checks its owner-wide active-disposal flag, so an escaped Boolean alone cannot authorize later work. | Active flags, counter slots and preceding markers; no manager reference |
| History request, dispatch and read scopes | Request/read guards revoke and release session, point and generation admissions when they end. Dispatch authority expires on callback exit, but its detached issuer identity remains available to attribute late saved points correctly. | Active ownership while admitted; detached request identity and weak generation attribution after dispatch |
| Durable queue restore staging | Requests staged writes only while the owning restore marker is active. Disposing it revokes staging in captured child contexts. | One active flag; no queue, manager or generation |
| NodeState event propagation | Shares a visited set during one event publication. Closing the publication revokes sharing and releases both the visited nodes and the event graph, including from captured callback contexts. | The occurrence and visited nodes only while active |

Readiness does not flow through the execution context. Local request admission copies an explicitly
supplied initializer scope to `OperationContext` only for the exact server. Dispatch checks that
scope against the pending generation selected by the request's pinned view. Neither a context-free
lookup nor a routing pin grants readiness.

`AddNodeAsync` and `DeleteNodeAsync` callbacks carry admission in their `OperationContext`.
Nested lifecycle preparation that borrows that admission is internal to the server since 2.1;
start other lifecycle changes after the callback returns. For a separate local
node-management operation, use `InheritNodeManagerAdmission` to pass admission to its context.
Each item has its own callback context and permit, while the request keeps its routing view
and diagnostic string table. Only the issuing host accepts the permit, and callback exit
revokes it before draining borrows.

`INodeManagerReadinessInitializer` receives a `NodeManagerReadinessContext` explicitly, including
through a supported manager adapter. Use `ReadAsync` on that context for an authenticated local
read of pending nodes, or `PublishAsync` for dependent lifecycle changes. Neither method grants
admission to a different server. The lifecycle revokes admission when initialization ends.
`INodeManagerReadinessNotification` still runs callbacks that do not need initializer admission.
A custom `INodeManagerLifecycle` implementation keeps its ordinary capture path and receives no
added admission.

A completed readiness scope cannot grant access to its own generation or to an enclosing
initializer. An active descendant keeps access to its own server and generation but cannot
reach an ancestor through a completed scope. A caller holding the active ancestor's own
context can still use that context.

Restoring an `AsyncLocal` value alone cannot revoke a scope copied into another
execution context. Readers therefore check the shared active flag or completion
task. A captured context may retain the expired marker, but that marker grants no
authority. Application callbacks can still retain their own captured objects;
scope expiration does not remove references from application closures.

A custom node lookup implements `INodeManagerHandleLookup` and is installed with
`MasterNodeManager.SetHandleLookup`. The dispatcher passes the operation's context,
so a lookup that falls back to `ResolveManagerHandleAsync` resolves against the
caller's pinned routing image and readiness. The context-free
`IMasterNodeManager.GetManagerHandleAsync(NodeId, CancellationToken)` calls the
installed lookup with a null context, or resolves on the live routing image when
none is installed. Overriding the obsolete
`MasterNodeManager.GetManagerHandleAsync(OperationContext?, NodeId, CancellationToken)`
does not change dispatch.

The direct `NodeManagerReadinessScopeTests` controls verify exact-generation
authority and collection of the completed initializer's server and generation.
`LifecycleWriterTests.DecisionRejectsSpawnedReentrancyAndExpiresInCapturedContextAsync`
checks rejection and subsequent admission in the same spawned context.
The hosted namespace-getter and durable-decision controls replay their captured
contexts after publication, and
`RevokedCallbackAdmissionReacquiresBothCapabilitiesAsync` holds an opposing
admission while revoking a borrowed permit.

The source-slot inventory and owning control fixtures are recorded in
[`NativeLifecycleAmbientScopes.csv`](../tests/Opc.Ua.Server.Tests/NodeManager/NativeLifecycleAmbientScopes.csv).
The generic guard and callback-permit types hold references to their caller's
slots; those references are not additional `AsyncLocal` allocations.
`AmbientScopeInventoryTests` fails when an `AsyncLocal` field in `Opc.Ua.Server`
or `Opc.Ua.Types` has no row in the inventory, or when a row names a field that no longer exists.
Each declaration carries a `// Ambient (<disposition>): <reason>` comment that
matches its row.

Explicit parameters or context objects replace an ambient slot wherever the
call chain is internal. Where a public contract sits between the code that sets
the state and the code that reads it, the contract carries the state explicitly.
The exception is the context-free `ISessionContinuationPoints` history save and
restore methods: they are obsolete and do not get the request attribution described
below. The `Removal` column records one of these dispositions:

| Disposition | Meaning | Slots |
| --- | --- | --- |
| keep | The slot serves a public callback, event, extension point or re-entrant API that the server does not plan to change | operation admission, `DisposeAsyncCore` admission, permission-read snapshot, push certificate rotation collector, NodeVersion guard, user-change attribution, restored-queue staging, event propagation, `AmbientMessageContext` |
| reference | The field holds another field's slot | `NodeManagerAmbientScope<T>` |

This state is passed explicitly instead of through an ambient slot:

| State | Explicit carrier |
| --- | --- |
| HistoryRead request, manager callback and resumed read | the `OperationContext` history flow; `SaveHistoryContinuationPointAsync`, `RestoreHistoryContinuationPointAsync` |
| Registration scope, AddNodes NodeId, driving address-space operation | the `PredefinedNodeRegistration` the registration pipeline passes down a subtree (activation, the address space editor and the AddNodes service) |
| All-events root change and dispatch binding | the `SubscribeToEventsAsync` overload with `AllEventsRootChange`; `IAllEventsSubscriptionAsyncNodeManager` with `AllEventsBinding` |
| Custom lookup context | `INodeManagerHandleLookup.GetManagerHandleAsync(OperationContext?, NodeId, CancellationToken)` |
| Session-close callback permit | the `OperationContext` passed to `SessionClosingAsync`; context-free re-entry does not borrow the closing admission |
| Namespace getter decision window | a route-preparation thread marker (the getter is synchronous) |

One session can carry several concurrent HistoryRead requests. A saved or
restored history continuation point must therefore be attributed to its
request: the request pins the point, holds the continuation-slot reservation
(Part 4 §7.9), and records the issuing manager callback. The dispatcher binds
this request, the manager callback and the resumed read to the
`OperationContext` it passes to `HistoryReadAsync`, as
`SessionContinuationPoints.HistoryFlow`. Calls through
`SaveHistoryContinuationPointAsync` and `RestoreHistoryContinuationPointAsync`
use that explicit flow. So do the historian and every
other in-tree caller. The `ISessionContinuationPoints` history members take
the `OperationContext` too, so a custom store passes the request on. The
dispatcher opens the request scope on the built-in store, also when the session
store is a wrapper that exposes it through
`IDelegatingSessionContinuationPoints.InnerContinuationPoints`; the calls still
go through the wrapper. Any other custom store gets no request scope. A save
through a context that belongs to no HistoryRead request is not pinned or
reserved, and its returned token binds to the callback only once; such a
restore reserves no slot and cannot see the point the dispatcher checked out
for a resumed read.
`HistoryReadContinuationDispatchTests.ContextBoundSaveDoesNotNeedExecutionContextFlowAsync`
and `ContextBoundRestoreDoesNotNeedExecutionContextFlowAsync` run the node
manager's work without the caller's execution context. Their test cases show
that the context-bound calls keep the request and request-free calls lose it.
`AmbientMessageContext` is deliberately separate: it carries deserialization
and telemetry context, not lifecycle admission or route selection. Its ordinary
execution-context flow is not suppressed or treated as a revocable lifetime lease.

#### Session binding and shutdown ordering

A generation binds a session when the session is activated or reactivated while the generation is
live, or while the commit that publishes the generation is in progress. Publishing a generation
does not replay `SessionActivatedAsync` for idle sessions that are already open, so publication
and retirement cost the same however many idle sessions the server holds. Retirement calls
`SessionClosingAsync` only for the sessions bound to the retiring generation, and closing a session
still notifies every live manager. A manager that keeps
session-scoped state must release it in `DeleteAddressSpaceAsync` as well, because a session
that only sent requests to it is not bound to it. Retirement likewise invalidates only the
continuation points that the retiring generation issued, through the sessions that stored them.

Successfully reactivating a live session with a new effective identity refreshes each generation's binding
through `SessionActivatedAsync`, without invoking `SessionClosingAsync`. Session-scoped state,
including staged PushManagement transactions, survives reactivation. Closing, replacing, or
retiring a session binding releases it through `SessionClosingAsync`. A failed activation
compensates partial state through the closing callback before retry.

Shutdown first stops accepted producers while their serving generations still admit final
callbacks, then closes subscriptions and sessions. A bound session receives `SessionClosing`
before its generation retires. Application slots are withdrawn through a removal transaction
and their retirement is awaited before a second removal transaction withdraws the protected
system roles. This dependency ordering is not a single atomic remove-all swap: application
cleanup keeps the live system services it needs. No new lifecycle mutation is admitted between
the two transactions.

A failed producer, subscription, or session shutdown stage leaves the system role
and sessions intact for retry; physical retirement cannot run ahead of an unfinished consumer
shutdown. Application registrations do not wait for that retry. Once lifecycle preparation has
completed, the failed stop still withdraws them in a separate application-only stage, and the
retry does not replay it.
A failed retirement retains unfinished cleanup and the server internals for retry. `StopAsync`
and `DisposeAsync` report the failure; retry the failed operation to finish remaining stages.
Successful deletion and disposal callbacks are not repeated. A failed manager disposal or a
participant that retains a failed resource stays with [cleanup recovery](#recovering-retained-cleanup);
retrying server shutdown alone does not repeat the failed disposal. An explicit call to hosted
`MasterNodeManager.ShutdownAsync` defensively joins the same stop attempt as `ServerBase.StopAsync`,
including transport closure and failure propagation. Ordinary server stop drives the lifecycle
directly; it does not route through this master entry point.

`ServerBase.StopAsync` stores an exception from `OnServerStoppingAsync` in
`ServerError` and rethrows it once the listener and service-host cleanup
finishes. (Version 2.0.1 stored the exception and returned successfully.) A
later call starts a new attempt after the shared stop task faults.

The hosted master is borrowed from its owning server: stop and dispose the server
rather than disposing the master directly. Direct master disposal is rejected while serving or
retired generations still own resources. A standalone master retains its own cleanup because
it has no hosting lifetime owner.

#### Initializing managers in a custom host

A host that does not use `StandardServer` must initialize the address spaces and server
subsystems, enable runtime lifecycle operations, then await readiness for a snapshot of the
initial managers taken beforehand:

```csharp
ArrayOf<IAsyncNodeManager> initialManagers = [.. master.AsyncNodeManagers];

// Initialize server subsystems and enable runtime lifecycle operations here.
for (int ii = 0; ii < initialManagers.Count; ii++)
{
    if (initialManagers[ii] is INodeManagerReadinessNotification participant)
    {
        await participant.OnServerReadyAsync(cancellationToken).ConfigureAwait(false);
    }
    if (initialManagers[ii] is AsyncCustomNodeManager defined)
    {
        // the OnServerReady steps of the definition
        await defined.RunServerReadyStepsAsync(cancellationToken).ConfigureAwait(false);
    }
}
```

Your host handles startup failure and shuts down initialized managers. Runtime additions and
reloads through `INodeManagerLifecycle` already await readiness; do not call it again.

### Registration generations

A **generation** identifies one published NodeManager instance within a logical registration.
`NodeManagerSlot.Id` stays the same across reloads; `Generation` counts the instances:
initial and runtime additions create generation 1 and each committed [replacement](#reload-modes)
creates the next. Generation is independent of the information model's version and namespace
index. After a replacement, a previously captured `NodeManagerSlotSnapshot` is stale even while an
admitted request finishes on its old view. The committed result lists the replaced slot in
`LifecycleResult.ChangedSlots`. A new registration starts at generation 1 with a new slot `Id`.

### Runtime registration

A running server exposes `INodeManagerLifecycle`. Resolve it from dependency injection in a hosted
server, or use `StandardServer.NodeManagerLifecycle` when constructing the server directly.

```csharp
public sealed class ModelLoader(INodeManagerLifecycle lifecycle)
{
    public async ValueTask<LifecycleResult> LoadAsync(IAsyncNodeManagerFactory factory, CancellationToken ct)
    {
        LifecycleResult result = await lifecycle.ApplyAsync([LifecycleChange.Add(factory)], ct);
        m_slot = result.ChangedSlots[0];
        return result;
    }

    public ValueTask<LifecycleResult> ReloadAsync(IAsyncNodeManagerFactory replacement, CancellationToken ct)
    {
        NodeManagerSlot slot = m_slot ?? throw new InvalidOperationException("No model is loaded.");
        return lifecycle.ApplyAsync([LifecycleChange.Reload(slot, replacement)], ct);
    }

    public async ValueTask<LifecycleResult> RemoveAsync(CancellationToken ct)
    {
        NodeManagerSlot slot = m_slot ?? throw new InvalidOperationException("No model is loaded.");
        LifecycleResult result = await lifecycle.ApplyAsync([LifecycleChange.Remove(slot)], ct);
        m_slot = null;
        return result;
    }

    private NodeManagerSlot? m_slot;
}
```

The caller retains the returned `LifecycleResult` even when reconciliation reports issues:
the model is already live or unpublished. Inspect `Issues` and use
`RetryReconciliationAsync` for unfinished callbacks, rather than replaying the change.
Use [lifecycle change sets](#lifecycle-change-sets) to combine changes, or
[explicit preparation](#preparation-decision-and-abort) when publication must
follow a durable application decision.

Each committed addition, replacement or removal appears in `LifecycleResult.ChangedSlots`, in
change order. Replacement advances the generation of the slot. The provider's `Slots` property
lists the slots of live application NodeManagers, including those composed before startup. It
excludes the protected server node manager. A control plane can remove those application managers or, if they implement
`INodeManagerReloadParticipant`, reload them.

Use `server.NodeManagerLifecycle` directly, or resolve `INodeManagerLifecycle` from
hosted DI. The server owns the lifecycle and remains responsible for completing retirement.

A `NodeManagerSlot` is the stable handle shared by every generation of that logical registration.
Use `TryGetCurrent` to capture the current manager and generation together; it returns `false` after
the registration is removed. A captured `NodeManagerSlotSnapshot` holds a strong reference to that
exact manager, even if a later reload publishes another generation:

```csharp
NodeManagerSlot slot = result.ChangedSlots[0];
if (slot.TryGetCurrent(out NodeManagerSlotSnapshot current))
{
    IAsyncNodeManager manager = current.NodeManager;
    long generation = current.Generation;
}
```

`INodeManagerLifecycle` is a host control-plane API. Lifecycle mutations publish without waiting
for requests that pinned a retired generation. `CommitAsync` returns after publication and reconciliation,
without waiting for in-flight generation admissions to drain.
Use `LifecycleResult.Retired` when the caller needs retirement
completion. A post-commit `CleanupFailure` does not undo a removal: its registration is already
unpublished, and the retirement task carries the eventual cleanup outcome. Do not await retirement from
the callback or request whose own view or generation admission must drain.

Service, Method, event-source, session, and hosted-service callbacks use the same context-free
transaction members and ordinary factories; no callback opt-in or request exclusion is needed.
No explicit `OperationContext` is passed to lifecycle preparation or publication admission.
Decision delegates passed to `CommitAsync` are for persistence only; do not re-enter the host or
lifecycle that is publishing from them.

Node-management and session-closing callbacks retain their host mutation admission while they
execute. Session closing acquires address-space and server-lifecycle admission together before
dispatch, so it cannot hold one admission while an unrelated node-management callback holds
the other. A callback can await nested lifecycle publication using its inherited capabilities;
the host does not lend admission from another callback based on a waiting task.
Child tasks started by a callback must finish before the callback returns. The host serializes
siblings borrowing the same callback admission and waits for operations already admitted before
releasing it. An admitted child retains its inherited capabilities for its own nested callbacks.
A nested operation must not wait for the callback's own completion. Captured capabilities expire
when the callback exits; a later operation must acquire ordinary host admission.

A lifecycle operation validates the replacement address space before its client-visible commit and
rolls back on preparation failure. Failures after publication, including readiness, can leave a live
registration, so do not treat them as pre-commit rollback.

#### Lifecycle change sets

Import `Opc.Ua.Server` to use `LifecycleChange` and the lifecycle extension
methods. Additions create a stable `NodeManagerSlot`; reloads and removals
target that slot. Preparation selects its current generation once. If another
publication changes the captured view, commit rejects the prepared unit rather
than silently targeting a newer generation.

`ApplyAsync` prepares and commits a change set with an in-memory decision.
A mixed batch publishes one routing revision:

```csharp
LifecycleResult result = await lifecycle.ApplyAsync(
    [
        LifecycleChange.Remove(obsoleteSlot),
        LifecycleChange.Add(newFactory),
        LifecycleChange.Reload(existingSlot, replacement)
    ], cancellationToken);
```

`ChangedSlots` lists the targeted slots in change order, including removals. Duplicate targets, foreign or removed slots, and
protected system slots are rejected before factories run. `Reload` and
`Replace` name the same operation. Their default transition mode is `Migrate`;
see [reload modes](#reload-modes) for monitored-item behavior.

Use an `IAsyncNodeManagerFactory` for candidates.

#### Preparation, decision and abort

Use `ILifecycleWriter` and `IPreparedChanges` when the application must persist
a decision or publish prepared in-memory state:

```csharp
await using ILifecycleWriter writer =
    await lifecycle.BeginAsync(expectedRevision, cancellationToken);
await using IPreparedChanges prepared = await writer.PrepareAsync(
    [LifecycleChange.Reload(slot, replacement)], cancellationToken);

LifecycleResult result = await prepared.CommitAsync(
    decideAsync: token => store.DecideAsync(token),
    publishCommittedState: () => application.PublishPreparedState(),
    cancellationToken: cancellationToken);
```

The application supplies `store` and `application` in this example.
The decision callback persists the external decision; the publication callback
applies already-prepared in-memory state without another durable I/O operation.

```mermaid
flowchart LR
    P["Prepare private candidates"] --> V["Validate and reserve publication"]
    V --> D["Persist decision"]
    D --> C["Publish routes and metadata"]
    C --> R["Reconcile and await readiness"]
    C --> T["Drain retired generations"]
    R --> S["Return committed result"]
    T --> X["Complete Retired task"]
    P --> A["Abort and dispose unpublished candidates"]
    V --> A
```

`BeginAsync` checks the optional expected routing revision and retains routing,
type and factory revision evidence. Factories run without reserving the mutation
writer. Successful sequential units advance the writer's evidence to their own
revision; an unrelated publication makes it stale. A stale writer rejects
preparation before invoking factories.

Dispose every uncommitted prepared unit, including after cancellation, decision
failure or a stale commit. A stale unit is consumed before the decision.
`ApplyAsync` and explicit prepared transactions do not rebase or retry.
The decision callback runs once and cannot re-enter lifecycle mutation.
If its external outcome is uncertain, resolve that uncertainty before starting
another transaction.

If the durable decision succeeds but routing publication fails, the lifecycle
rejects further mutations with a restart-required error, including mutations
through writers acquired before the failure. The last successfully published
view continues serving requests. The lifecycle retains the unpublished
candidates until orderly shutdown and cleans them through its private-cleanup
owner. Disposing the prepared unit does not abort those candidates or repeat the
decision. A false `IsCommitted` is therefore not permission to retry a durable
decision; stop and restart the server before making further lifecycle changes.

Dispose a committed prepared unit as well, normally through `await using`. A
successful commit or disposal releases the underlying provider while preserving
the candidate metadata, `Slots` and `IsCommitted` facts. If a custom provider's
cleanup throws, the adapter reports the failure and retains that provider for a
later disposal attempt. For the built-in provider, the lifecycle retains
unresolved cleanup and the adapter retains the original failure without
repeating the cleanup callbacks.

The built-in prepared unit gives its abort and immediate manager-disposal attempt
one owner. Concurrent disposal calls await that attempt and observe its outcome.
Later calls do not replay those callbacks, even if address-space teardown failed.

When a private candidate was explicitly registered as a conformance contributor, abort leaves
that registration in place, and the lifecycle retains the eventual physical cleanup. The registration owner must unregister the contributor; no new
aggregate reads are then admitted, and cleanup waits for reads already using it. The lifecycle
retains a cleanup failure if one occurs. Retrying an unsafe abort or disposal callback is
not implied by releasing the registration.

Disposal of a candidate-owned historian builder is terminal. It detaches existing
capture handlers before draining and rejects new capture registrations once
disposal starts. Concurrent and later disposal calls report the same outcome,
even if a timed-out consumer subsequently exits. That consumer retains its
provider until it returns.

The internal publication invocation excludes further preparation when disposal
starts and retains shutdown admission until every admitted transaction has had
its cleanup attempt. Callers already waiting for that attempt receive the same
aggregated failure; a later disposal call does not invoke those callbacks again.
This does not retry failed private-candidate destruction.
When an explicitly abandoned unit finishes physical cleanup, an active writer
releases its reference to that unit. Pending or failed cleanup stays retained,
and an earlier disposal failure remains reportable when the writer is disposed.

`LifecycleResult.Slots` and `ChangedSlots` hold slots. A slot retains its currently
published generation and any unresolved subscription items. `TryGetCurrent` reads
live state: another commit can replace or remove the slot before the original
`CommitAsync` returns, so it is live inspection, not the generation that commit
published. There is no public API for an exact publication-time snapshot.

Lifecycle registration reserves the exact logical NodeManager identity.
Transparent stack adapters preserve that identity, including a synchronous
round trip; adapter subclasses and custom facades remain independent owners.
Distinct facades, including a registered raw manager, can concurrently share a
physical resource without sharing generations or replacing each other's routes.
An earlier unregistered or unpublished owner never becomes the generation of a
newly published facade.

When a routing view contains distinct visible owners of the same resource, an
unbound emission from that resource is rejected. An emission already bound to
an exact visible generation can continue through that generation; standard
adapters for the same owner remain aliases. An explicit binding to a published
generation also authorizes the raw resource and its transparent aliases, but
not another custom facade. It never redirects an old generation token to a
new generation.

Physical ownership is separate from routing identity. Retiring one facade closes
its admission without stopping a producer still needed by another live or
prepared owner. Cleanup retains opaque facade ownership and waits for every
shared owner to close; it stops producers before joining admitted work, and
serializes destruction after all shared request and verification admissions
drain. An abandoned private candidate can therefore report deferred cleanup
while another owner remains live. Each failed disposal keeps its original
failure until the exact trusted verification and confirmation complete.
An accepted factory result reserves physical ownership before its generation
is assigned, so retirement cannot enter that preparation gap. A factory result
using a retiring or cleaned resource is rejected before ownership transfers;
the lifecycle does not guess that a new facade may safely dispose that resource.

Successful cleanup releases candidate metadata and physical associations without
disposing an independently borrowed resource. Logical and physical tombstones
still reject reuse; they do not keep a cleaned candidate or server alive through
a caller-held borrowed resource. A tentative retirement can be restored only
before physical cleanup starts and after its admitted work has drained.

The routing swap commits the transaction. A later callback failure cannot
abort it. Retain `LifecycleResult` and retry unfinished
[reconciliation](#retrying-committed-reconciliation), not the change set.
`Slots` contains stable handles whose current contents can change later.
`Retired` completes independently after retired generations drain and cleanup
finishes; its `Status` distinguishes pending, completed, completed-with-failure
and canceled retirement.

#### Recovering retained cleanup

Cleanup recovery is an internal host service. When disposing a NodeManager, a
directory cursor, a history continuation or another owned resource fails, the
lifecycle retains that exact resource and its generation rather than repeating
the failed disposal. Retrying `StopAsync` or `DisposeAsync` does not repeat it
either. The server's friend assemblies participate in this service; since 2.1
applications neither implement participants nor configure the authorization,
verification and audit adapters. See the
[2.1 migration notes](MigrationGuide.md#nodemanager-lifecycle-public-surface-in-21).

The original cleanup exception is retained to preserve its identity. An exception, result,
task, or prepared unit retained by application code can therefore keep referenced resources
alive even after the lifecycle releases its own references.

#### Capturing inputs and validating candidates

Capture revisions before acquiring application inputs when both must share the
same publication boundary:

```csharp
ILifecycleCapture capture = lifecycle.CaptureChanges();
using var inputs = await application.AcquireInputsAsync(cancellationToken);
await using ILifecycleWriter writer = await capture.BeginAsync(cancellationToken);
await using IPreparedChanges prepared =
    await writer.PrepareAsync(application.CreateChanges(inputs), cancellationToken);
LifecycleResult result = await prepared.CommitAsync(cancellationToken: cancellationToken);
```

Beginning a capture does not refresh its evidence. A routing, type or factory
revision change makes the writer stale, so preparation fails before factories run.

For a dry run, call `writer.ValidateAsync(changes, inspectAsync, ct)`. The
inspection callback receives a noncommittable `IPreparedChanges`: it can inspect
the targeted slots. The lifecycle validates the
resulting routing and reference image, then disposes candidates even if
inspection or validation fails. Validation does not publish namespaces, run
readiness or advance the writer's evidence. Preparing and disposing an ordinary
unit does not perform this validation.
The inspection view borrows the provider; the publication owns candidate
cleanup. When inspection ends, the view releases its direct provider reference
even if the callback throws. Retaining the view preserves its slots; a slot can retain its current generation and unresolved items.

If inspection or validation fails and candidate cleanup also fails,
`ValidateAsync` throws an `AggregateException` containing the original failure
first and the cleanup failure second. The lifecycle attempts candidate cleanup
once and leaves the serving image unchanged.

#### Publishing typed metadata

Immutable read metadata (`INodeManagerReadImage`) binds to a prepared unit before
it is consumed, so a stable registry manager's metadata publishes atomically with
source and View replacements. Until publication, readers retain the preceding
routes and metadata. Since 2.1 binding is internal to the server and its friend
assemblies; [WoT Connectivity](WotCon.md#ownership-and-publication) uses
it for source projections and canonical Views.

#### Prepared forwarded sources

A raw `AsyncCustomNodeManager` created within a prepared candidate can bind
monitored nodes before its forwarding facade is published. The raw binding
shares that exact facade generation's admission gate but does not add a route or
an owner for physical cleanup. Only the serving routing snapshot authorizes new
emissions. After abort or retirement, the old binding cannot follow a successor,
even when another facade uses the same physical manager.

#### Managed NodeId reservations and conformance

PackML's managed composition path reserves the complete set of instance NodeIds
before reading the equipment provider or administration store. The standard
master node manager compares the identifier type and value under the namespace
URI, not the candidate's temporary namespace index. Built-in custom node
managers only index a reserved ID for the exact node instance in the claim.
A conflict returns `BadNodeIdExists`; a same-owner PackML browse-name conflict
still returns `BadBrowseNameDuplicated`.

An unpublished replacement may reserve IDs held by its serving predecessor in
the same lifecycle slot. The routing commit selects the serving generation;
aborting the candidate leaves the predecessor's claims intact. Retirement
keeps the outgoing generation's claims until exact physical cleanup succeeds.
Do not use node absence or runtime disposal as proof that retirement finished.

The built-in diagnostics Read path selects conformance values from the same
routing image as the request. Candidate contributions remain private until the
routing commit. That commit withdraws the retiring generation's contribution
without dropping unrelated contributors or configured server profiles.
Explicitly registered, independently hosted features still use
`ConformanceUnitsManager` to publish configuration changes.

`MasterNodeManager.ReserveManagedNodeIdsAsync` is an internal entry point for
PackML, not a public extension point. Onboarding is not yet wired to it.
That integration would need access to the same reservation path and must
supply the exact materialized instances for namespace-zero IDs 29878–29881
and their generated descendants before binding or indexing them. A custom
index that bypasses built-in registration must enforce the claims itself.
Reservation does not transfer provider bindings or replace Onboarding's
reversible predecessor handoff.

#### Historian registration ownership

`StagingServer.HistorianRegistry` records NodeId, namespace and default
bindings in a candidate-owned overlay. Resolution combines staged and serving
bindings by scope: an exact NodeId takes precedence over a namespace binding,
which takes precedence over the default. A candidate rejects a second explicit
registration for the same NodeId, namespace or default scope. To replace an
explicit candidate binding, remove it before registering its replacement. A
serving-owned binding borrowed by fluent historization is retained separately
during replacement readiness; an explicit candidate binding at that scope
replaces the retained binding regardless of call order. Candidate bindings
remain private until readiness publishes the candidate's complete set.

A manager that stages historian state must have an `OnServerReady` step or implement
`INodeManagerReadinessNotification`; preparation rejects it otherwise.
After readiness succeeds and the candidate is confirmed current, its complete
binding set replaces that owner's serving bindings. A failed readiness callback
leaves the serving registry unchanged, and retry publishes the bindings once.

Routing publication withdraws retiring generations' bindings before new routes
become visible. Their local overlays remain available to already-admitted work
until cleanup. Retirement removes only that owner's bindings; other generations
and direct server registrations remain. Published providers stay owned by the
serving registry until shutdown. Abort and retirement dispose candidate capture
handlers and providers that were never published, including providers displaced
or unregistered within the candidate before readiness. A provider already owned
by the serving registry is borrowed; aborting a candidate does not dispose it,
even if its serving bindings have been removed.

`UnregisterForNode`, `UnregisterForNamespace` and `ClearDefault` on the serving
registry remove matching direct and generation-owned bindings for that scope.
They do not change other scopes or retained candidate overlays, dispose a
published provider, or release the registry's shutdown ownership.
A later candidate publication can register the scope again.

### Node manager lifecycle impact on clients

#### Reload modes

All reload modes build and validate the replacement generation before Clients can see it, then
switch new requests to it atomically. Namespace indexes are append-only, so reloads can add
namespace URIs but never renumber existing ones. Requests that captured the retired generation
complete on it before it is disposed. Choose the mode by what should happen to existing
subscriptions:

| Mode | Existing MonitoredItems | Choose it when |
| --- | --- | --- |
| `LifecycleChange.Reload(..., Migrate)` | Compatible items move to the replacement and keep their ids; removed or incompatible items get one `BadNodeIdUnknown`. | A compatible model update where Clients should keep their subscriptions. The default. |
| `LifecycleChange.Reload(..., Invalidate)` | Every old item gets `BadNodeIdUnknown`; none are migrated. | Destructive or security-sensitive changes where Clients must resubscribe. |

Neither transition keeps the old generation serving existing items for their subscription lifetime.
Requests already pinned to the old routing view may finish under ordinary request lifetime
management. The built-in Session store rejects continuation resumes after their generation's gate
closes (see [Continuation points](#continuation-points)). Failed source cleanup can delay disposal of
the old generation; see [MonitoredItems](#monitoreditems).

#### MonitoredItems

On a `Migrate` reload a compatible NodeId keeps the same MonitoredItem and Subscription without a
transient bad status. After publication, compatible items are handed over one at a time.
A failed committed handoff does not restore the old generation;
its errors are reported on the committed result. A removed or incompatible NodeId is detached and publishes one
`BadNodeIdUnknown` data-change notification (Part 4 §5.8.4.1); adding a compatible Node with that
NodeId in the same slot later reattaches the item automatically. Event MonitoredItems recover their source binding
without a data-change status.

Source release failures are reported without skipping independent items. An item whose release
failed retains its source ownership or pending provider cleanup; it is not adopted or invalidated
until that release succeeds. Retrying the transition does not repeat completed handoffs.
Retirement reports unresolved release failures instead of disposing the source as though cleanup succeeded.
If invalidating another item also fails, the reported aggregate preserves both original failures.

Requests pinned to the old routing view can create items after the committed handoff has captured
its inventory. Once those requests drain, compatible late items migrate to the current generation
in the same slot. An intervening committed `Invalidate` or removal makes those items terminal,
even if a later replacement supports their NodeIds. Target admission spans the handoff; if that
target is replaced during adoption, its retirement applies the next committed policy to the late
items before disposing the target.

An unresolved item has no bound manager or node handle: `IMonitoredItem.NodeManager` and
`IMonitoredItem.ManagerHandle` are nullable. Its subscription owns its identity and queues,
and its original stable slot owns recovery; the server node manager is not a parking owner.
Stack service dispatch handles unresolved modification, monitoring-mode changes and deletion
locally rather than manufacturing a source binding.
Unresolved modification uses the server configuration's sampling and queue limits and the
item's retained type/range metadata. Source-specific validation hooks resume only after adoption;
Server-node-manager overrides do not supply policy for an item without a source.

An item restored before its source manager exists belongs to a server-local unresolved slot.
Adding a matching manager or notifying the host of matching nodes can adopt that item without
replacing its subscription, durable settings, or queued values. Recovery checks the target
manager's stable slot and that server's ownerless slot, not other subscriptions or servers.
An ownerless snapshot cannot detach an item that another recovery has already bound.

Client deletion disposes an item's queues immediately, without waiting for an in-flight handoff.
Removing the item from its subscription permanently forbids adoption even before queue disposal;
it cannot reclaim subscription or generation ownership.
Disposed items reject rebinding and source notifications, including already-admitted deliveries.
If deletion wins during a replacement callback, reconciliation removes its late native registration;
cleanup failures remain visible on the committed result.

Native registration and the item's binding are released together, before awaiting provider
unsubscribe callbacks. If provider cleanup cannot finish or restore native ownership, the source
generation retains the remaining work independently of subscription membership. Client deletion
does not discard that work. Adoption retries finish that generation's pending provider release
before installing another native source. Retries preserve completed cleanup stages, and retirement completes
pending provider releases before disposing retired consumers or destroying the address space.

Each adoption carries its own source incarnation through native registration and rollback.
Failed handoff or slot-local recovery reports a lost node only after that incarnation is unbound.
A newer binding is never cleared or made terminal by an earlier attempt's finalization, including
when both attempts use the same generation.
Native release and adoption require the caller's captured incarnation; neither operation
refreshes it after waiting for another operation. An older release cannot consume a newer
registration. Subscription identity, queues and unresolved policy remain outside native ownership.
Local subtree deletion and its failure restoration keep the released incarnation as well;
neither can invalidate or readopt a source installed by a newer generation during callbacks.

A post-native adoption callback failure releases that attempt's native source before
reporting the failure. This compensation ignores caller cancellation and cannot release
a newer incarnation. Failed provider cleanup remains on the source generation for retry;
the original callback failure is preserved, with cleanup failures aggregated after it.
An idempotent adoption that leaves its native registration unchanged does not repeat
the provider callback or acquire compensation rights over the existing source.
Event providers reconcile against the monitored node's current membership, not paired callback
counts. Unsubscribe must be idempotent: when release overlaps a pending subscribe callback,
cleanup may unsubscribe again after that old callback finishes. Cleanup retries follow the
same rule and cannot release a newer source registered in the same manager.

Source availability is derived from the item's generation binding, not an independently
mutable detached flag. Persistence retains the `IsDetached` compatibility field; restoring
it preserves the original slot and queues without installing a manager or node handle.
Native restoration must commit a real source binding before the item can receive new samples.
Monitoring-mode changes and transfers while a compatible handoff is temporarily unbound
do not declare its node lost. They reschedule `BadNodeIdUnknown` only after reconciliation
has established actual node loss. Only native release clears a live source; client deletion
or failed handoff finalization cannot discard ownership whose cleanup still needs to run.

Native reads, sampling groups and report-by-exception value deliveries carry an explicit
source-generation admission through their final enqueue. Already-admitted work can finish after
the source stops accepting new work, but cannot deliver a stale value into a replacement binding.
Physical retirement waits for those admissions to drain. A retired monitored-node consumer
remains usable by already-admitted reads and queued notifications until the same generation
gate drains; reclamation then disposes it before destroying the address space. Notification
fences order logical item finalization without acquiring a separate lifetime retention.
Consumer disposal failures fault the retirement task and remain owned for cleanup retry.

For runtime edits of an `AsyncCustomNodeManager`, await `manager.AddressSpace.AddNodeAsync(node, ct)`
(the `ILocalAddressSpace.AddOrUpdateNodeAsync` adapter writes through the same editor).
The complete subtree is indexed before its unresolved items in that manager's stable slot are
checked for recovery; other unresolved nodes are not retried. Use `AddressSpace.CreateInstanceAsync`
when creating an instance under a parent with child-id assignment and model-change emission.
The synchronous `AddressSpace.AddNode` skips the recovery step.

Both asynchronous paths index nodes before recovery. If recovery is canceled or fails, the call
can throw after nodes have been registered. Inspect the address space before retrying.

Root event reporting propagates the exact source through its system context, not ambient
execution state. The Server notifier's queued deliveries keep their own admissions to that
source, including when retirement starts during reporting. Forward the supplied context when
implementing an event-reporting sink. Its source provenance expires when the root reporting
call returns or fails; keeping a copy of the context does not authorize later emissions.

Condition-refresh callbacks receive invocation-scoped `IEventMonitoredItem` targets. Use their
interface properties and `QueueEvent` methods rather than casting or comparing object identity with
stored subscription items. The targets preserve item ids, handles, filters, authorization and the
original item's virtual queue behavior. They carry the admitted source across asynchronous callback
work, including retirement, and expire as soon as that manager's callback returns, fails or is
canceled. Retaining a target does not authorize later queue calls.

`Invalidate` and manager removal make old items terminal. Adding the same NodeId later does not
reactivate them; clients must create new MonitoredItems. Durable subscription restoration preserves
the terminal state.

That notification is queued in its natural position (Part 4 §5.13.1.5) and is never discarded: on
a full queue an incoming value is dropped instead. At the default `queueSize` of 1 there is no
queue, so the notification simply becomes the served value and a later sample replaces it. Only one
such notification is pending at a time, and it is not preserved across a durable subscription
restart. Issue [#4102](https://github.com/OPCFoundation/UA-.NETStandard/issues/4102) records the
specification ambiguity behind this.

`AsyncCustomNodeManager` provides these transitions through the built-in
monitored-item managers. The lifecycle capabilities are internal, not application extension contracts.
An implementation the server cannot migrate safely fails with
`NotSupportedException` before any routing changes.

#### Continuation points

A Browse continuation point can carry a weak identity for its recorded generation. That identity
alone does not keep the generation, its NodeManager, or its routing view alive. Assigning a
stack adapter to `ContinuationPoint.Manager` can resolve a generation owned by its wrapped manager.
The getter can return that owner instead of the assigned adapter, or `null` if the identity no
longer resolves.

The point's `Data` and `NodeToBrowse` can retain cursor data, node handles, or objects reachable
from them. For example, a `DirectoryBrowser` created by a `FileSystemNodeManager` can retain
that manager as its host. The base `ContinuationPoint.Dispose` implementation disposes `Data`
at most once when it implements `IDisposable` but does not clear the property. Code that keeps
the point can therefore retain its host after disposal.

For `BrowseNext`, the server checks the recorded generation before the NodeManager resumes the
cursor. For `HistoryRead`, the server performs this check when the Session uses its built-in
continuation-point store. A resume after the checked generation's gate closes returns
`BadContinuationPointInvalid`. An already-admitted request may finish on its pinned immutable view,
but a later page resolves target nodes through that request's current view. The Session's current
permissions are checked on every page, and another Session cannot consume its token.

With the built-in Session store, a history-read scope can transfer its restored point only
while the NodeManager callback is active. A captured asynchronous context cannot restore that
point from an expired scope or use that scope to claim a newer point with the same token.
Complete work using a restored point before the callback returns; retaining the point alone
does not extend the issuing generation's admission.

Retirement waits for request-view epochs and generation-gated background work, not saved
continuation points. The built-in Session store invalidates saved cursors during retirement.
Releasing a point, cache eviction, cancellation, or Session close also disposes their cursor
state. The reclaimer does not notify custom `ISessionContinuationPoints` implementations, and
custom history continuations use the NodeManager's history dispatch path instead of the built-in
saved-generation path. Validate the retirement behavior of custom stores separately.

Paged Browse does not require pre-enumerating targets or declaring dependencies; the file-system
`DirectoryBrowser` uses ordinary cursor pagination. With the built-in Session store, history
providers likewise need not capture or declare NodeManager dependencies; pages from a retired
generation are rejected rather than preserving access to its provider. See
[historian pagination](HistoricalAccess.md#read-pagination--historianresumetoken-and-historianpaget).

The built-in Session store's portable history record preserves the provider identity and resume
token, not a process-local generation identity. A standby validates the provider and captures its
local owning generation before admitting the restored cursor. Later pages still require that
generation's gate to remain open; local retirement invalidates the cursor rather than rebinding
it to a replacement.

#### Namespaces

Namespace indexes are append-only for the lifetime of a running server. Removing a model removes its
Nodes and routing but leaves its namespace URI in `NamespaceArray`, and a later reload or add reuses
the same index. When a live add appends a URI, the server updates `NamespaceArray` and `UrisVersion`.

A Client with [model change tracking](ModelChangeTracking.md) enabled re-reads its namespace table
when it observes the resulting model-change notification, so NodeIds from the newly added namespace
resolve without any application code. See
[Namespace table refresh](ModelChangeTracking.md#namespace-table-refresh). A Client that does not
track model changes keeps the namespace table it fetched while the Session was opened and has to
call `ISession.FetchNamespaceTablesAsync` itself.

#### DataTypes

Runtime DataType registrations are additive. Reload accepts an existing DataType only when its
definition is structurally compatible, rejects incompatible changes, and retains removed stand-in
encodeables so existing Sessions and in-flight values remain decodable.

`INodeManagerLifecycle` stages several lifecycle changes (and their type, reference-type,
encoding and encodeable-factory registrations) in one explicit staging context. Factories receive a
server facade with private namespace tables, a type overlay and an encodeable builder. Use that
supplied server (including contexts copied from it), not a previously captured serving server, when
registering candidate metadata. Staging never changes the serving namespace indexes or registrations.
Prepared transactions, publication capture, and validation are part of this canonical lifecycle
contract; callers do not downcast the lifecycle to discover those operations.

Use typed service-provider interfaces on the supplied server rather than casting it to
`ServerInternalData`. For example, `IConformanceUnitsManagerProvider` exposes the shared
conformance catalog after publication and initialization. Its catalog is unavailable while the
generation is private or detached, so candidate construction and retirement cannot republish
the serving capabilities. The server retains ownership of the catalog.

Publication merges compatible additions into the shared metadata tables and rebinds the candidate's
cached handles to their canonical storage. Those handles also observe subsequent compatible additions.
Metadata is not pinned per request; application-value images and routing generations still are.
Type-table captures share a registration graph until their first mutation,
which copies the type, encoding and reference-name indexes and their connected
hierarchy. This keeps candidate writes private without copying every graph at
capture. The first write still incurs that copy; see
[type registration snapshot measurements](Benchmarks.md#type-registration-snapshots).
Writes to the reserved serving metadata fail with `InvalidOperationException` during the decision callback.
Retiring or aborting a staged manager first detaches its metadata handles, so its deletion callbacks
cannot remove another generation's registrations. Published metadata remains additive for the lifetime
of the server; removing a manager does not reclaim its type or encodeable identifiers.

Batch metadata publication is additive and compatibility-checked before the durable decision.
It preserves serving type relationships, reference names, encoding ownership and activators.
A replacement must not reparent a serving type, reuse a reference name or encoding for another
type, or change a registered CLR type, XML name or data type definition. Such changes fail before
the decision callback; use new type and encoding identifiers for incompatible definitions.
Preparation captures its serving view and private metadata under the lifecycle writer, then
releases the writer before invoking factories, address-space creation, reload participants or
NodeId policy preparation. A generation admission protects a current participant while these
callbacks run. Changes on other NodeManagers may publish concurrently, and a batch prepared
before such a publication still commits: commit moves it onto the newer address space instead of
rejecting it. Only what the batch itself prepared is checked against what changed meanwhile:

- the registrations it replaces or removes must still be current;
- every namespace and server URI index it assigned must still map to the same URI. Two batches
  that append different namespaces at the same index conflict;
- every type it registers must still have the serving registration it saw at preparation, and
  its supertypes must still exist. The same holds for every encodeable registration it adds;
- reference-owner discovery and the diagnostics conformance image are computed again against the
  newer view. They are not a conflict.

A batch that fails these checks is rejected with `NodeManagerLifecycleConflictException` before the
durable decision callback runs; nothing of it is published. The conflict is retryable: dispose the
rejected batch and prepare the changes again against the current address space. Calling `CommitAsync`
again on the rejected batch does not retry it, and an explicit prepared batch never reruns factories.
Other `InvalidOperationException` failures (factory failures, incompatible type definitions, failed
aborts) are not resolved by a retry. A batch begun from an `ILifecycleCapture` keeps its exact-revision
semantics: any newer publication makes it a `NodeManagerLifecycleConflictException`.

Commit also releases the writer while discovering monitored-item transitions and reference owners.
The current generation remains admitted until discovery ends and the writer revalidates the view.
Reference-owner discovery runs outside the writer and host publication semaphores. It pins the
view and admits each existing owner callback through that generation's gate. Reference edits
capture each source's version before later owner callbacks run; publication revalidates the view,
contribution map, and source versions before deciding. When another commit publishes during
discovery, discovery runs again against the newer view (up to eight times before the batch is
rejected as a conflict).

```csharp
await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
    [LifecycleChange.Add(factory)], ct);
LifecycleResult result = await prepared.CommitAsync(
    async token => await store.SaveDecisionAsync(token), ct);
```

Preparation and publication admission are context-free. Request lifetime is discovered by the
lifecycle implementation, so publication does not wait for its own request-view pin.
The hosted lifecycle adapter forwards the exact prepared owner, capture, and cancellation token;
it does not implement a second convenience-operation pipeline. For a runtime NodeSet, put a
`RuntimeNodeSetNodeManagerFactory` in the same addition or replacement change records.

- A completed commit releases the batch; `DisposeAsync` afterwards is optional and does not undo
  publication. An unpublished batch, including one after a failed commit, must be disposed to
  discard its candidates.
- `CommitAsync` returns after publication and reconciliation without waiting for physical deletion,
  disposal, or requests pinned to a retired generation. This also applies when the retired generation
  is already quiescent. Preparing another transaction never joins a retirement callback.
  `result.Retired` completes when all generations retired by
  that batch have been cleaned up, or faults if asynchronous cleanup fails; use it when the caller
  must await teardown. `result.RetiredCount` counts generations already cleaned up when the result was
  created. `result.Revision` identifies the published routing view, and `result.Slots` contains the
  stable application slots in that view. `INodeManagerLifecycle.Revision` and `Slots` expose the
  corresponding information for the current view. A nested lifecycle change during reconciliation
  or readiness can advance the current view without changing the original result's revision or slot set.
- Before the durable decision callback runs, the batch reserves the serving routing revision.
  The host passes that exact reservation to the lifecycle writer when it starts the decision.
  A closed reservation or one from a different mutation cannot start the callback.
  The decision context is explicit. Only the context-free namespace getter uses an
  execution-context adapter. Both identify the exact reservation and expire when it closes.
  Public namespace registration and unregistration from other flows proceed during a pending decision
  when their namespace and manager lifetime are unrelated to the batch. Those mutations update the
  serving routes immediately and are mirrored only into that exact reserved successor, preserving
  route order and existing reader images. Changes to a namespace served by the batch, or to a manager
  being added, replaced, removed or made visible, wait until that reservation is released.
  Both synchronous compatibility APIs and asynchronous namespace APIs use this admission rule;
  cancellation of an asynchronous wait does not release the batch or other waiters.
  Private staged registrations do not enter the serving image during preparation. Namespace changes
  initiated by the durable decision callback itself, including staged changes, are rejected instead
  of waiting on their own reservation.
  Registering a previously unknown unrelated URI appends it after the batch's reserved namespace
  indices. To preserve those indices, the reserved URI suffix becomes permanent before that append,
  even if the decision later fails or is cancelled; candidate routes and managers remain unpublished.
  Existing URI registrations and unregistrations do not materialize the reserved suffix.
  A namespace mutation before reservation still invalidates prepared work; this rule is not an
  implicit rebase of stale batches or other publication invocations.
  Other routing writers fail with `InvalidOperationException` while it is held; readers are
  unaffected. Retry those writers after it releases. A noncommit or cancellation releases only
  that batch's reservation.
- Prepared batches need the default `EncodeableFactory`. Because startup uses the same transaction,
  `StandardServer` rejects an unsupported custom factory before creating its NodeManagers.

#### Retrying committed reconciliation

`LifecycleResult.Issues` reports the current failed reconciliation stages. Retry the
committed result, not the prepared transaction or durable decision:

```csharp
LifecycleResult result = await prepared.CommitAsync(
    PersistDecisionAsync, PublishPreparedApplicationState, ct);
if (result.Issues.Count != 0)
{
    await result.RetryReconciliationAsync(ct);
}
foreach (NodeManagerReconciliationIssue issue in result.Issues)
{
    // InitialFailure preserves the first exception; CurrentFailure describes the latest attempt.
    // IsSuperseded means the original generation/view is gone and this work cannot be retried.
}
```

Retries never decide again, replace a view, change `Revision` or `Slots`, or replace the
`Retired` task. `CleanupFailure` retains the original commit's failure even after a successful
retry; inspect `Issues` for current status. Concurrent retry callers join one attempt. Canceling a
caller's token cancels its wait only; already admitted work runs with an uncancelable token.

The server-owned reconciler checkpoints application publication, reference callbacks, bindings,
monitored-item recovery, readiness, identity policy, namespace notifications, and model/semantic
events separately. Successful stages and reference observers are not replayed. Retry callbacks
acquire a fresh lifecycle operation and only their exact generation gates; they do not hold the
mutation writer. A newer removal or reload makes unfinished work explicitly superseded instead
of invoking a disposed manager. Result status does not retain callback ownership or an admission.
Retirement remains independently owned by the reclaimer.
Application state publication additionally requires its original routing revision: any newer committed
unit supersedes an unfinished application callback, even if its original managers remain live.
`IsRetryable` distinguishes callbacks this result can retry from cleanup owned elsewhere.
Legacy monitored-item handoff failures remain explicit issues, but are not replayed against a retiring
source. Retirement failures fault `Retired` and are logged by the reclaimer; they are not folded into
the returned reconciliation snapshot. A later preparation schedules retryable quiescent cleanup without
waiting for it. Shutdown joins any remaining cleanup.

A throwing application publication callback may already have applied part of its prepared
in-memory state. It **must be idempotent** if retried, must not repeat durable I/O, and must not
overwrite a newer application's durable recovery decision. A callback or event sink that performs
an effect and then throws has an ambiguous outcome: retries provide at-least-once attempts for
that failed callback, not transactional exactly-once delivery to an external sink.

The fallback `AddReferencesAsync` broadcast is checkpointed **per receiving owner**, not per
reference inside a custom owner. A throwing owner may already have applied a prefix of its additions.
Retry sends that same owner's additions again, without rolling back the committed routes or replaying
successful owners. External owners and overrides must therefore implement idempotent/set-style
reference insertion; arbitrary callback side effects receive at-least-once attempts, not exactly-once
delivery. The stack's asynchronous custom manager uses `AddReferenceIfMissing`, its synchronous
counterpart checks `ReferenceExists`, and runtime NodeSet reference tracking deduplicates reference
keys. These storage guarantees do not imply that an arbitrary custom override or external sink is
transactional.

#### Invocation publication units

`lifecycle.CaptureChanges()` records the serving revisions; `BeginAsync(ct)`
begins ownership of the invocation, and `IsCurrent` reports whether the revisions still match. A stale
invocation must be disposed and recaptured. Units are prepared with
`ILifecycleWriter.PrepareAsync` and follow the same decision and cleanup contracts.
Providers implement this capture and preparation contract directly. An unsupported
operation rejects before factories or durable decisions run; there is no fallback
that drops isolation.

The invocation retains a lifecycle operation across its units, so shutdown waits
for it. It does not reserve the mutation writer while factories or reconciliation
callbacks run. Another publication can make its captured revisions stale.
Disposal aborts remaining units, reports cleanup failures and releases operation
ownership.

#### Lifecycle interfaces

The lifecycle has one capture, writer, preparation and committed-result path.
The following interfaces carry its publication and ownership guarantees:

| Surface | Current responsibility | Consumer guidance |
|---|---|---|
| `INodeManagerLifecycle` | Exposes live slots, captures revisions, and prepares transactions. | Use `StandardServer.NodeManagerLifecycle` or the injected provider. `NodeManagerSlot.TryGetCurrent` returns a strong snapshot of the live generation. |
| `ILifecycleCapture` and `ILifecycleWriter` | Preserve captured revisions across sequential prepared units. | Capture before reading application inputs or checking an exact slot generation. A stale writer rejects preparation before factory effects. |
| `IPreparedChanges` | Owns unpublished candidates until commit or disposal. | Commit once or dispose; terminal completion releases the preparation payload. |
| `LifecycleResult` | Reports the committed revision, the changed slots, reconciliation issues and independent retirement. | Handle `CleanupFailure` without replaying the durable decision. Join `Retired` only outside callbacks whose admissions must drain. |
| `INodeManagerReadinessNotification` | Completes readiness for node managers through one awaited callback. | Managers can perform synchronous initialization and return a completed `ValueTask`; see [Awaited readiness](#awaited-readiness). |

Use `LifecycleChange` with `RuntimeNodeSetNodeManagerFactory` to publish runtime
NodeSets; see
[Runtime NodeSets](RuntimeNodeSets.md#startup-and-live-lifecycle-semantics).

Finish a request callback before starting lifecycle work that must drain that
request. During retirement, the reclaimer invalidates the exact generation's
continuation points in the built-in Session store. It does not notify custom
`ISessionContinuationPoints` implementations.

These interfaces do not make explicit inspection handles non-owning. A
`NodeManagerSlotSnapshot` can retain a retired manager after cleanup, and a
`NodeManagerSlot` can retain its current generation and unresolved subscription items.
Callers must also account for references carried by their own exception types,
exception data and callbacks; exposing an exception does not detach its object
graph.

Retaining a read image that holds its `Owner` strongly, or a caller-held array of
managers, can retain retired managers independently of the request's routing pin.
Keeping an application image readable after retirement does not authorize new
callbacks to its retired owner.

#### Prepared Session and all-events bindings

Preparing a batch does not activate Sessions or subscribe event sources on its candidates. After
the decision is accepted, the host publishes the new routing and binds the candidates to the live
Sessions and all-events MonitoredItems. New activations and MonitoredItem create, modify and delete
operations reconcile against the published routes through per-generation binding records. Reconciliation
joins an in-flight bind or reuses a completed binding without repeating its initial callback. A
MonitoredItem modification still dispatches its updated subscription to the owner. Unrelated item and
Session callbacks are not serialized by a global binding semaphore. Lifecycle calls from a callback do
not require an operation context to suspend or resume binding admission. The lifecycle writer is released
while binding callbacks run; a generation admission keeps their owner alive until reconciliation finishes.

All-events creation registers the item before capturing its current owners, rather than subscribing
only the owners in the request's pinned view. Direct creation callbacks retain the original
`OperationContext` and admit the exact live generation. A concurrent publication reconciles the
registered item through the same binding record without repeating its initial callback. Unsubscribe
still addresses the recorded generation after replacement.

Retirement seals record admission before enumerating the generation's bindings, so no new binding can
escape cleanup. Deleting an all-events MonitoredItem during its subscribe callback marks the binding
for release without waiting for that callback; the subscribing operation releases it when the callback
finishes. If that release fails, the pending removal remains recorded for retirement to retry and cannot
be treated as a new subscription. `BadNotSupported` from an all-events owner does not abort publication.
Deletion removes the item from the server's event registry before invoking unsubscribe callbacks, so
a lifecycle operation started inside a callback cannot bind the deleted item to a new generation.

When a facade forwards an all-events subscription to an async node manager, the logical owners share
one physical link to the item on each root notifier. Releasing one owner keeps those links available
to the others. The last owner detaches the links; if a provider callback fails, the retry uses the
original notifier instance and does not repeat successful provider releases.

The generation reclaimer owns retirement independently of the lifecycle writer. Each retired generation
waits for its own view epochs and admitted callbacks; a blocked drain or deletion does not delay unrelated
generations. Successful cleanup stages are retained across retries. A failure faults the retirement task
and is logged, even when a later operation or shutdown successfully retries the remaining stages.
Shutdown joins admitted cleanup; canceling its wait does not cancel an already running cleanup callback.

Closed Sessions and deleted MonitoredItems are not restored. Exceptions and bad subscription
results after publication are reported in `LifecycleResult.CleanupFailure`; they do not turn
a committed decision into an abort or block readiness and retirement.

#### Prepared external references

Prepared batches precompute external reference edits for surviving and candidate NodeManagers.
References use ordinary node-owned storage, not request-selected snapshots. Publication removes
dropped references before switching routes and installs additions after their target owners are
visible. Reference observers run afterward, outside publication; abort leaves serving references
unchanged. Candidate metadata handles are resolved before the durable decision. Once routes are
published, prepared reference additions complete even if the post-commit application-state callback
fails; that failure cannot restore the prior routing view. This path supports the in-memory `NodeState`
ownership model of `AsyncCustomNodeManager`; a custom external
reference store is rejected before the decision.

For an indexed node owned by an `AsyncCustomNodeManager`, use
`AddressSpace.AddReferenceAsync` to link an externally owned source to it:

```csharp
await manager.AddressSpace.AddReferenceAsync(
    ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, isInverse: false,
    node.NodeId, ct);
```

The method adds the reciprocal reference on `node`. For a private candidate it
stages the external reference until publication; for a published manager it
adds the reference through the master. The external source must exist by
publication; a missing source rejects the commit before its durable decision.
Deleting or replacing the target before publication discards its staged
reference. Deleting a target from a published lifecycle manager also removes
its contribution, so a later publication does not restore the reference. Finish
changes to the candidate before starting its commit.

#### Change notifications

Every committed lifecycle transaction emits one compressed model-change notification. Reload also
emits a semantic-change notification when values of Properties marked with the `SemanticChange`
access-level bit changed.

### How to make a node manager reloadable

A NodeManager can be added and removed through the lifecycle provider without extra work. Reload
needs more, because the references other NodeManagers hold into the retired address space have to be
carried over to the replacement. A NodeManager can only be reloaded when it implements
`INodeManagerReloadParticipant`; reloading one that does not fails with `NotSupportedException`
before anything changes.

The contract is a single method:

```csharp
public interface INodeManagerReloadParticipant
{
    ValueTask<ArrayOf<LocalReference>> PrepareReloadAsync(
        IAsyncNodeManager replacement,
        CancellationToken ct = default);
}
```

The server calls it on the outgoing generation, with the already-built replacement, before any
routing changes. It has two jobs: re-add the references your manager contributed to Nodes it does
not own (such as an `Organizes` reference from the ns=0 `Objects` folder to your root) so the foreign
Nodes point at the new generation, and return, as `LocalReference` counterpart edges
`(sourceId, referenceTypeId, isInverse, targetId)` with source and target swapped and `isInverse`
negated, every inbound reference whose target the replacement no longer contains.

A minimal implementation looks like this:

```csharp
public async ValueTask<ArrayOf<LocalReference>> PrepareReloadAsync(
    IAsyncNodeManager replacement,
    CancellationToken ct = default)
{
    if (replacement is not MyNodeManager target)
    {
        throw new NotSupportedException(
            "This NodeManager can only be reloaded with another instance of the same type.");
    }

    // 1. hand the references we added to foreign Nodes to the replacement.
    Dictionary<NodeId, IList<IReference>> addedReferences = GetAddedReferences();
    await target.AddReferencesAsync(addedReferences, ct).ConfigureAwait(false);

    // 2. report the counterparts whose target the replacement no longer has.
    var dropped = new List<LocalReference>();
    foreach (KeyValuePair<NodeId, IList<IReference>> entry in addedReferences)
    {
        if (target.ContainsNode(entry.Key))
        {
            continue;
        }

        foreach (IReference reference in entry.Value)
        {
            if (!reference.TargetId.IsAbsolute)
            {
                dropped.Add(new LocalReference(
                    (NodeId)reference.TargetId,
                    reference.ReferenceTypeId,
                    !reference.IsInverse,
                    entry.Key));
            }
        }
    }

    return new ArrayOf<LocalReference>(dropped.ToArray());
}
```

Practical guidance:

* Keep a record of the cross-manager references you create (for example the `externalReferences`
  dictionary handed to `CreateAddressSpaceAsync`) so `PrepareReloadAsync` can replay it; the base
  classes do not track them.
* Throw `NotSupportedException` for an incompatible replacement rather than skipping the transfer.
* Do not mutate your own Nodes: the replacement already owns the address space.
* Reload is transactional: if you throw, Clients never see a partially applied model.

`RuntimeNodeSetNodeManager` (see
`src/Opc.Ua.Server/RuntimeNodeSet/RuntimeNodeSetNodeManager.cs`) and the host of a raw
`INodeProvider` implement the interface, so runtime NodeSets and raw providers reload out of
the box. An `AsyncCustomNodeManager` or a fluent node manager can be added and removed live and
becomes reloadable once it implements the interface.

### Related documentation

* [Runtime NodeSets](RuntimeNodeSets.md) — loading NodeSet2 XML without source generation.
* [Source-generated NodeManagers](#source-generated-node-managers) — compile-time models.
* [Dependency Injection](DependencyInjection.md) — the `services.AddOpcUa()` hosting surface.
* [Model Change Tracking](ModelChangeTracking.md) — how Clients observe address-space changes.

## Server address-space metadata

This guide covers two server-startup behaviours that keep the published
address space consistent with what the server can actually serve:

- namespace metadata objects under `Server/Namespaces`;
- historical-access advertisement on variables.

### NamespaceMetadata for every namespace

OPC UA Part 5 requires the `Server/Namespaces` object to describe the
namespaces exposed by a server. Companion specifications repeat the
same requirement in their namespace-metadata clauses so clients can
compare `NamespaceVersion` and `NamespacePublicationDate` against cached
models.

`StandardServer` calls the overridable
`PublishNamespaceMetadataAsync(IServerInternal, CancellationToken)` seam
during startup, after conformance units are published and before the
server accepts sessions. The default implementation uses
`NamespaceMetadataPublisher` to walk `NamespaceArray` and ensure every
namespace URI has a `NamespaceMetadataType` object under
`Server/Namespaces`.

For source-generated models, the publisher fills
`NamespaceVersion` and `NamespacePublicationDate` from the
`ModelDependencyAttribute` stamped on model assemblies. Existing
metadata objects and already-populated values are preserved.

An existing metadata object is recognized by its type definition
(`NamespaceMetadataType` or a subtype) and its `NamespaceUri` property,
not by its CLR state type. A companion NodeSet imported with
`UANodeSet.Import(context, nodes)` and no state factory carries its own
metadata object as a plain `BaseObjectState`; the publisher keeps that
object as the only metadata object of its namespace instead of creating
a duplicate, and leaves its values untouched. Its
`DefaultRolePermissions`, `DefaultUserRolePermissions` and
`DefaultAccessRestrictions` properties, whether linked as children or
only through `HasProperty` references, provide the namespace default
permissions, and changes to their values invalidate the permission
caches. A default property that the NodeSet declares without a value
(as the DI NodeSet does) was never initialized and counts as not
configured, so the namespace keeps the server defaults; a configured
value that cannot be read or decoded still denies access. While a
`HasProperty` target of such an object cannot be resolved (for example
because its node manager is still starting) and a default property is
still missing, the namespace defaults are unknown: permission checks for
that namespace fail closed until the target resolves, and the object is
still never duplicated. The same holds while the object's `NamespaceUri`
property cannot be resolved, or is present but holds no value or an empty
one yet: the
namespace the object describes is
unknown, so lookups of every namespace without its own metadata object
fail closed and no metadata object is created for them until the
property resolves. OPC 10000-5 §6.3.14 derives the BrowseName of such an
object from its namespace, so when the BrowseName name is a namespace URI
registered in the server's `NamespaceArray`, only that namespace is
treated as unknown and all other namespaces are unaffected. Because no
`NamespaceMetadataState` exists for such a namespace,
`INamespaceMetadataService.GetNamespaceMetadataStateAsync` and
`CreateNamespaceMetadataStateAsync` return `null` for it; callers of
`CreateNamespaceMetadataStateAsync` must treat `null` as "metadata is
provided, or may be provided, by another object" and leave that object
as is.

#### Node-manager authoring note

Attaching a child to an object owned by another node manager is not
enough to make it browseable through the master node manager. This is
common for namespace metadata because `Server/Namespaces` is a namespace
0 object owned by the server node manager, while the metadata
object may be created by another manager. Register the link as a
cross-manager reference with `AddReferencesAsync` when the owner differs.
`NamespaceMetadataPublisher` does this check automatically for metadata
objects it creates and for existing metadata objects it keeps, such as an
untyped NodeSet import, without changing their values.

Servers that publish namespace metadata themselves can override
`StandardServer.PublishNamespaceMetadataAsync` and either add custom
metadata or return without doing work.

### Historical-access reconciliation

Before publishing a routing batch, the server withdraws historian registrations
owned by the departing generations. If a withdrawal fails, the server restores
the affected registrations at their original lookup precedence before changing
any generation gates or publishing the new routes.

Official companion NodeSets often declare `Historizing="true"` or set
`AccessLevel` bits such as `HistoryRead` on variables whose type is
capable of history. A concrete server still needs a historian provider
before it can serve `HistoryRead` or `HistoryUpdate` for those variables.

During master-node-manager startup, every `AsyncCustomNodeManager`
reconciles this advertisement before external references are applied.
For each variable that advertises historical access, the server checks
whether an `IHistorianProvider` resolves through:

1. the node manager's `GetHistorianProvider(NodeState)` override;
2. the server-wide historian registry (`RegisterForNode`,
   `RegisterForNamespace`, then `RegisterDefault`).

If no provider resolves, the server clears `Historizing` and masks
`HistoryRead` / `HistoryWrite` from `AccessLevel`,
`UserAccessLevel`, and the corresponding attribute read callbacks. This
keeps direct reads of the attributes consistent with the values stored
on the node.

Variables with a historian keep their NodeSet-declared history surface.
Use `builder.UseHistorian()` and `.Historize()` from the fluent server
API, or override `GetHistorianProvider`, when a NodeSet variable should
continue advertising historical access.

### See also

- [Historical Access](HistoricalAccess.md) — historian provider model
  and fluent `.Historize()` wiring.
- [Source-generated NodeManagers](#source-generated-node-managers) —
  NodeSet2 import, fluent node creation, and runtime instance NodeId
  assignment.

## Source-generated node managers

This guide explains how to use the OPC UA stack source generator to emit a
ready-to-host `AsyncCustomNodeManager` for an information model design XML, and
how to wire callbacks (read/write/method/lifecycle) using the fluent
`INodeManagerBuilder` API. The combination is designed for **single-file,
NativeAOT-friendly** servers — see
`samples/MinimalApi/MinimalBoilerServer` for the canonical sample.

### What the generator produces

The base source generator already emits, for each model design:

- `Add{Ns}(NodeStateCollection, ISystemContext)` — populates a node
  collection.
- `Add{Ns}(INodeStateFactoryBuilder)` — registers strongly-typed activators.
- `Add{Ns}DataTypes(IEncodeableFactoryBuilder)` — registers encodeables.

When `ModelSourceGeneratorGenerateNodeManager=true` is set **or** a
class is annotated with `[Opc.Ua.Server.Fluent.NodeManagerAttribute]`,
the generator **additionally** emits, in either the `{ModelNamespace}`
namespace (legacy MSBuild mode) or the user class's namespace
(attribute mode):

- `public partial class {Ns}NodeManager : FluentNodeManagerBase` (legacy)
  or `public partial class {UserClass} : FluentNodeManagerBase` (attribute);
  `FluentNodeManagerBase` derives from `AsyncCustomNodeManager`
  - Constructor `(INodeProviderContext, ApplicationConfiguration)`.
  - Pre-registers the model namespace URI.
  - `DefineAddressSpace(AddressSpaceDefinitionBuilder)` (see
    [Declaring the address space](#declaring-the-address-space)) calls the
    base first (which adds the `ConfigureAsync` pass), adds the model's
    nodes with `definition.AddNodes(context => new NodeStateCollection().Add{Ns}(context))`,
    adds the `Configure` partials as one `ConfigureFluent` step, and
    finally calls `partial void Define(AddressSpaceDefinitionBuilder definition)`
    so a sibling partial can add instance hooks, node bindings and
    configure or activated steps. The host activates the definition with
    the non-virtual `CreateAddressSpaceAsync`; the generator no longer
    emits `CreateAddressSpaceAsync`, `LoadPredefinedNodesAsync`,
    `OnPredefinedNodeAdded` / `RemovePredefinedNodeAsync` overrides or
    per-node resolvers.
  - The lifecycle notifications (`NotifyNodeAdded`, `NotifyNodeRemoved`)
    and `OnMonitoredItemCreated` are dispatched by `FluentNodeManagerBase`
    for every node the activation or the editor registers.
  - Declares `partial void Configure(INodeManagerBuilder builder);` for
    synchronous user wiring, and inherits
    `protected virtual ValueTask ConfigureAsync(INodeManagerBuilder builder, CancellationToken cancellationToken)`
    from `FluentNodeManagerBase` for wiring that has to `await`
    (materialising instances, reading a store). `ConfigureAsync` runs
    first, so the nodes it creates exist by the time `Configure` wires
    callbacks against them. The hook is a `virtual` method rather than a
    second `partial` because a partial method can be optional
    (`partial void`) or awaitable (extended partial, must be
    implemented) — not both. Use either or both.
  - Implements `INodeSetImportFactoryProvider` by delegating to the
    model's generated `{Ns}NodeSetImportFactoryProvider`, so a NodeSet2
    document imported through `builder.Import` materialises this model's
    nodes as their generated `*State` subclasses. A
    `partial void AddNodeSetImportFactories(List<INodeSetImportFactory>)`
    hook lets a dependency model contribute its own factories. See
    [Importing a NodeSet2 overlay at runtime](#importing-a-nodeset2-overlay-at-runtime--builderimport).
- `public sealed class {Ns}NodeSetImportFactoryProvider`
  - One `INodeSetImportFactory` per model type/declaration, each calling
    a concrete constructor for an empty state.
- `public class {Ns}NodeManagerFactory : IAsyncNodeManagerFactory`
  - Returns the namespace URI in `NamespacesUris`.
  - `CreateAsync(INodeProviderContext, ApplicationConfiguration, CancellationToken)`
    returns a `ValueTask<IAsyncNodeManager>` containing a new manager
    instance.
  - Both members are `virtual` so consumers can subclass to add a second
    namespace or swap in a manager subclass.

`StandardServer.AddNodeManager` takes an `IAsyncNodeManagerFactory`, so the
generated async factory binds to it directly.

#### The generated activation pipeline

A generated manager has no activation code of its own: the host calls
the non-virtual `AsyncCustomNodeManager.CreateAddressSpaceAsync`, which
activates the definition the generated `DefineAddressSpace` described
(see [Activation order](#activation-order) for the general steps). The
order of the generated definition — base first, then the model's nodes,
then the `Configure` partials, then `Define` — is pinned by
`NodeManagerGeneratorTests`. Together they run like this:

```mermaid
sequenceDiagram
    autonumber
    participant H as Host
    participant M as Generated NodeManager
    participant U as Your partial or override
    participant B as Activation NodeManagerBuilder

    H->>M: CreateAddressSpaceAsync(externalReferences, ct)
    M->>U: DefineAddressSpace (once): base, AddNodes(Add{Ns}),<br/>ConfigureFluent(Configure partials), Define(definition)
    M->>M: bind namespaces
    M->>M: register Add{Ns} nodes (types first),<br/>running instance hooks
    Note over M: PredefinedNodes is populated

    M->>U: await ConfigureAsync(builder, ct)
    Note over U: the awaitable seam — materialise<br/>instances, read a store, await I/O
    M->>U: Configure(builder), Configure(typedBuilder)
    Note over U: synchronous wiring, against nodes<br/>ConfigureAsync has already created
    M->>U: configure steps added in Define

    M->>B: register authored nodes and NodeSet imports
    Note over M: staged nodes reach the address space
    M->>U: OnNode hooks and Bind* bindings
    M->>M: reverse-reference pass into externalReferences
    Note over M: authored nodes publish edges to other managers

    Note over M,B: seal
    M->>B: SealGraphAuthoring
    Note over B: no further authoring, nothing activated yet
    M->>U: replay NotifyNodeAdded for every predefined node
    M->>B: CompleteSealAsync
    Note over B: drain staged root notifiers,<br/>then start the simulations
    M->>U: OnActivated steps
    Note over M: the server is ready
    M->>U: OnServerReady steps
```

Both ends of the seal matter. Sealing before the replay stops an
`OnNodeAdded` handler from authoring nodes nothing would register any
more; activating after it keeps a simulated value change from preceding
the `OnNodeAdded` handler of its own node.

### Opting in

Reference the `OPCFoundation.NetStandard.Opc.Ua.SourceGeneration` NuGet package.
NuGet imports the package's build props automatically; no explicit import is needed.
Only the in-repository `ProjectReference` setup requires an explicit import of
`OPCFoundation.Opc.Ua.SourceGeneration.props`; see
[Project Reference (internal development)](SourceGeneratedDataTypes.md#project-reference-internal-development).

Then choose **one** of the two opt-in modes:

#### Per-class opt-in via `[NodeManager]` (recommended)

Annotate the user-authored partial class that should host the generated
manager:

```csharp
using Opc.Ua.Server.Fluent;

namespace MyCompany.MyServer;

[NodeManager]
public partial class MyDeviceNodeManager
{
    partial void Configure(INodeManagerBuilder builder)
    {
        // wire your callbacks here
    }
}
```

The generator emits a sibling `partial class MyDeviceNodeManager :
AsyncCustomNodeManager` and a `MyDeviceNodeManagerFactory` (implementing
`IAsyncNodeManagerFactory`) in the same namespace as the user class. No
MSBuild flag is required.

When a project carries multiple model designs, disambiguate which
design the attribute targets via either:

```csharp
[NodeManager(NamespaceUri = "http://opcfoundation.org/UA/Boiler/")]
```

or by file stem:

```csharp
[NodeManager(Design = "BoilerDesign")]
```

Set `GenerateFactory = false` to suppress factory emission when you want
to ship a hand-written `IAsyncNodeManagerFactory`.

When the manager also owns namespaces beyond the model's own — most
commonly a separate *instance* namespace for nodes created at runtime —
declare them on the attribute:

```csharp
[NodeManager(
    NamespaceUri = "http://opcfoundation.org/UA/Boiler/",
    AdditionalNamespaceUris = new[]
    {
        "http://opcfoundation.org/UA/Boiler/Instance"
    })]
```

The generated constructor passes them to the base manager together with
the model namespace and the generated factory advertises them in
`NamespacesUris`, so the master node manager routes requests for those
namespaces to this manager from the moment it is built. The namespace
list is fixed by the constructor: there is no `SetNamespaces` or
`NamespaceUris` setter to extend it later, and the master builds its
namespace routing from what the manager reported when it was
constructed.

The URI expressions must be available to Roslyn before this generator
runs: use string literals, `const` values declared in ordinary source,
or constants from a referenced assembly. A constant emitted by another
generator in the **same compilation** is not available. Such an
expression reports `MODELGEN035` at the offending argument instead of
silently dropping the namespace from the generated manager and factory.

##### Taking over the constructor and the namespace order

The generator emits two constructors:

```csharp
public MyDeviceNodeManager(INodeProviderContext server, ApplicationConfiguration configuration)
    : this(server, configuration, null) { }

protected MyDeviceNodeManager(
    INodeProviderContext server,
    ApplicationConfiguration configuration,
    string[]? namespaceUris)
    : base(server, configuration, namespaceUris ?? DefaultNamespaceUris()) { … }
```

Chain to the protected one from a constructor of your own when the
manager needs collaborators the generated signature does not carry, or
when it owns a different set of namespaces. `DefaultNamespaceUris()`
returns the attribute's set, model namespace first.

The order decides which namespace becomes `NamespaceIndexes[0]` and
therefore the manager's own `NamespaceIndex` — the one a browse path
without an explicit `ns=` prefix resolves in, and the one
`CreateFluentBuilder` defaults to. It does **not** decide where runtime
NodeIds are minted: that is the NodeId factory's
`DefaultNamespaceIndex`, so a manager whose instances belong in a
namespace of its own points the factory at that namespace and leaves the
order alone. See
[Which namespace](NodeIdAssignment.md#which-namespace).

```csharp
[NodeManager(
    NamespaceUri = Namespaces.MyModel,
    AdditionalNamespaceUris = ["urn:my:instances"],
    GenerateDefaultConstructor = false,
    GenerateFactory = false)]
public partial class MyDeviceNodeManager
{
    private readonly IMyDatabase m_database;

    public MyDeviceNodeManager(
        INodeProviderContext server,
        ApplicationConfiguration configuration,
        IMyDatabase database)
        // null adopts DefaultNamespaceUris(): the model namespace first
        : this(server, configuration, null)
    {
        m_database = database;

        // the records this manager creates are its own instances, so they
        // are minted next to the model rather than into it
        NodeIdFactory = NodeIdFactory.WithDefaultNamespaceIndex(
            (ushort)server.NamespaceUris.GetIndex("urn:my:instances"));
    }
}
```

`GenerateDefaultConstructor = false` suppresses the public two-argument
form so callers cannot build the manager without its collaborators. The
generated factory constructs the manager through exactly that form, so a
manager that suppresses it — and does not declare a replacement with the
same signature — must set `GenerateFactory = false` too.

##### Binding to a model a referenced assembly supplies

A `[NodeManager]` normally lives in the project that emits the model.
That is impossible when the model belongs to a package which cannot
reference `Opc.Ua.Server` — a model-only assembly shared with clients,
for example. Point the attribute at the model anyway: add its design as
`AdditionalFiles` in the server-side project, and the generator emits
the manager and its fluent surface there while the model types keep
coming from the reference.

```xml
<!-- MyServer.csproj — the model itself lives in MyModel.csproj -->
<ItemGroup>
  <ProjectReference Include="..\MyModel\MyModel.csproj" />
  <AdditionalFiles Include="..\MyModel\Design\MyModel.xml" />
  <AdditionalFiles Include="..\MyModel\Design\MyModel.csv" />
</ItemGroup>
```

Nothing else is needed — no `ModelSourceGeneratorFluentAccessorsOnly`.
Without a binding, a design that a reference already supplies stays
skipped, exactly as before, so this cannot start duplicating types by
accident.

Two conditions apply, both reported as `MODELGEN014` when unmet: the
referenced assembly must publish the model under the same C# prefix, and
it must not already contain generated fluent accessors (a model-only
assembly built with `ModelSourceGeneratorOmitFluentApi` does not). The
project-wide `ModelSourceGeneratorGenerateNodeManager` switch is not a
substitute here and is still rejected in accessors-only builds: it would
emit conventionally named managers into the referenced model's own C#
namespace for every design in the project.

#### Project-wide opt-in via MSBuild property (legacy)

If you prefer a generator-derived class identity (`{Prefix}NodeManager` /
`{Prefix}NodeManagerFactory`) without authoring a stub partial, set the
opt-in property:

```xml
<PropertyGroup>
  <ModelSourceGeneratorGenerateNodeManager>true</ModelSourceGeneratorGenerateNodeManager>
</PropertyGroup>

<ItemGroup>
  <AdditionalFiles Include="Generated\MyModelDesign.xml" />
  <AdditionalFiles Include="Generated\MyModelDesign.csv" />
</ItemGroup>
```

This emits `{Prefix}NodeManager` + `{Prefix}NodeManagerFactory` for
every design in the project. Wire callbacks by adding a sibling
`partial class {Prefix}NodeManager` that implements `Configure`.

Without either opt-in, only the existing `Add{Ns}*` extensions are
emitted — hand-written `AsyncCustomNodeManager` subclasses keep
working unchanged.

### Wiring callbacks: the `Configure` partial

Author a sibling partial that fills in `Configure`:

```csharp
namespace MyModel;

public partial class MyModelNodeManager
{
    // The source-generated constructor retains the exact startup
    // configuration on FluentNodeManagerBase. Use the protected property
    // from any user-authored partial; no custom factory is required.
    private MyModelConfiguration? Settings =>
        Configuration?.ParseExtension<MyModelConfiguration>();

    partial void Configure(INodeManagerBuilder builder)
    {
        builder
            .Node("Boilers/Boiler #1/Drum1001/LevelIndicator/Output")
            .OnRead(MyReadHandler);

        // Resolve a singleton instance by its TypeDefinitionId — stable
        // across deployments and independent of where the instance sits
        // in the tree. Ideal for well-known types like
        // HistoryServerCapabilities or a single BoilerType instance.
        builder
            .NodeFromTypeId(ExpandedNodeId.ToNodeId(
                MyModel.ObjectTypeIds.BoilerType, Context.NamespaceUris))
            .OnNodeAdded((ctx, node) => /* ... */);

        // For multi-instance types, disambiguate with a BrowseName:
        builder
            .NodeFromTypeId(
                ExpandedNodeId.ToNodeId(MyModel.ObjectTypeIds.BoilerType, Context.NamespaceUris),
                new QualifiedName("Boiler #2", nsIndex))
            .OnRead(MyReadHandler);
    }
}
```

Path syntax is `/`-separated **BrowseNames**, rooted at the model
namespace's predefined nodes. Optional `ns=N;` prefix lets you target a
different namespace.

#### Addressing modes

| Method | Resolves by | Use when |
|--------|-------------|----------|
| `Node(string path)` | BrowseName path | Deterministic tree layout, multiple siblings |
| `Node(NodeId id)` / `Node<TState>(NodeId id)` | Absolute NodeId | You own the id (e.g. generated `Variables.*`) |
| `NodeFromTypeId(NodeId typeId)` / `NodeFromTypeId<TState>(NodeId typeId)` | `BaseInstanceState.TypeDefinitionId` | Singleton instance of a well-known type |
| `NodeFromTypeId(NodeId typeId, QualifiedName browseName)` | TypeDefinitionId + BrowseName | Multi-instance types — pick one |
| `Node<TState>(TState node)` | Nothing — takes the node as given | You already hold the `NodeState` (see below) |

`NodeFromTypeId` walks every predefined node owned by this manager
(and their sub-trees) at Configure-time. Error matrix:

* `BadNodeIdInvalid` — `typeId` is null or `IsNull`.
* `BadNodeIdUnknown` — no instance carries that `TypeDefinitionId`, or
  the optional `browseName` disambiguator finds no match.
* `BadBrowseNameDuplicated` — more than one candidate and no
  disambiguator was supplied (or multiple candidates share the same
  `browseName`).
* `BadTypeMismatch` — typed overload's `TState` cast fails.

`Node<TState>(TState node)` is the one addressing mode that does not
consult the predefined-node graph. Use it for nodes that appear *after*
`Configure` has run — a service object a host contributes at runtime, a
subtree replaced through `AddressSpace.ReplaceInstanceAsync`, a device
discovered while the server is up — so the same fluent wiring recipe
applies to statically declared and runtime-created nodes alike:

```csharp
private async Task ConfigureServiceAsync(MyServiceState service)
{
    NodeManagerBuilder builder = CreateFluentBuilder(namespaceIndex);
    builder.Node(service.DoSomething!)
           .OnReadRolePermissions(GrantSelfAdmin);
    await builder.SealAsync().ConfigureAwait(false);
}
```

The builder exposes:

| Method | Wires |
|--------|-------|
| `OnRead` / `OnWrite` (sync handler or async callback) | `BaseVariableState.ValueSource` — one `CallbackValueSource`; a second read, write or source throws `BadConfigurationError` |
| `WithValueSource` | `BaseVariableState.ValueSource` (stored, callback or external) |
| `OnCall` | `MethodState.OnCall` — return a `ServiceResult`, or `call.Complete(...)` for ordered outputs and operation/input diagnostics |
| `UseMiddleware` | `NodeState.UseMiddleware` — attribute middleware on this node |
| `OnReadRolePermissions` / `OnReadUserRolePermissions` | `NodeState.OnRead*RolePermissions` — compute the permission set per request (e.g. grant a caller a role on its own record) |
| `OnNodeAdded` / `OnNodeRemoved` | Lifecycle dispatch from `NotifyNodeAdded` |
| `OnEvent`, `OnConditionRefresh`, `OnHistoryRead`, `OnHistoryUpdate` | Node or manager-level dispatch keyed by `NodeId` |
| `OnCreateMonitoredItem`, `OnMonitoredItemCreated`, `OnMonitoredItemModified`, `OnMonitoredItemDeleted`, `OnMonitoringModeChanged` | Data-change monitored-item creation and lifecycle |

`INodeManagerBuilder.NodeManager` is typed as `IAsyncNodeManager`. Cast it
to your concrete manager type if you need direct access.

Ordinary `Node(...)` / `Variable(...)` resolution happens **once**
during the activation's configure steps, against the in-memory predefined-node
tree. Virtual node families are registered during the same phase but
materialize individual nodes per service operation as described below.
There is no reflection, no `Activator.CreateInstance`, no
`Expression.Compile` — the whole pipeline is NativeAOT-safe.

For methods that need an operation result and per-input diagnostics together,
see [complete method invocation results](#complete-method-results-and-diagnostic-forwarding). This
asynchronous handler is exclusive with ordinary method handlers and also works
on virtual method families.

#### On-demand virtual node families

Use `ResolveNodes` when the manager owns a potentially large or external
address space that must not be copied into `PredefinedNodes`. The first
delegate is a cheap ownership test and must not perform I/O. The second
delegate materializes the requested `NodeState` asynchronously:

```csharp
partial void Configure(INodeManagerBuilder builder)
{
    builder.ResolveNodes(
            nodeId => TryParseRegisterId(nodeId, out _),
            async (context, nodeId, ct) =>
            {
                RegisterAddress address = ParseRegisterId(nodeId);
                RegisterMetadata? metadata =
                    await m_device.DescribeAsync(address, ct);
                if (metadata is null)
                {
                    return null;
                }

                return new BaseDataVariableState(parent: null)
                {
                    NodeId = nodeId,
                    BrowseName = new QualifiedName(metadata.Name, nodeId.NamespaceIndex),
                    DisplayName = metadata.Name,
                    DataType = metadata.DataType,
                    ValueRank = ValueRanks.Scalar
                };
            })
        .OnRead(ReadRegister)
        .OnWrite(WriteRegister)
        .OnCreateBrowser(CreateRegisterBrowser)
        .OnMonitoredItemCreated(StartPushSource);
}
```

Predefined nodes always win. On a predefined-node miss,
`FluentNodeManagerBase` selects exactly one matching virtual family,
creates an unvalidated `NodeHandle`, and invokes the resolver during
normal node validation. Overlapping predicates fail with
`BadConfigurationError` rather than depending on registration order.

The resolver may return `null` for a syntactically valid id whose backing
object does not exist. A returned node with `NodeId.Null` receives the
requested id; a conflicting non-null id is rejected with `BadNodeIdInvalid`.
Resolver `ServiceResultException` failures and callback-template validation
errors retain their exact status and are not cached as missing nodes.
Batched operations report these errors only for the affected item and
continue processing other items. During stored monitored-item restoration,
a validation failure is logged and that item is skipped without aborting
the remaining items. Request cancellation still stops the operation.

Browse and TranslateBrowsePaths isolate resolver failures per target reference:
the failed reference is logged and skipped without discarding healthy siblings,
including branches in a multi-element path. A failure resolving the starting
node still fails that browse or path.

The stack caches results only in its existing per-operation and monitored-component caches:
virtual nodes are never inserted into `PredefinedNodes`.

The returned `IVirtualNodeBuilder` applies one callback template to every
materialized member of the family. It supports read/write/call,
condition/event, history, browser, monitored-item creation, and
monitored-item lifecycle hooks. `OnCreateBrowser` uses the ordinary
`NodeState.CreateBrowser` contract, so custom browsers still participate
in browse filtering, continuation points, and translate-path handling.

#### Monitored-item creation and lifecycle

`OnCreateMonitoredItem` runs before the default sampled item is
allocated. It can keep the default path, reject the request with an exact
status, or supply a factory for a custom
`ISampledDataChangeMonitoredItem`:

```csharp
builder.Node("Buffers/UInt32")
    .OnCreateMonitoredItem((request, ct) =>
    {
        if (!request.Request.RequestedParameters.Filter.IsNull)
        {
            return new ValueTask<MonitoredItemCreateDecision>(
                MonitoredItemCreateDecision.Refuse(
                    StatusCodes.BadFilterNotAllowed));
        }

        if (!string.IsNullOrEmpty(request.Request.ItemToMonitor.IndexRange))
        {
            return new ValueTask<MonitoredItemCreateDecision>(
                MonitoredItemCreateDecision.Refuse(
                    StatusCodes.BadIndexRangeInvalid));
        }

        return new ValueTask<MonitoredItemCreateDecision>(
            MonitoredItemCreateDecision.Use(
                factory => new BufferMonitoredItem(factory)));
    })
    .OnMonitoredItemCreated(OnCreated)
    .OnMonitoredItemModified(OnModifiedAsync)
    .OnMonitoringModeChanged(OnModeChangedAsync)
    .OnMonitoredItemDeleted(OnDeletedAsync);
```

The stack allocates the id and owns registration for a custom item. It
supplies the validated filter/range, revised sampling interval and queue
size, manager handle, subscription information, and durability setting
through `MonitoredItemFactoryContext`. The returned item must preserve
that identity and ownership. Both built-in monitored-item managers then
handle modify, monitoring-mode, delete, and manager-lifecycle operations
normally. `Use(factory, queueInitialValue: true)` additionally performs
the standard initial attribute read; push-style items omit it by default.

For a source that owns every value notification, use the standard push-item
factory rather than only skipping the initial read:

```csharp
builder.Node("Buffers/UInt32")
    .OnCreateMonitoredItem((request, ct) =>
        new ValueTask<MonitoredItemCreateDecision>(
            request.Request.ItemToMonitor.AttributeId == Attributes.Value
                ? MonitoredItemCreateDecision.Use(
                    factory => factory.CreatePushMonitoredItem())
                : MonitoredItemCreateDecision.UseDefault()));
```

`CreatePushMonitoredItem` retains the normal queue, filtering and lifecycle, but
node-change callbacks, re-enabling and compatible lifecycle attachment do not
read the Node on its behalf. The
source supplies initial and resumed values and must enforce the subscriber's
Read permissions before queueing them. Combining this factory with
`queueInitialValue: true` is a configuration error: creation is rolled back and
the allocated item and queue are disposed under either built-in item manager.

Migrated monitored items use `OnMonitoredItemAttached` and
`OnMonitoredItemDetached` during handoff, not the creation/deletion callbacks.
Register these hooks when maintaining source membership across compatible
`ReloadAsync` operations. They run before first/last-subscriber reconciliation
and also support typed-variable and virtual builders. Multiple handoff handlers
run in registration order. The legacy `ShadowReloadAsync` alias now uses the same
`Migrate` behavior and does not keep existing subscribers on the old manager.

The acquisition mode is retained in `MonitoredItemTypeMask.ExternalValueSource`
and the existing persisted `IStoredMonitoredItem.TypeMask`. Stores must preserve
all type bits. Test the `DataChange` or `Events` bit rather than comparing the
entire mask for equality. After restart, the node manager must register the
source lifecycle again; the persisted bit prevents restoration from silently
switching to Node reads. Source-managed items also stop accepting values when
disposed or detached, while preserving the Core missing-Node notification.

An initial read that rejects the attribute or data encoding removes the
unaccepted monitored item from registration, sampling, and any newly
acquired component-cache entry. Existing items on that node remain valid.
Recoverable bad data values do not prevent creating the monitored item.

`AsyncCustomNodeManager` acquires current values through
`NodeState.ReadAttributeAsync`, including initial creation, aggregate-filter
validation and current-value fallbacks, lifecycle compatibility checks,
reattachment/recovery, and re-enabling monitoring. Asynchronous value sources
therefore supply the first sample rather than the node's stored
placeholder (OPC UA Part 4 [5.13.1.3](https://reference.opcfoundation.org/Core/Part4/v105/docs/5.13.1.3)).
Provider awaits run outside the monitored-item registry semaphore; registration
and cleanup remain serialized, and the operation lifetime prevents disposal
from releasing owned resources before the read completes. Request cancellation
removes unaccepted registrations instead of publishing a cancelled read as a
successful initial sample. Override `ReadInitialValueAsync` for custom initial
acquisition.

Manager-level asynchronous batch hooks receive only successful items and
run after the monitored-item manager has applied its changes:

```csharp
builder
    .OnMonitoredItemsCreated(SubscribeRegisterSlicesAsync)
    .OnMonitoredItemsDeleted(UnsubscribeRegisterSlicesAsync);
```

The existing synchronous `OnCreateMonitoredItemsComplete` override remains
supported and runs before the new async create-complete hook.

#### Creating nodes under other managers' nodes (Objects folder)

Anything a NodeSet can declare, `Configure` can declare identically —
including references whose target is owned by **another** node manager,
such as the ns=0 `Objects` folder managed by the `ServerNodeManager`.
Write the inverse reference on your node; after every configure step
has returned and the authored nodes are registered, the activation runs
its reverse-reference pass and publishes the matching forward edge into
the `externalReferences` dictionary that the master node manager
distributes once every manager's address space is built (see
[Activation order](#activation-order)).

Two helpers make the common placement declarative, and a manager-level
`CreateInstance<TState>` creates root-level (parentless) instances,
materializing the subtree from the type model and minting NodeIds
through the manager's `INodeIdFactory`:

```csharp
partial void Configure(INodeManagerBuilder builder)
{
    // Instantiate a second boiler at runtime and place it under the
    // ns=0 Objects folder — no extra node source, no manual
    // externalReferences bookkeeping.
    builder.CreateInstance(
            new QualifiedName("Boiler #2", NamespaceIndexes[1]),
            p => new BoilerState(p))
        .Configure(n => n.UnderObjectsFolder());

    // Arbitrary parents work the same way:
    //   n.OrganizedBy(parentNodeId)
    // adds the inverse Organizes reference; the forward edge reaches
    // the owning manager automatically.
}
```

Inverse `HasNotifier` references to external notifiers get root-notifier
registration through the same pass. This covers **startup-time**
configuration only — for nodes created after startup use
`AddressSpace.AddReferenceAsync` (or `AddNodeAsync` with an
`AddNodeOptions.ParentId` owned by another manager), which publishes the
external end through the live owning manager.

#### Creating nodes from scratch — the `Add*` surface

`Configure` can also *create* nodes, not just wire callbacks on nodes a
NodeSet or ModelDesign already declared. `INodeManagerBuilder` carries a
small creation surface for filling a namespace when there is no model to
generate from:

| Member | Creates |
| --- | --- |
| `AddFolder(name, parentId)` | a `FolderState` (`Organizes`) |
| `AddObject(name, parentId, typeDefinitionId)` | a `BaseObjectState` |
| `AddVariable<TValue>(name, parentId)` | a `BaseDataVariableState` whose `DataType`/`ValueRank` come from `TValue` |
| `AddMethod(name, parentId)` | an executable `MethodState` |
| `Add<TState>(node, parentId)` | an already-constructed state of any `NodeState` subclass |
| `Add<TState>(factory, parentId)` | a state built by a factory that receives the resolved parent |
| `AddRoot<TState>(node)` | a root, with its existing references left alone |
| `TryGetNode(nodeId, out node)` | lookup across created-but-not-yet-registered nodes and predefined nodes |

Each `Add*` takes the browse name as a `string` — qualified with the
manager's default namespace — or as a `QualifiedName` carrying an
explicit nonzero namespace index. `parentId` defaults to the ns=0
`Objects` folder.

```csharp
partial void Configure(INodeManagerBuilder builder)
{
    INodeBuilder<FolderState> machines = builder.AddFolder("Machines");

    builder.AddVariable<double>("Pressure", machines.Node.NodeId)
        .OnRead(() => m_sensor.Pressure);

    builder.AddMethod("Reset", machines.Node.NodeId)
        .OnCall(ResetAsync);
}
```

A variable reads as `Bad_WaitingForInitialData` until it has a value: assign
`builder.AddVariable<int>("Speed").Node.Value`, write to it, or wire `OnRead`.

Three properties make this usable straight from `Configure`:

- **NodeIds are final before the builder comes back.** Every `Add*`
  runs the node — and its whole subtree — through the manager's
  `INodeIdFactory` before returning, so `OnRead`/`OnWrite`
  registrations, which key off `NodeState.NodeId`, stay valid once the
  node is registered. `machines.Node.NodeId` above is the id clients
  will browse. This includes a subtree materialised from a type model
  with `NodeState.Create(…, assignNodeIds: false)`, whose children still
  carry their declaration ids: those are rebased at `Add` time rather
  than at registration, so they too are final when the builder returns.
- **Creation is staged, not immediate.** Created nodes are held until
  the activation registers the builder's authored nodes, after every
  configure step (including the `Configure` partials) and before the
  node hooks and the reverse-reference pass. That ordering lets a node
  name a sibling created moments earlier and gets references to
  externally owned nodes (the `Objects` folder above) mirrored into
  `externalReferences` by the same reverse-reference pass described in
  [Creating nodes under other managers' nodes](#creating-nodes-under-other-managers-nodes-objects-folder).
- **Custom state types stay typed.** `Add<TState>` returns
  `INodeBuilder<TState>`, so a hand-written `NodeState` subclass keeps
  its type through the fluent chain. The factory overload exists for
  the case where a custom `INodeIdFactory` derives a child id from its
  parent: it resolves the parent first and hands it to the factory,
  substituting an identity-only proxy when the parent belongs to
  another node manager.

Creation is rejected outside that window. Calling an `Add*` after the
builder is sealed, or after the staged graph has been registered, throws
`BadInvalidState`. A NodeId in a namespace the manager does not own
throws `BadNodeIdInvalid`, and a parent in one of the manager's *own*
namespaces that was never created throws `BadNodeIdUnknown`.

A hand-written manager deriving from `FluentNodeManagerBase` gets the
whole pipeline without writing it: the base `DefineAddressSpace` adds a
configure step that awaits `ConfigureAsync(builder, ct)` with the
activation's builder (created for `DefaultBrowseNamespaceIndex`, the
manager's `NamespaceIndex` unless overridden); the activation then
registers the authored nodes, publishes references and seals the
builder. The manager only overrides `ConfigureAsync`:

```csharp
public sealed class MyNodeManager : FluentNodeManagerBase
{
    public MyNodeManager(INodeProviderContext server, ApplicationConfiguration configuration)
        : base(server, configuration, "urn:my:namespace")
    {
    }

    protected override ValueTask ConfigureAsync(
        INodeManagerBuilder builder,
        CancellationToken cancellationToken)
    {
        FolderState devices = builder.AddFolder("Devices").Node;
        builder.AddVariable<int>("Speed", devices.NodeId).Writable();
        return default;
    }
}
```

The order is fixed; managers no longer override `CreateAddressSpaceAsync`
to change it. A manager that loads predefined nodes or wires more steps
overrides `DefineAddressSpace`, calls the base first and adds node
sources with `AddNodes`, further fluent wiring with
`definition.ConfigureFluent(builder => ...)` (it receives the same
activation builder), work that needs the indexed address space with
`Configure`, and work that must follow the seal (starting timers,
polling devices) with `OnActivated`:

```csharp
protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
{
    base.DefineAddressSpace(definition);
    definition
        .AddNodes(context => new NodeStateCollection().AddDevices(context))
        .ConfigureFluent(builder => builder.Node(DeviceIds.Pump).OnNodeAdded(OnPumpAdded))
        .OnActivated((activation, ct) => StartPollingAsync(ct));
}
```

A builder that created nothing registers nothing.

### Typed model-traversal — the `Configure(I{Manager}NodeManagerBuilder)` partial

Alongside the string/NodeId/TypeId addressing surface above, the
generator emits a **second** `Configure` partial whose builder parameter
exposes one IntelliSense-aware accessor per predefined instance, child,
variable and method in the model. Every wiring site becomes a chain of
properties — typos are compile-time errors, not startup-time
`ServiceResultException`s.

```csharp
public partial class BoilerNodeManager
{
    // Untyped Configure remains available for nodes outside the model
    // (e.g. dynamic instances, foreign-namespace nodes, or just to keep
    // hand-written wiring side-by-side with typed wiring).
    partial void Configure(INodeManagerBuilder builder)
    {
        builder
            .Node("Boilers/Boiler #1/DrumX001/LIX001/Output")
            .OnRead(GenerateDrumLevel);
    }

    // Typed Configure: every accessor below is a generated property
    // resolved against the model. The compiler enforces both the path
    // shape AND the value type of every leaf.
    partial void Configure(IBoilerNodeManagerBuilder builder)
    {
        // Variable: typed Func<double> handler — the generator removed
        // the ref-Variant boilerplate.
        builder.Boilers.Boiler__1.LCX001.Measurement
            .OnRead(GenerateLevelMeasurement);

        // Variable, async: routes through BaseVariableState.ReadAttributeAsync
        // outside the lock so the lambda may freely await.
        builder.Boilers.Boiler__1.PipeX002.FTX002.Output
            .OnRead(GenerateOutputFlowAsync);

        // Method, async: typed OnCall(Func<CancellationToken,ValueTask>)
        // overload. Bind sync Action variants the same way.
        builder.Boilers.Boiler__1.Simulation.Halt
            .OnCall(HaltSimulationAsync);
    }
}
```

Both partials are optional and both run; wiring the same node from
both is illegal and throws at startup. Choose whichever shape best fits
each call site — typed for everything declared in the model, untyped
for everything else.

#### What the generator emits per model

For a model with `N` ObjectTypes and `M` predefined instances/children
the generator emits, into a single `{Manager}.FluentBuilders.g.cs`:

- `internal interface I{Manager}NodeManagerBuilder : INodeManagerBuilder`
  — one accessor per top-level predefined instance.
- `internal sealed class {Manager}NodeManagerTypedBuilder` — proxy that
  forwards `INodeManagerBuilder` members to the runtime builder while
  surfacing the typed accessors.
- One `internal sealed class` per instance node — whose properties map
  to typed `IVariableBuilder<TValue>`, child wrapper instances, and
  method wrappers.
- One `internal sealed class` per method — exposing typed
  `OnCall(...)` overloads bound to the method's declared arguments
  (the generator handles `Variant.TryGetValue` unpacking and
  `Variant.From<T>` boxing — see [Methods with arguments](#methods-with-arguments--typed-oncall-overloads)).
  A method with inputs but no output binds to `OnCall(Action<TIn…>)`;
  a method with neither inputs nor outputs keeps the argument-less
  `OnCall(Action)` / `OnCall(Func<CancellationToken, ValueTask>)`
  overloads.

All emitted types are `internal sealed` because `Configure` is a
private partial — the surface never escapes the assembly. Child
accessors resolve namespace indices lazily through
`ISystemContext.NamespaceUris.GetIndexOrAppend(...)` so the wrappers
work regardless of the namespace-table order at runtime. Object wrappers
use the generated concrete `*State` type when the model declares one,
and manager-level extensions such as `Simulation(...)` work through the
typed proxy just as they do through the untyped builder.

#### Methods with arguments — typed `OnCall` overloads

When a model method declares input or output arguments the generator
emits **typed `OnCall` overloads** that bind directly to the user
handler's parameters and return value. Inputs are unboxed via
`Variant.TryGetValue<T>(out T)`, the boxed result is written back
through `Variant.From<T>(value)`, and `BadInvalidArgument` /
`BadArgumentsMissing` is returned when the wire shape does not match
the declared signature — none of which the user has to spell out.

Two overloads are emitted per method, shaped by the declared arguments:

- **Inputs and outputs** →
  `OnCall(Func<TIn1, …, TResult> handler)` and
  `OnCall(Func<TIn1, …, CancellationToken, ValueTask<TResult>> handler)`.
  Both bind `MethodState.OnCall`; the async handler is awaited inside
  `AsyncCustomNodeManager.CallAsync`, so the lambda may freely `await`.
- **Inputs but no output** (a `void`-returning action) →
  `OnCall(Action<TIn1, …> handler)` and
  `OnCall(Func<TIn1, …, CancellationToken, ValueTask> handler)`. The inputs
  are still unpacked via `Variant.TryGetValue<T>`, so
  `builder.X.SetOutputVal.OnCall((float v) => …)` binds directly to the
  argument.
- **No inputs and no output** → the argument-less `OnCall(Action)` /
  `OnCall(Func<CancellationToken, ValueTask>)` overloads.

Methods with multiple output arguments are bound to a `ValueTuple`
return — slot `i` is written from `__r.Item{i+1}`.

The declared arguments are resolved from the method itself and, when the
method carries none of its own, from its method declaration / method type.
This means **instance methods imported from a NodeSet2** (whose
`InputArguments`/`OutputArguments` live on the referenced declaration) get
the same typed `OnCall` overloads as methods authored in a ModelDesign.

A typed `{Name}MethodState` class is generated only for a method type, such
as `AddMethodType` in the calculator sample's model. A ModelDesign method that
declares its arguments directly, without a method type, is a plain
`MethodState` node: its `InputArguments` and `OutputArguments` properties and
its typed `OnCall` overloads are generated in the same way.

```csharp
[NodeManager(NamespaceUri = "http://opcfoundation.org/UA/Calc/")]
public partial class CalcNodeManager
{
    partial void Configure(ICalcNodeManagerBuilder builder)
    {
        // Sync int+int → int. The generator unpacks each Variant
        // through Variant.TryGetValue<int> and boxes the result back
        // through Variant.From<int>.
        builder.Calculator.Add
            .OnCall((int a, int b) => a + b);

        // Async double+double → double. The CancellationToken is
        // forwarded by AsyncCustomNodeManager.CallAsync so the
        // handler may freely await and honour cancellation.
        builder.Calculator.Multiply
            .OnCall(async (double x, double y, CancellationToken ct) =>
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                return x * y;
            });

        // Sync string+string → string. Reference-typed inputs and
        // return values use the same Variant.TryGetValue / Variant.From
        // path; the handler can null-coalesce safely because a missing
        // input is reported as BadInvalidArgument before the lambda
        // ever runs.
        builder.Calculator.Concat
            .OnCall((string left, string right) =>
                (left ?? string.Empty) + (right ?? string.Empty));
    }
}
```

The end-to-end sample lives in
`samples/MinimalApi/MinimalCalcServer/` (model in `Model/Calc.xml`, wiring
in `CalcNodeManager.Configure.cs`). The companion AOT round-trip tests
in `tests/Opc.Ua.Aot.Tests/CalculatorNodeManagerAotTests.cs` exercise
each shape over a real `Session.CallAsync(...)`.

#### Complete Method results and diagnostic forwarding

When a Method handler must return operation diagnostics and ordered
input-argument results as well as output values, pass a
`MethodInvocationResult` to `call.Complete`:

```csharp
builder.Node<MethodState>(methodId)
    .OnCall(async (context, call) =>
    {
        MethodInvocationResult result = await device
            .InvokeAsync(call.ObjectId, call.InputArguments, context.CancellationToken)
            .ConfigureAwait(false);
        return call.Complete(result);
    });
```

The hook also works on the `IVirtualNodeBuilder` returned by `ResolveNodes`.
Its handler is applied to each materialized method without replacing an existing
handler. For direct configuration, assign the same delegate to
`MethodState.OnCall`. Fluent registration rejects a second `OnCall` on the same
method with `BadConfigurationError`.

`MethodState.CallAsync` validates executability, access, input count, and input
types before invoking the handler. The handler receives the actual receiver
`objectId`, supplied inputs, and the caller's cancellation token.

- `OperationResult` must be non-null. Its status and diagnostic text are retained.
- `OutputArguments` use declaration order. A Good or Uncertain operation result
  must include every declared output. Bad results do not expose outputs.
- `InputArgumentResults` may be omitted. When present, it must include one
  non-null `ServiceResult` for every supplied input, including Good positions.
  The stack does not fabricate input results omitted by the handler.
- The result snapshots both argument arrays during construction.

A null callback result, an incomplete input-result array, or an incorrect output
count for a Good or Uncertain result produces `BadUnexpectedError` without
copying partial outputs.

Store diagnostic strings in `ServiceResult`, not indexes from another response's
string table. When forwarding a decoded diagnostic, construct a `ServiceResult`
with the source response's string table; it resolves namespace URIs, symbolic
IDs, locale, and localized text before the server encodes them into its own
response table.

Nested diagnostic text is retained even when the inner status is Good.
Encoding respects `DiagnosticInfo.MaxInnerDepth`, counting the outer diagnostic
as one level.

For `BadInvalidArgument`, `AsyncCustomNodeManager`
retains every supplied input result, including useful diagnostics on Good
positions, and preserves the original operation diagnostics. It encodes input
diagnostics into the receiving response's string table only when requested.
Additional information also requires the receiving session's authorization.
The client cannot supply the internal permission flag: request admission clears
it before pre-session or session-less returns and before session validation can
fail. An admitted session grants it only after the SecurityAdmin or ConfigureAdmin
role check; pre-session and session-less requests do not inherit that privilege.
Final Call assembly retains requested operation text on Good results and
inner-status-only diagnostics even when no strings are added to the response
table. Ordinary callbacks retain their null-`ServiceResult` success convention;
a null complete `MethodInvocationResult` remains invalid.

These contracts complement the OPC UA Part 4 Call service's ordered argument
results and diagnostics; they do not add remote execution or change node
ownership.

### Event sources — typed `Publish<TEvent>` on notifier wrappers

Beyond reads, writes and method calls, the fluent API lets callers
register an `IAsyncEnumerable<TEvent>` against any notifier object so
events flow into the standard `NodeState.ReportEvent` path
automatically. The runtime owns the entire lifecycle: it starts the
iterator the first time a client subscribes to events on the notifier
(or any ancestor that walks via inverse `HasNotifier` /
`HasEventSource` references), cancels it when the last interested
monitored item disappears, and disposes it on manager teardown.

Generated managers derive from `Opc.Ua.Server.Fluent.FluentNodeManagerBase`
out of the box, so wiring is one call:

```csharp
partial void Configure(IBoilerNodeManagerBuilder builder)
{
    // The DrumX001 wrapper exposes Publish<TEvent> because the model
    // declares EventNotifier=SubscribeToEvents on the node. Lazy by
    // default — the iterator only runs while a client is monitoring.
    builder.Boilers.Boiler__1.DrumX001
        .Publish<BaseEventState>(GenerateDrumHeartbeatAsync);
}

private async IAsyncEnumerable<BaseEventState> GenerateDrumHeartbeatAsync(
    BaseObjectState notifier,
    ISystemContext context,
    [EnumeratorCancellation] CancellationToken cancellationToken)
{
    while (!cancellationToken.IsCancellationRequested)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { yield break; }

        var ev = new BaseEventState(parent: notifier);
        ev.Severity = PropertyState<ushort>.With<VariantBuilder>(
            ev, (ushort)EventSeverity.Medium);
        ev.Message = PropertyState<LocalizedText>.With<VariantBuilder>(
            ev, new LocalizedText("Drum heartbeat"));
        yield return ev;
    }
}
```

The runtime auto-populates `EventId`, `EventType`, `SourceNode`,
`SourceName` (browse name of the notifier), `Time`, `ReceiveTime`,
`Severity` (Medium when 0) and `Message` (empty `LocalizedText` when
unset) on the way out, so the iterator only sets the user-meaningful
fields.

#### Where the typed overload appears

The generator emits `Publish<TEvent>` on a wrapper **only** when the
underlying node qualifies as an event source:

- `ObjectDesign.SupportsEvents == true` (i.e. the model declares
  `EventNotifier=SubscribeToEvents`, `HasNotifier`, or
  `HasEventSource`), or
- The node has a forward `GeneratesEvent` / `AlwaysGeneratesEvent`
  reference.

`TEvent` is constrained to `BaseEventState` — pass any subtype that
fits the model's event hierarchy. For nodes outside the model, or
hand-written managers, the same `Publish<TNotifier, TEvent>` extension
is available directly on `INodeBuilder<TNotifier>` where
`TNotifier : BaseObjectState`.

#### Two registration shapes

```csharp
// Direct stream — registry uses the same instance for every activation.
builder.Boilers.Boiler__1.DrumX001
    .Publish<BaseEventState>(channel.Reader.ReadAllAsync(default));

// Factory — registry calls the factory each time a client subscribes,
// so the iterator can capture the live notifier / context / token.
builder.Boilers.Boiler__1.DrumX001
    .Publish<BaseEventState>(
        (notifier, context, ct) => GenerateAsync(notifier, context, ct));
```

#### Tuning lifecycle with `EventPublishOptions`

```csharp
builder.Boilers.Boiler__1.DrumX001
    .Publish<BaseEventState>(GenerateDrumHeartbeatAsync,
        new EventPublishOptions
        {
            // Keep iterator running even with no monitored items.
            AlwaysOn               = false,

            // Skip default population of EventId / EventType / Time /
            // ReceiveTime / SourceNode / SourceName / Severity / Message.
            SkipDefaultPopulation  = false,

            // Register the notifier as a server-wide root notifier so
            // clients can monitor events on the Server object itself.
            RegisterAsRootNotifier = true,

            // Bound how long the registry waits for the iterator to
            // honour cancellation on deactivation.
            CancellationTimeout    = TimeSpan.FromSeconds(5),

            // Optional fault-handler invoked when the iterator throws.
            OnError = (notifier, exception, context) => { /* log */ }
        });
```

#### Hand-written node managers

The `Server` Object (`i=2253`) is the aggregate event subscription point
(OPC UA Part 5 [8.3.2](https://reference.opcfoundation.org/Core/Part5/v105/docs/8.3.2)).
Use `await manager.RegisterRootNotifierAsync(node, ct)` to register a node
without a parent notifier as a Server event root. For a published manager, the
call publishes the Server object's `HasNotifier` reference and attempts to
attach existing Server-event monitored items. While a lifecycle candidate is
private, including after preparation returns, the reference is staged and
existing subscriptions are attached during reconciliation after publication.
Check the lifecycle result for reconciliation failures. Deleting the node
through its manager removes the registration, so there is no removal API. If
registration throws, delete the node to discard any partial registration.
Server-wide fan-out treats an individual root or manager's `BadNotSupported` as
non-participation, not as a failure of every other source. Root registration
does not silently set `EventNotifier.SubscribeToEvents`; declare the capability
on actual notifiers as required by Part 3
[7.18](https://reference.opcfoundation.org/Core/Part3/v105/docs/7.18).
A direct subscription to an unsupported root still fails with `BadNotSupported`.
Legacy `null` success results are normalized to `Good` before per-root or
per-manager status inspection.
Other startup errors fail the item and roll back attempted registrations.
Unsubscription continues across independent roots and managers while reporting
genuine cleanup errors; unsupported participants do not turn successful deletion
into an error.

An event stream that connects an asynchronous upstream producer can also
implement `IEventSourceReadiness`. The registry enumerates the stream while
awaiting `WaitUntilReadyAsync`; creation of a corresponding event monitored
item completes only after the producer can deliver notifications. Readiness
must not wait for the first event. Failures are returned to the subscribing
client, reported through `OnError`, and stop that activation. For reactivatable
producers, return a new readiness-aware stream from the `Publish` factory on
each activation.

Lifecycle attachment, recovery and compensating reattachment await the same
readiness contract without holding admission for unrelated monitored-item
services. Callback failure compensates only that operation's binding and
notifier count, preserving a newer binding. Cleanup remains available after
request cancellation, and compensation errors are reported with the original
failure. Compensation uses a fresh five-second deadline on the server's injected
clock, even when ordinary source readiness has an infinite timeout.

Readiness belongs to each activation: completion of the previous iterator's
drain does not make its replacement ready. A producer's readiness signal is
independent of iterator entry and the first event.

Failed factories, iterators, and readiness checks are reported to the caller
and `OnError`. While a source is still wanted, retries use an exponential delay
from one second up to thirty seconds rather than an immediate restart loop.
Only the current activation can request a retry; a late failure from a cancelled
activation cannot retire its replacement. A failed event subscription rolls back
its monitored-node registration and notifier count before returning the error.

Managers that don't use the source generator can opt in by deriving
from `Opc.Ua.Server.Fluent.FluentNodeManagerBase` and calling
`AttachToBuilder(builder)` from inside their address-space-build
callback. Once attached, all `Publish` extensions resolve against the
manager's registry exactly as for generated managers.

The end-to-end sample lives in
`samples/MinimalApi/MinimalBoilerServer/BoilerNodeManager.Configure.cs`
(wiring `GenerateDrumHeartbeatAsync` on the drum). The companion AOT
round-trip test in
`tests/Opc.Ua.Aot.Tests/PublishedEventsAotTests.cs` subscribes a
real client `MonitoredItem` with an `EventFilter` and asserts the
heartbeats arrive end-to-end under NativeAOT constraints (no JIT, no
reflection).

### Multi-namespace and manager-swap subclassing

Because the generated factory members are `virtual`, you can extend
without forking:

```csharp
public sealed class MyExtendedFactory : MyModel.MyModelNodeManagerFactory
{
    public override ArrayOf<string> NamespacesUris
    {
        get
        {
            var ns = base.NamespacesUris;
            ns.Add("urn:my:second:namespace");
            return ns;
        }
    }

    public override ValueTask<IAsyncNodeManager> CreateAsync(
        INodeProviderContext server,
        ApplicationConfiguration cfg,
        CancellationToken cancellationToken = default)
        => new(new MyExtendedNodeManager(server, cfg));
}
```

The `tests/Opc.Ua.Server.Tests/Fluent/GeneratedManagerHybridTests.cs`
suite verifies these subclassing scenarios.

### NativeAOT publishing

The project that hosts the generated manager only needs the standard AOT
settings:

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
  <InvariantGlobalization>true</InvariantGlobalization>
  <TargetFramework>net10.0</TargetFramework>
</PropertyGroup>
```

Use `Microsoft.Extensions.Logging.Console` for AOT-friendly logging
(Serilog providers vary in AOT compatibility). Validate with:

```cmd
dotnet publish -c Release -r win-x64
```

`samples/MinimalApi/MinimalBoilerServer` publishes as a Native AOT
self-contained executable. Check diagnostics and executable size for your target runtime.

### Runtime NodeSet alternative

When you want to host a NodeSet2 document without any source generation — for example a companion-spec XML received from a vendor, or a model that changes more frequently than you rebuild — use [AddRuntimeNodeSet](RuntimeNodeSets.md) instead. The runtime path loads a file or stream, imports nodes in topological dependency order, and exposes them through the same untyped `INodeManagerBuilder` surface as the `Configure` partial above. Use `AddRuntimeNodeSet` for startup registration or `INodeManagerLifecycle` to add, reload, and remove a model while the server runs. See [RuntimeNodeSets.md](RuntimeNodeSets.md) for a side-by-side comparison of the two paths.

### Building richer node managers — the fluent extension surface

The Configure callback wires read/write/method/event hooks against
already-loaded predefined nodes, but real-world servers also need to
materialise dynamic instances, attach engineering units to measurements,
build alarms, run simulation loops, populate identification properties,
and compose multiple companion-spec models into a single address space.
The extensions below cover those workflows. All are AOT/trim safe and
follow the same return-the-same-builder chaining contract as the core
`INodeBuilder` API.

#### Engineering units & EU range

`IVariableBuilder<TValue>.WithEngineeringUnits` and `.WithEURange`
attach the standard `EngineeringUnits` and `EURange` property children
on a `BaseAnalogState` variable. The extensions create the property
child on demand (matching the runtime's `AddEngineeringUnits` /
`AddEURange` helpers) and then set the Value attribute.

```csharp
builder.Variable<double>("Pumps/Pump_1/Operational/Measurements/FluidTemperature")
       .OnRead(SimulateTemperature)
       .WithEngineeringUnits(
           new EUInformation("K", "Kelvin",
               "http://www.opcfoundation.org/UA/units/un/cefact"))
       .WithEURange(min: 263.15, max: 393.15);

// Convenience: set both at once.
builder.Variable<double>("Pumps/Pump_1/Operational/Measurements/DifferentialPressure")
       .OnRead(SimulatePressure)
       .WithUnits(EUInformations.Pascal, min: 0, max: 400_000);
```

Fail-fast behaviour: calling these on a non-`BaseAnalogState` variable
throws `ServiceResultException` with
`StatusCodes.BadTypeMismatch` — analog-only properties don't apply to
plain `BaseDataVariableState` nodes.

#### Bulk property initialisation

`INodeBuilder.WithProperty` writes the Value attribute of a property
child, **creating the property first when it does not already exist**.
Typed overloads exist for every built-in OPC UA scalar (`string`,
`int`, `uint`, `double`, `bool`, `DateTimeUtc`, `NodeId`,
`LocalizedText`, `QualifiedName`, etc.) plus a generic `Variant` escape
hatch.

```csharp
builder.Node("Pumps/Pump_1/Identification")
       .WithProperty("Manufacturer", new LocalizedText("SimPump Corp"))
       .WithProperty("Model", new LocalizedText("PumpX-2000"))
       .WithProperty("SerialNumber", "SN-001")
       .WithProperty("DeviceClass", "Pump")
       .WithProperty("ProductInstanceUri",
           "urn:simdevice:SimPump:PumpX-2000:SN-001");
```

Pass the CLR type the model declares for the property — `LocalizedText`
for `Manufacturer` / `Model` / `ComponentName`, `ushort` for
`YearOfConstruction`, `byte` for `MonthOfConstruction`, and so on. The
typed overloads make the choice explicit at the call site.

Reference resolution is by browse-name only (case-sensitive,
namespace-agnostic), matching the AOT-safe constraint of the rest of
the fluent surface. When the child exists it is updated; when it exists
but isn't a variable the call throws `BadTypeMismatch`.

When the child is **missing**, `WithProperty` materialises a new
read-only `PropertyState` (data type inferred from the value) under the
current node and registers it with the owning node manager. This makes
the helper usable on freshly built nodes such as custom DI functional
groups — not just on properties that come from a loaded model:

```csharp
// "Diagnostics" is a custom functional group with no model-defined
// properties; WithProperty creates each one on the fly.
node.WithProperty("LastError", string.Empty)
    .WithProperty("ErrorCount", 0)
    .WithProperty("LastSelfTest", (DateTimeUtc)DateTime.UtcNow);
```

Auto-created properties are read-only by default. Grant write access
with the fluent `Writable()` helper — either standalone on a resolved
variable, or inline via the `WithProperty(name, value, configure)`
overload that positions a builder on the new property:

```csharp
node.WithProperty("LastError", Variant.From(string.Empty), p => p.Writable())
    .WithProperty("ErrorCount", 0);

// or, on an existing variable:
builder.Node("Pumps/Pump #1/Operational/SetPoint").Writable();
```

#### References & dynamic child objects

`INodeBuilder.Organizes`, `.HasComponent`, `.HasProperty` and the
generic `.AddReference(typeId, isInverse, target)` add forward /
inverse references on the current node. They're the foundation for
OPC UA Device Integration (DI)'s FunctionalGroup pattern — group
unrelated variables under a shared object via `Organizes`.

```csharp
// Wire existing measurement variables into a custom FunctionalGroup.
builder.Node("Pumps/Pump #1/Operational/MyGroup")
       .Organizes(temperatureNodeId)
       .Organizes(pressureNodeId)
       .HasProperty(metadataNodeId);
```

`INodeBuilder.OrganizedBy(parentId)` and `.UnderObjectsFolder()` add
the *inverse* `Organizes` reference, placing the current node below an
organizing parent. The parent may be owned by another node manager
(e.g. the ns=0 `Objects` folder) — the forward edge is published
automatically when `Configure` completes; see
[Creating nodes under other managers' nodes](#creating-nodes-under-other-managers-nodes-objects-folder).

`INodeBuilder.AddObject(browseName, typeDefinitionId)` synthesises a
new `BaseObjectState` child under the current node and returns a typed
builder for the new object. NodeIds follow the
owning NodeManager's assignment policy. See [NodeId assignment](NodeIdAssignment.md) for the available
modes and custom-factory behavior. The helper registers the created node with the owning
`AsyncCustomNodeManager`, so the object is immediately browseable and
addressable by NodeId.

```csharp
// Create a custom FunctionalGroup, then attach measurements.
builder.Node("Pumps/Pump #1")
       .AddObject(new QualifiedName("CustomMetrics", pumpsNs))
       .Organizes(t1).Organizes(t2);
```

Newly created objects are reachable through navigation from the parent
and through direct NodeId lookup immediately. Callers do not need to
index nodes created by `AddObject` themselves.

#### Creating instances of model types

`INodeBuilder.CreateInstance<TState>(name, factory)` materialises a
new `BaseInstanceState` subtype using a user-supplied factory delegate
— typically a generated `Create<TypeName>` method from the source
generator output. The returned `IInstanceBuilder<TState>` exposes
`.Configure(builder => …)` for inline child wiring, `.AsNode()` for a
typed `INodeBuilder<TState>` view, and `.Done()` to return to the
parent builder.

```csharp
builder.Node("Pumps")
       .CreateInstance(
           new QualifiedName("Pump #2", pumpsNs),
           pumpTypeId,
           parent => context.CreatePumpType(parent))
       .Configure(p2 =>
           p2.AsNode()
             .WithProperty("Manufacturer", "Vendor B")
             .WithProperty("SerialNumber", "SN-002"));
```

The factory pattern keeps the API reflection-free and AOT safe — the
generator already emits the per-type `Create<Type>` extension methods
that the factory delegate calls into.

Like `AddObject`, `CreateInstance<TState>` registers the materialised
subtree with the owning node manager. The same registration behaviour
is used by the fluent state-machine creators, so generated instances
created from a builder can be browsed, read, and monitored without a
separate `AddressSpace.AddNodeAsync` call.

For **root-level** instances (no parent node in this manager),
`INodeManagerBuilder.CreateInstance<TState>(name, factory)` accepts a
plain constructor-style factory (`p => new BoilerState(p)`, invoked
with a `null` parent), fully materialises the instance from its type
model, and mints per-instance NodeIds for the whole subtree through
the manager's `INodeIdFactory`. Combine with `.UnderObjectsFolder()`
(or `.OrganizedBy(parentId)`) to place the instance below a node owned
by another manager:

```csharp
builder.CreateInstance(
        new QualifiedName("Boiler #2", NamespaceIndexes[1]),
        p => new BoilerState(p))
    .Configure(n => n.UnderObjectsFolder());
```

#### Alarm setup (MVP)

`INodeBuilder.CreateLimitAlarm`, `.CreateExclusiveLimitAlarm` and
`.CreateOffNormalAlarm` attach a fresh alarm condition under the
current node and return an `IAlarmBuilder<TState>` for further
configuration. The helpers register the condition, add the
`HasCondition` reference, initialise `SourceNode`, `SourceName`, and
`ConditionName` from the source object, and promote the source object and its
ancestors with `EventNotifiers.SubscribeToEvents`. The source is also
registered as a root notifier so clients subscribing to the `Server`
object receive condition events. `.MonitorVariable(variable)` sets the
alarm's `SourceNode`, `SourceName` and `InputNode` to the variable and makes
it the condition source: the variable gets a `HasCondition` reference to the
alarm and the object gets a `HasEventSource` reference to the variable:

```csharp
builder.Node("Pumps/Pump #1/Events")
       .CreateLimitAlarm(new QualifiedName("OverTempAlarm", pumpsNs))
       .WithLimits(highHigh: 380, high: 370, low: 273, lowLow: 263)
       .MonitorVariable(temperatureNode)
       .OnAcknowledge((ctx, condition, eventId, comment) => ServiceResult.Good)
       .OnConfirm((ctx, condition, eventId, comment) => ServiceResult.Good);
```

For full state access (severity tables, retain flag, branches), use
the `.ConfigureAlarm(Action<TState>)` escape hatch:

```csharp
builder.Node("Events")
       .CreateLimitAlarm(new QualifiedName("Custom", ns))
       .WithLimits(high: 100)
       .ConfigureAlarm(alarm =>
       {
           alarm.Retain!.Value = true;
           // any state-class mutation goes here
       });
```

For any other condition type, such as an alarm type of a companion
specification or a server-specific subtype, `.CreateAlarm<TState>` takes a
factory for the uninitialized state. The alarm is attached, enabled and
released on teardown exactly like the alarms of the dedicated helpers:

```csharp
builder.Node("Pumps/Pump #1/Events")
       .CreateAlarm(
           new QualifiedName("ValveDiscrepancy", pumpsNs),
           parent => new DiscrepancyAlarmState(parent))
       .OnAcknowledge((ctx, condition, eventId, comment) => ServiceResult.Good);
```

#### Boolean supervision → alarm activation (NAMUR pattern)

`IVariableBuilder<bool>.OnRisingEdge` / `.OnFallingEdge` register
callbacks that fire when the variable's value transitions. The
`.ActivatesAlarm(alarmBuilder)` extension wires the bool variable to
an `AlarmConditionState`'s ActiveState so it flips in lockstep with
the supervision flag, updates `Retain`, adjusts severity, and reports a
condition event — exactly the OPC UA DI / NAMUR NE 107 pattern.

```csharp
IAlarmBuilder<NonExclusiveLimitAlarmState> cavitationAlarm =
    builder.Node("Events").CreateLimitAlarm(name)
        .ConfigureAlarm(a => a.Severity!.Value = (ushort)EventSeverity.Medium);

builder.Variable<bool>("Pump #1/Events/Supervision/ProcessFluid/Cavitation")
       .ActivatesAlarm(cavitationAlarm);
```

Detection is value-change based: transitions only fire when something
else (an `OnWrite` handler, a simulation tick, a client write) actually
mutates the variable.

#### Simulation timers

`INodeManagerBuilder.Simulation(interval).OnTick(...)` registers a
periodic background loop owned by the `FluentNodeManagerBase`. Each
tick fires on a `PeriodicTimer` and is cancelled when the manager is
disposed; exceptions inside handlers are logged and do not kill the
loop.

```csharp
partial void Configure(INodeManagerBuilder builder)
{
    builder.Simulation(TimeSpan.FromMilliseconds(250))
        .OnTick((ctx, elapsed) =>
        {
            m_temperature = 313.15 + 5 * Math.Sin(m_t * 0.01);
            m_pressure = 200000 + 50000 * Math.Sin(m_t * 0.03);
            m_t++;
        });
}
```

Async tick handlers receive a `CancellationToken` honouring manager
disposal — use it for any awaitable work inside the loop. Multiple
`.OnTick` calls on the same `Simulation()` builder all fire on every
tick.

The simulation registry **requires** the manager to derive from
`FluentNodeManagerBase` (the source generator-emitted manager already
does); calling `.Simulation()` on any other manager throws
`StatusCodes.BadConfigurationError`.

#### Pushing runtime value changes to subscribers

`OnRead` getters are invoked on the **Attribute (Read) service**, but a
value that only lives behind a getter — or in a backing field mutated by
an `OnCall` handler — will **not** reach subscribed MonitoredItems on its
own. In previous implementations the fix was to mutate `Node.Value` and call
`Node.ClearChangeMasks(...)`, but that node handle is deliberately unavailable
through the fluent surface once `Configure` returns (the builder is sealed).

Two fluent mechanisms close that gap.

**1. `Bind(out IValueUpdater<TValue>)` — explicit push.** Capture a runtime
handle during `Configure` and store it on the manager; the handle survives
sealing. `SetValue` assigns the value, timestamp and status and flushes the
change mask in one serialized call, so both reads *and* subscriptions see
the update:

```csharp
private IValueUpdater<float> m_ao01 = null!;

partial void Configure(IMyNodeManagerBuilder builder)
{
    builder.MyEquipment03.AO01.Builder.AsVariable<float>()
           .Bind(out m_ao01);

    builder.MyEquipment03.SetOutputVal
           .OnCall((float value) => m_ao01.SetValue(value));
}
```

`IValueUpdater<TValue>` also exposes `SetValue(value, statusCode)`,
`SetValue(value, statusCode, sourceTimestamp)`, and `NotifyChange()` (flush
a notification after an in-place mutation without changing the value).

**2. `PollEvery(interval, getter)` — opt-in auto-sampling.** Register a
periodic loop that reads the getter and pushes a change only when the value
actually differs, so subscriptions update automatically with no
change-notification code. An initial sample is applied immediately:

```csharp
builder.MyEquipment03.AO01
       .PollEvery(TimeSpan.FromMilliseconds(250), () => m_ao01Value);
```

Like `Simulation`, `PollEvery` reuses the manager-owned loop
infrastructure and therefore **requires** the manager to derive from
`FluentNodeManagerBase`; calling it on any other manager throws
`StatusCodes.BadConfigurationError`.

#### Subscription-gated sources

Use `PollWhileMonitored` when sampling an external source should consume
resources only while a client is interested. A disabled monitored item
does not keep the source active; `Sampling` and `Reporting` items do:

```csharp
builder.Variable<double>("Dynamic/Temperature")
    .OnFirstSubscriber((context, node, ct) =>
        m_device.StartMonitoringAsync(node.NodeId, ct))
    .OnLastSubscriber((context, node, ct) =>
        m_device.StopMonitoringAsync(node.NodeId, ct))
    .PollWhileMonitored(
        TimeSpan.FromMilliseconds(100),
        (context, ct) => m_device.ReadTemperatureAsync(ct));
```

The zero-to-one transition invokes `OnFirstSubscriber`, samples
immediately, and starts the worker. The one-to-zero transition cancels
the worker and invokes `OnLastSubscriber`. While active, the effective
period is the fastest revised sampling interval among active items,
bounded by the minimum period passed to `PollWhileMonitored`. Create,
modify, mode-change, and delete operations reconcile that period without
overlapping samples. The worker uses the server `TimeProvider`, pushes
only changed values through `IValueUpdater<TValue>`, and is cancelled when
the manager is disposed.

The same `OnFirstSubscriber`, `OnLastSubscriber`, and
`PollWhileMonitored` extensions are available on an
`IVirtualNodeBuilder`; the current materialized node is retained only for
the monitored-item lifetime.

The lifecycle overloads accepting an attribute id restrict the count to that
attribute. For a value-only source, use the same filter on both callbacks:

```csharp
builder.Variable<double>("Dynamic/Temperature")
    .OnFirstSubscriber(Attributes.Value, (context, node, ct) =>
        m_device.StartMonitoringAsync(node.NodeId, ct))
    .OnLastSubscriber(Attributes.Value, (context, node, ct) =>
        m_device.StopMonitoringAsync(node.NodeId, ct));
```

A DisplayName subscriber then neither starts that source nor keeps it alive
after the last Value subscriber leaves. The filter also applies to virtual
instances. Unknown attribute ids or different filters on the first and last
callbacks are configuration errors. The original overloads continue to count
all data-change attributes.

#### Multi-model composition

The only supported mode for combining models is **source-generated
library references**. Each companion spec is built once into its
own model library (a `src/Opc.Ua.{Spec}/` project that
consumes the ModelDesign XML and emits an `AddOpcUa{Spec}`
extension method); the consumer adds project references and calls
the generated extensions directly in dependency order from one node source:

```csharp
protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
{
    base.DefineAddressSpace(definition);
    definition.AddNodes(context =>
    {
        var nodes = new NodeStateCollection();
        nodes.AddOpcUaDi(context);
        nodes.AddOpcUaMachinery(context);
        nodes.AddOpcUaPumps(context);
        return nodes;
    });
}
```

Source-generated models are AOT-friendly, deterministic, and
produce typed `*State` / `*Client` proxies. **Every application-
owned model must ship as source-generated content** — companion
specs ship as project references; locally-owned NodeSet2 XMLs are
wired through `<AdditionalFiles>` so the source generator emits
the same typed surface inside the consuming assembly. Each
`AddOpcUa{Spec}(context)` extension is idempotent and re-entrant,
so direct chaining in dependency order is the recommended pattern.

#### Mixing ModelDesign and NodeSet2 in one project

A `ModelDesign` XML and a `NodeSet2` XML can be combined in the same
project, and a node in one may reference a type defined in the other.
A common split is to author the reusable **object types** as a
NodeSet2 (e.g. exported from a modelling tool such as SiOME) and the
concrete **instances** as a ModelDesign whose `TypeDefinition`
points at those NodeSet2 types:

```xml
<!-- Instances.ModelDesign.xml -->
<opc:ModelDesign
  xmlns:opc="http://opcfoundation.org/UA/ModelDesign.xsd"
  xmlns:et="http://example.org/EquipmentTypes"
  xmlns="http://example.org/EquipmentInstances"
  TargetNamespace="http://example.org/EquipmentInstances">
  <opc:Namespaces>
    <opc:Namespace Name="EquipmentInstances"
      >http://example.org/EquipmentInstances</opc:Namespace>
    <!-- Bind the same URI to the "et" XML prefix used below. -->
    <opc:Namespace Name="EquipmentTypes" XmlPrefix="et"
      >http://example.org/EquipmentTypes</opc:Namespace>
  </opc:Namespaces>
  <!-- "et:" resolves to the NodeSet2 namespace declared via xmlns:et. -->
  <opc:Object SymbolicName="Equipment01" TypeDefinition="et:SimpleEquipmentType" />
</opc:ModelDesign>
```

```xml
<Project>
  <ItemGroup>
    <AdditionalFiles Include="Model\EquipmentTypes.NodeSet2.xml">
      <ModelSourceGeneratorModelUri>http://example.org/EquipmentTypes</ModelSourceGeneratorModelUri>
    </AdditionalFiles>
    <!-- A ModelDesign declares its own model URI (TargetNamespace). -->
    <AdditionalFiles Include="Model\Instances.ModelDesign.xml" />
  </ItemGroup>
</Project>
```

The generator resolves the cross-model reference automatically — every
input is supplied to the others as a resolution dependency (both
`ModelDesign → NodeSet2` and `ModelDesign → ModelDesign`).

> **Binding a `[NodeManager]` in a mixed project.** A `[NodeManager]`
> may target the namespace of *either* input — the NodeSet2 type model
> or the ModelDesign instance model — by setting its `NamespaceUri` to
> that model's URI. Binding is resolved across both the NodeSet2 and the
> ModelDesign generation passes, so a manager bound to the NodeSet2 types
> is **not** reported as unmatched (`MODELGEN010`) just because the
> project also contains a ModelDesign — and vice-versa. The generated
> node-manager class name and namespace come from the annotated partial
> class itself, **not** from `ModelSourceGeneratorPrefix`/`Name` (those
> control the generated `*State`/type class names — see the note below).

> **C# namespace of a NodeSet2 model.** The generated C# namespace for
> a NodeSet2 input is derived from its `ModelUri` unless you set
> `ModelSourceGeneratorPrefix` (C# namespace / prefix) and
> `ModelSourceGeneratorName` (the `Namespaces` class identifier) on that
> `AdditionalFiles` entry. A `Prefix`/`Name` declared *inside* a
> referencing ModelDesign's `<opc:Namespaces>` does **not** rename the
> NodeSet2's generated types — set the per-file MSBuild metadata on the
> NodeSet2 entry to control it.

NodeSet2 `ParentNodeId` identifies a node's ownership relationship, not every
hierarchical reference to it. The generator preserves additional hierarchical
links, such as `HasComponent`, `HasOrderedComponent`, or `HasAddIn` to a node
owned by another parent, without moving that node. Only the exact reference
represented by the parent/child relationship is implicit. Address-space
registration completes reverse references, and generation deduplicates links
by their resolved reference type, direction, and target NodeId. Rebuild the
consuming project to regenerate its address-space code.

#### Importing a NodeSet2 overlay at runtime — `builder.Import`

The models above are compiled into the assembly. A NodeSet2 document
that is only known at runtime — an overlay shipped by an integrator, a
document downloaded from a device — can be imported into the *same*
manager from inside `Configure`:

```csharp
partial void Configure(INodeManagerBuilder builder)
{
    using var stream = File.OpenRead("overlay.NodeSet2.xml");
    builder.Import(UANodeSet.Read(stream));

    // Imported nodes resolve immediately, so they can be wired in the
    // same pass.
    builder.Node(new NodeId(3300u, NamespaceIndex))
           .As<BaseDataVariableState>()
           .OnSimpleRead(ReadOverlayValue);
}
```

What the import guarantees:

- **One batch per `Configure` pass.** Every document imported during
  one pass is linked exactly once, after the pass returns. A node may
  therefore declare a `ParentNodeId` that lives in another document of
  the same batch, or a node the manager already owns — which is how an
  overlay extends the generated model.
- **Typed states without reflection.** The generated node manager
  implements `INodeSetImportFactoryProvider`. Its factories are matched
  by TypeDefinition (Object, Variable), by MethodDeclaration (Method)
  and by NodeId (declarations), so an imported node of a generated type
  materialises as its generated `*State` subclass. Each factory calls a
  concrete constructor — nothing is looked up at runtime, which keeps
  the path NativeAOT-safe. Pass an
  `INodeSetImportFactoryProvider` to `Import` to supply factories from
  somewhere else, or implement
  `partial void AddNodeSetImportFactories(List<INodeSetImportFactory>)`
  on the manager to add the factories of a dependency model.
- **Empty typed states.** A factory returns a state without children:
  the document, not the model, decides which children the imported node
  has.
- **Placeholder replacement.** When an imported child lands in a slot
  that the generated parent declares (same BrowseName), it replaces the
  generated placeholder, and the displaced node and every descendant it
  does not carry over are removed from the address space. References to
  the displaced node are retargeted at the replacement. Wiring a node in
  `Configure` *before* an import displaces it is rejected with
  `BadInvalidState` rather than silently dropping the wiring — import
  first, then wire.

The three contracts (`INodeSetImportFactoryProvider`,
`INodeSetImportFactory`, `NodeSetImportDiscriminator`) live in
`Opc.Ua.Server.Nodes`. For a manager built entirely from NodeSet2
documents with no compiled model at all, see
[Runtime NodeSets](RuntimeNodeSets.md).

#### NodeSet2 access-level bitmasks

NodeSet2 imports preserve the verbatim `AccessLevel` bitmask. This
matters for values such as `AccessLevel="5"` (`CurrentRead |
HistoryRead`): the legacy ModelDesign enum can describe the individual
named values but is not a `[Flags]` enum. The importer stores the raw
mask on `VariableDesign.RawAccessLevel`, and code generation emits the
corresponding `Opc.Ua.AccessLevels` constants instead of collapsing the
value to `Read`. `UserAccessLevel` intentionally mirrors
`AccessLevel`, matching the runtime NodeSet2 importer.

### Materialising instances at runtime — NodeId assignment

Every model gets three families of instance helpers. They differ only in
**who owns the NodeIds** of the nodes they produce:

| Helper | Produces | NodeIds |
| --- | --- | --- |
| `context.CreateInstanceOf<Type>(parent, browseName)` | A full typed subtree | Rebased onto per-instance NodeIds minted by `ISystemContext.NodeIdFactory` whenever a `browseName` is supplied |
| `owner.Add<Child>(context, nodeId = default)` | One optional child (+ its declared subtree) | Per-instance NodeIds, or the explicit `nodeId` you pass |
| `owner.CreateOrReplace<Child>(context, replacement)` | One child slot — also the plumbing behind `NodeState.CreateChild` / `ReplaceChild` | Per-instance NodeIds for a child that carries no NodeId yet or still carries the type-level one |

```csharp
// Two instances of the same type never collide: the factory rebases the
// mandatory children, and every subsequent child materialisation mints
// its own NodeId from the parent chain.
PumpState pump = SystemContext.CreateInstanceOfPumpType(deviceSet, pumpBrowseName);
deviceSet.AddChild(pump);

pump.AddOperational(SystemContext);                     // optional child
pump.CreateChild(SystemContext, someBrowseName);        // CreateOrReplace<Child>

await AddressSpace.AddNodeAsync(pump, cancellationToken);
```

The generated factory intentionally returns a graph whose create lifecycle
has not completed. Node manager registration completes
`OnBeforeCreate`/`OnAfterCreate` and clears change masks before the graph is
indexed. Asynchronous registration (`AddressSpace.AddNodeAsync` with the
default `NodeIdAssignment.Preserve`) repairs typed instance
subtrees which still carry null, foreign-namespace, or
type-declaration-colliding NodeIds first, so lifecycle callbacks see the
identifiers which enter the address space. NodeIds explicitly assigned in a
namespace owned by the manager are preserved. Synchronous registration
(`AddressSpace.AddNode`) keeps the caller's identifiers; fluent helpers which
materialise typed subtrees, such as the state-machine creators, assign their
instance child NodeIds before registration. Instance hooks then receive a
created node.
`NodeState.IsCreated` reports whether an individual node has completed that
lifecycle.

Most callers should configure the graph and then register it as shown above.
If code must read state established by `OnAfterCreate`, or write state or
handlers which an `OnAfterCreate` override would replace, call
`CreateAsPredefinedNode` after assembling the subtree and before that
ordering-sensitive code. The call is idempotent per node and still completes
children added since an earlier call. It does not re-run `OnAfterCreate` on
ancestors which were already created; assemble parent-wired children before
the parent's first completion, or wire those late children explicitly.

Explicit references to `MandatoryPlaceholder` or `OptionalPlaceholder`
declarations remain on generated type templates, not runtime instances.
Instance factories omit these references whether the model resolves their
targets by identifier or by a hierarchy path, including direct children of
object and variable types. Ordinary references are preserved in both contexts.

Notes:

* An explicit `browseName` marks a *dynamically materialised
  instance*. `CreateInstanceOf<Type>()` without one (as used by the
  generated `NodeStateActivator`s and when replacing a well-known
  singleton) keeps the declaration NodeIds.
* A NodeId **you** assigned is never overwritten — pass a fully
  configured child as the `replacement`, or use `Add<Child>(context,
  nodeId)`, to keep control.
* The generated type factories opt out through
  `assignInstanceNodeIds: false`: they build declaration subtrees whose
  NodeIds `CreateInstanceOf<Type>` rebases in a single pass afterwards.
  The same parameter is available to you if you need that behaviour.
* `CreateInstanceOf<Type>` assigns identity but does not call
  `CreateAsPredefinedNode`. Activation and every `AddressSpace` add
  (`AddNodeAsync`, `AddNode`, `CreateInstanceAsync`) complete the lifecycle
  automatically.
* Assignment only happens when the context carries an
  `ISystemContext.NodeIdFactory`. `AsyncCustomNodeManager` supplies one
  that allocates null IDs in the manager's default namespace. Registration
  selectively retries descendants when an asynchronously registered,
  manager-owned instance subtree still carries foreign declaration IDs, while
  preserving explicitly assigned IDs in an owned namespace and well-known
  namespace-zero roots. Synchronous creators must assign typed child IDs before
  registration. Override `New` only when the address space needs a different
  stable naming strategy, such as deriving IDs from the parent chain.
* **A node copy never assigns.** `NodeState.Create(context, source)`
  initialises each child from its source right after creating it, which
  overwrites any NodeId minted along the way — so minting one would only
  consume identifiers, and leak them for factories that track outstanding
  allocations. The copy therefore calls
  `CreateChild(context, browseName, assignInstanceNodeIds: false)`.

#### Custom node types and assignment control

`NodeState.FindChild` and `NodeState.CreateChild` carry
`assignInstanceNodeIds` as their last parameter. It defaults to `true`, so
callers that state no intent keep materialising children with per-instance
NodeIds. A type that declares children overrides `FindChild`, resolves the
ones it declares, and passes the request on — both to its
`CreateOrReplace<Child>` helpers and to the base:

```csharp
protected override BaseInstanceState? FindChild(
    ISystemContext context,
    QualifiedName browseName,
    bool createOrReplace,
    BaseInstanceState? replacement,
    bool assignInstanceNodeIds = true)
{
    if (browseName.Name == BrowseNames.EnumStrings)
    {
        return !createOrReplace
            ? EnumStrings
            : CreateOrReplaceEnumStrings(context, replacement, assignInstanceNodeIds);
    }

    return base.FindChild(
        context, browseName, createOrReplace, replacement, assignInstanceNodeIds);
}
```

Source generated types emit exactly this shape. Because the request is an
argument, every type — generated or hand-written — sees the real
`ISystemContext` during a copy; nothing wraps the context to hide the
`NodeIdFactory`.

`NodeState.FindChild` takes the request as an argument and `CreateChild` takes
the state NodeId; migrating an override written against 1.5.378 is covered by the
[migration guide](migrate/2.0.x/node-states.md#nodestate-findchild-and-createchild-state-nodeid-assignment).

### Current limitations

- **Browse-path wildcards** (`*`, `**`) are not supported. Wire each
  path explicitly or resolve by NodeId / TypeDefinitionId.
- **Historical access advertisement.** Servers reconcile
  `Historizing` and `HistoryRead` / `HistoryWrite` access-level bits at
  startup. Variables that do not resolve to an `IHistorianProvider`
  have those bits masked before the server accepts clients; variables
  wired with `Historize()` or another historian keep their history
  surface. See [Server address-space metadata](#server-address-space-metadata)
  and [Historical Access](HistoricalAccess.md).
- **Reserved child names.** A component/property whose BrowseName
  matches a built-in `NodeState` attribute member (for example
  `Description` or `DisplayName`) shadows that member on the generated
  `*State` class and produces code that does not compile. Rename such
  children (the OPC UA `Description`/`DisplayName` *attributes* are
  always available without a dedicated child).

### Sample

- `samples/MinimalApi/MinimalBoilerServer/` — a fully self-contained,
  NativeAOT single-file Boiler server. Read it top-to-bottom in
  under 200 lines.
- `samples/MinimalApi/MinimalCalcServer/` — a calculator server that
  exercises the typed
  [methods-with-arguments OnCall overloads](#methods-with-arguments--typed-oncall-overloads)
  end-to-end (sync `int+int → int`, async `double+double → double`,
  sync `string+string → string`).
- `samples/Di/PumpDeviceIntegrationServer/` — the full OPC 40223
  Pumps companion server. Exercises every fluent extension above
  (engineering units, identification properties, FunctionalGroup
  wiring, instance creation, limit alarm with NAMUR-style boolean
  supervision, periodic simulation tick, and multi-model loader for
  DI + Machinery + Pumps), and additionally attaches the OPC
  10000-100 software-update facet to a second declarative pump
  device.
