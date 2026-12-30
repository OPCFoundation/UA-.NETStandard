<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Transport Profiles

This document is the practical companion to [`Profiles.md`](Profiles.md) and
describes how the OPC UA .NET Standard stack ships each of the transport
profiles defined in OPC UA Part 6 §7. It is aimed at developers who need
to host or connect to OPC UA servers over something other than the
default `opc.tcp://` transport — for example to traverse firewalls or
to integrate with web-based tooling.

## Contents

- [Transport profile matrix](#transport-profile-matrix)
  - [Committed session bindings](#committed-session-bindings)
  - [Incomplete-message resource limits](#incomplete-message-resource-limits)
  - [Responses to a peer that stops reading](#responses-to-a-peer-that-stops-reading)
  - [Delayed answer to an invalid message](#delayed-answer-to-an-invalid-message)
- [TLS tunnel (`opc.tls`)](#tls-tunnel-opctls)
- [Assembly layout](#assembly-layout)
- [Server-side configuration](#server-side-configuration)
  - [Security configuration](#security-configuration)
- [Client-side usage](#client-side-usage)
- [Discovery](#discovery)
- [Opt-in: Kestrel-hosted `opc.tcp`](#opt-in-kestrel-hosted-opctcp)
- [Implementing a custom byte transport](#implementing-a-custom-byte-transport)
  - [When you need this](#when-you-need-this)
  - [Contract summary](#contract-summary)
  - [Implementation checklist](#implementation-checklist)
  - [Wiring the transport into the channel pipeline](#wiring-the-transport-into-the-channel-pipeline)
  - [Worked example](#worked-example)
- [See also](#see-also)

## Transport profile matrix

| Profile | URL scheme | Wire format | UA Secure Conversation | Security modes |
|---|---|---|---|---|
| `uatcp-uasc-uabinary` | `opc.tcp://` | UA Binary | yes | `None`, `Sign`, `SignAndEncrypt` |
| `uatls-uasc-uabinary` (provisional) | `opc.tls://` | UA Binary, the `opc.tcp` messages through a TLS 1.3 connection | yes | `None`, `Sign`, `SignAndEncrypt` |
| `https-uabinary` | `opc.https://`, `https://` | UA Binary in HTTP body (`application/octet-stream`) | yes (one chunk per POST) | `None`, `Sign`, `SignAndEncrypt` |
| `https-uajson` | `opc.https://`, `https://` | UA JSON in HTTP body (`application/opcua+uajson`) | **no** — TLS only | `None` only |
| [`https-uajson-openapi`](https://profiles.opcfoundation.org/profile/2338) | `opc.https://`, `https://` | OpenAPI Mapping (Part 6 §G.3): per-service `POST /<service>` with body = `<Service>Request` JSON (`application/json; encoding=compact\|verbose`) | **no** — TLS only | `None` only |
| `wss-uasc-uabinary` | `opc.wss://`, `wss://` | UA Binary in WebSocket binary frame (sub-protocol `opcua+uacp`) | yes | `None`, `Sign`, `SignAndEncrypt` |
| `wss-uajson` | `opc.wss://`, `wss://` | UA JSON in WebSocket text frame (sub-protocol `opcua+uajson`) | **no** — TLS only | `None` only |
| [`wss-uajson-openapi`](https://profiles.opcfoundation.org/profile/2339) | `opc.wss://`, `wss://` | OpenAPI Mapping over WebSocket text frame (sub-protocol `opcua+openapi` / `opcua+openapi+<accesstoken>`) | **no** — TLS only | `None` only |

The JSON / OpenAPI profiles do not negotiate a UA SecureChannel; transport
security is provided exclusively by the surrounding TLS connection.
Servers MUST advertise these endpoints with `MessageSecurityMode.None`
and `SecurityPolicyUri = None`. The `https-uajson` and WSS JSON
profiles use the Compact (reversible) flavour mandated by
Part 6 §5.4.9 (`JsonEncoderOptions.Compact`). The OpenAPI profiles
select between Compact (default, mandatory) and Verbose via
the `application/json; encoding=compact|verbose` media-type parameter
on `Content-Type` / `Accept` — see [`WebApi.md`](WebApi.md) for the
full mapping table.

The OPC UA Profiles surface exposes the two OpenAPI profile URIs as
`Profiles.HttpsOpenApiTransport` (profile/2338) and
`Profiles.WssOpenApiTransport` (profile/2339); the `HttpsServiceHost`
emits the HTTPS twin as a discovery-only `EndpointDescription`
alongside each `SecurityMode.None` HTTPS-binary endpoint so discovery
clients see the OpenAPI route without hard-coding the URL.

Discovery retains binary, JSON and OpenAPI endpoints even when their URL and
security settings are identical. `GetEndpoints` profile filters select only
the requested profiles, including when translating an alternate hostname.
Managed client channels likewise include the effective transport profile in
their sharing key: equal URLs do not allow different wire encodings to share
an underlying channel.

The managed channel manager retains its own client certificate and chain.
Open attempts borrow independent snapshots, and each installed transport has
separate references until it is closed. Closing or rotating one channel does
not retire keys still used by another channel or an in-flight open.
Managed sessions prefer the active certificate registry over an older configured
store entry; unmanaged sessions retain explicit configured-store selection.
A session opened on a managed transport uses that transport's
owned certificate snapshot, including during recreation after rotation; a
later registry update cannot substitute a different key into that handshake.
Reconnects recheck certificate generations before reactivating sessions and
reporting readiness. Publishing identical certificate/issuer material does not
force another transport replacement; a changed issuer chain still does.
Rotation that supersedes successful work does not consume the failed-attempt
retry allowance. Reconnect time budgets and shutdown cancellation still apply.

UA-TCP reconnect hands the new connection to the retained channel without
closing it when the temporary handshake channel is retired. ECC and RSA-DH
handoffs move the owned ephemeral nonce objects, including the private key;
public nonce bytes cannot reconstruct them. The retained token's secret is
used when deriving the replacement keys. Continued sequence numbers are
checked against the retained channel, not treated as a new secure channel.
A rejected or failed handoff closes the new connection and releases its
unadopted token rather than restarting an orphaned receive loop. The peer
certificate remains available through failure auditing. Receive loops
have separate cancellation lifetimes; a retiring connection cannot stop its
replacement. Connection admission reserves capacity before invoking channel
callbacks, retires idle channels outside the listener lock, and closes rejected
sockets. Invalid response sequences fail pending requests promptly with
`BadSecurityChecksFailed`; diagnostics retain `BadSequenceNumberInvalid`.

Raw TCP, Kestrel TCP, and UACP WebSocket listeners honor the configured
`ConnectionRateLimiter` before allocating a channel or accepting a WebSocket
upgrade. Kestrel and UACP WebSocket listeners reserve their configured
`MaxChannelCount` capacity atomically, including pending admissions. The
reservation follows the physical transport through a reverse-connect handoff
and is released on closure, cancellation, failed attachment, or listener stop.
The host retains ownership of a supplied limiter. These limits are not
per-tenant fairness policies, and HTTP/JSON requests are not counted as UASC
channels.

### Committed session bindings

Managed servers expose `IServerSessionBindingProvider` to their listeners.
This read-only server lookup is separate from the client's
[`ISessionBindingProvider`](SessionBindings.md), which captures a generation-bound
dispatch client through `CreateBindingAsync`. Server hosts register custom lookup
implementations as `IServerSessionBindingProvider`; no shared interface combines
these capabilities.
The preview server lookup rename changes its public type identity: custom hosts
must update implementations and DI registrations and rebuild. It does not change
the lookup semantics or add members to existing session and transport interfaces.
`SessionManager` maintains distinct committed session/channel membership:
reactivation does not add another session, transfer moves only that session's
binding, and closure, timeout cleanup, or shutdown removes it. Resource
eligibility no longer depends on counting activation and close responses.

`TryGetSessionContext` provides an immutable `SessionBindingContext` after a
read-only lookup of a live, activated, unexpired session and its transport
binding. It does not refresh session activity or perform service authorization.
Full service validation is still required; re-query after queueing and compare
snapshot identity and activation sequence before reusing classification.
Sequences belong to a live session instance, so a restored session's snapshot
must not be confused with the earlier instance. Anonymous sessions do not
establish trusted tenants, and identity keys must not become unbounded metric
labels.

`StandardServer` uses its current session manager's optional capability by
default. A custom manager without that capability grants no managed session
classification. Core-only standalone channels without a provider retain
legacy response-count hints for compatibility; those hints are not authoritative
membership and must not be used to grant trusted reservations.

### Incomplete-message resource limits

UA Secure Conversation channels enforce message-size and chunk-count limits
including the incoming chunk, before retaining it. Exceeding a limit releases
the partial message and closes the channel; no final chunk is required to
trigger cleanup. A valid Abort chunk is not additional message payload: it
discards the partial message without consuming its size, chunk-count, or
reassembly-budget allowance. The channel stays open; a client reports the
peer's abort status for that request.

On server channels, `ChannelLifetime` also bounds assembly of an incomplete
message from its first retained chunk. Further chunks or other activity do not
restart that deadline. Channels sharing listener quotas and a clock share one
assembly timer, checked at half-lifetime intervals. Idle channels do not take
the partial-message lock during that check. The timer is released when the last
channel leaves the scope. This also works in bindings without an inactivity
sweep. For assembly deadlines, a zero or negative `ChannelLifetime` uses the
30-second transport default rather than disabling cleanup; other quota values
are not changed. Expiry attempts an ERR carrying `BadTimeout` before closing,
and cleanup still completes if that error cannot be sent.
Completed or discarded messages clear their assembly state,
and subsequent messages receive a fresh deadline. This applies before an OPC UA
session is created and to the UA-TCP, Kestrel TCP, and WebSocket bindings using
the server-channel pipeline.

Per-channel limits alone do not bound memory across many connections.
`ChunkReassemblyBudget` counts the actual arrays retained for intermediate
chunks across all listeners of a server. Its default is **64 MiB** for the
reference server, with half reserved as headroom for channels carrying activated
sessions. Reservations are released on completion, replacement, abort, fault, or
closure. Final chunks and normal response allocations are not charged.

A rejected chunk releases the partial message, reports
`BadTcpNotEnoughResources` when an error response can be sent, and closes the
channel permanently. General buffer allocation remains unrestricted by default.
See [reassembly-budget configuration](RateLimiting.md#incomplete-messages) for
sizing and scope. `MaxSessionCount` does not limit connections that have not
created a session.

### Responses to a peer that stops reading

A server channel queues its responses for one writer, which sends them in
order. A peer that keeps sending requests but stops reading leaves the writer
waiting for the socket, and the queued responses stay in memory. The channel
stops reading requests while more than 100 responses are queued, or while the
queued responses retain more than four of the largest messages the channel
exchanges (four times the larger of the negotiated maximum message size and the
send buffer size). It reads again once the queue has drained to half of both
marks. A peer that reads slowly is only slowed down; nothing is discarded.
Requests read before the pause still complete, for example held Publish requests,
and queue their responses. When the queued responses exceed four times the byte
mark (16 of the largest messages), the channel is closed with
`BadTcpNotEnoughResources`, and the server logs a warning.

A send that waits longer than `ChannelLifetime` for the peer to read closes the
channel. This also applies to a channel that serves a Session: Session activity
keeps such a channel from being closed as idle, but not when its writer is stalled.
Closing the channel releases the queued responses and logs a warning with the
wait time and the queued bytes. The UA-TCP, Kestrel TCP and binary WebSocket
(`opcua+uacp`) listeners all check their channels every half `ChannelLifetime`.

The HTTPS listener also applies this inactivity sweep to binary WebSocket
channels. JSON WebSocket connections (`opcua+uajson` and `opcua+openapi`,
including bearer-token variants) have the same idle limit when `ChannelLifetime`
is positive. Partial messages and WebSocket control frames do not extend that
deadline. In-flight binary and JSON requests, including Publish long polls, and
queued binary writes are protected from inactivity until their responses are
sent. Stalled writers still time out. Each JSON connection has a distinct
channel identity, so session keepalives refresh only their own connection.

When forward HTTPS/WSS admission reaches `MaxChannelCount` or aggregate
connection capacity, it can reclaim an unused WebSocket without a committed
session. Reclamation excludes partial messages and pending requests or writes.
Pending reverse-connect handoffs retain their existing admission deadline.

Hello negotiation also updates TCP and WebSocket receive-buffer sizes. The
Kestrel pipe transport rents for the actual chunk size instead of the listener
maximum, avoiding unnecessary retained capacity for small chunks.

### Delayed answer to an invalid message

After an invalid message (malformed bytes, a message out of order, or a failed
security check) the `opc.tcp` listeners wait a random time before they send the
Error message and close the connection, so that the response time does not tell
the peer which check failed (OPC 10000-2 §6.3). No thread and no lock is held
while the listener waits. The raw-socket and the Kestrel listener both do this;
the WebSocket and reverse-connect listeners do not.

| `ServerConfiguration` | `TransportListenerSettings` | Default |
| --- | --- | --- |
| `MinTransportErrorDelay` (ms) | `MinTransportErrorDelay` | 0 |
| `MaxTransportErrorDelay` (ms) | `MaxTransportErrorDelay` | 500 ms |

`MaxTransportErrorDelay = 0` turns the delay off. The largest value is ten
seconds, and the minimum must not exceed the maximum; otherwise the listener
does not open.

The delay does not let a peer hold more sockets than before:

* A waiting connection still counts against `MaxChannelCount` and keeps its
  connection reservation until its socket is closed. When a new connection needs the slot, the connection
  that has waited longest is closed at once, without its Error message.
* At most 100 connections of a listener wait at a time, also when
  `MaxChannelCount` is 0. Further connections get their Error message and are
  closed at once.
* Connections closed for lack of resources (`BadTcpNotEnoughResources`) never
  wait, and stopping the listener closes the waiting connections.

## TLS tunnel (`opc.tls`)

The OPC UA TLS tunnel (OPC 10000-6, *OPC UA TLS Tunnel*) exchanges the UA-CP
messages of `opc.tcp` over a TLS connection instead of the bare socket. The
`SecurityPolicyUri`, the `SecurityMode` and every other parameter of the
SecureChannel are those of `opc.tcp`; the TLS layer adds a post-quantum key
exchange below a SecureChannel that keeps its classic RSA or ECC policy. With
`SecurityMode` `None` the TLS layer provides all the security.

It needs no web server: `TlsTransportListener` is the `opc.tcp` listener with
a `System.Net.Security.SslStream` between the socket and the chunk framing
(`TlsByteTransport`), and lives in `Opc.Ua.Core`. It is available on .NET 8
and later, not on .NET Framework.

```csharp
builder.Services
    .AddOpcUa()
    .AddOpcTlsTransport()
    .AddServer(configuration =>
        configuration.ServerConfiguration!.BaseAddresses =
            ["opc.tcp://localhost:4840/Server", "opc.tls://localhost:4841/Server"]);
```

A client connects to an `opc.tls://` endpoint like to any other; the channel
factory is part of the default bindings and of `AddOpcTlsTransport()`.

### What the transport profile requires

The `TransportProfileUri` of an endpoint selects a `TlsTunnelProfile`: TLS 1.3
or later and a fixed list of algorithms. `TlsTunnelProfile.Default` belongs to
`Profiles.UaTlsTransport`:

| | Permitted |
|---|---|
| Protocol | TLS 1.3 or later |
| Key exchange group | `X25519MLKEM768`, `SecP256r1MLKEM768`, `SecP384r1MLKEM1024`, `MLKEM768`, `MLKEM1024` |
| Cipher suite | `TLS_AES_256_GCM_SHA384`, `TLS_CHACHA20_POLY1305_SHA256` |
| Certificate public key | not restricted by the profile; the trust list of the application decides |

> OPC 10000-7 has not published this profile. The URI
> (`http://opcfoundation.org/UA-Profile/Transport/uatls-uasc-uabinary`) and the
> algorithm list are the working assumption of this stack and will change with
> the specification; both are defined in one place, `Profiles.UaTlsTransport`
> and `TlsTunnelProfile.Default`.

### A connection that does not comply is closed

The TLS implementation of the platform (SChannel, OpenSSL, ...) decides which
key exchange groups and cipher suites it offers and selects, from machine wide
configuration. .NET lets an application set the protocol version everywhere and
the cipher suites on Linux and macOS; it does not let it choose the key
exchange group and does not report the one that was negotiated.

The tunnel therefore checks the outcome of every handshake, on the client and
on the server:

1. Only TLS 1.3 is enabled.
2. The version, the cipher suite and the key exchange group are read from the
   ServerHello, which TLS 1.3 sends in the clear and both peers authenticate
   with the handshake (`TlsHandshakeObserver`).
3. If any of them is not in the profile, or cannot be determined, the
   connection is closed before a UA-CP message is sent or accepted. The client
   fails with `BadSecurityPolicyRejected` and the reason; both sides log it.

A machine whose TLS configuration does not offer an ML-KEM group therefore
cannot open an `opc.tls` connection: it is refused, not downgraded. On Linux
OpenSSL 3.5 or later offers `X25519MLKEM768` by default. On Windows it depends
on the version and the configuration of SChannel.

### Certificates and trust

The certificates of the tunnel are usually not those of the SecureChannel,
whose public key algorithm is fixed by the `SecurityPolicy`.

- The listener authenticates with a certificate of the application: the first
  one the profile permits and the platform can use for TLS, in the order
  ML-DSA, ECC, RSA. Whether the platform can use a certificate is found out
  with one handshake over the loopback interface; a certificate with a ML-DSA
  key is skipped where the TLS implementation does not support ML-DSA yet.
- The client validates the TLS certificate of the server with the certificate
  validator of the application (its trust list), and checks the host name.
- The listener requests a client certificate and does not require one. A client
  presents the application certificate of its channel when the platform can use
  it; the listener validates it with the certificate validator of the server.

### Not implemented

- The binding of the SecureChannel keys to the TLS connection
  (*TLS Tunnel Binding*, the `TlsBindingThumbprint` in the key derivation).
- The comparison of the `ApplicationUri` in the TLS certificate with the one in
  the SecureChannel certificate (*TLS Peer Trust and EndpointDescription*).
- Reverse connections: a `TlsTransportListener` refuses to open as a
  reverse-connect listener and to send a ReverseHello.

## Assembly layout

* **`Opc.Ua.Core`** (referenced by every Server / Client application):
  - `IUaSCByteTransport` — the runtime transport boundary used by the
    UA Secure Conversation channel pipeline.
  - `TcpByteTransport`, `TcpByteTransportFactory` — TCP implementation.
  - `TcpTransportChannel` + `TcpTransportChannelFactory` — client-side
    channel for `opc.tcp://`.
  - `HttpsTransportChannel` + `HttpsTransportChannelFactory`,
    `OpcHttpsTransportChannelFactory` — polymorphic client-side channel
    that handles both `https-uabinary` and `https-uajson` based on the
    endpoint's `TransportProfileUri`.
* **`Opc.Ua.Bindings.Https`** (optional, Kestrel-dependent; requires
  an explicit package reference and transport registration):
  - `HttpsTransportListener` — Kestrel-hosted listener that dispatches
    requests on `(Upgrade, ContentType)` to the binary / JSON / WSS
    handlers.
  - `HttpsTransportListenerFactory`, `OpcHttpsTransportListenerFactory`
    — listener factories for `https://` and `opc.https://`.
  - `WssTransportListenerFactory`, `OpcWssTransportListenerFactory` —
    listener factories for `wss://` and `opc.wss://`.
  - `WebSocketClientByteTransport` + `WebSocketClientByteTransportFactory`,
    `WssTransportChannel`, `WssTransportChannelFactory`,
    `OpcWssTransportChannelFactory` — client-side WSS+uacp.
  - `WssJsonTransportChannel`, `WssJsonTransportChannelFactory` —
    client-side WSS+uajson (one WebSocket per transport channel, with
    serialized request/response exchanges).
  - `JsonRequestMapper` — shared JSON encode / decode helper used by
    both server handlers.

For both WSS variants the HTTPS / WSS factories live in
`Opc.Ua.Bindings.Https`; consumers register them via the
`AddHttpsTransport()` / `AddWssTransport()` DI extensions on
`IOpcUaBuilder` or a specialized server builder, or by constructing a
`DefaultTransportBindingRegistry` and calling `RegisterListenerFactory` /
`RegisterChannelFactory` directly for non-DI hosts. Applications must
reference `OPCFoundation.NetStandard.Opc.Ua.Bindings.Https` directly; Server
and GDS packages do not pull the optional binding transitively.

`AddHttpsTransport(options => ...)` is available as a one-shot registration
for the Kestrel HTTPS stack. It registers HTTPS and WSS by default and can
attach the WebApi binding and authentication callbacks in the same fluent
chain. `AddWebApiTransport()` and `AddKestrelOpcTcpTransport()` are
order-independent with the underlying HTTPS/TCP registrations.

## Server-side configuration

Servers declare endpoints via `ApplicationConfiguration` →
`ServerConfiguration` → `BaseAddresses`. Each base address yields a
single listener for its scheme.
If a discovery or hosted server has a non-TCP base address but the matching
transport binding has not been registered, startup throws a clear error that
names the missing scheme and suggested `Add*Transport()` method.

```xml
<BaseAddresses>
  <ua:String>opc.tcp://localhost:62541/MyServer</ua:String>
  <ua:String>opc.https://localhost:62540/MyServer</ua:String>
  <ua:String>opc.wss://localhost:62543/MyServer</ua:String>
</BaseAddresses>
```

* The `opc.tcp` listener uses the lightweight raw-socket
  `TcpTransportListener` by default (no ASP.NET Core dependency). An
  opt-in alternative shipped in `Opc.Ua.Bindings.Https` (`net10.0`+) is
  described below.
* The `opc.https` and `opc.wss` listeners both share a single
  `HttpsTransportListener` per `(host, port)` — Kestrel routes the
  inbound HTTP request to the right handler based on the
  `Upgrade` / `Content-Type` headers. Concretely:
  - `POST` with `Content-Type: application/octet-stream` →
    `https-uabinary` handler.
  - `POST` with `Content-Type: application/opcua+uajson` →
    `https-uajson` handler.
  - HTTP Upgrade with `Sec-WebSocket-Protocol: opcua+uacp` →
    full UASC WebSocket session.
  - HTTP Upgrade with `Sec-WebSocket-Protocol: opcua+uajson` →
    request/response JSON WebSocket session.

### Security configuration

The HTTPS and WSS listeners share the same TLS configuration via
`HttpsConnectionAdapterOptions`. By default the listener serves
`SecurityMode.None`; setting
`ServerConfiguration.HttpsMutualTls = true` requires the client to
present a TLS certificate which is matched against the
`ClientCertificate` field of the UASC `OpenSecureChannelRequest`.

The JSON sub-profiles (`https-uajson` and the WSS `opcua+uajson`
sub-protocol) only accept `SecurityMode.None` regardless of the
configured security policies — see Part 6 §7.4.5 / §7.5.2 for the
spec rationale.

Without mutual TLS (`HttpsMutualTls = false`) every HTTPS and WSS
endpoint description is `SecurityPolicy None`, so no application
certificate is checked and the user token is the only access control.
HTTPS endpoints never offer the `Anonymous` user-token policy then. WSS
endpoints (binary, JSON and OpenAPI) offer `Anonymous` only when the
server also configures a `None` security policy; with a secure-only
policy list, clients must authenticate with a user name, certificate or
issued token.

Binary WSS SecureChannels participate in application peer-trust revalidation.
A committed `Peers` TrustList or CRL change closes only channels whose complete
peer chain no longer validates, including outbound reverse connections, without
restarting the shared HTTPS host. Ordinary request-scoped HTTPS remains governed
by its TLS validation rather than this application-channel sweep.

All HTTPS and WSS client bindings, including WebApi, require the TLS certificate
to match the endpoint hostname before invoking a configured OPC UA certificate
validator. Trusting a certificate or its issuer does not bypass hostname
verification. This also applies to TLS-only JSON bindings.

All HTTP, WebSocket and WebApi dispatch paths forward the observed remote IP
address for authentication lockout accounting. Unsecured clients cannot reset
that bucket by opening a new connection or changing their ApplicationUri.
When a transport cannot supply a peer address, the fallback bucket is
session-local, never shared by every client of a listener.

## Client-side usage

The client API is the standard `ManagedSessionBuilder` flow; the
transport is selected automatically from the endpoint URL scheme and
`EndpointDescription.TransportProfileUri`:

```csharp
ITelemetryContext telemetry = DefaultTelemetry.Create(builder => builder.AddConsole());
var application = new ApplicationInstance(telemetry)
{
    ApplicationName = "MyClient",
    ApplicationType = ApplicationType.Client
};
ApplicationConfiguration configuration = await application
    .Build("urn:localhost:MyClient", "urn:localhost:product")
    .AsClient()
    .AddSecurityConfiguration("CN=MyClient")
    .CreateAsync()
    .ConfigureAwait(false);

// 1) Connect to a known opc.wss endpoint (binary UASC):
ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint("opc.wss://server.example.com:62543/MyServer")
    .ConnectAsync(ct)
    .ConfigureAwait(false);

// 2) HTTPS-JSON endpoint (Security Mode None):
var jsonEndpoint = new EndpointDescription
{
    EndpointUrl = "opc.https://server.example.com:62540/MyServer",
    SecurityMode = MessageSecurityMode.None,
    SecurityPolicyUri = SecurityPolicies.None,
    TransportProfileUri = Profiles.HttpsJsonTransport
};
ManagedSession jsonSession = await new ManagedSessionBuilder(configuration, telemetry)
    .UseEndpoint(new ConfiguredEndpoint(null, jsonEndpoint))
    .ConnectAsync(ct)
    .ConfigureAwait(false);
```

A few notes:

* The `opc.wss://` scheme is the OPC UA alias; the stack normalises it
  to `wss://` (the IETF scheme) and falls back to
  `Utils.UaWebSocketsDefaultPort` (4843) when no explicit port is
  supplied.
* The WSS client requires the server to select the requested WebSocket
  sub-protocol. If the server returns anything else the connection
  fails with `BadNotConnected`.
* The WSS-JSON client (`opcua+uajson`) reuses one WebSocket for session
  establishment and subsequent requests on the channel. The client waits
  for each response before sending the next request, so a pending `Publish`
  can delay other services on that channel. The server's `opcua+uajson` loop
  also processes one request at a time; full-duplex service multiplexing
  requires both a client response dispatcher and concurrent server dispatch
  with serialized response writes. If the socket is lost, the client
  must open a new transport channel rather than reuse the old one.
* The HTTPS client (binary or JSON) reuses a single `HttpClient` per
  channel; the encoding is selected from
  `EndpointDescription.TransportProfileUri` at request time.

The WSS OpenAPI client (`opcua+openapi`) keeps a persistent connection and
multiplexes requests, so an outstanding Publish does not block other services.
It assigns unique, nonzero wire request handles for that connection while
preserving caller-owned request objects and caller-visible response handles.
Concurrent requests must use distinct caller handles; a handle can be reused
after completion, cancellation or timeout. The shared `ClientBase` caller-handle
sequence can wrap; it is separate from the connection-local wire allocator.
Terminal requests release their pending state without waiting for a server reply, and late replies cannot
complete a newer request.

An attributable response-decoding failure, such as exceeding `MaxArrayLength`,
fails only that request. Other pending requests and subsequent requests keep
using the connection. Transport/framing failures and responses that cannot be
attributed to an issued wire handle still close it.

Caller cancellation and request timeout cancel send-lock admission and the
pending response, not an already-started WebSocket send. An admitted send uses
the connection's shutdown token and finishes independently of the caller;
shutdown drains it before disposing the socket.

`CancelRequest.RequestHandle` is translated to the wire handle of the currently
outstanding request with that caller handle. A retired or unknown target maps
to a reserved, never-issued wire handle, so it cannot cancel an unrelated request.
Wire handles never wrap: exhaustion closes the connection with
`BadConnectionClosed` and requires reopening it. Shutdown closes operation
admission, cancels queued sends and close operations, and drains admitted
socket users before disposing connection resources.

A UA-TCP channel encodes a message into pooled chunks of the send buffer size.
It takes at most one chunk more than a message within the channel's message
size and chunk count limits fills, and no more than the encoder's
`MaxMessageSize` allows, so a message past a limit stops being encoded as soon
as it passes it instead of being encoded in full first. A message past the
channel's limits still ends with an abort chunk (`BadResponseTooLarge` for a
response, `BadRequestTooLarge` for a request); a response past only the
encoder's `MaxMessageSize` is answered with a `BadEncodingLimitsExceeded`
ServiceFault, without encoding the response a second time.

On the server, the Browse, BrowseNext, Call, Read and HistoryRead services of a
binary encoded request also charge the results they keep for the response
against the server's `MaxMessageSize`
while the node managers build them, using a lower bound of the encoded size.
A request whose results cannot fit fails with `BadResponseTooLarge` once the
bound passes the limit, instead of after all results are built. Browse fetches
at most one reference more per node than the rest of that budget holds at the
smallest reference size, also when the client asks for no limit
(`requestedMaxReferencesPerNode` 0). A Read stops reading further nodes once
its values pass the limit; node managers derived from `AsyncCustomNodeManager`
charge each value as they read it, other node managers are charged by the
dispatcher after they return. A raw HistoryRead returns at most the values that
fit the rest of the budget and a continuation point for the others, also when
the client asks for no limit (`NumValuesPerNode` 0 or a huge value). If none of
its values fits what other operations of the request left, it returns no values
and a continuation point that resumes at the first one; only a value that
alone exceeds the limit fails the request with `BadResponseTooLarge`. Because a
history page must be sent, not refused, its values are measured with the binary
encoder rather than bounded from below, and the HistoryRead budget leaves room
for the response header and for each result's status, continuation point and
history data header. The last page of a read has no continuation point and may
use that room. When the client asks for operation diagnostics, an empty
diagnostic info is reserved per result; their content is not. When the reserved
framing alone exceeds the limit (very many results for a small limit), the
budget starts with nothing left and no value fits. Requests
in other encodings, which can encode below the binary bound, and in-process
callers of the node managers have no budget.

HTTPS binary, JSON, and OpenAPI clients obtain response headers before
buffering the body. A positive `MaxMessageSize` limits the actual body bytes, including
chunked responses or misleading `Content-Length` values. An oversized
response fails with `BadResponseTooLarge`; the reader consumes at most one
byte beyond the limit to detect the overflow. HTTP error responses are
disposed without buffering their bodies.

The request deadline and caller cancellation remain active while the
response body is being read. The binary/JSON transport reports socket
connection failures as `BadNotConnected`, socket or request timeouts as
`BadRequestTimeout`, and other HTTP failures as `BadUnknownResponse`, while
preserving the original exception for diagnostics. HTTP 429/503 retain
their `BadServerTooBusy` and `Retry-After` handling.

## Discovery

`GetEndpoints` and `FindServers` return the `EndpointDescription` list
declared by the listener for each base address. For TCP, HTTPS-binary,
and WSS+uacp the description includes the correct `TransportProfileUri`
(`uatcp-uasc-uabinary`, `https-uabinary`, `wss-uasc-uabinary`
respectively). The JSON sub-protocols are reachable on the same URL as
their binary counterparts and clients select them explicitly via the
`Content-Type` header (HTTPS) or the `Sec-WebSocket-Protocol` header
(WSS). The HTTPS / WSS service hosts also emit a discovery-only
**JSON-twin** `EndpointDescription` (`TransportProfileUri =
Profiles.HttpsJsonTransport` / `Profiles.UaWssJsonTransport`,
`SecurityMode = None`) for every `SecurityMode = None` binary endpoint,
so JSON-aware clients see the profile in `GetEndpoints` without needing
to construct the description themselves. The twin is discovery-only
(no separate listener) — the existing binary listener handles content
negotiation.

## Opt-in: Kestrel-hosted `opc.tcp`

By default the stack ships **two** listener implementations for
`opc.tcp://`:

| Package | Listener | When to use |
| --- | --- | --- |
| `Opc.Ua.Core` (default) | `TcpTransportListener` | Raw `Socket` + `SocketAsyncEventArgs`. No ASP.NET Core dependency. The right choice for trimmed / AOT deployments and for environments that already avoid pulling in `Microsoft.AspNetCore.App`. |
| `Opc.Ua.Bindings.Https` (opt-in, `net10.0`+) | `KestrelTcpTransportListener` | Hosts `opc.tcp://` on Kestrel via `Microsoft.AspNetCore.Connections.ConnectionHandler`. Lets a single `IHost` serve `opc.tcp`, `opc.https`, and `opc.wss` so consumers manage one HTTP-style runtime, share TLS plumbing, and share observability middleware. |

The Kestrel-TCP listener uses the same `IUaSCByteTransport` runtime
boundary as the raw-socket listener, so the UASC channel pipeline is
unchanged. It supports the full feature set the raw-socket listener
does, including:

* forward (server) and **reverse-connect** listener modes,
* per-listener TLS certificate hot-update via
  `ITransportListenerCertificateRotation`,
* discovery (`EndpointDescription` emission via the shared
  `TcpServiceHost` base).

Swap it in by registering the factory through the DI container
**before** opening any `opc.tcp` listener (typically at application
startup):

```csharp
// Standalone non-DI consumers:
DefaultTransportBindingRegistry registry =
    DefaultTransportBindingRegistry.WithDefaultTcp();
registry.RegisterListenerFactory(new KestrelTcpTransportListenerFactory());
// Pass to ServerBase (via ctor / TransportBindings setter) before StartAsync.

// Microsoft.Extensions.DependencyInjection consumers:
services
    .AddOpcUa()
    .AddOpcTcpTransport()           // raw-socket opc.tcp default
    .AddKestrelOpcTcpTransport();   // last-writer-wins: overrides with Kestrel
```

`AddKestrelOpcTcpTransport()` installs an `ITransportBindingConfigurator`
that runs after `AddOpcTcpTransport()`, so the registry resolves the
Kestrel listener factory for `opc.tcp://`. The same pattern applies to
`AddHttpsTransport()` / `AddWssTransport()` (HTTPS / WSS) and any custom
binding registered via `AddCustomTransport<TListener, TChannel>()`.

> **`AddOpcTcpTransport()` is optional.** `AddOpcUa()` already seeds the mandatory raw-socket `opc.tcp` listener and channel factories into the transport binding registry, so clients and servers reach `opc.tcp://` without it. Call it only to be explicit; the `Add*Transport()` extensions above still override the seeded defaults (last-writer-wins per URI scheme) whether or not it was called.

The package targets net10.0+ only (the ASP.NET Core `ConnectionContext`
API surface used to bridge `Socket`-like semantics — `LocalEndPoint`,
`RemoteEndPoint`, `ConnectionClosed` — is not consistently available
on older TFMs). Consumers on net48 continue to use
the raw-socket default.

## Implementing a custom byte transport

The OPC UA Secure Conversation (UASC) binary channel pipeline talks to
the wire through a narrow byte-level abstraction —
[`IUaSCByteTransport`](../src/Opc.Ua.Core/Stack/Tcp/IUaSCByteTransport.cs).
It is the public extension point for plugging in custom transports
beyond the built-in TCP and WebSocket implementations.

### When you need this

Use cases that are good fits for a custom byte transport:

- **Named pipes / Unix domain sockets** for fast loopback IPC.
- **QUIC / HTTP/3** to replace the TCP transport's congestion behaviour.
- **In-process bridges** for unit tests or co-located server/client pairs
  that want to skip the network stack entirely.
- **Tunnels** (SSH, custom L4) that wrap the UASC chunks in another
  framing.

Use cases that should NOT use this:

- A new sub-protocol that changes UASC framing — that lives inside the
  channel implementation, not the transport.
- HTTPS-binary or HTTPS-JSON variants — those are handled in
  `Opc.Ua.Bindings.Https` outside the UASC pipeline.

### Contract summary

```csharp
public interface IUaSCByteTransport
{
    string Implementation { get; }                  // diagnostic id
    TransportChannelFeatures Features { get; }      // optional capabilities
    EndPoint? LocalEndpoint { get; }                // may be null
    EndPoint? RemoteEndpoint { get; }               // may be null

    ValueTask ConnectAsync(Uri url, CancellationToken ct);
    ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct);
    ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct);
    ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct);
    void Close();
}

public interface IUaSCByteTransportFactory
{
    string Implementation { get; }
    IUaSCByteTransport Create(
        BufferManager bufferManager,
        int receiveBufferSize,
        ITelemetryContext telemetry);
}
```

Each Send / Receive operates on **exactly one** complete UASC
`MessageChunk` (Part 6 §6.7.2). The channel pipeline above the transport
owns chunk-level framing — your job is to move chunk bytes across the
wire.

### Implementation checklist

- [ ] Buffer ownership. Buffers returned by `ReceiveChunkAsync` are
      rented from the supplied `BufferManager`; the caller (the UASC
      channel) returns them via `BufferManager.ReturnBuffer` once the
      chunk has been processed. Do **not** pool or reuse the same array
      across receives.
- [ ] Idempotent `Close`. The channel may dispose a transport from
      multiple paths (normal shutdown, fatal error, channel-state race);
      every implementation MUST treat `Close()` as a no-op when already
      closed.
- [ ] Cancellation. `ReceiveChunkAsync` should observe the cancellation
      token while awaiting peer data — long-lived sessions rely on this
      to tear down cleanly.
- [ ] Error mapping. Map transport-layer errors to
      [`ServiceResultException`](../src/Opc.Ua.Types/Utils/ServiceResultException.cs)
      with the matching `StatusCodes.BadXxx` (`BadConnectionClosed`,
      `BadTcpMessageTypeInvalid`, `BadTcpMessageTooLarge`, …) so the
      channel can route them through normal UA fault paths.
- [ ] Vectored Send. The `BufferCollection` overload is called by the
      channel for chunks that span multiple buffers (typical for the
      asymmetric handshake). If your transport does not support
      vectored writes, concatenate the segments into a single buffer
      before sending (as `WebSocketByteTransportBase` does).
- [ ] Client vs server. Client transports implement `ConnectAsync` to
      dial outbound; server transports built from an
      already-accepted connection should throw `NotSupportedException`
      from `ConnectAsync` (this is the contract enforced by
      `UaSCUaBinaryClientChannel`).

### Wiring the transport into the channel pipeline

#### Client side

Implement [`IUaSCByteTransportFactory`](../src/Opc.Ua.Core/Stack/Tcp/IUaSCByteTransport.cs)
and hand the factory to a subclass of
`UaSCUaBinaryTransportChannel`:

```csharp
internal sealed class MyTransportFactory : IUaSCByteTransportFactory
{
    public string Implementation => "UA-MY";
    public IUaSCByteTransport Create(BufferManager bm, int rxSize, ITelemetryContext tel)
        => new MyByteTransport(bm, rxSize, tel);
}

public sealed class MyTransportChannel : UaSCUaBinaryTransportChannel
{
    public MyTransportChannel(ITelemetryContext telemetry)
        : base(new MyTransportFactory(), telemetry)
    {
    }
}

public sealed class MyTransportChannelFactory : ITransportChannelFactory
{
    public string UriScheme => "opc.my";
    public ITransportChannel Create(ITelemetryContext telemetry)
        => new MyTransportChannel(telemetry);
}
```

If your transport needs channel-level state (TLS validator, client cert,
custom credentials) plumbed in, override
`UaSCUaBinaryTransportChannel.OnSettingsSaved(TransportChannelSettings,
ChannelQuotas)` — that hook fires after the channel binds settings but
before it tries to connect. The WSS implementation uses this pattern;
see `WssTransportChannel.OnSettingsSaved` for a reference.

#### Server side

Implement [`ITransportListener`](../src/Opc.Ua.Core/Stack/Transport/ITransportListener.cs)
plus an `ITransportListenerFactory`. For each accepted connection,
construct your transport directly (not through the
`IUaSCByteTransportFactory`, which is client-side only), then hand it to
a `TcpServerChannel` via `Attach(channelId, transport)`. The WSS server
path in `HttpsTransportListener.AcceptWebSocketAsync` is the canonical
template.

#### Registering by URL scheme

Install your custom listener and channel factories into the host's
`ITransportBindingRegistry`. The simplest path uses the DI extension:

```csharp
services
    .AddOpcUa()
    .AddCustomTransport<MyCustomListenerFactory, MyCustomChannelFactory>();
```

Both factories are resolved from the `IServiceProvider` (so they may
have constructor-injected dependencies) and installed under the URI
scheme reported by `MyCustomListenerFactory.UriScheme`. Non-DI consumers
construct a `DefaultTransportBindingRegistry` and call
`RegisterListenerFactory` / `RegisterChannelFactory` directly, then hand
the registry to `ServerBase` (via `TransportBindings`) or to
`ReverseConnectManager.TransportBindings`.

### Worked example

[`InProcessTransport`](../src/Opc.Ua.Core/Stack/Tcp/InProcessTransport.cs)
is the public reference implementation that ships in `Opc.Ua.Core`. It
uses only public API: two paired transports communicate over a pair of
in-memory `System.Threading.Channels.Channel<byte[]>` (one per
direction). Use it directly for unit tests or co-located client/server
pairs that want to skip the network stack entirely, or as a
copy-paste starting point for a custom transport.

```csharp
using Opc.Ua.Bindings;

var buffers = new BufferManager("inproc", 8192, telemetry);
(InProcessTransport client, InProcessTransport server) =
    InProcessTransport.CreatePair(buffers, receiveBufferSize: 8192, telemetry);

await client.SendChunkAsync(payload, ct).ConfigureAwait(false);
ArraySegment<byte> received = await server.ReceiveChunkAsync(ct).ConfigureAwait(false);
```

Note that `InProcessTransport.ConnectAsync` throws
`NotSupportedException` — the pair is created up front via
`CreatePair`. A real network transport would implement `ConnectAsync`
to dial the wire.

## See also

* [`Profiles.md`](Profiles.md) — supported profiles, security policies,
  message encodings.
* [2.0 migration guide on `release/2.0`](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/docs/MigrationGuide.md) —
  note on the 2.0 removal of `IMessageSocket` and the new
  `IUaSCByteTransport` contract.
* OPC UA Part 6 §7.4 (HTTPS) / §7.5 (WebSockets) for the wire-format
  specification.
