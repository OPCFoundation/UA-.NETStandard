<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# KeyCredentialService Developer Guide

OPC 10000-12 §8 defines the **KeyCredentialService**. A Global Discovery
Server (GDS) uses it to issue and manage credentials, such as usernames and
passwords, API keys, or tokens, for applications that authenticate to
services outside OPC UA. Examples include Message Queuing Telemetry
Transport (MQTT) brokers and REST APIs.

> **Scope note:** This service issues credentials for resources outside
> **OPC UA**, such as MQTT brokers and REST APIs. See `ResourceUri`
> and `ProfileUris` on `KeyCredentialServiceType`. The optional bridge
> authenticator described below is **EXPERIMENTAL** under the vendor URI
> `urn:opcfoundation:netstandard:profile:authentication:keycredential`;
> it is **not** an OPC UA Part 6 §6.5.3 conformance claim. For
> standards-conformant OPC UA session authentication, use
> [AuthorizationService](AuthorizationService.md) with JSON Web Tokens
> (JWT) and the [Identity Providers](IdentityProviders.md) infrastructure.

## Contents

- [Architecture](#architecture)
- [Client API](#client-api)
  - [KeyCredentialServiceClient](#keycredentialserviceclient)
  - [Discovering the Service NodeId](#discovering-the-service-nodeid)
- [Server-Side: Implementing a Provider](#server-side-implementing-a-provider)
  - [IKeyCredentialRequestStore](#ikeycredentialrequeststore)
  - [Built-in Implementation](#built-in-implementation)
  - [Writing a Custom Implementation](#writing-a-custom-implementation)
  - [Wiring into the GDS Server](#wiring-into-the-gds-server)
- [Decision matrix: Push vs Pull vs Bridge](#decision-matrix-push-vs-pull-vs-bridge)
  - [Hybrid (Push + Pull)](#hybrid-push--pull)
- [Resource Server Push Binding](#resource-server-push-binding)
- [Experimental KeyCredential Issued-Token Bridge](#experimental-keycredential-issued-token-bridge)
- [Audit Events](#audit-events)
- [End-to-End Example](#end-to-end-example)

## Architecture

```mermaid
flowchart LR
    client["OPC UA Client<br/>(or application)"]
    subgraph gds["GDS Server"]
        manager["ApplicationsNodeManager"]
        requests["IKeyCredentialRequestStore"]
        secrets["ISecretStore"]
        manager --> requests --> secrets
    end
    client -->|StartRequest| manager
    manager -->|request ID| client
    client -->|FinishRequest| manager
    manager -->|credential when ready| client
    client -->|Revoke| manager
```

## Client API

### KeyCredentialServiceClient

A thin client proxy for the three KeyCredentialService methods. Requires
an active `ISession` and the `NodeId` of the KeyCredentialService
instance in the server's address space.

```csharp
using Opc.Ua.Gds.Client;

// After connecting a session to the GDS server:
var kcClient = new KeyCredentialServiceClient(session, serviceNodeId);

// 1. Request a new credential
NodeId requestId = await kcClient.StartRequestAsync(
    applicationUri: "urn:my-app",
    publicKey: myPublicKey,
    securityPolicyUri: null,         // server chooses
    requestedRoles: default);        // server chooses

// 2. Finish (collect) the credential
var (credentialId, credentialSecret, thumbprint, policyUri, grantedRoles)
    = await kcClient.FinishRequestAsync(requestId, cancelRequest: false);

// Use credentialId + credentialSecret to authenticate to the
// target service (MQTT broker, REST API, etc.)

// 3. Revoke when no longer needed
await kcClient.RevokeAsync(credentialId);
```

### Discovering the Service NodeId

The KeyCredentialService instance is typically found under the
server's `Directory` or `ServerConfiguration` node. Browse for
objects of type `KeyCredentialServiceType` (namespace 0):

```csharp
// Browse the server for KeyCredentialServiceType instances
var browser = new Browser(session);
// ... browse with browser.BrowseAsync(...), or use the well-known NodeId
// if your GDS exposes one.
```

## Server-Side: Implementing a Provider

### IKeyCredentialRequestStore

The server-side abstraction for the credential lifecycle. All members are
asynchronous:

```csharp
public interface IKeyCredentialRequestStore
{
    // Begin a new credential request. Returns a request ID.
    ValueTask<NodeId> StartRequestAsync(
        string applicationUri,
        ByteString publicKey,
        string? securityPolicyUri,
        ArrayOf<NodeId> requestedRoles,
        CancellationToken cancellationToken = default);

    // Complete or cancel a request. Returns the state and any issued credential data.
    ValueTask<FinishKeyCredentialRequestResult> FinishRequestAsync(
        NodeId requestId,
        bool cancelRequest,
        CancellationToken cancellationToken = default);

    // Revoke a previously issued credential.
    ValueTask RevokeAsync(string credentialId, CancellationToken cancellationToken = default);
}
```

The GDS `ApplicationsNodeManager` binds every request to the caller's
SecureChannel client certificate and to the registered application. It
therefore requires a store that implements
`IApplicationOwnedKeyCredentialRequestStore` (which extends
`IClientCertificateBoundKeyCredentialRequestStore`); with any other store the
methods fail with `BadSecurityChecksFailed`.

### Built-in Implementation

`InMemoryKeyCredentialRequestStore` provides a ready-to-use
in-process implementation. It auto-approves requests and generates
random 32-byte secrets.

**With ISecretStore integration** — credential secrets are persisted
through any `ISecretStore` backend (Key Vault, DPAPI, etc.):

```csharp
// Use the default in-memory secret store
var store = new InMemoryKeyCredentialRequestStore();

// Or plug in a production secret store
ISecretStore vault = new MyKeyVaultSecretStore("KeyCredential");
var store = new InMemoryKeyCredentialRequestStore(vault);
```

### Writing a Custom Implementation

For production systems with approval workflows, implement
`IApplicationOwnedKeyCredentialRequestStore`. The sketch below shows the
pattern for the base members; the bound and owned members
(`StartOwnedBoundRequestAsync`, `FinishOwnedBoundRequestAsync`,
`RevokeOwnedAsync`, …) additionally persist and compare the client
certificate fingerprint and the application id:

```csharp
public class DatabaseKeyCredentialStore : IApplicationOwnedKeyCredentialRequestStore
{
    private readonly IMyCredentialDatabase _db;

    public async ValueTask<NodeId> StartRequestAsync(
        string applicationUri,
        ByteString publicKey,
        string? securityPolicyUri,
        ArrayOf<NodeId> requestedRoles,
        CancellationToken cancellationToken = default)
    {
        // 1. Insert a pending request into the database
        // 2. Return the generated request ID
        // 3. Optionally notify an admin for approval
        uint id = await _db.InsertPendingRequestAsync(applicationUri, publicKey, cancellationToken);
        return new NodeId(id);
    }

    public async ValueTask<FinishKeyCredentialRequestResult> FinishRequestAsync(
        NodeId requestId,
        bool cancelRequest,
        CancellationToken cancellationToken = default)
    {
        var record = await _db.GetRequestAsync(requestId, cancellationToken);
        if (record.State == "Pending")
        {
            // Still awaiting approval
            return new FinishKeyCredentialRequestResult { State = KeyCredentialRequestState.New };
        }
        // Return the approved credential
        return new FinishKeyCredentialRequestResult
        {
            State = KeyCredentialRequestState.Completed,
            CredentialId = record.CredentialId,
            CredentialSecret = record.Secret,
            // ...
        };
    }

    public async ValueTask RevokeAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        await _db.RevokeCredentialAsync(credentialId, cancellationToken);
        // Optionally notify the target service to invalidate
    }

    // ... bound and application-owned members
}
```

### Wiring into the GDS Server

Set the `KeyCredentialRequestStore` property on the
`ApplicationsNodeManager` (done via `GlobalDiscoverySampleServer`
or a custom server):

```csharp
// In your IAsyncNodeManagerFactory or server setup:
var appNodeManager = new ApplicationsNodeManager(server, configuration, ...);
appNodeManager.KeyCredentialRequestStore =
    new InMemoryKeyCredentialRequestStore(mySecretStore);
```

## Decision matrix: Push vs Pull vs Bridge

| Model | Primary actor | Use when | Standard / conformance posture |
|---|---|---|---|
| Pull (`KeyCredentialServiceType`) | Client/application asks a GDS to issue a credential. | The GDS owns approval and issuance; the caller later retrieves the issued secret with `FinishRequest`. | OPC 10000-12 §8 KeyCredentialService. |
| Push (`KeyCredentialConfigurationFolderType`) | Administrator or provisioning agent writes credentials to a resource server. | A resource server must store, rotate, or delete credentials locally through `CreateCredential`, `UpdateCredential`, and `DeleteCredential`. | OPC 10000-12 §8 Push model; enabled with `WithKeyCredentialPush()`. |
| Bridge (`KeyCredentialBridgeAuthenticator`) | OPC UA client presents a KeyCredential proof as an issued identity token. | Closed deployments need an interim bridge between GDS-issued secrets and UA session authentication. | **Experimental vendor extension only; not a Part 6 §6.5.3 conformance claim.** |

### Hybrid (Push + Pull)

- Enable both models when a GDS issues credentials (Pull) and hosts the Push subject. Admin tools can push
  freshly issued credentials to target resource servers in one round-trip.
- For wiring in the same process, use `services.AddOpcUa().AddGdsServer(...).WithKeyCredentialPush()`.
  The Pull side stays on the GDS, and the Push side is enabled on the same node so admin clients write
  credentials directly to the GDS's resource-server view.
- For wiring across processes, the GDS uses the default Pull path (`InMemoryKeyCredentialRequestStore`),
  while each resource server enables Push with `WithKeyCredentialPush()`. The admin tool reads from the
  GDS and writes to each resource server.
- The bridge authenticator is independent of Push/Pull: it lets the resource server accept KeyCredential
  blobs as a UA identity. The hybrid model addresses issuance and distribution; the bridge addresses
  consumption.

## Resource Server Push Binding

A regular OPC UA resource server can opt in to the Part 12 §8 Push model
with `WithKeyCredentialPush()`. The binding mounts on the standard
`ServerConfiguration/KeyCredentialConfiguration` folder by default and
stores secrets through `IKeyCredentialStore` (default:
`InMemoryKeyCredentialStore` backed by `ISecretStore`).

```csharp
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua;
using Opc.Ua.Server.Hosting;

services.AddOpcUa()
    .AddServer(options =>
    {
        options.ApplicationUri = "urn:my-resource-server";
        options.ProductUri = "uri:my-company:resource-server";
        options.EndpointUrls.Add("opc.tcp://localhost:4840");
    })
    .WithKeyCredentialPush();
```

Production deployments should register an `IKeyCredentialStore` backed by
a durable secret store before calling `WithKeyCredentialPush()`.

The standard folder remains in namespace 0. Created and restored credential
instances use a nonstandard namespace owned by the binding node manager
(the diagnostics namespace of the `ServerNodeManager` that owns namespace 0
and hosts the `ServerConfigurationService`), so their
properties and methods are addressable through Read, Browse, and Call.
Descendant NodeIds are allocated per instance through the configured factory,
so creating another credential does not alias an existing credential's properties.
Use the returned `CredentialNodeId` and browse its children rather than
assuming a namespace index. A custom folder keeps its own namespace;
standalone bindings using `KeyCredentialPushSubject.NamespaceUri` must
register that namespace with their hosting node manager.

`GetEncryptingKey` returns an application certificate from the server's active
certificate registry. `UpdateCredential` decrypts a UA Binary
`RsaEncryptedSecret` before passing the usable secret to `IKeyCredentialStore`.
It verifies the declared policy, certificate thumbprint, envelope, signature
and timestamp; invalid input never reaches the store. Both methods require
the SecurityAdmin role and an encrypted SecureChannel.
The envelope nonce is deliberately not compared with a session nonce:
outside `ActivateSession`, OPC UA Part 4 Table 185 requires the receiver not
to check it.

The push binding accepts `Basic256Sha256`, `Aes128_Sha256_RsaOaep` and
`Aes256_Sha256_RsaPss`. Restrict or reorder these through
`KeyCredentialPushOptions.AllowedSecurityPolicyUris`; the first entry is the
default for `GetEncryptingKey`. ECC/RSA-DH policies are explicitly rejected
with `BadSecurityPolicyRejected`: this binding does not provide the required
ephemeral-key exchange. Omitting the policy **and** certificate thumbprint
retains the standard clear-secret-over-encrypted-channel mode. Supplying a
policy never causes ciphertext to be stored as if it were a plaintext secret.

For direct construction, the original constructor remains available and
`IServerConfigurationService.BindKeyCredentialPushAsync` (reached through
`server.ServerConfiguration`) supplies the server's
registry. A standalone caller can instead pass an `ICertificateRegistry`
and `ISecurityPolicyRegistry` to the additional constructor. Temporary decode
buffers are cleared; the credential record handed to a custom store remains
valid if that store retains it.

## Experimental KeyCredential Issued-Token Bridge

> **WARNING — EXPERIMENTAL**: `KeyCredentialBridgeAuthenticator` is a
> vendor extension under
> `urn:opcfoundation:netstandard:profile:authentication:keycredential`.
> It is **not** a Part 6 §6.5.3 conformance claim. Deployments that
> claim OPC UA conformance **MUST NOT** use this bridge as their
> standards-conformant user-token mechanism. Use it only in closed
> deployments where the GDS, resource server, and clients are controlled
> by the same operator.

The bridge lets a server validate a JSON issued-token payload containing
a `credentialId`, nonce timestamp, and HMAC proof. The server looks up
the credential in `IKeyCredentialStore`, validates the proof with the
stored secret, and returns an identity populated from the credential's
subject claims.

Client-side, `GdsKeyCredentialAccessTokenProvider` adapts a
`KeyCredentialServiceClient` to `IAccessTokenProvider`, so the standard
`IssuedTokenIdentityProvider` can materialize a UA `IssuedIdentityToken`
for the bridge profile.

The bridge token payload carries a `"version"` field. It versions this vendor
extension's own JSON payload, and has no OPC UA counterpart: Part 6 §6.5.3 and
the GDS KeyCredential services define neither this payload nor a version field.
The server accepts `"version": 2` only, whose HMAC proof covers a non-empty
`aud` that must exactly match the resource server's `ApplicationUri`, so a proof
minted for one server is rejected by another.

The provider implements `IEndpointAccessTokenProvider`. Normal identity
selection forwards the selected endpoint automatically, including for the
vendor bridge profile. The audience is the first non-blank value of metadata
`Audience`, metadata `ResourceUri`, or `endpoint.Server.ApplicationUri`.
Thus a policy containing only `{"authorityUri":"urn:example:gds"}` still binds
the proof to the target resource server, never to the GDS authority or client
application. Explicit audience/resource metadata must identify that same server.

```csharp
var identities = new IssuedTokenIdentityProvider(
    keyCredentialProvider, GdsKeyCredentialAccessTokenProvider.ProfileUri);

// Direct acquisition outside normal identity selection also supplies the target.
using AccessToken token = await keyCredentialProvider.AcquireAsync(
    metadata, targetEndpoint, cancellationToken);
```

The metadata-only acquisition overload requires an explicit non-blank audience
or resource URI. If none is available, acquisition fails before requesting or
reading credential secrets instead of emitting an unusable unbound token.

## Audit Events

All KeyCredentialService operations emit audit events automatically:

| Operation | Audit Event Type |
|-----------|-----------------|
| StartRequest | `KeyCredentialRequestedAuditEventType` |
| FinishRequest | `KeyCredentialDeliveredAuditEventType` |
| Revoke | `KeyCredentialRevokedAuditEventType` |

Credential secrets are **never** included in audit payloads.

## End-to-End Example

```csharp
// ── Server Side ──────────────────────────────────────

// 1. Create the credential store
var secretStore = new InMemorySecretStore("KeyCredentials");
var kcStore = new InMemoryKeyCredentialRequestStore(secretStore);

// 2. Create the GDS server with credential support
var gdsServer = new GlobalDiscoverySampleServer(
    database, requestStore, certGroup, userDb, telemetry);

// 3. After server starts, wire the store
// (done automatically by ApplicationsNodeManager when
//  KeyCredentialRequestStore is set before the address space is created)

// ── Client Side ──────────────────────────────────────

// 1. Connect to the GDS
var gdsClient = new GlobalDiscoveryServerClient(config);
await gdsClient.ConnectAsync(gdsEndpointUrl);

// 2. Find the KeyCredentialService node
// (browse or use a well-known NodeId)

// 3. Create the client proxy
var kcClient = new KeyCredentialServiceClient(
    gdsClient.Session, serviceNodeId);

// 4. Request → Finish → Use → Revoke
NodeId reqId = await kcClient.StartRequestAsync(
    "urn:my-mqtt-bridge", default, null, default);

var (credId, secret, _, _, _) =
    await kcClient.FinishRequestAsync(reqId, false);

// Use credId/secret to connect to MQTT broker...

// When done:
await kcClient.RevokeAsync(credId);
```
