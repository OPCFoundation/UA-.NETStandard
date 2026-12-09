<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Migrating to 2.1

Version **2.1** removes APIs deprecated in 2.0.3 and changes the node manager
service contract. Migrate to the latest 2.0.x first and clear its `UA0031`
warnings ([`../2.0.3/`](../2.0.3/README.md)), then follow these documents.

## Migration sub-doc index

| When you hit… | Read |
| --- | --- |
| `CustomNodeManager2`, `INodeManager`, `INodeManagerFactory`, `AddSyncNodeManager`, `SyncNodeManager` not found | [`node-managers.md`](node-managers.md#removed-synchronous-api) |
| `CS0115` on an override of `ReadAsync`, `WriteAsync`, `CallAsync`, `HistoryReadAsync`, `HistoryUpdateAsync` or a monitored-item method of a node manager | [`node-managers.md`](node-managers.md#new-service-method-signatures) |
| `Processed` not found on `ReadValueId`, `WriteValue`, `CallMethodRequest`, `HistoryReadValueId`, `HistoryUpdateDetails`, `MonitoredItemCreateRequest`, `MonitoredItemModifyRequest`; `ReadValueId.Handle` not found | [`node-managers.md`](node-managers.md#removed-claim-protocol) |
| `CS0508` or `CS1503` on `object` vs `NodeHandle`: an override of `GetManagerHandleAsync`, `GetNodeMetadataAsync`, `IsHandleInNamespace` or another method that takes a node manager handle | [`node-managers.md`](node-managers.md#handles-are-typed) |
| `CS0672` or `CS0618` on `MasterNodeManager.GetManagerHandleAsync(OperationContext?, NodeId, CancellationToken)`, or a derived master's lookup override that service dispatch no longer calls | [`MigrationGuide.md`](../../MigrationGuide.md#custom-handle-lookup-on-the-master-node-manager) |

## All sub-documents

- [`node-managers.md`](node-managers.md) — The synchronous node manager API is removed and node managers receive only their own routed operations (issue #4735)

## See also

- [Migrating to 2.0.3](../2.0.3/README.md)
- [Migration Guide landing page](../../MigrationGuide.md)
- [Node Managers](../../NodeManagers.md)
