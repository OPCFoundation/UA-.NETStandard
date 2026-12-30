<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Performance across versions

This page compares the server and client of **1.5.378** (the current 1.5 release) with every
**2.0.x** release: 2.0.0, 2.0.1, 2.0.2, 2.0.3 and 2.0.4. All six versions ran the same
workload, on the same machine and in the same session, against the same sample server. Measured
on 2026-12-14.

> These are numbers for one machine and one workload. Use them to compare versions with
> each other, not to size a deployment. Your hardware, address space, security settings and
> traffic decide what your server can do.

## Summary

2.0.4 compared with 1.5.378, server limited to eight cores:

| Workload | 1.5.378 | 2.0.4 | Change |
|---|--:|--:|--:|
| Data changes delivered, 200 subscribed sessions | 185,794 /s | 4,337,029 /s | **23×** |
| Data changes delivered, 100 subscribed sessions | 736,114 /s | 2,283,137 /s | **3.1×** |
| Read, 100 values per request, 200 sessions | 13,384 req/s | 60,352 req/s | **4.5×** |
| Read, 100 values per request | 14,470 req/s | 54,661 req/s | **3.8×** |
| Read, 100 values, signed and encrypted | 14,391 req/s | 51,747 req/s | **3.6×** |
| Read, 1 value per request | 214,193 req/s | 283,759 req/s | **1.3×** |
| Write, 100 values per request | 17,046 req/s | 30,078 req/s | **1.8×** |
| Browse | 31,805 req/s | 86,964 req/s | **2.7×** |
| Method calls | 207,686 /s | 235,689 /s | 1.1× |
| Server memory allocated per 100-value Read | 189 KB | 13 KB | **−93 %** |
| Server CPU per 100-value Read | 315 µs | 136 µs | **−57 %** |
| Read p99 latency (100 values, 20 sessions) | 3.13 ms | 0.84 ms | **−73 %** |
| Server memory allocated per data change notification | 3,500 B | 38 B | **−99 %** |
| Encrypted sessions created per second | 460 /s | 507 /s | 1.1× |

- **Publishing.** When many sessions subscribe to the same values, 1.5.378 slows the writes
  that change them, and stays below 2 of its 8 cores: with 200 subscribed sessions it delivered
  186,000 notifications per second. 2.0.4 delivers 4.3 million, 99 % of the changes made.
- **Throughput.** The 2.0 server serves 1.1 to 4.5 times as many requests on the same cores.
  The gain is largest for requests that carry many values and for many sessions.
- **CPU and memory per request.** Each request costs less than half the server CPU, and
  allocates a fifteenth of the memory, so the garbage collector runs far less often.
- **Latency.** Tail latency fell with throughput: p99 for a 100-value Read dropped from 3.1 ms to
  0.8 ms while the server handled almost four times the load.
- **Not faster yet.** Creating monitored items runs at less than half the rate of 1.5.378.
  Creating a session costs 9 % (unencrypted) to 38 % (encrypted) more server CPU, and the
  server takes 2.6 s to start instead of 0.7 s. See [What is still slower](#what-is-still-slower).

```mermaid
xychart-beta
    title "Data changes delivered with 200 subscribed sessions (thousands/s)"
    x-axis ["1.5.378", "2.0.0", "2.0.1", "2.0.2", "2.0.3", "2.0.4"]
    y-axis "thousand notifications/s" 0 --> 4500
    bar [186, 1290, 2306, 3305, 4200, 4337]
```

```mermaid
xychart-beta
    title "Read, 100 values per request (requests/s)"
    x-axis ["1.5.378", "2.0.0", "2.0.1", "2.0.2", "2.0.3", "2.0.4"]
    y-axis "requests/s" 0 --> 60000
    bar [14470, 35860, 38810, 49630, 55646, 54661]
```

```mermaid
xychart-beta
    title "Server memory allocated per 100-value Read (KB)"
    x-axis ["1.5.378", "2.0.0", "2.0.1", "2.0.2", "2.0.3", "2.0.4"]
    y-axis "KB per request" 0 --> 200
    bar [189, 160, 91, 53, 13, 13]
```

## How it was measured

| | |
|---|---|
| Machine | AMD Ryzen AI 9 HX 370 (12 cores, 24 threads), 64 GB RAM, Windows 11 |
| Runtime | .NET 10.0.15, Server GC, for every version |
| Server | The Quickstarts `ReferenceServer` sample of each version, from its NuGet package (2.0.4 built from the `release/2.0` branch), in its own process |
| Server cores | 8 logical processors (affinity `0xFF`, `DOTNET_PROCESSOR_COUNT=8`) |
| Client | The measuring process, 16 other logical processors, built against the same version as the server |
| Security | `None` unless stated; "encrypted" means `SignAndEncrypt` with `Basic256Sha256` and a 2048-bit RSA certificate |
| Schedule | 3 rounds; each round runs every scenario once per version, in a rotating version order; 5 s warm-up and 10 s measurement per run |
| Reported value | The median of the 3 runs |

The [VersionCompare harness](../perf/VersionCompare/README.md) builds one program against each
version. The client drives the load, reads the server's CPU time, allocated bytes and
garbage collection counts before and after each run, and divides by the operations it
completed. Per-operation costs therefore include everything the server process does during a
run, not only the request handling.

A run is repeated when other processes on the machine use more than 1.5 cores during it. 15 of
159 runs of the first eight scenarios were repeated, and none of the 108 runs of the six
scenarios added after them (many sessions, calls, monitored items, publishing and sampling); after three attempts the last one is kept, and the median of three
rounds removes such an outlier. The spread between the two closest runs of a scenario is a few
percent.

The scenarios:

| Scenario | What the client does |
|---|---|
| read100 | 20 sessions, each sends Read requests for 100 variables back to back |
| read100-enc | read100 over a signed and encrypted channel |
| read1 | 20 sessions, each reads 1 variable per request |
| write100 | 20 sessions, each writes 100 variables per request |
| browse | 20 sessions, each browses the `Server` object |
| sub | 20 sessions with one subscription of 100 monitored items each; a separate session writes all items every 10 ms, so the server is offered 200,000 notifications per second |
| connect | 8 workers create a session, activate it and close it, repeatedly |
| connect-enc | connect with a signed and encrypted channel, so every session also opens a new secure channel |
| read100-s200 | read100 with 200 sessions |
| call | 20 sessions, each calls the standard `Server.GetMonitoredItems` method on a subscription of its own with 10 items |
| monitor | 20 sessions, each creates 100 monitored items in one request and deletes them again; an operation is one item |
| sub-fanout | 100 sessions with one subscription of 100 items each, all on the same 100 values; one session writes all values every 5 ms (2 million notifications per second offered) |
| sub-fanout200 | sub-fanout with 200 sessions (4 million per second offered) |
| sample | sub-fanout with a 10 ms sampling interval on every item: the server samples 1 million items per second while the values change every 5 ms |

The sample server's simulation is switched off, so only the client's requests change values.
2.0 adds connection rate limiting and per-session resource shares; the harness turns both off
so the benchmark measures the stack and not the admission policy. Both stay on by default.

## Results

"vs 1.5" is the throughput relative to 1.5.378. Server and client CPU and allocation are per
operation. "Server cores" is the average number of the 8 cores the server used.

### Read, 100 values per request

| Version | Req/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 14,470 | 1.00× | 1.30 | 3.13 | 314.6 | 189,195 | 4.5 | 94.2 | 25,180 |
| 2.0.0 | 35,860 | 2.48× | 0.50 | 1.47 | 218.1 | 159,950 | 7.8 | 92.8 | 15,780 |
| 2.0.1 | 38,810 | 2.68× | 0.45 | 1.44 | 201.7 | 91,236 | 7.8 | 79.9 | 8,911 |
| 2.0.2 | 49,630 | 3.43× | 0.37 | 0.91 | 152.4 | 52,513 | 7.6 | 69.0 | 7,735 |
| 2.0.3 | 55,646 | 3.85× | 0.34 | 0.82 | 135.6 | 13,221 | 7.5 | 66.7 | 5,408 |
| 2.0.4 | 54,661 | 3.78× | 0.35 | 0.84 | 136.2 | 12,978 | 7.5 | 68.4 | 5,407 |

The 1.5.378 server used 4.5 of its 8 cores under this load; every 2.0 release used 7.5 or more.
More than half of the gain to 2.0.0 comes from using the cores, the rest from lower cost per
request. From 2.0.1 on, the gain is lower cost per request.

### Read, 100 values, signed and encrypted

| Version | Req/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 14,391 | 1.00× | 1.30 | 3.13 | 321.0 | 189,907 | 4.6 | 111.3 | 25,847 |
| 2.0.0 | 32,336 | 2.25× | 0.55 | 1.52 | 240.1 | 162,035 | 7.8 | 115.7 | 16,843 |
| 2.0.1 | 37,160 | 2.58× | 0.49 | 1.30 | 208.4 | 91,502 | 7.7 | 102.8 | 9,168 |
| 2.0.2 | 46,949 | 3.26× | 0.41 | 0.91 | 160.4 | 52,578 | 7.5 | 85.5 | 7,783 |
| 2.0.3 | 51,514 | 3.58× | 0.38 | 0.87 | 145.1 | 13,260 | 7.5 | 80.2 | 5,426 |
| 2.0.4 | 51,747 | 3.60× | 0.38 | 0.89 | 145.9 | 13,283 | 7.5 | 78.2 | 5,430 |

Encryption adds about 7 % server CPU per request in 2.0.4 (2 % in 1.5.378, where other costs
dominate).

### Read, 100 values per request, 200 sessions

| Version | Req/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 13,384 | 1.00× | 14.62 | 21.38 | 282.1 | 189,290 | 3.8 | 119.9 | 25,199 |
| 2.0.0 | 8,142 | 0.61× | 17.50 | 101.72 | 972.9 | 167,062 | 7.9 | 119.3 | 15,773 |
| 2.0.1 | 8,267 | 0.62× | 17.15 | 101.72 | 949.2 | 98,376 | 7.8 | 126.9 | 8,906 |
| 2.0.2 | 54,856 | 4.10× | 3.68 | 6.97 | 144.3 | 52,471 | 7.9 | 87.3 | 7,735 |
| 2.0.3 | 61,606 | 4.60× | 3.26 | 6.31 | 126.0 | 13,243 | 7.8 | 80.2 | 5,541 |
| 2.0.4 | 60,352 | 4.51× | 3.26 | 6.70 | 128.3 | 13,240 | 7.7 | 84.1 | 5,541 |

With ten times the sessions, 2.0.0 and 2.0.1 fell to 61 % of the 1.5.378 rate: the server
spent almost 1 ms of CPU per request, four times as much as with 20 sessions, and p99 latency
reached 100 ms. 2.0.2, the release that removed server-wide and per-session locks from
per-request session validation ([#4753](https://github.com/OPCFoundation/UA-.NETStandard/pull/4753))
and from the request pipeline ([#4742](https://github.com/OPCFoundation/UA-.NETStandard/pull/4742)),
brought the cost per request back to what it is with 20 sessions. 2.0.4 serves 4.5 times the
requests of 1.5.378 here.

### Read, 1 value per request

| Version | Req/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 214,193 | 1.00× | 0.07 | 0.56 | 35.1 | 11,224 | 7.5 | 44.3 | 6,158 |
| 2.0.0 | 179,710 | 0.84× | 0.09 | 0.63 | 41.9 | 12,103 | 7.5 | 52.0 | 4,661 |
| 2.0.1 | 239,036 | 1.12× | 0.07 | 0.44 | 31.5 | 6,572 | 7.5 | 41.9 | 2,571 |
| 2.0.2 | 275,012 | 1.28× | 0.06 | 0.42 | 26.3 | 2,314 | 7.2 | 38.7 | 1,394 |
| 2.0.3 | 284,962 | 1.33× | 0.06 | 0.18 | 25.9 | 1,583 | 7.4 | 30.6 | 785 |
| 2.0.4 | 283,759 | 1.32× | 0.06 | 0.19 | 25.7 | 1,583 | 7.3 | 30.3 | 785 |

With one value per request the fixed cost of a request dominates. 2.0.0 was 16 % slower than
1.5.378 here; 2.0.1 recovered it and 2.0.3 serves a third more requests with a seventh of the
allocation and a third of the p99 latency.

### Write, 100 values per request

| Version | Req/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 17,046 | 1.00× | 1.09 | 2.62 | 265.2 | 186,276 | 4.6 | 96.6 | 54,009 |
| 2.0.0 | 23,740 | 1.39× | 0.73 | 1.41 | 287.0 | 150,280 | 6.8 | 110.5 | 39,008 |
| 2.0.1 | 27,116 | 1.59× | 0.67 | 1.47 | 242.1 | 93,182 | 6.5 | 95.2 | 32,141 |
| 2.0.2 | 26,584 | 1.56× | 0.70 | 1.38 | 183.3 | 88,220 | 4.8 | 93.1 | 30,970 |
| 2.0.3 | 30,008 | 1.76× | 0.63 | 1.44 | 159.8 | 21,864 | 4.8 | 78.3 | 28,774 |
| 2.0.4 | 30,078 | 1.76× | 0.63 | 1.44 | 157.3 | 21,866 | 4.7 | 78.7 | 28,775 |

From 2.0.2 on the server uses fewer than 5 of its 8 cores for this load, so write throughput
is no longer limited by server CPU; this run does not show what limits it instead. Server CPU
per write fell by 41 % from 1.5.378.

### Browse

| Version | Req/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 31,805 | 1.00× | 0.56 | 2.02 | 142.6 | 98,028 | 4.5 | 68.7 | 19,178 |
| 2.0.0 | 41,919 | 1.32× | 0.21 | 4.32 | 178.9 | 78,706 | 7.5 | 84.5 | 12,667 |
| 2.0.1 | 63,988 | 2.01× | 0.14 | 3.98 | 121.2 | 44,861 | 7.6 | 63.0 | 10,907 |
| 2.0.2 | 89,212 | 2.80× | 0.19 | 0.70 | 82.6 | 33,245 | 7.3 | 50.4 | 6,446 |
| 2.0.3 | 85,355 | 2.68× | 0.20 | 0.69 | 88.6 | 35,937 | 7.4 | 44.2 | 5,564 |
| 2.0.4 | 86,964 | 2.73× | 0.20 | 0.69 | 87.0 | 35,927 | 7.5 | 44.3 | 5,541 |

### Method calls

| Version | Calls/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 207,686 | 1.00× | 0.08 | 0.60 | 36.4 | 14,433 | 7.5 | 45.5 | 6,470 |
| 2.0.0 | 157,464 | 0.76× | 0.11 | 0.54 | 48.0 | 20,470 | 7.5 | 49.9 | 5,037 |
| 2.0.1 | 200,721 | 0.97× | 0.08 | 0.51 | 37.5 | 11,875 | 7.5 | 44.4 | 2,899 |
| 2.0.2 | 231,099 | 1.11× | 0.07 | 0.37 | 31.7 | 7,636 | 7.4 | 38.2 | 1,646 |
| 2.0.3 | 238,036 | 1.15× | 0.07 | 0.36 | 31.3 | 7,457 | 7.5 | 32.4 | 1,089 |
| 2.0.4 | 235,689 | 1.13× | 0.07 | 0.35 | 31.5 | 7,454 | 7.5 | 32.3 | 1,089 |

A call with one small result is dominated by the fixed cost of a request, like the
single-value Read: 2.0.0 lost a quarter of the rate, and 2.0.2 and later are 13 % faster than
1.5.378 with half the server allocation.

### Creating monitored items

| Version | Items/s | vs 1.5 | p50 ms | p99 ms | Server µs/item | Server B/item | Server cores | Client µs/item | Client B/item |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 768,237 | 1.00× | 2.46 | 5.27 | 5.8 | 3,306 | 4.5 | 2.5 | 1,098 |
| 2.0.0 | 382,231 | 0.50× | 4.96 | 8.19 | 18.6 | 4,540 | 7.1 | 3.3 | 817 |
| 2.0.1 | 384,752 | 0.50× | 4.96 | 7.71 | 18.4 | 4,040 | 7.1 | 3.1 | 727 |
| 2.0.2 | 246,133 | 0.32× | 6.31 | 48.53 | 26.9 | 6,491 | 6.6 | 2.4 | 705 |
| 2.0.3 | 349,810 | 0.46× | 5.60 | 7.86 | 18.8 | 5,306 | 6.5 | 2.0 | 693 |
| 2.0.4 | 347,152 | 0.45× | 5.60 | 8.02 | 18.9 | 5,306 | 6.5 | 2.0 | 693 |

Latency is per request of 100 items (created, then deleted). Creating and deleting a
monitored item costs the 2.0 server three times the CPU of 1.5.378, and the rate is less than
half. This is the clearest regression in this comparison; see
[What is still slower](#what-is-still-slower).

### Subscriptions at a fixed rate

The server is offered 200,000 data changes per second (20 sessions × 100 monitored items, all
written every 10 ms). Per-notification costs are the process CPU and allocation divided by
the notifications the client received.

| Version | Delivered/s | Server µs/notification | Server B/notification | Server cores | Client µs/notification | Client B/notification |
|---|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 177,875 | 3.51 | 3,500 | 0.62 | 1.78 | 360 |
| 2.0.0 | 179,658 | 4.51 | 482 | 0.79 | 1.42 | 198 |
| 2.0.1 | 179,772 | 4.44 | 159 | 0.78 | 1.41 | 175 |
| 2.0.2 | 193,570 | 3.58 | 181 | 0.69 | 1.02 | 162 |
| 2.0.3 | 192,072 | 2.54 | 38 | 0.49 | 1.09 | 119 |
| 2.0.4 | 193,361 | 3.04 | 38 | 0.59 | 1.32 | 119 |

The writer session paces itself with a 10 ms timer, so no version reaches the full 200,000;
from 2.0.2 on the server delivers 97 % of what it is offered. Allocation per notification fell
from 3.5 KB to 38 bytes. The CPU columns of this scenario vary by up to 20 % between runs,
because the server is mostly idle; compare them only across several releases.

### Publishing at capacity

Many sessions subscribe to the same 100 values, and one session writes all of them every 5 ms.
"Value changes" is what the writer achieved, times the sessions that monitor each value: the
notifications the server has to send.

With 100 subscribed sessions (2 million notifications per second offered):

| Version | Delivered/s | vs 1.5 | Value changes/s | Server µs/notification | Server B/notification | Server cores | Client µs/notification |
|---|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 736,114 | 1.00× | 738,892 | 2.37 | 3,075 | 1.80 | 1.26 |
| 2.0.0 | 2,118,157 | 2.88× | 2,587,413 | 3.51 | 340 | 7.44 | 1.24 |
| 2.0.1 | 2,174,878 | 2.95× | 2,553,702 | 2.72 | 251 | 6.04 | 1.05 |
| 2.0.2 | 2,320,512 | 3.15× | 2,434,565 | 2.16 | 146 | 5.13 | 0.89 |
| 2.0.3 | 2,236,311 | 3.04× | 2,271,095 | 1.69 | 29 | 3.79 | 0.86 |
| 2.0.4 | 2,283,137 | 3.10× | 2,321,375 | 1.79 | 29 | 4.09 | 0.87 |

With 200 subscribed sessions (4 million per second offered):

| Version | Delivered/s | vs 1.5 | Value changes/s | Server µs/notification | Server B/notification | Server cores | Client µs/notification |
|---|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 185,794 | 1.00× | 185,796 | 4.09 | 3,109 | 0.76 | 2.11 |
| 2.0.0 | 1,289,507 | 6.94× | 1,346,922 | 6.00 | 327 | 7.65 | 1.27 |
| 2.0.1 | 2,306,068 | 12.41× | 2,330,272 | 3.28 | 250 | 7.57 | 1.10 |
| 2.0.2 | 3,305,349 | 17.79× | 3,314,354 | 2.30 | 141 | 7.58 | 1.16 |
| 2.0.3 | 4,200,448 | 22.61× | 4,223,776 | 1.83 | 28 | 7.68 | 1.04 |
| 2.0.4 | 4,337,029 | 23.34× | 4,362,838 | 1.75 | 28 | 7.73 | 1.00 |

1.5.378 cannot be driven to its capacity here. Its writes slow down as subscribers are
added: with 100 sessions the writer completes 74 writes per second instead of 200, with 200
sessions only 9, while the server uses less than 2 of its 8 cores. Fewer changes means fewer
notifications, so the delivered rate falls as sessions are added, from 736,000 to 186,000 per
second. With 100 sessions every 2.0 release keeps the writer at its pace (it catches up after
a slow start, so the achieved rate is slightly above the nominal one) and delivers more than
2 million notifications per second. With 200 sessions all eight cores are busy in every 2.0
release, and the server's capacity sets the pace of the writer: 67 writes per second in 2.0.0,
117 in 2.0.1, 166 in 2.0.2, 211 in 2.0.3 and 218 in 2.0.4, which delivers 99 % of them at
1.75 µs and 28 bytes per notification.

### Sampling

The sub-fanout workload with a 10 ms sampling interval on all 10,000 items: the server
samples 1 million items per second, and the values change every 5 ms, so every sample can
find a new value.

| Version | Delivered/s | vs 1.5 | Value changes/s | Server µs/notification | Server B/notification | Server cores | Client µs/notification |
|---|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 762,468 | 1.00× | 764,236 | 2.28 | 3,078 | 1.74 | 1.27 |
| 2.0.0 | 839,346 | 1.10× | 2,471,282 | 6.01 | 477 | 5.16 | 1.31 |
| 2.0.1 | 841,138 | 1.10× | 2,442,046 | 5.34 | 304 | 4.61 | 1.12 |
| 2.0.2 | 915,557 | 1.20× | 2,341,658 | 4.71 | 163 | 4.31 | 1.02 |
| 2.0.3 | 858,459 | 1.13× | 2,240,639 | 3.90 | 35 | 3.35 | 0.98 |
| 2.0.4 | 863,660 | 1.13× | 2,221,778 | 3.92 | 35 | 3.38 | 0.88 |

Every version granted the 10 ms interval. 2.0.4 delivers 86 % of the samples, 1.5.378 76 %;
in 1.5.378 the writer again slowed (76 writes per second), so values changed only every 13 ms
and no more samples could differ. The server CPU per notification is therefore not comparable
between the two lines: the 2.0 servers also handled three times as many writes. Within the
2.0 line the cost per sampled notification fell from 6.0 µs to 3.9 µs and allocation from 477
to 35 bytes, but the sampled rate did not rise after 2.0.2. Sampling is a smaller gain than
publishing.

### Session establishment

| Version | Sessions/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 1,639 | 1.00× | 4.58 | 7.86 | 1,437.7 | 324,842 | 2.4 | 2,432.3 | 95,594 |
| 2.0.0 | 1,786 | 1.09× | 4.32 | 7.41 | 1,754.7 | 314,094 | 3.1 | 2,800.1 | 123,977 |
| 2.0.1 | 1,767 | 1.08× | 4.32 | 8.35 | 1,735.2 | 271,660 | 2.9 | 2,569.7 | 106,028 |
| 2.0.2 | 1,774 | 1.08× | 4.23 | 9.41 | 1,522.8 | 260,336 | 2.7 | 2,710.1 | 113,052 |
| 2.0.3 | 1,734 | 1.06× | 4.32 | 9.04 | 1,599.2 | 243,879 | 2.9 | 2,596.1 | 106,166 |
| 2.0.4 | 1,747 | 1.07× | 4.23 | 8.87 | 1,565.4 | 243,846 | 2.7 | 2,704.6 | 106,243 |

With a signed and encrypted channel (a new secure channel per session):

| Version | Sessions/s | vs 1.5 | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1.5.378 | 460 | 1.00× | 17.50 | 25.08 | 3,004.2 | 401,137 | 1.4 | 5,616.7 | 182,274 |
| 2.0.0 | 280 | 0.61× | 28.28 | 35.24 | 5,355.4 | 417,280 | 1.5 | 18,819.2 | 312,343 |
| 2.0.1 | 276 | 0.60× | 28.85 | 38.18 | 5,027.2 | 372,421 | 1.4 | 18,132.9 | 289,105 |
| 2.0.2 | 277 | 0.60× | 28.28 | 36.68 | 4,349.1 | 363,257 | 1.2 | 19,252.0 | 298,376 |
| 2.0.3 | 505 | 1.10× | 15.84 | 21.81 | 4,093.3 | 347,423 | 2.1 | 7,677.5 | 220,480 |
| 2.0.4 | 507 | 1.10× | 15.52 | 21.81 | 4,145.7 | 347,877 | 2.1 | 7,458.3 | 220,696 |

2.0.0 to 2.0.2 created encrypted sessions at 60 % of the 1.5.378 rate because the client
loaded and validated its private key again for every connection (client CPU 18–19 ms per
session against 5.6 ms). 2.0.3 loads the key once, and is now 10 % faster than 1.5.378.

### Startup and footprint

Measured from starting the server process to the endpoint being open, and from the client's
first endpoint discovery to an activated session.

| Version | Server ready | Working set at ready | Private memory at ready | First session |
|---|--:|--:|--:|--:|
| 1.5.378 | 704 ms | 171 MB | 136 MB | 380 ms |
| 2.0.0 | 2,540 ms | 199 MB | 119 MB | 422 ms |
| 2.0.1 | 2,538 ms | 201 MB | 120 MB | 421 ms |
| 2.0.2 | 2,678 ms | 215 MB | 128 MB | 438 ms |
| 2.0.3 | 2,623 ms | 195 MB | 107 MB | 447 ms |
| 2.0.4 | 2,636 ms | 215 MB | 126 MB | 446 ms |

## What is still slower

- **Creating monitored items.** 2.0.4 creates and deletes about 347,000 monitored items per
  second, against 768,000 for 1.5.378, at three times the server CPU per item (18.9 µs against
  5.8 µs). 2.0.2 was the slowest release here (246,000 per second, p99 49 ms). Applications that
  create many items at once, at start or after a reconnect, wait longer for them.
- **Sampling.** Sampled items are delivered at 1.1 to 1.2 times the 1.5.378 rate; the sampling
  path has not seen the gains of the publishing path.
- **Server start.** The 2.0 sample server needs about 2.6 s to open its endpoint, against 0.7 s
  for 1.5.378, and its working set at that point is 24 to 44 MB larger. Private memory is
  lower (107 to 128 MB against 136 MB). This run does not break the start time down; it is
  paid once per process. The next version removes the largest part, see
  [Next version (in development)](#next-version-in-development).
- **Server CPU per session.** Creating and activating a session costs the server 9 % more CPU
  than in 1.5.378 without encryption (1.57 ms against 1.44 ms) and 38 % more with encryption
  (4.1 ms against 3.0 ms). The session rate is still slightly higher, because the 2.0 server
  spreads the work over more cores.
- **First session.** The first session after start takes 450 ms instead of 380 ms.

## What changed in each release

The numbers in brackets are pull requests. The 2.0.x servicing releases kept the public API of
2.0.0; the gains come from the stack's internals, not from application changes.

### 2.0.0 (2026-10-07): value types and an async pipeline

2.0 replaced several reference types with `readonly struct` value types (`Variant`,
`DataValue`, `NodeId`, `ExpandedNodeId`, `ByteString`, `ArrayOf<T>`, `DateTimeUtc`) and moved
client and server operations to an asynchronous (TAP) pipeline. Most messages, node ids and
values no longer allocate individual heap objects. Under the same load the 1.5.378 server
used about half of its eight cores, while 2.0.0 used them all.

Two costs came with it, both still visible in the tables: session establishment costs more
server CPU, and the server takes longer to start (see [What is still slower](#what-is-still-slower)).

### 2.0.1 (2026-10-11): the first load-harness findings

The out-of-process [server load harness](../perf/README.md) arrived with this release and its
first findings were fixed at once:

- Request-path lock contention and allocation in the server ([#4707](https://github.com/OPCFoundation/UA-.NETStandard/pull/4707)).
- No boxing or per-value copies on encoder, enum and server hot paths ([#4715](https://github.com/OPCFoundation/UA-.NETStandard/pull/4715)).
- Less allocation and CPU per request in the client channel and session ([#4720](https://github.com/OPCFoundation/UA-.NETStandard/pull/4720)).

### 2.0.2 (2026-11-10): the request path

The largest single step. A comparison with a native OPC UA stack on the same workload showed
where a .NET server spent its time per request; the follow-ups removed it piece by piece:

- No server-wide locks in the request pipeline, a bounded transport buffer pool ([#4742](https://github.com/OPCFoundation/UA-.NETStandard/pull/4742)), and no server-wide or per-session locks in per-request session validation ([#4753](https://github.com/OPCFoundation/UA-.NETStandard/pull/4753)).
- Admission sizing, a sampling permission cache and Read dispatch only to the node managers that own the nodes ([#4743](https://github.com/OPCFoundation/UA-.NETStandard/pull/4743)).
- The publish path without a deep clone per Publish, and a ready list instead of a scan over all subscriptions ([#4748](https://github.com/OPCFoundation/UA-.NETStandard/pull/4748)).
- A cheaper symmetric crypto path and a request queue without a queue-wide lock ([#4750](https://github.com/OPCFoundation/UA-.NETStandard/pull/4750)).
- No per-request context copies ([#4767](https://github.com/OPCFoundation/UA-.NETStandard/pull/4767)), no large struct copies ([#4805](https://github.com/OPCFoundation/UA-.NETStandard/pull/4805)), one response header per response and a single-node Read without collections ([#4812](https://github.com/OPCFoundation/UA-.NETStandard/pull/4812)), fewer allocations per single-value Read ([#4856](https://github.com/OPCFoundation/UA-.NETStandard/pull/4856)).
- The channel send path: responses sealed in the writer, a lock-free gate ([#4782](https://github.com/OPCFoundation/UA-.NETStandard/pull/4782)); one receive per small chunk and write coalescing ([#4737](https://github.com/OPCFoundation/UA-.NETStandard/pull/4737)).
- Client: fewer allocations per request ([#4849](https://github.com/OPCFoundation/UA-.NETStandard/pull/4849)), less contention in the acknowledgement path ([#4943](https://github.com/OPCFoundation/UA-.NETStandard/pull/4943)), an allocation-free subscription message queue ([#4959](https://github.com/OPCFoundation/UA-.NETStandard/pull/4959)) and allocation-free data change fan-out on the server ([#5009](https://github.com/OPCFoundation/UA-.NETStandard/pull/5009)).

### 2.0.3 (2026-12-04): allocation and connection setup

- Read result arrays pooled until the response is sent ([#5207](https://github.com/OPCFoundation/UA-.NETStandard/pull/5207)); node lookup and permission checks on Read and Write without allocation ([#5118](https://github.com/OPCFoundation/UA-.NETStandard/pull/5118)); static namespace defaults cached server-wide ([#5183](https://github.com/OPCFoundation/UA-.NETStandard/pull/5183)).
- Pooled data change and event notification arrays for retained messages ([#5176](https://github.com/OPCFoundation/UA-.NETStandard/pull/5176), [#5136](https://github.com/OPCFoundation/UA-.NETStandard/pull/5136)), less memory per monitored item ([#5188](https://github.com/OPCFoundation/UA-.NETStandard/pull/5188)), and notification authorization and permission counters without locks ([#5216](https://github.com/OPCFoundation/UA-.NETStandard/pull/5216), [#5236](https://github.com/OPCFoundation/UA-.NETStandard/pull/5236), [#5241](https://github.com/OPCFoundation/UA-.NETStandard/pull/5241)).
- Decoded strings up to 64 bytes cached ([#5178](https://github.com/OPCFoundation/UA-.NETStandard/pull/5178)); the client's request operation pooled ([#5242](https://github.com/OPCFoundation/UA-.NETStandard/pull/5242)).
- Each application key loaded once per start, and the validated key reused for a client connect ([#5171](https://github.com/OPCFoundation/UA-.NETStandard/pull/5171), [#5184](https://github.com/OPCFoundation/UA-.NETStandard/pull/5184)): this brought encrypted session setup back above the rate of 1.5.378.

### 2.0.4 (in release)

A servicing release with fixes and one performance change: cached permission verdicts are
kept when a session connects ([#5251](https://github.com/OPCFoundation/UA-.NETStandard/pull/5251)).
Its numbers match 2.0.3 within the run-to-run spread. Measured from the `release/2.0` branch
at `3c986806e`.

### Next version (in development)

The nodes of namespace 0 and of companion models are read from a table instead of being created
by one generated method for each node. Almost all of the time to create the address space went
into compiling these methods, each of which runs once.

These numbers come from a minimal server with namespace 0 only
([perf/SmallFootprint](../perf/SmallFootprint/README.md)), not from the comparison above, so compare
only the two columns with each other. Both are the same source, built with
`StackSourceGeneratorNodeStateFormat` set to `Code` and to `Table`. Medians of 9 alternating pairs,
.NET 10, Windows 11:

| | Code | Table |
|---|--:|--:|
| JIT: process start to first session | 3,702 ms | 2,184 ms |
| JIT: CPU time up to the first session | 3,812 ms | 2,328 ms |
| JIT: methods compiled | 23,631 | 16,681 |
| JIT: working set | 139 MB | 123 MB |
| ReadyToRun: working set | 117 MB | 107 MB |
| NativeAOT: working set | 72 MB | 60 MB |
| NativeAOT: private memory | 31 MB | 35 MB |
| NativeAOT: executable | 53.0 MB | 38.8 MB |
| `Opc.Ua.Core.Types.dll` | 12.7 MB | 8.9 MB |

- The first session was faster in 9 of 9 pairs under the JIT, by 1.2 to 2.3 s. With ReadyToRun
  (1,121 against 1,040 ms) and NativeAOT (331 against 323 ms) the difference is within the noise.
- Creating an instance of a type at run time costs more once the code is compiled: 25 to 28
  instead of 20 µs for an `ExclusiveLimitAlarmType` with 38 nodes, with 8 % more allocation. An
  application that creates very many instances of the types of its own model can build this model
  with `ModelSourceGeneratorNodeStateFormat` set to `Code`.
- A hosted server (`AddOpcUa().AddServer(...)`) creates the nodes of namespace 0 on another thread
  while it reads its configuration, if it has at least two processors. With four processors the first
  session is ready about 0.2 s earlier under the JIT and 0.1 s earlier with ReadyToRun. The server
  uses slightly more CPU time during the start and 1 to 4 MB more memory.

## On .NET 11

A first run of the same matrix used .NET 11.0.0 because the harness rolled forward to the
newest runtime installed. The throughput of every version and the order between them were the
same, and the gain of 2.0.4 over 1.5.378 for read100 was 4.0×; single results differed from
.NET 10 by up to 13 %. The numbers on this page are from .NET 10, the runtime the 2.0 packages target.

## Reproduce

See [perf/VersionCompare/README.md](../perf/VersionCompare/README.md): build one copy of the
harness per version, then run the scenario matrix and summarize it:

```powershell
.\perf\VersionCompare\run.ps1 -Bins @{ '1.5.378.196' = 'C:\uavc\bin\1.5.378.196'; '2.0.4' = 'C:\uavc\bin\2.0.4' } -Out results.jsonl
.\perf\VersionCompare\summary.ps1 -In results.jsonl
```

For the per-change benchmarks and the load harness used during development, see
[Benchmarks](Benchmarks.md) and [perf/README.md](../perf/README.md).
