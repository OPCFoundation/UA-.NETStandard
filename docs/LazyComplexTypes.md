<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Lazy complex types in the client

Select a delivery policy once per session. The policy applies to application structures in service results,
history pages, events and monitored values. The stack still interprets the service message and its control
structures. For example, a `DataChangeNotification` is a container; the structured value inside each monitored
item is application data.

| Policy | Receive | Send |
|---|---|---|
| `Materialized` | Resolve missing definitions and decode the values before successful delivery. | Send the typed instance, including edits. |
| `Explicit` | Keep the encoded body, even if a codec is already registered. | Forward compatible raw values or send a typed copy you resolved. |

Omitting the setting preserves existing behavior. Do not combine lazy discovery with `WithLoadComplexTypes()` or
`LoadComplexTypes = true`. [Full loading](ComplexTypes.md) can be preferable for dictionary-only servers and clients
that use most of a model. Lazy discovery requests the required DataTypes and their dependencies, not a whole
subtype tree or a legacy dictionary.

Use **Materialized** for an application that reads fields or uses generated clients. Use **Explicit** for a recorder
or relay that rarely inspects the payload. Both options apply to standalone and managed sessions, including clients
created with `CreateBindingAsync`. The setting travels with each local request, so sessions sharing a connection can
make different choices. It does not change the server or the negotiated [transport](Transports.md).

## Read a structured value

```csharp
using Opc.Ua;
using Opc.Ua.Client;

await using ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .WithLazyComplexTypes(ComplexTypeDelivery.Materialized, options => options with
    {
        TypeIdleTimeout = TimeSpan.FromMinutes(15),
        MaxCachedTypes = 512
    })
    .ConnectAsync(ct);

DataValue sample = await session.ReadValueAsync(variableId, ct);
if (sample.WrappedValue.TryGetStructure<IEncodeable>(out IEncodeable? body) && body is IStructure fields)
{
    Console.WriteLine(fields["Temperature"]);
}
```

The field name must match the model. A generated value can instead be read as its registered CLR type.
Runtime discovery does not generate an arbitrary application class. When writing back a modified value, use the
typed object and only send status and timestamps if the target supports them.

## Forward or explicitly resolve a retained body

```csharp
var factory = new DefaultSessionFactory(telemetry)
{
    LazyComplexTypes = new LazyComplexTypeOptions { Delivery = ComplexTypeDelivery.Explicit }
};
using ISession session = await factory.CreateAsync(
    configuration, endpoint, false, "Relay", 60_000, new UserIdentity(), default, ct);
DataValue sample = await session.ReadValueAsync(variableId, ct);
if (sample.WrappedValue.TryGetValue(out ExtensionObject raw))
{
    // A compatible relay can forward sample directly. To inspect or edit it:
    ExtensionObject typed = await raw.ResolveAsync(ct);
    if (typed.TryGetValue(out IEncodeable? value) && value is IStructure fields)
    {
        fields["Temperature"] = Variant.From(21.0);
        DataValue edited = sample.WithWrappedValue(Variant.From(typed));
        // Send edited, not sample. The original remains encoded.
    }
}
```

For direct construction set `Session.LazyComplexTypes` in its initializer. With DI, set
`ManagedSessionOptions.LazyComplexTypes` in the client options. The same immutable settings apply after recreation;
the cache and outstanding resolution tasks do not transfer to a replacement generation.

Explicit callers should use `DataValue`, `Variant` and `ExtensionObject` rather than a helper that requires a
decoded CLR type. `TryGetAsBinary`, `TryGetAsJson` and `TryGetAsXml` expose encoded bodies. A typed probe is not
a request to resolve. `ResolveAsync` returns a separate instance; reuse it when reading multiple fields. An unbound
raw body has no session from which to discover its definition. A stale body cannot be resolved against a successor.
Register application codecs before opening the session. The lazy cache starts from those registrations; it never
publishes discovered types to the shared channel factory. If a generated method has a typed structure output, new
proxies reject it before sending in Explicit mode. Use `CallAsync` with `Variant` arguments and resolve only the
outputs you need. Older generated proxies do not have this preflight check.

Avoid awaiting discovery in a subscription handler: copy the notification data you need, then process it outside
the ordered callback. The application owns any queue it creates.

Raw forwarding requires matching body encoding, profile and namespace/server mappings. Even when the outer ID
matches, an embedded `NodeId` can mean something different after an index change. Resolve and map the value before
changing representation. A binary byte string embedded in JSON is not field-wise JSON. JSON and XML writers still
validate syntax; forwarding does not promise identical whitespace or zero copies.

## Failure, buffering and limits

- In Materialized mode, creating monitored items starts background discovery. The actual wire type can differ from
  the declaration. A cold first sample waits in subscription order, not in the Publish receive loop. Prefetch is
  an optimization, not a guarantee that metadata exists or a user may read it.
- Both subscription engines continue to receive Publish responses during discovery. A slow lookup delays later
  samples in the same partition. Server queues, retransmission limits and the client's ingress limits still apply.
  A server may already have discarded an acknowledged message when conversion fails. An error callback does not
  request a retransmission. With confirmed acknowledgements, retain the handle until the application has decided
  how to handle the failure. The library does not confirm it on the application's behalf.
- A local `ComplexTypeDeliveryException` after a service response is not a server rejection. Inspect `Response`,
  `Paths` and `CleanupResult`; never automatically repeat a mutation. A local notification failure is reported
  via `ComplexTypeDeliveryFailed` rather than a successful raw callback. Inspect the original message when
  available. Acknowledgements are for whole messages, not individual values. See [subscriptions](Subscriptions.md).
- When creating or modifying monitored items, inspect `RawFilterResult` and `FilterResultError` on the classic
  item status or the V2 `IMonitoredItemFilterResult` interface. A failed filter-result conversion does not undo
  the server's creation of an item. The error contains the original results and server-assigned identifiers.
- Resolution is bounded by `ResolutionTimeout`, cancellation and decoder limits. One unknown body that exceeds the
  byte-string limit may be impossible to retain, even when a compiled codec could decode the corresponding structure
  directly. Delivery is not a persistence or lossless replay mechanism.
- `TypeIdleTimeout` expires unused roots. `MaxCachedTypes` bounds distinct discovered types, including dependencies,
  not bytes or aliases. Set either to `null` to disable that policy. Eviction never unregisters a generated codec
  or invalidates a delivered instance. A cold resolution can fetch metadata again. `MaxPendingTypes` and
  `MaxTypesPerLoad` bound discovery independently of cache capacity.
- The session owns the cache. Retained data does not hold a live connection open. Only internal bounded-lifetime
  buffers are pooled. The policy is local to each wire request; it is not serialized, ambient or shared between
  sessions on the same channel. A custom channel without the required capability cannot opt in.

## Tuning and diagnostics

| Setting | Default | Effect |
|---|---:|---|
| `ResolutionTimeout` | 10 seconds | Deadline for discovery and nested conversion of a unit. |
| `MaxPendingTypes` | 1,024 | Pending keys. Demand can displace speculative work. |
| `MaxTypesPerLoad` | 256 | Maximum distinct types in a discovery dependency closure. |
| `MaxBodiesPerDelivery` | 65,536 | Maximum opaque bodies across all rounds of one conversion. |
| `TypeIdleTimeout` | 5 minutes | Sliding expiry for roots not used again. |
| `MaxCachedTypes` | `null` | Optional capacity. Set it to bound retained registrations independently of time. |

Cache hits avoid network I/O, not decoding. Each `ResolveAsync` returns a fresh instance. Concurrent callers share
metadata requests, not mutable values. Cancelling a waiter does not cancel another caller's discovery. A closure
larger than the cache can be decoded from a temporary image if it fits `MaxTypesPerLoad`. The default builder
uses runtime structures and works without dynamic code. Evicting a registration cannot unload an individual CLR
type created by a custom Reflection.Emit builder.

The client meter reports `opc.ua.client.complextypes.` instruments: `metadata.requests`, `hits`, `joins`,
`evictions`, `cached`, `discovery.failures` and `resolution.duration` (milliseconds). Watch the duration alongside
subscription queue pressure. High eviction and request counts together can mean the active model exceeds the cache.
`TypeSystemClientTest.LazyReadOfServerDefinedStructureAsync` records separate first and subsequent read and resolve
times against the reference server. Compare with your model and network before setting a shorter deadline.

Use the [load harness](../perf/README.md) with `--scenario read --node-type structure --nodes 10` and vary
`--complex-types` between `off`, `eager`, `materialized` and `explicit`. This measures already registered values,
not cold discovery. In a short local .NET 10 Debug run, the client allocated about 4.4 KB per request with loading
off, 4.3 KB with eager loading, 6.5 KB with Materialized and 9.0 KB with Explicit. These are illustrative, not
throughput targets. Retaining ten small encoded bodies can cost more than decoding ten known structures. The
benefit to measure for your application is avoiding discovery of unused types and decoding of unused values.

## Implementation map

1. `Session.ComplexTypeServices` prepares a logical request before batching. The transport associates its
   response decoder with that wire request. `ComplexValueOrigin` selects which fields to retain. It holds the
   original mapping and a weak reference to the session generation, not a connection.
2. `ComplexTypeCoordinator` uses `ComplexValueWalker` to collect the next set of opaque bodies. The generated
   field visitors follow active fields, including nested structures, arrays, matrices and method arguments.
   A newly decoded structure can reveal another set of runtime types.
3. `LazyTypeCache` resolves encoding IDs to DataTypes and stages the required definitions with
   `ComplexTypeSystem.LoadExactTypesAsync`. Metadata calls use a separate generation-checked client without a
   delivery policy, so a metadata read never starts another round of automatic discovery.
4. The coordinator converts a private copy and returns it only after all rounds succeed. The subscription
   engines do that work during ordered dispatch, not while receiving Publish. An Explicit session skips the
   conversion step until the application calls `ResolveAsync`.
