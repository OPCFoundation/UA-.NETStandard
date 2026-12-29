<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OpenUSD samples

Runnable samples that publish OpenUSD representations from OPC UA servers.

| Sample | What it is | What it shows |
|---|---|---|
| [`GeneratorServer`](GeneratorServer) | A server for simulated generating sets | Generators companion modelling, datasheet-driven simulation, and one independent OpenUSD twin per configured set |
| [`SiteCompositionServer`](SiteCompositionServer) | A supervisory server composing remote machines | Cross-server federation of the pump and generator twins into one live site |

Run the complete site demo with:

```powershell
pwsh samples/OpenUsd/SiteCompositionServer/run-site-composition-demo.ps1
```

See [OpenUSD](../../docs/OpenUsd.md) for the binding model, connector tool and viewport.

## Host an embedded stage

The pump, generator, site, robot, intent and bin-picking servers share
[`SampleOpenUsdStage`](Shared/SampleOpenUsdStage.cs). Each sample lists its
root layer first, then its referenced layers and their direct dependencies.
For example, the [pump server](../Di/PumpDeviceIntegrationServer/OpenUsdRepresentation.cs)
registers its native Registry owner **before** the manager that publishes the stage:

```csharp
server.AddPumpOpenUsd()
    .AddNodeManager<PumpNodeManagerFactory>();
```

The provider admits only the sample's group and exact embedded bytes. It creates
a private file-backed journal for each run beside the executable and deletes it
on shutdown. A production host should retain its own Registry store and define
its own admission policy. Missing layers and failed admissions stop publication
and propagate to server startup.

Browse `Server/OpenUSD/Stages/PlantStage` to find the `Assets` folder and
`ClosureManifest`. The viewer can open, read and close `Plant.usda` and
`pump.usda` without permission to write to the files or operate the pump.
