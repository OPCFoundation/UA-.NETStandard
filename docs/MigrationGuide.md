<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Migration Guide

Use this guide to migrate an application from the 2.0 line of the OPC UA
.NET Standard Stack to 2.1, which is in development on `master`.
Version-specific instructions live in the [`migrate/`](migrate/) subfolder.

The 2.0 line is maintained on `master20` and released from `release/2.0`.
Its complete migration guide, with every 2.0.x note and the older 1.x
migrations, is
[`docs/MigrationGuide.md` on `release/2.0`](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md).

## Contents

- [General principles](#general-principles)
- [Migrating from 2.0 to 2.1](#migrating-from-20-to-21)
- [Per-version migration index](#per-version-migration-index)
- [2.0 topics on release/2.0](#20-topics-on-release20)
- [Support](#support)

## General principles

Compatibility is documented per API and release in the
[version-specific migration guides](migrate/). Some replaced APIs retain
`[Obsolete]` forwarders; others are removed and require source changes.
Resolve obsolete warnings before upgrading, and work through the applicable
guides in order: first to the latest 2.0.x, then to 2.1. Removal timing is
specific to the API and release, not a universal grace period or SemVer
guarantee.
Consult the [Security Policy](../SECURITY.md) for maintained release lines.

> **Pro TIP.** Coming from 1.x? Point your favourite coding agent at the
> [`opcua-v20-migration`](../.agents/skills/opcua-v20-migration/SKILL.md)
> agent skill. It knows when to load which sub-doc and runs the
> migration-analyzer codefixer end-to-end.

Copilot CLI discovers the skill automatically inside a clone. To install it
for use in any repository:

```bash
copilot plugin marketplace add OPCFoundation/UA-.NETStandard
copilot plugin install opcua-v20-migration@opcua-dotnet
```

## Migrating from 2.0 to 2.1

Start from the latest 2.0.x release and fix its `[Obsolete]` warnings first.
In particular, the APIs deprecated in 2.0.3 (diagnostic `UA0031`, see
[`migrate/2.0.3/`](migrate/2.0.3/README.md)) are candidates for removal in a
later version.

Custom node managers need these changes. They are described in
[Changes in 2.1](migrate/2.0.3/node-managers.md#changes-in-21) and
[Changed factories](migrate/2.0.3/node-managers.md#changed-factories), and
they already ship in 2.0.3, so code that builds and runs against 2.0.3 is
ready for them:

- **Permission checks fail closed for client requests.** A node manager that
  returns a handle but no node or permission metadata for a node it serves
  must return metadata, or clients get `Bad_NodeIdUnknown` for that node.
- **Nullable lookups.** `IAsyncNodeManager.GetManagerHandleAsync` and
  `GetNodeMetadataAsync` return nullable results; overrides change their
  return types.
- **`AddNode` registers like `AddPredefinedNodeAsync`.** It assigns NodeIds
  and calls the new `OnPredefinedNodeAdded` hook; move work that must follow
  every registration into that hook.
- **Sample factories.** `MemoryBufferNodeManagerFactory` is asynchronous only,
  and `Quickstarts.Servers.Utils.NodeManagerFactories` was removed; use
  `Utils.AsyncNodeManagerFactories`.

The breaking changes on `master` so far are listed below.

### Server monitored items

The server `MonitoredItem` is now an abstract base with two sealed
implementations: `DataChangeMonitoredItem` and `EventMonitoredItem`. The
interfaces changed so that the server no longer tests the type of an item.
These changes are breaking for code that creates, subclasses, implements or
mocks server monitored items:

| Before (2.0) | After (2.1) |
| --- | --- |
| `new MonitoredItem(...)` | `MonitoredItem.Create(...)`, which picks the kind from the filter (an `EventFilter` creates an `EventMonitoredItem`), or the constructor of the sealed type. |
| Restore constructor of `MonitoredItem` | `MonitoredItem.Restore(server, nodeManager, handle, storedItem, timeProvider)`, which picks the kind from the stored type mask. |
| Subclass of `MonitoredItem` that overrides `QueueValue` or `QueueEvent` | Not supported: `MonitoredItem` constructors are `private protected` and the overrides are gone. Call the public `QueueValue`/`QueueEvent` of the item. |
| Obsolete `MonitoredItem` constructor overload that takes an `INodeManager` | Removed. Use `MonitoredItem.Create(...)`. |
| `EventMonitoredItem` constructor | Its parameters changed. Prefer `MonitoredItem.Create(...)`. |
| `MonitoredItemFactoryContext.CreatePushMonitoredItem()` returns `MonitoredItem` | Returns `DataChangeMonitoredItem`. |
| `IDataChangeMonitoredItem2`, `IInitialValueMonitoredItem` | Merged into `ISampledDataChangeMonitoredItem`. |
| `IReadySignalingMonitoredItem`, `IMonitoredItemTransferState` | Removed. Their members are internal or on `IMonitoredItem`. |
| `item is IEventMonitoredItem` and similar type tests | `item.EventItem` and `item.DataChangeItem`, which are `null` for the other kind. |
| `Publish` overloads per kind | One `IMonitoredItem.Publish` for both kinds. |
| `CanSendFilteredAlarm` | Internal. |
| `OnMonitoredItemAttachedAsync` / `OnMonitoredItemDetachedAsync` take `ISampledDataChangeMonitoredItem` | Take `IMonitoredItem`. |

Validation is stricter:

- The `DataChangeMonitoredItem` constructor throws `ArgumentException` for an
  `EventFilter`, and each restore constructor rejects a stored item of the
  other kind.
- `SamplingGroupManager` rejects items with an `EventFilter`. The service
  dispatcher already sent every `EventFilter` request to the event path, so
  only code that called it directly is affected.

Custom `IMonitoredItem` implementations and test mocks must implement the new
members of `IMonitoredItem`: the `EventItem` and `DataChangeItem` facets, the
lifecycle flags, the ready-signal methods and the unified `Publish`.

Node managers now release and adopt event items as well as data-change items
when the source of an item moves between node managers. Before, these paths
returned `Bad_NotSupported` for event items. That is why the attach and detach
hooks take `IMonitoredItem`. An override that only handles data-change items
uses `monitoredItem.DataChangeItem`:

```csharp
// 2.0
protected override ValueTask OnMonitoredItemAttachedAsync(
    ServerSystemContext context, NodeHandle handle,
    ISampledDataChangeMonitoredItem monitoredItem, CancellationToken ct)

// 2.1
protected override ValueTask OnMonitoredItemAttachedAsync(
    ServerSystemContext context, NodeHandle handle,
    IMonitoredItem monitoredItem, CancellationToken ct)
{
    if (monitoredItem.DataChangeItem is { } dataItem)
    {
        // connect dataItem to the source
    }
    return default;
}
```

When a change on `master` needs action from 2.0 users, add a section here
(or a sub-doc under `migrate/2.1/` once there are several) that names the
old API, the replacement, and the minimal code change.

## Per-version migration index

| From | To | Where to read |
| --- | --- | --- |
| `2.0.x` | `2.1` | [§ above](#migrating-from-20-to-21). |
| `2.0.2` | `2.0.3` | [`migrate/2.0.3/`](migrate/2.0.3/README.md) — deprecations: `[Obsolete]` warnings (`UA0031`) point at the replacement APIs. The PubSub, WoT connectivity and Boiler sample factories are now asynchronous only, so direct `Create(...)` calls must move to `CreateAsync(...)`. |
| `1.5.378` | `2.0.x` | [`migrate/2.0.x/`](migrate/2.0.x/README.md) — landing page and symptom-based thematic sub-doc index. The migration analyzer and the `opcua-v20-migration` skill use these documents. |
| `1.05.377` | `1.05.378` | [2.0 guide on `release/2.0`](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-from-105377-to-105378). |
| `1.04` | `1.05` | [2.0 guide on `release/2.0`](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-from-104-to-105). |

For an overview of what changed in 2.0, see
[What's New in 2.0](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/WhatsNewIn2.0.md)
on `release/2.0`.

## 2.0 topics on release/2.0

The cross-cutting 2.0 notes that used to be on this page moved to the
2.0 guide. Each row keeps its old anchor, so existing deep links (from
analyzer help links, `[Obsolete]` messages and other documents) land here
and lead on to the full text.

| Topic |
| --- |
| <a id="migrating-legacy-gds-certificate-requests"></a>[Migrating legacy GDS certificate requests](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-legacy-gds-certificate-requests) |
| <a id="migrating-custom-node-write-overrides"></a>[Migrating custom node write overrides](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-custom-node-write-overrides) |
| <a id="correcting-preview-onboarding-ticket-apis"></a>[Correcting preview onboarding ticket APIs](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#correcting-preview-onboarding-ticket-apis) |
| <a id="migrating-confirmation-enabled-configurationfile-providers"></a>[Migrating confirmation-enabled ConfigurationFile providers](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-confirmation-enabled-configurationfile-providers) |
| <a id="program-state-numbers-and-managed-execution"></a>[Program state numbers and managed execution](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#program-state-numbers-and-managed-execution) |
| <a id="empty-localizedtext-fields-in-20"></a>[Empty LocalizedText fields in 2.0](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#empty-localizedtext-fields-in-20) |
| <a id="migrating-code-that-used-the-exposed-diagnostics-locks"></a>[Migrating code that used the exposed diagnostics locks](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-used-the-exposed-diagnostics-locks) |
| <a id="why-there-is-no-obsolete-shim"></a>&nbsp;&nbsp;&nbsp;&nbsp;[Why there is no `[Obsolete]` shim](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#why-there-is-no-obsolete-shim) |
| <a id="migrating-code-that-used-ilocalnodedatalock"></a>[Migrating code that used ILocalNode.DataLock](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-used-ilocalnodedatalock) |
| <a id="migrating-code-that-used-basevariablevaluelock"></a>[Migrating code that used BaseVariableValue.Lock](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-used-basevariablevaluelock) |
| <a id="migrating-code-that-locked-on-a-nodestate-or-a-nodebrowser"></a>[Migrating code that locked on a NodeState or a NodeBrowser](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-locked-on-a-nodestate-or-a-nodebrowser) |
| <a id="migrating-code-that-used-applicationconfigurationpropertieslock"></a>[Migrating code that used ApplicationConfiguration.PropertiesLock](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-used-applicationconfigurationpropertieslock) |
| <a id="migrating-node-types-that-override-findchild-or-createchild"></a>[Migrating node types that override FindChild or CreateChild](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-node-types-that-override-findchild-or-createchild) |
| <a id="adopting-replica-consistent-nodeids"></a>[Adopting replica-consistent NodeIds](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#adopting-replica-consistent-nodeids) |
| <a id="session-user-identifiers-and-custom-operation-contexts"></a>[Session user identifiers and custom operation contexts](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#session-user-identifiers-and-custom-operation-contexts) |
| <a id="removed-members-on-isession"></a>[Removed members on ISession](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#removed-members-on-isession) |
| <a id="awaiting-custom-node-manager-cleanup"></a>[Awaiting custom node-manager cleanup](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#awaiting-custom-node-manager-cleanup) |
| <a id="migrating-custom-nodemanager-interfaces"></a>[Migrating custom NodeManager interfaces](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-custom-nodemanager-interfaces) |
| <a id="migrating-nodemanager-registration-and-runtime-creation"></a>[Migrating NodeManager registration and runtime creation](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-nodemanager-registration-and-runtime-creation) |
| <a id="migrating-synchronous-standardserver-startup-and-reload-hooks"></a>[Migrating synchronous StandardServer startup and reload hooks](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-synchronous-standardserver-startup-and-reload-hooks) |
| <a id="addpredefinednodeasync-registration-overload"></a>[AddPredefinedNodeAsync registration overload](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#addpredefinednodeasync-registration-overload) |
| <a id="migrating-code-that-called-iserverinternalset-mutators"></a>[Migrating code that called IServerInternal.Set* mutators](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-called-iserverinternalset-mutators) |
| <a id="migrating-iserverstartuptask-implementations-to-iservercontext"></a>[Migrating IServerStartupTask implementations to IServerContext](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-iserverstartuptask-implementations-to-iservercontext) |
| <a id="removed-members-on-iserverinternal"></a>[Removed members on IServerInternal](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#removed-members-on-iserverinternal) |
| <a id="migrating-servers-that-relied-on-unserved-history-advertisement"></a>[Migrating servers that relied on unserved history advertisement](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-servers-that-relied-on-unserved-history-advertisement) |
| <a id="migrating-custom-isessionmanager-implementations-to-shutdownasync"></a>[Migrating custom ISessionManager implementations to ShutdownAsync](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-custom-isessionmanager-implementations-to-shutdownasync) |
| <a id="configuring-distributed-address-space-storage"></a>[Configuring distributed address-space storage](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#configuring-distributed-address-space-storage) |
| <a id="configuring-redundancy-peer-status"></a>[Configuring redundancy peer status](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#configuring-redundancy-peer-status) |
| <a id="migrating-samplinggroupmanager-createmodify-overrides"></a>[Migrating SamplingGroupManager create/modify overrides](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-samplinggroupmanager-createmodify-overrides) |
| <a id="migrating-callers-of-the-synchronous-monitorednode2-notification-wrappers"></a>[Migrating callers of the synchronous MonitoredNode2 notification wrappers](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-callers-of-the-synchronous-monitorednode2-notification-wrappers) |
| <a id="migrating-condition-subclasses-to-asynchronous-state-setters"></a>[Migrating condition subclasses to asynchronous state setters](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-condition-subclasses-to-asynchronous-state-setters) |
| <a id="migrating-callers-of-the-securitypolicies-lookup-and-cryptography-statics"></a><a id="ua0029"></a>[Migrating callers of the SecurityPolicies lookup and cryptography statics](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-callers-of-the-securitypolicies-lookup-and-cryptography-statics) |
| <a id="migrating-code-that-drove-the-server-subscription-publish-pipeline"></a><a id="ua0030"></a>[Migrating code that drove the server subscription publish pipeline](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-code-that-drove-the-server-subscription-publish-pipeline) |
| <a id="migrating-channel-subclasses-that-guarded-state-with-datalock"></a>[Migrating channel subclasses that guarded state with DataLock](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-channel-subclasses-that-guarded-state-with-datalock) |
| <a id="transport-resource-limits"></a>[Transport resource limits](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#transport-resource-limits) |
| <a id="identity-token-secret-size-limits"></a>[Identity token secret size limits](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#identity-token-secret-size-limits) |
| <a id="migrating-channel-subclasses-that-override-handleincomingmessage"></a>[Migrating channel subclasses that override HandleIncomingMessage](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-channel-subclasses-that-override-handleincomingmessage) |
| <a id="migrating-custom-iuserdatabase-implementations"></a>[Migrating custom IUserDatabase implementations](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-custom-iuserdatabase-implementations) |
| <a id="reading-certificates-from-securechannelcontext"></a>[Reading certificates from SecureChannelContext](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#reading-certificates-from-securechannelcontext) |
| <a id="contentfilter-null-semantics-follow-opc-10000-4-10507"></a>[ContentFilter NULL semantics follow OPC 10000-4 1.05.07](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#contentfilter-null-semantics-follow-opc-10000-4-10507) |
| <a id="write-service-value-semantics-follow-opc-10000-3-and-opc-10000-4"></a>[Write service Value semantics follow OPC 10000-3 and OPC 10000-4](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#write-service-value-semantics-follow-opc-10000-3-and-opc-10000-4) |
| <a id="address-space-permissions-call-nodemanagement-and-locales-follow-opc-10000-3"></a>[Address space permissions, Call, NodeManagement and locales follow OPC 10000-3](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#address-space-permissions-call-nodemanagement-and-locales-follow-opc-10000-3) |
| <a id="hosted-servers-restrict-anonymous-sessions-to-read-only-access"></a>[Hosted servers restrict anonymous sessions to read-only access](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#hosted-servers-restrict-anonymous-sessions-to-read-only-access) |
| <a id="migrating-from-the-classic-subscription-fast-callbacks-and-defaultsubscription"></a>[Migrating from the classic subscription fast callbacks and DefaultSubscription](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-from-the-classic-subscription-fast-callbacks-and-defaultsubscription) |
| <a id="migrating-from-the-publishsequencenumberstoacknowledge-event"></a>[Migrating from the PublishSequenceNumbersToAcknowledge event](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-from-the-publishsequencenumberstoacknowledge-event) |
| <a id="event-subscription-overloads"></a>[Event subscription overloads](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#event-subscription-overloads) |
| <a id="master-node-manager-callback-and-lookup-overloads"></a>[Master node manager callback and lookup overloads](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#master-node-manager-callback-and-lookup-overloads) |
| <a id="xml-codec-options"></a>[XML codec options](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#xml-codec-options) |
| <a id="migrating-from-105377-to-105378"></a>[Migrating from 1.05.377 to 1.05.378](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-from-105377-to-105378) |
| <a id="asynchronous-as-default"></a>&nbsp;&nbsp;&nbsp;&nbsp;[Asynchronous as default](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#asynchronous-as-default) |
| <a id="observability"></a>&nbsp;&nbsp;&nbsp;&nbsp;[Observability](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#observability) |
| <a id="migrating-from-104-to-105"></a>[Migrating from 1.04 to 1.05](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md#migrating-from-104-to-105) |

## Support

For additional migration support:

- Review sample applications in the repository.
- Check unit tests for usage patterns.
- Use the
  [`OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer`](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer)
  package for 1.x code — 26 implemented analyzer rules through `UA0030` (excluding
  `UA0013`, `UA0016`, `UA0017`, and the shim-only `UA0029`) map across the
  [`migrate/2.0.x/`](migrate/2.0.x/README.md) guides and the
  [2.0 topics](#20-topics-on-release20); 14 rules apply safe edits via a code-fixer. `UA0029`
  is currently a runtime-shim/manual marker surfaced through `CS0618`, not an
  analyzer diagnostic.
- Open an issue on
  [OPCFoundation/UA-.NETStandard](https://github.com/OPCFoundation/UA-.NETStandard/issues).
