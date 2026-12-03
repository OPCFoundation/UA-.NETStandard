<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Small-application footprint probes

Measures what a small OPC UA application pays before it does any work: server start-up, time to the
first session, client connect time, memory, threads and idle CPU. The probes are compared against
equivalent open62541 programs. Not part of the product.

- `SmallServer`: a hosted server with namespace 0 only and the None and RSA policies. It prints phase times
  (ms since process start). Reads `stats` / `gc` on stdin and prints runtime counters.
- `SmallClient`: discovers, connects, reads, subscribes to 10 items, waits for the first data change and
  closes. It prints phase times and a `stats` line.
- `run.ps1`: runs the `server`, `client` and `memory` parts for each kind (`net`, `o6`), cold and warm.
- `summary.ps1`: prints medians and ranges for result files.
- `jit-summary.ps1`: groups the methods JIT-compiled during start-up and the first session.

## Build variants

Publish to short paths (long worktree paths skew timings), for example under `C:\smallfp`:

```powershell
dotnet publish perf/SmallFootprint/SmallServer/SmallServer.csproj -c Release -f net10.0 -r win-x64 -o C:\smallfp\netsrv
dotnet publish perf/SmallFootprint/SmallServer/SmallServer.csproj -c Release -f net10.0 -r win-x64 -p:PublishReadyToRun=true -o C:\smallfp\netsrv-r2r
dotnet publish perf/SmallFootprint/SmallServer/SmallServer.csproj -c Release -f net10.0 -r win-x64 -p:SmallAot=true -o C:\smallfp\netsrv-aot
```

The client builds the same way, into the `netcli*` folders. `-p:SmallAot=true` turns on PublishAot for
the probe project only. Passing `PublishAot` on the command line fails on the net48 builds of the
referenced libraries. On Windows, NativeAOT needs the Visual Studio C++ build tools and a Windows SDK,
and the Visual Studio Installer folder must be on `PATH` (the linker lookup calls `vswhere.exe`).

The open62541 probes (`small_server.c`, `small_client.c`) are not in this repository. Place them in
`C:\smallfp\o6`.

## Running

Call the script with `&`. `pwsh -File` passes `-Kinds net,o6` as a single string.

```powershell
& perf/SmallFootprint/run.ps1 -Reps 8 -Kinds net,o6 -Parts server,client -NetSuffix -aot -Out C:\smallfp\runs\aot.txt
& perf/SmallFootprint/summary.ps1 -Files C:\smallfp\runs\aot.txt
```

On Windows a refused loopback connect costs about 2 s. The runner therefore waits for the listening
port before it starts the first probe client.
