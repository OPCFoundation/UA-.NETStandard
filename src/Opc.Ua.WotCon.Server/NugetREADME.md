<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC UA .NET Standard — WoT Connectivity server

`OPCFoundation.NetStandard.Opc.Ua.WotCon.Server` is the server-side
helper library for the OPC UA Web of Things Connectivity information
model (OPC 10100-1). It plugs a WoT-conformant
`AsyncCustomNodeManager` plus pluggable file-system / Thing-Description
providers into a `StandardServer` so the standard
`AssetConnectionManagement` object is exposed without per-server
boilerplate.

The optional [WoT observability delivery host](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/WotObservability.md)
accepts mapped OTLP/HTTP JSON records for an active registry publication.
Call `AddWotOtlpDelivery` and provide an export policy and endpoint allow-list.
Registration alone neither acquires data nor initiates an export.

## Overview

Reference this package from a custom server that needs to expose
WoT-configured asset connections. The split provider model
(FileSystem, ThingDescription, ConnectionStore) lets each backing
store be swapped independently.

The package also hosts the WoT Connectivity 1.1 registry materialization
coordinator and generic target-mapping runtime. Prepared binding plans are
wired onto runtime-loaded NodeSet generations, channels open lazily, local
monitored items sample the async read handlers, and shadow reload keeps
existing monitored items on the retired generation until they drain.

Custom `IWotTargetVariableResolver` implementations can await address-space
lookups in `ResolveAsync` during projection activation. Register the
implementation as `IWotTargetVariableResolver` on all supported frameworks.

File-backed registries also expose optional prepared metadata commits using
validated generation and immutable-content lease evidence. Projection updates
avoid rereading independent blob content without bypassing manifest conflicts
or content integrity; unsupported providers do not advertise isolated commits.
See [prepared registry metadata commits](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/WotCon.md#prepared-registry-store)
for capability, platform, lifetime, and persistence-outcome contracts.

## Target frameworks

`net48`, `net10.0`,
`net11.0`.

## Additional documentation

See the [main repository README](https://github.com/OPCFoundation/UA-.NETStandard)
and the [WoT Connectivity guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/WotCon.md).
See also the [WoT protocol bindings guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/WotBindings.md)
and [WoT aggregation sample](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/samples/WotCon/README.md).
