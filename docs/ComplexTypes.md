<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC UA Complex Types

## Overview

The `Opc.Ua.Client` and `Opc.Ua.Client.ComplexTypes` libraries let client
applications handle custom data types (complex types) in Open Platform
Communications Unified Architecture (OPC UA). Complex types include:

- **Custom Structures**: User-defined structured data types with multiple fields
- **Custom Enumerations**: User-defined enumeration types with custom values

The libraries let clients discover and load server-specific types. Clients
can then read and write structured values without manually defining each type.

## Contents

- [Overview](#overview)
- [Key Concepts](#key-concepts)
  - [What are Complex Types?](#what-are-complex-types)
  - [Type Discovery and Loading](#type-discovery-and-loading)
  - [Supported Type Systems](#supported-type-systems)
- [Getting Started](#getting-started)
  - [Type builders](#type-builders)
    - [Default type builder](#default-type-builder)
    - [Reflection.Emit based type builder](#reflectionemit-based-type-builder)
  - [Basic Usage](#basic-usage)
    - [1. Loading All Custom Types from a Server](#1-loading-all-custom-types-from-a-server)
    - [2. Reading Values with Complex Types](#2-reading-values-with-complex-types)
    - [3. Writing Values with Complex Types](#3-writing-values-with-complex-types)
- [Approaches for Working with Custom Types](#approaches-for-working-with-custom-types)
  - [Approach 1: Hand-Written IEncodeable + EncodeableFactory Registration](#approach-1-hand-written-iencodeable--encodeablefactory-registration)
    - [Step 1 – Implement IEncodeable](#step-1--implement-iencodeable)
    - [Step 2 – Register the Type Before Reading](#step-2--register-the-type-before-reading)
  - [Approach 2: Source-Generated IEncodeable (Recommended for New Code)](#approach-2-source-generated-iencodeable-recommended-for-new-code)
  - [Approach 3: Runtime IStructure (No Pre-defined Types Required)](#approach-3-runtime-istructure-no-pre-defined-types-required)
- [Lazy complex types in the client](#lazy-complex-types-in-the-client)
  - [Read a structured value](#read-a-structured-value)
  - [Forward or explicitly resolve a retained body](#forward-or-explicitly-resolve-a-retained-body)
  - [Failure, buffering and limits](#failure-buffering-and-limits)
  - [Tuning and diagnostics](#tuning-and-diagnostics)
  - [Implementation map](#implementation-map)
    - [Subscription recovery](#subscription-recovery)
    - [Extending the client](#extending-the-client)
- [Advanced Usage](#advanced-usage)
  - [Loading Specific Types](#loading-specific-types)
    - [Load a Specific Type](#load-a-specific-type)
    - [Load a Specific Type with Subtypes](#load-a-specific-type-with-subtypes)
    - [Load All Types from a Namespace](#load-all-types-from-a-namespace)
  - [Working with Complex Type Properties](#working-with-complex-type-properties)
    - [Access by Name](#access-by-name)
    - [Access by Index](#access-by-index)
    - [Enumerate Properties](#enumerate-properties)
  - [Handling Enumeration Types](#handling-enumeration-types)
  - [Type Information and Introspection](#type-information-and-introspection)
    - [Get All Loaded Types](#get-all-loaded-types)
    - [Get Type Definitions](#get-type-definitions)
    - [Get Loaded Data Type IDs](#get-loaded-data-type-ids)
  - [Using Custom Type Factories](#using-custom-type-factories)
  - [Working with Telemetry and Logging](#working-with-telemetry-and-logging)
- [Common Patterns](#common-patterns)
  - [Pattern 1: One-Time Type Loading at Session Start](#pattern-1-one-time-type-loading-at-session-start)
  - [Pattern 2: Lazy Loading on Demand](#pattern-2-lazy-loading-on-demand)
  - [Pattern 3: Reading Multiple Complex Values](#pattern-3-reading-multiple-complex-values)
- [Error Handling](#error-handling)
  - [Handling Type Loading Failures](#handling-type-loading-failures)
  - [Handling Missing Type Definitions](#handling-missing-type-definitions)
- [Performance Considerations](#performance-considerations)
  - [Type System Caching](#type-system-caching)
  - [Minimizing Load Time](#minimizing-load-time)
  - [Batch Operations](#batch-operations)
- [Troubleshooting](#troubleshooting)
  - [Types Not Loading](#types-not-loading)
  - [Values Still Encoded as ExtensionObject](#values-still-encoded-as-extensionobject)
  - [Performance Issues](#performance-issues)
- [Server-Side Complex Types](#server-side-complex-types)
  - [How compiled types reach the factory](#how-compiled-types-reach-the-factory)
  - [Configuring via dependency injection (recommended)](#configuring-via-dependency-injection-recommended)
  - [Direct usage without dependency injection](#direct-usage-without-dependency-injection)
- [API Reference](#api-reference)
  - [ComplexTypeSystem Class](#complextypesystem-class)
    - [Constructors](#constructors)
    - [Methods](#methods)
    - [Properties](#properties)
  - [IStructure Interface](#istructure-interface)
  - [IStructureField Interface](#istructurefield-interface)
- [Known Limitations](#known-limitations)
- [Additional Resources](#additional-resources)
- [See Also](#see-also)

## Key Concepts

### What are Complex Types?

In OPC UA, complex types are custom data types that a server defines beyond
the built-in data types. They commonly represent structured data such as:

- Configuration structures with multiple parameters
- Device status information with multiple fields
- Custom enumerations specific to a domain or device

### Type Discovery and Loading

The `ComplexTypeSystem` class discovers and loads custom types from an OPC UA
server. It:

1. Browses the server's type system to discover custom types
2. Loads type definitions (using DataTypeDefinition attribute or binary/XML dictionaries)
3. Registers types that match those definitions in the session's type factory for encoding and decoding.

### Supported Type Systems

The library supports multiple type definition mechanisms:

- **OPC UA 1.04+ DataTypeDefinition Attribute**: Modern structured type definitions
- **OPC UA 1.03 Binary Schema Dictionaries**: Legacy binary type dictionaries
- **OPC UA 1.03 XML Schema Dictionaries**: Legacy XML type dictionaries

Full loading automatically uses the most appropriate mechanism available on the server.
[Lazy discovery](#lazy-complex-types-in-the-client) tries `DataTypeDefinition` first. If a required type has
no definition, the client loads the server's OPC Binary Schema dictionaries on first use.

## Getting Started

### Type builders

#### Default type builder

A type builder builds the types that are registered in the `EncodeableFactory` by the `ComplexTypeSystem` class.  The default type builder registers in memory `IEncodeable` "adapter" classes that wrap discovered `DataTypeDefinition` and provide "state" (a list of Variants for the properties) clone, compare, and encode/decode behavior. The default type builder is part of the Opc.Ua.Core.Schema library (namespace `Opc.Ua`) and is shared by client and server. It is used when no type builder is provided in the constructor of the `ComplexTypeSystem` class.

#### Reflection.Emit based type builder

The `OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes` nuget package extends the Opc.Ua.Client library by adding a type builder implementation that supports dynamically generating .NET types via `Reflection.Emit` at runtime. This has the added benefit over the default approach that the types can be reflected over by other tools, e.g. serializers. However, this is not NativeAOT compliant, and therefore building against a NativeAOT runtime will always fall back to the default behavior.

To use the Reflection.Emit type builder add the NuGet package to your project:

```bash
dotnet add package OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes
```

Or via Package Manager:

```powershell
Install-Package OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes
```

### Basic Usage

#### 1. Loading All Custom Types from a Server

The most common approach is to load all custom types after establishing a session:

```csharp
using Opc.Ua;                     // ComplexTypeSystem, IComplexTypeResolver, default type builder
using Opc.Ua.Client;
using Opc.Ua.Client.ComplexTypes; // client Create(...) helpers + NodeCacheResolver

// Create and connect session
ISession session = await new DefaultSessionFactory(telemetry).CreateAsync(...);

// Uses the default NativeAOT-friendly builder.
using var complexTypeSystem = ComplexTypeSystem.Create(
    session, session.MessageContext.Telemetry);
await complexTypeSystem.LoadAsync();

Console.WriteLine($"Loaded {complexTypeSystem.GetDefinedTypes().Count} custom types");
```

The type system owns its resolver; the `using` declaration releases it even when
loading fails. Types already loaded remain registered with the session. The
optional Reflection.Emit builder is selected through the
[custom factory overload](#using-custom-type-factories), using
`new ComplexTypeBuilderFactory()` from the separate Client.ComplexTypes package.

After loading, the session can automatically encode and decode custom types when reading or writing values.

#### 2. Reading Values with Complex Types

Once the type system is loaded, reading complex type values is straightforward:

```csharp
// Read a value that contains a complex type
NodeId nodeId = NodeId.Parse("ns=2;s=MyCustomStructVariable");
DataValue dataValue = await session.ReadValueAsync(nodeId);

// The value is automatically decoded to a .NET type in WrappedValue (Variant)
if (dataValue.WrappedValue.TryGetValue(out ExtensionObject extensionObject))
{
    // Access the structured data
    if (extensionObject.TryGetValue(out IEncodeable? body) &&
        body is IStructure complexType)
    {
        // Access properties by name
        Variant temperatureValue = complexType["Temperature"];
        Variant pressureValue = complexType["Pressure"];

        Console.WriteLine($"Temperature: {temperatureValue}");
        Console.WriteLine($"Pressure: {pressureValue}");

        // Enumerate all properties
        foreach (IStructureField property in complexType.GetFields())
        {
            Console.WriteLine($"{property.Name}: {complexType[property.Name]}");
        }
    }
}
```

#### 3. Writing Values with Complex Types

To write complex type values, modify the properties and write back:

```csharp
// Read current value
DataValue dataValue = await session.ReadValueAsync(nodeId);
dataValue.WrappedValue.TryGetValue(out ExtensionObject extensionObject);
extensionObject.TryGetValue(out IEncodeable? body);
var complexType = (IStructure)body!;

// Modify properties
complexType["Temperature"] = 25.5;
complexType["Pressure"] = 101.3;

// Write the modified value back
var writeValue = new WriteValue
{
    NodeId = nodeId,
    AttributeId = Attributes.Value,
    Value = new DataValue
    {
        WrappedValue = extensionObject,
        SourceTimestamp = DateTime.UtcNow
    }
};

ArrayOf<WriteValue> writeValues = [writeValue];
var response = await session.WriteAsync(null, writeValues, CancellationToken.None);

if (StatusCode.IsGood(response.Results[0]))
{
    Console.WriteLine("Value written successfully");
}
```

## Approaches for Working with Custom Types

There are three ways to work with custom data types from an OPC UA server. The right approach depends on your use case.

### Approach 1: Hand-Written IEncodeable + EncodeableFactory Registration

If you have already implemented (or generated) a class that implements `IEncodeable`, you can register it with the session's `EncodeableFactory`. The stack will then automatically decode incoming `ExtensionObject` values into instances of your type.

#### Step 1 – Implement IEncodeable

```csharp
// Required namespaces:
// using Opc.Ua;
// using System.Runtime.Serialization;

[DataContract(Namespace = "http://www.siemens.com/simatic-s7-opcua")]
public class UDT_SemVer : IEncodeable
{
    public UDT_SemVer() { Initialize(); }

    [OnDeserializing]
    private void Initialize(StreamingContext context = default) { }

    [DataMember(Name = "Major", IsRequired = true, Order = 1)]
    public byte Major { get; set; }

    [DataMember(Name = "Minor", IsRequired = true, Order = 2)]
    public byte Minor { get; set; }

    [DataMember(Name = "Patch", IsRequired = true, Order = 3)]
    public byte Patch { get; set; }

    // TypeId must match the DataType NodeId on the server.
    // The "DT_" prefix is a Siemens S7 OPC UA convention for data type nodes;
    // the quoted name is the Siemens-specific identifier format.
    public ExpandedNodeId TypeId =>
        ExpandedNodeId.Parse(
            "nsu=http://www.siemens.com/simatic-s7-opcua;s=DT_\"UDT_SemVer\"");

    // BinaryEncodingId must match the Binary Encoding NodeId on the server.
    // The "TE_" prefix is the Siemens S7 OPC UA convention for type encoding nodes.
    public ExpandedNodeId BinaryEncodingId =>
        ExpandedNodeId.Parse(
            "nsu=http://www.siemens.com/simatic-s7-opcua;s=TE_\"UDT_SemVer\"");

    public ExpandedNodeId XmlEncodingId => ExpandedNodeId.Null;

    public void Encode(IEncoder encoder)
    {
        encoder.WriteByte("Major", Major);
        encoder.WriteByte("Minor", Minor);
        encoder.WriteByte("Patch", Patch);
    }

    public void Decode(IDecoder decoder)
    {
        Major = decoder.ReadByte("Major");
        Minor = decoder.ReadByte("Minor");
        Patch = decoder.ReadByte("Patch");
    }

    public bool IsEqual(IEncodeable? encodeable) =>
        encodeable is UDT_SemVer other &&
        Major == other.Major && Minor == other.Minor && Patch == other.Patch;


    public object Clone() => MemberwiseClone();
}
```

> **Important**: `BinaryEncodingId` must match the **Binary Encoding** NodeId
> returned by the server (visible in the OPC UA address space as the
> `DataTypeEncodingType` child node named `"Default Binary"`). The
> decoder uses this NodeId to look up the registered type.

#### Step 2 – Register the Type Before Reading

Register the type with the session's factory **before** reading any values that use it. The simplest way is to add the `Type` directly:

```csharp
// Create and connect the session
ISession session = await new DefaultSessionFactory(telemetry).CreateAsync(...);

// Register the custom type with the session's encodeable factory
session.Factory.Builder
    .AddEncodeableType(typeof(UDT_SemVer))
    .Commit();

// Now read – the stack decodes the ExtensionObject automatically
DataValue result = await session.ReadValueAsync(
    NodeId.Parse("ns=3;s=\"H35dispenser\".\"ID\".\"ElectricalVersion\""));

if (result.WrappedValue.TryGetValue(out ExtensionObject extObject) &&
    extObject.TryGetValue(out UDT_SemVer? semVer))
{
    Console.WriteLine($"Major={semVer.Major} Minor={semVer.Minor} Patch={semVer.Patch}");
}
```

You can also register all types from an entire assembly at once:

```csharp
session.Factory.Builder
    .AddEncodeableTypes(typeof(UDT_SemVer).Assembly)
    .Commit();
```

Or register multiple types individually in a single builder chain:

```csharp
session.Factory.Builder
    .AddEncodeableType(typeof(UDT_SemVer))
    .AddEncodeableType(typeof(UDT_AnotherType))
    .Commit();
```

> **Note**: `ComplexTypeSystem.LoadAsync()` is **not** required when using this
> approach. If you call `LoadAsync()` after registering your own types, the
> ComplexTypeSystem will skip types that are already registered in the factory.

### Approach 2: Source-Generated IEncodeable (Recommended for New Code)

Starting with version 2.0, you can annotate a POCO class with `[DataType]` and
optional `[DataTypeField]` attributes and the OPC UA source generator will
automatically generate the `IEncodeable` implementation for you. This eliminates
the need to hand-write `Encode`, `Decode`, `IsEqual`, and `Clone` methods.

See [Source-Generated Data Types](SourceGeneratedDataTypes.md) for full details.

```csharp
using Opc.Ua;

[DataType(Namespace = "http://www.siemens.com/simatic-s7-opcua",
          BinaryEncodingId = "s=TE_\"UDT_SemVer\"")]
public partial class UDT_SemVer
{
    [DataTypeField(Order = 1)]
    public byte Major { get; set; }

    [DataTypeField(Order = 2)]
    public byte Minor { get; set; }

    [DataTypeField(Order = 3)]
    public byte Patch { get; set; }
}
```

After adding the source generator NuGet package, the generated registration
extension method can be used:

```csharp
session.Factory.Builder
    .AddMyNamespaceDataTypes()
    .Commit();
```

### Approach 3: Runtime IStructure (No Pre-defined Types Required)

If you do not know the type structure at compile time, or prefer not to create
.NET types for every server type, use `ComplexTypeSystem` to load the type
definitions at runtime and access fields via the `IStructure` interface. This
requires no hand-written types.

See [Basic Usage](#basic-usage) for full loading, [lazy complex types](#lazy-complex-types-in-the-client)
for session-managed discovery, or [Advanced Usage](#advanced-usage) to load specific types yourself.

## Lazy complex types in the client

If a server exposes hundreds of custom types but you read only one `Vector`, the client needs the
definition of `Vector` and its fields, not the full catalogue. A recorder forwarding the same binary
value might never need a definition. See the [implementation map](#implementation-map) for the
service path and [subscription recovery](#subscription-recovery) for what happens after a reconnect.

For a structure, the decoder looks up the type in the type factory (`IEncodeableFactory`) by DataType
or encoding ID. The factory returns an `IEncodeableType` that creates an instance of the structure.
The structure implements `IEncodeable`. Its `Encode` and `Decode` methods specify which fields to write
and read. The codec is the `IEncoder` and `IDecoder` pair for a wire format such as Binary, XML or JSON.

Select one `ComplexTypeMode` per client session. The policy applies to application structures in service results,
history pages, events and monitored values. The stack still interprets the service message and its control
structures. For example, a `DataChangeNotification` is a container; the structured value inside each monitored
item is application data.

| Mode | Discovery | Application receives |
|---|---|---|
| `Manual` | None unless the application loads definitions. | Decoded values for registered types. Unknown types can remain encoded. |
| `Full` | Attempt to load the server's type system before returning the connected session. | Decoded values for registered and successfully loaded types. |
| `OnDemand` | Fetch missing definitions and dependencies as needed. | Decoded structures, or a delivery error with the original result. |
| `Explicit` | Fetch missing definitions when `ResolveAsync` needs them. | Encoded bodies even for registered types. |

Unconfigured sessions and `AddClient()` use `Manual` unless the session factory specifies a policy.
`WithComplexTypes()` selects `OnDemand`. `AddManagedClient()` defaults to `OnDemand` when the
transport supports per-request decoding and to `Manual` otherwise. Use
`WithComplexTypes(ComplexTypeMode.Manual)` to turn off automatic discovery, or
`WithComplexTypes(ComplexTypeMode.Full)` to [preload the model](#1-loading-all-custom-types-from-a-server).
If only part of the model loads in `Full` mode, the client logs a warning and keeps the types it loaded.
You can still call `ComplexTypeSystem.LoadAsync()` and `LoadTypeAsync()` directly.

`Full` waits for discovery on the initial connection. When the server session is recreated, the client
restores subscriptions and resumes publishing before it reloads types in the background. The reload
does not consume the subscription recovery timeout. A value received before its type is registered
can remain encoded. If discovery was interrupted, the next recovery retries it even when the same
server session is reactivated. A completed load with unsupported types does not trigger that retry.

Each `WithComplexTypes` call replaces the previous selection and its limits. An explicitly configured
session and its factory must agree. The session exposes the effective policy as `ComplexTypes`.
If you request `OnDemand` or `Explicit` on an unsupported transport, the client returns `BadNotSupported`.

On a legacy server, the first missing `DataTypeDefinition` can require loading **all** supported types from
the OPC Binary Schema dictionaries because the dictionaries can reference each other. This happens during
delivery in OnDemand mode or on the first `ResolveAsync` that needs the definition in Explicit mode.
Connecting, prefetching a monitored item's declaration and forwarding a compatible raw body do not trigger
the dictionary load. No additional configuration is needed. On demand, the client checks the number of
dictionaries and counts type declarations as it reads each schema. It stops at `MaxTypesPerLoad` rather
than parsing the remaining dictionaries or walking the full Structure subtype tree to prefetch encodings.
The client logs and skips an unreadable or malformed dictionary. Declarations scanned before a parse
error still count toward the limit. A description with multiple possible owners is skipped rather than
assigned to an arbitrary type.

The client caches the resulting types privately for the session generation. Other types from those
dictionaries are available without another download while cached. Eviction or a model change can require
another load. Access errors, timeouts and invalid definitions are not signals to switch to dictionaries.
If the dictionaries cannot supply a required type, delivery or resolution fails without repeating the service.

Use **OnDemand** for an application that reads fields or uses generated clients. Use **Explicit** for a recorder
or relay that rarely inspects the payload. Both options apply to standalone and managed sessions, including clients
created with `CreateBindingAsync`. The setting travels with each local request, so sessions sharing a connection can
make different choices. It does not change the server or the negotiated [transport](Transports.md).

### Read a structured value

```csharp
using Opc.Ua;
using Opc.Ua.Client;

await using ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .WithComplexTypes(ComplexTypeMode.OnDemand, options => options with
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

### Forward or explicitly resolve a retained body

```csharp
var factory = new DefaultSessionFactory(telemetry)
{
    ComplexTypes = new ClientComplexTypeOptions { Mode = ComplexTypeMode.Explicit }
};
await using ISession session = await factory.CreateAsync(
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

For direct construction use `new Session(complexTypes, channel, configuration, endpoint)` and await `OpenAsync`.
The constructor validates the policy without contacting the server. With DI, set
[`ManagedSessionOptions.ComplexTypes`](DependencyInjection.md#complex-types). The same immutable settings apply
after recreation; the cache and outstanding resolution tasks do not transfer to a replacement generation.

Explicit callers should use `DataValue`, `Variant` and `ExtensionObject` rather than a helper that requires a
decoded CLR type. `TryGetAsBinary`, `TryGetAsJson` and `TryGetAsXml` expose encoded bodies. A typed probe is not
a request to resolve. `ResolveAsync` returns a separate instance; reuse it when reading multiple fields. An unbound
raw body has no session from which to discover its definition. A stale body cannot be resolved against a successor.

Register application types before opening the session when possible. If a companion client registers types
later, the next lookup rebuilds the private cache from the new registrations. `ModelChangeTracker` also clears
the private definitions when supplied with the session, its built-in node cache or a redundant session with
an active leader. If a custom cache or stream does not identify a session, the application must refresh its
own definitions. When the cache changes during conversion, the client starts again from the received value
within the original timeout. It does not repeat the service request or invalidate open file handles.
Discovery never registers types with the shared channel's type factory. OnDemand decodes application
values after receipt, even for registered types. If decoding fails, the original service response remains
available. Handwritten `IEncodeable` types that contain nested application bodies must implement
`IVisitableEncodeable` or `IStructure`. Otherwise a nested capture fails resolution with `BadNotSupported`
rather than returning a partially resolved object.
The same applies when a generated `[DataType]` derives from an older assembly without a traversal helper.
If decoding the base captures a nested body, regenerate the base assembly and rebuild the derived type.
An inherited scalar or a nested body declared only by the derived type does not require that helper.

In Explicit mode, node reads still use the registered types to decode standard role permissions and
structure and enum definitions. Application values remain encoded. Generated proxies reject calls with typed
structure outputs before sending the request.
This includes scalar, array and matrix outputs backed by the `OptionSet` structure. Integer-backed
flags and outputs returned as raw `Variant` values do not trigger this check.
Use `CallAsync` with `Variant` arguments and resolve only the outputs you need. Typed helpers such as
`ListUsersAsync` and `DiTransferClient.StreamAsync` reject captured results with `BadNotSupported` instead
of reporting an empty list. Resolve a captured `StatusResult` before asking the classic monitored item
for an event field's diagnostic information.
If a generated proxy cannot convert a completed method's outputs to its declared CLR types,
`MethodOutputException.Response` retains the `CallResponse`, including the status and output arguments.
Inspect those results instead of retrying a method that may already have changed server state.
When writing a typed helper, call `ExtensionObjectResolution.RequireTypedValue(value)` before treating a
failed structure lookup as an absent value. If the operation changes server state before returning a typed
result, first select the target with `await ObjectTypeClient.RequireTypedOutputsAsync(session, ct)` and use it
throughout the operation. For example, `RegisterWeightAsync` and a bulk WoT upload with refresh reject
Explicit mode before the first change. To upload without a typed refresh, set `refresh: false`.
Session wrappers should implement `IApplicationValueDelivery` and return the active `TypedOutputSession`
or `null` for Explicit mode. Wrappers that must wait for a target implement `IAsyncApplicationValueDelivery`.
For example, a redundant client waits for a leader or cancellation before a typed call or file open.
Generated proxies use the selected session for the call and any instance-method fallback.
If a redundant client switches leaders during fallback, the proxy stops rather than sending to a different leader.

Avoid awaiting discovery in a subscription handler: copy the notification data you need, then process it outside
the ordered callback. The application owns any queue it creates.

Raw forwarding requires matching body encoding, profile and namespace/server mappings. For example, an Explicit
relay cannot copy Compact JSON into a Verbose Web API request without resolution. Even when the outer ID
matches, an embedded `NodeId` can mean something different after an index change. Resolve and map the value before
changing representation. A binary byte string embedded in JSON is not field-wise JSON. JSON and XML writers still
validate syntax; forwarding does not promise identical whitespace or zero copies. For an opaque relay,
the client checks each planned batch against the destination's encoding limits before dispatch. This
costs an extra encoding pass, but does not resolve the opaque bodies or require metadata. The check
reserves space for generated request handles and timestamps, so a message right at the size limit can
be rejected even if the next actual header would have been shorter.

OnDemand forwards an encoded `ExtensionObject` you constructed yourself without looking up its type.
You are responsible for its embedded identifiers because the client has no source session to compare.
OnDemand writes reject captured values from a session whose namespace or server indexes have a different
meaning at the destination. Resolve the value at the source and explicitly map the identifiers before submitting
the typed value. When a Web API response introduces a URI inside a captured JSON body, resolving it registers
the URI in the source session's tables, not just in a private type cache.

Compact JSON can omit every field of a structure whose fields have default values. An object containing
only `UaTypeId` is therefore ambiguous. Both lazy modes retain it even on a cold cache. OnDemand
resolves it before delivery; Explicit can forward it unchanged. If no definition is available, resolution
fails rather than silently discarding a possible default instance. Eager decoding is unchanged.

### Failure, buffering and limits

- In OnDemand mode, creating monitored items starts background discovery. The actual wire type can differ from
  the declaration. A cold first sample waits in subscription order, not in the Publish receive loop. Prefetch is
  an optimization, not a guarantee that metadata exists or a user may read it.
- Both subscription engines continue to receive Publish responses during discovery. A slow lookup delays later
  samples in the same partition. Server queues, retransmission limits and the client's ingress limits still apply.
  A server may already have discarded an acknowledged message when conversion fails. An error callback does not
  request a retransmission. With confirmed acknowledgements, retain the handle until the application has decided
  how to handle the failure. The library does not confirm it on the application's behalf.
- A local `ComplexTypeDeliveryException` after a service response is not a server rejection. It derives from
  `Exception`, not `ServiceResultException`, so a handler for a rejected service cannot mistake a local error
  for permission to retry. `StatusCode` describes the local failure. Inspect `Response`, `Paths` and
  `CleanupResult`; never automatically repeat a mutation. A local notification failure is reported
  via `ComplexTypeDeliveryFailed` rather than a successful raw callback. Inspect the original message when
  available. Acknowledgements are for whole messages, not individual values. See [subscriptions](Subscriptions.md).
- Operation limits can split a service into several wire requests. The client converts the combined response.
  If the session generation changes between batches, the client stops rather than sending the rest under a
  different identity. Earlier batches may already have changed the server.
- A managed session waits asynchronously for channel recovery before preparing an application request.
  If the transport drops during an idempotent request such as Read, the client can prepare it again with a
  fresh decoder. It does not retry Write or Call, or repeat a request because response conversion failed.
- When creating or modifying monitored items, inspect `RawFilterResult` and `FilterResultError` on the classic
  item status or the V2 `IMonitoredItemFilterResult` interface. A rejected filter can still carry diagnostics.
  On a rejected Classic modification with no new diagnostics, `FilterResult` shows the last accepted result.
  A failed filter-result conversion hides the typed result. It does not mean the server rejected the item.
  The error contains the original results and server-assigned identifiers.
  During initial creation, the classic client keeps the issued IDs, creates the monitored items and tries
  to enable publishing before reporting a subscription header or filter conversion error.
  The activation step has its own 10-second timeout, independent of caller
  cancellation. If activation also fails, check `CurrentPublishingEnabled` and the client log before retrying
  activation, not creation. The V2 client reports `SubscriptionState.Error` for a local failure in a
  subscription control response and keeps the server's revised settings instead of repeating the operation.
  Both engines apply received monitored-item deletion statuses even if the response header cannot be converted.
  They also use the received transfer results and available sequence numbers during recovery rather than
  recreating subscriptions solely because header conversion failed. V2 applies completed monitoring-mode and
  triggering changes before retrying any outstanding work.
- Resolution is bounded by `ResolutionTimeout`, cancellation and decoder limits. One unknown body that exceeds the
  byte-string limit may be impossible to retain, even if the decoder could read the structure directly
  into an instance of a registered type. Delivery is not a persistence or lossless replay mechanism.
- `TypeIdleTimeout` expires unused roots. `MaxCachedTypes` bounds distinct discovered types, including dependencies,
  not bytes or aliases. Set either to `null` to disable that policy. Eviction never unregisters a generated type
  or invalidates a delivered instance. A cold resolution can fetch metadata again. `MaxPendingTypes` and
  `MaxTypesPerLoad` bound discovery independently of cache capacity. Lazy discovery supports up to 16 encoding
  targets per DataType, including vendor encodings. Full and manual loading do not impose this limit.
- The session owns the cache. Retained data does not hold a live connection open. Only internal bounded-lifetime
  buffers are pooled. The policy is local to each wire request; it is not serialized, ambient or shared between
  sessions on the same channel. A custom channel without the required capability cannot opt in.

### Tuning and diagnostics

These `ClientComplexTypeOptions` settings apply to `OnDemand` and `Explicit`.

| Setting | Default | Effect |
|---|---:|---|
| `ResolutionTimeout` | 10 seconds | Deadline for discovery and nested conversion of a unit. |
| `MaxPendingTypes` | 1,024 | Pending keys. Demand can displace speculative work. |
| `MaxTypesPerLoad` | 256 | Counts dependencies and custom ancestors together. Also caps legacy dictionary entries. |
| `MaxBodiesPerDelivery` | 65,536 | Maximum opaque bodies across all rounds of one conversion. |
| `TypeIdleTimeout` | 5 minutes | Sliding expiry for unused roots. Set to `null` to disable it. |
| `MaxCachedTypes` | `null` | Optional capacity. Set it to bound retained registrations independently of time. |

The client can use a registered type on the first read. It reuses a discovered type while it remains cached.
Neither case requires a Browse, a metadata Read or a new type builder to decode the value. A nested value
can still introduce a different, unknown type. Monitored-item prefetch can also read the variable's `DataType`
attribute to find out which type it declares.

The cache holds **definitions, not values**. Each read can return different bytes. Each `ResolveAsync` returns
a fresh instance. Concurrent callers share metadata requests, not mutable values. Cancelling a waiter does
not cancel another caller's discovery. A set of dependencies larger than the cache can be decoded from a
temporary image if it fits `MaxTypesPerLoad`. The default builder
uses runtime structures and works without dynamic code. Evicting a registration cannot unload an individual CLR
type created by a custom Reflection.Emit builder.

The client meter reports `opc.ua.client.complextypes.` instruments: `metadata.requests`, `hits`, `joins`,
`evictions`, `cached`, `discovery.failures` and `resolution.duration` (milliseconds). Watch the duration alongside
subscription queue pressure. High eviction and request counts together can mean the active model exceeds the cache.
`TypeSystemClientTest.LazyReadOfServerDefinedStructureAsync` records separate first and subsequent read and resolve
times against the reference server. Compare with your model and network before setting a shorter deadline.

Use the [complex type benchmarks](../perf/README.md#complex-type-discovery-and-reads) to compare a fresh
session and its first read (`complex-load`) with repeated reads on a warm session (`complex-read`).
Measure Explicit both with and without `--resolve 1`. Without it the client receives the encoded value but
does not inspect its fields. For registered structures use `--scenario read --node-type structure --sessions 1`
and compare `--nodes 1`, `--nodes 10` and `--nodes 100`.
Retaining many small bodies can cost more than decoding known structures. Measure the savings from avoiding
discovery of unused types separately from the cost of each read.

#### Example: one server-defined Vector

The table compares delivery modes for one `Vector` on a local reference server. Each entry is the
median of five Release runs on Windows with .NET 10, a 5-second warmup and a 12-second measurement
window. Fresh sessions include connect, one read and disposal. Warm reads reuse a session.
CPU is client process time; bytes are managed allocations, not retained memory.

| Delivery | Fresh CPU (ms) | Fresh elapsed (ms) | Fresh bytes | Warm CPU (us) | Warm elapsed (us) | Warm bytes |
|---|---:|---:|---:|---:|---:|---:|
| Full | 14.66 | 14.89 | 3,972,330 | 69.94 | 64.86 | 1,912 |
| OnDemand | 6.92 | 5.13 | 686,716 | 74.20 | 66.89 | 3,495 |
| Explicit, receive without resolving | 5.34 | 4.11 | 281,691 | 71.49 | 64.47 | 2,200 |
| Explicit, resolve every read | 7.09 | 5.28 | 691,899 | 74.97 | 70.18 | 3,192 |

OnDemand saves 83% of first-cycle allocations by skipping unused definitions. On a warm read, full
loading decodes the new value directly from the response. OnDemand first retains the encoded body,
then decodes it into a private result so the original response remains available if decoding fails. Matching
binary results share a cache lookup and reuse the thread's decoder, but each still needs its own value.
Explicit avoids conversion only if the application does not resolve the body.

For this workload, OnDemand saves 3,285,614 bytes on the first cycle and costs 1,583 extra bytes per
subsequent read. That cancels out after about 2,076 more reads. This estimates cumulative allocation,
not elapsed time or live memory. The median warm working set is 87-91 MiB across modes. Explicit without
resolution saves 93% of first-cycle allocations but does not give the application a typed value.

#### Example: registered BuildInfo values

If all required types are **already registered** in the session's type factory, use `ComplexTypeMode.Manual`.
The client needs neither automatic discovery nor a full load.

The following control uses the same measurement settings as the `Vector` example. Each request reads
the same variable 1, 10 or 100 times. Its type, `BuildInfo`, is already registered.

| Delivery | Bytes for 1 | Bytes for 10 | Bytes for 100 | CPU for 1 (us) | CPU for 10 (us) | CPU for 100 (us) |
|---|---:|---:|---:|---:|---:|---:|
| Full | 536 | 2,119 | 17,950 | 68.28 | 74.83 | 122.99 |
| OnDemand | 2,247 | 9,115 | 76,291 | 73.05 | 80.00 | 165.43 |
| Explicit, receive without resolving | 1,607 | 5,709 | 46,733 | 70.19 | 73.47 | 119.41 |

From 1 to 100 results, each additional value costs about 176 bytes with full loading, 748 bytes with
OnDemand and 456 bytes with Explicit receipt. Increasing the batch size spreads the fixed cost of a
request across more results, but it does not eliminate the cost of retaining each value.

### Implementation map

1. `ClientApiGenerator` uses the same service definitions for Core's `ISessionClientMethods` and the
   client implementations. `Opc.Ua.Client` sets `StackSourceGeneratorMode` to `Client` to generate only
   the `Session` overrides, `SessionEngineContext` forwarders and `ComplexTypeServiceAdapter` methods.
   Without lazy loading, calls go straight to `SessionClientBatched`. With lazy loading, the adapter prepares
   the full request once and converts the combined response. Session lifecycle calls, Cancel and continuation
   point releases bypass conversion. `BatchClient` uses the session's operation limits and checks the original
   generation before each send. Each generation reuses its `ComplexValueOrigin` as the `IResponseContextFactory`.
   The transport stores the factory with each wire request, not on the shared channel. It creates a
   decoder context for the matching response only.
   As the `IExtensionObjectCapturePolicy`, `ComplexValueOrigin` selects which fields to capture and holds
   the original mapping and a weak reference to the session generation, not a connection.
   The synchronous decoder stores the type identifier, encoding and owned body in an `ExtensionObject`.
   For a buffered OnDemand Read, the decoder can copy several binary bodies into disjoint slices of
   an owned block. The allocation limit starts at 512 bytes and grows with the bytes received, up to
   16 KiB per block. Bodies that do not fit use separate storage. Explicit bodies stay independent
   so retaining one cannot keep the rest of the batch alive.
   Never make service requests inside an encoder or decoder. The receive loop must remain free to process
   the metadata response.
2. `ComplexTypeCoordinator` decodes matching cached binary results into a private result array. Each replay
   gets its own decoder state. A batch can share a template only when its factory, mappings, policy and
   effective limits match. A leaf structure has no child values to visit. A runtime `Structure` with only
   primitive fields also qualifies. `ResolveAsync` returns these values without building a wrapper.
   Otherwise `ComplexValueWalker` collects the next set of opaque bodies under the same deadline and body
   count as the outer decode. Generated visitors follow the active fields, including nested structures,
   arrays, matrices and method arguments.
   A newly decoded structure can reveal another set of runtime types. Handwritten `IEncodeable` types
   that carry application values can implement `IVisitableEncodeable.VisitFields(IEncodeableVisitor)`
   to expose those fields in wire order. The walker also handles runtime `IStructure` values directly.
3. `LazyTypeCache` resolves encoding IDs to DataTypes and stages the required definitions with
   `ComplexTypeSystem.LoadOnDemandAsync`. Metadata calls use a separate generation-checked client without a
   delivery policy, so a metadata read never starts another round of automatic discovery. When a group fails
   discovery, callers waiting on only part of it can retry those metadata keys without replaying their services.
   Cancelling one waiter does not cancel a shared lookup. The worker publishes its registration image only
   after validating the dependencies. A decoder already using that image can finish even after eviction.
   Apply the [deadline and body count](#tuning-and-diagnostics) to the whole operation, not to each field.
4. The coordinator converts a private copy and returns it only after all rounds succeed. The session decorator
   lets the subscription engine receive Publish and Republish responses before conversion. The engine can
   then record a recovered sequence number and report any conversion error during ordered dispatch.
   Public `PublishAsync` and `RepublishAsync` calls apply the session's delivery policy before returning. In Explicit
   mode, conversion waits for the application to call `ResolveAsync`.

#### Subscription recovery

In `OnDemand` mode, creating a monitored item queues its declared DataType for prefetch. A variable
declared as `Structure` can still return an unexpected subtype. The subscription worker waits for conversion
before updating item caches or invoking callbacks. The Publish receive loop continues independently.

If message 2 is waiting for a type when message 3 arrives, do not deliver 3 first. After reconnect the
old decoder may no longer be usable. Check both the gap buffer and the incoming queue for an original
before requesting another copy with Republish. An empty transfer list means the server has no copies.
Reactivation of the same session supplies no list, so the worker can still try Republish. A response
decoded before reactivation can arrive after it; the live session can recover it without a second activation.
If the channel drops during discovery, the worker keeps the sequence for recovery even if the session
has not yet received the reconnect callback.

- **Classic:** The worker waits up to 10 seconds for session and channel recovery, including managed reconnect
  backoff, then tries once in the original delivery slot. With `RepublishAfterTransfer`, a live transfer
  reserves advertised copies until conversion finishes. If the old decoder fails, the new session requests
  the replacement and applies its own delivery policy. Buffered successors wait for earlier gaps. After three
  unsuccessful Republish attempts on a blocking gap, the worker signals `MessagesLost` and advances.
  The target engine queues the acknowledgement for the same subscription lifetime.
- **V2:** Before delivering a transferred message, the worker checks again for earlier originals that arrived
  during conversion. After a transient failure, the next Publish or keep-alive triggers a retry before newer data.
  Repeated advertisements share the limit of three attempts per sequence, even without a local original.
  If the server no longer has the missing message, the client can still accept an in-flight original
  during the normal gap timeout.
  After exhausting recovery, the worker advances rather than delivering the missing value out of order.

The failure observer receives local conversion errors. The client logs failed Republish calls separately.
A model refresh alone must not retire file handles or acknowledgements. Bounded queues on both sides mean
that recovery cannot guarantee lossless delivery.

#### Extending the client

Start with `ComplexTypeModeMatrixTests` for delivery policies, `LazyTypeCacheTests` for discovery and
`MessageProcessorTests` for ordered delivery. Exercise both a cold and a warm cache. For a mutation, have
the server return success with an undecodable field. Check the retained response and the number of wire
calls: a projection error must not replay `Call`, `Write` or `CreateSubscription`. Record issued identifiers
before observing late cancellation and release unreturned handles only through the issuing session.

## Advanced Usage

### Loading Specific Types

Instead of loading all types, you can load specific types or namespaces:

#### Load a Specific Type

```csharp
using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);

// Load a specific type by NodeId
ExpandedNodeId typeNodeId = ExpandedNodeId.Parse("ns=2;i=3001");
IType? systemType = await complexTypeSystem.LoadTypeAsync(typeNodeId);

if (systemType != null)
{
    Console.WriteLine($"Loaded type: {systemType.XmlName}");
}
```

#### Load a Specific Type with Subtypes

```csharp
// Load a type and all its subtypes
ExpandedNodeId typeNodeId = ExpandedNodeId.Parse("ns=2;i=3001");
IType? systemType = await complexTypeSystem.LoadTypeAsync(typeNodeId, subTypes: true);
```

#### Load All Types from a Namespace

```csharp
using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);

// Load all custom types from a specific namespace
string namespaceUri = "http://mycompany.com/MyCustomTypes";
bool success = await complexTypeSystem.LoadNamespaceAsync(namespaceUri);

if (success)
{
    Console.WriteLine($"Successfully loaded types from namespace: {namespaceUri}");
}
```

### Working with Complex Type Properties

The `IStructure` interface provides flexible access to complex type fields.
The examples below assume the decoded body of an `ExtensionObject`:

```csharp
extensionObject.TryGetValue(out IEncodeable? body);
```

#### Access by Name

```csharp
if (body is IStructure complexType)
{
    // Get property value by name
    Variant value = complexType["PropertyName"];

    // Set property value by name
    complexType["PropertyName"] = newValue;
}
```

#### Access by Index

```csharp
if (body is IStructure complexType)
{
    // Get property value by index
    Variant value = complexType[0];

    // Set property value by index
    complexType[0] = newValue;
}
```

#### Enumerate Properties

```csharp
if (body is IStructure complexType)
{
    // Enumerate with detailed information
    foreach (IStructureField property in complexType.GetFields())
    {
        Console.WriteLine($"Property: {property.Name}");
        Console.WriteLine($"  Type: {property.TypeInfo}");
        Console.WriteLine($"  IsOptional: {property.IsOptional}");
        Console.WriteLine($"  Value: {complexType[property.Name]}");
    }
}
```

### Handling Enumeration Types

Custom enumerations are also supported:

```csharp
// After loading the type system, enum values are automatically decoded
DataValue dataValue = await session.ReadValueAsync(enumNodeId);

if (dataValue.WrappedValue.TryGetValue(out EnumValue enumValue))
{
    // The value is the numeric representation
    Console.WriteLine($"Enum value: {enumValue}");

    // You can also get the enum type from the factory
    ExpandedNodeId enumTypeId = ...;
    if (session.Factory.TryGetEnumeratedType(enumTypeId, out IEnumeratedType enumType))
    {
        Console.WriteLine($"Enum type: {enumType.XmlName}");
    }
}
```

### Type Information and Introspection

#### Get All Loaded Types

```csharp
using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);
await complexTypeSystem.LoadAsync();

// Get all types that were dynamically created
IReadOnlyList<XmlQualifiedName> definedTypes = complexTypeSystem.GetDefinedTypes();

foreach (XmlQualifiedName type in definedTypes)
{
    Console.WriteLine($"Type: {type.Namespace}.{type.Name}");
}
```

#### Get Type Definitions

```csharp
// Get the DataTypeDefinition for a specific type
ExpandedNodeId dataTypeId = ExpandedNodeId.Parse("ns=2;i=3001");
var definitions = complexTypeSystem.GetDataTypeDefinitionsForDataType(dataTypeId);

foreach (var kvp in definitions)
{
    Console.WriteLine($"NodeId: {kvp.Key}");
    Console.WriteLine($"Definition: {kvp.Value}");
}
```

#### Get Loaded Data Type IDs

```csharp
// Get all NodeIds for loaded data types
IEnumerable<ExpandedNodeId> dataTypeIds = complexTypeSystem.GetDefinedDataTypeIds();

foreach (var dataTypeId in dataTypeIds)
{
    Console.WriteLine($"Loaded type: {dataTypeId}");
}
```

### Using Custom Type Factories

You can provide a custom type factory for advanced scenarios:

```csharp
// Create a custom factory (implement IComplexTypeFactory)
IComplexTypeFactory customFactory = new MyCustomComplexTypeFactory();

// Use it with the ComplexTypeSystem
using var complexTypeSystem = ComplexTypeSystem.Create(
    session, customFactory, session.MessageContext.Telemetry);
await complexTypeSystem.LoadAsync();
```

If a factory reserves names or makes types visible before registration, implement
`IDiscardableTypeFactory`. The loader calls `CommitType` after registration. It calls
`DiscardType` if the model changes during emission, or if emission fails. The type
argument is `null` when the builder threw before it returned a type. Discard only the
pending attempt. Keep previously registered types available.

If your factory wraps another factory, forward both calls:

```csharp
public sealed class FactoryDecorator(IDiscardableTypeFactory inner) : IDiscardableTypeFactory
{
    public IComplexTypeBuilder Create(string targetNamespace, int targetNamespaceIndex, string? moduleName = null)
        => inner.Create(targetNamespace, targetNamespaceIndex, moduleName);

    public IReadOnlyList<IType> GetTypes() => inner.GetTypes();

    public void CommitType(QualifiedName name, IEncodeableType type) => inner.CommitType(name, type);

    public void DiscardType(QualifiedName name, IEncodeableType? type) => inner.DiscardType(name, type);
}
```

### Working with Telemetry and Logging

Pass the session's telemetry context, or an application-provided `ITelemetryContext`,
to the factory. The type system logs loading diagnostics through that context.

```csharp
ITelemetryContext telemetry = session.MessageContext.Telemetry;
using var complexTypeSystem = ComplexTypeSystem.Create(session, telemetry);
await complexTypeSystem.LoadAsync();
```

Keep the type system alive while loading types, and dispose it afterward even if
loading fails. Loaded types remain registered with the session's factory.

## Common Patterns

### Pattern 1: One-Time Type Loading at Session Start

After establishing a session with the [managed client API](Sessions.md), load
its types before reading custom values:

```csharp
await using ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .ConnectAsync(ct);
using var complexTypeSystem = ComplexTypeSystem.Create(session, telemetry);
await complexTypeSystem.LoadAsync(ct: ct);
```

Keep the session alive for subsequent reads. Disposing the loader releases its
resolver, not the types registered in the session.

### Pattern 2: Lazy Loading on Demand

For [session-managed lazy loading](#lazy-complex-types-in-the-client), choose a delivery policy when connecting.
If you already know the DataType and want to control when it loads, call `LoadTypeAsync` before reading the value:

```csharp
using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);
IType? loadedType = await complexTypeSystem.LoadTypeAsync(typeNodeId);
if (loadedType == null)
{
    throw new InvalidOperationException("The server DataType could not be loaded.");
}
DataValue value = await session.ReadValueAsync(variableNodeId);
```

Coordinate concurrent loading at the application's session boundary rather than
using an unsynchronized Boolean flag. See [type system caching](#type-system-caching)
for reuse guidance.

### Pattern 3: Reading Multiple Complex Values

```csharp
public async Task ReadMultipleComplexValuesAsync(IList<NodeId> nodeIds)
{
    // Load types once
    using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);
    await complexTypeSystem.LoadAsync();

    // Read all values
    ArrayOf<ReadValueId> nodesToRead = nodeIds.Select(id => new ReadValueId
    {
        NodeId = id,
        AttributeId = Attributes.Value
    }).ToArray();

    var response = await session.ReadAsync(
        null,
        0,
        TimestampsToReturn.Both,
        nodesToRead,
        CancellationToken.None
    );

    // Process results
    for (int i = 0; i < response.Results.Count; i++)
    {
        var dataValue = response.Results[i];
        if (dataValue.WrappedValue.TryGetValue(out ExtensionObject extensionObject) &&
            extensionObject.TryGetValue(out IEncodeable? body) &&
            body is IStructure complexType)
        {
            Console.WriteLine($"NodeId: {nodeIds[i]}");
            foreach (IStructureField property in complexType.GetFields())
            {
                Console.WriteLine($"  {property.Name}: {complexType[property.Name]}");
            }
        }
    }
}
```

## Error Handling

### Handling Type Loading Failures

```csharp
try
{
    using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);
    bool success = await complexTypeSystem.LoadAsync(throwOnError: true);

    if (success)
    {
        Console.WriteLine("All types loaded successfully");
    }
    else
    {
        Console.WriteLine("Some types could not be loaded");
    }
}
catch (ServiceResultException ex)
{
    Console.WriteLine($"Failed to load types: {ex.Message}");
    // Handle error appropriately
}
```

### Handling Missing Type Definitions

```csharp
// Try to load a specific type
using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);
IType? systemType = await complexTypeSystem.LoadTypeAsync(typeNodeId, throwOnError: false);

if (systemType == null)
{
    Console.WriteLine($"Type {typeNodeId} could not be loaded");
    // Fall back to reading as ExtensionObject with opaque body
}
```

## Performance Considerations

### Type System Caching

The [session-local lazy cache](#tuning-and-diagnostics) is separate from the eager registrations described below.

- The `ComplexTypeSystem` loads types once and caches them in the session's factory
- Subsequent reads/writes use the cached types automatically
- Types remain available for the lifetime of the session

### Minimizing Load Time

```csharp
// Load only enumerations (faster)
using var complexTypeSystem = ComplexTypeSystem.Create(session, session.MessageContext.Telemetry);
await complexTypeSystem.LoadAsync(onlyEnumTypes: true);

// Or load only specific namespaces
await complexTypeSystem.LoadNamespaceAsync("http://mycompany.com/MyTypes");
```

### Batch Operations

When reading multiple values with complex types, read them in batches to minimize round-trips:

```csharp
// Read multiple values in one call (nodesToRead is an ArrayOf<ReadValueId>)
var response = await session.ReadAsync(
    null,
    0,
    TimestampsToReturn.Both,
    nodesToRead,
    CancellationToken.None
);
```

## Troubleshooting

### Types Not Loading

**Problem**: `LoadAsync()` completes but types are not available

**Solutions**:

- Verify the server supports DataTypeDefinition or provides type dictionaries
- Check server logs for encoding/dictionary availability
- Use verbose logging to see what types are discovered

```csharp
// Enable detailed logging through telemetry context
var telemetry = session.MessageContext.Telemetry;
using var complexTypeSystem = ComplexTypeSystem.Create(session, telemetry);

// The ComplexTypeSystem will log detailed information during type loading
await complexTypeSystem.LoadAsync();
```

### Values Still Encoded as ExtensionObject

**Problem**: Values are read as `ExtensionObject` with opaque body instead of structured types

**Solutions**:

- In `Explicit` mode, this is expected.
  [Call `ResolveAsync` on the retained body](#forward-or-explicitly-resolve-a-retained-body).
- If using `ComplexTypeSystem`: ensure `LoadAsync()` was called before reading the value,
  verify the type is actually loaded with `complexTypeSystem.GetDefinedTypes()`,
  and check if the server's type definition is complete and valid.
- If using a hand-written `IEncodeable` (Approach 1): ensure the type is registered with
  `session.Factory.Builder.AddEncodeableType(typeof(YourType)).Commit()` **before** reading.
  The `BinaryEncodingId` on your type must exactly match the Binary Encoding NodeId reported
  by the server — use a generic OPC UA client (e.g. UA Expert) to inspect the correct NodeId.
- If using source-generated types (Approach 2): ensure the generated `Add...DataTypes()`
  extension method is called on `session.Factory.Builder` before reading.

### Performance Issues

**Problem**: Type loading takes too long

**Solutions**:

- Load only required namespaces instead of all types
- Load types once at session start rather than on-demand
- Consider caching type information across sessions if reconnecting frequently

## Server-Side Complex Types

Servers can build the same dynamic stand-in encodeables for custom DataTypes
in their address space. This is useful when a server loads a NodeSet2 at
**runtime** and its DataTypes have no compiled .NET types. Without a matching
encodeable, the server cannot encode or decode instances of those DataTypes.

Server-side complex types prime the server's `IEncodeableFactory` with
stand-ins built from each custom DataType's `DataTypeDefinition` attribute.
This reuses the client's NativeAOT-friendly `ComplexTypeSystem` path in
`Opc.Ua.Core.Schema`. `StandardServer` runs this by default; control it with
`LoadComplexTypes`.

The server uses compiled, source-generated DataTypes as-is because the
generator already registers them in `IEncodeableFactory`. It builds stand-ins
only for DataTypes missing from the factory, such as types loaded from a
NodeSet at runtime.

If you are using [Runtime NodeSets](RuntimeNodeSets.md), the server-side complex-type pass runs automatically after startup imports and before each live lifecycle generation is published. No extra configuration is needed. See [RuntimeNodeSets.md](RuntimeNodeSets.md) for startup and live add/reload/remove semantics, compatible DataType rules, and the stream ownership contract.

### How compiled types reach the factory

Compiled DataTypes register explicitly, not through reflection. The OPC UA
source generator emits an `Add<Namespace>(this IEncodeableFactoryBuilder)`
extension for each namespace. A node manager calls the extension while it
builds its address space, for example
`Server.Factory.Builder.AddTestData().Commit()`.

Node managers finish starting before `OnNodeManagerStartedAsync` runs.
Therefore, all source-generated types are already in `server.Factory` when
the complex-type pass executes. `ComplexTypeSystem` finds these types with
`TryGetType` or `TryGetEncodeableType` and skips them. It creates stand-ins
only for runtime-loaded DataTypes that remain.

### Configuring via dependency injection (recommended)

Complex-type loading is on by default. Use the fluent `AddComplexTypeSystem()` extension when configuring the hosted server to tune the pass and expose the primed factory as a DI-resolvable schema `IDataTypeDefinitionResolver`:

```csharp
using Microsoft.Extensions.DependencyInjection;

builder.Services
    .AddOpcUa()
    .AddServer(options => { /* ... */ })
    .AddNodeManager<MyRuntimeNodeSetNodeManagerFactory>()
    .AddComplexTypeSystem();  // build stand-ins for runtime-loaded DataTypes
```

The pass runs once after the server builds its address space and before it
accepts connections. Clients therefore do not encounter custom values that
they cannot decode.

The server also exposes the primed `IEncodeableFactory` as a schema
`IDataTypeDefinitionResolver` through `EncodeableFactoryDefinitionSource`.
This lets the server produce schemas directly from the factory without
populating a separate registry or walking the address space. If a
`DataTypeDefinitionRegistry` is registered, for example through
`AddSchemaGeneration()` for schema-only types without an encodeable, the
server composes it as a fallback.

Options can be configured:

```csharp
.AddComplexTypeSystem(options =>
{
    options.Enabled = true;        // load complex types on startup (default)
    options.OnlyEnumTypes = false; // also build structured types (default)
    options.ThrowOnError = false;  // log and continue on failures (default)
});
```

### Direct usage without dependency injection

For servers that are not hosted through dependency injection, no extra type is required: `StandardServer` loads complex types by default (`LoadComplexTypes`), so a plain instance already builds the stand-ins once its address space is available:

```csharp
var server = new StandardServer(telemetry);
await application.StartAsync(server);
```

Opt out by setting `server.LoadComplexTypes = false` before starting. To customize the pass — for example to load only enumerations — override `OnNodeManagerStartedAsync` in a `StandardServer` subclass and drive it yourself instead of calling `base` (which would run the default pass):

```csharp
protected override async ValueTask OnNodeManagerStartedAsync(
    IServerInternal server, CancellationToken cancellationToken)
{
    var options = new ServerComplexTypeOptions { OnlyEnumTypes = true };
    await server
        .LoadComplexTypesAsync(server.Telemetry, options, cancellationToken: cancellationToken)
        .ConfigureAwait(false);
}
```

`IServerInternal.LoadComplexTypesAsync(...)` can also be invoked directly on a running server to (re)build the stand-ins on demand. It drives the shared `ComplexTypeSystem` with an `AddressSpaceComplexTypeResolver` that surfaces the server's DataType nodes and their `DataTypeDefinition` attributes, and returns an `IDataTypeDefinitionResolver` backed by the primed factory. Because the runtime stand-ins (and the generated types) expose their definition via `IDataTypeDefinitionSource`, the encodeable factory itself is the source of truth for data type definitions — the `DataTypeDefinitionRegistry` is only needed for *schema-only* types that have no encodeable.

## API Reference

### ComplexTypeSystem Class

The main class for managing complex types.

#### Constructors

```csharp
// The ComplexTypeSystem type is defined in Opc.Ua.Core.Schema (namespace Opc.Ua).

// Create with a complex type resolver and telemetry (uses the default DefaultComplexTypeFactory)
ComplexTypeSystem(IComplexTypeResolver complexTypeResolver, ITelemetryContext telemetry)

// Create with a resolver, a custom type builder factory and telemetry
ComplexTypeSystem(IComplexTypeResolver complexTypeResolver, IComplexTypeFactory complexTypeBuilderFactory, ITelemetryContext telemetry)

// As above; ownsResolver: true makes Dispose() also dispose the resolver. The other
// constructors leave a caller-supplied resolver with the caller.
ComplexTypeSystem(IComplexTypeResolver complexTypeResolver, IComplexTypeFactory complexTypeBuilderFactory, ITelemetryContext telemetry, bool ownsResolver)

// Client factory helpers (Opc.Ua.Client, namespace Opc.Ua.Client.ComplexTypes) bind a
// ComplexTypeSystem to a session through a NodeCacheResolver with its own node cache.
// The returned system owns that resolver, so dispose it when done loading types:

// Uses the default, NativeAOT friendly type builder
static ComplexTypeSystem ComplexTypeSystem.Create(ISession session, ITelemetryContext telemetry)

// Uses a caller-provided type builder, e.g. the Reflection.Emit ComplexTypeBuilderFactory
// (requires the OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes package)
static ComplexTypeSystem ComplexTypeSystem.Create(ISession session, IComplexTypeFactory complexTypeBuilderFactory, ITelemetryContext telemetry)
```

#### Methods

```csharp
// Load all custom types from the server
ValueTask<bool> LoadAsync(bool onlyEnumTypes = false, bool throwOnError = false, CancellationToken ct = default)

// Load a specific type with optional subtypes
Task<IType?> LoadTypeAsync(ExpandedNodeId nodeId, bool subTypes = false, bool throwOnError = false, CancellationToken ct = default)

// Load all types from a namespace
Task<bool> LoadNamespaceAsync(string ns, bool throwOnError = false, CancellationToken ct = default)

// Get all dynamically created type names
IReadOnlyList<XmlQualifiedName> GetDefinedTypes()

// Get all loaded data type NodeIds
IEnumerable<ExpandedNodeId> GetDefinedDataTypeIds()

// Get data type definitions for a type
NodeIdDictionary<DataTypeDefinition> GetDataTypeDefinitionsForDataType(ExpandedNodeId dataTypeId)

// Clear the data type cache
void ClearDataTypeCache()
```

#### Properties

```csharp
// Get the loaded data type dictionaries
NodeIdDictionary<DataDictionary> DataTypeSystem { get; }
```

### IStructure Interface

Interface for accessing properties of complex types.

```csharp
// Access property by zero-based index
Variant this[int index] { get; set; }

// Access property by name
Variant this[string name] { get; set; }

// Get property names
IReadOnlyList<IStructureField> GetFields()

```

### IStructureField Interface

Provides metadata about a property in a complex type.

```csharp
string Name { get; }                      // Property name
bool IsOptional { get; }                  // Whether field is optional
TypeInfo TypeInfo { get; }                // Type info of the field
```

## Known Limitations

1. **OptionSet Support**: Concrete Structure-backed sub-types of the abstract `OptionSet` DataType (`i=12755`, e.g. `AccessRights`, `CarExtras`) are automatically registered by the default `ComplexTypeSystem` builder as `Opc.Ua.Encoders.OptionSet` runtime instances, driven by either the `EnumDefinition` carried in `DataTypeDefinition` or a fallback synthesized from the `OptionSetValues` property. The runtime class exposes the two canonical `Value` / `ValidBits` ByteStrings plus bit accessors keyed by field name or bit index. Per Part 3 §8.40 / §3.2.8, the overall ByteString length is fixed by the sub-type's declared bits (exposed as `ByteLength`); setting a bit outside that range throws `ArgumentOutOfRangeException`. Remaining limitations:
   - UInteger-backed OptionSet DataTypes (DataTypes deriving from an unsigned integer with `IsOptionSet=true`) continue to be represented as their underlying unsigned integer in a `Variant` — no per-bit metadata is surfaced.
   - The legacy Reflection.Emit builder in `Opc.Ua.Client.ComplexTypes` throws `NotSupportedException` for OptionSet sub-types; switch to the default builder (`ComplexTypeSystem.Create(session, telemetry)`) for OptionSet support.
2. **Legacy Dictionary Support**: Some OPC UA 1.03 structured types that cannot be mapped to OPC UA 1.04 definitions are ignored
3. **Type Modifications**: Once loaded, types cannot be dynamically updated during a session. Reconnect to reload modified types.

## Additional Resources

- [OPC UA Specification Part 3 - Address Space Model](https://reference.opcfoundation.org/Core/Part3/)
- [OPC UA Specification Part 5 - Information Model](https://reference.opcfoundation.org/Core/Part5/)
- [OPC UA Specification Part 6 - Mappings](https://reference.opcfoundation.org/Core/Part6/)
- [OPC Foundation .NET Standard Samples](https://github.com/OPCFoundation/UA-.NETStandard-Samples)
- [NuGet Package: OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes](https://www.nuget.org/packages/OPCFoundation.NetStandard.Opc.Ua.Client.ComplexTypes/)

## See Also

- [Source-Generated Data Types](SourceGeneratedDataTypes.md) - Auto-generate IEncodeable implementations from annotated POCO classes
- [Developer Guide](DeveloperGuide.md#packages-platform-support-and-versioning) - Building, testing, platform support, packages, and versioning
- [Diagnostics Documentation](Diagnostics.md) - Logging, telemetry, audit events, server diagnostics, and packet capture
- [Console Reference Client](../samples/Reference/ConsoleReferenceClient/README.md) - Example client implementation
