<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# High Availability and OPC UA Redundancy

This guide explains how the OPC UA .NET Standard high-availability APIs
implement OPC 10000-4 §6.6 Redundancy. It covers server, client,
subscription, and session redundancy, plus [Kubernetes](Kubernetes.md)
and active/active extensions. Worked examples are in
`samples/Redundancy/RedundantServer` and
`samples/Redundancy/RedundantClient`.

Redundancy and high availability are opt-in. Add the relevant
`OPCFoundation.NetStandard.Opc.Ua.Redundancy.*` NuGet package to your
application, such as `OPCFoundation.NetStandard.Opc.Ua.Redundancy.Server`
or `.Client`. The standard `OPCFoundation.NetStandard.Opc.Ua.Client` and
`OPCFoundation.NetStandard.Opc.Ua.Server` libraries alone do not provide
OPC UA redundancy.

For distributed PubSub active/standby publishers and subscribers, see the PubSub counterpart: [PubSub High Availability](PubSubHighAvailability.md).

## Contents

- [Redundancy overview (as per Part 4 §6.6.1)](#redundancy-overview-as-per-part-4-661)
- [Server redundancy (as per Part 4 §6.6.2)](#server-redundancy-as-per-part-4-662)
  - [Server.ServerRedundancy model](#serverserverredundancy-model)
  - [Add\* and Use\* API convention](#add-and-use-api-convention)
- [ServiceLevel and load balancing (as per Part 4 §6.6.2.4.2 and §6.6.2.4.3)](#servicelevel-and-load-balancing-as-per-part-4-66242-and-66243)
- [Non-transparent failover modes and client actions (as per Part 4 §6.6.2.4.5)](#non-transparent-failover-modes-and-client-actions-as-per-part-4-66245)
- [Manual failover and Maintenance (as per Part 4 §6.6.5)](#manual-failover-and-maintenance-as-per-part-4-665)
- [HotAndMirrored and Transparent state mirroring](#hotandmirrored-and-transparent-state-mirroring)
  - [Configure the freshness authority](#configure-the-freshness-authority)
  - [Active/passive address-space consistency](#activepassive-address-space-consistency)
  - [Strong active/passive historian](#strong-activepassive-historian)
- [Client redundancy (as per Part 4 §6.6.3)](#client-redundancy-as-per-part-4-663)
- [Network redundancy (as per Part 4 §6.6.4)](#network-redundancy-as-per-part-4-664)
- [Beyond §6.6: distributed extensions](#beyond-66-distributed-extensions)
  - [Process-local lease publication authority](#process-local-lease-publication-authority)
  - [Dynamic peer discovery (beyond §6.6, opt-in)](#dynamic-peer-discovery-beyond-66-opt-in)
  - [Sharing values across replicas: distributed value cache (beyond §6.6, opt-in)](#sharing-values-across-replicas-distributed-value-cache-beyond-66-opt-in)
  - [Shared certificate stores (distributed trust lists) (beyond §6.6, opt-in)](#shared-certificate-stores-distributed-trust-lists-beyond-66-opt-in)
  - [Distributed PushManagement transactions (beyond §6.6, opt-in)](#distributed-pushmanagement-transactions-beyond-66-opt-in)
  - [GetEndpoints load direction (beyond §6.6, opt-in)](#getendpoints-load-direction-beyond-66-opt-in)
  - [Client-side high availability (replica sets)](#client-side-high-availability-replica-sets)
- [Kubernetes deployment](#kubernetes-deployment)
- [Samples](#samples)
- [Security considerations](#security-considerations)
  - [Record context and plaintext ownership](#record-context-and-plaintext-ownership)
  - [Shared application identity](#shared-application-identity)

## Redundancy overview (as per Part 4 §6.6.1)

OPC UA defines three independent but composable redundancy dimensions: **server redundancy** gives clients multiple servers that expose the same data, **client redundancy** lets backup clients take over work from an active client, and **network redundancy** gives a client and server more than one communication path. The stack implements standardized discovery and failover metadata in the core server/client packages, and adds opt-in distributed state through `OPCFoundation.NetStandard.Opc.Ua.Redundancy.Server`.

Server redundancy is either **transparent** or **non-transparent**. In transparent redundancy, the redundant set looks like one server and failover is hidden from the client. In non-transparent redundancy, each server has its own identity and endpoint, and the client reads `Server.ServerRedundancy` plus `Server.ServiceLevel` to decide what to do.

## Server redundancy (as per Part 4 §6.6.2)

`Opc.Ua.RedundancySupport` is the stack enum published by `Server.ServerRedundancy.RedundancySupport` and consumed by the client. The modes are:

| Mode | OPC UA meaning | Stack behavior |
| --- | --- | --- |
| `None` | No server redundancy is advertised. | Single-server default. |
| `Cold` | Only one server is active at a time; backups may be unavailable or not running. | Client connects to one server and creates a fresh session/subscriptions on failover. |
| `Warm` | Backup servers are running but have less functionality or no process data. | `ManagedSession` treats it like Cold: it fails over to the highest-`ServiceLevel` peer and recreates the session there. Subscriptions are not pre-created on backups. |
| `Hot` | Multiple servers are running and can independently provide data. | `ManagedSession` treats it like Cold: one active session; parallel sessions to peers are not implemented. |
| `HotAndMirrored` | Hot servers mirror communication state. | With `WithTokenReuseFailover()`, `ManagedSession` keeps one active session and fails over by opening a channel and re-activating the mirrored session with the existing `AuthenticationToken`; subscriptions are not recreated client-side. |
| `Transparent` | One virtual server identity hides physical failover. | Server publishes `CurrentServerId`; deployment infrastructure supplies the virtual address and shared certificate/endpoint identity. |

### Server.ServerRedundancy model

Register `AddServerRedundancy(...)` on the server builder to populate the live
`Server.ServerRedundancy` nodes after the server starts. `ServerRedundancyOptions.Mode`
writes `RedundancySupport`. In non-transparent modes, `RedundantPeers` supplies
the configured membership for `ServerUriArray` and `RedundantServerArray`.
In Transparent mode, `TransparentPeerServerIds` supplies the physical members
and `CurrentServerId` identifies the local server.

`Server.ServerRedundancy` is exposed as the generated subtype for the configured mode — `TransparentRedundancyType` for `Transparent`, `NonTransparentRedundancyType` for `Cold`/`Warm`/`Hot`/`HotAndMirrored`, or the base `ServerRedundancyType` for `None` — so a client that browses the node sees the correct `HasTypeDefinition` and only the members the standard defines for that subtype (`CurrentServerId` for transparent, `ServerUriArray` for non-transparent).

The mode can be changed at runtime through the injectable `IServerRedundancyController.ChangeModeAsync(mode)`: the node is re-materialized as the new subtype in place and a `ModelChange` is raised, so connected clients observe the new type definition and members without a restart.

For non-transparent redundancy, set `RedundantPeers` when clients should resolve peers through `FindServers`; `ConfiguredRedundantServerSetProvider` exposes those `ApplicationDescription` entries server-side. `AdvertiseNtrsCapability` defaults to `true`, so non-transparent modes add the `NTRS` discovery capability for GDS/NTRS registration.

All servers in a `RedundantServerSet` must have identical application AddressSpaces: identical NodeIds, browse paths, AddressSpace structure, and `ServiceLevel` algorithm. Only local server diagnostics may differ. `UseDistributedAddressSpace(...)` helps satisfy this by mirroring node topology and values through `INodeStateStore`/`ISharedKeyValueStore`, but application-specific method handlers and callbacks still need to be attached by each node manager.

Configure [`UseReplicaNodeIdentity`](ReplicaNodeIdentity.md) for replicated
address spaces in either mode. It reserves identical shared namespace indexes
before node-manager construction and binds the standard factory's assignment
policy across replicas. The guarantee concerns raw wire NodeIds, not client-side
URI remapping. Incompatible layouts, modes and peer/store contracts fail
explicitly; built-in diagnostics and configuration remain local.

### Add* and Use* API convention

High-availability builder methods follow the stack's standard `Add*`/`Use*` convention: `Add*` methods wire OPC 10000-4 §6.6 nodes and methods that are part of the standardized server model, while `Use*` methods register beyond-spec extension building blocks that make a redundant deployment work. For the stack-wide DI conventions and per-package entry points, see [DependencyInjection.md](DependencyInjection.md).

Standardized redundancy nodes and methods (`Add*`):

| API | Description |
| --- | --- |
| `AddServerRedundancy(options)` | Publishes the `Server.ServerRedundancy` metadata (RedundancySupport, `ServerUriArray` / `RedundantServerArray`, `NTRS` capability). Metadata only — it does not drive `ServiceLevel`. |
| `AddServerServiceLevel(provider)` | Drives the `Server.ServiceLevel` node from an `IServiceLevelProvider` (for example `LeaderServiceLevelProvider`; use a `ConstantServiceLevelProvider` for a fixed level). |
| `AddRequestServerStateChange(options)` | Enables the standard `Server.RequestServerStateChange` method for administrator-driven Maintenance / NoData failover. |

Beyond-spec distributed building blocks (`Use*`):

| API | Description |
| --- | --- |
| `UseReplicaNodeIdentity(replicaSetId, namespaceUris, mode, writerAssignedIds)` | Required shared identity contract for replica sets: fixed namespace slots, guarded standard factory and unchanged hydrated IDs. |
| `UseDistributedAddressSpace(options)` | Active/passive shared-store address-space replication with leader election (one writer; standbys hydrate from the shared store). Also registers the injectable `IDistributedValueCache` and the `SharedKeyValue` certificate-store support. |
| `UseDistributedSessions(options)` | Mirrors session metadata to the shared store for fast reconnect after failover (opt-in `EnableFastReconnect`). |
| `UseDistributedSubscriptionMirroring()` | Mirrors subscription / monitored-item definitions, retransmission state and continuation-point envelopes to the shared store. |
| `UseDistributedHistorian(options)` | Adds the protected, leader-write active/passive historian and durable portable HistoryRead continuation store. Requires a cross-process linearizable store, authenticated `IRecordProtector`, and leader election; active/active and eventual configurations fail closed. |
| `UseReplicatedAddressSpace(options)` | Active/active multi-writer address-space replication over CRDT gossip (no leader). |
| `UseReplicatedSessions(options)` | Active/active CRDT-gossiped session metadata for cross-replica fast reconnect. |
| `UseActiveActiveRedundancy(options)` | Single-call active/active: wires the replicated address space **and** sessions from one set of gossip options (session gossip on `GossipPort` + 1). This is the entry point that "selects active/active"; the two `UseReplicated*` methods remain for advanced setups. |
| `UseRedundancyConsistency(options)` | Selects the shared-store consistency model for the whole set — eventual (CRDT + Raft strong keyspaces) or strong (Raft). Call it before the other `Use*` methods so they compose over the chosen store. |
| `UseServerLoadDirection(options)` | Opt-in GetEndpoints load direction: answers discovery on a balancing URL with the best replica's endpoints. |
| `UsePeerDiscovery(factory)`, `UseStaticPeerDiscovery(peers)`, `UseDnsPeerDiscovery(options)`, `UseLdsPeerDiscovery(findServers)` | Dynamic peer discovery for the client-facing `RedundantServerSet` (`FindServers`) and, for active/active, the CRDT gossip fabric. Static configuration (`AddServerRedundancy`) is the fallback used until discovery finds peers. |
| `UseKubernetesRaftConsensus(...)` | (`Opc.Ua.Redundancy.Kubernetes`) Builds the Raft cluster from the StatefulSet ordinal and headless-Service DNS. |
| `UseKubernetesPeerDiscovery(...)` | (`Opc.Ua.Redundancy.Kubernetes`) Discovers peer ServerUris from EndpointSlices, bridged into the generic peer-discovery seam. |

`AddServerRedundancy(...)` only publishes the redundancy metadata. It does not calculate or drive `Server.ServiceLevel`; register a ServiceLevel provider with `AddServerServiceLevel(...)`, or register an `IServiceLevelProvider` plus `ServiceLevelStartupTask`, when clients and Kubernetes readiness need live health or leader-state values.

On the standard server, `ServiceLevelStartupTask` claims explicit ownership via
`IServerServiceLevelControl`. Only one provider can claim the node for that
server's lifetime; a second claim fails instead of creating competing writers.
Provider publications and session-headroom updates share the server's internal
coordination, and session churn cannot overwrite any provider-owned value,
including Healthy-band standby/load levels such as 210 or a fixed 255.
Without an explicit owner, the session-headroom heuristic is unchanged.
Custom `IServerContext` implementations can implement this optional capability;
contexts without it retain their existing direct provider-publication behavior.

```csharp
services.AddOpcUa()
    .AddServer(server =>
    {
        // normal endpoint, security, and application configuration
    })
    .AddNodeManager<MyNodeManagerFactory>()
    .UseReplicaNodeIdentity("example-set", ["urn:example:model", "urn:example:instances"])
    .UseDistributedAddressSpace(options =>
    {
        options.UseLeaderElection = true;
        options.NodeId = Environment.MachineName;
    })
    .AddServerRedundancy(options =>
    {
        options.Mode = RedundancySupport.Warm;
        options.CurrentServerId = Environment.MachineName;
        options.AddRedundantPeer(
            "urn:example:ha-server-2",
            new ArrayOf<string>(["opc.tcp://ha-server-2:4840"]));
    })
    .AddServerServiceLevel(new LeaderServiceLevelProvider(leaderElection, RedundancySupport.Warm))
    .AddRequestServerStateChange(options =>
    {
        options.ServiceLevelSelector = state => state == ServerState.Running
            ? ServiceLevels.Maximum
            : ServiceLevels.Maintenance;
    });
```

## ServiceLevel and load balancing (as per Part 4 §6.6.2.4.2 and §6.6.2.4.3)

OPC 10000-4 Table 105 defines `ServiceLevel` as a byte split into mandatory sub-ranges. The stack exposes these constants and helpers in `ServiceLevels` and `ServiceLevelSubrange`.

| Range | Name | Client interpretation |
| --- | --- | --- |
| `0` | Maintenance | New clients should not connect; connected clients should disconnect and use `EstimatedReturnTime` before retrying. |
| `1` | NoData | Server is not operational for process data; clients may connect only for status/diagnostics. |
| `2..199` | Degraded | Server is partially operational; clients should prefer any Healthy peer and may choose a higher degraded peer when no Healthy peer exists. |
| `200..255` | Healthy | Server is fully operational; clients connect to the highest value for selection/load balancing and should not fail over while the current server remains Healthy. |

`ConstantServiceLevelProvider` reports a fixed value, defaulting to `255`, preserving single-instance behavior. `LeaderServiceLevelProvider` follows an `ILeaderElection`: the leader reports `255`, Cold standbys report `1`, Warm standbys report `199`, and Hot/HotAndMirrored standbys report `255` unless explicit levels are supplied. Optional health and connected-client delegates cap or decrement Healthy values so Hot servers can load-balance within the 200-255 range. `IServiceLevelController` lets `RequestServerStateChange` override the published value for manual maintenance.

`SharedStoreLeaseElection` bounds local authority by the last successfully
confirmed lease. Its injected `TimeProvider` drives both renewal and an
independent expiry timer, so failed or blocked store operations cannot keep a
replica authoritative past that deadline. `IsLeader` also checks the deadline
when read, without invoking application callbacks. The expiry timer raises
`LeadershipChanged(false)` to update dependent service levels. Subscriber
failures are logged without interrupting other subscribers or lease operations.
Lease validity starts at the write attempt, not at receipt of
its reply; an expired or superseded operation cannot restore leadership. A
fresh, confirmed acquisition is required after expiry. Overlapping successful
calls can confirm the same owned lease without waiting for one another.
A failed store observation started before a newer successful confirmation cannot
revoke or reschedule that confirmed lease; a fresh ownership-loss observation
still revokes authority. Expiry and disposal invalidate all outstanding attempts.
The UTC lease record is also bounded by local elapsed time, so moving the local
clock backwards cannot extend authority. Replicas still require unique identities,
suitably synchronized clocks and a linearizable compare-and-swap store; this local
safety mechanism does not replace backend fencing or provide consensus.

Client-side, `DefaultServerRedundancyHandler.FetchRedundancyInfoAsync` reads `RedundancySupport`, `ServiceLevel`, `EstimatedReturnTime`, `RedundantServerArray`, `ServerUriArray`, and `CurrentServerId` as applicable. `ServerRedundancyInfo.ServiceLevelSubrange` is calculated with `ServiceLevels.GetSubrange`.

`ManagedSession` stores the default handler's basic snapshot as soon as that
read succeeds, within the existing two-second metadata-read bound. Peer discovery
runs in parallel with a bound per peer. The default handler waits for bounded discovery
and probes at initial connection to a non-transparent set. It selects the reachable,
verified member with the highest operational ServiceLevel and keeps the seed on a tie.
A peer timeout does not discard the mode, peer URIs or other resolved endpoints.
Caller cancellation is propagated, and session disposal cancels and drains the
background refresh.

```csharp
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpoint)
    .WithServerRedundancy()
    .WithServerRedundancyOptions(new ServerRedundancyOptions
    {
        ExpectedServerApplicationUri = provisionedServerUri
    })
    .ConnectAsync(ct);

var handler = new DefaultServerRedundancyHandler();
ServerRedundancyInfo info = await handler.FetchRedundancyInfoAsync(session, ct);
Console.WriteLine($"Mode={info.Mode}, ServiceLevel={info.ServiceLevel} ({info.ServiceLevelSubrange})");

ServerFailoverDecision decision = handler.ShouldFailover(info, session.ConfiguredEndpoint);
if (decision.IsFailoverWarranted)
{
    ConfiguredEndpoint? target = handler.SelectFailoverTarget(info, session.ConfiguredEndpoint);
    Console.WriteLine($"Fail over to {target?.EndpointUrl}: {decision.Reason}");
}
```

## Non-transparent failover modes and client actions (as per Part 4 §6.6.2.4.5)

With `WithServerRedundancy()`, `ManagedSession` keeps **one** active session and fails over between servers of a non-transparent set that it discovers from `RedundantServerArray`/`ServerUriArray` and resolves with `IRedundantServerEndpointResolver`. The default resolver uses `FindServers` at the current endpoint to locate peers, then requires `GetEndpoints` results to match the peer application URI, security policy/mode and URL scheme.

The resolver retains a peer's discovery addresses before contacting that peer.
Thus a Cold backup that was offline at connect time can be resolved at failover
without another `FindServers` call to the failed primary. Failed resolutions are
not cached as permanent misses, and a failed failover invalidates the resolved
endpoint so the next attempt can discover it again. Cached addresses never bypass
endpoint or session security validation. If no peer address was learned before
the primary became unreachable, a reachable discovery service or a custom
`IRedundantServerEndpointResolver` is still required to translate its application URI.

When the members reach the Client only over Reverse Connect, set
`ServerRedundancyOptions.MemberConnections`: members are then resolved, probed
and failed over to over the connections they open, see
[Reverse Connect](ReverseConnect.md).

When reconnect to the current server fails and the retry budget expires,
the session moves to `ConnectionState.Failover`. `ManagedSession` refreshes
redundancy information and selects the Running, eligible peer with the
highest known operational `ServiceLevel`. Applications can also request a
switch with `ManagedSession.FailoverAsync`. The inner `Session`, V2 engine,
and application subscriptions survive the switch. The server subscriptions
are recreated or, when `WithTransferSubscriptionsOnRecreate()` is enabled
and the server supports it, transferred. For Transparent sets, failover is
the responsibility of the server set.

`ManagedSession` does not keep sessions or subscriptions open on backup servers. The Table 107 client patterns map onto it as follows:

| Mode | Table 107 actions | `ManagedSession` realization |
| --- | --- | --- |
| Cold | Initial connection to one active server. At failover open a SecureChannel, create/activate a session, create subscriptions/monitored items, activate sampling, then activate publishing. | Matches the default behaviour: one session, and at failover a new session on the selected peer with subscriptions recreated. |
| Warm | Connect to more than one server and create subscriptions/monitored items on backups; sampling and publishing become active at failover. | Handled like Cold. Pre-creating subscriptions on backups is not implemented; failover takes as long as a Cold failover. |
| Hot (a) / Hot (b) | Connect to more than one server and create subscriptions everywhere; publish from one server (a) or from all servers with client-side de-duplication (b). | Handled like Cold. Parallel sessions and duplicate streams are not implemented. |
| HotAndMirrored | Client normally connects to one server; optional status sessions only; on failover open a SecureChannel and call `ActivateSession` against the mirrored session. | With `WithTokenReuseFailover()`, failover re-activates the mirrored session on the selected peer by reusing the current `AuthenticationToken`, so the server-side session and subscriptions continue. If the peer rejects the token, the client falls back to creating a new session. |

`WithServerRedundancy` enables periodic ServiceLevel checks and bounded peer
probes for non-transparent sets. Probes use a signed, certificate-verified
channel and an anonymous session by default. Configure a dedicated read-only
`ServerRedundancyOptions.ProbeIdentity` if peers do not allow anonymous
status reads. The managed session does not send its current user's
credentials to probe a peer. An unverified or unreadable peer is not Healthy.

Always set `ServerRedundancyOptions.ExpectedServerApplicationUri` from trusted
configuration when enabling managed redundancy or token-reuse failover. This
also applies to a populated `ConfiguredEndpoint` or a cached handoff. The
channel verifies the provisioned URI against the peer certificate. An
unauthenticated discovery response supplies routing metadata, not identity.
Use a signed UA SecureChannel over `opc.tcp` or binary `opc.wss`. HTTPS
redundancy is not supported by this check: a TLS certificate can identify
the transport terminator without identifying the OPC UA application.

The default handler keeps an established Healthy server even if a peer
reports a higher level. When no eligible peer is available and the current
server enters Maintenance, the managed client closes the session and releases its
channel lease. It keeps local subscription definitions for recovery and delays retry
until `EstimatedReturnTime` or the longer maintenance interval. Transparent mode
leaves failover to the server set and uses its shared application identity.

### Application-selected failover

When the application, not `ServiceLevel`, knows which server is active (for
example from data that a control system publishes), implement
`IServerRedundancyHandler`, turn off the ServiceLevel checks and request the
switch with `FailoverAsync`:

```csharp
// Provision the ApplicationUris with the application; do not take them from discovery.
var handler = new ApplicationHandler(
    (endpointA, provisionedServerAUri), (endpointB, provisionedServerBUri));
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(endpointA)
    .WithServerRedundancy(handler)
    .WithServerRedundancyOptions(new ServerRedundancyOptions
    {
        ExpectedServerApplicationUri = provisionedServerAUri,
        ProbeMemberServiceLevel = false,
        ServiceLevelMonitoringInterval = null
    })
    .ConnectAsync(ct);

// The application data now names server B as active.
handler.Active = endpointB;
await session.FailoverAsync(ct: ct);

sealed class ApplicationHandler(
    (ConfiguredEndpoint Endpoint, string ServerUri) a,
    (ConfiguredEndpoint Endpoint, string ServerUri) b) : IServerRedundancyHandler
{
    private volatile ConfiguredEndpoint? m_active;

    public ConfiguredEndpoint? Active { get => m_active; set => m_active = value; }

    public ValueTask<ServerRedundancyInfo> FetchRedundancyInfoAsync(
        ISession session, CancellationToken ct = default)
        => new(new ServerRedundancyInfo
        {
            Mode = RedundancySupport.Hot,
            RedundantServers = new[] { Member(a), Member(b) }
        });

    public ConfiguredEndpoint? SelectFailoverTarget(
        ServerRedundancyInfo redundancyInfo, ConfiguredEndpoint currentEndpoint)
        => Active is { } active && active.EndpointUrl != currentEndpoint.EndpointUrl ? active : null;

    private static RedundantServer Member((ConfiguredEndpoint Endpoint, string ServerUri) member) => new()
    {
        // The target's certificate is checked against this URI.
        ServerUri = member.ServerUri,
        ServerState = ServerState.Running,
        Endpoint = member.Endpoint
    };
}
```

- `FailoverAsync` works while the session is `Connected` or `Reconnecting`. When
  the active server is lost, the request abandons the reconnect in progress
  instead of waiting for the reconnect policy to give up. In any other state,
  including `Disconnected`, it throws `BadInvalidState`. A `ReconnectAsync` call
  with a supplied connection or channel that the failover replaces throws
  `BadRequestCancelledByClient` without waiting for the failover.
- Return `null` from `SelectFailoverTarget` unless the application data names
  another server. The session also asks the handler when the reconnect policy
  is exhausted, and falling back to "the other server" would then move it to a
  standby. `FailoverAsync` reports `null` as `BadNothingToDo` and leaves a
  reconnect in progress running.
- When the failover fails, `FailoverAsync` throws and the session is
  `Reconnecting`. It reconnects to the previous server if the target could not be
  reached or its certificate was rejected. If the failure came later, for example
  because the target refused the session, it keeps reconnecting to the target,
  also when the previous server still runs. To return, call `FailoverAsync` with
  the endpoint of the previous server.
- After a failed failover with `DefaultServerRedundancyHandler`, the
  next `FailoverAsync` to that target resolves the members again first, in case
  the address changed. The session cannot do that for a handler of your own, and
  it only accepts an endpoint instance that the handler listed in
  `RedundantServers`. If a server moved, pass its new endpoint to
  `FailoverAsync(target)`; the `ApplicationUri` in the endpoint description must
  be the `ServerUri` of a listed member.
- Cancelling `FailoverAsync` only stops the wait. The failover itself continues,
  and until it ends another `FailoverAsync` throws `BadInvalidState`.
- When the failover replaces a reconnect, or a channel manager is recovering the
  channel to the previous server, the session on that server is not closed
  there. If the server is still running, it keeps the session until the session
  timeout.
- A service call issued during the switch waits and is then sent to whichever
  server the session is connected to. An application that must not write to the
  wrong server has to serialize its writes with the switch.
- The session moves between the servers. To monitor both servers at the same
  time, use one session per server.

### Publishing redundancy state from the server

On the server, `AddServerRedundancy` exchanges short-lived
`ServiceLevel` and `ServerState` observations through the protected shared
store. Assign each Transparent member a different `CurrentServerId` and
provide the complete physical set in `TransparentPeerServerIds`. Use the
same `PeerStatusKeyPrefix` on those members and a distinct prefix for any
other set that shares the store. A replica without a current observation
is represented as NoData and Unknown, not Running.

```csharp
// Cold, Warm and Hot sets: fail over by recreating the session on a peer.
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(initialEndpoint)
    .WithServerRedundancy()
    .WithServerRedundancyOptions(new ServerRedundancyOptions
    {
        ExpectedServerApplicationUri = provisionedServerUri
    })
    .WithTransferSubscriptionsOnRecreate()
    .ConnectAsync(ct);

session.ConnectionStateChanged += (sender, args) =>
{
    if (args.NewState == ConnectionState.Failover)
    {
        // The current server is unreachable; a peer is being selected.
    }
};
```

For a `HotAndMirrored` set, add token-reuse failover so the mirrored session is re-activated instead of recreated. This is what [samples/Redundancy/RedundantClient](../samples/Redundancy/RedundantClient) does:

```csharp
ManagedSession mirroredClient = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(initialEndpoint)
    .WithServerRedundancy()
    .WithServerRedundancyOptions(new ServerRedundancyOptions
    {
        ExpectedServerApplicationUri = provisionedServerUri
    })
    .WithTokenReuseFailover()
    .ConnectAsync(ct);
```

To run Warm or Hot standbys on the *client* side, so that a second client process holds a ready session, use a client replica set (`RedundantClientSessionBuilder` with `ClientStandbyMode`); see [Client-side high availability (replica sets)](#client-side-high-availability-replica-sets) below.

## Manual failover and Maintenance (as per Part 4 §6.6.5)

OPC 10000-4 §6.6.5 allows a server to be taken out of the set by shutdown or by moving `ServiceLevel` to Maintenance, either through a vendor tool or `Server.RequestServerStateChange`. `AddRequestServerStateChange(...)` wires the standard method and validates administrative access through `IServerConfigurationService.HasApplicationSecureAdminAccess` (the `ServerConfiguration` service of the server's `IServerNodeManager`) unless `RequestServerStateChangeOptions.AdminAccessValidator` is supplied.

The startup task updates `Server.ServiceLevel`, `Server.ServerStatus.State`, `Server.ServerStatus.SecondsTillShutdown`, `Server.ServerStatus.ShutdownReason`, and `Server.EstimatedReturnTime`. The current implementation publishes the requested maintenance/no-data state so clients back off; it does **not** install a transport-level hook that rejects newly created sessions.

Non-transparent servers registered with `AddServerRedundancy(...)` advertise the `NTRS` capability by default. In Kubernetes deployments, register the non-transparent set or transparent virtual address with GDS/NTRS according to your discovery model.

## HotAndMirrored and Transparent state mirroring

OPC 10000-4 requires HotAndMirrored and Transparent sets to synchronize enough state that a client can continue after failover. The spec names sessions, subscriptions, registered nodes, continuation points, sequence numbers, sent notifications, and synchronized EventIds.

Shared-store integrations can mirror session, retransmission,
continuation-point, and node state. `IRecordProtector` encrypts and
authenticates records for a specific key. It does not by itself detect
deletion or replay. Trust, server leases, and shared session and address-space
state use a distinct freshness authority. Event occurrence identity comes
from the authoritative event source; retransmission preserves the IDs in
notifications already sent.

### Configure the freshness authority

Register `ISharedKeyValueStore` for payloads and an `IRecordProtector` for
the replica set. Call `AddSharedRecordFreshness` on the same service
collection with a factory for a **different**, durable linearizable store
and with the deployment ID and authority epoch shared by the replicas.
For example, use a second mutually authenticated Raft group with its own
member certificates, addresses, and persistent volumes. The credential
that permits direct payload-store writes must not allow authority writes.

Distributed address-space publication requires an independent authority
that implements `IDeadlineGuardedSharedKeyValueStore`. It compares the
grant, its deadline, and the target record in the same commit. A networked
address-space server does not start with a backend that cannot enforce this.
Raft can still replicate the payload store; its guarded CAS alone does
not enforce deadlines. If distributed writes are not required, use a
single-process deployment or the replica set's leaderless gossip mode.

Before using a deadline-aware authority, verify that it rejects a stale
grant, a mismatched target revision, and an expired grant even when there
is no successor. Exercise expiry while a request is queued at the
authority, not just before sending it. Two concurrent writers that expect
the same target revision must not both publish. After restarting or
failing over the authority, verify that acknowledged revisions remain
visible and expired grants stay expired. Monitor its clock and reject
writes if the replacement cannot establish a safe time bound. Do not
replay an old authority backup within an existing epoch.

Enroll the authority through `FreshnessProtectedKeyValueStore.EnrollAsync`
as an explicit administrative action. Do not initialize it from ordinary
startup if it is missing. Replicas read only the generation committed by
the authority. If its payload is missing or does not authenticate, they
cannot use the affected record. Restoring the authority itself from an old
backup within the same epoch is outside this guarantee.

Upgrade clusters together. Drain and stop the old replicas, back up both
stores, and validate the application state and trust material against a
trusted source before importing them into the new deployment. Provision
the new authority and transport credentials before starting replicas.
Do not copy old session tokens, leases, nonce markers, or PubSub sequence
state into a fresh authority: reconnect sessions, establish new leases,
and provision a fresh PubSub key generation before publishing. Retain the
old backups offline until the new deployment and peer identities are
verified. Do not start an old replica against the new stores.

Payload generations are immutable. Do not configure time-based deletion
that can remove currently committed or in-flight payloads. When retiring
old data, quiesce the deployment and verify which generations remain
referenced by the authority before removing any.

```mermaid
flowchart LR
    Client -->|active session| R1["Replica 1 (active)"]
    R1 -. mirror .-> Store[("Shared store<br/>(IRecordProtector)")]
    R2["Replica 2 (standby)"] -. mirror .-> Store
    R3["Replica 3 (standby)"] -. mirror .-> Store
    R1 -. failover .-> R2
```

You enable mirroring by registering the seams below on the server builder; each one mirrors one category of state and is independently opt-in:

- `UseDistributedSessions(...)` installs `DistributedSessionManager` and `ISharedSessionStore`. Session records include the session id, authentication token, nonces, client certificate chain, security policy/mode, endpoint URL, session timeout, client description, and user identity material. `EnableFastReconnect` defaults to `false`; when enabled, a failover reconnect still performs full `ActivateSession` signature validation against the mirrored server nonce. (`UseDistributedSessionMirroring(...)` is the mirroring-only variant: it mirrors the session record — keyed by a digest of the authentication token and protected by the configured `IRecordProtector` — without replacing the session manager.)
- Fast reconnect requires a signed SecureChannel and an authoritative,
  freshness-protected session record. The authenticated activation must
  advance the record before the new owner can serve the session. A closed
  record stays closed; an older payload alone cannot restore it. A token
  identifies a record but does not authenticate its user.
- A private in-memory store, default single-node Raft, and CRDT-only backing
  do not provide cross-process coordination for fast reconnect. Leave fast
  reconnect disabled unless the replica set shares an independently
  protected authority.
- For fast reconnect, the shared record decides which replica owns the
  session and which activation is current. Every session service request,
  including `CloseSession`, checks that authority before dispatch. If the
  record is missing, belongs to another activation, or cannot be verified,
  the replica rejects the request even if it still has the session and its
  identity cached. This check does not revoke work previously admitted.
- The liveness scan (`DistributedSessionOptions.LivenessInterval`, default
  one second) drops local fast-reconnect copies whose record is missing or
  no longer names this replica. A failed store read does not by itself
  discard a copy. While the client uses the session, the owner writes
  activity at most once per quarter of the session timeout so a session can
  remain restorable beyond its last activation (OPC 10000-4 5.7.2.1).
  Compare-then-write on CRDT backing applies only to metadata when fast
  reconnect is disabled.
- A restored session keeps the `SessionId` the client received from `CreateSession`, so its diagnostics nodes, audit events and mirrored continuation points stay addressable across any number of failovers. To make that safe, `DistributedSessionManager` assigns new sessions a GUID `SessionId` that is unique across the replica set instead of a per-process counter value.
- Replicas of a non-transparent (HotAndMirrored) set have their own ApplicationUri and certificate. The record carries the certificate of the server that created the session, and a restored session accepts a client signature over either that certificate or the restoring replica's own one (the stack's client signs the failover server's certificate). Encrypted user tokens must still be decryptable by the restoring replica: with RSA user token policies the client encrypts for the certificate it signs, and a session whose user token is encrypted with an ECC or RSA-DH `EphemeralKey` is not restored at all, because the private part of that key never leaves the replica that issued it — the reconnect is rejected before anything is consumed and the client re-creates the session.
- A periodic sweep (`SweepInterval`, default five minutes) removes expired
  session records, including those left behind by a replica that stopped.
  A restore that finds an expired record deletes it as well.
- Configure a real `IRecordProtector` for networked session storage.
- Mirrored session records carry a `SecurityStateVersion`. The current
  implementation restores eligible records with versions **3 through 5**,
  subject to the other security checks. Records outside that supported range
  fail closed and require the client to recreate the Session.

  | Version | State available during restoration |
  |---|---|
  | 3 | Identity continuity state; the client certificate is treated as not validated, and no owner is recorded. |
  | 4 | Also records whether the client application certificate passed validation when the Session was created; no owner is recorded. |
  | 5 | Also records the liveness heartbeat, owning replica, original server certificate and whether the user token requires an `EphemeralKey`. |

  A Session whose certificate error an `OnApplicationCertificateError` override
  accepted is restored without the `TrustedApplication` role or
  application-based role mappings, like the original. The stored user identity
  is an encoded continuity key (token type plus a delimited issuer and subject),
  not the human-readable `ClientUserIdOfSession` diagnostic value. Activation
  records are stamped with a per-Session activation sequence so that when two
  activations overlap the mirror keeps the newest `serverNonce` instead of
  whichever write happens to land last.
- `UseDistributedSubscriptionMirroring(...)` registers `SharedKeyValueSubscriptionStore`
  without replacing the server's monitored-item queue factory. Unpublished
  notifications stay on the replica that queued them. Do not rely on this
  registration to restore ordinary subscriptions after promotion.
- The same store also implements `ISubscriptionRetransmissionStore`. Retransmission state is mirrored asynchronously through a non-blocking background drain: `NextSequenceNumber`, sent `NotificationMessage` entries, acknowledgements, and deletes are coalesced and persisted so `Republish` can continue after failover without blocking the publishing path.
- `IContinuationPointStore` mirrors only the Browse continuation envelope.
- `IHistoryContinuationPointStore` is the only store of HistoryRead continuation
  points. It persists versioned, protected
  HistoryRead state for providers that expose a stable
  `IHistorianProviderIdentity` and portable resume tokens. Persistence is
  awaited before the continuation point is returned, and restore atomically
  claims the record so only one replica can resume it.
- `UseReplicatedEventReporting(groupId, sourceFactory)` provides the authoritative
  feed and Acknowledge/Confirm relay. The application supplies trusted
  occurrence data and an authorization policy. The built-in feed owns
  ordering, guarded commits, replay, and readiness. Combine it with
  `UseDistributedAddressSpace` in leased writer mode and `AddServerRedundancy`
  in Transparent or HotAndMirrored mode. The feed and election must use the
  same enrolled `FreshnessProtectedKeyValueStore`; its authority must compare
  the current grant and enforce its deadline atomically at commit. Ordinary
  linearizable CAS is not sufficient. Designate shared event sources explicitly:
  replica-local diagnostics retain their own EventIds.
- `RegisterNodes` returns the input NodeIds in this stack, so registered-node handles are already replica-consistent when the AddressSpace NodeIds are identical.
- `UseDistributedAddressSpace(...)` mirrors node topology and values through `INodeStateStore`, helping each server present the same NodeIds and browse paths. Each node manager is restricted to its declared non-standard `NamespaceUris`; namespace-zero infrastructure remains replica-local, and a replicated root may not contain foreign descendants. Custom and shared-namespace partitions implement `ILocalAddressSpaceOwnership` with a stable `PartitionId` and an `OwnsNode(NodeId)` predicate. Hydration updates existing node graphs in place, preserving concrete node types, callbacks, and handles. Tracked subtree membership is independent of mutable child links, so deleting or replacing a graph also detaches its old replication callbacks.

  On stores with authoritative reads, a protected partition marker distinguishes
  a completed empty partition from an interrupted initial seed. Validated
  snapshots and deltas provide a bulk-hydration path; missing or invalid snapshot
  chunks trigger complete streamed fallback. A corrupt record under a valid
  node/value key fails that scan rather than becoming an authoritative omission.
  Failed snapshot publication leaves the previous manifest and delta log intact.

  Startup buffers the live feed during hydration. The most recent accepted
  topology sequence determines both graph changes and root membership; rejected
  stale deletions cannot prune newer roots during cleanup. Value ordering remains
  independent of topology ordering. Values arriving before their target node are
  retained and applied when its topology becomes available, rather than being
  marked as delivered while the node is absent. An accepted parent tombstone
  prevents older pending values from crossing into recreated descendants.
  See the consistency requirements below for
  eventually consistent payload stores, where absence is not authoritative.

  Replicated topology uses the `NSRP` version-1 envelope, which preserves
  `RolePermissions`, `UserRolePermissions` and `AccessRestrictions` for every
  descendant. Role identities use namespace URIs, and null versus explicit empty
  permissions retain their distinct meanings. Policy updates apply to existing
  replica nodes as well as newly hydrated nodes. Invalid live policy withdraws
  the affected tree until a valid topology update repairs it; value-only updates
  cannot reopen it. Callback-dependent authorization must be expressed as
  serializable policy or kept replica-local.

  **Storage and peer compatibility:** all peers must support this envelope.
  Legacy unversioned records, unsupported versions, missing role namespaces and
  incomplete policy coverage fail closed. Upgrade peers together and re-encode
  or reseed topology from the trusted authoritative application model; omitted
  permissions cannot be recovered safely from legacy serialized records.

Notes:

- Hydration fully materializes the mirrored node graph (topology plus values): the snapshot + delta log reduces the store round trips and per-node work, but the whole graph is resident. True on-demand fault-in (materializing a node only when it is first browsed/read) would further cut time-to-ready and memory for very large, sparsely-accessed graphs; it requires an asynchronous node-resolution seam through the core node-manager read/browse path and is tracked as future work in OPCFoundation/UA-.NETStandard#3938. The eventual-consistency conflict-free replicated data type (CRDT) path already exchanges a compact state snapshot plus deltas.
- Generic Browse continuation-point mirroring remains best-effort because a
  custom node manager's opaque `ContinuationPoint.Data` cannot be reconstructed
  automatically. Built-in historian continuations are recoverable when the
  provider identity matches on the promoted replica and its resume token is
  explicitly portable; otherwise HistoryRead fails closed with
  `BadContinuationPointInvalid`.
- For replicated events, allocate a new occurrence UUID at the authoritative
  source and commit it with the event. The client sees a 32-byte EventId: the
  group UUID followed by the occurrence UUID, both in UA binary GUID order.
  Distinct occurrences get different UUIDs even if their payload and
  timestamp match.
- With the built-in feed, bind local notifiers and condition nodes from your
  node managers before startup replay. The trusted producer calls
  `PublishEventAsync` or `PublishConditionAsync` with the same occurrence
  UUID on retry and the stable node and branch IDs. Supply an
  `IReplicatedEventSource` with the same payload interpretation on every
  replica. Its authorization callback sees the resolved condition or branch
  and original comment. Before binding, migrate any native `OnAcknowledge`
  or `OnConfirm` policy there and explicitly remove the old callbacks. The
  feed rejects unmigrated callbacks rather than running them before commit.
  The feed commits each update before applying or reporting it. A standby
  rebuilds retained conditions and their native method associations by
  replaying the committed prefix. It advertises `NoData`
  until it has caught up under its own writer grant. An administrator's
  `Maintenance` override still takes precedence. Managed failover calls
  `ConditionRefresh` after recovering subscriptions that monitor events. For
  Transparent sets, it detects takeover by comparing successful reads of
  `CurrentServerId`, even if an intermediate read fails.
  Other clients call `ConditionRefresh` to retrieve retained events and their IDs.
- For a native event, call `PublishNativeEventAsync` with the populated
  `BaseEventState`, or pass `CreateNativeEventPublishOptions` to a fluent
  notifier's `Publish` registration. Run the stream on the ready writer
  and give it the source's occurrence UUID and timestamps. For a native
  condition transition, prepare a detached `AcknowledgeableConditionState`
  with the same type and field layout as the bound node, then await
  `PublishNativeConditionAsync`. The feed applies the values and status
  codes to the live condition after committing; it rejects incompatible field
  values before commit and notifies variable observers after installing the
  canonical EventId. It does not copy methods or permissions. Do not separately
  report it through a synchronous callback or mutate the bound node before
  commit. Deploy readers that support these
  record kinds to every replica before using the native publication methods.
- Verify the authority in the deployment you intend to run. Use separate
  server processes and exercise both replica roles: publish an ordinary
  event and an unacknowledged condition, take the writer offline, and
  verify the client refreshes the condition and can acknowledge and confirm
  it on the successor using the original EventId. Hold a writer commit
  past lease expiry and confirm the authority rejects it without an event
  or condition update becoming visible. An in-process store cannot
  establish those properties for a deployment.
- Initial replay does not re-emit ordinary historical events; mirrored
  notifications remain the responsibility of subscription mirroring. The
  append-only feed retains up to 100,000 records of up to 256 KiB each and
  fails closed at capacity. There is no online compaction. Register only
  stable nodes and reserve their condition state for the feed; disable or
  separately relay other mutating methods and exclude their condition values
  from independent address-space replication. Provider callbacks and event
  sinks must not re-enter the serialized feed or depend on replica-local time.
- Events outside the feed, including independently generated alarms and audit
  events, are not synchronized.

### Active/passive address-space consistency

`InMemoryNodeStateStore` requires a linearizable coordinator for
`election/addressspace-sequence`. A bare `ReplicatedSharedKeyValueStore` cannot
provide this primitive. Use `UseRedundancyConsistency(...)` before
`UseDistributedAddressSpace(...)`: the hybrid mode keeps CRDT payloads on the
bulk store and routes the sequence key to shared Raft. The address-space
registration contributes its coordination and configured lease keys even when
the application's strong-prefix list is customized. Startup validates the
coordinator before election or shared-state mutation; direct writes enforce the
same requirement. A process-local coordinator is allowed only with
process-local payload storage, not as a substitute for shared coordination.

For direct construction, explicitly compose existing stores:

```csharp
await using var hybrid = new HybridSharedKeyValueStore(
    crdtPayloadStore, sharedRaftStore);
using var stateStore = new InMemoryNodeStateStore(
    hybrid, messageContext, recordProtector);
```

The identity contract is protected at `election/addressspace-identity/v1` and
also requires strong routing. A new authoritative store initializes it atomically.
An existing unbound store is rejected. For a verified new hybrid deployment,
provision the matching contract on the fresh shared Raft backend before attaching
the also-new CRDT payload backend; an empty eventual scan cannot authorize
bootstrap. See [stored identity contracts](ReplicaNodeIdentity.md#stored-contracts-and-peer-admission).

Both backend instances above are supplied by the application and retain their
existing disposal ownership. Every writer replica must use the same replicated
Raft coordination state, not a separate single-node development coordinator.

Strong sequence allocation does not make CRDT payload reads linearizable.
With CRDT bulk data, hydration applies observed updates and sequenced tombstones
but does not infer deletion, initial seeding, or partition initialization from
missing rows. Local predefined graphs must be provisioned independently.
Automatic snapshots/compaction are unavailable, explicit snapshot publication
is rejected, and deltas are retained so a delayed older primary-row write
cannot hide a newer completed update. Select `RedundancyConsistencyMode.Strong`
when authoritative bootstrap, missing-root cleanup, and compacted snapshots are
required. Coordinator-free active/active replication remains the separate
`UseReplicatedAddressSpace(...)` module.

Sequence reservations are not completed publications. Protected pending
reservations survive uncertain writes and prevent snapshot publication or log
trimming past unfinished work, including after restart. Concurrent snapshot
attempts fail instead of publishing an unvalidated cut. Failed or cancelled
publications require reconciliation before compaction can resume; the module
does not automatically discard their reservations or assume the payload was
never written.

### Strong active/passive historian

`UseDistributedHistorian(...)` places raw, modified, at-time, processed, annotation, structured, and event history behind the same linearizable `ISharedKeyValueStore` used by the strong active/passive topology. Immutable segments are published by one manifest compare-and-swap. Each provider instance has a unique writer id, and a newly active writer publishes a higher writer epoch before it can append; a stale former writer is then rejected with `BadNotWritable`.

HistoryRead cursors pin an immutable manifest generation. The separate `IHistoryContinuationPointStore` persists the versioned, protected server cursor before returning it, then atomically claims it during restore. A token-reuse session takeover therefore preserves the continuation owner and lets the promoted replica resume raw, event, and processed reads without shifting pages, duplicates, or gaps. Superseded generations are retained for the configured continuation lifetime.

This module intentionally has no eventual or active/active adapter. Ordered historical values, deletes, modification chains, events, and atomic update batches do not have a safe CRDT merge contract, so requesting the distributed historian outside a strong active/passive topology fails startup. `NullRecordProtector` is also rejected: shared archive and continuation records must be authenticated.

The redundancy samples exercise both guarantees: the client writes and reads a distinctive raw-history marker through the active replica, resumes paged raw, event, and processed reads after terminating that process, then reads the same marker and observes new raw/event writes through the promoted replica.

## Client redundancy (as per Part 4 §6.6.3)

OPC UA client redundancy is implemented with `TransferSubscriptions` plus server diagnostics. `ClientFailoverCoordinator` helps a backup client find the active client's session by `ActiveSessionId` or `ActiveSessionName`, discover subscription ids from diagnostics, verify the backup uses the same user display name when configured, and call `TransferSubscriptionsAsync` with `SendInitialValues` defaulting to `true`.

Name-based discovery excludes the backup's own session and rejects multiple
matching active sessions rather than selecting an arbitrary client. Supply
`ActiveSessionId` when names are not unique; that explicit identity bypasses
name-based discovery.

```csharp
var coordinator = new ClientFailoverCoordinator();
ArrayOf<TransferResult> results = await coordinator.TransferActiveSubscriptionsAsync(
    backupSession,
    new ClientRedundancyTransferOptions
    {
        ActiveSessionName = "LineA-PrimaryClient",
        ActiveUserDisplayName = backupSession.Identity.DisplayName,
        SendInitialValues = true
    },
    ct);
```

A transferred subscription needs a client-side owner on the backup session, otherwise the backup's publish engine sees an unknown `SubscriptionId` and deletes it (or never publishes and it expires). Prepare the backup before the takeover: restore the active client's subscriptions with `ISession.Load` (or add `Subscription` objects whose `TransferId` is the active client's subscription id and whose monitored items carry the same client handles). The coordinator then transfers those through the session, which binds them and resumes publishing; ids without a prepared subscription are still moved with the raw service and are left to the caller.

OPC UA does not standardize how active and backup clients exchange `SessionId` or subscription ids. In this stack the client replica set coordinates through the registered client-side shared store (`AddRedundantClientSharedStore` / `AddRaftClientSharedStore` — a CRDT- or [Raft](https://raft.github.io/)-backed `ISharedKeyValueStore` that the `ClientReplicaCoordinator` consumes).

Applications that run their own hand-over between client processes can use the `ISessionTakeover` capability of `ManagedSession` instead. The previous owner calls `RetireAsync`, which returns a `SessionHandoff` and leaves the server session open. The new owner builds a `ManagedSession` with `TakeOver(handoff)`, which activates that server session by reusing its token and attaches its subscriptions without creating or transferring anything. The application must make sure that only one new owner uses a handoff. See [Taking over a session](Sessions.md#taking-over-a-session-isessiontakeover).

## Network redundancy (as per Part 4 §6.6.4)

Transparent network redundancy is handled below OPC UA by routers, virtual adapters, load balancers, or Kubernetes Services. Non-transparent network redundancy uses multiple endpoints for the same logical server; the client selects another endpoint and recreates only the SecureChannel while reusing the session and subscriptions.

`NetworkRedundancyOptions.AlternateEndpoints` and `NetworkRedundancyEndpointSelector` model non-transparent endpoint alternates. `ManagedSession` accepts these options and cycles to the next endpoint for the same logical server when reconnecting.

```csharp
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(primaryEndpoint)
    .WithNetworkRedundancy(new ArrayOf<ConfiguredEndpoint>([secondaryEndpoint, tertiaryEndpoint]))
    .ConnectAsync(ct);
```

## Beyond §6.6: distributed extensions

The base package uses `ISharedKeyValueStore` as the common seam for address-space, session, subscription, retransmission, nonce, and lease records. The in-memory implementation is for tests and single-process samples; multi-pod production deployments need a networked, authenticated, encrypted, and capacity-bounded backend. `IRecordProtector` protects serialized records before they reach the store.

### Process-local lease publication authority

The strict lease publication authority is a separate boundary for complete LADS
snapshot writes. `ISharedKeyValueStore` compare-and-swap applies to one key; it
cannot atomically check a lease record and update a different snapshot key.
`ILeasePublicationAuthority` combines the group lease and snapshot state so an
implementation can check the current owner, fencing epoch and expiry in the
same atomic operation that publishes or deletes a snapshot. The LADS adapter
uses the complete `LadsSnapshotCodec` payload, and the authority checks the
lease even when the target device key is absent.

The supplied implementation, `InMemoryLeasePublicationAuthority`, is
process-local. Its `TimeProvider` supplies monotonic elapsed time for lease
expiry; at the expiry boundary it rejects the old token, and a later acquisition
receives a higher epoch. Every participant must use the same authority instance.
This implementation does not coordinate separate processes, survive restart or
provide durable high availability.

This contract is not an adapter for `SharedStoreLeaseElection`,
`ILeaderElection`, `ISharedKeyValueStore`, or the existing Raft, replicated/CRDT
and Kubernetes backends.
Their current APIs do not provide the atomic lease-and-snapshot operation
required by this contract. Strict LADS selection rejects a missing authority
instead of wrapping a store with read-then-CAS or falling back to ordinary LADS
storage. Use this implementation for process-local deployments and tests; a
distributed implementation must provide a valid authoritative atomic boundary
before it can be selected.

The same seam also backs a shared PKI: `SharedKeyValueCertificateStore` keeps the trusted, issuer and rejected certificate lists and their CRLs in the shared store so every replica makes the same trust decision, with fail-closed record integrity and read-through live propagation. See *Shared certificate stores (distributed trust lists)* below.

```mermaid
flowchart LR
    Client1[Client 1] --> A
    Client2[Client 2] --> B
    A["Replica A"] <-->|CRDT gossip| B["Replica B"]
    B <-->|CRDT gossip| C["Replica C"]
    A <-->|CRDT gossip| C
    A -.->|strong keys| Raft[("Raft<br/>(linearizable)")]
    B -. strong keys .-> Raft
    C -. strong keys .-> Raft
```

Three active/active replicas converge bulk state (address space, sessions) leaderlessly over CRDT gossip, while the exactly-once keyspaces ride the linearizable Raft store. Clients connect to any replica (each is a writer) and fail over between them.

`OPCFoundation.NetStandard.Opc.Ua.Redundancy.Server` provides active/active
address-space replication with CRDTs and gossip (`UseReplicatedAddressSpace`)
and CRDT-backed session metadata (`UseReplicatedSessions`). CRDT state is
eventually consistent and cannot provide compare-and-swap. Configure a
separate durable authority for operations that require shared coordination;
the default process-local Raft store is not one.

Selecting active/active is a single call — `UseActiveActiveRedundancy` wires both the replicated address space and the replicated session store from one set of gossip options (session gossip runs on `GossipPort` + 1 by convention):

```csharp
services.AddOpcUa()
    .AddServer(server => { })
    .AddNodeManager<MyNodeManagerFactory>()
    .UseReplicaNodeIdentity("example-set", ["urn:example:model", "urn:example:instances"])
    .UseActiveActiveRedundancy(aa =>
    {
        aa.ReplicaId = Crdt.ReplicaId.New();
        aa.GossipPort = 4840;
        aa.Tls = mutualTlsOptions;      // required unless AllowUnauthenticatedGossip is set
        aa.EnableFastReconnect = true;  // mirrored sessions fast-reconnect after failover
        aa.AddPeer(peerEndpoint);       // static seed; or configure peer discovery (below)
    });
```

The individual methods are available for advanced setups that need to diverge from the shared defaults (for example a different session gossip port or transport):

```csharp
services.AddOpcUa()
    .AddServer(server => { })
    .AddNodeManager<MyNodeManagerFactory>()
    .UseReplicaNodeIdentity("example-set", ["urn:example:model", "urn:example:instances"])
    .UseReplicatedAddressSpace(options =>
    {
        options.ReplicaId = Crdt.ReplicaId.New();
        options.UseTcpGossip(IPAddress.Any, port: 4840, tls: mutualTlsOptions);
        options.AddPeer(peerEndpoint);
    })
    .UseReplicatedSessions();
```

Networked CRDT gossip fails closed unless peers are authenticated. Configure TCP gossip with mutual TLS (`GossipTlsOptions` with a server certificate, required client certificates, a client certificate, and remote certificate validation). UDP gossip has no built-in peer authentication and should only be enabled with `AllowUnauthenticatedGossip` inside an isolated development/test network. Address-space values may contain confidential process or business information. Apply the deployment's confidentiality requirements as well as integrity and authenticity protection: a forged high-clock update can win LWW convergence.

> For Kubernetes, add a NetworkPolicy for the gossip port in addition to any Kubernetes API or shared-store policies. Allow ingress and egress only between the replica pods that participate in the CRDT fabric, and keep the gossip port closed to clients, other namespaces, and infrastructure that is not part of the replica set.

### Dynamic peer discovery (beyond §6.6, opt-in)

Static peer lists work for a fixed replica set, but an elastically-scaled deployment (a Kubernetes `Deployment`/`StatefulSet`, an autoscaling group) adds and removes replicas at runtime. The `IPeerDiscovery` seam keeps the peer set current without a restart: a discovery mechanism periodically resolves the peers and updates (a) the client-facing `RedundantServerSet` published through `FindServers` (OPC 10000-4 §6.6.2.4.5.1) and (b), for active/active, the CRDT gossip fabric. **Static configuration (`AddServerRedundancy`) is the fallback** used until discovery finds peers.

| Mechanism | API | Source |
| --- | --- | --- |
| Static (fallback) | `UseStaticPeerDiscovery(peers)` | A fixed configured peer set. |
| DNS (dependency-independent) | `UseDnsPeerDiscovery(options)` | One A/AAAA record per replica — for example a Kubernetes headless service. No cloud SDK required. |
| LDS / LDS-ME | `UseLdsPeerDiscovery(findServers)` | `FindServers` / `FindServersOnNetwork` against a Local Discovery Server. The `FindServers` call is supplied as a delegate so the server package stays free of a client dependency. |
| Kubernetes | `UseKubernetesPeerDiscovery(...)` (`Opc.Ua.Redundancy.Kubernetes`) | EndpointSlices for the server Service, bridged into the generic seam. |
| Custom | `UsePeerDiscovery(factory)` | Any `IPeerDiscovery` implementation. |

```csharp
services.AddOpcUa()
    .AddServer(server => { })
    .AddNodeManager<MyNodeManagerFactory>()
    .UseReplicaNodeIdentity("example-set", ["urn:example:model", "urn:example:instances"])
    .UseActiveActiveRedundancy(aa => aa.GossipPort = 4840)
    .AddServerRedundancy(r => r.Mode = RedundancySupport.HotAndMirrored)  // static fallback
    // Dynamic: a Kubernetes headless service resolves to one address per replica.
    .UseDnsPeerDiscovery(dns =>
    {
        dns.HostName = "servers.default.svc.cluster.local";
        dns.GossipPort = 4840;       // CRDT fabric endpoint
        dns.ApplicationPort = 4840;  // OPC UA endpoint published to clients
    });
```

Each discovered peer carries a client-facing identity (`ServerUri` + `DiscoveryUrls`) and, optionally, a CRDT gossip endpoint. The refresh loop publishes the identities to the `RedundantServerSet` and pushes any gossip endpoints into the live active/active transports through an `IGossipPeerSink`. The gossip transport is **add-only**, so a scaled-up replica is added to the fabric immediately, while a decommissioned peer is not actively removed — it ages out as gossip to a dead endpoint simply fails and is retried. LDS and Kubernetes discovery yield OPC UA endpoints (not gossip endpoints), so pair them with DNS discovery of the gossip headless service when you also want the gossip fabric to scale dynamically. Discovery inherits the same secure-gossip defaults: newly-added peers join an already-authenticated transport, so mutual TLS still governs the fabric.



CRDT gossip is eventually consistent — it stays available under network partitions but is not linearizable: it converges without a leader but cannot offer a linearizable compare-and-swap or a change-feed, so exactly-once primitives — the single-use session nonce, lease/leader election — need a strongly consistent (linearizable, quorum-based) backend. `OPCFoundation.NetStandard.Opc.Ua.Redundancy` provides that backend as a Raft layer — Raft is the same consensus algorithm used by systems like etcd and Kafka to replicate state — and `UseRedundancyConsistency` lets you pick the model for the whole `RedundantServerSet`:

- **Eventual (default).** Bulk replicated state (address space, sessions, subscriptions) stays on the leaderless CRDT store; a `HybridSharedKeyValueStore` routes only the strong keyspaces (`nonce/`, `lease/`, `election/` by default, configurable) to a linearizable `RaftSharedKeyValueStore`. The default Raft backend provides linearizability within one process only.
- **Strong.** All shared state is served by the linearizable `RaftSharedKeyValueStore`; no CRDT is used. Choose this when every replicated value must be linearizable, accepting that writes require a quorum.

```csharp
services.AddOpcUa()
    .AddServer(server => { })
    // Pick the model BEFORE the distributed features so they compose over it.
    .UseRedundancyConsistency(options =>
    {
        options.Mode = RedundancyConsistencyMode.Eventual; // or Strong
        // options.BulkStoreFactory = sp => /* CRDT bulk store */;    // eventual mode
        // options.RaftConsensusFactory = sp => /* RaftCs replica */; // multi-pod
        options.UseRaftLeaderElection = false;  // The writer's grant must live in the guarded store.
    })
    .UseReplicaNodeIdentity("example-set", ["urn:example:model", "urn:example:instances"])
    .UseDistributedAddressSpace(options =>
    {
        options.NodeId = localReplicaId;
        options.LeaseMemberIds = ["replica-a", "replica-b", "replica-c"];
    })
    .UseDistributedSessions(); // Fast reconnect also requires the enrolled authority and signed channels.
```

Register the enrolled freshness view before enabling distributed writes.
`UseRedundancyConsistency` can register `RaftLeaderElection` for workloads
that only need consensus leadership. Distributed address-space publication
instead uses `SharedStoreLeaseElection` and a deadline-aware authority.
The authority rejects a superseded grant and a write that reaches the
grant's deadline, even when no successor has acquired it. Synchronize
replica and authority clocks so that the published UTC grant deadline
is meaningful to the authority.

The default `IRaftConsensus` is a private in-memory replica. For a network
cluster configure `RaftConsensusFactory` with pinned mutual TLS
(`TlsRaftTransport`) and a durable `RaftCs.Storage.File` write-ahead log.
On Kubernetes, `UseKubernetesRaftConsensus` maps StatefulSet ordinals to
member IDs; provision a certificate and stable address for each member.
Use a separate authenticated authority for freshness, not another prefix
in the payload cluster.

Custom consensus adapters must implement `IRaftConsensusLocality` to declare cross-process sharing. A prebuilt
`RaftNode` passed to `DefaultRaftConsensus` is treated as process-local unless the caller explicitly declares
that it uses a cross-process transport.

On the client side, `AddRaftClientSharedStore` registers a Raft-backed `ISharedKeyValueStore` and a native `RaftLeaderElection` for a client replica set in one call (the `ClientReplicaCoordinator` consumes both), `AddCrdtClientSharedStore` registers the CRDT-gossip (eventual) equivalent, and `AddRedundantClientSharedStore(mode, …)` is the mode-aware entry point that selects between them.

#### Snapshots of the Raft store

`RaftSharedKeyValueStore` is a replicated state machine: without a snapshot, a restarted replica rebuilds its state by applying the whole consensus log. `IRaftSnapshotManager` captures and restores that state so an application can bound the log. Every registration above (`UseRedundancyConsistency`, `AddRaftClientSharedStore`, `AddRedundantClientSharedStore`) registers it as a singleton next to the store; in eventual mode the `HybridSharedKeyValueStore` delegates to its Raft store, so a snapshot holds the strong keyspaces only.

- `CreateSnapshotAsync` commits a barrier and captures the state while the store applies it, so the snapshot holds exactly the commands committed up to and including the barrier. `RaftKeyValueSnapshot.LastIncludedCommand` is that position in the committed command stream (the commands delivered on `IRaftConsensus.Committed`, the same sequence on every replica); `RaftKeyValueSnapshot.Data` is the versioned encoding to persist, and it carries the position.
- `RestoreSnapshotAsync` replaces the state before the store applies the log; it shares the startup gate, so a store that is starting or has started rejects it with `InvalidOperationException`. Pass `RaftSnapshotLogReplay.AfterSnapshot` when the consensus delivers only the commands after the snapshot (its log was compacted up to the snapshot, or it starts empty), or `RaftSnapshotLogReplay.FromFirstCommand` when it replays its persisted log from the beginning; the store then skips the commands the snapshot already holds, so no command — in particular no compare-and-swap — is applied twice.
- A corrupt snapshot is rejected with `FormatException`: the decoder accepts only what the encoder produces (strict UTF-8 keys, canonical value markers, no payload for a null value, no duplicate key).

The Raft store accepts commands up to 4 MiB, including the UTF-8 key, both CAS
operands, and the command header. Snapshots are limited to 8 MiB and 65,536
entries. If the state exceeds those limits, snapshot capture fails and automatic
compaction leaves the log intact. Keep bulk values out of the Raft keyspaces
when the deployment requires bounded Raft log growth.

The `DefaultRaftConsensus` factories validate store snapshots before Raft
persists them and when opening existing storage. Keep the transport frame limit
and Raft incoming-message limit large enough for a snapshot plus Raft and
transport metadata. If you wrap a prebuilt `RaftNode`, its owner must configure
application snapshot validation when constructing the node; the store still
checks snapshots before applying them. A replica that cannot apply a committed
command or snapshot stops serving store operations, and the default consensus
adapter no longer reports local leadership. An unknown committed command is
not skipped: it may represent a state change, so the store cannot safely decide
CAS results or serve reads from the remaining log.

New engine snapshots carry their exact Raft index. A new replica can still read
old snapshots within the limits above; older replicas cannot read the new
engine format. Disable automatic compaction on all replicas until the upgrade
is complete. Portable snapshots from `CreateSnapshotAsync` keep their format.

The replay mode must match the log the consensus delivers after the restore. Choose it from the persisted state, not the intended compaction. `FromFirstCommand` skips the first `LastIncludedCommand` delivered commands, so it is valid only while the log is complete (starts at the first command); on a log compacted up to the snapshot it would silently skip committed updates made after the snapshot. `AfterSnapshot` applies every delivered command, so it is valid only when the log starts exactly after `LastIncludedCommand`.

The example names each snapshot by its position and relies on the log persisting its own compaction boundary (in command positions, updated atomically with the removal of the prefix). `ICompactedLog` stands for that application-owned adapter over the consensus engine's log.

```csharp
// Application-owned adapter over the consensus engine's persisted log, in committed-command positions.
interface ICompactedLog
{
    // The position of the last command removed by compaction, or 0 while the log is complete.
    long CompactedThrough { get; }

    // Removes the commands up to and including lastIncludedCommand and persists the new CompactedThrough.
    Task CompactThroughAsync(long lastIncludedCommand, CancellationToken ct);
}

// Application-owned. Contract: when PublishDurably returns, finalPath durably names the complete contents of
// tempPath (a power loss cannot undo the rename); on failure it throws. Both paths are on the same volume.
static class DurableFile
{
    const int MOVEFILE_REPLACE_EXISTING = 0x1;
    const int MOVEFILE_WRITE_THROUGH = 0x8;
    const int O_RDONLY = 0; // 0 on Linux, macOS and the BSDs
    const int F_FULLFSYNC = 51; // macOS

    public static void PublishDurably(string tempPath, string finalPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // Returns only after the move has been flushed to disk.
            if (!MoveFileEx(tempPath, finalPath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            return;
        }

        // rename(2) is atomic; it is durable only once the containing directory is flushed. The directory is opened
        // first so that its descriptor also reports a writeback error of the rename (Linux reports such errors only
        // to descriptors that were open when they occurred).
        int fd = open(Path.GetDirectoryName(Path.GetFullPath(finalPath))!, O_RDONLY);
        if (fd < 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        try
        {
            File.Move(tempPath, finalPath, overwrite: true);

            // On macOS fsync does not flush the drive's volatile cache; F_FULLFSYNC does (see fsync(2)).
            int flushed = OperatingSystem.IsMacOS() ? fcntl(fd, F_FULLFSYNC) : fsync(fd);
            if (flushed != 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            close(fd);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);

    [DllImport("libc", SetLastError = true)]
    static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    static extern int fsync(int fd);

    // fcntl is variadic; F_FULLFSYNC takes no argument, so only the fixed parameters are passed.
    [DllImport("libc", SetLastError = true)]
    static extern int fcntl(int fd, int cmd);

    [DllImport("libc")]
    static extern int close(int fd);
}

static string SnapshotFile(string directory, long position) =>
    Path.Combine(directory, $"{position:D20}.snapshot"); // zero-padded: ordinal order is position order

IRaftSnapshotManager snapshots = provider.GetRequiredService<IRaftSnapshotManager>();

// Periodically, or when the log grows large.
RaftKeyValueSnapshot snapshot = await snapshots.CreateSnapshotAsync(ct);
string snapshotPath = SnapshotFile(snapshotDirectory, snapshot.LastIncludedCommand);

// Write the new snapshot to a temporary file; every published snapshot stays intact.
string tempPath = snapshotPath + ".tmp";
await using (var stream = new FileStream(
    tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 4096,
    FileOptions.Asynchronous | FileOptions.WriteThrough))
{
    await stream.WriteAsync(snapshot.Data.Memory, ct);
    await stream.FlushAsync(ct);
    stream.Flush(flushToDisk: true); // fsync (F_FULLFSYNC on macOS) / FlushFileBuffers: the bytes are on disk before the rename
}

// Publish atomically and durably: the file is either absent or complete, also after a power loss.
DurableFile.PublishDurably(tempPath, snapshotPath);

// Only after the publication is durable compact the log, and only then delete the snapshots older than the new boundary.
await log.CompactThroughAsync(snapshot.LastIncludedCommand, ct);
foreach (string older in Directory.EnumerateFiles(snapshotDirectory, "*.snapshot")
    .Where(f => StringComparer.Ordinal.Compare(f, snapshotPath) < 0))
{
    File.Delete(older);
}

// On restart, before the first operation on the store. A leftover *.tmp file is an unpublished,
// possibly partial write: ignore or delete it.
long compactedThrough = log.CompactedThrough;
if (compactedThrough > 0)
{
    // Compacted log: it delivers only the commands after compactedThrough, so only the snapshot at exactly
    // that position fits. If it is missing, the read throws: do not fall back to another snapshot.
    var data = ByteString.From(await File.ReadAllBytesAsync(SnapshotFile(snapshotDirectory, compactedThrough), ct));
    await snapshots.RestoreSnapshotAsync(data, RaftSnapshotLogReplay.AfterSnapshot, ct);
}
else if (Directory.EnumerateFiles(snapshotDirectory, "*.snapshot")
    .OrderBy(f => f, StringComparer.Ordinal).LastOrDefault() is string newest)
{
    // Complete log: never compacted, or the process stopped between publishing the snapshot and compacting.
    // The consensus replays from the first command and the store skips what the snapshot holds.
    var data = ByteString.From(await File.ReadAllBytesAsync(newest, ct));
    await snapshots.RestoreSnapshotAsync(data, RaftSnapshotLogReplay.FromFirstCommand, ct);
}
// Otherwise there is no snapshot and the store applies the whole log.
```

The crash windows resolve from the persisted state alone:

- Stopped before the rename: only a `*.tmp` file is new; the log and the published snapshots are unchanged.
- Stopped after the rename, before compaction: `CompactedThrough` is still the previous boundary. With a complete log (`0`) the newest snapshot is restored with `FromFirstCommand`; with a log compacted up to an earlier snapshot, that earlier snapshot, still present because older snapshots are deleted only after compaction, is restored with `AfterSnapshot`. Using the new snapshot here with either mode would apply commands twice or skip them.
- Stopped after compaction, before the deletion: `CompactedThrough` names the new snapshot; the older files remain.

Never overwrite the published snapshot in place (for example with `File.WriteAllBytesAsync(snapshotPath, ...)`): that truncates it first, so an interrupted write can destroy the only snapshot after the log prefix it replaces was compacted. Keep the snapshot that matches the log's compaction boundary until the log is compacted up to a newer, durably published one:

- Write the temporary file in the same directory as the snapshots. The rename replaces the target atomically (`rename(2)` on POSIX, `MoveFileEx` on Windows) only on the same filesystem/volume; across volumes it degrades to a non-atomic copy and delete.
- `Flush(flushToDisk: true)` makes the file contents durable before the rename, so the rename never publishes a file whose data is still in the page cache.
- An atomic rename is not yet a durable one, and `CompactThroughAsync` must run only after `PublishDurably` returned: if the compaction boundary survived a power loss but the rename did not, `CompactedThrough` would name a missing snapshot and recovery could not proceed. `File.Move` alone guarantees neither: on Windows it does not request write-through, so `PublishDurably` calls `MoveFileEx` with `MOVEFILE_WRITE_THROUGH`; on POSIX the rename is a change to the containing directory, so `PublishDurably` flushes that directory after it — with `fsync` on Linux and the BSDs, and with `fcntl(F_FULLFSYNC)` on macOS, where `fsync` does not flush the drive's volatile cache. .NET offers no managed API for either.
- Network filesystems and some container volume drivers may not honour these guarantees; keep snapshots on a local or block-backed volume whose atomic-rename and fsync semantics are documented.

`LastIncludedCommand` counts committed application commands, not entries of the consensus engine's own log (which also holds leader no-ops and configuration changes), because `IRaftConsensus` does not expose log indexes. Compacting an engine's log therefore needs the engine to map the position to its own index.

`DefaultRaftConsensus` does that mapping itself: it implements `IRaftSnapshotConsensus`, whose `CommittedItems` stream carries each committed command with its log index and delivers the engine's snapshots (when a lagging replica installs the leader's snapshot, and first after a restart), and whose `CompactAsync` records a snapshot in the engine's storage and discards the log behind it. A store created with `new RaftSharedKeyValueStore(consensus, ownsConsensus, commitTimeout, compactionInterval)` over such a consensus bounds the log on its own: after every `compactionInterval` applied commands it snapshots its state into the engine. The engine's snapshot carries the command position, so the commands after it keep their positions on every replica; a store that installs it publishes the differences to its watchers, and `AppliedIndex` is the engine log index the state corresponds to. The engine's storage must keep snapshots (`MemoryStorage` and `RaftCs.Storage.File` do). The engine's snapshot replaces a state restored with `RestoreSnapshotAsync`, since the engine delivers every command after it; an application that lets the store compact does not need its own snapshot files. With dependency injection, set `RedundancyConsistencyOptions.RaftCompactionInterval` on the server, or pass the interval to the `AddRaftClientSharedStore` and `AddRedundantClientSharedStore` overloads that take it on the client; zero, the default, never compacts. Once a cluster has compacted its log, do not roll a replica back to a release whose store does not install the engine's snapshots (RaftCs 1.1.3 or earlier, or a store without these snapshots): it would receive only the commands after the latest snapshot and miss the state before it.

For Kubernetes, run the Raft members as a `StatefulSet` with stable network identities (so each Raft peer keeps its node id and address across restarts) and an odd member count (3 or 5) for a fault-tolerant quorum; a durable `RaftCs.Storage.File` WAL on a `PersistentVolume` lets a restarted pod rejoin without a full snapshot. A WAL in which RaftCs 1.1.4 or later recorded a membership (as the Kubernetes builder does when it bootstraps a fresh WAL), a snapshot, or a compaction cannot be opened by RaftCs 1.1.3 or earlier, which refuses it rather than misread it. Rolling a member back to such a release is therefore not supported: deleting its WAL instead would also lose the term and vote the member persisted, which Raft relies on. See the [Kubernetes High Availability Deployment](Kubernetes.md) guide.

### Sharing values across replicas: distributed value cache (beyond §6.6, opt-in)

OPC 10000-4 §6.6.2.2 requires identical NodeIds and AddressSpaces across a `RedundantServerSet` but does not standardize how live process *values* are cached or shared between replicas. `Opc.Ua.Redundancy.Server` adds an opt-in provider for this: `IDistributedValueCache` (default implementation `DistributedValueCache`) stores a node's last value in the distributed `INodeStateStore` and serves it back within a freshness bound. `UseDistributedAddressSpace` registers `IDistributedValueCache` in dependency injection (routed per node through the server's `INodeStateStoreRegistry`, populated when the server starts); a consumer that constructs the node-state store directly can build a `DistributedValueCache` over it instead.

`DistributedValueParticipation.EnableDistributedValueParticipation(variable, cache, maxAge, liveRead)` wires a variable's asynchronous read/write callbacks to the cache: writes cache write-through, and reads serve the last cached value while it is fresh (falling back to `liveRead` and caching the result). This lets the active replica publish a value once and every replica serve it, and it lets a promoted replica seed from the last value the former leader shared so a simulated/derived value continues across a failover rather than restarting. Monitored items are unaffected — they read through the normal pipeline — so a monitored item observes the shared value only where the read path participates, consistent with OPC UA monitored-item semantics and the requirement that monitored items "read as today".

```csharp
// Injected from DI (registered by UseDistributedAddressSpace).
IDistributedValueCache cache = /* ... */;

variable.EnableDistributedValueParticipation(
    cache,
    maxAge: TimeSpan.FromSeconds(10),
    liveRead: ct => new ValueTask<DataValue>(ReadLiveValue()));

// The active replica writes each new value through to the shared store;
// a promoted replica reads the last shared value on becoming leader.
await cache.CacheAsync(variable.NodeId, new DataValue(value, StatusCodes.Good, DateTimeUtc.Now));
(bool fresh, DataValue last) = await cache.TryGetAsync(variable.NodeId, maxAge);
```

Because the value cache writes through the shared `INodeStateStore`, its confidentiality/integrity is governed by the same `IRecordProtector` as the rest of the mirrored state (fail-closed for external stores without a protector). Cross-process value continuity therefore requires a store that propagates writes between replicas: it is verified on the strong-consistency (Raft) topology; on active/active eventual it depends on the CRDT address-space gossip transport. The `samples/Redundancy/RedundantServer` sample wires its `HighAvailability.Counter` through this provider — see the sample README's *Sharing values across replicas* section.

### Shared certificate stores (distributed trust lists) (beyond §6.6, opt-in)

OPC UA replicas in a `RedundantServerSet` must present the same PKI: a certificate trusted (or rejected) on one replica should be trusted (or rejected) on every replica, and CRLs must be shared. By default each replica keeps its trusted, issuer and rejected lists in a local `DirectoryCertificateStore` (or Windows `X509Store`), so trust decisions can diverge across replicas.

`SharedKeyValueCertificateStore` stores the **trusted**, **issuer** and **rejected** certificate lists and their **CRLs** in the same `ISharedKeyValueStore` that backs the rest of the high-availability state, and plugs in through the existing certificate store provider model so any `CertificateStoreIdentifier` can point at it. It holds **public certificates only** (`NoPrivateKeys` is `true`, `SupportsLoadPrivateKey` is `false`); distributing the application instance certificate with its private key is a future capability.

**Integrity, fail-closed.** Trust-list integrity is critical: an attacker with write access to the shared store must not be able to inject a trusted CA. Every record (certificate or CRL) is written through an `IRecordProtector` and verified on read; a forged or tampered record fails the authenticity check and is skipped (fail-closed) — it is never returned to a validator. An external, network-reachable store **must** use an authenticating protector (for example `AesCbcHmacRecordProtector`, keyed from a Kubernetes Secret / KMS, the same record-protection model used for mirrored sessions and subscriptions); an in-memory, single-process store may use the no-op `NullRecordProtector` (the default).

**Live propagation.** The certificate validator enumerates the trusted/issuer store on each validation (it caches the store instance, not the certificate list), and `SharedKeyValueCertificateStore.EnumerateAsync` reads the current shared-store state on every call, so a certificate trusted or rejected on one replica is observed by the others' next validation automatically — no restart and no explicit refresh. On a network-backed store (Raft/Redis), reading on every validation costs a round-trip; a future enhancement can cache the enumerated list locally and use `ISharedKeyValueStore.WatchAsync` to invalidate it (and emit `CertificateManager` `TrustListUpdated` / `CrlUpdated` change events) when another replica changes the shared state, keeping the read path fast while remaining live.

```csharp
using Opc.Ua;
using Opc.Ua.Security.Certificates;

// The shared store and protector come from the HA infrastructure
// (or an InMemorySharedKeyValueStore + NullRecordProtector for a single process).
var provider = new SharedKeyValueCertificateStoreProvider(sharedStore, protector);

CertificateManager manager = CertificateManagerFactory.Create(
    securityConfiguration,
    telemetry,
    options => options.AddStoreProvider(provider));
```

The provider is injectable — construct it from the DI-registered `ISharedKeyValueStore` and `IRecordProtector` and pass it through `CertificateManagerOptions.AddStoreProvider`; the direct construction above is the fallback. Point the security configuration's trusted/issuer/rejected stores at the distributed backend by setting each `CertificateStoreIdentifier` to store type `CertificateStoreType.SharedKeyValue` with a `kv:` store path (for example `kv:pki/trusted`, `kv:pki/issuer`, `kv:pki/rejected`); the built-in `Directory` and `X509Store` providers remain available. Every replica in the set uses the same shared store and the same paths, so they share one trusted list, one issuer list and one rejected store. The rejected-list trim (`AddRejectedAsync`) keeps the newest N entries best-effort (advisory, not security-critical). See [Certificate Manager](CertificateManager.md) for the certificate lifecycle model.

### Distributed PushManagement transactions (beyond §6.6, opt-in)

OPC UA Part 12 §§7.10.2-7.10.11 define a **single, server-wide** PushManagement configuration transaction: one Session owns it at a time, its `UpdateCertificate` / `CreateSelfSignedCertificate` / `DeleteCertificate` / TrustList changes are staged, and nothing takes effect until `ApplyChanges`. On a stand-alone server the default `PushConfigurationTransactionCoordinator` enforces this per process. In a `RedundantServerSet` that is not enough on its own: each replica has its own coordinator, so two administrators connected to two replicas could each open a transaction and stage conflicting certificate rotations at the same time.

`UseDistributedPushConfiguration()` (from `Opc.Ua.Redundancy.Server`) opts a server into a transaction that is single **across the whole replica set**, reusing the same high-availability building blocks as the rest of this document (the shared `ISharedKeyValueStore`, `IRecordProtector` and, optionally, the elected `ILeaderElection`). It is opt-in: a server that does not call it behaves exactly as before.

The built-in PushManagement trust-list, CRL, and issuer-chain write paths do
not atomically publish a revision with the current lease grant. Distributed
PushManagement returns `BadNotSupported` for those writes rather than letting
a former lease holder update shared trust. Trust-list reads and standalone
PushManagement are unaffected. Manage the replica set's trust material
through its trusted provisioning path.

**Cluster-wide single ownership.** `DistributedPushConfigurationTransactionCoordinator` wraps the per-server coordinator and guards it with a compare-and-swap **lease** in the shared store — the same lease pattern used by `SharedStoreLeaseElection` for leader election. A replica must hold the lease to start a transaction, so at most one replica has an active transaction at any time. The lease is acquired (or renewed) at an `await` boundary immediately **before** the synchronous `Stage`, so the coordinator's synchronous `Stage`/`CancelChanges` contract is preserved with no sync-over-async; a background loop renews the lease while the transaction is active and releases it as soon as the transaction is applied, cancelled, reset, or its owning Session closes. A replica that crashes stops renewing, and once the lease expires a standby can start a new transaction. Another replica that tries to stage while the lease is held is refused with `Bad_TransactionPending`, exactly as a second Session on one server would be.

**Pending regenerated keys across replicas.** `CreateSigningRequest(regeneratePrivateKey: true)` (§7.10.10) produces a private key that must survive until a matching `UpdateCertificate` consumes it — possibly on a **different** replica after a failover. `SharedKeyValuePendingCertificateKeyStore` persists that key in the shared store (scoped per CertificateGroup/CertificateType) instead of a local directory. It consumes the key atomically (only one replica wins a concurrent `TryTake`), wipes every private-key working buffer, and — like every other mirrored record — protects each entry with an `IRecordProtector` (authenticated encryption) so the shared store can be treated as untrusted. An external, network-reachable store **must** provide a protector; without one the pending-key store **fails closed** rather than persist a private key unprotected, matching the fail-closed default of the distributed session, subscription and trust-list stores.

**Composition with leader election.** Distributed PushManagement composes transparently with whichever leader election is configured. By default the shared-store lease alone enforces single ownership, so any replica a client reaches may own the transaction. Setting `RequireLeadership = true` funnels every transaction through the elected leader; when the Kubernetes extension is configured the leader is decided by the **Kubernetes-native `Lease`** already registered by `UseKubernetesLeaderElection` — no second Kubernetes client is created. Raft and shared-store leader election compose the same way.

```csharp
using Opc.Ua.Redundancy.Server;

builder
    // ... existing HA setup (enrolled freshness authority and record protector) ...
    .UseKubernetesLeaderElection()          // ILeaderElection = Kubernetes-native Lease
    .UseDistributedPushConfiguration(options =>
    {
        options.ReplicaId = Environment.GetEnvironmentVariable("POD_NAME")!;
        options.LeaseMemberIds = ["opcua-ha-0", "opcua-ha-1", "opcua-ha-2"];
        options.LeaseDuration = TimeSpan.FromSeconds(30);   // lease validity without renewal
        options.RenewInterval = TimeSpan.FromSeconds(10);   // background renew cadence
        options.KeyPrefix = "pushconfig/";                  // shared-store keyspace
        options.RequireLeadership = true;                   // only the K8s-elected leader owns the transaction
        // For an external store, configure authenticated encryption (or register an IRecordProtector):
        options.RecordProtectorFactory = sp => new AesCbcHmacRecordProtector(GetPushConfigKey());
    });
```

Give every replica a distinct `ReplicaId`, keep `RenewInterval` well below `LeaseDuration`, and share the same `KeyPrefix` and record-protection key across the set. See [Certificate Manager — PushManagement Transactions](CertificateManager.md#pushmanagement-transactions-opc-ua-part-12-7102-71011) for the underlying transaction model.

### GetEndpoints load direction (beyond §6.6, opt-in)

`UseServerLoadDirection(...)` lets a `GetEndpoints` request on a **dedicated balancing discovery URL** be answered with the endpoints of the best member of the `RedundantServerSet`, so a Client that connects there is **directed** to the active server (active/passive) or spread across equally-healthy servers by load (active/active). This is a non-standard, server-side load-direction *hint*: it **complements**, and never replaces, the standard client-driven `RedundantServerArray` + `ServiceLevel` selection of OPC 10000-4 §6.6.2.4, which remains the authoritative Failover mechanism.

```mermaid
sequenceDiagram
    participant Client
    participant LB as Balancing discovery URL
    participant Set as RedundantServerSet
    participant Best as Best server
    Client->>LB: 1. GetEndpoints (balancing URL)
    LB->>Set: 2. Rank members by ServiceLevel tier, then load
    Set-->>LB: 3. Endpoints of the best member
    LB-->>Client: 4. Return the best server's endpoints
    Client->>Best: 5. CreateSession/ActivateSession to the target's own endpoint + certificate
```

How it works. Each member publishes three integrity-protected records to the shared store: its health `ServiceLevel` (`svc/<uri>`), a separate **load weight** (`load/<uri>`, 0 idle … 255 fully loaded, from an injected `ILoadWeightProvider`), and its own `EndpointDescription`s (`endpoint/<uri>`, observed from normal discovery). A request that arrives on the balancing URL is resolved by the direction policy: rank members by health-`ServiceLevel` tier (Healthy › Degraded › NoData › Maintenance); if a peer is in a strictly higher tier it wins (active/passive → the active server), otherwise the least-loaded member of the top tier is chosen using the load weight, with random tie-breaking among equally-loaded members (active/active → load spreading). The local server serves its own endpoints when it is the best choice, when the peer view is stale, or when the target's endpoints are unavailable (fail-safe). `ServiceLevel` keeps its OPC UA meaning (health and Failover); load is a *separate* signal, so load never triggers a spurious Failover and a stale load weight only affects tie-breaking.

```csharp
services.AddOpcUa()
    .AddServer(server => { })
    .AddNodeManager<MyNodeManagerFactory>()
    .UseRedundancyConsistency(RedundancyConsistencyMode.Eventual)   // or Strong
    .AddServerRedundancy(r => r.Mode = RedundancySupport.Hot)
    .AddServerServiceLevel(new LeaderServiceLevelProvider(/* … */)) // real health signal
    .UseServerLoadDirection(options =>
    {
        options.BalancingEndpointUrl = "opc.tcp://ha.example.com:4840"; // the virtual/LB discovery URL
        // options.StalenessWindow = TimeSpan.FromSeconds(15);
        // options.LoadBandSize = 16;             // quantize load to damp oscillation
        // options.HealthSubBandSize = 0;         // 0 = all Healthy is one eligibility tier
    });
// Register an ILoadWeightProvider for load-aware balancing (default is a constant 0 = random spread).
```

Consistency. The direction inputs follow `UseRedundancyConsistency`: in **Eventual** (default) the `svc/`, `load/`, and `endpoint/` records ride the leaderless CRDT store; in **Strong** they are linearizable via Raft. The high-churn `load/` weight is always coalesced (`LoadPublishInterval`) so it never issues a write per load tick — a per-write quorum on a rapidly changing value is the overhead to avoid, and a slightly stale load tie-break still picks a healthy peer.

Conformance and client behavior. `GetEndpoints` (§5.4.2) is defined to describe *the server that received the request*, so directing to a peer is a deliberate extension; it is kept **gated** — plain discovery on any other URL returns the local server unchanged, so generic clients and tooling that inspect a specific server are unaffected. A returned `EndpointDescription` carries the target's own `ApplicationUri` and certificate, so the CreateSession server-endpoint tamper check (§5.6.2) still holds once the Client connects to the target. The stack's own Client needs no change to follow the redirect (it uses the returned endpoints to connect); point it at the balancing URL and pair it with `WithServerRedundancy()` so the standard client-driven `ServiceLevel` selection remains the authoritative complement — it already fails a Client that lands on a non-Healthy server over to the active one and, on a connect failure, retries the normal discovery URL / `FindServers`/`RedundantServerArray` path. This is **connect-time placement, not continuous balancing** — ongoing Failover still relies on the Client monitoring `ServiceLevel` per §6.6.

Security. Configure authenticated record protection for any networked
load-direction store. Only configured members with current records that
match their advertised application identity are eligible; otherwise
discovery returns local endpoints. Treat trusted members as part of the
deployment trust boundary and configure clients to validate each member's
certificate. Keep load banding, randomized tie breaks, and the load
coalescing interval to avoid moving many clients at once.

### Client-side high availability (replica sets)

OPC 10000-4 §6.6 covers redundant *servers* and the client behavior for connecting to them. A complementary, beyond-spec capability is a redundant *client* replica set: two or more client processes that cooperate so that exactly one — the leader — holds the active session and subscriptions while the others stand by (hot, warm, or cold) and take over on leader loss. This is provided by `OPCFoundation.NetStandard.Opc.Ua.Redundancy.Client`.

```mermaid
flowchart LR
    L["Client 1 (leader)"] <-->|leader election, session secret| KV[("ISharedKeyValueStore<br/>+ IRecordProtector")]
    S["Client 2 (standby)"] <-->|watch, promote| KV
    L -->|active session| Server["OPC UA Server"]
    S -.->|takes over on leader loss| Server
```

The two client replicas elect a leader and share the leader's session secret through the protected store; on leader loss the standby is promoted and reuses the token to re-activate (or recreates the session and transfers subscriptions).

The simplest way to consume this is `AddRedundantClientSession(...)` in `OPCFoundation.NetStandard.Opc.Ua.Redundancy.Client`: register a client shared store and election, then a redundant session, and resolve a single, stable `ISession`. Failover, leader election, and the underlying session churn are hidden — the application reasons only about `ISession`, and service calls block until this replica is the leader with a live session (synchronous members throw `BadInvalidState` until then).

```csharp
services
    .AddRaftClientSharedStore()                     // ISharedKeyValueStore + ILeaderElection
    .AddRedundantClientSession(options =>
    {
        options.NodeId = replicaId;
        options.Mode = ClientStandbyMode.Hot;
        options.CreateSessionAsync = ct => new ManagedSessionBuilder(configuration, telemetry)
            .UseEndpoint(endpoint)
            .WithServerRedundancy()
            .WithServerRedundancyOptions(new ServerRedundancyOptions
            {
                ExpectedServerApplicationUri = provisionedServerUri
            })
            .WithTokenReuseFailover()
            .ConnectAsync(ct);
    });

// A hosted service starts the coordinator; resolve the transparent handle anywhere and use it:
ISession session = provider.GetRequiredService<ISession>();
BrowseResponse response = await session.BrowseAsync(/* … */, ct);   // blocks until this replica leads
```

It reuses the server's interfaces, shared from `Opc.Ua.Core` under the `Opc.Ua.Redundancy` namespace:

- **Leader election** among the client replicas (`ILeaderElection`, e.g. `SharedStoreLeaseElection`), so exactly one replica is the active client at a time.
- **Shared session secret.** The leader persists its session secrets (`AuthenticationToken`, nonces) through `ISharedKeyValueStore`, encrypted and integrity-protected at rest by `IRecordProtector`. The coordinator is fail-closed: a non-in-memory store with no real protector is rejected. The leader publishes its session as a protected `SessionHandoff`. A follower promoted to leader creates its leader session as a takeover of that handoff, which reuses the token to `ActivateSession` and keeps the subscriptions. If the takeover fails, the follower's standby session becomes the leader and `ConfigureLeader` receives `fastActivated: false`. A demoted leader abandons its server session without closing it.
- **Mirrored endpoint authorization.** When the promoted standby's endpoint URL differs from the endpoint in the handoff, `ValidateMirroredEndpoint` must authorize the pair and the standby's endpoint becomes the takeover target. The coordinator also rejects a change to an explicitly configured security mode or policy. Without approval, takeover is skipped and the standby remains the leader. The validator establishes mirror-set membership; it does not replace normal certificate trust.
- **Standby modes** (`ClientStandbyMode`): Cold (elect only; connect+activate on promotion), Warm (keep a connected session, create subscriptions on promotion), Hot (keep a connected session with subscriptions sampling-only, enable publishing on promotion).

For non-DI callers, `RedundantClientSessionBuilder` builds the same `RedundantClientSession` (an `ISession`) directly. The lower-level `ClientReplicaSetBuilder` / `ClientReplicaCoordinator` seam is still available when you want to hold and drive the leader `ManagedSession` yourself:

```csharp
var coordinator = new ClientReplicaSetBuilder(telemetry)
    .WithNodeId(replicaId)
    .WithStandbyMode(ClientStandbyMode.Hot)
    .UseRedundancy(election, sharedStore, recordProtector)
    .UseSession(ct => new ManagedSessionBuilder(configuration, telemetry)
        .UseEndpoint(endpoint)
        .WithServerRedundancy()
        .WithServerRedundancyOptions(new ServerRedundancyOptions
        {
            ExpectedServerApplicationUri = provisionedServerUri
        })
        .WithTokenReuseFailover()
        .ConnectAsync(ct))
    // Required only when a promoted standby uses a different endpoint URL.
    .ValidateMirroredEndpoint((saved, standby, ct) =>
        ValidateMirroredMemberAsync(saved, standby, ct))
    .ConfigureLeader((session, fastActivated, ct) => ApplySubscriptionsAsync(session, ct))
    .Build();
await coordinator.StartAsync(ct);
```

The full token-reuse fast-activate from shared secrets and subscription recreate/transfer are exercised by the client replica-set sample and integration tests.

## Kubernetes deployment

Use the consolidated [Kubernetes High Availability Deployment](Kubernetes.md) guide for the `Opc.Ua.Redundancy.Kubernetes` package. It covers Kubernetes Lease election, EndpointSlice peer discovery, ServiceLevel-driven readiness, StatefulSet/Deployment and Service manifests, RBAC, probes, time synchronization, secrets, and GDS/NTRS registration.

## Samples

The [redundancy samples](../samples/Redundancy/README.md) show how to configure
mutual TLS and protected shared state. `RedundantServer` starts standalone by
default; the single-member Raft demo does not exercise failover.
`RedundantClient` reconnects to the same server unless you supply its
independently provisioned application URI. With that URI, it can read the
authenticated server's redundancy metadata and verify peers before failover.

The client Compose demo exercises isolated connectivity, not a replica set.
To run external replicas, provision the transport credentials and a separate
freshness authority as described in the sample guide. The server sample
does not enable the distributed historian.

## Security considerations

Use authenticated, encrypted channels to both the payload store and its
independent freshness authority. Provision record-protection keys through
a key ring or secret manager and limit and monitor keyspace growth. When a
required state record cannot be verified, do not serve it or promote a
replica that depends on it.

### Record context and plaintext ownership

The `IRecordProtector` contract requires a `ByteString context` on both `Protect`
and `TryUnprotect`. For stored records, use
`RecordProtectionContext.Create(recordType, fullStoreKey)`: strict UTF-8 encoding
of `recordType + "|" + fullStoreKey`. Type labels cannot contain `|`; keys retain
their exact case, escaping and configured prefixes. Readers use the actual key
returned by scans and change feeds, not just a type label or a reconstructed
identifier. This also binds snapshot chunks to their generation and ordinal,
and historical segments to their individual keys, independently of the storage backend.

```csharp
ByteString binding = RecordProtectionContext.Create("application-record", key);
ByteString envelope = protector.Protect(binding, plaintext);
await store.SetAsync(key, envelope, cancellationToken).ConfigureAwait(false);

(bool found, ByteString stored) = await store.TryGetAsync(key, cancellationToken).ConfigureAwait(false);
if (!found || !protector.TryUnprotect(binding, stored, out ByteString recovered))
{
    throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed);
}
```

Protect separately when the same plaintext belongs under two different keys;
do not copy a ciphertext between a current-record pointer and a generation
record. A wrong key, type, context or modified envelope fails closed. Never retry
with an empty context after a failed bound read. When binding is genuinely not
needed, pass `default(ByteString)` or `ByteString.Empty` explicitly; both encode
the same empty context. The string convenience extensions only convert to UTF-8
and invoke the required byte-context member once. They do not select a capability
or provide a fallback.

`AesCbcHmacRecordProtector` retains the envelope
`[version:1][keyId:4 LE][IV:16][ciphertext][HMAC-SHA256:32]`. Its MAC authenticates
`[contextLength:4 LE][context][header][ciphertext]`, including a zero context
length for an explicitly unbound record, and is checked before decryption.
`KeyRingRecordProtector` supplies the same context to active and retired keys.

Private-key consumers require `IOwnedRecordProtector.TryUnprotectOwned(context,
envelope, out byte[] plaintext)`. This transfers the original decrypted array,
independent of the store input, so the caller can wipe it with
`CryptoUtils.ZeroMemory` in a `finally` block. Do not implement this by calling
`TryUnprotect(...).ToArray()`: that leaves an unwiped decrypted copy.
`SharedKeyValuePendingCertificateKeyStore` rejects protectors without this
ownership contract. Owned key-ring reads skip members that cannot supply owned
buffers, without invoking their immutable-plaintext read path. If no capable
member authenticates a record, the ring returns `false` and an empty buffer;
pending-key stores treat that record as absent rather than throwing.
Custom KMS/HSM providers must implement the owned contract to read pending keys
protected by those members, including records retained during key rotation.
`NullRecordProtector` remains a non-authenticating, process-local test/demo
option, not a substitute for protection of a networked shared store.

### Shared application identity

Transparent redundancy uses one logical application identity. Every replica that serves the transparent virtual endpoint must use the same endpoint URL, ApplicationUri, application instance certificate, and private key so clients can validate one server identity and complete `ActivateSession` against any replica. The compromise blast radius of that shared private key is the entire transparent set: an attacker can impersonate the virtual server, terminate or redirect client trust, and participate in failover until the certificate is revoked and trust lists are updated. Prefer non-transparent redundancy with per-replica certificates when that shared-key risk is unacceptable.

For a transparent deployment behind a load balancer, advertise the virtual
endpoint from every replica and provision its shared application certificate
and key from a protected store. Use an independently verified freshness
authority for mirrored state. The [Kubernetes guide](Kubernetes.md) shows
the deployment wiring; the sample Compose files do not provision this topology.

Rotate the transparent shared application certificate/key as a coordinated replica-set operation. Issue the replacement certificate with the same virtual identity and endpoint subject alternative names, distribute the new private key through the certificate store or a secret manager without baking it into images, stage client and GDS trust-list updates so both old and new certificates are trusted during the overlap, restart or hot-reload replicas in a controlled window, verify every replica presents the new certificate at the virtual endpoint, then revoke/remove the old certificate and securely delete the old private key from all nodes and secret versions. Treat an emergency rotation after suspected compromise as a fail-closed event: drain or stop replicas that still hold the old key before restoring client access.

For client replicas, protect stored session tokens and nonces with a real
`IRecordProtector` and give the client coordinator an authenticated,
encrypted connection to its shared store. This protection authenticates
the stored bytes, but does not detect rollback on its own. A promoted
client must authenticate the intended member's certificate and match its
application URI before reuse or activation.
