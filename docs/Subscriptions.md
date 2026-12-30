<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Subscriptions and Monitored Items Service Set

[Lazy complex type delivery](ComplexTypes.md#lazy-complex-types-in-the-client) determines whether structured
values reach the application materialized or as retained envelopes, including on the first notification.

The OPC UA Subscription and MonitoredItems service sets (Part 4 §5.13
and §5.14) are exposed through three layered client APIs in this
stack:

1. **Classic `Opc.Ua.Client.Subscription`** — the historical
   event-driven API. Items added with
   `subscription.AddItem(item); subscription.ApplyChangesAsync()`;
   notifications delivered through the per-item `Notification` event
   or a per-subscription `NotificationMessageHandler`
   (`ISubscriptionNotificationMessageHandler`).
2. **V2 `ISubscriptionManager` / `ISubscription`** — the options-based
   callback API in `src/Opc.Ua.Client/Subscription/`. Items added
   with `subscription.MonitoredItems.TryAdd(name, options, out _)`;
   notifications delivered through `ISubscriptionNotificationHandler`
   callbacks. The default engine on `ManagedSession`.
3. **`IStreamingSubscription`** — a thin `IAsyncEnumerable<T>`
   abstraction on top of the V2 engine for state-machine waits and
   short-lived monitoring.

**Recommendation:** new code should use the V2 surface
(`ISubscriptionManager` for long-lived application subscriptions,
`IStreamingSubscription` for short-lived / await-until-X scenarios).
The classic API stays supported for migration and continues to ship
in `Opc.Ua.Client.Subscription`; an internal bridge forwards classic
subscriptions onto the V2 publish pipeline when the V2 engine is
active, so existing classic-API code keeps working alongside V2.

For the full engine comparison (publish-pipeline ownership, worker
pools, when to pick which) see
[Sessions: subscription engines](Sessions.md#5-subscription-engines).

## Contents

- [Quick reference](#quick-reference)
- [Streaming subscriptions](#streaming-subscriptions)
  - [Obtaining an `IStreamingSubscription`](#obtaining-an-istreamingsubscription)
  - [Subscribing to data changes](#subscribing-to-data-changes)
  - [Subscribing to events](#subscribing-to-events)
  - [Composing streams](#composing-streams)
  - [Lifecycle, cancellation, disposal](#lifecycle-cancellation-disposal)
  - [Pairing with `AlarmClient`](#pairing-with-alarmclient)
- [Server retransmission queues](#server-retransmission-queues)
- [Publish acknowledgements](#publish-acknowledgements)
  - [Acknowledgement providers](#acknowledgement-providers)
- [Publishing during session recovery](#publishing-during-session-recovery)
  - [Refreshing managed monitored values after recovery](ManagedSubscriptionValueRefresh.md)
  - [Refreshing classic monitored values when ResendData fails](#refreshing-classic-monitored-values-when-resenddata-fails)
- [Triggering (SetTriggering)](#triggering-settriggering)
  - [Declarative triggering](#declarative-triggering)
  - [Imperative triggering](#imperative-triggering)
  - [Cancellation semantics](#cancellation-semantics)
  - [N:M relationships](#nm-relationships)
  - [Save / load / restore behavior](#save--load--restore-behavior)
  - [Error handling](#error-handling)
- [Unbounded monitored items](#unbounded-monitored-items)
  - [How it works](#how-it-works)
  - [Affinity — pinning items to the same partition](#affinity--pinning-items-to-the-same-partition)
  - [Configuration](#configuration)
  - [Snapshot, save / load, and transfer](#snapshot-save--load-and-transfer)
  - [Durable subscriptions](#durable-subscriptions)
  - [Performance](#performance)
  - [Limitations and roadmap](#limitations-and-roadmap)
- [Classic → V2 surface mapping](#classic--v2-surface-mapping)
  - [Subscription lifecycle](#subscription-lifecycle)
  - [Notifications and callbacks](#notifications-and-callbacks)
  - [Subscription-level service operations](#subscription-level-service-operations)
  - [Monitored-item management](#monitored-item-management)
  - [Per-item runtime](#per-item-runtime)
  - [Persistence (save / load)](#persistence-save--load)
  - [Tuning knobs](#tuning-knobs)
  - [Engine wiring](#engine-wiring)
  - [Per-item options mapping](#per-item-options-mapping)
- [Three-API summary](#three-api-summary)
- [Reference](#reference)

## Quick reference

| Concern | API |
|---|---|
| Add a V2 subscription | `session.AddSubscription(handler, SubscriptionOptions)` (or `ISubscriptionManager.Add`) |
| Add a monitored item | `subscription.MonitoredItems.TryAdd(name, IOptionsMonitor<MonitoredItemOptions>, out _)` (or `subscription.TryAddMonitoredItem(name, nodeId, configure, out _)` extension) |
| Set triggering — declarative | `MonitoredItemOptions.TriggeredByNames` (`IReadOnlyList<string>`) at item-add time |
| Set triggering — imperative | `ISubscription.SetTriggeringAsync(IMonitoredItem, add, remove, ct)` returning `SetTriggeringResult` |
| Triggering — name-based fluent | `ISubscription.SetTriggeringAsync(string trigName, params string[] tgtNames)` |
| Triggering — navigation | `IMonitoredItem.TriggeringItems` / `IMonitoredItem.TriggeredItems` (N:M) |
| Save / load subscriptions | `session.SaveSubscriptionsAsync(stream)` / `session.LoadSubscriptionsAsync(stream, factory)` |
| Stream — get streaming subscription | `ManagedSession.DefaultStreaming` |
| Stream — construct manually | `new StreamingSubscription(subscriptionManager, options?)` |
| Stream — subscribe one variable | `streaming.SubscribeDataChangesAsync(nodeId, options?, ct)` |
| Stream — subscribe many variables | `streaming.SubscribeDataChangesAsync(IReadOnlyList<NodeId>, ...)` |
| Stream — subscribe to events | `streaming.SubscribeEventsAsync(notifierId, EventFilter, options?, ct)` |
| Stream — wait until predicate | `.TakeUntilAsync(predicate)` |
| Stream — cap by wall-clock time | `.WithTimeoutAsync(timeout)` |
| Stream — take N items | `.TakeAsync(count)` |
| Stream — buffer first N | `.BufferedAsync(count)` |
| Stream — typed alarms | `streaming.SubscribeAlarmsAsync(notifierId, filter?)` |

## Streaming subscriptions

`IStreamingSubscription` exposes OPC UA subscription notifications as
`IAsyncEnumerable<T>` streams. Each `SubscribeXxxAsync` call adds a
monitored item to a shared, lazy-created OPC UA subscription and pipes
notifications through a `System.Threading.Channels.Channel<T>`.
Disposing the enumerator removes the monitored item.

This API sits on top of the V2 subscription engine
(`src/Opc.Ua.Client/Subscription`). It is **not** a replacement
for either the classic or V2 callback-based API — it is a thin
abstraction targeted at three concrete client scenarios:

- **State-machine waits** — "subscribe, observe transitions until X,
  unsubscribe".
- **Short-lived monitoring** — "I need a sample for 30 seconds".
- **Typed alarm streaming** — Part 9 alarm records via
  `AlarmStreamExtensions` (see [AlarmsAndConditions.md](AlarmsAndConditions.md)).

For long-lived application subscriptions, the callback-based
`ISubscriptionManager.Add` + `ISubscriptionNotificationHandler` API
remains the right choice (see
[Sessions: DefaultSubscriptionEngine (V2)](Sessions.md#defaultsubscriptionengine-v2)).

### Obtaining an `IStreamingSubscription`

`ManagedSession.DefaultStreaming` lazily constructs a shared instance
the first time it is accessed and disposes it when the session is
disposed.

```csharp
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .ConnectAsync(ct);

IStreamingSubscription streaming = session.DefaultStreaming;
```

If you need to bind to a specific `ISubscriptionManager` (for example
in tests or with the raw `Session`'s V2 engine), construct directly:

```csharp
if (!session.TryGetSubscriptionManager(out var manager))
{
    throw new InvalidOperationException("A V2 subscription engine is required.");
}
await using var streaming = new StreamingSubscription(
    subscriptionManager: manager,
    subscriptionOptions: new SubscriptionOptions
    {
        PublishingInterval = TimeSpan.FromMilliseconds(250),
        KeepAliveCount = 10,
        LifetimeCount = 100,
    });
```

The underlying OPC UA subscription is **not** created until the first
`SubscribeXxxAsync` call. Once created it is shared by every active
`SubscribeXxxAsync` enumerator on this `StreamingSubscription`.

### Subscribing to data changes

```csharp
await foreach (DataValueChange change in streaming
    .SubscribeDataChangesAsync(VariableIds.Server_ServerStatus_CurrentTime, ct: ct)
    .ConfigureAwait(false))
{
    Console.WriteLine($"{change.MonitoredItem?.Name}: {change.Value}");
}
```

For multiple variables in a single stream:

```csharp
var nodes = new[]
{
    VariableIds.Server_ServerStatus_CurrentTime,
    VariableIds.Server_ServerStatus_SecondsTillShutdown,
};

await foreach (DataValueChange change in streaming
    .SubscribeDataChangesAsync(nodes, options: new MonitoredItemOptions
    {
        SamplingInterval = TimeSpan.FromMilliseconds(500),
        QueueSize = 5,
    }, ct: ct).ConfigureAwait(false))
{
    Console.WriteLine($"{change.MonitoredItem?.ClientHandle}: {change.Value}");
}
```

Each `MonitoredItemOptions` is treated as a template; only `StartNodeId`
is overridden internally per node.

### Subscribing to events

```csharp
EventFilter filter = AlarmConditionTypeRecord.EventFilters.Build();

await foreach (EventNotification evt in streaming
    .SubscribeEventsAsync(ObjectIds.Server, filter, ct: ct)
    .ConfigureAwait(false))
{
    // Raw access; for typed records use SubscribeAlarmsAsync.
    Console.WriteLine($"#{evt.Fields.Count} fields");
}
```

`SubscribeEventsAsync` does *not* validate the filter. Use the
generated `{Type}Record.EventFilters.Build()` factories for Part 9 and
other modelled event types, or any custom
`SimpleAttributeOperand`-based filter; see
[Alarms and Conditions](AlarmsAndConditions.md).

For error-free event filters, `CreateMonitoredItems` and `ModifyMonitoredItems`
return a null `FilterResult` (OPC 10000-4 §5.13.2.2). If a select clause is
rejected, `EventFilterResult` reports one status per clause in request order,
including `Good` for the accepted clauses (§7.22.3).

### Composing streams

`StreamingSubscriptionExtensions` ships four LINQ-style helpers
designed for the bounded-observation use cases. They wrap the source
`IAsyncEnumerable<T>` and stop iterating (which disposes the
underlying enumerator and the monitored item) when their condition
fires.

```csharp
// 1) Wait until a predicate matches, then return the matching item.
DataValueChange completed = await streaming
    .SubscribeDataChangesAsync(buildProgressVariable)
    .TakeUntilAsync(c => c.Value.WrappedValue.TryGetValue(out double progress) && progress >= 100.0)
    .LastAsync(ct);

// 2) Cap by wall-clock time. Completes silently when the timeout elapses.
List<DataValueChange> samples = await streaming
    .SubscribeDataChangesAsync(sensor)
    .WithTimeoutAsync(TimeSpan.FromSeconds(30))
    .ToListAsync(ct);

// 3) Take exactly N values.
List<DataValueChange> firstThree = await streaming
    .SubscribeDataChangesAsync(sensor)
    .TakeAsync(3)
    .ToListAsync(ct);

// 4) Buffer N items into a list — for one-shot snapshots.
IReadOnlyList<DataValueChange> snapshot = await streaming
    .SubscribeDataChangesAsync(sensor)
    .BufferedAsync(count: 10, ct);
```

`TakeUntilAsync` yields the matching item *last*, so callers can grab
the transition value with `LastAsync` / a terminating handler.

### Lifecycle, cancellation, disposal

Each stream has a bounded local buffer, including the default data-change
subscription. Its capacity is `max(1, QueueSize) * monitoredItemCount`, capped
at `int.MaxValue`; event streams default to ten entries per monitored item.
When full, `DiscardOldest` chooses between evicting the oldest buffered entry
and discarding the incoming entry. `StreamingSubscription.DroppedNotificationCount`
reports the cumulative local drops across data-change and event streams.

For a multi-node stream, this is one shared queue, not a per-node allocation.
With `DiscardOldest` enabled, a busy node can evict a quiet node's only queued
value. There is no local guarantee that each node's latest value remains buffered,
and overflow increments the drop counter rather than failing the stream. Use
separate single-node streams, consumed independently, when per-node retention is
required. Server-side per-monitored-item queues do not change this local policy.

The streaming subscription guarantees three invariants:

1. **Lazy subscription creation.** No OPC UA `CreateSubscription`
   round-trip happens until your first `SubscribeXxxAsync` call.
2. **Reference-counted monitored items.** Each call adds a monitored
   item; disposing the enumerator (end of the `await foreach`, an
   exception, or explicit `await using`) removes that monitored item.
   The underlying subscription stays alive for other enumerators.
3. **Disposal order.** Disposing the `StreamingSubscription` completes
   all open channels and attempts to delete the underlying OPC UA subscription.
   Disposing the `ManagedSession` calls this for you.

V2 subscription disposal gives each server-side delete a separate five-second
cancellation deadline. Local cleanup does not wait indefinitely for an unavailable
server. A failed or timed-out delete is logged; it does not prove remote deletion,
and the server may retain the subscription until its configured lifetime expires.

Publish workers survive recovery for subscriptions that the V2 engine actually
created. A never-created subscription does not inherit worker retention from a
classic subscription or a V2 subscription that has already been removed.
An intentionally disabled or deleted subscription likewise contributes no
retained demand until it is created again.

Cancellation propagates the natural way: pass a `CancellationToken` to
`SubscribeXxxAsync` *or* the outer `await foreach` (via
`WithCancellation`). When the token fires the enumerator stops, the
finally block removes the monitored item, and the loop body throws
`OperationCanceledException`.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
try
{
    await foreach (DataValueChange change in
        streaming.SubscribeDataChangesAsync(sensor, ct: cts.Token))
    {
        Process(change);
    }
}
catch (OperationCanceledException) { /* expected */ }
```

### Pairing with `AlarmClient`

The streaming subscription and `AlarmClient` are complementary:

- `IStreamingSubscription` delivers the *events* (raw or typed).
- `AlarmClient` calls the *methods* (acknowledge, shelve, suppress,
  reset, etc.).

```csharp
AlarmClient alarms = session.GetAlarmClient();
IStreamingSubscription streaming = session.DefaultStreaming;

await foreach (ConditionTypeRecord rec in streaming
    .SubscribeAlarmsAsync(ObjectIds.Server)
    .TakeUntilAsync(r =>
        r is AlarmConditionTypeRecord a &&
        a.ConditionId == myAlarmId &&
        a.ActiveStateId == true))
{
    if (rec is AlarmConditionTypeRecord active && active.ActiveStateId == true)
    {
        await alarms.AcknowledgeAsync(
            active.ConditionId,
            active.EventId,
            new LocalizedText("en", "Auto-acked")).ConfigureAwait(false);
    }
}
```

See [AlarmsAndConditions.md](AlarmsAndConditions.md) for the typed
record hierarchy.

## Server retransmission queues

On the server, newly created monitored items remain provisional until
the subscription rechecks ownership and deletion after node-manager
creation. If transfer, session detachment, deletion, or cancellation wins,
normal node-manager deletion releases those unattached items.

Publish, queued Publish, Republish, and persistence consumers receive
deep notification snapshots. Acknowledgement, eviction, or queue disposal
can recycle the retained pooled graph without changing a response still
waiting for encoding or a captured retransmission/durable snapshot.
Pooling remains enabled for the retained notifications.

Retained notifications belong to the session's authenticated and effective
identity and role grants. Activating a different identity or changing those
grants retires queued values, events, aggregate state, and retransmission
messages before the new identity can publish them. Renewing a token without
changing the principal or grants preserves the queue. A response already
admitted under the previous identity can finish encoding its leased snapshot;
it does not grant the new identity access to retained messages.

Event subscription transfer checks the destination session's notifier
permissions and channel restrictions before preparing node-manager transfer
work. An incompatible destination cannot acquire the subscription. Delivery
also rechecks current notifier restrictions, including namespace defaults.

The server retains notification messages for acknowledgement and Republish
(Part 4 §5.14). When a new batch exceeds the configured retransmission capacity,
only the excess oldest retained messages are evicted. The remaining sequence
numbers, persistence removal deltas and discarded-unacknowledged-message
diagnostics describe the same retained queue. An oversized new batch is trimmed
to capacity before it displaces older messages.

The per-session Publish request limit counts only requests still awaiting a
response. Cancellation, timeout, normal completion and session/server teardown
release a request's admission exactly once; a completed request does not prevent
the client from queuing its replacement while a long keep-alive is pending.

Publish from a live session without subscriptions returns `BadNoSubscription`,
regardless of other sessions' subscriptions. A closing session retains
`BadSessionClosed`. The Republish request and requested-message diagnostic
counters remain equal, with one increment per authorized request; the
successful-message counter advances only when a message is returned.

## Publish acknowledgements

V2 Publish request timeouts account for concurrent workers waiting on a quiet
subscription. With `K` equal to the largest server-revised publishing interval
times keep-alive count, and `W` equal to the current worker count (at least one),
the initial budget is `W * K + max(K, 1 second)`, capped at 30 minutes and rounded
up to whole milliseconds. The extra period, with a one-second minimum, provides
scheduling headroom rather than assuming queued keepalives arrive exactly on
their deadlines. Each worker retains its larger budget across subsequent
requests; timeout retries add one second without exceeding the same cap.
Settings and worker count are checked again after acknowledgement preparation.

The server's enclosing request lifetime still enforces the Publish timeout hint.
The session Publish queue's separate 500 ms timer grace does not extend it.
Acknowledgements are processed before waiting for a response, so a timed-out
request may already have removed the acknowledged message. Its later absence
from the retransmission queue is not proof of a successful acknowledgement
result at the client. Cancellation and `NotRetained` outcomes are unchanged.
Scheduling delays beyond the margin, or keepalive/worker configurations whose
required budget exceeds the cap, can still time out.

V2 Publish workers select at least one queued acknowledgement when the queue is
non-empty, even when there are more workers than pending acknowledgements.
Progress does not depend on the worker entering its wait-for-ack path: that wait
can be skipped when Publish latency exceeds the publishing interval or the server
reports `MoreNotifications`. A quiet subscription therefore does not need another
notification or a reduction in the worker count to release its pending acknowledgement.

Each queued acknowledgement remembers the subscription that produced it and that
subscription's message generation. Just before a Publish request is sent (and when a
failed request returns its acknowledgements to the queue), an entry is discarded if:

- its subscription was removed, deleted or recreated, or now uses another server id;
- the server reused its server id for a subscription created later. The most recently
  created subscription owns a reused id, and Publish responses for that id are
  dispatched to it;
- a later Publish response for the subscription no longer lists the message in
  `availableSequenceNumbers`, so the server has already removed it (Part 4, 5.14.5.2);
- a data response for the subscription listed no available sequence numbers, which
  means the server has no retransmission queue. Part 4 says the client should then
  not acknowledge.

This prevents a late acknowledgement from confirming a message of a different subscription
that the client never processed, and keeps deferred acknowledgements from accumulating for
messages the server already discarded. Because stale entries are filtered when sent, deleting
or completing one subscription does not pause or cancel Publish requests of the session.
Validation is constant time per acknowledgement. Acknowledgements the server rejects are
logged (`Bad_SubscriptionIdInvalid` at information level, `Bad_SequenceNumberUnknown`,
which is expected after a retried request, at debug level).

A Publish response to a request sent before a reused id was claimed can still carry a
message of the id's previous subscription. Such a message is not delivered to the new owner
(it would move the owner's sequence cursor past its own first messages) when the server
published it before the new subscription was created: its `PublishTime` is earlier than the
`CreateSubscription` response's `ResponseHeader.Timestamp`, both from the server's clock. It
is not acknowledged and the id is not deleted. A message wrongly discarded this way, for example
after a server clock change, stays in the server's retransmission queue and is republished when
the owner receives its next message. Without both timestamps, messages are delivered as before.

### Acknowledgement providers

By default a session acknowledges a notification once it was dispatched to the application.
Applications that must not lose a notification before they processed it downstream
(at-least-once delivery), or that need their own acknowledgement policy, configure the
session's acknowledgement providers. They work with the V2 and the classic subscription
engine and are fixed when the session is created.

| Type | Purpose |
|---|---|
| `AcknowledgementHandle` | Identifies the acknowledgement of one message of one subscription lifetime. Unlike a subscription id and sequence number it stays unambiguous when the server reuses an id or a recreated subscription restarts its sequence numbers. Compares by value; process-local. |
| `ISubscriptionAcknowledgementProvider` | `DecideAsync(ArrayOf<AcknowledgementHandle>)` returns which acknowledgements to defer (`AcknowledgementDecision`). |
| `ISubscriptionAcknowledgementObserver` | `OnCompletedAsync(ArrayOf<AcknowledgementOutcome>)` reports how every acknowledgement ended, exactly once. |
| `AcknowledgementMode.AfterConfirmation` | Built-in provider: a notification is acknowledged only after the application confirmed its handle. |
| `ISessionAcknowledgements` | Session facet (`session.TryGetAcknowledgements(out …)`, implemented by `Session` and `ManagedSession`) with `Mode` and `Confirm(handle)`. |

**Delivery before acknowledgement.** Enable confirmation and use a whole-message handler
when processing can fan out or run asynchronously. One OPC UA `NotificationMessage` is
the acknowledgement unit, even when it contains several data-change and event payloads:

```csharp
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .AcknowledgeAfterConfirmation()
    .ConnectAsync(ct);

// Register an ISubscriptionNotificationMessageHandler:
ISubscription subscription = session.AddMessageSubscription(handler, new SubscriptionOptions
{
    PublishingInterval = TimeSpan.FromSeconds(1),
    PublishingEnabled = true
});

// In the handler. DeliverAllPayloadsAsync is application code: it completes only
// after every downstream operation succeeded, not just after enqueueing work.
public async ValueTask OnNotificationMessageAsync(
    SubscriptionNotificationMessage message, CancellationToken ct = default)
{
    await DeliverAllPayloadsAsync(message.Notifications, ct).ConfigureAwait(false);
    session.Confirm(message.Acknowledgement);
}
```

The immutable envelope preserves payload order, the physical partition's acknowledgement
identity, publish time and diagnostic string table. Each payload identifies data changes,
events or a status change. Its arrays do not borrow pooled wire containers, so they can be
retained after the callback returns; monitored-item references remain live SDK objects.
`message.MoreNotifications` preserves the originating Publish response's flag for that
physical subscription, including through V2 partition forwarding and classic whole-message
delivery. `true` means further notifications are queued; `false` means that Publish response
reported no more queued notifications. Republish responses do not contain this flag, so the
property is `null` (unknown) for republished messages, not a fabricated `false`. Manually
constructed envelopes also default to `null`.

The flag describes further Publish responses, not additional parts of this envelope or a
larger acknowledgement unit. Applications that batch across responses must retain each
message's handle and confirm each only after all of its downstream work succeeds. Do not
interpret `null` as proof that a burst ended; apply an explicit recovery/batching policy.
For example:

```csharp
switch (message.MoreNotifications)
{
    case true:
        // More notifications were queued when this Publish response was sent.
        break;
    case false:
        // This live Publish response reported an end to the queued burst.
        break;
    case null:
        // Republish (or manually constructed message): the original flag is unknown.
        break;
}
```

The existing constructor and deconstruction shape are unchanged; the metadata is an
additional immutable init property. Existing payload callbacks are unchanged.
Whole-message delivery is opt-in and does not allocate an envelope for existing handlers.
Data-change diagnostics are projected from the indexed wire diagnostic array, independently
of classic monitored-item caching and local client-handle registration.

On V2, use `ManagedSession.AddMessageSubscription` or the `ISubscriptionManager.Add`
overload accepting `ISubscriptionNotificationMessageHandler`. The distinct managed-session
method name avoids overload ambiguity for handlers implementing both notification interfaces;
the existing `ManagedSession.AddSubscription` API remains unchanged. On the classic engine, assign
`Subscription.NotificationMessageHandler`. Whole-message handling replaces data/event
callbacks for that subscription, avoiding duplicate delivery; keep-alive and state handling
remain unchanged. A V2 handler can also implement `ISubscriptionNotificationHandler` to
receive those lifecycle callbacks. Handler instances can be supplied directly or resolved
from application DI. Existing load/restore factories accepting
`ISubscriptionNotificationHandler` can return a handler implementing both interfaces;
the restored subscription then uses whole-message delivery as well.

Every `DataValueChange` and `EventNotification` carries the handle of the message it arrived
in. A message can contain several data change and event payloads, delivered in separate
handler calls that all carry the same handle; confirming the handle acknowledges the whole
message, so do not confirm individual payloads independently. Existing payload handlers
remain supported; use the complete-message API when the application cannot otherwise prove
that it has processed the complete message. Returning from a handler never substitutes for
explicit confirmation in `AfterConfirmation` mode.
On the classic engine, `Subscription.TryGetAcknowledgementHandle(notification, out handle)`
returns it for a notification the fast callbacks received. A classic `Subscription` served by
the default V2 engine (the compatibility path) has no handle, because that path does not
track its acknowledgements. Until it is confirmed, the server
keeps the message in its retransmission queue. The session tracks an acknowledgement from
just before its notification is delivered until the acknowledgement ends, and only accepts
confirmations of tracked acknowledgements: confirming a handle twice, after its
acknowledgement ended, or after its subscription was retired has no effect and keeps no
state.

Delayed acknowledgement alone is not a downstream retry or durable-storage mechanism.
The application still owns failed-publication retries and any durable buffering. Server
retransmission queues are finite; `NotRetained` reports that retention ended, not successful
downstream delivery. Managed model-change tracking uses its own whole-message subscription
and confirms only after all events were processed, so it cannot confirm application streams.

**Custom policies.** Register a provider and, optionally, an observer through the session
options, the builder (`WithAcknowledgementProvider`, `WithAcknowledgementObserver`) or
dependency injection:

```csharp
services.AddOpcUa()
    .AddClient(options => options.Session = new ManagedSessionOptions { Endpoint = endpoint })
    .AddAcknowledgementProvider<MyAcknowledgementProvider>()
    .AddAcknowledgementObserver<MyAcknowledgementObserver>();
```

Options set on `ManagedSessionOptions` take precedence over registered services. A provider
cannot be combined with `AcknowledgementMode.AfterConfirmation`: setting both on the options
fails when the session is created, and a registered provider service is not used in that
mode.

**Behaviour.**

- Publish workers call the provider concurrently and without holding SDK locks; an
  implementation must be thread-safe. The acknowledgements are validated again after the
  decision on both engines, so one whose subscription was deleted or recreated meanwhile
  is retired instead of being sent against a reused subscription id.
- Deferred acknowledgements are presented again with later Publish requests, even if no new
  notification arrives, until they are sent or end. They are not lost when a Publish
  attempt is aborted while the provider decides.
- If the provider throws, the whole batch is deferred (fail-closed); the error is logged.
- The classic engine publishes synchronously: a decision that does not complete
  synchronously keeps its acknowledgements pending and is applied to a later Publish request.
  The pending decision is reserved before invoking application code; concurrent Publish
  calls cannot replace it or lose its result.
- When a session is recreated in place (the managed session's reconnect path), in-flight
  acknowledgements are kept and validated again: a subscription transferred to the new
  session keeps its handles, while a recreated subscription retires them.
- Transferring a classic subscription to a *different* `Session` object
  (`TransferSubscriptionsAsync` on another session) hands its tracked acknowledgements
  over. The previous session reports no outcome for them. The new session tracks those whose
  message the server still holds and keeps the confirmation the application already gave in
  `AfterConfirmation` mode. It ends the others as `NotRetained`. The new session's
  configuration governs: its observer receives the outcomes and confirmations carry over
  only if it uses `AfterConfirmation`. If the new session has no acknowledgement
  configuration, the previous session ends them as `OwnerRetired`.
- Each acknowledgement has a single entry while it is pending or in flight: queuing it again
  (for example after a transfer) does not create a second entry, so it ends exactly once.
  Cancelling a local queue attempt preserves that outstanding lifecycle if the queue still
  accepts work; a retry does not produce a second terminal outcome.
- Outcomes are delivered in order from a background loop, outside SDK locks. Dispositions:
  `Acknowledged` (the server confirmed), `NotRetained` (the server no longer holds the
  message or rejected the acknowledgement; the status tells why), `OwnerRetired` (the
  subscription was deleted, recreated or completed, another subscription owns its id, or
  the session ended) and `Abandoned` (the engine was disposed before the acknowledgement
  was confirmed by the server, including one still in flight).
  Internal confirmation state is retired before observer delivery. A slow observer cannot
  retain that internal state or revive an ended confirmation. Observer delivery is ordered,
  asynchronous and buffered; a slow observer can still grow the notification backlog.
  Observers should return promptly or hand work to their own processing pipeline.
  Disposal waits up to five seconds for queued outcomes; an unresponsive observer can outlive
  disposal. Observer exceptions are logged without retrying the callback and do not affect publishing.
- Without a provider or observer, no provider calls or outcome bookkeeping are
  added to the Publish path. Notifications still carry their handle; it reuses one cached
  object per subscription lifetime and does not allocate per message.

## Publishing during session recovery

The V2 Publish pipeline reports `BadSessionIdInvalid`, `BadSecureChannelIdInvalid`,
`BadSecureChannelClosed`, `BadNotConnected`, and `BadConnectionClosed` through the
session's keep-alive error callback. A managed session can therefore initiate recovery
from a failed Publish without waiting for the next keep-alive Read. The worker rolls
back its acknowledgements and releases its active request count before reporting the
error; it does not await the recovery operation that may need to drain other workers.
Transport-down throttling remains in effect. Publish is not retried as an idempotent
transport request.

Concurrent failures from one outage share a recovery notification. Pausing and resuming
publishing retires the previous attempts for recovery reporting, even when the session
identifier is unchanged. A successful attempt begun after a reported outage also
rearms notification for a subsequent failure; an older in-flight response does not.
A failure from an attempt older than the successful retry cannot report that outage
again. Successful session reactivation retires recovery signals from all previous
Publish attempts, including when recovery started before any Publish failure was reported.
Recovery callbacks revalidate the attempt after acquiring session recovery admission,
so a callback delayed across reactivation cannot start another reconnect. Recovery
ordering is assigned after acknowledgement preparation, immediately before dispatch.
If a pool resize cancels the reporting worker before the session accepts its notification,
the manager releases that notification reservation so a surviving worker can report the
outage. Releasing a reservation does not overwrite a newer success or reactivation.
Cancelled attempts and errors from closing, disposed, disconnected, or replaced
sessions do not initiate recovery. When a channel manager is already recovering the
session, the managed session leaves recovery with that owner instead of starting a
competing outer reconnect.

After a reported error, successful service responses do not defer the keep-alive Read
that clears the latched error. Publishing can therefore recover without leaving a plain
session marked as stopped while notifications continue.

V2 session recreation pauses publishing and drains active Publish attempts
before replacing the session. The drain cancels each attempt, including an
attempt parked at the shared channel's ready gate, without terminating its
worker. A cancelled attempt rolls its acknowledgements back before releasing its
active count. Recreation must await this complete unwind because a timeout that skips
the drain could acknowledge notifications from the old subscription generation
against a reused subscription identifier.

Automatic subscription and monitored-item updates also pause during session
recreation. Recovery cancels an active update pass; its retry waits until the
recovery owner completes subscription restoration. If restoration fails, this
pause remains in effect across the outer-policy handoff. The state worker cannot
create a competing subscription on a retiring or replacement session. Pending
option changes resume after restoration, without changing explicit
`RecreateAsync` or transfer semantics. Cancellation remains client-side and does
not guarantee that an already-sent request was not processed by the server.

V2 notification ingress is bounded. Manager shutdown cancels a Publish worker waiting
for an ingress slot before joining the workers and disposing their subscriptions; a
cooperative whole-message handler cannot therefore deadlock this shutdown ordering.
Queued messages do not enter application callbacks after manager shutdown and are not
acknowledged merely because the ingress buffer is drained.
Logical subscription disposal starts shutdown of every physical partition before awaiting
any partition's retirement. This lets a blocked whole-message handler observe cancellation
even when a sibling callback is waiting for the shared forwarding gate. The forwarding
handler remains alive until all partition disposals finish; their retirement may overlap.
Ordinary Publish quiescence does not cancel admission of a successfully received
response. Cancellation removes the capacity waiter itself, so it cannot consume a
slot after its caller has stopped waiting.

Once the session and subscriptions are restored, publishing resumes through the
same subscription-facing interface. Temporarily clearing server-side subscription
identifiers does not replace existing workers. Pool limits and actual subscription
removal still apply. Intentional deletion, including setting the V2 subscription's
`Disabled` option, retires its worker demand even if it remains registered.
Successful creation restores demand; recovery-only resets preserve it.
With transfer-on-recreate enabled, an invalid old subscription
falls back to recreation. A
[managed-session channel deadline](Sessions.md#shared-retry-budget-with-managedsession)
cancels recovery and hands control to the outer reconnect policy. After expiry,
any replacement attempt still waits for cancelled Publish attempts to roll back
their acknowledgements and release their active counts before replacing session
and subscription state.

### Refreshing classic monitored values when ResendData fails

For managed V2 subscriptions, see
[Refresh managed subscription values after recovery](ManagedSubscriptionValueRefresh.md).

[`Server.ResendData`](https://reference.opcfoundation.org/v105/Core/docs/Part5/9.2)
is optional. After reconnect, check the `bool` returned by
`Subscription.ResendDataAsync(ct)`: the SDK logs a method failure and returns
`false`, so awaiting the call without checking its result can leave unchanged
items without a value. `ReactivateSubscriptionsAsync(..., sendInitialValues: true)`
also logs resend failures; its return value reports reactivation, not resend
success. If your application controls reactivation and needs to detect resend
failures, pass `sendInitialValues: false`. After reactivation returns, call
`ResendDataAsync` explicitly on each successfully reactivated subscription.

On `false`, if the subscription is still active on the recovered session:

1. In your data-change handler (for example, `MonitoredItem.Notification`),
   advance an application-owned counter for the item whenever you apply a
   Publish update. Capture the counter and item identity when preparing each
   read request. Include only items whose applied `item.Status` indicates
   they are created, have a known target, and monitor `Attributes.Value` in
   `MonitoringMode.Reporting`. Use the applied `NodeId`, `IndexRange`, and
   `DataEncoding`, not pending settings or the start node of a relative path.
2. If there are any requests, issue a batched read on the recovered session
   (`requests` is an `ArrayOf<ReadValueId>`). Split the batch if necessary to
   respect the server's `MaxNodesPerRead` operation limit.

   ```csharp
   ReadResponse response = await session.ReadAsync(
       null, 0, TimestampsToReturn.Both, requests, ct);
   ```

3. Check that the result count matches the request count, then match each
   result to its request by index and inspect its `StatusCode`. Handle service
   failures and bad per-item results without treating them as fresh values;
   let cancellation stop the refresh. Discard results for items removed or
   changed during the read, or if recovery started again.
4. Apply accepted results through the same application value handler as real
   notifications, not by synthesizing a Publish message. Serialize the check
   and update with notification handling: if the counter has advanced since
   you captured it, keep the published update. If the application has
   already received an update for its current value state, compare source
   timestamps when both are available, or use comparable server timestamps
   when source timestamps are unavailable. Do not mix timestamp kinds. Keep
   the existing update if the read is older or you cannot establish that it
   is newer. If the application has no value after recovery and no Publish
   update raced the read, a successful read can supply the initial value even
   if its source timestamp is unchanged since before reconnect. Track this
   metadata without retaining a separate cache of value payloads.

The read provides a current snapshot, not missed samples, events, or
notifications. It does not change subscription queues, filters, or Publish
acknowledgements.

## Triggering (SetTriggering)

Triggering (OPC UA Part 4 §5.13.5) links a *triggering* monitored
item to one or more *triggered* items. When the triggering item fires
a notification, the triggered items' queued notifications are
reported in the next publish even if their monitoring mode is
`Sampling` (which would otherwise suppress reporting). This is the
canonical pattern for "sample many items at high rate, report on
demand". See Part 4 §5.13.1.6 for the full triggering model.

Aggregate-filtered monitored items follow these same monitoring-mode rules
(Part 4 5.13.1.3). Completion of an aggregate interval does not enable reporting
for a `Disabled` item or an untriggered `Sampling` item. A legitimately triggered
`Sampling` item can publish its queued aggregates; after that trigger is consumed,
interval completion alone does not cause another report.

The V2 engine exposes triggering through a **hybrid API**:

- **Declarative** — set `MonitoredItemOptions.TriggeredByNames` when
  the item is added.
- **Imperative** — call
  `ISubscription.SetTriggeringAsync(IMonitoredItem triggeringItem,
  add, remove, ct)` at any time.

Both paths flow through the same batched apply pipeline: multiple
operations targeting the same triggering item collapse into a single
`SetTriggering` request carrying both the merged `linksToAdd` and
`linksToRemove` lists. Per Part 4 §5.13.5.2 the server processes
`linksToRemove` before `linksToAdd`, which matches the engine's
last-intent-wins conflict resolution.

The V2 engine models the topology as a per-item **desired state**:
each monitored item carries a list of stable triggering-item names
(`DesiredTriggeredByNames`) that reflects what the caller wants. The
engine reconciles desired state against the server via `SetTriggering`
requests whenever:

- An options change pushes a different `TriggeredByNames` value.
- The imperative API mutates the desired set.
- An item is `Reset` (recreate scenario) — the engine replays the
  desired set so transient server-side state matches the durable
  client-side intent.

The OPC UA spec allows a triggered item to be linked to **multiple**
triggering items (N:M); the V2 API exposes this directly via the
plural `TriggeringItems` / `TriggeredItems` projections.

### Declarative triggering

The simplest way to declare triggering is via `MonitoredItemOptions`
at item-add time:

```csharp
ManagedSession session = await new ManagedSessionBuilder(config, telemetry)
    .UseEndpoint(endpoint)
    .ConnectAsync(ct);

ISubscription sub = session.AddSubscription(handler, new SubscriptionOptions
{
    PublishingInterval = TimeSpan.FromSeconds(1)
});

// Triggering item — reports normally at its sampling interval.
sub.TryAddMonitoredItem("trig",
    VariableIds.Server_ServerStatus_CurrentTime,
    o => o with { MonitoringMode = MonitoringMode.Reporting },
    out _);

// Triggered item — samples in the background; only reports when
// "trig" reports.
sub.TryAddMonitoredItem("sensor",
    new NodeId("Sensor1", 2),
    o => o with
    {
        MonitoringMode = MonitoringMode.Sampling,
        TriggeredByNames = ["trig"]
    },
    out _);
```

The engine batches the underlying `CreateMonitoredItems` /
`SetTriggering` requests and applies them on the next subscription
apply pass. There is no need to explicitly call any method to
"finish" the triggering setup — once both items are `Created`, the
engine issues the `SetTriggering` call automatically.

Order of `TryAddMonitoredItem` calls does not matter; the engine
will keep the triggering operation queued until both items are
created on the server, then issue the request.

### Imperative triggering

Mutate triggering relationships at any time after items exist via
`SetTriggeringAsync`:

```csharp
SetTriggeringResult result = await sub.SetTriggeringAsync(
    triggeringItem: trig,
    linksToAdd: [sensor1, sensor2],
    linksToRemove: null,
    ct: ct);

foreach ((IMonitoredItem item, StatusCode status) in result.AddResults)
{
    if (!StatusCode.IsGood(status))
    {
        // BadMonitoredItemIdInvalid, BadInvalidState, etc.
    }
}
```

The call queues a single `TriggeringOperation` and returns a
`ValueTask` that completes when the next apply pass applies it. The
result's per-link entries are in the same order as the input lists
for easy pairing.

Convenience overloads use stable monitored-item names:

```csharp
await sub.SetTriggeringAsync("trig", "sensor1", "sensor2");

// add + remove in one call (server processes remove before add per §5.13.5.2):
await sub.SetTriggeringAsync(
    "trig",
    add: ["sensor3"],
    remove: ["sensor1"],
    ct: ct);
```

Unknown names throw `ArgumentException` synchronously.

### Cancellation semantics

The `CancellationToken` passed to `SetTriggeringAsync` controls the await **and** marks the queued operation as cancelled on a best-effort basis:

- Cancelling the token **aborts the await** and surfaces an `OperationCanceledException` to the caller.
- The engine attempts to **skip the queued operation on the next apply pass**. If cancellation fires before the apply pass picks the op off the queue, the server-side `SetTriggering` request is NOT issued for this op.
- This is **best effort only**: if the apply pass has already begun dispatching the RPC for the op's group, the server-side mutation cannot be cancelled — the in-flight RPC completes regardless.
- The desired-state mutations performed synchronously by the engine before the await (the updates that make `IMonitoredItem.TriggeringItems` / `IMonitoredItem.TriggeredItems` and any subsequent snapshot reflect the new topology) **already happened** when `SetTriggeringAsync` returned its `ValueTask`. They stand regardless of cancellation.
- To revert local intent, the caller must explicitly issue an opposing `SetTriggeringAsync` (or change the declarative `MonitoredItemOptions.TriggeredByNames`).

> [!WARNING]
> Cancelling the `CancellationToken` **cannot guarantee** the server-side `SetTriggering` call is skipped — it is best-effort; an op that has already begun its server request will still complete server-side, and local desired-state is never rolled back automatically.

```csharp
// Original intent: when "trig" fires, also report "sensor1" and "sensor2".
await sub.SetTriggeringAsync("trig", "sensor1", "sensor2");

// To undo, issue an opposing call with the items in `remove`. Note that
// even if the first call's cancellation token had fired, the server
// might still have applied the link (race with the apply pass) and the
// local desired-state intent would have stood — so an explicit opposing
// call is the only reliable revert path.
await sub.SetTriggeringAsync(
    "trig",
    add: null,
    remove: ["sensor1", "sensor2"],
    ct: ct);
```

### N:M relationships

A triggered item may be linked to many triggering items, and a
triggering item may have many triggered items. Use multiple
`SetTriggeringAsync` calls (or include the same triggered name under
multiple triggers' `TriggeredByNames`):

```csharp
sub.TryAddMonitoredItem("trigA", ..., out var trigA);
sub.TryAddMonitoredItem("trigB", ..., out var trigB);
sub.TryAddMonitoredItem("shared",
    nodeId,
    o => o with
    {
        MonitoringMode = MonitoringMode.Sampling,
        TriggeredByNames = ["trigA", "trigB"]
    },
    out var shared);

// "shared" reports whenever EITHER trigA OR trigB fires:
Assert.That(shared.TriggeringItems, Is.EquivalentTo(new[] { trigA, trigB }));
Assert.That(trigA.TriggeredItems, Has.Member(shared));
Assert.That(trigB.TriggeredItems, Has.Member(shared));
```

`TriggeringItems` and `TriggeredItems` are read-only projections
resolved on demand against the subscription's monitored-item
collection. They reflect the *desired* topology (intent) — so they
work immediately on `TryAdd` before any request fires, and survive
restore-from-snapshot without depending on server state.

### Save / load / restore behavior

The triggering topology round-trips through the V2 snapshot path:

- `MonitoredItemStateSnapshot.TriggeredByNames` captures the runtime
  desired state at snapshot time.
- `SubscriptionManager.SaveAsync` / `LoadAsync` (and the in-memory
  `SnapshotSubscriptions` / `RestoreSubscriptionsAsync` extensions)
  persist this field via the standard binary encoder.

On load, the engine takes one of three paths:

| Scenario | Behavior |
|---|---|
| **TransferSubscriptions success** | Local desired state is restored from the snapshot. NO `SetTriggering` request is issued — per Part 4 §5.13.5 conformant servers preserve server-side triggering relationships across a session transfer. |
| **Recreate-fallback** (transfer rejected or unsupported) | Items reset to "not created"; the saved `DesiredTriggeredByNames` is preserved on each item; the batched apply pass replays `SetTriggering` after items finish re-creating. |
| **In-session `RecreateAsync`** (forced recreate) | Same as recreate-fallback — desired state preserved through reset, replayed after re-creation. |

This closes the gap from issue
[#3834](https://github.com/OPCFoundation/UA-.NETStandard/issues/3834):
triggering links are now automatically restored on
`TransferSubscriptions` *and* on recreate/reconnect; no manual
re-issue of `SetTriggering` is required by callers.

If a server fails to preserve links across transfer (contrary to the
spec), the V2 client view will indicate the links exist while
server-side notifications stop firing. Callers detecting this can
manually re-issue `Subscription.SetTriggeringAsync` per relationship.

### Error handling

Per Part 4 §5.13.5.4 (Table 74) the only spec-specific per-link status
code is `Bad_MonitoredItemIdInvalid`. Service-level codes (Table 73)
include `Bad_NothingToDo`, `Bad_TooManyOperations`, and
`Bad_SubscriptionIdInvalid`.

The engine handles these as follows:

| Condition | Engine response |
|---|---|
| Per-link `Bad_MonitoredItemIdInvalid` on add | Surfaced via the returned `SetTriggeringResult.AddResults[i].Status`; the triggered item's desired-state entry for that triggering name is rolled back so it matches reality. |
| Per-link `Bad` on remove | Surfaced via `RemoveResults[i].Status`; the desired-state entry is re-added so the snapshot continues to reflect the still-existing server link. |
| Service-level `Bad_SubscriptionIdInvalid` | Operations are re-queued (not failed terminally); they replay after the subscription state machine recreates the subscription. |
| Service-level `Bad_TooManyOperations` | Surfaced as a fatal `ServiceResultException` on all contributing TCSs. Callers wishing to recover should chunk their `SetTriggeringAsync` calls manually; auto-chunking is a planned follow-up. |
| Communication errors (timeout, channel closed) | Routed through the existing retry policy; bounded by `MaxTriggeringRetryCount` to prevent infinite loops. |
| Triggering item never reaches `Created` | After `MaxTriggeringRetryCount` re-queues, the operation completes with the triggering item's propagated error status (or `Bad_MonitoredItemIdInvalid` as a fallback). |

## Unbounded monitored items

The V2 subscription engine
(`Opc.Ua.Client.Subscriptions.ISubscription`, returned from
`session.TryGetSubscriptionManager(out var manager)` then `manager.Add(...)`)
lets a single logical
subscription hold an effectively unlimited number of monitored items.
When the per-subscription cap (`MaxMonitoredItemsPerSubscription` from
the server's capabilities, OPC UA Part 4 §5.13.2) would be exceeded,
the engine transparently splits monitored items across additional
server-side **partition** subscriptions and presents one logical
collection to the caller. With unbounded item mode enabled, the composite
collection uses partition-placement and indexing logic even while only
one partition exists. Setting
`SubscriptionOptions.DisableUnboundedItemMode = true` selects the
primary-partition delegation path, avoiding the composite collection's
placement logic and global indexes.

### How it works

* `ISubscriptionManager.Add(handler, options)` returns a
  `LogicalSubscription` wrapper that implements `ISubscription` and
  `IPartitionedSubscription`. Pattern-match on the latter to
  introspect the partition layout:

  ```csharp
  if (!session.TryGetSubscriptionManager(out var manager))
  {
      throw new InvalidOperationException("A V2 subscription engine is required.");
  }
  ISubscription subscription = manager.Add(handler, optionsMonitor);
  if (subscription is IPartitionedSubscription partitioned)
  {
      Console.WriteLine($"Spread over {partitioned.PartitionCount} partition(s)");
      foreach (uint partitionId in partitioned.PartitionIds)
      {
          Console.WriteLine($"  partition server id: {partitionId}");
      }
  }
  ```

* `ISubscription.MonitoredItems` is backed by a composite collection
  that aggregates every partition's items behind one
  `IMonitoredItemCollection`. `TryAdd` / `TryRemove` /
  `TryGetMonitoredItemByName` / `TryGetMonitoredItemByClientHandle`
  enumerate every partition; the caller never needs to know which
  partition owns which item.

* When the placement policy decides a new partition is needed, the
  engine constructs a sibling server-side subscription using the
  same `SubscriptionOptions` and the same notification handler. The
  new partition is registered in the manager's publish-dispatch
  registry so publish responses route to it like any other
  subscription.

* `ISubscriptionNotificationHandler` callbacks always receive the
  logical wrapper as the `ISubscription subscription` parameter.
  With unbounded item mode enabled, the engine serialises calls through
  a per-wrapper semaphore even while only one partition exists, so
  consumers observe one handler invocation at a time.

* Notifications include the source partition's server-side id via
  the `PartitionServerId` field on `DataValueChange` and
  `EventNotification`. Sequence numbers stay per-partition
  (`(PartitionServerId, sequenceNumber)` disambiguates across
  partitions).

### Affinity — pinning items to the same partition

OPC UA `SetTriggering` is scoped to one server-side subscription
(`Part 4 §5.13.6`). Items that need to participate in a triggering
relationship (or any other per-subscription feature) must land in the
same partition. Pin them via
`MonitoredItemOptions.Affinity`:

```csharp
var optionsMonitor = new OptionsMonitor<MonitoredItemOptions>(new MonitoredItemOptions
{
    StartNodeId = new NodeId("MyVariable", 2),
    SamplingInterval = TimeSpan.FromMilliseconds(500),
    Affinity = "alarms-group"   // every item with this tag stays together
});
subscription.MonitoredItems.TryAdd("MyItem", optionsMonitor, out _);
```

* Items with the same non-null `Affinity` value are guaranteed to
  share a partition.
* Once the partition reaches the per-partition cap the next
  `TryAdd` with the same tag returns `false` — the contract is
  **strict** so the group never splits. Callers must shrink the
  group, raise `MaxMonitoredItemsPerPartition`, or pick a different
  tag.
* `null` (the default) places no co-location constraint; items
  without affinity fill partitions first-fit.

`LogicalSubscription.SetTriggeringAsync(triggering, linksToAdd,
linksToRemove)` validates that every linked item shares the same
partition as the triggering item and throws `ArgumentException`
otherwise. The exception message points callers at `Affinity` for
remediation.

### Configuration

All knobs live on `SubscriptionOptions`:

| Property | Default | Effect |
| --- | --- | --- |
| `DisableUnboundedItemMode` | `false` | When `true`, the wrapper is bound to one server-side subscription; `TryAdd` calls beyond the server cap surface `Bad_TooManyMonitoredItems` per-item like the pre-V2 engine. |
| `MaxMonitoredItemsPerPartition` | `null` | Per-partition upper bound. `null` means "let the reactive fallback discover the server's effective cap". Set to a smaller value to keep partitions small for snapshot/transfer scaling, or to a larger value to override an artificially low server limit. |
| `SecondaryPartitionIdleTimeout` | `30s` | Idle timeout after which an empty **secondary** partition is deleted from the server. The primary partition is never deleted while the logical subscription is alive so the wrapper's server-side identifier stays stable. Set to `TimeSpan.Zero` for immediate delete; set to `Timeout.InfiniteTimeSpan` to disable idle-delete. |

The reactive cap fallback is always on whenever
`DisableUnboundedItemMode` is `false`: the engine watches every
`CreateMonitoredItems` response and, on the first
`Bad_TooManyMonitoredItems` outcome, marks the offending partition
**no-grow** so subsequent placements fan out to a new partition. This
handles servers whose actual limit is lower than the advertised
capability and servers whose limit changes between session lifetimes.

### Snapshot, save / load, and transfer

`MonitoredItemStateSnapshot` preserves the exact requested sampling interval
when you edit unrelated settings. Assigning `SamplingIntervalMs` replaces it
with whole milliseconds, even when the new value is `0` or `-1`.

Multi-partition logical subscriptions snapshot every partition. The
capture path is:

* `LogicalSubscription.SnapshotAllPartitions()` returns
  `IReadOnlyList<SubscriptionStateSnapshot>` — one snapshot per
  partition, ordered primary-first.
* Every snapshot in the list carries the wrapper's stable
  `LogicalGroupId` (a lazy-generated GUID cached for the lifetime of
  the wrapper) and an incrementing `PartitionIndex` (`0` for the
  primary, `1+` for secondaries in mint order).
* `ManagedSession.SnapshotSubscriptions()` and
  `ISubscriptionManager.SaveAsync(...)` flatten across partitions
  automatically, so callers persisting the list see the full state.
* Single-partition wrappers continue to emit exactly one snapshot.
  Old V1 snapshot files have `LogicalGroupId == null` and load via
  the standalone path unchanged.

The restore path:

* `ISubscriptionManager.LoadAsync(...)` and
  `ManagedSession.RestoreSubscriptionsAsync(...)` group incoming
  snapshots by `LogicalGroupId`. Snapshots with a `null` group
  restore as standalone subscriptions; non-null groups become one
  multi-partition `LogicalSubscription` wrapper via
  `SubscriptionManager.RestoreGroupAsync(...)` (internal).
* Restored secondary partitions go through a new internal
  `LogicalSubscription.AppendPreloadedPartition(...)` hook so the
  composite collection's placement policy + idle-delete timer + (if
  applicable) durable hook are wired exactly as if the partition had
  been minted on demand.
* When `transferSubscriptions: true` is passed, each partition's
  saved server-side id is preserved via `TransferSubscriptions`;
  partitions whose transfer fails fall back to recreate.
* **Strict grouping** is enforced: a non-null `LogicalGroupId` must
  appear on a contiguous `0..N-1` sequence of `PartitionIndex`
  values with no duplicates and exactly one primary. Malformed
  snapshot groups throw `ServiceResultException(BadDecodingError)`
  naming the offending `LogicalGroupId` — a corrupt or hand-edited
  snapshot fails loudly rather than silently fragmenting state.

`MonitoredItemStateSnapshot.Affinity` round-trips so restored
subscriptions regroup items into the same affinity-pinned partition
the source had.

After a snapshot transfer, V2 rebinds the saved item handles and reapplies the
saved monitoring parameters with `ModifyMonitoredItems`. The response supplies
the actual revised sampling interval, queue size and filter result:
`GetMonitoredItems` returns handles only. This does not recreate the items or
change their monitoring mode or triggering links. Live items that already have
revised parameters do not require this extra snapshot-restoration step.
Refresh enqueueing is ordered with concurrent options changes, so a restored
snapshot cannot overwrite newer requested sampling intervals, queue sizes or
filters.
A successful initiated transfer also reports `PublishState.Transferred` to the
target handler after handle synchronization, before attempting retained-message
recovery; failed synchronization does not report transfer completion.

Republishing retained notifications and requesting initial values are independent.
If an origin session disconnects before acknowledging a message, a transfer can
recover that message from the server's retransmission queue. With
`SendInitialValuesOnTransfer` also enabled, the target can receive the same static
value again in a new notification message. Distinguish these batches by their
sequence numbers, not by value equality. On the classic API, retransmission is
controlled by `RepublishAfterTransfer`, while initial values are requested with
the transfer call's `sendInitialValues` argument. Deferring acknowledgements
retains messages for explicit `Republish` requests; it does not ask the server
to resend them unsolicited. See
[OPC UA Part 4, TransferSubscriptions](https://reference.opcfoundation.org/specs/OPC-10000-4/5.14.7).
The classic client acknowledges messages selected for replay only after receiving
them. Messages not selected for replay are acknowledged when transfer completes;
the advertised available-sequence list remains intact.

### Durable subscriptions

The server converts the configured durable lifetime in hours to milliseconds
before revising keep-alive and lifetime counts. The conversion uses wide
arithmetic, including lifetimes longer than the UInt32 millisecond range.

`SetAsDurableAsync(lifetime)` records the durable intent on the
wrapper and applies it synchronously to every partition that is
already `Created` (it returns the minimum revised lifetime across
those partitions). For partitions that have not yet completed
their initial `CreateSubscription` — both the primary on a brand
new subscription and any future secondary minted by the placement
policy under capacity pressure — the wrapper installs an
`OnAfterCreateAsync` hook on the partition's state machine. The
state machine awaits the hook exactly once between
`CreateSubscription` and the first `CreateMonitoredItems`,
satisfying the OPC UA Part 4 §5.13.9 ordering rule that
`SetSubscriptionDurable` must precede any monitored-item creation.
The hook stays installed, so it runs again on every later physical
create (recreate after `BadSubscriptionIdInvalid`, recreate after a
failed transfer, a new partition). Hook failures are logged as a
warning and surfaced via `SubscriptionState.Modified` rather than
tearing the partition down.

`SetAsDurableAsync(Func<TimeSpan?> lifetime)` takes a provider
instead of a fixed lifetime. The provider is evaluated once for the
call itself and again by the hook before each later physical create,
so an application whose lifetime bound changes over time (for
example, a bound that ends at a known instant) requests the value
that is current when the server-side subscription is created. A
`null` result requests no durability for that create (and makes the
call itself return `TimeSpan.Zero` without contacting the server);
an exception thrown by the provider during a later create is handled
like a rejected `SetSubscriptionDurable` call. The `TimeSpan`
overload is equivalent to a provider that always returns the same
lifetime.

### Performance

With `SubscriptionOptions.DisableUnboundedItemMode = true`, the composite
delegates collection operations to the primary partition, avoiding its
own placement logic and global indexes. With unbounded mode enabled,
coordination and indexing apply even before a second partition is created:

* One semaphore acquire/release per notification callback.
* O(P) partition scans for `TryGetMonitoredItemByName` /
  `TryGetMonitoredItemByClientHandle` misses against the composite
  index, where P is the number of partitions.
* One extra `Subscription` instance per secondary partition (each holds its
  own state machine, ack queue position, and notification pipeline).

### Limitations and roadmap

Cross-partition `SetTriggering` is rejected by design: per OPC UA
Part 4 §5.13.6 the service is scoped to a single server-side
subscription, and re-grouping already-placed items would require
delete + recreate (losing per-item server ids and briefly stopping
publishing). Plan `Affinity` up-front for items that need to
participate in a triggering relationship; the engine will keep the
group co-located for the lifetime of the wrapper.

## Classic → V2 surface mapping

For classic monitored items, set `SamplingIntervalMilliseconds` to request
fractional milliseconds (for example, `0.5`). Create, modify, and recreation
send that value as an OPC UA `Duration`. `SamplingInterval` remains the
whole-millisecond API; setting it replaces the previous request.
`MonitoredItem.Status.SamplingInterval` reports the server's revised interval
after a successful create or modify. Versioned SDK saves preserve the exact
request and still load older whole-millisecond records. Raw positional
`IEncodeable` snapshots retain their existing whole-millisecond field.

This section is the working reference for porting classic
(`Opc.Ua.Client.Subscription` / `Opc.Ua.Client.MonitoredItem`) code to
the V2 surface (`Opc.Ua.Client.Subscriptions.ISubscription` /
`Opc.Ua.Client.Subscriptions.MonitoredItems.IMonitoredItem`). The
tables describe today's APIs side-by-side; "not on V2" rows record
behaviour the V2 engine replaces by design (handler-centric,
channel-based pipeline, snapshot/restore, options-monitor-driven
reconciliation, etc.) along with the recommended V2 alternative.

### Subscription lifecycle

| Classic | V2 |
|---|---|
| `new Subscription(template)` + `Session.AddSubscription(s)` + `s.CreateAsync()` | `ISubscriptionManager.Add(handler, IOptionsMonitor<SubscriptionOptions>)` — V2 creates the subscription on the server asynchronously; callers poll `subscription.Created` (or attach an `OnSubscriptionStateChangedAsync` handler). |
| `Session.RemoveSubscriptionAsync(s)` | `await subscription.DisposeAsync()` — V2 removal is dispose-on-subscription. |
| `s.CreateAsync(ct)` / `s.ModifyAsync(ct)` / `s.DeleteAsync(silent, ct)` | Implicit via `Add` / options push / `DisposeAsync`. No explicit V2 calls — behaviour is driven by options + lifecycle. |
| `s.SetPublishingModeAsync(bool, ct)` | Push `SubscriptionOptions { PublishingEnabled = ... }` via the `IOptionsMonitor<SubscriptionOptions>`. The V2 manager picks up the change automatically. |
| `s.ChangesPending` / `s.ChangesCompleted()` | Not on V2 (the engine is fully push-driven; no "pending changes" concept). Callers wait on the side-effect (e.g. `IMonitoredItem.Created`, options-monitor change tokens). |

### Notifications and callbacks

| Classic | V2 |
|---|---|
| `s.NotificationMessageHandler` data change payloads | `ISubscriptionNotificationHandler.OnDataChangeNotificationAsync(...)` |
| `s.PublishStatusChanged` with `PublishStateChangedMask.KeepAlive` | `ISubscriptionNotificationHandler.OnKeepAliveNotificationAsync(...)` |
| `s.NotificationMessageHandler` event payloads | `ISubscriptionNotificationHandler.OnEventDataNotificationAsync(...)` |
| `item.Notification += handler` (per-item event) | Per-item dispatch through the handler with `DataValueChange.MonitoredItem` to identify the source. |
| `s.PublishStatusChanged` / `s.StateChanged` events | Unified into a single callback `ISubscriptionNotificationHandler.OnSubscriptionStateChangedAsync(ISubscription, SubscriptionState, PublishState, CancellationToken)` that surfaces lifecycle (Opened / Created / Modified / Deleted) and publish-state (Republish / Recovered / Transferred) transitions. |
| `item.DequeueValues()` (client-side cache) | Not on V2 — values stream into the handler. The handler is the cache; callers retain whatever they need. |
| `s.LastNotification` / `s.Notifications` / `s.LastNotificationTime` | Not on `ISubscription`. The manager exposes `MissingMessageCount` / `RepublishMessageCount`; handlers maintain their own derived state (e.g. via the `publishTime` arg on each callback). |
| `s.PublishingStopped` | Not exposed as a property. Handlers derive it from `OnSubscriptionStateChangedAsync` (the `PublishState` mask flips between `Republish` / `Recovered` / `Transferred`). |

### Subscription-level service operations

| Classic | V2 |
|---|---|
| `s.RepublishAsync(seq, ct)` | Not on V2. The V2 engine auto-republishes on gap detection via `MessageProcessor.TryRepublishAsync`, about 100 ms after the gap opens so that a response overtaken on another publish worker is not fetched again; there is no user-driven variant. Callers needing raw access can call `session.RepublishAsync(null, subscriptionId, seq, ct)`. |
| `s.ResendDataAsync(ct)` | Not on V2. Callers needing raw access call `session.CallAsync(null, ResendData methodId, ...)`. |
| `s.ConditionRefreshAsync(ct)` | `s.ConditionRefreshAsync(ct)` — same shape. |
| `s.ConditionRefresh2Async(monitoredItemId, ct)` | `item.ConditionRefreshAsync(ct)` on `IMonitoredItem` (per-item; no `monitoredItemId` arg needed). |
| `s.SetTriggeringAsync(triggering, links, removes, ct)` returning `SetTriggeringResponse` | `ISubscription.SetTriggeringAsync(IMonitoredItem triggeringItem, IReadOnlyCollection<IMonitoredItem>? linksToAdd, IReadOnlyCollection<IMonitoredItem>? linksToRemove, CancellationToken ct)` returning `SetTriggeringResult` with per-link statuses; plus name-based fluent overloads; plus the declarative `MonitoredItemOptions.TriggeredByNames` option (see [Triggering](#triggering-settriggering)). Supports N:M via `IMonitoredItem.TriggeringItems` plural; batches per-triggering-item requests; replays automatically on recreate/reconnect. |
| `s.TransferAsync(target, sendInitialValues, ct)` | Configure transfer-on-recreate via `ManagedSessionBuilder.WithTransferSubscriptionsOnRecreate(true)`. The per-call `sendInitialValues` toggle lives on `SubscriptionOptions.SendInitialValuesOnTransfer` (default `false`). |
| `s.SetSubscriptionDurableAsync(...)` | `ISubscription.SetAsDurableAsync(TimeSpan lifetime, CancellationToken ct = default)` → revised lifetime hours; `SetAsDurableAsync(Func<TimeSpan?> lifetime, CancellationToken ct = default)` evaluates the lifetime again on every later physical create (see [Durable subscriptions](#durable-subscriptions)). |
| `s.SaveMessageInCache(...)` | Not on V2 (classic internal). The V2 message pipeline is channel-based with no replay cache. |

### Monitored-item management

| Classic | V2 |
|---|---|
| `s.AddItem(item)` / `s.AddItems(IEnumerable)` | `s.MonitoredItems.TryAdd(name, IOptionsMonitor<MonitoredItemOptions>, out IMonitoredItem)` — V2 keys items by a caller-supplied stable string `name`. Fluent helper: `s.TryAddMonitoredItem(name, nodeId, configure, out _)`. |
| `s.RemoveItem(item)` / `s.RemoveItems(...)` | `s.MonitoredItems.TryRemove(clientHandle)`. |
| `s.ApplyChangesAsync(ct)` | Not needed — V2 batches automatically via the options monitor. |
| `s.CreateItemsAsync(ct)` / `s.ModifyItemsAsync(ct)` / `s.DeleteItemsAsync(...)` | Implicit via `TryAdd` / options push / `TryRemove`. |
| `s.SetMonitoringModeAsync(mode, ids, ct)` | Push `MonitoredItemOptions { MonitoringMode = ... }` per item. |
| `s.ResolveItemNodeIdsAsync(ct)` | Not on V2 — callers resolve `RelativePath` to `NodeId` ahead of time via `Browse` / `TranslateBrowsePathsToNodeIds`. |
| `s.MonitoredItems` / `s.MonitoredItemCount` | `s.MonitoredItems.Items` / `s.MonitoredItems.Count`. |

### Per-item runtime

| Classic | V2 |
|---|---|
| `item.ClientHandle` | `IMonitoredItem.ClientHandle`. |
| `item.ServerId` | `IMonitoredItem.ServerId`. |
| `item.Status.Error` / `item.Status.Created` / `item.Status.Id` | `IMonitoredItem.Error` / `Created` / `ServerId`. |
| `item.AttributesModified` | Not on V2 — reconciliation is driven by `IOptionsMonitor<MonitoredItemOptions>` change tokens; there is no "modified" flag to query. |
| `item.Filter` round-trip | `IMonitoredItem.FilterResult`. |
| `item.DequeueValues()` / `item.LastValue` | Not on V2 — values flow through `ISubscriptionNotificationHandler.OnDataChangeNotificationAsync(...)`; the handler decides what to retain. |
| `item.Notification += ...` (event) | Per-item dispatch through `OnDataChangeNotificationAsync` with `DataValueChange.MonitoredItem`. |
| `item.GetEventTypeAsync` / `GetFieldValue` / `GetEventTime` / `GetFieldName` | Not on V2 `IMonitoredItem` — event-field helpers are caller-side. For typed Part 9 alarm records use [`AlarmStreamExtensions.SubscribeAlarmsAsync`](AlarmsAndConditions.md). |
| `item.TriggeringItemId` / `item.TriggeredItems` (1:1) | `IMonitoredItem.TriggeringItems` (plural, N:M) and `IMonitoredItem.TriggeredItems` (reverse "items I trigger") — both on-demand projections by stable name. Matches OPC UA Part 4 §5.13.5 N:M; runtime desired-state mutations from imperative `SetTriggeringAsync` are immediately visible. |

### Persistence (save / load)

Classic snapshots preserve the original resolved target of relative-path items
as SDK-owned metadata. `Session.Load(..., transferSubscriptions: true)` restores
`ResolvedNodeId` and `Status.NodeId` on the local monitored-item objects before
`TransferSubscriptionsAsync` or `ReactivateSubscriptionsAsync` is called.
These operations use the saved handles without translating the path again, so
a changed browse relationship or lost browse permission does not retarget an
existing server monitored item.

```csharp
// Before deliberately closing the origin session:
origin.DeleteSubscriptionsOnClose = false;
origin.Save(snapshotStream, origin.Subscriptions);

// With a connected target session and the snapshot stream positioned at its start:
var restored = new SubscriptionCollection(
    target.Load(snapshotStream, transferSubscriptions: true));
if (!await target.TransferSubscriptionsAsync(restored, sendInitialValues: true, ct))
{
    throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
}

foreach (Subscription subscription in restored)
{
    await subscription.ApplyChangesAsync(ct);
}
```

Attach notification handlers after loading and before transfer. Loading only
restores local objects; it does not perform the server transfer. For a restored
session, use `ReactivateSubscriptionsAsync` after reactivating that session
instead. No call to `ResolveItemNodeIdsAsync` or a resolution-state setter is
needed for transfer, reactivation, or subsequent maintenance.

Loading for recreation or creating a replacement server subscription resolves
paths afresh instead of reusing the saved target. Changing `StartNodeId` or
`RelativePath` on a created item, or while its creation is in flight, throws
`BadInvalidState` immediately; assigning the same value is allowed. Delete the
server item successfully before changing its target, or replace the item.
Failed deletion retains its handle and target for retry.

| Classic | V2 |
|---|---|
| `session.Save(Stream, IEnumerable<Subscription>)` (BinaryEncoder + `SubscriptionState.Encode`) | `ISubscriptionManager.SaveAsync(Stream, IServiceMessageContext, IEnumerable<ISubscription>?, CancellationToken)`, with fluent `ManagedSession.SaveSubscriptionsAsync(stream)` extension. |
| `session.Load(Stream, bool transferSubscriptions)` | `ISubscriptionManager.LoadAsync(Stream, IServiceMessageContext, handlerFactory, transferSubscriptions, CancellationToken)`, with fluent `ManagedSession.LoadSubscriptionsAsync(stream, factory, transfer, ct)`. Recreate (`false`) and transfer (`true` via TransferSubscriptions; falls back to recreate on `Bad_SubscriptionIdInvalid` / `Bad_ServiceUnsupported`) both work end-to-end. |
| `s.Snapshot(out SubscriptionState)` / `s.Restore(SubscriptionState)` | `ISubscription.Snapshot()` → `SubscriptionStateSnapshot`; `ISubscriptionManager.RestoreAsync(handler, state, transfer, ct)`; per-item `IMonitoredItem.Snapshot()` → `MonitoredItemStateSnapshot`. Fluent: `ManagedSession.SnapshotSubscriptions()` / `RestoreSubscriptionsAsync(states, factory, transfer, ct)`. |
| Triggering survives save/load | Classic: `MonitoredItemState.TriggeredItems` (server-id based, 1:1). V2: `MonitoredItemStateSnapshot.TriggeredByNames` (name based, N:M; round-trips through the binary encoder; replays automatically on recreate, see [Save / load / restore behavior](#save--load--restore-behavior)). |

### Tuning knobs

| Classic | V2 |
|---|---|
| `s.MaxMessageCount` | Not on V2 — the channel-based pipeline uses an unbounded queue with backpressure. |
| `s.MinLifetimeInterval` (property) | `SubscriptionOptions.MinLifetimeInterval`. |
| `s.DisableMonitoredItemCache` | Not on V2 — there is no per-item cache to disable (the handler is the cache). |
| `s.SequentialPublishing` | Always-on. The V2 prioritized publish-ack channel guarantees per-subscription in-order delivery; documented on `ISubscriptionNotificationHandler`. |
| `s.RepublishAfterTransfer` | Implicit and always-on; no opt-out. When `TransferSubscriptions` succeeds, the V2 engine immediately republishes every sequence number the server reports as still available in its retransmission queue (`MessageProcessor.RecoverTransferredMessagesAsync`), so a subscription that stays quiet - or only emits keep-alives - after the transfer still recovers the pending notifications. Gaps detected later are filled by `MessageProcessor.TryRepublishAsync`. |
| `s.OutstandingMessageWorkers` (per-subscription) | Manager-wide `PublishWorkerCount`. |
| `s.Id` / `s.TransferId` | `ISubscription.ServerId` (`uint`). |
| `s.Handle` (caller bookkeeping) | Not on `ISubscription`. Callers keep a side dictionary keyed by the item `Name`. |

### Engine wiring

| Classic | V2 |
|---|---|
| `Session.SubscriptionEngineFactory` defaulted to `ClassicSubscriptionEngineFactory.Instance` | Defaulted to `DefaultSubscriptionEngineFactory.Instance` on `ManagedSession`. Raw `Session` constructed with `DefaultSessionFactory` defaults to classic for backwards compatibility; opt in by passing `SubscriptionEngineFactory = DefaultSubscriptionEngineFactory.Instance`. |
| `Session.AddSubscription(Subscription)` (classic-typed) | Unchanged — classic subscriptions are still added via this API on classic-engine sessions. On a V2-engine `ManagedSession`, classic subscriptions are bridged onto the V2 publish pipeline by an internal `SubscriptionBridge`. |
| `ISession.TryGetSubscriptionManager` (V2) | Returns the V2 manager alongside `ManagedSession.Subscriptions` (classic API), so both surfaces coexist on the same session. |

### Per-item options mapping

Every classic configurable property maps directly to a field on
`MonitoredItemOptions`: `StartNodeId`, `AttributeId`, `IndexRange`,
`Encoding`, `MonitoringMode`, `SamplingInterval`, `Filter`,
`QueueSize`, `DiscardOldest`, `TimestampsToReturn`. The `Order`
and `Name` keys are V2-only (the latter is the dictionary key
used by `IMonitoredItemCollection`). `item.RelativePath` /
`item.ResolveItemNodeIdsAsync` / `item.DisplayName` are classic
caller conventions with no V2 equivalent — V2 uses a stable
per-item `Name` string instead.

## Three-API summary

| Aspect | Classic `Subscription` | V2 `ISubscriptionManager` | `IStreamingSubscription` |
|---|---|---|---|
| Notification delivery | `MonitoredItem.Notification` event | `ISubscriptionNotificationHandler` callback | `IAsyncEnumerable<T>` |
| Add monitored item | `subscription.AddItem(item); ApplyChanges()` | `subscription.MonitoredItems.TryAdd(name, options, out _)` | `streaming.SubscribeXxxAsync(...)` |
| Remove monitored item | `subscription.RemoveItem(item); ApplyChanges()` | `subscription.MonitoredItems.TryRemove(handle)` | Dispose enumerator |
| Triggering API | `SetTriggeringAsync(MonitoredItem, ArrayOf<MonitoredItem>, ArrayOf<MonitoredItem>, ct)` (1:1 from triggered side via `MonitoredItem.TriggeringItemId`) | `SetTriggeringAsync(IMonitoredItem, IReadOnlyCollection<IMonitoredItem>?, IReadOnlyCollection<IMonitoredItem>?, ct)` returning `SetTriggeringResult`; declarative `MonitoredItemOptions.TriggeredByNames`; N:M | n/a (use the underlying V2 subscription) |
| Save / restore triggering | `MonitoredItemState.TriggeredItems` (server-id based) | `MonitoredItemStateSnapshot.TriggeredByNames` (name based, N:M, round-trips through binary encoder) | n/a |
| Reconnect / transfer triggering replay | `RestoreTriggeringAsync` re-issues `SetTriggering` after every reconnect | `TransferSubscriptions`: no replay (server preserves links per spec); Recreate: automatic replay | n/a |
| Cancellation | Manual | Per call (CT in handler) | Built-in (CT on stream) |
| Composition | Hand-rolled | Hand-rolled | LINQ-style helpers |
| Backpressure | Custom logic | Custom logic | Bounded channel internally |
| Best for | Legacy callers | Long-lived, multi-item subscriptions | Short-lived / wait-for-X scenarios |

All three APIs can coexist on the same session — pick the one that
matches the use case.

## Reference

- Subscription source: `src/Opc.Ua.Client/Subscription/`
- Streaming source: `src/Opc.Ua.Client/Subscription/Streaming/`
- Helpers: `src/Opc.Ua.Client/Subscription/Streaming/StreamingSubscriptionExtensions.cs`
- Alarm streaming: `src/Opc.Ua.Client/Alarms/AlarmStreamExtensions.cs`
- Sessions architecture and engine choice: [Sessions.md](Sessions.md)
- Reference client sample:
  `samples/Reference/ConsoleReferenceClient/AlarmClientSample.cs`
