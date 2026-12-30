<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Tiered node providers, ProviderContext and the external-reference protocol (2.1)

Option 3 of the node manager redesign (issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735)),
stacked on route-once dispatch (#5275), the single ns0 owner with typed server
services (#5262), value sources (#5278), push-first monitoring and batched value
I/O (Option 5, [NodeManagerValueIoMonitoring.md](NodeManagerValueIoMonitoring.md))
and the declarative build (Option 6,
[NodeManagerDeclarativeBuild.md](NodeManagerDeclarativeBuild.md)).

Options 5 (#5291) and 6 (#5292) are merged, #5292 with the external-reference part
(#5389), and so is the provider context (#5415). This change adds the tiers. The
remaining old-shape services (section 4) and the removal of unused `virtual`
members follow in their own changes.

## Problem

After options 4-6 a node manager still has three problems that none of them
addressed:

1. **One shape for every backend.** A manager that exposes three variables, a
   NodeSet-driven companion model and an aggregating proxy all derive from the
   same 13k-line `AsyncCustomNodeManager` with ~95 virtual members. A proxy or
   database backend that does not keep `NodeState` objects has no supported
   entry point other than overriding the in-memory implementation's internals
   (`GetManagerHandleAsync`, `ValidateNodeAsync`, `ReadAsync`, ...).
2. **The whole server is the dependency.** Every manager receives
   `IServerInternal` (27 members, among them the session, subscription,
   request and resource managers) and keeps it in a protected `Server`
   property. A census of the managers outside `Opc.Ua.Server` shows that they
   use the namespace and server URI tables, the type tree, the encodeable
   factory and message context, telemetry, event reporting, a handful of typed
   server services, and the master node manager for cross-manager references
   and lookups - nothing else.
3. **Cross-manager references are an untyped shared bag.** Activation receives
   an `IDictionary<NodeId, IList<IReference>>`; every manager writes into it
   and later reads everybody's entries back in `AddReferencesAsync`. Nothing
   records who published an edge, so retiring a manager cannot tell its edges
   from a peer's, entries for nodes no manager owns are silently kept forever,
   and runtime changes go through a different path
   (`IMasterNodeManager.AddReferencesAsync` / `RemoveReferencesAsync`).

In addition, five services still use the pre-#5275 shapes: Browse and
TranslateBrowsePath (per node, mutable `IList` outputs, continuation point
passed in and out), ConditionRefresh (broadcast with the whole item list),
event subscription setup (`SubscribeToEventsAsync` / `SubscribeToAllEventsAsync`
per item) and `RestoreMonitoredItemsAsync` (index-aligned parallel lists).

## Target shape

```text
                 host (MasterNodeManager + NodeManagerServiceDispatcher)
                 routes once, checks permissions, pages, aggregates
                                    |
                     INodeProviderContext (per provider generation)
                                    |
              +---------------------+---------------------+
              |                                           |
        InMemory tier                                Raw tier
        fluent node managers on                      INodeProvider
        AsyncCustomNodeManager                       (routed operation slices,
        (NodeState address space,                    no NodeState; the host
        definition + fluent builder;                 adapter supplies the
        from a delegate, a generated                 IAsyncNodeManager shape)
        class or a subclass)
```

Both tiers end up as an `IAsyncNodeManager` in the routing table, so the
dispatcher, lifecycle (reload, shadow generations) and permission stage do not
care which tier a namespace is served by.

### 1. Provider context

```csharp
public interface INodeProviderContext
{
    NamespaceTable NamespaceUris { get; }
    StringTable ServerUris { get; }
    TypeTable TypeTree { get; }
    IEncodeableFactory Factory { get; }
    IServiceMessageContext MessageContext { get; }
    ITelemetryContext Telemetry { get; }
    TimeProvider TimeProvider { get; }
    ApplicationConfiguration Configuration { get; }
    ServerSystemContext DefaultSystemContext { get; }

    INodeProviderEvents Events { get; }          // ReportEvent(Async), ReportAuditEvent, auditing flag
    IAddressSpaceDirectory AddressSpace { get; } // other providers: resolve, find, internal reads/browse,
                                                 // the external-reference protocol (below)
    IServerServices Services { get; }            // typed services of #5262 plus role/identity/session lookups
}
```

- Created by the host once per provider generation (the lifecycle's staging
  server for a reload candidate, the serving server otherwise):
  `NodeProviderContext.Create(IServerInternal server, ApplicationConfiguration configuration)`.
  That factory is host-facing (startup, lifecycle and tests); a provider can
  never get from the context back to `IServerInternal`.
- `IAsyncNodeManagerFactory.CreateAsync(INodeProviderContext context, ct)`
  replaces `CreateAsync(IServerInternal server, ApplicationConfiguration configuration, ct)`.
- `AsyncCustomNodeManager` constructors take `INodeProviderContext` instead of
  `IServerInternal`; the protected `Server` property is replaced by
  `protected INodeProviderContext Context`. The in-memory implementation
  reaches the server internals it needs (subscription manager, monitored item
  queue factory, session manager for session lifetime) through an internal
  accessor of the host's context implementation, so `IServerInternal` is not
  part of the protected surface.
- `IServerServices` exposes the typed services (`Diagnostics`, `Capabilities`,
  `ServerConfiguration`, `NamespaceMetadata`, `ServerNodeManager`) plus the
  read-only managers providers legitimately consult (`RoleManager`,
  `IdentityRegistry`, `UserManagement`, `AggregateManager`, `SessionManager`,
  `SubscriptionManager`) and `T? GetService<T>()` for server components
  registered by type (historian, file system, alias names). The members are
  explicit; a provider that needs another server capability asks for it by
  type rather than through the server object.
- Member names deliberately match `IServerInternal` for the common members, so
  porting a constructor is a type change (`IServerInternal server` ->
  `INodeProviderContext server`) and most bodies compile unchanged.

### 2. Tiers

**Raw tier: `INodeProvider`.** For backends that do not keep `NodeState`s
(aggregating/proxy servers, databases, device gateways).

```csharp
public interface INodeProvider : IAsyncDisposable
{
    ArrayOf<string> NamespaceUris { get; }
    ValueTask StartAsync(INodeProviderContext context, IExternalReferences references, CancellationToken ct);
    ValueTask<NodeHandle?> ResolveAsync(NodeId nodeId, CancellationToken ct);       // no I/O
    ValueTask<NodeMetadata?> GetMetadataAsync(OperationContext context, NodeHandle handle,
        BrowseResultMask mask, CancellationToken ct);
    ValueTask BrowseAsync(OperationContext context, ReadOnlyMemory<BrowseOperation> operations, CancellationToken ct);
    ValueTask TranslateAsync(OperationContext context, ReadOnlyMemory<TranslateOperation> operations, CancellationToken ct);
    ValueTask ReadAsync(OperationContext context, ReadOnlyMemory<ReadOperation> operations, CancellationToken ct);
}
// opt-in capabilities, each one routed slice:
IWritableNodeProvider.WriteAsync, ICallableNodeProvider.CallAsync,
IHistoryNodeProvider.HistoryReadAsync / HistoryUpdateAsync,
IMonitoringNodeProvider (create / modify / delete / set mode / transfer slices),
IEventNodeProvider (event notifiers, condition refresh),
INodeManagementNodeProvider (AddNodes / DeleteNodes / Add/DeleteReferences slices)
```

The host wraps it in an internal sealed `NodeProviderNodeManager :
IAsyncNodeManager`; a missing capability answers its operations with
`BadNotWritable`, `BadNotImplemented`, `BadHistoryOperationUnsupported`,
`BadMonitoredItemFilterUnsupported` / `BadNotSupported` and so on - the
provider never sees an operation it did not opt into. A provider is registered
with `server.AddNodeProvider(factory)` / `NodeProviderFactory.Create(...)`,
which produces an `IAsyncNodeManagerFactory` so lifecycle, reload and
namespace ownership work unchanged.

**One metadata answer for the node and the user.** An earlier state of this change
asked `GetMetadataAsync` twice per check, with the context for the user and without
one for the node, and put the two answers together. That doubled the lookups in the
backend, and the order of the two questions decided what happened when the access
changed in between. `NodeMetadata` now has `UserAccessLevel`, `UserWriteMask` and
`UserExecutable` next to the existing `UserRolePermissions`, so one answer carries
both.

**No push monitoring yet.** An earlier state of this change also had
`IMonitoringNodeProvider`: the provider created monitored items with a factory of the
host and reported values to them. Most of its code dealt with the access of the
subscriber, which the host has to check between the report and the delivery of a
value, while the order, the filter, the sampling interval and the queue behave as if
there were no check. No provider needed it, so it was removed before release. The host
samples a raw provider with batched `ReadAsync` instead, which needs nothing from the
provider. A push capability can follow in its own change when a backend needs it.

**InMemory tier: fluent node managers on `AsyncCustomNodeManager`.** The
`NodeState` address space. Configured by the Option 6 definition; the
extension points are explicit:

| Former virtual(s) | Replacement |
| --- | --- |
| `OnMonitoredItemCreated`, `OnMonitoredItemModifiedAsync`, `OnMonitoredItemDeletedAsync`, `OnMonitoringModeChangedAsync`, `OnMonitoredItemAttached/DetachedAsync`, the batch `On*CompleteAsync` family, `OnSubscribeToEventsAsync`, `SessionClosingAsync`/`SessionActivatedAsync` overrides | one opt-in `INodeManagerObserver` (default no-op members), added with `definition.Observe(observer)` |
| `ValidateNodeAsync`, `ValidationComplete`, `FindNodeInCacheAsync` | node middleware (`definition.UseMiddleware`) for access checks; on-demand nodes use the raw tier |
| `GetHistorianProvider`, `HasHistorianProvider`, `TryHandleHistoryRead/Update`, 11 `History*Async` fan-out virtuals | `definition.UseHistorian(IHistorianProvider)` / per-node `NodeState.Historian`; the fan-out is private |
| capability virtuals (`ReadAsync`, `WriteAsync`, `CallAsync`, `TranslateBrowsePathAsync`, `CreateMonitoredItemsAsync`, ...) | not virtual; the routed `IAsyncNodeManager` members are the implementation |
| `IsNodeInView`, `IsReferenceInView`, `ValidateViewDescription` | `definition.UseViewFilter(IViewFilter)` |
| `GetManagerHandleAsync` override (custom handles) | raw tier |

`FluentNodeManagerFactory` builds a fluent manager from a definition delegate or a
fluent callback, for applications that configure rather than subclass.
`AsyncCustomNodeManager` stays the base of `FluentNodeManagerBase` and the
generated managers (they add the fluent builder and the generated definition),
but with the virtual surface reduced to `DefineAddressSpace`, `New`, the
observer replay hooks (`OnPredefinedNodeAdded/Removed`) and disposal.

**No separate simple tier.** An earlier state of this change had two more public
types: a sealed `InMemoryNodeManager` configured by a definition delegate, and a
`SimpleNodeProvider` with its own small builder for folders, variables and
methods. Both did what the fluent managers already do, and the first could not use
the fluent builder. They were removed before release, so there is one way to write
an in-memory node manager and no choice between equivalent types. The existing
`AddNodeManager(namespaceUri, nodes => ...)` covers the simple case.

### 3. External-reference protocol

```csharp
public interface IExternalReferences
{
    // activation and runtime: declare an edge whose source lives in another provider
    void Add(NodeId sourceId, NodeId referenceTypeId, bool isInverse, ExpandedNodeId targetId);
    IReadOnlyList<ExternalReference> Declared { get; }   // what this provider published
}
public readonly record struct ExternalReference(NodeId SourceId, NodeId ReferenceTypeId,
    bool IsInverse, ExpandedNodeId TargetId, IAsyncNodeManager? Publisher);
```

- `IAsyncNodeManager.CreateAddressSpaceAsync(IExternalReferences references, ct)`
  replaces the dictionary. The host gives every provider its own
  `ExternalReferenceSet` (tagged with the publisher) and keeps them in a
  host-owned ledger.
- `IAsyncNodeManager.AddReferencesAsync(IReadOnlyList<ExternalReference> references, ct)`
  receives only the edges whose source the receiving provider owns (the host
  routes them by source NodeId instead of every manager scanning everybody's
  dictionary).
- Runtime changes go through `INodeProviderContext.AddressSpace`
  (`AddReferencesAsync` / `RemoveReferencesAsync`); the editor's
  `AddReferenceAsync` / `RemoveReferenceAsync` use it for the remote end.
  Both update the ledger, so the ledger is the single record of who published
  which edge.
- Consistency: when a provider is retired the host removes exactly the edges
  it published (ledger entries with that publisher) from their owners; when a
  provider is added later the ledger's edges whose source it owns are replayed
  to it (today's `m_foundationExternalReferences` replay); edges whose source
  no provider owns stay pending in the ledger instead of being dropped.
  A failed activation discards the candidate's set (open question 8 of
  Option 6 is closed).

Not kept from this sketch: pending edges. An earlier state of this branch kept
references to unowned sources and replayed them by writing them into
`m_foundationExternalReferences`. The lifecycle also reads that set as the
record of who owns a reference, so such edges outlived their publisher and grew
without bound. #5389 leaves them out. Pending
edges need a ledger of their own that is keyed by publisher.

### 4. Remaining old-shape services

| Service | Before | After |
| --- | --- | --- |
| Browse | `BrowseAsync(context, ContinuationPoint, IList<ReferenceDescription>)` per node | `BrowseAsync(context, ReadOnlyMemory<BrowseOperation>)`; a `BrowseOperation` carries the routed handle, the continuation state, the per-node budget and a result sink; the dispatcher still pages, filters and fills target attributes |
| TranslateBrowsePaths | per element with two `IList` outputs | `TranslateAsync(context, ReadOnlyMemory<TranslateOperation>)`; each operation is one (source handle, element) step with `AddTarget` / `AddUnresolvedTarget` |
| ConditionRefresh | broadcast of all items to every manager | `ConditionRefreshAsync(context, ReadOnlyMemory<ConditionRefreshOperation>)` with the items the manager has notifiers for |
| Event subscription setup | `SubscribeToEventsAsync` per item + `SubscribeToAllEventsAsync` | `SubscribeToEventsAsync(context, ReadOnlyMemory<EventSubscriptionOperation>)` (subscribe / unsubscribe batch, the all-events case is an operation on the Server object) |
| RestoreMonitoredItems | parallel `IList`s | `RestoreMonitoredItemsAsync(ReadOnlyMemory<MonitoredItemRestoreOperation>, ...)` |
| Node management | per item | routed slices (`AddNodesOperation`, ...), dispatcher keeps the inverse-reference and rollback logic |

## Implementation status

The sections above are the target. What this change implements, and where it
deviates:

| Part | Status |
| --- | --- |
| 1. Provider context | Done in #5415. `INodeProviderContext` (an `IAuditEventServer`; event reporting is on the context itself rather than an `Events` member), `IAddressSpaceDirectory`, `IServerServices`; `NodeProviderContext.Create` / `AsNodeProviderContext()` for hosts. `IAsyncNodeManagerFactory.CreateAsync`, `AsyncCustomNodeManager`, `FluentNodeManagerBase`, the generator templates and every in-repo manager take the context; `AsyncCustomNodeManager.Server` is internal, `Context` is public. The configuration stays a separate constructor/factory parameter. First-party host code with internals access (WotCon projection host, GDS device handoff, lifecycle staging) unwraps with the internal `GetServer()`. `ServerSystemContext.Server` is still public (see open questions). |
| 2. Raw tier | Done, with a smaller required surface than sketched: `ResolveAsync`, `GetMetadataAsync`, `GetReferencesAsync` (all references of a node) and `ReadAsync` slices; the host adapter derives Browse, BrowseNext paging and TranslateBrowsePath from the reference list, so the three always agree. The adapter leaves out Browse targets the user may not browse, because the dispatcher checks the browsed node only. A Browse with a View answers `Bad_ViewIdUnknown`. Capabilities: `IWritableNodeProvider`, `ICallableNodeProvider` (method proxies built from metadata so the Call permission is checked), `IExternalReferenceTarget` (without it, references other managers add at runtime are refused). The adapter enforces `AccessLevel` (`StatusWrite` and `TimestampWrite` included), `WriteMask` and `Executable` of the metadata and their `User` counterparts, applies the permission defaults of the namespace, audits writes, charges method outputs to the response budget and supports nodes other managers replace. It answers the attributes the metadata holds, and samples the nodes (`SampledNodeProviderNodeManager`): it checks the subscriber's access before it reports a sample, applies the requested filter (aggregates are refused; the `EURange` is read with the routes and the permissions of the user) and limits the queue size. The items survive a reload of the provider and a restart. History, events and node management answer with Bad status codes. |
| 2. InMemory tier | Partly. `FluentNodeManagerFactory` and an `AddNodeManager` overload take a definition delegate, `definition.Observe(NodeManagerObserver)` and `definition.UseHistorian(...)`; the monitoring hooks' base implementations call the observers. `GetHistorianProvider` returns the historian of the definition by default; the server's history capabilities and stored continuation points ask the managers for it. Porting the sample managers showed the overrides that had no replacement; `AllowNodeManagement`, `ValidateMonitoringFilter`, `OnServerReady`, `OnDeactivating`, `OnDispose`, a historian per node and the observer members for attached, detached and transferred items replace them. Not done: removing `virtual` from the members nothing overrides (its own change); removing the overridden virtuals (`ValidateNodeAsync`, `GetManagerHandleAsync`, `ReadAsync`, `CallAsync`, the per-item monitoring hooks, ...) needs the ~110 subclasses ported to observers/middleware; `AsyncCustomNodeManager` (13k lines) is not split. |
| 3. External references | In #5389: the per-manager `ExternalReferences` set with `Publisher` (`Add`, `Declared`, `Sources`, `GetReferences`) replaces the dictionary in `CreateAddressSpaceAsync` and `AddReferencesAsync`; `MasterNodeManager.GetDeclaredReferences` returns the startup and runtime declarations of a manager, and removing a reference at runtime also removes its record. Runtime references to an unowned source are ignored, as in 2.0. Not done: routing `AddReferencesAsync` by source owner (the receiver still filters the union), pending edges, and retirement of *startup* managers removing exactly their published edges. |
| 4. Old-shape services | Not part of this change; follows in its own. The raw tier gets slice-shaped reads/writes/calls and needs no Browse/Translate implementation, but `IAsyncNodeManager.BrowseAsync` / `TranslateBrowsePathAsync` are still per node, ConditionRefresh is still a broadcast, event subscription setup and `RestoreMonitoredItemsAsync` keep their shapes, and node management is per item. |

Code written for 2.0 against `CustomNodeManager2`, `DiagnosticsNodeManager`,
`ConfigurationNodeManager` or `INodeManagerFactory` keeps compiling through the
migration shim (`tools/Opc.Ua.MigrationAnalyzer.Core`): it still takes
`IServerInternal`, converts it to a context, and exposes `Server` as an
`[Obsolete]` property. Classes that derive from `AsyncCustomNodeManager` directly
have no such bridge and change their constructor parameter.

Tests: `tests/Opc.Ua.Server.Tests/NodeManager/Providers/ProviderTierTests.cs`
hosts fluent managers built from both kinds of delegate and raw providers, and checks
the fluent callback (read, write, read-only write, call), the raw tier (read, write through slices, unsupported
call), Browse parity between the in-memory and the raw tier for every node and
direction, BrowseNext paging over the raw tier, TranslateBrowsePath parity, the
publisher record, runtime add/remove of a cross-provider reference, references
to an unowned source, targets hidden by role permissions, the observers and the
historian of a definition, the access the host enforces from the metadata, a node of
a raw provider that another manager replaces, the answers for capabilities a raw
provider lacks, the attributes from the metadata, and the sampled items of a raw
provider: deadbands, refused filters, restored items and the reload of the provider.
`ProviderTierTests.Access.cs` checks the access of the user of a request, and
`ProviderTierTests.Sampling.cs` that of the subscriber of a sampled item.

## Measurements

Measured on 2026-12-19 with the provider context and the tiers together, before either was moved onto master; not repeated since.

`perf/ServerLoadHarness`, Release, net10.0, the same client against a server
child built from the merge of options 5 and 6 (baseline) and from
this branch (`--server-harness`), alternating; 20 sessions, 15 s windows after
8 s warm-up, `--simulation 0`. The machine was shared with test runs, so the
throughput numbers swing by up to 2x between rounds; allocation per operation
is deterministic and is the signal.

| Scenario | Server bytes per request, baseline | Option 3 | Values/s, best round, baseline / Option 3 |
| --- | ---: | ---: | --- |
| read (100 values) | 6,367 - 6,411 | 6,399 - 6,417 | 5.81 M / 5.93 M |
| write (100 values) | 11,448 - 11,469 | 11,442 - 11,470 | 5.37 M / 5.37 M |
| browse (Server object) | 34,654 - 34,705 | 34,621 - 34,627 | 47.9 k / 47.6 k |
| translate (10 paths) | 63,204 | 63,201 - 63,225 | 173 k / 189 k |
| call (10 calls) | 9,116 - 9,126 | 9,115 - 9,116 | 1.25 M / 1.12 M |
| churn (100 items create + delete) | 348,694 - 349,860 | 349,502 - 350,136 | 279 k / 276 k |
| sub (5 x 100 items, 50 ms writes) | 40 - 41 per notification | 40 - 41 | 2.0 k / 2.0 k (writer bound) |

The first churn measurement showed +10 KB per request: the observer
notification of the monitored-item hooks allocated a closure even without
observers. That is fixed; the table shows the run after the fix.

## Lessons from the port

- A cast of the context to a server capability interface (`(IHistorianRegistryProvider)context`,
  `context as ITimeProviderProvider`) compiles and fails or silently returns
  null at run time. The port found such casts in `ServerNodeManager` and
  `ProgramNodeManager` (lost the server clock), ECM (stopped publishing its
  conformance units), Pumps history activation and many tests. A Roslyn
  analyzer that flags casts of `INodeProviderContext` to interfaces it does
  not implement would catch them at compile time.
- Moq `Returns`/`Callback` delegates typed for the old signatures compile and
  fail when invoked.

## Open questions

- Whether `AsyncCustomNodeManager` itself becomes sealed (forcing the fluent
  and generated managers to compose a sealed in-memory core) or stays an
  abstract base with a small virtual surface. This change keeps it as a base:
  sealing it means generating composition code for ~60 companion managers.
- `ServerSystemContext.Server` still exposes `IServerInternal` to every
  NodeState callback (six uses outside `Opc.Ua.Server`); making it internal
  closes the last route from provider code to the server.
- Whether a backend needs to push values to monitored items instead of being sampled
  by the host with batched `ReadAsync` (see section 2).
- Whether `IServerServices.GetService<T>` should be narrowed to a fixed list.
- Whether `SessionManager` belongs on `IServerServices` (DI locking, Scales and
  Robotics tie state to sessions) or should become a session-lifetime callback
  on the observer.
