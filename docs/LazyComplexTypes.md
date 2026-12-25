<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# How the client loads a complex type on demand

Start with a common case: the server exposes hundreds of custom types, but the client reads one `Vector`.
The client needs the definition of `Vector` and the types of its fields. It does not need a complete
catalogue. A recorder forwarding the same binary value might never need a definition at all.

For code examples, see [Lazy complex types in the client](ComplexTypes.md#lazy-complex-types-in-the-client).
Without a lazy policy the client keeps its existing manual or full-loading behavior.

## Follow one read

1. The generated session service calls `ComplexTypeServiceAdapter`. It prepares outgoing values before
   splitting a request into batches. A failed conversion must not leave half a write on the server.
2. Each transport request carries the originating session's `ComplexValueOrigin`. Two sessions sharing
   a connection can therefore use different policies. The synchronous decoder reads the service envelope
   normally and stores an application `ExtensionObject` with its type identifier, encoding and owned body.
   **Do not make service requests in a decoder or encoder.** The receive loop must be free to process the
   metadata response itself.
3. In `Explicit` mode the application receives that envelope. A compatible encoder can forward it without
   inspecting its fields. Before changing the encoding, JSON profile or identifier mapping, resolve it
   asynchronously and map identifiers as needed. `ResolveAsync` returns a new value. A synchronous
   `TryGetValue` probe is not permission to start discovery.
4. In `Materialized` mode `ComplexTypeCoordinator` walks a private copy of the completed response.
   `ComplexValueWalker` finds opaque fields, including elements inside arrays, matrices and nested
   variants. The coordinator groups missing definitions, awaits discovery, replaces the resolved fields
   and repeats for newly visible children. Only the complete copy reaches application code.

## Keep discovery private and bounded

`LazyTypeCache` shares pending work for the same wire identifier within one authenticated generation.
Its worker borrows a metadata client. A cancelled waiter does not cancel the other callers' lookup.
The worker builds a private registration image and publishes it only after validating the dependencies.
An outstanding decoder can finish using its image while idle types are evicted. Application registrations
remain separate; registering a companion codec after bootstrap refreshes the private baseline.

Keep the deadline and body count on the whole operation, not on each field. A legacy server may only
provide an OPC Binary Schema dictionary. That fallback can require multiple related dictionaries, so
the first use may still be expensive or exceed the configured limit. Never silently fall back to a
partial structure. See [limits and measurements](ComplexTypes.md#tuning-and-diagnostics).

## Keep Publish independent of discovery

In `Materialized` mode, monitored-item creation queues the variable's declared DataType for prefetch.
It does not wait for the first value. A variable declared as `Structure` can return a subtype, so the
first notification can still miss the cache. Publish receipt continues while the ordered subscription
worker waits. Conversion takes place before callbacks and item caches see the notification.

For example, if message 2 is waiting for a type and 3 arrives, do not deliver 3 first. After reconnect,
the old capture may no longer be usable. The worker can request a fresh copy of 2 with Republish and
then deliver 3. It must account for both messages already buffered behind a gap and messages still
in the incoming queue. An empty transfer list means the server has no copies. Reactivation of the same
session gives no list, so the worker can still try Republish for an interrupted message. A response
decoded before reactivation can arrive afterwards. If only its decoder has expired, the live session
can request a fresh copy without waiting for another activation. The classic worker waits up to
10 seconds for session and channel recovery, including managed reconnect backoff, then tries once
in the original delivery slot. With
`RepublishAfterTransfer`, a live transfer reserves advertised copies until local conversion finishes.
If the old decoder fails, the new Materialized session requests and decodes the replacement before
the worker delivers later values. Buffered successors also wait for earlier gaps. After three
unsuccessful Republish attempts on a gap blocking Materialized delivery, the classic worker signals
`MessagesLost` and advances. The target engine queues the acknowledgement for the same subscription
lifetime. In V2, if a transfer Republish fails
transiently, the next Publish or keep-alive lets the worker retry before newer data. The retry limit
is three attempts per sequence, including sequences for which no original arrived. If recovery fails,
the worker moves on without delivering the missing value out of order. The failure observer receives
local conversion errors; the client logs a failed Republish separately.
A model-only refresh is not a session replacement and must not strand a file handle or an acknowledgement.
Bounded client queues and the server retransmission queue are not a guarantee of lossless delivery.

## Preserve a completed operation

A local error does not undo a successful `Call`, `Write` or `CreateSubscription`. On
`ComplexTypeDeliveryException`, inspect `Response` and `Paths`. A generated method that cannot convert
the returned fields to its declared CLR types exposes `MethodOutputException.Response`. Do not retry
the mutation just because projection failed. Record allocated identifiers before observing late
cancellation, and release an unreturned handle only through its issuing session.

When extending the client, start with `ComplexTypeModeMatrixTests` for the three representations,
`LazyTypeCacheTests` for discovery, and `MessageProcessorTests` for ordered delivery. Add a cold and a
warm case. For a mutation, also make the server return success with an undecodable application field
and assert both the retained outcome and the number of wire calls.
