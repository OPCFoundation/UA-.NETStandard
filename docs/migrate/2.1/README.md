<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Migrating to 2.1

Version **2.1** removes the API that 2.0.x marks `[Obsolete]`, changes the
node manager service contract and gives each variable one value source and
each method one call binding. Migrate to the latest 2.0.x first and clear its
obsolete warnings, including `UA0031` ([`../2.0.3/`](../2.0.3/README.md)).
Then use the index below to go from a compiler error to the section that
fixes it. The [Migration Guide](../../MigrationGuide.md#migrating-from-20-to-21)
has the complete list of changes.

## Migration sub-doc index

| When you hit… | Read |
| --- | --- |
| A member that 2.0.x marked `[Obsolete]` is not found (`NodeId(string)`, `Variant(object)`, `DataValue.Value`, `Utils.Trace`, `HiResClock`, `ApplicationConfiguration.Load`, `DefaultSubscription`, …) | [Removed obsolete API](../../MigrationGuide.md#removed-obsolete-api) |
| `CustomNodeManager2`, `INodeManager`, `INodeManagerFactory`, `AddSyncNodeManager`, `SyncNodeManager` not found | [`node-managers.md`](node-managers.md#removed-synchronous-api) |
| `CS0115` on an override of `ReadAsync`, `WriteAsync`, `CallAsync`, `HistoryReadAsync`, `HistoryUpdateAsync` or a monitored-item method of a node manager | [`node-managers.md`](node-managers.md#new-service-method-signatures) |
| `Processed` not found on `ReadValueId`, `WriteValue`, `CallMethodRequest`, `HistoryReadValueId`, `HistoryUpdateDetails`, `MonitoredItemCreateRequest`, `MonitoredItemModifyRequest`; `ReadValueId.Handle` not found | [`node-managers.md`](node-managers.md#removed-claim-protocol) |
| `CS0508` or `CS1503` on `object` vs `NodeHandle`: an override of `GetManagerHandleAsync`, `GetNodeMetadataAsync`, `IsHandleInNamespace` or another method that takes a node manager handle | [`node-managers.md`](node-managers.md#handles-are-typed) |
| `OnSimpleReadValue`, `OnSimpleWriteValue`, `OnReadValue`, `OnWriteValue` (or `…Async`), `NodeValueSimpleEventHandler` not found on a variable | [`node-managers.md`](node-managers.md#old-slot-to-new-source) |
| `OnCallMethod`, `OnCallMethod2`, `OnCallMethod2Async`, `OnCallMethodWithResultAsync` not found; `CS1593` or `CS1661` on the generated `OnCall` of a method state; `OnCallAsync` not found | [`node-managers.md`](node-managers.md#old-method-slot-to-new-binding) |
| `CS1503` from `NodeCallbackContext` to `ISystemContext` in a value or method callback | [`node-managers.md`](node-managers.md#typed-callback-context) |
| `UA0032` (or `CS0618` on .NET Framework) on `AddPredefinedNodeAsync`, `AddNodeAsync`, `CreateNodeAsync`, `DeleteNodeAsync`, `AddNode`, `ReplacePredefinedInstanceSubtypeAsync` or `SetNamespaces`; `UA0033` or `CS0115` / `CS0506` on an override of `LoadPredefinedNodesAsync`, `CreateAddressSpaceAsync` or `AddBehaviourToPredefinedNodeAsync`; `UA0034` | [`node-managers.md`](node-managers.md#obsolete-forwarders-and-analyzer-rules) |
| `CS0535`, `CS0115` or `CS1503` between `IDictionary<NodeId, IList<IReference>>` and `ExternalReferences` on `CreateAddressSpaceAsync` or `AddReferencesAsync`; `CS0618` on `MasterNodeManager.CreateExternalReference` | [`node-managers.md`](node-managers.md#references-across-node-managers) |
| `CoreNodeManager`, `DiagnosticsNodeManager`, `ConfigurationNodeManager` or their interfaces not found; `CreateCoreNodeManager` not found | [One ServerNodeManager](../../MigrationGuide.md#one-servernodemanager-replaces-the-system-node-managers) |
| `CS0672` or `CS0618` on `MasterNodeManager.GetManagerHandleAsync(OperationContext?, NodeId, CancellationToken)`, or a derived master's lookup override that service dispatch no longer calls | [Custom handle lookup](../../MigrationGuide.md#custom-handle-lookup-on-the-master-node-manager) |
| `CS0115` on `override CreateSessionManager` / `CreateSubscriptionManager` / `CreateRoleManager` or another `StandardServer.Create…` method; `DependencyInjectionStandardServer` or `ReverseConnectServer` not found | [Server components and reverse connect](../../MigrationGuide.md#server-components-and-reverse-connect) |
| `new MonitoredItem(...)` fails; `IDataChangeMonitoredItem2`, `IInitialValueMonitoredItem` not found; `QueueValue` / `QueueEvent` not found on `MonitoredItem` | [Server monitored items](../../MigrationGuide.md#server-monitored-items) |
| `NodeManagerRegistration`, `INodeManagerCallbackLifecycle`, `NodeManagerDecisionContext` or a `NodeManagerCleanup…` type is inaccessible | [NodeManager lifecycle public surface](../../MigrationGuide.md#nodemanager-lifecycle-public-surface-in-21) |
| `ParsedIndexRange` not found on `ReadValueId` / `WriteValue`; `CS1612` or `CS0037` on a `ReadValueId` / `WriteValue` element or `null` | [Value-type ReadValueId and WriteValue](../../MigrationGuide.md#value-type-readvalueid-and-writevalue-in-21) |
| `CS0535` or `CS1503` between `IServerInternal` and `INodeProviderContext` on `IAsyncNodeManagerFactory.CreateAsync` or a node manager constructor; `Server` not found on a node manager (or resolving to a `…Server` namespace) | [`node-managers.md`](node-managers.md#provider-context) |
| `CS0535`: `IServerContext.TimeProvider` is not implemented; a `NullReferenceException` or a strict-mock failure on `TimeProvider` in a test that mocks the server | [`node-managers.md`](node-managers.md#the-server-clock) |
| `CS0618`: `ITimeProviderProvider` is obsolete | [`node-managers.md`](node-managers.md#the-server-clock) |
| `CS0535`: `NodeIdFactory`, `DetectNodeIdCollisions`, `HistorianRegistry` or `AliasNameStoreRegistry` of `IServerInternal` is not implemented; a `NullReferenceException` or an `ArgumentNullException` for `servingRegistry` in a test that mocks the server | [`node-managers.md`](node-managers.md#registries-and-the-nodeid-factory-on-the-server) |

## All sub-documents

- [`node-managers.md`](node-managers.md) — The synchronous node manager API
  is removed, node managers receive only their own routed operations, and
  variables and methods have one value source and one call binding (issue
  #4735)

## See also

- [Migrating to 2.0.3](../2.0.3/README.md)
- [Migration Guide landing page](../../MigrationGuide.md)
- [Node Managers](../../NodeManagers.md)
