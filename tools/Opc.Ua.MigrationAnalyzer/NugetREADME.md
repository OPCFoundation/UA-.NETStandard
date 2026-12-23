<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC UA migration analyzers, code fixers and compatibility shim

`OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer` ships Roslyn analyzers,
code fixes and a compatibility shim that help move an application between
OPC UA .NET Standard versions.

## Versions

| Package version | Migrates | Contents |
| --- | --- | --- |
| 2.1.x | 2.0 to 2.1 | Analyzer and code-fix assemblies, and the 2.0.3 to 2.1 compatibility shim (`Opc.Ua.MigrationAnalyzer.Core.dll`). 2.0 to 2.1 rules are added here as they are written; the removed 2.0 APIs and their replacements are listed in the [migration guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#migrating-from-20-to-21). |
| 2.0.x | 1.5.378 to 2.0 | Rules `UA0001` to `UA0030`, code fixes, the `<Type>Collection` source generator and the 1.5.378 compatibility shim. See the [2.0 package readme](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/tools/Opc.Ua.MigrationAnalyzer/NugetREADME.md). |

To migrate from 1.5.378, first move to the latest 2.0.x with the 2.0.x
version of this package, then to 2.1.

## Usage

```xml
<PackageReference Include="OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer" Version="2.1.*" PrivateAssets="all" />
```

The package is a development dependency. NuGet references it without its
compile assets by default, so the line above adds only the analyzers. To also
use the compatibility shim, include the compile assets:

```xml
<PackageReference Include="OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer" Version="2.1.*">
  <PrivateAssets>all</PrivateAssets>
  <IncludeAssets>compile; runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
</PackageReference>
```

Remove the package once the project builds without migration diagnostics and
without obsolete warnings from the shim.

## Compatibility shim

2.1 removes, without a deprecation in 2.0.3, part of the server node-state
API. The shim (`Opc.Ua.MigrationAnalyzer.Core.dll`, for `net48`, `net10.0`
and `net11.0`) puts the parts that C# can add from outside a type back as C# 14
extension members. Each restored member keeps its 2.0.3 name and shape, calls
the 2.1 replacement, and is marked `[Obsolete]` with that replacement. Code that
built against 2.0.3 without warnings then builds against 2.1, and the warnings
show what to change.

API that 2.0.3 already marked `[Obsolete]` is not restored, with one
exception: the synchronous node manager base class `CustomNodeManager2` and
its `INodeManagerFactory` registration (diagnostic `UA0031` in 2.0.3), which
most 2.0 servers still use. Fix the other obsolete warnings on 2.0.3 before you
upgrade, as the
[migration guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#migrating-from-20-to-21)
describes.

The shim needs C# 14 (the .NET 10 SDK or later), also for `net48` projects.
The members are in the namespaces of the types they extend (`Opc.Ua`,
`Opc.Ua.Server`, `Opc.Ua.Configuration`), so the existing `using` directives
find them. The shim depends on the `Opc.Ua.Server` and `Opc.Ua.Configuration`
packages.

Restored:

- **Variable value slots.** `BaseVariableState.OnSimpleReadValue`,
  `OnSimpleWriteValue`, `OnReadValue`, `OnWriteValue`, `OnReadValueAsync`,
  `OnSimpleReadValueAsync`, `OnWriteValueAsync` and `OnSimpleWriteValueAsync`.
  Assigning them, `+=` and `-=` included, installs one `CallbackValueSource`
  built from every slot set on the variable. As in 2.0.3, an asynchronous slot
  wins over a synchronous one and a full slot over a simple one. Clearing every
  slot restores `VariableValueSource.Stored`. Assigning `ValueSource`, or
  calling `OnRead` / `OnWrite`, replaces what the slots installed.
- **Method call slots.** `MethodState.OnCallMethod`, `OnCallMethod2`,
  `OnCallMethod2Async` and `OnCallMethodWithResultAsync`, which install one
  `MethodState.OnCall` handler. As in 2.0.3, `OnCallMethodWithResultAsync`
  wins, then `OnCallMethod2Async`, `OnCallMethod2` and `OnCallMethod`. Also
  the synchronous `MethodState.Call(context, objectId, inputs, errors, outputs)`.
- **Server monitored items.** The members that moved from `MonitoredItem` to
  `DataChangeMonitoredItem` (`QueueValue`, `DataChangeFilter`,
  `GetReadValueId`, `IndexRange`, `DataEncoding`, `AlwaysReportUpdates`,
  `MinimumSamplingInterval`, `SetSemanticsChanged`, `SetStructureChanged`,
  `SamplingIntervalExpired`, `TimeToNextSample`,
  `WaitForValuePublicationAsync`) and to `EventMonitoredItem` (`QueueEvent`,
  `EventFilter`, `MonitoringAllEvents`), on a `MonitoredItem` reference. On an
  item of the other kind they return defaults and queue nothing.
- **Configuration.** `AddSecurityConfiguration(string subjectName, …)` called
  on the `ApplicationConfigurationBuilder` class; 2.0.3 marked it obsolete only
  on the builder interface.
- **Certificate store types.** The `ICertificateStoreType` interface and
  `CertificateStoreType.GetCertificateStoreTypeByName` /
  `RegisteredStoreTypeNames`. 2.1 has no store-type registry, and only the
  obsolete `RegisterCertificateStoreType`, which is not restored, filled it, so
  the lookups find no store type. `ToCertificateStoreProvider(storeTypeName)`
  wraps an existing `ICertificateStoreType` implementation as the
  `ICertificateStoreProvider` that 2.1 resolves custom stores with; add it to
  `ApplicationInstance.CertificateStoreProviders` or register it with the
  `CertificateManager`.
- **System node managers.** The `DiagnosticsNodeManager` and
  `ConfigurationNodeManager` classes, as subclasses of `ServerNodeManager`
  with their 2.0.3 constructors. A `ConfigurationNodeManager` passes its push
  collaborators to `ServerNodeManager` as `PushConfigurationDependencies`, so
  it hosts the Part 12 `ServerConfiguration`; a `DiagnosticsNodeManager` does
  not. The `DiagnosticsNodeManager` and `ConfigurationNodeManager` properties
  of `IServerInternal` and `IMasterNodeManager`, and
  `IMainNodeManagerFactory.CreateConfigurationNodeManager()`, return the
  `IServerNodeManager`. The members of the 2.0.3 `IDiagnosticsNodeManager`
  and `IConfigurationNodeManager` interfaces (`DiagnosticsEnabled`,
  `SetDiagnosticsEnabledAsync`, `ForceDiagnosticsScan`, `Create…` /
  `Delete…DiagnosticsAsync`, `AddAggregateFunctionAsync`,
  `AddModellingRuleAsync`, `PublishConformanceUnitsAsync`,
  `GetDefaultHistoryCapabilitiesAsync`, `UpdateServerEventNotifierAsync`,
  `Create…` / `GetNamespaceMetadataStateAsync`, the synchronous
  `CreateServerConfiguration`, `BindKeyCredentialPushAsync`,
  `HasApplicationSecureAdminAccess`, `Start…` / `StopAlarmMonitoring`,
  `ApplyChangesGracePeriod`, `DrainPendingApplyChangesAsync`) are restored on
  `IServerNodeManager` and on the two classes, and forward to its
  `Diagnostics`, `Capabilities`, `ServerConfiguration` and `NamespaceMetadata`
  services. The configuration members throw `InvalidOperationException` when
  the server node manager hosts no `ServerConfiguration`.
  `DefaultPermissionsChanged` is restored on the `ConfigurationNodeManager`
  class only, because C# has no extension events.
- **Synchronous node managers.** `CustomNodeManager2`, as a subclass of
  `AsyncCustomNodeManager` with its 2.0.3 constructors, its `Lock` object, the
  synchronous `CreateNode`, and its synchronous hooks: `CreateAddressSpace`,
  `DeleteAddressSpace`, the three `LoadPredefinedNodes`,
  `AddBehaviourToPredefinedNode`, `AddPredefinedNode`, `RemovePredefinedNode`,
  `AddReverseReferences`, `RemoveRootNotifier`, `OnNodeRemoved`,
  `SessionActivated`, `SessionClosing`, `ConditionRefresh`, both
  `GetManagerHandle`, `ValidateNode`, `FindNodeInCache`,
  `OnSubscribeToEvents` and the monitored-item notifications
  (`OnMonitoredItemDeleted`, `OnMonitoredItemModified`,
  `OnMonitoringModeChanged`, `OnMonitoredItemsTransferred`,
  `On…MonitoredItemsComplete`). When a subclass overrides a synchronous
  hook, the `…Async` hook of `AsyncCustomNodeManager` calls it; calling `base`
  in the override runs the `…Async` base and blocks on it. Hooks the subclass
  does not override run asynchronously as before. `AddRootNotifier` is the
  synchronous 2.1 method and can no longer be overridden. Also restored: the
  `INodeManager` interface (now an `IAsyncNodeManager` with no members of its
  own, which `CustomNodeManager2` implements), `INodeManagerFactory`,
  `INodeManagerFactory.AsAsync()`, and `AddNodeManager` / `RemoveNodeManager`
  with an `INodeManagerFactory` on `IStandardServer` and `IOpcUaServerBuilder`.
  A 2.0.3 factory that creates a `CustomNodeManager2` subclass registers
  unchanged.
- **History continuation points.** `OperationContext.SaveHistoryContinuationPoint`,
  `RestoreHistoryContinuationPoint` and the static
  `HistorianDispatcher.ReleaseContinuationPoint`, which block on their `…Async`
  replacements. The save and restore also keep the static form
  `HistoryContinuationPointExtensions.SaveHistoryContinuationPoint(context, point)`.
  With a durable `IHistoryContinuationPointStore` the result can
  differ from 2.0.3: the save also persists the point, the restore claims a
  portable point that 2.0.3 returned as `null`, and the release reports
  `BadContinuationPointInvalid` for a point another server already took. The
  2.0.3 `ISessionContinuationPoints.SaveHistory` / `RestoreHistory` without a
  context were already obsolete and are not restored.

Things to know:

- **Delegate types.** The value and method delegate types
  (`NodeValueSimpleEventHandler`, `NodeValueEventHandler`, the `…Async`
  handlers, `AttributeReadResult`, `AttributeSimpleReadResult`,
  `GenericMethodCalledEventHandler2[Async]`,
  `MethodCalledWithResultEventHandlerAsync`) are in `Opc.Ua.Server.Fluent` in
  2.1. Lambdas and method groups need no change; code that names one of these
  types needs `using Opc.Ua.Server.Fluent;`. The shim adds only
  `GenericMethodCalledEventHandler`, which 2.1 does not keep.
- **Sync over async.** `MethodState.Call` blocks on `CallAsync`,
  `CreateServerConfiguration` on `CreateServerConfigurationAsync`, and the
  history continuation members on their `…Async` replacements. Do not call
  them on a thread with a single-threaded synchronization context. The same
  holds for `CustomNodeManager2.CreateNode` and for `base` calls in the
  synchronous hooks. The stack does not take `CustomNodeManager2.Lock`; do not
  hold it across a `base` call, because an asynchronous base that resumes on
  another thread and reaches a hook which takes `Lock` there never finishes.
- **Overrides warn.** An override of a restored `CustomNodeManager2` hook
  reports `CS0672` (overriding an obsolete member). The obsolete message of
  the hook names the `…Async` hook to override instead.
- **Not restored.** C# cannot add these from outside a type; the
  [2.1 node manager notes](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/migrate/2.1/node-managers.md)
  list the replacements:
  - overrides of the node manager service methods (`ReadAsync`,
    `WriteAsync`, `CallAsync`, the history and monitored-item methods) and of
    the `AsyncCustomNodeManager` hooks whose signatures changed, and the
    synchronous service methods of `CustomNodeManager2` and `INodeManager`
    (`Read`, `Write`, `Call`, `HistoryRead`, `Browse`, the monitored-item
    services): their 2.0.3 bodies use the `Processed` flag
  - the obsolete 2.0.3 overloads of `AsyncCustomNodeManager`
    (`AddPredefinedNodeAsync(context, node)`, `SubscribeToAllEventsAsync`
    without a binding, `TransferMonitoredItemsAsync` without transfer
    options), `INodeManager2` / `INodeManager3`, the sync / async manager
    adapters, `IAsyncNodeManager.SyncNodeManager` and `AddSyncNodeManager`
  - the `Processed` flag and `ReadValueId.Handle`, and the `object` handles that
    are now `NodeHandle`
  - the `MonitoredItem` and `MasterNodeManager` constructors
  - `ValidateAsyncValueWrite`
  - `BaseVariableTypeState.OnSimpleReadValue` / `OnSimpleWriteValue`
  - the generated typed `OnCall` / `OnCallAsync` of the generated method states
  - `CoreNodeManager` and `ICoreNodeManager` (namespace 0 nodes belong to
    `ServerNodeManager`; there is no forward for `ImportNodesAsync`), the
    `IDiagnosticsNodeManager` and `IConfigurationNodeManager` interfaces
    (declare variables as `IServerNodeManager` or `var`), the
    `IMainNodeManagerFactory` members a factory implements, and the
    diagnostics hooks a `DiagnosticsNodeManager` subclass could override
    (`OnReadDiagnosticsArray`, `OnBeforeReadDiagnostics`)
  - the NodeManager lifecycle types that 2.1 made internal

## Diagnostic IDs

`UA0001` to `UA0031` are retired and are not reused. New rules start at
`UA0032`. Each diagnostic links to the matching section of the migration guide.

| ID | Reports | Code fix |
| --- | --- | --- |
| `UA0032` | a call of an obsolete `AsyncCustomNodeManager` address space helper (`AddPredefinedNodeAsync`, `AddNode`, `AddNodeAsync`, `CreateNodeAsync`, `DeleteNodeAsync`, `ReplacePredefinedInstanceSubtypeAsync`, ...). On .NET 5 and later the compiler reports it from the `[Obsolete]` attribute; on .NET Framework the analyzer does | rewrites the call to the `AddressSpace` editor call with the same model change behaviour |
| `UA0033` | an override of a removed activation virtual (`LoadPredefinedNodesAsync`, `CreateAddressSpaceAsync`, `AddBehaviourToPredefinedNodeAsync`, the registration observers) | moves a `LoadPredefinedNodesAsync` override that only returns its nodes into `DefineAddressSpace` |
| `UA0034` | a call of a removed helper that has no forwarder (`AddReverseReferencesAsync`, `AddExternalReference`, the activation `AddPredefinedNodeAsync` overloads, `IAsyncNodeManager.AddNode`, ...) | none |

Severities can be changed in `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.UA0032.severity = warning
```
