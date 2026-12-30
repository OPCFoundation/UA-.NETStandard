<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Session-less Service invocation

OPC 10000-4 [§6.3](https://reference.opcfoundation.org/Core/Part4/v105/docs/6.3)
lets a Client invoke a subset of the Services without CreateSession and
ActivateSession. The request then carries either an Access Token in
`RequestHeader.authenticationToken`, or no token at all. This page shows how
to enable it on a server built with this stack, and how to
[call a server](#the-session-less-client) with the client library.

## Contents

- [Which Services](#which-services)
- [Enabling it](#enabling-it)
- [Caller identity](#caller-identity)
  - [User name and password over HTTPS](#user-name-and-password-over-https)
  - [Anonymous requests and the channel](#anonymous-requests-and-the-channel)
- [Locales](#locales)
- [Answers without the feature](#answers-without-the-feature)
- [Limiting concurrent requests](#limiting-concurrent-requests)
- [Calling the server](#calling-the-server)
- [The session-less client](#the-session-less-client)
- [The SessionlessInvoke envelope](#the-sessionlessinvoke-envelope)
  - [Keeping the UrisVersion across restarts](#keeping-the-urisversion-across-restarts)

## Which Services

Session-less invocation is limited to the Service Sets §6.3.1 names:

| Service Set | Services |
| --- | --- |
| View | Browse, BrowseNext, TranslateBrowsePathsToNodeIds (not RegisterNodes / UnregisterNodes) |
| Attribute | Read, Write, HistoryRead, HistoryUpdate |
| Method | Call |
| NodeManagement | AddNodes, AddReferences, DeleteNodes, DeleteReferences |
| Query | QueryFirst, QueryNext |

Every other Service, for example CreateSubscription or Publish, needs a
Session and is answered with `Bad_SessionIdInvalid` without one, or with
`Bad_ServiceUnsupported` in a [SessionlessInvoke envelope](#the-sessionlessinvoke-envelope).
`SessionManager.IsSessionlessService(RequestType)` returns the same decision.

A request without a Session has no Session state to keep continuation
points in: Browse returns none, and BrowseNext reports every continuation
point as invalid.

## Enabling it

With dependency injection:

```csharp
services.AddOpcUa()
    .AddServer(options => { /* … */ })
    .AddSessionlessInvocation()          // OPC 10000-4 §6.3
    .AddJwtIssuer(options => { /* … */ }); // validates the Access Tokens
```

`AddSessionlessInvocation` registers `SessionlessInvocationOptions`. The
hosted server applies them to the session manager it uses, including one
created by `AddSessionManager(...)`, unless that manager was configured
already.

Without dependency injection, set the options on the session manager:

```csharp
var sessionManager = (SessionManager)server.CurrentInstance.SessionManager;
sessionManager.SessionlessInvocation = new SessionlessInvocationOptions();
```

## Caller identity

| Request | Identity | Option |
| --- | --- | --- |
| `authenticationToken` is a String NodeId, or the request is an HTTPS POST with `Authorization: Bearer` | The Access Token, validated as an issued JWT token (OPC 10000-6 §7.6.5.2.3) by the server's identity registry, the authenticators ActivateSession uses | `AcceptAccessTokens` (default `true`) |
| no `authenticationToken`, HTTPS POST with `Authorization: Basic` | The [user name and password](#user-name-and-password-over-https), checked by the same authenticators | `AcceptBasicAuthentication` (default `false`) |
| no `authenticationToken`, validated [WSS OpenAPI bearer offer](WebApi.md) | The default user identity mapped at the TLS WebSocket upgrade (OPC 10000-6 Table 81) | `AcceptAccessTokens` (default `true`) |
| none of these | An anonymous user | `AllowAnonymous` (default `false`) |

A request token takes precedence over the identities of the transport. If
validation of a token or password fails, the request does not fall back to
another identity.
Disabling `AcceptAccessTokens` also refuses a bearer-authenticated WSS
default, even when anonymous calls are allowed. Neither a plain WebSocket
upgrade nor an arbitrary `UpstreamIdentity` supplies this default.
The server checks the mapped WebSocket identity's `IIdentityExpiration`
on each use, including through role wrappers. Once that identity expires,
requests relying on it fail with `BadIdentityTokenInvalid` even if the
WebSocket's bearer token is still valid.

- The roles of the identity are mapped as ActivateSession maps those of a
  Session: the roles granted by the `IRoleManager` identity-mapping rules,
  including the configured Access Token claims and the built-in
  AuthenticatedUser role, are added to the identity before the request runs.
  A request without a Session has no client application certificate, so it is
  not granted the TrustedApplication role and no application-based mapping.
- §6.3.1 requires encryption for the Access Token. It is only accepted over
  a SecureChannel with `SignAndEncrypt`, over HTTPS, or on a TLS WebSocket.
  On any other channel the request is rejected.
- A token no authenticator accepts is answered with the authenticator's
  error, or `Bad_IdentityTokenRejected`.
- A request without a token or default identity is answered with
  `Bad_IdentityTokenInvalid` unless `AllowAnonymous` is set.
- With `AllowAnonymous` the request has to meet what the endpoint demands of
  CreateSession and ActivateSession; see
  [Anonymous requests and the channel](#anonymous-requests-and-the-channel).
- Session tokens are UInt32 or ByteString NodeIds. A token of that kind that
  names no Session stays `Bad_SessionIdInvalid`, which is what a Client
  whose Session expired needs to see.
- A valid Access Token authenticates a session-less request, but does not
  create a UA Session. In the built-in DI software-update and xRegistry
  implementations, file-transfer upload handles require a Session and their
  allocation/open or handle operations return `Bad_SessionIdInvalid` to a
  session-less caller. Use a Session for those workflows; the general
  session-less `Call` allowance does not override a method's stateful
  ownership requirements. See [Software Update](SoftwareUpdate.md) and
  [xRegistry](XRegistry.md).

Override `SessionManager.ValidateSessionlessRequestAsync` for different
rules.

### User name and password over HTTPS

OPC 10000-6 [§7.4.2](https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/7.4.2)
lets a Client name the user in the `Authorization` header of a request without a
Session. The server accepts the Basic scheme on the binary and the JSON POST when
it is enabled:

```csharp
services.AddOpcUa()
    .AddServer(options => { /* … */ })
    .AddSessionlessInvocation(options => options.AcceptBasicAuthentication = true);
```

- The user needs what ActivateSession demands on the same endpoint: a user name
  token policy (otherwise `Bad_IdentityTokenRejected`) and, with a security mode
  or policy other than None or with `HttpsMutualTls`, the TLS client certificate
  (otherwise `Bad_SecurityChecksFailed`).
- While the option is off, a request with Basic credentials is answered with
  `Bad_IdentityTokenRejected`. It does not run as an anonymous user.
- Failed attempts count towards the lockout of ActivateSession
  (`MaxFailedAuthenticationAttempts`), for the same client and user. With mutual
  TLS the client is its TLS certificate in both cases, otherwise its address.
- Each sign-in is reported as an `AuditSecurityEventType` event with the user name
  and the `auditEntryId` of the request, also if it is refused, because there is no
  ActivateSession to report it. The `SourceName` is
  `Security/SessionlessAuthentication`. The event has the StatusCode of a refusal, but
  not the text of the error, which could contain the password.
- A user who has to change the password first runs without the roles of the user,
  as in a Session.
- The header has no effect on a request with an `authenticationToken` and on
  CreateSession. ActivateSession names the user of a Session.
- The password is checked for every request, and that is slow on purpose. Use an
  Access Token or a Session for frequent requests.
- The routes of the [REST binding](WebApi.md#authentication) use the authentication
  schemes of the web host instead, for example `AddWebApiBasicAuth`.

### Anonymous requests and the channel

§6.3.1 lets a Server skip the Access Token and assume an anonymous user "if
application authentication through the SecureChannel is sufficient". A request
that `AllowAnonymous` admits therefore runs only if its channel authenticates
the application the way the endpoint demands for CreateSession:

| Endpoint | The request needs | Otherwise |
| --- | --- | --- |
| opc.tcp or opc.wss with a security mode or policy other than None | the client certificate of the SecureChannel, which opc.tcp has validated while it opened the channel | `Bad_SecurityChecksFailed` |
| HTTPS (REST, binary or JSON) with a security mode or policy other than None, or with `HttpsMutualTls` set | the TLS client certificate, which the HTTPS listener has validated during the TLS handshake | `Bad_SecurityChecksFailed` |
| HTTPS without `HttpsMutualTls`, SecurityMode None | nothing | |
| any, with user token policies that include no Anonymous policy | an anonymous user token policy on the endpoint, as ActivateSession requires it | `Bad_IdentityTokenRejected` |
| unknown (no endpoint on the channel) | an endpoint | `Bad_SecurityModeInsufficient` |

The endpoints of an HTTPS listener without `HttpsMutualTls` offer no Anonymous
user token policy, so on them an anonymous Session-less request is rejected
as an anonymous Session is.

HTTPS clients are not required to present a certificate (OPC 10000-6 §7.4.1),
and HTTPS authenticates the application when a Session is created. With
`HttpsMutualTls` set, a Client that wants an anonymous Session-less call
presents its application certificate in the TLS handshake. A request that
carries an Access Token does not need the client certificate: the token
authenticates the caller, and HTTPS keeps it confidential.

## Locales

A Session has the locales of ActivateSession. A request without a Session names
them itself, most preferred first:

| Transport | Locales |
| --- | --- |
| [SessionlessInvoke envelope](#the-sessionlessinvoke-envelope), any transport | `localeIds` |
| HTTPS POST and the REST routes | The `Accept-Language` header, ordered by quality and then by position (OPC 10000-6 §7.4.2) |
| WebSocket with the OpenAPI sub-protocol | `LocaleIds` of the [message](WebApi.md#websocket-messages) (OPC 10000-6 G.3) |

The `localeIds` of an envelope take precedence if there are any. The list is
limited as that of a Session. For a request of a Session these are ignored.

## Answers without the feature

Without `AddSessionlessInvocation`, a request that carries no
`authenticationToken` is answered with `Bad_ServiceUnsupported`, as §6.3.1
prescribes for a Server that does not support session-less invocation.
Requests with a token that names no Session stay `Bad_SessionIdInvalid`.

## Limiting concurrent requests

A request of a Session is accounted for by its Session. A session-less request
has none, but it still occupies a worker and keeps its channel active. The
[resource isolation](ResourceIsolation.md) of the server limits channels,
queued requests and incomplete messages. Session-less requests share these
queue and execution stages with the requests of Sessions. `AddSessionlessInvocation`
adds a ceiling on the number of Session-less requests that run at the same
time. The ceiling does not reserve any capacity: it neither keeps a share of
the queue or the workers free for Sessions nor gives Session-less requests a
share of their own, so Session-less requests below the ceiling still compete
with the requests of Sessions for the shared stages:

| Option | Default | Limits |
| --- | --- | --- |
| `MaxConcurrentRequests` | 64 | Session-less requests that run at the same time, over all channels |
| `MaxConcurrentRequestsPerChannel` | 16 | The same on one channel |

```csharp
services.AddOpcUa()
    .AddServer(options => { /* … */ })
    .AddSessionlessInvocation(options =>
    {
        options.MaxConcurrentRequests = 128;
        options.MaxConcurrentRequestsPerChannel = 32;
    });
```

- Zero does not limit. A negative value is rejected.
- A request counts from the check of its identity until its Service has
  completed, failed or was cancelled. A request that is rejected while its
  identity is checked, for example because its Access Token is not accepted,
  returns its place at once.
- A request over a limit is answered with `Bad_ServerTooBusy`: "The Server does
  not have the resources to process the request at this time." The client can
  retry the same request later. Nothing was executed.
- The channel of an opc.tcp request is its SecureChannel. The HTTPS bindings
  have no SecureChannel per connection, so their requests are grouped by the
  network address of the peer. Callers behind one address, such as a proxy,
  share the limit.
- Requests that carry a Session token, and requests the feature does not
  accept (see [Which Services](#which-services)), are not counted.
- The limits are read for every request, so changing the options applies to the
  next request. Requests that run keep their place.

## Calling the server

Use the [session-less client](#the-session-less-client) if the server supports the
SessionlessInvoke envelope, as one built with this stack does. Without the
envelope, any client channel without a Session works over opc.tcp, for example a
`SessionClient` on a channel from `ClientChannelManager`:

```csharp
var client = new SessionClient(channel, telemetry);
ReadResponse response = await client.ReadAsync(
    new RequestHeader { AuthenticationToken = new NodeId(accessToken, 0) },
    0,
    TimestampsToReturn.Neither,
    [new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value }],
    ct);
```

An HTTPS POST with the binary or the JSON encoding can carry the token, the user
and the locales in its headers:

```http
POST /MyServer HTTP/1.1
Content-Type: application/opcua+uajson
Authorization: Bearer <access-token>
Accept-Language: de, en;q=0.5
```

Over the [REST binding](WebApi.md) the token is a String NodeId in the JSON
request header:

```json
{
  "RequestHeader": { "AuthenticationToken": "s=<access-token>" },
  "NodesToRead": [ { "NodeId": "i=2259", "AttributeId": 13 } ]
}
```

## The session-less client

`SessionlessClient` calls the Services of [Which Services](#which-services) in the
[SessionlessInvoke envelope](#the-sessionlessinvoke-envelope). It has the same
methods as a Session and works with everything that takes an `ISessionClient`.
That includes the methods of the generated proxies, but not their typed variables
(`ClientVariable<T>`) and the enumeration of their child objects: these need an
`ISession` and throw an `ArgumentException`. Use `ReadAsync`, `WriteAsync` and
`BrowseAsync` of the client instead.

```csharp
var factory = new SessionlessClientFactory(configuration, channelManager, telemetry);
using SessionlessClient client = await factory.CreateAsync(endpoint, ct: ct);
client.AccessToken = accessToken;

ushort ns = client.NamespaceUris.GetIndexOrAppend("http://example.org/machine/");
ReadResponse response = await client.ReadAsync(
    null,
    0,
    TimestampsToReturn.Neither,
    [new ReadValueId { NodeId = new NodeId("Temperature", ns), AttributeId = Attributes.Value }],
    ct);
```

`configuration` is the `ApplicationConfiguration` of the client, and
`channelManager` an `IClientChannelManager`, for example
`new ClientChannelManager(configuration)`. With dependency injection, `AddClient`
registers the factory:

```csharp
ISessionlessClientFactory factory = provider.GetRequiredService<ISessionlessClientFactory>();
```

The factory refuses a server whose certificate does not have the host name of the
endpoint, because the client could send it an access token. The `AcceptError` callback of
the `CertificateManager` cannot accept such a certificate. Pass `checkDomain: false` to
connect anyway.
The factory also needs a `CertificateManager`, in the configuration it gets and in that of
the `ClientChannelManager`. Without a Session nothing else checks that the certificate of
the server is trusted, so the factory refuses an encrypted endpoint with
`Bad_ConfigurationError` otherwise. Set the `CertificateManager` before anything connects to
the server: the factory also refuses a channel that a Session has opened without one, and a
client does not send a request over such a channel. If you create the client from a channel of
your own, or use your own `IClientChannelManager`, the channel has to check the trust and the
host name.

On .NET Framework, and with the .NET Standard build of the libraries, a WebSocket cannot ask
the `CertificateManager` about the TLS certificate of the server: the operating system alone
decides whether it is trusted. The factory refuses a WebSocket endpoint with
`Bad_NotSupported` there, unless it has the profile `Profiles.UaWssTransport`, the mode
SignAndEncrypt and a security policy. Use such an endpoint, or HTTPS or opc.tcp. The builds for
.NET 8 and later do not have this limit.

The client works over opc.tcp and opc.wss, and over HTTPS and WebSockets with the
binary or the JSON encoding. Its constructor takes any open `ITransportChannel`,
and refuses those of the [REST binding](WebApi.md), which have no envelope.

**Indexes.** The indexes in requests and responses are those of
`client.NamespaceUris` and `client.ServerUris`, not those of the server. Get the
index for a URI with `GetIndexOrAppend`. The client appends the URIs the server
uses, so an index keeps its meaning even if the server changes its tables. An index
beyond the end of the tables of the client is sent as an unknown one. What counts is the
start of the call: an index that the client appends meanwhile stays unknown in the
request.
Server index 0 is the server the client is connected to. Its entry in `client.ServerUris`
is empty, so that another server never gets index 0, whatever URI the client knows for its
server.

**Namespaces the server does not know.** The binary encoding sends one as an unknown
index, the JSON encoding as its URI, as OPC 10000-6
[§5.4.2.10](https://reference.opcfoundation.org/specs/OPC-10000-6/5.4.2.10) requires.
Only the operations on such nodes fail. In a value, for example that of a Write, the
server cannot keep such a NodeId: a server built with this stack stores the index 65535
from a binary message, and a String NodeId in namespace 0 with the whole text
(`nsu=<uri>;s=<name>`) from a JSON message.

**Structures of unknown types.** A structure whose type is not registered with the
client arrives undecoded. `TryGetValue` with `client.MessageContext` translates its
indexes once the type is registered. `TryGetAsBinary`, `TryGetAsXml` and `TryGetAsJson`
return the body as it was received, with the indexes of the server. Until its type is
registered, such a structure can only be sent while the client has the same namespaces
and servers with the same indexes as the server it is from. Otherwise the call fails
with `Bad_EncodingError`. A JSON structure without indexes in its fields can always be
sent.
The structure remembers the URIs of its indexes. So another client, whose tables differ,
can decode and send it as well if it knows the type and all namespaces and servers that
the first client knew from the server. Otherwise `TryGetValue` with the `MessageContext` of
that client returns `false`, and the call fails with `Bad_EncodingError`.
A field that can only have one type and those derived from it has no place for an
undecoded body. The client does not drop such a body: the call fails with
`Bad_DecodingError`. With the binary encoding, `MaxDecoderRecoveries` in the transport
quotas (0 by default) lets the structure with the field stay undecoded instead.
An undecoded body that the caller creates has the indexes of the client, like the rest
of the request. A JSON body can only be sent with the JSON encoding, as in a Session. It
can have URIs that the client does not know. The client can append them to its tables
while it encodes the request, but that defines no index in it.
Undecoded bodies are only equal if their indexes mean the same as well. So a body from
the server differs from one the caller created, and from the same body in a response from
before the server got another namespace. Decode bodies to compare their values.
A body that a Session retains in the mode `Explicit` (see
[Client Complex Types](ComplexTypes.md)) has the indexes of that Session. It can only be
sent as it is if the encoding matches and the client has exactly the namespaces and servers
that the Session had when it received the body. If the client has more of them, an index
without a meaning in the body would get one. A request with such a body lists the URIs, also
with `UseUrisVersion`. Otherwise the call fails with `Bad_EncodingError`: resolve the body
and use the indexes of the client in it. The same is true if the client has to find the
indexes in the request, see **A series of calls**.
A server built with this stack refuses a structure of a type that it does not know with
`Bad_DataTypeIdUnknown` if the request lists the URIs, because it cannot translate the
indexes in it. Write such a structure with `UseUrisVersion`: the client translates the
indexes then. That needs a type the client knows. With the JSON encoding such a structure
has URIs and no indexes, so the server accepts it either way.
The binary encoding needs an index for the namespace of the type as well. Add it with
`GetIndexOrAppend` before the call, which can fail with `Bad_EncodingError` otherwise.

**A series of calls.** By default every request and response lists the URIs, which
is right for a single call. If the client knows more than 1024 namespaces or
servers, the most a server built with this stack accepts in a list, a request lists
only those it uses. It has to know the types of all structures in the request then,
to find the indexes in them, and fails with `Bad_EncodingError` otherwise. For a
series, let the client refer to the tables of the server by their version:

```csharp
var options = new SessionlessInvokeOptions
{
    UseUrisVersion = true,
    LocaleIds = ["de", "en"]
};
using SessionlessClient client = await factory.CreateAsync(endpoint, options, ct: ct);
```

- The client reads the UrisVersion, the NamespaceArray and the ServerArray in one
  call before the first request, and again after the connection was lost. A request
  is never sent with a version that was read on an earlier connection. HTTPS has no
  lasting connection: there the client only notices that a server started again if a
  request failed meanwhile. If you implement `IManagedTransportChannel` yourself, raise
  `StateChanged` for every reconnect: the client has no other way to notice it. A server that
  [keeps its UrisVersion](#keeping-the-urisversion-across-restarts) never uses a
  version for other tables.
- When the server answers with `Bad_InvalidArgument`, the version may be outdated.
  The client reads the tables again and, if the version is another one, repeats a
  Read, a Browse or a TranslateBrowsePathsToNodeIds once.
- Every other request, for example a Write or a Call, fails with
  `Bad_InvalidArgument` then, because the status does not prove that the server has
  not run it. The client reads the tables again before the next request, so the
  caller can repeat the request if that is safe.
- If a table changed while the server ran a request, the response lists the URIs
  although the request had a version. The client uses these lists for the response
  and reads the tables again before the next request.
- A server without a UrisVersion gets the lists. So does one that cannot return the
  UrisVersion and both tables in one Read, because its `MaxNodesPerRead` is less than
  three (`Bad_TooManyOperations`) or the tables are too long for a response
  (`Bad_ResponseTooLarge`, `Bad_EncodingLimitsExceeded`). The client does not try to
  read them again then.
- A call that its caller cancels does not make the client read the tables again.
- A request with an undecoded body of an unknown type has the lists as well: the
  client cannot translate the indexes in it.
- The client translates the indexes without going through the tables for every call.
- Disposing the client while it reads the tables ends the calls that wait for them
  with `Bad_SecureChannelClosed`.

**Closing.** `Dispose` releases the channel and does not wait for the server. A channel
of the factory is closed in the background then, if no other client uses it. A channel
that you gave to the client and that connects again meanwhile stops that first, and the
reconnect fails with `Bad_SecureChannelClosed`. Call `await client.CloseAsync()` first to
wait until the channel is closed.

**Lost connections.** A client of the factory gets a new connection when the next
request needs one. As in a Session, a Read, a Browse or a TranslateBrowsePathsToNodeIds
is repeated if the connection is lost before the response arrives. Every other request
fails then, because the server can have run it, and is only sent over the new connection
if nothing of it was sent before.

**Access token.** `AccessToken` is sent with every request and can be replaced at
any time, for example before it expires. It is not stored in a `RequestHeader` that you
pass, so you can use the header again, also with another client. A token that you put
into the header is sent instead. The client never sends a token over a channel
that is not encrypted: the call then fails with `Bad_SecurityModeInsufficient`. The
transport profile of the endpoint decides that together with its URL: an `https` URL
does not encrypt the UA TCP transport, and a `ws` URL needs the profile
`Profiles.UaWssTransport` and the mode SignAndEncrypt. A custom transport with another URL
scheme counts as not encrypted.
Leave it `null` if the certificate of the client application is sufficient
(`AllowAnonymous`).

**Errors.** A call throws a `ServiceResultException` like that of a Session. A
Service that needs a Session, such as CreateSubscription, fails with
`Bad_ServiceUnsupported` and is not sent.

The channel is shared with the Sessions and other clients of the same channel
manager and endpoint. When the connection is lost, it repeats a Read or a Browse in
an envelope as it does without one, but not a Write or a Call.

`SessionLessServiceMessage` and `SessionLessMessage` are obsolete. The JSON they
create is not the envelope of the specification.

## The SessionlessInvoke envelope

A Client without a Session has not read the NamespaceArray, so it does not know
which indexes the Server uses. OPC 10000-4 §6.3.2 therefore defines an envelope
that carries the request of a Service together with the URIs its indexes refer to.
A server with session-less invocation enabled accepts it on opc.tcp and opc.wss,
and over HTTPS and WebSockets with the binary or the JSON encoding. The routes of
the [REST binding](WebApi.md) do not have an envelope.

| Field | Handling |
| --- | --- |
| `urisVersion` | 0: the lists below define the indexes. Otherwise the request uses the indexes of the server, the lists are ignored, and the value has to be the current `UrisVersion` Property of the Server Object; any other value is answered with `Bad_InvalidArgument`, because OPC 10000-6 assigns no value to the `Bad_VersionTimeInvalid` that §6.3.3 names. |
| `namespaceUris`, `serverUris` | The URIs of the indexes 1, 2, … in the request; index 0 is never listed. For a `urisVersion` of 0 at most 1024 each, otherwise `Bad_EncodingLimitsExceeded`. |
| `localeIds` | The locales for the response, limited as those of a Session. |
| `serviceId` | The numeric identifier of the DataType of the request, for example 629 for ReadRequest. |
| `body` | The request. Its RequestHeader carries the Access Token and is the only one in the message. |

```json
{
  "UaTypeId": "i=15901",
  "NamespaceUris": [ "http://example.org/machine/" ],
  "ServiceId": 629,
  "Body": {
    "RequestHeader": { "AuthenticationToken": "s=<access-token>" },
    "NodesToRead": [ { "NodeId": "ns=1;s=Temperature", "AttributeId": 13 } ]
  }
}
```

The response has the same form. For a `urisVersion` of 0 it lists all namespace
and server URIs of the server except those of index 0, and its indexes refer to
these lists, not to those of the request. For another `urisVersion` the lists are
empty, unless a table changed while the Service ran: the version was accepted
before that, so the response lists the URIs its indexes refer to. A ServiceFault is
sent without an envelope.

- An index that the envelope does not define, or whose URI the server does not
  know, never addresses another namespace: the operations that use it fail, for
  example with `Bad_NodeIdUnknown`, and the others run. In the value of a Write,
  such an index is stored as 65535.
- The server cannot translate the indexes in a structure of a DataType it does not
  know, because the body stays encoded. Unless the lists contain all URIs of the
  server in the same order, a request with such a structure is refused with
  `Bad_DataTypeIdUnknown`; a JSON body is accepted if it has no indexes, for
  example because it uses URIs. Use the indexes of the server and the
  `urisVersion` to write such values.
- Read the `urisVersion` and the tables again after the connection to the server
  was lost. Without a [store](#keeping-the-urisversion-across-restarts) the value of
  the tables read before could be in use for others.
- The envelope always needs an encrypted channel: `SignAndEncrypt`, HTTPS, or a
  TLS WebSocket. Other channels are answered with
  `Bad_SecurityModeInsufficient`, with `AllowAnonymous` as well.
- [Caller identity](#caller-identity), roles, permissions and the
  [limits](#limiting-concurrent-requests) are those of a session-less request
  without the envelope. The token of a Session is not accepted in an envelope
  (`Bad_SessionIdInvalid`).
- Services other than those in [Which Services](#which-services), and every
  envelope while session-less invocation is not enabled, are answered with
  `Bad_ServiceUnsupported`.
- A body that is not the request of the `serviceId` is answered with
  `Bad_InvalidArgument`.

The client library sends the envelope with the
[session-less client](#the-session-less-client).

### Keeping the UrisVersion across restarts

OPC 10000-5 §6.3.1 requires the UrisVersion to rise whenever a table changes. It
is the time of the change in seconds, so it also rises across a restart as long as
the clock does. It can fall back if the clock was set back, or if the server
changed the tables more than once per second for a while and then restarted. Give
the server a place to keep the value to rule that out:

```csharp
services.AddOpcUa()
    .AddServer(options => { /* … */ })
    .AddPersistentUrisVersion("/var/lib/my-server/urisversion");
```

- The server starts with a value greater than the last one it saved, and saves
  each value before a Client can read it.
- Values are saved in the background, so a slow store does not block requests.
  Until a new value is saved, Clients read the previous one, but the server no
  longer accepts it in an envelope: such a request is answered once the new value
  can be read. The start and the stop of the server and the registration of a
  NodeManager with a new namespace wait for the store.
- `FileUrisVersionStore` replaces the file as a whole. Each server needs a file of
  its own.
- Register an `IUrisVersionStore` to keep the value elsewhere, for example in a
  database. Without a host, add it before the server starts:
  `server.Services.AddSingleton<IUrisVersionStore>(store)`.
- A store that fails is logged as an error and does not stop the server. The value
  then follows the clock.
