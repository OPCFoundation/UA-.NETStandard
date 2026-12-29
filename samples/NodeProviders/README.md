<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Node provider samples

[NodeProviderServer](NodeProviderServer/) is a Generic Host server that shows the
records of a plain data store as nodes with a raw `INodeProvider`. No node object
exists for them: every answer is computed from the NodeId and the store. Use this
tier for nodes that live in another system; for nodes in memory use a fluent node
manager. See [Provider tiers](../../docs/NodeManagers.md#provider-tiers).

| File | Contents |
| --- | --- |
| [Program.cs](NodeProviderServer/Program.cs) | Configures the server and registers the provider with `NodeProviders.CreateFactory`. |
| [WarehouseNodeProvider.cs](NodeProviderServer/WarehouseNodeProvider.cs) | The provider: resolves NodeIds, describes nodes and their references, reads values. Implements the write and call capabilities. |
| [WarehouseStore.cs](NodeProviderServer/WarehouseStore.cs) | The backend, plain records without OPC UA types. |

## Address space

```text
Objects
└── Warehouse                    ns=<urn:opcfoundation.org:samples:Warehouse>;s=Warehouse
    ├── A-100                    one object per article: A-100, A-200, B-100
    │   ├── Price                read-only
    │   ├── Stock                writable
    │   └── Withdraw(Quantity) → Remaining
    └── ...
```

The provider only reads values. The host answers the other attributes from the
metadata and samples the nodes for data change monitored items, so clients can
subscribe to `Stock` and `Price`. A backend that reports its changes would implement
`IMonitoringNodeProvider` instead.

## Run

From the repository root:

```powershell
dotnet run --project samples\NodeProviders\NodeProviderServer\NodeProviderServer.csproj -f net10.0
```

The default endpoint is `opc.tcp://localhost:62546/NodeProviderServer`; `--port`
changes the port. The sample accepts untrusted application certificates and lets
anonymous users write and call. Replace both settings before adapting it for a
deployment.
