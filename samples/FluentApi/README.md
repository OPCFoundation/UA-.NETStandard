<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Fluent API samples

| Folder | Contents |
| --- | --- |
| [BasicFluentApiServer](BasicFluentApiServer/) | A Generic Host server whose nodes are authored with the fluent builder, without a node manager class: `Program.cs` passes `BasicFluentNodes.Build` to `AddNodeManager(namespaceUri, build)`. |

See [Dependency injection](../../docs/DependencyInjection.md) and
[Node managers](../../docs/NodeManagers.md) for the hosting and address-space APIs.

## Run

From the repository root:

```powershell
dotnet run --project samples\FluentApi\BasicFluentApiServer\BasicFluentApiServer.csproj -f net10.0
```

The default endpoint is `opc.tcp://localhost:62542/BasicFluentApiServer`;
`--port` changes the port. The sample automatically accepts untrusted application
certificates for local testing. Replace that setting with explicit trust
configuration before adapting it for a deployment.
