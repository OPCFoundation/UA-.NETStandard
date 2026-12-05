<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Node managers in 2.1

2.1 completes issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735) for
node managers. Three breaking changes come together:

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

Node managers that derive from `AsyncCustomNodeManager`, `FluentNodeManagerBase`
or the `[NodeManager]` source generator and only override per-node hooks
usually need no change. Code that overrides the public service methods, or
implements `IAsyncNodeManager` directly, must move to the new signatures.

## Contents

- [Removed synchronous API](#removed-synchronous-api)
- [New service method signatures](#new-service-method-signatures)
- [Removed claim protocol](#removed-claim-protocol)
- [Porting an override](#porting-an-override)
- [AsyncCustomNodeManager hooks](#asynccustomnodemanager-hooks)
- [Value sources and method binding](#value-sources-and-method-binding)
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

Each operation struct exposes `Index` (the position in the request),
`Request` (or `MonitoredItem`), `Handle` (what routing resolved, where
applicable), the current outcome, and `SetResult` / `SetError` /
`SetFilterResult`. Browse, TranslateBrowsePaths, ConditionRefresh, event
subscriptions, `RestoreMonitoredItemsAsync` and node management are unchanged.
See the [implementer contract](../../NodeManagers.md#implementer-contract).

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
- The per-method hook `CallAsync(ISystemContext, MethodState, …)` is
  unchanged.

## Value sources and method binding

`BaseVariableState.ValueSource` is the only place a variable's Value comes
from, and `MethodState.OnCall` the only binding of a method. Each is resolved
once per operation. See [Value sources](../../NodeManagers.md#value-sources)
for the full description.

### Old slot to new source

| 2.0 | 2.1 |
| --- | --- |
| `OnSimpleReadValue = H` (`ISystemContext, NodeState, ref Variant`) | `ValueSource = VariableValueSource.Callback(H)` with `ServiceResult H(NodeCallbackContext, BaseVariableState, ref Variant)` (`ValueReadHandler`) |
| `OnSimpleWriteValue = H` | `ValueSource = VariableValueSource.Callback(null, H)` (`ValueWriteHandler`; a changed `value` is stored) |
| read and write slots on one variable | one `VariableValueSource.Callback(read, write)` (assigning twice replaces the first) |
| `OnReadValue` / `OnReadValueAsync` (index range, encoding, status, timestamp) | `new CallbackValueSource(ValueReadCallback)`: `ValueTask<ValueReadResult>(NodeCallbackContext, BaseVariableState, ValueReadRequest)`; set `IndexRangeApplied` when the callback applied the range |
| `OnSimpleReadValueAsync` | `ValueReadCallback` returning `new ValueReadResult(value)` |
| `OnWriteValue` / `OnWriteValueAsync` | `new CallbackValueSource(read, ValueWriteCallback) { SupportsIndexRangeWrites = true }`: `ValueTask<AttributeWriteResult>(NodeCallbackContext, BaseVariableState, ValueWriteRequest)` |
| `OnSimpleWriteValueAsync` | `ValueWriteCallback` (index-range writes rejected with `Bad_WriteNotSupported`) |
| `AttributeReadResult`, `AttributeSimpleReadResult` | `ValueReadResult` (`ValueReadResult.FromError` for a bad result) |
| `CancellationToken` parameter of the async slots | `context.CancellationToken` |
| `x.OnReadValue -= H` / `= null` | `x.ValueSource = VariableValueSource.Stored` |
| a device or PLC behind many variables | `VariableValueSource.External(provider, address)`; `IExternalValueProvider.ReadAsync` receives all reads of a Read request for that provider in one call |
| overriding `ReadValueAttribute` / `WriteValueAttribute` (now sealed), `ValidateAsyncValueWrite` | override `ValidateValueWrite(ISystemContext, NumericRange, Variant)`, or node middleware |
| `NodeValueEventHandler`, `NodeValueSimpleEventHandler`, `NodeValue*EventHandlerAsync` | `ValueReadHandler`, `ValueWriteHandler`, `ValueReadCallback`, `ValueWriteCallback` |
| `BaseVariableTypeState.OnSimpleReadValue` / `OnSimpleWriteValue` | the stored value only |
| `IDiagnosticsNodeManager` callbacks typed `NodeValueSimpleEventHandler` | `DiagnosticsUpdateHandler` (same shape) |

A synchronous `ReadValue` / `WriteValue` call on a variable whose source
completes asynchronously returns `Bad_NotSupported` instead of blocking or
silently returning the stored value. Every service uses the asynchronous path.

### Old method slot to new binding

| 2.0 | 2.1 |
| --- | --- |
| `OnCallMethod`, `OnCallMethod2` (sync, `List<Variant>` outputs) | `OnCall = MethodCall.FromSync((context, call) => ...)`; outputs are `call.OutputArguments[i] = ...` (pre-sized, never `Add`), the object is `call.ObjectId` |
| `OnCallMethod2Async` | `OnCall = async (context, call) => ...` (`MethodCallHandler`) |
| `OnCallMethodWithResultAsync`, fluent `OnCallWithResult` | `OnCall = async (context, call) => call.Complete(await InvokeAsync(...))` |
| generated `x.OnCall` (sync, `ref` outputs) + `x.OnCallAsync` | generated typed `x.OnCall`: `ValueTask<XMethodStateResult>(NodeCallbackContext, XMethodState, NodeId objectId, inputs...)`; outputs are properties of the result, and a `ServiceResult` / `StatusCode` converts to it |
| `GenericMethodCalledEventHandler*`, `MethodCalledWithResultEventHandlerAsync` | `MethodCallHandler` |
| sync `MethodState.Call(...)` | `await MethodState.CallAsync(...)` |

`OnCallValidationFailedAsync`, `OnReadExecutable` and `OnReadUserExecutable`
are unchanged.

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

### Fluent API

`INodeBuilder` has `OnRead(ValueReadHandler)`, `OnRead(ValueReadCallback)`,
`OnWrite(ValueWriteHandler)`, `OnWrite(ValueWriteCallback)`,
`WithValueSource(VariableValueSource)`, `OnCall(MethodCallHandler)` and
`UseMiddleware(AttributeMiddleware)`. One `OnRead` and one `OnWrite` combine
into one callback source; a second read, write or source on the same node
throws `Bad_ConfigurationError`. Lambdas change their parameter types:
`.OnRead((ISystemContext c, NodeState n, ref Variant v) => ...)` becomes
`.OnRead((NodeCallbackContext c, BaseVariableState n, ref Variant v) => ...)`.
The typed `IVariableBuilder<T>` getters and setters that took an
`ISystemContext` take a `NodeCallbackContext`. Generated typed `OnCall`
wrappers are unchanged for callers.

## Behaviour changes

- Permissions are checked by the dispatcher after routing and before any
  manager is called. Denied operations never reach the manager. Client
  requests stay fail-closed as described in
  [Changes in 2.1](../2.0.3/node-managers.md#changes-in-21); internal calls
  without a session, identity or channel are not checked.
- A Call is routed by its `ObjectId`. A manager no longer sees calls on
  objects owned by another manager (for example namespace 0 objects such as
  `Server`), so it cannot intercept them.
- Managers that own operations of the same request run concurrently.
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
  handler calls `MethodCall.SetUndeclaredOutputArguments`.
- A value read whose source reports a Bad result keeps the source timestamp
  the source returned.
