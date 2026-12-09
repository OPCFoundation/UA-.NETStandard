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
| 2.1.x | 2.0 to 2.1 | Analyzer and code-fix assemblies, and the 2.0.3 compatibility shim (`Opc.Ua.MigrationAnalyzer.Core.dll`). 2.0 to 2.1 rules are added here as they are written; the removed 2.0 APIs and their replacements are listed in the [migration guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#migrating-from-20-to-21). |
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

2.1 removes the API that 2.0.x marks `[Obsolete]`. The shim
(`Opc.Ua.MigrationAnalyzer.Core.dll`, for `net48`, `net10.0` and `net11.0`)
puts much of it back as C# 14 extension members, plus the `HiResClock` class.
Each restored member keeps its 2.0.3 obsolete warning, says that it was removed
in 2.1, and calls the 2.1 replacement. Code that built against 2.0.3 with
obsolete warnings then builds against 2.1 with the same warnings, so you can
upgrade first and remove the warnings one at a time.

The shim needs C# 14 (the .NET 10 SDK or later), also for `net48` projects.
The members are in the namespaces of the types they extend (`Opc.Ua`,
`Opc.Ua.Client`, `Opc.Ua.Configuration`, `Opc.Ua.Security`,
`Opc.Ua.Gds.Client`), so the existing `using` directives find them.

Restored:

- Built-in types: `NodeId.Identifier`, `SetNamespaceIndex`,
  `NodeId.Create(object, …)`, `ExpandedNodeId.Identifier`, `Variant.Value`,
  `TypeInfo.Construct(Variant)`, `DataValue.Value`, `GetValueOrDefault<T>()`,
  `ExtensionObject.Body`, `StatusCode` / `ServiceResult.LookupSymbolicId`,
  `ServiceMessageContext.GlobalContext` / `ThreadContext`,
  `Attributes` / `DataTypes` / `ReferenceTypes.GetBrowseNames()`.
- Logging and utilities: the static `Utils.Trace*` / `Log*` surface,
  `TraceMask`, `SetTraceMask`, `SetTraceOutput`, `SetTraceLog`, `Tracing`,
  `UseTraceEvent`, `SetLogLevel` / `SetLogger` (no-ops), `HiResClock`, and the
  removed `Utils` helpers.
- Certificates: the `CertificateFactory` statics,
  `CertificateIdentifier.Find`, `CertificateStoreIdentifier.OpenStore()`,
  `CertificateTrustList.GetCertificates`, `X509Utils` helpers.
- Configuration: `ApplicationConfiguration.Load` / `Validate` /
  `CreateMessageContext(bool)`, `CalculateSecurityLevel(mode, policyUri)`,
  `ApplicationInstance.Stop`, `AddSecurityConfiguration(string subjectName, …)`,
  `ConfiguredEndpoint.UpdateFromServer`, `ComplexTypeSystem.Load`.
- Client: the generated synchronous service calls (`Read`, `Browse`, `Call`,
  … on any `I…ClientMethods`, which includes `ISession` and `SessionClient`),
  sync `CoreClientUtils.DiscoverServers` / `SelectEndpoint`,
  `DiscoveryClient.Create` and its sync calls,
  `UaChannelBase.CreateUaBinaryChannel`, `Browser.Browse`,
  `DefaultSessionFactory.Instance`, the sync `ReverseConnectManager` members.
- GDS client: the `OnboardingClient` `ByteString` ticket overloads. They reject
  tickets that are not valid UTF-8 instead of changing them.

Things to know:

- **Telemetry.** Members that 2.0.3 ran without telemetry use
  `MigrationShim.Telemetry`, which is `null` (the stack default) unless you set
  it: `MigrationShim.Telemetry = telemetry;` at startup.
- **Sync over async.** The restored synchronous members block on the 2.1
  asynchronous API. Do not call them on a UI thread or another thread with a
  single-threaded synchronization context.
- **Not restored.** Removed constructors and properties set through object
  initializers (`NodeId(string)`, `Variant(object)`, `DataValue(StatusCode)`,
  `ServiceMessageContext()`, `Session(ISessionChannel, …)`, the telemetry-less
  constructors), virtual hooks and interfaces (`CustomNodeManager2`,
  `INodeManager*`, the `ServerBase` sync hooks), `Begin` / `End` service
  methods, `AttachChannel` / `DetachChannel`, `DefaultSubscription`, the
  `Fast*Callback` properties, `PublishSequenceNumbersToAcknowledge`,
  `XmlDecoder.TreatWhitespaceOnlyStringsAsEmpty`, `Nonce.SetMinNonceValue`,
  `NodeSet.Read` / `Write`, and the PubSub, AutoID and server API. C# cannot
  add these from outside the type; the migration guide lists the replacements.
- **`DataValue.GetValue(Type)` changes meaning silently.** In 2.1,
  `dataValue.GetValue(typeof(T))` compiles against the generic
  `GetValue<T>(T defaultValue)` instead, with `typeof(T)` as the default value,
  so an extension cannot restore it. Search for `GetValue(typeof` and replace
  it with `WrappedValue` and the `Variant` API before you upgrade.

## Diagnostic IDs

`UA0001` to `UA0031` are retired and are not reused. New rules start at
`UA0032`. Each diagnostic links to the matching section of the migration guide.
Severities can be changed in `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.UA0032.severity = warning
```
