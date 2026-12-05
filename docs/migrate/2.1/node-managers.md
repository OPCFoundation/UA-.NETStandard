<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Node managers in 2.1

2.1 completes issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735) for
node managers. Two breaking changes come together:

1. The synchronous node manager API, deprecated in 2.0.3 (`UA0031`, see
   [`../2.0.3/node-managers.md`](../2.0.3/node-managers.md)), is removed.
2. Service dispatch routes each operation once to its owner. Node managers no
   longer receive the whole request and claim their items with a `Processed`
   flag; they receive only their own operations.

Node managers that derive from `AsyncCustomNodeManager`, `FluentNodeManagerBase`
or the `[NodeManager]` source generator and only override per-node hooks
usually need no change. Code that overrides the public service methods, or
implements `IAsyncNodeManager` directly, must move to the new signatures.

## Contents

- [Removed synchronous API](#removed-synchronous-api)
- [New service method signatures](#new-service-method-signatures)
- [Removed claim protocol](#removed-claim-protocol)
- [Handles are typed](#handles-are-typed)
- [Porting an override](#porting-an-override)
- [AsyncCustomNodeManager hooks](#asynccustomnodemanager-hooks)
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
`Request` (or `MonitoredItem`), `Handle` and `Node` (what routing resolved,
where applicable; see [Handles are typed](#handles-are-typed)), for Call the
resolved `Method`, the current outcome, and `SetResult` / `SetError` /
`SetFilterResult`. Browse, TranslateBrowsePaths, ConditionRefresh, event
subscriptions, `RestoreMonitoredItemsAsync` and node management keep their
signatures apart from the handle types (see [Handles are typed](#handles-are-typed)).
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

## Handles are typed

Node manager handles were `object` in 2.0; in 2.1 they are `NodeHandle`.

| 2.0 | 2.1 |
| --- | --- |
| `ValueTask<object?> GetManagerHandleAsync(NodeId, ct)` | `ValueTask<NodeHandle?> GetManagerHandleAsync(NodeId, ct)` |
| `IMasterNodeManager.GetManagerHandleAsync` returns `(object? handle, IAsyncNodeManager? nodeManager)` | returns `(NodeHandle? handle, IAsyncNodeManager? nodeManager)` |
| `object` handle parameter of `TranslateBrowsePathAsync`, `GetNodeMetadataAsync`, `DeleteReferenceAsync`, `IsNodeInViewAsync`, `GetPermissionMetadataAsync`, `SubscribeToEventsAsync` | `NodeHandle` |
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

## Behaviour changes

- Permissions are checked by the dispatcher after routing and before any
  manager is called. Denied operations never reach the manager. Client
  requests stay fail-closed as described in
  [Changes in 2.1](../2.0.3/node-managers.md#changes-in-21); internal calls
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
- Managers that own operations of the same request run concurrently.
