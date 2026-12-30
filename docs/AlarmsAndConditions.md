<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Alarms and Conditions (OPC UA Part 9)

This guide covers the stack's OPC UA Part 9 *Alarms & Conditions* support.
It explains how to build alarm-aware servers and consume alarm events on
clients. It also introduces the helpers for latched alarms, alarm groups,
suppression, alarm metrics, and streaming alarm records.

For the formal model, see
[OPC UA Part 9 — Alarms and Conditions](https://reference.opcfoundation.org/specs/OPC-10000-9/full).

## Contents

- [Quick reference](#quick-reference)
- [Server side](#server-side)
  - [Creating an alarm](#creating-an-alarm)
  - [Driving state from your process](#driving-state-from-your-process)
  - [Evaluating alarms](#evaluating-alarms)
  - [Reporting a transition](#reporting-a-transition)
  - [Condition branches](#condition-branches)
  - [Latched alarms](#latched-alarms)
  - [Re-alarming](#re-alarming)
  - [Audible alarms and silencing](#audible-alarms-and-silencing)
  - [Suppression, out-of-service, shelving](#suppression-out-of-service-shelving)
  - [Filtered retain](#filtered-retain)
  - [Alarm groups and first-in-group](#alarm-groups-and-first-in-group)
  - [Alarm metrics (rate tracking)](#alarm-metrics-rate-tracking)
  - [Vetoing alarm operations](#vetoing-alarm-operations)
  - [Audit events](#audit-events)
- [Client side](#client-side)
  - [`AlarmClient` — typed operations](#alarmclient--typed-operations)
  - [Subscribing to alarms with `IAsyncEnumerable`](#subscribing-to-alarms-with-iasyncenumerable)
  - [Typed alarm records](#typed-alarm-records)
  - [Source-generated decoders + `EventRecordDecoderRegistry`](#source-generated-decoders--eventrecorddecoderregistry)
  - [Per-record event filters](#per-record-event-filters)
  - [Dialog conditions](#dialog-conditions)
  - [`ConditionRefresh`](#conditionrefresh)
- [Reference](#reference)

## Quick reference

| Concern | Server entry point | Client entry point |
|---|---|---|
| Create an alarm | `new AlarmConditionState(telemetry, parent); alarm.Create(...)` | n/a |
| Create and evaluate an alarm | `node.CreateExclusiveLimitAlarm(...).WithLimits(...).MonitorVariable(...).EvaluateLimits()` | n/a |
| Report a state change | `AlarmConditionReporter` | n/a |
| Acknowledge / Confirm | `AcknowledgeableConditionState.OnAcknowledge` / `OnConfirm` (methods auto-wired) | `AlarmClient.AcknowledgeAsync` / `ConfirmAsync` |
| Silence | `AlarmConditionState.SetSilenceState` | `AlarmClient.SilenceAsync` |
| Suppress / Unsuppress | `SetSuppressedState` | `AlarmClient.SuppressAsync` / `UnsuppressAsync` |
| Out-of-service | `SetOutOfServiceState` | `AlarmClient.RemoveFromServiceAsync` / `PlaceInServiceAsync` |
| Latched + Reset | `SetLatchedState` + auto from `SetActiveState` | `AlarmClient.ResetAsync` |
| Shelve / Unshelve | `SetShelvingState` | `AlarmClient.TimedShelveAsync` / `OneShotShelveAsync` / `UnshelveAsync` |
| Re-alarm | `ProcessReAlarm` | n/a (server timer) |
| Filtered retain | `ConditionState.SupportsFilteredRetain` | n/a (per-subscription) |
| Additional retention | `ConditionState.RetainStateProvider` | read Retain / observe condition events |
| Alarm groups | `AlarmGroup`, `AlarmSuppressionEngine` | `AlarmClient.GetGroupMembershipsAsync` |
| Alarm rate | `AlarmRateTracker` | read `AlarmMetricsType` attributes |
| Refresh state | `Server.ConditionRefresh` (server-driven) | `AlarmClient.ConditionRefreshAsync` / `ConditionRefresh2Async` |
| Stream alarm events | n/a | `IStreamingSubscription.SubscribeAlarmsAsync` |
| Decode raw event fields | n/a | `EventRecordDecoderRegistry.Default.Decode` |
| Build an event filter | n/a | `{Type}Record.EventFilters.Build(registry?)` |

Create `AlarmClient` from any `ISession` and a telemetry context. It delegates
each Part 9 method call to the matching source-generated `*TypeClient` proxy.
The generated proxy is the single source for each method NodeId:

```csharp
AlarmClient alarms = session.GetAlarmClient(telemetry);
```

Dependency-injected hosts can call the
[`builder.AddAlarms()`](DependencyInjection.md#alarms-and-conditions)
extension and resolve `AlarmClientFactory`. The factory passes the host's
telemetry context to the client:

```csharp
var factory = sp.GetRequiredService<AlarmClientFactory>();
AlarmClient alarms = factory.Create(session);
```

If you already have a typed handle to a specific condition node you
can also construct a proxy directly — `AlarmClient` is a convenience
façade over these:

```csharp
await new AlarmConditionTypeClient(session, conditionId, telemetry)
    .AcknowledgeAsync(eventId, comment);
```

## Server side

An enabled condition can supply `RetainStateProvider` for an additional
application retention requirement, such as an unresolved Machine Vision error
that must remain visible after acknowledgement. Returning false does not bypass
standard acknowledgement, confirmation, or branch retention. Disabled conditions
are not retained by this provider. The callback must be non-blocking and receives
the branch being evaluated when the condition is branched.

Fluent-created alarms have distinct per-instance NodeIds for their entire
subtree, including condition Methods and state properties. Configuring
`WithLimits` materializes the standard typed limit properties, assigns
instance identifiers, and registers them for browse/read access. Repeated
limit configuration updates the same property in place; omitted limits
remain absent.

### Creating an alarm

`AlarmConditionState` is the central server-side state type for all
Part 9 alarms. It is *source-generated* from the standard NodeSet and
extended with hand-written behavior. The behavior partial file
(`src/Opc.Ua.Core.Types/State/AlarmConditionState.Methods.cs`) wires
every Part 9 method handler during `OnAfterCreate`, so as soon as you
populate the optional state nodes the corresponding methods are
callable.

```csharp
var alarm = new AlarmConditionState(telemetry, parent);
alarm.Create(
    context,
    nodeId: NodeId.Null,         // server-assigned
    browseName: new QualifiedName("MyAlarm"),
    displayName: null,
    assignNodeIds: true);

alarm.SetEnableState(context, enabled: true);
alarm.SetSeverity(context, EventSeverity.High);
alarm.SetActiveState(context, active: true);
alarm.ReportEvent(context, alarm);
```

Before calling `Create`, assign any optional state nodes to properties such as
`alarm.SilenceState`, `alarm.OutOfServiceState`, and `alarm.LatchedState`.
With the fluent builder, `WithSilence`, `WithOutOfService` and `WithLatching` add them.

### Driving state from your process

All state transitions go through typed setters that:

- update the `TwoStateVariableState` value + `Id`
- stamp `TransitionTime`
- recompute `EffectiveDisplayName` and the composite `SuppressedOrShelved` flag
- clear `ChangeMasks` so the next publish cycle sees the new state

| Setter | Notes |
|---|---|
| `SetEnableState(context, enabled)` | Inherited from `ConditionState`. Disabling clears `Retain` per Part 9 §5.5.2. |
| `SetSeverity(context, severity)` | Records `LastSeverity` before updating. |
| `SetActiveState(context, active)` | On *true*: if `LatchedState` is present, sets it true; if `SilenceState` is present and silenced, clears it. On *false*: if shelved as `OneShotShelve`, unshelves. |
| `SetSuppressedState(context, suppressed)` | Updates `SuppressedOrShelved` taking `OutOfServiceState` and `ShelvingState` into account. |
| `SetOutOfServiceState(context, outOfService)` | Sets `SuppressedOrShelved` true when out of service (Part 9 §5.8.2). |
| `SetShelvingState(context, shelved, oneShot, shelvingTime)` | Drives the `ShelvedStateMachineState`, runs the unshelve timer, computes `UnshelveTime`. |
| `SetLatchedState(context, latched)` | Direct latched-state setter; usually called automatically from `SetActiveState`. |
| `SetSilenceState(context, silenced)` | Direct silence-state setter; usually called automatically on activation / re-alarm. |

`SetSeverity`, `SetActiveState`, `SetAcknowledgedState`, `SetLatchedState` and
`SetSilenceState` also have overloads with `clearChangeMasks: false`. These update
the base-condition attributes without notifying state observers; call
`ClearChangeMasks(context, includeChildren: true)` after the related writes are
finished. They do not serialize concurrent writers or replace a derived alarm's
specialized transition logic. The existing virtual setters retain their
immediate-notification behavior.

The active-state and acknowledgement overloads also require
`updateRetainState`. Use `true` to recompute `Retain`, including a configured
`RetainStateProvider`. With `false`, the caller must assign the resulting
`Retain` value itself before publishing. This permits a component with its own
retention policy to complete its attribute writes without invoking that
provider. Deferred active-state notification is rejected before any attribute
change when deactivation would unshelve a one-shot shelving machine; that
machine has separate transition callbacks.

### Evaluating alarms

In a node manager that derives from `FluentNodeManagerBase`, the fluent
builder can evaluate an alarm whenever its input changes. Set the limits and
the input first:

```csharp
builder.Node("Boiler/Events")
    .CreateExclusiveLimitAlarm(new QualifiedName("Level", ns))
    .WithLimits(highHigh: 90, high: 70)
    .WithSeverities(highHigh: EventSeverity.Max)
    .MonitorVariable(level)
    .EvaluateLimits(o => o.Deadband = 2);

builder.Node("Boiler/Events")
    .CreateAlarm(new QualifiedName("LevelDeviation", ns), p => new ExclusiveDeviationAlarmState(p))
    .WithLimits(high: 20, low: -20)
    .MonitorVariable(level)
    .EvaluateDeviation(setpoint, o => o.OnDelay = TimeSpan.FromSeconds(5));
```

| Method | Alarm type | Compares |
|---|---|---|
| `EvaluateLimits` | limit and level alarms | the input with the limits |
| `EvaluateDeviation` | deviation alarms | input minus setpoint with the limits |
| `EvaluateRateOfChange` | rate of change alarms | the change per second, sampled at a fixed interval |
| `EvaluateOffNormal` | off-normal alarms | the input with a constant or a variable |
| `EvaluateDiscrepancy` | discrepancy alarms | the input with a target, within `Tolerance`, once `ExpectedTime` is over since the target last changed its value; `OnDelay` starts then |
| `EvaluateState` | every alarm | nothing: your function returns the state for a sample of the input |
| `UpdateOnChange` | every condition | nothing: your function changes the condition itself, see [Reporting other changes](#reporting-other-changes) |

To evaluate an alarm that is already in the address space, for example one of an
imported model or one you added with `Add`, get its builder with `AsAlarm`. The
alarm keeps its NodeId and its parent, which can also be the variable it monitors:

```csharp
builder.Add(alarm, level.NodeId)
    .AsAlarm()
    .MonitorVariable(level)
    .EvaluateState((sample, current) =>
        sample.WrappedValue.GetInt32() > 80 ? LimitAlarmStates.High : LimitAlarmStates.Inactive);
```

`AlarmEvaluationOptions` sets the deadband, `OnDelay`, `OffDelay`, the severities,
the message and whether a state must be acknowledged:

- A deadband only delays the return to normal. With a high limit of 20 and a
  deadband of 1 the alarm is active from 20 until the value is below 19.
- `ActiveAtLimit` selects whether a value equal to a limit is in alarm. It is by
  default.
- The severity of an active alarm is the one the alarm publishes for its state
  (`WithSeverities`), then the result of `SeveritySelector`, then `Severity`.
- Severities are between 1 and 1000. The builder rejects other values, also those of an
  imported alarm. A severity property without a value is ignored.
- Call `MonitorVariable` before the `Evaluate` method. After it, another variable is
  rejected, also another instance with the same `NodeId`, because the evaluation would
  keep the first one.
- A bad, non-numeric or non-finite input updates `Quality` and keeps the state.
- A non-exclusive alarm gets the state of each of its limits, such as `HighState`.
- Only published values are evaluated, also by `EvaluateRateOfChange`: call
  `ClearChangeMasks` after you set the variable, or let its value source report the
  value with `MonitoredValue.ReportAsync`. An evaluation does not ask a source to
  report: one that only does it for monitored items has to do it for the alarm, too.
- The alarm evaluates what a client reads: the value after the value source and the read
  middleware of the variable, read with the context that publishes it. Access levels do
  not apply to the evaluation. `ClearChangeMasks` waits for a slow value source;
  `ClearChangeMasksAsync` does not block the thread.
- The evaluation does not depend on the clients. The server reads the value again for
  the monitored items, with the access of each client: if the source returns another
  value for each read, the alarm and the clients see different ones. Use
  `MonitoredValue.ReportAsync` for such a source.
- The value is queued for the monitored items before the alarm is evaluated, but a
  client can get the event before the value. The event has the source timestamp of the
  value that caused it.
- If your code changes the state of the alarm directly, the next evaluation continues
  from it, for example with the deadband of the limit that is active now.
- An alarm that already has an `OnDelay` or `OffDelay`, for example from an imported
  model, keeps it unless the options set another one.
- The evaluation starts with the node manager and ends with it. An input that is
  normal at the start is not reported. An alarm of the address space that is active
  or waits for its acknowledgement keeps its state, and the evaluation continues
  from it.
- Each published value of the input is evaluated in the order of the publications, once
  the change handlers of the variable returned. The value is also evaluated if an
  asynchronous handler or the delivery to a client fails: neither can suppress an alarm.
  If a synchronous change handler (`OnStateChanged`, `StateChanged`) throws, the value is
  not published and not evaluated until you publish it again. If such a handler replaces
  the value, only the new one is evaluated.
  The alarm does not wait for the event sinks: its state always follows the input. If a
  sink is much slower than the input, up to 100 events wait for it. Then a new one
  replaces the newest of them: the last state is always reported, but not each change
  before it. The server logs a warning.
- With `RequireAcknowledgement = false`, a new alarm starts acknowledged.
- The evaluation of an alarm ends when the alarm is removed from the address space.

Other builder options add the optional parts of an alarm together with their
methods: `WithConfirm`, `WithShelving`, `WithSuppression`, `WithOutOfService`,
`WithSilence`, `WithLatching` and `InAlarmGroup`. Pass `clientMethods: false` to
`WithSuppression`, `WithOutOfService` or `WithSilence` if only the server changes
the state.

`WithShelving` also ends the shelving when its time is over. Then the alarm reports
one event with the state `Unshelved`, as after a call of `Unshelve`. This includes a
one-shot shelving that reaches `MaxTimeShelved`. A disabled alarm is unshelved
without an event. Like the events of the condition methods, this one needs
`AutoReportStateChanges`, which every `Evaluate` method sets. If you set `OnShelve` or
`OnTimedUnshelve` before, your handler stays and has to change the state itself.

### Reporting a transition

`AlarmConditionReporter` is the step the evaluations share. Use it when your code
decides about the state itself. One call updates the active and limit state,
severity, quality, acknowledgement, `Retain` and message, and reports one event:

```csharp
var reporter = new AlarmConditionReporter(context, alarm);

await reporter.ApplyAsync(new AlarmTransition
{
    State = AlarmLimitEvaluator.GetState(alarm, value),
    Severity = EventSeverity.High,
    Message = new LocalizedText("Level is too high.")
}, cancellationToken);
```

- `Severity` is required. A value outside 1 to 1000 throws an
  `ArgumentOutOfRangeException` and leaves the alarm unchanged.
- `AlarmLimitEvaluator.GetState` throws for a value that is not a number. Pass the
  current state and a bad `Quality` for such a value.
- Nothing is reported if state, quality and severity are unchanged. They are compared
  with those the alarm has at the moment, also if your code changed them directly.
- `Time` of the event is the source timestamp of the value that caused it, and
  `ReceiveTime` the current time. If the alarm reported a newer event before, for
  example for an acknowledgement, `Time` is the current time too.
- A disabled alarm is updated but not reported.
- Transitions are serialized and their events are delivered in order. If a sink
  fails, the caller gets the exception and the next call delivers the event again.
- Up to 100 events wait for a slow or failing sink. Then a new event of the alarm
  replaces its newest waiting one, and all but the last events of branches that ended are
  dropped. The last state of the alarm and of each branch is always reported.
- Create one reporter per alarm. It continues from the state the alarm has. A branch
  is rejected: the reporter of its alarm creates and ends the branches.
- The cancellation token cancels a call until its evaluation starts, and after that
  only the delivery of the event, which the next call repeats. If you already
  published the input, pass `CancellationToken.None`, or the alarm misses the value.

`EvaluateAsync` passes the current state to a callback. The callback needs it for
deadbands and to keep the state while the input is unusable. If something else changes
the state in the meantime, the callback runs again with the new one.

Transitions are applied and their events delivered in order. If another call is
delivering events or notifying the state-change sinks at the moment, it also delivers
yours, and your call returns at once. Set `WaitForDelivery` in `AlarmReporterOptions`
when a call must not end before its own events are delivered. It does not wait for the
events of later transitions. If the queue is full and a later event replaces its own, it
waits for that one. A call from a method
handler or a sink of the alarm never waits, because the events follow after it.

The events of the condition methods and of an expired shelving take the same path.
They follow the events of earlier transitions and never show a part of a transition.
If a sink fails, their events are delivered again, too.
A method does not wait for a delivery that is running, so a client can get the
response of `Acknowledge` before its event. The state-change sinks of the alarm are
notified once per transition, after all of its nodes changed and before its event. If
a sink fails, the event waits until the next transition or evaluation notifies the
sinks again. If your handler of a shelving, suppression, silence, reset or service
method, for example `OnShelve`, changes the condition, the notifications and events of
other transitions wait until the handler returned. So keep such a handler short.

The alarm uses the clock of the server for its events, its methods and its shelving.

### Reporting other changes

`ConditionState.ReportChangeAsync` is for changes no evaluation covers, for example of
a condition without an active state or of the suppression. Your function changes the
condition and returns whether to report it with one event:

```csharp
await alarm.ReportChangeAsync(context, () =>
{
    alarm.SetSuppressedState(context, true);
    alarm.Message.Value = new LocalizedText("en", "The alarm is suppressed");
    return alarm.ActiveState.Id.Value;
});
```

The change is one transition: no method, timer or evaluation sees or reports a part of
it, and its event follows those of earlier transitions. The function runs while the
condition is locked, so it must not wait for anything. `UpdateOnChange` calls such a
function for each value a variable publishes, in their order. If a state-change sink of
the condition is slower than the variable, up to 100 values wait, and then a new one
replaces the newest of them.

A synchronous transition of a state machine of the alarm, such as `LimitState`, is a
transition of the alarm, too. Its callbacks can change the alarm, and what they change
is reported after the callbacks. They run while the alarm is locked, so they must not
wait for another thread that uses it.

The latched, silence and shelving states change together with the active state in one
transition. If you override `SetLatchedState`, `SetSilenceState` or `SetShelvingState`,
override the synchronous and the asynchronous method: `SetActiveStateAsync` and the
evaluations call the synchronous ones.

### Condition branches

By default a new state replaces an unacknowledged one. Then the events of the replaced
state can no longer be acknowledged or confirmed: the methods return
`Bad_EventIdUnknown`, or that the condition is already acknowledged or confirmed once
the newer state is. With `BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates`, on
`AlarmEvaluationOptions` or `AlarmReporterOptions`, an active state that ends
unacknowledged stays as a branch (Part 9 B.1.3):

- The new state of the alarm is reported first, then the branch, with the same time.
- A return to normal needs no acknowledgement of its own, because the branch has to
  be acknowledged.
- The alarm is retained while it has branches. A branch ends when it is acknowledged,
  and confirmed if the alarm supports it.
- `MaxBranches` (10 by default) limits the branches of an alarm. Above it, the alarm
  behaves as without branches.

A condition you change yourself, for example with `ReportChangeAsync`, creates its
branches with `ConditionState.CreateBranch`. Call it in the change, before you set the
next state. Without a branch, call `ReplaceReportedState` there, so the events of the
replaced state no longer acknowledge the new one. `EndBranches` removes all branches and
reports each of them a last time with `Retain` false; `ClearBranches` reports nothing.

### Latched alarms

If you populate `alarm.LatchedState`, the alarm becomes a *latching
alarm* (Part 9 §4.8). The semantics:

- `SetActiveState(context, true)` — also sets `LatchedState = true`.
- `SetActiveState(context, false)` — `ActiveState` reflects the real
  process state, but `LatchedState` stays `true`.
- `Reset` (server-side method, auto-wired) — clears `LatchedState` and
  recalculates `Retain`.
  `Reset` accepts the request only when the alarm is enabled, inactive, and
  acknowledged, and when it is confirmed if `ConfirmedState` is present.
  Otherwise, it returns `Bad_InvalidState`.

The server retains latched alarms (`Retain = true`) while `LatchedState.Id`
is `true`, so clients can see them during a refresh.

### Re-alarming

A re-alarm reminder fires when an alarm has been active and
unacknowledged longer than `ReAlarmTime`. The state type provides a
helper rather than an automatic timer (so the host owns scheduling and
event generation):

```csharp
// In your re-alarm scheduler (e.g. an external Timer)
if (alarm.IsReAlarmEnabled && alarm.ActiveState.Id.Value
    && alarm.AckedState?.Id.Value != true)
{
    alarm.ProcessReAlarm(context);
}

// On deactivation / acknowledge:
alarm.ResetReAlarmRepeatCount(context);
```

`ProcessReAlarm` performs these actions:

- clears `AckedState` (forces re-acknowledgement)
- clears `SilenceState` (audible annunciation resumes)
- increments `ReAlarmRepeatCount`
- calls `ReportStateChange` to publish the new event

### Audible alarms and silencing

When `AudibleEnabled = true` and `AudibleSound` has a value,
`UpdateAudibleState` clears the silence state on activation. The next
activation is then audible:

```csharp
ByteString sound = LoadWavFile();
alarm.UpdateAudibleState(context, active: true, soundData: sound);
```

`SilenceAsync` from the client (or the `Silence` method handler on the
server) sets `SilenceState.Id = true`.

### Suppression, out-of-service, shelving

All three states contribute to the `SuppressedOrShelved` boolean. The
state-type setters keep the flag in sync. Clearing one state does **not**
clear `SuppressedOrShelved` while another state remains active:

```csharp
alarm.SetSuppressedState(context, true);      // SuppressedOrShelved = true
alarm.SetOutOfServiceState(context, true);    // SuppressedOrShelved stays true
alarm.SetSuppressedState(context, false);     // SuppressedOrShelved stays true
alarm.SetOutOfServiceState(context, false);   // SuppressedOrShelved = false
```

### Filtered retain

Part 9 B.1.4 lets a server set a client-specific `Retain` flag based on
that client's event filter. When a condition no longer matches a client's
where clause, the server sends that client a final event with
`Retain = false`. The alarm remains active for everyone else.

Opt a condition in by setting `SupportsFilteredRetain`:

```csharp
alarm.SupportsFilteredRetain =
    PropertyState<bool>.With<VariantBuilder>(alarm, value: true);
```

Notes on the shape of that property:

* Part 9 provides `SupportsFilteredRetain` **on the ConditionType
  only** — the standard nodeset declares no modelling rule for it, so
  condition instances do not carry it as a child. The C# property is
  therefore the server side switch, not an address space node:
  `FindChild(BrowseNames.SupportsFilteredRetain)` on an instance
  returns null by design. Clients read the flag from the type node,
  which the generated address space already builds.
* Branches inherit the parent's setting — `CreateBranch` copies it,
  since nothing that walks the instance children would.
* Each condition and branch is tracked separately, so one branch
  leaving filter scope does not affect its siblings or its parent.
* `ConditionRefresh` reevaluates refreshed conditions against the where
  clause and primes the tracking again.
* Changing a monitored item's where clause with `ModifyMonitoredItems`
  discards tracking for the previous filter. Durable subscriptions preserve
  tracking across a restart.
* Each client receives a trailing event with `Retain = false` (Part 9,
  5.5.2, Figure 11), regardless of the server's `Retain` value. Otherwise,
  the client would keep an alarm that it should drop. The override applies
  only to that client's event fields; it leaves the shared event snapshot
  unchanged. Other clients whose filters still include the condition keep
  receiving the server's actual value.

### Alarm groups and first-in-group

`src/Opc.Ua.Server/Alarms/AlarmGroup.cs` wraps a generated
`AlarmGroupState` and provides typed add/remove/enumerate:

```csharp
var group = new AlarmGroup(motorAlarmGroupState);
group.AddMember(motorHighTempAlarm);
group.AddMember(motorLowOilAlarm);

foreach (NodeId id in group.GetMemberIds(context))
{
    // ...
}
```

`AlarmSuppressionEngine` centralizes both the **AlarmSuppressionGroup**
pattern and the **FirstInGroup** pattern. Register on startup, call
`Evaluate` from your simulation/process loop, and the engine routes
suppression to the right alarm members:

```csharp
using var engine = new AlarmSuppressionEngine();

engine.RegisterSuppressionGroup(
    suppressionGroup: motorShutdownGroup,
    suppressionSource: () => motorIsShutDown.Value,
    alarmMembers: new[] { motorHighTempAlarm, motorLowOilAlarm });

engine.RegisterFirstInGroupAlarm(
    firstAlarm: masterTripAlarm,
    group: tripGroup,
    otherMembers: dependentTripAlarms);

// In your periodic update:
engine.Evaluate(context);

// On master trip activation:
engine.OnFirstInGroupActiveChanged(context, masterTripAlarm, tripGroup,
    firstActive: true);
```

The first `Evaluate` call applies the current state. Clients therefore see
a coherent suppression state immediately after registration; no state
transition is required.

> **Live demo:** The reference implementation in
> `samples/Quickstarts.Servers/Alarms/AlarmNodeManager.cs` exposes an
> `/Alarms/AnalogGroup` (`AlarmGroupType`) containing every analog-source
> alarm and a writable `/Alarms/MaintenanceMode` boolean. Writing `true` to
> `MaintenanceMode` suppresses every group member and writing `false` ends it.
> The sample uses `ReportChangeAsync` instead of the engine, because it reports
> the change of each active alarm with an event. The node manager derives from
> `FluentNodeManagerBase` and declares its nodes and alarms with the fluent builder.
>
> The method `/Alarms/Start` starts the alarm simulation. The `NonExclusiveLevelAlarmType`
> alarm and the `AcknowledgeableConditionType` condition keep up to 10 states that end
> unacknowledged as branches. `/Alarms/End` ends the simulation and the branches.

### Alarm metrics (rate tracking)

`AlarmRateTracker` records activations into a sliding window and
exposes `CurrentAlarmRate` / `MaximumAlarmRate` suitable for surfacing
through an `AlarmMetricsType` instance:

```csharp
var tracker = new AlarmRateTracker(TimeSpan.FromMinutes(1));

alarm.OnSilenceRequested = (ctx, a) =>
{
    tracker.RecordActivation();
    return ServiceResult.Good;
};

// Periodically push to AlarmMetrics:
metrics.CurrentAlarmRate.Value = tracker.CurrentAlarmRate;
metrics.MaximumAlarmRate.Value = tracker.MaximumAlarmRate;
```

### Vetoing alarm operations

Each Part 9 alarm method has an *optional* delegate that runs **before**
the default state transition. Returning a `Bad` status from the
delegate aborts the operation; returning `Good` (or `null`) lets the
default behavior run:

| Delegate | Triggered by |
|---|---|
| `alarm.OnSilenceRequested` | `Silence` method |
| `alarm.OnSuppressRequested(suppressing: bool)` | `Suppress` / `Unsuppress` |
| `alarm.OnOutOfServiceRequested(outOfService: bool)` | `RemoveFromService` / `PlaceInService` |
| `alarm.OnResetRequested` | `Reset` (latched alarms) |
| `alarm.OnShelve` | `OneShotShelve` / `TimedShelve` / `Unshelve` (existing) |

```csharp
alarm.OnResetRequested = (ctx, a) =>
{
    if (!hardwareDiagnosticPassed)
    {
        return new ServiceResult(StatusCodes.BadUserAccessDenied,
            "Hardware diagnostic must pass before reset.");
    }
    return ServiceResult.Good;
};
```

### Audit events

Every Part 9 alarm method generates the spec-mandated audit event
type automatically. You do not have to call `ReportEvent` for the
audit event — it happens inside the method handler when
`AreEventsMonitored` is true:

| Method | Audit event type |
|---|---|
| `Silence` | `AuditConditionSilenceEventType` |
| `Suppress` / `Unsuppress` / `*2` | `AuditConditionSuppressionEventType` |
| `RemoveFromService` / `PlaceInService` / `*2` | `AuditConditionOutOfServiceEventType` |
| `Reset` / `Reset2` | `AuditConditionResetEventType` |
| Existing: `Acknowledge` / `Confirm` | `AuditConditionAcknowledgeEventType` / `AuditConditionConfirmEventType` |
| Existing: shelving | `AuditConditionShelvingEventType` |

## Client side

### `AlarmClient` — typed operations

`AlarmClient` is the strongly-typed client API for Part 9 methods.
Each method delegates to the matching source-generated proxy:
`ConditionTypeClient`, `AcknowledgeableConditionTypeClient`,
`AlarmConditionTypeClient`, `DialogConditionTypeClient`, or
`ShelvedStateMachineTypeClient`. The proxy receives the caller-supplied
`conditionId` as its `ObjectId`, following the Part 9 §5.5.4 idiom that
accepts `ConditionId` as `ObjectId`. The generated proxy remains the single
source for each method NodeId and argument shape.

```csharp
AlarmClient alarms = session.GetAlarmClient(telemetry);

// ConditionType methods
await alarms.EnableAsync(conditionId);
await alarms.DisableAsync(conditionId);
await alarms.AddCommentAsync(conditionId, eventId,
    new LocalizedText("en", "Looks like flow sensor drift"));
await alarms.ConditionRefreshAsync(subscriptionId);
await alarms.ConditionRefresh2Async(subscriptionId, monitoredItemId);

// AcknowledgeableConditionType
await alarms.AcknowledgeAsync(conditionId, eventId,
    new LocalizedText("en", "Operator review complete"));
await alarms.ConfirmAsync(conditionId, eventId,
    new LocalizedText("en", "Maintenance verified"));

// AlarmConditionType
await alarms.SilenceAsync(conditionId);
await alarms.SuppressAsync(conditionId,
    comment: new LocalizedText("en", "Routine maintenance"));
await alarms.UnsuppressAsync(conditionId);
await alarms.RemoveFromServiceAsync(conditionId);
await alarms.PlaceInServiceAsync(conditionId);
await alarms.ResetAsync(conditionId);                            // latched-alarm reset
await alarms.TimedShelveAsync(conditionId, shelvingTime: 30000); // 30s
await alarms.OneShotShelveAsync(conditionId);
await alarms.UnshelveAsync(conditionId);

ArrayOf<NodeId> groups = await alarms.GetGroupMembershipsAsync(conditionId);
```

The `*Async(... comment ...)` overloads call the spec-defined `*2` method
when the comment is non-empty: `Suppress2`, `Unsuppress2`,
`RemoveFromService2`, `PlaceInService2`, and `Reset2`.

### Subscribing to alarms with `IAsyncEnumerable`

Alarm events flow through the [streaming subscription
API](Subscriptions.md#streaming-subscriptions). The
`AlarmStreamExtensions.SubscribeAlarmsAsync` extension returns
strongly-typed records:

```csharp
ManagedSession session = ...;
IStreamingSubscription streaming = session.DefaultStreaming;

await foreach (ConditionTypeRecord record in streaming
    .SubscribeAlarmsAsync(notifierId: ObjectIds.Server, ct: ct)
    .ConfigureAwait(false))
{
    switch (record)
    {
        case ExclusiveLimitAlarmTypeRecord limit:
            Console.WriteLine($"{limit.SourceName} limit-state-id={limit.LimitState}");
            break;
        case AlarmConditionTypeRecord alarm when alarm.ActiveStateId == true:
            await alarms.AcknowledgeAsync(alarm.ConditionId,
                alarm.EventId,
                new LocalizedText("en", "Auto-ack")).ConfigureAwait(false);
            break;
        case DialogConditionTypeRecord dialog:
            // Pick a response index from dialog.ResponseOptionSet
            await alarms.RespondAsync(dialog.ConditionId,
                selectedResponse: 0).ConfigureAwait(false);
            break;
    }
}
```

State-machine waits compose naturally with
`TakeUntilAsync` / `WithTimeoutAsync`:

```csharp
// Wait for myAlarm to clear, or 5 minutes — whichever comes first.
await streaming.SubscribeAlarmsAsync(ObjectIds.Server)
    .TakeUntilAsync(r =>
        r is AlarmConditionTypeRecord a && a.ConditionId == myAlarmId &&
        a.ActiveStateId == false)
    .WithTimeoutAsync(TimeSpan.FromMinutes(5))
    .LastAsync(ct);
```

### Typed alarm records

Alarm and condition records are **source-generated** by the
`Opc.Ua.SourceGeneration` analyzer (see the `EventRecordGenerator`).
For every `ObjectType` derived from `BaseEventType`, the generator emits
a `partial record {Type}Record`. Each generated record derives from its
parent record and exposes one init-only property for each declared field.
The standard NodeSet produces the following hierarchy, abridged to show
the most commonly observed types:

```mermaid
classDiagram
    EventRecord <|-- BaseEventTypeRecord
    BaseEventTypeRecord <|-- ConditionTypeRecord
    ConditionTypeRecord <|-- DialogConditionTypeRecord
    ConditionTypeRecord <|-- AcknowledgeableConditionTypeRecord
    AcknowledgeableConditionTypeRecord <|-- AlarmConditionTypeRecord
    AlarmConditionTypeRecord <|-- LimitAlarmTypeRecord
    LimitAlarmTypeRecord <|-- ExclusiveLimitAlarmTypeRecord
    LimitAlarmTypeRecord <|-- NonExclusiveLimitAlarmTypeRecord
    AlarmConditionTypeRecord <|-- DiscreteAlarmTypeRecord
    DiscreteAlarmTypeRecord <|-- OffNormalAlarmTypeRecord
    OffNormalAlarmTypeRecord <|-- CertificateExpirationAlarmTypeRecord
    AlarmConditionTypeRecord <|-- DiscrepancyAlarmTypeRecord
    note for EventRecord "Hand-written anchor"
    note for BaseEventTypeRecord "i=2041"
    note for ConditionTypeRecord "i=2782"
    note for DialogConditionTypeRecord "i=2830"
```

Vendor models that derive from these types automatically get their own
`*TypeRecord`, which derives from the closest standard ancestor. No
checked-in code or manual class definition is needed. Add a hand-written
`partial record VibrationAlarmTypeRecord` to your project to extend the
generated declaration with computed properties or custom helpers.

The decoder upgrades the record type based on which fields are
populated in the event. A simple `switch` on the record type gives you
the right field set:

```csharp
EventRecord? record = EventRecordDecoderRegistry.Default.Decode(eventFields);

if (record is CertificateExpirationAlarmTypeRecord cert)
{
    Console.WriteLine($"Cert {cert.CertificateType} expires {cert.ExpirationDate}");
}
```

The shared `ConditionTypeRecord.ConditionId` property is a hand-written
alias for `SourceNode`. Part 9 defines `ConditionId` as the NodeId of the
condition object that raised the event. The event reports this NodeId in
the `SourceNode` field.

### Source-generated decoders + `EventRecordDecoderRegistry`

Every record emitted by `EventRecordGenerator` also exposes a nested
`static class Decoder`. The decoder provides a positional `StandardFields`
table and a `Decode(IReadOnlyList<Variant>)` method that populates the
record's own and inherited init-only properties. A per-file
`Register{ModelPrefix}Decoders(this EventRecordDecoderRegistry)` extension
registers each generated decoder with a caller-supplied registry.

The process-wide `EventRecordDecoderRegistry.Default` registers the
standard UA model. It routes by the event's `EventType` field. If the
exact type is not registered, it walks the OPC UA event-type hierarchy
through an optional `SuperTypeResolver`. Vendor models can register their
generated extensions with `Register{Prefix}Decoders` or
`CreateChildScope().Register{Prefix}Decoders()` for test isolation.

```csharp
// EventType-keyed dispatch backed by source-generated decoders:
EventRecord? rec = EventRecordDecoderRegistry.Default.Decode(eventFields);

// Vendor scenario — register extra decoders on an app-scoped child:
var app = EventRecordDecoderRegistry.Default
    .CreateChildScope()
    .RegisterMyVendorDecoders();
EventRecord? vendorRec = app.Decode(eventFields);
```

### Per-record event filters

Every generated `{Type}Record` exposes a nested
`static class EventFilters` alongside its `Decoder` block. The
`Build(registry?)` factory returns an `EventFilter`. Its where clause
restricts events to `OfType({recordTypeId})`, and its select clauses come
from the supplied registry's composed `StandardFields` (by default,
`EventRecordDecoderRegistry.Default`). Use the filter with
`EventRecordDecoderRegistry.Decode`. The registry remaps composed field
positions to each decoder's layout before decoding, so vendor models
extend transparently.

```csharp
// Filter for alarm events:
EventFilter filter = AlarmConditionTypeRecord.EventFilters.Build();

// Or for any condition:
EventFilter f2 = ConditionTypeRecord.EventFilters.Build();

// Or for dialog events:
EventFilter f3 = DialogConditionTypeRecord.EventFilters.Build();

// Or for a specific subtype:
EventFilter f4 = CertificateExpirationAlarmTypeRecord.EventFilters.Build();

// Vendor scenario — pass a child registry so the filter superset
// includes the vendor model's fields:
var app = EventRecordDecoderRegistry.Default
    .CreateChildScope()
    .RegisterMyVendorDecoders();
EventFilter vendorFilter = VibrationAlarmTypeRecord.EventFilters.Build(app);
```

Pass the same registry to `Subscribe*Async` through its `registry:`
parameter. This ensures the streaming side uses the registry that built
the filter.

### Dialog conditions

A `DialogConditionType` event arrives as a
`DialogConditionTypeRecord`. The `Respond` and `Respond2` methods on
`IDialogConditionOperations` close out the dialog. The decoded record
exposes the prompt and available response option set so the caller
can pick an index:

```csharp
await foreach (DialogConditionTypeRecord dialog in streaming.SubscribeDialogsAsync(notifierId))
{
    Console.WriteLine($"Prompt: {dialog.Prompt}");
    LocalizedText[] options = dialog.ResponseOptionSet ?? Array.Empty<LocalizedText>();
    Console.WriteLine($"Options: {string.Join(", ", options)}");

    // Pick whichever option matches your scenario.
    int selectedIndex = 0;
    await alarms.Respond2Async(dialog.ConditionId, selectedIndex,
        new LocalizedText("en", "Approved by operator-1")).ConfigureAwait(false);
}
```

The server-side `DialogConditionType` properties `OkResponse`,
`CancelResponse`, and `DefaultResponse` carry canonical indices (Part 9
§5.6.2). Applications can read these indices separately through the Read
service. The standard `DialogConditionTypeRecord` does not include them;
it contains only the dialog prompt and active state.

### `ConditionRefresh`

Both Part 9 refresh methods are available:

```csharp
// Refresh all conditions for the subscription
await alarms.ConditionRefreshAsync(subscriptionId);

// Refresh just one monitored item's conditions (Part 9 §5.5.8)
await alarms.ConditionRefresh2Async(subscriptionId, monitoredItemId);
```

The streaming subscription also provides
`ISubscription.ConditionRefreshAsync`. Both refresh methods are
equivalent when `AlarmClient` and `IStreamingSubscription` use the same
session.

## Reference

- [OPC UA Part 9 — Alarms and Conditions](https://reference.opcfoundation.org/specs/OPC-10000-9/full)
- [IEC 62682](https://webstore.iec.ch/publication/61256) — Management of alarm systems for the process industries
- [ISA 18.2](https://www.isa.org/products/ansi-isa-18-2-2016-management-of-alarm-systems-) — Management of Alarm Systems for the Process Industries
- [Subscriptions and Monitored Items Service Set](Subscriptions.md) — `IStreamingSubscription` and the V2 subscription engine
- [State Machines](StateMachines.md) — generic Part 16 state-machine API used by
  `AlarmClient.GetShelvingStateAsync` / `ObserveShelvingTransitionsAsync`
- [Model Change Tracking](ModelChangeTracking.md) — client cache invalidation on address-space changes
- Source: `src/Opc.Ua.Server/Alarms/`, `src/Opc.Ua.Client/Alarms/`,
  `src/Opc.Ua.Core.Types/State/AlarmConditionState.Methods.cs`
- Reference client sample: `samples/Reference/ConsoleReferenceClient/AlarmClientSample.cs`
- Conformance tests: `tests/Opc.Ua.History.Tests/AlarmsAndConditions*.cs`