<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Value I/O, push-first monitoring and per-node write locks (2.1)

Option 5 of the node manager redesign (issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735)), on top
of route-once dispatch (#5275) and one value source per variable (#5278, see
[NodeManagerValueSources.md](NodeManagerValueSources.md)).

The goal is to separate the node graph (topology: nodes, references, type
information - stays in the address space) from value I/O (behind the value
source) and from monitoring (who is interested in which value, at what rate).

## Problem

1. External values were read in batches per provider on the Read service, but
   written one value at a time, and the contract was named after the source
   ("provider") rather than the job (batched I/O).
2. A node manager chose its monitoring engine once, in its constructor
   (`useSamplingGroups`): either every data-change item was polled by a
   sampling group (`SamplingGroupMonitoredItemManager`), or none was and values
   only reached subscribers when the application called `ClearChangeMasks`
   (`MonitoredNodeMonitoredItemManager`). The choice was per manager although
   it is a property of the value's source: a stored value is pushed by its
   writes, a PLC tag may push (subscription) or may have to be polled. A source
   never learned that a value was monitored, so a device could not start or
   stop its own subscription, or pick a poll rate.
3. Every Write and HistoryUpdate of a manager went through one
   `SemaphoreSlim(1,1)` (`m_writeSemaphore`). Writes to different nodes, or
   slow external writes, serialized behind each other for the whole manager.

## New and changed types

### Batched value I/O (`Opc.Ua.Types`, namespace `Opc.Ua`)

```csharp
public interface IValueIo
{
    ValueTask ReadAsync(NodeCallbackContext context, Memory<ValueIoRead> reads);
    ValueTask WriteAsync(NodeCallbackContext context, Memory<ValueIoWrite> writes);
}
```

`IExternalValueProvider` is renamed `IValueIo`, `ExternalValueRead` /
`ExternalValueWrite` are `ValueIoRead` / `ValueIoWrite`, and
`ExternalValueSource.Provider` is `ExternalValueSource.Io`. One `IValueIo`
usually serves many variables (one device, PLC connection or database); each
variable's `ExternalValueSource` carries the opaque per-variable `Address`.

The routed paths call it with the manager's operation slice:

| Path | Batching |
| --- | --- |
| Read service (`ReadAsync(context, maxAge, ReadOnlyMemory<ReadOperation>)`) | unchanged from #5278: one `ReadAsync` per `IValueIo` with all deferred Value reads of the slice, in request order |
| Shared sampler | the sampler reads through the same `ReadAsync` slice, so the sampled items of one sampling group and partition are one batch per `IValueIo` |
| Write service (`WriteAsync(context, ReadOnlyMemory<WriteOperation>)`) | **new**: Value writes of external variables are deferred to one `WriteAsync` per `IValueIo`, in request order |
| Single access (`NodeState.ReadAttributeAsync` / `WriteAttributeAsync`, monitored-node snapshot) | a one-element batch |

A Value write is deferred when the variable has an `ExternalValueSource` that
is `Writable`, has no node middleware, is not a Property (a Property write
can be a semantic change, which compares the stored value), and does not write
an OptionSet (the merge reads the cached bits, so OptionSet writes stay on the
node's serialized path, where each merge sees the previous commit). Each
deferred write takes a ticket when its `IValueIo` returns; a commit with an
older ticket than the cached value (a newer write of another request, or a
report) leaves the cache as it is. A cancellation during the batch completes
the writes the I/O accepted and fails the rest with `Bad_RequestCancelledByClient`.
The pre-phase runs per operation: manager `OnWriting`, the OptionSet merge,
the variable's checks (`BaseVariableState.PrepareValueWrite`: access level, user access level,
status/timestamp writability, data type, `ValidateValueWrite`, index-range
support, copy policy). With auditing on, the old value is read before the batch.
Then each `IValueIo` gets one `WriteAsync`. The post-phase, per operation in
request order: `BaseVariableState.CompleteValueWrite` (stores the accepted
value unless `SuppressCacheUpdate`), the audit event, `ClearChangeMasks`,
manager `OnWritten`. A provider that throws fails all writes of its batch with
`Bad_UnexpectedError`, like reads.

### Push-first monitoring (`Opc.Ua.Types`)

```csharp
public interface IValueMonitor
{
    // start, or update the effective interval of, monitoring of these values
    ValueTask StartMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values);
    // no item monitors these values any more
    ValueTask StopMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values);
}

public sealed class MonitoredValue
{
    BaseVariableState Variable; object? Address; double SamplingInterval; bool IsMonitored;
    ValueTask ReportAsync(DataValue value, CancellationToken ct = default); // push a change
}

public interface IMonitoringSink
{
    ValueTask OnValueChangedAsync(MonitoredValue source, DataValue value, CancellationToken ct);
}
```

`VariableValueSource` gains two members:

| Member | Stored | Callback | External |
| --- | --- | --- | --- |
| `ReportsChanges` | `true` (a write or `ClearChangeMasks` notifies) | `init`, default `true` (the application calls `ClearChangeMasks` after a change, as before) | `init`, default `Io is IValueMonitor` |
| `Monitor` (`IValueMonitor?`) | `null` | `init`, default `null` | `Io as IValueMonitor` |

`ReportsChanges = false` declares "cannot push: sample me". `Monitor` receives
start/stop notifications for the pushed items of its variables only: a sampled
item is polled, so a device subscription opened for it would report values no
item receives (`Always` therefore never starts a monitor).

One `MonitoredValue` exists per monitored variable per node manager (not per
monitored item). Its `SamplingInterval` is the **effective** interval: the
smallest revised sampling interval of the variable's Value items that are not
`Disabled`. The registry recomputes it after every monitored-item batch
(create, modify, delete, set monitoring mode, transfer, restore, manager
reload) and sends one `StartMonitoringAsync` per `IValueMonitor` with the
values that started or whose interval changed, and one `StopMonitoringAsync`
with those that lost their last item. Notifications are serialized per manager
by the registry's own gate, after the monitored-item gate is released (a slow
device does not hold up monitored-item management of other nodes), so a source
never sees a stop overtake its start.

`MonitoredValue.ReportAsync(value)` goes to the manager's sink, which hands
the value to the variable's `MonitoredNode2` as a Value change with the
reported value as the snapshot: the same channel, back-pressure, permission
check, filter, index range and data encoding as a `ClearChangeMasks` change,
without reading the source again. Reporting a value for a variable that is no
longer monitored reaches no item. Every report, monitored or not, is also
stored as the variable's cached value, status code and timestamp (atomically,
last-writer-wins, without setting the Value change mask, so a later
`ClearChangeMasks` does not deliver it twice). A Read with `maxAge` > 0 is
answered from that cache while it is young enough (decision 4).

### Sampler policy (`Opc.Ua.Server`)

```csharp
public enum ValueSamplingPolicy
{
    Auto,    // sample only Value items whose source has ReportsChanges == false (default)
    Always,  // sample every data-change item (the former useSamplingGroups: true)
    Never    // never sample; values reach items only when pushed (the former default)
}
```

`AsyncCustomNodeManager` (and `FluentNodeManagerBase`) take
`ValueSamplingPolicy samplingPolicy` instead of `bool useSamplingGroups`;
`AsyncCustomNodeManager.SamplingPolicy` reports it. The two monitored-item
engines are no longer selectable. One internal manager
(`ValueMonitoringManager`) owns both halves:

- push fan-out: one `MonitoredNode2` per monitored node (what
  `MonitoredNodeMonitoredItemManager` did) - all event items, and every
  data-change item whose value is pushed;
- the shared sampler: `SamplingGroupManager` (what
  `SamplingGroupMonitoredItemManager` did), created on first use, only for the
  items the policy samples.

The decision is made per item when it is created or restored, from the node's
value source at that moment, and the item stays with its half until it is
deleted. A sampled item's revised sampling interval is rounded to the sampling
group rates, as before; a pushed item's is not. Changing a variable's
`ValueSource` later does not move existing items (documented; a reload of the
manager re-creates them).

Default behaviour: `Auto` with stored and callback sources reporting changes
equals the former default (`useSamplingGroups: false`); `Always` equals
`useSamplingGroups: true`. External sources without an `IValueMonitor` are
sampled under `Auto` - they have no other way to reach subscribers.

## Locking model

`m_writeSemaphore` is removed. `AsyncCustomNodeManager` holds an internal
`NodeOperationLocks` (an async lock keyed by `NodeId`, entries reference counted
and removed when free):

| Operation | Serialized by |
| --- | --- |
| Write of a callback Value, any non-Value attribute, or a stored Value that reads before it writes (index range, OptionSet merge, auditing, Property, node middleware) | the node's lock, per operation (read-merge-write, audit old value, semantic-change compare and commit are atomic per node) |
| Plain write of a stored Value | no lock: the commit is atomic in `BaseVariableState`; concurrent writers of one node are last-writer-wins. Measured: with 20 sessions writing the same 100 nodes, locking every write cost 7 % throughput and +25 % CPU per write against the old manager lock (an async hand-off per contended node) |
| Deferred external Value write | no node lock: the `IValueIo` owns ordering of its device. The cache commit after the batch is atomic in `BaseVariableState` |
| HistoryUpdate | no manager lock: the historian serializes updates per node (since #5274); the old write lock only covered the classification loop |
| Read, sampling, Call | no manager or node lock (unchanged) |
| Monitored-item management | `m_monitoredItemSemaphore` (unchanged) |

Locks are never held across operations of a request, so two requests that
write the same nodes in opposite order cannot deadlock. Two operations of one
request on the same node run in request order (the loop is sequential).
Writes to different nodes from concurrent requests run concurrently.

Concurrency contract for implementers (documented in NodeManagers.md):

- A `CallbackValueSource` write callback can run concurrently for different
  variables, never for the same variable from the Write service.
- `IValueIo.ReadAsync`/`WriteAsync` can run concurrently (different requests,
  the sampler, single accesses); an implementation that needs ordering per
  device serializes itself.
- `IValueMonitor` notifications for one manager are serialized;
  `MonitoredValue.ReportAsync` may be called from any thread, concurrently.
- A Write service override that relied on the manager lock to serialize with
  other writes must take its own lock.

## Mapping onto the routed operations

| Routed call | Value I/O | Monitoring |
| --- | --- | --- |
| `ReadAsync(ReadOperation slice)` | batched `IValueIo.ReadAsync` | - |
| `WriteAsync(WriteOperation slice)` | per-node lock or batched `IValueIo.WriteAsync`, then `ClearChangeMasks` | pushed items get the change |
| `CreateMonitoredItemsAsync` | initial value read (single) | policy decides push or sampler; registry starts the source |
| `ModifyMonitoredItemsAsync`, `SetMonitoringModeAsync` | - | registry updates the effective interval / stops |
| `DeleteMonitoredItemsAsync` | - | registry stops when the last item goes |
| `TransferMonitoredItemsAsync`, durable restore | - | registry re-counts |
| `HistoryUpdateAsync` | - (history provider) | - |

## Decisions

1. Plain stored Value writes stay lock-free: concurrent writers of one node are
   last-writer-wins, and `ValidateValueWrite` can run concurrently for one
   node. Documented in the concurrency contract.
2. Batched external writes keep running without node locks: the `IValueIo`
   orders the writes of its device; a single `WriteAttributeAsync` on the same
   variable is not ordered against a batch.
3. A reported value updates the variable cache (see Push-first monitoring).
4. A Read with `maxAge` > 0 answers the Value of an external variable from that
   cache when the server received it from the source (a report or an accepted
   write) no more than `maxAge` ms before the read; `maxAge >= Int32.MaxValue`
   accepts any age, `maxAge = 0` always reads the `IValueIo`. The age is the
   server's receive time (`ValueReadRequest.CachedAt`), not the source
   timestamp: a report-on-change source leaves unchanged values with old source
   timestamps, and Part 4 measures MaxAge against the ServerTimestamp. Any other
   store of the value (`Value` / `StatusCode` setters, node load) invalidates the
   receive time, so it is never served as a source value. The served
   ServerTimestamp is the receive time. Reads of the I/O do not refresh the
   cache.

## Deferred

1. Moving an item between push and sampler when the value source changes at
   runtime (today: only on manager reload / re-create).

## Open questions

1. Manager middleware on sampled reads (open question 5 of option 4) is still
   not applied; reported values skip it as well (node middleware runs around
   reported values).
2. `IValueMonitor` for non-Value attributes (today Value only).
