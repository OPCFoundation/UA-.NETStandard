<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Performance tooling

Tools for measuring server and client latency, throughput and GC cost under load. They are not
part of the product build (not in `UA.slnx`) and target `net10.0` and `net11.0` (build one with `CustomTestTarget`). The server child runs on the same runtime as the harness, so the two builds compare the runtimes.

| Path | Purpose |
|---|---|
| `ServerLoadHarness/` | Starts a reference server in a child process and drives load against it from the parent process, which is also the measured client. |
| `VersionCompare/` | One workload built against each released version (NuGet packages, or another checkout's sources), for comparing versions; see [VersionCompare/README.md](VersionCompare/README.md) and the results in [docs/Performance.md](../docs/Performance.md). |
| `regression/` | Nightly load floors: delivered %, server bytes per operation and rate ratios checked against fixed bounds; see [regression/README.md](regression/README.md). |
| `TraceAnalyzer/` | Aggregates the `dotnet-trace` files the harness records (CPU, allocations, lock contention, garbage collections). |
| `ab.sh`, `ab-summary.ps1` | Paired A/B runs of two harness builds, with per-round results and a median and range summary. |
| `variants.sh`, `variants-summary.ps1` | Paired runs of one build under several configurations (GC mode, affinity), and the median and range summary. |
| `benchmarks/` | The variant and scenario files of the published tables in [docs/Benchmarks.md](../docs/Benchmarks.md#reproducing-the-results). |
| `server-scenarios.txt`, `client-scenarios.txt` | The scenario lists used for the server and client comparisons. |

The server runs in its own process, so the server-side numbers (CPU, allocated bytes, GC count
and pause time, `Monitor.LockContentionCount`) exclude the load generator, and the same
counters taken in the parent process measure the client stack without the server. The NUnit
`LoadTest` fixture in `tests/Opc.Ua.Sessions.Tests` checks correctness under load and logs its rates (`load-metric:` lines); this
harness measures it, and [regression/](regression/README.md) checks the measurements nightly.

- [Build](#build)
- [Run](#run): `ServerLoadHarness run` scenarios and options
- [Complex type discovery and reads](#complex-type-discovery-and-reads): cold sessions, warmed reads and explicit resolution
- [External benchmark workers](#external-benchmark-workers): `native-read`, `native-counters`,
  [steady-state parameters](#steady-state-parameters)
- [Analyse a trace](#analyse-a-trace): `TraceAnalyzer` modes for CPU, allocations, lock
  contention, GC, suspensions and thread scheduling
- [A/B comparison](#ab-comparison): `ab.sh`, `ab-summary.ps1`
- [Configuration comparison](#configuration-comparison): `variants.sh`, `variants-summary.ps1`
- [Measurement method](#measurement-method): [run record](#run-record),
  [reading the result block](#reading-the-result-block), [artifacts](#artifacts)

Current results and the recommended server baseline are in
[docs/Benchmarks.md](../docs/Benchmarks.md#server-request-throughput); the runtime settings
are described in [docs/ServerScalability.md](../docs/ServerScalability.md#runtime-and-host-settings).

## Build

```bash
CustomTestTarget=net10.0 dotnet build perf/ServerLoadHarness -c Release
CustomTestTarget=net11.0 dotnet build perf/ServerLoadHarness -c Release
dotnet build perf/TraceAnalyzer -c Release
dotnet tool install -g dotnet-trace
```

## Run

```bash
perf/ServerLoadHarness/bin/Release/net10.0/ServerLoadHarness.exe run --scenario read --nodes 100 --sessions 20 --duration 15 --warmup 8
```

| Option | Default | Meaning |
|---|---|---|
| `--scenario` | `read` | `read`, `write`, [`complex-load`/`complex-read`](#complex-type-discovery-and-reads), `browse` (Server object), `translate` (`--nodes` TranslateBrowsePaths of Server/ServerStatus/CurrentTime per request), `call` (`--nodes` calls of the reference server's `Methods_Void` per request), `churn` (CreateMonitoredItems plus DeleteMonitoredItems of `--nodes` items on one subscription per session), `sub` (data-change subscriptions plus writers), `events` (event subscriptions on the Server object, events reported by the server), `counters`, `lifecycle-reload` and `historyread-paging` (see [NodeManager lifecycle under load](#nodemanager-lifecycle-under-load-lifecycle-reload)), `connect` (`--workers` concurrent loops of open channel, CreateSession, ActivateSession, CloseSession; run with `--sessions 1`), `channel` (`--workers` concurrent loops of OpenSecureChannel and close), or `native-read`/`native-counters` (see below). |
| `--workers` | 8 | Concurrent connection loops (`connect`, `channel`). |
| `--sessions` | 20 (`counters`, `complex-load`, `complex-read`: 1) | Concurrent sessions. |
| `--nodes` | 100 (`complex-load`, `complex-read`: 1) | Values per Read/Write request, or monitored items per subscription. |
| `--inflight` | 1 | Outstanding requests per session (closed loop). |
| `--security` | `none` | `none`, `sign` or `encrypt` (Basic256Sha256). |
| `--security-policy`, `--security-mode` | from `--security` | Any policy the server child offers, by name (`Basic256Sha256`, `Aes256_Sha256_RsaPss`, ...) or URI, and `None`, `Sign` or `SignAndEncrypt` (default `SignAndEncrypt` when only the policy is given). The run lists the offered endpoints if none matches. |
| `--identity` | `anonymous` | `connect`: the identity of ActivateSession. `username` (user `perfuser`, a password of `--password-length` bytes, default 16) or `issued` (a JWT-shaped issued token of `--token-length` bytes, default 1024, with `iss`/`sub` claims). The server child replaces its UserName and JWT authenticators with ones that compare these credentials byte for byte (no password hash, no signature check), so ActivateSession costs the token decryption and the session work; `authOk`/`authFailed` on the `server:` line count the outcomes. |
| `--token-encryption` | `auto` | The secret format under RSA policies. `auto`: the client default (UserName: legacy EncryptedData up to 64 bytes, RSAEncryptedSecret above; issued: legacy). `legacy`: EncryptedData with `EncryptionAlgorithm` set. `secret`: RSAEncryptedSecret (UserName only; the stack has no RSAEncryptedSecret path for issued tokens). ECC policies always use the EccEncryptedSecret. |
| `--wrong-credentials` | 0 | 1: the client sends a wrong password or token, to measure rejected activations; the failures count as `errors`. |
| `--connection-rate` | `off` | The server's connection rate limiter. `off`: disabled. `server`: the server defaults (500 connections per second, burst 1000). `N`: N per second, burst 2N. With the limiter on, `connect` and `channel` at 8 workers exceed the rate and the server answers every further socket with `Bad_TcpNotEnoughResources`; the client retries at once, so the run measures rejections instead of sessions. |
| `--client` | `managed` | `managed`: `ManagedSession` with the V2 subscription engine (`DefaultSubscriptionEngineFactory`), used by `sub`, `events` and `counters`. `classic`: `Session` with the classic subscription engine. `shared`: classic sessions on secure channels shared through one `ClientChannelManager`, created one at a time (`--connect-parallel`). |
| `--pool-notifications` | 0 | 1: the V2 subscription manager recycles notification objects after the handler returns (`ManagedSessionBuilder.WithPoolNotifications`). |
| [`--complex-types`][types] | `off` (`complex-load`, `complex-read`: `eager`) | Managed except `connect`/`channel`: `off`, `eager`, `materialized`, `explicit`. |
| `--resolve` | 0 | [Complex type scenarios](#complex-type-discovery-and-reads) with `explicit`: 1 calls `ResolveAsync` on every received value. |
| `--callback` | `fast` | Classic engine only: data changes through a whole-message `Subscription.NotificationMessageHandler` (`fast`) or the per-item `MonitoredItem.Notification` event (`item`). |
| `--subs`, `--pub`, `--write-interval` | 5, 100, 100 | Subscriptions per session, publishing interval and writer interval in ms (`sub`). `events` defaults to 15 subscriptions; `counters` to 1 subscription and a 1000 ms publishing interval. |
| `--write-nodes` | all | Number of the monitored nodes the writer changes (`sub`), for large subscriptions in which few items change. |
| `--writers` | 0 | Dedicated writer sessions in addition to `--sessions` (`sub`). 0: the first subscriber session writes. |
| `--write-interval 0` | | Writers write in a closed loop instead of on a timer (`sub`). |
| `--write-batch` | all | Values per Write request; writers rotate through the written nodes in slices (`sub`). |
| `--node-type` | `int` | `int`: Int32 mass nodes. `all`: the Int16…UInt64 mass node set of the Sessions `LoadTest` (up to 600 nodes) (`sub`). `structure`: read `--nodes` copies of the registered `ServerStatus.BuildInfo` value without a metadata miss (`read`). Explicit measures receipt without resolution. |
| `--queue-size` | 1 (`sub`), 10000 (`events`) | Monitored item queue size. |
| `--publish-requests` | engine default (`counters`: subscriptions + 1, at least 4) | Minimum outstanding Publish requests per session. `counters` also sets the server's `MaxPublishRequestCount` to it. |
| `--event-rate` | 0 | Events per second the server reports (`events`); 0 reports as fast as one thread can. |
| `--aggregate`, `--aggregate-interval` | none, 1000 | `sub`: give every monitored item an AggregateFilter with this aggregate (`Average`, `Interpolative`, `Minimum`, `Maximum`, `TimeAverage` or `Count`) and processing interval in ms, so the server calculates the aggregate of the written values. |
| `--event-where` | 0 | 1: the event filter also has a where clause every load event passes, `OfType(BaseEventType) And Like(Message, "Load event %")` (`events`). |
| `--duration`, `--warmup` | 20, 10 | Measurement window and warm-up in seconds. |
| `--diag`, `--audit` | 0 | Server diagnostics and auditing. |
| `--threads`, `--queue` | 200, 2000 | `MaxRequestThreadCount` and `MaxQueuedRequestCount` of the server; `MinRequestThreadCount` is the smaller of 50 and `--threads`. |
| `--isolation` | `default` | `sharedonly`: run the server with the SharedOnly [resource isolation](../docs/ResourceIsolation.md) mode (no isolation provider, one FIFO request queue) instead of the default profile. |
| `--owner-share` | 1 | `ServerResourceIsolationOptions.DefaultOwnerShare` of the server. Every workload session (and every native worker) connects from this machine, so the server sees one owner; the harness lets it take the whole request queue and all workers. The library default is 0.5. |
| `--trace <file>` | | Record the measurement window with `dotnet-trace`. |
| `--trace-profile` | `cpu` | `cpu` (sampled thread time), `alloc` (allocation ticks), `contention`, `gc`, `arraypool` (ArrayPool misses) or `arraypool-verbose` (every rent and return, plus GC events). |
| `--trace-side` | `server` | The process to record: `server` (the child) or `client` (the harness itself). |
| `--out <file>` | | Append the result block to a file. |
| `--server-harness <executable>` | this harness | Start another compatible harness executable as the measured server child. This keeps the client executable and assemblies fixed when comparing server builds. The selected child must implement the same READY/MARKED/REPORT control protocol; this is not the native-worker `--server-exe` option. |
| `--gc-events` | 1 | 0: turn the in-process GC event listener off (no `client-gc:` line). |
| `--baseline` | 0 | Seconds of an idle window after the sessions and subscriptions are set up and before the load starts. The allocation rate of both processes in that window (work on timers: the reference server's simulation, keep-alives) is reported on a `background:` line, and `per-op-net:`, `per-op2-net:` and `client-per-op-net:` repeat the bytes per operation without it. On a slow or busy machine fewer operations share the same timer allocations, so the plain per-op bytes rise while the net bytes stay put; the [allocation gate](regression/README.md#allocation-gate) checks the net bytes. |
| `--simulation` | 1 | 0 writes false to the reference server's `Scalar_Simulation_Enabled` before the server reports ready, which stops the random values it assigns to the `Scalar_Simulation_*` variables every second (about 5 MB/s of allocation). No scenario reads them. |
| `--inject-alloc`, `--inject-spin-us` | 0 | Simulated regression in the server child: bytes allocated and microseconds of CPU per written value and per reported event, for validating the [load floors](regression/README.md#validating-a-floor). |
| `--client-cores` | all | Windows only. Relaunch the client with `DOTNET_PROCESSOR_COUNT=N` (thread pool, GC and `ConcurrentDictionary` sizing) and affinity to the last N allowed processors. If processors remain, pin the server to them. On Linux the process-affinity API changes only the main thread's affinity; use a cgroup (`docker --cpuset-cpus`) or launch under `taskset` instead. |
| `--server-affinity`, `--client-affinity` | all | Windows only. Hexadecimal processor masks of the server child and of the client; they override the masks `--client-cores` derives. The server runtime is sized for the processors of its mask (`DOTNET_PROCESSOR_COUNT`). On a processor with cores of different speed, compare runs on the same core type: see [Processors with cores of different speed](#processors-with-cores-of-different-speed). |
| `--client-memory` | unlimited | Emulated client memory budget in MB. Sets the GC heap hard limit to 75 % of that budget; native memory is not capped. |

[types]: ../docs/ComplexTypes.md#lazy-complex-types-in-the-client

Environment variables prefixed `SERVER_` are passed to the server process without the prefix,
for example `SERVER_DOTNET_gcServer=1` to compare garbage collector modes. GC settings set for
the harness itself (`DOTNET_GC*`, `COMPlus_GC*`, for example `DOTNET_gcServer=1` or
`DOTNET_GCgen0size=0x4000000`) configure only the client: the server child does not inherit them.

Managed subscription setup has a one-minute deadline per subscription. Rejected monitored
items and subscription error or deletion states fail the scenario instead of waiting
indefinitely or starting a measurement with incomplete subscriptions.

The result block reports client throughput and latency percentiles, the deltas of both
processes for the window (`server:`, `client-process:`), and the allocated bytes and CPU time
per request (or per notification) of the server (`per-op:`) and of the client
(`client-per-op:`). Classic sessions are created without diagnostics in responses, as an
application would; the test fixture otherwise asks for them. Use bytes/op to compare allocation
cost: it divides process-wide allocation deltas by completed operations. Keep the workload,
runtime and configuration matched, including background activity and batching.
On a shared machine, throughput and latency vary
from run to run, so compare builds with `ab.sh` rather than with two separate runs; see
[Measurement method](#measurement-method).

The `client-gc:` line uses runtime GC events captured by an in-process `EventListener`.
It reports the GC mode and collections by condemned generation and trigger
(`gen2bg` is a background gen2), plus pause and suspension percentiles. A background gen2
stops the threads more than once, so `pauses` can exceed `n`.

It also reports bytes surviving gen0 and gen1 per collection, the last gen2 and LOH sizes,
the largest post-collection heap (`peakAfterGcMB`), committed bytes, the heap limit
(`limitMB`, the hard limit under `--client-memory`), DATAS heap counts and the gen0 budget.
When `survivedKB/gen0` approaches the gen0 budget, inspect promotion into later generations
alongside their collection counts. `CollectionCount` in `client-process:` counts a gen1
collection under both `gen0` and `gen1`; `client-gc:` counts each collection once.
The fixed log-linear latency histogram (about 1.6 % resolution) records each observation
without allocating or retaining individual samples.

## Complex type discovery and reads

Unlike `read --node-type structure` (registered `BuildInfo`), these two scenarios start the
TestData node manager in the server child and read its static `Vector` (three doubles).
The client issues one request at a time for one value on one managed session.

- `complex-load`: one operation opens a fresh session, reads the first value and closes the
  session. This includes full discovery on connect (`eager`) or discovery on first use
  (`materialized`, `explicit --resolve 1`). The process, endpoint and application credentials
  are warm, so this measures the session lifecycle, not process startup or discovery alone.
- `complex-read`: setup connects and reads once. Each measured operation reads the same
  value on that session. `explicit --resolve 1` resolves each new body, not the same retained
  instance repeatedly.

```powershell
$harness = '.\perf\ServerLoadHarness\bin\Release\net10.0\ServerLoadHarness.exe'
foreach ($scenario in 'complex-load', 'complex-read') {
    $options = 'run', '--scenario', $scenario, '--simulation', '0', '--gc-events', '0'
    $options += '--warmup', '5', '--duration', '15'
    & $harness @options --complex-types eager
    & $harness @options --complex-types materialized
    & $harness @options --complex-types explicit
    & $harness @options --complex-types explicit --resolve 1
}
```

`eager` verifies registration of both the requested and an unrelated TestData type. Lazy modes
start without either registration. Reads must return a decoded structure with a `Double` X field,
except `explicit` without resolution and `off`, which check only the 24-byte raw body. Those
two cases measure receipt, not the cost of obtaining a usable structure.

To reproduce the [comparison against master](../docs/ComplexTypes.md#example-one-server-defined-vector),
use a separate source export of `4dce71463`. Its stock harness lacks both scenarios and the test-data
server option. Copy only `Program.cs` and `ComplexReadWorkload.cs` from this harness into that export's
`perf/ServerLoadHarness` directory. Keep every library and reference server source at the baseline revision.
Remove the cancellation catch for `ComplexTypeDeliveryException` from the baseline harness. Replace the
two `WithLazyComplexTypes` switch arms and the `ResolveAsync` statement there with
`throw new NotSupportedException()`; the baseline runs **only** `eager`. Build both harnesses in Release
for `net10.0` with separate artifacts directories. For every run, including the branch client, pass
`--server-harness` with the absolute path of the **baseline** executable.

Use `--warmup 5 --duration 12 --simulation 0 --gc-events 0 --client-cores 4 --client-affinity 0xF0
--server-affinity 0xF` on a host with those CPU sets available. Run master eager, branch eager,
Materialized, Explicit and Explicit with `--resolve 1`, reversing the order each round. Take the median
of five rounds per case. For the registered-type control, use `--scenario read --node-type structure
--nodes 10 --sessions 1` without the explicit-resolution case. Run serially without concurrent builds.

Compare `client-per-op:` (`allocB`, `cpuUs`) and `client:` (`elapsedUs`, wall time divided by
completed operations). Allocation is process-wide managed allocation, not retained memory.
CPU excludes the child, but loopback and server time affect elapsed time. A cycle crossing
a measurement boundary can contribute partial work; use long windows and alternate builds
over several rounds. Pass the same `--server-harness` executable for all clients to hold the
server build fixed.

## NodeManager lifecycle under load (`lifecycle-reload`)

`--scenario lifecycle-reload` adds, reloads and removes NodeManagers through the public
`INodeManagerLifecycle` API of the server child while the client drives load. The server adds
`--lc-managers` runtime NodeSet managers (`RuntimeNodeSetNodeManagerFactory`) before it reports
ready. Manager `i` owns namespace `urn:perf:lifecycle:i` with a `Root` object under the Objects
folder, a custom ObjectType (so every publication changes the type tree) and `--lc-vars`
writable Int32 variables `i=1000...`. After setup the driver sends
`lifecycle start <interval> <mode> <removeEvery> <abortEvery> <workers>` to the server child.
Each churn worker owns a disjoint set of slots. Every interval it applies one change with
`PrepareAsync` and `CommitAsync`:

- a reload (`LifecycleChange.Reload`) in the `--lc-mode` transition mode (`migrate`,
  `invalidate`, or `alternate` between them);
- every `--lc-remove-every`-th operation, a `LifecycleChange.Remove` followed by a
  `LifecycleChange.Add` of the same namespace;
- every `--lc-abort-every`-th operation, a reload that is prepared and disposed uncommitted.

The time from the commit to `LifecycleResult.Retired` is tracked without blocking the worker.

| Option | Default | Meaning |
|---|---|---|
| `--load` | 1 | 1: the write-driven subscription load of `sub` (`--sessions`, `--subs`, `--nodes`, `--pub`, `--write-interval`, `--writers`) runs as well. 0: no subscription load; `per-op` is then per lifecycle operation. |
| `--write-interval` | 150 | The writer period of that load. It differs from `sub` (100) on purpose: with queue size 1 and a 100 ms publishing interval, two writes in one publishing cycle leave one notification, so equal periods alias by phase and delivery splits between about 70 % and 100 % from run to run. At 150 ms each cycle holds at most one write. |
| `--meters` | 0 | 1: the server child listens to the node manager instruments and adds them to the `server:` line: `verdictSampledReused`/`Validated`/`Hit%` and `verdictReportedReused`/`Validated`/`Hit%` (cached exact-source read verdicts of sampled and reported monitored items: reused or computed again), and `lcMutationWaitMs.<op>`/`lcMutationHoldMs.<op>` (`count/p50/p99/max` of the wait for and hold of the lifecycle mutation by `prepare`, `commit`, `rebase`, `complete` and `migrate`). With it the server counts every verdict on a shared striped counter, so leave it off for cost measurements. Any scenario accepts it. |
| `--readers` | 4 | Sessions reading `--read-nodes` (16) churned variables per Read in a closed loop. Node `k` belongs to manager `k % --read-managers` (default all managers), so one Read touches up to `--read-managers` managers. |
| `--lc-monitor` | 1 | 1: one session monitors every churned variable with `--lc-sampling` (100) ms sampling. The runtime NodeSet managers have no sampling groups: their monitored items report on change only, so unchanged churned variables are never read again after the initial value. |
| `--lc-polled` | 0 | N unchanged Int32 variables on a static manager with sampling groups (`LifecyclePolled.cs`), also monitored by the `--lc-monitor` session. A sampling group reads each of them every `--lc-sampling` ms and checks its cached read verdict (the sampled path). |
| `--idle` | 0 | Additional connected sessions without subscriptions or requests. |
| `--lc-managers`, `--lc-vars` | 8, 10 | Churned managers and variables per manager. |
| `--lc-interval` | 2000 | Milliseconds between operations per worker; 0: no churn (a control run with the same sessions and load). |
| `--lc-mode`, `--lc-remove-every`, `--lc-abort-every`, `--lc-workers` | `alternate`, 5, 0, 1 | See above. With several workers, preparations run concurrently. |
| `--probe` | 0 | Every N ms, open a classic session (CreateSession + ActivateSession, `probeConnectMs`), re-activate it with `UpdateSessionAsync` (`probeReactivateMs`) and close it (`probeCloseMs`): activation and close cost against the open sessions and live generations. |
| `--addnodes` | 0 | Every N ms, AddNodes then DeleteNodes of one Object under the ReferenceServer `Scalar` folder (`nmMs`, `nmGood`, `nmBad`). Each such request invalidates the server-wide role-permission cache, which keys the cached read verdicts of monitored items. |

The `server:` line adds `lcOps` (reloads + removes + adds), the counts per kind, `lcFailures`
(by exception type in `lcFailureTypes`), `lcIssues` (results with reconciliation issues),
`lcPending`/`lcMaxPending` (retirements not yet completed), and latencies as
`count/p50/p99/max` in milliseconds:

- `lcPrepareMs`: `PrepareAsync`, including the factory and the candidate's address space;
- `lcCommitMs`: `CommitAsync`, which includes reconciliation against all sessions;
- `lcApplyMs`: prepare plus commit;
- `lcRetiredMs`: commit to `Retired`;
- `lcAbortMs`: prepare plus dispose of an aborted reload.

The client line reports reads per second, `readBadValues` (for example `BadNodeIdUnknown`
between a removal and its re-add), `lcMonitorGood`/`lcMonitorBad` (data changes of the
monitored churned variables) and the probe and AddNodes latencies. With `--load 1`, `per-op`
is per notification and `per-op2` per lifecycle operation. With `--load 0`, `per-op` is per
lifecycle operation and `per-op2` per Read request. Allocation per lifecycle operation is only
meaningful without other load: subtract a control run (`--lc-interval 0`, same sessions) to
remove the idle and probe cost.

```bash
# reload under subscription and read load, both transition modes
ServerLoadHarness.exe run --scenario lifecycle-reload --sessions 10 --subs 5 --nodes 100 --readers 4 --lc-interval 1000 --probe 500
# publication and activation cost against 1000 idle sessions
ServerLoadHarness.exe run --scenario lifecycle-reload --load 0 --readers 0 --lc-monitor 0 --idle 1000 --lc-interval 250 --probe 250
# Reads that alternate over 64 managers against Reads that stay in one
ServerLoadHarness.exe run --scenario lifecycle-reload --load 0 --readers 8 --lc-monitor 0 --lc-managers 64 --read-nodes 64 --read-managers 64 --lc-interval 0
# sampled reads of 10,000 unchanged variables while AddNodes/DeleteNodes invalidates the permission cache
ServerLoadHarness.exe run --scenario lifecycle-reload --load 0 --readers 0 --lc-managers 1 --lc-vars 1 --lc-polled 10000 --lc-interval 0 --addnodes 50
# concurrent preparation and aborted preparations
ServerLoadHarness.exe run --scenario lifecycle-reload --load 0 --readers 0 --lc-monitor 0 --lc-managers 16 --lc-interval 50 --lc-workers 4 --lc-abort-every 3 --lc-remove-every 0
```

How long each lifecycle operation waits for and holds the lifecycle mutation (F3 in #4931) is
on the `server:` line with `--meters 1`. Lock waits inside preparation need a
`--trace-profile contention` trace and the `frames` mode of the analyzer; the `contention=`
count on the `server:` line counts every `Monitor`/`Lock` contention in the process. The baselines are in
[results/lifecycle-baseline-2026-12-03.md](results/lifecycle-baseline-2026-12-03.md)
(earlier: [2026-11-24](results/lifecycle-baseline-2026-11-24.md)).

## HistoryRead paging (`historyread-paging`)

`--scenario historyread-paging` inserts `--samples` (10000) raw values one second apart into
each of `--hist-nodes` (4, at most 6) historizing scalar variables of the ReferenceServer, using
HistoryUpdate against its in-memory historian. Each session then scans one node at a time with
`ReadRawModifiedDetails` of `--page` (100) values per request and follows the continuation
points to the end. An operation is one page (`per-op`); `per-op2` is per returned value. The
client line reports pages and values per second, page and full-scan latency, `shortScans`
(scans that returned fewer values than inserted) and errors.

## External benchmark workers

`--scenario native-read` and `--scenario native-counters` drive a server with the native
open62541 workers of [o6-automation/opcua-benchmarks](https://github.com/o6-automation/opcua-benchmarks),
the client used for that project's published comparison of OPC UA stacks, so the .NET server and
other stacks are measured with the same client. The harness starts the server, the worker
processes and the measurement window; the result block has the same lines as the other
scenarios, with the CPU time of the native workers in `client-per-op:`.

| Scenario | Workload | Pass / metric |
|---|---|---|
| `native-read` | `throughput/open62541/client.c --worker async`: `--clients` processes, each with `--inflight` single-value Reads of ns=1;i=1001..1100 in flight, `--iterations` measured calls after `--warmup-calls`, common start. | Aggregate req/s, server CPU per request. |
| `native-counters` | `subscription/native/client.c`: one subscription, `--nodes` monitored UInt64 counters, `--sampling` 10 ms, `--pub` 1000 ms, queue size 1. The counters advance in their read callback. | Every item reaches 99 % of the samples in the measured window (10 s at 10/1000 ms); a `FAIL` exits with 1. `samples/s` counts the samples the server took (counter advancement); `notif/s` is shown when the worker reports delivered notifications. |

| Option | Default | Meaning |
|---|---|---|
| `--native-client` | `client.exe` (`native-read`), `sub_client.exe` (`native-counters`) | Path of the worker executable. |
| `--clients` | 10 | Read worker processes (`native-read`). |
| `--inflight` | 100 | Outstanding Reads per worker (`native-read`). |
| `--iterations`, `--warmup-calls` | 100000, 10000 | Measured and warm-up Reads per worker (`native-read`). The defaults are the benchmark's own and are a smoke test for a .NET server; see [Steady-state parameters](#steady-state-parameters). |
| `--nodes`, `--sampling`, `--pub` | 1, 10, 1000 | Monitored counters, sampling and publishing interval in ms (`native-counters`). |
| `--server-exe`, `--server-args` | harness child, `--port {port}` | An external server executable and its arguments; `{port}`, `{items}`, `{sampling}` and `{pki}` are replaced. `--server-args` takes the next argument verbatim, even if it starts with `--`. |
| `--server-affinity` | all processors | Hexadecimal processor mask of the server process, for example `0x1` to compare the throughput per core with a single-threaded server. |
| `--client-affinity` | all processors | Hexadecimal processor mask of the worker processes, for example the mask of `--server-affinity` to co-locate clients and server. |
| `--server-priority` | `Normal` | `ProcessPriorityClass` of the server process, for example `BelowNormal` so that co-located workers preempt server threads. |
| `--thread-states` | 0 | 1: sample the scheduling state of the server threads (see below). |
| `--security` | `none` | `encrypt`: Basic256Sha256 SignAndEncrypt with DER identities written to `{pki}` (`native-read` only; the subscription worker has no identity, so `native-counters` rejects it). |
| `--counter-lock`, `--queue` | see below | Configuration of the harness child. |
| `--threads` | 200 | `MaxRequestThreadCount` of the harness child. |
| `--trace <file>`, `--trace-profile`, `--duration` | | Record the server for `--duration` seconds: `native-read` from the start of the measurement (default 20 s); `native-counters` from before the window is armed, by default long enough for the settle time, the warm-up and the window. |
| `--verbose` | 0 | 1: echo the worker output. |

Without `--server-exe` the server is the harness child in contract mode (`server --contract 1`):
endpoint `opc.tcp://127.0.0.1:<port>`, server URI `urn:o6:benchmark:server`, which the workers
require because the contract puts its nodes in the namespace of the server URI (ns=1). The
external server can be, for example, the open62541 server of the benchmark or one of its .NET
workers.

The harness child is configured like the benchmark's .NET worker for UA-.NETStandard 2.0.1:

| Setting | Default | Override |
|---|---|---|
| Node managers (contract and counters) | `AsyncCustomNodeManager` | none |
| Counter increment | under a lock owned by the counters | `--counter-lock 0`: interlocked |
| Garbage collector | Server GC | `SERVER_DOTNET_gcServer=0` |
| `MaxQueuedRequestCount` | clients × in flight + 3 (minimum 200): the whole worker pipeline plus the three reserved bootstrap, reconnect and control slots, as the benchmark runner sizes it for 2.0.1 (current builds add the reserved slots on top of the configured value, so the + 3 is headroom) | `--queue` |

The `counters` scenario uses interlocked increments unless `--counter-lock 1` is given.

### Many sampled sessions with the managed client

`--scenario counters` with `--sessions` and `--subs` measures sampled data changes across many
sessions with the managed client only, without external workers. Every session has `--subs`
subscriptions, and every subscription monitors `--nodes` counters of its own, so the server
holds sessions × subscriptions × nodes counters and one sample advances exactly one item.
Nothing is written: every notification comes from the server's sampling loop.

```bash
ServerLoadHarness.exe run --scenario counters --sessions 48 --subs 5 --nodes 1000 --sampling 100 --pub 100 --duration 20 --warmup 15
```

The `client:` line adds `delivered`, the notifications received against one per item and
publishing interval (or per sample when sampling is slower), and the `server:` line reports
`samplesTaken`. `per-op` divides the server's allocation and CPU by notifications and
`per-op2` by samples taken. These values describe one run; compare client modes only from
controlled runs with the same server, workload and timing settings on an otherwise idle host.
The managed `counters` run prints its result and exits with status 1 if any item
progresses below 99% of its expected sample count or has no measurable progress window.

`--server-affinity` (Windows and Linux) is applied after the server started, when the .NET
runtime has already sized the thread pool and the GC heaps for all processors. Set
`SERVER_DOTNET_PROCESSOR_COUNT` to the number of processors in the mask so that the runtime sizes
them for the restricted machine:

```bash
SERVER_DOTNET_PROCESSOR_COUNT=4 ServerLoadHarness.exe run --scenario native-read --server-affinity 0xF --native-client <workers>/build/client.exe
```

With `--thread-states 1` a thread in the harness samples the threads of the server process
every ~3 ms during the measurement and appends
`sched: samples=<n> running=<avg> ready=<avg> readyMax=<max>` to the `server:` line. `ready`
counts threads in the Ready or Standby state. Sustained runnable-thread pressure suggests
CPU contention; check available cores, affinity and scheduling events.
The sampler enumerates the server threads every time, so leave it off for
throughput comparisons.

```bash
ServerLoadHarness.exe run --scenario native-read --native-client <workers>/build/client.exe --clients 10 --inflight 100 --iterations 100000 --warmup-calls 10000
ServerLoadHarness.exe run --scenario native-read --native-client <workers>/build/client.exe --server-exe <workers>/build/server.exe --server-args "--port {port}"
ServerLoadHarness.exe run --scenario native-counters --native-client <workers>/build/sub_client.exe --nodes 4096
```

### Steady-state parameters

The default `native-read` run (10,000 warm-up and 100,000 measured Reads per worker) took only a few
seconds in the reported measurements. Those runs included JIT warm-up: about 28–31 µs of CPU
per Read on 4 pinned logical processors against 8.8 µs at steady state, and about 60 µs
against 28 µs on 24 logical processors. A native server such as open62541 has no JIT compilation,
but still needs its connections and caches warmed up. Use the defaults as a smoke test, and for CPU per
request and comparisons with other stacks measure at steady state:

```bash
SERVER_DOTNET_PROCESSOR_COUNT=4 ServerLoadHarness.exe run --scenario native-read --native-client <workers>/build/client.exe --server-affinity 0xF --iterations 300000 --warmup-calls 100000
```

The per-request cost should not change when the warm-up is made longer; if it still falls,
extend the warm-up. `SERVER_DOTNET_TieredCompilation=0` (optimizing JIT for methods without
precompiled code) helps investigate tier-promotion costs in a short run, but it also removes
dynamic PGO, so do not use it for the reported numbers.

### Building the workers

The benchmark repository is licensed under the AGPL-3.0; its sources are not included here.
Clone it and build its workers separately. On Windows they build with `zig cc` and
CMake against the open62541 commit the benchmark pins (`deps/open62541`, OpenSSL backend,
`UA_ENABLE_DEBUG_SANITIZER=OFF`, Release). The subscription workers additionally need `poll()` on
stdin replaced by `PeekNamedPipe` and unbuffered control output (the C runtime treats `_IOLBF` as
full buffering). The open62541 win32 event loop is `select()` based.

## Analyse a trace

```bash
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll alloc trace.nettrace 40
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll cpu trace.nettrace 40 Monitor.Enter_Slowpath
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll contention trace.nettrace 15
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll gc trace.nettrace
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll samples trace.nettrace 30
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll suspend trace.nettrace 5
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll threads trace.nettrace 10
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll frames trace.nettrace 0 NamespaceDefaultPermissionReader,ConditionalWeakTable
dotnet perf/TraceAnalyzer/bin/Release/net10.0/TraceAnalyzer.dll pool trace.nettrace 30
```

`frames <trace> 0 <p1,p2,...>` prints, for each comma-separated substring, the share of on-CPU
samples, sampled allocation bytes and contention events whose stack contains a matching frame
(inclusive, counted once per stack). Use it for a component that is called from several places
and so has no frame of its own in the top lists of the other modes; which columns are filled
depends on the `--trace-profile` the trace was recorded with.

`cpu` with a focus frame also lists the callers of that frame and the first `Opc.Ua` frame
above it, past framework wrappers such as `Monitor.Enter` or `SemaphoreSlim`, and the frame's
direct callees. `gc` reads a trace recorded with `--trace-profile gc`. It lists collections
by generation, trigger and condemn reason (`condemn budget=gen1` indicates an exhausted gen1
budget). It reports average phase times for blocking collections outside background GCs:
marking time and bytes by root type (stacks, handles and old-generation cards), summed across
Server GC heaps, followed by elapsed plan/relocate/compact and restart time. Background gen2
collections and foreground collections overlapping them are excluded from the phase averages.

Each pause includes a separate suspension duration. For long suspensions, inspect safe-point
and thread-scheduling delays. If little data is marked but pauses remain long, compare the
reported phases before attributing the cost to stack scanning, card scanning or compaction.
`samples` lists all thread-time samples by type and leaf frame (and by the first `Opc.Ua`
frame), including the ones `cpu` leaves out.

`suspend <trace> [thresholdMs]` (default 40) reads a `--trace-profile gc` trace and prints every
GC suspension that took at least the threshold, with the events recorded between SuspendEE
start and stop by thread. An `AllocationTick` inside that window records allocation activity
on the reporting thread during suspension; use event ordering and scheduling evidence to
identify the cause of a delay. It also counts all
events, including `HEAPS <n> gen0budget~<bytes>` (the heap count DATAS chose, from
`GlobalHeapHistory`) and `HANDLEKIND <kind>` (GC handle churn by kind), and ends with
`SetGCHandle=<count> trace ms=<duration>`.

`threads` lists the busy share of each thread (its on-CPU samples over all of its samples) with
its main roles. This is a sample ratio, not a measurement of wall-clock CPU utilization.
A thread near 100% busy while other cores are idle points to a possible serialized stage;
confirm with its call stacks and the workload's available parallelism.

`pool` reads a `--trace-profile arraypool` or `arraypool-verbose` trace. It counts the
`System.Buffers.ArrayPoolEventSource` events by pool id, event, buffer size, reason and first
`Opc.Ua` frame. `BufferAllocated` with `reason=2` (pool exhausted) is a rent that missed the pool;
`BufferDropped` with `reason=0` (bucket full) is a return the pool discarded. With `arraypool-verbose` it
also names the `Opc.Ua` frame that rents from each pool id.

The `sub` and `events` scenarios add a `per-op2` line with the server cost per written value or
per generated event. Async methods with loops run on-stack-replaced code that the trace rundown
does not name (samples show as `!?`); set `SERVER_DOTNET_TC_QuickJitForLoops=0` and
`SERVER_DOTNET_TC_OnStackReplacement=0` when recording to attribute them.

The sampler suspends running threads at their next GC poll, so many on-CPU samples have
`Thread.PollGCWorker` as their leaf; `cpu` attributes those to the calling frame instead of
dropping them as a wait (threads that wait for a real collection land there too, which the
`gc` mode shows). The EventPipe sampler attributes the on-CPU time since the previous sample to
the poll site it stops at, and the poll is often the return from a native call
(`DateTime.UtcNow`, `TimeProvider.GetTimestamp`), so such frames are heavily over-represented:
in one pinned `native-read` trace the clock reads held about 70 % of the samples, yet removing
them did not change the CPU per request. Read the shares as where the threads run, not as
costs, and check a suspected hot spot with an A/B run of the change. For reliable CPU
attribution use ETW CPU sampling, which samples at the instruction the processor executes:
PerfView (`PerfView collect`) or WPR/WPA (`wpr -start CPU`), both from an elevated prompt on
Windows.

Use ETW context-switch and ready-thread events (`wpr -start CPU`
records them; open *CPU Usage (Precise)* in WPA) to identify which thread readied a waiting thread
and how long it then waited for a processor. In the reported one-processor analysis, these
events traced the latency tail to priority boost rather than timers; see
[Small Windows machines and thread priority boost](../docs/ServerScalability.md#small-windows-machines-and-thread-priority-boost).
In that investigation, context-switch recording with stacks lost events at about 600k requests
per second. Check the trace's lost-event counts and reduce the workload or recording volume
if necessary; missing events leave gaps in the wait analysis.

The sampled thread-time profile also samples blocked threads. The `cpu` mode drops samples
whose leaf frame is a known wait (thread-pool semaphore, I/O completion poll, sleep),
so the remaining samples approximate on-CPU time. Spin-waiting in `Monitor.Enter_Slowpath` or
`Lock.TryEnterSlow` is real CPU and shows up there; check it against a `contention` trace,
though, because a thread blocked in the native part of `Monitor.Enter` has the same leaf frame.
Socket sends and receives on loopback show up as on-CPU kernel time.

The `alloc` profile samples one allocation per ~100 KB and attributes the whole sample to the
object that crossed the threshold. That over-weights small objects allocated right after large
arrays, so read the type list as a pointer and the per-operation bytes in the result block as
the measurement.

## A/B comparison

Build the baseline harness in a second worktree, then alternate the two builds. `SCENARIOS`
selects the scenario list (`server-scenarios.txt` by default, `client-scenarios.txt` for the
client), `ROUNDS` the rounds per scenario (1 through 100000), and `OUT` the result file:

```bash
git worktree add --detach C:/uabase origin/master
cp -r perf C:/uabase/ && (cd C:/uabase && CustomTestTarget=net10.0 dotnet build perf/ServerLoadHarness -c Release)
cd perf && BASELINE=C:/uabase/perf/ServerLoadHarness/bin/Release/net10.0/ServerLoadHarness.exe SCENARIOS=client-scenarios.txt ROUNDS=5 ./ab.sh
pwsh -File ab-summary.ps1 -ExpectedRounds 5 -RequireExitStatus
```

The summary prints the `RESULT` line, received and expected counts, delivery, rate and server CPU
per operation for each side of every round, followed by their paired differences. Delivery is
calculated from the counts when available; `reported-rounded` identifies an older result that
contains only the rounded percentage. The delivery comparison is marked if either side uses that
rounded input. A zero expected count has no delivery percentage. The comparison also prints the
median and range as `baseline -> candidate (change)` for throughput,
delivery, latency percentiles, client allocated bytes and CPU per operation (`calloc`, `ccpu`),
GC pause and lock contention (`cpause`, `ccont`), and the same server metrics (`alloc`, `cpu`,
`pause`, `cont`). Use the counts, not a displayed percentage, when checking a delivery threshold.

`ab.sh` records the status returned by `timeout` for each harness invocation and exits with status
1 if any of those statuses is nonzero. The summary rejects nonzero statuses.
`-RequireExitStatus` also rejects older blocks without an exit status; without it those blocks
show `exit=n/a`. `-ExpectedRounds 5` requires five paired rounds for each scenario present in the
file. The summary rejects incomplete or duplicate blocks, mismatched `RESULT` lines or units, and
missing rounds. Compare the scenarios in the file with the requested scenario list: the summary
cannot detect an entirely omitted scenario.

The harness records `cpuTicks` alongside `cpuMs`. A tick is a `TimeSpan` tick (100 ns), not a
statement of the operating system CPU counter's resolution. For `sub` and `events`, the summary
divides server ticks by the received notification count and labels the result
`cpuSource=ticks/counts`. It retains both inputs and the rounded `reportedCpuUs`. A paired
`serverCpuDirection` compares the raw ratios by integer cross-multiplication, so its direction
remains visible even when the displayed difference rounds to zero.

The displayed CPU differences, medians and ranges are rounded to eight decimal places.
`serverCpuMedianDirection` compares the two sides' median raw tick/count ratios, averaging the two
middle ratios for an even number of rounds. It reports `unavailable` if any round lacks a usable
ratio. A direction alone does not establish an acceptance verdict; also consider each pair, the
counter resolution and measurement noise. Older blocks and other workloads use the reported
per-operation CPU; comparisons containing those values are marked `reported-per-op input`.
`-RequireRawCpu` rejects blocks without a usable tick/count ratio, including zero received counts
and scenarios other than `sub` and `events`. Use it only when every result is a `sub` or `events` run.

`variants-summary.ps1` does not report raw ticks and rounds displayed CPU values to two decimal
places, or to whole numbers at 100 and above. `ab.sh` does not detect competing processes or
record source and harness SHAs. Record the identities and check for competing load separately;
discard contaminated rounds.

## Configuration comparison

`variants.sh` runs one harness build under several configurations of the server, for example
the GC modes or processor masks of the tables in
[docs/Benchmarks.md](../docs/Benchmarks.md#reproducing-the-results). `VARIANTS` names a file with
one variant per line, `<name>|<environment>|<extra arguments>`; `SCENARIOS` a file with the
harness arguments of one scenario per line. `{workers}` in either file is replaced by `WORKERS`,
the build directory of the [native workers](#external-benchmark-workers):

```text
# benchmarks/gc-variants.txt
workstation|SERVER_DOTNET_gcServer=0|
server-datas|SERVER_DOTNET_gcServer=1|
server-no-datas|SERVER_DOTNET_gcServer=1 SERVER_DOTNET_GCDynamicAdaptationMode=0|
```

```bash
cd perf
WORKERS=<workers> VARIANTS=benchmarks/gc-variants.txt SCENARIOS=benchmarks/gc-scenarios.txt OUT=gc.txt ./variants.sh
pwsh -File variants-summary.ps1 gc.txt
```

Each round runs every variant once, in reverse order every other round, `ROUNDS` times (default 5).
While a run is in progress the script checks every 2 seconds for test hosts and for more
`ServerLoadHarness` processes than the run's own (`OWN`, default 2; one fewer for a variant with
`--server-exe`, whose server is not a harness process); such a run is discarded,
logged in `<OUT>.discarded` and repeated after the machine has been free of them for a minute.
Other load, such as builds, is not detected. `variants-summary.ps1` prints, per scenario and
variant, the median and range (min–max) of the rate, delivery, latency, server CPU and allocation
per operation (and per written value or generated event), GC pause, busy cores and working set,
and the GC counts of every round.

## Measurement method

Use the following procedure for comparisons:

- **Allocated bytes per operation** (`per-op: allocB`) measure process-wide allocation divided
  by completed operations. Compare matched workloads and repeated runs: background work,
  pool misses and batching can change this ratio.
- **CPU per operation** (`per-op: cpuUs`): pin the server when comparing a specific core type. In the
  `native-read` and `native-counters` scenarios use `--server-affinity 0xF` and
  `SERVER_DOTNET_PROCESSOR_COUNT=4` for the child, so that the runtime sizes the thread pool
  and the GC heaps for the mask. The .NET client scenarios take `--server-affinity` and
  `--client-affinity` on Windows and size the server runtime for its mask themselves; on
  Linux start the harness under `taskset -c 0-3`, which the server child inherits, keeping in
  mind that the in-process client then shares those processors. On a hybrid CPU, choose a mask
  of one core type only (all performance or all efficiency cores) to separate that core
  type's cost from scheduling across types. Use the default mixed-core placement for a
  separate deployment comparison. Measure the native scenarios at [steady state](#steady-state-parameters).
- **Throughput and latency** only from paired, alternating A/B rounds (`ab.sh`), never from two
  separate runs. Other test hosts, load harnesses or benchmarks running on the machine at the
  same time make a build look slower (fewer requests per second while cores sit idle); discard
  every round during which one ran, and repeat it.
- Run **5 rounds** per scenario and report the **median with the range** (min–max) of each side.
  Retain the paired differences as well; overlapping ranges alone do not determine whether
  a difference is statistically significant.
- Publish every number with its [run record](#run-record) and keep the result files.

### Processors with cores of different speed

On a processor with two core types the CPU time per operation depends on where the server
threads run. On a Ryzen AI 9 HX 370 (logical processors 0-7: four Zen5 cores, 8-23: eight
Zen5c cores) the same build cost, for `events --sessions 20 --subs 15 --event-rate 400`,
2.9 µs per notification on one Zen5 core (`--server-affinity 0x3`) and 6.8 µs on one Zen5c
core (`0x300`); 3.1 µs on four Zen5 cores (`0xFF`) and 4.9 µs on four Zen5c cores (`0xFF00`);
unpinned on all 24 logical processors about 6 µs. `--client-cores 22` leaves the server the
*first* two logical processors, a Zen5 core, so a comparison of that shape with an unpinned run
compares core types, not core counts. Compare core counts within one core type, and record
the masks in the run record.

### Run record

Record with each published result:

| Item | Where to get it |
|---|---|
| Date, commit or package version | `git rev-parse --short HEAD`; `version.json` for the version line |
| SDK and runtime | `dotnet --version`, `dotnet --list-runtimes` |
| OS and build | `winver` / `ver`, or `uname -a` and `/etc/os-release` |
| CPU model and topology | cores, logical processors and core types (Sysinternals Coreinfo, `lscpu --extended`) |
| Affinity and processor count | `--server-affinity`, `--client-affinity`, `SERVER_DOTNET_PROCESSOR_COUNT`, or how the harness was started |
| Power policy | `powercfg /getactivescheme`; on Linux the cpufreq governor |
| Memory | installed RAM, container limits |
| GC and JIT settings | `SERVER_DOTNET_*` variables set for the run (`gcServer`, `GCDynamicAdaptationMode`, `TieredCompilation`) |
| Security, placement | `--security`; whether client and server shared the machine |
| Workload | the full `RESULT` line: scenario, sessions or clients, in flight, subscriptions, monitored items, queue sizes, publishing, sampling and write intervals, `--threads`, `--queue` |
| Duration, repeats | `--duration`/`--warmup` or `--iterations`/`--warmup-calls`; rounds, and how many were discarded |

### Reading the result block

Each run prints one `RESULT` block (and appends it to `--out <file>`); the first line repeats
the scenario and all arguments.

| Metric | Line and field |
|---|---|
| Throughput | `client:` `req/s` (requests), `notif/s` (`sub`), `events/s` and `generated/s` (`events`), `samples/s` (`native-counters`) |
| Delivery, completeness | `client:` `received/expected` percentage and `received` and `expected` counts (`sub`, `events`); `PASS`/`FAIL` for `native-counters` |
| Latency | `client:` percentiles `p50`/`p90`/`p99`; `write->notify latency` (`sub`), `event->notify latency` (`events`) |
| CPU and allocation per operation | `per-op:` `cpuUs`, `allocB` per request or notification; `per-op2:` per written value or generated event |
| GC | `server:` `gen0`/`gen1`/`gen2` collections and `pauseMs` in the window; `client-process:` the same for the client |
| CPU use | `server:`, `client-process:` `cpuTicks`, `cpuMs` and `cpuCores` (average busy cores), `userMs` (user-mode part of `cpuMs`) |
| Thread-pool hand-offs | `server:`, `client-process:` `workItems` (`ThreadPool.CompletedWorkItemCount` in the window); divide by the operations for the work items per operation. Thread-pool spinning shows as user-mode CPU that grows without more work items, see [Thread-pool spinning on .NET 11](../docs/ServerScalability.md#thread-pool-spinning-on-net-11) |

For `sub`, `expected` is the number of successfully written values multiplied by the number of
sessions and by the subscriptions per session. For `events`, it is the number of generated
events multiplied by the same counts. A run with no expected notifications reports a 0 % ratio
and does not demonstrate delivery. The percentage is rounded to one decimal place; calculate
acceptance thresholds from the counts. Earlier result blocks include the percentage but not
these count fields.

### Artifacts

| Artifact | Produced by | Content |
|---|---|---|
| Result file | `run --out <file>` | `RESULT` blocks, one per run |
| `ab-results.txt` | `ab.sh` (`OUT`) | `### side=<A/B> round=<n> <scenario>` headers, result blocks and per-run exit statuses |
| Summary | `ab-summary.ps1` | paired results and differences, plus medians and ranges per scenario |
| `variants-results.txt` | `variants.sh` (`OUT`) | `### variant=<name> round=<n> <scenario>` headers with the result blocks; `<OUT>.discarded` lists the repeated runs |
| Variant summary | `variants-summary.ps1` | median and range per scenario and variant |
| `.nettrace` | `run --trace <file>` | `dotnet-trace` recording of the measurement window, input of `TraceAnalyzer` |
