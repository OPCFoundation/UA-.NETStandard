<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Migration Guide

Use this guide to migrate an application between versions of the OPC UA
.NET Standard Stack. Detailed, version-specific instructions live in the
[`migrate/`](migrate/) subfolder. This page links to those guides and
covers cross-cutting changes.

## Contents

- [General principles](#general-principles)
- [Migrating legacy GDS certificate requests](#migrating-legacy-gds-certificate-requests)
- [Migrating custom node write overrides](#migrating-custom-node-write-overrides)
- [Correcting preview onboarding ticket APIs](#correcting-preview-onboarding-ticket-apis)
- [Migrating confirmation-enabled ConfigurationFile providers](#migrating-confirmation-enabled-configurationfile-providers)
- [Program state numbers and managed execution](#program-state-numbers-and-managed-execution)
- [Empty LocalizedText fields in 2.0](#empty-localizedtext-fields-in-20)
- [Per-version migration index](#per-version-migration-index)
- [Migrating code that used the exposed diagnostics locks](#migrating-code-that-used-the-exposed-diagnostics-locks)
  - [Why there is no `[Obsolete]` shim](#why-there-is-no-obsolete-shim)
- [Migrating code that used ILocalNode.DataLock](#migrating-code-that-used-ilocalnodedatalock)
- [Migrating code that used BaseVariableValue.Lock](#migrating-code-that-used-basevariablevaluelock)
- [Migrating code that locked on a NodeState or a NodeBrowser](#migrating-code-that-locked-on-a-nodestate-or-a-nodebrowser)
- [Migrating code that used ApplicationConfiguration.PropertiesLock](#migrating-code-that-used-applicationconfigurationpropertieslock)
- [Migrating node types that override FindChild or CreateChild](#migrating-node-types-that-override-findchild-or-createchild)
- [Adopting replica-consistent NodeIds](#adopting-replica-consistent-nodeids)
- [Session user identifiers and custom operation contexts](#session-user-identifiers-and-custom-operation-contexts)
- [Removed members on ISession](#removed-members-on-isession)
- [Awaiting custom node-manager cleanup](#awaiting-custom-node-manager-cleanup)
- [Migrating custom NodeManager interfaces](#migrating-custom-nodemanager-interfaces)
- [Migrating NodeManager registration and runtime creation](#migrating-nodemanager-registration-and-runtime-creation)
- [Migrating synchronous StandardServer startup and reload hooks](#migrating-synchronous-standardserver-startup-and-reload-hooks)
- [Migrating code that called IServerInternal.Set\* mutators](#migrating-code-that-called-iserverinternalset-mutators)
- [Migrating IServerStartupTask implementations to IServerContext](#migrating-iserverstartuptask-implementations-to-iservercontext)
- [Removed members on IServerInternal](#removed-members-on-iserverinternal)
- [Migrating servers that relied on unserved history advertisement](#migrating-servers-that-relied-on-unserved-history-advertisement)
- [Migrating custom ISessionManager implementations to ShutdownAsync](#migrating-custom-isessionmanager-implementations-to-shutdownasync)
- [Configuring distributed address-space storage](#configuring-distributed-address-space-storage)
- [Configuring redundancy peer status](#configuring-redundancy-peer-status)
- [Migrating SamplingGroupManager create/modify overrides](#migrating-samplinggroupmanager-createmodify-overrides)
- [Migrating callers of the synchronous MonitoredNode2 notification wrappers](#migrating-callers-of-the-synchronous-monitorednode2-notification-wrappers)
- [Migrating condition subclasses to asynchronous state setters](#migrating-condition-subclasses-to-asynchronous-state-setters)
- [Migrating callers of the SecurityPolicies lookup and cryptography statics](#migrating-callers-of-the-securitypolicies-lookup-and-cryptography-statics)
- [Migrating code that drove the server subscription publish pipeline](#migrating-code-that-drove-the-server-subscription-publish-pipeline)
- [Migrating channel subclasses that guarded state with DataLock](#migrating-channel-subclasses-that-guarded-state-with-datalock)
- [Transport resource limits](#transport-resource-limits)
- [Identity token secret size limits](#identity-token-secret-size-limits)
- [Migrating channel subclasses that override HandleIncomingMessage](#migrating-channel-subclasses-that-override-handleincomingmessage)
- [Migrating custom IUserDatabase implementations](#migrating-custom-iuserdatabase-implementations)
- [Reading certificates from SecureChannelContext](#reading-certificates-from-securechannelcontext)
- [ContentFilter NULL semantics follow OPC 10000-4 1.05.07](#contentfilter-null-semantics-follow-opc-10000-4-10507)
- [Write service Value semantics follow OPC 10000-3 and OPC 10000-4](#write-service-value-semantics-follow-opc-10000-3-and-opc-10000-4)
- [Address space permissions, Call, NodeManagement and locales follow OPC 10000-3](#address-space-permissions-call-nodemanagement-and-locales-follow-opc-10000-3)
- [Hosted servers restrict anonymous sessions to read-only access](#hosted-servers-restrict-anonymous-sessions-to-read-only-access)
- [Migrating from the classic subscription fast callbacks and DefaultSubscription](#migrating-from-the-classic-subscription-fast-callbacks-and-defaultsubscription)
- [Migrating from the PublishSequenceNumbersToAcknowledge event](#migrating-from-the-publishsequencenumberstoacknowledge-event)
- [XML codec options](#xml-codec-options)
- [NodeManager lifecycle public surface in 2.1](#nodemanager-lifecycle-public-surface-in-21)
- [Migrating from 1.05.377 to 1.05.378](#migrating-from-105377-to-105378)
  - [Asynchronous as default](#asynchronous-as-default)
  - [Observability](#observability)
- [Migrating from 1.04 to 1.05](#migrating-from-104-to-105)
- [Support](#support)

## General principles

Compatibility is documented per API and release in the
[version-specific migration guides](migrate/). Some replaced APIs retain
`[Obsolete]` forwarders; others are removed and require source changes.
Resolve obsolete warnings before upgrading, and work through the applicable
minor-version guides in order; removal timing is specific to the API and release,
not a universal grace period or SemVer guarantee.
Consult the [Security Policy](../SECURITY.md) for maintained release lines.

> **Pro TIP.** Point your favourite coding agent at this guide and let
> it do the migration work for you. The
> [`opcua-v20-migration`](../.agents/skills/opcua-v20-migration/SKILL.md)
> agent skill knows when to load which sub-doc and runs the
> migration-analyzer codefixer end-to-end.

Copilot CLI discovers the skill automatically inside a clone. To install it
for use in any repository:

```bash
copilot plugin marketplace add OPCFoundation/UA-.NETStandard
copilot plugin install opcua-v20-migration@opcua-dotnet
```

## Migrating legacy GDS certificate requests

**Upgrade impact:** Legacy Global Discovery Server (GDS) pull certificate requests have no persisted
binding to the initiating client certificate and require a fresh certificate-bound
request. This affects both `StartSigningRequest` and `StartNewKeyPairRequest`
records carried over from a 1.5.x deployment. The pull `FinishRequest` method
rejects an unbound record with `Bad_UserAccessDenied` in the `New`, `Approved`,
or `Accepted` state. Prior approval or acceptance does not establish the missing
certificate binding.

Start a fresh request through the GDS OPC UA method and retain its new `RequestId`.
Obtain approval for that request according to the configured approval process.
Then call `FinishRequest` with the same client certificate used to start it.
A different Session or SecureChannel is permitted; a different client certificate
is not. Updating the client to retry `FinishRequest` with the old identifier does
not repair the missing binding.

Server-side callers that complete requests through `ICertificateRequest` must
use `IClientCertificateBoundCertificateRequestStore.FinishBoundRequest` and
provide the initiating client certificate fingerprint for bound requests.
Calling `ICertificateRequest.FinishRequest` for a bound request returns
`Bad_UserAccessDenied`.

The built-in persisted request fields and Start audit event do not establish
which SecureChannel client certificate initiated an unbound legacy request.
The application certificate being issued, its certificate signing request, and
the recorded user display name are not substitutes for that evidence. Do not
populate a missing fingerprint from the certificate of a later caller.
Custom stores or external audit systems may retain authenticated evidence that
the built-in store does not. This procedure does not retroactively bind an
existing request.

Custom request stores must implement
`IClientCertificateBoundCertificateRequestStore` and persist the binding with the
request. See [GDS extension points](GDS.md#extension-points) for the provider
contract and registration behavior.

## Migrating custom node write overrides

**Breaking change:** `NodeState.WriteAttributeAsync` is no longer virtual.
Move custom implementations to the protected virtual `WriteAttributeCoreAsync`
hook. Existing callers keep the same public method and parameters; derived node
types that override the public method require a source change and recompilation.

The public entrypoint now owns Value-write admission through validation, the
custom hook, callback dispatch and the correlated value/status/timestamp cache
commit. A public override could previously bypass that operation by not calling
base, or run custom behavior outside it. Making the public method non-virtual
prevents that bypass without exposing synchronization to derived types.

Before:

```csharp
public override ValueTask<ServiceResult> WriteAttributeAsync(
    ISystemContext context,
    uint attributeId,
    NumericRange indexRange,
    DataValue value,
    CancellationToken cancellationToken = default)
{
    return base.WriteAttributeAsync(
        context, attributeId, indexRange, value, cancellationToken);
}
```

After:

```csharp
protected override ValueTask<ServiceResult> WriteAttributeCoreAsync(
    ISystemContext context,
    uint attributeId,
    NumericRange indexRange,
    DataValue value,
    CancellationToken cancellationToken = default)
{
    return base.WriteAttributeCoreAsync(
        context, attributeId, indexRange, value, cancellationToken);
}
```

Keep custom validation and write behavior inside the core hook. Call the protected
base hook to retain native behavior; do not call the public `WriteAttributeAsync`
on the same node from that hook. When admission is bound, the nested public call
waits behind the operation that invoked the hook until its cancellation token is
cancelled. Cancellation unwinds that wait and releases the outer operation's
admission. There is no invocation identity that distinguishes this call from an
independent queued writer, so ordinary overlapping asynchronous writers continue
to wait and serialize.

The synchronous `WriteAttribute` entrypoint is non-virtual and keeps its
synchronous implementation, including protected `WriteValueAttribute`
customization. It does not block on the asynchronous hook. Both public paths
apply the same Value-write admission where an owning runtime binds it.

On an executor-bound node, an asynchronous Value write no longer falls back to
the synchronous implementation. Configure `OnWriteValueAsync` or
`OnSimpleWriteValueAsync` on a `BaseVariableState`, or implement the asynchronous
core yourself. When no native asynchronous implementation handles the write, it
returns `BadNotSupported` without invoking synchronous handlers or changing the
cached value, status or timestamp. This includes variables with no write
handlers. Calling the synchronous entrypoint remains supported; wrapping it in
an asynchronous core would violate this rule.

Scales supplies a native async cache-write policy for its stock writable
variables, including product targets, tolerances and recipe condition settings.
That policy retains native validation and correlated cache commit. Custom
synchronous-only handlers require an asynchronous implementation; they are
neither invoked nor silently bypassed by the policy.
Stock `MultiStateValueDiscreteState` notification settings use a separate native
async enum policy, including `ValueAsText` updates after a successful cache
commit. Native validation checks access/type before enum membership; the
synchronous implementation checks enum membership first. Application-defined
subclasses, `SelectionListState` and `MultiStateDiscreteState` do not receive
these policies; provide their native async behavior explicitly.

Unbound nodes retain their existing synchronous fallback. Non-Value attributes
still dispatch to the protected core without Value-write admission.

Direct assignments to node properties do not pass through these methods and
require application serialization. See [Scales write coordination](Scales.md)
for the runtime-specific rejection and publication behavior.

## Correcting preview onboarding ticket APIs

Part 21 `EncodedTicket` is a String subtype. Applications using the earlier
2.0 preview onboarding APIs must pass signed JSON envelopes as
`ArrayOf<string>`, not `ArrayOf<ByteString>`. The obsolete `OnboardingClient`
byte-input overloads decode UTF-8 before sending String values; invalid UTF-8
throws locally. They do not preserve the incorrect ByteString wire format.
This correction does not replace an onboarding API from 1.5.378.

Server hosts must pass an `IOnboardingTicketValidator` when calling
`BindToTicketStore`. The obsolete overload without a validator rejects
registration with `BadConfigurationError` instead of storing unverified
tickets. Register authority stores through `AddOnboardingTickets` and resolve
the validator from dependency injection, or construct it with an explicit
trust provider. See [onboarding configuration](Onboarding.md#opc-10000-21-onboardingclient).

## Migrating confirmation-enabled ConfigurationFile providers

Providers that set `IApplicationConfigurationFileProvider.RequiresConfirmation`
to `true` must now implement `IRecoverableApplicationConfigurationFileProvider`.
Without it, the server rejects `CloseAndUpdate` with `Bad_NotSupported` before
calling validation or changing provider state. Providers that do not require
confirmation are unaffected.

The new interface requires durable storage for the previous configuration, the
proposed configuration and targets, the update identifier, apply time and
optional revert deadline. Implement `ApplyPendingUpdateAsync`,
`ConfirmPendingUpdateAsync` and `RevertPendingUpdateAsync` as atomic,
idempotent operations scoped to that identifier. `GetPendingUpdateAsync` must
return the transaction state after process restart so the server can apply,
confirm or revert it before exposing `ConfigurationFile`.

Persist the rollback snapshot and revert deadline in the provider's durable
transaction store. The server owns timer scheduling; the provider supplies the
pending state used to recover after restart. A provider must not report
successful staging until the new configuration and prior state can be
recovered. See the [ConfigurationFile provider contract in
CertificateManager.md](CertificateManager.md#optional-serverconfiguration-surface-opc-ua-part-12-7103-71013-71020)
for the full behavior and registration guidance.

## Program state numbers and managed execution

`ProgramStateMachineState.CurrentState.Number` now agrees with the standard
model: Halted=11, Ready=12, Running=13 and Suspended=14. Earlier runtime values
were 4, 1, 2 and 3 respectively. Compare using `Opc.Ua.Programs.ProgramState`
or the standard state NodeIds instead of the old numeric values. State and
transition declarations in namespace zero are unchanged. Generated Program
subtypes now reference those inherited declarations in namespace zero instead
of incorrectly qualifying their numeric identifiers with the subtype namespace.

The opt-in [Program runtime](Programs.md) owns provider execution, lifecycle,
results and diagnostics. Its Reset follows the explicit Part 10 definition
(Halted-to-Ready); the existing low-level Reset-from-Suspended behavior remains.
Do not drive the same node through both an attached runtime and independent
legacy FSM callbacks. Existing synchronous methods are not sync-over-async
wrappers around the new runtime.

## Empty LocalizedText fields in 2.0

`LocalizedText.Locale` and `LocalizedText.Text` now expose empty strings as
`null`, matching the absent-field representation in OPC 10000-6, Table 24.
Plain values constructed with both fields null or empty are the null value,
including `new LocalizedText(string.Empty)`. Whitespace is not normalized.
Use null-aware checks rather than relying on `Text == string.Empty`.

Equality and hashing use these canonical fields, so empty inputs compare and
hash like null inputs before and after encoding. Translation keys, templates,
arguments, dictionaries and fallback metadata are retained. An explicitly
empty selected translation remains absent text rather than selecting fallback
text; its `Text` property returns `null`. Translation-backed values retain
their metadata and are not necessarily `IsNull`, even when both exposed fields
are null.

## Per-version migration index

| From | To | Where to read |
| --- | --- | --- |
| `2.0.x` | `2.1` | [§ NodeManager lifecycle public surface in 2.1](#nodemanager-lifecycle-public-surface-in-21) — 36 lifecycle types are internal; `NodeManagerSlot` is the only registration handle. |
| `2.0.2` | `2.0.3` | [`migrate/2.0.3/`](migrate/2.0.3/README.md) — deprecations: `[Obsolete]` warnings (`UA0031`) point at the replacement APIs. The PubSub, WoT connectivity and Boiler sample factories are now asynchronous only, so direct `Create(...)` calls must move to `CreateAsync(...)`. |
| `1.5.378` | `2.0.x` | [`migrate/2.0.x/`](migrate/2.0.x/README.md) — landing page and symptom-based thematic sub-doc index. |
| `1.05.377` | `1.05.378` | [§ inline below](#migrating-from-105377-to-105378) — small enough to keep on this page. |
| `1.04` | `1.05` | [§ inline below](#migrating-from-104-to-105) — small enough to keep on this page. |

Looking for the broader narrative (non-prescriptive overview of what
changed in a release)? See
[What's New in 2.0](WhatsNewIn2.0.md).

## Migrating code that used the exposed diagnostics locks

`IServerInternal`, `ISession` and `ISubscription` no longer expose their
synchronization primitives. The removed members are:

| Interface | Removed |
| --- | --- |
| `IServerInternal` | `DiagnosticsLock`, `DiagnosticsWriteLock` |
| `ISession` | `DiagnosticsLock` |
| `ISubscription` | `DiagnosticsLock`, `DiagnosticsWriteLock` |

A caller could not reason about these locks: it could not see what else took
them, in what order, or for how long, and holding one across a call back into
the stack could deadlock. Each owner now applies the mutation itself, so the
critical section stays inside the object that understands it.

```csharp
// was
lock (server.DiagnosticsLock)
{
    server.ServerDiagnostics.RejectedSessionCount++;
}

// now
server.UpdateServerDiagnostics(diagnostics => diagnostics.RejectedSessionCount++);
```

The same shape applies to sessions and subscriptions:

```csharp
session.UpdateDiagnostics(diagnostics => diagnostics.ClientLastContactTime = now);
subscription.UpdateDiagnostics(diagnostics => diagnostics.NextSequenceNumber = next);
```

To read a value derived from the session or subscription diagnostics, use the
read counterpart, which holds the same lock for the duration of the projection:

```csharp
uint count = session.ReadDiagnostics(diagnostics => diagnostics.RepublishRequestCount);
```

**Do not let the diagnostics object escape the callback.** Once the callback
returns the lock is released, so any field read from a captured reference is
unsynchronized. Project the values you need inside the callback and return
those.

`IServerInternal.ServerDiagnostics` was removed for the same reason: it handed
out the mutable structure that the lock protects. `UpdateServerDiagnostics` and
the diagnostic node manager are the supported paths.

Analyzer `UA0024` flags each removed member and names its replacement. It
reports rather than auto-fixes: turning a `lock` statement body into a lambda is
not a transformation that can be applied safely without understanding what the
body captures and returns.

### Why there is no `[Obsolete]` shim

The exposed diagnostics-lock members are removed without `[Obsolete]` shims.
A lock is only useful if it is *the* lock the
owner takes. A shim would have to hand back either a lock nobody else takes -
silently turning a working critical section into no synchronization at all - or
the real lock, which is exactly the coupling being removed. A missing member is
a compile error the analyzer explains; a shim would be a race that shows up in
production. `ISession` and `ISubscription` are also implemented by downstream
code, and re-adding an interface member would break every implementer.

## Migrating code that used ILocalNode.DataLock

`ILocalNode.DataLock` (implemented by `Node`) was removed. It returned the node
instance itself, so `lock (node.DataLock)` was `lock (node)`: one lock shared
between the stack, the node and every caller, taken in an order none of them
could see.

```csharp
// was
lock (node.DataLock)
{
    value = node.Value;
}

// now - the node guards its own state
value = node.Value;
```

If the surrounding operation has to stay atomic across several calls, take a
lock the calling component owns. Do not reach for one that is reachable from a
shared node. Analyzer `UA0025` flags the removed member.

## Migrating code that used BaseVariableValue.Lock

`BaseVariableValue.Lock` was removed, and the constructor now takes a
`System.Threading.Lock` instead of an `object`.

A derived value class - as emitted by the source generator for every
structure variable - synchronizes through the protected `EnterLock()` /
`ExitLock()` pair:

```csharp
EnterLock();
try
{
    // read or write the value fields
}
finally
{
    ExitLock();
}
```

A component that has to make its own state atomic with the value passes a lock
it already owns to the constructor and takes that one directly. This is how the
server keeps its status and its diagnostics mutually exclusive:

```csharp
private readonly Lock m_diagnosticsLock = new();

// the value is constructed with the lock its owner already holds elsewhere
m_status = new ServerStatusValue(statusNode, status, m_diagnosticsLock);

// so the owner synchronizes against the value without the value handing anything out
lock (m_diagnosticsLock)
{
    ...
}
```

Analyzer `UA0026` flags the removed member. Note that regenerating the model
sources with the 2.0 generator produces the `EnterLock()` / `ExitLock()` form
already, so this only affects hand-written derived value classes and callers.

## Migrating code that locked on a NodeState or a NodeBrowser

Remove external `lock (node)` statements: `NodeState` synchronizes its own
attributes and collections. Replace reference check-then-add pairs with
`AddReferenceIfMissing`. Browsers are single-consumer, and `NodeBrowser.DataLock`
is removed (analyzer `UA0027`).

The [node-state migration guide](migrate/2.0.x/node-states.md#nodestate-guards-itself-nodebrowser-is-single-consumer-ua0027)
contains the before/after examples and the `PopulateBrowserSynchronized`
requirement for custom browsers. For I/O-backed iteration, see
[the async iteration seam](migrate/2.0.x/node-states.md#nodebrowser-gains-an-async-iteration-seam).
The current [threading contract](NodeManagers.md#threading-contract-for-nodes-and-browsers)
defines snapshot and synchronization boundaries.

## Migrating code that used ApplicationConfiguration.PropertiesLock

`ApplicationConfiguration.PropertiesLock` was removed. It returned the
properties dictionary itself, so `lock (configuration.PropertiesLock)` was
`lock (configuration.Properties)`: the lock was the data it guarded, shared
between the configuration and every caller, taken in an order none of them could
see.

`Properties` is now a concurrent dictionary, so each individual operation is
already atomic and most callers simply drop the `lock`:

```csharp
// was
lock (configuration.PropertiesLock)
{
    configuration.Properties["MyKey"] = value;
}

// now
configuration.Properties["MyKey"] = value;
```

The one combination that needs more than a single operation is get-or-add, which
has its own member:

```csharp
// was
lock (configuration.PropertiesLock)
{
    if (configuration.Properties.TryGetValue("MyKey", out object? existing))
    {
        return (MyType)existing;
    }
    var created = Build();
    configuration.Properties["MyKey"] = created;
    return created;
}

// now
return configuration.GetOrAddProperty("MyKey", Build);
```

`GetOrAddProperty` deliberately does **not** invoke the factory under a lock, so
a caller cannot hold a critical section across a callback. Under contention the
factory may run more than once; only one result is published and every caller
receives that same instance, so keep the factory free of side effects that would
matter if it ran twice.

Enumerating `Properties` while another
thread writes no longer throws `InvalidOperationException`. It yields a
moment-in-time view instead. Code that relied on the exception to detect
concurrent modification has to detect it some other way.

Analyzer `UA0028` flags the removed member.

## Migrating node types that override FindChild or CreateChild
`NodeState.FindChild` and `NodeState.CreateChild` take
`assignInstanceNodeIds` as their last parameter, and the four argument
`FindChild` / two argument `CreateChild` virtuals are gone. The parameter
defaults to `true`, so **call sites are unaffected**; an override fails to
compile (`CS0115`) until the parameter is added and passed on.

Behaviour note: a node copy — `NodeState.Create(context, source)` and the
`Initialize(ISystemContext, NodeState)` path behind it — now passes
`assignInstanceNodeIds: false`. It no longer asks
`ISystemContext.NodeIdFactory` for identifiers that the copy overwrites
from the source on the very next statement. If your `INodeIdFactory`
counts, reserves or audits every allocation, expect **fewer** calls than in
1.5.378 for the same address space; the resulting NodeIds are unchanged.
Any `NodeState` subclass you own must thread the argument into its
`CreateOrReplace<Child>` calls to get that benefit.

See
[Node states § FindChild and CreateChild](migrate/2.0.x/node-states.md#nodestate-findchild-and-createchild-state-nodeid-assignment)
for the before/after and
[Custom node types and assignment control](NodeManagers.md#custom-node-types-and-assignment-control)
for the runtime rules.

## Adopting replica-consistent NodeIds

When moving a custom 1.5.378 redundant deployment to the 2.0 shared address-space
modules, configure [`UseReplicaNodeIdentity`](ReplicaNodeIdentity.md) with the same
ordered model/instance namespace list on every replica. Namespace 1 remains local
to each ApplicationUri; shared namespaces start at index 2. Do not assume that
previously clock-seeded counters or namespace registration order form a portable
identity contract. Preserve existing agreed IDs explicitly where compatible, or
plan an offline namespace/identifier migration and client cutover.

Unbound legacy shared state is not automatically adopted or renumbered. The
identity module refuses unknown or conflicting stored contracts; see its
new-store provisioning and migration limits before attaching an existing store.

## Session user identifiers and custom operation contexts

Custom `ISessionOperationContext` implementations must expose `string? ClientUserId`.
Forward it from the standard request context when wrapping one; otherwise use the
authenticated token's user identifier, not its display label. Anonymous users
have a `null` identifier.

`SessionSystemContext.UserId` reports `ClientUserId`. Code that used it as a
display label should use `UserIdentity.DisplayName` explicitly instead. See
[session user identifiers](migrate/2.0.x/sessions-subscriptions.md#session-user-identifiers)
for the token mapping and authorization limits.

## Removed members on ISession

`ISession.SessionDiagnostics` is removed. It handed out the whole mutable
`SessionDiagnosticsDataType` — the structure the session's diagnostics lock
protects — so a caller could read a field while the owner was writing it.

Every server-side reader wanted one value out of it, and those two values are
now on the interface directly:

```csharp
// was
string? uri = session.SessionDiagnostics?.ClientDescription?.ApplicationUri;
string name = session.SessionDiagnostics?.SessionName ?? string.Empty;

// now
string? uri = session.ClientApplicationUri;
string name = session.SessionName;
```

For anything else in the structure, project it inside `ReadDiagnostics`, which
holds the lock for the duration of the projection:

```csharp
uint reads = session.ReadDiagnostics(diagnostics => diagnostics.ReadCount.TotalCount);
```

`SessionName` is read from the field it was always a copy of rather than from
the diagnostics, because it is assigned once during construction and a value
that cannot change should not cost a lock.

The concrete `Session` still exposes `SessionDiagnostics`; only the interface
loses it.

`ISession.ValidateBeforeActivate` — the synchronous overload with
`out IUserIdentityTokenHandler?` and `out UserTokenPolicy?` parameters — is
removed. It had no caller anywhere in the stack, its samples or its tests other
than tests written for it, and it had been `[Obsolete]` since 1.5.378.

Use `ValidateBeforeActivateAsync`, which returns the same two values as a tuple:

```csharp
(IUserIdentityTokenHandler identityToken, UserTokenPolicy? userTokenPolicy) =
    await session.ValidateBeforeActivateAsync(
        context, clientSignature, userIdentityToken, userTokenSignature, ct)
    .ConfigureAwait(false);
```

The synchronous overload could not verify a user token that required
decryption, so on a secure endpoint it failed closed and directed callers to
the asynchronous path anyway.

The history continuation points moved off `ISession`, no longer pass `object`,
and are saved and restored through the `OperationContext` that the server
passes to the node manager. `IHistoryContinuationPoint` carries the point's own
`Guid Id` and extends `IDisposable`:

```csharp
// was
session.SaveHistoryContinuationPoint(state.Id, state);
object? restored = session.RestoreHistoryContinuationPoint(bytes);

// now: context is the OperationContext passed to HistoryReadAsync
context.SaveHistoryContinuationPoint(state);   // the point carries its Id
IHistoryContinuationPoint? restored = context.RestoreHistoryContinuationPoint(bytes);
```

The asynchronous `SaveHistoryContinuationPointAsync` and
`RestoreHistoryContinuationPointAsync` also persist and claim portable points.
One session can carry several concurrent HistoryRead requests. The context
identifies the request a point belongs to, so the server can pin the point
until the response returns it and keep the slot of a continued operation
(Part 4 §7.9). The context-free `ISessionContinuationPoints.SaveHistory`,
`SaveHistoryAsync`, `RestoreHistory` and `RestoreHistoryAsync` are obsolete and
will be removed with the next breaking release. They know no request: a point
they save is not pinned and can be evicted before the response returns it, its
token binds to the returning callback only once, and a restore reserves no slot
and returns null for the point of a resumed read. `ReleaseHistory` needs no
request and is not obsolete.

Implement `IHistoryContinuationPoint` on whatever type you store. The session
previously disposed only those points that happened to implement `IDisposable`
and silently leaked the rest; every point is now disposed.

## Awaiting custom node-manager cleanup

When directly owning a `CustomNodeManager2`, use `await using` or await
`DisposeAsync()` if subsequent work depends on its resources being released.
Unlike the synchronous cleanup in 1.5.x, `Dispose()` now closes admission and
can return while previously admitted operations finish. The monitored-item
manager and address-space nodes remain alive until those operations return.
New service and lifecycle calls after admission closes throw
`ObjectDisposedException`.

An admitted callback may call `Dispose()` to initiate shutdown, but must not
await its own drain with `DisposeAsync()`. Await completion outside the
callback. Server and master-node-manager asynchronous teardown already await
adapted synchronous managers, so server-owned managers need no additional
disposal call.

## Migrating custom NodeManager interfaces

Custom managers implementing `INodeManager`, `INodeManager2` or
`IAsyncNodeManager` directly must update changed signatures. Direct
`IAsyncNodeManager` implementations also have new required members.
Subclasses overriding the old monitored-item transfer methods must move their
overrides to the options-taking methods used by server dispatch. See
[custom NodeManager interface changes](migrate/2.0.x/node-states.md#custom-nodemanager-interface-changes)
for the affected methods and deferred initial-value behavior.

The protected `PredefinedNodes` property on `CustomNodeManager2` and
`AsyncCustomNodeManager`, and the protected `RootNotifiers` property on
`AsyncCustomNodeManager`, now return `PredefinedNodeDictionary` instead of
`NodeIdDictionary<NodeState>`. These are binary-breaking changes: recompile
subclasses and update explicit dictionary types. The indexer and common lookup
and mutation methods remain available, but the new type is not a
`ConcurrentDictionary`. Conditional removal and update compare the stored
node by reference, rather than calling its `Equals` method.

## Migrating NodeManager registration and runtime creation

`MasterNodeManager` constructors that accept preconstructed application
managers are obsolete. `StandardServer` rejects those managers during startup
because it cannot isolate their prior construction from serving metadata.
Register application managers as factories instead. In `CreateMasterNodeManagerAsync`
(or obsolete `CreateMasterNodeManager`) overrides, combine
`GetInitialNodeManagerFactories()` with factories for any additional models and
pass the factories to the master constructor without invoking them. The obsolete
constructors remain available for standalone dispatch. See
[startup registration](NodeManagers.md#startup-registration).

For `CustomNodeManager2.CreateNode` calls made while the server is running,
await `CreateNodeAsync` from an asynchronous caller. The synchronous method is
obsolete and does not run unresolved monitored-item recovery. The asynchronous
method creates and indexes the nodes before recovery, so cancellation or a
recovery failure can throw after the nodes exist. Check the address space before
retrying.

## Migrating synchronous StandardServer startup and reload hooks

The startup of `StandardServer` no longer blocks a thread on asynchronous work:

- **`CreateMasterNodeManagerAsync` is the hook the startup awaits**, with the
  startup cancellation token. The synchronous `CreateMasterNodeManager` is
  obsolete. A subclass that still overrides it keeps working: the startup calls
  that override instead of the asynchronous hook. Move the body to a
  `CreateMasterNodeManagerAsync` override and pass the token on.
- **`SetServerStateAsync` and `SetServerErrorAsync`** take the server lock with
  `WaitAsync`. The startup calls `SetServerStateAsync`; it still calls an
  override of the synchronous `SetServerState`, so existing overrides keep
  observing the state changes. `OnServerStarting` still holds the server lock
  only around its own work, never while subclass code runs, so an override may
  call `SetServerError` before or after calling the base.
- **`OnConfigurationChangedAsync(object, ConfigurationWatcherEventArgs)` is
  obsolete.** It was an `async void` event handler that raced the server stop
  and lost its exceptions. Override
  `OnConfigurationChangedAsync(ConfigurationWatcherEventArgs, CancellationToken)`
  instead: reloads run one at a time, the server stop cancels the running reload
  and waits for it, and an exception is logged. A change raised after the stop is
  dropped.
- **`ShutDownDelay()` is obsolete.** It blocks with `Thread.Sleep`, and the
  server no longer calls it: `StopAsync` runs the shutdown countdown without
  blocking. Remove calls to it from subclasses.

## AddPredefinedNodeAsync registration overload

`AsyncCustomNodeManager` has a new protected virtual
`AddPredefinedNodeAsync(ISystemContext, NodeState, PredefinedNodeRegistration, CancellationToken)`.
The `PredefinedNodeRegistration` argument carries the state of the subtree
registration the call belongs to: whether the node is a nested child
(`IsNested`) and the NodeId an AddNodes request reserved (`ReservedNodeId`).
The framework calls only this overload, including for every child of a
subtree, which it registers with `registration.ForChild()`.

The overload without the registration,
`AddPredefinedNodeAsync(ISystemContext, NodeState, CancellationToken)`, is
obsolete:

- Override the new overload and pass `registration` to the base call
  unchanged.
- To start a registration, call the public
  `AddPredefinedNodeAsync(NodeState, CancellationToken)`, which uses
  `SystemContext`, or pass `PredefinedNodeRegistration.TopLevel` with another
  context.

An override of the obsolete overload still runs once for every node, but its
base call registers the node without the state of the enclosing registration:
every node of the subtree is announced to the local address space (also when
the local address space drove the add and announces the root itself), and a
subtree created by AddNodes can replace a node that took one of its
identifiers after they were reserved. A registration started from inside
another one for a node that is not its child is now a separate top-level
registration and announces its node.

## Migrating code that called IServerInternal.Set* mutators

`IServerInternal` no longer exposes the twelve `Set*` binding methods or
`CreateServerObjectAsync`. They were startup plumbing: `StandardServer` calls
each exactly once, in one block, to carry a `Create*` factory result into the
datastore. Publishing them on the interface let any holder rewire a running
server, which would leave every component that had already resolved a subsystem
holding the previous instance.

The supported seam is the factory seam, which already existed for every
subsystem here:

| Instead of | Override | Or register in DI |
| --- | --- | --- |
| `SetRoleManager` | `StandardServer.CreateRoleManager` | `IRoleManager` |
| `SetUserManagement` | `StandardServer.CreateUserManagement` (new) | `IUserManagement` |
| `SetMonitoredItemQueueFactory` | `StandardServer.CreateMonitoredItemQueueFactory` | `IMonitoredItemQueueFactory` |
| `SetSubscriptionStore` | `StandardServer.CreateSubscriptionStore` | `ISubscriptionStore` |
| `SetMainNodeManagerFactory` | `StandardServer.CreateMainNodeManagerFactory` | — |
| `SetNodeManager` | `StandardServer.CreateMasterNodeManagerAsync` | — |
| `SetSessionManager` | `StandardServer.CreateSessionManager` / `CreateSubscriptionManager` | `ISessionManager`, `ISubscriptionManager` |
| `SetAggregateManager` | `StandardServer.CreateAggregateManagerAsync` | — |
| `SetModellingRulesManager` | `StandardServer.CreateModellingRulesManagerAsync` | — |
| `SetConformanceUnitsManager` | `StandardServer.CreateConformanceUnitsManagerAsync` | — |

`CreateUserManagement` is new in this release, because user management was the
one subsystem with no factory seam. Registering an `IUserManagement` in the
container also switches on the username/password authenticator; override
`CreateUserManagement` if you want the Part 18 §5 model without that.

`SetIdentityRegistry` is **removed with no replacement**. Nothing ever called
it: the supported route has always been
`ServerIdentityRegistryExtensions.RegisterDefaultAuthenticators`, which adds
authenticators to the default registry rather than replacing it.

The methods remain on the concrete `ServerInternalData`, so code that already
held that type keeps compiling. Binding is now refused once the server has
finished starting — a late `Set*` throws `ServiceResultException` with
`BadInvalidState` naming the operation.

## Migrating IServerStartupTask implementations to IServerContext

`IServerStartupTask.OnServerStartedAsync` now receives an `IServerContext`
instead of an `IServerInternal`. `IServerInternal` derives from
`IServerContext`, so the host still passes the same object; only the
declared parameter type changes and an implementation fails to compile
(`CS0535`) until its signature is updated.

`IServerContext` is the ambient view of a running server. It carries what
is server-wide and nothing else — it deliberately does not hand
out the server's subsystems. A startup task that needs a subsystem takes it
as a constructor dependency, which every implementation in this repository
already did for its other dependencies.

Rewrite the member reads that no longer resolve:

| Was | Now |
| --- | --- |
| `server.Telemetry` | `server.DefaultSystemContext.Telemetry` |
| `server.NamespaceUris` | `server.DefaultSystemContext.NamespaceUris` |
| `server.ServerUris` | `server.DefaultSystemContext.ServerUris` |
| `server.TypeTree` | `server.DefaultSystemContext.TypeTable` |
| `server.Factory` | `server.DefaultSystemContext.EncodeableFactory` |
| `server.DiagnosticsNodeManager.FindPredefinedNode<T>(id)` | `server.FindPredefinedNode<T>(id)` |
| `server.NodeManager.NodeManagers` + a type test | `server.FindNodeManagers<TCapability>()` |
| `server.SessionManager`, `server.SubscriptionManager`, `server.RequestManager`, `server.AggregateManager`, `server.RoleManager`, `server.IdentityRegistry`, … | constructor injection |

`server.MessageContext` is unchanged and remains on `IServerContext`. Do
**not** substitute `server.DefaultSystemContext.AsMessageContext()` for it:
that conversion produces a context with *default* decoding limits rather
than the server's configured `MaxStringLength`, `MaxArrayLength` and
`MaxByteStringLength`, which silently widens what your component accepts.

Tests that hand a `Mock<IServerInternal>` to a startup task keep compiling,
because the mock still satisfies `IServerContext`. Stub the members the task
actually reads now — typically `DefaultSystemContext` and any
`FindNodeManagers<T>()` — or the mock returns `null` and the task fails at
run time rather than at build time.

## Removed members on IServerInternal

The following members had no consumer anywhere in the stack, its samples or
its tests, and have been removed. Each has a direct replacement:

| Removed | Use instead |
| --- | --- |
| `CloseSession(OperationContext, NodeId, bool)` | `CloseSessionAsync(…)` |
| `Status` | `CurrentState` to read, `UpdateServerStatus` to write |
| `ServerDiagnostics` | `UpdateServerDiagnostics(Action<…>)` |
| `DiagnosticsEnabled` | `IDiagnosticsNodeManager.DiagnosticsEnabled` |
| `ModellingRulesManager`, `ConformanceUnitsManager` | the concrete `ServerInternalData`, which owns them |

`MessageContext`, `DefaultSystemContext`, `CurrentState`, `ServerObject`,
`ReportEventAsync`, `CloseSessionAsync`, `DeleteSubscriptionAsync` and
`UpdateServerDiagnostics` all moved *down* to `IServerContext`, the ambient
view of a running server that `IServerInternal` now derives from. They remain
reachable through `IServerInternal` unchanged, so no call site has to move.
`CurrentState` is read-only on the ambient interface; the server itself still
sets it.

## Migrating servers that relied on unserved history advertisement

Server startup now reconciles variables that advertise history with the
historian providers actually wired into the server. If a variable has
`Historizing=true` or `HistoryRead` / `HistoryWrite` access-level bits
from a NodeSet but no `IHistorianProvider` resolves for it, the server
clears the advertisement and masks the attribute read callbacks before
accepting clients. Variables with a provider keep their NodeSet-declared
history surface.

If a client or CTT setup expected `HistoryRead` solely because the
NodeSet declared it, wire a historian instead of relying on the static
flag: use `builder.UseHistorian()` and `.Historize(...)`, register a
provider through the server-wide historian registry, or override
`GetHistorianProvider(NodeState)` in the node manager. See
[Server address-space metadata](NodeManagers.md#server-address-space-metadata) and
[Historical Access](HistoricalAccess.md).

## Migrating custom ISessionManager implementations to ShutdownAsync

`ISessionManager.Shutdown()` is **gone**, replaced by
`ShutdownAsync(CancellationToken)`. `SessionManager` previously started its
session monitor loop with a discarded `Task.Factory.StartNew(...)`, so
`Shutdown()` only *signalled* the loop and returned: the server could
finish tearing down while the monitor was still closing expired sessions
and raising keep-alive events against half-disposed state. There is no
correct synchronous way to wait for that loop — blocking on it would be
sync-over-async — so the synchronous overload was removed rather than
kept as a trap. `ShutdownAsync` cancels the loop and awaits it before
disposing the sessions, matching `ISubscriptionManager.ShutdownAsync`.

**Callers** await instead of calling:

```csharp
// before
server.SessionManager.Shutdown();

// after
await server.SessionManager.ShutdownAsync(cancellationToken)
    .ConfigureAwait(false);
```

**Implementers** of `ISessionManager` (for example a manager registered
through `services.AddSessionManager<T>()`) replace `Shutdown` with
`ShutdownAsync`. If your implementation has no background work, return a
completed task:

```csharp
public ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
{
    CloseAllSessions();
    return default;
}
```

Deriving from `SessionManager` requires no change beyond renaming any
`Shutdown` override: `ShutdownAsync` is `virtual` and the base
implementation already awaits the monitor loop.

## Configuring distributed address-space storage

Direct `InMemoryNodeStateStore` writers require their backend to implement
`ISharedKeyValueStoreConsistency` and provide linearizable operations for
`election/addressspace-sequence`. A bare CRDT store is not a valid writer
backend. Compose it with the shared Raft coordinator using
`HybridSharedKeyValueStore`, or use the fluent consistency registration before
`UseDistributedAddressSpace`.

Use strong state storage for authoritative bootstrap and compacted snapshots.
CRDT payload storage retains merge-only hydration and delta replay without
absence-based cleanup or snapshot compaction. These are configuration
requirements of the distributed-state extension, not a 1.5 persisted-format
migration guarantee. See
[address-space consistency](HighAvailability.md#activepassive-address-space-consistency).

## Configuring redundancy peer status

A replica publishes observed ServiceLevel and ServerState for each peer.
Configure a protected peer-status
store and the physical `TransparentPeerServerIds` for a Transparent set.
An unavailable observation reports NoData and Unknown.

For managed client redundancy, set `ServerRedundancyOptions.ExpectedServerApplicationUri`
from trusted deployment configuration. Do not initialize it from discovery.
Use the shared application URI for Transparent sets. The client must be
able to authenticate that application URI on the UA SecureChannel;
HTTPS endpoints are not supported for managed redundancy.

For applications adding distributed storage in 2.0, see
[Configure the freshness authority](HighAvailability.md#configure-the-freshness-authority)
for the required backend and coordinated upgrade procedure.

## Migrating SamplingGroupManager create/modify overrides

The public virtual `SamplingGroupManager.CreateMonitoredItem` and
`ModifyMonitoredItem` entry points, and the protected virtual creation
factory, have been removed. They did not accept a separate server-revised
filter, so preserving their dispatch required request-local state merely to
carry that filter through existing overrides.

Use the node manager's `IMonitoredItemManager` pipeline for creation and
modification. For custom item construction, return
`MonitoredItemCreateDecision.Use(factory)` from `OnCreateMonitoredItem` or
`AsyncCustomNodeManager.OnCreatingMonitoredItemAsync`; the stack registers
and owns the returned item. See
[monitored-item creation and lifecycle](NodeManagers.md#monitored-item-creation-and-lifecycle).

Sampling-group creation/modification now receives the original request and
revised filter directly through internal, nonvirtual methods. The request is
not rewritten, and the unrelated monitoring/lifecycle hooks are unchanged.
This is an intentional API removal, not an obsolete forwarding shim.

## Migrating callers of the synchronous MonitoredNode2 notification wrappers

`MonitoredNode2.OnReportEvent` and `MonitoredNode2.OnMonitoredNodeChanged`
are `[Obsolete]`; use `OnReportEventAsync` and
`OnMonitoredNodeChangedAsync`. Nothing in the stack wires the synchronous
pair any more — notifiers are attached through
`NodeState.OnReportEventAsync` and `NodeState.OnStateChangedAsync` — and
both wrappers block the calling thread whenever the bounded notification
channel is full, or whenever the node has an asynchronous read handler.
Blocking there occupies a thread while waiting for a consumer that needs
a thread of its own, which starves the thread pool under load.

```csharp
// before
monitoredNode.OnReportEvent(context, node, e);

// after
await monitoredNode.OnReportEventAsync(context, node, e, cancellationToken)
    .ConfigureAwait(false);
```

The wrappers still work and are unchanged in behaviour, so this is a
warning to act on rather than a break.

## Migrating condition subclasses to asynchronous state setters

Condition and alarm state classes now provide asynchronous virtual counterparts
for their state setters. Existing synchronous methods remain available and
continue to dispatch through synchronous overrides. An asynchronous caller uses
the async virtual method instead; it does not call a subclass's synchronous
override. A subclass that customizes one of these setters must also override
its async counterpart when the application uses the async path.

| Synchronous override | Async counterpart |
| --- | --- |
| `ConditionState.SetEnableState` | `ConditionState.SetEnableStateAsync` |
| `ConditionState.SetSeverity` | `ConditionState.SetSeverityAsync` |
| `AcknowledgeableConditionState.SetAcknowledgedState` | `AcknowledgeableConditionState.SetAcknowledgedStateAsync` |
| `AcknowledgeableConditionState.SetConfirmedState` | `AcknowledgeableConditionState.SetConfirmedStateAsync` |
| `AlarmConditionState.SetActiveState` | `AlarmConditionState.SetActiveStateAsync` |
| `AlarmConditionState.SetShelvingState` | `AlarmConditionState.SetShelvingStateAsync` |
| `AlarmConditionState.SetSilenceState` | `AlarmConditionState.SetSilenceStateAsync` |
| `AlarmConditionState.SetLatchedState` | `AlarmConditionState.SetLatchedStateAsync` |
| `ExclusiveLimitAlarmState.SetActiveState` | `ExclusiveLimitAlarmState.SetActiveStateAsync` |
| `ExclusiveLimitAlarmState.SetLimitState` | `ExclusiveLimitAlarmState.SetLimitStateAsync` |

Async setters honor cancellation before changing state. Once a setter has
committed a mutation, it completes nested state updates and change-mask
notifications without observing caller cancellation, so cancellation cannot
leave a compound active-state update partly applied.

`ExclusiveLimitAlarmState` keeps its active and limit states consistent when
notifications or Retain evaluation are deferred. Subclasses customizing these
updates must override the overload that accepts `clearChangeMasks` and
`updateRetainState`; overloads with both options enabled retain dispatch through
the existing synchronous or asynchronous setter override.

When publishing a condition snapshot after releasing an application mutation
gate, initialize `InstanceStateSnapshot` while still holding that gate. Snapshot
initialization captures the condition's EventId, acknowledgement and confirmation
state and counters with its attributes; reporting registers that captured state
instead of reading a newer live EventId. Assign a new EventId for each evaluation
and do not change the snapshot's EventId or Handle after initialization. Snapshot
capture alone does not register an EventId for condition methods; registration
occurs when `ReportEvent` or `ReportEventAsync` is invoked, including a report
whose delivery is subsequently canceled.

<a id="ua0029"></a>

## Migrating callers of the SecurityPolicies lookup and cryptography statics

The static lookup and cryptography methods on `SecurityPolicies` have
**moved** to `ISecurityPolicyRegistry`. They read the set of registered
security policies, so they are members of the registry that owns that set
rather than free functions on a constants class.

Moved: `GetUri`, `GetDisplayName`, `GetDisplayNames`,
`IsValidSecurityPolicyUri`, `GetDefaultUris`, `GetDefaultEccUris`,
`GetDefaultDeprecatedUris`, `Encrypt` and `Decrypt`.

**The policy URI constants are unaffected.** `SecurityPolicies.None`,
`SecurityPolicies.Basic256Sha256` and the rest stay exactly where they are,
which is the overwhelming majority of references to this type.

Resolve an `ISecurityPolicyRegistry` where a container is in scope, so the
policies that application registered are the ones used:

```csharp
// before
string uri = SecurityPolicies.GetUri("Basic256Sha256");

// after - the application's own policy set
public sealed class MyService(ISecurityPolicyRegistry policies)
{
    public string? Uri => policies.GetUri("Basic256Sha256");
}
```

Where there is no container — configuration loading, for instance — use
the fallback, which carries the built-in policies:

```csharp
string? uri = SecurityPolicies.Default.GetUri("Basic256Sha256");
```

`Encrypt` and `Decrypt` additionally **lose their `ILogger` argument**. The
registry is created with an `ITelemetryContext` and reports through the
logger it made from it:

```csharp
// before
EncryptedData data = SecurityPolicies.Encrypt(certificate, uri, plainText, logger);

// after
EncryptedData data = policies.Encrypt(certificate, uri, plainText);
```

Registering a policy through the container no longer changes what other
code in the same process sees. `AddSecurityPolicy` applies the policy to
the registry that container owns, so two applications hosted together keep
separate policy sets. Use `AddSecurityPolicyRegistry()` to resolve a
registry without contributing a policy of your own.

The `OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer` package restores
the removed members as `[Obsolete]` extension members that forward to
`SecurityPolicies.Default`, so a 1.05.378 application compiles with
a warning rather than an error. The `ILogger` argument on the `Encrypt` and
`Decrypt` shims is accepted and **ignored**.

<a id="ua0030"></a>

## Migrating code that drove the server subscription publish pipeline

The server publish pipeline is internal. Analyzer `UA0030` identifies removed
`Opc.Ua.Server.ISubscription` members: remove no-op calls and use the service
operations for publishing, acknowledgements, transfers, and session teardown.
Custom server subscriptions must derive from `Subscription`.

See the [server subscription migration](migrate/2.0.x/sessions-subscriptions.md#opcuaserverisubscription-the-publish-pipeline-is-server-internal)
for the complete removed-member list, replacement service paths, and custom
implementation requirements. `SessionPublishQueue` is internal too; applications
must not drive it directly.

The [no-obsolete-shim rule](#why-there-is-no-obsolete-shim) applies because
restoring members to a public interface would break downstream implementers.

## Migrating channel subclasses that guarded state with DataLock

`UaSCBinaryChannel.DataLock` has been **removed**. The channel no longer
serialises any of its own state on it, so taking it excluded nothing.

A monitor cannot be held across an `await`, and the secure channel open
path has to be able to await once a private key may be served over a
network — see [Crypto provider](CryptoProvider.md). The channel now uses
an internal gate that can be entered from a synchronous or an
asynchronous path. Unlike a monitor the gate is **not re-entrant**: every
channel path that used to take the lock while already holding it now
calls a lock-free `Core` variant instead.

That has one consequence for subclasses. The channel calls
`HandleSocketError`, `NotifyMonitors` and `CompleteReverseHello` from
paths that may already hold the gate, so an override of any of them must
not call back into a channel method that takes it — `ForceChannelFault`
and `SendResponse` in particular. Such an override would have silently
nested before and will now block.

For the same reason `SaveIntermediateChunk`, `GetSavedChunks` and
`DoMessageLimitsExceeded` take an additional `gateHeld` argument. It says
whether the calling frame already holds the gate, so that an override
which tears the channel down can pick the locking or the lock-free path:

```csharp
// before
protected override void DoMessageLimitsExceeded()
{
    base.DoMessageLimitsExceeded();
    Shutdown(new ServiceResult(StatusCodes.BadResponseTooLarge));
}

// after
protected override void DoMessageLimitsExceeded(bool gateHeld)
{
    base.DoMessageLimitsExceeded(gateHeld);

    if (gateHeld)
    {
        ShutdownCore(new ServiceResult(StatusCodes.BadResponseTooLarge));
        return;
    }

    Shutdown(new ServiceResult(StatusCodes.BadResponseTooLarge));
}
```

There is no drop-in replacement to offer across an assembly boundary,
because the gate has to be entered asynchronously on the open path and
its correctness depends on rules that only hold inside the channel
implementation. A subclass outside this stack that guarded **its own**
state with `DataLock` should introduce its own synchronisation:

```csharp
// before
lock (DataLock)
{
    m_myState = value;
}

// after
private readonly System.Threading.Lock m_myLock = new();

using (m_myLock.EnterScope())
{
    m_myState = value;
}
```

A subclass that took `DataLock` in order to be mutually exclusive with
the **channel's** state transitions was already relying on an
implementation detail, and can no longer do so.

## Transport resource limits

Applications migrating from 1.5.x have a server-wide budget for retained
intermediate-message buffers. With the reference server's 4 MiB maximum message
size, the default budget is **64 MiB**. Under SharedOnly, channels without an
activated Session may retain chunks only while total usage remains within the
lower **32 MiB**. Balanced instead divides the same total between shared memory
and memory reserved for specific kinds of work. With a 65,536-byte buffer limit,
16.25 MiB is reserved for verified startup traffic and 16.25 MiB for continuity
or reconnect traffic, leaving 31.5 MiB shared. Other traffic cannot borrow these
reserves. Channels already carrying an activated Session can use the continuity
reserve for incomplete messages. A chunk that does not fit discards its partial
message and closes the channel with `BadTcpNotEnoughResources`. Final chunks,
single-chunk requests, response buffers, and client buffers are not charged to
this reassembly budget. Once a complete request has been decoded, separate
limits control how many requests may wait, execute, or remain parked, and how
much request data they may retain. A request refused at that stage receives
`BadServerTooBusy`, even if it fitted in a single transport chunk.

`MaxQueuedRequestCount` keeps its 1.5.x meaning: established Sessions can have
that many decoded requests waiting. Balanced and TrustedReservations add their
reserved queue entries on top of it. Earlier 2.0 previews carved them out of it,
so a client that kept exactly `MaxQueuedRequestCount` requests outstanding could
receive `BadServerTooBusy`. A server that relied on the smaller queue should
lower `MaxQueuedRequestCount` or set `ResourceIsolationStageOptions.Capacity` for
the RequestQueue stage. See [request and caller limits](ResourceIsolation.md#configuring-request-and-caller-limits).

For workloads with many simultaneous large requests, set
`WithChunkReassemblyBudget(maxBytes)` on the Dependency Injection (DI) server builder or assign
`ServerBase.ChunkReassemblyBudget` before startup. A host opening listeners
directly can share a budget through `TransportListenerSettings.ChunkReassemblyBudget`.
See [incomplete messages](RateLimiting.md#incomplete-messages) for sizing and
sessionless configuration. General buffer-manager limits remain opt-in.

Server-channel `ChannelLifetime` also bounds an unfinished message from its
first retained chunk, even if more chunks keep arriving. Size this lifetime
for legitimate large transfers without relying on continuation chunks to
extend it indefinitely. A zero or negative value uses the 30-second default
for message assembly. It does not disable assembly cleanup. See
[incomplete-message limits](Transports.md#incomplete-message-resource-limits).

## Identity token secret size limits

Servers now reject an encrypted `UserName` password longer than **1 024 bytes**
and `IssuedIdentityToken` token data longer than **16 384 bytes** with
`Bad_IdentityTokenInvalid`, before any authenticator runs. In 1.5.x the server
decrypted a legacy RSA token secret of any length one RSA block at a time, so a
1 MB secret cost about 2 s of CPU per `ActivateSession`. The limits apply to
the legacy RSA format, `RSAEncryptedSecret` and the ECC `EncryptedSecret`.

The limits are fixed and cannot be configured. A deployment affected by them:

- moves bearer tokens longer than 1 024 bytes from the password field to an
  `IssuedIdentityToken`;
- keeps issued tokens under 16 KiB by trimming the claims the identity provider
  adds, or by switching it to reference tokens;
- that calls `SecurityPolicies.Decrypt` or `DecryptAsync` for its own data
  larger than 16 KiB plus a 128-byte nonce, decrypts with `RsaUtils` or its own
  RSA code instead.

See [encrypted token secret size limits](IdentityProviders.md#encrypted-token-secret-size-limits).

## Migrating channel subclasses that override HandleIncomingMessage

`UaSCBinaryChannel.HandleIncomingMessage` and `OnChunkReceived` have been
**removed**, as has the `protected WriteAsymmetricMessage` overload that
returned the signature through an `out` parameter. The receive loop calls
`HandleIncomingMessageAsync` and `OnChunkReceivedAsync`, so that the
secure channel open path can await a private key served over a network —
see [Crypto provider](CryptoProvider.md).

A synchronous override cannot be kept working underneath the
asynchronous path without defeating the point of it, so **an existing
override must be moved**. The signature gains a `CancellationToken` and
returns `ValueTask<bool>`:

```csharp
// before
protected override bool HandleIncomingMessage(
    uint messageType, ArraySegment<byte> messageChunk)
{
    ...
}

// after
protected override async ValueTask<bool> HandleIncomingMessageAsync(
    uint messageType, ArraySegment<byte> messageChunk, CancellationToken ct)
{
    ...
}
```

An override that has nothing to await can return a completed value
without going asynchronous at all:

```csharp
protected override ValueTask<bool> HandleIncomingMessageAsync(
    uint messageType, ArraySegment<byte> messageChunk, CancellationToken ct)
{
    return new ValueTask<bool>(HandleSynchronously(messageType, messageChunk));
}
```

The buffer-ownership contract is unchanged: return `true` when the
implementor takes ownership of the chunk, and it will not be returned to
the buffer manager for you.

`ReadAsymmetricMessageAsync` and `WriteAsymmetricMessageAsync` return
`AsymmetricMessage` and `AsymmetricWriteResult` rather than using `out`
parameters, which an asynchronous method cannot have. Use
`WriteAsymmetricMessageAsync` in place of the removed synchronous
overload.

## Migrating custom IUserDatabase implementations

`IUserDatabase` gained four members. A store now persists user metadata
alongside credentials, so disabled and `MustChangePassword` decisions survive a
restart and an administrative password reset is a single transaction rather than
a delete followed by a create:

```csharp
IReadOnlyList<UserManagementDataType> GetUsers();

bool CreateUser(
    string userName,
    ReadOnlySpan<byte> password,
    ArrayOf<Role> roles,
    UserConfigurationMask userConfiguration,
    string description);

bool ResetPassword(
    string userName,
    ReadOnlySpan<byte> newPassword,
    UserConfigurationMask userConfiguration,
    string description);

bool UpdateUserMetadata(
    string userName,
    UserConfigurationMask userConfiguration,
    string description);
```

The five 1.5.378 members are unchanged. Implement the new ones on your store, or
derive from `LinqUserDatabase` / `JsonUserDatabase`, which provide in-memory and
atomic file-backed transactions respectively.

Each mutation must commit as one transaction, and a rejected or failed write must
leave both the live and the persisted record unchanged. `ChangePassword` must
clear `UserConfigurationMask.MustChangePassword` in the same transaction as the
password it commits. `ResetPassword` must preserve the user's identity and roles
and must not delete and recreate the user.

There is no optional-capability fallback: `UserManagement` requires these members
and no longer keeps metadata only in memory, so a store that cannot persist
metadata should reject the write by returning `false` rather than silently
accepting it.

## Reading certificates from SecureChannelContext

`SecureChannelContext.ClientChannelCertificate`, `ServerChannelCertificate` and
`ChannelThumbprint` are `ByteString` instead of `byte[]`. The transport now shares
one buffer of a channel's certificates with every request on that channel instead
of copying the DER encoding per request, and a `ByteString` is a read-only view of
it, so a request handler or an `IResourceIsolationClassifier` cannot alter the
evidence later requests are checked against.

The constructor still takes `byte[]` and wraps it without copying. A missing
value is `IsNull`; an empty array stays empty, not null.

| Before | After |
|---|---|
| `context.ClientChannelCertificate == null` | `context.ClientChannelCertificate.IsNull` |
| `context.ClientChannelCertificate?.Length > 0` | `context.ClientChannelCertificate.Length > 0` |
| `context.ClientChannelCertificate.AsSpan()` | `context.ClientChannelCertificate.Span` |
| `Certificate.FromRawData(context.ClientChannelCertificate)` | `Certificate.FromRawData(context.ClientChannelCertificate.Memory)` |
| `context.ClientChannelCertificate.ToByteString()` | `context.ClientChannelCertificate` |
| passing the array to an API that takes `byte[]?` | `value.IsNull ? null : value.ToArray()` |

Keep a missing certificate null when converting: the session signature helpers
hash an empty array but skip a null one, so substituting `ToArray()` for a null
value changes the signature data.

## ContentFilter NULL semantics follow OPC 10000-4 1.05.07

`FilterEvaluator` applies the NULL rules of
[OPC 10000-4 §7.7.3](https://reference.opcfoundation.org/Core/Part4/v105/docs/7.7.3)
to event where-clauses and every other `ContentFilter`:

- An element with a null operand evaluates to NULL (except `IsNull`), and a
  filter that ends as NULL is FALSE. `Equals(field, 0)` no longer matches an
  event without that field, and `Not(Equals(field, 5))` no longer matches it
  either.
- `IsNull` is TRUE for the null value of a nullable built-in type (a null
  String, ByteString, NodeId, the all-zero Guid, `DateTime.MinValue`, …) and for
  a null or empty array, which
  [OPC 10000-6 §5.1.11](https://reference.opcfoundation.org/Core/Part6/v105/docs/5.1.11)
  treats as the same. A zero, `false` or a Good StatusCode is a value.
- Operands that cannot be converted to a common type make `Between` FALSE
  instead of NULL.

Clients whose where-clauses relied on the old matching of missing fields should
test them explicitly with `IsNull`, for example `Or(IsNull(field), Equals(field, 0))`.

## Write service Value semantics follow OPC 10000-3 and OPC 10000-4

A Value written through the Write service is now checked the same way on every path of
`BaseVariableState` ([OPC 10000-4 §5.11.4](https://reference.opcfoundation.org/Core/Part4/v105/docs/5.11.4)):

- **StatusWrite / TimestampWrite.** Without the `StatusWrite` bit of the AccessLevel only the
  StatusCode Good may be written, and without the `TimestampWrite` bit only a null
  SourceTimestamp ([OPC 10000-3 §8.57](https://reference.opcfoundation.org/Core/Part3/v105/docs/8.57)).
  Other combinations return `Bad_WriteNotSupported`. The bits must also be present in the
  effective UserAccessLevel of the caller (including `OnReadUserAccessLevel`); otherwise the
  write returns `Bad_UserAccessDenied`. "Good" is compared by the code bits only, so Good
  with info bits (for example SemanticsChanged or LimitBits) needs no StatusWrite, while a
  Good SubCode such as `Good_Clamped` does. Server code that assigns `Value`,
  `StatusCode` or `Timestamp` directly is not affected. Set
  `AccessLevels.StatusWrite | AccessLevels.TimestampWrite` on both the AccessLevel and the
  UserAccessLevel of Variables whose clients legitimately write status codes or source
  timestamps.
- **Type check before `OnWriteValue`.** The DataType and ValueRank are verified before the
  synchronous `OnWriteValue` handler (fluent `OnWrite`) runs, so a handler no longer
  receives a value of the wrong type; the write returns `Bad_TypeMismatch`.
- **IndexRange with `OnWriteValue`.** After the handler accepts an IndexRange write, the slice
  is merged into the cached value instead of replacing it.
- **Enumerations.** Writing an Int32 that is not a defined value of an Enumeration DataType
  registered with the encodeable factory returns `Bad_OutOfRange` (also for every element of
  an array or matrix).
- **OptionSet.** A written OptionSet structure must have Value and ValidBits of the same size
  as the stored value and may only select valid bits, otherwise `Bad_OutOfRange`. The valid
  bits are the ValidBits of the stored value (an all-zero mask means no bit is valid), or the
  bits of the OptionSet DataType definition when the stored value has no ValidBits. The selected
  bits are merged into the stored value
  ([OPC 10000-3 §8.40](https://reference.opcfoundation.org/Core/Part3/v105/docs/8.40)).
  The same applies to each element of an OptionSet array or matrix, including elements
  written through an IndexRange.

Server code that changes a Property with semantic meaning (for example `EURange` or
`EngineeringUnits`) directly calls `ReportPropertyValueChanged(context, property, previousValue)`
or `ReportSemanticChange(context, property)` on its `AsyncCustomNodeManager` or
`CustomNodeManager2`, so that a SemanticChangeEvent is raised and the next value notification
carries the SemanticsChanged bit ([OPC 10000-3 §5.6.2](https://reference.opcfoundation.org/Core/Part3/v105/docs/5.6.2)).

The PubSub subscriber that writes TargetVariables of an external server retries a write that
fails with `Bad_WriteNotSupported` without the received timestamps and remembers the target
([OPC 10000-14 §6.2.11.1](https://reference.opcfoundation.org/Core/Part14/v105/docs/6.2.11.1)).

## Address space permissions, Call, NodeManagement and locales follow OPC 10000-3

- **Role permissions on type nodes.** ObjectTypes, VariableTypes and their children stay
  browsable and readable for every user, but all other permission bits are now checked on
  them ([OPC 10000-3 §8.55](https://reference.opcfoundation.org/Core/Part3/v105/docs/8.55)).
  In particular `ReceiveEvents` is verified on the EventType: the standard NodeSet grants it on
  `AuditEventType` and its subtypes only to `SecurityAdmin`, so Anonymous and
  AuthenticatedUser sessions no longer receive audit events. Give the users that monitor
  audit events the SecurityAdmin role (or change the RolePermissions of the audit event types).
  `MasterNodeManager.ValidateAccessRestrictions` has an overload that takes the requested
  permission; the existing two-argument overload behaves as a Browse/Read request.
- **Call.** The `Call` permission is required on the Object passed as `objectId` as well as on
  the Method, and the Object's AccessRestrictions apply. When the `methodId` is the Method
  declaration of the ObjectType, the Method of the Object with the same BrowseName is
  permission-checked and invoked ([OPC 10000-4 §5.12.2.2](https://reference.opcfoundation.org/Core/Part4/v105/docs/5.12.2.2));
  bind method handlers on the instance Methods. Trailing input arguments described by
  `HasOptionalInputArgumentDescription` may be omitted by the client and reach the handler as
  `Variant.Null`; override `MethodState.GetOptionalInputArgumentCount` to customize this.
- **NodeManagement.** AddNodes rejects abstract TypeDefinitions (including `BaseVariableType`,
  `BaseEventType` and Interfaces) with `Bad_TypeDefinitionInvalid` and creates the Mandatory
  InstanceDeclarations of the type below the new node. AddReferences, DeleteReferences and
  DeleteNodes bump the `NodeVersion` and raise `GeneralModelChangeEvent`s.
- **Locales.** Read (DisplayName, Description, InverseName, LocalizedText values), Browse and
  data change notifications return the translation that best matches the session's LocaleIds,
  or all translations for `mul`
  ([OPC 10000-4 §5.4](https://reference.opcfoundation.org/Core/Part4/v105/docs/5.4)). The
  selection uses `ResourceManager.TranslateValue`, which calls the overridable
  `ResourceManager.Translate`. Locale ids are matched case-insensitively.
- **NodeSet import.** `UANodeSet.Import` completes the `StructureDefinition` of structure
  subtypes with the fields of their base types (base fields first,
  [OPC 10000-3 §8.48](https://reference.opcfoundation.org/Core/Part3/v105/docs/8.48)), creates a
  definition for structures without fields, and sets the `DefaultEncodingId` of concrete
  structures. `StructureDefinition.FirstExplicitFieldIndex` marks the first field of the
  subtype; NodeSet export writes only those fields.

## Hosted servers restrict anonymous sessions to read-only access

A server hosted with `AddOpcUa().AddServer(...)` now applies a server-wide default to the nodes
that have no `RolePermissions` in a namespace (other than namespace 0) without
`DefaultRolePermissions`: the `Anonymous` role may browse, read and receive events, the
`AuthenticatedUser` role and the other well-known user roles keep every permission. Before,
such nodes were open to every session, so an anonymous client could write values and call
methods of any node manager that did not set permissions itself. Writes, method calls, history
updates and node management by anonymous sessions now return `Bad_UserAccessDenied`.

- To keep anonymous write and call access on selected nodes, set `RolePermissions` on them or
  `DefaultRolePermissions` on the namespace metadata; both override the server default.
- To restore the previous behavior, for example in a demo, set
  `OpcUaServerOptions.AnonymousAccess = AnonymousAccess.Unrestricted`
  (`OpcUa:Server:AnonymousAccess`).
- A `StandardServer` that is started without the hosting extensions is unchanged. Opt in with
  `StandardServer.NamespaceDefaultRolePermissions = ServerDefaultRolePermissions.AnonymousReadOnly`.
- Server components that act without a user identity through the node managers' permission
  checks are treated like a session without roles; run them with an identity that holds a role.

The options bound from configuration (`AddServer(IConfiguration)`) are also stricter: a value
that cannot be parsed, such as `"0"` for a boolean or an unknown `TokenType` in
`UserTokenPolicies`, now fails the startup with an `ArgumentException`. Earlier versions ignored
the value and kept the default, which turned an unknown token type into an `Anonymous` policy.
A `UserTokenPolicies` entry may be written as the token type itself (`["UserName"]`).

## Migrating from the classic subscription fast callbacks and DefaultSubscription

The following classic client members are `[Obsolete]` and produce `CS0618`:

| Obsolete member | Replacement |
| --- | --- |
| `Subscription.FastDataChangeCallback` and `FastDataChangeNotificationEventHandler` | `ISubscriptionNotificationHandler.OnDataChangeNotificationAsync` |
| `Subscription.FastEventCallback` and `FastEventNotificationEventHandler` | `ISubscriptionNotificationHandler.OnEventDataNotificationAsync` |
| `Subscription.FastKeepAliveCallback` and `FastKeepAliveNotificationEventHandler` | `ISubscriptionNotificationHandler.OnKeepAliveNotificationAsync` |
| `ISession.DefaultSubscription` (and `Session`, `ManagedSession`) | `ISubscriptionManager.Add` with `SubscriptionOptions` |

The members keep working; existing classic code builds with a warning. New
code should use the managed (V2) subscription model: implement
`ISubscriptionNotificationHandler` and add the subscription through the
session's `ISubscriptionManager`. The options that `DefaultSubscription`
used as a template are passed explicitly in `SubscriptionOptions`.

```csharp
// was
var subscription = new Subscription(session.DefaultSubscription)
{
    PublishingInterval = 1000,
    FastDataChangeCallback = OnDataChange
};
session.AddSubscription(subscription);
await subscription.CreateAsync(ct).ConfigureAwait(false);

// now
ISubscription subscription = managedSession.AddSubscription(
    handler, // ISubscriptionNotificationHandler
    new SubscriptionOptions
    {
        PublishingInterval = TimeSpan.FromSeconds(1),
        PublishingEnabled = true
    });
```

Monitored items are added with `subscription.MonitoredItems.TryAdd(...)`. See
[Subscriptions: Classic → V2 surface mapping](Subscriptions.md#classic--v2-surface-mapping)
for the complete mapping.

## Migrating from the PublishSequenceNumbersToAcknowledge event

`ISession.PublishSequenceNumbersToAcknowledge` (and its implementations on `Session`
and `ManagedSession`) is `[Obsolete]`. Acknowledgements are now
controlled by injectable, asynchronous providers instead of an event that edits mutable
lists. The event still works with its previous behaviour as long as no provider is
configured.

| Was | Now |
| --- | --- |
| Defer acknowledgements in the event until downstream delivery, keyed by subscription id and sequence number | `AcknowledgementMode.AfterConfirmation` (`ManagedSessionBuilder.AcknowledgeAfterConfirmation()`) and `session.Confirm(handle)` with the `AcknowledgementHandle` carried by `DataValueChange.Acknowledgement` / `EventNotification.Acknowledgement` (classic: `Subscription.TryGetAcknowledgementHandle`) |
| Any other policy in the event | An `ISubscriptionAcknowledgementProvider` (`ManagedSessionOptions.AcknowledgementProvider`, `WithAcknowledgementProvider`, or `AddAcknowledgementProvider<T>()`) |
| Bookkeeping cleaned up from several events | An `ISubscriptionAcknowledgementObserver`, told exactly once how every acknowledgement ended |

Differences to be aware of:

- A provider is called concurrently and without SDK locks, so it must be thread-safe. If it
  throws, the batch is deferred (fail-closed); the event sent everything (fail-open).
- Handles stay unambiguous when the server reuses a subscription id; keys made of the
  subscription id and sequence number do not.
- With a provider configured, the event is not raised.

```csharp
// was
session.PublishSequenceNumbersToAcknowledge += (_, e) =>
{
    foreach (SubscriptionAcknowledgement ack in e.AcknowledgementsToSend.ToList())
    {
        if (!delivered.Contains((ack.SubscriptionId, ack.SequenceNumber)))
        {
            e.AcknowledgementsToSend.Remove(ack);
            e.DeferredAcknowledgementsToSend.Add(ack);
        }
    }
};

// now
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .AcknowledgeAfterConfirmation()
    .ConnectAsync(ct).ConfigureAwait(false);
// Implement ISubscriptionNotificationMessageHandler and register it using
// managedSession.AddMessageSubscription(handler, options). After every payload of
// SubscriptionNotificationMessage was delivered downstream:
session.Confirm(message.Acknowledgement);
```

Whole-message handlers receive one envelope containing all payloads in wire order.
They replace data/event callbacks for the opted-in subscription; existing callbacks
and all deprecations above remain unchanged. For the classic engine, set
`Subscription.NotificationMessageHandler`. Do not confirm a shared handle from an
individual data/event callback unless the application knows the entire message completed.

See [Subscriptions: Acknowledgement providers](Subscriptions.md#acknowledgement-providers).

## Event subscription overloads

The server now passes the owner of an all-events subscription change as a
parameter instead of through execution-context flow. Two members without that
parameter are obsolete and will be removed with the next breaking release:

| Obsolete | Replacement |
| --- | --- |
| `IAsyncNodeManager.SubscribeToAllEventsAsync(context, subscriptionId, monitoredItem, unsubscribe, ct)` | `IAllEventsSubscriptionAsyncNodeManager.SubscribeToAllEventsAsync(context, subscriptionId, monitoredItem, unsubscribe, binding, ct)` |
| `AsyncCustomNodeManager.SubscribeToAllEventsAsync(context, subscriptionId, monitoredItem, unsubscribe, ct)` | the overload with `AllEventsBinding? binding` |
| protected `AsyncCustomNodeManager.SubscribeToEventsAsync(context, source, monitoredItem, unsubscribe, ct)` | the overload with `AllEventsRootChange? rootChange` |

`IAllEventsSubscriptionAsyncNodeManager` is an optional interface. The server
checks every node manager for it and calls it instead of
`IAsyncNodeManager.SubscribeToAllEventsAsync`. `AsyncCustomNodeManager` and
the sync/async adapters implement it. A facade that forwards all-events calls to
another node manager implements it too and passes the `AllEventsBinding`
unchanged:

```csharp
public ValueTask<ServiceResult> SubscribeToAllEventsAsync(
    OperationContext context, uint subscriptionId, IEventMonitoredItem monitoredItem,
    bool unsubscribe, AllEventsBinding? binding, CancellationToken ct = default)
{
    return m_inner.SubscribeToAllEventsAsync(
        context, subscriptionId, monitoredItem, unsubscribe, binding, ct);
}
```

An `AsyncCustomNodeManager` subclass overrides the new overloads and passes
`binding` or `rootChange` to the base implementation. An override of only an
obsolete overload is still called from both entry points, but without the
binding or root change. Every change of one monitored item then counts as one
owner. When two node manager generations share a physical event subscription,
for example a facade and the manager it forwards to, releasing one can remove
the links the other still needs. A facade that forwards only the obsolete
member has the same limitation.


## Master node manager callback and lookup overloads

Three callbacks that a derived master node manager or a node manager can
override now receive their state explicitly instead of through execution-context
flow.

**Session-closing callbacks.** `MasterNodeManager.SessionClosingAsync` passes
each node manager an `OperationContext` that carries the closing admission for
the duration of the callback. A callback that changes the address space or the
lifecycle under that admission passes this context to the context-taking APIs,
or copies it with `OperationContext.InheritNodeManagerAdmission`:

```csharp
public override async ValueTask SessionClosingAsync(
    OperationContext context, NodeId sessionId, bool deleteSubscriptions, CancellationToken ct)
{
    // previously: lifecycle.PrepareAsync(changes, ct) found the admission through flow
    await using IPreparedChanges prepared =
        await lifecycle.PrepareFromCallbackAsync(changes, context, ct);
    await prepared.CommitAsync(cancellationToken: ct);

    addNodesContext.InheritNodeManagerAdmission(context);
    await Server.NodeManager.AddNodesAsync(addNodesContext, items, ct);
}
```

A context-free call made from the callback no longer borrows the closing
admission. It waits for that admission like any other caller, so awaiting it
inside the callback blocks until its cancellation token fires; started without
awaiting, it runs after the close. Context-free reference changes made from
released `IAsyncNodeManager` reference callbacks (`AddReferencesAsync`,
`DeleteReferenceAsync`) likewise no longer borrow the caller's admission: a
removal is deferred to the background reference drain, and an addition waits.

**Handle lookup override.** Override
`MasterNodeManager.GetManagerHandleAsync(OperationContext?, NodeId, CancellationToken)`.
Service dispatch passes the operation's context, so a call to the base
implementation resolves through the routing image the operation pinned and the
readiness it carries; a null context resolves on live routing. Overriding the
context-free `GetManagerHandleAsync(NodeId, CancellationToken)` is obsolete. Such
an override is still called by service dispatch, but its base call resolves on
live routing without the request's readiness, so a node manager whose
initialization is still pending is not found. Dispatch still confines a managed
owner to the pinned image. Callers keep using
`IMasterNodeManager.GetManagerHandleAsync(NodeId, CancellationToken)`, which
reaches either override; code holding a `MasterNodeManager` reference calls the
interface or the context overload.

**Namespace getters.** `IAsyncNodeManager.NamespaceUris` is read synchronously
while a lifecycle publication prepares its routes. A getter that registers or
unregisters a serving namespace alias on the preparing thread is still rejected
with `InvalidOperationException`; a getter that blocks on such a change made on
another thread deadlocks the publication. Register aliases while the node
manager is created, or after the publication has released its reservation. Do
not await a conflicting alias registration from a durable-decision callback
either: `ChangeNamespaceRegistrationAsync` waits until that publication is
released, so the callback deadlocks.

## XML codec options

`XmlDecoder` and `XmlEncoder` take their settings as immutable
`XmlDecoderOptions` / `XmlEncoderOptions` records passed to the constructor,
the same way `JsonDecoder` takes `JsonDecoderOptions`. The options a codec was
built with are exposed through its `Options` property and cannot change while
it encodes or decodes. Every constructor has an overload with a trailing
options argument; the existing overloads use `XmlDecoderOptions.Default` /
`XmlEncoderOptions.Default`.

`XmlDecoder.TreatWhitespaceOnlyStringsAsEmpty` is obsolete. Pass the option to
the constructor instead:

```csharp
// previously:
// using var decoder = new XmlDecoder(element, context)
// {
//     TreatWhitespaceOnlyStringsAsEmpty = true
// };
using var decoder = new XmlDecoder(
    element,
    context,
    new XmlDecoderOptions { TreatWhitespaceOnlyStringsAsEmpty = true });
```

The obsolete setter still works while the reader is where it was when the
decoder was constructed, including a reader the caller positioned beforehand and
the root that the `XmlDecoder(Type, XmlReader, ...)` constructor reads. Once the
decoder has read past that point it throws `InvalidOperationException`, because
changing the option mid-document would decode one part of the document with
different rules than the other.

## NodeManager lifecycle public surface in 2.1

2.1 shrinks the public NodeManager lifecycle API (`Opc.Ua.Server`,
`NodeManager/Lifecycle/`) from 53 public types to 17. The types listed
below are now `internal`. They remain available to the server's friend
assemblies (for example WoT Connectivity and the server test suites)
through `InternalsVisibleTo`. Application code moves to the replacement in
the right-hand column. No `[Obsolete]` shim is provided because 2.1 is a
breaking release.

### Registration handles

`NodeManagerSlot` is now the only public handle for a lifecycle-managed
NodeManager. Use `slot.TryGetCurrent(out NodeManagerSlotSnapshot current)`
to read its live generation and manager. `TryGetCurrent` reads live state: a
later commit can replace or remove the slot at any time, including before the
`CommitAsync` that published it returns. There is no public replacement for an
exact publication-time snapshot of a generation.

| Removed from the public API | Use instead |
| --- | --- |
| `NodeManagerRegistration`, `INodeManagerLifecycle.Registrations` | `INodeManagerLifecycle.Slots` and `NodeManagerSlot.TryGetCurrent`. `registration.Id` becomes `slot.Id`; `registration.NodeManager`, `registration.Generation` and `registration.NamespaceUris` become `current.NodeManager`, `current.Generation` and `current.NodeManager.NamespaceUris`. |
| `NodeManagerRegistrationSnapshot`, `LifecycleResult.Registrations` | `LifecycleResult.ChangedSlots` (new). It lists the targeted slot of every change in change order, removals included, whereas `Registrations` listed only additions and replacements. For a single addition, `result.Registrations[0].Slot` becomes `result.ChangedSlots[0]`; for `[Remove(old), Add(factory)]` the addition is `result.ChangedSlots[1]`. Use `TryGetCurrent` on the slot for its live generation. |
| `IPreparedChanges.Registrations` | No public replacement. Unpublished candidates cannot be inspected before `CommitAsync`; inspect the committed result instead. |
| `NodeManagerGenerationSnapshot`, `LifecycleResult.PublishedSlots` | `LifecycleResult.Slots`, then `TryGetCurrent` for live inspection. A concurrent commit may already have moved a slot on, so the generation read is not guaranteed to be the one this commit published. |
| `NodeManagerRetirementStatus`, `LifecycleResult.RetirementStatus` | `LifecycleResult.Retired.Status` (`RanToCompletion`, `Faulted`, `Canceled` or still running). |
| `IRegistrationBoundNodeManagerFactory` | No replacement. Capture the predecessor's state when you prepare the reload of its slot. |

### Lifecycle provider and callbacks

| Removed from the public API | Use instead |
| --- | --- |
| `NodeManagerLifecycle` (the class) | `INodeManagerLifecycle`, from `StandardServer.NodeManagerLifecycle` or dependency injection. The class constructors were already internal. |
| `INodeManagerCallbackLifecycle` | `INodeManagerLifecycle.CaptureChanges` and `PrepareAsync`. Service, Method, event-source, session and hosted-service callbacks already use these context-free members. Readiness initializers use `NodeManagerReadinessContext.PublishAsync`. |
| `NodeManagerDecisionContext`, `IPreparedChanges.CommitWithDecisionAsync`, `CommitInMemoryAsync`, `DisposeAsync(NodeManagerDecisionContext)`, `OperationContext.PublicationDecision`, the four `MasterNodeManagerNamespaceRegistrationExtensions` overloads that take a `NodeManagerDecisionContext` | `IPreparedChanges.CommitAsync(decideAsync, ...)`. A durable decision delegate persists the decision only; it must not call back into the host or lifecycle that is publishing. |

### Read images

`INodeManagerReadImage` stays public because the public WoT Connectivity
extension interfaces (`IWotRegistryReadImageProjection`,
`IWotCanonicalViewReadImage` and the prepared publication interfaces) name it.
Binding and selecting images is internal: `INodeManagerReadImageSource`,
`NodeManagerReadImageExtensions`, `ILifecycleWriter.PrepareReadImagesAsync` and
`IPreparedChanges.SetMetadata`. WoT Connectivity, their only consumer, reaches
them through `InternalsVisibleTo`. Read the application state of a custom
NodeManager from the NodeManager itself. `MasterNodeManager` now implements
`INodeManagerReadImageSource` explicitly.

### GDS and WoT Connectivity signatures

| Changed member | Use instead |
| --- | --- |
| `ProvisionableDeviceNodeManagerFactory.QueueReplacement(INodeManagerLifecycle, NodeManagerRegistration, CancellationToken)` | The overload that takes the `NodeManagerSlotSnapshot` captured with `NodeManagerSlot.TryGetCurrent`. It returns `BadInvalidState` when the slot has published another generation since. |
| `WotProjectionViewBuilder.CreateCanonicalNodeManagerFactory(WotCanonicalViewState, NodeManagerRegistration?)` | `CreateCanonicalNodeManagerFactory(WotCanonicalViewState)` for an addition. Replacing an exact View registration is internal to the WoT View projection host. |
| `IWotPreparedViewPublication.BindPreparedRegistrations` | Implement `IWotPreparedViewSlotBinding.BindPreparedSlots` on a custom prepared View publication. Each `NodeManagerSlotSnapshot` carries the slot, the generation the candidate publishes as, and the prepared NodeManager, which is what the registration supplied. |

### Node override capabilities

`INodeManagerNodeOverrides` and `INodeManagerOverrideBrowseCapability` are
internal. Only the GDS server, a friend assembly, declared overrides.

### Cleanup recovery

NodeManager cleanup recovery is an internal host service. The server still
retains NodeManager cleanup that failed, but applications no longer plug
into it. The following types are internal:

`INodeManagerCleanupParticipant`, `INodeManagerCleanupRecovery`,
`INodeManagerCleanupAuthorization`, `INodeManagerCleanupVerifier`,
`INodeManagerCleanupAudit`, `NodeManagerCleanupRecovery`,
`NodeManagerCleanupResource`, `NodeManagerCleanupVerification`,
`NodeManagerCleanupVerificationContext`, `NodeManagerCleanupFailure`,
`NodeManagerCleanupAccess`, `NodeManagerCleanupConfirmation`,
`NodeManagerCleanupOperation`, `NodeManagerCleanupFailureHandle`,
`RetainedNodeManagerCleanupFailure`, `NodeManagerCleanupDiscoveryIssueKind`,
`NodeManagerCleanupDiscoveryIssue`, `NodeManagerCleanupDiscoveryResult`,
`NodeManagerCleanupAuthorization`, `NodeManagerCleanupAuditOutcome`,
`NodeManagerCleanupAuditRecord`, `NodeManagerCleanupPostConfirmationException`,
`NodeManagerCleanupConfirmationOutcomeUnknownException` and
`NodeManagerCleanupDeferredException`.

Remove registrations of the authorization, verifier and audit adapters from
dependency injection, and stop resolving `INodeManagerCleanupRecovery`.
Code that caught `NodeManagerCleanupDeferredException` catches
`InvalidOperationException`; the deferred cleanup stays with the server.

There is no in-process recovery API for applications in 2.1. A retained
cleanup failure lives only in process memory and survives an in-process
server stop and start, because the hosted lifecycle keeps the owners that
failed to dispose. Restart the server process to clear it.

### What stays public

| Type | Why it is public |
| --- | --- |
| `INodeManagerLifecycle` | The host control plane: `StandardServer.NodeManagerLifecycle` and the DI service. |
| `ILifecycleCapture`, `ILifecycleWriter`, `IPreparedChanges` | Returned by `INodeManagerLifecycle`; prepare, persist a decision, then commit. |
| `INodeManagerReadImage` | Named by the public WoT Connectivity read-image extension interfaces. |
| `LifecycleChange`, `LifecycleChangeExtensions` | Describe additions, reloads and removals; `ApplyAsync`, `BeginAsync`, `AsAsync`. |
| `LifecycleResult`, `NodeManagerReconciliationIssue`, `NodeManagerReconciliationStage` | The committed result, its reconciliation issues and `RetryReconciliationAsync`. |
| `NodeManagerMonitoredItemTransitionMode` | Parameter of `LifecycleChange.Reload` and `Replace`. |
| `NodeManagerLifecycleConflictException` | Thrown by `CommitAsync` when another publication won; callers prepare again. |
| `NodeManagerAlreadyRegisteredException` | Thrown by public `MasterNodeManager` and lifecycle registration for a NodeManager that is already registered. |
| `INodeManagerReadinessNotification`, `INodeManagerReadinessInitializer`, `NodeManagerReadinessContext` | NodeManager extension interfaces for awaited readiness. |
| `INodeManagerReloadParticipant` | NodeManager extension interface for reload. |
| `NodeManagerSlot`, `NodeManagerSlotSnapshot` | The stable handle and its live generation (outside `Lifecycle/`). |
| `PredefinedNodeRegistration`, `IAllEventsSubscriptionAsyncNodeManager`, `AllEventsBinding`, `AsyncCustomNodeManager.AllEventsRootChange` (protected) | Parameters of overridable `AsyncCustomNodeManager` members and of the all-events NodeManager interface. |

## Migrating from 1.05.377 to 1.05.378

### Asynchronous as default

The server now supports `AsyncNodeManagers`; see
[Server Async (TAP) Support](AsyncServerSupport.md). The client APIs are
async by default and all synchronous and APM-based API has been
deprecated. To migrate, update your code to use the `Async` version of
every API where possible. Not recommended but for expedience you can
call the `Async` version synchronously with
`GetAwaiter().GetResult()`.

### Observability

Observability is now plumbed through `ITelemetryContext`. The legacy
static `Utils.SetLogger` / `Utils.Trace*` model has been removed in
2.0. See
[`migrate/2.0.x/telemetry.md`](migrate/2.0.x/telemetry.md) for OLD
vs NEW snippets, the per-type constructor matrix, and the full
inventory of removed / `[Obsolete]` `Utils` APIs.

Configuration-level trace apply APIs were removed as well: `TraceConfiguration.ApplySettings()` and `ApplicationConfigurationBuilder` trace setters (`SetOutputFilePath`, `SetDeleteOnLoad`, `SetTraceMasks`). Configure logging through `ITelemetryContext` instead.
## Migrating from 1.04 to 1.05

See [OPC UA Profiles and Facets](Profiles.md) for current feature coverage;
check certification against the specific product version and profiles.

## Support

For additional migration support:

- Review sample applications in the repository.
- Check unit tests for usage patterns.
- Use the
  [`OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer`](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer)
  package — 26 implemented analyzer rules through `UA0030` (excluding
  `UA0013`, `UA0016`, `UA0017`, and the shim-only `UA0029`) map across the
  [`migrate/2.0.x/`](migrate/2.0.x/README.md) guides and the cross-cutting
  notes on this page; 14 rules apply safe edits via a code-fixer. `UA0029`
  is currently a runtime-shim/manual marker surfaced through `CS0618`, not an
  analyzer diagnostic.
- Open an issue on
  [OPCFoundation/UA-.NETStandard](https://github.com/OPCFoundation/UA-.NETStandard/issues).
