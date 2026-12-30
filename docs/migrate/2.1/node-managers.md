<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Node managers in 2.1

2.1 completes issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735) for
node managers. Seven breaking changes come together:

1. The synchronous node manager API, deprecated in 2.0.3 (`UA0031`, see
   [`../2.0.3/node-managers.md`](../2.0.3/node-managers.md)), is removed.
2. Service dispatch routes each operation once to its owner. Node managers no
   longer receive the whole request and claim their items with a `Processed`
   flag; they receive only their own operations.
3. A variable has one value source and a method one call binding. The
   overlapping value slots (`OnSimpleReadValue`, `OnReadValueAsync`, ...) and
   method slots (`OnCallMethod`, `OnCallMethod2`, `OnCallMethod2Async`, ...)
   are removed; callbacks receive a typed `NodeCallbackContext`; attribute
   middleware handles cross-cutting checks. See
   [Value sources and method binding](#value-sources-and-method-binding).
4. Monitoring is push-first with an opt-in shared sampler
   (`ValueSamplingPolicy` replaces the `useSamplingGroups` flag), external
   sources use batched value I/O (`IValueIo`, which can also monitor its
   values), and the manager-wide write lock is gone: writes serialize per
   node. See [Monitoring, value I/O and write concurrency](#monitoring-value-io-and-write-concurrency).
5. A manager describes its address space once in `DefineAddressSpace`; the
   host activates it with a non-virtual `CreateAddressSpaceAsync`, and every
   later change goes through one editor, `NodeManager.AddressSpace`. The
   overlapping load, add, remove and reference methods are removed. See
   [Declarative address space build and the address space editor](#declarative-address-space-build-and-the-address-space-editor).
6. A manager declares the references it needs on nodes of other managers in an
   `ExternalReferences` set of its own instead of a dictionary all managers
   share. See [References across node managers](#references-across-node-managers).
7. A node manager receives an `INodeProviderContext` instead of `IServerInternal`.
   See [Provider context](#provider-context).

Node managers that derive from `AsyncCustomNodeManager`, `FluentNodeManagerBase`
or the `[NodeManager]` source generator and only override per-node hooks
usually need no change. Code that overrides the public service methods, or
implements `IAsyncNodeManager` directly, must move to the new signatures.
Code that overrides `LoadPredefinedNodesAsync`, `CreateAddressSpaceAsync` or
`AddBehaviourToPredefinedNodeAsync`, or adds and removes nodes at runtime,
moves to `DefineAddressSpace` and the editor. The runtime helpers remain as
`[Obsolete]` forwarders, and the migration analyzer reports the overrides
(`UA0032`–`UA0034`, see
[Obsolete forwarders and analyzer rules](#obsolete-forwarders-and-analyzer-rules)).

## Contents

- [Removed synchronous API](#removed-synchronous-api)
- [New service method signatures](#new-service-method-signatures)
- [Removed claim protocol](#removed-claim-protocol)
- [Handles are typed](#handles-are-typed)
- [Porting an override](#porting-an-override)
- [AsyncCustomNodeManager hooks](#asynccustomnodemanager-hooks)
- [Value sources and method binding](#value-sources-and-method-binding)
- [Monitoring, value I/O and write concurrency](#monitoring-value-io-and-write-concurrency)
- [Declarative address space build and the address space editor](#declarative-address-space-build-and-the-address-space-editor)
- [References across node managers](#references-across-node-managers)
- [Provider context](#provider-context)
- [Behaviour changes](#behaviour-changes)

## Removed synchronous API

Everything listed under
[What is deprecated](../2.0.3/node-managers.md#what-is-deprecated) is gone:
`INodeManager`, `INodeManager2`, `INodeManager3`, `INodeManagerFactory`,
`CustomNodeManager2`, `AsyncNodeManagerAdapter`, `SyncNodeManagerAdapter`,
`IAsyncNodeManager.SyncNodeManager`, `AddSyncNodeManager`, the
`INodeManagerFactory` overloads on `IStandardServer`, the server builder and
`OpcUaServerNodeManagerRegistration`, `IMasterNodeManager.NodeManagers`, and
the `INodeManager` overloads of `RegisterNamespaceManager` /
`UnregisterNamespaceManager` and `GetManagerHandle`. Use the asynchronous
replacements named in that table.

Manager identity is the `IAsyncNodeManager` instance. Code that compared
`SyncNodeManager` references compares the managers themselves.

`MasterNodeManager` constructors that took a synchronous manager list are
gone; pass `IAsyncNodeManager` instances or `IAsyncNodeManagerFactory`
instances.

To upgrade in steps, the compatibility shim of the
`OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer` package restores
`CustomNodeManager2` as an `[Obsolete]` subclass of `AsyncCustomNodeManager`
with its constructors, `Lock` and synchronous hooks (`CreateAddressSpace`,
`LoadPredefinedNodes`, `AddBehaviourToPredefinedNode`, `AddPredefinedNode`,
...), and `INodeManagerFactory` with its `AddNodeManager` registration. A
2.0.3 manager that only overrides those hooks builds and runs; overrides of
the synchronous service methods (`Read`, `Write`, `Call`, ...) must still be
ported as above. See the
[package readme](../../../tools/Opc.Ua.MigrationAnalyzer/NugetREADME.md#compatibility-shim).

## New service method signatures

| 2.0 | 2.1 |
| --- | --- |
| `ReadAsync(context, maxAge, ArrayOf<ReadValueId> nodesToRead, IList<DataValue> values, IList<ServiceResult> errors, ct)` | `ReadAsync(context, maxAge, ReadOnlyMemory<ReadOperation> operations, ct)` |
| `WriteAsync(context, ArrayOf<WriteValue> nodesToWrite, IList<ServiceResult> errors, ct)` | `WriteAsync(context, ReadOnlyMemory<WriteOperation> operations, ct)` |
| `CallAsync(context, ArrayOf<CallMethodRequest>, IList<CallMethodResult>, IList<ServiceResult>, ct)` | `CallAsync(context, ReadOnlyMemory<CallOperation> operations, ct)` |
| `HistoryReadAsync(context, details, timestamps, release, ArrayOf<HistoryReadValueId>, IList<HistoryReadResult>, IList<ServiceResult>, ct)` | `HistoryReadAsync(context, details, timestamps, release, ReadOnlyMemory<HistoryReadOperation> operations, ct)` |
| `HistoryUpdateAsync(context, detailsType, ArrayOf<HistoryUpdateDetails>, IList<HistoryUpdateResult>, IList<ServiceResult>, ct)` | `HistoryUpdateAsync(context, detailsType, ReadOnlyMemory<HistoryUpdateOperation> operations, ct)` |
| `CreateMonitoredItemsAsync(context, subscriptionId, publishingInterval, timestamps, ArrayOf<MonitoredItemCreateRequest>, IList<ServiceResult>, IList<MonitoringFilterResult>, IList<IMonitoredItem>, createDurable, idFactory, ct)` | `CreateMonitoredItemsAsync(context, subscriptionId, publishingInterval, timestamps, ReadOnlyMemory<MonitoredItemCreateOperation> operations, createDurable, idFactory, ct)` |
| `ModifyMonitoredItemsAsync(context, timestamps, IList<IMonitoredItem>, ArrayOf<MonitoredItemModifyRequest>, IList<ServiceResult>, IList<MonitoringFilterResult>, ct)` | `ModifyMonitoredItemsAsync(context, timestamps, ReadOnlyMemory<MonitoredItemModifyOperation> operations, ct)` |
| `DeleteMonitoredItemsAsync`, `SetMonitoringModeAsync`, `TransferMonitoredItemsAsync` with `IList<IMonitoredItem>`, `IList<bool> processedItems`, `IList<ServiceResult>` | The same methods with `ReadOnlyMemory<MonitoredItemOperation> operations` |
| `RestoreMonitoredItemsAsync(IList<IStoredMonitoredItem>, IList<IMonitoredItem>, savedOwnerIdentity, ct)` | `RestoreMonitoredItemsAsync(ReadOnlyMemory<MonitoredItemRestoreOperation> operations, savedOwnerIdentity, ct)` |
| `BrowseAsync(context, ContinuationPoint, IList<ReferenceDescription>, ct)`, returns the `ContinuationPoint` or `null` | `BrowseAsync(context, ReadOnlyMemory<BrowseOperation> operations, ct)` |
| `TranslateBrowsePathAsync(context, sourceHandle, RelativePathElement, IList<ExpandedNodeId> targetIds, IList<NodeId> unresolvedTargetIds, ct)` | `TranslateBrowsePathsAsync(context, ReadOnlyMemory<TranslateOperation> operations, ct)` |
| `ConditionRefreshAsync(context, IList<IEventMonitoredItem>, ct)`, returns a `ServiceResult` | `ConditionRefreshAsync(context, ReadOnlyMemory<ConditionRefreshOperation> operations, ct)`, no result |
| `SubscribeToEventsAsync(context, sourceId, subscriptionId, monitoredItem, unsubscribe, ct)` and `SubscribeToAllEventsAsync(context, subscriptionId, monitoredItem, unsubscribe, ct)`; `IAllEventsSubscriptionAsyncNodeManager` | `SubscribeToEventsAsync(context, ReadOnlyMemory<EventSubscriptionOperation> operations, ct)`; the interface is removed, `AllEventsBinding` is `operation.Binding` |
| `AddNodeAsync(context, AddNodesItem, ct)`, `DeleteNodeAsync(context, DeleteNodesItem, ct)` | `AddNodesAsync(context, ReadOnlyMemory<AddNodeOperation>, ct)`, `DeleteNodesAsync(context, ReadOnlyMemory<DeleteNodeOperation>, ct)` |
| `AddReferenceAsync(context, AddReferencesItem, ct)`, `DeleteReferenceAsync(context, DeleteReferencesItem, ct)` | `AddReferencesAsync(context, ReadOnlyMemory<AddReferenceOperation>, ct)`, `DeleteReferencesAsync(context, ReadOnlyMemory<DeleteReferenceOperation>, ct)` |

Each operation struct exposes `Index` (the position in the request),
`Request` (or `MonitoredItem`), `Handle` and `Node` (what routing resolved,
where applicable; see [Handles are typed](#handles-are-typed)), for Call the
resolved `Method`, the current outcome, and `SetResult` / `SetError` /
`SetFilterResult`. See the
[implementer contract](../../NodeManagers.md#implementer-contract).

A class derived from `AsyncCustomNodeManager` keeps its per-item overrides:
`AddNodeAsync`, `DeleteNodeAsync`, `AddReferenceAsync`, `DeleteReferenceAsync`,
`SubscribeToEventsAsync` and `SubscribeToAllEventsAsync` are still virtual, and
the slice methods call them for each operation. An override of
`ConditionRefreshAsync` changes its signature. A ConditionRefresh override that
only reports the conditions of its items reads `operation.MonitoredItem`:

```csharp
public override async ValueTask ConditionRefreshAsync(
    OperationContext context,
    ReadOnlyMemory<ConditionRefreshOperation> operations,
    CancellationToken cancellationToken = default)
{
    await base.ConditionRefreshAsync(context, operations, cancellationToken).ConfigureAwait(false);
    for (int ii = 0; ii < operations.Length; ii++)
    {
        IEventMonitoredItem item = operations.Span[ii].MonitoredItem;
        // report the retained conditions to the item
    }
}
```

Code that calls the node management methods of an `IAsyncNodeManager` for a
single item keeps compiling through the extension methods of
`NodeManagementExtensions`.

## Removed claim protocol

- `Processed` is removed from `ReadValueId`, `WriteValue`,
  `CallMethodRequest`, `HistoryReadValueId`, `HistoryUpdateDetails`,
  `MonitoredItemCreateRequest` and `MonitoredItemModifyRequest`. The flag was
  never encoded; it existed only for server-side claiming.
  (`QueryDataSet` and the client's subscription types are unaffected.)
- `ReadValueId.Handle` and `NodeHandle.RoutedBy` are removed. The routed
  handle is `operation.Handle`.
- Managers no longer filter with `IsHandleInNamespace` on these services and
  no longer collect a "nodes to validate" list: an operation whose handle is a
  `NodeHandle` that is not yet validated is validated on the spot.
- An operation a manager does not set stays `Bad_NodeIdUnknown`
  (`Bad_MonitoredItemIdInvalid` for monitored-item operations), as an
  unclaimed item did before.

## Handles are typed

Node manager handles were `object` in 2.0; in 2.1 they are `NodeHandle`.

| 2.0 | 2.1 |
| --- | --- |
| `ValueTask<object?> GetManagerHandleAsync(NodeId, ct)` | `ValueTask<NodeHandle?> GetManagerHandleAsync(NodeId, ct)` |
| `IMasterNodeManager.GetManagerHandleAsync` returns `(object? handle, IAsyncNodeManager? nodeManager)` | returns `(NodeHandle? handle, IAsyncNodeManager? nodeManager)` |
| `object` handle parameter of `GetNodeMetadataAsync`, `DeleteReferenceAsync`, `IsNodeInViewAsync`, `GetPermissionMetadataAsync` and of the `SubscribeToEventsAsync` hook of `AsyncCustomNodeManager` | `NodeHandle` |
| `NodeMetadata(object handle, NodeId nodeId)`, `NodeMetadata.Handle` | `NodeMetadata(NodeHandle? handle, NodeId nodeId)`; `Handle` is `null` when the metadata describes an in-memory node resolved without a handle |
| `ContinuationPoint.NodeToBrowse` | `NodeHandle` |
| `IMonitoredItem.ManagerHandle`, the `managerHandle` of the `MonitoredItem` constructors and of `SamplingGroupManager.RestoreMonitoredItem` | `NodeHandle` |
| `AsyncCustomNodeManager.IsHandleInNamespace(object?)` | `IsHandleInNamespace(NodeHandle?)` |
| `operation.Handle` (`object?`, a `NodeHandle` or an in-memory `NodeState`) | `operation.Handle` (`NodeHandle?`) and `operation.Node` (`NodeState?`) |

A manager that returned its own handle type derives it from `NodeHandle`
(or keeps its data in `NodeHandle.ParsedNodeId`) and returns that. A handle
passed to a manager can come from another manager, so check it with
`IsHandleInNamespace` before casting it to a derived type. Code that matched
`operation.Handle` against `NodeState` reads `operation.Node` instead: for an
in-memory node of an `AsyncCustomNodeManager` the routing sets `Node` and
leaves `Handle` `null`, so no `NodeHandle` is allocated per operation.
`QueuedEvent.Handle` stays `object`; it is the event, not a node handle.

## Porting an override

```csharp
// 2.0
public override async ValueTask WriteAsync(
    OperationContext context, ArrayOf<WriteValue> nodesToWrite,
    IList<ServiceResult> errors, CancellationToken cancellationToken = default)
{
    for (int ii = 0; ii < nodesToWrite.Count; ii++)
    {
        WriteValue request = nodesToWrite[ii];
        if (request.Processed || !IsMine(request.NodeId)) { continue; }
        request.Processed = true;
        errors[ii] = await WriteOneAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

// 2.1
public override async ValueTask WriteAsync(
    OperationContext context, ReadOnlyMemory<WriteOperation> operations,
    CancellationToken cancellationToken = default)
{
    for (int i = 0; i < operations.Length; i++)
    {
        WriteOperation operation = operations.Span[i]; // read before awaiting
        operation.SetError(
            await WriteOneAsync(operation.Request, cancellationToken).ConfigureAwait(false));
    }
}
```

To pass part of the operations on to the base implementation, copy the
structs you keep into an array and pass a slice of it; the copies still write
into the response.

Managers can run concurrently with other managers for the same request (never
with themselves for one request). Shared state the override touches across
managers needs the same thread safety as concurrent requests already require.

Read overrides no longer charge the response budget; the dispatcher charges
the returned values once. A manager may stop early once its own estimate
exceeds `context.ResponseBytesRemaining`.

## AsyncCustomNodeManager hooks

- The protected `ReadAsync` / `WriteAsync` overloads that took a
  `List<NodeHandle>` of nodes to validate are removed. Override
  `ValidateNodeAsync`, `GetManagerHandleAsync(ServerSystemContext, NodeId, cache)`
  or `FindNodeInCacheAsync` for dynamic nodes, or the public service method
  for whole-batch behaviour.
- The history hooks (`HistoryReadAsync`, `HistoryReadRawModifiedAsync`,
  `HistoryReadProcessedAsync`, `HistoryReadAtTimeAsync`,
  `HistoryReadEventsAsync`, `HistoryReleaseContinuationPointsAsync`,
  `HistoryUpdateAsync`, `HistoryUpdateDataAsync`, …) take
  `IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)>` (or the
  `HistoryUpdateOperation` equivalent) instead of the request list, the
  result and error lists and the handle list.
- `FindMethodStateAsync(context, methodToCall)` is now
  `FindMethodStateAsync(context, methodToCall, objectHandle, objectNode)` and
  returns `MethodState?`: the dispatcher calls it once with the object it
  already resolved. Override the new protected
  `FindMethodState(ServerSystemContext, NodeState, CallMethodRequest)` to change
  how a method is found on an object.
- `CallAsync(context, operations)` executes `operation.Method` and no longer
  looks up the object or the method or checks permissions itself; an
  override reads `operation.Method` instead of calling `FindMethodStateAsync`.
  The per-method hook `CallAsync(ISystemContext, MethodState, …)` is
  unchanged.

Members of `AsyncCustomNodeManager` that no manager overrode are no longer
virtual. An override fails to compile (CS0506); move it as follows:

| No longer virtual | Use instead |
| --- | --- |
| `HistoryReadRawModifiedAsync`, `HistoryReadProcessedAsync`, `HistoryReadAtTimeAsync`, `HistoryReleaseContinuationPointsAsync`, `HistoryUpdateDataAsync`, `HistoryUpdateStructureDataAsync`, `HistoryUpdateEventsAsync`, `HistoryDeleteRawModifiedAsync`, `HistoryDeleteAtTimeAsync`, `HistoryDeleteEventsAsync`, `HasHistorianProvider` | override `GetHistorianProvider`, `TryHandleHistoryRead` / `TryHandleHistoryUpdate`, or the still virtual `HistoryReadAsync` / `HistoryUpdateAsync` |
| `OnCreateMonitoredItemsComplete` | override `OnCreateMonitoredItemsCompleteAsync` |
| `DeleteMonitoredItemAsync` | override `OnMonitoredItemDeletedAsync` or `OnDeleteMonitoredItemsCompleteAsync` |
| `ReviseAggregateFilterAsync` | override `ValidateMonitoringFilterAsync` |
| `TransferMonitoredItemsAsync` | override `OnMonitoredItemsTransferredAsync` |
| `IsNodeInViewAsync` | override `IsNodeInView` |
| `ValidationComplete` | override `ValidateNodeAsync` |
| `FindMethodStateAsync` | override `FindMethodState` |
| `RestoreMonitoredItemsAsync` | override `RestoreMonitoredItem`, which is called for each stored item, or `ValidateNodeAsync` to change how its node is validated |
| `OnReportEvent`, `OnReportEventAsync`, `TranslateBrowsePathsAsync` | no replacement; the base implementation always runs |

## Value sources and method binding

`BaseVariableState.ValueSource` is the only place a variable's Value comes
from, and `MethodState.OnCall` the only binding of a method. Each is resolved
once per operation. See [Value sources](../../NodeManagers.md#value-sources)
for the full description.

### Old slot to new source

| 2.0 | 2.1 |
| --- | --- |
| `OnSimpleReadValue = H` (`ISystemContext, NodeState, ref Variant`) | `x.ValueSource = VariableValueSource.Callback(H)` with `ServiceResult H(NodeCallbackContext, BaseVariableState, ref Variant)` (`ValueReadHandler`); on a fluent node builder, `.OnRead(H)` |
| `OnSimpleWriteValue = H` | `x.ValueSource = VariableValueSource.Callback(null, H)` (`ValueWriteHandler`; a changed `value` is stored); on a fluent node builder, `.OnWrite(H)` |
| read and write slots on one variable | one `x.ValueSource = VariableValueSource.Callback(read, write)` (assigning `ValueSource` twice replaces the first); on a fluent node builder, `.OnRead(read)` and `.OnWrite(write)` combine |
| `OnReadValue` / `OnReadValueAsync` (index range, encoding, status, timestamp) | `new CallbackValueSource(ValueReadCallback)`: `ValueTask<ValueReadResult>(NodeCallbackContext, BaseVariableState, ValueReadRequest)`; set `IndexRangeApplied` when the callback applied the range |
| `OnSimpleReadValueAsync` | `ValueReadCallback` returning `new ValueReadResult(value)` |
| `OnWriteValue` / `OnWriteValueAsync` | `new CallbackValueSource(read, ValueWriteCallback) { SupportsIndexRangeWrites = true }`: `ValueTask<AttributeWriteResult>(NodeCallbackContext, BaseVariableState, ValueWriteRequest)` |
| `OnSimpleWriteValueAsync` | `ValueWriteCallback` (index-range writes rejected with `Bad_WriteNotSupported`) |
| `AttributeReadResult`, `AttributeSimpleReadResult` | `ValueReadResult` (`ValueReadResult.FromError` for a bad result) |
| `CancellationToken` parameter of the async slots | `context.CancellationToken` |
| `x.OnReadValue -= H` / `= null` | `x.ValueSource = VariableValueSource.Stored` |
| a device or PLC behind many variables | `VariableValueSource.External(io, address)`; `IValueIo.ReadAsync` / `WriteAsync` receive all reads / writes of one request for that I/O in one call |
| overriding `ReadValueAttribute` / `WriteValueAttribute` (now sealed), `ValidateAsyncValueWrite` | override `ValidateValueWrite(ISystemContext, NumericRange, Variant)`, or node middleware |
| `NodeValueEventHandler`, `NodeValueSimpleEventHandler`, `NodeValue*EventHandlerAsync` | `ValueReadHandler`, `ValueWriteHandler`, `ValueReadCallback`, `ValueWriteCallback` |
| `BaseVariableTypeState.OnSimpleReadValue` / `OnSimpleWriteValue` | the stored value only |
| `IDiagnosticsNodeManager` callbacks typed `NodeValueSimpleEventHandler` | `IServerDiagnostics` callbacks typed `DiagnosticsUpdateHandler` (same shape); see [One ServerNodeManager](../../MigrationGuide.md#one-servernodemanager-replaces-the-system-node-managers) |

A synchronous `ReadValue` / `WriteValue` call on a variable whose source
completes asynchronously returns `Bad_NotSupported` instead of blocking or
silently returning the stored value. Every service uses the asynchronous path.

### Old method slot to new binding

| 2.0 | 2.1 |
| --- | --- |
| `OnCallMethod`, `OnCallMethod2` (sync, `List<Variant>` outputs) | `OnCall = MethodCall.FromSync((context, call) => ...)` (fluent `.OnCall` keeps the 2.0 shapes); outputs are `call.OutputArguments[i] = ...` (pre-sized, never `Add`), the object is `call.ObjectId` |
| `OnCallMethod2Async` | `OnCall = async (context, call) => ...` (`MethodCallHandler`) |
| `OnCallMethodWithResultAsync` (fluent `OnCallWithResult` is unchanged) | `OnCall = async (context, call) => call.Complete(await InvokeAsync(...))` |
| generated `x.OnCall` (sync, `ref` outputs) + `x.OnCallAsync` | generated typed `x.OnCall`: `ValueTask<XMethodStateResult>(NodeCallbackContext, XMethodState, NodeId objectId, inputs...)`; outputs are properties of the result, and a `ServiceResult` / `StatusCode` converts to it |
| `GenericMethodCalledEventHandler*`, `MethodCalledWithResultEventHandlerAsync` | `MethodCallHandler` |
| sync `MethodState.Call(...)` | `await MethodState.CallAsync(...)` |

`OnCallValidationFailedAsync` takes the typed context too:
`ValueTask (NodeCallbackContext, MethodState, NodeId objectId, ArrayOf<Variant> inputs, ServiceResult error)`.
The `ISystemContext` is `context.SystemContext` and the separate
`CancellationToken` parameter is `context.CancellationToken`.
`OnReadExecutable` and `OnReadUserExecutable` are unchanged.

A generated method type's typed `OnCall` reads through to the untyped
`MethodState.OnCall` slot. Once code assigns `((MethodState)x).OnCall` directly,
the typed getter returns null instead of the handler it no longer calls. Code
that wraps a typed handler keeps its own reference to it, and an "is the method
bound" check reads the untyped slot: `((MethodState)x).OnCall != null`.

### Typed callback context

`NodeCallbackContext` replaces the `ISystemContext` parameter of value and
method callbacks. It carries `SystemContext`, `CancellationToken`,
`OperationContext`, `UserId`, `PreferredLocales`, `NamespaceUris`, `TypeTable`
and `Telemetry`; `Opc.Ua.Core` adds `SessionId` and `UserIdentity`, and
`Opc.Ua.Server` adds `ServerContext`, `Server`, `RequestContext` and `Session`.
Replace `context as ServerSystemContext` / `ISessionSystemContext` downcasts with
these properties; pass `context.SystemContext` to APIs that still take an
`ISystemContext`.

### Attribute middleware

Cross-cutting checks no longer need a value slot or an override:

```csharp
node.UseMiddleware(AttributeMiddleware.ValidateWrite(
    Attributes.Value,
    (in AttributeAccess access, ref DataValue value) =>
        value.WrappedValue.TryGetValue(out double d) && d >= 0 ? null : StatusCodes.BadOutOfRange));

nodeManager.UseMiddleware(new AuditingMiddleware()); // every node of the manager
```

Manager middleware runs on the Read and Write services, outside the node
middleware (manager before, node before, the access, node after, manager
after). The AnalogItem InstrumentRange check that `AsyncCustomNodeManager`
used to hard-code is now `InstrumentRangeMiddleware`, the first middleware of
every manager.

Middleware is synchronous by design, so that external reads can be batched.
On a Read, a value read of a variable with an `ExternalValueSource` and no node
middleware is deferred: the manager runs its `OnReading` hook, calls each
provider once with all deferred reads, then runs `OnRead` for each of them in
request order. A variable with node middleware is read individually. A
`next()` chain or an awaited hook could not batch. Writes are not batched:
each write runs its pre hooks, the write (a one-element batch for an external
source) and its post hooks before the next write starts. Put asynchronous work
in a value source (`CallbackValueSource` or `ExternalValueSource`), not in
middleware.

Manager middleware runs on the Read and Write services only. It does not run
when a monitored item samples a node, so sampling stays off the per-operation
hook path. A check that must hold for every caller, sampling included, belongs
on the node (`NodeState.UseMiddleware`), which runs inside
`ReadAttribute[Async]` / `WriteAttribute[Async]`.

### Fluent API

Fluent code compiles unchanged. Every 2.0 `OnRead`, `OnWrite`, `OnCall` and
`OnCallWithResult` shape is still accepted, with the same delegate types
(`NodeValueSimpleEventHandler`, `NodeValueEventHandler`, the `...Async` read and
write handlers, `AttributeReadResult`, `AttributeSimpleReadResult`,
`GenericMethodCalledEventHandler2[Async]`,
`MethodCalledWithResultEventHandlerAsync`), now in `Opc.Ua.Server.Fluent`. The
typed `IVariableBuilder<T>` getters and setters keep their `ISystemContext`
shapes, and the generated typed `OnCall` wrappers are unchanged.

The builder interfaces take the new objects: `OnRead(ValueReadCallback)`,
`OnWrite(ValueWriteCallback)`, `WithValueSource(VariableValueSource)` and
`OnCall(MethodCallHandler)`. `FluentCallbackExtensions` adapts every other shape
to them, and adds a synchronous `OnCall((context, call) => ...)`. The shapes
differ in parameter count, `ref` parameters or return type, so a lambda or
method group binds without a cast. One `OnRead` and one `OnWrite` still combine
into one value source, and a second read, write, source or call binding on the
same node throws `Bad_ConfigurationError`, as before.

## Monitoring, value I/O and write concurrency

| 2.0 / earlier 2.1 previews | 2.1 |
| --- | --- |
| `AsyncCustomNodeManager(server, configuration, useSamplingGroups: true, ...)` (also `FluentNodeManagerBase`, generated and companion managers) | `AsyncCustomNodeManager(server, configuration, ValueSamplingPolicy.Always, ...)` |
| `useSamplingGroups: false` (the default) | the default is now `ValueSamplingPolicy.Auto`; pass `ValueSamplingPolicy.Never` for exactly the old behaviour |
| `MonitoredNodeMonitoredItemManager`, `SamplingGroupMonitoredItemManager` (public engines) | internal halves of one manager that decides per item; implement `IMonitoredItemManager` for a custom engine |
| `IExternalValueProvider`, `ExternalValueRead`, `ExternalValueWrite`, `ExternalValueSource.Provider` | `IValueIo`, `ValueIoRead`, `ValueIoWrite`, `ExternalValueSource.Io` |
| a source that pushes values through a custom monitored item (`MonitoredItemTypeMask.ExternalValueSource`) | still supported; for the Value of a variable prefer an `IValueIo` that implements `IValueMonitor` and calls `MonitoredValue.ReportAsync` |
| Write operations serialized by the manager-wide `m_writeSemaphore` | writes serialize per node; the semaphore no longer exists |
| `ReferenceServer.UseSamplingGroupsInReferenceNodeManager`, `Utils.UseSamplingGroupsInReferenceNodeManager(server)` | `ReferenceServer.ReferenceNodeManagerSamplingPolicy`, `Utils.SetReferenceNodeManagerSamplingPolicy(server, policy)` |

`ValueSamplingPolicy.Auto` samples only the Value items of variables whose
source cannot report its changes (`VariableValueSource.ReportsChanges` is
false: an external source whose I/O is not an `IValueMonitor`). Stored and
callback values stay pushed, as with `useSamplingGroups: false`. An external
source without a monitor used to update subscribers only when the application
called `ClearChangeMasksAsync`; with `Auto` the sampler now polls it at the
item's sampling interval. Set `ReportsChanges = true` on the source, or choose
`Never`, to keep the old behaviour.

`IValueMonitor.StartMonitoringAsync` / `StopMonitoringAsync` receive the
`MonitoredValue`s of one monitor in one call, with the effective (fastest
enabled) sampling interval. See
[Pushing values from a source](../../NodeManagers.md#pushing-values-from-a-source).

Writes to different nodes now run concurrently, including the writes of one
Write request. Code that relied on the write semaphore to serialize writes
across nodes (for example a write callback that updates a second node, or two
callbacks sharing a device connection) must synchronize itself. Value writes to
an `ExternalValueSource` are batched per `IValueIo` after the request's other
writes, so their callbacks run after the writes of other sources in the same
request. See the
[concurrency contract](../../NodeManagers.md#concurrency-contract-for-value-sources).

`AsyncCustomNodeManager.ReadAsync` now honours `maxAge` for the Value of a
variable with an `ExternalValueSource`; it used to read the `IValueIo` for every
Read. With `maxAge > 0` the value last received from the source (reported
through `MonitoredValue.ReportAsync` or accepted by a write) is returned without
calling `IValueIo.ReadAsync` while it is no older than `maxAge` milliseconds;
`maxAge >= Int32.MaxValue` accepts it at any age, and `maxAge = 0` always reads
the I/O. Its `ServerTimestamp` is the time the server received it. A client that
sends a `MaxAge` greater than 0 and expects a device read must send 0. The age
is exposed to sources as `ValueReadRequest.CachedAt`. See
[Value sources](../../NodeManagers.md#value-sources).

## Declarative address space build and the address space editor

Part of issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735). In 2.0 a
manager reached its address space through several overlapping paths: three
virtual `LoadPredefinedNodesAsync` overloads, `CreateAddressSpaceAsync`
overrides calling them in their own order, an `AddBehaviourToPredefinedNodeAsync`
switch, four `AddPredefinedNodeAsync` overloads, `CreateNodeAsync`,
`AddNodeAsync`, `DeleteNodeAsync` and several reference helpers. Each differed
in whether it assigned NodeIds, ran behaviour replacement, published
references to other managers, emitted a model change event or told the fluent
dispatcher.

In 2.1 a manager overrides
`protected virtual void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)`
(calling the base first) to describe its node sources, instance hooks, node
bindings and activation steps. The host activates that definition once with
`CreateAddressSpaceAsync`, which is no longer virtual. Every later add, remove,
replace or reference change goes through `NodeManager.AddressSpace`
(`IAddressSpaceEditor`), which keeps the address space consistent, emits model
change events after activation and serializes edits. See
[Declaring the address space](../../NodeManagers.md#declaring-the-address-space)
for the activation order, the hook rules and the editor contract.

### Porting table

| 2.0 / early 2.1 code | 2.1 |
| --- | --- |
| `override LoadPredefinedNodesAsync(ctx, ct) => nodes` (any of the three overloads) | `DefineAddressSpace`: `definition.AddNodes(ctx => nodes)`, or `AddNodeSetResource(assembly, path)` |
| `override CreateAddressSpaceAsync(ext, ct) { await base...; work(ext); }` | `DefineAddressSpace`: `base.DefineAddressSpace(definition); definition.Configure((activation, ct) => work(ct));` (work that must follow the seal: `OnActivated`) |
| `override CreateAddressSpaceAsync` that builds its own `NodeManagerBuilder` | `definition.ConfigureFluent(builder => ...)`; a different default browse namespace overrides `DefaultBrowseNamespaceIndex` |
| `override AddBehaviourToPredefinedNodeAsync` switch | `OnInstanceOf<T>(typeId, hook, create, includeSubtypes: false)` per type (a hook that adds children must be an instance hook), `OnNode<T>(nodeId, hook)` per node (wires `OnCall`, values); `BindValue`, `BindMethod`, `UseMiddleware` |
| `override AddPredefinedNodeAsync(ctx, node, registration, ct)` (observer) | `override OnPredefinedNodeAdded(ctx, node)` (every node of a subtree, children first) |
| `override RemovePredefinedNodeAsync(...)` (observer) | `override OnPredefinedNodeRemoved(ctx, node)` |
| `AddPredefinedNodeAsync(node, ct)` / `AddPredefinedNodeSynchronously(node)` / `IAsyncNodeManager.AddNode` | `AddressSpace.AddNodeAsync(node, ct)` / `AddressSpace.AddNode(node)`; after activation the editor emits a model change event, which `AddPredefinedNodeAsync` did not: pass `new AddNodeOptions { EmitModelChange = false }` where you publish your own |
| `AddNodeAsync(ctx, parentId, node, ct)` | `AddressSpace.AddNodeAsync(node, new AddNodeOptions { ParentId = parentId, NodeIds = NodeIdAssignment.Assign }, ct)` |
| `CreateNodeAsync(ctx, parentId, refType, name, instance, ct)` | `AddressSpace.CreateInstanceAsync(parentId, refType, name, instance, ct)` |
| `DeleteNodeAsync(SystemContext, id, ct)` | `AddressSpace.RemoveNodeAsync(id, ct)`; `new RemoveNodeOptions { EmitModelChange = false }` suppresses the model change event |
| `ReplacePredefinedInstanceSubtypeAsync(ctx, existing, replacement, newChildNodeIds, onReplaced, ct)`, `IPredefinedNodeSubtypeReplacer` | `AddressSpace.ReplaceInstanceAsync(existing, replacement, new ReplaceInstanceOptions { NewChildNodeIds = ..., OnReplaced = ... }, ct)`, `IAddressSpaceEditorProvider` |
| `AddReferenceFromNodeAsync` / `AddExternalReferenceAsync` | `AddressSpace.AddReferenceAsync(source, refType, isInverse, target, ct)` |
| `NamespaceUris = [...]` / `SetNamespaces(...)` / `SetNamespaceIndexes(...)` in a constructor | pass the URIs to the base constructor |
| `FluentNodeManagerBase`: `CreateAddressSpaceAsync` override, `CompleteConfigureAsync`, `RegisterAuthoredNodesAsync`, `SealConfigurationAsync`, `NotifyPredefinedNodeAdded` | the activation steps and the one activation builder (`ConfigureFluent`, `DefaultBrowseNamespaceIndex`); `ConfigureAsync` stays as the fluent seam |
| generated `CreateAddressSpaceAsync`, `LoadPredefinedNodesAsync`, `OnPredefinedNodeAdded` / `RemovePredefinedNodeAsync` overrides, `__Find*` resolvers, `GetIndexOrAppend` | generated `DefineAddressSpace`; add hooks and steps in `partial void Define(AddressSpaceDefinitionBuilder definition)` |

Kept: `IAsyncNodeManager.CreateAddressSpaceAsync` (the host entry),
`OnPredefinedNodeAdded` (an observer), the node-management service methods
of `IAsyncNodeManager` (they delegate to the editor core) and
`ILocalAddressSpace` (an adapter whose writes go through the editor).

### Loading nodes and adding behaviour

```csharp
// 2.0
protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
    ISystemContext context, CancellationToken cancellationToken = default)
{
    return new ValueTask<NodeStateCollection>(new NodeStateCollection().AddBoiler(context));
}

protected override async ValueTask<NodeState> AddBehaviourToPredefinedNodeAsync(
    ISystemContext context, NodeState predefinedNode, CancellationToken cancellationToken = default)
{
    if (predefinedNode is BaseObjectState passive &&
        passive.TypeDefinitionId == ObjectTypeIds.BoilerType)
    {
        var boiler = new BoilerState(passive.Parent);
        boiler.Create(context, passive);
        StartSimulation(boiler);
        return boiler;
    }
    if (predefinedNode is MethodState method && method.NodeId == MethodIds.Boilers_Reset)
    {
        method.OnCall = OnReset;
    }
    return await base.AddBehaviourToPredefinedNodeAsync(context, predefinedNode, cancellationToken)
        .ConfigureAwait(false);
}

// 2.1
protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
{
    base.DefineAddressSpace(definition);
    definition
        .AddNodes(context => new NodeStateCollection().AddBoiler(context))
        .OnInstanceOf<BoilerState>(
            ObjectTypeIds.BoilerType,
            (ctx, boiler) => StartSimulation(boiler),
            create: parent => new BoilerState(parent),
            includeSubtypes: false)
        .BindMethod(MethodIds.Boilers_Reset, OnReset);
}
```

The instance hook also runs for boilers added later through the editor or the
AddNodes service (`InstanceHookContext.IsActivation` is `false` then). A
`BindMethod` or `OnNode` whose node does not exist fails activation with
`Bad_ConfigurationError` unless it passes `optional: true`.

### Adding and removing nodes at runtime

```csharp
// 2.0
await AddPredefinedNodeAsync(SystemContext, pump, cancellationToken);
await AddNodeAsync(SystemContext, deviceSetId, sensor, cancellationToken);
await DeleteNodeAsync(SystemContext, pump.NodeId, cancellationToken);

// 2.1
await AddressSpace.AddNodeAsync(pump, cancellationToken);
await AddressSpace.AddNodeAsync(
    sensor,
    new AddNodeOptions { ParentId = deviceSetId, NodeIds = NodeIdAssignment.Assign },
    cancellationToken);
await AddressSpace.RemoveNodeAsync(pump.NodeId, cancellationToken);
```

Calling `AddressSpace` from an instance hook, a node hook or
`OnPredefinedNodeAdded` throws `InvalidOperationException`; change the node
passed to the hook instead. The synchronous `AddressSpace.AddNode` requires
every matching instance hook to complete synchronously.

### Work after the nodes are loaded

```csharp
// 2.0
public override async ValueTask CreateAddressSpaceAsync(
    IDictionary<NodeId, IList<IReference>> externalReferences,
    CancellationToken cancellationToken = default)
{
    await base.CreateAddressSpaceAsync(externalReferences, cancellationToken).ConfigureAwait(false);
    var folder = new FolderState(null) { /* ... */ };
    await AddPredefinedNodeAsync(SystemContext, folder, cancellationToken).ConfigureAwait(false);
    StartTimers();
}

// 2.1
protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
{
    base.DefineAddressSpace(definition);
    definition
        .Configure(async (activation, ct) =>
        {
            var folder = new FolderState(null) { /* ... */ };
            await activation.Editor.AddNodeAsync(folder, ct).ConfigureAwait(false);
        })
        .OnActivated((activation, ct) =>
        {
            StartTimers();
            return default;
        });
}
```

Configure steps run against the indexed address space before references to
other managers are published and the manager is sealed; edits made there emit
no model change events. Activated steps run after the seal, once every earlier
step succeeded.

### Obsolete forwarders and analyzer rules

Calls of the 2.0 runtime helpers keep compiling: they are `[Obsolete]`
members that forward to the editor. Overrides of the activation virtuals
cannot keep working, because activation no longer calls them; the
`OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer` package reports them.

| 2.0 member | 2.1 | Fixed automatically |
| --- | --- | --- |
| `AddPredefinedNodeAsync(node, ct)` | forwarder to `AddressSpace.AddNodeAsync(node, new AddNodeOptions { EmitModelChange = false }, ct)` (`UA0032`) | yes |
| `AddNode(node)`, `AddPredefinedNodeSynchronously(node)` | forwarder to `AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false })` (`UA0032`) | yes |
| `AddNodeAsync(ctx, parentId, instance, ct)` | forwarder to `AddressSpace.AddNodeAsync(instance, new AddNodeOptions { ParentId = parentId, NodeIds = NodeIdAssignment.Assign }, ct)`; returns the NodeId (`UA0032`) | yes, when awaited (reads `.NodeId`) and evaluating `ctx` has no side effect |
| `CreateNodeAsync(ctx, parentId, refType, name, instance, ct)` | forwarder to `AddressSpace.CreateInstanceAsync(parentId, refType, name, instance, ct)` (`UA0032`) | yes |
| `DeleteNodeAsync(ctx, id, ct)`, `DeleteNodeAsync(ctx, id, emitModelChange, ct)` | forwarder to `AddressSpace.RemoveNodeAsync(id, ct)`, or with `new RemoveNodeOptions { EmitModelChange = emitModelChange }` (`UA0032`) | yes, when evaluating `ctx` has no side effect |
| `ReplacePredefinedInstanceSubtypeAsync(...)`, `IPredefinedNodeSubtypeReplacer` | forwarder to the replacement of `AddressSpace.ReplaceInstanceAsync`; `AsyncCustomNodeManager` still implements the interface (`UA0032`) | yes, for the method |
| `AddReferenceFromNodeAsync`, `AddExternalReferenceAsync` | forwarders that serialize with the editor and emit no model change event, as in 2.0 (`UA0032`) | no: `AddressSpace.AddReferenceAsync` also emits a model change event |
| `SetNamespaces`, `SetNamespaceIndexes`, the `NamespaceUris` setter | forwarders that re-bind the namespaces; call them from the constructor only (`UA0032`) | no: pass the URIs to the base constructor |
| `override LoadPredefinedNodesAsync`, `CreateAddressSpaceAsync`, `AddBehaviourToPredefinedNodeAsync`, `AddPredefinedNodeAsync(ctx, node, registration, ct)`, `RemovePredefinedNodeAsync`, `AddReverseReferencesAsync` | not called: `UA0033` names the replacement from the [porting table](#porting-table) | an override of `LoadPredefinedNodesAsync(ISystemContext, CancellationToken)` that only returns its nodes becomes `DefineAddressSpace` with `definition.AddNodes(context => nodes)` |
| calls of `LoadPredefinedNodesAsync`, `AddPredefinedNodeAsync(ctx, node, externalReferences, ct)` or `(ctx, node, registration, ct)`, `AddReverseReferencesAsync`, `AddExternalReference`, `RemovePredefinedNodeAsync`, the `FluentNodeManagerBase` helpers `CompleteConfigureAsync`, `RegisterAuthoredNodesAsync`, `SealConfigurationAsync`, `NotifyPredefinedNodeAdded`, and `IAsyncNodeManager.AddNode` | removed: `UA0034` names the replacement | no |

Each forwarder keeps the model change behaviour of the 2.0 member: the
predefined-node registrations and the reference helpers emit no
`GeneralModelChangeEvent`, while `AddNodeAsync`, `CreateNodeAsync` and
`DeleteNodeAsync` emit one after activation. The code fix of `UA0032` keeps
it too. Like every editor call, a forwarder throws
`InvalidOperationException` when it is called from an instance hook, a node
hook or `OnPredefinedNodeAdded`, and the `context` parameter of the
forwarders is ignored (the editor uses `SystemContext`; `CreateNodeAsync`
still creates NodeIds with a copy of it). `AddNodeAsync` still rejects a
parent that is not a node of the manager with `Bad_NodeIdUnknown`; the
editor call the code fix writes links a parent of another manager instead.
Called from a `Configure` step, `AddReferenceFromNodeAsync` and
`AddExternalReferenceAsync` stage the end in the other manager like
`activation.Editor.AddReferenceAsync`: the host adds it only once activation
succeeds.

The code fix of `UA0032` is offered only where the rewrite means the same:
for `AddPredefinedNodeAsync` only when the call is awaited or is a statement
of its own (the editor returns `ValueTask<NodeState>`), and for
`CreateNodeAsync` and `ReplacePredefinedInstanceSubtypeAsync` only when the
context is `null` or the manager's own `SystemContext`, because the editor
always uses that context. The code fix of `UA0033` is not offered when the
returned value is a `Task<NodeStateCollection>` or when any part of a partial
class already declares `DefineAddressSpace`.

#### UA0032

A use of an obsolete address space helper. On .NET 5 and later this is the
DiagnosticId of the `[Obsolete]` attributes, reported by the compiler. On
.NET Framework the attribute carries no id, so the compiler reports `CS0618`
and the analyzer reports `UA0032` as well, so that the code fix applies on
every target. Suppress both with `#pragma warning disable CS0618, UA0032`
while a manager is ported.

#### UA0033

An override of a 2.0 activation virtual that activation no longer calls. The
compiler also reports it (`CS0115`, or `CS0506` for `CreateAddressSpaceAsync`,
which is no longer virtual). Move the code into `DefineAddressSpace`, as the
[porting table](#porting-table) shows; an override that a base class of your
own still declares virtual is not reported.

#### UA0034

A call of a helper that belonged to the 2.0 activation overrides and has no
forwarder. Calls inside a `CreateAddressSpaceAsync` override usually go away
with the override: describe the nodes with `AddNodes` / `AddNodeSetResource`,
add nodes in a `Configure` step through `activation.Editor`, which publishes
the references to parents of other managers, and drop
`AddReverseReferencesAsync`. A call that binds to a method of your own code is
not reported.

## References across node managers

A two-way reference between nodes of two managers has a half on each side. A
manager declares the half on the other manager's node in the
`ExternalReferences` set it receives in `CreateAddressSpaceAsync`; the host
delivers it to the owner of that node through `AddReferencesAsync`. Managers
that derive from `AsyncCustomNodeManager` declare these references
implicitly and need no change, unless they override `AddReferencesAsync`.

| 2.0 / earlier 2.1 previews | 2.1 |
| --- | --- |
| `IAsyncNodeManager.CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>>, ct)` | `CreateAddressSpaceAsync(ExternalReferences, ct)` |
| `AddReferencesAsync(IDictionary<NodeId, IList<IReference>>, ct)` on `IAsyncNodeManager` and `AsyncCustomNodeManager` | `AddReferencesAsync(ExternalReferences, ct)` |
| `MasterNodeManager.CreateExternalReference(dictionary, sourceId, referenceTypeId, isInverse, targetId)` | `externalReferences.Add(sourceId, referenceTypeId, isInverse, targetId)`; the old method is `[Obsolete]` |
| `dictionary.TryGetValue(sourceId, out references)` | `externalReferences.GetReferences(sourceId)`, or `externalReferences.Declared` for all of them |

```csharp
// 2.0
MasterNodeManager.CreateExternalReference(
    externalReferences, ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, rootId);

// 2.1
externalReferences.Add(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, rootId);
```

Code that calls these methods with a `Dictionary<NodeId, IList<IReference>>`,
such as a test, still compiles: the dictionary converts to a set that shares
its content. Use `ExternalReferences.FromDictionary` for an
`IDictionary<,>`.

`MasterNodeManager.StartupAsync` used to hand one dictionary to every manager
in turn, so a manager could read or change what the managers before it had
added. Each manager now gets an empty set tagged with it as `Publisher`.
`MasterNodeManager.GetDeclaredReferences(manager)` returns what a manager
declared.

## Provider context

Part of issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735). A node
manager no longer receives the whole server. It receives an
`INodeProviderContext` with the server tables, telemetry, the clock, event
reporting, the other providers (`AddressSpace`) and the typed server services
(`Services`). See [Provider context](../../NodeManagers.md#provider-context).

| 2.0 / earlier 2.1 previews | 2.1 |
| --- | --- |
| `IAsyncNodeManagerFactory.CreateAsync(IServerInternal server, ApplicationConfiguration configuration, ...)` | `CreateAsync(INodeProviderContext server, ApplicationConfiguration configuration, ...)` |
| `AsyncCustomNodeManager(IServerInternal server, ...)` (also `FluentNodeManagerBase`, generated and companion managers) | `AsyncCustomNodeManager(INodeProviderContext server, ...)`; the generated constructors take `INodeProviderContext` |
| `manager.Server` (`IServerInternal`) | `manager.Context` (`INodeProviderContext`) |
| `Server.NamespaceUris`, `TypeTree`, `ServerUris`, `Factory`, `MessageContext`, `Telemetry`, `ServerObject`, `ReportEvent(Async)`, audit events | same names on `Context` |
| `Server.NodeManager.AddReferencesAsync` / `DeleteReferencesAsync` / `RemoveReferencesAsync` | `Context.AddressSpace.AddReferencesAsync` / `DeleteReferencesAsync` / `RemoveReferencesAsync` |
| `Server.NodeManager.GetManagerHandleAsync`, `FindNodeInAddressSpaceAsync`, `AsyncNodeManagers`, `RegisterNamespaceManagerAsync` | `Context.AddressSpace.ResolveAsync`, `FindNodeAsync`, `Providers`, `RegisterNamespaceAsync` |
| `Server.NodeManager.BrowseAsync` / `ReadAsync` / `WriteAsync` / `CallAsync` (internal calls) | `Context.AddressSpace.BrowseAsync` / `ReadAsync` / `WriteAsync` / `CallAsync` |
| `Server.ServerNodeManager`, `Diagnostics`, `Capabilities`, `ServerConfiguration`, `NamespaceMetadata`, `RoleManager`, `IdentityRegistry`, `UserManagement`, `AggregateManager`, `ResourceManager`, `SessionManager` | `Context.Services.…` |
| `Server is IHistorianRegistryProvider registry` (and other capability casts) | `Context.Services.GetService<IHistorianRegistryProvider>()` |
| `(server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System` | `Context.TimeProvider` |
| `new ServerSystemContext(Server, operationContext)` | `Context.DefaultSystemContext.Copy(operationContext)` |
| `new HistorianBuilder(Server)` | `new HistorianBuilder(Context)` |
| `ServerMethodActionHandler(IMasterNodeManager, ...)` (PubSub) | `ServerMethodActionHandler(IAddressSpaceDirectory, ...)` |

Hosts and tests create a context from a server with
`NodeProviderContext.Create(server)` or `server.AsNodeProviderContext()`.

Two leftovers of the old signature still compile and fail at run time:

- a cast of the context to a capability interface of the server, such as
  `(IHistorianRegistryProvider)server` or `server as ITimeProviderProvider`. Use
  `Services.GetService<T>()` and `TimeProvider`.
- a Moq setup or `Returns` delegate of `CreateAsync` typed for `IServerInternal`.

The 2.0 classes of the migration package (`CustomNodeManager2` and the others)
keep their `IServerInternal` constructors and an obsolete `Server` property.

## Behaviour changes

- Permissions are checked by the dispatcher after routing and before any
  manager is called. Denied operations never reach the manager. Client
  requests stay fail-closed as described in
  [Behaviour changes for asynchronous node managers](../2.0.3/node-managers.md#behaviour-changes-for-asynchronous-node-managers); internal calls
  without a session, identity or channel are not checked.
- A Call is routed by its `ObjectId`. A manager no longer sees calls on
  objects owned by another manager (for example namespace 0 objects such as
  `Server`), so it cannot intercept them.
- A Call whose `ObjectId` is not an Object or ObjectType fails with
  `Bad_NodeIdInvalid` (OPC 10000-4 Table 61; it was `Bad_MethodInvalid`). A
  Call with an ObjectType as `ObjectId` can only call a Method of the type
  without a ModellingRule; calling an instance declaration on the type fails
  with `Bad_MethodInvalid` (Table 59) instead of running the declaration's
  handler.
- Managers that own operations of the same request run concurrently. This now
  includes Browse and TranslateBrowsePaths: a manager can be browsed for one
  node while another manager is browsed for a different node of the request.
  Node management calls the managers one after the other.
- ConditionRefresh is no longer a broadcast. A manager receives only the items
  on its own notifiers and the all-events items bound to it, and is not called
  when there are none. A manager that reported conditions for items of another
  manager's notifier has to report them through its own notifier or through an
  all-events item on the Server object.
- The continuation point a manager returned from `BrowseAsync` could be a
  different object than the one it was given. The position now stays in
  `operation.ContinuationPoint` (`Index`, `Data`).
- A Browse operation a manager leaves alone fails with `Bad_NodeIdUnknown`.
  In 2.0 a manager that returned `null` without adding references answered
  with an empty result; call `operation.Complete()` for that.
- A manager without event sources leaves an all-events operation alone.
  This is `Bad_NotSupported` for the binding, which the server treats as "no
  events from this manager", not as a failure of the monitored item.
- The items of AddNodes, DeleteNodes, AddReferences and DeleteReferences that
  do not depend on each other are passed together. The inverse references of a
  batch are therefore added after all of its source references, not directly
  after each. The results are the same as for one item after the other.
- AddNodes nests nodes at most 256 levels deep within a node manager and answers
  deeper ones with `Bad_ReferenceNotAllowed`. Set `MaxAddNodesDepth` to change
  the limit, or to 0 to remove it (see
  [NodeManagement](../../NodeManagement.md#nesting-depth-of-added-nodes)).
- A variable has exactly one value source. Code that set a read slot and
  relied on a second, async slot taking precedence must pick one source.
- The InstrumentRange check also applies to writes of nodes that a manager
  resolves through `ValidateNodeAsync` (it used to apply to in-memory nodes
  only).
- The synchronous `NodeState.ReadAttribute` and `WriteAttribute` overloads run
  node middleware, like the async attribute API.
- A synchronous `WriteValue` / `WriteAttribute` of a variable whose source does
  not complete synchronously returns `BadNotSupported` and does not commit the
  value later.
- A fluent `OnCall` on a program state machine cause method (Start, Halt, ...)
  or a condition method (Enable, Acknowledge, ...) replaces the built-in
  binding. A condition no longer reinstalls its built-in method bindings over
  an application binding (they used to share no slot with `OnCallWithResult`).
  A placeholder binding meant to be replaced the same way calls
  `MethodState.MarkOnCallAsDefault()`.
- A method that declares no `OutputArguments` returns no outputs unless its
  handler calls `MethodCall.SetUndeclaredOutputArguments`. Outputs past the
  declared count are dropped (this affects LADS and Vision handlers that used
  to append to a `List<Variant>`).
- A variable whose source has no writer (`CallbackValueSource` without a write
  callback, `ExternalValueSource { Writable = false }`) stores written values,
  as a variable with only a read handler did in 2.0. To make it read-only,
  restrict the access level, override `ValidateValueWrite` or add write
  middleware. Each such stored write is logged at Debug level, to catch a
  forgotten write binding.
- A value read whose source reports a Bad result keeps the source timestamp
  the source returned.
- `IMasterNodeManager` declares `RegisterNamespaceManagerAsync` and
  `UnregisterNamespaceManagerAsync`. They were extension methods that called
  the stack's `MasterNodeManager` and fell back to the synchronous methods for
  any other implementation. A custom `IMasterNodeManager` implements them; one
  without lifecycle publications can call `RegisterNamespaceManager` /
  `UnregisterNamespaceManager` and complete synchronously.
- A server whose master is a custom `IMasterNodeManager` (not the stack's
  `MasterNodeManager` or a class derived from it) has no managed-node
  reservation table, no source-generation routing for monitored items and
  events, and no history continuation admission. Node managers fall back to
  the public `IMasterNodeManager` members (`AddReferencesAsync`,
  `RemoveReferencesAsync`, `GetManagerHandleAsync`, `SessionActivatedAsync`).
- A class derived from `MasterNodeManager` that neither overrides
  `SessionActivatedAsync` nor reimplements `IMasterNodeManager.SessionActivatedAsync`
  gets the same per-generation session activation callbacks as
  `MasterNodeManager` itself.
- A `Browse` with a View returns only the References whose target is in the View,
  and fails with `Bad_NodeNotInView` for a node outside it. `AsyncCustomNodeManager`
  used to ignore the View. A node is in the View when hierarchical References lead
  from the View node to it; a node needs the inverse Reference to its parent for
  this, unless the View node (or a child of it) references the node directly.
  Only references that a node holds in memory are followed, not those its browser
  fetches from an underlying system. What one page of a `Browse` finds out about the
  View is reused for the pages read with `BrowseNext`, so a View that changes in
  between may be reflected only in part; start a new `Browse` to see the change.
  Overrides of `IsNodeInView` and `IsReferenceInView` can restrict the View further.
