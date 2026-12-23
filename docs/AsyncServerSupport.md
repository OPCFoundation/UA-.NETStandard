<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Support of the TAP (Task Asynchronous Pattern) for server operations

This guide is for server developers who write custom node managers. It
explains how the server runs requests with the Task Asynchronous Pattern
(TAP, `async`/`await`), how `AsyncCustomNodeManager` locks and notifies, and
how to write a node manager that awaits I/O without blocking a request worker.

Earlier versions also dispatched server operations through the APM
(`IAsyncResult`, Begin/End) pattern and synchronous node managers. Both are
gone in 2.1: every service call reaches the node managers asynchronously.

The server library provides these TAP features:

- Task-based `RequestQueue` and `TransportListenerCallback`
- Generated code and `MasterNodeManager` support Task-based operations.
- The `IAsyncNodeManager` interface supports fully asynchronous node managers.

Node managers derive from `AsyncCustomNodeManager` or use
`FluentNodeManagerBase` / the `[NodeManager]` source generator. To move an
existing synchronous node manager, see the [Migration Guide](MigrationGuide.md)
and [Node managers in 2.1](migrate/2.1/node-managers.md).

## Contents

- [Upgrading an existing server](#upgrading-an-existing-server)
- [Async method calls](#async-method-calls)
- [AsyncCustomNodeManager](#asynccustomnodemanager)
  - [Registering an AsyncCustomNodeManager](#registering-an-asynccustomnodemanager)
  - [Async browse iteration](#async-browse-iteration)
  - [Locking strategy](#locking-strategy)
    - [1. Per-node write serialization](#1-per-node-write-serialization)
    - [2. Monitored-item semaphore — `m_monitoredItemSemaphore`](#2-monitored-item-semaphore--m_monitoreditemsemaphore)
    - [3. Per-node locking for read and attribute access](#3-per-node-locking-for-read-and-attribute-access)
  - [Monitored-item manager selection](#monitored-item-manager-selection)
  - [Fully asynchronous change notifications](#fully-asynchronous-change-notifications)
  - [Creating a custom node manager](#creating-a-custom-node-manager)

## Upgrading an existing server

- Derive from `AsyncCustomNodeManager`, the base class for fully asynchronous
  node managers; see [AsyncCustomNodeManager](#asynccustomnodemanager).
- Register it through an `IAsyncNodeManagerFactory`.
- `IAsyncNodeManager` combines the per-service asynchronous interfaces, such as
  `ICallAsyncNodeManager`, `IReadAsyncNodeManager`, `IWriteAsyncNodeManager`,
  `IHistoryReadAsyncNodeManager`, `IBrowseAsyncNodeManager` and the
  monitored-item interfaces, so `MasterNodeManager` calls every service
  asynchronously.
- The server supports fully asynchronous node managers that implement
  `IAsyncNodeManager`. Register one with
  `StandardServer.AddNodeManager(IAsyncNodeManagerFactory)` or, in a hosted
  server, `IOpcUaServerBuilder.AddNodeManager<TFactory>()`. The runtime
  identifies a node manager by its instance: a wrapper around another manager
  is a separate manager.

## Async method calls

`AsyncCustomNodeManager` dispatches method calls asynchronously. A method has
one call binding, `MethodState.OnCall`, a `MethodCallHandler` that returns
`ValueTask<ServiceResult>`. Generated method state classes add a typed `OnCall`
whose handler receives the decoded input arguments and returns a typed result,
for example `UpdateCertificateMethodState.OnCall`. Wrap a synchronous handler
with `MethodCall.FromSync`:

```csharp
method.OnCall = async (context, call) =>
{
    Variant result = await ComputeAsync(call.InputArguments, context.CancellationToken)
        .ConfigureAwait(false);
    call.OutputArguments[0] = result;
    return ServiceResult.Good;
};
```

See [Value sources and method binding](migrate/2.1/node-managers.md#value-sources-and-method-binding).

## AsyncCustomNodeManager

`AsyncCustomNodeManager` is the recommended base class for building fully async, TAP-native node managers.
It implements `IAsyncNodeManager` **directly**, and all virtual methods are `async ValueTask`-returning,
so there is no boilerplate wrapping of synchronous code inside `Task.Run` or similar helpers.

### Registering an AsyncCustomNodeManager

Implement `IAsyncNodeManagerFactory` and pass it to the `IAsyncNodeManagerFactory`
overload of `StandardServer.AddNodeManager`:

```csharp
public sealed class MyNodeManagerFactory : IAsyncNodeManagerFactory
{
    public ArrayOf<string> NamespacesUris => ["http://my.org/UA/Data/"];

    public ValueTask<IAsyncNodeManager> CreateAsync(
        INodeProviderContext server,
        ApplicationConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        return new ValueTask<IAsyncNodeManager>(new MyNodeManager(server, configuration));
    }
}

server.AddNodeManager(new MyNodeManagerFactory());
```

In a hosted server use `IOpcUaServerBuilder.AddNodeManager<MyNodeManagerFactory>()`.

### Async browse iteration

Every hook a custom node manager overrides is awaitable, including browse
operations. `AsyncCustomNodeManager.BrowseAsync` and
`TranslateBrowsePathAsync` iterate an `INodeBrowser` with
`NextAsync(CancellationToken)` instead of `Next()`. A browser can therefore
fetch data from an underlying system asynchronously. For example, it can
retrieve references from another server without occupying a request worker
with a blocking call. The default `NextAsync` wraps `Next()`, so the browsers
provided by the stack and existing custom browsers continue to work.
See [NodeManagers.md](NodeManagers.md#threading-contract-for-nodes-and-browsers)
for the browser contract.

### Locking strategy

`AsyncCustomNodeManager` serializes writes per node and monitored-item
management with an awaitable semaphore, while leaving node-state
synchronization inside `NodeState`. There is no manager-wide write lock.

The following describes the implementation, not locks that application callers
should acquire. Use the manager's service, lifecycle, and fluent APIs so operation
admission, cancellation, and disposal remain coordinated.

#### 1. Per-node write serialization

Write operations on the same node run one after another, in request order, when
they read before they write or run node code (callback sources, node middleware,
index range and OptionSet merges, Properties, auditing); a plain stored Value
write commits atomically without a lock. Writes to different nodes never wait for
each other, even within one Write request or across sessions. A slow write
callback therefore delays only later writes to its own node. Value writes to an `ExternalValueSource` are collected per `IValueIo`
and written in one `WriteAsync` batch after the request's other writes; the
`IValueIo` serializes concurrent batches for the same address itself.
History updates take no manager lock: the historian serializes per node.

Read operations do not wait for writes. Per-node serialization does not turn
external updates or several attribute accesses into a transaction; use the node
APIs for state access. See the
[concurrency contract](NodeManagers.md#concurrency-contract-for-value-sources)
for what value sources and callbacks may assume.

#### 2. Monitored-item semaphore — `m_monitoredItemSemaphore`

A second `SemaphoreSlim(1, 1)` serializes **monitored-item management**
operations. It keeps subscription state consistent without blocking reads
or writes. The semaphore protects:

- create, modify, and delete operations
- monitoring-mode changes
- event subscriptions and condition refresh
- monitored-item transfers

#### 3. Per-node locking for read and attribute access

Reads do not acquire a manager-wide lock. `NodeState` synchronizes attribute and
collection access internally; the async manager awaits `ReadAttributeAsync` so that
asynchronous value handlers can complete without blocking a thread.

**Do not use `lock (node)` or `lock (handle.Node)`.** Those monitors do not coordinate
with the node's private locks and cannot protect its state. Use the node's attribute,
child, and reference APIs instead. Individually synchronized operations do not form
an atomic multi-attribute transaction.

See the [threading contract for nodes and browsers](NodeManagers.md#threading-contract-for-nodes-and-browsers)
for supported operations, snapshot boundaries, and browser ownership.

### Monitored-item manager selection

Monitoring is push-first. Each data-change item either receives the changes its
value source pushes, or is polled by the manager's shared sampler. The manager
decides per item, from the value source of its node and the
`ValueSamplingPolicy` passed to the constructor:

```csharp
// Default: push, and sample only sources that cannot report their changes
public MyNodeManager(INodeProviderContext server, ApplicationConfiguration config)
    : base(server, config) { }

// Sample every data-change item (the former useSamplingGroups: true)
public MyNodeManager(INodeProviderContext server, ApplicationConfiguration config)
    : base(server, config, ValueSamplingPolicy.Always) { }
```

| Policy | Pushed | Sampled |
| --- | --- | --- |
| `Auto` (default) | stored and callback values; external sources whose `IValueIo` is an `IValueMonitor`; non-Value attributes; events | Value items of sources with `ReportsChanges == false` (an external source without a monitor) |
| `Always` | events | every data-change item |
| `Never` | everything | nothing |

- **Pushed items**: writes and `ClearChangeMasksAsync` reach subscribers at once
  (see [Fully asynchronous change notifications](#fully-asynchronous-change-notifications)).
  A source that monitors its values is told when to start and stop, with the
  fastest sampling interval of its enabled items, and reports values through
  `MonitoredValue.ReportAsync`. No thread is created per subscription.
- **Sampled items**: one shared sampler, created on first use, reads the values at
  the negotiated `SamplingInterval`, in one batch per group and manager. Writes reach
  subscribers at the next sample.

The two engines of 2.0 (`MonitoredNodeMonitoredItemManager` and
`SamplingGroupMonitoredItemManager`) are now internal halves of this one manager.

### Fully asynchronous change notifications

`AsyncCustomNodeManager` sends value changes and events to monitored items
through an asynchronous push path. This path does not block a thread when a
node uses an asynchronous value-read handler or when the per-node notification
channel applies back-pressure.

The per-node channel admits two pending notifications behind the active consumer. Each
notification retains its enqueue-time attribute values, including large structures and subscriber-specific
copies. Producers asynchronously wait when that bound is reached; accepted data changes and
events are preserved in order rather than discarded. Await the asynchronous reporting APIs
so a slow consumer cannot accumulate thousands of retained snapshots.

Subscriber-specific access checks use values captured for that subscriber at enqueue time.
A subscriber joining behind an already queued change does not inherit the reporter's denied
value when no value was captured for the new subscriber. It receives its initial value and
subsequent changes instead. The dispatcher does not reread the node for that notification,
because a reread could return a later value. Subscribers denied access receive the corresponding error.
Captured subscriber-specific values also retain their session and identity attribution.
Attaching or transferring an item before dispatch cannot make it inherit an older owner's
captured value or unauthenticated access-denied result.

`NodeState` exposes asynchronous counterparts of its change-notification API alongside the existing synchronous members:

| Synchronous | Asynchronous |
|-------------|--------------|
| `ClearChangeMasks(context, includeChildren)` | `ClearChangeMasksAsync(context, includeChildren, ct)` |
| `OnStateChanged` / `StateChanged` | `OnStateChangedAsync` / `StateChangedAsync` |
| `ReportEvent(context, e)` | `ReportEventAsync(context, e, ct)` |
| `OnReportEvent` | `OnReportEventAsync` |

These additions do not break existing synchronous callers or sinks.
`MonitoredNodeMonitoredItemManager` wires the asynchronous sinks. After a
successful write, `AsyncCustomNodeManager.WriteAsync` flushes changes by
awaiting `handle.Node.ClearChangeMasksAsync(...)`.

The asynchronous sink reads each monitored attribute through
`NodeState.ReadAttributeAsync`. For a variable, the value comes from its
`ValueSource` (stored, callback or external; see
[Value sources](NodeManagers.md#value-sources)). The
sink then enqueues that snapshot through the bounded per-node channel and
awaits completion. It reads the value before enqueueing the change, so each
notification captures the node value at the time of the change. Awaiting both
operations keeps the producing thread from blocking.

The synchronous `ClearChangeMasks` and `ReportEvent` methods also drive the
asynchronous sinks. They complete inline when the node is synchronously
readable and the channel has capacity. They block the calling thread only
while an asynchronous read is in flight or the channel is full. Prefer the
asynchronous methods in code that can await.

Each monitored item's queue controls overflow and discard behavior,
including FIFO/LIFO `DiscardOldest` and the `Overflow` status bit. The shared
per-node channel does not drop notifications. As a result, the configured
queue policy applies to the full stream of changes.

### Creating a custom node manager

Derive from `AsyncCustomNodeManager` and override only the virtual methods you need:

```csharp
public class MyNodeManager : AsyncCustomNodeManager
{
    public MyNodeManager(INodeProviderContext server, ApplicationConfiguration config)
        : base(server, config, "http://my.org/UA/Data/")
    {
    }

    public override async ValueTask CreateAddressSpaceAsync(
        IDictionary<NodeId, IList<IReference>> externalReferences,
        CancellationToken cancellationToken = default)
    {
        await base.CreateAddressSpaceAsync(externalReferences, cancellationToken)
                  .ConfigureAwait(false);

        // build your nodes here
        var myVar = new BaseDataVariableState(null);
        myVar.NodeId  = new NodeId("MyVar", NamespaceIndex);
        myVar.Value   = 42;
        await AddNodeAsync(SystemContext, default, myVar, cancellationToken)
              .ConfigureAwait(false);
    }
}
```
