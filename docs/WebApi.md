<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# OPC UA REST Binding (Part 6 §G.3 "OpenAPI Mapping")

The OPC UA REST binding exposes the OPC UA service set as ASP.NET
Core **Minimal-API endpoints**, implementing the **OpenAPI Mapping**
defined in [OPC UA Part 6 §G.3](https://reference.opcfoundation.org/specs/OPC-10000-6/g-3)
(v1.05.07).

The binding ships as part of
`OPCFoundation.NetStandard.Opc.Ua.Bindings.Https` (net10+ only;
mounted on the same Kestrel host as the binary and
`application/opcua+uajson` sub-profiles).

## Contents

- [Quick start](#quick-start)
- [Routes (full coverage)](#routes-full-coverage)
- [Service sets and the OpenAPI document](#service-sets-and-the-openapi-document)
- [Encoding negotiation](#encoding-negotiation)
- [Discovery](#discovery)
- [Wire format](#wire-format)
- [Authentication](#authentication)
  - [JWT claim projection (built-in)](#jwt-claim-projection-built-in)
- [Hosting modes](#hosting-modes)
- [Long-poll `/publish`](#long-poll-publish)
- [Client integration](#client-integration)
- [Client errors](#client-errors)
- [Compressed responses](#compressed-responses)

- **Server side**: ASP.NET Core Minimal-API endpoints (one `MapPost`
  per spec service) — **NativeAOT-compatible**; no MVC reflection, no
  `[UnconditionalSuppressMessage]` attributes.
- **Client side**: symmetric `IWebApiClient` in
  `OPCFoundation.NetStandard.Opc.Ua.Client` under
  `src/Opc.Ua.Client/WebApi/`.

## Quick start

```csharp
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua;
using Opc.Ua.Bindings;

services
    .AddOpcUa()
    .AddHttpsTransport()        // existing binary + opcua+uajson
    .AddWebApiTransport()      // adds REST routes alongside them
    .AddWebApiAnonymousAuth(); // or AddWebApiBearerAuth(...) etc.
```

The REST surface mounts inside the existing `HttpsTransportListener`
Kestrel pipeline, so a single port serves binary,
`application/opcua+uajson`, **and** REST traffic without configuring a
second listener.

A spec-shaped client request:

```bash
curl -X POST https://server:4843/read \
     -H 'Content-Type: application/json' \
     --data '{
       "RequestHeader": { "TimeoutHint": 10000 },
       "TimestampsToReturn": 2,
       "NodesToRead": [
         { "NodeId": "i=2258", "AttributeId": 13 }
       ]
     }'
```

returns the matching `ReadResponse` body. To send a Verbose JSON request body,
use `Content-Type: application/json; encoding=verbose`. To request a Verbose
JSON response, use `Accept: application/json; encoding=verbose`.

## Routes (full coverage)

The binding implements every service in the spec's
[`opc.ua.openapi.allservices.json`](https://github.com/OPCFoundation/UA-Nodeset/blob/latest/OpenApi/opc.ua.openapi.allservices.json)
document — 28 services across the Discovery, Session, View, Attribute,
Method, MonitoredItem, and Subscription service sets. NodeManagement
(Part 4 §5.8) and Query (§5.10) are **not in scope** — the spec
document deliberately omits them.

| Service set (Part 4) | Routes |
| --- | --- |
| Discovery (§5.5) | `/findservers`, `/getendpoints` |
| Session (§5.7) | `/createsession`, `/activatesession`, `/closesession`, `/cancel` |
| View (§5.9) | `/browse`, `/browsenext`, `/translate`, `/registernodes`, `/unregisternodes` |
| Attribute (§5.11) | `/read`, `/write`, `/historyread`, `/historyupdate` |
| Method (§5.12) | `/call` |
| MonitoredItem (§5.13) | `/createmonitoreditems`, `/modifymonitoreditems`, `/setmonitoringmode`, `/settriggering`, `/deletemonitoreditems` |
| Subscription (§5.14) | `/createsubscription`, `/modifysubscription`, `/setpublishingmode`, `/publish`, `/republish`, `/transfersubscriptions`, `/deletesubscriptions` |

All routes are `POST` with a JSON body holding the matching
`<Service>Request`; the response body is the matching
`<Service>Response`. The route table is the source of truth — see
`WebApiServiceRoutes` in `src/Opc.Ua.Core/Stack/WebApi/`.

## Service sets and the OpenAPI document

`WebApiTransportOptions.ServiceSet` selects the services the binding maps:

| `WebApiServiceSet` | Routes |
| --- | --- |
| `AllServices` (default) | all 28 |
| `Sessionless` | `/read`, `/write`, `/historyread`, `/historyupdate`, `/call`, `/browse`, `/browsenext`, `/translate` (the services a client can call without a session, OPC 10000-4 §6.3) |

`Sessionless` leaves discovery and session management to the binary and
`opcua+uajson` endpoints of the same listener.

The binding can describe the routes it maps as an OpenAPI 3.0 document. The
route is **off by default**; set `OpenApiDocumentPath` to serve the document
of the selected service set with `GET`. The route belongs to the REST
routes and requires the same authentication and authorization as they do
(only `/findservers` and `/getendpoints` are anonymous).

```csharp
services.AddOpcUa()
    .AddHttpsTransport()
    .AddWebApiTransport(opt =>
    {
        opt.ServiceSet = WebApiServiceSet.Sessionless;
        opt.OpenApiDocumentPath = "/openapi.json";  // default null: not served
        opt.OpenApiIncludeSchemas = true;           // default false
    });
```

The document is **generated from the code**, not copied from the
publication: `WebApiOpenApiGenerator` (package `Opc.Ua.Core.Schema`) builds
it from `WebApiServiceRoutes` and the structure definitions of the request
and response types, so it describes what the binding actually accepts and
sends. Without `OpenApiIncludeSchemas` each body is a JSON object and the
document is about 12 KB; with it the document has one component schema per
request, response and contained structure and enumeration (about 46 KB for
all services). An OpenAPI client generator needs these schemas to emit typed
models. A conformance test compares the generated document with the ones
the OPC Foundation publishes in
[`UA-Nodeset/OpenApi`](https://github.com/OPCFoundation/UA-Nodeset/tree/latest/OpenApi);
the one difference in the contract is the status field of a DataValue
(`Status` per Part 6 Table 42, `StatusCode` in the publication,
[UA-Nodeset#146](https://github.com/OPCFoundation/UA-Nodeset/issues/146)).

Hosts that compose their own pipeline call
`endpoints.MapWebApiEndpoints(options)`; the document route joins the
returned group, so `group.RequireAuthorization()` covers it as well. The
[OPC UA over OpenAPI](OpenApi.md) guide covers generating clients, the JSON
generated clients send, their known issues and how the document is kept
correct.

## Encoding negotiation

OPC UA Part 6 §5.4 defines two JSON flavours: **Compact** (default,
mandatory) and **Verbose**. The REST binding selects between them via
the `encoding` media-type parameter:

| Request `Content-Type` | Server response `Content-Type` |
| --- | --- |
| `application/json` | `application/json; encoding=compact` |
| `application/json; encoding=compact` | `application/json; encoding=compact` |
| `application/json; encoding=verbose` | `application/json; encoding=verbose` |
| `application/json; encoding=verbose` + `Accept: application/json; encoding=compact` | `application/json; encoding=compact` |

The `Accept` header takes precedence for the response encoding; the
`Content-Type` header governs how the inbound body is decoded. Unknown
`encoding` parameter values fall back to **Compact**.

## Discovery

When the binding is registered, the `HttpsServiceHost` emits a
discovery-only twin per `SecurityMode.None` HTTPS-binary endpoint with:

- `TransportProfileUri = http://opcfoundation.org/UA-Profile/Transport/https-uajson-openapi` (OPC Foundation [profile/2338](https://profiles.opcfoundation.org/profile/2338); surfaced via `Profiles.HttpsOpenApiTransport`)
- `SecurityMode = None` (TLS provides transport security)
- `SecurityPolicyUri = None`
- `ServerCertificate` and `UserIdentityTokens` copied from the
  companion HTTPS-binary description so clients can pick a compatible
  identity at activate time.

Clients discover the binding through `GetEndpoints` and resolve it by
the `TransportProfileUri` — the synthetic registry-key scheme
`opc.https+webapi` (`Utils.UriSchemeOpcHttpsWebApi`) maps the profile
to the `WebApiTransportChannelFactory` while the wire-level URL stays
`https://...`. The fluent shortcut
`ManagedSessionBuilder.UseWebApiEndpoint(url)` constructs the
endpoint description with all of these fields pre-populated.

> The companion WebSocket sub-profile
> `Profiles.WssOpenApiTransport` (OPC Foundation [profile/2339](https://profiles.opcfoundation.org/profile/2339))
> is implemented as a peer to the HTTPS surface:
> `WebApiWssTransportChannel` on the client side,
> `HttpsTransportListener.AcceptWebSocketOpenApiAsync` on the server
> side. Fluent shortcut:
> `ManagedSessionBuilder.UseWssOpenApiEndpoint(url, encoding)`. The bearer
> token can be encoded in an offered sub-protocol name
> (`opcua+openapi+<accesstoken>`) because browser WebSocket APIs forbid
> custom HTTP request headers.

> **Security considerations for the bearer-prefix sub-protocol:**
> the WebSocket spec requires the server to echo the selected
> sub-protocol back to the client in the 101 handshake. The bearer
> token can therefore appear in:
> 1. The 101 response when the client offers only the token-bearing
>    protocol. The client and listener require TLS for bearer offers.
> 2. The server's Kestrel access log (`Sec-WebSocket-Protocol` header).
> 3. Any HTTP proxy / WAF / load-balancer log on the path.

> Operators **must** redact the `Sec-WebSocket-Protocol` header from
> logs and **should** use short-lived tokens (≤ 60 s TTL) so a
> captured token expires before it can be replayed. Enable
> `AddWebApiBearerAuth(...)` or name an exact-token authentication
> scheme in the listener's default policy. The listener rejects token
> offers it cannot validate.

[Part 6 §7.5.2](https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/7.5.2)
defines the bearer-prefix offer as a companion to `opcua+openapi`. When
both are offered and OpenAPI is selected, the listener validates the
companion token regardless of offer order, but returns only
`opcua+openapi` in `Sec-WebSocket-Protocol`. An empty companion token is
challenged without authenticating it or falling back to the plain offer.

The built-in client requires the server to select an offered protocol.
An upgrade with no selection or an unoffered selection fails with a
token-free `BadNotConnected` negotiation error. With a token,
the client requires the token-bearing protocol by default, so an older
listener cannot select plain OpenAPI and silently skip bearer authentication.
Opt in to dual offers only for a listener known to validate companion tokens:

```csharp
builder.UseWssOpenApiEndpoint(url)
    .WithWebApiAuthentication(options =>
    {
        options.BearerToken = accessToken;
        options.OfferWssBearerAsCompanion = true;
    });
```

Bearer-prefix upgrades use the listener's configured authentication
pipeline and policy evaluator. The default policy uses the Bearer scheme
when it does not name any schemes. When it names schemes, only tickets
that prove authentication of the same token are available to the policy
evaluator and authorization handlers. After an accepted upgrade, unnamed
authentication queries return the authorized principal. Explicit scheme
queries, including direct `IAuthenticationHandlerProvider` lookups, return
only that scheme's verified ticket, including forwarding targets on the
accepted path. A successful named policy scheme does not make a rejected
Bearer scheme succeed. Direct handler calls during validation follow the
same isolation rules as `AuthenticateAsync`. Policy evaluators may enrich
the verified identities they receive without changing stored scheme tickets.
Each query gets independent ticket parameters.
Use immutable scalar values, `List<string>`, `HashSet<string>`,
`Dictionary<string, string>`, `string[]`, `byte[]` or `StringValues`
for parameters and authorization items. The listener copies mutable
values when recording contributions and again for each policy pass.
It rejects other value types rather than sharing mutable authorization state.
The listener resolves the policy for the resulting principal and refuses
the upgrade if scheme selection cannot stabilize. A different credential
cannot satisfy the policy. Built-in JWT handlers verify the exact token
even when Bearer forwards to another built-in JWT scheme or
`JwtBearerOptions.SaveToken` is disabled. Both implicit Bearer and
explicitly named schemes use the configured policy evaluator and
challenge or forbid handlers (401 or 403 by default). An implicit policy
without a Bearer scheme still invokes the host's configured challenge.

**Custom bearer handlers** must implement `IWssBearerTokenHandler` and
report the validated token as `access_token` in the ticket. Register the
handler on the authentication scheme as usual. `TryGetValidatedTokenExpiry`
must confirm validation of this exact token during this attempt and return
its actual expiration time. The listener enforces that deadline even if
the ticket and principal omit it. A saved access token in a cookie ticket
is not evidence of validation. Built-in JWT handlers need no changes.

Each authentication path, including nested calls, can inspect its own
copy of the principal that authenticated the upgrade request. The
listener's injected `IHttpContextAccessor` exposes
the isolated request during callbacks; only the sub-protocol token's
identity is used for authorization. Each attempt has its own DI scope,
separate from authorization. Pass verified contributions through claims
or `HttpContext.Items`, not shared scoped state. Disposable services keyed
by their type in `HttpContext.Items` are available to the identity mapper
after authorization, not during policy evaluation. Their scopes live until
the upgrade request completes. Each authentication scheme, including a nested
query, starts with fresh request features including the original `RawTarget`.
Overlapping nested queries use independent request contexts, including
for their callbacks. Concurrent aliases forwarding to the same scheme share
one validation but get independent ticket copies. Changes to the path, query, headers, connection
addresses or TLS client certificate do not affect the caller,
another scheme or the authorization policy. The TLS handshake view does
not expose the underlying connection or stream. Read the negotiated
algorithms from `ITlsHandshakeFeature.NegotiatedCipherSuite`, not the
obsolete algorithm and strength properties.

Capture metadata before calling any authentication service, including
challenge, forbid, sign-in and sign-out. These operations can invoke handlers
without assigning `HttpContext.User`. The listener only imports items
explicitly captured with `CaptureWssPreAuthenticationItem` before the first
call. It does not infer trust from an item's type or when it was added.
Only a verified forwarding result contributes nested items. On success,
the listener publishes that baseline and the verified item updates
and removals from the final policy's schemes. Policy retries reuse
the contributions of retained schemes without sharing mutable values
with other authentication attempts. Mutable baseline values and
header-only items are not published. Only authenticated identities contribute
`exp` claims. The validated JWT's own expiry applies even if the policy
principal omits `exp`. Only the final policy's
accepted schemes and their forwarding targets can impose a shorter
ticket lifetime. An unused bootstrap ticket or a scheme dropped on retry
cannot shorten the socket's lifetime.

Trusted middleware can explicitly opt an immutable item into this
baseline before authentication, even from a startup filter that runs
before the listener's middleware:

```csharp
context.Items["tenant"] = tenantName;
context.CaptureWssPreAuthenticationItem("tenant");
```

For companion upgrades, the listener discards response headers, cookies
and `OnStarting` callbacks from preliminary header authentication when
middleware continues to the listener. Registered `IAuthenticationRequestHandler`
schemes can still terminate the request and send their own response.
Host startup filters can rewrite paths, process forwarded headers, set
correlation headers and install cookie policy. The listener isolates
preliminary authentication output when a filter resolves a concrete handler
from the request services. Prefer `AuthenticateAsync` over direct handler calls.
Cleanup callbacks run in either case.
If middleware stops the request before companion validation, its challenge
or forbid is sent to the client, including the status, headers and body.
Calling `next` instead discards preliminary authentication output before
the next middleware runs. During companion
validation, nested authentication queries are allowed but challenge,
forbid, sign-in and sign-out calls are rejected. The final policy denial
uses the real response.

Accepted callback response headers reach the handshake only after
admission, credential expiry and OPC UA identity checks pass. The listener
rechecks expiry after `OnStarting` and before committing the handshake.
The listener checks again when the host commits the response, after outer
middleware callbacks. If the credential has expired, it returns 401 without
the upgrade headers or authentication cookies. It preserves list-valued
headers such as `Vary` from middleware and accepted
schemes. It replays surviving `Response.Cookies` operations through the
original response's cookie policy with the real request as the ambient
context, in the order left by `Set-Cookie` edits and `OnStarting` callbacks.
It does not publish protocol-controlled headers, response bodies or status
changes from scratch requests. On rejection or when the socket closes,
the listener restores the original principal, authorization header, items
and authentication features for outer middleware.

`OnStarting` and `OnCompleted` callbacks each run in reverse registration
order across forwarding hops. Each scheme's callbacks see the originating
request and service scope. During replay, authentication queries return
only the final verified tickets. A challenge writes to the real response,
but any authentication it triggers runs against a discarded response.
Scoped services stay alive through completion of the accepted request
or the denial response.
If isolation cannot be re-established, completion fails without running
callbacks against the wrong request, and the validation scope is disposed.

For HTTPS and upgrades that select another protocol, an existing framework
accessor exposes the current request from startup filters through response
completion, even if the request includes a bearer offer. The listener
isolates OpenAPI bearer upgrades and refuses
validation if a framework accessor still exposes a live request.
Hosts with a custom accessor can register
`IWssRequestContextIsolation`; without safe isolation, the listener logs
the configuration error and refuses the upgrade.

On success, the default identity provider maps the validated token to
an OPC UA `IUserIdentity` for the WebSocket. A configured custom
mapper takes precedence; if it supplies no identity or returns an
anonymous identity, the listener refuses the bearer-prefix upgrade.
With [session-less invocation](SessionlessInvocation.md) enabled and
`AcceptAccessTokens` set, the server uses that identity for eligible
requests without their own authentication token. The default mapper exposes
the authenticated issuer, roles and groups through `IIdentityClaims` for
the server's `Role` and `GroupId` mapping rules. The mapper ignores
unauthenticated identities and checks that subject, name, scope, role and
group claims have a consistent authority, even without `iss`. A locally
added claim does not inherit the JWT issuer. Without `iss`, the mapper
uses the common asserting authority for role mapping and `ClientUserId`.
It rejects identities with no identifiable authority, only a local issuer,
or no nonblank subject or name. Configure `SubjectClaim` if the provider
uses a different claim for its stable user identifier.
`IIdentityClaims.Claims` includes only raw values asserted by the verified
authority, not local or third-party additions to the principal.
The subject, scopes and
roles remain available through the JWT projection helpers on
`OperationContext.UserIdentity` after role mapping. Only validated WSS
bearer offers use `ClaimTypes.NameIdentifier` as the fallback for a
mapped `sub` claim. HTTPS and plain OpenAPI upgrades keep their existing
identity behavior.

The persistent WSS client multiplexes requests with connection-local wire
handles while preserving caller-visible handles. See [Transports](Transports.md)
for cancellation, late-response routing and connection-lifetime behavior.

## Wire format

The body is the bare `<Service>Request` / `<Service>Response` object —
**no `{UaTypeId, UaBody}` envelope** at the HTTPS layer. Body
serialization uses the stack's existing `JsonEncoder` /
`JsonDecoder` driven by `WebApiBodyCodec`. The encoder shape matches
the spec's component schemas property-for-property; see
`WebApiEncoderConformanceTests` in
`tests/Opc.Ua.Core.Tests/Stack/WebApi/`.

The `Accept-Language` header names the locales of a request without a
Session, see [Session-less invocation](SessionlessInvocation.md#locales).

### WebSocket messages

A WebSocket has no route that names the Service, so each message names it
itself. The server accepts two forms on the `opcua+openapi` sub-protocol and
answers in the form of the request, also with a ServiceFault:

| Form | Request |
|---|---|
| Envelope of OPC 10000-6 G.3 | `{ "ServiceId": "i=629", "LocaleIds": [ "de", "en" ], "Body": { … } }` |
| JSON message of OPC 10000-6 §5.4.9 | `{ "UaTypeId": "i=629", … }` |

- `ServiceId` is the NodeId of the DataType of the body: of the request, and in
  the answer of the response.
- `LocaleIds` is optional and applies to this request, if it has no Session.
- A message without a `Body` or with another `ServiceId` than that of a request
  is answered with `Bad_DecodingError`.
- The server neither accepts nor sends messages compressed with gzip, which G.3
  leaves optional.
- The SessionlessInvoke envelope of OPC 10000-4 §6.3.2 is a message of the second
  form.

The client sends the second form and understands both in responses. Select the
envelope for a server that accepts only that, or to name the locales of requests
without a Session:

```csharp
await using ManagedSession session = await new ManagedSessionBuilder(configuration, telemetry)
    .UseWssOpenApiEndpoint("opc.wss://my-server:443/MyServer")
    .WithWebApiAuthentication(options =>
    {
        options.WssMessageFormat = WebApiWssMessageFormat.OpenApiEnvelope;
        options.WssLocaleIds = ["de-DE", "en-US"];
    })
    .ConnectAsync(ct);
```

`WssLocaleIds` are not sent in the second form, which has no field for them.

## Authentication

Four auth modes are pluggable via DI:

```csharp
services.AddOpcUa()
    .AddHttpsTransport()
    .AddWebApiTransport()
    .AddWebApiAnonymousAuth()                                      // baseline
    .AddWebApiBearerAuth(opt => { opt.Authority = "..."; })        // JWT
    .AddWebApiBasicAuth(async (user, password) => { /* ... */ })   // RFC 7617
    .AddWebApiMutualTlsAuth(opt => { opt.AllowedCertificateTypes = ... });
```

- **Anonymous** — no `Authorization` header; identity =
  `AnonymousIdentityToken`.
- **Bearer JWT** — standard
  `Microsoft.AspNetCore.Authentication.JwtBearer` middleware; the JWT
  flows into the OPC UA dispatcher through
  `ISessionlessIdentityProvider`.
- **HTTP Basic** — in-package
  `BasicAuthenticationHandler`. Rejects requests over plain HTTP by
  default (`Options.RequireHttps = true`).
- **Mutual TLS** —
  `Microsoft.AspNetCore.Authentication.Certificate` against the
  client cert presented to Kestrel. Kestrel itself must be configured
  to request client certificates (the existing
  `HttpsSettings.HttpsMutualTls` flag is the supported path).

For sessionless services (Read/Write/Browse/…) the resolved
`IUserIdentity` is attached to the
`WebApiInvocationContext.Identity` and flows into the
dispatcher's role-based-access pipeline through
`ISessionlessIdentityProvider`. For session-based services the
client is responsible for calling `CreateSession` + `ActivateSession`
with credentials in the request body — the binding does not
double-authenticate.

The `WebApiHttpsStartupContributor` automatically inserts
`app.UseAuthentication()` between `UseRouting()` and `UseEndpoints()`
whenever at least one auth scheme is registered (detected via
`IOptions<AuthenticationOptions>.Schemes`), so the
`HttpContext.User` is populated before the dispatcher invokes the
sessionless identity provider. Bindings registered without any
`AddWebApi*Auth()` call skip the authentication middleware entirely
to preserve the historical anonymous request flow.

Outside validated WSS bearer upgrades, the default `ISessionlessIdentityProvider`
returns no identity. Register a provider to map authenticated HTTPS principals.

These schemes apply to the REST routes. The binary and the JSON POST take the
`Authorization` header to the identity authenticators of the server, see
[Session-less invocation](SessionlessInvocation.md#user-name-and-password-over-https).

### JWT claim projection (built-in)

For services configured with `Microsoft.AspNetCore.Authentication.JwtBearer`,
the binding ships a built-in identity provider that projects the
authenticated JWT principal onto an OPC UA `IUserIdentity`:

```csharp
services.AddOpcUa()
    .AddHttpsTransport()
    .AddWebApiTransport()
    .AddWebApiBearerAuth(opt => { opt.Authority = "..."; })
    .UseJwtClaimIdentityProvider(opt =>
    {
        opt.SubjectClaim = "sub";    // default
        opt.ScopeClaim = "scope";    // default — space-separated
        opt.RolesClaim = "roles";    // default — also picks up ClaimTypes.Role
        opt.ReturnAnonymousForUnauthenticated = false; // default
        opt.TransformIdentity = (ctx, principal, identity) => identity; // optional hook
    });
```

The provider builds an `IUserIdentity` carrying the raw bearer token as
an `IssuedIdentityToken` (`Profiles.JwtUserToken`) so server-side
authenticators can re-validate the JWT downstream, and exposes a
projection of the subject / scopes / roles via the static helpers
`JwtClaimSessionlessIdentityProvider.GetSubject(IUserIdentity)`,
`GetScopes(IUserIdentity)`, and `GetRoles(IUserIdentity)` for
role-based-access lookups. Scopes accept either the single
space-separated OAuth 2.0 form or repeated `scope` claims. The provider
recognizes both `roles` and `ClaimTypes.Role`. HTTPS also accepts comma-,
semicolon- or space-separated role values. For WSS bearer upgrades each
claim is one exact role name: `Junior Engineer` does not grant `Engineer`.

## Hosting modes

```csharp
services.AddWebApiTransport(opt =>
{
    opt.HostingMode = WebApiHostingMode.SharedWithHttpsListener; // default
    opt.DefaultEncoding = WebApiEncoding.Compact;                // spec default
});
```

- **`SharedWithHttpsListener`** (default) — Minimal-API endpoints
  mount into the existing `HttpsTransportListener` Kestrel pipeline
  via the internal `IHttpsListenerStartupContributor` hook. Single
  port for binary / `opcua+uajson` / REST.

## Long-poll `/publish`

`PublishRequest`/`PublishResponse` flow through the same dispatcher
the binary path uses. The server side awaits the next notification
(or the request's `RequestHeader.TimeoutHint`) without blocking a
thread. Kestrel timeouts must exceed the largest expected
`TimeoutHint`:

```csharp
webHostBuilder.UseKestrel(o =>
{
    o.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(5);
    o.Limits.RequestBodyTimeout = TimeSpan.FromMinutes(5);
});
```

On the client, set `WebApiClientOptions.RequestTimeout =
Timeout.InfiniteTimeSpan` for the publish endpoint so the server-side
`TimeoutHint` governs cancellation.

## Client integration

Web API sessions can select [lazy complex type delivery](ComplexTypes.md#lazy-complex-types-in-the-client).
The choice applies to the decoded service body, not to the HTTP media type or route.

The OPC Foundation publishes reference WebApi clients for several
ecosystems:

- TypeScript: <https://github.com/OPCFoundation/opcua-webapi-typescript>
- Python: <https://github.com/OPCFoundation/opcua-webapi-python>
- .NET: <https://github.com/OPCFoundation/opcua-webapi-dotnet>

On the .NET stack this binding's REST surface is wired into
`ManagedSession` via the fluent
`ManagedSessionBuilder.UseWebApiEndpoint(url, encoding)` shortcut, so
applications open and operate a WebApi session through the same
`ISession` / subscription / monitored-item API that the binary
transport uses:

```csharp
using Opc.Ua.Client;

await using ManagedSession session = await new ManagedSessionBuilder(telemetry)
    .UseWebApiEndpoint("https://server:4843/")
    .WithSessionName("Aot-Sample-Client")
    .WithUserIdentity(new UserIdentity())
    .StartAsync(ct)
    .ConfigureAwait(false);

ReadResponse response = await session.ReadAsync(new ReadRequest
{
    RequestHeader = new RequestHeader { TimeoutHint = 10000 },
    NodesToRead = new ArrayOf<ReadValueId>(/* … */)
}, ct).ConfigureAwait(false);
```

The companion `UseWssOpenApiEndpoint(url)` shortcut binds the same
session model to the WebSocket `opcua+openapi` sub-protocol.

## Client errors

Errors of a processed request come back in the OPC UA response
(`ResponseHeader.ServiceResult`, HTTP 200). An HTTP error status alone
does not tell whether the service ran. The WebApi server of this stack
sends 400 (undecodable body), 401 and 403 (authentication and
authorization), 404 and 405 (no matching route), 413 (request body over
the limit) and 429 (rate limiting) before it invokes the service. For
any other status the outcome is unknown: the server answers 500 when it
cannot encode the response of a service that already ran, and a proxy
or gateway can answer 502, 503 or 504 after the server executed the
request. A status from a proxy or another server implementation tells
only what that component reports. Retry a service that changes state,
such as Write or Call, only when repeating it is harmless.
`WebApiClient` (and therefore `ManagedSession` over
`UseWebApiEndpoint`) reports the HTTP error as a
`ServiceResultException`:

| HTTP | StatusCode |
| --- | --- |
| 400 | `Bad_DecodingError` (the server could not decode the body) |
| 401 | `Bad_IdentityTokenInvalid` when the client sent no credentials, `Bad_UserAccessDenied` when it did |
| 403 | `Bad_UserAccessDenied` |
| 404, 405, 501 | `Bad_ServiceUnsupported` (the route is not mapped) |
| 408, 504 | `Bad_Timeout` |
| 413 | `Bad_RequestTooLarge` |
| 415 | `Bad_DataEncodingUnsupported` |
| 429, 503 | `Bad_ServerTooBusy`, with a `Retry-After` header as `RetryAfterMs=<n>` in `AdditionalInfo` |
| 500 | `Bad_InternalError` |
| any other | `Bad_CommunicationError` |

The message names the HTTP status, the reason phrase and the route, and
the inner exception is an `HttpRequestException` (on .NET 5 and later
with its `StatusCode` set). An elapsed `RequestTimeout` or
`HttpClient.Timeout` is `Bad_RequestTimeout`. A request that fails below
HTTP (no connection, failed TLS handshake) gets the StatusCode the HTTPS
transport channel reports for the same failure, for example
`Bad_NotConnected` for a refused connection. Cancelling the caller's
token still throws `OperationCanceledException`.

## Compressed responses

OPC 10000-6 §7.4.5 lets JSON messages be compressed with gzip (IETF RFC
1952), announced by `Content-Encoding: gzip`. On the client,
`WebApiClientOptions.AcceptCompressedResponses = true` sends
`Accept-Encoding: gzip` (on a shared `HttpClient` per request, without
changing its default headers):

```csharp
using WebApiClient client = WebApiClient.Create(
    new Uri("https://server:4843/"),
    new WebApiClientOptions { AcceptCompressedResponses = true });
```

A gzip response is inflated whether it was asked for or not. The
`MaxMessageSize` limit applies to the inflated body, a corrupt gzip body
is `Bad_DecodingError`, and a content coding other than gzip or identity
is rejected with `Bad_DecodingError`. The HTTPS binary channel reads its
responses through the same code.
