<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# NodeManager lifecycle baselines (2026-12-03)

This refresh of [the 2026-11-24 baselines](lifecycle-baseline-2026-11-24.md) closes the harness
leftovers of N7:

- the reload-under-load delivery line no longer splits by phase;
- the #4869 delivery gate is measured in a regime where it can fail;
- verdict-cache hit rates and lifecycle mutation wait/hold come from product counters (`--meters 1`);
- every line used as a baseline has 5 rounds.

Several defects that the 2026-11-24 file reported are fixed on master since then. Their lines
changed, and each section says which PR moved them.

## Setup

| | |
|---|---|
| Build | master `2efcebe4d` plus this branch (the node manager counters and the harness changes) |
| Cost A/B | `master` = `2efcebe4d` unchanged, `new` = this branch, both with their own harness |
| Host | 24 logical cores (Ryzen AI 9 HX 370: logical 0–7 = 4 Zen5 cores, 8–23 = 8 Zen5c cores), Windows 11, .NET 10 (SDK 11.0.100), Release, net10.0 |
| Bin paths | `C:\un7\net10.0` and `C:\un7m\net10.0`: short paths of the same shape |
| GC | Server GC for client and server |
| Rounds | 5 per line, sides alternating (rotated order) in A/B lines. `--meters` lines: 1–2 rounds (diagnostic) |
| Run length | `--duration 15 --warmup 8` (#4869 lines: `--duration 15 --warmup 10`) |
| Discard rule | Foreign testhost/ServerLoadHarness/dotnet/MSBuild/VBCSCompiler CPU over 3 cores during the run. The runner now also counts processes that start during a run: before, a compiler server started mid-run was missed, and 6 runs with 50–300 ms server stalls were kept and later thrown away by hand |

Cells give the median with the [min..max] of the rounds.

## Delivery in `lifecycle-reload`: writes every 150 ms

In the 2026-11-24 runs the control line alone gave 68.4, 72 and 100.7 % delivery. The writer and
the publishing interval both ran at 100 ms, and the items have queue size 1: when two writes
land in one publishing cycle, the item reports one value and the first is lost. Whether that
happens depends on the phase between the writer's timer and the subscription's cycle, which is
fixed for a run, so delivery split between runs.

`lifecycle-reload` now writes every 150 ms unless `--write-interval` says otherwise. Each
publishing cycle then holds at most one write.

| Line | Writes | Delivery % | write→notify p50 ms | Reads/s | Server cores |
|---|---|---|---|---|---|
| lc-ctl-w100 | 100 ms | 99.3 [**84.3**..100] | 32 [17..93] | 30,643 | 3.68 [2.92..4.29] |
| lc-ctl-w150 | 150 ms | 100 [99.0..100] | 63 [51..64] | 30,001 | 3.87 [3.67..4.16] |
| lc-alt-w150 | 150 ms, migrate/invalidate alternating, remove+add every 5th | 99.0 [99.0..100] | 63 [62..78] | 30,922 | 4.10 [4.03..4.25] |
| lc-migrate-w150 | 150 ms, Migrate | 100 [99.0..100] | 63 [34..63] | 30,369 | 4.19 [2.62..4.44] |
| lc-invalidate-w150 | 150 ms, Invalidate | 100 [99.0..100] | 65 [49..79] | 36,269 | 4.39 [4.18..4.47] |

What this shows:

- **At 150 ms the line is stable**: all 20 runs with 150 ms writes deliver 99.0–100 %. The 99.0 %
  runs are the counting window: one write of 100 values to 50 subscriptions is 1 % of the 15 s.
- At 100 ms the split is still there (one run of five at 84.3 %, with write→notify p50 at 93 ms
  instead of 17–33 ms).
- The plain `sub` scenario has the same aliasing at its 100 ms defaults: `f6-sub` gave 68–99 %
  on both builds (below). Its per-notification costs are unaffected, but its delivery figure is
  not a signal.

Lifecycle figures of the 150 ms lines:

| Line | Apply p50 / p99 ms | Prepare p50 / p99 | Commit p50 / p99 | Commit→Retired p50 / p99 | Bad read values | Monitor Good / Bad | Failures |
|---|---|---|---|---|---|---|---|
| lc-alt-w150 | 5.91 / 20.8 | 1.98 / 16.9 | 3.30 / 7.63 | 0.27 / 2.98 | 912 [852..1022] | 50 / 20 | 0 |
| lc-migrate-w150 | 6.22 / 21.6 | 2.04 / 3.21 | 3.56 / 20.0 | 0.29 / 1.07 | 0 | 160 / 0 | 0 |
| lc-invalidate-w150 | 5.71 / 19.6 | 2.09 / 3.66 | 2.75 / 16.9 | 0.22 / 0.84 | 0 | 0 / 10 | 0 |

Apply p99 under load fell from about 55 ms (2026-11-24) to about 20 ms.

## #4869 delivery gate

### The issue's command, 24 cores

`--scenario sub --sessions 50 --subs 15 --nodes 600 --node-type all --pub 100 --write-interval 150 --security encrypt --duration 15 --warmup 10`,
5 rotated pairs (master = `2efcebe4d`, new = this branch):

| Side | Delivery % | CPU µs/notif | Alloc B/notif | Server cores | write→notify p50 / p99 ms |
|---|---|---|---|---|---|
| master | 99.9 [99.3..101] | 3.078 [2.99..3.16] | 37 [36..39] | 9.19 [9.00..9.50] | 83 / 134 |
| new | 100.7 [98.9..100.9] | 3.077 [2.95..3.18] | 37 [35..39] | 9.23 [8.83..9.53] | 77 / 124 |

As on 2026-11-24 (97.7–100.6 % on `233b3930e` and `d8e5e29cd`), both builds deliver 98–101 %:
the server uses about 9 of 24 logical processors, and every build that is not grossly broken
reaches the ceiling.

### Where the command can fail: server capacity

The same command with the server confined to Zen5c logical processors (`--server-affinity`) and
the client on the Zen5 cores (`--client-affinity FF`), one round each:

| Server processors | Delivery % | Server cores used | CPU µs/notif | write→notify p50 / p99 ms |
|---|---|---|---|---|
| 16 (`FFFF00`) | 100.5 | 8.61 | 2.88 | 80 / 129 |
| 12 (`FFF00`) | 99.2 | 8.05 | 2.71 | 83 / 134 |
| 10 (`3FF00`) | 97.8 | 7.96 | 2.72 | 95 / 145 |
| 8 (`FF00`) | **91.9** | 7.34 | 2.66 | 122 / 234 |
| 6 (`3F00`) | **61.9** | 5.95 | 3.43 | 184 / 1003 |

At 8 processors the command sits just below the gate. 5 rotated pairs there, and 5 rounds one
processor either side (new build only):

| Server processors | Side | Delivery % | CPU µs/notif |
|---|---|---|---|
| 8 (`FF00`) | master | 94.4 [73.9..95.6] | 2.48 |
| 8 (`FF00`) | new | 95.5 [93.1..96.2] | 2.50 |
| 7 (`7F00`) | new | 89.1 [**27**..92.5] | – |
| 9 (`1FF00`) | new | 97.5 [95.0..99.3] | – |

- One processor of eight (≈ 12 % of capacity) moves the median by about 6 points, across the gate.
- The A/A spread of master and new is about 3 points, with single collapses (73.9 %, 27 %) when a
  publish backlog builds up. One run is not a verdict; the median of 5 is.

### Conclusion for #4869

- **On an unconstrained 24-core host the 93 % gate cannot fail** for any build that is not grossly
  broken: the command uses about 9 of 24 logical processors, and even halving the server's
  capacity (12 Zen5c processors) still delivers 99 %. It did catch the gross #4757/#4834
  regression (18–25 % delivery before PR #4874), and that is all it can catch there.
- **Recommendation: retire the absolute 93 % threshold as a regression gate on unconstrained
  hosts.** Gate the command on CPU µs/notification (no increase beyond ±3 %, which 5 pairs resolve
  at 24 cores) plus delivery not below the matched baseline of the same run.
- **If a delivery gate is wanted, run the capacity-pinned regime**: server on 8 Zen5c processors
  (`--server-affinity FF00`), client on `--client-affinity FF`, median of 5 rotated pairs against
  the base build. It separates builds that cost about 10 % more server CPU. Another host has to
  recalibrate the processor count so that the base build lands at 94–96 %.
- The out-of-tree `native-subs` workload was not run: it is outside this repository and needs its
  AGPL peers.

## Product counters (`--meters 1`)

The server child attaches a `MeterListener` to the node manager instruments (see
[ServerScalability.md](../../docs/ServerScalability.md#node-manager-metrics)) and reports them per
measured window. 1–2 rounds each; the counts are exact, not sampled.

### Read verdict cache

| Line | Path | Reused | Validated | Hit % |
|---|---|---|---|---|
| f4p-polled (100 ms sampling) | sampled | – | – | 90.0 |
| n6-sub (reported, no lifecycle) | reported | – | 0 | 100.0 |
| n6-sub with AddNodes | reported | – | – | 100.0 |
| m3-full (`sub` + 500 ms probe session) | reported | 350,000 | 150,000 | 70.0 |
| m3-noprobe | reported | 500,000 | 0 | 100.0 |
| m3-noreaders (probe, no readers) | reported | 350,000 | 150,000 | 70.0 |
| m3-nomonitor (probe, no lifecycle monitor) | reported | 350,000 | 150,000 | 70.0 |

- **Sampled 90 % is by design.** `SamplingGroup` revalidates each item once per second
  (`kPermissionRevalidationPeriod`), so at 100 ms sampling 1 sample of 10 validates.
- **Reported 100 %** when nothing changes permissions, also with AddNodes.
- **New finding: every session connect retires every cached reported verdict, server-wide.**
  With the harness's probe session connecting every 500 ms, the reported path revalidates
  30 times per item per 15 s (150,000 validations of 5,000 items). Without the probe it never
  revalidates. Readers and the lifecycle monitor make no difference. The cached verdicts are keyed
  on the global `NodeState` role-permissions version, so something on the session-create path bumps
  it. The source is the generated SessionDiagnosticsObjectType prototype setting RolePermissions;
  #5251 fixes it.

### Lifecycle mutation (F3)

`lcMutationWaitMs` / `lcMutationHoldMs`, p50 / p99 / max ms:

| Line | Operation | Wait | Hold |
|---|---|---|---|
| f3-w4 (4 writers) | commit | – | 0.55 / 1.38 / – |
| f3-w4 | complete | – / 0.97 / 15 | – |
| f3-w1 (1 writer) | commit | – | 1.20 / 14.5 / – |

f3-w4: 804 operations, 450 rebases, 0 failures. The mutation is held for about half a
millisecond per commit and nobody waits on it for long: the F3 contention of 2026-11-24 came from
the rebase/priority defects, not from the mutation.

## Refreshed baselines (5 rounds)

### F3: concurrent reloads

| Line | Reloads | Aborts | Failures | Prepare p50 / p99 ms | Commit p50 / p99 | Apply p50 / p99 | Retired p50 / p99 | MB / op |
|---|---|---|---|---|---|---|---|---|
| f3-w1 | 201 | 100 | 0 | 1.54 / 13.4 | 1.96 / 15.3 | 3.51 / 17.5 | – | 3.89 |
| f3-w4 | 804 | 400 | **0** | 1.63 / 7.63 | 4.02 / 12.2 | 5.86 / 15.7 | 0.11 / 0.42 | – |

Concurrent failures went from 503 of 804 (2026-11-24) to 0: #5206 (rebase) and #5233 (priority).
f3-w4 still shows lock contention 278.

### F5: many monitors and readers

| Line | Reads/s | Alloc / Read |
|---|---|---|
| f5-m8-r8 | 43,386 | 11.5 KB |
| f5-m64-r1 | 50,261 | 9.2 KB |
| f5-m64-r64 | 22,801 | 28.3 KB |

f5-m64-r64 was 19,594 reads/s at 160 KB/Read: the O(N²) is gone (#5183).

### F7: reload cost with sessions

Net allocation per operation = (alloc − control) / 72 operations:

| Line | MB / op | Commit→Retired p50 ms | Commit p50 ms |
|---|---|---|---|
| f7-s0 | 2.56 | 0.26 | 2.04 |
| f7-s100 | 2.69 | 0.38 | – |
| f7-s500 | 3.15 | 0.82 | – |
| f7-s1000 | 3.65 | 1.41 | 3.87 |
| f7-g64-s500 | 3.44 | – | – |

Still about 1.1 KB per session per operation, and Commit→Retired grows 5.4× from 0 to 1,000
sessions: N5 is open (PR #5245). The s1000 probe connect had one 2-second outlier.

### F4p / N6: sampling and node manager overhead

| Line | Result |
|---|---|
| f4p-polled-nm vs f4p-polled | 126.6 vs 122.8 MB / 15 s, +0.15 cores (2026-11-24: 761 vs 139 MB) |
| n6-sub-nm vs n6-sub | 207 vs 172 B/notif, contention 16 (2026-11-24: 774 B, contention 19,341) |

N6 was fixed by #5182; the `MonitoredNode2.Remove` multicast by #5211.

### F6 and HistoryRead

| Line | Result |
|---|---|
| f6-events | 226 B / 5.05 µs per event notification, 99.7 % delivery |
| f4-counters | 317 B / 3.61 µs per notification, contention 1,881 |
| f6-sub | 145 B per notification (delivery aliases at 100/100, see above) |
| hist-p100 | 67,189 pages/s, 382 B and 1.10 µs per value, contention 67,851 |
| hist-p1000 | 16,761 pages/s, 312 B per value, contention 161,871 |

## Open follow-ups

- Session connects invalidate every cached reported read verdict (70 % hit rate with a probe
  connecting every 500 ms). The bump comes from the generated session diagnostics prototype;
  fixed in #5251 (hit rate back to 100 % with the probe).
- The `sub` scenario still writes and publishes at 100 ms by default, so its delivery figure
  aliases. Its cost figures are fine.
- N5: per-session reload cost is still linear (PR #5245).

## Cost of the counters

5 rotated pairs, no listener (the default).

| Line | Side | Server CPU ms / 15 s | Server alloc MB / 15 s | Per-notification CPU µs / alloc B |
|---|---|---|---|---|
| f4p-polled (100,000 samples/s, sampled path) | master | 2,156 [2,031..2,453] | 123.3 [121.2..126.7] | – |
| | new | 2,016 [1,984..2,359] | 122.0 [121.5..122.7] | – |
| f6-sub (50k notif/s, reported path) | master | 3,969 [3,094..4,953] | 84.3 [80.1..94.7] | 6.43 / 151 |
| | new | 3,812 [3,016..3,953] | 91.4 [81.3..95.3] | 5.19 / 128 |
| #4869 command (3.0M notif/s) | master | 139,406 [135,922..143,422] | 1,582 | 3.078 / 37 |
| | new | 139,609 [133,906..144,500] | 1,614 | 3.077 / 37 |

No difference beyond the spread. Each counter is a field read when nothing listens. The f6-sub
per-notification figures differ because its delivery splits by phase (see above), which changes
the denominator. Its CPU per 15 s does not differ.
