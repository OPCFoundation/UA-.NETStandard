<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Value sources, attribute middleware and typed method binding (2.1)

Option 4 of the node manager redesign (issue
[#4735](https://github.com/OPCFoundation/UA-.NETStandard/issues/4735)),
built on route-once dispatch (`ReadOnlyMemory<ReadOperation>` /
`ReadOnlyMemory<WriteOperation>` slices per owning manager).

## Problem

A variable's Value could come from eight overlapping delegate slots on
`BaseVariableState` (`OnReadValue`, `OnSimpleReadValue`, `OnReadValueAsync`,
`OnSimpleReadValueAsync` and the four write siblings), resolved in a
precedence order that differed between the sync and async paths, plus
protected virtuals (`ValidateAsyncValueWrite`) and an internal "policy that
yields to a later simple handler". Methods had four (`OnCallMethod`,
`OnCallMethod2`, `OnCallMethod2Async`, `OnCallMethodWithResultAsync`), plus
the generated typed `OnCall` / `OnCallAsync`. Every handler received an
`ISystemContext` that had to be downcast to `ServerSystemContext` /
`ISessionSystemContext` to find the session or user.

## New types (all in `Opc.Ua.Types`, namespace `Opc.Ua`)

### `NodeCallbackContext` (typed callback context)

`readonly struct NodeCallbackContext(ISystemContext systemContext, CancellationToken cancellationToken)`

| Member | Source |
| --- | --- |
| `SystemContext` | the per-operation system context |
| `CancellationToken` | the operation's token (no separate parameter any more) |
| `OperationContext` (`IOperationContext?`) | `SystemContext as IOperationContext` |
| `UserId`, `PreferredLocales`, `NamespaceUris`, `TypeTable`, `Telemetry` | forwarded |
| `SessionId`, `UserIdentity` | C# 14 extension properties in `Opc.Ua.Core` (`ISessionSystemContext`) |
| `ServerContext`, `Server`, `RequestContext`, `Session` | C# 14 extension properties in `Opc.Ua.Server` (`NodeCallbackContextServerExtensions`) |

Callbacks never downcast. The struct is created once per routed operation
on the stack. It does not replace the per-request `ServerSystemContext`
copy: `NodeState` read/write still takes `ISystemContext`, so the copy stays
(see open questions).

### `VariableValueSource` (one source per variable)

`BaseVariableState.ValueSource` replaces all Value slots. A closed hierarchy:

| Source | Meaning | Read | Write |
| --- | --- | --- | --- |
| `StoredValueSource.Instance` (default, also `null`) | in-memory value, today's behaviour | cached value/status/timestamp | type/access checks, then cache |
| `CallbackValueSource` | typed delegates | `ValueReadCallback` (optional; absent = stored value) | `ValueWriteCallback` (optional; absent = stored value) |
| `ExternalValueSource` | an `IExternalValueProvider` plus an opaque `Address` per variable | provider batch | one-element provider batch (`Writable = false` stores the value) |

```csharp
public delegate ValueTask<ValueReadResult> ValueReadCallback(
    NodeCallbackContext context, BaseVariableState variable, ValueReadRequest request);
public delegate ValueTask<AttributeWriteResult> ValueWriteCallback(
    NodeCallbackContext context, BaseVariableState variable, ValueWriteRequest request);

public interface IExternalValueProvider
{
    ValueTask ReadAsync(NodeCallbackContext context, Memory<ExternalValueRead> reads);
    ValueTask WriteAsync(NodeCallbackContext context, Memory<ExternalValueWrite> writes);
}
```

`ValueReadRequest` carries `IndexRange`, `DataEncoding` and the cached
`StatusCode`/`Timestamp`. `ValueReadResult` carries the value, an optional
status (null = cached status), an optional source timestamp (MinValue =
cached, or now) and `IndexRangeApplied`: false (the default) makes the
framework apply index range, data encoding and the copy policy - the former
"simple" handlers; true means the callback did it - the former "full"
handlers. `ValueWriteRequest` carries the value, `IndexRange`, status and
timestamp; `CallbackValueSource.SupportsIndexRangeWrites` (default false)
rejects indexed writes with `Bad_WriteNotSupported` before the callback, as the
simple handlers did. The write result keeps `AttributeWriteResult`
(`ValueToStore` to store a converted value, `SuppressCacheUpdate` when the
callback/device owns the cache).

The common synchronous shapes need no boilerplate: `ValueReadHandler` /
`ValueWriteHandler` are `ServiceResult (NodeCallbackContext, BaseVariableState,
ref Variant value)` and `VariableValueSource.Callback(read, write)` (or
`CallbackValueSource.FromHandlers`) adapts them; changing `value` in a write
handler stores the changed value. The general form is
`new CallbackValueSource(read, write)`. Generated structured variable values
(`BaseVariableValue` subclasses) bind with `BaseVariableValue.CreateValueSource`.

Write validation that used to override `WriteValueAttribute` (now sealed) moves
to `protected virtual AttributeWriteResult ValidateValueWrite(ISystemContext,
NumericRange, Variant)`, which runs after the access and type checks and before
the source or the store; its `AttributeWriteResult` may request a callback after
the ordinary store (`AfterOrdinaryCacheCommit`, used by MultiStateValueDiscrete).

Sync callers (`NodeState.ReadAttribute` / `WriteAttribute`): the source is
invoked and must complete synchronously; a pending `ValueTask` yields
`Bad_NotSupported` instead of blocking (async sources are read through the async
API, which every service path uses). This replaces the old silent "sync read
ignores the async hook and returns the cache".

## Mapping onto routed read/write operations

`AsyncCustomNodeManager.ReadAsync(context, maxAge, ReadOnlyMemory<ReadOperation>)`:

1. One `NodeCallbackContext` for the slice.
2. Per operation: resolve the node once (`operation.Handle`), run the manager
   middleware `OnReading`.
3. Value reads of a `BaseVariableState` whose source is an
   `ExternalValueSource` and that has no node middleware are *deferred*: the
   variable's access checks run (`BaseVariableState.CheckValueReadable`) and the
   operation is added to the batch for its provider. A variable with node
   middleware is read individually (one-element batch), so its middleware runs.
4. Everything else is read through `NodeState.ReadAttributeAsync`, which
   runs node middleware and resolves the source exactly once.
5. Each provider is called once with all its deferred reads
   (`IExternalValueProvider.ReadAsync`), then every deferred result is
   completed in request order (`BaseVariableState.CompleteValueRead`:
   range/encoding/copy, status/timestamp fixups), the manager middleware
   `OnRead` runs and the timestamps are stamped. The response byte budget is
   charged for the deferred values as well.

Writes go through `WriteNodeAsync` per operation (OptionSet merge, audit,
semantic change), and the source resolves in `BaseVariableState`; an external
source is written with a one-element batch. Batched external writes are an
open question (ordering against audit/OptionSet merge).

## Attribute middleware

```csharp
public abstract class AttributeMiddleware
{
    public virtual ServiceResult? OnReading(in AttributeAccess access) => null;           // deny/short-circuit
    public virtual void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result) { }
    public virtual ServiceResult? OnWriting(in AttributeAccess access, ref DataValue value) => null; // validate/convert
    public virtual void OnWritten(in AttributeAccess access, in DataValue value, ServiceResult result) { } // audit
}
public readonly struct AttributeAccess { NodeCallbackContext Context; NodeState Node; uint AttributeId;
    NumericRange IndexRange; QualifiedName DataEncoding; }
```

Synchronous on purpose: pre/post phases around the source let a manager run
all `OnReading`/`OnWriting` hooks, batch the external sources, then run all
post hooks - a `next()` chain cannot batch. Registration:

- per node: `NodeState.UseMiddleware(AttributeMiddleware)` (any node class,
  any attribute; runs inside `NodeState.ReadAttribute[Async]` /
  `WriteAttribute[Async]`, so it holds for every caller);
- per manager: `AsyncCustomNodeManager.UseMiddleware(AttributeMiddleware)`
  (runs on the Read and Write service path, outside the node middleware; it
  does not run when a monitored item samples a node);
- per fluent node: `INodeBuilder.UseMiddleware(AttributeMiddleware)`.

Order: manager pre -> node pre -> source -> node post -> manager post.
Built-in: `InstrumentRangeMiddleware` (`Opc.Ua.Server`) replaces the hard-coded
AnalogItem InstrumentRange check in `WriteNodeAsync`; every manager pipeline
starts with it (remove it with `RemoveMiddleware(InstrumentRangeMiddleware.Instance)`).
Delegate helpers:
`AttributeMiddleware.ValidateWrite(...)`, `AttributeMiddleware.TransformRead(...)`.

## Typed method binding

`MethodState` has one binding, `OnCall`, of type

```csharp
public delegate ValueTask<ServiceResult> MethodCallHandler(NodeCallbackContext context, MethodCall call);
public sealed class MethodCall
{
    MethodState Method; NodeId ObjectId; ArrayOf<Variant> InputArguments;
    Variant[] OutputArguments;                 // pre-filled with defaults, one per declared output
    void SetInputArgumentResult(int index, ServiceResult result); // per-argument diagnostics
    ServiceResult Complete(MethodInvocationResult result);         // outputs + input results at once
    static MethodCallHandler FromSync(Func<NodeCallbackContext, MethodCall, ServiceResult> handler);
}
```

`OnCallMethod`, `OnCallMethod2`, `OnCallMethod2Async`,
`OnCallMethodWithResultAsync` and the sync `MethodState.Call` overloads are
removed; subclasses override `protected virtual ValueTask<ServiceResult>
CallAsync(NodeCallbackContext, MethodCall)`. Input validation, Executable /
UserExecutable and `OnCallValidationFailedAsync` are unchanged.

Generated method types (`XyzMethodState`) expose a typed `OnCall` property
(`new`, hides the untyped one) of type

```csharp
public delegate ValueTask<XyzMethodStateResult> XyzMethodStateMethodCallHandler(
    NodeCallbackContext context, XyzMethodState method, NodeId objectId, T1 in1, T2 in2);
```

Its setter installs an adapter into the base `OnCall` that decodes the inputs
and encodes the result's typed outputs, so there is still exactly one slot.
`XyzMethodStateResult` has implicit conversions from `ServiceResult` and
`StatusCode` for methods without outputs. The sync typed `OnCall` (with
`ref` outputs) and `OnCallAsync` are gone. The Fluent API (`INodeBuilder.OnCall`,
generated typed `OnCall` wrappers) emits the same binding; `OnCallWithResult`
is gone (`return call.Complete(result)`).

## Removed / replaced

| Removed | Replacement |
| --- | --- |
| `OnSimpleReadValue`, `OnSimpleReadValueAsync` | `CallbackValueSource` read, `IndexRangeApplied = false` |
| `OnReadValue`, `OnReadValueAsync` | `CallbackValueSource` read, `IndexRangeApplied = true` |
| `OnSimpleWriteValue`, `OnSimpleWriteValueAsync` | `CallbackValueSource` write, `SupportsIndexRangeWrites = false` |
| `OnWriteValue`, `OnWriteValueAsync` | `CallbackValueSource` write, `SupportsIndexRangeWrites = true` |
| `ValidateAsyncValueWrite`, `WriteValueAttribute` overrides, internal write policy | `ValidateValueWrite` override, or node `AttributeMiddleware.OnWriting` |
| `BaseVariableTypeState.OnSimpleReadValue/OnSimpleWriteValue` | stored value only |
| `NodeValue*EventHandler*`, `AttributeReadResult`, `AttributeSimpleReadResult` | `ValueReadCallback`, `ValueReadResult` |
| `OnCallMethod*`, `GenericMethodCalledEventHandler*`, `MethodCalledWithResultEventHandlerAsync` | `MethodState.OnCall` + `MethodCall` |
| generated `OnCall` (sync, `ref` outputs) + `OnCallAsync` | generated typed async `OnCall` |

## Not changed (scope)

The non-Value attribute hooks (`OnReadUserAccessLevel`,
`OnReadRolePermissions`, `OnReadUserExecutable`, ...) stay: the permission
stage of the dispatcher and the namespace-default permission reader depend on
them. Middleware can already express them; moving them is a follow-up.

## Decisions made during implementation

- A source without a writer (`CallbackValueSource` with no `Write`,
  `ExternalValueSource { Writable = false }`) stores written values, as a
  variable with only a read handler did before. Read-only is expressed by the
  access level, `ValidateValueWrite` or middleware, not by the source.
- The synchronous `NodeState.ReadAttribute` / `WriteAttribute` overloads run the
  node middleware too, so a caller cannot bypass it. The async path does not
  call them, so middleware runs once per operation.
- `BaseVariableState.ReadAttributeCoreAsync` falls back to the synchronous
  `ReadAttribute` when the variable has no source with a reader, so existing
  `ReadAttribute` overrides keep applying on the async service path.
- A synchronous write of a variable whose source does not complete
  synchronously returns `BadNotSupported` and is abandoned: the pending source
  write is observed but never committed to the cache.
- `ProgramStateMachineState` wires its cause methods through `OnCall`; the
  fluent `OnCall` replaces that default binding instead of rejecting it as
  occupied. Any other existing binding is still rejected.
- `MultiStateValueDiscreteState` resolves `ValueAsText`/`EnumValues` from the
  accepted request in `ValidateValueWrite` and applies them after the ordinary
  cache commit; the async write path clears change masks asynchronously.
- Built-in method bindings of framework types (conditions, program causes)
  are marked with `MethodState.MarkOnCallAsDefault()`. A condition installs
  its defaults only into an empty or default slot, and the fluent `OnCall`
  replaces a default but rejects an application binding. This replaces the old
  precedence of `OnCallWithResult` over the reinstalled typed handlers.
- A method without an `OutputArguments` property sets its outputs with
  `MethodCall.SetUndeclaredOutputArguments` (the PubSub manager's own methods).
- A failed source read keeps the source timestamp the source returned.
- A virtual-node family's `OnCall` is rejected with `BadInvalidState` once the
  builder is sealed, and with `BadConfigurationError` when already bound.
- `MethodState.CallAsync` reports the per-input validation results (Good) even
  when `MethodCall.Complete` omits input argument results.

## Open questions

Tracked in issue #5276.

1. Per-request `ServerSystemContext` copy: removable only once `NodeState`
   read/write take `NodeCallbackContext` instead of `ISystemContext`.
   Deferred to its own issue.
2. Batched external writes (ordering vs audit and OptionSet merge). Deferred
   to its own issue until a provider needs it. Proposed order: per operation
   pre middleware, audit preparation and OptionSet merge; one write call per
   provider; then post hooks and audit in request order.
3. Async middleware: **decided, no.** Sync pre/post phases are what make
   batching possible; asynchronous work belongs in a value source.
4. Moving the non-Value attribute hooks onto middleware. Deferred to its own
   issue (tied to the dispatcher permission stage).
5. Manager middleware on monitored-item sampling: **decided, service path
   only.** Sampling is the hottest path; node middleware covers checks that
   must hold for every caller.
6. `MethodState.OnCallValidationFailedAsync`: **done**, it takes
   `NodeCallbackContext` (the cancellation token moved into the context).

Also decided after review: a source without a writer keeps storing written
values (see above) and logs each such write at Debug level; the generated typed
`OnCall` getter reads through to the base slot (`MethodState.IsOnCallBoundTo`).
