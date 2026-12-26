<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# SiteCompositionServer

A supervisory OPC UA server that owns **no devices** and publishes a site
stage with slots for explicitly selected Objects on other servers.

This is the SCADA-level counterpart to a device server. Where
[`PumpDeviceIntegrationServer`](../../Di/PumpDeviceIntegrationServer) and
[`GeneratorServer`](../GeneratorServer) each
publish their own machines and their own twin, this server publishes a *site* and
says which server owns what.

## What it demonstrates

```mermaid
flowchart TD
  C["Opc.Ua.OpenUsd.Connector<br/>--federate"]
  S["SiteCompositionServer<br/>site shell + camera<br/>owns no devices"]
  P["PumpDeviceIntegrationServer<br/>pumps"]
  G["GeneratorServer<br/>generator sets"]

  C -->|"primary session"| S
  S -.->|"application URI + qualified Object ID"| P
  S -.->|"application URI + qualified Object ID"| G
  C ==>|"authenticated session"| P
  C ==>|"authenticated session"| G

  C --> STAGE[["site stage + admitted root telemetry"]]
```

Each configured slot declares one `One`/`Child` binding for a remote Object.
`ComponentServerUri` identifies the OPC UA application, `ComponentExpandedNodeId`
identifies the Object by namespace URI and identifier, and `ComponentEndpointUrl`
is only a connection hint. The connector uses the selected Object's attached,
registered representation, not every representation on the server.

## Running it

Browse the device servers for the two Object IDs and write them as `nsu=…;s=…`
or `nsu=…;i=…` ExpandedNodeIds. Provide a connector PKI directory containing the
verified server certificates under `trusted/certs`. The script starts the three
sample servers and opens the viewer with those inputs:

```powershell
pwsh samples\OpenUsd\SiteCompositionServer\run-site-composition-demo.ps1 `
    -PumpComponent $pumpObjectId -GeneratorComponent $generatorObjectId -ConnectorPkiPath $pki
```

Use `-Renderer D3D12`, `-PumpCount`, `-GeneratorCount`, or `-Keep` to override
the defaults. `-ViewerBundlePath` can point at an already published connector
and viewport directory.

For a manual run, pass `--pump-server`, `--pump-server-uri`, and
`--pump-component` to the site server to configure the pump slot, and use the
corresponding `--generator-*` options for the generator slot. Omit all three
options for an unused slot. Pass `--federate --view --pki <directory>` to the
connector. `--insecure` is not compatible with `--federate`.

## Why `--federate` is opt-in

The client library does not follow endpoint hints unless configured with a
remote session factory. The CLI enables that factory only with `--federate`.
Each remote server must be independently trusted; `--trust-server` applies only
to the primary server. An unavailable or mismatched peer is skipped without
authoring its component.

## What lands where

Supported static Child placements author root telemetry at `/Site/PumpHall` or
`/Site/Powerhouse`, not at the remote representation's original path. This
mode does not import remote geometry, descendant bindings, asset arcs, or
dynamic components. The stock device scenes include those features, so the
site no longer renders all of their machines automatically. The site shell and
camera remain in `Site.usda`.

## Files

| File | Purpose |
|---|---|
| `SiteNodeManager.cs` | Site topology, OpenUSD facility, cross-server component bindings |
| `Assets/Site.usda` | Ground, building slabs, lighting, control-room camera — deliberately no machine geometry |
| `Program.cs` | Host wiring and endpoint arguments |

## See also

- [OpenUSD bindings](../../../docs/OpenUsd.md)
- [`GeneratorServer`](../GeneratorServer)
- [`PumpDeviceIntegrationServer`](../../Di/PumpDeviceIntegrationServer)
