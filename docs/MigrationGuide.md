<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Migration Guide

Use this guide to upgrade an application from the 2.0 line of the OPC UA
.NET Standard Stack to 2.1, which is in development on `master`. It lists
each breaking change of 2.1, who it affects and what replaces the old API.
The detailed, version-specific notes live in the [`migrate/`](migrate/)
subfolder.

The 2.0 line is maintained on `master20` and released from `release/2.0`.
Its complete migration guide, with every 2.0.x note and the older 1.x
migrations, is
[`docs/MigrationGuide.md` on `release/2.0`](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md).

## Contents

- [General principles](#general-principles)
- [Companion release candidates](#companion-release-candidates)
- [Migrating from 2.0 to 2.1](#migrating-from-20-to-21)
  - [Before you start](#before-you-start)
  - [Breaking changes at a glance](#breaking-changes-at-a-glance)
  - [Removed obsolete API](#removed-obsolete-api)
  - [Kept for now](#kept-for-now)
  - [Custom certificate store types](#custom-certificate-store-types)
  - [Custom history continuation stores](#custom-history-continuation-stores)
  - [Client complex type loading](#client-complex-type-loading)
  - [One session type, one session manager](#one-session-type-one-session-manager)
  - [One subscription type, one subscription manager](#one-subscription-type-one-subscription-manager)
  - [Behaviour changes in 2.1](#behaviour-changes-in-21)
  - [Node manager service contract](#node-manager-service-contract)
  - [Variable value sources and method binding](#variable-value-sources-and-method-binding)
  - [One ServerNodeManager replaces the system node managers](#one-servernodemanager-replaces-the-system-node-managers)
  - [Custom handle lookup on the master node manager](#custom-handle-lookup-on-the-master-node-manager)
  - [Server monitored items](#server-monitored-items)
  - [Server components and reverse connect](#server-components-and-reverse-connect)
  - [Session callbacks of a published node manager generation](#session-callbacks-of-a-published-node-manager-generation)
  - [NodeManager lifecycle public surface in 2.1](#nodemanager-lifecycle-public-surface-in-21)
  - [Value-type ReadValueId and WriteValue in 2.1](#value-type-readvalueid-and-writevalue-in-21)
  - [Quickstarts alarm classes](#quickstarts-alarm-classes)
  - [Migration analyzer](#migration-analyzer)
- [Per-version migration index](#per-version-migration-index)
- [2.0 topics on release/2.0](#20-topics-on-release20)
- [Support](#support)

## Companion release candidates

The normal build uses the checked-in RC models below. Build the client, server,
and tools together; do not mix generated assemblies from earlier previews.

**Caller authentication:** Native [xRegistry writes](XRegistry.md#transport-security)
and [AI inference](AI.md) now require authenticated remote callers by default.
Configure user authentication and grant the required method permissions.
For isolated conformance hosts, `XRegistryServerOptions.AllowAnonymousWrite`
and `AIOptions.AllowAnonymousInference` opt in separately. Neither bypasses
the host's access policy. Custom `IServerAuthorizationPolicy` implementations
should handle `XRegistryWrite` and `AIInference` or defer to the supplied rule.

| Model | Source revision | Checked-in model |
|---|---|---|
| xRegistry 1.0.0 RC | Cloud Integration `13f3ce66df2b5544797a8ad7e7fc0b16c693cd90`, blob `9628cc7070241c3f567e6c599121d2352dc804f9` | [`Opc.Ua.XRegistry.NodeSet2.xml`](../src/Opc.Ua.XRegistry/Opc.Ua.XRegistry.NodeSet2.xml) |
| AI Model Management 0.7.0 | Metaverse `ae2cf440101f16209033e82c35196edb05451e6a` | [`Opc.Ua.AI.NodeSet2.xml`](../src/Opc.Ua.AI/Model/Opc.Ua.AI.NodeSet2.xml) |
| WoT Connectivity 1.1 | WoT `6d9d1af97816c60a9ddd0030afd70af4b8b42d20` | [NodeSet and allocation table](../src/Opc.Ua.WotCon/Design/) |
| OpenUSD Binding and Scene RC2 | Metaverse `ae2cf440101f16209033e82c35196edb05451e6a` | [NodeSets and allocation tables](../src/Opc.Ua.OpenUsd/Model/) |

Earlier prerelease xRegistry exports can advertise 1.0.0 while encoding different
fields under the same IDs. Mixed-edition wire interoperability is not claimed.
The RC retains event field NodeId `i=77` but its BrowseName is now `TxId`; update
event select clauses that use `CorrelationId`. Use the generated `OriginDataType`
instead of the earlier draft's `RegistryOriginDataType`. Rebind persisted
prerelease node selectors using the new model rather than reusing numeric IDs.

OpenUSD hosts must supply the scoped Registry mount, state store and admission
policies before publishing a stage closure. The old flat asset bootstrap does
not apply to this RC. The connector always verifies each downloaded asset
digest; remove any use of `RequireAssetDigests`. Terminal Robot Intent missions
provide failure and message in `MissionResultDataType`, not as standalone
`FinalResultData` children. Mission transitions use the model's condition
profile instead of a `ConditionEvaluator` override.

WoT Registry stores require schema 8 with collection-qualified identities.

In AI 0.7.0, `AIModelSnapshot.Publisher` replaces `PublisherId`: it is a string,
not a NodeId. `ImportedVersionId` replaces `SourceId` and identifies an exact
catalog Version, not a discovery endpoint. Use `AIClient.EnumerateSourcesAsync`
to discover endpoints instead of `AIModelClient.OpenSourceAsync`. The obsolete
members remain available for legacy servers. They never reinterpret a string
publisher as a NodeId or a catalog Version as a discovery endpoint.
The model upgrade does not grant training dispatch or asset publication authority.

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
> codefixer of the 2.0.x migration analyzer package end-to-end. Migrate to
> 2.0 with it before moving on to 2.1.

Copilot CLI discovers the skill automatically inside a clone. To install it
for use in any repository:

```bash
copilot plugin marketplace add OPCFoundation/UA-.NETStandard
copilot plugin install opcua-v20-migration@opcua-dotnet
```

## Migrating from 2.0 to 2.1

### Before you start

1. Upgrade to the latest 2.0.x release and fix its `[Obsolete]` warnings,
   including the node manager deprecations of 2.0.3 (diagnostic `UA0031`, see
   [`migrate/2.0.3/`](migrate/2.0.3/README.md)). 2.1 removes that API; see
   [Removed obsolete API](#removed-obsolete-api).
2. Make sure your custom node managers run on 2.0.3. These node manager
   changes already ship in 2.0.3, so code that builds and runs against 2.0.3
   is ready for them. They are described in
   [Behaviour changes for asynchronous node managers](migrate/2.0.3/node-managers.md#behaviour-changes-for-asynchronous-node-managers) and
   [Changed factories](migrate/2.0.3/node-managers.md#changed-factories):
   - **Permission checks fail closed for client requests.** A node manager
     that returns a handle but no node or permission metadata for a node it
     serves must return metadata, or clients get `Bad_NodeIdUnknown` for that
     node.
   - **Nullable lookups.** `IAsyncNodeManager.GetManagerHandleAsync` and
     `GetNodeMetadataAsync` return nullable results; overrides change their
     return types.
   - **`AddNode` registers like `AddPredefinedNodeAsync`.** It assigns NodeIds
     and calls the new `OnPredefinedNodeAdded` hook; move work that must
     follow every registration into that hook. In 2.1 `IAsyncNodeManager.AddNode`
     is removed; `AsyncCustomNodeManager.AddNode` and `AddPredefinedNodeAsync`
     remain as `[Obsolete]` forwarders (`UA0032`) to the address space editor
     (`AddressSpace.AddNode` / `AddNodeAsync`); see
     [Declarative address space build](migrate/2.1/node-managers.md#declarative-address-space-build-and-the-address-space-editor).
   - **Sample factories.** `MemoryBufferNodeManagerFactory` is asynchronous
     only, and `Quickstarts.Servers.Utils.NodeManagerFactories` was removed;
     use `Utils.AsyncNodeManagerFactories`.
3. Use the [table below](#breaking-changes-at-a-glance) to find the 2.1
   changes that apply to your code, and work through those sections.

### Breaking changes at a glance

Client-only applications are affected by the removal of the obsolete API, by
the classic-subscription and event filter [behaviour changes](#behaviour-changes-in-21) and by
the [value-type `ReadValueId` and `WriteValue`](#value-type-readvalueid-and-writevalue-in-21).
Every other row concerns servers.

| Change | You are affected if your code… | Read |
| --- | --- | --- |
| The API that 2.0.x marks `[Obsolete]` is removed | still has obsolete warnings against the latest 2.0.x | [Removed obsolete API](#removed-obsolete-api), [Behaviour changes](#behaviour-changes-in-21) |
| Node managers receive only their own operations, with typed `NodeHandle` handles | overrides `ReadAsync`, `WriteAsync`, `CallAsync`, the history or monitored-item service methods, implements `IAsyncNodeManager` directly, or uses `Processed` / `ReadValueId.Handle` | [Node manager service contract](#node-manager-service-contract) |
| A variable has one value source, a method one call binding | sets `OnSimpleReadValue`, `OnReadValue`, `OnWriteValue` (or their `…Async` forms), `OnCallMethod`, `OnCallMethod2[Async]`, or the generated `OnCall` / `OnCallAsync` of a method state | [Variable value sources and method binding](#variable-value-sources-and-method-binding) |
| Node managers describe their address space in `DefineAddressSpace` and edit it through `AddressSpace` | overrides `CreateAddressSpaceAsync`, `LoadPredefinedNodesAsync` or `AddBehaviourToPredefinedNodeAsync`, calls `AddPredefinedNodeAsync`, `AddNodeAsync`, `CreateNodeAsync` or `DeleteNodeAsync`, or implements `IPredefinedNodeSubtypeReplacer` | [Declarative address space build](migrate/2.1/node-managers.md#declarative-address-space-build-and-the-address-space-editor) |
| References to nodes of other node managers are declared in an `ExternalReferences` set | implements `IAsyncNodeManager` directly, overrides `AddReferencesAsync` of a node manager, mocks either, or calls `MasterNodeManager.CreateExternalReference` | [References across node managers](migrate/2.1/node-managers.md#references-across-node-managers) |
| Node managers receive an `INodeProviderContext` instead of `IServerInternal` | implements `IAsyncNodeManagerFactory`, constructs or derives from a node manager, or uses `manager.Server` | [Provider context](migrate/2.1/node-managers.md#provider-context) |
| One `ServerNodeManager` replaces `CoreNodeManager`, `DiagnosticsNodeManager` and `ConfigurationNodeManager` | subclasses or calls those managers, serves nodes in namespace 1 without registering it, or mocks `IServerInternal` | [One ServerNodeManager](#one-servernodemanager-replaces-the-system-node-managers) |
| A custom master handle lookup is an explicit opt-in | overrides `MasterNodeManager.GetManagerHandleAsync` | [Custom handle lookup](#custom-handle-lookup-on-the-master-node-manager) |
| The server `MonitoredItem` is split into data-change and event items | creates, subclasses, implements or mocks server monitored items, or overrides `OnMonitoredItemAttachedAsync` / `OnMonitoredItemDetachedAsync` | [Server monitored items](#server-monitored-items) |
| Server components resolve through `StandardServer.Services`; reverse connect is a component | overrides a `StandardServer.Create…` factory method, derives from `DependencyInjectionStandardServer` or `ReverseConnectServer`, or relies on the server disposing a session, subscription or role manager you registered | [Server components and reverse connect](#server-components-and-reverse-connect) |
| Session callbacks are bound per node manager generation | sets up per-session state in `SessionActivatedAsync` of a node manager that is added or reloaded at run time | [Session callbacks](#session-callbacks-of-a-published-node-manager-generation) |
| Most NodeManager lifecycle types are internal | uses `NodeManagerRegistration`, `INodeManagerCallbackLifecycle`, `NodeManagerDecisionContext` or the cleanup recovery types | [NodeManager lifecycle public surface](#nodemanager-lifecycle-public-surface-in-21) |
| `ReadValueId` and `WriteValue` are value types | treats them as references (`null` elements, mutating a list element or `ItemToMonitor.NodeId` in place), or reads `ParsedIndexRange` / `WriteValue.Handle` | [Value-type ReadValueId and WriteValue](#value-type-readvalueid-and-writevalue-in-21) |
| Custom certificate store types are `ICertificateStoreProvider` instances | registers a store type with `CertificateStoreType.RegisterCertificateStoreType`, or opens a custom store with `CertificateStoreIdentifier.OpenStore(telemetry)` | [Custom certificate store types](#custom-certificate-store-types) |
| History continuation point stores receive the `OperationContext`; the history members are asynchronous only; `IContinuationPointStore` mirrors Browse points only | implements `ISessionContinuationPoints` or `IContinuationPointStore`, uses `ContinuationPointKind` or `ContinuationPointEnvelope.Kind`, or calls `SaveHistoryContinuationPoint`, `RestoreHistoryContinuationPoint` or `HistorianDispatcher.ReleaseContinuationPoint` | [Custom history continuation stores](#custom-history-continuation-stores) |
| The server runs only `Session` objects created by a `SessionManager`; `ISession` and `ISessionManager` are read-only views | implements `ISession` or `ISessionManager`, derives from `Session`, overrides `SessionManager.CreateSession` or `RestoreSessionAsync`, or calls a mutating `ISession` member or a session service through `ISessionManager` | [One session type, one session manager](#one-session-type-one-session-manager) |
| The server runs only `Subscription` objects created by a `SubscriptionManager`; `ISubscription` and `ISubscriptionManager` are read-only views | implements `ISubscription` or `ISubscriptionManager`, overrides `SubscriptionManager.CreateSubscription` or `RestoreSubscriptionAsync`, calls a subscription service through `ISubscription` or `ISubscriptionManager`, or calls `IServerInternal.ConditionRefresh` | [One subscription type, one subscription manager](#one-subscription-type-one-subscription-manager) |
| The alarm classes of the `Quickstarts.Servers` package are replaced by the fluent alarm builder | uses the alarm holders, `AlarmHelpers`, `AlarmCheck`, `SourceController`, `SupportedAlarmConditionType` or `AlarmController` | [Quickstarts alarm classes](#quickstarts-alarm-classes) |
| The migration analyzer drops the 1.x rules | still migrates 1.x code | [Migration analyzer](#migration-analyzer) |

### Removed obsolete API

2.1 removes the API that 2.0.x marks `[Obsolete]`. Each row names the
replacement; the link leads to the 2.0 note that describes the migration.
Code that builds without obsolete warnings against the latest 2.0.x is not
affected, apart from the [behaviour changes](#behaviour-changes-in-21)
below.

| Area | Removed | Replacement | Read |
| --- | --- | --- | --- |
| Built-in types | `NodeId(string)`, `ExpandedNodeId(string)`, the `object` constructors, `NodeId.Create(object, …)`, `SetNamespaceIndex`, `Identifier` | `Parse`, typed constructors, `WithNamespaceIndex`, `TryGetValue<T>` / `IdentifierAsString` | [types](migrate/2.0.x/types.md#nodeidexpandednodeid) |
| Built-in types | `Variant(object)`, `Variant(object, TypeInfo)`, `Variant(Matrix)`, `Variant.Value`, public `Matrix` constructors, `TypeInfo.Construct(Variant)` | `Variant.From`, typed constructors, `MatrixOf<T>`, `TryGet…` / `AsBoxedObject`, `Variant.TypeInfo` | [types](migrate/2.0.x/types.md#variant-datavalue-and-extensionobject) |
| Built-in types | `DataValue(StatusCode[, …])`, `DataValue.Value`, `GetValue(Type)`, `GetValueOrDefault<T>()` | `DataValue.FromStatusCode`, `WrappedValue` | [types](migrate/2.0.x/types.md#datavalue) |
| Built-in types | `ExtensionObject(ExpandedNodeId, object)`, `ExtensionObject.Body` | Typed-body constructors, `TryGetAs…` | [types](migrate/2.0.x/types.md#obsoleted-apis-and-replacements) |
| Built-in types | `StatusCode.LookupSymbolicId`, `ServiceResult.LookupSymbolicId`, `ServiceResult(uint, …)`, `DiagnosticInfo` constructors without `ILogger` | `SymbolicId`, `StatusCode` constructors, `ILogger` overloads | [types](migrate/2.0.x/types.md#obsoleted-apis-and-replacements) |
| Encoders | `ServiceMessageContext()` constructors, `GlobalContext`, `ThreadContext`, `ApplicationConfiguration.CreateMessageContext(bool)`, `XmlDecoder.TreatWhitespaceOnlyStringsAsEmpty` | `ServiceMessageContext.Create(ITelemetryContext)`, `CreateEmpty()`, `CreateMessageContext()`, `XmlDecoderOptions` | [encoders](migrate/2.0.x/encoders.md#encoders-and-decoders), [XML codec options](#xml-codec-options) |
| Encoders | `ComplexTypeSystem` constructors without telemetry, `Load`, `NodeSet.Read` / `Write`, static `RegisterType(NodeId, …)`, `CoreUtils.CreateDataContractSerializer` (now internal) | Telemetry constructors, `LoadAsync`, `UANodeSet`, `RegisterType<T>`, `IEncodeable` | [encoders](migrate/2.0.x/encoders.md#complex-types) |
| Logging | `Utils.Trace*`, `Utils.Log*`, `TraceMask`, `Tracing`, `UseTraceEvent`, `SetLogLevel`, `SetLogger`, `SetTraceLog` / `SetTraceMask` / `SetTraceOutput`, `LoggerUtils.AsLogSafeString(X509Certificate2)` | `ITelemetryContext.CreateLogger` and `ILogger`, `Certificate.ToString()` | [telemetry](migrate/2.0.x/telemetry.md#replacing-the-static-logger-surface) |
| Time | `HiResClock` | `TimeProvider`, `DateTime.UtcNow`, `Environment.TickCount64` | [time](migrate/2.0.x/timeprovider.md) |
| Utilities | `Utils.ParseCertificateBlob` / `ParseCertificateChainBlob` without telemetry, `GetAbsoluteFilePath(…, throwOnError)`, `GetTimeZoneInfo`, `FindInstalledFile`, `GetFieldNames`, `GetDataMemberName`, `GetIdentifier`, `Attributes` / `DataTypes` / `ReferenceTypes.GetBrowseNames()` / `GetIdentifiers()` | Telemetry overloads, `TimeZoneDataType.Local`, `BrowseNames` / `Identifiers` | [telemetry](migrate/2.0.x/telemetry.md#removed-and-obsolete-utils-static-apis) |
| Certificates | `CertificateFactory.Create(…, useCache)`, `Create(bytes)`, `Load`, `CreateCertificate`, `CreateCertificateWith(PEM)PrivateKey`, `CreateSigningRequest`, `RevokeCertificate` | `Certificate.FromRawData`, `ICertificateFactory`, `ICertificateIssuer.RevokeCertificates` | [certificates](migrate/2.0.x/certificates.md#obsoleted-certificate-apis) |
| Certificates | `CertificateIdentifier.Find`, `CertificateStoreIdentifier.OpenStore()`, `CertificateTrustList.GetCertificates`, `X509Utils.GetApplicationUriFromCertificate`, `X509Utils.AddToStore`, `Nonce.SetMinNonceValue` | `FindAsync`, `OpenStore(ITelemetryContext)`, `GetCertificatesAsync`, `GetApplicationUrisFromCertificate`, `AddToStoreAsync`, `SecurityConfiguration.NonceLength` | [certificates](migrate/2.0.x/certificates.md#obsoleted-certificate-apis) |
| Configuration | `ApplicationConfiguration.Load` (5 overloads), `Validate`, `CalculateSecurityLevel(mode, policyUri)`, `ApplicationInstance()` / `ApplicationInstance(ApplicationConfiguration)`, `ApplicationInstance.Stop`, `AddSecurityConfiguration(string subjectName, …)`, `SecurityConfigurationManager()`, `FilterContext` constructors without telemetry, `ReverseConnectClient.MaxSessionCount` | `LoadAsync`, `ValidateAsync`, the `ILogger` overload, telemetry constructors, `StopAsync`, `AddSecurityConfiguration(ArrayOf<CertificateIdentifier>, …)`; `MaxSessionCount` was already ignored | [configuration](migrate/2.0.x/configuration.md#configuration) |
| Client | Sync `DiscoverServers` / `SelectEndpoint`, `DiscoveryClient.Create` and its sync service calls, `ConfiguredEndpoint.UpdateFromServer`, the generated sync and `Begin` / `End` service methods, `UaChannelBase.CreateUaBinaryChannel`, `IChannelBase`, `ISessionChannel` | `CoreClientUtils.*Async(ITelemetryContext, …)`, `DiscoveryClient.CreateAsync`, `UpdateFromServerAsync(ITelemetryContext, …)`, the generated `*Async` methods, `ClientChannelFactory.CreateChannelAsync` | [transport](migrate/2.0.x/transport-listener-async.md#what-changed) |
| Client | `Session(ISessionChannel, …)`, `DefaultSessionFactory()` and `Instance`, `AttachChannel` / `DetachChannel`, `ClientBase.InnerChannel` / `CloseChannel()`, `ClientChannelManager.RebindParticipant`, `UaSCBinaryChannel.OfflineLoadTokens` | `DefaultSessionFactory(ITelemetryContext)`, `IClientChannelManager.GetAsync`, `CloseAsync`, `IDiagnosticsChannelMutation.LoadTokensForOfflineDecode` | [sessions](migrate/2.0.x/sessions-subscriptions.md#managedsession-and-automatic-reconnection) |
| Client | `Browser(BrowserOptions)`, `Browser(Browser)`, `Browse`, `SessionReconnectHandler(bool, int)`, classic `Subscription()` / `MonitoredItem()`, `ReverseConnectManager()` and its sync members | Telemetry constructors, `BrowseAsync`, `StartServiceAsync`, `WaitForConnectionAsync` | [transport](migrate/2.0.x/transport-listener-async.md#reverseconnectmanagerregisterwaitingconnection) |
| Client | `DefaultSubscription`, `FastDataChangeCallback`, `FastEventCallback`, `FastKeepAliveCallback` | `new Subscription(telemetry) { … }`, `NotificationMessageHandler`, `PublishStatusChanged` | [Fast callbacks and DefaultSubscription](#migrating-from-the-classic-subscription-fast-callbacks-and-defaultsubscription) |
| Client | `PublishSequenceNumbersToAcknowledge` | `ManagedSessionOptions.AcknowledgementProvider` | [PublishSequenceNumbersToAcknowledge](#migrating-from-the-publishsequencenumberstoacknowledge-event) |
| Client | `ManagedSessionOptions.Identity` setter | `IdentityProvider`, `WithUserIdentity` | [identity](migrate/2.0.x/identity.md#managedsessionoptionsidentity--identityprovider) |
| Node managers | `CustomNodeManager2`, `INodeManager`, `INodeManager2`, `INodeManager3`, `IAsyncNodeManager.SyncNodeManager`, `SyncNodeManagerAdapter`, `ToSyncNodeManager`, `INodeManagerFactory`, `AsyncNodeManagerAdapter`, `ToAsyncNodeManager`, `AsAsync`, `AddSyncNodeManager`, `AddNodeManager(INodeManagerFactory)`, the sync factory members of `IStandardServer`, `FileSystemNodeManagerFactory.Create`, `ProgramNodeManagerFactory.Create` | `AsyncCustomNodeManager`, `IAsyncNodeManagerFactory`, `AddNodeManager(IAsyncNodeManagerFactory)`, `CreateAsync` | [node managers](migrate/2.0.3/node-managers.md#removed-in-21) |
| Node managers | The obsolete `IMasterNodeManager` / `MasterNodeManager` members and constructors, the obsolete `AsyncCustomNodeManager` overloads, `EventManager.ReportEvent`, `MonitoredNode.OnReportEvent` / `OnMonitoredNodeChanged`, the server `MonitoredItem` constructor | The asynchronous members, `AddressSpace.AddNodeAsync` (`AddPredefinedNodeAsync(node)` is an `[Obsolete]` forwarder in 2.1, `UA0032`), `SubscribeToEventsAsync(…, AllEventsRootChange)` | [Master node manager overloads](#master-node-manager-callback-and-lookup-overloads), [AddPredefinedNodeAsync](#addpredefinednodeasync-registration-overload), [address space editor](migrate/2.1/node-managers.md#declarative-address-space-build-and-the-address-space-editor), [event subscription](#event-subscription-overloads) |
| Server | `ServerBase` sync hooks and `GetServiceContract`, `StandardServer.RegisterWithDiscoveryServer`, `Lock`, `ShutDownDelay`, `GetStatus`, sync `OnConfigurationChanged`, `ServerInternalData.Status`, `TransferListenerChannel` | The `*Async` hooks, `OnConfigurationChangedAsync`, `CurrentState`, `TransferListenerChannelAsync` | [startup and reload hooks](#migrating-synchronous-standardserver-startup-and-reload-hooks) |
| Server | `ISessionManager.ImpersonateUser` and `ValidateSessionLessRequest` events and their argument types | `IUserTokenAuthenticator`, `AddSessionlessInvocation` | [identity](migrate/2.0.x/identity.md#sessionmanagerimpersonateuser--registry-authenticators), [session-less invocation](SessionlessInvocation.md) |
| Server | `OperationContext.SetStatusCode`, `RequestManager.RequestCompleted`, `ServerUtils.CreateDiagnosticInfo` (3 arguments), `AggregateCalculator` / `Aggregators.CreateStandardCalculator` without telemetry, two `AuditEvents` history overloads | `RequestLifetime.TryCancel`, disposing the `OperationContext`, the telemetry and `ILogger` overloads | [sessions](migrate/2.0.x/sessions-subscriptions.md#request-completion-is-owned-by-operationcontext) |
| Server | `ServerReverseConnectOptions.MaxSessionCount`, `ReverseConnectProperty(…, maxSessionCount, …)`, `AddReverseConnection(Uri, int, int, bool)` | `AddReverseConnection(Uri, int, bool)`; the configuration key is ignored | [transport](migrate/2.0.x/transport-listener-async.md#reverse-connect-configuration-providers) |
| GDS | `CertificateGroup()`, `GlobalDiscoverySampleServer` without telemetry, `BindToTicketStore` (2 arguments), client `RequestAccessTokenAsync`, `OnboardingClient` `ByteString` ticket overloads | Telemetry constructors, the validator overload, `StartRequestTokenAsync` + `FinishRequestTokenAsync`, the `ArrayOf<string>` overloads | [GDS client](migrate/2.0.x/sessions-subscriptions.md#removal-of-obsolete-gds-apis), [onboarding tickets](#correcting-preview-onboarding-ticket-apis) |
| PubSub | `IUaPubSubDataStore`, `DataStoreBackedPublishedDataSetSource`, `WithDataStore`, `JsonActionNetworkMessage` `Action` / `Parameters` / `RequestId` / `ResponseId` / `IsResponse` | `IPublishedDataSetSource`, `NetworkMessage.Messages` / `CorrelationData` | [PubSub](migrate/2.0.x/pubsub.md) |
| AutoID, generator | `AddAutoIdToMachinery`, generated `…Endpoint()` constructors, generated companion `StandardFields` | `AddAutoIdModel`, the telemetry constructors, `GetStandardFields(NamespaceTable)` | [source generation](migrate/2.0.x/source-generation.md) |
| Certificates | `CertificateStoreType.RegisterCertificateStoreType`, `GetCertificateStoreTypeByName`, `RegisteredStoreTypeNames`, `ICertificateStoreType` | `ICertificateStoreProvider`, registered through dependency injection, `CertificateManagerOptions.AddStoreProvider`, `ApplicationConfiguration.CertificateStoreProviders` or `ApplicationInstance.CertificateStoreProviders` | [Custom certificate store types](#custom-certificate-store-types) |
| Server | `ISessionContinuationPoints.SaveHistory`, `SaveHistoryAsync`, `RestoreHistory`, `RestoreHistoryAsync` without a context | The overloads that take the `OperationContext` first | [Custom history continuation stores](#custom-history-continuation-stores) |

The `[Obsolete]` on `Lock.EnterScope` in the pre-.NET 5 `System.Threading.Lock`
polyfill is gone as well. It was a warning about thread aborts on .NET
Framework, not a removal notice; the method's remarks now describe that
limit.

### Kept for now

This member stays `[Obsolete]` in 2.1 because a protocol still needs it:

| Member | Why it stays |
| --- | --- |
| GDS server `RequestAccessTokenAsync` (`IAccessTokenProvider`, `ICallerIdentityAccessTokenProvider`, `AuthorizationServiceManager`, `InMemoryAccessTokenProvider`) | The GDS serves the Part 12 `RequestAccessToken` method through it, so v1.04 clients keep working. |

### Custom certificate store types

The static store-type registry is gone. A custom store type is an
`ICertificateStoreProvider`: its `StoreTypeName` is the type a configuration
names, and `SupportsStorePath` claims the paths it handles. Give the provider
to whatever opens the stores:

- **Dependency injection.** Register it as an `ICertificateStoreProvider`
  service; a `CertificateManager` the container creates receives every
  registered provider.
- **A certificate manager you build.** Pass it to the `CertificateManager`
  constructor, or call `CertificateManagerOptions.AddStoreProvider` in
  `CertificateManagerFactory.Create`.
- **A configuration loaded or built without dependency injection.** Add it to
  `ApplicationInstance.CertificateStoreProviders` before you load or build the
  configuration, or pass it to the new
  `ApplicationConfiguration.LoadWithStoreProvidersAsync` methods. Validation opens the configured stores
  through it, and the `CertificateManager` the configuration creates on demand
  receives it in `ApplicationConfiguration.CertificateStoreProviders`.

`CertificateStoreIdentifier.OpenStore(ITelemetryContext)` and
`CertificateStoreIdentifier.CreateStore(string, ITelemetryContext)` now open
only the built-in `Directory` and `X509Store` types and throw
`ArgumentException` for any other type. To open a custom store from an
identifier, use the new `OpenStore(ITelemetryContext, ICertificateStoreResolver)`
overload with the application's `CertificateManager` as the resolver. The GDS
`CertificateGroup` takes the resolver as a constructor argument.

```csharp
// 2.0
CertificateStoreType.RegisterCertificateStoreType("Vault", new VaultStoreType());
using ICertificateStore store = identifier.OpenStore(telemetry);

// 2.1
application.CertificateStoreProviders.Add(new VaultStoreProvider()); // StoreTypeName => "Vault"
ApplicationConfiguration configuration = await application
    .LoadApplicationConfigurationAsync(silent: false);
using ICertificateStore? store = identifier.OpenStore(
    telemetry, configuration.CertificateManager as ICertificateStoreResolver);
```

The compatibility shim of the [migration analyzer](#migration-analyzer)
package restores `ICertificateStoreType` and wraps an existing implementation
with `ToCertificateStoreProvider("Vault")`, so a 2.0 store type plugs in
unchanged until you implement `ICertificateStoreProvider` directly.

### Custom history continuation stores

`ISessionContinuationPoints` passes the `OperationContext` of the HistoryRead
request to every history member: `SaveHistoryAsync(context, point, ct)` and
`RestoreHistoryAsync(context, token, ct)`. The context identifies the request,
the node manager callback and the resumed read. A custom store implements the
new signatures; a store that wraps the built-in store of a `Session` passes the
context on unchanged. Node managers call
`OperationContext.SaveHistoryContinuationPointAsync` and
`RestoreHistoryContinuationPointAsync`.

History continuation points are asynchronous only in 2.1. These synchronous
members are removed:

| Removed | Replacement |
| --- | --- |
| `ISessionContinuationPoints.SaveHistory(OperationContext, IHistoryContinuationPoint)` | `SaveHistoryAsync(OperationContext, IHistoryContinuationPoint, CancellationToken)` |
| `ISessionContinuationPoints.RestoreHistory(OperationContext, ByteString)` | `RestoreHistoryAsync(OperationContext, ByteString, CancellationToken)` |
| `OperationContext.SaveHistoryContinuationPoint(IHistoryContinuationPoint)` | `SaveHistoryContinuationPointAsync` |
| `OperationContext.RestoreHistoryContinuationPoint(ByteString)` | `RestoreHistoryContinuationPointAsync` |
| `HistorianDispatcher.ReleaseContinuationPoint(ServerSystemContext, HistoryReadValueId)` | `ReleaseContinuationPointAsync` |

The synchronous restore could not claim a portable point, one the session
persisted in its durable `IHistoryContinuationPointStore`: it returned `null`
where the asynchronous restore returned the point, and the synchronous release
reported a point another server had already taken as released. The
asynchronous members give one answer for every kind of point.
`ISessionContinuationPoints.ReleaseHistory` stays synchronous; it does not wait
for the durable store. When the durable save of a claimed point fails, the
built-in store keeps the point locally. A custom store has no local-only save,
so it gets one more `SaveHistoryAsync` call with the original point.

The compatibility shim of the [migration analyzer](#migration-analyzer)
package restores the 2.0.3 `OperationContext.SaveHistoryContinuationPoint`,
`RestoreHistoryContinuationPoint` and
`HistorianDispatcher.ReleaseContinuationPoint` as `[Obsolete]` members that
block on the asynchronous ones. The save and restore work both as extension
calls and in the static form
`HistoryContinuationPointExtensions.SaveHistoryContinuationPoint(context, point)`.
The 2.0.3 `ISessionContinuationPoints` history
members without a context were already `[Obsolete]` and are not restored.

HistoryRead continuation points have one store, `IHistoryContinuationPointStore`.
The identifier-only history records that `IContinuationPointStore` mirrored
could not resume a read on a standby, and no 2.1 path writes them, so
`IContinuationPointStore` now mirrors Browse continuation points only:

| Removed or changed | Replacement |
| --- | --- |
| `ContinuationPointKind` | None: every `ContinuationPointEnvelope` is a Browse envelope |
| `ContinuationPointEnvelope.Kind` | None |
| `IContinuationPointStore.RemoveContinuationPoint(NodeId, ContinuationPointKind, Guid)` | `RemoveContinuationPoint(NodeId, Guid)` |

A custom `IContinuationPointStore` drops the kind parameter. A store that keyed
records by kind can keep its Browse key. `SharedKeyValueSubscriptionStore`
keeps its record format and deletes the history-kind records of an earlier
version when it loads a session's records.

The dispatcher pins history points to their request and keeps the Part 4 §7.9
slot reservation of a resumed read when the session store is the built-in
store. In 2.0 a wrapper around it lost both. In 2.1 a wrapper keeps them when
it also implements `IDelegatingSessionContinuationPoints` and returns the store
it wraps from `InnerContinuationPoints`. The dispatcher opens its scopes on the
built-in store it reaches through that property and still makes every call
through the wrapper. A wrapper that exposes the store it wraps must keep every
history point in it, because a resumed read claims the client's point from the
built-in store before the node manager runs. A store that keeps points of its
own gets no request pinning or slot reservation.

A wrapper is installed by overriding `SessionManager.WrapContinuationPoints`,
which receives the built-in store of each new session and returns the store
that `ISession.ContinuationPoints` exposes. A store that does not lead to the
built-in store through `InnerContinuationPoints` is refused there, and the
session is not created. A custom `ISession` that returns a store of its own
is no longer supported (see
[One session type, one session manager](#one-session-type-one-session-manager)).

```csharp
public sealed class AuditingContinuationPoints(ISessionContinuationPoints inner)
    : IDelegatingSessionContinuationPoints
{
    public ISessionContinuationPoints InnerContinuationPoints => inner;

    public ValueTask SaveHistoryAsync(
        OperationContext context,
        IHistoryContinuationPoint point,
        CancellationToken cancellationToken = default)
    {
        // audit, then pass the call and its context on unchanged
        return inner.SaveHistoryAsync(context, point, cancellationToken);
    }

    // ... forward the other members the same way
}
```

### Client complex type loading

**Breaking change:** replace the client's boolean loading switch with a
[single session policy](ComplexTypes.md#lazy-complex-types-in-the-client). `AddManagedClient()`
now discovers types on demand instead of preloading the server's model. If a custom transport
cannot select a decoder context per request, the managed default is `Manual`. Choose `Full` if
your application needs the registered definitions on initial connection. After a server session
is recreated, `Full` restores subscriptions before reloading types in the background.

| Previous setting | Replacement |
|---|---|
| `WithLoadComplexTypes()` or `LoadComplexTypes = true` | `WithComplexTypes(ComplexTypeMode.Full)` |
| `WithLoadComplexTypes(false)` or `LoadComplexTypes = false` | `WithComplexTypes(ComplexTypeMode.Manual)` |
| Preview `WithLazyComplexTypes(ComplexTypeDelivery.Materialized)` | `WithComplexTypes()` or `WithComplexTypes(ComplexTypeMode.OnDemand)` |
| Preview `WithLazyComplexTypes(ComplexTypeDelivery.Explicit)` | `WithComplexTypes(ComplexTypeMode.Explicit)` |

For options and session factories use `ComplexTypes = new ClientComplexTypeOptions { Mode = ComplexTypeMode.Full }`.
Move any preview `LazyComplexTypeOptions` limits into that record when choosing `OnDemand` or `Explicit`.
In [configuration files](DependencyInjection.md#complex-types), replace the old `Session.LoadComplexTypes`
or `Session.LazyComplexTypes` keys with `Session.ComplexTypes.Mode` and the corresponding limits.
The client rejects the old keys rather than silently changing how it delivers values.
`AddClient()` and unconfigured standalone clients still use manual discovery.
The server setting `StandardServer.LoadComplexTypes` is unchanged.

### One session type, one session manager

In 2.1 the server runs every session through the `Session` that a
`SessionManager` created. The runtime keeps state that the public `ISession`
contract cannot express (authorization epochs, identity generations, the
close claim, EphemeralKey use, request-bound history continuation points), and
in 2.0 it served other `ISession` implementations with weaker guarantees.
2.1 drops that support:

- `Session` is `sealed` and its constructors are internal.
- An `ISession` that no `SessionManager` created is treated as an unknown
  session: it gets no notification authorization, its notifications and
  sampled reads are denied, and the server never claims it for closing.
- A session manager must derive from `SessionManager`.
  `AddSessionManager<TManager>` requires `TManager : SessionManager`, the
  factory overload and `ISessionManagerFactory.Create` return
  `SessionManager`, and a registered `ISessionManager` of another type fails
  server startup with `BadConfigurationError`.
- `ISession` is a read-only view for node managers, event handlers and
  diagnostics. It keeps `Id`, `SessionName`, `EndpointDescription`,
  `SecureChannelId`, `ClientApplicationUri`, `ClientCertificate`,
  `ServerCertificate`, `Identity`, `EffectiveIdentity`, `IdentityToken`,
  `Activated`, `IsClosing`, `HasExpired`, `ClientLastContactTime`,
  `PreferredLocales`, `ReadDiagnostics` and `ContinuationPoints`. The members
  that change a session or take part in authorizing it are internal to
  `Session`: `InitializeAsync`, `Activate`, `CloseAsync`,
  `ValidateBeforeActivateAsync`, `ValidateRequest`, `ValidateDiagnosticInfo`,
  `MarkIdentityStale`, `RefreshEffectiveIdentity`,
  `TryRefreshEffectiveIdentity`, `CaptureIdentityRefreshSnapshot`,
  `IsIdentityStale`, `UpdateDiagnostics`, `UpdateLocaleIds`,
  `SetUserTokenSecurityPolicy`, `GetNewEphemeralKey`, `IsSecureChannelValid`,
  `ClientNonce` and `LastContactTickCount`. `ISession` no longer extends
  `IDisposable`; the session manager disposes the sessions it created.
- `ISessionManager` is the view that node managers and hosts read: the
  sessions (`GetSessions`, `GetSession`), the five session events and
  `RaiseSessionDiagnosticsChangedEvent`. The session services
  (`CreateSessionAsync`, `ActivateSessionAsync`, `CloseSessionAsync`,
  `ValidateRequestAsync`), `StartupAsync`, `ShutdownAsync` and
  `ClearAuthenticationLockouts` are members of `SessionManager` only, and
  `ISessionManager` no longer extends `IDisposable`.
  `CreateSessionResult.Session` is a `Session`.
- To let a role change reach the sessions, use the role manager
  (`IRoleManager.RoleConfigurationChanged`) instead of calling
  `MarkIdentityStale`; the session manager marks its sessions stale.

| 2.0 | 2.1 |
| --- | --- |
| `override ISession CreateSession(context, server, …, maxContinuationPoints)` (15 parameters) | `override SessionCreationParameters ConfigureNewSession(SessionCreationParameters parameters)`, returning `parameters with { … }` |
| Setting `Session.RequestedId` or the original server certificate after `CreateSession` | `SessionCreationParameters.RequestedId` and `OriginalServerCertificate` |
| `override ValueTask<ISession?> RestoreSessionAsync(…)` | `override ValueTask<Session?> RestoreSessionAsync(…)`; build the session with the protected `CreateSession(SessionCreationParameters)` and return it uninitialized; the manager initializes it before admitting it |
| A custom `ISession` whose `ContinuationPoints` wraps the built-in store | `override ISessionContinuationPoints WrapContinuationPoints(ISession session, ISessionContinuationPoints continuationPoints)` |
| Deriving from `Session` to override `ValidateRequest`, `ValidateDiagnosticInfo`, `GetNewEphemeralKey`, `SetUserTokenSecurityPolicy` or `IsSecureChannelValid` | the admission hooks of `SessionManager` (`ValidateSessionRequestAdmissionAsync`, `AdmitActivationAsync`, `ReevaluateIdentityIfStale`) |
| A custom `ISessionManager` | a class that derives from `SessionManager` |

```csharp
public sealed class ReplicaSessionManager(
    IServerInternal server, ApplicationConfiguration configuration)
    : SessionManager(server, configuration)
{
    protected override SessionCreationParameters ConfigureNewSession(
        SessionCreationParameters parameters)
    {
        // a SessionId that is unique across the replicas of the server set
        return parameters with { RequestedId = new NodeId(Guid.NewGuid(), 2) };
    }
}
```

### One subscription type, one subscription manager

In 2.1 the server runs every subscription through the `Subscription` that a
`SubscriptionManager` created, as it does for sessions. The publish pipeline
drives subscriptions through an internal contract, so in 2.0 an
`ISubscription` of another type was already refused at creation, and a
custom `ISubscriptionManager` lost the server-wide EventId admission. 2.1
makes that explicit and narrows the public interfaces to read-only views:

- `Subscription` is `sealed`; its constructors and `RestoreAsync` are
  internal. The protected virtual `SubscriptionManager.CreateSubscription`
  is removed; revise the parameters of new subscriptions with
  `CalculatePublishingInterval`, `CalculateKeepAliveCount`,
  `CalculateLifetimeCount` and `CalculateMaxNotificationsPerPublish`.
  `SubscriptionManager.RestoreSubscriptionAsync` returns
  `ValueTask<Subscription>`: an override can refuse a stored subscription by
  throwing, or observe the result of the base implementation.
- A subscription manager must derive from `SubscriptionManager`.
  `AddSubscriptionManager<TManager>` requires `TManager : SubscriptionManager`,
  the factory overload returns `SubscriptionManager`, and a registered
  `ISubscriptionManager` of another type (also through
  `AddComponent<ISubscriptionManager>`) fails server startup with
  `BadConfigurationError`. `EventManager.SupportsEventIdentityAdmission` is
  `true` for classes that derive from `SubscriptionManager`.
- `ISubscription` is a read-only view for node managers, monitored items,
  event handlers and diagnostics. It keeps `Session`, `EffectiveIdentity`,
  `Id`, `SessionId`, `MonitoredItemCount`, `Priority`, `PublishingInterval`,
  `IsDurable`, `IsDeleted`, `ReadDiagnostics`, `Diagnostics` and
  `GetMonitoredItems`. These members are internal to `Subscription`:
  `UpdateDiagnostics`, `Modify`, `SetPublishingMode`,
  `SetMonitoringModeAsync`, `CreateMonitoredItemsAsync`,
  `ModifyMonitoredItemsAsync`, `DeleteMonitoredItemsAsync`, `SetTriggering`,
  `SetSubscriptionDurable`, `ResendData`, `Republish`, `DeleteAsync`,
  `ConditionRefreshAsync`, `ConditionRefresh2Async`,
  `ValidateConditionRefresh`, `ValidateConditionRefresh2`,
  `IsTransferIdentityCompatible` and `ToStorableSubscription`.
  `ISubscription` no longer extends `IDisposable`; the subscription manager
  disposes the subscriptions it created.
- `ISubscriptionManager` keeps `SubscriptionCreated`, `SubscriptionDeleted`,
  `GetSubscriptions` and `TryGetSubscription`. The subscription and
  monitored item services (`CreateSubscriptionAsync`,
  `ModifySubscription`, `SetPublishingMode`, `SetSubscriptionDurable`,
  `TransferSubscriptionsAsync`, `DeleteSubscriptionsAsync`,
  `DeleteSubscriptionAsync`, `PublishAsync`, `Republish`, `SetTriggering`,
  `CreateMonitoredItemsAsync`, `ModifyMonitoredItemsAsync`,
  `DeleteMonitoredItemsAsync`, `SetMonitoringModeAsync`, `ConditionRefresh`,
  `ConditionRefresh2`), `SessionClosingAsync`, `StartupAsync`,
  `ShutdownAsync`, `StoreSubscriptionsAsync` and `RestoreSubscriptionsAsync`
  are members of `SubscriptionManager` only, and `ISubscriptionManager` no
  longer extends `IDisposable`.
- `IServerInternal.ConditionRefresh` and `ConditionRefresh2` (and the
  `ServerInternalData` methods) are removed.

| 2.0 | 2.1 |
| --- | --- |
| `server.SubscriptionManager.CreateSubscriptionAsync(…)` and the other services through `ISubscriptionManager` | the same member on `SubscriptionManager`; a host that holds the view casts it, a server resolves it once at startup |
| `server.ConditionRefresh(context, subscriptionId)` / `ConditionRefresh2(…)` on `IServerInternal` | `SubscriptionManager.ConditionRefresh(context, subscriptionId)` / `ConditionRefresh2(…)` |
| `subscription.ResendData(context)`, `Republish(…)`, `Modify(…)` or another service on `ISubscription` | the matching subscription service of `SubscriptionManager` (`ModifySubscription`, `Republish`, …); ResendData is the `ResendData` method of the Server object |
| `override ISubscription CreateSubscription(…)` | the `Calculate*` overrides of `SubscriptionManager`; a subscription is always a `Subscription` |
| `override ValueTask<ISubscription> RestoreSubscriptionAsync(…)` | `override ValueTask<Subscription> RestoreSubscriptionAsync(…)` |
| A custom `ISubscriptionManager` | a class that derives from `SubscriptionManager` |
| `using` / `Dispose()` on an `ISubscription` or `ISubscriptionManager` | nothing: the manager disposes its subscriptions, and the server disposes the manager it created |

### Behaviour changes in 2.1

These changes come with the removals above and can affect code that already
uses the replacements:

- **Server identity.** A user identity token that no registered
  `IUserTokenAuthenticator` handles is rejected; only anonymous tokens are
  accepted without one. There is no `ImpersonateUser` fallback.
- **Session-less requests** are served only after
  `AddSessionlessInvocation`; otherwise the server returns
  `Bad_ServiceUnsupported` or `Bad_SessionIdInvalid`. See
  [Session-less invocation](SessionlessInvocation.md).
- **WSS OpenAPI bearer offers.** Custom authentication handlers must
  implement `IWssBearerTokenHandler` and report the validated token's
  expiry. A saved `access_token` alone no longer qualifies.
  Built-in JWT bearer handlers need no changes. If the listener uses a
  custom `IHttpContextAccessor`, implement or register `IWssRequestContextIsolation`
  so callbacks can see the isolated request. Otherwise the listener refuses
  bearer upgrades. To pass trusted items to validation, call
  `CaptureWssPreAuthenticationItem` before authentication; request items
  are not imported automatically. Custom handlers using the default
  identity mapper must supply a consistent, non-local `Claim.Issuer`
  for identity and permission claims, even without an `iss` claim. Supply
  a stable subject or name, or configure `SubjectClaim` to identify the user.
  The listener returns HTTP 403 if the mapper returns no identity or an
  anonymous one. Claims transformations must preserve a stable subject
  and the actual issuer of identity and permission claims. Do not assign
  the token issuer to locally created grants.
  In isolated callbacks, use `ITlsHandshakeFeature.NegotiatedCipherSuite`;
  the obsolete algorithm and strength properties throw `NotSupportedException`.
  See [Web API](WebApi.md).
- **WSS OpenAPI protocol selection.** The client now fails with
  `BadNotConnected` if the server selects no subprotocol or one the client
  did not offer. Configure the server to select an offered protocol.
  If an existing client offers both `opcua+openapi` and a bearer companion,
  selecting OpenAPI now requires validation of that companion regardless
  of offer order. Plain OpenAPI is not an unauthenticated fallback. Use
  TLS (`wss://`), enable a bearer validation scheme on the listener and
  supply a valid token. Clients that intend to use header authentication
  alone must omit the companion. Use
  `WebApiClientOptions.OfferWssBearerAsCompanion` only with servers that
  validate the token when selecting plain `opcua+openapi`.
- **Data encoding.** The server ignores the `dataEncoding` of Read, HistoryRead
  and CreateMonitoredItems, as Part 4 5.11.3.2 and 7.28 (1.05.07) require. It
  returns structures in the encoding of the message and no longer returns
  `Bad_DataEncodingInvalid` or `Bad_DataEncodingUnsupported` for this parameter.
  Node managers and value sources always receive a null data encoding from these
  services. `ReadValueId.Validate` no longer checks it.
- **Classic subscriptions.** `PublishStatusChanged` is also raised for
  publish responses that carry only a keep-alive. Code that copied
  `DefaultSubscription` now sets its own values; the samples use a 1000 ms
  publishing interval, keep-alive count 10, lifetime count 1000, 255 priority
  and publishing enabled. Acknowledgements are no longer deferred by an event.
- **Node managers.** An `IAsyncNodeManager` that does not implement
  `IAllEventsSubscriptionAsyncNodeManager` receives no all-events
  subscription (the call returns Good). Asynchronous factories reserve their
  namespaces in registration order, as described in
  [Changed factories](migrate/2.0.3/node-managers.md#changed-factories).
  The runtime identifies a node manager by its instance. A custom
  `IAsyncNodeManager` that wraps another manager no longer shares that
  manager's generation, cleanup or monitored-item ownership through
  `SyncNodeManager`; it is a separate manager.
- **History page limits.** Modified and processed HistoryReads are paged to the
  message size limit, as raw reads are. A custom historian provider should
  honor the new `PageLimit` of `HistorianModifiedReadRequest` and
  `HistorianProcessedReadRequest`; `MaxValues` keeps its meaning. Without it,
  pages that exceed the limit are refused, as before. See
  [Modified history](HistoricalAccess.md#modified-history).
- **Event delivery.** `EventManager.ReportEventAsync` and
  `AsyncCustomNodeManager.ConditionRefreshAsync` deliver through the same
  engine as an event reported on a notifier, so they apply the same checks.
  An audit event needs auditing on and a confidential channel (SignAndEncrypt,
  HTTPS or WSS). A session that no `SessionManager` created gets no event.
  The notifier's `AccessRestrictions` apply, as does `ReceiveEvents` on the
  EventType and the SourceNode. For an item bound to a notifier, that
  notifier's node manager checks the role permissions. The `nodeManager`
  argument of `ReportEventAsync` checks only items that monitor no notifier.
- **File system storage limits.** A mounted or bound file system now limits
  the size of a file (256 MiB), its total size (1 GiB) and its number of
  entries (10,000). Set `MaxFileSize`, `MaxTotalBytes` and
  `MaxTotalEntries` for larger mounts, or zero for no limit. See
  [File System Client](FileSystemClient.md). To configure a mount, use
  `AddFileSystem(provider, configure)`; a `FileSystemNodeManagerFactory` that
  replaces the registered one in the service collection is no longer used.
- **Nonce length.** The process-wide minimum nonce length is fixed at 32
  bytes; set `SecurityConfiguration.NonceLength` per application instead.
- **CRL issuer checks.** Before calling `X509CRL.IsRevoked(certificate)`,
  use `X509Utils.CompareDistinguishedName` to filter CRLs by
  `crl.IssuerName` and `certificate.IssuerName`. A mismatch now raises
  `CryptographicException`, and a null certificate raises
  `ArgumentNullException`. Pass the certificate's actual issuer to
  `ICertificateStore.IsRevokedAsync(issuer, certificate)`. A store that
  checks a CRL for the wrong issuer can propagate `CryptographicException`.
- **Revoked serial numbers.** `CrlBuilder.AddRevokedSerialNumbers` now
  treats each entry as an unsigned, big-endian hexadecimal number. Use a
  non-empty string with an even number of ASCII hex digits in either case,
  without prefixes or separators. A null entry raises `ArgumentException`
  and malformed input raises `FormatException`. The builder validates the
  whole array before adding any entries. It converts hex digits to uppercase
  and removes redundant leading zero bytes (`0000` becomes `00`). If the
  high bit is set, it prefixes `00`. For example, `8102` previously encoded
  a negative serial and now encodes positive `008102`. To preserve a legacy
  negative serial, pass the certificate to `CrlBuilder.AddRevokedCertificate`.
- **History deletes without data.** A `DeleteRawModifiedDetails` update that
  finds nothing in the time range returns `Bad_NoData` instead of
  `Good_NoData`, for raw and modified entries (Part 11 6.9.5.2 and 6.9.5.3).
  `HistoryClient.DeleteRawAsync` returns that status; treat it as success if an
  already empty range is acceptable. A `DeleteEventDetails` update that matches
  no event reports `Bad_NoData` for the node instead of `Bad_NoEntryExists`; the
  result of each event id stays `Bad_NoEntryExists`. A custom
  `IHistorianDataProvider.DeleteRawAsync` should return `Bad_NoData` as well.
- **Event queue memory.** The events queued for monitored items are limited to
  64 MB per subscription and 512 MB for the server
  (`ServerConfiguration.MaxEventQueueMemoryPerSubscription` and
  `MaxEventQueueMemory`, `0` for no limit). Beyond that, events are discarded
  and reported as an event queue overflow, even when a queue holds fewer events
  than its revised queue size. Durable subscriptions are not limited. See
  [Server scalability](ServerScalability.md#configuration).
- **Certificate downloads.** The certificate validator downloads missing issuer
  certificates only if `CertificateValidationOptions.AllowCertificateDownload` is
  `true`. This default now applies on .NET Framework as well. On .NET 10 and
  later, HTTPS and WSS connections checked by the OPC UA certificate validator do
  not download them during the TLS handshake either, regardless of that option.
  Configure TLS peers to send their intermediate certificates, or add them to the
  issuer store of the application or to a certificate store of the operating
  system. See [Transports](Transports.md#security-configuration).
- **Event filters of monitored items.** CreateMonitoredItems and
  ModifyMonitoredItems answer an invalid `EventFilter` with
  `Bad_MonitoredItemFilterInvalid` instead of `Bad_EventFilterInvalid`
  (Part 4 5.13.2.4 and 5.13.3.4). This covers a filter without a valid select
  clause, with an invalid where clause or with too many select clauses, and a
  modification that replaces the event filter with none or with another filter
  type. A client that checks for `Bad_EventFilterInvalid` has to check for both
  codes while it talks to older servers. `EventFilter.Validate`, HistoryRead and
  HistoryUpdate keep `Bad_EventFilterInvalid`.
- **Index ranges on scalar event fields.** The server rejects a select clause
  with an `IndexRange` when the declared event field is never an array (Part 4
  7.22.3), for example `Severity` with `0`, and reports `Bad_TypeMismatch` in
  `EventFilterResult.SelectClauseResults`. Such a clause was accepted before and
  always returned a null field. `String` and `ByteString` fields count as
  arrays. A field that can hold an array, an unknown event type and an unknown
  browse path are still accepted.
- **XML decoder.** `XmlDecoder.Options` is fixed at construction.
- **JSON.** `NodeId`, `ExpandedNodeId`, `ExtensionObject` and `Variant` no longer
  carry a `[JsonConstructor]`: it was on the removed `object` constructors.
  `System.Text.Json` could not round-trip these types before either (it threw
  on deserialization or lost the value); it now returns default values. Use the
  stack's `JsonEncoder` / `JsonDecoder`, or a custom converter.
- **Malformed values.** A `Variant` whose payload does not match its
  `TypeInfo`, and an `ExtensionObject` with a body but no type id, can no
  longer be built through the public API.
- **WoT values with unknown namespaces.** A value, action output or event that a
  WoT Connectivity server receives from a device no longer adds namespace or
  server URIs to the tables of the server. A read or observed value that needs an
  unknown URI is `BadNodeIdInvalid`, an action fails with that status, and a field
  of a re-emitted event has it. A forwarded event (`TransparentForwarding`) is
  rejected. The namespaces that the forms of a Thing Description name are known.
  Declare all others that a device uses in the Thing Description,
  see [namespaces of device values](WotBindings.md#property-observation-and-contextual-values).
  `WotBindingValueMapper.Translate` ignores `allowNamespaceGrowth`; the overload
  that has it is obsolete.
- **Event identities of projected events.** Projected WoT events no longer use
  `EventIdentityAdmissionOptions.MaxEventIdentities`. They have the separate limit
  `MaxProjectedEventIdentities` (default 65,536), which the event declarations
  share equally.

### Node manager service contract

Service dispatch routes each operation once to the node manager that owns it.
The service methods of `IAsyncNodeManager` and `AsyncCustomNodeManager`
(`ReadAsync`, `WriteAsync`, `CallAsync`, `HistoryReadAsync`,
`HistoryUpdateAsync` and the monitored-item methods) receive only that
manager's operations as `ReadOnlyMemory<…Operation>`, and the `Processed`
claim flag and `ReadValueId.Handle` are removed from the request types.
Node manager handles are typed as `NodeHandle` instead of `object`.
Managers that only override per-node hooks usually need no change. See
[Node managers in 2.1](migrate/2.1/node-managers.md).

The dispatcher now checks permissions before it calls a manager, routes a
Call by its `ObjectId` (a manager no longer sees calls on objects that another
manager owns, such as `Server`), and runs the managers of one request
concurrently. See
[Behaviour changes](migrate/2.1/node-managers.md#behaviour-changes).

### Variable value sources and method binding

A variable has exactly one value source, and a method exactly one call
binding. The overlapping 2.0 callback slots are removed without shims:

- **Values.** `OnSimpleReadValue`, `OnSimpleWriteValue`, `OnReadValue`,
  `OnWriteValue` and their `…Async` forms are replaced by
  `BaseVariableState.ValueSource`: `VariableValueSource.Stored` (the
  default), `VariableValueSource.Callback(read, write)` /
  `CallbackValueSource`, or `VariableValueSource.External(provider, address)`,
  which batches all reads of a request for one device or PLC.
- **Methods.** `OnCallMethod`, `OnCallMethod2`, `OnCallMethod2Async` and
  `OnCallMethodWithResultAsync` are replaced by `MethodState.OnCall`, a
  `MethodCallHandler`. Bind synchronous code with `MethodCall.FromSync`.
- **Generated method states.** The synchronous `OnCall` with `ref` outputs
  and `OnCallAsync` are replaced by one typed asynchronous `OnCall` that
  returns its outputs in an `XMethodStateResult`. This affects every server
  that binds methods of a source-generated model.
- **Callback context.** Value and method callbacks receive a
  `NodeCallbackContext` instead of an `ISystemContext`. It carries the
  cancellation token, the session, the user identity and the server.
- **Attribute middleware.** Cross-cutting checks no longer need a value slot
  or an override: add an `AttributeMiddleware` to a node or a node manager
  with `UseMiddleware`. The AnalogItem InstrumentRange check is now
  `InstrumentRangeMiddleware`.

Fluent API code (`OnRead`, `OnWrite`, `OnCall`, `OnCallWithResult` on the
node builders) compiles unchanged.

```csharp
// 2.0
temperature.OnSimpleReadValue = (ISystemContext context, NodeState node, ref Variant value) =>
{
    value = Variant.From(m_sensor.Temperature);
    return ServiceResult.Good;
};
reset.OnCallMethod2Async = async (context, method, objectId, inputs, outputs, ct) =>
{
    await m_device.ResetAsync(ct);
    return ServiceResult.Good;
};

// 2.1
temperature.ValueSource = VariableValueSource.Callback(
    (NodeCallbackContext context, BaseVariableState variable, ref Variant value) =>
    {
        value = Variant.From(m_sensor.Temperature);
        return ServiceResult.Good;
    });
reset.OnCall = async (context, call) =>
{
    await m_device.ResetAsync(context.CancellationToken);
    return ServiceResult.Good;
};
```

The full slot-by-slot mapping, the generated `OnCall` shape and the behaviour
changes (Call routing by `ObjectId`, replaceable built-in condition and
program bindings, undeclared output arguments) are in
[Value sources and method binding](migrate/2.1/node-managers.md#value-sources-and-method-binding)
and [Behaviour changes](migrate/2.1/node-managers.md#behaviour-changes).

<a id="migrating-code-that-used-the-core-diagnostics-and-configuration-node-managers"></a>

### One ServerNodeManager replaces the system node managers

The built-in address space is no longer split across three system node
managers. `CoreNodeManager`, `DiagnosticsNodeManager` and
`ConfigurationNodeManager` (with `ICoreNodeManager`,
`IDiagnosticsNodeManager` and `IConfigurationNodeManager`) are removed.
The [migration shim](#migration-analyzer) restores `DiagnosticsNodeManager`
and `ConfigurationNodeManager` as obsolete subclasses of `ServerNodeManager`,
the accessors that returned them and the members of their interfaces, as
forwards to the services below. The `MasterNodeManager` now hosts exactly one system manager,
`ServerNodeManager` (`IServerNodeManager`), which owns namespace 0 and the
server's diagnostics namespace. The server features it used to implement
directly are typed services reached through its properties:

| Service | Interface | Concrete class | Reached through |
| --- | --- | --- | --- |
| Server, session and subscription diagnostics | `IServerDiagnostics` | `ServerDiagnosticsService` | `IServerNodeManager.Diagnostics`, `IServerInternal.Diagnostics` |
| Aggregates, modelling rules, conformance units, history capabilities, Server `EventNotifier` | `IServerCapabilitiesRegistry` | `ServerCapabilitiesService` | `IServerNodeManager.Capabilities`, `IServerInternal.Capabilities` |
| Part 12 `ServerConfiguration` / push management | `IServerConfigurationService` | `ServerConfigurationService` | `IServerNodeManager.ServerConfiguration`, `IServerInternal.ServerConfiguration` (null without push configuration) |
| `Server/Namespaces` metadata and default permissions | `INamespaceMetadataService` | `NamespaceMetadataService` | `IServerNodeManager.NamespaceMetadata`, `IServerInternal.NamespaceMetadata` |

The services are not node managers. Replace the old names as follows:

| Was | Now |
| --- | --- |
| `CoreNodeManager`, `ICoreNodeManager` | removed; `ServerNodeManager` owns every namespace 0 node |
| `ICoreNodeManager.ImportNodesAsync` | add references to namespace 0 nodes through `MasterNodeManager.AddReferencesAsync`; add nodes through the owning manager's editor, `AddressSpace.AddNodeAsync` |
| `DiagnosticsNodeManager`, `ConfigurationNodeManager` (class, base class of a subclass) | `ServerNodeManager` (same constructors as the former `DiagnosticsNodeManager`) |
| `IDiagnosticsNodeManager`, `IConfigurationNodeManager` | `IServerNodeManager` |
| `DiagnosticsEnabled`, `SetDiagnosticsEnabledAsync`, `ForceDiagnosticsScan`, `Create*DiagnosticsAsync`, `Delete*DiagnosticsAsync` | `server.Diagnostics.X` (`IServerDiagnostics`) |
| `AddAggregateFunctionAsync`, `AddModellingRuleAsync`, `PublishConformanceUnitsAsync`, `GetDefaultHistoryCapabilitiesAsync`, `UpdateServerEventNotifierAsync` | `server.Capabilities.X` (`IServerCapabilitiesRegistry`) |
| `CreateServerConfigurationAsync`, `RecoverConfigurationFileUpdateAsync`, `BindKeyCredentialPushAsync`, `HasApplicationSecureAdminAccess`, `StartAlarmMonitoring`, `StopAlarmMonitoring`, `ApplyChangesGracePeriod`, `DrainPendingApplyChangesAsync` | `server.ServerConfiguration?.X` (`IServerConfigurationService`); the synchronous `CreateServerConfiguration` is gone |
| `DefaultPermissionsChanged`, `CreateNamespaceMetadataStateAsync`, `GetNamespaceMetadataStateAsync` | `server.NamespaceMetadata?.X` (`INamespaceMetadataService`) |
| `IServerInternal.CoreNodeManager` | removed |
| `IServerInternal.DiagnosticsNodeManager`, `IServerInternal.ConfigurationNodeManager` | `IServerInternal.ServerNodeManager`, or the typed accessors above |
| `IMasterNodeManager.CoreNodeManager`, `.DiagnosticsNodeManager`, `.ConfigurationNodeManager` | `IMasterNodeManager.ServerNodeManager` (`IServerNodeManager?`) |
| `IMainNodeManagerFactory.CreateCoreNodeManager(ushort)`, `CreateConfigurationNodeManager()` | `IMainNodeManagerFactory.CreateServerNodeManager()`, returning `IServerNodeManager` |
| `ConfigurationNodeManager` push collaborators (`coordinator`, `pendingKeyStore`, `keyGenerator`, `trustListEffectHandler`, `ServerConfigurationOptions`) | `PushConfigurationDependencies` (`Coordinator`, `PendingKeyStore`, `KeyGenerator`, `TrustListEffectHandler`, `Options`), passed to `MainNodeManagerFactory(configuration, server, pushConfiguration, aliasNameOptions)` or to the `ServerNodeManager` constructor |
| `MasterNodeManager(server, configuration, dynamicNamespaceUri, …)` | `MasterNodeManager(server, configuration, …)`; drop the `dynamicNamespaceUri` argument |
| `ServerEventIds.DiagnosticsNodeManager` | `ServerEventIds.ServerNodeManager` (same number) |
| logger categories `CoreNodeManager`, `DiagnosticsNodeManager`, `ConfigurationNodeManager` | `ServerNodeManager`; push configuration logs under `ServerConfigurationService` |

**Namespace 1 is no longer served by default.** `CoreNodeManager` used to
own the server's `ApplicationUri` namespace (index 1). Nothing claims it
now: a NodeId in namespace 1 resolves to `BadNodeIdUnknown` unless an
application node manager registers that namespace.

To customize the namespace 0 address space, subclass `ServerNodeManager`
and return it from an `IMainNodeManagerFactory`:

```csharp
public sealed class MyServerNodeManager : ServerNodeManager
{
    public MyServerNodeManager(INodeProviderContext server, ApplicationConfiguration configuration)
        : base(
              server,
              configuration,
              server.Telemetry.CreateLogger<MyServerNodeManager>(),
              timeProvider: null,
              aliasNameOptions: null,
              pushConfiguration: new PushConfigurationDependencies())
    {
    }
}

public sealed class MyMainNodeManagerFactory(ApplicationConfiguration configuration, IServerInternal server)
    : IMainNodeManagerFactory
{
    public IServerNodeManager CreateServerNodeManager()
    {
        return new MyServerNodeManager(server.AsNodeProviderContext(), configuration);
    }
}

// Register the factory on the server before it starts (see
// "Server components and reverse connect" below)
server.Services.AddComponent<IMainNodeManagerFactory>(
    (serverInternal, configuration) => new MyMainNodeManagerFactory(configuration, serverInternal));
```

Pass a non-null `PushConfigurationDependencies` to host the Part 12
`ServerConfiguration`; without it `ServerConfiguration` is null. The
diagnostics hooks that a `DiagnosticsNodeManager` subclass could override
(`OnReadDiagnosticsArray`, `OnBeforeReadDiagnostics`) moved into the sealed
`ServerDiagnosticsService` and are no longer extension points.

Tests that mock `IServerInternal` must set up `ServerNodeManager`,
`Diagnostics` and `Capabilities` (and `ServerConfiguration` /
`NamespaceMetadata` when used): the server's session, subscription,
aggregate and modelling-rule code now calls the typed accessors, and a loose
mock returns `null` for them at run time.

### Custom handle lookup on the master node manager

Service dispatch no longer detects a derived `MasterNodeManager` that
overrides `GetManagerHandleAsync(OperationContext?, NodeId, CancellationToken)`.
A custom lookup, for example one that routes nodes to a proxy node manager
that no namespace registers, is now an explicit opt-in:

- Implement `INodeManagerHandleLookup` and install it with
  `MasterNodeManager.SetHandleLookup(lookup)` before the server starts. The
  lookup does not have to derive from `MasterNodeManager`; a derived master can
  implement the interface and call `SetHandleLookup(this)` in its constructor.
- For the nodes the lookup does not handle, call
  `MasterNodeManager.ResolveManagerHandleAsync(context, nodeId, ct)`. It
  resolves through the routing table, with the routing image and readiness
  of the operation context, and never calls the installed lookup.
- `GetManagerHandleAsync(OperationContext?, …)` is `[Obsolete]`. It now only
  resolves through the routing table, like `ResolveManagerHandleAsync`, and
  overriding it no longer changes service dispatch or the context-free
  `IMasterNodeManager.GetManagerHandleAsync(NodeId, …)`. An override that is
  not also installed through `SetHandleLookup` is ignored, and the compiler
  reports `CS0672` on it.

```csharp
// 2.0
public override ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
    OperationContext? context, NodeId nodeId, CancellationToken ct = default)
{
    return IsProxied(nodeId)
        ? new((m_proxyHandle, m_proxy))
        : base.GetManagerHandleAsync(context, nodeId, ct);
}

// 2.1
public sealed class ProxyMaster : MasterNodeManager, INodeManagerHandleLookup
{
    public ProxyMaster(IServerInternal server, ApplicationConfiguration configuration)
        : base(server, configuration)
    {
        SetHandleLookup(this);
    }

    ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> INodeManagerHandleLookup.GetManagerHandleAsync(
        OperationContext? context, NodeId nodeId, CancellationToken ct)
    {
        return IsProxied(nodeId)
            ? new((m_proxyHandle, m_proxy))
            : ResolveManagerHandleAsync(context, nodeId, ct);
    }
}
```

The internal structure of `MasterNodeManager` changed as well: service
dispatch, event-source emission, namespace registration and destroyed
reference cleanup are separate internal collaborators, and the master
delegates to them. The public and protected members of `MasterNodeManager`
are unchanged apart from the lookup above; its protected static validation
helpers (`ValidateRolePermissions`, `ValidateAccessRestrictions`,
`ValidateMonitoringAttributes`, `ValidateMonitoringFilter`,
`ValidateMonitoredItemModifyRequest`, `DetermineHistoryAccessPermission`,
`GetHistoryPermissionType`) keep their signatures and behavior.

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
| `EventMonitoredItem` constructor | Its parameters changed. Prefer `MonitoredItem.Create(...)`. |
| `MonitoredItemFactoryContext.CreatePushMonitoredItem()` returns `MonitoredItem` | Returns `DataChangeMonitoredItem`. |
| `IDataChangeMonitoredItem2`, `IInitialValueMonitoredItem` | Merged into `ISampledDataChangeMonitoredItem`. |
| `IReadySignalingMonitoredItem`, `IMonitoredItemTransferState` | Removed. Their members are internal or on `IMonitoredItem`. |
| `item is IEventMonitoredItem` and similar type tests | `item.EventItem` and `item.DataChangeItem`, which are `null` for the other kind. |
| Data-change members on a `MonitoredItem` reference: `QueueValue`, `DataChangeFilter`, `GetReadValueId`, `IndexRange`, `DataEncoding`, `AlwaysReportUpdates`, `MinimumSamplingInterval`, `SetSemanticsChanged`, `SetStructureChanged`, `SamplingIntervalExpired`, `TimeToNextSample` | Moved to `DataChangeMonitoredItem`. Reach them through `item.DataChangeItem` or a `DataChangeMonitoredItem` reference. |
| Event members on a `MonitoredItem` reference: `QueueEvent`, `EventFilter`, `MonitoringAllEvents` | Moved to `EventMonitoredItem`. Reach them through `item.EventItem` or an `EventMonitoredItem` reference. |
| Protected `ApplyFilter`, `InitializeQueue`, `RestoreQueue` | Removed from the subclassing surface (`private protected` or internal). |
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

### Server components and reverse connect

A `StandardServer` resolves each of its components in one place,
`StandardServer.Services`, instead of a `protected virtual Create*` method
plus a separate precedence in a dependency-injection subclass. For each
component the server uses, in this order:

1. an `IServerComponentFactory<T>`; a factory that returns `null` falls
   through to the next step;
2. a registered `T` instance;
3. the legacy property of the server, where one exists
   (`SessionManagerFactory`, `SubscriptionStore`, `MonitoredItemQueueFactory`,
   `HistoryContinuationPointStore`, `EventIdentityAdmissionOptions`);
4. the built-in default.

Registrations the server makes itself (`server.Services.AddSingleton` /
`AddComponent`) win over the host container (`server.UseServices(provider)`,
which the hosting layer calls for every server type). Steps 1 and 2 are
tried on the server's own registrations first, then on the host's: a
session manager the server registers wins over a component factory in the
container. A plain `new StandardServer()` uses the same path with an empty
container.

The server owns what a component factory creates (for example a
subscription store or a resource manager) and disposes it on shutdown and
after a failed start, once the session and subscription managers have
drained. It never disposes a registered instance, including a session,
subscription or role manager; the caller keeps those. This is a change: before,
the server disposed every session, subscription and role manager on shutdown.
A registered session or subscription manager is still shut down with the server.
A registered subscription manager whose `StartupAsync` throws is neither shut
down nor disposed, so it must stop any work it started before it throws.

Reverse connect is a component, `StandardServer.ReverseConnect`
(`IReverseConnectService`), and no longer a server subclass. It is created
only when `ServerConfiguration.ReverseConnect` is set or the application
calls it, so a server without reverse connect pays nothing for it.

| Before (2.0) | After (2.1) |
| --- | --- |
| `override CreateSessionManager(server, configuration)` | `Services.AddComponent<ISessionManager>((server, configuration) => ...)`, or `AddSessionManager(...)` on the server builder. |
| `override CreateSubscriptionManager(...)` | `Services.AddComponent<ISubscriptionManager>(...)`, or `AddSubscriptionManager(...)`. |
| `override CreateMonitoredItemQueueFactory(...)`, `override OwnsMonitoredItemQueueFactory(...)` | `Services.AddComponent<IMonitoredItemQueueFactory>(...)` (the server owns and disposes what a factory creates) or `Services.AddSingleton<IMonitoredItemQueueFactory>(...)` (the caller keeps ownership). `AddDurableSubscriptions(...)` on the builder. |
| `override CreateSubscriptionStore(...)` | `Services.AddComponent<ISubscriptionStore>(...)` or `AddSingleton`. |
| `override CreateRoleManager(...)` | `Services.AddComponent<IRoleManager>(...)` or `AddSingleton`; `AddRoleManager(...)` on the builder. |
| `override CreateUserManagement(...)` | `Services.AddSingleton<IUserManagement>(...)` or `AddComponent`. |
| `override CreateAuthorizationPolicy(...)` | `Services.AddComponent<IServerAuthorizationPolicy>(...)` or `AddSingleton`. |
| `override CreateAuditEventSink(...)` | `Services.AddSingleton<IAuditEventSink>(...)`. Sinks are additive: every registered sink receives the audit events together with the address-space sink. A sink can no longer replace the address-space sink. |
| `override CreateMainNodeManagerFactory(...)` | `Services.AddComponent<IMainNodeManagerFactory>(...)`. |
| `override CreateResourceManager(...)` | `Services.AddComponent<ResourceManager>(...)`; `ConfigureResources(...)` registrations still apply to the result. |
| `override CreateRequestManager`, `CreateEventManager`, `CreateAggregateManagerAsync`, `CreateModellingRulesManagerAsync`, `CreateConformanceUnitsManagerAsync` | Removed; they had no extension point beyond the default. |
| `DependencyInjectionStandardServer` (and deriving a custom server from it) | Removed. Derive from `StandardServer`; the hosting layer calls `UseServices(provider)` on every server type. A server created outside the host calls `server.UseServices(provider)` before it starts. |
| `AddServer<TServer>()` with a `TServer` that does not derive from `DependencyInjectionStandardServer` threw when session, subscription, role, metadata, resource or alias registrations were present | Allowed; the custom server honours those registrations. |
| `ReverseConnectServer` | Removed. Use `StandardServer`; call `server.ReverseConnect.AddReverseConnection(...)`, `RemoveReverseConnection(...)` and `GetReverseConnections()`. |
| `ReverseConnectServer.DefaultReverseConnectInterval`, `DefaultReverseConnectTimeout`, `DefaultReverseConnectRejectTimeout` | `ReverseConnectService.DefaultReverseConnectInterval`, `DefaultReverseConnectTimeout`, `DefaultReverseConnectRejectTimeout`. |
| Overriding `ReverseConnectServer.OnReverseConnect`, `OnConnectionStatusChanged` or `OnUpdateConfigurationAsync` for reverse-connect handling | Not supported; the component handles them. `OnConnectionStatusChanged` on `StandardServer` stays overridable. |

Still `protected virtual`: `CreateMasterNodeManagerAsync` (address-space
startup) and the session-establishment hooks
(`CreateSessionServerSignature`, `CreateSessionProcessAdditionalParameters`).

Behaviour changes:

- A plain `StandardServer` now starts the reverse connections listed in
  `ServerConfiguration.ReverseConnect`. Before, only `ReverseConnectServer`
  did; remove the section from the configuration of a server that must not
  dial out.
- `UseServices` throws `InvalidOperationException` when the server already
  uses a different provider or has started.
- `AddSessionManager` and `AddSubscriptionManager` registered more than once
  keep the first registration, as before.
- The server itself, not the hosting layer, now applies the registered
  settings when it starts: `IRedundantServerSetProvider`,
  `IGetEndpointsDirector`, `IRequestParkingPolicy`,
  `ITransportBindingRegistry`, `IServerRateLimiterProvider`,
  `ChunkReassemblyBudget`, `IServerSessionBindingProvider`,
  `ServerResourceIsolationOptions` (an instance or `Configure<...>`),
  `IResourceIsolationClassifier`, `IServerResourceIsolationProvider` and
  `ServerComplexTypeOptions`. They take effect for a server created outside
  the host too, when they are registered on `server.Services` or the provider
  passed to `UseServices`. A registration wins over the matching property; a
  property set by a server factory is kept when nothing is registered. Before,
  the hosted service set `RedundantServerSetProvider`, `GetEndpointsDirector`
  and `ResourceIsolationClassifier` to `null` when nothing was registered.

```csharp
// 2.0
public sealed class MyServer : ReverseConnectServer
{
    protected override ISessionManager CreateSessionManager(
        IServerInternal server, ApplicationConfiguration configuration)
    {
        return new MySessionManager(server, configuration);
    }
}

// 2.1
public sealed class MyServer : StandardServer
{
    public MyServer(ITelemetryContext telemetry) : base(telemetry)
    {
        Services.AddComponent<ISessionManager>(
            (server, configuration) => new MySessionManager(server, configuration));
    }
}
```

### Session callbacks of a published node manager generation

Publishing a node manager (an Add, or the replacement of a Reload) no longer
calls `SessionActivatedAsync` for every session that is already open. A
generation binds a session when that session activates or reactivates while
the generation is live or while the commit that publishes it is in progress.
When the generation retires, `SessionClosingAsync` is called only for those
bound sessions. Closing a session still calls
`SessionClosingAsync` on every live node manager, whether or not it was bound.

A node manager that set up per-session state in `SessionActivatedAsync` now
sets it up on the session's first request instead. A node manager that relied on
retirement to call `SessionClosingAsync` for every open session releases its
remaining per-session state in `DeleteAddressSpaceAsync`. This keeps publication
and retirement cost independent of the number of idle sessions.

### NodeManager lifecycle public surface in 2.1

2.1 shrinks the public NodeManager lifecycle API (`Opc.Ua.Server`,
`NodeManager/Lifecycle/`) from 53 public types to 17. The types listed
below are now `internal`. They remain available to the server's friend
assemblies (for example WoT Connectivity and the server test suites)
through `InternalsVisibleTo`. Application code moves to the replacement in
the right-hand column. No `[Obsolete]` shim is provided because 2.1 is a
breaking release.

#### Registration handles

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

#### Lifecycle provider and callbacks

| Removed from the public API | Use instead |
| --- | --- |
| `NodeManagerLifecycle` (the class) | `INodeManagerLifecycle`, from `StandardServer.NodeManagerLifecycle` or dependency injection. The class constructors were already internal. |
| `INodeManagerCallbackLifecycle` | `INodeManagerLifecycle.CaptureChanges` and `PrepareAsync`. Service, Method, event-source, session and hosted-service callbacks already use these context-free members. They are not a drop-in replacement for `PrepareFromCallbackAsync` inside `AddNodeAsync`, `DeleteNodeAsync` or session-closing callbacks: `PrepareAsync` carries no callback permit, so a commit awaited inline waits for the admission that the callback itself holds. Schedule the lifecycle change to run after the callback returns (see [Execution-context scopes](NodeManagers.md#execution-context-scopes)). Readiness initializers use `NodeManagerReadinessContext.PublishAsync`. |
| `NodeManagerDecisionContext`, `IPreparedChanges.CommitWithDecisionAsync`, `CommitInMemoryAsync`, `DisposeAsync(NodeManagerDecisionContext)`, `OperationContext.PublicationDecision`, the four `MasterNodeManagerNamespaceRegistrationExtensions` overloads that take a `NodeManagerDecisionContext` | `IPreparedChanges.CommitAsync(decideAsync, ...)`. A durable decision delegate persists the decision only; it must not call back into the host or lifecycle that is publishing. |

#### Read images

`INodeManagerReadImage` stays public because the public WoT Connectivity
extension interfaces (`IWotRegistryReadImageProjection`,
`IWotCanonicalViewReadImage` and the prepared publication interfaces) name it.
Binding and selecting images is internal: `INodeManagerReadImageSource`,
`NodeManagerReadImageExtensions`, `ILifecycleWriter.PrepareReadImagesAsync` and
`IPreparedChanges.SetMetadata`. WoT Connectivity, their only consumer, reaches
them through `InternalsVisibleTo`. Read the application state of a custom
NodeManager from the NodeManager itself. `MasterNodeManager` now implements
`INodeManagerReadImageSource` explicitly.

#### GDS and WoT Connectivity signatures

| Changed member | Use instead |
| --- | --- |
| `ProvisionableDeviceNodeManagerFactory.QueueReplacement(INodeManagerLifecycle, NodeManagerRegistration, CancellationToken)` | The overload that takes the `NodeManagerSlotSnapshot` captured with `NodeManagerSlot.TryGetCurrent`. It returns `BadInvalidState` when the slot has published another generation since. |
| `WotProjectionViewBuilder.CreateCanonicalNodeManagerFactory(WotCanonicalViewState, NodeManagerRegistration?)` | `CreateCanonicalNodeManagerFactory(WotCanonicalViewState)` for an addition. Replacing an exact View registration is internal to the WoT View projection host. |
| `IWotPreparedViewPublication.BindPreparedRegistrations` | Implement `IWotPreparedViewSlotBinding.BindPreparedSlots` on a custom prepared View publication. Each `NodeManagerSlotSnapshot` carries the slot, the generation the candidate publishes as, and the prepared NodeManager, which is what the registration supplied. |

#### Node override capabilities

`INodeManagerNodeOverrides` and `INodeManagerOverrideBrowseCapability` are
internal. Only the GDS server, a friend assembly, declared overrides.

#### Cleanup recovery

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

#### What stays public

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

### Value-type ReadValueId and WriteValue in 2.1

`ReadValueId` and `WriteValue` are generated as `struct`s, like
`MonitoredItemNotification` and `EventFieldList` before them, so that
decoding a Read or Write request no longer allocates one object per
operation. The encodings on the wire are unchanged.

**Client code** that builds requests with object initializers
(`new ReadValueId { NodeId = ..., AttributeId = ... }`) keeps compiling.
Change code that relied on reference semantics:

- An element cannot be `null`. A `default` element has a null
  `NodeId` and fails validation with `Bad_NodeIdInvalid` (it was
  `Bad_StructureMissing` for a `null` element).
- Elements are copied. `request.ItemToMonitor.NodeId = id` no longer
  compiles: assign a new `ReadValueId`. `var item = list[i]; item.X = y;`
  changes only the copy: write it back, or build the element completely
  before adding it.
- A captured `ReadValueId?` needs `.Value` to reach the members. On a
  `WriteValue?` that is `captured.Value.Value` for the `DataValue`.

**Server code**: the hand-written `ParsedIndexRange` member (and the
`Handle` of `WriteValue`) is gone from both types; route-once dispatch
already removed `Processed` and `ReadValueId.Handle`. A node manager takes
the parsed range from the operation it is passed:

| Before | After |
| --- | --- |
| `operation.Request.ParsedIndexRange` | `operation.IndexRange` (`ReadOperation` and `WriteOperation`) |
| `ReadValueId.Validate(valueId)` setting `ParsedIndexRange` | `ReadValueId.Validate(valueId, out NumericRange range)` (same for `WriteValue`) |
| `readValueId.ParsedIndexRange` of a monitored item | `IDataChangeMonitoredItem.IndexRange` |

`GetReadValueId()` of a monitored item returns only the wire fields; the
handle is `IMonitoredItem.ManagerHandle`.

### Quickstarts alarm classes

`Quickstarts.Servers` no longer has the classes the alarm sample used to create
and evaluate its alarms. The server library does that now. See
[Evaluating alarms](AlarmsAndConditions.md#evaluating-alarms).

This is an explicit exception to the rule that replaced API stays available as
`[Obsolete]` for one version. These classes were the implementation of a sample, and
forwarders would keep the second alarm implementation that the server library
replaces. The exception covers only the classes in this table.

| Removed or changed | Use instead |
| --- | --- |
| `AlarmHolder`, `ConditionTypeHolder`, `AlarmConditionTypeHolder` and the other holder classes | `CreateAlarm`, `CreateExclusiveLimitAlarm` or `AsAlarm` with an `Evaluate…` method |
| `AlarmHelpers`, `AlarmCheck`, `SupportedAlarmConditionType` | The node builders of the fluent node manager; `WithShelving`, `WithConfirm` and the other alarm options |
| `SourceController` | No replacement. A variable is the input of its alarms (`MonitorVariable`) |
| `AlarmController`: the `SetValue`, `CanSetValue` and branch members | `Update`, `ManualWrite` and `GetLevel`. `RateOfChangeAlarmController` changed in the same way |
| `AlarmNodeManager` derived from `AsyncCustomNodeManager` | It derives from `FluentNodeManagerBase` |
| `AlarmDefines`: `BOOL_SEVERITY`, `SHORT_MAX_TIME_SHELVED`, `MILLISECONDS_PER_SECOND` and the other `MILLISECONDS_PER_…`, `TRIGGER_EXTENSION`, `ALARM_EXTENSION`, `DISCREPANCY_TARGET_NAME` | Your own constants, or `TimeSpan` for the times. `WithShelving` takes the longest shelving time |

To report a state your own code decides about, use `AlarmConditionReporter`.

### Migration analyzer

The 2.1 `OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer` package no
longer contains the 1.5.378 → 2.0 rules (`UA0001`–`UA0030`), their code
fixes, the `<Type>Collection` generator or the 1.5.378 shim. Migrate 1.x code
with a 2.0.x version of the package first. The 2.0 → 2.1 rules start at
`UA0032`; `UA0031` stays retired. For the rest of the removed API the
compiler errors are the checklist: the
[`migrate/2.1/`](migrate/2.1/README.md) index maps them to the section that
fixes them.

| Rule | Reports | Code fix |
| --- | --- | --- |
| <a id="ua0032"></a>`UA0032` | a use of an obsolete address space helper of `AsyncCustomNodeManager` (also the DiagnosticId of their `[Obsolete]` attributes) | rewrites the call to `AddressSpace` |
| <a id="ua0033"></a>`UA0033` | an override of a removed address space activation virtual | `LoadPredefinedNodesAsync` that only returns its nodes |
| <a id="ua0034"></a>`UA0034` | a call of a removed address space helper without a forwarder | none |

[Obsolete forwarders and analyzer rules](migrate/2.1/node-managers.md#obsolete-forwarders-and-analyzer-rules)
describes each rule and what the forwarders keep.

The package contains a 2.0.3 to 2.1 compatibility shim
(`Opc.Ua.MigrationAnalyzer.Core.dll`). It restores public API that 2.0.3
shipped without `[Obsolete]` and 2.1 removed, as `[Obsolete]` C# 14
extension members that call the 2.1 replacements: the `BaseVariableState`
value slots (`OnSimpleReadValue`, `OnReadValueAsync`, ...), the
`MethodState` call slots (`OnCallMethod`, `OnCallMethod2`, ...) and the
synchronous `MethodState.Call`, the data change and event members that moved
off the server `MonitoredItem`, `AddSecurityConfiguration(string, ...)` on
the `ApplicationConfigurationBuilder` class, and the certificate store-type
lookups (`ICertificateStoreType`, `GetCertificateStoreTypeByName`,
`RegisteredStoreTypeNames`), the `DiagnosticsNodeManager` and
`ConfigurationNodeManager` classes, accessors and interface members, which
forward to `ServerNodeManager` and its services, and the synchronous history
continuation members (`OperationContext.SaveHistoryContinuationPoint`,
`RestoreHistoryContinuationPoint`, `HistorianDispatcher.ReleaseContinuationPoint`).
Code that built against 2.0.3
without warnings then builds against 2.1, and the warnings name the
replacements. API that 2.0.3 already marked `[Obsolete]` is not restored,
except the synchronous node manager base class `CustomNodeManager2` (its
constructors, `Lock` and synchronous hooks, bridged onto
`AsyncCustomNodeManager`) and its `INodeManager` / `INodeManagerFactory`
registration, because most 2.0 servers still use them. Its synchronous
service-method overrides (`Read`, `Write`, `Call`, ...) are not restored.
Overrides, constructors and interface members cannot be shimmed. The shim is a
compile asset of a development dependency, so the `PackageReference` must
include `compile` in `IncludeAssets`. The
[package readme](../tools/Opc.Ua.MigrationAnalyzer/NugetREADME.md) lists what
is restored and what is not.

<!--
Maintainers: when a change on `master` needs action from 2.0 users, add a
row to "Breaking changes at a glance" and a section in this chapter (or a
sub-doc under `migrate/2.1/`) that names the old API, the replacement and
the minimal code change.
-->

## Per-version migration index

| From | To | Where to read |
| --- | --- | --- |
| `2.0.x` | `2.1` | [§ Migrating from 2.0 to 2.1](#migrating-from-20-to-21) (start with [Breaking changes at a glance](#breaking-changes-at-a-glance)) and the compiler-error index in [`migrate/2.1/`](migrate/2.1/README.md). |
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
  package in a **2.0.x** version for 1.x code. Its rules `UA0001`–`UA0030`
  map across the [`migrate/2.0.x/`](migrate/2.0.x/README.md) guides and the
  [2.0 topics](#20-topics-on-release20). The 2.1 versions of the package
  contain no 1.x rules; see [Migration analyzer](#migration-analyzer).
- Open an issue on
  [OPCFoundation/UA-.NETStandard](https://github.com/OPCFoundation/UA-.NETStandard/issues).
