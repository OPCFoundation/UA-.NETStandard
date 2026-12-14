<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Version comparison harness

`VersionCompare` runs one workload against one stack version. It is built once per version
from that version's NuGet packages (or from the sources of another checkout), so released
versions can be compared on the same machine, runtime and configuration. The results are
published in [docs/Performance.md](../../docs/Performance.md).

The 1.5 and 2.0 stacks share assembly names, so every version is its own build and every run
is its own pair of processes: the harness starts the Quickstarts `ReferenceServer` of its
build as a child process and drives the load from the parent process, which is the measured
client. Only API that 1.5.378 and every 2.0.x release share is used; the few differences
(collection types, the subscription constructor) are behind the `UA15` symbol.

The project does not chain to the repository build settings (see `Directory.Build.props`)
and is not part of `UA.slnx`.

## Build

Each build goes to its own folder. Build released versions from NuGet:

```powershell
cd perf/VersionCompare
foreach ($v in '1.5.378.196', '2.0.0', '2.0.1', '2.0.2', '2.0.3') {
    dotnet build -c Release -p:UaVersion=$v -p:BaseIntermediateOutputPath=obj/$v/ -o C:\uavc\bin\$v
}
```

Build an unreleased version from the sources of another checkout (here the `release/2.0`
branch, 2.0.4) with `-p:UaSource`. Do not pass `-o` with `UaSource`: the referenced projects
are multi-targeted and would overwrite each other's assemblies in one output folder. Copy the
output instead:

```powershell
git worktree add --detach C:\ua204 origin/release/2.0
dotnet build -c Release -p:UaSource=C:\ua204 -p:UaVersion=2.0.4 -p:BaseIntermediateOutputPath=obj/2.0.4/
Copy-Item -Recurse bin\Release\net10.0 C:\uavc\bin\2.0.4
```

Use short output paths of the same shape for every version: a long path measurably slowed
connection setup in earlier comparisons.

The harness targets `net10.0` with `RollForward` `Major`: every version runs on the newest
installed .NET 10 runtime, even where a newer major version is installed. To compare on
another runtime, set `DOTNET_ROLL_FORWARD` (for example `LatestMajor`) for both processes;
the `runtime` field of each result records which runtime ran it.

## Run one scenario

```powershell
$env:DOTNET_gcServer = '1'; $env:SERVER_DOTNET_gcServer = '1'
$env:DOTNET_PROCESSOR_COUNT = '16'; $env:SERVER_DOTNET_PROCESSOR_COUNT = '8'
C:\uavc\bin\2.0.3\VersionCompare.exe run --scenario read --sessions 20 --nodes 100 `
    --server-affinity FF --client-affinity FFFF00
```

| Option | Default | Meaning |
|---|---|---|
| `--scenario` | `read` | `read` and `write` (`--nodes` Int32 values of the reference server's `Scalar_Static_Mass_Int32` folder per request), `browse` (the Server object, all hierarchical references), `sub` (see below), `call` (every session calls the standard `Server.GetMonitoredItems` method on a subscription of its own with `--nodes` items), `monitor` (every session creates `--nodes` monitored items in one CreateMonitoredItems request and deletes them again; an operation is one item) or `connect` (`--workers` loops of CreateSession, ActivateSession, CloseSession). |
| `--sessions` | 20 | Sessions, each with one request in flight (closed loop). |
| `--nodes` | 100 | Values per Read or Write, or monitored items per subscription. |
| `--security` | `none` | `none`, or `encrypt` (Basic256Sha256 SignAndEncrypt). |
| `--workers` | 8 | Concurrent connect loops (`connect`). |
| `--write-interval`, `--pub`, `--queue-size` | 20, 100, 10 | `sub`: every session has one subscription monitoring the same `--nodes` values (sampling interval 0, publishing interval `--pub` ms). One extra writer session changes all of them every `--write-interval` ms, so the offered rate is sessions × nodes × 1000 / interval notifications per second. |
| `--writers`, `--sampling` | 1, 0 | `sub`: writer sessions (each writes all values), and the requested sampling interval in ms. With `--sampling` above 0 the server samples every item at that interval, and the offered rate is sessions × nodes × 1000 / sampling. |
| `--warmup`, `--duration` | 5, 10 | Warm-up and measurement window in seconds. |
| `--server-affinity`, `--client-affinity` | all | Hexadecimal processor masks (Windows). Set `SERVER_DOTNET_PROCESSOR_COUNT` and `DOTNET_PROCESSOR_COUNT` to match, so each runtime sizes its thread pool and GC heaps for its processors. |
| `--server-exe` | this build | Run the server of another build, to pair a client version with a server version. |
| `--out` | | Append the JSON result line to this file. |
| `--name`, `--label` | scenario, stack version | Names in the result. |

Environment variables prefixed `SERVER_` are passed to the server child without the prefix.

The server child writes `false` to the reference server's `Scalar_Simulation_Enabled` before
the load starts (every version runs that simulation), disables the 2.0.x connection rate
limiter, and lets the single client process use the whole request queue
(`ResourceIsolationOptions.DefaultOwnerShare = 1`): all workload sessions come from one
process on one machine, which 2.0.x resource isolation would otherwise treat as one owner.
Both are set by reflection only where the property exists. Every version uses one RSA
application certificate (the 2.0 default set adds four ECC certificates).

## Run the matrix

`run.ps1` runs every scenario in `scenarios.txt` against every build, interleaved: each round
runs each scenario once per version and rotates the version order, so slow drift of the
machine spreads over all versions. It sums the CPU time of foreign processes (test hosts,
builds, other harnesses) during every run and repeats a run during which they used more than
`-MaxForeignCores`.

```powershell
$bins = @{}
foreach ($v in '1.5.378.196', '2.0.0', '2.0.1', '2.0.2', '2.0.3', '2.0.4') { $bins[$v] = "C:\uavc\bin\$v" }
& ./run.ps1 -Bins $bins -Out C:\uavc\results\matrix.jsonl -Rounds 3
& ./summary.ps1 -In C:\uavc\results\matrix.jsonl -Json C:\uavc\results\summary.json
```

Invoke the scripts with `&` from PowerShell: `pwsh -File` passes a hashtable or array
parameter as a single string.

## Result fields

| Field | Meaning |
|---|---|
| `label`, `stack`, `runtime` | The version label, the stack's assembly version and the .NET runtime of the client. |
| `opsPerSec` | Completed requests (or connect cycles, or delivered notifications) per second in the window. |
| `offeredPerSec`, `changesPerSec`, `revisedSamplingMs` | `sub`: the nominal offered rate, the value changes the writers completed in the window times the sessions monitoring each value, and the sampling interval the server granted. A server that blocks the writer shows fewer changes than offered. |
| `p50Ms`, `p99Ms` | Client-observed latency per request (not measured for `sub`). |
| `serverCpuUsPerOp`, `serverBytesPerOp` | CPU time and managed allocation of the server process in the window, divided by the operations. Include timers and background work. |
| `serverCores`, `serverGcPausePct` | Server CPU in cores and the share of the window the server spent in GC pauses. |
| `clientCpuUsPerOp`, `clientBytesPerOp` | The same for the client process. |
| `serverStartupMs` | Process start to the server reporting ready (includes JIT and certificate load; the certificate already exists). |
| `serverReadyWsMB`, `serverReadyPrivateMB` | Server working set and private bytes when ready, before any session. |
| `firstConnectMs` | GetEndpoints plus the first CreateSession/ActivateSession of the client process, cold. |

Allocated bytes per operation are deterministic and the most reliable signal on a shared
machine; throughput and latency depend on the load around the run.
